using System.Diagnostics;
using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-510 (sop-v2/08 §1): the verification gates run in the worktree, fail fast, and a secret blocks the card.
/// </summary>
public sealed class VerifyGatesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("verify-gates-").FullName;

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        p.ExitCode.ShouldBe(0, p.StandardError.ReadToEnd());
    }

    private string Spec(object spec) => JsonSerializer.Serialize(spec);

    private const string CardKey = "BIM-1";

    /// <summary>CB-3067: the owner of this computer allowed exactly these commands; the run holds no start.</summary>
    private static CommandCheck Yes(params string[] commands) => Check(null, commands);

    private static CommandCheck Check(string? start, params string[] commands) =>
        new(new ClientConfig { Project = "BIM", DeviceName = "Office PC", CardCommandsAllowed = [.. commands] }, CardKey, start);

    /// <summary>A command that leaves a line in a file of the work folder each time it runs (the same text in sh and cmd).</summary>
    private static string Marks(string file) => $"echo ran>>{file}";

    private int Ran(string file) => File.Exists(Path.Combine(_dir, file)) ? File.ReadAllLines(Path.Combine(_dir, file)).Length : 0;

    private string Commands(string? build, string? test, params (string Name, string Command)[] acceptance) => Spec(new
    {
        allowedPaths = new[] { "src/" },
        forbiddenPaths = Array.Empty<string>(),
        verify = new { build, test },
        acceptance = acceptance.Select(a => new { name = a.Name, command = a.Command }),
        maxDiffLines = 1500,
    });

    /// <summary>A work folder in which every gate before the commands passes, so the commands are what is left to run.</summary>
    private void ReadyToRun()
    {
        Base();
        Commit("src/a.txt", "change\n");
    }

    private void Base(string allowed = "src/")
    {
        Git("init", "-q");
        Git("branch", "-M", "main");
        Git("config", "user.email", "test@example.com");
        Git("config", "user.name", "Test");
        Directory.CreateDirectory(Path.Combine(_dir, "src"));
        File.WriteAllText(Path.Combine(_dir, "src", "a.txt"), "base\n");
        Git("add", ".");
        Git("commit", "-qm", "base");
        Git("checkout", "-q", "-b", "agent/card");
    }

    private void Commit(string path, string text)
    {
        var full = Path.Combine(_dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.AppendAllText(full, text);
        Git("add", ".");
        Git("commit", "-qm", "change");
    }

    [Fact]
    public async Task CB3067_commands_the_owner_allowed_run_once_each()
    {
        ReadyToRun();

        var failure = await VerifyGates.RunAsync(Commands(Marks("b.txt"), Marks("t.txt"), ("smoke", Marks("a.txt"))), _dir,
            Yes(Marks("b.txt"), Marks("t.txt"), Marks("a.txt")), CancellationToken.None);

        failure.ShouldBeNull();
        Ran("b.txt").ShouldBe(1);
        Ran("t.txt").ShouldBe(1);
        Ran("a.txt").ShouldBe(1);
    }

    [Fact]
    public async Task CB3067_a_command_that_is_not_allowed_starts_no_process_and_blocks_with_what_to_type()
    {
        ReadyToRun();

        var failure = await VerifyGates.RunAsync(Commands(Marks("b.txt"), null), _dir, Yes(), CancellationToken.None);

        Ran("b.txt").ShouldBe(0);
        failure.ShouldNotBeNull();
        failure.Fatal.ShouldBeTrue(); // a block, never a nudge: the agent can't repair it
        failure.Gate.ShouldBe("build");
        failure.Refusal.ShouldNotBeNull().Command.ShouldBe(new CardCommand("build", Marks("b.txt")));
        failure.Output.ShouldContain($"\"{Marks("b.txt")}\" is not allowed on Office PC");
        failure.Output.ShouldContain("owner of that computer");
        failure.Output.ShouldContain("coordboard-client card-commands approve BIM-1");
        failure.Output.ShouldContain("move the card to To do");
    }

    [Fact]
    public async Task CB3067_an_acceptance_command_alone_is_checked_too()
    {
        ReadyToRun();

        var failure = await VerifyGates.RunAsync(Commands(null, null, ("smoke", Marks("a.txt"))), _dir, Yes(), CancellationToken.None);

        Ran("a.txt").ShouldBe(0);
        failure.ShouldNotBeNull().Gate.ShouldBe("smoke");
        failure.Fatal.ShouldBeTrue();
    }

    [Fact]
    public async Task CB3067_when_the_second_of_three_is_not_allowed_the_first_does_not_run_either()
    {
        ReadyToRun();

        var failure = await VerifyGates.RunAsync(Commands(Marks("b.txt"), Marks("t.txt"), ("smoke", Marks("a.txt"))), _dir,
            Yes(Marks("b.txt"), Marks("a.txt")), CancellationToken.None);

        failure.ShouldNotBeNull().Gate.ShouldBe("test");
        Ran("b.txt").ShouldBe(0);
        Ran("t.txt").ShouldBe(0);
        Ran("a.txt").ShouldBe(0);
    }

    [Fact]
    public async Task CB3067_one_different_character_is_another_command()
    {
        ReadyToRun();

        var failure = await VerifyGates.RunAsync(Commands(Marks("b.txt"), null), _dir, Yes(Marks("b.txt") + " ", Marks("B.txt"), "echo ran>> b.txt"), CancellationToken.None);

        failure.ShouldNotBeNull().Refusal.ShouldNotBeNull();
        Ran("b.txt").ShouldBe(0);
    }

    [Fact]
    public async Task CB3067_commands_changed_during_the_run_are_not_started_even_when_the_new_ones_are_allowed()
    {
        ReadyToRun();
        var started = CardCommands.Fingerprint(CardCommands.OfSpec(Commands(Marks("old.txt"), null)));

        var failure = await VerifyGates.RunAsync(Commands(Marks("new.txt"), null), _dir, Check(started, Marks("old.txt"), Marks("new.txt")), CancellationToken.None);

        Ran("new.txt").ShouldBe(0);
        failure.ShouldNotBeNull();
        failure.Fatal.ShouldBeTrue();
        failure.Gate.ShouldBe("commands");
        failure.Output.ShouldContain("were changed during the run");
        failure.Refusal.ShouldNotBeNull().Command.ShouldBeNull(); // no yes is missing: it runs again from To do
    }

    [Fact]
    public async Task CB3067_the_same_commands_as_at_the_start_run()
    {
        ReadyToRun();
        var spec = Commands(Marks("b.txt"), null);

        var failure = await VerifyGates.RunAsync(spec, _dir, Check(CardCommands.Fingerprint(CardCommands.OfSpec(spec)), Marks("b.txt")), CancellationToken.None);

        failure.ShouldBeNull();
        Ran("b.txt").ShouldBe(1);
    }

    [Theory]
    [InlineData("echo ran>>b.txt\necho more")]
    [InlineData("echo ran>>b.txt\u202Etxt.b")] // a change of writing direction
    [InlineData("echo ran>>b\u200B.txt")]      // a character of no width
    [InlineData("echo ran>>b.txt\t")]
    public async Task CB3067_a_command_with_a_line_break_or_a_sign_that_is_not_shown_is_never_run_even_when_it_is_in_the_list(string command)
    {
        ReadyToRun();

        var failure = await VerifyGates.RunAsync(Commands(command, null), _dir, Yes(command), CancellationToken.None);

        failure.ShouldNotBeNull().Fatal.ShouldBeTrue();
        failure.Output.ShouldContain("can't be allowed on Office PC");
        failure.Output.ShouldNotContain("card-commands approve"); // nothing the owner could type helps
        Ran("b.txt").ShouldBe(0);
    }

    [Fact]
    public async Task CB3067_without_a_work_folder_the_missing_yes_still_blocks()
    {
        var failure = await VerifyGates.RunAsync(Commands(Marks("b.txt"), null), null, Yes(), CancellationToken.None);

        failure.ShouldNotBeNull().Refusal.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CB3178_a_card_with_a_spec_does_not_pass_without_its_work_folder(bool named)
    {
        var gone = named ? Path.Combine(_dir, "gone") : null;

        var failure = await VerifyGates.RunAsync(Commands(null, null), gone, Yes(), CancellationToken.None);

        failure.ShouldNotBeNull().Gate.ShouldBe("work_folder");
        failure.Fatal.ShouldBeTrue(); // the agent can't bring it back
        failure.Refusal.ShouldBeNull();
        (await VerifyGates.RunAsync(null, gone, Yes(), CancellationToken.None)).ShouldBeNull(); // no spec: nothing to check, as before
    }

    [Fact]
    public async Task CB3067_no_settings_allow_nothing()
    {
        ReadyToRun();

        var failure = await VerifyGates.RunAsync(Commands(Marks("b.txt"), null), _dir, new CommandCheck(null, CardKey, null), CancellationToken.None);

        failure.ShouldNotBeNull().Refusal.ShouldNotBeNull();
        Ran("b.txt").ShouldBe(0);
    }

    [Fact]
    public async Task C12_an_out_of_scope_file_is_reported()
    {
        Base();
        Commit("src/a.txt", "in scope\n");
        Commit("docs/leak.md", "out\n");

        var failure = await VerifyGates.RunAsync(Spec(new { allowedPaths = new[] { "src/" }, forbiddenPaths = Array.Empty<string>(), verify = new { build = (string?)null, test = (string?)null }, acceptance = Array.Empty<object>(), maxDiffLines = 1500 }), _dir, Yes(), CancellationToken.None);

        failure.ShouldNotBeNull();
        failure.Gate.ShouldBe("scope");
        failure.Output.ShouldContain("docs/leak.md");
        failure.Fatal.ShouldBeFalse();
    }

    [Fact]
    public async Task C13_a_failing_test_is_a_nudge_with_its_output()
    {
        Base();
        Commit("src/a.txt", "change\n");

        var failure = await VerifyGates.RunAsync(Spec(new { allowedPaths = new[] { "src/" }, forbiddenPaths = Array.Empty<string>(), verify = new { build = (string?)null, test = "dotnet --definitely-not-a-flag" }, acceptance = Array.Empty<object>(), maxDiffLines = 1500 }), _dir, Yes("dotnet --definitely-not-a-flag"), CancellationToken.None);

        failure.ShouldNotBeNull();
        failure.Gate.ShouldBe("test");
        failure.Fatal.ShouldBeFalse();
        failure.Output.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task A_planted_secret_is_fatal()
    {
        Base();
        Commit("src/secret.txt", "api_key=super-secret-123456\n");

        var failure = await VerifyGates.RunAsync(Spec(new { allowedPaths = new[] { "src/" }, forbiddenPaths = Array.Empty<string>(), verify = new { build = (string?)null, test = (string?)null }, acceptance = Array.Empty<object>(), maxDiffLines = 1500 }), _dir, Yes(), CancellationToken.None);

        failure.ShouldNotBeNull();
        failure.Gate.ShouldBe("secrets");
        failure.Fatal.ShouldBeTrue();
    }
}