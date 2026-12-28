using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coordboard.Client.Setup;

/// <summary>What <c>connect</c> asks for. No project: the board links the one of the person who approves.</summary>
public sealed record ConnectRequest(string? Server, string? Project, string? App);

/// <summary>One line for the terminal; an error goes to the error stream.</summary>
public sealed record ConnectLine(string Text, bool Error = false);

/// <summary>
/// How a sign-in stands: <see cref="DeviceConnect"/>'s states, and its lines from the asked one on. Reused: the code was given
/// before and is still valid.
/// </summary>
public sealed record ConnectProgress(Guid Id, string State, bool Reused, IReadOnlyList<ConnectLine> Lines);

/// <summary>
/// CB-2168 / CB-2137: the device sign-in of <c>connect</c>, like a TV app: a web address and a short code, a wait for the
/// approval in any browser, then this device is enrolled and the agent the board created gets its home here.
/// CB-3224: it lives in the running client, so a <c>connect</c> from another terminal window can ask for it again. Every
/// approved code makes an agent on the board, so there is one open code at a time, and none for a computer that has its agent.
/// </summary>
public sealed class DeviceConnect : IDisposable
{
    public const string Waiting = "waiting";
    public const string Connected = "connected";
    public const string Failed = "failed";

    /// <summary>How long a finished sign-in counts as connected before the client's own agent list has to show the agent.</summary>
    private static readonly TimeSpan AgentListDelay = TimeSpan.FromMinutes(2);

    private readonly IServiceProvider _services;
    private readonly ConfigStore _config;
    private readonly Enrolments _enrolments;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _starting = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private Attempt? _last;

    public DeviceConnect(IServiceProvider services, ConfigStore config, Enrolments enrolments, TimeProvider clock, IHostApplicationLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        _services = services;
        _config = config;
        _enrolments = enrolments;
        _clock = clock;
        lifetime.ApplicationStopping.Register(_stopping.Cancel);
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _last?.Dispose();
        _starting.Dispose();
        _stopping.Dispose();
    }

    /// <summary>The sign-in of the terminal window the client itself runs in: its lines go to <paramref name="echo"/>.</summary>
    public async Task RunHereAsync(ConnectRequest request, Action<ConnectLine> echo, CancellationToken ct = default)
    {
        var (attempt, _) = await StartAsync(request, evenWithAgents: true, ct).ConfigureAwait(false);
        attempt.Follow(echo);
    }

    /// <summary>
    /// CB-3224: another terminal window asks for a code: the open one while it is still valid, else a new one.
    /// </summary>
    public async Task<ConnectProgress> AskAsync(ConnectRequest request, CancellationToken ct = default)
    {
        var (attempt, reused) = await StartAsync(request, evenWithAgents: false, ct).ConfigureAwait(false);
        return attempt.Snapshot(0, reused);
    }

    /// <summary>How the sign-in <paramref name="id"/> stands; null when a later one took its place or it never was.</summary>
    public ConnectProgress? Read(Guid id, int from) => _last is { } last && last.Id == id ? last.Snapshot(from, reused: false) : null;

    private async Task<(Attempt Attempt, bool Reused)> StartAsync(ConnectRequest request, bool evenWithAgents, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _starting.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // The other window wrote client.json just now: read it before the file watcher does.
            _config.Reload();
            var project = request.Project ?? (_config.Current.IsConfigured ? _config.Current.Project : null);
            var main = project is null || string.Equals(project, _config.Current.Project, StringComparison.OrdinalIgnoreCase);
            if (!main) await _enrolments.SyncAsync(ct).ConfigureAwait(false);
            if ((main ? _services : _enrolments.ServicesOf(project!)) is not { } services
                || !SameServer(services.GetRequiredService<ConfigStore>().Current.Server, request.Server))
            {
                return (Ended(project, request.Server, Failed,
                    new($"This client does not serve {project ?? "a project"} on {request.Server}. Run the same connect command again.", true)), false);
            }

            if (_last is { } last && last.IsFor(project, request.Server))
            {
                if (last.IsOpen(_clock.GetUtcNow())) return (last, true);
                if (last.Agent is { } linked && _clock.GetUtcNow() - last.EndedAt < AgentListDelay)
                {
                    return (Ended(project, request.Server, Connected, AlreadyConnected(services, project, [linked])), false);
                }
            }

            var agents = services.GetRequiredService<AgentHost>().Agents.Select(a => a.Handle).Order(StringComparer.Ordinal).ToList();
            if (!evenWithAgents && services.GetRequiredService<ConfigStore>().Current.DeviceId is not null && agents.Count > 0)
            {
                return (Ended(project, request.Server, Connected, AlreadyConnected(services, project, agents)), false);
            }

            var attempt = Replace(new Attempt(project, request.Server, CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token)));
            var signIn = services.GetRequiredService<SignInService>();
            try
            {
                var prompt = await signIn.BeginDeviceAsync(project, _config.Current.DeviceName, ct).ConfigureAwait(false);
                attempt.ExpiresAt = prompt.ExpiresAt;
                attempt.Say("Open this URL in any browser on any device to approve this computer:");
                attempt.Say($"  {prompt.VerificationUri}");
                attempt.Say($"Enter this code: {prompt.UserCode}");
                if (!string.IsNullOrWhiteSpace(prompt.VerificationUriComplete)) attempt.Say($"Or open this link: {prompt.VerificationUriComplete}");
                attempt.Say("Waiting for the board approval...");
                _ = Task.Run(() => FinishAsync(attempt, services, signIn, prompt, request.App), CancellationToken.None);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                attempt.Fail(e.Message, _clock.GetUtcNow());
            }
            catch (OperationCanceledException)
            {
                attempt.Fail("The window that asked for the code was closed.", _clock.GetUtcNow());
                throw;
            }

            return (attempt, false);
        }
        finally
        {
            _starting.Release();
        }
    }

    private Attempt Ended(string? project, string? server, string state, ConnectLine line)
    {
        // Not kept as the last one: an open code of another project stays good.
        var attempt = new Attempt(project, server, new CancellationTokenSource());
        attempt.End(state, line, _clock.GetUtcNow());
        return attempt;
    }

    private Attempt Replace(Attempt next)
    {
        if (_last is not { Approved: true }) _last?.Dispose(); // an approved one still enrols its device
        return _last = next;
    }

    private static ConnectLine AlreadyConnected(IServiceProvider services, string? project, IReadOnlyList<string> agents)
    {
        var status = services.GetRequiredService<DeviceService>().Status;
        var state = status is DeviceStatuses.Approved ? "" : $" (this computer on the board: {status})";
        return new($"This computer is already connected to project {project ?? services.GetRequiredService<ConfigStore>().Current.Project} " +
            $"with {(agents.Count == 1 ? "agent" : "agents")} {string.Join(", ", agents)}{state}. No new code is needed: another approval would make a second agent.");
    }

    private static bool SameServer(string? a, string? b) =>
        string.Equals(a?.TrimEnd('/'), b?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private async Task FinishAsync(Attempt attempt, IServiceProvider services, SignInService signIn, DeviceSignInPrompt prompt, string? app)
    {
        var ct = attempt.Token;
        try
        {
            var result = await signIn.WaitDeviceAsync(prompt, m => attempt.Say($"  {m}"), ct).ConfigureAwait(false);
            attempt.Approved = true;
            var cfg = services.GetRequiredService<ConfigStore>();
            var project = result.Project ?? attempt.Project ?? cfg.Current.Project
                ?? throw new InvalidOperationException("The board approval did not link a project to this computer.");
            attempt.Project = project;
            if (cfg.EnrolmentKey is null && !string.Equals(cfg.Current.Project, project, StringComparison.OrdinalIgnoreCase))
            {
                cfg.Update(c => c.Project = project);
            }

            var device = services.GetRequiredService<DeviceService>();
            if (cfg.Current.DeviceId is null || device.Status is DeviceStatuses.NotEnrolled or DeviceStatuses.SignedOut or DeviceStatuses.NotConfigured)
            {
                await device.EnrollAsync(ct).ConfigureAwait(false);
            }

            if (result.Agent is { Length: > 0 } agent)
            {
                if (cfg.Current.DeviceId is not { } deviceId)
                {
                    throw new InvalidOperationException("The board did not return a device id for this computer.");
                }

                var access = await signIn.GetAccessTokenAsync(ct).ConfigureAwait(false);
                await services.GetRequiredService<IServerApi>()
                    .CallToolAsync(access, project, "agent_save", new { handle = agent, home_device = deviceId.ToString() }, ct).ConfigureAwait(false);
                services.GetRequiredService<ActivityLog>().Write(LogKinds.Info, agent, "linked by device sign-in; homed on this device");
                attempt.Agent = agent;
                attempt.Say($"Connected: project {project}, agent {agent} created by the board and linked to this computer.");
                foreach (var line in await services.GetRequiredService<SignInAgentApp>().ChooseAsync(agent, app, ct).ConfigureAwait(false))
                {
                    attempt.Say(line);
                }
            }
            else
            {
                attempt.Say($"Signed in to project {project}; no agent was linked (the approving account has no project access).");
            }

            services.GetRequiredService<ClientWorker>().Kick();
            attempt.End(Connected, null, _clock.GetUtcNow());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            attempt.Fail("A later connect took its place, or the client stopped.", _clock.GetUtcNow());
        }
        catch (Exception e)
        {
            attempt.Fail(e.Message, _clock.GetUtcNow());
        }
    }

    /// <summary>One code: what it is for, its lines so far, and how it ended.</summary>
    private sealed class Attempt(string? project, string? server, CancellationTokenSource stop) : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly List<ConnectLine> _lines = [];
        private Action<ConnectLine>? _echo;
        private string _state = Waiting;

        public Guid Id { get; } = Guid.NewGuid();

        public CancellationToken Token { get; } = stop.Token;

        /// <summary>The project asked for; without one, the approval names it.</summary>
        public string? Project { get; set; } = project;

        public DateTimeOffset ExpiresAt { get; set; }

        /// <summary>Approved, and the client still enrols the device: a new code now would make a second agent.</summary>
        public bool Approved { get; set; }

        public string? Agent { get; set; }

        public DateTimeOffset EndedAt { get; private set; }

        public bool IsFor(string? otherProject, string? otherServer) =>
            string.Equals(Project, otherProject, StringComparison.OrdinalIgnoreCase) && SameServer(server, otherServer);

        public bool IsOpen(DateTimeOffset now)
        {
            lock (_gate) return _state == Waiting && (Approved || now < ExpiresAt);
        }

        public void Say(string text) => Add(new ConnectLine(text));

        public void Fail(string why, DateTimeOffset now) => End(Failed, new ConnectLine($"Device sign-in failed: {why}", true), now);

        public void End(string state, ConnectLine? line, DateTimeOffset now)
        {
            lock (_gate)
            {
                if (line is not null) Add(line);
                EndedAt = now;
                _state = state;
            }
        }

        public void Follow(Action<ConnectLine> echo)
        {
            lock (_gate)
            {
                foreach (var line in _lines) echo(line);
                _echo += echo;
            }
        }

        public ConnectProgress Snapshot(int from, bool reused)
        {
            lock (_gate) return new ConnectProgress(Id, _state, reused, [.. _lines.Skip(Math.Max(0, from))]);
        }

        // Only cancelled: its waiting task still reads the token.
        public void Dispose() => stop.Cancel();

        private void Add(ConnectLine line)
        {
            lock (_gate)
            {
                _lines.Add(line);
                _echo?.Invoke(line);
            }
        }
    }
}
