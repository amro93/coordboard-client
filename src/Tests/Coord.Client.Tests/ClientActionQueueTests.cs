using System.Net;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1959: the console's actions reach the board of the project they were taken in, with that project's device token,
/// even though one queue serves every project of the client; one board offline never holds up another's.
/// </summary>
public sealed class ClientActionQueueTests : IAsyncLifetime
{
    private static readonly Uri Board1 = new("https://board.test");
    private static readonly Uri Board2 = new("https://board2.test");
    private readonly LocalAdmin _admin = new("admin-secret", "cli-secret");
    private readonly FakeServerApi _api1 = new() { DeviceTokenPrefix = "board1" };
    private readonly FakeServerApi _api2 = new() { DeviceTokenPrefix = "board2" };
    private readonly CredentialVault _store = CredentialVault.InMemory();
    private readonly AgentStateStore _state = AgentStateStore.InMemory();
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _api1.AgentList.Add(new AgentInfo(Guid.NewGuid(), "claude-web-1", "Web (BIM)", "fake", null, ["web"], false, false, null));
        _api2.AgentList.Add(new AgentInfo(Guid.NewGuid(), "claude-web-1", "Web (CB2)", "fake", null, ["web"], false, false, null));
        using (var key = DeviceKeys.Generate())
        {
            await new DeviceKeys(_store).SaveAsync(CredentialKeys.DeviceKey(Board1, "BIM"), key);
        }

        using (var key = DeviceKeys.Generate())
        {
            await new DeviceKeys(_store).SaveAsync(CredentialKeys.DeviceKey(Board2, "CB2"), key);
        }

        var config = new ConfigStore(null, new ClientConfig
        {
            Server = "https://board.test",
            Project = "BIM",
            DeviceId = Guid.NewGuid(),
            Projects = [new EnrolmentConfig { Server = "https://board2.test", Tenant = "acme", Project = "CB2", DeviceId = Guid.NewGuid() }],
        });
        _app = ClientApp.Build([], new ClientOverrides
        {
            Config = config,
            CredentialStore = _store,
            ServerApi = _api1,
            EnrolmentServerApi = _ => _api2,
            StateStore = _state,
            Clock = new FakeTimeProvider(HostHarness.Start),
            ProcessRunner = new FakeProcessRunner(),
            Admin = _admin,
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await _app.StartAsync();
        var enrolments = _app.Services.GetRequiredService<Enrolments>();
        await enrolments.SyncAsync();
        _client = _app.GetTestClient();
        _client.BaseAddress = new Uri("http://127.0.0.1:7788");
        _app.Services.GetRequiredService<AgentHost>().SyncAgents(_api1.AgentList);
        (enrolments.ServicesOf("CB2") ?? throw new InvalidOperationException("CB2 is not running"))
            .GetRequiredService<AgentHost>().SyncAgents(_api2.AgentList);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.Services.GetRequiredService<Enrolments>().DisposeAsync();
        await _app.DisposeAsync();
    }

    private async Task PauseAsync(string prefix)
    {
        var r = new HttpRequestMessage(HttpMethod.Post, prefix + "/api/local/agents/claude-web-1/pause");
        r.Headers.Add("Cookie", $"{LocalAdmin.CookieName}=admin-secret");
        (await _client.SendAsync(r)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static List<(string Token, string Project, Guid Device, ClientActionReport Action)> Calls(FakeServerApi api)
    {
        lock (api.ClientActionCalls) return [.. api.ClientActionCalls];
    }

    [Fact]
    public async Task Each_projects_console_action_reaches_its_own_board_with_its_own_device_token()
    {
        await PauseAsync("");
        await PauseAsync("/projects/CB2");

        await HostHarness.Eventually(() => Calls(_api1).Count >= 1 && Calls(_api2).Count >= 1);
        await Task.Delay(100); // nothing more arrives on either board

        var one = Calls(_api1).ShouldHaveSingleItem();
        one.Project.ShouldBe("BIM");
        one.Token.ShouldStartWith("board1-");
        var two = Calls(_api2).ShouldHaveSingleItem();
        two.Project.ShouldBe("CB2");
        two.Token.ShouldStartWith("board2-");
    }

    [Fact]
    public async Task One_board_offline_does_not_hold_up_another_projects_actions()
    {
        _api1.ClientActionFailure = _ => new HttpRequestException("board1 is offline");

        await PauseAsync("");
        await HostHarness.Eventually(() => Calls(_api1).Count >= 1); // BIM's lane is now retrying
        await PauseAsync("/projects/CB2");

        await HostHarness.Eventually(() => _api2.ClientActions.Count == 1);
        _api2.ClientActions.ShouldHaveSingleItem().Project.ShouldBe("CB2");
        _api1.ClientActions.ShouldBeEmpty();
        // The local action log is still the audit of the action the offline board did not get.
        _state.Actions("BIM", "claude-web-1", 10).ShouldContain(a => a.Action == "pause");
    }
}

/// <summary>CB-1959: the queue's bound, retries and logs, without a host.</summary>
public sealed class ClientActionQueueUnitTests : IDisposable
{
    private readonly FakeServerApi _api = new();
    private readonly FakeDeviceTokens _tokens = new();
    private readonly CapturingLogger<ClientActionQueue> _log = new();
    private readonly ConfigStore _config = new(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });
    private ClientActionQueue? _queue;

    public void Dispose() => _queue?.Dispose();

    private ClientActionQueue Queue(int capacity = 500, params TimeSpan[] backoff)
    {
        _queue = new ClientActionQueue(_api, _tokens, _config, _log, options: new ClientActionQueueOptions
        {
            Capacity = capacity,
            Backoff = backoff.Length > 0 ? backoff : [TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1)],
        });
        return _queue;
    }

    private static ClientActionReport Action(int n) =>
        new($"agent-{n}", "pause", "paused", true, "me (console)", null, DateTimeOffset.UnixEpoch.AddMinutes(n));

    private int CallCount()
    {
        lock (_api.ClientActionCalls) return _api.ClientActionCalls.Count;
    }

    [Fact]
    public async Task A_full_queue_drops_the_oldest_action_counts_it_and_logs_a_warning()
    {
        var release = new TaskCompletionSource();
        _api.ClientActionGate = n => n == 1 ? release.Task : Task.CompletedTask;
        var queue = Queue(capacity: 3);
        var device = _config.Current.DeviceId!.Value;

        queue.Enqueue("BIM", device, Action(0));
        await HostHarness.Eventually(() => CallCount() == 1); // action 0 is in flight, the queue is empty
        for (var n = 1; n <= 5; n++) queue.Enqueue("BIM", device, Action(n)); // 3 fit: 1 and 2 are dropped
        release.SetResult();

        await HostHarness.Eventually(() => _api.ClientActions.Count == 4);
        _api.ClientActions.Select(a => a.Action.Agent).ShouldBe(["agent-0", "agent-3", "agent-4", "agent-5"]);
        queue.Dropped.ShouldBe(2);
        var drops = _log.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        drops.Count.ShouldBe(2);
        drops.ShouldAllBe(e => e.State.Any(kv => kv.Key == "Project" && Equals(kv.Value, "BIM")));
        drops.ShouldAllBe(e => e.State.Any(kv => kv.Key == "{OriginalFormat}" && !string.Equals((string?)kv.Value, e.Message, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_transient_failure_is_retried_with_backoff_until_the_board_takes_it()
    {
        _api.ClientActionFailure = n => n <= 2 ? new ServerApiException(503, "board busy") : null;
        var queue = Queue();

        queue.Enqueue("BIM", _config.Current.DeviceId!.Value, Action(1));

        await HostHarness.Eventually(() => _api.ClientActions.Count == 1);
        CallCount().ShouldBe(3);
        queue.Unsent.ShouldBe(0);
    }

    [Fact]
    public async Task A_board_that_stays_offline_gets_a_capped_number_of_tries_and_the_action_is_logged_unsent()
    {
        _api.ClientActionFailure = _ => new HttpRequestException("offline");
        var queue = Queue();

        queue.Enqueue("BIM", _config.Current.DeviceId!.Value, Action(1));

        await HostHarness.Eventually(() => queue.Unsent == 1);
        CallCount().ShouldBe(4); // the first try and three retries
        _log.Entries.ShouldContain(e => e.State.Any(kv => kv.Key == "Attempts" && Equals(kv.Value, 4)));
    }

    [Fact]
    public async Task A_401_renews_the_device_token_and_retries_once()
    {
        _api.ClientActionFailure = _ => new ServerApiException(401, "expired");
        var queue = Queue();

        queue.Enqueue("BIM", _config.Current.DeviceId!.Value, Action(1));

        await HostHarness.Eventually(() => queue.Unsent == 1);
        CallCount().ShouldBe(2);
        _tokens.Invalidations.ShouldBe(1);
    }

    [Fact]
    public async Task Another_4xx_is_not_retried()
    {
        _api.ClientActionFailure = _ => new ServerApiException(403, "not this device");
        var queue = Queue();

        queue.Enqueue("BIM", _config.Current.DeviceId!.Value, Action(1));

        await HostHarness.Eventually(() => queue.Unsent == 1);
        CallCount().ShouldBe(1);
        _tokens.Invalidations.ShouldBe(0);
    }

    [Fact]
    public async Task An_action_for_a_project_this_client_no_longer_serves_is_dropped_and_logged()
    {
        var queue = Queue();

        queue.Enqueue("GONE", Guid.NewGuid(), Action(1));

        await HostHarness.Eventually(() => queue.Unsent == 1);
        CallCount().ShouldBe(0);
        _log.Entries.ShouldContain(e => e.State.Any(kv => kv.Key == "Project" && Equals(kv.Value, "GONE")));
    }
}

/// <summary>A logger that keeps every entry with its structured state.</summary>
public sealed class CapturingLogger<T> : ILogger<T>
{
    private readonly List<(LogLevel Level, string Message, IReadOnlyList<KeyValuePair<string, object?>> State)> _entries = [];

    public IReadOnlyList<(LogLevel Level, string Message, IReadOnlyList<KeyValuePair<string, object?>> State)> Entries
    {
        get
        {
            lock (_entries) return [.. _entries];
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        var kv = state as IReadOnlyList<KeyValuePair<string, object?>> ?? [];
        lock (_entries) _entries.Add((logLevel, formatter(state, exception), kv));
    }
}
