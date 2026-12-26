using System.Runtime.Versioning;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>CB-1450: the project folder of a person who may have no repository: made, used as it is, or copied from the web.</summary>
public sealed class ProjectFolderTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "cb-folder-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ActivityLog _log = new(TimeProvider.System);
    private readonly GitCli _git = new();

    public ProjectFolderTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_temp, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // best effort
        }
    }

    private ProjectFolder Real() => new(new SystemProcessRunner(), _log);

    private string At(params string[] parts) => Path.Combine([_temp, .. parts]);

    private static readonly ClientConfig Config = new() { Project = "BIM" };

    [Theory]
    [InlineData("https://github.com/owner/project", "https://github.com/owner/project")]
    [InlineData("  git clone https://github.com/owner/project.git ", "https://github.com/owner/project.git")]
    [InlineData("git@github.com:owner/project.git", "git@github.com:owner/project.git")]
    [InlineData("ssh://git@git.example.test:2222/owner/project", "ssh://git@git.example.test:2222/owner/project")]
    public void A_web_address_is_taken_as_people_paste_it(string typed, string url) => ProjectFolder.CloneAddress(typed).ShouldBe(url);

    [Theory]
    [InlineData("")]
    [InlineData("my project")]
    [InlineData("https://github.com")]
    [InlineData("http://git.example.test/owner/project")]
    [InlineData("file:///etc")]
    [InlineData("/home/me/project")]
    [InlineData("C:\\Users\\me\\project")]
    [InlineData("ext::sh -c touch% /tmp/x")]
    [InlineData("--upload-pack=touch /tmp/x")]
    [InlineData("-oProxyCommand=x@host:owner/project")]
    [InlineData("ssh://-oProxyCommand=x/owner/project")]
    [InlineData("https://github.com/owner/project --config core.sshCommand=x")]
    public void An_address_that_is_no_web_project_is_refused(string typed) =>
        Should.Throw<InvalidOperationException>(() => ProjectFolder.CloneAddress(typed)).Message.ShouldContain("https://");

    [Theory]
    [InlineData("https://ada:hunter2@github.com/owner/project")]
    [InlineData("https://ghp_hunter2@github.com/owner/project")]
    [InlineData("ssh://ada:hunter2@github.com/owner/project")]
    public void An_address_with_a_password_is_refused_and_not_repeated(string typed)
    {
        var message = Should.Throw<InvalidOperationException>(() => ProjectFolder.CloneAddress(typed)).Message;
        message.ShouldContain("user name or password");
        message.ShouldNotContain("hunter2");
    }

    [Theory]
    [InlineData("fatal: Authentication failed for 'https://x'", "needs a sign-in")]
    [InlineData("fatal: could not read Username for 'https://github.com': terminal prompts disabled", "needs a sign-in")]
    [InlineData("fatal: unable to access 'https://x/': Could not resolve host: x", "could not reach")]
    [InlineData("remote: Repository not found.\nfatal: repository 'https://x/' not found", "There is no project at https://x/y/z")]
    [InlineData("fatal: something new", "could not be copied: fatal: something new")]
    [InlineData("Host key verification failed.\nfatal: Could not read from remote repository.\n\nPlease make sure you have the correct access rights\nand the repository exists.", "has not connected to https://x/y/z over ssh before")]
    [InlineData("fatal: Could not read from remote repository.\n\nPlease make sure you have the correct access rights\nand the repository exists.", "could not be copied: fatal: Could not read from remote repository.")]
    [InlineData("@ WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED! @\nHost key verification failed.\nfatal: Could not read from remote repository.", "does not show the same ssh key as last time")]
    [InlineData("ERROR: The project was moved.\nand some advice", "could not be copied: ERROR: The project was moved.")]
    [InlineData("a word without a mark", "could not be copied: a word without a mark")]
    [InlineData("fatal: unable to access 'https://x/': The requested URL returned error: 403", "needs a sign-in")]
    [InlineData("Cloning into 'shop-403'...\nremote: Repository not found.", "There is no project at https://x/y/z")]
    public void Gits_reasons_are_said_in_plain_words(string output, string says) =>
        ProjectFolder.CloneProblem("https://x/y/z", output).ShouldContain(says);

    [Fact]
    public void The_suggested_folder_is_one_no_other_agent_works_in()
    {
        ProjectFolder.Suggested(Config, _temp).ShouldBe(At("bim"));
        var cfg = new ClientConfig { Project = "BIM" };
        cfg.Agents["a"] = new AgentLocalConfig { WorkDir = At("bim") };
        cfg.Agents["b"] = new AgentLocalConfig { WorkDir = At("bim-2") };
        ProjectFolder.Suggested(cfg, _temp).ShouldBe(At("bim-3"));
    }

    /// <summary>CB-3433: OneDrive's backup moves Documents into OneDrive, which would sync the agent's repository.</summary>
    [Theory]
    [InlineData("C:\\Users\\ada\\OneDrive\\My_Documents", null, null)]
    [InlineData("C:\\Users\\ada\\OneDrive - Contoso\\Documents", null, null)]
    [InlineData("D:\\Cloud\\Documents", "OneDrive", "D:\\Cloud")]
    [InlineData("d:\\cloud\\Documents", "OneDriveConsumer", "D:\\Cloud\\")]
    [InlineData("D:\\Work\\Documents", "OneDriveCommercial", "D:\\Work")]
    public void With_Documents_in_OneDrive_project_folders_go_into_the_user_folder(string documents, string? variable, string? value) =>
        ProjectFolder.Root(documents, "C:\\Users\\ada", name => name == variable ? value : null).ShouldBe(Path.Combine("C:\\Users\\ada", "coordboard"));

    [Theory]
    [InlineData("C:\\Users\\ada\\Documents", null)]
    [InlineData("C:\\Users\\ada\\Documents", "C:\\Users\\ada\\OneDrive")]
    [InlineData("D:\\Cloud2\\Documents", "D:\\Cloud")]
    [InlineData("C:\\Users\\ada\\OneDriveNotes\\Documents", "")]
    [InlineData("/home/ada/Documents", null)]
    public void Without_it_they_stay_in_Documents(string documents, string? oneDrive) =>
        ProjectFolder.Root(documents, "C:\\Users\\ada", _ => oneDrive).ShouldBe(Path.Combine(documents, "coordboard"));

    [Fact]
    public void Without_a_Documents_folder_they_go_into_the_user_folder() =>
        ProjectFolder.Root("", "/home/ada", _ => null).ShouldBe(Path.Combine("/home/ada", "coordboard"));

    [Fact]
    public async Task A_new_folder_is_a_repository_with_a_first_version_and_a_second_try_uses_it()
    {
        var folder = At("made", "bim");

        (await Real().PrepareAsync(ProjectFolder.Create, folder, null, null, Config, CancellationToken.None)).ShouldBe(new PreparedFolder(folder, true, true, false));
        _git.Run(folder, "rev-list", "--count", "HEAD").ShouldBe("1");

        // The step failed after the folder (no connection to the board): the same choice again goes on with it.
        (await Real().PrepareAsync(ProjectFolder.Create, folder, null, null, Config, CancellationToken.None)).ShouldBe(new PreparedFolder(folder, false, false, false));
        _git.Run(folder, "rev-list", "--count", "HEAD").ShouldBe("1");
    }

    [Fact]
    public async Task A_folder_somebody_has_keeps_its_files_and_a_folder_in_a_repository_stays_part_of_it()
    {
        var plain = At("plain");
        Directory.CreateDirectory(plain);
        await File.WriteAllTextAsync(Path.Combine(plain, "letter.txt"), "dear ada");

        (await Real().PrepareAsync(ProjectFolder.Choose, plain, null, null, Config, CancellationToken.None)).GitInit.ShouldBeTrue();
        (await File.ReadAllTextAsync(Path.Combine(plain, "letter.txt"))).ShouldBe("dear ada");
        _git.Run(plain, "status", "--porcelain").ShouldBe("?? letter.txt"); // not put into a version by the client

        var inside = Path.Combine(plain, "chapter");
        Directory.CreateDirectory(inside);
        (await Real().PrepareAsync(ProjectFolder.Choose, inside, null, null, Config, CancellationToken.None)).GitInit.ShouldBeFalse();
        Path.Exists(Path.Combine(inside, ".git")).ShouldBeFalse();
    }

    [Fact]
    public async Task A_copy_made_before_is_used_again_and_another_project_is_refused()
    {
        var folder = At("shop");
        await Real().PrepareAsync(ProjectFolder.Create, folder, null, null, Config, CancellationToken.None);
        _git.Run(folder, "remote", "add", "origin", "https://git.example.test/ada/shop.git").ShouldNotBeNull();
        await File.WriteAllTextAsync(Path.Combine(folder, "readme.md"), "the shop");
        var runner = new FakeProcessRunner();
        var copies = new ProjectFolder(runner, _log);

        (await copies.PrepareAsync(ProjectFolder.Clone, folder, "https://git.example.test/ada/shop", null, Config, CancellationToken.None)).Cloned.ShouldBeFalse();
        (await Should.ThrowAsync<InvalidOperationException>(() => copies.PrepareAsync(ProjectFolder.Clone, folder, "https://git.example.test/ada/other", null, Config, CancellationToken.None)))
            .Message.ShouldContain("already has files in it");

        var cfg = new ClientConfig { Project = "BIM" };
        cfg.Agents["ada"] = new AgentLocalConfig { WorkDir = folder };
        (await Should.ThrowAsync<InvalidOperationException>(() => copies.PrepareAsync(ProjectFolder.Clone, At("other"), "https://git.example.test/ada/other", null, cfg, CancellationToken.None)))
            .Message.ShouldContain("Your other agents on this computer work on https://git.example.test/ada/shop.git");
        runner.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_stopped_copy_leaves_nothing_behind()
    {
        var folder = At("half");
        var runner = new FakeProcessRunner();
        using var stop = new CancellationTokenSource();
        var copy = new ProjectFolder(runner, _log).PrepareAsync(ProjectFolder.Clone, folder, "https://git.example.test/ada/shop", null, Config, stop.Token);
        for (var i = 0; i < 200 && runner.Started.Count == 0; i++) await Task.Delay(10);
        Directory.CreateDirectory(Path.Combine(folder, ".git"));
        var part = Path.Combine(folder, ".git", "part");
        await File.WriteAllTextAsync(part, "x");
        File.SetAttributes(part, FileAttributes.ReadOnly);
        // A project may hold a link to a folder that is not part of it: what is there stays as it is.
        var letter = At("outside", "letter.txt");
        Directory.CreateDirectory(At("outside"));
        await File.WriteAllTextAsync(letter, "dear ada");
        File.SetAttributes(letter, FileAttributes.ReadOnly);
        LinkFolder(Path.Combine(folder, "link"), At("outside"));

        await stop.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => copy);
        runner.Started.ShouldHaveSingleItem().Killed.ShouldBeTrue();
        Directory.Exists(folder).ShouldBeFalse();
        File.GetAttributes(letter).HasFlag(FileAttributes.ReadOnly).ShouldBeTrue();
    }

    /// <summary>On Windows a junction: it needs no special right, a symbolic link does.</summary>
    private static void LinkFolder(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]) { UseShellExecute = false, CreateNoWindow = true })!;
        made.WaitForExit();
        made.ExitCode.ShouldBe(0);
    }

    private sealed class NoGit : IProcessRunner
    {
        public IAgentProcess Start(ProcessSpec spec) => throw new System.ComponentModel.Win32Exception(2);
    }

    [Fact]
    public async Task A_computer_without_git_is_told_where_to_get_it() =>
        (await Should.ThrowAsync<InvalidOperationException>(() => new ProjectFolder(new NoGit(), _log).PrepareAsync(ProjectFolder.Create, At("x"), null, null, Config, CancellationToken.None)))
            .Message.ShouldContain("https://git-scm.com/downloads");

    [Fact]
    public void The_folder_window_of_each_system_starts_at_the_folder_and_never_runs_it()
    {
        const string odd = "/home/me/a \"b\" $(c)";
        var mac = SystemFolderPicker.Command(true, odd, _ => null, false)!;
        mac.FileName.ShouldBe("osascript");
        mac.Args[^1].ShouldBe(odd);
        mac.Args.Take(mac.Args.Count - 1).ShouldAllBe(a => !a.Contains("$(c)"));

        var zenity = SystemFolderPicker.Command(false, odd, c => c == "zenity" ? "/usr/bin/zenity" : null, true)!;
        zenity.Args.ShouldContain("--directory");
        zenity.Args[^1].ShouldBe("--filename=" + odd + "/");
        SystemFolderPicker.Command(false, null, c => c == "kdialog" ? "/usr/bin/kdialog" : null, true)!.Args.ShouldBe(["--title", "Choose the folder your agent works in", "--getexistingdirectory", "/"]);
        SystemFolderPicker.Command(false, null, _ => null, true).ShouldBeNull();
        SystemFolderPicker.Command(false, null, _ => "/usr/bin/zenity", false).ShouldBeNull("a computer without a desktop has no window");

        SystemFolderPicker.Nearest(At("not", "made", "yet")).ShouldBe(_temp);
        SystemFolderPicker.Nearest("not-a-full-path").ShouldBeNull();
    }

    [Theory]
    [InlineData(3000)]
    [InlineData(0)] // the request ends before the window is there
    [InlineData(150)]
    [SupportedOSPlatform("windows")]
    public async Task The_window_of_Windows_opens_and_closes_with_the_request(int openFor)
    {
        // A real window: only on the build machine, never on somebody's desktop.
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.UserInteractive && Environment.GetEnvironmentVariable("CI") is "true", "needs a Windows build machine with a desktop");
        using var stop = new CancellationTokenSource();
        var pick = WindowsFolderDialog.ShowAsync("CB-1450 test", _temp, stop.Token);
        await Task.Delay(openFor);
        pick.IsCompleted.ShouldBeFalse(pick.IsFaulted ? pick.Exception!.ToString() : "the window closed by itself");

        await stop.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => pick.WaitAsync(TimeSpan.FromSeconds(20)));
    }
}
