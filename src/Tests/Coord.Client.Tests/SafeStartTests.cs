using System.ComponentModel;
using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Config;
using Microsoft.Extensions.Logging.Abstractions;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3066: on Windows an app installed with npm is a batch file. Its task and its arguments reach it unchanged, or it is not
/// started. The real starts run on Windows only, through a batch file like npm's around fake-agent.
/// </summary>
public sealed class SafeStartTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cb3066-").FullName;

    /// <summary>A card title with quotes and special characters; the file it names must never appear.</summary>
    private const string Title = "say \"hi\" & echo x>marker.txt & rem \"%PATH% ^ | é";

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // a scanner still reads the folder: temp is cleaned by the system
        }
    }

    private string EmptyFile(string name)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, "");
        return path;
    }

    /// <summary>Like npm's: it hands its whole line to the program behind it.</summary>
    private string Shim(string name)
    {
        var app = Path.Combine(AppContext.BaseDirectory, "fake-agent.exe");
        File.Exists(app).ShouldBeTrue(app);
        var shim = Path.Combine(_root, name);
        File.WriteAllText(shim, $"@ECHO off\r\ntitle %COMSPEC%\r\n\"{app}\" %*\r\n");
        return shim;
    }

    private static RunContext Run(string prompt, bool fresh = true, string? cliSession = null) =>
        new("kilo-dev", "CB", "x/y", Guid.NewGuid(), fresh, prompt, null, "tok", "http://127.0.0.1:7788/mcp", CliSessionId: cliSession);

    private static AdapterConfig With(string app, string command)
    {
        var known = DefaultAdapters.All[app];
        return new AdapterConfig { Command = command, FreshArgs = known.FreshArgs, ResumeArgs = known.ResumeArgs, ModelArgs = known.ModelArgs, PromptVia = known.PromptVia, Parser = known.Parser };
    }

    private void NoMarker() => Directory.EnumerateFiles(_root, "marker*", SearchOption.AllDirectories).ShouldBeEmpty();

    private async Task<JsonElement> EchoAsync(ProcessSpec spec)
    {
        var env = new Dictionary<string, string>(spec.Env) { ["FAKE_ECHO_INPUT"] = "1" };
        using var process = new SystemProcessRunner().Start(spec with { Env = env, WorkDir = _root });
        var lines = new List<string>();
        await foreach (var line in process.Output.ReadAllAsync(TestContext.Current.CancellationToken)) lines.Add(line);
        (await process.Exit).ShouldBe(0, string.Join('\n', lines));
        return JsonDocument.Parse(lines.ShouldHaveSingleItem()).RootElement;
    }

    private static string[] Args(JsonElement echo) => echo.GetProperty("args").Deserialize<string[]>()!;

    // ── How it is started, on every system ─────────────────────────────────

    [Theory]
    [InlineData("kilo.cmd", true)]
    [InlineData("KILO.BAT", true)]
    [InlineData("kilo.cmd.", true)]
    [InlineData("kilo.cmd ", true)]
    [InlineData("kilo.exe", false)]
    [InlineData("kilo", false)]
    public void A_batch_file_is_known_by_its_name(string file, bool batch) => SafeStart.IsBatchFile(file).ShouldBe(batch);

    [Fact]
    public void A_program_gets_its_arguments_as_they_are()
    {
        var psi = SafeStart.For("/usr/bin/kilo", ["run", Title, "two\nlines"], windows: false);
        psi.FileName.ShouldBe("/usr/bin/kilo");
        psi.ArgumentList.ShouldBe(["run", Title, "two\nlines"]);

        var led = SafeStart.For("/usr/bin/kilo", ["run"], leader: "/usr/bin/setsid", windows: false);
        led.FileName.ShouldBe("/usr/bin/setsid");
        led.ArgumentList.ShouldBe(["/usr/bin/kilo", "run"]);

        SafeStart.For(@"C:\kilo.exe", ["two\nlines"], windows: true).ArgumentList.ShouldBe(["two\nlines"]);
    }

    [Theory]
    [InlineData("two\nlines")]
    [InlineData("two\rlines")]
    public void A_batch_file_is_not_started_with_a_text_of_several_lines(string text)
    {
        var refused = Should.Throw<StartRefusedException>(() => SafeStart.For(EmptyFile("kilo.cmd"), ["run", text], windows: true));

        refused.Message.ShouldContain("kilo.cmd");
        refused.Message.ShouldContain(".exe");
        refused.Message.ShouldNotContain("two");
    }

    [Fact]
    public void A_batch_file_is_not_started_with_more_than_it_takes_and_not_when_it_is_gone()
    {
        Should.Throw<StartRefusedException>(() => SafeStart.For(EmptyFile("kilo.cmd"), [new string('x', 8000)], windows: true)).Message.ShouldNotContain("xxx");
        Should.Throw<Win32Exception>(() => SafeStart.For(Path.Combine(_root, "gone.cmd"), [], windows: true));
    }

    // ── Where the task goes, on every system ───────────────────────────────

    [Theory]
    [InlineData("kilo-code", "kilo.cmd", new[] { "run", "--auto", "--format", "json", "-m", "x/y" }, new[] { "run", "--auto", "--format", "json", "--session", "ses_1", "-m", "x/y" })]
    [InlineData("opencode", "opencode.cmd", new[] { "run", "--format", "json", "--auto", "--model", "x/y" }, new[] { "run", "--format", "json", "--auto", "--session", "ses_1", "--model", "x/y" })]
    public void The_task_of_an_app_in_a_batch_file_goes_to_its_input(string app, string file, string[] fresh, string[] resumed)
    {
        var adapter = new TemplateAdapter(app, With(app, EmptyFile(file)), windows: true);

        var first = adapter.Build(Run(Title + "\nmore"));
        first.Args.ShouldBe(fresh);
        first.StdIn.ShouldBe(Title + "\nmore");
        first.TakesMessages.ShouldBeFalse();

        var next = adapter.Build(Run("go on\nnow", fresh: false, cliSession: "ses_1"));
        next.Args.ShouldBe(resumed);
        next.StdIn.ShouldBe("go on\nnow");
    }

    [Theory]
    [InlineData("kilo-code", "kilo.exe", true)]
    [InlineData("opencode", "opencode.exe", true)]
    [InlineData("kilo-code", "kilo.cmd", false)]
    [InlineData("goose", "goose.cmd", true)] // not known to read its task from its input: it stays an argument, which the start refuses
    public void Otherwise_the_task_stays_an_argument(string app, string file, bool windows)
    {
        var spec = new TemplateAdapter(app, With(app, EmptyFile(file)), windows: windows).Build(Run("a\nb"));

        spec.Args.ShouldContain("a\nb");
        spec.StdIn.ShouldBeNull();
    }

    [Theory]
    [InlineData("claude-code")]
    [InlineData("codex")]
    [InlineData("gemini-cli")]
    public void An_app_that_reads_its_input_already_is_started_as_before(string app)
    {
        var file = EmptyFile("app.cmd");
        var context = Run("a\nb");
        var batch = new TemplateAdapter(app, With(app, file), windows: true).Build(context);
        var other = new TemplateAdapter(app, With(app, file), windows: false).Build(context);

        batch.Args.ShouldBe(other.Args);
        batch.StdIn.ShouldBe(other.StdIn);
        batch.StdIn.ShouldNotBeNull();
    }

    // ── Real starts, on Windows ────────────────────────────────────────────

    [Fact]
    public async Task An_argument_with_special_characters_reaches_the_app_unchanged_and_starts_nothing_else()
    {
        if (!OperatingSystem.IsWindows()) return;

        var echo = await EchoAsync(new ProcessSpec(Shim("kilo.cmd"), ["run", Title, "last"], null, new Dictionary<string, string>(), null));

        Args(echo).ShouldBe(["run", Title, "last"]);
        NoMarker();
    }

    [Theory]
    [InlineData("kilo-code", "kilo.cmd")]
    [InlineData("opencode", "opencode.cmd")]
    public async Task A_wake_for_a_card_with_such_a_title_arrives_whole_and_starts_nothing_else(string app, string file)
    {
        if (!OperatingSystem.IsWindows()) return;
        var wake = WakePrompt.Build(new WakePeek("fp", false, false, [new WakeItem("message", "normal", "claude-main", "CB-1", Title)], 1));
        var prompt = wake + "\n\nYou are kilo-dev.\nSettle each message.";
        wake.ShouldContain("marker.txt");

        var echo = await EchoAsync(new TemplateAdapter(app, With(app, Shim(file))).Build(Run(prompt)));

        echo.GetProperty("input").GetString().ShouldBe(prompt);
        Args(echo).ShouldNotContain(a => a.Contains("coordboard", StringComparison.Ordinal));
        NoMarker();
    }

    [Fact]
    public void An_app_not_known_to_read_its_input_is_refused_with_a_plain_reason()
    {
        if (!OperatingSystem.IsWindows()) return;
        var spec = new TemplateAdapter("goose", With("goose", Shim("goose.cmd"))).Build(Run(Title + "\nmore"));

        var refused = Should.Throw<StartRefusedException>(() => new SystemProcessRunner().Start(spec));

        refused.Message.ShouldContain("goose.cmd");
        refused.Message.ShouldNotContain("marker");
        NoMarker();
    }

    [Fact]
    public async Task The_acp_transport_hands_its_arguments_over_unchanged_and_starts_nothing_else()
    {
        if (!OperatingSystem.IsWindows()) return;
        var agent = new AcpAgentCommand(Shim("opencode.cmd"), ["acp", Title], new Dictionary<string, string> { ["FAKE_ECHO_ARGS"] = "1" });
        using var transport = new StdioAcpTransport(agent, _root, new AcpOptions(), NullLogger.Instance);
        var got = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.MessageReceived += (_, e) => got.TrySetResult(e.Message);

        transport.Start();

        var line = await got.Task.WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
        JsonSerializer.Deserialize<string[]>(line).ShouldBe(["acp", Title]);
        NoMarker();
    }

    [Fact]
    public void The_acp_transport_refuses_what_a_batch_file_can_not_take()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var transport = new StdioAcpTransport(new AcpAgentCommand(Shim("opencode.cmd"), ["acp", "two\nlines"]), _root, new AcpOptions(), NullLogger.Instance);

        var refused = Should.Throw<AcpStartException>(transport.Start);

        refused.Failure.ShouldBe(AcpFailure.StartFailed);
        refused.Message.ShouldContain("opencode.cmd");
        refused.Message.ShouldNotContain("two");
    }

    // ── Nobody goes around it ──────────────────────────────────────────────

    /// <summary>The files that make a start of their own, and why none of them can hand a text from the board to a batch file.</summary>
    private static readonly Dictionary<string, string> OwnStarts = new(StringComparer.Ordinal)
    {
        ["Agents/SafeStart.cs"] = "the one place",
        ["Agents/Acp/TreeUse.cs"] = "ps, fixed arguments",
        ["Agents/Claude/ClaudeHelp.cs"] = "the app with one fixed argument",
        ["Agents/GracefulStop.cs"] = "the system's own tools, with process numbers",
        ["Agents/KiloSessionManager.cs"] = "a window of the client itself, wt.exe or a terminal; Kilo itself goes through SafeStart",
        ["Agents/MergeBoardApi.cs"] = "git",
        ["Agents/MergeWorker.cs"] = "git, and a gate command a person wrote (CB-1296)",
        ["Agents/TestChanges.cs"] = "git",
        ["Agents/VerifyGates.cs"] = "git, and a gate command a person wrote (CB-1296)",
        ["Agents/Workspace.cs"] = "git",
        ["Agents/WorktreeGuard.cs"] = "git",
        ["Agents/WorktreeLeftovers.cs"] = "git",
        ["Agents/WorktreeManager.cs"] = "git",
        ["Doctor/AppRestarter.cs"] = "an app's window with the conversation to go on with, from this computer",
        ["Doctor/SystemProbe.cs"] = "powershell.exe, a fixed script",
        ["Hosting/HandAttachedRestarter.cs"] = "a command line a person typed here",
        ["Local/BrowserLauncher.cs"] = "the browser",
        ["Local/LocalApi.cs"] = "a folder in the file manager",
        ["RunCommand.cs"] = "a command line a person typed here",
        ["Security/CliCredentialStores.cs"] = "the system's own key store tools",
        ["Update/BuildTrial.cs"] = "the client itself",
        ["Update/ClientBuilds.cs"] = "the client itself",
        ["Update/ClientUpdater.cs"] = "the client itself",
        ["Update/UpdateApplier.cs"] = "/bin/sh, a script of the client",
    };

    [Fact]
    public void Only_the_named_files_make_a_start_of_their_own()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "Client", "Coordboard.Client"))) root = root.Parent;
        var client = Path.Combine(root.ShouldNotBeNull().FullName, "src", "Client", "Coordboard.Client");

        var found = Directory.EnumerateFiles(client, "*.cs", SearchOption.AllDirectories)
            .Select(f => (Name: Path.GetRelativePath(client, f).Replace('\\', '/'), File: f))
            .Where(f => !f.Name.StartsWith("obj/", StringComparison.Ordinal) && !f.Name.StartsWith("bin/", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f.File).Contains("ProcessStartInfo(", StringComparison.Ordinal))
            .Select(f => f.Name);

        found.Except(OwnStarts.Keys).ShouldBeEmpty("start an agent app through SafeStart.For; a file that starts something else is named here with the reason");
    }
}
