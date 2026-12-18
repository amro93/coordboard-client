using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Security;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>CB-727: the board's run settings (app, model, folder, run recipe) are applied on the agent's device.</summary>
public sealed class RunSettingsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cb727-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static AgentInfo Info(string handle, string? app = "kilo-code", string? model = null, string? workDir = null, int version = 1, int applied = 0) =>
        new(Guid.NewGuid(), handle, handle, app, model, [], false, false, null, workDir, null, null, version, applied);

    private (RunSettingsApplier Applier, ConfigStore Config, ActivityLog Log) Make(AgentLocalConfig? local = null)
    {
        var cfg = new ClientConfig { Project = "CB" };
        if (local is not null)
        {
            cfg.Agents["kilo-dev"] = local;
        }

        var config = new ConfigStore(null, cfg);
        var log = new ActivityLog(TimeProvider.System);
        return (new RunSettingsApplier(config, log), config, log);
    }

    [Theory]
    [InlineData(1, 0, 0, true)]
    [InlineData(2, 1, 0, true)]
    [InlineData(2, 2, 0, false)] // the board already has it applied (a client restart does not re-apply)
    [InlineData(2, 1, 2, false)] // applied here, not reported yet
    [InlineData(0, 0, 0, false)]
    public void A_change_is_pending_only_while_neither_the_board_nor_this_device_has_applied_it(int version, int boardApplied, int here, bool pending) =>
        RunSettingsApplier.Pending(Info("kilo-dev", version: version, applied: boardApplied), here).ShouldBe(pending);

    [Fact]
    public void The_folder_and_app_go_into_client_json_and_the_model_into_kilo_json_keeping_its_other_settings()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "kilo-dev")).FullName;
        File.WriteAllText(Path.Combine(folder, "kilo.json"), """
            // kept
            { "model": "alibaba-2/glm-5.3", "mcp": { "coordboard": { "type": "remote" } }, }
            """);
        var (applier, config, _) = Make(new AgentLocalConfig { WorkDir = Path.Combine(_root, "old"), App = "kilo" });

        var changed = applier.Apply(Info("kilo-dev", app: "kilo-code", model: "alibaba-2/kimi-k3", workDir: folder), pusher: null);

        config.Current.Agents["kilo-dev"].WorkDir.ShouldBe(folder);
        changed.ShouldContain($"folder {folder}");
        changed.ShouldNotContain(c => c.StartsWith("app", StringComparison.Ordinal)); // kilo and kilo-code are the same app
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "kilo.json")));
        doc.RootElement.GetProperty("model").GetString().ShouldBe("alibaba-2/kimi-k3");
        doc.RootElement.GetProperty("mcp").GetProperty("coordboard").GetProperty("type").GetString().ShouldBe("remote");

        // The same settings again change nothing.
        applier.Apply(Info("kilo-dev", app: "kilo-code", model: "alibaba-2/kimi-k3", workDir: folder, version: 2), pusher: null).ShouldBeEmpty();
    }

    [Fact]
    public void A_folder_that_does_not_exist_here_is_refused_and_the_agent_keeps_its_own()
    {
        var mine = Directory.CreateDirectory(Path.Combine(_root, "mine")).FullName;
        var (applier, config, log) = Make(new AgentLocalConfig { WorkDir = mine, App = "claude-code" });

        applier.Apply(Info("kilo-dev", app: "claude-code", workDir: Path.Combine(_root, "missing")), pusher: null).ShouldBeEmpty();

        config.Current.Agents["kilo-dev"].WorkDir.ShouldBe(mine);
        log.Snapshot().ShouldContain(e => e.Kind == LogKinds.Error && e.Message.Contains("does not exist on this device", StringComparison.Ordinal));
    }

    [Fact]
    public void An_app_change_is_written_but_an_attached_only_agent_keeps_its_marker()
    {
        var (applier, config, _) = Make(new AgentLocalConfig { App = "claude-code" });
        applier.Apply(Info("kilo-dev", app: "kilo-code"), pusher: null).ShouldContain("app kilo-code");
        config.Current.Agents["kilo-dev"].App.ShouldBe("kilo-code");

        var (attached, attachedConfig, _) = Make(new AgentLocalConfig { App = AgentLocalConfig.AttachedSessionApp });
        attached.Apply(Info("kilo-dev", app: "kilo-code"), pusher: null);
        attachedConfig.Current.Agents["kilo-dev"].App.ShouldBe(AgentLocalConfig.AttachedSessionApp);
    }

    [Fact]
    public void A_live_kilo_session_gets_the_model_on_its_next_prompt()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "live")).FullName;
        var (applier, _, _) = Make(new AgentLocalConfig { WorkDir = folder, App = "kilo", KiloSessionPort = 4097 });
        var pusher = new KiloSessionPusher(new InMemoryCredentialStore(), new ActivityLog(TimeProvider.System), TimeProvider.System);

        applier.Apply(Info("kilo-dev", model: "alibaba-2/kimi-k3"), pusher).ShouldContain("next prompt runs alibaba-2/kimi-k3");

        pusher.CurrentModel("kilo-dev").ShouldBe("alibaba-2/kimi-k3");
        File.ReadAllText(Path.Combine(folder, "kilo.json")).ShouldContain("alibaba-2/kimi-k3"); // a new kilo.json is created
    }

    [Theory]
    [InlineData("alibaba-2/kimi-k3", "alibaba-2", "kimi-k3")]
    [InlineData("openrouter/anthropic/claude", "openrouter", "anthropic/claude")]
    [InlineData("opus", null, null)]
    [InlineData("/x", null, null)]
    public void A_kilo_model_is_provider_slash_model(string value, string? provider, string? model)
    {
        var split = RunSettingsApplier.SplitModel(value);
        split?.Provider.ShouldBe(provider);
        split?.Model.ShouldBe(model);
        (split is null).ShouldBe(provider is null);
    }
}
