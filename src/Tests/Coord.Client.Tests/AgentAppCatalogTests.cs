using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Setup;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// The app catalog: one profile per app (names, link argument, settings files, window, conversation resume, default ACP
/// command and mode) replacing the per-app switches in reports, folders, conversations, windows, continuity and limits.
/// </summary>
public sealed class AgentAppCatalogTests
{
    private readonly AgentAppCatalog _catalog = AgentAppCatalog.Default;

    [Fact]
    public void Every_app_has_one_profile_with_its_names_and_link_argument()
    {
        _catalog.All.Select(p => p.Key).ShouldBe(["claude-code", "gemini-cli", "codex", "kilo-code", "antigravity", "opencode", "goose"]);
        _catalog.All.Select(p => p.LinkArgument).ShouldBe(["claude", "gemini", "codex", "kilo", "antigravity", "opencode", "goose"]);

        _catalog.Find("Claude Code")!.Key.ShouldBe("claude-code");
        _catalog.Find("claude")!.DisplayName.ShouldBe("Claude Code");
        _catalog.Find("Kilo Code")!.Key.ShouldBe("kilo-code");
        _catalog.Find("kilocode")!.ReportDisplayName.ShouldBe("Kilo");
        _catalog.Find("Codex CLI")!.ReportDisplayName.ShouldBe("Codex");
        _catalog.Find("block-goose")!.DisplayName.ShouldBe("Goose");
        _catalog.Find("Antigravity")!.DisplayName.ShouldBe("Antigravity");
        _catalog.Find("not-an-app").ShouldBeNull();

        _catalog.DisplayName("claude-code").ShouldBe("Claude Code");
        _catalog.DisplayName("generic", "Custom App").ShouldBe("Custom App");
        _catalog.DisplayName("my-new-app").ShouldBe("my-new-app");
        _catalog.LinkArgument("claude-code").ShouldBe("claude");
        _catalog.LinkArgument("kilo").ShouldBe("kilo");
        _catalog.LinkArgument(null).ShouldBe("claude");
        _catalog.LinkArgument("my-new-app").ShouldBe("my-new-app");
        _catalog.For("my-new-app").SupportsWindow.ShouldBeFalse();
    }

    [Fact]
    public void Windows_conversation_resume_linkability_and_compaction_come_from_the_profiles()
    {
        _catalog.Find("claude-code")!.Window.ShouldBe(AgentWindowKind.ClaudeConversation);
        _catalog.Find("antigravity")!.Window.ShouldBe(AgentWindowKind.Folder);
        foreach (var key in new[] { "kilo-code", "codex", "gemini-cli", "opencode", "goose" })
        {
            _catalog.Find(key)!.SupportsWindow.ShouldBeFalse(key);
        }

        _catalog.Find("claude-code")!.CanResumeConversation.ShouldBeTrue();
        _catalog.Find("kilo-code")!.CanResumeConversation.ShouldBeTrue();
        _catalog.Find("codex")!.CanResumeConversation.ShouldBeFalse();
        _catalog.Find("opencode")!.CanResumeConversation.ShouldBeFalse();
        _catalog.Find("goose")!.CanResumeConversation.ShouldBeFalse();
        AppConversationLocator.CanResume("claude-code").ShouldBeTrue();
        AppConversationLocator.CanResume("kilo-code").ShouldBeTrue();
        AppConversationLocator.CanResume("goose").ShouldBeFalse();
        AppConversationLocator.ResumeArgs("claude-code", "c1").ShouldBe(["--resume", "c1"]);
        AppConversationLocator.ResumeArgs("kilo", "s1").ShouldBe(["--session", "s1"]);
        Should.Throw<ArgumentException>(() => AppConversationLocator.ResumeArgs("goose", "s1"));

        _catalog.Find("claude-code")!.Linkable.ShouldBeTrue();
        _catalog.Find("kilo-code")!.Linkable.ShouldBeTrue();
        _catalog.Find("opencode")!.Linkable.ShouldBeTrue();
        foreach (var key in new[] { "gemini-cli", "codex", "antigravity", "goose" })
        {
            _catalog.Find(key)!.Linkable.ShouldBeFalse(key);
        }

        _catalog.Find("claude-code")!.LinkedFiles.ShouldBe([".mcp.json", ".claude/settings.local.json"]);
        _catalog.LinkedFiles("kilo-code", "/repo").ShouldBe([Path.Combine("/repo", "kilo.json")]);
        _catalog.Find("kilo-code")!.LinkedFiles.ShouldBe(["kilo.json"]);
        _catalog.LinkedFiles("opencode", "/repo").ShouldBe([Path.Combine("/repo", "opencode.json")]);
        _catalog.Find("opencode")!.LinkedFiles.ShouldBe(["opencode.json"]);
        foreach (var key in new[] { "gemini-cli", "codex", "antigravity", "goose" })
        {
            _catalog.LinkedFiles(key, "/repo").ShouldBeEmpty(key);
        }

        _catalog.Find("claude-code")!.DefaultCanCompact.ShouldBeTrue();
        foreach (var key in new[] { "kilo-code", "antigravity", "codex", "gemini-cli", "opencode", "goose" })
        {
            _catalog.Find(key)!.DefaultCanCompact.ShouldBeFalse(key);
        }

        SessionContinuity.CanCompact(new ClientConfig(), "claude").ShouldBeTrue();
        SessionContinuity.CanCompact(new ClientConfig(), "kilo").ShouldBeFalse();
    }

    [Fact]
    public void Default_ACP_command_and_mode_come_from_the_goose_profile()
    {
        _catalog.Find("goose")!.DefaultAcpCommand.ShouldBe("goose acp");
        _catalog.Find("goose")!.DefaultAcpMode.ShouldBe("approve");
        DefaultAdapters.DefaultAcp("goose").ShouldBe("goose acp");
        DefaultAdapters.DefaultAcp("Goose").ShouldBe("goose acp");
        DefaultAdapters.DefaultAcpMode("goose").ShouldBe("approve");
        // OpenCode speaks ACP (`opencode acp`) but stays opt-in: its headless run detects a denied shell tool, ACP does not.
        _catalog.Find("opencode")!.DefaultAcpCommand.ShouldBeNull();
        _catalog.Find("opencode")!.DefaultAcpMode.ShouldBeNull();
        DefaultAdapters.DefaultAcp("OpenCode").ShouldBeNull();
        foreach (var key in new[] { "claude-code", "kilo-code", "antigravity", "codex", "gemini-cli" })
        {
            _catalog.Find(key)!.DefaultAcpCommand.ShouldBeNull(key);
            DefaultAdapters.DefaultAcp(key).ShouldBeNull(key);
            DefaultAdapters.DefaultAcpMode(key).ShouldBeNull(key);
        }
    }

    [Fact]
    public void Settings_files_keep_each_apps_places_and_only_an_existing_file_is_reported()
    {
        var folder = Directory.CreateTempSubdirectory("cb-catalog-work-").FullName;
        var home = Directory.CreateTempSubdirectory("cb-catalog-home-").FullName;
        try
        {
            _catalog.SettingsFiles("claude-code", folder, home).ShouldBe([Path.Combine(folder, ".mcp.json")]);
            _catalog.SettingsFiles("kilo-code", folder, home).ShouldBe([Path.Combine(folder, "kilo.json")]);
            _catalog.SettingsFiles("codex", folder, home).ShouldBe([Path.Combine(home, ".codex", "config.toml"), Path.Combine(folder, ".codex", "config.toml")]);
            _catalog.SettingsFiles("gemini-cli", folder, home).ShouldBe([Path.Combine(folder, ".gemini", "settings.json")]);
            _catalog.SettingsFiles("opencode", folder, home).ShouldBe([Path.Combine(folder, "opencode.json")]);
            _catalog.SettingsFiles("goose", folder, home).ShouldBe([Path.Combine(home, ".config", "goose", "config.yaml")]);
            _catalog.SettingsFiles("antigravity", folder, home).ShouldAllBe(p => p.EndsWith("mcp_config.json", StringComparison.Ordinal));
            _catalog.SettingsFiles("unknown-app", folder, home).ShouldBeEmpty();

            _catalog.ExistingSettingsFile("claude-code", folder, home).ShouldBeNull();
            File.WriteAllText(Path.Combine(folder, ".mcp.json"), "{}");
            _catalog.ExistingSettingsFile("claude-code", folder, home).ShouldBe(Path.Combine(folder, ".mcp.json"));

            var goose = Path.Combine(home, ".config", "goose", "config.yaml");
            Directory.CreateDirectory(Path.GetDirectoryName(goose)!);
            File.WriteAllText(goose, "extensions: {}\n");
            _catalog.ExistingSettingsFile("goose", folder, home).ShouldBe(goose);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void Session_logs_and_the_setup_app_list_are_built_from_the_catalog()
    {
        _catalog.Find("claude-code")!.SessionLogs.ShouldBe(["{home}/.claude/projects/{workdirSlug}/*.jsonl"]);
        _catalog.Find("antigravity")!.SessionLogs.ShouldNotBeEmpty();
        AttachedLimitWatcher.DefaultSessionLogs.Keys.Order(StringComparer.Ordinal).ShouldBe(["antigravity", "claude-code"]);

        AgentApps.Known.Select(a => a.Key).ShouldBe(_catalog.All.Select(p => p.Key));
        AgentApps.Find("goose")!.ConfigFile.ShouldBe("~/.config/goose/config.yaml");
        AgentApps.Find("antigravity")!.ConfigFile.ShouldBe("~/.gemini/antigravity/mcp_config.json");
    }

    /// <summary>CB-4193: the check that tells the board and the wakes had a list each, and Goose was in one only.</summary>
    [Fact]
    public void An_app_whose_wakes_use_ACP_is_checked_with_the_same_command()
    {
        _catalog.All.Where(p => p.DefaultAcpCommand is not null).Select(p => p.Key).ShouldBe(["goose"]);
        foreach (var app in _catalog.All)
        {
            (Coordboard.Client.Agents.Acp.AcpRegistry.For(app.Key, null).Command?.ToString()).ShouldBe(app.AcpCommand, app.Key);
            if (app.DefaultAcpCommand is { } wakes) wakes.ShouldBe(app.AcpCommand);
        }

        DefaultAdapters.AcpOf(null, "goose").ShouldBe("goose acp");
        DefaultAdapters.AcpOf(new AgentLocalConfig { Acp = " " }, "goose").ShouldBe("goose acp");
        DefaultAdapters.AcpOf(new AgentLocalConfig { Acp = "none" }, "goose").ShouldBe("none");
        DefaultAdapters.AcpOf(null, "kilo").ShouldBeNull();
    }

    [Fact]
    public void A_custom_catalog_can_replace_the_profiles()
    {
        var custom = new AgentAppCatalog([new AgentAppProfile("my-app", "My App", "my", "my", ["my"],
            AgentWindowKind.None, AgentConversationKind.None, [], AgentSettingsKind.None, null, [], [], [])]);
        var adapter = new AgentAppCatalog(custom.All);

        adapter.Find("my-app")!.DisplayName.ShouldBe("My App");
        adapter.Find("claude-code").ShouldBeNull();
        adapter.DisplayName("claude-code", "Claude Code").ShouldBe("Claude Code");
    }
}
