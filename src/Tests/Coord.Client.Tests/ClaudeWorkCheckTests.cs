using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2497: the client tells the board whether a Claude Code agent it starts may change files: from the permission rules
/// before a run, and from a refusal during one.
/// </summary>
public sealed class ClaudeWorkCheckTests : IDisposable
{
    private const string Agent = "claude-web-1";
    private static readonly IReadOnlyList<string> Args = DefaultAdapters.All["claude-code"].FreshArgs;
    private readonly string _tmp = Directory.CreateTempSubdirectory("cb2497-").FullName;
    private readonly string _home;
    private readonly string _folder;
    private readonly ClaudeWorkCheck _check;

    public ClaudeWorkCheckTests()
    {
        _home = Directory.CreateDirectory(Path.Combine(_tmp, "home")).FullName;
        _folder = Directory.CreateDirectory(Path.Combine(_tmp, "work")).FullName;
        _check = new ClaudeWorkCheck(_home);
    }

    public void Dispose()
    {
        // Git makes its object files read-only, and Windows does not delete a read-only file.
        foreach (var file in Directory.EnumerateFiles(_tmp, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_tmp, recursive: true);
    }

    private (bool? CanWork, string? Reason) Check(params string[] args) => _check.Check(Agent, _folder, [.. Args, .. args]);

    private static void Put(string root, string file, string json)
    {
        Directory.CreateDirectory(Path.Combine(root, ".claude"));
        File.WriteAllText(Path.Combine(root, ".claude", file), json);
    }

    private static string Perms(string[]? allow = null, string[]? deny = null, string[]? ask = null, string? mode = null) =>
        JsonSerializer.Serialize(new { permissions = new { allow = allow ?? [], deny = deny ?? [], ask = ask ?? [], defaultMode = mode ?? "default" } });

    private static WorkToolOutcome Call(string tool, string target, bool refused = true) => new(ClaudeWorkCheck.KindOf(tool, target), tool, target, refused);

    // ---- TC1: rules before a run

    [Fact]
    public async Task A_linked_folder_and_one_with_the_worktree_rules_can_not_work()
    {
        Put(_folder, "settings.local.json", AgentLink.ClaudeEnableServer(null)); // as the link step leaves it
        Check().ShouldBe((false, "Claude Code may not edit or create files (no allow rule for Edit)"));

        await WorktreeGuard.InstallDenyListsAsync(_folder);
        Check().CanWork.ShouldBe(false, "its rules allow build and git commands only");
    }

    [Theory]
    [InlineData("Edit")]
    [InlineData("Edit(*)")]
    [InlineData("Edit(/**)")]
    [InlineData("Edit(src/**)")]
    public void An_edit_rule_in_any_of_the_three_files_is_enough(string rule)
    {
        foreach (var (root, file) in new[] { (_folder, "settings.json"), (_folder, "settings.local.json"), (_home, "settings.json") })
        {
            Put(root, file, Perms(allow: ["Bash(git add:*)", rule]));
            Check().ShouldBe((true, null), file);
            File.Delete(Path.Combine(root, ".claude", file));
            Check().CanWork.ShouldBe(false);
        }
    }

    [Fact]
    public void Creating_alone_and_rules_for_another_folder_are_not_enough()
    {
        Put(_folder, "settings.json", Perms(allow: ["Write"]));
        Check().Reason.ShouldBe("Claude Code may create files but not edit them (no allow rule for Edit)");
        Put(_folder, "settings.json", Perms(allow: ["Edit(//somewhere/else/**)"]));
        Check().CanWork.ShouldBe(false);
        Put(_folder, "settings.json", Perms(allow: [$"Edit(/{_folder.Replace('\\', '/')}/**)"]));
        Check().CanWork.ShouldBe(true);
    }

    [Theory]
    [InlineData("Edit")]
    [InlineData("Write(**)")]
    public void A_deny_or_ask_rule_in_another_file_wins_over_the_allow_rule(string rule)
    {
        Put(_folder, "settings.json", Perms(allow: ["Edit", "Write"]));
        Put(_home, "settings.json", Perms(deny: [rule]));
        Check().ShouldBe((false, $"a deny rule ({rule}) in the user's Claude settings.json forbids changing files"));
        Put(_home, "settings.json", Perms(ask: [rule]));
        Check().Reason.ShouldBe($"a rule ({rule}) in the user's Claude settings.json asks a person before every change");
        Put(_home, "settings.json", Perms(deny: ["Edit(secrets/**)", "Bash(git push:*)"]));
        Check().CanWork.ShouldBe(true, "a rule for a part doesn't take the work away");
    }

    [Fact]
    public void A_mode_that_accepts_edits_needs_no_rule_wherever_it_is_set()
    {
        Check("--permission-mode", "acceptEdits").CanWork.ShouldBe(true);
        Check("--dangerously-skip-permissions").CanWork.ShouldBe(true);
        Check("--allowedTools", "Bash(git add:*) Edit").CanWork.ShouldBe(true);
        Check("--allowedTools", "Read", "Edit", "Write", "--verbose").CanWork.ShouldBe(true, "several values after one option");
        Check("--allowedTools", "Read", "--verbose", "Edit").CanWork.ShouldBe(false, "a value ends at the next option");
        Check("--allowedTools", "Edit", "--disallowedTools", "Bash", "Write").CanWork.ShouldBe(false);
        _check.Check(Agent, _folder, Args, acpMode: "acceptEdits").CanWork.ShouldBe(true);
        Put(_folder, "settings.json", Perms(mode: "acceptEdits"));
        Check().CanWork.ShouldBe(true);
        Put(_folder, "settings.json", Perms(mode: "bypassPermissions"));
        Check().CanWork.ShouldBe(false, "Claude Code ignores this mode in a project's settings");
        Put(_folder, "settings.json", Perms(allow: ["Edit"], mode: "plan"));
        Check().Reason.ShouldBe("its permission mode is plan, which doesn't change files");
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[]")]
    public void A_file_that_can_not_be_read_says_so(string text)
    {
        Put(_home, "settings.json", Perms(allow: ["Edit"]));
        Put(_folder, "settings.local.json", text);
        Check().CanWork.ShouldBe(false);
        Check().Reason.ShouldStartWith(".claude/settings.local.json can't be read (");
    }

    [Fact]
    public void The_check_writes_nothing_and_a_run_in_a_worktree_is_judged_by_its_own_rules()
    {
        Put(_folder, "settings.json", Perms(allow: ["Edit"]));
        var before = Directory.EnumerateFileSystemEntries(_tmp, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
        var worktree = Path.Combine(_tmp, "tree");
        Directory.CreateDirectory(worktree);
        _check.RunStarts(Agent, worktree);
        Check().CanWork.ShouldBe(false);
        Directory.Delete(worktree);
        Check().CanWork.ShouldBe(true, "the worktree is gone: the agent's own folder counts again");
        Directory.EnumerateFileSystemEntries(_tmp, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ShouldBe(before);
        _check.Check(Agent, null, Args).ShouldBe((null, null));
    }

    private static void Git(string dir, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.ShouldBe(0, error);
    }

    [Fact]
    public void A_real_git_worktree_also_has_the_main_checkouts_local_rules()
    {
        Git(_folder, "init", "-q");
        Git(_folder, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", "x");
        var tree = Path.Combine(_tmp, "tree");
        Git(_folder, "worktree", "add", "-q", tree);
        (bool? CanWork, string? Reason) InTree() => _check.Check(Agent, tree, Args);
        InTree().CanWork.ShouldBe(false);

        Put(_folder, "settings.json", Perms(allow: ["Edit"]));
        InTree().CanWork.ShouldBe(false, "Claude Code reads only the main checkout's local file");
        Put(_folder, "settings.local.json", Perms(allow: ["Edit", "Write"]));
        Put(tree, "settings.local.json", Perms(allow: ["Bash(git add:*)"]));
        InTree().ShouldBe((true, null));

        _check.Saw(Agent, tree, Call("Bash", "git commit -m x")).ShouldBeTrue();
        InTree().CanWork.ShouldBe(false);
        Put(_folder, "settings.local.json", Perms(allow: ["Edit", "Write", "Bash(git commit:*)"]));
        InTree().CanWork.ShouldBe(true, "a rule added in the main checkout makes it ready again");

        Put(tree, "settings.local.json", Perms(allow: ["Edit", "Write"]));
        Put(_folder, "settings.local.json", Perms(deny: ["Write"]));
        InTree().Reason.ShouldBe("a deny rule (Write) in the main checkout's .claude/settings.local.json forbids changing files");
        Put(_folder, "settings.local.json", Perms(ask: ["Write"]));
        InTree().CanWork.ShouldBe(false);
        ClaudeWorkCheck.MainCheckout(_folder).ShouldBeNull("the main checkout itself is no worktree");
    }

    [Fact]
    public void A_worktree_of_a_bare_repository_has_no_main_checkout()
    {
        Git(_folder, "init", "-q");
        Git(_folder, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", "x");
        var bare = Path.Combine(_tmp, "mirror.git");
        Git(_tmp, "clone", "-q", "--bare", _folder, bare);
        var tree = Path.Combine(_tmp, "tree");
        Git(bare, "worktree", "add", "-q", tree);
        ClaudeWorkCheck.MainCheckout(tree).ShouldBeNull();
    }

    // ---- TC2 and TC3: a refusal, and ready again

    [Fact]
    public void A_refusal_holds_until_the_rules_change_or_the_same_kind_of_call_goes_through()
    {
        Put(_folder, "settings.json", Perms(allow: ["Edit"]));
        Check().CanWork.ShouldBe(true);

        _check.Saw(Agent, _folder, Call("Bash", "cd src && git commit -m \"x\" --token=abc123secret")).ShouldBeTrue();
        var (can, why) = Check();
        can.ShouldBe(false);
        why.ShouldStartWith("Claude Code refused Bash (cd src && git commit -m \"x\"");
        why.ShouldNotContain("abc123secret");
        Check().CanWork.ShouldBe(false, "nothing changed");

        Put(_folder, "settings.json", Perms(allow: ["Edit", "Bash(git commit:*)"]));
        Check().ShouldBe((true, null), "changed rules, no restart");

        _check.Saw(Agent, _folder, Call("Bash", "git add .")).ShouldBeTrue();
        _check.Saw(Agent, _folder, Call("Edit", "a.cs", refused: false));
        Check().CanWork.ShouldBe(false, "an edit says nothing about git");
        _check.Saw(Agent, _folder, Call("Bash", "git add -A", refused: false));
        Check().CanWork.ShouldBe(true);

        _check.Saw(Agent, _folder, Call("Bash", "git add " + new string('x', 900)));
        Check().Reason!.Length.ShouldBeLessThanOrEqualTo(ClaudeWorkCheck.MaxReason);
    }

    [Fact]
    public void Other_commands_and_files_outside_the_work_folder_do_not_stop_it()
    {
        Put(_folder, "settings.json", Perms(allow: ["Edit"]));
        foreach (var call in new[] { Call("Bash", "curl https://x.test"), Call("Bash", "echo git commit"), Call("Bash", "git status"), Call("WebFetch", "https://x.test"),
            Call("Write", Path.Combine(_tmp, "elsewhere", "a.txt")), Call("Edit", Path.Combine(_folder, ".claude", "settings.json")), Call("Edit", "../x.txt") })
            _check.Saw(Agent, _folder, call).ShouldBeFalse(call.Target);
        Check().CanWork.ShouldBe(true);
        _check.Saw(Agent, _folder, Call("Write", Path.Combine(_folder, "src", "a.txt"))).ShouldBeTrue();
        Check().CanWork.ShouldBe(false);
        _check.Saw(Agent, _folder, Call("Write", Path.Combine(_tmp, "elsewhere", "a.txt"), refused: false));
        Check().CanWork.ShouldBe(false, "a file elsewhere doesn't show that it can do its own work");
        _check.Saw(Agent, _folder, Call("Write", Path.Combine(_folder, "src", "b.txt"), refused: false));
        Check().CanWork.ShouldBe(true);
    }

    private static List<WorkToolOutcome> Parse(params string[] lines)
    {
        var usage = new RunUsage();
        foreach (var line in lines) OutputParsers.ParseClaudeStreamJson(line, usage);
        return [.. usage.WorkOutcomes];
    }

    private static string Use(string id, string command) =>
        JsonSerializer.Serialize(new { type = "assistant", message = new { content = new[] { new { type = "tool_use", id, name = "Bash", input = new { command } } } } });

    private static string Result(string id, string content, bool error) =>
        JsonSerializer.Serialize(new { type = "user", message = new { content = new[] { new { type = "tool_result", tool_use_id = id, content, is_error = error } } } });

    private static string SourceFolder([System.Runtime.CompilerServices.CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;

    [Fact]
    public void Recorded_claude_output_names_the_refused_file_once()
    {
        var lines = File.ReadAllLines(Path.Combine(SourceFolder(), "Fixtures", "claude-code", "permission-denied.ndjson"));
        Parse(lines).ShouldBe([new WorkToolOutcome(WorkToolKind.Edit, "Write", @"<repo>\denied.txt", true)]);
    }

    [Fact]
    public void A_deny_rule_a_persons_answer_and_a_failed_command_are_no_missing_rule()
    {
        Parse(Use("1", "git push"), Result("1", "Permission to use Bash with command git push has been denied.", true)).ShouldBeEmpty();
        Parse(Use("2", "git commit -m x"), Result("2", "Refused by a person on the board: not now", true)).ShouldBeEmpty();
        Parse(Use("3", "git commit -m x"), Result("3", "hook: this change requires approval", true)).ShouldBeEmpty();
        Parse(Use("4", "git commit -m x"), Result("4", "This command requires approval", true)).ShouldBe([new WorkToolOutcome(WorkToolKind.GitCommit, "Bash", "git commit -m x", true)]);
        Parse(Use("5", "git -C src commit -m x"), Result("5", "[main 1] x", false)).ShouldBe([new WorkToolOutcome(WorkToolKind.GitCommit, "Bash", "git -C src commit -m x", false)]);
    }

    /// <summary>CB-2685: a refusal names the part it refused; only that part decides whether the agent can't work.</summary>
    [Fact]
    public void A_refusal_that_names_another_part_of_the_line_is_no_git_refusal()
    {
        const string Named = "This Bash command contains multiple operations. The following part requires approval: gh pr list -R amro93/coordboard-client";
        Parse(Use("1", "git commit --dry-run; gh pr list -R amro93/coordboard-client"), Result("1", Named, true)).ShouldBeEmpty();
        Parse(Use("2", "mkdir out && git commit -m x"), Result("2", "This Bash command contains multiple operations. The following part requires approval: mkdir out", true)).ShouldBeEmpty();
        Parse(Use("3", "git commit --dry-run; gh pr list -R x"), Result("3", "This Bash command contains multiple operations. The following part requires approval: git commit --dry-run", true))
            .ShouldBe([new WorkToolOutcome(WorkToolKind.GitCommit, "Bash", "git commit --dry-run; gh pr list -R x", true)]);
        Parse(Use("4", "git commit -m x; date"), Result("4", "This Bash command contains multiple operations. The following part requires approval: date", true)).ShouldBeEmpty();
        Parse(Use("5", "git add -A && date"), Result("5", "This Bash command contains multiple operations, and it requires approval", true))
            .ShouldBe([new WorkToolOutcome(WorkToolKind.GitCommit, "Bash", "git add -A && date", true)]);
        ClaudeWorkCheck.RefusedParts(Named).ShouldBe(["gh pr list -R amro93/coordboard-client"]);
        ClaudeWorkCheck.RefusedParts("This command requires approval").ShouldBeEmpty();
    }

    /// <summary>CB-2685: the plural wording ("parts require approval", comma-separated) names each part, and each is judged.</summary>
    [Fact]
    public void A_refusal_naming_several_parts_is_judged_part_by_part()
    {
        const string Plural = "This Bash command contains multiple operations. The following parts require approval: ";
        Parse(Use("1", "head -4 x; date"), Result("1", Plural + "head -4 x, date", true)).ShouldBeEmpty();
        Parse(Use("2", "mkdir out, date"), Result("2", Plural + "mkdir out, date", true)).ShouldBeEmpty();
        Parse(Use("3", "mkdir out && git commit -m x"), Result("3", Plural + "mkdir out, git commit -m x", true))
            .ShouldBe([new WorkToolOutcome(WorkToolKind.GitCommit, "Bash", "mkdir out && git commit -m x", true)]);
        Parse(Use("4", "head -4 x; git commit -m x"), Result("4", Plural + "head -4 x, git commit -m x", true))
            .ShouldBe([new WorkToolOutcome(WorkToolKind.GitCommit, "Bash", "head -4 x; git commit -m x", true)]);
        ClaudeWorkCheck.RefusedParts(Plural + "head -4 x, git commit -m x").ShouldBe(["head -4 x", "git commit -m x"]);
        ClaudeWorkCheck.IsMissingRule(Plural + "head -4 x, git commit -m x").ShouldBeTrue();
    }

    // ---- the report

    private sealed class NoBranch : IWorkspaceProbe
    {
        public WorkspaceFacts Probe(string dir) => new(false, null, null);

        public bool HasCommit(string dir, string hash) => false;

        public (string Branch, string Ref, string Head)? Trunk(string dir) => null;

        public bool IsOnTrunk(string dir, string hash, string trunkRef) => false;

        public string? Branch(string dir) => null;
    }

    [Fact]
    public async Task A_refused_edit_reaches_the_board_at_the_next_status_check_while_the_run_goes_on()
    {
        // CB-2304: the work is an edit and a commit (the report asks for both), so the folder allows both at first.
        Put(_folder, "settings.json", Perms(allow: ["Edit", "Bash(git commit*)"]));
        using var h = new HostHarness(cfg => cfg.Agents[Agent] = new AgentLocalConfig { WorkDir = _folder, Acp = "none" }, claudeHome: _home);
        h.AddAgent(Agent, app: "claude-code");
        var reports = new AgentReportBuilder(h.Host, h.Config, new NoBranch(), h.Clock, _ => null, _home);
        var pulse = new ClientStatusPulse(h.Host, reports, new ClientReporter(h.Api, h.Config, reports, h.Clock, h.Log), h.Clock, h.Log);
        reports.Build(h.Host.Find(Agent)!).CanWork.ShouldBe(true);

        var (_, process) = await h.StartRunAsync(Agent);
        await pulse.TickAsync(default);
        var file = Path.Combine(_folder, "a.txt");
        process.Emit(JsonSerializer.Serialize(new { type = "assistant", message = new { content = new[] { new { type = "tool_use", id = "t1", name = "Write", input = new { file_path = file } } } } }));
        process.Emit(JsonSerializer.Serialize(new { type = "system", subtype = "permission_denied", tool_name = "Write", tool_use_id = "t1", message = $"Claude requested permissions to write to {file}, but you haven't granted it yet." }));
        await HostHarness.Eventually(() => reports.Build(h.Host.Find(Agent)!).CanWork == false);

        (await pulse.TickAsync(default)).ShouldBeTrue("the change is sent at once");
        var report = reports.Build(h.Host.Find(Agent)!);
        report.CannotWorkReason.ShouldBe($"Claude Code refused Write ({file}), because no rule allows it; it {WorkRules.WaitsReason}");
        JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web)).ShouldContain("\"canWork\":false,\"cannotWorkReason\":\"");

        Put(_folder, "settings.json", Perms(allow: ["Edit", "Write", "Bash(git commit*)"]));
        (await pulse.TickAsync(default)).ShouldBeTrue("ready again without a restart");
        reports.Build(h.Host.Find(Agent)!).CanWork.ShouldBe(true);
        process.ExitWith(0);
    }

    [Fact]
    public void Another_app_and_a_session_a_person_opened_report_nothing()
    {
        using var h = new HostHarness(cfg =>
        {
            cfg.Agents["kilo-1"] = new AgentLocalConfig { WorkDir = _folder };
            cfg.Agents["claude-hand-1"] = new AgentLocalConfig { WorkDir = _folder, AttachedOnly = true };
        });
        h.AddAgent("kilo-1", app: "kilo-code");
        h.AddAgent("claude-hand-1", app: "claude-code");
        var reports = new AgentReportBuilder(h.Host, h.Config, new NoBranch(), h.Clock, _ => null, _home);
        foreach (var a in h.Host.Agents)
        {
            var r = reports.Build(a);
            (r.CanWork, r.CannotWorkReason).ShouldBe((null, null), a.Handle);
        }
    }
}
