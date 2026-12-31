using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Config;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-656: an install asks the PO first, never runs without approval, names a missing prerequisite, and after approval
/// runs the pinned package, checks --version, saves the path and refreshes the status. A fake runner does every process
/// (no real install) and a fake approval answers the board's decision.
/// </summary>
public sealed class CliInstallTests
{
    [Fact]
    public async Task An_approved_install_runs_the_pinned_package_saves_the_path_and_refreshes_the_status()
    {
        using var temp = new TempDir();
        using var config = NewConfig(temp);
        var runner = new ScriptedRunner(temp);
        var registry = new AgentCliRegistry([new KiloCli()], runner,
            find: _ => runner.Installed ? runner.InstalledPath : null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]),
            recipeInstalls: NoRecipeInstalls,
            configuredPath: name => config.Current.AgentClis.TryGetValue(name, out var p) ? p.Path : null);
        var store = AgentStateStore.InMemory();
        var approval = new FakeApproval();
        var service = new CliInstallService(registry, new CliPathService(config, registry), runner, approval, store, config,
            new FakeTimeProvider(HostHarness.Start));

        var result = await service.InstallAsync("kilo");

        result.Outcome.ShouldBe(CliInstallService.Installed);
        result.Path.ShouldBe(runner.InstalledPath);
        config.Current.AgentClis["kilo-code"].Path.ShouldBe(runner.InstalledPath);
        (await registry.CheckAllAsync()).Single(s => s.Name == "kilo-code").Available.ShouldBeTrue();
        runner.Specs.Any(s => s.Args.Contains("@kilocode/cli@7.8.40")).ShouldBeTrue();
        approval.Seen.ShouldNotBeNull();
        approval.Seen!.Cli.ShouldBe("kilo-code");
        approval.Seen.Source.ShouldContain("@kilocode/cli@7.8.40");
        approval.Seen.Version.ShouldBe("7.8.40");
        store.Actions("BIM", "cli:kilo-code").Select(a => a.Action).ShouldContain("install-requested");
        store.Actions("BIM", "cli:kilo-code").Select(a => a.Action).ShouldContain("install");
    }

    [Fact]
    public async Task CB3177_an_app_installed_by_hand_since_the_check_is_not_asked_for_again()
    {
        using var scope = CommandResolver.Isolate();
        using var temp = new TempDir();
        using var config = NewConfig(temp);
        var runner = new ScriptedRunner(temp);
        var byHand = false;
        var registry = new AgentCliRegistry([new KiloCli()], runner, find: _ => null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>(byHand ? [new(runner.InstalledPath, "npm global")] : []),
            recipeInstalls: NoRecipeInstalls, configuredPath: _ => null);
        var approval = new FakeApproval();
        var service = new CliInstallService(registry, new CliPathService(config, registry), runner, approval, AgentStateStore.InMemory(), config,
            new FakeTimeProvider(HostHarness.Start));
        (await registry.EnsureCheckedAsync()).Single().Available.ShouldBeFalse();

        byHand = true;
        var result = await service.InstallAsync("kilo");

        result.Outcome.ShouldBe(CliInstallService.AlreadyAvailable);
        approval.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task A_refused_install_runs_nothing_and_saves_nothing()
    {
        using var temp = new TempDir();
        using var config = NewConfig(temp);
        var runner = new ScriptedRunner(temp);
        var registry = new AgentCliRegistry([new KiloCli()], runner, find: _ => null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]),
            recipeInstalls: NoRecipeInstalls,
            configuredPath: name => config.Current.AgentClis.TryGetValue(name, out var p) ? p.Path : null);
        var service = new CliInstallService(registry, new CliPathService(config, registry), runner,
            new FakeApproval(new InstallApproval(false, Message: "no")), AgentStateStore.InMemory(), config,
            new FakeTimeProvider(HostHarness.Start));

        var result = await service.InstallAsync("kilo");

        result.Outcome.ShouldBe(CliInstallService.Refused);
        result.Detail.ShouldContain("nothing was installed");
        runner.Specs.Any(s => s.Args.Contains("install")).ShouldBeFalse();
        config.Current.AgentClis.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_missing_prerequisite_is_named_and_nothing_is_asked_or_installed()
    {
        using var temp = new TempDir();
        using var config = NewConfig(temp);
        var runner = new ScriptedRunner(temp) { NpmAvailable = false };
        var registry = new AgentCliRegistry([new KiloCli()], runner, find: _ => null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]),
            recipeInstalls: NoRecipeInstalls,
            configuredPath: name => config.Current.AgentClis.TryGetValue(name, out var p) ? p.Path : null);
        var approval = new FakeApproval();
        var service = new CliInstallService(registry, new CliPathService(config, registry), runner, approval,
            AgentStateStore.InMemory(), config, new FakeTimeProvider(HostHarness.Start));

        var result = await service.InstallAsync("kilo");

        result.Outcome.ShouldBe(CliInstallService.MissingPrerequisite);
        result.Detail.ShouldContain("npm");
        result.Detail.ShouldContain("Node.js");
        approval.Calls.ShouldBe(0);
        runner.Specs.Any(s => s.Args.Contains("install")).ShouldBeFalse();
        config.Current.AgentClis.ShouldBeEmpty();
    }

    [Fact]
    public void The_permission_prompt_answer_is_read_as_allow_deny_or_pending()
    {
        BoardInstallApproval.Parse("""{"behavior":"allow"}""").Approved.ShouldBeTrue();
        BoardInstallApproval.Parse("""{"behavior":"deny","message":"Asked the PO for approval #7 (install-cli). End your turn now."}""")
            .ShouldBe(new InstallApproval(false, Pending: true, Number: 7, Message: "Asked the PO for approval #7 (install-cli). End your turn now."));
        BoardInstallApproval.Parse("""{"behavior":"deny","message":"The PO refused approval #8"}""").Number.ShouldBe(8);
    }

    private const string StillOpen = "Asked the PO for approval #7 (install-cli). End your turn now; the board wakes you when it is decided.";

    /// <summary>CB-1448: the board answers each ask after its own wait; an approval given in a later minute is used, not lost.</summary>
    [Fact]
    public async Task An_approval_given_after_the_first_wait_installs()
    {
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var asks = 0;
        var answer = await BoardInstallApproval.AskUntilDecidedAsync(
            _ =>
            {
                asks++;
                now = now.AddMinutes(2); // the board's wait
                return Task.FromResult<string?>(asks < 3 ? StillOpen : """{"behavior":"allow"}""");
            },
            TimeSpan.FromMinutes(15), TimeSpan.Zero, () => now, CancellationToken.None);

        answer.Approved.ShouldBeTrue();
        asks.ShouldBe(3, "the same request is asked again after each open answer");
    }

    /// <summary>CB-1448: with no answer the window ends pending (the install then says so and names the button again).</summary>
    [Fact]
    public async Task An_approval_nobody_answers_ends_pending_when_the_window_ends()
    {
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var asks = 0;
        var answer = await BoardInstallApproval.AskUntilDecidedAsync(
            _ =>
            {
                asks++;
                now = now.AddMinutes(2);
                return Task.FromResult<string?>(StillOpen);
            },
            TimeSpan.FromMinutes(5), TimeSpan.Zero, () => now, CancellationToken.None);

        answer.Approved.ShouldBeFalse();
        answer.Pending.ShouldBeTrue();
        asks.ShouldBe(3, "asks at minutes 0, 2 and 4; the window ends at minute 6");
    }

    /// <summary>CB-1448: a refusal ends the asking at once; it is not asked again.</summary>
    [Fact]
    public async Task A_refusal_is_not_asked_again()
    {
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var asks = 0;
        var answer = await BoardInstallApproval.AskUntilDecidedAsync(
            _ =>
            {
                asks++;
                return Task.FromResult<string?>("The PO refused approval #8. Don't run it; continue without it or ask on the board.");
            },
            TimeSpan.FromMinutes(15), TimeSpan.Zero, () => now, CancellationToken.None);

        answer.Approved.ShouldBeFalse();
        answer.Pending.ShouldBeFalse();
        asks.ShouldBe(1);
    }

    [Fact]
    public void A_script_install_uses_the_vendors_official_url_and_passes_the_pinned_version()
    {
        var claude = CliInstallCatalog.TryGet("claude-code")!;
        claude.Kind.ShouldBe(CliInstallKind.Script);
        claude.Package.ShouldBeNull();
        claude.Version.ShouldBe("2.1.332");
        var spec = CliInstallCatalog.InstallSpec(claude);
        var text = string.Join(' ', spec.Args);
        text.ShouldContain("2.1.332");
        if (OperatingSystem.IsWindows())
        {
            spec.FileName.ShouldBe("powershell");
            text.ShouldContain("-ExecutionPolicy Bypass");
            text.ShouldContain("https://claude.ai/install.ps1");
        }
        else
        {
            spec.FileName.ShouldBe("bash");
            text.ShouldContain("https://claude.ai/install.sh");
        }

        CliInstallCatalog.InstallerText(claude).ShouldContain("2.1.332");
        var kilo = CliInstallCatalog.TryGet("kilo")!;
        kilo.Kind.ShouldBe(CliInstallKind.Npm);
        CliInstallCatalog.InstallSpec(kilo).Args.ShouldContain("@kilocode/cli@7.8.40");
    }

    [Fact]
    public void Antigravity_is_installable_with_winget_or_its_official_script_and_the_approval_names_the_package_agreements()
    {
        var agy = CliInstallCatalog.TryGet("agy")!;
        agy.Cli.ShouldBe("antigravity");
        agy.Package.ShouldBe("Google.AntigravityCLI");
        agy.SignIn.ShouldContain("agy");
        agy.Version.ShouldBe("1.5.22"); // CB-639: the version is pinned in docs/dev/cli-versions.md
        var spec = CliInstallCatalog.InstallSpec(agy);
        CliInstallCatalog.InstallerText(agy).ShouldContain("1.5.22");
        if (OperatingSystem.IsWindows())
        {
            spec.FileName.ShouldBe("winget");
            spec.Args.ShouldContain("Google.AntigravityCLI");
            spec.Args.ShouldContain("--accept-source-agreements");
            spec.Args.ShouldContain("--accept-package-agreements");
            CliInstallCatalog.InstallerText(agy).ShouldContain("package agreements");
        }
        else
        {
            spec.FileName.ShouldBe("bash");
            string.Join(' ', spec.Args).ShouldContain("https://antigravity.google/cli/install.sh");
        }
        // CB-1448: a fixed version can't be promised by the Linux/macOS installer, so the client does not install it there.
        CliInstallCatalog.InstallableHere(agy).ShouldBe(OperatingSystem.IsWindows());
        CliInstallCatalog.InstallableHere(CliInstallCatalog.TryGet("kilo")!).ShouldBeTrue();
    }

    [Fact]
    public async Task An_approved_antigravity_install_works_before_its_adapter_saves_the_path_and_refreshes_the_status()
    {
        using var temp = new TempDir();
        using var config = NewConfig(temp);
        var installed = Path.Combine(temp.Path, OperatingSystem.IsWindows() ? "agy.exe" : "agy");
        var runner = new AgyRunner(installed);
        var registry = new AgentCliRegistry([new KiloCli()], runner, find: _ => null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]),
            recipeInstalls: NoRecipeInstalls,
            configuredPath: name => config.Current.AgentClis.TryGetValue(name, out var p) ? p.Path : null);
        var approval = new FakeApproval();
        var service = new CliInstallService(registry, new CliPathService(config, registry, runner), runner, approval,
            AgentStateStore.InMemory(), config, new FakeTimeProvider(HostHarness.Start),
            locations: (_, _) => Task.FromResult<IReadOnlyList<string>>([installed]));

        var result = await service.InstallAsync("antigravity");

        if (!OperatingSystem.IsWindows())
        {
            // CB-1448: the client installs Antigravity on Windows only (no fixed version on macOS or Linux): the install is
            // refused with the reason before any approval is asked, and nothing is saved.
            result.Outcome.ShouldBe(CliInstallService.Failed);
            result.Detail.ShouldContain("not installed by the client on this computer");
            config.Current.AgentClis.ContainsKey("antigravity").ShouldBeFalse();
            approval.Seen.ShouldBeNull();
            return;
        }

        result.Outcome.ShouldBe(CliInstallService.Installed);
        result.Path.ShouldBe(installed);
        (result.SignIn ?? "").ShouldContain("agy");
        config.Current.AgentClis["antigravity"].Path.ShouldBe(installed);
        approval.Seen!.Cli.ShouldBe("antigravity");
        approval.Seen.Package.ShouldBe("Google.AntigravityCLI");
    }

    [Fact]
    public async Task Codex_is_installable_with_the_npm_package_pinned_to_its_version()
    {
        var codex = CliInstallCatalog.TryGet("codex")!;
        codex.Cli.ShouldBe("codex");
        codex.Kind.ShouldBe(CliInstallKind.Npm);
        codex.Package.ShouldBe("@openai/codex");
        codex.Version.ShouldBe("0.179.0");
        codex.Prerequisite.ShouldBe("npm");
        codex.SignIn.ShouldContain("codex login");
        var spec = CliInstallCatalog.InstallSpec(codex);
        spec.FileName.ShouldBe("npm");
        spec.Args.ShouldBe(["install", "-g", "@openai/codex@0.179.0"]);
        CliInstallCatalog.PrerequisiteSpec(codex)!.FileName.ShouldBe("npm");
        CliInstallCatalog.InstallerText(codex).ShouldBe("npm install -g @openai/codex@0.179.0");

        using var temp = new TempDir();
        var runner = new ScriptedRunner(temp);
        var locations = await CliInstallCatalog.LocationsAsync(codex, runner, userProfile: "/home/someone");
        locations.ShouldContain(Path.Combine(temp.Path, OperatingSystem.IsWindows() ? "codex.cmd" : "bin/codex"));
    }

    [Fact]
    public async Task OpenCode_is_installable_with_the_v2_npm_package_pinned_to_its_version()
    {
        var opencode = CliInstallCatalog.TryGet("opencode")!;
        opencode.Cli.ShouldBe("opencode");
        opencode.Kind.ShouldBe(CliInstallKind.Npm);
        opencode.Package.ShouldBe("@opencode/cli");
        opencode.Version.ShouldBe("2.6.4");
        opencode.Prerequisite.ShouldBe("npm");
        opencode.SignIn.ShouldContain("opencode auth login");
        var spec = CliInstallCatalog.InstallSpec(opencode);
        spec.FileName.ShouldBe("npm");
        spec.Args.ShouldBe(["install", "-g", "@opencode/cli@2.6.4"]);
        CliInstallCatalog.PrerequisiteSpec(opencode)!.FileName.ShouldBe("npm");
        CliInstallCatalog.InstallerText(opencode).ShouldBe("npm install -g @opencode/cli@2.6.4");

        using var temp = new TempDir();
        var runner = new ScriptedRunner(temp);
        var locations = await CliInstallCatalog.LocationsAsync(opencode, runner, userProfile: "/home/someone");
        locations.ShouldContain(Path.Combine(temp.Path, OperatingSystem.IsWindows() ? "opencode.cmd" : "bin/opencode"));
    }

    [Fact]
    public async Task Goose_is_installable_with_its_official_script_pinned_by_goose_version()
    {
        var goose = CliInstallCatalog.TryGet("goose")!;
        goose.Cli.ShouldBe("goose");
        goose.Kind.ShouldBe(CliInstallKind.Script);
        goose.Package.ShouldBeNull();
        goose.Version.ShouldBe("1.64.0");
        goose.SignIn.ShouldContain("goose configure");
        var spec = CliInstallCatalog.InstallSpec(goose);
        spec.Env["GOOSE_VERSION"].ShouldBe("1.64.0");
        spec.Env["CONFIGURE"].ShouldBe("false");
        CliInstallCatalog.InstallerText(goose).ShouldContain("download_cli");
        if (!OperatingSystem.IsWindows())
        {
            spec.FileName.ShouldBe("bash");
            string.Join(' ', spec.Args).ShouldContain("download_cli.sh");
            string.Join(' ', spec.Args).ShouldNotContain("bash -s");
            // A failed download must fail the install: the pipe's exit code has to reach bash -lc's exit code.
            spec.Args[1].ShouldStartWith("set -o pipefail; curl -fsSL ");
        }

        using var temp = new TempDir();
        var runner = new ScriptedRunner(temp);
        var locations = await CliInstallCatalog.LocationsAsync(goose, runner, userProfile: "/home/someone");
        locations.ShouldContain(Path.Combine("/home/someone", ".local", "bin", OperatingSystem.IsWindows() ? "goose.exe" : "goose"));
        locations.ShouldContain(Path.Combine("/home/someone", "goose", OperatingSystem.IsWindows() ? "goose.exe" : "goose"));
    }

    [Fact]
    public async Task Claude_acp_adapter_is_an_npm_recipe_pinned_to_its_current_release()
    {
        var adapter = CliInstallCatalog.TryGet("claude-agent-acp")!;
        adapter.Cli.ShouldBe(AcpRegistry.ClaudeAdapter);
        adapter.Command.ShouldBe("claude-agent-acp");
        adapter.DisplayName.ShouldBe("Claude ACP adapter");
        adapter.Kind.ShouldBe(CliInstallKind.Npm);
        adapter.Package.ShouldBe("@agentclientprotocol/claude-agent-acp");
        adapter.Version.ShouldBe("0.118.1");
        adapter.Prerequisite.ShouldBe("npm");
        adapter.MinNodeMajor.ShouldBe(22);
        var spec = CliInstallCatalog.InstallSpec(adapter);
        spec.FileName.ShouldBe("npm");
        spec.Args.ShouldBe(["install", "-g", "@agentclientprotocol/claude-agent-acp@0.118.1"]);
        CliInstallCatalog.PrerequisiteSpec(adapter)!.FileName.ShouldBe("npm");
        CliInstallCatalog.NodeVersionSpec(adapter)!.FileName.ShouldBe("node");
        CliInstallCatalog.InstallerText(adapter).ShouldBe("npm install -g @agentclientprotocol/claude-agent-acp@0.118.1");

        using var temp = new TempDir();
        var runner = new AdapterRunner(temp);
        var locations = await CliInstallCatalog.LocationsAsync(adapter, runner, userProfile: "/home/someone");
        locations.ShouldContain(Path.Combine(temp.Path, OperatingSystem.IsWindows() ? "claude-agent-acp.cmd" : "bin/claude-agent-acp"));
    }

    [Fact]
    public async Task A_recipe_with_no_run_adapter_is_reported_with_its_version_and_pin_or_missing()
    {
        using var scope = CommandResolver.Isolate();
        using var temp = new TempDir();
        var config = NewConfig(temp);
        var runner = new AdapterRunner(temp) { Version = "0.118.1" };
        var registry = new AgentCliRegistry([new ClaudeCodeCli()], runner,
            find: name => name == AcpRegistry.ClaudeAdapter ? runner.InstalledPath : null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]),
            recipeInstalls: NoRecipeInstalls,
            configuredPath: name => config.Current.AgentClis.TryGetValue(name, out var p) ? p.Path : null);

        var present = (await registry.CheckRecipesAsync()).Single(s => s.Name == "claude-agent-acp");
        present.Available.ShouldBeTrue();
        present.Version.ShouldBe("0.118.1");
        present.PinnedVersion.ShouldBe("0.118.1");
        present.UpgradeAvailable.ShouldBeFalse();

        var missingRegistry = new AgentCliRegistry([new ClaudeCodeCli()], runner, find: _ => null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]), recipeInstalls: NoRecipeInstalls, configuredPath: _ => null);
        var missing = (await missingRegistry.CheckRecipesAsync()).Single(s => s.Name == "claude-agent-acp");
        missing.Available.ShouldBeFalse();
        missing.PinnedVersion.ShouldBe("0.118.1");
        missing.Reason.ShouldNotBeNull();
        missing.Reason.ShouldContain("claude-agent-acp not found");
    }

    [Fact]
    public async Task An_older_pinned_adapter_is_upgraded_through_the_same_approval_and_reports_the_new_version()
    {
        using var scope = CommandResolver.Isolate();
        using var temp = new TempDir();
        var config = NewConfig(temp);
        var runner = new AdapterRunner(temp) { Version = "0.118.0" };
        Directory.CreateDirectory(Path.GetDirectoryName(runner.InstalledPath)!);
        File.WriteAllText(runner.InstalledPath, "");
        config.Update(c => c.AgentClis["claude-agent-acp"] = new AgentCliPath { Path = runner.InstalledPath });
        var registry = new AgentCliRegistry([new ClaudeCodeCli()], runner, find: _ => null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]),
            recipeInstalls: NoRecipeInstalls,
            configuredPath: name => config.Current.AgentClis.TryGetValue(name, out var p) ? p.Path : null);
        var before = (await registry.CheckRecipesAsync()).Single(s => s.Name == "claude-agent-acp");
        before.Available.ShouldBeTrue();
        before.Version.ShouldBe("0.118.0");
        before.PinnedVersion.ShouldBe("0.118.1");
        before.UpgradeAvailable.ShouldBeTrue();

        var approval = new FakeApproval();
        var service = new CliInstallService(registry, new CliPathService(config, registry, runner), runner, approval,
            AgentStateStore.InMemory(), config, new FakeTimeProvider(HostHarness.Start));

        var result = await service.InstallAsync("claude-agent-acp");

        result.Outcome.ShouldBe(CliInstallService.Installed);
        result.Detail.ShouldContain("upgraded from 0.118.0");
        result.Version.ShouldBe("0.118.1");
        approval.Calls.ShouldBe(1);
        approval.Seen!.Cli.ShouldBe("claude-agent-acp");
        runner.Specs.Any(s => s.FileName == "npm" && s.Args.Contains("@agentclientprotocol/claude-agent-acp@0.118.1")).ShouldBeTrue();
        config.Current.AgentClis["claude-agent-acp"].Path.ShouldBe(runner.InstalledPath);
        var after = (await registry.CheckRecipesAsync()).Single(s => s.Name == "claude-agent-acp");
        after.Version.ShouldBe("0.118.1");
        after.UpgradeAvailable.ShouldBeFalse();
    }

    [Fact]
    public async Task A_missing_npm_for_the_adapter_names_the_prerequisite_and_installs_nothing()
    {
        using var scope = CommandResolver.Isolate();
        using var temp = new TempDir();
        var config = NewConfig(temp);
        var runner = new AdapterRunner(temp) { NpmAvailable = false };
        var registry = new AgentCliRegistry([new ClaudeCodeCli()], runner, find: _ => null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]), recipeInstalls: NoRecipeInstalls, configuredPath: _ => null);
        var approval = new FakeApproval();
        var service = new CliInstallService(registry, new CliPathService(config, registry, runner), runner, approval,
            AgentStateStore.InMemory(), config, new FakeTimeProvider(HostHarness.Start));

        var result = await service.InstallAsync("claude-agent-acp");

        result.Outcome.ShouldBe(CliInstallService.MissingPrerequisite);
        result.Detail.ShouldContain("npm");
        result.Detail.ShouldContain("Node.js 22+");
        result.Detail.ShouldNotContain("Node.js 18+");
        result.Detail.ShouldContain("Claude ACP adapter");
        approval.Calls.ShouldBe(0);
        runner.Specs.Any(s => s.Args.Contains("install")).ShouldBeFalse();
        config.Current.AgentClis.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_node_version_below_22_for_the_adapter_is_refused_with_an_accurate_prerequisite_message()
    {
        using var scope = CommandResolver.Isolate();
        using var temp = new TempDir();
        var config = NewConfig(temp);
        var runner = new AdapterRunner(temp) { NodeVersion = "v20.11.0" };
        var registry = new AgentCliRegistry([new ClaudeCodeCli()], runner, find: _ => null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]), recipeInstalls: NoRecipeInstalls, configuredPath: _ => null);
        var approval = new FakeApproval();
        var service = new CliInstallService(registry, new CliPathService(config, registry, runner), runner, approval,
            AgentStateStore.InMemory(), config, new FakeTimeProvider(HostHarness.Start));

        var result = await service.InstallAsync("claude-agent-acp");

        result.Outcome.ShouldBe(CliInstallService.MissingPrerequisite);
        result.Detail.ShouldContain("Node.js 22+");
        result.Detail.ShouldContain("v20.11.0");
        result.Detail.ShouldNotContain("Node.js 18+");
        approval.Calls.ShouldBe(0);
        runner.Specs.Any(s => s.FileName == "node" && s.Args.SequenceEqual(["--version"])).ShouldBeTrue();
        runner.Specs.Any(s => s.Args.Contains("install")).ShouldBeFalse();
        config.Current.AgentClis.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_adapter_installed_only_in_the_npm_global_folder_is_detected_without_being_on_PATH_or_saved()
    {
        using var scope = CommandResolver.Isolate();
        using var temp = new TempDir();
        var runner = new AdapterRunner(temp) { Version = "0.118.1" };
        Directory.CreateDirectory(Path.GetDirectoryName(runner.InstalledPath)!);
        File.WriteAllText(runner.InstalledPath, "");
        var registry = new AgentCliRegistry([new ClaudeCodeCli()], runner, find: _ => null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]),
            recipeInstalls: (recipe, ct) => CliInstallCatalog.RecipeLocationsAsync(recipe, runner, ct, userProfile: "/nonexistent-profile"),
            configuredPath: _ => null);

        var adapter = (await registry.CheckRecipesAsync()).Single(s => s.Name == "claude-agent-acp");

        adapter.Available.ShouldBeTrue();
        adapter.Path.ShouldBe(runner.InstalledPath);
        adapter.Version.ShouldBe("0.118.1");
        adapter.Source.ShouldBe("detected at npm global");
        adapter.Candidates!.ShouldContain(c => c.Path == runner.InstalledPath && c.Source == "npm global" && c.InUse);

        using var config = NewConfig(temp);
        var approval = new FakeApproval();
        var service = new CliInstallService(registry, new CliPathService(config, registry, runner), runner, approval,
            AgentStateStore.InMemory(), config, new FakeTimeProvider(HostHarness.Start));
        var result = await service.InstallAsync("claude-agent-acp");
        result.Outcome.ShouldBe(CliInstallService.AlreadyAvailable);
        approval.Calls.ShouldBe(0);
        runner.Specs.Any(s => s.Args.Contains("install")).ShouldBeFalse();
    }

    [Fact]
    public async Task A_missing_node_for_the_adapter_names_node_22_and_installs_nothing()
    {
        using var scope = CommandResolver.Isolate();
        using var temp = new TempDir();
        var config = NewConfig(temp);
        var runner = new AdapterRunner(temp) { NodeMissing = true };
        var registry = new AgentCliRegistry([new ClaudeCodeCli()], runner, find: _ => null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]), recipeInstalls: NoRecipeInstalls,
            configuredPath: _ => null);
        var approval = new FakeApproval();
        var service = new CliInstallService(registry, new CliPathService(config, registry, runner), runner, approval,
            AgentStateStore.InMemory(), config, new FakeTimeProvider(HostHarness.Start));

        var result = await service.InstallAsync("claude-agent-acp");

        result.Outcome.ShouldBe(CliInstallService.MissingPrerequisite);
        result.Detail.ShouldContain("Node.js 22+");
        result.Detail.ShouldContain("Claude ACP adapter");
        approval.Calls.ShouldBe(0);
        runner.Specs.Any(s => s.Args.Contains("install")).ShouldBeFalse();
        config.Current.AgentClis.ShouldBeEmpty();
    }

    [Fact]
    public async Task Installing_the_adapter_rediscovers_ACP_for_the_homed_claude_agent_without_a_restart()
    {
        using var scope = CommandResolver.Isolate();
        using var temp = new TempDir();
        using var h = new HostHarness(c => c.Agents["claude-main"] = new AgentLocalConfig { App = "claude-code", WorkDir = temp.Path });
        h.AddAgent("claude-main", app: "claude-code");
        var runner = new AdapterRunner(temp);
        var registry = new AgentCliRegistry([new ClaudeCodeCli()], runner, find: _ => null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]),
            recipeInstalls: NoRecipeInstalls,
            configuredPath: name => h.Config.Current.AgentClis.TryGetValue(name, out var p) ? p.Path : null);
        var acp = new FakeAcpClient();
        var discovery = new AcpDiscovery(acp, h.Api, h.DeviceTokens, h.Config, h.Clock, h.Log);
        var approval = new FakeApproval();
        var service = new CliInstallService(registry, new CliPathService(h.Config, registry, runner), runner, approval,
            AgentStateStore.InMemory(), h.Config, h.Clock, host: h.Host, acpDiscovery: discovery);

        var result = await service.InstallAsync("claude-agent-acp");

        result.Outcome.ShouldBe(CliInstallService.Installed);
        result.Path.ShouldBe(runner.InstalledPath);
        h.Config.Current.AgentClis["claude-agent-acp"].Path.ShouldBe(runner.InstalledPath);
        acp.Opened.ShouldHaveSingleItem().Executable.ShouldBe("claude-agent-acp");
        var (handle, report) = h.Api.Acps.ShouldHaveSingleItem();
        handle.ShouldBe("claude-main");
        report.Supported.ShouldBeTrue();
        report.Protocol.ShouldBe(1);
        report.Agent.ShouldBe("claude-agent-acp/0.118.1");
        report.Reason.ShouldBeNull();
    }

    private static Task<IReadOnlyList<CliInstall>> NoRecipeInstalls(CliInstallRecipe _, CancellationToken __) =>
        Task.FromResult<IReadOnlyList<CliInstall>>([]);

    private static ConfigStore NewConfig(TempDir temp)
    {
        var config = new ConfigStore(Path.Combine(temp.Path, "client.json"));
        config.Update(c => c.Project = "BIM");
        return config;
    }

    private sealed class FakeApproval(InstallApproval? answer = null) : IInstallApproval
    {
        public int Calls { get; private set; }

        public CliInstallRecipe? Seen { get; private set; }

        public Task<InstallApproval> RequestAsync(CliInstallRecipe recipe, CancellationToken ct = default)
        {
            Calls++;
            Seen = recipe;
            return Task.FromResult(answer ?? new InstallApproval(true, Number: 1));
        }
    }

    [Fact]
    public async Task An_install_that_exits_0_but_leaves_no_program_is_a_failure_that_shows_the_output_and_saves_no_path()
    {
        using var temp = new TempDir();
        using var config = NewConfig(temp);
        var runner = new ScriptedRunner(temp) { LeavesNoProgram = true };
        var registry = new AgentCliRegistry([new KiloCli()], runner,
            find: _ => File.Exists(runner.InstalledPath) ? runner.InstalledPath : null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]),
            recipeInstalls: NoRecipeInstalls,
            configuredPath: name => config.Current.AgentClis.TryGetValue(name, out var p) ? p.Path : null);
        var service = new CliInstallService(registry, new CliPathService(config, registry), runner, new FakeApproval(),
            AgentStateStore.InMemory(), config, new FakeTimeProvider(HostHarness.Start));

        var result = await service.InstallAsync("kilo");

        // The page turns "installed" into "ready"; a missing program must never read as ready.
        result.Outcome.ShouldBe(CliInstallService.Failed);
        result.Ok.ShouldBeFalse();
        result.Path.ShouldBeNull();
        result.Detail.ShouldContain("did not appear");
        result.Detail.ShouldContain("added the package");
        config.Current.AgentClis.ContainsKey("kilo-code").ShouldBeFalse();
    }

    /// <summary>npm's commands and the installed binary, without touching the machine.</summary>
    private sealed class ScriptedRunner(TempDir temp) : IProcessRunner
    {
        public bool NpmAvailable { get; set; } = true;

        /// <summary>When set, the install exits 0 and prints its line but leaves no program behind.</summary>
        public bool LeavesNoProgram { get; set; }

        public bool Installed { get; private set; }

        public string InstalledPath { get; } = Path.Combine(temp.Path, OperatingSystem.IsWindows() ? "kilo.cmd" : "kilo");

        public List<ProcessSpec> Specs { get; } = [];

        public IAgentProcess Start(ProcessSpec spec)
        {
            lock (Specs) Specs.Add(spec);
            var p = new FakeProcess(spec);
            if (string.Equals(spec.FileName, "npm", StringComparison.OrdinalIgnoreCase))
            {
                if (spec.Args.SequenceEqual(["--version"]))
                {
                    if (NpmAvailable)
                    {
                        p.Emit("10.8.0");
                        p.ExitWith(0);
                    }
                    else
                    {
                        p.ExitWith(1);
                    }
                }
                else if (spec.Args.SequenceEqual(["prefix", "-g"]))
                {
                    p.Emit(temp.Path);
                    p.ExitWith(0);
                }
                else if (spec.Args.FirstOrDefault() == "install")
                {
                    Installed = true;
                    if (!LeavesNoProgram) File.WriteAllText(InstalledPath, "");
                    p.Emit($"added the package (binary at {InstalledPath})");
                    p.ExitWith(0);
                }
                else
                {
                    p.ExitWith(2);
                }
            }
            else
            {
                p.Emit("kilo 7.8.40");
                p.ExitWith(0);
            }

            return p;
        }
    }

    /// <summary>winget/script install of agy and the installed binary, without touching the machine.</summary>
    private sealed class AgyRunner(string installed) : IProcessRunner
    {
        public IAgentProcess Start(ProcessSpec spec)
        {
            var p = new FakeProcess(spec);
            if (spec.FileName == "winget" && spec.Args.SequenceEqual(["--version"]))
            {
                p.Emit("v1.7.0");
                p.ExitWith(0);
            }
            else if (spec.FileName is "winget" or "bash" or "powershell")
            {
                File.WriteAllText(installed, "");
                p.Emit("installed");
                p.ExitWith(0);
            }
            else
            {
                p.Emit("agy 7.0.0");
                p.ExitWith(0);
            }

            return p;
        }
    }

    /// <summary>npm's commands and the Claude ACP adapter binary, without touching the machine.</summary>
    private sealed class AdapterRunner(TempDir temp) : IProcessRunner
    {
        public bool NpmAvailable { get; set; } = true;

        public string Version { get; set; } = "0.118.0";

        public string NodeVersion { get; set; } = "v22.12.0";

        public bool NodeAvailable { get; set; } = true;

        public bool NodeMissing { get; set; }

        public string InstalledPath { get; } = OperatingSystem.IsWindows()
            ? Path.Combine(temp.Path, "claude-agent-acp.cmd")
            : Path.Combine(temp.Path, "bin", "claude-agent-acp");

        public List<ProcessSpec> Specs { get; } = [];

        public IAgentProcess Start(ProcessSpec spec)
        {
            lock (Specs) Specs.Add(spec);
            var p = new FakeProcess(spec);
            var isNpm = string.Equals(spec.FileName, "npm", StringComparison.OrdinalIgnoreCase)
                || string.Equals(spec.FileName, "npm.cmd", StringComparison.OrdinalIgnoreCase);
            if (string.Equals(spec.FileName, "node", StringComparison.OrdinalIgnoreCase))
            {
                if (NodeMissing)
                {
                    throw new System.ComponentModel.Win32Exception(2, "The system cannot find the file specified.");
                }

                if (NodeAvailable)
                {
                    p.Emit(NodeVersion);
                    p.ExitWith(0);
                }
                else
                {
                    p.ExitWith(1);
                }
            }
            else if (isNpm)
            {
                if (spec.Args.SequenceEqual(["--version"]))
                {
                    if (NpmAvailable)
                    {
                        p.Emit("10.8.0");
                        p.ExitWith(0);
                    }
                    else
                    {
                        p.ExitWith(1);
                    }
                }
                else if (spec.Args.SequenceEqual(["prefix", "-g"]))
                {
                    p.Emit(temp.Path);
                    p.ExitWith(0);
                }
                else if (spec.Args.FirstOrDefault() == "install")
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(InstalledPath)!);
                    File.WriteAllText(InstalledPath, "");
                    Version = "0.118.1";
                    p.Emit($"added the package (binary at {InstalledPath})");
                    p.ExitWith(0);
                }
                else
                {
                    p.ExitWith(2);
                }
            }
            else
            {
                p.Emit(Version);
                p.ExitWith(0);
            }

            return p;
        }
    }

    private sealed class FakeAcpClient : IAcpSessionClient
    {
        public List<AcpAgentCommand> Opened { get; } = [];

        public Task<AcpOpenResult> OpenAsync(AcpAgentCommand agent, string folder, CancellationToken ct = default,
            IReadOnlyList<AcpMcpServer>? mcpServers = null, Func<AcpPermissionRequest, CancellationToken, Task<bool>>? permissions = null,
            string? mode = null, string? resumeSessionId = null)
        {
            Opened.Add(agent);
            return Task.FromResult(new AcpOpenResult(new FakeAcpSession(), null));
        }

        public Task<AcpDelivery> DeliverAsync(AcpAgentCommand agent, string folder, string text, CancellationToken ct = default) =>
            throw new InvalidOperationException("discovery never prompts");
    }

    private sealed class FakeAcpSession : IAcpSession
    {
        public string SessionId => "s-1";

        public string? Agent => "claude-agent-acp/0.118.1";

        public IReadOnlyList<string> AuthMethods => [];

        public Task<AcpDelivery> PromptAsync(string text, CancellationToken ct = default, TimeSpan? timeout = null) =>
            throw new InvalidOperationException("discovery never prompts");

        public Task CancelAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cb-install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // best effort
            }
        }
    }
}