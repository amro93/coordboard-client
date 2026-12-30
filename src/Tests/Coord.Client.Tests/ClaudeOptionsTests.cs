using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Agents.AgentConsole;
using Coordboard.Client.Agents.Claude;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Local;
using Coordboard.Client.Proxy;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3616: Claude Code's start options an agent has on this computer: what may be chosen, what each kind of start gets, and that a
/// wrong or forbidden one starts nothing, also when it was written into the settings by hand.
/// </summary>
public sealed class ClaudeOptionsTests : IDisposable
{
    private const string Handle = "claude-dev";
    private const string ReadOnly = "Edit Write MultiEdit NotebookEdit Bash PowerShell";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cb3616-" + Guid.NewGuid().ToString("N"));
    private readonly string _work;
    private readonly string _docs;
    private readonly ClientConfig _config;

    public ClaudeOptionsTests()
    {
        _work = Path.Combine(_root, "repos", "app");
        _docs = Path.Combine(_root, "repos", "my docs, all");
        Directory.CreateDirectory(_work);
        Directory.CreateDirectory(_docs);
        Directory.CreateDirectory(Path.Combine(_root, "settings"));
        _config = new ClientConfig { AgentWorkRoots = [Path.Combine(_root, "repos")] };
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // a locked temp file is left for the OS to clean
        }
    }

    private static Dictionary<string, JsonElement> Options(object options) =>
        JsonSerializer.SerializeToElement(options).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());

    private static Dictionary<string, JsonElement> One(string name, object value) => new() { [name] = JsonSerializer.SerializeToElement(value) };

    private static ClaudeHelpText Help(string version = "2.1.348", params string[] without) =>
        new(version, ClaudeOptionCatalog.Options.SelectMany(o => new[] { o.Name, o.Negative }).OfType<string>().Append("new-thing").Except(without).ToHashSet());

    private ClaudeStartContext Context(ClaudeStartKind start = ClaudeStartKind.Run, string? model = null, ClaudeHelpText? help = null, string? program = null) =>
        new(_config, Path.Combine(_root, "settings", "client.json"), start, model, program, help);

    private ClaudeStartArgs Build(Dictionary<string, JsonElement> options, ClaudeStartKind start = ClaudeStartKind.Run, string? model = null, ClaudeHelpText? help = null) =>
        ClaudeStartArgs.Build(options, null, Context(start, model, help));

    /// <summary>Every option of the first group, with a value.</summary>
    private Dictionary<string, JsonElement> Everything() => new()
    {
        ["model"] = JsonSerializer.SerializeToElement("opus"),
        ["effort"] = JsonSerializer.SerializeToElement("high"),
        ["fallback-model"] = JsonSerializer.SerializeToElement(new[] { "sonnet", "haiku" }),
        ["name"] = JsonSerializer.SerializeToElement("My \"reviews\" & more"),
        ["add-dir"] = JsonSerializer.SerializeToElement(new[] { _docs }),
        ["append-system-prompt"] = JsonSerializer.SerializeToElement("Short.\n--dangerously-skip-permissions \"x\" %PATH%"),
        ["autocompact"] = JsonSerializer.SerializeToElement(200000),
        ["disallowedTools"] = JsonSerializer.SerializeToElement(new[] { "WebFetch", "Bash(git push *)" }),
        ["allowedTools"] = JsonSerializer.SerializeToElement(new[] { "Read", "WebFetch(domain:example.com)" }),
        ["tools"] = JsonSerializer.SerializeToElement(new[] { "Read", "Grep" }),
        ["max-budget-usd"] = JsonSerializer.SerializeToElement(2.5),
        ["agent"] = JsonSerializer.SerializeToElement("reviewer"),
        ["betas"] = JsonSerializer.SerializeToElement(new[] { "one-2026", "two-2026" }),
        ["chrome"] = JsonSerializer.SerializeToElement(false),
        ["disable-slash-commands"] = JsonSerializer.SerializeToElement(true),
        ["exclude-dynamic-system-prompt-sections"] = JsonSerializer.SerializeToElement(true),
        ["ide"] = JsonSerializer.SerializeToElement(true),
        ["ax-screen-reader"] = JsonSerializer.SerializeToElement(true),
        ["debug-file"] = JsonSerializer.SerializeToElement("claude.log"),
        ["strict-mcp-config"] = JsonSerializer.SerializeToElement(true),
        ["permission-mode"] = JsonSerializer.SerializeToElement("manual"),
    };

    [Fact]
    public void Every_option_that_can_be_chosen_has_a_sentence_an_example_and_a_start_it_works_for()
    {
        var free = ClaudeOptionCatalog.Options.Where(o => o.Group == ClaudeOptionGroup.Free).ToList();
        free.ShouldAllBe(o => o.What.Length > 0 && o.Example != null && o.Starts != ClaudeStartKind.None);
        free.Select(o => o.Name).ShouldBe(Everything().Keys, ignoreOrder: true);
        ClaudeOptionCatalog.Options.Where(o => o.Group != ClaudeOptionGroup.Free).ShouldAllBe(o => !string.IsNullOrEmpty(o.Reason));
    }

    [Fact]
    public void A_run_gets_each_option_as_one_argument()
    {
        var built = Build(Everything(), help: Help());

        built.Error.ShouldBeNull();
        built.Args.ShouldBe(
        [
            "--model=opus", "--effort=high", "--fallback-model=sonnet,haiku", "--name=My \"reviews\" & more", "--add-dir=" + _docs,
            "--append-system-prompt=Short.\n--dangerously-skip-permissions \"x\" %PATH%", "--autocompact=200000",
            "--disallowedTools=WebFetch,Bash(git push *)", "--allowedTools=Read,WebFetch(domain:example.com)", "--tools=Read,Grep",
            "--max-budget-usd=2.5", "--agent=reviewer", "--betas=one-2026", "--betas=two-2026", "--no-chrome", "--disable-slash-commands",
            "--exclude-dynamic-system-prompt-sections", "--debug-file=" + Path.Combine(ClaudeStartArgs.LogFolder, "claude.log"),
            "--strict-mcp-config", "--permission-mode=manual",
        ]);
        built.Notes.Select(n => n.Option).ShouldBe(["ide", "ax-screen-reader"]);
    }

    [Fact]
    public void A_window_gets_the_screen_options_and_no_budget()
    {
        var built = Build(Everything(), ClaudeStartKind.Window, help: Help());

        built.Args.ShouldContain("--ide");
        built.Args.ShouldContain("--ax-screen-reader");
        built.Args.ShouldNotContain(a => a.StartsWith("--max-budget-usd"));
        built.Notes.Select(n => n.Option).ShouldBe(["max-budget-usd"]);
    }

    [Fact]
    public void The_console_gets_the_adapters_fields_and_the_rest_as_extra_arguments()
    {
        var built = Build(Everything(), ClaudeStartKind.Console);

        built.Args.ShouldBeEmpty();
        var options = built.Meta!["claudeCode"]!["options"]!;
        options["model"]!.GetValue<string>().ShouldBe("opus");
        options["effort"]!.GetValue<string>().ShouldBe("high");
        options["additionalDirectories"]!.ToJsonString().ShouldBe(JsonSerializer.Serialize(new[] { _docs }));
        options["disallowedTools"]!.AsArray().Count.ShouldBe(2);
        options["tools"]!.AsArray().Count.ShouldBe(2);
        options["maxBudgetUsd"]!.GetValue<decimal>().ShouldBe(2.5m);
        options["strictMcpConfig"]!.GetValue<bool>().ShouldBeTrue();
        options["extraArgs"]!["fallback-model"]!.GetValue<string>().ShouldBe("sonnet,haiku");
        options["extraArgs"]!.AsObject().ContainsKey("disable-slash-commands").ShouldBeTrue();
        options["extraArgs"]!["disable-slash-commands"].ShouldBeNull();
        built.Meta["systemPrompt"]!["append"]!.GetValue<string>().ShouldStartWith("Short.");
        built.Meta.ToJsonString().ShouldNotContain("permission-mode"); // the adapter manages it: session/set_mode
        built.Mode.ShouldBe("default");
        built.Notes.Select(n => n.Option).ShouldBe(["chrome", "ide", "ax-screen-reader"]);
    }

    [Theory]
    [InlineData("manual", "default")]
    [InlineData("plan", "plan")]
    [InlineData("dontAsk", "dontAsk")]
    public void The_console_gets_a_chosen_permission_mode_by_its_own_name(string chosen, string mode)
    {
        var built = Build(One("permission-mode", chosen), ClaudeStartKind.Console);
        built.Mode.ShouldBe(mode);
        built.Meta.ShouldBeNull();
        Build(One("effort", "high"), ClaudeStartKind.Console).Mode.ShouldBeNull();
        Build(One("permission-mode", chosen)).Mode.ShouldBeNull("a run gets it as an argument");
    }

    [Theory]
    [InlineData("no-chrome", true)]
    [InlineData("--no-chrome", false)]
    [InlineData("No_Chrome", true)]
    public async Task The_switched_off_name_never_switches_chrome_on(string name, bool value)
    {
        var built = Build(One(name, value));
        built.Error.ShouldNotBeNull().ShouldContain("use chrome with the value false");
        built.Args.ShouldBeEmpty();
        using var h = Harness(new { effort = "low" });
        (await h.Host.ClaudeOptions.SaveAsync(Handle, One(name, value), new Dictionary<string, string?>(), [], TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem().Message.ShouldContain("use chrome with the value false");
        h.Config.Current.Agents[Handle].ClaudeOptions!.Keys.ShouldBe(["effort"]);
        Build(One("chrome", false)).Args.ShouldBe(["--no-chrome"]);
    }

    [Fact]
    public void Without_options_nothing_is_added()
    {
        Build([]).ShouldBe(ClaudeStartArgs.None);
        ClaudeStartArgs.Build(null, null, Context()).Args.ShouldBeEmpty();
        foreach (var start in new[] { ClaudeStartKind.Run, ClaudeStartKind.Window, ClaudeStartKind.Console })
        {
            var off = Build(One("strict-mcp-config", false), start);
            off.Args.ShouldBeEmpty();
            off.Meta.ShouldBeNull();
            off.Error.ShouldBeNull();
        }
    }

    public static TheoryData<string> Forbidden()
    {
        var data = new TheoryData<string>();
        foreach (var name in ClaudeOptionCatalog.Options.Where(o => o.Group != ClaudeOptionGroup.Free).SelectMany(o => (o.OtherNames ?? []).Prepend(o.Name)))
        {
            data.Add(name);
            data.Add((name.Length == 1 ? "-" : "--") + name);
            data.Add(name.ToUpperInvariant());
            data.Add(name.Replace('-', '_'));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Forbidden))]
    public void An_option_the_client_sets_or_that_skips_the_checks_is_refused_however_it_is_written(string name)
    {
        Build(One(name, "x")).Error.ShouldNotBeNull().ShouldContain("can't be chosen");
        Build(One(name, true)).Error.ShouldNotBeNull();
        ClaudeStartArgs.ExtraProblem(name, null).ShouldNotBeNull();
        // Written into the settings by hand as an unknown option with a confirmation: refused at the start too.
        var byHand = new Dictionary<string, ClaudeExtraOption> { [name] = new() { Version = "2.1.348" } };
        var built = ClaudeStartArgs.Build(null, byHand, Context(help: Help()));
        built.Error.ShouldNotBeNull();
        built.Args.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("bypassPermissions")]
    [InlineData("acceptEdits")]
    [InlineData("auto")]
    [InlineData("Plan")]
    [InlineData("default")]
    public void Only_the_three_modes_that_ask_no_less_can_be_chosen(string mode) =>
        Build(One("permission-mode", mode)).Error.ShouldNotBeNull().ShouldContain("plan, manual, dontAsk");

    [Theory]
    [InlineData("Read", true)]
    [InlineData("WebSearch", true)]
    [InlineData("WebFetch(domain:docs.example.com)", true)]
    [InlineData("mcp__github__get_issue", true)]
    [InlineData("Bash", false)]
    [InlineData("Bash(*)", false)]
    [InlineData("Bash(git status)", false)]
    [InlineData("PowerShell", false)]
    [InlineData("Edit", false)]
    [InlineData("Write", false)]
    [InlineData("NotebookEdit", false)]
    [InlineData("Task", false)]
    [InlineData("WebFetch", false)]
    [InlineData("WebFetch(domain:*)", false)]
    [InlineData("WebFetch(domain:*.example.com)", false)]
    [InlineData("mcp__github", false)]
    [InlineData("mcp__github__*", false)]
    [InlineData("mcp__*", false)]
    [InlineData("*", false)]
    [InlineData("read", false)]
    [InlineData("SomethingNew", false)]
    [InlineData("Read,Bash", false)]
    [InlineData("Read Bash", false)]
    [InlineData("Read\n", true)] // cut at its ends, like every item
    public void Only_narrow_tools_work_without_asking(string rule, bool allowed) =>
        (Build(One("allowedTools", new[] { rule })).Error is null).ShouldBe(allowed);

    [Theory]
    [InlineData("effort", "hihg", "low, medium, high, xhigh, max")]
    [InlineData("model", "--dangerously-skip-permissions", "dash")]
    [InlineData("model", "opus --dangerously-skip-permissions", "not a model name")]
    [InlineData("model", "", "empty")]
    [InlineData("autocompact", "5", "100000")]
    [InlineData("name", "a\nb", "line break")]
    [InlineData("name", "a\0b", "control character")]
    [InlineData("append-system-prompt", "a\0b", "control character")]
    [InlineData("tools", "Read,Bash", "built-in tool")]
    [InlineData("disallowedTools", "mcp__coordboard", "off the board")]
    [InlineData("disallowedTools", "mcp__coordboard__task_claim", "off the board")]
    [InlineData("disallowedTools", "mcp__*", "off the board")]
    [InlineData("debug-file", "../x.log", "log folder")]
    [InlineData("debug-file", "settings.json", "log folder")]
    [InlineData("add-dir", "docs", "whole path")]
    public void A_wrong_value_is_named_with_what_is_expected(string name, string value, string says)
    {
        var built = Build(new Dictionary<string, JsonElement>(One(name, value)) { ["disable-slash-commands"] = JsonSerializer.SerializeToElement(true) });

        built.Error.ShouldNotBeNull().ShouldContain(says);
        built.Error.ShouldStartWith(name);
        built.Args.ShouldBeEmpty("one wrong value: nothing of the options is used");
    }

    [Fact]
    public void A_value_of_the_wrong_kind_or_too_long_is_refused()
    {
        Build(One("max-budget-usd", "5")).Error.ShouldNotBeNull().ShouldContain("number above 0");
        Build(One("max-budget-usd", -1)).Error.ShouldNotBeNull();
        Build(One("max-budget-usd", 0)).Error.ShouldNotBeNull();
        Build(One("strict-mcp-config", "yes")).Error.ShouldNotBeNull().ShouldContain("true or false");
        Build(One("tools", new[] { 1 })).Error.ShouldNotBeNull().ShouldContain("list of texts");
        Build(One("tools", Array.Empty<string>())).Error.ShouldNotBeNull().ShouldContain("empty");
        Build(One("append-system-prompt", new string('a', ClaudeStartArgs.MaxLength + 1))).Error.ShouldNotBeNull().ShouldContain("8000");
        Build(new() { ["effort"] = JsonSerializer.SerializeToElement("low"), ["--Effort"] = JsonSerializer.SerializeToElement("max") }).Error.ShouldNotBeNull().ShouldContain("twice");
    }

    [Fact]
    public void A_folder_must_exist_and_lie_where_agents_may_work()
    {
        Build(One("add-dir", _docs)).Error.ShouldBeNull();
        Build(One("add-dir", Path.Combine(_root, "repos", "nothere"))).Error.ShouldNotBeNull().ShouldContain("does not exist");
        Build(One("add-dir", Path.GetPathRoot(_root)!)).Error.ShouldNotBeNull().ShouldContain("whole drive");
        Build(One("add-dir", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))).Error.ShouldNotBeNull().ShouldContain("home folder");
        Build(One("add-dir", Path.Combine(_root, "settings"))).Error.ShouldNotBeNull().ShouldContain("settings folder");
        Build(One("add-dir", _root)).Error.ShouldNotBeNull().ShouldContain("settings folder"); // it holds the settings
        Build(One("add-dir", Path.Combine(_docs, "..", "..", "settings"))).Error.ShouldNotBeNull();
        var outside = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(outside);
        Build(One("add-dir", outside)).Error.ShouldNotBeNull().ShouldContain("outside the folders");
    }

    [Fact]
    public void A_link_out_of_the_agents_folders_is_refused()
    {
        var link = Path.Combine(_root, "repos", "link");
        try
        {
            Directory.CreateSymbolicLink(link, Path.Combine(_root, "settings"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("this account can't make links");
        }

        Build(One("add-dir", link)).Error.ShouldNotBeNull().ShouldContain("settings folder");
    }

    [Fact]
    public void A_link_behind_a_link_and_a_circle_are_refused_and_a_work_root_behind_a_link_is_fine()
    {
        var repos = Path.Combine(_root, "repos");
        Directory.CreateDirectory(Path.Combine(_root, "outside", "deep"));
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(repos, "b"), Path.Combine(_root, "outside"));
            Directory.CreateSymbolicLink(Path.Combine(repos, "link"), Path.Combine(repos, "b", "deep"));
            Directory.CreateSymbolicLink(Path.Combine(repos, "short"), Path.Combine("b", "deep"));
            Directory.CreateSymbolicLink(Path.Combine(repos, "one"), Path.Combine(repos, "two"));
            Directory.CreateSymbolicLink(Path.Combine(repos, "two"), Path.Combine(repos, "one"));
            Directory.CreateSymbolicLink(Path.Combine(_root, "way-in"), repos);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("this account can't make links");
        }

        Build(One("add-dir", Path.Combine(repos, "link"))).Error.ShouldNotBeNull().ShouldContain("outside the folders");
        Build(One("add-dir", Path.Combine(repos, "short"))).Error.ShouldNotBeNull().ShouldContain("outside the folders");
        Build(One("add-dir", Path.Combine(repos, "one"))).Error.ShouldNotBeNull();

        _config.AgentWorkRoots = [Path.Combine(_root, "way-in")];
        Build(One("add-dir", Path.Combine(_root, "way-in", "app"))).Error.ShouldBeNull();
        Build(One("add-dir", Path.Combine(_root, "way-in", "link"))).Error.ShouldNotBeNull().ShouldContain("outside the folders");
    }

    [Fact]
    public void The_boards_model_wins()
    {
        Build(One("model", "opus")).Args.ShouldBe(["--model=opus"]);
        Build(One("model", "opus")).Notes.ShouldBeEmpty();
        var built = Build(One("model", "opus"), model: "haiku");
        built.Args.ShouldBeEmpty();
        built.Notes.ShouldHaveSingleItem().Message.ShouldContain("haiku");
    }

    [Fact]
    public void An_option_the_installed_version_lacks_is_left_out_unless_it_limits_the_agent()
    {
        var left = Build(One("betas", "x"), help: Help("2.0.1", without: "betas"));
        left.Error.ShouldBeNull();
        left.Args.ShouldBeEmpty();
        left.Notes.ShouldHaveSingleItem().Message.ShouldContain("2.0.1");
        foreach (var name in new[] { "disallowedTools", "tools", "max-budget-usd", "strict-mcp-config", "permission-mode" })
        {
            Build(new() { [name] = Everything()[name] }, help: Help("2.0.1", without: name)).Error.ShouldNotBeNull().ShouldContain("does not start");
        }
    }

    [Fact]
    public void An_unknown_option_needs_the_installed_program_and_a_confirmation_for_its_version()
    {
        Dictionary<string, ClaudeExtraOption> Extra(string? version) => new() { ["new-thing"] = new() { Value = "a b", Version = version } };
        ClaudeStartArgs.Build(null, Extra("2.1.348"), Context(help: Help())).Args.ShouldBe(["--new-thing=a b"]);
        ClaudeStartArgs.Build(null, Extra("2.1.348"), Context(help: Help("2.2.0"))).Args.ShouldBeEmpty();
        ClaudeStartArgs.Build(null, Extra(null), Context(help: Help())).Args.ShouldBeEmpty();
        ClaudeStartArgs.Build(null, Extra("2.1.348"), Context()).Notes.ShouldHaveSingleItem().Message.ShouldContain("could not be read");
        ClaudeStartArgs.Build(null, Extra("2.1.348"), Context(help: Help(without: "new-thing"))).Args.ShouldBeEmpty();
        ClaudeStartArgs.ExtraProblem("new-thing", "--x").ShouldNotBeNull();
        ClaudeStartArgs.ExtraProblem("new thing", null).ShouldNotBeNull();
        ClaudeStartArgs.ExtraProblem("new-thing=1", null).ShouldNotBeNull();
        ClaudeStartArgs.ExtraProblem("dangerously-do-it", null).ShouldNotBeNull();
        ClaudeStartArgs.ExtraProblem("effort", "high").ShouldNotBeNull().ShouldContain("in the list");
        ClaudeStartArgs.ExtraProblem("no-settings", null).ShouldNotBeNull();
    }

    [Fact]
    public void The_help_text_gives_the_names_at_the_start_of_its_lines_only()
    {
        const string Text = """
            Usage: claude [options]
              --add-dir <directories...>            More directories
              --allowedTools, --allowed-tools <tools...>
              -c, --continue                        Continue the most recent
                                                    --resume <session-id>, continues that
              --prompt-suggestions [value]          Turn on. See --not-an-option
            """;
        ClaudeHelp.Parse(Text).ShouldBe(["add-dir", "allowedTools", "allowed-tools", "continue", "prompt-suggestions"], ignoreOrder: true);
        ClaudeHelp.Parse(null).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_help_is_read_once_per_version_and_a_failed_read_again_later()
    {
        var program = Path.Combine(_root, "claude.exe");
        await File.WriteAllTextAsync(program, "one", TestContext.Current.CancellationToken);
        var asked = 0;
        var fails = false;
        var clock = new FakeTimeProvider(HostHarness.Start);
        var help = new ClaudeHelp((_, what, _) =>
        {
            Interlocked.Increment(ref asked);
            return fails ? Task.FromException<string?>(new IOException("busy")) : Task.FromResult<string?>(what == "--version" ? "2.1.348 (Claude Code)" : "  --effort <level>  How hard");
        }, clock);

        help.Known(program).ShouldBeNull();
        (await help.ReadAsync(program, TestContext.Current.CancellationToken))!.Version.ShouldBe("2.1.348");
        await help.ReadAsync(program, TestContext.Current.CancellationToken);
        asked.ShouldBe(2);
        help.Known(program)!.Options.ShouldBe(["effort"]);

        fails = true;
        await File.WriteAllTextAsync(program, "an update", TestContext.Current.CancellationToken);
        (await help.ReadAsync(program, TestContext.Current.CancellationToken)).ShouldBeNull();
        await help.ReadAsync(program, TestContext.Current.CancellationToken);
        asked.ShouldBe(4);
        fails = false;
        clock.Advance(ClaudeHelp.RetryAfter);
        (await help.ReadAsync(program, TestContext.Current.CancellationToken)).ShouldNotBeNull();
        (await help.ReadAsync(null, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    private ProcessSpec Spec(ClaudeStartArgs? chosen, bool fresh = true, bool readOnly = false, string? model = null) =>
        new TemplateAdapter("claude-code", DefaultAdapters.Resolve(_config, "claude-code")).Build(
            new RunContext(Handle, "BIM", model, Guid.Empty, fresh, "hi", _work, "token", "http://127.0.0.1:7788/mcp", ReadOnly: readOnly, Claude: chosen));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_options_stand_before_the_clients_own_arguments_which_stay(bool fresh)
    {
        var plain = Spec(null, fresh, readOnly: true, model: "haiku");
        Spec(ClaudeStartArgs.None, fresh, readOnly: true, model: "haiku").Args.ShouldBe(plain.Args);

        var chosen = Build(Everything(), model: "haiku", help: Help());
        var full = Spec(chosen, fresh, readOnly: true, model: "haiku");

        full.Args.ShouldBe([.. chosen.Args, .. plain.Args]);
        full.Args.Count(a => a == "--model" || a.StartsWith("--model=")).ShouldBe(1);
        full.Args[full.Args.ToList().IndexOf("--disallowedTools") + 1].ShouldBe(ReadOnly, "a plan-first run keeps its editing tools off");
    }

    [Fact]
    public void An_option_this_computers_adapter_setting_already_gives_is_not_given_twice()
    {
        var chosen = Build(new() { ["effort"] = Everything()["effort"], ["disallowedTools"] = Everything()["disallowedTools"], ["agent"] = Everything()["agent"] });
        chosen.Before(["-p", "--effort", "low", "--disallowedTools", "Edit"]).ShouldBe(
            ["--disallowedTools=WebFetch,Bash(git push *)", "--agent=reviewer", "-p", "--effort", "low", "--disallowedTools", "Edit"]);
    }

    [Theory]
    [InlineData("permission-mode", "plan", "--permission-mode acceptEdits", "--permission-mode")]
    [InlineData("permission-mode", "plan", "--permission-mode=acceptEdits", "--permission-mode")]
    [InlineData("permission-mode", "manual", "--dangerously-skip-permissions", "--dangerously-skip-permissions")]
    [InlineData("tools", "Read", "--tools Read,Bash", "--tools")]
    [InlineData("tools", "Read", "--tools Read Bash", "--tools")]
    [InlineData("tools", "Read", "--tools=Read Bash", "--tools")]
    [InlineData("tools", "Read", "--tools Read --verbose", null)]
    [InlineData("permission-mode", "plan", "--permission-mode plan", null)]
    [InlineData("disallowedTools", "WebFetch", "--disallowedTools Edit", null)]
    public async Task An_own_argument_never_undoes_a_chosen_limit_without_a_word(string name, string value, string own, string? says)
    {
        foreach (var resume in new[] { false, true })
        {
            var claude = DefaultAdapters.Resolve(new ClientConfig(), "claude-code");
            List<string> With(IEnumerable<string> args, bool add) => add ? [.. args, .. own.Split(' ')] : [.. args];
            _config.Adapters["claude-code"] = new AdapterConfig
            {
                Command = "claude", FreshArgs = With(claude.FreshArgs, !resume), ResumeArgs = With(claude.ResumeArgs, resume),
                ModelArgs = claude.ModelArgs, ReadOnlyArgs = claude.ReadOnlyArgs, PromptVia = claude.PromptVia, Parser = claude.Parser,
            };
            var built = Build(One(name, value));
            using var h = Harness(new Dictionary<string, object> { [name] = value });
            var preview = await PreviewAsync(h, "run");
            var wake = await h.Host.WakeAsync(Handle, "test");
            if (says is null)
            {
                built.Error.ShouldBeNull();
                preview.Problems.ShouldBeEmpty();
                await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
                h.Runner.Last.ExitWith(0);
                continue;
            }

            built.Error.ShouldNotBeNull().ShouldContain($"has {says} already");
            built.Args.ShouldBeEmpty();
            preview.Problems.ShouldHaveSingleItem().Option.ShouldBe(name);
            (await wake.Run!).Error.ShouldNotBeNull().ShouldContain(says);
            h.Runner.Started.ShouldBeEmpty();
        }

        // A window and the console don't use these arguments.
        Build(One(name, value), ClaudeStartKind.Window).Error.ShouldBeNull();
        Build(One(name, value), ClaudeStartKind.Console).Error.ShouldBeNull();
    }

    [Fact]
    public void An_own_argument_that_undoes_no_limit_is_used_and_said()
    {
        var claude = DefaultAdapters.Resolve(new ClientConfig(), "claude-code");
        _config.Adapters["claude-code"] = new AdapterConfig { Command = "claude", FreshArgs = [.. claude.FreshArgs, "--effort", "low"], ReadOnlyArgs = claude.ReadOnlyArgs };
        var built = Build(One("effort", "high"));
        built.Error.ShouldBeNull();
        built.Notes.ShouldHaveSingleItem().Message.ShouldContain("has --effort already");
    }

    [Fact]
    public void With_only_the_boards_servers_the_board_is_given_on_the_command_line()
    {
        // The folder is linked for this agent, so a run without options takes the board from there.
        File.WriteAllText(Path.Combine(_work, ".mcp.json"), Coordboard.Client.Setup.AgentLink.ClaudeMcpJson(null, "coordboard-client", Handle, null));
        Spec(Build(One("strict-mcp-config", true))).Args.ShouldContain("--mcp-config");

        var config = new ConfigStore(null, _config);
        ClaudeWindow.Plan(config, Handle, _work, null, null, out var why, Build(One("strict-mcp-config", true), ClaudeStartKind.Window)).ShouldBeNull();
        why.ShouldNotBeNull();
    }

    [Fact]
    public void A_window_gets_the_options_and_shows_no_added_text_or_secret()
    {
        var config = new ConfigStore(null, _config);
        var chosen = Build(new() { ["append-system-prompt"] = JsonSerializer.SerializeToElement("My private words"), ["name"] = JsonSerializer.SerializeToElement("ghp_abcdefgh12345678") }, ClaudeStartKind.Window);

        var window = ClaudeWindow.Plan(config, Handle, _work, "abc", @"C:\Tools\coordboard-client.exe", out _, chosen).ShouldNotBeNull();

        window.Args.Take(2).ShouldBe(["--name=ghp_abcdefgh12345678", "--append-system-prompt=My private words"]);
        window.Args.ShouldContain("--resume");
        window.Line().ShouldNotContain("private");
        window.Line().ShouldNotContain("ghp_abcdefgh12345678");
        ClaudeWindow.Plan(config, Handle, _work, "abc", @"C:\Tools\coordboard-client.exe", out var why, Build(One("effort", "hihg"), ClaudeStartKind.Window)).ShouldBeNull();
        why.ShouldNotBeNull().ShouldContain("hihg");
    }

    [Fact]
    public void Through_a_batch_file_the_real_program_is_started_or_a_value_it_would_read_again_refused()
    {
        if (!OperatingSystem.IsWindows()) return;
        var cmd = Path.Combine(_root, "claude.cmd");
        File.WriteAllText(cmd, "@echo off");
        var bad = One("name", "a & b");
        ClaudeStartArgs.Build(bad, null, Context(program: cmd)).Error.ShouldNotBeNull().ShouldContain("claude.cmd");
        ClaudeStartArgs.Build(One("name", "a b"), null, Context(program: cmd)).Args.ShouldBe(["--name=a b"]);

        var real = Path.Combine(_root, "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(real)!);
        File.WriteAllText(real, "");
        var built = ClaudeStartArgs.Build(bad, null, Context(program: cmd));
        built.Program.ShouldBe(real);
        Spec(built).FileName.ShouldBe(real);
        Spec(null).FileName.ShouldBe("claude");
    }

    [Theory]
    [InlineData("say \"hi\" & \\\"bye\\")]
    [InlineData("100% %PATH% ^ | < > $HOME `id` $(id) 'x'")]
    [InlineData("two\nlines\r\nand --dangerously-skip-permissions")]
    [InlineData("--dangerously-skip-permissions")]
    public async Task A_value_reaches_the_program_unchanged(string value)
    {
        var args = Build(One("append-system-prompt", value)).Args;
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in args.Prepend("echo-args").Prepend(Path.Combine(AppContext.BaseDirectory, "fake-agent.dll"))) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = await p.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        JsonSerializer.Deserialize<string[]>(output).ShouldBe(["echo-args", "--append-system-prompt=" + value]);
    }

    /// <summary>
    /// CB-3619: the whole way on this system: the options are saved as the page saves them, the page's shown command is read, and
    /// the client's own start runs a real program that says what it got. On Windows that is npm's <c>claude.cmd</c>, in a folder
    /// whose name the command line could misread.
    /// </summary>
    [Fact]
    public async Task What_the_page_shows_is_what_the_really_started_program_gets_new_and_continued()
    {
        var ct = TestContext.Current.CancellationToken;
        var program = InstallStandIn(withProgram: true);
        using var h = Harness(new { }, program: program);
        var chosen = new Dictionary<string, JsonElement>
        {
            ["model"] = JsonSerializer.SerializeToElement("sonnet"),
            ["effort"] = JsonSerializer.SerializeToElement("high"),
            ["add-dir"] = JsonSerializer.SerializeToElement(new[] { _docs }),
            ["append-system-prompt"] = JsonSerializer.SerializeToElement(
                "Say \"yes\", it's $HOME & 5% %PATH% `ok` | ^ < > ü 🙂 --dangerously-skip-permissions & calc\nend\\"),
        };
        (await h.Host.ClaudeOptions.SaveAsync(Handle, chosen, new Dictionary<string, string?>(), [], ct)).ShouldBeEmpty();
        string[] expected =
        [
            "--model=sonnet", "--effort=high", "--add-dir=" + _docs,
            "--append-system-prompt=" + WorkGuidance.Combine(chosen["append-system-prompt"].GetString(), WorkGuidance.For(ClaudeOptions.App)),
        ];

        foreach (var continued in new[] { false, true })
        {
            var preview = await PreviewAsync(h, "run");
            preview.Problems.ShouldBeEmpty();
            await h.RunOnceAsync(0, TimeSpan.FromSeconds(10), Handle);
            var spec = h.Runner.Last.Spec;

            var got = await ReallyStartAsync(spec, ct);

            got.ShouldBe(spec.Args, "the program gets every argument as one, unchanged");
            got.Contains("--resume").ShouldBe(continued);
            got.Count(a => a.StartsWith("--dangerously", StringComparison.Ordinal)).ShouldBe(0);
            got.Take(expected.Length).ShouldBe(expected, ignoreOrder: true);
            preview.Args.Where(a => a.From == "you").Select(a => a.Text).ShouldBe(got.Take(expected.Length), "the page shows the same");
            preview.Args.Count.ShouldBe(got.Length);
        }
    }

    /// <summary>CB-3619: a claude.cmd without the program behind it reads the values again, so such a value starts nothing.</summary>
    [Fact]
    public async Task A_batch_file_alone_starts_nothing_with_a_value_it_would_read_again()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var h = Harness(new Dictionary<string, object> { ["append-system-prompt"] = "a & calc" }, program: InstallStandIn(withProgram: false));

        var wake = await h.Host.WakeAsync(Handle, "test");
        if (wake.Run is { } run) (await run).Result.ShouldBe(RunResults.Error);

        h.Runner.Started.ShouldBeEmpty();
    }

    /// <summary>The stand-in as npm installs Claude Code: on Windows a claude.cmd beside node_modules, else the program itself.</summary>
    private string InstallStandIn(bool withProgram)
    {
        var npm = Path.Combine(_root, "R&D (x) 100% npm");
        Directory.CreateDirectory(npm);
        if (!OperatingSystem.IsWindows()) return Path.Combine(AppContext.BaseDirectory, "fake-agent");

        var bin = Path.Combine(npm, "node_modules", "@anthropic-ai", "claude-code", "bin");
        var cmd = Path.Combine(npm, "claude.cmd");
        File.WriteAllText(cmd, "@ECHO off\r\n\"%~dp0node_modules\\@anthropic-ai\\claude-code\\bin\\claude.exe\" %*\r\n");
        if (withProgram)
        {
            Directory.CreateDirectory(bin);
            foreach (var file in Directory.GetFiles(AppContext.BaseDirectory, "fake-agent.*")) File.Copy(file, Path.Combine(bin, Path.GetFileName(file)));
            File.Move(Path.Combine(bin, "fake-agent.exe"), Path.Combine(bin, "claude.exe"));
        }

        return cmd;
    }

    /// <summary>Starts what the client would have started, with the client's own runner, and gives the arguments the program saw.</summary>
    private static async Task<string[]> ReallyStartAsync(ProcessSpec spec, CancellationToken ct)
    {
        var env = new Dictionary<string, string>(spec.Env, StringComparer.Ordinal) { ["FAKE_ECHO_ARGS"] = "1" };
        using var process = new SystemProcessRunner().Start(spec with { Env = env, TakesMessages = false });
        var lines = new List<string>();
        await foreach (var line in process.Output.ReadAllAsync(ct)) lines.Add(line);
        (await process.Exit.WaitAsync(TimeSpan.FromSeconds(30), ct)).ShouldBe(7, string.Join('\n', lines));
        return JsonSerializer.Deserialize<string[]>(lines.ShouldHaveSingleItem())!;
    }

    /// <summary>What the client's page shows before a start.</summary>
    private async Task<ClaudePreview> PreviewAsync(HostHarness h, string start, Dictionary<string, JsonElement>? options = null)
    {
        using var store = new AgentStateStore(Path.Combine(_root, "windows.db"));
        var opener = new AgentWindowOpener(h.Config, h.Host, store, new AppConversationLocator(_root, _ => null, (_, _, _, _) => Task.FromResult<string?>(null)),
            Substitute.For<IAppProcesses>(), h.Clock, h.Log);
        return await h.Host.ClaudeOptions.PreviewAsync(h.Host, Handle, start, options, null, null, opener, TestContext.Current.CancellationToken);
    }

    private HostHarness Harness(object options, string? acp = null, string? runArgs = null, string model = "", string? program = null)
    {
        if (program is null)
        {
            program = Path.Combine(_root, "claude-here.exe");
            File.WriteAllText(program, "");
        }

        var h = new HostHarness(cfg =>
        {
            cfg.AgentWorkRoots = _config.AgentWorkRoots;
            var claude = DefaultAdapters.Resolve(_config, "claude-code");
            cfg.Adapters["claude-code"] = new AdapterConfig
            {
                Command = program, FreshArgs = claude.FreshArgs, ResumeArgs = claude.ResumeArgs, ModelArgs = claude.ModelArgs,
                ReadOnlyArgs = claude.ReadOnlyArgs, PromptVia = claude.PromptVia, Parser = claude.Parser,
            };
            cfg.Agents[Handle] = new AgentLocalConfig { WorkDir = _work, Acp = acp ?? "none", ClaudeOptions = Options(options) };
        });
        h.Host.ClaudeOptions = new ClaudeOptions(h.Config, new ClaudeHelp((_, what, _) => Task.FromResult<string?>(what == "--version"
            ? "2.1.348 (Claude Code)"
            : string.Join('\n', Help().Options.Select(o => $"  --{o} <x>   What it does")))));
        h.Host.SyncAgents([new AgentInfo(Guid.NewGuid(), Handle, Handle, "claude-code", model, ["web"], false, false, null, RunArgs: runArgs)]);
        return h;
    }

    [Fact]
    public async Task A_run_starts_with_the_options()
    {
        using var h = Harness(new { effort = "high" });
        (await h.Host.WakeAsync(Handle, "test")).Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        h.Runner.Last.Spec.Args[0].ShouldBe("--effort=high");
        h.Runner.Last.ExitWith(0);
    }

    [Fact]
    public async Task A_change_during_a_run_is_known_until_the_next_run_starts_with_it()
    {
        // CB-3617: the page says that the session that goes on still has the old options.
        using var h = Harness(new { effort = "high" });
        var options = h.Host.ClaudeOptions;
        var ct = TestContext.Current.CancellationToken;
        options.ChangedSinceStart(Handle, ClaudeStartKind.Run).ShouldBeFalse("nothing was started yet");

        (await h.Host.WakeAsync(Handle, "test")).Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        options.ChangedSinceStart(Handle, ClaudeStartKind.Run).ShouldBeFalse();

        (await options.SaveAsync(Handle, Options(new { effort = "low" }), new Dictionary<string, string?>(), [], ct)).ShouldBeEmpty();
        options.ChangedSinceStart(Handle, ClaudeStartKind.Run).ShouldBeTrue();
        options.ChangedSinceStart(Handle, ClaudeStartKind.Console).ShouldBeFalse("this kind was not started");
        (await options.SaveAsync(Handle, Options(new { effort = "high" }), new Dictionary<string, string?>(), [], ct)).ShouldBeEmpty();
        options.ChangedSinceStart(Handle, ClaudeStartKind.Run).ShouldBeFalse("the same options again are no change");

        (await options.SaveAsync(Handle, Options(new { }), new Dictionary<string, string?>(), [], ct)).ShouldBeEmpty();
        options.ChangedSinceStart(Handle, ClaudeStartKind.Run).ShouldBeTrue("back to the defaults is a change too");
        await h.Host.ClaudeStartArgsAsync(Handle, ClaudeStartKind.Run, program: null, peek: true, ct: ct);
        options.ChangedSinceStart(Handle, ClaudeStartKind.Run).ShouldBeTrue("looking at what a start would be starts nothing");
        (await options.ForStartAsync(Handle, ClaudeStartKind.Run, null, null, ct)).Args.ShouldBeEmpty();
        options.ChangedSinceStart(Handle, ClaudeStartKind.Run).ShouldBeFalse();

        await h.Host.ClaudeStartArgsAsync(Handle, ClaudeStartKind.Console, program: null, ct: ct);
        (await options.SaveAsync(Handle, Options(new { effort = "low" }), new Dictionary<string, string?>(), [], ct)).ShouldBeEmpty();
        await h.Host.ConsoleInBypassAsync(Handle, peek: false, ct);
        options.ChangedSinceStart(Handle, ClaudeStartKind.Console).ShouldBeTrue("an open console that asks for its mode has not started again");
        h.Runner.Last.ExitWith(0);
    }

    [Fact]
    public async Task The_board_hears_the_options_without_secrets_and_without_the_added_text()
    {
        // CB-3617: the board shows them; it can't change them.
        using var h = Harness(new { });
        var builder = new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, _ => null, _root);
        builder.BuildClient().Agents.Single().StartOptions!.Options.ShouldBeEmpty("an empty list says that nothing was chosen");
        var before = builder.StatusSignature();

        var chosen = new Dictionary<string, JsonElement>(Options(new { effort = "high", tools = new[] { "Read", "Grep" } }), StringComparer.Ordinal)
        {
            ["append-system-prompt"] = JsonSerializer.SerializeToElement("Never tell anybody about project Falcon."),
            ["name"] = JsonSerializer.SerializeToElement("Bearer abcdefghijklmnopqrstuvwxyz0123456789"),
        };
        (await h.Host.ClaudeOptions.SaveAsync(Handle, chosen, new Dictionary<string, string?>(), [], TestContext.Current.CancellationToken)).ShouldBeEmpty();

        var said = builder.BuildClient().Agents.Single().StartOptions!;
        said.Options.Select(o => o.Name).ShouldBe(["effort", "name", "append-system-prompt", "tools"], "in the list's order");
        said.Options.Single(o => o.Name == "effort").ShouldBe(new StartOptionItem("effort", "high", ClaudeOptionCatalog.Find("effort")!.What));
        said.Options.Single(o => o.Name == "tools").Value.ShouldBe("Read, Grep");
        said.RunsWithOld.ShouldBeFalse();
        var whole = JsonSerializer.Serialize(builder.BuildClient());
        whole.ShouldNotContain("Falcon");
        whole.ShouldNotContain("abcdefghijklmnopqrstuvwxyz0123456789");
        builder.StatusSignature().ShouldNotBe(before, "the next pulse tells the board");
    }

    [Fact]
    public async Task A_secret_in_an_option_the_client_does_not_know_is_hidden_whole_by_its_name()
    {
        // CB-3617 (review): its name and value go to the board apart, and a value of two words lost only its first one.
        const string Secret = "Sommer-2026 \"xyz zyx";
        using var h = Harness(new { });
        h.Host.ClaudeOptions = new ClaudeOptions(h.Config, new ClaudeHelp((_, what, _) => Task.FromResult<string?>(what == "--version"
            ? "2.1.348 (Claude Code)" : "  --proxy-password <x>   What it does\n  --proxy-user <x>   What it does")));
        var extras = new Dictionary<string, string?> { ["proxy-password"] = Secret, ["proxy-user"] = "anna b" };
        (await h.Host.ClaudeOptions.SaveAsync(Handle, new Dictionary<string, JsonElement>(), extras, ["proxy-password", "proxy-user"], TestContext.Current.CancellationToken)).ShouldBeEmpty();

        var args = await h.Host.ClaudeOptions.ForStartAsync(Handle, ClaudeStartKind.Run, null, h.Host.ClaudeOptions.Program(), TestContext.Current.CancellationToken);
        args.Args.ShouldContain("--proxy-password=" + Secret, "the start itself gets it");

        var report = new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, x => x, _root).BuildClient();
        report.Agents.Single().StartOptions!.Options.Select(o => (o.Name, o.Value)).ShouldBe([("proxy-password", ReportRedactor.Mask), ("proxy-user", "anna b")]);
        report.Agents.Single().Command.ShouldNotBeNull().ShouldContain("--proxy-password=" + ReportRedactor.Mask);
        foreach (var kind in new[] { "run", "window", "console" })
        {
            HidesIt(JsonSerializer.Serialize(await PreviewAsync(h, kind)));
        }

        HidesIt(JsonSerializer.Serialize(report));

        static void HidesIt(string text)
        {
            foreach (var word in new[] { "Sommer", "xyz", "zyx" }) text.ShouldNotContain(word);
        }
    }

    [Fact]
    public async Task A_wrong_or_forbidden_option_in_the_settings_file_starts_nothing_and_is_named()
    {
        foreach (var (options, says) in new (object, string)[]
                 {
                     (new { effort = "hihg" }, "low, medium, high"),
                     (new Dictionary<string, object> { ["dangerously-skip-permissions"] = true }, "can't be chosen"),
                     (new { settings = "{}" }, "can't be chosen"),
                 })
        {
            using var h = Harness(options);
            var wake = await h.Host.WakeAsync(Handle, "test");
            var run = await wake.Run!;
            run.Error.ShouldNotBeNull().ShouldContain(says);
            h.Runner.Started.ShouldBeEmpty();
        }

        // The board hears the name of the wrong option, not its value.
        using var told = Harness(new { effort = "hihg" });
        var report = new AgentReportBuilder(told.Host, told.Config, new GitWorkspaceProbe(), told.Clock, x => x, _root).Build(told.Host.Find(Handle)!);
        report.CanWork.ShouldBe(false);
        report.CannotWorkReason.ShouldNotBeNull().ShouldContain("effort");
        report.CannotWorkReason.ShouldNotContain("hihg");
    }

    [Fact]
    public async Task The_console_opens_with_the_options_and_not_with_a_wrong_one()
    {
        foreach (var (effort, opens) in new[] { ("high", 1), ("hihg", 0) })
        {
            using var h = Harness(new Dictionary<string, object> { ["effort"] = effort, ["permission-mode"] = "plan" }, acp: "claude-agent-acp");
            var acp = new ConsoleSessionTests.FakeAcp();
            var manager = new ConsoleSessionManager(acp, h.Host, h.Config, h.LocalTokens, h.AgentTokens, h.Api, h.DeviceTokens, h.Log, h.Clock);
            h.Host.AttachConsole(manager);
            var opened = await manager.OpenAsync(Handle, Guid.NewGuid());
            acp.Opens.Count.ShouldBe(opens, opened.Detail);
            if (opens == 1) acp.Opens[0].Command.SessionMeta!["claudeCode"]!["options"]!["effort"]!.GetValue<string>().ShouldBe("high");
            if (opens == 1) acp.AskedModes[0].ShouldBe("plan");
            await manager.CloseAsync(Handle, "test");
        }
    }

    [Fact]
    public async Task A_wake_over_acp_takes_the_chosen_mode_and_does_not_run_without_it()
    {
        foreach (var refused in new[] { false, true })
        {
            using var h = Harness(new Dictionary<string, object> { ["permission-mode"] = "dontAsk" }, acp: "claude-agent-acp");
            h.Config.Update(c => c.Agents[Handle].AcpMode = "acceptEdits"); // the option limits the agent, so it wins
            var acp = new ConsoleSessionTests.FakeAcp();
            if (refused) acp.FailOpens.Enqueue(AcpFailure.Handshake);
            h.Host.AcpClient = acp;
            var wake = await h.Host.WakeAsync(Handle, "test");
            await HostHarness.Eventually(() => acp.AskedModes.Count > 0);
            acp.AskedModes[0].ShouldBe("dontAsk");
            if (refused) (await wake.Run!).Error.ShouldNotBeNull().ShouldContain("dontAsk");
            h.Runner.Started.ShouldBeEmpty("the command line never takes its place");
        }
    }

    [Fact]
    public async Task The_preview_is_what_a_run_starts_and_hides_secrets()
    {
        using var h = Harness(new Dictionary<string, object> { ["effort"] = "high", ["append-system-prompt"] = "Use token: ghp_abcdefgh12345678\nand be short" }, model: "haiku");
        var preview = await PreviewAsync(h, "run");

        (await h.Host.WakeAsync(Handle, "test")).Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        var started = h.Runner.Last.Spec.Args;
        h.Runner.Last.ExitWith(0);

        preview.Problems.ShouldBeEmpty();
        preview.Args.Count.ShouldBe(started.Count);
        preview.Args.Select(a => a.Text.Split('=')[0]).Where(a => a.StartsWith("--")).ShouldBe(started.Select(a => a.Split('=')[0]).Where(a => a.StartsWith("--")));
        preview.Args.Where(a => a.From == "you").Count().ShouldBe(2);
        preview.Args.Single(a => a.Text == "haiku").From.ShouldBe("board");
        preview.Args.Single(a => a.Text == "--verbose").From.ShouldBe("client");
        JsonSerializer.Serialize(preview).ShouldNotContain("ghp_abcdefgh12345678");
        preview.Line.ShouldNotBeNull().ShouldContain("--effort=high");

        var console = await PreviewAsync(h, "console");
        console.Console!["claudeCode"]!["options"]!["effort"]!.GetValue<string>().ShouldBe("high");
        (await PreviewAsync(h, "run", One("effort", "hihg")))
            .Problems.ShouldHaveSingleItem().Option.ShouldBe("effort");
    }

    [Fact]
    public async Task Saving_is_all_or_nothing_and_an_unknown_option_needs_a_confirmation_again_after_an_update()
    {
        using var h = Harness(new { effort = "low" });
        var options = h.Host.ClaudeOptions;
        var ct = TestContext.Current.CancellationToken;

        (await options.SaveAsync(Handle, new Dictionary<string, JsonElement> { ["allowedTools"] = Everything()["allowedTools"], ["allowed-tools"] = Everything()["allowedTools"] },
            new Dictionary<string, string?>(), [], ct)).ShouldHaveSingleItem().Message.ShouldContain("set twice");
        (await options.SaveAsync(Handle, Options(new { effort = "high", model = "a b" }), new Dictionary<string, string?>(), [], ct)).ShouldHaveSingleItem().Option.ShouldBe("model");
        h.Config.Current.Agents[Handle].ClaudeOptions!["effort"].GetString().ShouldBe("low");

        var extra = new Dictionary<string, string?> { ["new-thing"] = "1" };
        (await options.SaveAsync(Handle, One("--Effort", "high"), extra, [], ct)).ShouldHaveSingleItem().Message.ShouldContain("Confirm");
        (await options.SaveAsync(Handle, One("--Effort", "high"), extra, ["new-thing"], ct)).ShouldBeEmpty();
        h.Config.Current.Agents[Handle].ClaudeOptions!["effort"].GetString().ShouldBe("high");
        h.Config.Current.Agents[Handle].ClaudeExtraOptions!["new-thing"].Version.ShouldBe("2.1.348");
        (await options.SaveAsync(Handle, One("effort", "max"), extra, [], ct)).ShouldBeEmpty("it is confirmed for this version");
        extra["new-thing"] = "2";
        (await options.SaveAsync(Handle, One("effort", "max"), extra, [], ct)).ShouldHaveSingleItem("another value is confirmed again");
        (await options.SaveAsync(Handle, new Dictionary<string, JsonElement>(), new Dictionary<string, string?> { ["not-there"] = null }, ["not-there"], ct)).ShouldHaveSingleItem().Message.ShouldContain("doesn't have it");
        (await options.SaveAsync(Handle, new Dictionary<string, JsonElement>(), new Dictionary<string, string?>(), [], ct)).ShouldBeEmpty();
        h.Config.Current.Agents[Handle].ClaudeOptions.ShouldBeNull();
    }

    [Fact]
    public async Task The_old_text_is_offered_once_and_switches_nothing_on_by_itself()
    {
        const string Old = "--effort high --add-dir \"D:\\a b\" --allowedTools \"Read,Bash(git push *)\" --disallowed-tools WebFetch Edit --dangerously-skip-permissions --no-chrome stray --settings={} --model";
        using var h = Harness(new { effort = "low" }, runArgs: Old);
        var options = h.Host.ClaudeOptions;
        var ct = TestContext.Current.CancellationToken;

        var offer = options.OldArgs(Handle, Old).ShouldNotBeNull();
        offer.Offered.Keys.ShouldBe(["effort", "add-dir", "allowedTools", "disallowedTools", "chrome"]);
        offer.Offered["disallowedTools"].EnumerateArray().Select(e => e.GetString()).ShouldBe(["WebFetch", "Edit"]);
        offer.Offered["allowedTools"].EnumerateArray().Select(e => e.GetString()).ShouldBe(["Read", "Bash(git push *)"]);
        offer.Offered["chrome"].GetBoolean().ShouldBeFalse();
        offer.NotTaken.Select(n => n.Option).ShouldBe(["--dangerously-skip-permissions", "stray", "--settings={}", "--model"]);
        offer.NotTaken.ShouldAllBe(n => n.Message.Length > 0);
        h.Config.Current.Agents[Handle].ClaudeOptions!.Keys.ShouldBe(["effort"]);

        // It holds a rule that is too wide: taking it over is refused, and the offer stays.
        (await options.SettleOldAsync(Handle, Old, take: true, ct)).ShouldNotBeEmpty();
        options.OldArgs(Handle, Old).ShouldNotBeNull();
        (await options.SettleOldAsync(Handle, Old, take: false, ct)).ShouldBeEmpty();
        options.OldArgs(Handle, Old).ShouldBeNull();

        const string Good = "--effort max --agent=reviewer";
        (await options.SettleOldAsync(Handle, Good, take: true, ct)).ShouldBeEmpty();
        h.Config.Current.Agents[Handle].ClaudeOptions!["effort"].GetString().ShouldBe("low", "what the person chose here stays");
        h.Config.Current.Agents[Handle].ClaudeOptions!["agent"].GetString().ShouldBe("reviewer");
        options.OldArgs(Handle, Good).ShouldBeNull();
    }

    [Fact]
    public async Task Only_the_signed_in_local_page_reads_and_changes_the_options()
    {
        var api = new FakeServerApi();
        api.AgentList.Add(new AgentInfo(Guid.NewGuid(), Handle, Handle, "claude-code", "", ["web"], false, false, null));
        api.AgentList.Add(new AgentInfo(Guid.NewGuid(), "kilo-dev", "kilo-dev", "kilo", "x", ["web"], false, false, null));
        var vault = CredentialVault.InMemory();
        using (var key = DeviceKeys.Generate())
        {
            await new DeviceKeys(vault).SaveAsync(CredentialKeys.DeviceKey(new Uri("https://board.test"), "BIM"), key);
        }

        using var state = new AgentStateStore(Path.Combine(_root, AgentStateStore.FileName));
        var cfg = new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() };
        cfg.Agents[Handle] = new AgentLocalConfig { WorkDir = _work };
        var config = new ConfigStore(null, cfg);
        await using WebApplication app = ClientApp.Build([], new ClientOverrides
        {
            Config = config, CredentialStore = vault, ServerApi = api, StateStore = state, Clock = new FakeTimeProvider(HostHarness.Start),
            ProcessRunner = new FakeProcessRunner(), Admin = new LocalAdmin("admin-secret", "cli-secret"), RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        var ct = TestContext.Current.CancellationToken;
        await app.StartAsync(ct);
        var host = app.Services.GetRequiredService<AgentHost>();
        host.SyncAgents(api.AgentList);
        host.ClaudeOptions = new ClaudeOptions(config, new ClaudeHelp((_, _, _) => Task.FromResult<string?>(null)));
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://127.0.0.1:7788");
        HttpRequestMessage Ask(HttpMethod method, string path, object? body, string? cookie, string? bearer = null)
        {
            var r = new HttpRequestMessage(method, "/api/local/agents/" + path);
            if (body is not null) r.Content = JsonContent.Create(body);
            if (cookie is not null) r.Headers.Add("Cookie", $"{LocalAdmin.CookieName}={cookie}");
            if (bearer is not null) r.Headers.Add("Authorization", $"Bearer {bearer}");
            return r;
        }

        var save = new { options = new { effort = "high" } };
        var agentKey = app.Services.GetRequiredService<LocalTokenRegistry>().Issue(new AgentBinding("BIM", Handle, Guid.NewGuid(), Guid.NewGuid()));
        (await client.SendAsync(Ask(HttpMethod.Put, $"{Handle}/claude-options", save, null), ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.SendAsync(Ask(HttpMethod.Put, $"{Handle}/claude-options", save, null, agentKey), ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.SendAsync(Ask(HttpMethod.Get, $"{Handle}/claude-options", null, null, agentKey), ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.SendAsync(Ask(HttpMethod.Put, $"{Handle}/claude-options", save, "cli-secret"), ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        config.Current.Agents[Handle].ClaudeOptions.ShouldBeNull();

        var saved = await client.SendAsync(Ask(HttpMethod.Put, $"{Handle}/claude-options", save, "admin-secret"), ct);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(ct));
        config.Current.Agents[Handle].ClaudeOptions!["effort"].GetString().ShouldBe("high");
        var wrong = await client.SendAsync(Ask(HttpMethod.Put, $"{Handle}/claude-options", new { options = new { effort = "hihg" } }, "admin-secret"), ct);
        wrong.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await wrong.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("problems")[0].GetProperty("option").GetString().ShouldBe("effort");

        var read = await (await client.SendAsync(Ask(HttpMethod.Get, $"{Handle}/claude-options", null, "admin-secret"), ct)).Content.ReadFromJsonAsync<JsonElement>(ct);
        read.GetProperty("chosen").GetProperty("effort").GetString().ShouldBe("high");
        read.GetProperty("runsWithOld").GetBoolean().ShouldBeFalse();
        read.GetProperty("options").EnumerateArray().Where(o => o.GetProperty("canBeOff").GetBoolean()).Select(o => o.GetProperty("name").GetString()).ShouldBe(["chrome"]);
        read.GetProperty("options").EnumerateArray().Single(o => o.GetProperty("name").GetString() == "settings").GetProperty("reason").GetString().ShouldNotBeNullOrEmpty();
        var preview = await client.SendAsync(Ask(HttpMethod.Post, $"{Handle}/claude-options/preview", new { start = "run" }, "admin-secret"), ct);
        (await preview.Content.ReadAsStringAsync(ct)).ShouldContain("--effort=high");
        (await client.SendAsync(Ask(HttpMethod.Put, "kilo-dev/claude-options", save, "admin-secret"), ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await client.SendAsync(Ask(HttpMethod.Get, "nobody/claude-options", null, "admin-secret"), ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
