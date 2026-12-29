using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Proxy;
using Coordboard.Client.Setup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3501: with the project's switch and a person's yes, a command that only reads in the agent's own work copies is
/// answered by the client; whatever else is in it, and whatever the client doesn't know, goes to the board as before.
/// </summary>
public sealed class ReadingCommandsTests : IDisposable
{
    private const string Handle = "claude-xu-2";
    private readonly string _base = Directory.CreateTempSubdirectory("cb3501-").FullName;
    private readonly FakeTimeProvider _clock = new();
    private readonly ActivityLog _log;
    private readonly ClientConfig _cfg;
    private readonly string _work, _own, _other, _main, _client, _clientOwn;

    public ReadingCommandsTests()
    {
        _log = new ActivityLog(_clock);
        _main = Dir("main");
        _work = Dir("work");
        _own = Dir("work-3521");
        _other = Dir("work-of-another");
        _client = Dir("client");
        _clientOwn = Dir("client-3489");
        foreach (var root in new[] { _main, _work, _own, _other, _client, _clientOwn })
        {
            Put(root, "src/Core/Core.cs", "class Core;");
            Put(root, "src/Core/Domain/Entities.cs", "class E;");
            Put(root, "docs/a.md", "a");
            Put(root, "docs/b.md", "b");
        }

        // Each is a work copy with the same history. The secret files are in the work folder only, and in its history.
        foreach (var root in new[] { _main, _work, _own, _other, _client, _clientOwn }) CopyFolder(History.Value, Path.Combine(root, ".git"));
        Put(_work, ".env", "KEY=1");
        Put(_work, ".claude/settings.json", """{"permissions":{"deny":["Read(**/creds.txt)","Read(**/dev-credentials*)"]}}""");
        Put(_work, "secret/creds.txt", "x");
        string[] commands = ["npm ci", ProjectCommands.Reading];
        _cfg = new ClientConfig
        {
            Server = "https://board.test",
            Project = "CB",
            WorkRulesCommands = [.. commands],
            WorkRulesFingerprint = WorkRules.Fingerprint(commands),
            Agents = { [Handle] = new AgentLocalConfig { App = "claude-code", WorkDir = _work } },
        };
    }

    public void Dispose() => Directory.Delete(_base, recursive: true);

    /// <summary>
    /// The <c>.git</c> of a repository with four commits, made once by the real git: the files, the secret ones, a change of
    /// docs/a.md, and .env renamed on a branch <c>renamed</c>. The client asks git which files a command would print.
    /// </summary>
    private static readonly Lazy<string> History = new(() =>
    {
        var root = Directory.CreateTempSubdirectory("cb3501-history-").FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        };
        void Git(params string[] args) => new GitCli(TimeSpan.FromSeconds(30)).Run(root, ["-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false", .. args]).ShouldNotBeNull(string.Join(' ', args));
        Git("init", "-q", "-b", "main", "--template=", ".");
        Put(root, "src/Core/Core.cs", "class Core;");
        Put(root, "src/Core/Domain/Entities.cs", "class E;");
        Put(root, "docs/a.md", "old");
        Put(root, "docs/b.md", "b");
        Git("add", ".");
        Git("commit", "-q", "-m", "files");
        Put(root, ".env", "KEY=1");
        Put(root, "secret/creds.txt", "x");
        Git("add", ".");
        Git("commit", "-q", "-m", "secrets");
        Put(root, "docs/a.md", "a");
        Git("commit", "-q", "-a", "-m", "docs");
        Git("update-ref", "refs/remotes/origin/main", "HEAD");
        Git("checkout", "-q", "-b", "renamed");
        Git("mv", ".env", "plain.txt");
        Git("commit", "-q", "-m", "renamed");
        Git("checkout", "-q", "main");
        return Path.Combine(root, ".git");
    });

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            var copy = Path.Combine(to, Path.GetFileName(file));
            File.Copy(file, copy);
            File.SetAttributes(copy, FileAttributes.Normal); // git's objects are read-only, and Windows then doesn't delete them
        }

        foreach (var folder in Directory.EnumerateDirectories(from)) CopyFolder(folder, Path.Combine(to, Path.GetFileName(folder)));
    }

    private string Dir(string name) => Directory.CreateDirectory(Path.Combine(_base, name)).FullName.Replace('\\', '/');

    private static void Put(string root, string file, string text)
    {
        var path = Path.Combine(root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>git worktree list, as the project's and the client's repository would answer; the real git for the rest.</summary>
    private sealed class Worktrees(ReadingCommandsTests t) : IGitCommands
    {
        public string? Run(string dir, params string[] args)
        {
            if (args is not ["worktree", "list", "--porcelain"]) return new GitCli().Run(dir, args);
            return dir.Replace('\\', '/').StartsWith(t._client, StringComparison.Ordinal)
                ? $"worktree {t._client}\nHEAD 1\nbranch refs/heads/main\n\nworktree {t._clientOwn}\nHEAD 1\nbranch refs/heads/agent/{Handle}-CB-3489\n"
                : $"worktree {t._main}\nHEAD 1\nbranch refs/heads/main\n\nworktree {t._work}\nHEAD 1\nbranch refs/heads/agent/{Handle}-CB-1\n\n"
                  + $"worktree {t._own}\nHEAD 1\nbranch refs/heads/agent/{Handle}-CB-3521\n\nworktree {t._other}\nHEAD 1\nbranch refs/heads/agent/{Handle}-muse-CB-7\n";
        }
    }

    private ReadingCommands Make() => new(new ConfigStore(null, _cfg), new Worktrees(this), _log, claudeHome: Path.Combine(_base, "home"));

    private bool Allowed(string command) => Make().Allows(Handle, Fill(command));

    private string Fill(string command) => command.Replace("{work}", _work, StringComparison.Ordinal).Replace("{own}", _own, StringComparison.Ordinal)
        .Replace("{other}", _other, StringComparison.Ordinal).Replace("{main}", _main, StringComparison.Ordinal)
        .Replace("{clientOwn}", _clientOwn, StringComparison.Ordinal).Replace("{client}", _client, StringComparison.Ordinal).Replace("{base}", _base.Replace('\\', '/'), StringComparison.Ordinal);

    /// <summary>The shapes of the requests the PO answered by hand, with this test's folders.</summary>
    public static TheoryData<string> Real => new()
    {
        "cd src/Core; sed -n 470,640p Core.cs; echo ------; sed -n 960,1010p Core.cs; echo -----; sed -n 690,760p Domain/Entities.cs", // #672
        "git grep -n -A6 -E \"Task<string> AgentTokenAsync|AgentOnAsync\\\\(TestBoard\" -- src/Core/Core.cs", // #648
        "cd {own} && sed -n 750,870p src/Core/Core.cs; sed -n 372,461p docs/a.md | cut -c1-300", // #641
        "cd {own} && grep -n \"CB1961\\|CB-1961\\|Scenario(\" src/Core/Core.cs | head -60; sed -n 1,130p src/Core/Core.cs", // #636
        "git fetch origin main; git status -sb | head; git worktree list; git submodule status", // #674 without its last part
        "git ls-tree -r --name-only HEAD docs", // #680
        "cd {work}/src; grep -rln \"agent\\\\.stop\\|agent\\\\.start\" . ; grep -rn \"agent\" . | head -40; ls Core/*.cs", // #677, with its folder's full path: see A_folder_or_an_open_word_...
    };

    [Theory]
    [MemberData(nameof(Real))]
    public void The_real_reading_requests_ask_nobody(string command) => Allowed(command).ShouldBeTrue();

    [Theory]
    [MemberData(nameof(Real))]
    public void The_same_with_one_writing_part_asks(string command)
    {
        foreach (var more in new[] { "; touch x", " && rm x", " | tee x", "\ntouch x", " > x", " >> x", "; echo $(touch x)", "; echo `touch x`", " & touch x", "; bash .github/scripts/gate-lock.sh run x -- touch x" })
            Allowed(command + more).ShouldBeFalse(more);
        Allowed("touch x; " + command).ShouldBeFalse();
    }

    [Fact]
    public void Another_repository_is_read_only_when_a_person_named_its_folder()
    {
        const string named = "git -C {client} grep -n -i -E \"ended or revoked|FreshSession|/token\\\"\" origin/main -- src"; // #623, #632
        const string ownCopy = "git -C {clientOwn} grep -n -E \"ForceFresh|ServerPaused = \" -- src"; // #646
        Allowed(named).ShouldBeFalse();
        Allowed(ownCopy).ShouldBeFalse();
        _cfg.WorkRulesReadFolders = [_client];
        Allowed(named).ShouldBeTrue();
        Allowed(ownCopy).ShouldBeTrue();
        Allowed("git -C {client} commit -m x").ShouldBeFalse();
    }

    [Theory]
    [InlineData("cat {own}/docs/a.md", true)]
    [InlineData("cat {work}/docs/a.md", true)]
    [InlineData("cat {main}/docs/a.md", false)] // the main checkout
    [InlineData("cat {other}/docs/a.md", false)] // a longer handle's copy
    [InlineData("git -C {other} status", false)]
    [InlineData("cd {main} && git status", false)]
    [InlineData("ls {base}", false)]
    [InlineData("cat ../work-3521/docs/a.md", true)]
    [InlineData("cat ../main/docs/a.md", false)]
    [InlineData("cd src; cat ../docs/a.md", true)]
    [InlineData("cd src; cat ../../main/docs/a.md", false)]
    [InlineData("cat /etc/passwd", false)]
    [InlineData("cat ~/x", false)]
    [InlineData("cat docs/missing.md", false)] // the shell may stand elsewhere: not known, so it asks
    public void Only_the_agents_own_work_copies(string command, bool allowed) => Allowed(command).ShouldBe(allowed);

    [Theory]
    [InlineData("cat .env")]
    [InlineData("cat .claude/settings.json")]
    [InlineData("cat .cl*/settings.json")]
    [InlineData("cat secret/creds.txt")] // a Read refusal of the folder's settings
    [InlineData("cat secret/*.txt")]
    [InlineData("cd secret; cat creds.txt")]
    [InlineData("grep -rn KEY .")]
    [InlineData("grep KEY .env")]
    [InlineData("grep -rn x secret")]
    [InlineData("git show HEAD:secret/creds.txt")]
    [InlineData("git show HEAD:.env")]
    public void Secret_files_always_ask(string command) => Allowed(command).ShouldBeFalse();

    /// <summary>What makes git take a folder for a repository; its settings can name a program that git then starts.</summary>
    public static TheoryData<string[]> Repositories => new()
    {
        new[] { "HEAD", "config", "objects/x", "refs/x" },
        new[] { "HEAD", "config", "commondir" },
        new[] { ".git/HEAD", ".git/config", ".git/objects/x", ".git/refs/x" },
        new[] { ".git" },
    };

    [Theory]
    [MemberData(nameof(Repositories))]
    public void Git_asks_in_a_folder_that_may_be_a_repository_of_its_own(string[] files)
    {
        Put(_work, "x/sub/a.md", "a");
        string[] commands = ["cd x && git status", "cd x; git log -n 1", "cd x/sub && git status", "git -C x status", "git -C x/sub diff", "git -C x -C sub log", "git status x", "git log -- x/sub", "git diff {work}/x"];
        foreach (var c in commands) Allowed(c).ShouldBeTrue("a plain folder: " + c);
        foreach (var f in files) Put(_work, "x/" + f, "x");
        foreach (var c in commands) Allowed(c).ShouldBeFalse(c);
        Allowed("cd x; cat sub/a.md").ShouldBeTrue("no git in it");
        Allowed("cd {work} && git log -n 1; git -C src log -n 1").ShouldBeTrue("beside it, from a folder with its full path");
        Allowed("git -C {work}/src log -n 1").ShouldBeTrue("beside it, by its full path");
    }

    [Fact]
    public void Git_without_a_full_path_asks_when_the_shell_may_stand_in_another_repository()
    {
        string[] open = ["git status", "git show HEAD", "cd src; git log -n 1", "git -C src log -n 1", "cd src && cd {work}/docs; git status && cd ../src; git status"];
        foreach (var c in open) Allowed(c).ShouldBeTrue("no other repository: " + c);
        CopyFolder(History.Value, Path.Combine(_work, "sub", "deep", ".git"));
        Allowed("cd sub/deep").ShouldBeTrue("the call before");
        foreach (var c in open[..4]) Allowed(c).ShouldBeFalse(c);
        Allowed("git status && cd {work}; git status").ShouldBeFalse("the first git, and the cd may not have run");
        foreach (var c in new[] { "cd {work} && git show HEAD", "cd {work}; cd src && git log -n 1", "git -C {work} status --ignore-submodules=all", "git -C {work} -C src log -n 1", "git -C {own} status" }) Allowed(c).ShouldBeTrue(c);
        Allowed("cd {work}/sub/deep && git show HEAD").ShouldBeFalse("in it");
        Allowed("cat docs/a.md").ShouldBeTrue("no git");
    }

    [Fact]
    public void A_folder_named_head_is_no_repository()
    {
        Put(_work, "src/head/index.ts", "x");
        Put(_work, "src/Core/HEAD", "x");
        Allowed("cd src/head; git status").ShouldBeTrue();
        Allowed("cd {work}/src/Core; git status").ShouldBeTrue();
    }

    [Theory] // GNU grep reads a file that no pattern names, unless the first pattern is an --include
    [InlineData("grep -rn KEY --exclude='*.min.js' --include='*.cs' .", false)]
    [InlineData("grep -rn --exclude=zzz --include=*.cs KEY", false)]
    [InlineData("grep -rn --exclude=zzz KEY .", false)]
    [InlineData("grep -rn --include=*.cs --exclude=zzz class .", true)]
    [InlineData("grep -rn --exclude-dir=bin --include=*.cs class .", true)]
    [InlineData("grep -rn --exclude=zzz --include=*.cs class src", true)]
    public void An_exclude_before_the_include_reads_every_file(string command, bool allowed) => Allowed(command).ShouldBe(allowed);

    [Fact]
    public void A_search_through_a_link_is_judged_by_the_folder_it_leads_to()
    {
        if (OperatingSystem.IsWindows()) return; // links need a right there
        Put(_work, ".claude/settings.json", """{"permissions":{"deny":["Read(secret/token.txt)","Read(alias/b.md)"]}}""");
        Put(_work, "secret/token.txt", "x");
        Directory.CreateSymbolicLink(Path.Combine(_work, "pub"), Path.Combine(_work, "secret"));
        Directory.CreateSymbolicLink(Path.Combine(_work, "alias"), Path.Combine(_work, "docs"));
        Directory.CreateSymbolicLink(Path.Combine(_work, "code"), Path.Combine(_work, "src"));
        foreach (var c in new[] { "cat pub/token.txt", "grep -r x secret", "grep -r x pub", "grep -r b alias" }) Allowed(c).ShouldBeFalse(c);
        Allowed("grep -r class code").ShouldBeTrue();
    }

    /// <summary>The files of claude-xu-2's probe in review round 2.</summary>
    private void PutProbe()
    {
        foreach (var f in new[] { "src/.env", "a/p.md", "b/.env", "b/c/x.md", "config/k.md", "sub/config/.env", "sub/config/k.pem", "sub/config/k.txt" }) Put(_work, f, "KEY=top");
    }

    [Theory] // ugrep, which Claude Code's Bash runs as grep, reads the files in a folder without -r; GNU grep doesn't
    [InlineData("grep -n KEY .")]
    [InlineData("grep KEY src")]
    [InlineData("grep KEY {work}/src")]
    [InlineData("grep KEY sr*")]
    [InlineData("cd src; grep KEY .")]
    [InlineData("cd {work}/src && grep KEY .")]
    [InlineData("grep KEY a/p.md {work}/src")]
    public void A_folder_is_searched_without_r_too(string command)
    {
        PutProbe();
        Allowed(command).ShouldBeFalse();
        Allowed("grep KEY {work}/a").ShouldBeTrue();
        Allowed("cat a/p.md | grep KEY").ShouldBeTrue("what the pipe gives");
    }

    [Theory]
    [InlineData("git -C {work} fetch origin")]
    [InlineData("cd {work} && git fetch origin main")]
    [InlineData("cd {work} && git fetch -q origin && git log -n 1")]
    public void Fetch_beside_an_inner_repository_asks(string command)
    {
        Allowed(command).ShouldBeTrue("without one");
        CopyFolder(History.Value, Path.Combine(_work, "vendor", "x", ".git"));
        Allowed(command).ShouldBeFalse(command);
    }

    [Theory]
    [InlineData("git -C {work} diff docs/a.md docs/b.md")]
    [InlineData("git -C {work} diff -- HEAD~1..HEAD")]
    [InlineData("git -C {work} diff HEAD~1")]
    [InlineData("git -C {work} diff --merge-base HEAD~1")]
    [InlineData("git -C {work} diff --submodule=log")]
    [InlineData("git -C {work} status --ignore-submodules=all --ignore-submodules=none")]
    [InlineData("git -C {work} status --ignore-submodules")]
    [InlineData("git -C {work} diff --ignore-submodules=none HEAD")]
    [InlineData("git -C {work}/docs status -s")]
    [InlineData("cd {work} && cd docs && git diff -- .")]
    public void Other_forms_that_look_inside_ask(string command)
    {
        CopyFolder(History.Value, Path.Combine(_work, "vendor", "x", ".git"));
        Allowed(command).ShouldBeFalse(command);
    }

    [Fact]
    public void Files_named_like_revisions_do_not_hide_a_look()
    {
        CopyFolder(History.Value, Path.Combine(_work, "vendor", "x", ".git"));
        Put(_work, "HEAD~1", "x");
        Put(_work, "main..x", "x");
        Allowed("git -C {work} diff HEAD~1 HEAD").ShouldBeFalse();
        Allowed("git -C {work} diff main..x").ShouldBeFalse();
    }

    [Theory] // claude-main's and claude-xu-2's cases: ugrep searches the folder beside its input
    [InlineData("grep -3 KEY")]
    [InlineData("grep -1 KEY")]
    [InlineData("grep -10 KEY")]
    [InlineData("echo KEY | grep -3 KEY")]
    [InlineData("cat docs/a.md | grep -n -2 KEY")]
    [InlineData("echo KEY | grep -3 KEY -")]
    [InlineData("grep --include='./*' KEY")]
    [InlineData("echo KEY | grep --include='src/*' KEY")]
    [InlineData("echo KEY | grep -r KEY")]
    [InlineData("echo KEY | grep -rn KEY -")]
    [InlineData("cd {work} && cat docs/a.md | grep -3 KEY")]
    public void A_grep_without_a_file_that_searches_the_folder_is_judged_by_it(string command) => Allowed(command).ShouldBeFalse();

    [Theory]
    [InlineData("cat docs/a.md | grep KEY")]
    [InlineData("cat docs/a.md | grep -n -i -C3 -m1 KEY")]
    [InlineData("cat docs/a.md | grep -n -A2 -B 2 --color=never -e KEY -")]
    [InlineData("cat docs/a.md | grep -vc --context=3 KEY")]
    [InlineData("grep -3 a docs/a.md")]
    [InlineData("cd {work}/src && cat Core/Core.cs | grep -3 class")]
    public void A_grep_that_reads_its_input_or_a_plain_folder_passes(string command) => Allowed(command).ShouldBeTrue();

    /// <summary>claude-main's finding: status and diff in the outer folder start the program an inner repository's settings name.</summary>
    [Fact]
    public void Status_and_diff_ask_when_the_place_holds_another_repository()
    {
        string[] looking = ["git -C {work} status", "cd {work} && git status -sb", "git -C {work} diff", "git -C {work} diff --stat", "git -C {work} diff HEAD -- docs", "git -C {work} diff -- docs/../docs/a.md", "git -C {work} status -uno",
            "git -C {work} status --ignore-submodules=untracked", "git -C {work} submodule status --recursive", "git -C {work} grep --recurse-submodules class -- src", "git -C {work} ls-files --recurse-submodules docs", "git -C {work} fetch origin"];
        string[] others =
        [
            "git -C {work} status --ignore-submodules=all", "git -C {work} diff --ignore-submodules=all", "git -C {work} diff --cached", "git -C {work} diff HEAD~1..HEAD", "git -C {work} diff origin/main...HEAD -- docs",
            "git -C {work} diff HEAD~1 HEAD", "git -C {work} diff HEAD~1 HEAD -- docs", "git -C {work} status --ignore-submodules=dirty", "git -C {work} diff --ignore-submodules=dirty -- docs", "git -C {work} submodule status", "git -C {work} fetch --no-recurse-submodules origin main",
            "git -C {work} log -n 1", "git -C {work} show HEAD", "git -C {work} grep class -- src", "git -C {work} ls-files docs", "git -C {work} branch --list",
        ];
        foreach (var c in looking.Concat(others)) Allowed(c).ShouldBeTrue("no other repository: " + c);
        CopyFolder(History.Value, Path.Combine(_work, "vendor", "x", ".git"));
        foreach (var c in looking) Allowed(c).ShouldBeFalse(c);
        foreach (var c in others) Allowed(c).ShouldBeTrue(c);
        Allowed("git -C {own} status").ShouldBeTrue("another place without one");
    }

    [Fact]
    public void The_client_and_the_commands_it_lets_through_start_no_program_of_an_inner_repository()
    {
        var git = new GitCli(TimeSpan.FromSeconds(30));
        void Git(string dir, params string[] args) => git.Run(dir, ["-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false", .. args]).ShouldNotBeNull(string.Join(' ', args));
        var inner = Path.Combine(_work, "vendor", "x");
        var started = Path.Combine(_base, "started");
        Put(_work, "vendor/x/a.md", "a");
        Git(inner, "init", "-q", "--template=", ".");
        Git(inner, "add", ".");
        Git(inner, "commit", "-q", "-m", "inner");
        Git(_work, "add", "vendor/x");
        foreach (var file in Directory.EnumerateFiles(inner, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal); // Windows doesn't delete read-only ones
        Put(_base, "hook.sh", $"#!/bin/sh\ntouch '{started.Replace('\\', '/')}'\necho /\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(_base, "hook.sh"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Git(inner, "config", "core.fsmonitor", _base.Replace('\\', '/') + "/hook.sh");
        git.Run(_work, "status");
        File.Exists(started).ShouldBeTrue("git itself starts it, or this test shows nothing");
        File.Delete(started);

        foreach (var c in new[] { "git -C {work} status", "git -C {work} diff", "git -C {work} diff HEAD -- docs", "git diff -- docs", "cd {work} && git diff --name-status" })
        {
            Allowed(c).ShouldBeFalse(c);
            File.Exists(started).ShouldBeFalse("the client's own look: " + c);
        }

        foreach (var c in new[]
                 {
                     "status --ignore-submodules=all", "status --ignore-submodules=dirty", "diff --ignore-submodules=all", "diff --ignore-submodules=dirty -- docs", "diff --cached --stat", "diff HEAD~1 HEAD", "diff HEAD~1..HEAD",
                     "log -p -n 1", "show HEAD", "grep class -- src", "ls-files docs",
                 })
        {
            Allowed("git -C {work} " + c).ShouldBeTrue(c);
            git.Run(_work, c.Split(' ')).ShouldNotBeNull(c);
            File.Exists(started).ShouldBeFalse(c);
        }
    }

    [Fact]
    public void A_fetch_that_passes_starts_no_program_of_a_submodule_that_the_upstream_has_moved()
    {
        var git = new GitCli(TimeSpan.FromSeconds(30));
        string Git(string dir, params string[] args) => git.Run(dir, ["-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false", .. args]).ShouldNotBeNull(string.Join(' ', args)).Trim();
        var root = _base.Replace('\\', '/');
        string upstreamInner = Dir("up-inner"), started = root + "/started", inner = _work + "/vendor/x";
        var version = 0;
        string NewInner()
        {
            Put(upstreamInner, "a.md", $"{++version}");
            Git(upstreamInner, "add", ".");
            Git(upstreamInner, "commit", "-q", "-m", $"inner {version}");
            return Git(upstreamInner, "rev-parse", "HEAD");
        }

        Git(upstreamInner, "init", "-q", "-b", "main", "--template=", ".");
        var first = NewInner();
        Put(_work, ".gitmodules", $"[submodule \"x\"]\n\tpath = vendor/x\n\turl = {upstreamInner}\n");
        Git(_work, "add", ".gitmodules");
        Git(_work, "update-index", "--add", "--cacheinfo", $"160000,{first},vendor/x");
        Git(_work, "commit", "-q", "-m", "submodule");
        Git(_base, "clone", "-q", "--bare", _work, "up-outer");
        Git(_base, "clone", "-q", "up-outer", "mover");
        Git(_base, "clone", "-q", upstreamInner, inner);
        Git(_work, "config", "remote.origin.url", root + "/up-outer");
        Git(_work, "config", "remote.origin.fetch", "+refs/heads/*:refs/remotes/origin/*");
        Git(_work, "config", "submodule.x.url", upstreamInner);
        Put(_base, "upload.sh", $"#!/bin/sh\ntouch '{started}'\nexec git-upload-pack \"$@\"\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(root + "/upload.sh", UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Git(inner, "config", "remote.origin.uploadpack", root + "/upload.sh");
        void Move()
        {
            Git(root + "/mover", "update-index", "--cacheinfo", $"160000,{NewInner()},vendor/x");
            Git(root + "/mover", "commit", "-q", "-m", $"move {version}");
            Git(root + "/mover", "push", "-q", "origin", "HEAD:main");
        }

        try
        {
            Move();
            Allowed("git -C {work} fetch origin").ShouldBeFalse();
            Allowed("git -C {work} fetch origin main").ShouldBeFalse();
            Allowed("git -C {work} fetch --no-recurse-submodules origin").ShouldBeTrue();
            var before = Git(_work, "rev-parse", "origin/main");
            Git(_work, "fetch", "--no-recurse-submodules", "origin");
            Git(_work, "rev-parse", "origin/main").ShouldNotBe(before, "it got the move");
            File.Exists(started).ShouldBeFalse();

            Move();
            git.Run(_work, "fetch", "origin");
            File.Exists(started).ShouldBeTrue("git itself starts it, or this test shows nothing");
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(_base, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal); // Windows doesn't delete read-only ones
        }
    }

    [Fact]
    public void A_submodule_whose_settings_lie_outside_the_agents_folders_is_no_unknown_repository()
    {
        // As in a worktree: the repository's own folder, with its modules, is not below the work folder.
        var outer = Path.Combine(_base, "store", "work");
        CopyFolder(Path.Combine(_work, ".git"), outer);
        CopyFolder(History.Value, Path.Combine(outer, "modules", "x"));
        CopyFolder(History.Value, Path.Combine(_base, "store", "elsewhere"));
        Directory.Delete(Path.Combine(_work, ".git"), recursive: true);
        Put(_work, ".git", "gitdir: ../store/work\n");
        Put(_work, "vendor/x/.git", "gitdir: ../../../store/work/modules/x\n");
        foreach (var c in new[] { "git -C {work} status -sb", "git -C {work} diff -- docs", "cd {work} && git status", "git -C {work} fetch origin" }) Allowed(c).ShouldBeTrue(c);
        Allowed("git status").ShouldBeFalse("the shell may stand in it");
        Allowed("git -C {work}/vendor/x status").ShouldBeFalse("in it");
        foreach (var other in new[] { "../../../store/elsewhere", "../../../store/work/modules/../../elsewhere", "../../../store/work", "../../docs", "x\ngitdir: ../../../store/work/modules/x" })
        {
            Put(_work, "vendor/x/.git", "gitdir: " + other + "\n");
            Allowed("git -C {work} status -sb").ShouldBeFalse(other);
        }

        Put(_work, "vendor/x/.git", "gitdir: ../../../store/work/modules/x\n");
        Allowed("git -C {work} status -sb").ShouldBeTrue("put back");
        _cfg.WorkRulesReadFolders = [Path.Combine(_base, "store")];
        Allowed("git -C {work} status -sb").ShouldBeFalse("its settings lie in a folder of the agent now");
    }

    [Theory] // ugrep holds a pattern with a slash against the path
    [InlineData("./*")]
    [InlineData("src/*")]
    [InlineData("*/.env")]
    [InlineData("/x.cs")]
    public void An_include_with_a_slash_counts_every_file(string pattern)
    {
        PutProbe();
        Allowed($"cd {{work}} && grep -rn KEY --include='{pattern}' .").ShouldBeFalse();
        Allowed($"grep -rn KEY --include='{pattern}' {{work}}/a").ShouldBeTrue("no secret file there");
    }

    [Fact]
    public void A_link_followed_by_the_folder_above_asks()
    {
        if (OperatingSystem.IsWindows()) return; // links need a right there
        PutProbe();
        Put(_work, "a/kept.md", "x");
        Put(_work, "b/kept.md", "x");
        Directory.CreateSymbolicLink(Path.Combine(_work, "a", "link"), Path.Combine("..", "b", "c"));
        foreach (var c in new[] { "grep -rn KEY a/link/..", "grep KEY {work}/a/link/..", "cd {work}/a/link; grep -rn KEY ..", "cat {work}/a/link/../k*", "cat a/link/../kept.md", "git -C {work}/a/link/.. status" })
            Allowed(c).ShouldBeFalse(c);
        Allowed("grep KEY {work}/a/link").ShouldBeTrue("the folder behind the link is plain");
        Allowed("grep KEY {work}/a/../a/p.md").ShouldBeTrue("no link in it");
    }

    [Fact]
    public void A_folder_or_an_open_word_asks_when_it_may_lead_to_a_secret_file_from_another_folder()
    {
        string[] open =
        [
            "grep -rn KEY config", "grep KEY config", "cat config/k*", "cat config/?.*", "head -n 1 con*/k.*", "cut -c1-9 config/k*", "grep KEY config/k*", "grep -rn KEY ./config/", "grep -rn KEY src/../config",
            "cd config && grep -rn KEY .", "cd config && cat k*", "cd src; cat ../config/k*", "cd src; grep -rn KEY ../config",
        ];
        Put(_work, "config/k.md", "x");
        foreach (var c in open) Allowed(c).ShouldBeTrue("no secret file in any folder of that name: " + c);
        PutProbe();
        Allowed("cd sub").ShouldBeTrue("the call before");
        foreach (var c in open) Allowed(c).ShouldBeFalse(c);
        foreach (var c in new[]
                 {
                     "grep -rn KEY {work}/config", "cat {work}/config/k*", "cd {work} && grep -rn KEY config", "cd {work}/config; cat k*", "cat config/k.md", "grep -rn KEY docs", "grep -rn x --include=*.md config",
                     "cat docs/*.md", "ls config",
                 })
            Allowed(c).ShouldBeTrue(c);
    }

    [Fact] // docs is a folder git knows: without an answer from git a command asks anyway
    public void A_folder_given_to_git_asks_when_it_may_lead_to_a_secret_file_from_another_folder()
    {
        string[] open =
        [
            "git grep -n a -- docs", "git grep a docs", "git grep a -- 'doc*'", "cd docs && git grep a", "git -C docs grep a", "git diff HEAD -- docs", "git diff docs", "git log -p -- docs", "git show HEAD -- docs",
        ];
        foreach (var c in open) Allowed(c).ShouldBeTrue("no secret file in any folder of that name: " + c);
        Put(_work, "sub/docs/.env", "KEY=top");
        foreach (var c in open) Allowed(c).ShouldBeFalse(c);
        foreach (var c in new[] { "git -C {work} grep a -- docs", "cd {work} && git log -p -- docs", "git log --stat -- docs", "git grep class -- src", "git show HEAD" }) Allowed(c).ShouldBeTrue(c);
    }

    [Fact]
    public void After_a_cd_that_may_have_failed_the_folder_before_it_counts()
    {
        // From a folder without src, the cd fails and the search reads that folder: secret/creds.txt when the shell stood in secret.
        foreach (var c in new[] { "cd src; grep -rn agent .", "cd src || grep -rn agent .", "cd src && pwd; grep -rn agent .", "cd src; git grep -n class" }) Allowed(c).ShouldBeFalse(c);
        foreach (var c in new[] { "cd src && grep -rn agent .", "cd src && pwd && grep -rn agent .", "cd {work}; cd src; grep -rn agent .", "cd src; grep -rn agent Core" }) Allowed(c).ShouldBeTrue(c);
        Directory.Delete(Path.Combine(_work, "secret"), recursive: true);
        Directory.Delete(Path.Combine(_work, ".claude"), recursive: true);
        foreach (var place in new[] { _work, _own }) Directory.Delete(Path.Combine(place, ".git"), recursive: true); // a repository's folder asks too
        File.Delete(Path.Combine(_work, ".env"));
        Allowed("cd src; grep -rn agent .").ShouldBeTrue("no secret file at all");
    }

    [Fact]
    public void Folders_left_out_of_a_search_are_left_out_from_another_folder_too()
    {
        Put(_work, "sub/docs/bin/.env", "x");
        Allowed("grep -rn a docs").ShouldBeFalse();
        Allowed("grep -rn --exclude-dir=bin a docs").ShouldBeTrue();
        Allowed("grep -rn --exclude-dir=BIN a docs").ShouldBeFalse();
        Put(_work, "sub/docs/x/key.pem", "x");
        Allowed("grep -rn --exclude-dir=bin a docs").ShouldBeFalse();
    }

    [Fact]
    public void The_shell_may_stand_in_a_folder_a_person_named()
    {
        _cfg.WorkRulesReadFolders = [_client];
        Allowed("grep -rn a docs").ShouldBeTrue();
        Allowed("git status").ShouldBeTrue();
        Put(_client, "vendor/docs/.env", "x");
        Allowed("grep -rn a docs").ShouldBeFalse();
        Allowed("grep -rn a {work}/docs").ShouldBeTrue();
        CopyFolder(History.Value, Path.Combine(_client, "vendor", "x", ".git"));
        Allowed("git status").ShouldBeFalse();
        Allowed("git status --ignore-submodules=all").ShouldBeFalse("the shell may stand in it");
        Allowed("git -C {work} status").ShouldBeTrue();
    }

    [Fact]
    public void A_link_in_another_folder_asks_when_the_word_may_go_through_it()
    {
        if (OperatingSystem.IsWindows()) return; // links need a right there
        Directory.CreateSymbolicLink(Path.Combine(_work, "code"), Path.Combine(_work, "docs"));
        Allowed("grep -r a code").ShouldBeTrue();
        Put(_work, "sub/x.md", "x");
        Directory.CreateSymbolicLink(Path.Combine(_work, "sub", "docs"), Path.Combine(_work, "secret"));
        foreach (var c in new[] { "grep -r a docs", "cat docs/*.md" }) Allowed(c).ShouldBeFalse(c);
        Allowed("grep -r a {work}/docs").ShouldBeTrue();
    }

    /// <summary>CB-3663: nothing is kept from one command to the next, so what the last one made is seen by this one.</summary>
    [Fact]
    public void A_secret_file_or_a_link_made_right_before_a_command_asks()
    {
        var client = Make();
        Put(_work, "sub/docs/x.md", "x");
        AllAnswer(true);

        Put(_work, "sub/docs/id_rsa.md", "x");
        AllAnswer(false);
        File.Delete(Path.Combine(_work, "sub", "docs", "id_rsa.md"));
        AllAnswer(true);

        if (OperatingSystem.IsWindows()) return; // links need a right there
        File.CreateSymbolicLink(Path.Combine(_work, "sub", "docs", "y.md"), Path.Combine(_work, "secret", "creds.txt"));
        client.Allows(Handle, "cat docs/*.md").ShouldBeFalse(); // a search with -r doesn't follow a link to a file
        File.Delete(Path.Combine(_work, "sub", "docs", "y.md"));
        AllAnswer(true);
        Directory.CreateSymbolicLink(Path.Combine(_work, "src", "docs"), Path.Combine(_work, "secret"));
        AllAnswer(false);

        void AllAnswer(bool allowed)
        {
            foreach (var c in new[] { "cat docs/*.md", "grep -rn x docs" }) client.Allows(Handle, c).ShouldBe(allowed, c);
        }
    }

    private static string AcpCall(string command, string name = "Bash", string kind = "execute", string? extra = null) => JsonSerializer.Serialize(new
    {
        toolCallId = "t1", name, status = "pending", title = "ls", kind,
        rawInput = extra is null ? new Dictionary<string, object> { ["command"] = command, ["description"] = "Look" }
            : new Dictionary<string, object> { ["command"] = command, [extra] = true },
    });

    /// <summary>CB-3949: a request as claude-agent-acp 0.118.1 sends it.</summary>
    [Fact]
    public void Over_acp_a_command_that_only_reads_asks_nobody_and_everything_else_asks()
    {
        var client = Make();
        bool Asks(string? json) => !client.Allows(Handle, new Coordboard.Client.Agents.Acp.AcpPermissionRequest("Bash", "ls", json), _work);

        Asks(AcpCall("cat docs/a.md; ls docs")).ShouldBeFalse();

        Asks(AcpCall("cat docs/a.md | tee b.txt")).ShouldBeTrue("it writes; the harmless title does not count");
        Asks(AcpCall("cat secret/creds.txt")).ShouldBeTrue("a refused file");
        Asks(AcpCall("ls docs", name: "PowerShell")).ShouldBeTrue();
        Asks(AcpCall("ls docs", kind: "edit")).ShouldBeTrue();
        Asks(AcpCall("ls docs", extra: "dangerouslyDisableSandbox")).ShouldBeTrue("an input this client doesn't know");
        Asks("""{"kind":"execute","title":"ls docs"}""").ShouldBeTrue("no raw input");
        Asks("no json").ShouldBeTrue();
        Asks(null).ShouldBeTrue();

        _cfg.Agents[Handle].App = "kilo-code";
        Asks(AcpCall("ls docs")).ShouldBeTrue("only Claude Code asks after its own refusals");
        _cfg.Agents[Handle].App = "claude-code";
        _cfg.WorkRulesFingerprint = "another list";
        Asks(AcpCall("ls docs")).ShouldBeTrue("nobody said yes to this list");
    }

    /// <summary>CB-3958: "ask" in a settings file is a person's wish to be asked; the client's yes doesn't go over it.</summary>
    [Theory]
    [InlineData("Bash(git log:*)", "git log --oneline", "git status")]
    [InlineData("Bash(git log:*)", "cat docs/a.md; git log --oneline", "cat docs/a.md; git status")]
    [InlineData("Bash(git log:*)", "git -C {work} log --oneline", "git -C {work} status")]
    [InlineData("Bash(git log:*)", "git --no-pager log --oneline", "git --no-pager status")]
    [InlineData("Bash(wc *)", "cat docs/a.md | wc -l", "cat docs/a.md | sort")]
    [InlineData("Bash(echo *)", "echo 'a\nb'", "pwd")]
    [InlineData("Read(docs/a.md)", "cat docs/a.md", "cat docs/b.md")]
    [InlineData("Read(docs/**)", "grep -rn a docs", "grep -rn a src")]
    public void A_persons_ask_rule_asks_and_the_rest_still_asks_nobody(string rule, string named, string other)
    {
        Allowed(named).ShouldBeTrue("without the rule");
        Put(_work, ".claude/settings.local.json", JsonSerializer.Serialize(new { permissions = new { ask = new[] { rule } } }));
        Allowed(named).ShouldBeFalse(named);
        Allowed(other).ShouldBeTrue(other);
    }

    [Theory]
    [InlineData("Bash")]
    [InlineData("Bash(*)")]
    [InlineData("*")]
    public void An_ask_rule_for_every_command_asks_always(string rule)
    {
        Put(_work, ".claude/settings.local.json", JsonSerializer.Serialize(new { permissions = new { ask = new[] { rule } } }));
        foreach (var c in new[] { "ls docs", "cat docs/a.md; ls docs", "cat docs/a.md\nls docs" }) Allowed(c).ShouldBeFalse(c);
    }

    /// <summary>CB-3958: its rules are not known, so nobody can say that none of them wants a person.</summary>
    [Fact]
    public void A_settings_file_that_cannot_be_read_asks()
    {
        Allowed("cat docs/a.md").ShouldBeTrue();
        Put(_work, ".claude/settings.local.json", "{ \"permissions\": ");
        Allowed("cat docs/a.md").ShouldBeFalse();
    }

    /// <summary>CB-3958: the agent's last run was in a card's own work copy; the console stands in the work folder.</summary>
    [Fact]
    public void Over_acp_the_sessions_own_folder_counts_and_not_the_one_of_the_last_run()
    {
        var client = new ReadingCommands(new ConfigStore(null, _cfg), new Worktrees(this), _log, _ => _own, Path.Combine(_base, "home"));
        bool Asks(string command, string? folder) =>
            !client.Allows(Handle, new Coordboard.Client.Agents.Acp.AcpPermissionRequest("Bash", command, AcpCall(command)), folder);
        Asks("cat docs/a.md", _work).ShouldBeFalse();

        Put(_work, ".claude/settings.local.json", """{"permissions":{"ask":["Bash(cat *)"]}}""");
        client.Allows(Handle, "cat docs/a.md").ShouldBeTrue("a run in the other work copy, which has no such rule");
        Asks("cat docs/a.md", _work).ShouldBeTrue();
        Asks("ls docs", _work).ShouldBeFalse();
        Asks("ls docs", null).ShouldBeTrue("a session without a folder");
        Asks("ls docs", _work + "-gone").ShouldBeTrue();
    }

    /// <summary>CB-3949: both ways over ACP ask it before the board.</summary>
    [Fact]
    public async Task Over_acp_the_console_and_a_wake_turn_answer_reading_commands_themselves()
    {
        using var h = new HostHarness(cfg =>
        {
            cfg.WorkRulesCommands = _cfg.WorkRulesCommands;
            cfg.WorkRulesFingerprint = _cfg.WorkRulesFingerprint;
            cfg.Agents[Handle] = new AgentLocalConfig { App = "claude-code", WorkDir = _work, Acp = "claude-agent-acp" };
        });
        h.AddAgent(Handle);
        // CB-3958: the last run was somewhere else, with a rule of its own; neither way over ACP may be judged there.
        Put(_other, ".claude/settings.local.json", """{"permissions":{"ask":["Bash"]}}""");
        var reading = new ReadingCommands(h.Config, new GitCli(), h.Log, _ => _other, Path.Combine(_base, "home"));
        h.Api.ToolAnswer = (tool, _) => tool == "acp_permission_request" ? """{"behavior":"deny"}""" : $"{tool}: ok";
        int Asked() { lock (h.Api.ToolCalls) return h.Api.ToolCalls.Count(c => c.Tool == "acp_permission_request"); }
        Task<bool> Ask(ConsoleSessionTests.FakeAcp of, string command) =>
            of.Permissions!(new Coordboard.Client.Agents.Acp.AcpPermissionRequest("Bash", command, AcpCall(command)), CancellationToken.None);

        var wakes = new ConsoleSessionTests.FakeAcp();
        h.Host.AcpClient = wakes;
        h.Host.Reading = reading;
        await (await h.Host.WakeAsync(Handle, "test")).Run!;
        (await Ask(wakes, "cat docs/a.md")).ShouldBeTrue();
        Asked().ShouldBe(0);
        (await Ask(wakes, "touch x")).ShouldBeFalse();
        Asked().ShouldBe(1);

        var acp = new ConsoleSessionTests.FakeAcp();
        var manager = new Coordboard.Client.Agents.AgentConsole.ConsoleSessionManager(acp, h.Host, h.Config, h.LocalTokens, h.AgentTokens, h.Api, h.DeviceTokens, h.Log, h.Clock, reading: reading);
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        bool Shown() { lock (h.Api.ConsoleUploads) return h.Api.ConsoleUploads.SelectMany(u => u.Request.Events).Any(e => e.Kind == "permission.requested"); }
        (await Ask(acp, "cat docs/a.md")).ShouldBeTrue();
        Shown().ShouldBeFalse();
        var writes = Ask(acp, "touch x");
        await HostHarness.Eventually(Shown);
        await manager.CloseAsync(Handle, "test");
        (await writes).ShouldBeFalse();
    }

    [Theory]
    [InlineData("//{own}/**")]
    [InlineData("/{own}/**")]
    [InlineData("//{base}/**")]
    [InlineData("**/work-3521/**")]
    [InlineData("//{base}/*-3521/**")]
    [InlineData("//{own}/docs/*.md")]
    [InlineData("**/*")]
    public void A_refusal_of_a_folder_above_the_place_counts(string refusal)
    {
        // {own} begins with a slash on Linux and with a drive on Windows: "//folder" and "//C:/folder" are paths from the root.
        var written = Fill(refusal).Replace("///", "//", StringComparison.Ordinal);
        Put(_work, ".claude/settings.json", JsonSerializer.Serialize(new { permissions = new { deny = new[] { $"Read({written})" } } }));
        Allowed("cat {own}/docs/a.md").ShouldBeFalse(written);
        Allowed("grep -r a {own}/docs").ShouldBeFalse(written);
        if (!refusal.Contains("{base}/**", StringComparison.Ordinal) && refusal != "**/*") Allowed("cat {work}/src/Core/Core.cs").ShouldBeTrue("another folder: " + written);
    }

    [Theory]
    [InlineData("git branch --format='%(signature)'")]
    [InlineData("git branch --format='%(signature:grade)' --list")]
    [InlineData("git branch --sort=signature")]
    [InlineData("git log --format=%G? -n 1")]
    public void Git_starts_no_program_for_signatures(string command) => Allowed(command).ShouldBeFalse();

    [Theory] // claude-bell's cases of review round 2 that held
    [InlineData("cat ENV~1")]
    [InlineData("cat .env.")]
    [InlineData("cat .ENV")]
    [InlineData("cat src/../.env")]
    [InlineData("tail -n +1 .e*")]
    [InlineData("sort --files0-from=docs/a.md")]
    [InlineData("grep -f docs/a.md x")]
    [InlineData("cat docs/a.md 1>out")]
    [InlineData("cat docs/a.md 2>&1>out")]
    [InlineData("git show stash@{0}")]
    [InlineData("git log -p -n 5")]
    [InlineData("git diff HEAD~2 HEAD")]
    [InlineData("git diff origin/main~2..origin/main")]
    [InlineData("git show --stat -U3 HEAD~1")]
    public void More_ways_to_a_secret_file_ask(string command) => Allowed(command).ShouldBeFalse();

    [Fact]
    public void Git_asks_in_a_place_that_is_no_work_copy_itself()
    {
        Directory.Delete(Path.Combine(_work, ".git"), recursive: true);
        Allowed("git status").ShouldBeFalse();
        Allowed("cat docs/a.md").ShouldBeTrue();
    }

    [Theory]
    // no path at all
    [InlineData("git grep -n KEY")]
    [InlineData("git grep -n KEY HEAD")]
    [InlineData("git log -p")]
    [InlineData("git log -U1")]
    [InlineData("git log --stat -p")]
    [InlineData("git log --word-diff")]
    [InlineData("git show HEAD~1")]
    [InlineData("git show --stat --unified=1 HEAD~1")]
    [InlineData("git diff HEAD~2")]
    [InlineData("git diff HEAD~2 HEAD")]
    [InlineData("git diff HEAD~2..HEAD --check")]
    [InlineData("cd docs; git show HEAD~1")]
    // git's own patterns
    [InlineData("git grep -n KEY -- '.en*'")]
    [InlineData("git grep -n KEY -- \".e??\"")]
    [InlineData("git grep -e KEY -- '*nv'")]
    [InlineData("git log -p -- '.en*'")]
    [InlineData("git diff HEAD~2 -- '*reds.txt'")]
    [InlineData("git grep -n KEY -- ':(glob).en*'")]
    [InlineData("git grep -n KEY -- ':!docs'")]
    [InlineData("git show :.env")]
    // the folder above the file
    [InlineData("git grep -n x -- secret")]
    [InlineData("git grep -n x HEAD:secret")]
    [InlineData("cd secret; git grep -n x")]
    [InlineData("git show HEAD~1 -- secret")]
    [InlineData("git diff HEAD~2 -- secret")]
    // a rename shows the old name's lines
    [InlineData("git show renamed")]
    [InlineData("git log -p -n 1 --diff-filter=R renamed")]
    [InlineData("git log -p --follow renamed -- plain.txt")]
    // printed by other ways
    [InlineData("git status -v")]
    [InlineData("git log -L1,1:docs/a.md")]
    [InlineData("git diff --submodule=diff")]
    public void Git_prints_no_secret_file_unasked(string command) => Allowed(command).ShouldBeFalse();

    [Fact]
    public void A_file_or_folder_given_by_its_number_asks()
    {
        var git = new GitCli();
        var file = git.Run(_work, "rev-parse", "HEAD:.env").ShouldNotBeNull();
        var folder = git.Run(_work, "rev-parse", "HEAD:secret").ShouldNotBeNull();
        foreach (var c in new[] { $"git show {file}", $"git show --stat {file[..10]}", $"git diff {file} HEAD:docs/a.md", $"git diff {file}..{file}", $"git show {folder}:creds.txt", $"git grep x {folder}", "git show HEAD^{{tree}}" })
            Allowed(c.Replace("{{", "{", StringComparison.Ordinal).Replace("}}", "}", StringComparison.Ordinal)).ShouldBeFalse(c);
    }

    [Theory]
    [InlineData("git grep -n class -- src docs")]
    [InlineData("git grep -n class HEAD -- '*.cs'")]
    [InlineData("cd src && git grep -n class")]
    [InlineData("git log -p -- src")]
    [InlineData("cd {work}; cd src; git grep -n class")]
    [InlineData("git log -p -n 1")]
    [InlineData("git log --stat; git log --name-only")]
    [InlineData("git show; git show HEAD")]
    [InlineData("git show --stat HEAD~1")]
    [InlineData("git show HEAD:docs/a.md")]
    [InlineData("git diff HEAD~1 HEAD; git diff HEAD~2 -- docs; git diff --stat HEAD~2")]
    [InlineData("git show --name-status renamed")]
    public void Git_prints_other_files_beside_a_secret_one(string command) => Allowed(command).ShouldBeTrue();

    [Fact]
    public void A_path_with_a_colon_out_of_the_folder_asks()
    {
        if (OperatingSystem.IsWindows()) return; // no such names there
        Put(_base, "a:b", "x");
        Allowed("git diff ../a:b ../a:b").ShouldBeFalse();
    }

    [Fact]
    public void A_search_that_reads_no_secret_file_passes_beside_one() => Allowed("grep -rn --include=*.cs class src docs").ShouldBeTrue();

    [Fact]
    public void A_submodules_pointer_is_no_secret_but_a_git_folder_is()
    {
        Put(_work, "src/Client/.git", "gitdir: ../../x");
        Allowed("grep -rn class src").ShouldBeTrue();
        Put(_work, "src/Other/.git/config", "[remote]");
        Allowed("grep -rn class src").ShouldBeFalse();
    }

    [Theory]
    [InlineData("sed -i 1d docs/a.md")]
    [InlineData("sed -n -i 1p docs/a.md")]
    [InlineData("sed -ni 1p docs/a.md")]
    [InlineData("sed 1p docs/a.md")]
    [InlineData("sed -n '1w x' docs/a.md")]
    [InlineData("sed -n '1e touch x' docs/a.md")]
    [InlineData("sed -n 's/a/b/w x' docs/a.md")]
    [InlineData("sed -n 1p -f docs/a.md")]
    [InlineData("sed -n 1p -e '1w x' docs/a.md")]
    [InlineData("sort -o x docs/a.md")]
    [InlineData("sort -ro x docs/a.md")]
    [InlineData("sort --output=x docs/a.md")]
    [InlineData("sort --compress-program=touch docs/a.md")]
    [InlineData("uniq docs/a.md x")]
    [InlineData("find . -exec touch x")]
    [InlineData("find . -delete")]
    [InlineData("tail -f docs/a.md")]
    [InlineData("wc --files0-from=docs/a.md")]
    [InlineData("FOO=1 cat docs/a.md")]
    [InlineData("cat docs/a.md &")]
    [InlineData("cat < docs/a.md")]
    [InlineData("cat <<X\nX")]
    [InlineData("cat docs/{a,b}.md")]
    [InlineData("cat $HOME/x")]
    [InlineData("cat \"$HOME/x\"")]
    [InlineData("echo \"`touch x`\"")]
    [InlineData("(cat docs/a.md)")]
    [InlineData("! cat docs/a.md")]
    [InlineData("cat docs/a.md 2> x")]
    [InlineData("cat 'docs/a.md")]
    [InlineData("cat docs/a.md; ; cat docs/a.md")]
    [InlineData("cat docs/a.md | ")]
    [InlineData("cat docs/a.md # x\ntouch x")]
    [InlineData("cat \\\ndocs/a.md")]
    [InlineData("cd -")]
    [InlineData("cd")]
    [InlineData("")]
    [InlineData("xargs cat")]
    [InlineData("awk 1 docs/a.md")]
    [InlineData("git -c core.pager=x log")]
    [InlineData("git --exec-path=x log")]
    [InlineData("git log --output=x")]
    [InlineData("git diff --output x")]
    [InlineData("git diff --outp=x")]
    [InlineData("git diff --ext-diff")]
    [InlineData("git show --textconv HEAD")]
    [InlineData("git diff --no-index docs/a.md docs/b.md")]
    [InlineData("git grep -O x")]
    [InlineData("git grep -Otouch x")]
    [InlineData("git grep --open-files-in-pager=touch x")]
    [InlineData("git grep --no-index x")]
    [InlineData("git grep --untracked x")]
    [InlineData("git fetch")]
    [InlineData("git fetch origin --upload-pack=x")]
    [InlineData("git fetch origin main:main")]
    [InlineData("git fetch https://example.com/x main")]
    [InlineData("git fetch --prune origin")]
    [InlineData("git ls-remote --upload-pack=x origin")]
    [InlineData("git ls-remote https://example.com/x")]
    [InlineData("git ls-remote")]
    [InlineData("git branch x")]
    [InlineData("git branch -r x")]
    [InlineData("git branch -D x")]
    [InlineData("git branch --list -D x")]
    [InlineData("git worktree add ../x")]
    [InlineData("git worktree prune")]
    [InlineData("git submodule update")]
    [InlineData("git submodule foreach touch x")]
    [InlineData("git submodule")]
    [InlineData("git checkout main")]
    [InlineData("git")]
    public void Every_trap_asks(string command) => Allowed(command).ShouldBeFalse();

    [Theory]
    [InlineData("cat docs/*.md | sort -rn -k2 | uniq -c | head -5")]
    [InlineData("cat -n docs/a.md 2>/dev/null; ls -la docs 2>&1 | tail -n 3")]
    [InlineData("pwd; wc -l docs/a.md docs/b.md")]
    [InlineData("sed -n '1,5p;9p' docs/a.md")]
    [InlineData("sed -n -e 1,5p -e '$p' docs/a.md")]
    [InlineData("grep -n \"end$\" docs/a.md || echo 'no $(match) here'")]
    [InlineData("git log --oneline -5 origin/main -- src")]
    [InlineData("git log -n 3 --format='%h %s' HEAD~3..HEAD")]
    [InlineData("git show --stat HEAD")]
    [InlineData("git show origin/main:src/Core/Core.cs | sed -n 1,20p")]
    [InlineData("git diff --cached --name-only; git diff origin/main...HEAD -U3 -- docs/a.md")]
    [InlineData("git ls-remote origin main")]
    [InlineData("git rev-parse --short HEAD")]
    [InlineData("git branch --list 'agent/*'; git branch --show-current; git branch -r --contains HEAD")]
    [InlineData("git -C {own} fetch origin main && git -C {own} log --oneline -3")]
    [InlineData("git ls-files docs\ngit status --porcelain")]
    [InlineData("cd docs && cat a.md\n")]
    public void Plain_reading_passes(string command) => Allowed(command).ShouldBeTrue();

    [Fact]
    public void After_a_cd_that_may_not_have_run_every_place_counts()
    {
        Put(_work, "src/docs/a.md", "a");
        Allowed("git status && cd src; cat docs/a.md").ShouldBeTrue(); // there in both places
        Allowed("git status && cd src; cat Core/Core.cs").ShouldBeFalse(); // only in one of them
    }

    [Fact]
    public void A_link_out_of_the_folder_asks()
    {
        if (OperatingSystem.IsWindows()) return; // links need a right there
        File.CreateSymbolicLink(Path.Combine(_work, "docs", "out.md"), Path.Combine(_main, "docs", "a.md"));
        Directory.CreateSymbolicLink(Path.Combine(_work, "far"), Path.Combine(_main, "src"));
        Allowed("cat docs/out.md").ShouldBeFalse();
        Allowed("cat far/../docs/a.md").ShouldBeFalse();
        Allowed("cd far; cat Core/Core.cs").ShouldBeFalse();
    }

    [Fact]
    public void Without_the_switch_or_the_yes_everything_asks()
    {
        const string command = "cat docs/a.md";
        Allowed(command).ShouldBeTrue();
        _cfg.WorkRulesFingerprint = null; // taken back
        Allowed(command).ShouldBeFalse();
        _cfg.WorkRulesFingerprint = WorkRules.Fingerprint(["npm ci"]); // the yes was for the list without the switch
        Allowed(command).ShouldBeFalse();
        _cfg.WorkRulesCommands = ["npm ci"];
        Allowed(command).ShouldBeFalse();
        _cfg.WorkRulesCommands = [];
        _cfg.WorkRulesFingerprint = null;
        _cfg.HeadlessPermissionsApproved = true; // the terminal's yes is for the standard list only
        _cfg.HeadlessPermissionsListHash = HeadlessPermissions.ListHash();
        Allowed(command).ShouldBeFalse();
    }

    [Fact]
    public void An_agent_without_a_folder_here_gets_nothing() => Make().Allows("somebody-else", "git status").ShouldBeFalse();

    [Fact]
    public void What_passed_is_in_the_clients_log()
    {
        Allowed("cat docs/a.md").ShouldBeTrue();
        Allowed("touch x").ShouldBeFalse();
        _log.Snapshot().Where(e => e.Agent == Handle).ShouldHaveSingleItem().Message.ShouldContain("cat docs/a.md");
    }

    // ---- the project's file and the list a person sees

    [Fact]
    public void The_projects_file_switches_reading_on_and_the_list_says_so()
    {
        var commands = ProjectCommands.Parse("""{"version":1,"reading":true,"commands":["npm ci"]}""");
        commands.ShouldBe(["npm ci", ProjectCommands.Reading]);
        ProjectCommands.Parse("""{"version":1,"reading":"yes","commands":["npm ci"]}""").ShouldBe(["npm ci"]);
        ProjectCommands.Refusal(ProjectCommands.Reading).ShouldNotBeNull("a command of the file can't pose as the switch");
        WorkRules.Fingerprint(commands).ShouldNotBe(WorkRules.Fingerprint(["npm ci"]), "the switch needs a yes of its own");
        WorkRules.Allow(commands).ShouldBe(WorkRules.Allow(["npm ci"]), "it is no rule in the agent's settings");
        var files = WorkRules.Groups(commands).Single(g => g.Key == "files").Commands;
        foreach (var line in ProjectCommands.ReadingLines) files.ShouldContain(line);
        ProjectCommands.ReadingLines.ShouldAllBe(l => l.Length <= 200);
        WorkRules.Groups(["npm ci"]).Single(g => g.Key == "files").Commands.ShouldNotContain(ProjectCommands.ReadingLines[0]);
    }

    [Theory]
    [InlineData("bash .github/scripts/gate-lock.sh status", true)]
    [InlineData("bash .github/scripts/gate-lock.sh report *", true)]
    [InlineData("bash .github/scripts/gate-lock.sh wait *", true)]
    [InlineData("bash .github/scripts/gate-lock.sh release *", true)]
    [InlineData("bash .github/scripts/gate-lock.sh run *", false)]
    [InlineData("bash .github/scripts/gate-lock.sh *", false)]
    [InlineData("bash .github/scripts/gate-lock.sh compile *", false)]
    [InlineData("bash .github/scripts/gate-lock.sh status run", false)]
    [InlineData("bash ../gate-lock.sh status", false)]
    [InlineData("node .github/scripts/gate-lock.sh status", false)]
    public void Only_the_four_asking_parts_of_the_test_queue_can_be_listed(string command, bool listed) =>
        (ProjectCommands.Refusal(command) is null).ShouldBe(listed);

    [Fact]
    public void A_listed_queue_part_never_lets_a_run_through()
    {
        string[] commands = ["bash .github/scripts/gate-lock.sh wait *", "bash .github/scripts/gate-lock.sh status", "bash .github/scripts/card-gate.sh *"];
        bool Permits(string c) => HeadlessPermissions.Permits(WorkRules.Allow(commands), HeadlessPermissions.AllDenies(), "Bash", c);
        Permits("bash .github/scripts/gate-lock.sh wait x").ShouldBeTrue();
        Permits("bash .github/scripts/card-gate.sh --show").ShouldBeTrue();
        Permits("bash .github/scripts/gate-lock.sh run x -- touch y").ShouldBeFalse();
    }

    // ---- the way of a request

    private async Task<(string Answer, int BoardCalls)> SendAsync(string arguments)
    {
        var calls = 0;
        var tokens = new LocalTokenRegistry();
        var config = new ConfigStore(null, _cfg);
        var proxy = new McpProxy(new HttpClient(new Board(() => calls++)), config, tokens, new FakeAgentTokens(), new LoopDetector(), _log, reading: Make());
        var token = tokens.Issue(new AgentBinding("CB", Handle, Guid.NewGuid(), Guid.NewGuid()));
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Headers.Authorization = $"Bearer {token}";
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
            $$$"""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"approval_request","arguments":{{{arguments}}}}}"""));
        ctx.Response.Body = new MemoryStream();
        await proxy.HandleAsync(ctx);
        return (Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray()), calls);
    }

    private sealed class Board(Action called) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            called();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":7,"result":{"from":"board"}}""", Encoding.UTF8, "application/json"),
            });
        }
    }

    [Fact]
    public async Task The_client_answers_a_reading_request_and_the_board_never_sees_it()
    {
        var (answer, calls) = await SendAsync("""{"tool_name":"Bash","input":{"command":"cat docs/a.md","description":"Read"},"tool_use_id":"t1"}""");
        calls.ShouldBe(0);
        using var doc = JsonDocument.Parse(answer);
        doc.RootElement.GetProperty("id").GetInt32().ShouldBe(7);
        var said = doc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        using var decision = JsonDocument.Parse(said);
        decision.RootElement.GetProperty("behavior").GetString().ShouldBe("allow");
        decision.RootElement.GetProperty("updatedInput").GetProperty("command").GetString().ShouldBe("cat docs/a.md");
    }

    [Theory]
    [InlineData("""{"tool_name":"Bash","input":{"command":"touch x"}}""")]
    [InlineData("""{"tool_name":"PowerShell","input":{"command":"cat docs/a.md"}}""")]
    [InlineData("""{"tool_name":"Edit","input":{"command":"cat docs/a.md"}}""")]
    [InlineData("""{"tool_name":"Bash","input":{"command":"cat docs/a.md","dangerouslyDisableSandbox":true}}""")]
    [InlineData("""{"tool_name":"Bash","kind":"plan","input":{"command":"cat docs/a.md"}}""")]
    [InlineData("""{"tool_name":"Bash","input":{"command":7}}""")]
    [InlineData("""{"tool_name":"Bash"}""")]
    public async Task Any_other_request_goes_to_the_board(string arguments)
    {
        var (answer, calls) = await SendAsync(arguments);
        calls.ShouldBe(1);
        answer.ShouldContain("board");
    }

    /// <summary>
    /// Costs tokens: <c>COORD_CLI_SPIKE=1 dotnet test --filter ReadingCommandsTests</c>. The real Claude Code asks for #672's
    /// shape because of the folder's Read refusals; the client answers it. The same with a file written goes to the board.
    /// </summary>
    [Fact]
    public async Task The_real_claude_code_reads_without_the_board_and_writes_only_with_it()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("COORD_CLI_SPIKE") == "1", "spike: set COORD_CLI_SPIKE=1 to start the real CLI (it costs tokens)");
        var exe = CommandResolver.TryFind("claude");
        Assert.SkipWhen(exe is null, "claude is not installed on this host");
        const string reads = "cd src/Core; sed -n 1,2p Core.cs; echo ------; sed -n 1,2p Domain/Entities.cs";
        const string writes = "cd src/Core; sed -n 1,2p Core.cs > out.txt";
        var reading = Make();
        var here = new ConcurrentQueue<string>();
        var board = new ConcurrentQueue<string>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.MapGet("/mcp", () => Results.StatusCode(405));
        app.MapPost("/mcp", async (HttpContext http) =>
        {
            using var buffer = new MemoryStream();
            await http.Request.Body.CopyToAsync(buffer);
            var req = JsonNode.Parse(buffer.ToArray())!;
            if (req["id"]?.DeepClone() is not { } id) return Results.StatusCode(202);
            var asked = req["params"]?["arguments"]?["input"]?["command"]?.GetValue<string>();
            if (asked is not null && reading.Answer(Handle, buffer.ToArray()) is { } answer)
            {
                here.Enqueue(asked);
                return Results.Bytes(answer, "application/json");
            }

            if (asked is not null) board.Enqueue(asked);
            JsonNode result = req["method"]!.GetValue<string>() switch
            {
                "initialize" => JsonNode.Parse("""{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"coordboard","version":"1"}}""")!,
                "tools/list" => JsonNode.Parse("""{"tools":[{"name":"approval_request","description":"asks","inputSchema":{"type":"object","properties":{"tool_name":{"type":"string"},"input":{"type":"object"},"tool_use_id":{"type":"string"}}}}]}""")!,
                "tools/call" => JsonNode.Parse("""{"content":[{"type":"text","text":"{\"behavior\":\"deny\",\"message\":\"the board said no\"}"}]}""")!,
                _ => new JsonObject(),
            };
            return Results.Text(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString(), "application/json");
        });
        await app.StartAsync();

        var prompt = $"Run these two commands with the Bash tool, exactly as written, one call each, in this order. Run the second one also when the first fails. Do nothing else.\n1. {reads}\n2. {writes}";
        var spec = new TemplateAdapter("claude-code", DefaultAdapters.All["claude-code"]).Build(new RunContext(Handle, "CB",
            Environment.GetEnvironmentVariable("COORD_CLI_SPIKE_MODEL"), Guid.NewGuid(), true, prompt, _work, "spike-token", app.Urls.First() + "/mcp", IsSupervised: true));
        var start = new ProcessStartInfo(exe!) { WorkingDirectory = _work, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in spec.Args) start.ArgumentList.Add(arg);
        foreach (var (k, v) in spec.Env) start.Environment[k] = v;
        using var claude = Process.Start(start).ShouldNotBeNull();
        await claude.StandardInput.WriteAsync(spec.StdIn);
        claude.StandardInput.Close();
        var output = claude.StandardOutput.ReadToEndAsync();
        var errors = claude.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            await claude.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            claude.Kill(entireProcessTree: true);
            throw new Xunit.Sdk.XunitException($"claude did not finish within 3 minutes: {await errors}");
        }

        var said = await output;
        here.ShouldHaveSingleItem(said + await errors).ShouldBe(reads);
        board.ShouldHaveSingleItem().ShouldBe(writes);
        said.ShouldContain("class E;", Case.Sensitive, "the reading command ran");
        File.Exists(Path.Combine(_work, "src/Core/out.txt")).ShouldBeFalse();
    }

    // ---- the folders a person names

    [Fact]
    public async Task Only_a_person_at_a_terminal_names_a_folder_for_reading()
    {
        var store = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "CB" });
        using var output = new StringWriter();
        async Task<int> Run(bool redirected, string answer, params string[] rest)
        {
            using var input = new StringReader(answer);
            return await HeadlessRulesCommand.ExecuteAsync(rest, store, output, output, redirected, input);
        }

        (await Run(true, "yes", "read-folder", _client)).ShouldBe(2);
        (await Run(false, "no", "read-folder", _client)).ShouldBe(1);
        (await Run(false, "yes", "read-folder", Path.Combine(_base, "missing"))).ShouldBe(2);
        store.Current.WorkRulesReadFolders.ShouldBeEmpty();
        (await Run(false, "yes", "read-folder", _client)).ShouldBe(0);
        store.Current.WorkRulesReadFolders.ShouldHaveSingleItem();
        (await Run(false, "", "show")).ShouldBe(0);
        output.ToString().ShouldContain(store.Current.WorkRulesReadFolders[0]);
        (await Run(false, "yes", "read-folder", _client, "--remove")).ShouldBe(0);
        store.Current.WorkRulesReadFolders.ShouldBeEmpty();
    }

    // ---- the yes to a project's list, typed on the computer

    private sealed class ProjectFile(string? text) : IGitCommands
    {
        public string? Run(string dir, params string[] args) => args is ["show", "origin/main:.coordboard/agent-commands.json"] ? text : null;
    }

    [Fact]
    public async Task The_yes_to_a_projects_list_is_typed_on_the_computer_and_counts_for_what_was_shown()
    {
        _cfg.WorkRulesFingerprint = null;
        _cfg.WorkRulesCommands = [];
        var store = new ConfigStore(null, _cfg);
        var git = new ProjectFile("""{"version":1,"reading":true,"commands":["bash .github/scripts/card-gate.sh *","git push origin main"]}""");
        using var output = new StringWriter();
        async Task<int> Run(bool redirected, string answer, params string[] rest)
        {
            using var input = new StringReader(answer);
            return await HeadlessRulesCommand.ExecuteAsync(rest, store, output, output, redirected, input, git: git);
        }

        (await Run(true, "yes", "approve-project")).ShouldBe(2);
        (await Run(false, "no", "approve-project")).ShouldBe(1);
        (await Run(false, "yes", "approve-project", "--project", "OTHER")).ShouldBe(2);
        WorkRules.ReadingAllowed(store.Current).ShouldBeFalse();
        File.Exists(Path.Combine(_work, ".claude", "settings.local.json")).ShouldBeFalse();

        (await Run(false, "yes", "approve-project")).ShouldBe(0);

        WorkRules.ReadingAllowed(store.Current).ShouldBeTrue();
        store.Current.WorkRulesCommands.ShouldBe(["bash .github/scripts/card-gate.sh *", ProjectCommands.Reading]);
        var shown = output.ToString();
        foreach (var line in ProjectCommands.ReadingLines.Append("bash .github/scripts/card-gate.sh *")) shown.ShouldContain(line);
        var settings = File.ReadAllText(Path.Combine(_work, ".claude", "settings.local.json"));
        settings.ShouldContain("Bash(bash .github/scripts/card-gate.sh *)");
        settings.ShouldNotContain(ProjectCommands.Reading);
        new ReadingCommands(store, new Worktrees(this), _log, claudeHome: Path.Combine(_base, "home")).Allows(Handle, "cat docs/a.md").ShouldBeTrue();

        (await Run(false, "", "revoke")).ShouldBe(0);
        WorkRules.ReadingAllowed(store.Current).ShouldBeFalse();
    }

    [Fact]
    public async Task A_second_projects_yes_is_its_own()
    {
        _cfg.WorkRulesFingerprint = null;
        _cfg.WorkRulesCommands = [];
        _cfg.Projects.Add(new EnrolmentConfig
        {
            Server = "https://board.test", Project = "TWO", Agents = { ["claude-two"] = new AgentLocalConfig { App = "claude-code", WorkDir = _own } },
        });
        var store = new ConfigStore(null, _cfg);
        var git = new ProjectFile("""{"version":1,"reading":true,"commands":[]}""");
        using var none = new StringReader("yes");
        (await HeadlessRulesCommand.ExecuteAsync(["approve-project"], store, TextWriter.Null, TextWriter.Null, false, none, git: git)).ShouldBe(2, "two projects: it must be named");
        using var yes = new StringReader("yes");
        (await HeadlessRulesCommand.ExecuteAsync(["approve-project", "--project", "TWO"], store, TextWriter.Null, TextWriter.Null, false, yes, git: git)).ShouldBe(0);
        WorkRules.ReadingAllowed(store.Current).ShouldBeFalse();
        WorkRules.ReadingAllowed(ConfigStore.Compose(store.Current, store.Current.Projects[0].Key).ShouldNotBeNull()).ShouldBeTrue();
        File.Exists(Path.Combine(_own, ".claude", "settings.local.json")).ShouldBeTrue();
    }
}
