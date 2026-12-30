using Coordboard.Client.Agents;
using Coordboard.Client.Setup;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// The terminal setup wizard (Setup/SetupWizard.cs): every write is a question with a default answer; scripted input
/// drives sign-in, CLI detection/install, agent setup (through AgentSetupService), launchers, doctor and the summary;
/// flags plus --yes run it without reading.
/// </summary>
public sealed class SetupWizardTests
{
    [Fact]
    public async Task Interactive_setup_asks_every_question_with_a_default_and_runs_each_step_in_order()
    {
        var backend = new FakeBackend { SignedIn = false };
        var console = new ScriptedConsole(
            "8099\n" + // port
            "\n" +     // server (default)
            "\n" +     // project (default)
            "\n" +     // sign in (default Y)
            "y\n" +    // install Codex CLI
            "n\n" +    // install OpenCode
            "\n" +     // agent app (default claude-code)
            "\n" +     // folder (default)
            "setup-agent\n" +
            "\n" +     // set up the agent (default Y)
            "\n");     // launchers (default Y)

        var exit = await new SetupWizard(console, backend).RunAsync(new SetupWizardOptions());

        exit.ShouldBe(0, console.Output.ToString());
        backend.Calls.ShouldBe([
            "port:8099",
            "configure:https://board.test:BIM",
            "signin",
            "install:codex",
            "agent:claude-code:" + backend.DefaultFolder + ":setup-agent",
            "aliases:False",
            "doctor",
        ]);
        var text = console.Output.ToString();
        text.ShouldContain("Local port (1024-65535) [7788]: ");
        text.ShouldContain("Board server URL [https://board.test]: ");
        text.ShouldContain("Project key [BIM]: ");
        text.ShouldContain("Sign in to coordboard now [Y/n]: ");
        text.ShouldContain("Install Codex CLI now [y/N]: ");
        text.ShouldContain("Set up this agent now [Y/n]: ");
        text.ShouldContain("Agent setup-agent (claude-code) in " + backend.DefaultFolder);
        text.ShouldContain("Connection test: ok");
        text.ShouldContain("Doctor: healthy.");
        text.ShouldContain("Summary:");
        text.ShouldContain("Local page: http://127.0.0.1:8099/?t=secret");
        text.ShouldContain("Port:    8099");
    }

    [Fact]
    public async Task The_agent_the_sign_in_made_is_the_one_that_is_set_up_so_there_is_no_second_one()
    {
        var backend = new FakeBackend { MadeAgent = "coord-client-1" };
        var console = new ScriptedConsole(new ThrowingReader());

        (await new SetupWizard(console, backend).RunAsync(new SetupWizardOptions(Yes: true, Code: true, App: "claude-code"))).ShouldBe(0, console.Output.ToString());

        backend.Calls.ShouldContain("signin:code");
        backend.Calls.ShouldContain("agent:claude-code:" + backend.DefaultFolder + ":coord-client-1");
        console.Output.ToString().ShouldContain("  Waiting for your press in the browser...");
    }

    [Fact]
    public async Task Yes_mode_takes_the_flags_as_defaults_without_reading_input()
    {
        var backend = new FakeBackend { SignedIn = true, Server = "https://board.test", Project = "BIM" };
        var console = new ScriptedConsole(new ThrowingReader());

        var exit = await new SetupWizard(console, backend).RunAsync(new SetupWizardOptions(
            Port: 8123, Server: "https://board.test", Project: "BIM", App: "kilo", Folder: backend.DefaultFolder,
            Handle: "kilo-setup", Yes: true));

        exit.ShouldBe(0, console.Output.ToString());
        backend.Calls.ShouldBe([
            "port:8123",
            "configure:https://board.test:BIM",
            "agent:kilo-code:" + backend.DefaultFolder + ":kilo-setup",
            "aliases:False",
            "doctor",
        ]);
        var text = console.Output.ToString();
        text.ShouldContain("Local port (1024-65535): 8123");
        text.ShouldContain("Sign in to coordboard now: no");
        text.ShouldContain("Install Codex CLI now: no");
        text.ShouldContain("Agent kilo-setup (kilo-code)");
        text.ShouldContain("Local page: http://127.0.0.1:8123/?t=secret");
    }

    [Fact]
    public async Task Invalid_answers_are_explained_and_asked_again()
    {
        var backend = new FakeBackend { Server = null, Project = null, SignedIn = false };
        var all = AllClis(available: true);
        backend.Clis = all;
        var console = new ScriptedConsole(
            "80\n" + "8080\n" +                     // port invalid then valid
            "ftp://board\n" + "https://board.test\n" + // server invalid then valid
            "x\n" + "bim\n" +                       // project too short then valid
            "n\n" +                                 // no sign-in
            "nope\n" + "claude-code\n" +            // app invalid then valid
            "\n" +                                  // folder default
            "\n" +                                  // handle
            "n\n" +                                 // no agent setup
            "n\n");                                 // no launchers

        var exit = await new SetupWizard(console, backend).RunAsync(new SetupWizardOptions());

        exit.ShouldBe(0, console.Output.ToString());
        var text = console.Output.ToString();
        text.ShouldContain("Port must be a number from 1024 to 65535.");
        text.ShouldContain("Enter the board's http(s) address");
        text.ShouldContain("2-10 letters");
        text.ShouldContain("Choose one of:");
        backend.Calls.ShouldBe(["port:8080", "configure:https://board.test:BIM", "doctor"]);
    }

    [Fact]
    public async Task Skipped_answers_leave_sign_in_installs_agents_and_launchers_untouched()
    {
        var backend = new FakeBackend { SignedIn = true, Clis = AllClis(available: true) };
        var console = new ScriptedConsole(
            "\n" + // port default
            "\n" + "\n" + // server, project defaults
            "\n" + // sign-in default: no because already signed in and unchanged
            "\n" + // app default
            "\n" + // folder default
            "\n" + // handle empty
            "n\n" + // no agent setup
            "n\n"); // no launchers

        var exit = await new SetupWizard(console, backend).RunAsync(new SetupWizardOptions());

        exit.ShouldBe(0, console.Output.ToString());
        backend.Calls.ShouldBe(["configure:https://board.test:BIM", "doctor"]);
        console.Output.ToString().ShouldContain("Sign in to coordboard now [y/N]: ");
    }

    [Fact]
    public async Task A_failed_agent_setup_or_launcher_conflict_is_reported_and_the_summary_still_prints()
    {
        var backend = new FakeBackend { SignedIn = true, Clis = AllClis(available: true), AgentFails = true, AliasFails = true };
        var console = new ScriptedConsole(
            "\n" + "\n" + "\n" + // port, server, project defaults
            "n\n" + // signed in, sign in default no
            "\n" + "\n" + "\n" + // app, folder, handle
            "\n" + // set up agent (default Y -> throws)
            "\n"); // launchers (default Y -> conflict)

        var exit = await new SetupWizard(console, backend).RunAsync(new SetupWizardOptions());

        exit.ShouldBe(1);
        var text = console.Output.ToString();
        text.ShouldContain("Agent setup failed: the agent is homed on another device");
        text.ShouldContain("Launchers not written: cb exists and is not this client's launcher");
        text.ShouldContain("Local page: ");
        text.ShouldContain("Summary:");
        backend.Calls.ShouldContain("doctor");
    }

    // CB-2610: an AI agent or a script runs setup without a terminal and reads the outcome from the output and the exit code.

    [Fact]
    public async Task Every_step_is_numbered_and_ends_with_its_result_then_come_the_next_command_and_the_guide()
    {
        var backend = new FakeBackend { SignedIn = true };
        var console = new ScriptedConsole(new ThrowingReader());

        (await new SetupWizard(console, backend).RunAsync(new SetupWizardOptions(Yes: true, Unattended: true, Config: "/my files/client.json"))).ShouldBe(0);

        var lines = console.Output.ToString().Split('\n').Select(l => l.TrimEnd()).ToList();
        lines.Where(l => l.StartsWith("Step ", StringComparison.Ordinal)).ShouldBe([
            "Step 1 of 6: Local port", "Step 2 of 6: Board and sign-in", "Step 3 of 6: Agent CLIs",
            "Step 4 of 6: Agent", "Step 5 of 6: Launchers", "Step 6 of 6: Check",
        ]);
        lines.Where(l => l.StartsWith("  Result: ", StringComparison.Ordinal)).ShouldBe([
            "  Result: ok", "  Result: ok, signed in already", "  Result: ok", "  Result: ok", "  Result: ok", "  Result: ok",
        ]);
        lines.Where(l => l.Length > 0).TakeLast(3).ShouldBe([
            "Next: start the client and leave it running:",
            "  coordboard-client --config \"/my files/client.json\"",
            "Guide: https://coordboard.com/setup-guide",
        ]);
        console.Output.ToString().ShouldNotContain("Local page:", customMessage: "the client ends, so its page can't be opened");
    }

    [Fact]
    public async Task Every_failure_names_a_fix_and_the_end_names_the_failed_steps_and_the_command_to_run_again()
    {
        var backend = new FakeBackend { SignInError = new HttpRequestException("Connection refused"), AgentFails = true, AliasFails = true };
        var console = new ScriptedConsole(new ThrowingReader());

        (await new SetupWizard(console, backend).RunAsync(new SetupWizardOptions(Yes: true, Unattended: true, App: "kilo", Handle: "kilo-1"))).ShouldBe(1);

        var text = console.Output.ToString();
        text.ShouldContain("Sign-in failed: Connection refused");
        text.ShouldContain("sign in with a code: coordboard-client setup --code --server https://board.test --project BIM");
        text.ShouldContain("Fix: first fix step 2 (Board and sign-in), then run setup again");
        text.ShouldContain("coordboard-client aliases --force");
        text.Split('\n').Count(l => l.StartsWith("  Fix: ", StringComparison.Ordinal)).ShouldBe(3);
        text.ShouldContain("Setup did not finish: step 2 (Board and sign-in), step 4 (Agent), step 5 (Launchers) failed.");
        text.ShouldContain("coordboard-client setup --server https://board.test --project BIM --app kilo --handle kilo-1 --yes");
        text.TrimEnd().ShouldEndWith("Guide: https://coordboard.com/setup-guide");
    }

    /// <summary>CB-2704: a folder has one MCP setting for an app, so a second agent made there could never work.</summary>
    [Fact]
    public async Task Setup_twice_in_the_same_folder_keeps_the_agent_and_another_folder_or_app_gets_a_new_one()
    {
        var backend = new FakeBackend { SignedIn = true };
        var folder = backend.DefaultFolder;
        async Task<string> Run(string app, string dir)
        {
            var console = new ScriptedConsole(new ThrowingReader());
            (await new SetupWizard(console, backend).RunAsync(new SetupWizardOptions(Yes: true, Unattended: true, App: app, Folder: dir))).ShouldBe(0, console.Output.ToString());
            return console.Output.ToString();
        }

        (await Run("claude-code", folder)).ShouldNotContain("kept");
        (await Run("claude-code", folder)).ShouldContain("claude-code-1 (claude-code) works in this folder already: kept");
        await Run("kilo", folder);
        await Run("claude-code", folder + "-2");

        backend.Calls.Where(c => c.StartsWith("agent:", StringComparison.Ordinal)).ShouldBe([
            $"agent:claude-code:{folder}:", $"agent:claude-code:{folder}:claude-code-1", $"agent:kilo-code:{folder}:", $"agent:claude-code:{folder}-2:",
        ]);
    }

    [Theory]
    [InlineData(false)] // the agent is made and a later step fails
    [InlineData(true)]  // the board made the agent, then its own step failed
    public async Task After_a_failure_the_command_to_run_again_names_the_agent_that_was_made(bool inItsOwnStep)
    {
        var backend = new FakeBackend { SignedIn = true, AliasFails = true, FailsAfterMaking = inItsOwnStep };
        var console = new ScriptedConsole(new ThrowingReader());

        (await new SetupWizard(console, backend).RunAsync(new SetupWizardOptions(Yes: true, Unattended: true))).ShouldBe(1);

        console.Output.ToString().ShouldContain($"--project BIM --app claude-code --folder {backend.DefaultFolder} --handle claude-code-1 --yes");
    }

    /// <summary>CB-3795: once the board showed a page or a code, its address is fine; the way to a new one is to run setup again.</summary>
    [Theory]
    [InlineData("code", "Fix: run setup again for a new code: coordboard-client setup --code --server https://board.test --project BIM")]
    [InlineData("browser", "Fix: run setup again for a new page: coordboard-client setup --server https://board.test --project BIM")]
    [InlineData(null, "Fix: check that https://board.test opens from this computer")]
    public async Task A_sign_in_that_did_not_finish_names_the_way_that_fits(string? way, string fix)
    {
        var backend = new FakeBackend { SignInEnd = new SetupSignIn(false, Problem: "Sign-in failed: The code expired before it was approved (expired_token).", Way: way) };
        var console = new ScriptedConsole(new ThrowingReader());

        (await new SetupWizard(console, backend).RunAsync(new SetupWizardOptions(Yes: true, Unattended: true))).ShouldBe(1);

        console.Output.ToString().ShouldContain(fix);
        console.Output.ToString().ShouldNotContain("run the same connect command");
    }

    [Theory]
    [InlineData("board.example.com", "BIM", "claude-code", 2)]
    [InlineData("https://board.test", "A_B!", "claude-code", 2)]
    [InlineData("https://board.test", "BIM", "nonsense", 1)]
    public async Task When_the_input_has_ended_a_value_that_is_not_valid_is_asked_only_once(string server, string project, string app, int exit)
    {
        // Such a value can still come from an old client.json. Nobody answers, so asking again would never end.
        var backend = new FakeBackend { SignedIn = true, Server = server, Project = project, AgentFails = app == "nonsense" };
        var console = new ScriptedConsole(new EndedReader());

        (await new SetupWizard(console, backend).RunAsync(new SetupWizardOptions(App: app, Folder: "not-a-full-path", Unattended: true))).ShouldBe(exit);

        var text = console.Output.ToString();
        text.ShouldContain("  Fix: ");
        text.TrimEnd().ShouldEndWith("Guide: https://coordboard.com/setup-guide");
    }

    [Fact]
    public async Task A_step_that_gets_no_answer_in_time_is_a_failure_with_a_fix_and_not_a_crash()
    {
        var backend = new FakeBackend { SignInError = new TaskCanceledException("A task was canceled.") };
        var console = new ScriptedConsole(new ThrowingReader());

        (await new SetupWizard(console, backend).RunAsync(new SetupWizardOptions(Yes: true, Unattended: true))).ShouldBe(1);

        console.Output.ToString().ShouldContain("Sign-in failed: no answer in time");
    }

    [Fact]
    public async Task An_agent_of_another_computer_is_named_and_can_be_taken_over_with_an_option_that_setup_has()
    {
        var backend = new FakeBackend { SignedIn = true, HomedOn = "OFFICE-PC" };
        var console = new ScriptedConsole(new ThrowingReader());

        (await new SetupWizard(console, backend).RunAsync(new SetupWizardOptions(Yes: true, Handle: "claude-1"))).ShouldBe(1);

        var text = console.Output.ToString();
        text.ShouldContain("claude-1 belongs to the computer OFFICE-PC and is working there now.");
        text.ShouldContain("coordboard-client setup --server https://board.test --project BIM --handle claude-1 --move --yes");
        text.ShouldNotContain("home_existing");

        (await new SetupWizard(new ScriptedConsole(new ThrowingReader()), backend).RunAsync(new SetupWizardOptions(Yes: true, Handle: "claude-1", Move: true))).ShouldBe(0);
    }

    [Theory]
    [InlineData("--server https://board.test --project BIM --port 8000 --app kilo --folder {tmp} --handle k-1 --move --yes --config /c.json", null)]
    [InlineData("--projct ACP", "Unknown option '--projct'. Did you mean --project?")]
    [InlineData("--project=ACP", "Unknown option '--project=ACP'. Write it with a space: --project ACP.")]
    [InlineData("--bogus", "Unknown option '--bogus'. setup knows --server,")]
    [InlineData("ACP", "Unknown option 'ACP'.")]
    [InlineData("--project --yes", "--project needs a value.")]
    [InlineData("--yes --app", "--app needs a value.")]
    [InlineData("--server board.example.com", "--server must be the board's http(s) address")]
    [InlineData("--project A_B!", "--project: \"A_B!\" is not a valid project key")]
    [InlineData("--app nonsense --yes", "--app must be one of: claude-code,")]
    [InlineData("--folder my-project", "--folder must be a full path, e.g. ")]
    public void An_option_setup_does_not_know_is_refused_by_name(string args, string? problem)
    {
        var said = SetupArguments.Problem([.. args.Split(' ').Select(a => a == "{tmp}" ? Path.GetTempPath() : a)]);

        if (problem is null)
        {
            said.ShouldBeNull();
        }
        else
        {
            said.ShouldNotBeNull().ShouldStartWith(problem);
        }
    }

    private static List<SetupCli> AllClis(bool available) =>
    [
        new("claude-code", "Claude Code", available, available ? "2.1.332" : null, available ? "/bin/claude" : null, null),
        new("kilo-code", "Kilo Code", available, available ? "7.8.40" : null, available ? "/bin/kilo" : null, null),
        new("antigravity", "Antigravity", available, available ? "1.5.22" : null, available ? "/bin/agy" : null, null),
        new("codex", "Codex CLI", available, available ? "0.179.0" : null, available ? "/bin/codex" : null, "codex login"),
        new("opencode", "OpenCode", available, available ? "2.6.4" : null, available ? "/bin/opencode" : null, "opencode auth login"),
        new("goose", "Goose", available, available ? "1.64.0" : null, available ? "/bin/goose" : null, "goose configure"),
    ];

    private sealed class ScriptedConsole : ISetupConsole
    {
        public ScriptedConsole(string input) => Reader = new StringReader(input);

        public ScriptedConsole(TextReader reader) => Reader = reader;

        public StringWriter Output { get; } = new();

        public TextReader Reader { get; }

        public TextWriter Writer => Output;

        public override string ToString() => Output.ToString();
    }

    private sealed class ThrowingReader : TextReader
    {
        public override string? ReadLine() => throw new InvalidOperationException("the wizard must not read in --yes mode");

        public override int Read() => throw new InvalidOperationException("the wizard must not read in --yes mode");
    }

    /// <summary>Standard input that has ended (/dev/null); fails a wizard that goes on asking.</summary>
    private sealed class EndedReader : TextReader
    {
        private int _asked;

        public override string? ReadLine() => ++_asked < 50 ? null : throw new InvalidOperationException("the wizard asks for ever");
    }

    private sealed class FakeBackend : ISetupBackend
    {
        public List<string> Calls { get; } = [];

        public List<SetupCli> Clis { get; set; } =
        [
            new("claude-code", "Claude Code", true, "2.1.332", "/bin/claude", null),
            new("kilo-code", "Kilo Code", true, "7.8.40", "/bin/kilo", null),
            new("antigravity", "Antigravity", true, "1.5.22", "/bin/agy", null),
            new("codex", "Codex CLI", false, null, null, "codex login"),
            new("opencode", "OpenCode", false, null, null, "opencode auth login"),
            new("goose", "Goose", true, "1.64.0", "/bin/goose", "goose configure"),
        ];

        public bool SignedIn { get; set; }

        public bool AgentFails { get; set; }

        public bool AliasFails { get; set; }

        public Exception? SignInError { get; set; }

        public SetupSignIn? SignInEnd { get; set; }

        public string? HomedOn { get; set; }

        public string ConfigPath => "/home/me/.config/coordboard/client.json";

        public int Port { get; private set; } = 7788;

        public string? Server { get; set; } = "https://board.test";

        public string? Project { get; set; } = "BIM";

        public string DefaultFolder => Path.Combine(Path.GetTempPath(), "cb-setup-folder");

        public string LocalPageUrl => $"http://127.0.0.1:{Port}/?t=secret";

        public Task<bool> IsSignedInAsync(CancellationToken ct = default) => Task.FromResult(SignedIn);

        public Task<IReadOnlyList<SetupCli>> DetectClisAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SetupCli>>(Clis);

        public Task<IReadOnlyList<DetectedApp>> DetectAppsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DetectedApp>>([
                new("claude-code", "Claude Code", ".mcp.json", "claude", "/bin/claude"),
                new("kilo-code", "Kilo Code", "kilo.json", "kilo", "/bin/kilo"),
                new("antigravity", "Antigravity", "~/.gemini/antigravity/mcp_config.json", "agy", "/bin/agy"),
                new("codex", "Codex CLI", ".codex/config.toml", "codex", null),
                new("opencode", "OpenCode", "opencode.json", "opencode", null),
                new("goose", "Goose", "~/.config/goose/config.yaml", "goose", "/bin/goose"),
            ]);

        private readonly Dictionary<(string App, string Folder), string> _made = [];

        public bool FailsAfterMaking { get; init; }

        public string? AgentIn(string app, string folder) => _made.GetValueOrDefault((app, folder));

        public Task SavePortAsync(int port, CancellationToken ct = default)
        {
            Calls.Add($"port:{port}");
            Port = port;
            return Task.CompletedTask;
        }

        public Task ConfigureAsync(string server, string project, CancellationToken ct = default)
        {
            Calls.Add($"configure:{server}:{project}");
            Server = server;
            Project = project;
            return Task.CompletedTask;
        }

        public string? MadeAgent { get; set; }

        public Task<SetupSignIn> SignInAsync(bool code, Action<string> say, CancellationToken ct = default)
        {
            Calls.Add(code ? "signin:code" : "signin");
            if (SignInError is not null)
            {
                throw SignInError;
            }

            if (SignInEnd is not null) return Task.FromResult(SignInEnd);

            say("Waiting for your press in the browser...");
            SignedIn = true;
            return Task.FromResult(new SetupSignIn(true, MadeAgent));
        }

        public Task<CliInstallResult> InstallCliAsync(string cli, CancellationToken ct = default)
        {
            Calls.Add("install:" + cli);
            Clis = [.. Clis.Select(c => c.Cli == cli ? c with { Available = true, Version = "1.0.0", Path = "/bin/" + cli } : c)];
            return Task.FromResult(new CliInstallResult(cli, CliInstallService.Installed, $"{cli} installed at /bin/{cli}", "/bin/" + cli, "1.0.0", "sign in"));
        }

        public Task<AgentSetupResult> SetupAgentAsync(AgentSetupRequest request, CancellationToken ct = default)
        {
            Calls.Add($"agent:{request.App}:{request.Folder}:{request.Handle}");
            if (AgentFails)
            {
                throw new InvalidOperationException("the agent is homed on another device");
            }

            if (HomedOn is not null && !request.HomeExisting)
            {
                throw new AgentHomedElsewhereException(request.Handle!, HomedOn, attached: true, new InvalidOperationException("exists"));
            }

            var handle = request.Handle ?? $"{request.App}-{_made.Count + 1}";
            _made[(request.App, request.Folder)] = handle;
            if (FailsAfterMaking) throw new IOException("the MCP setting can't be written");

            return Task.FromResult(new AgentSetupResult(handle, request.App, request.Folder, false, false, Path.Combine(request.Folder, ".mcp.json"),
                new ConnectionTest(true, "pong")));
        }

        public Task<IReadOnlyList<string>> WriteAliasesAsync(bool force, CancellationToken ct = default)
        {
            Calls.Add($"aliases:{force}");
            if (AliasFails)
            {
                throw new InvalidOperationException("cb exists and is not this client's launcher (use --force to replace it)");
            }

            return Task.FromResult<IReadOnlyList<string>>(["wrote /bin/coordboard", "wrote /bin/cb", "/bin is on PATH"]);
        }

        public Task<SetupDoctorResult> RunDoctorAsync(CancellationToken ct = default)
        {
            Calls.Add("doctor");
            return Task.FromResult(new SetupDoctorResult(true, []));
        }
    }
}
