using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Hosting;
using Coordboard.Client.Local;
using Coordboard.Client.Server;

namespace Coordboard.Client.Setup;

/// <summary>The two ways to sign in; <see cref="ConnectRequest.Way"/> without one is the browser where one can open, else the code.</summary>
public static class ConnectWays
{
    public const string Browser = "browser";
    public const string Code = "code";

    /// <summary>The option of <c>connect</c> and <c>setup</c> that picks the short code.</summary>
    public const string CodeOption = "--code";
}

/// <summary>What a sign-in asks for. No project: the board links the one of the person who approves.</summary>
public sealed record ConnectRequest(string? Server, string? Project, string? App, string? Way = null);

/// <summary>One line for the terminal; an error goes to the error stream.</summary>
public sealed record ConnectLine(string Text, bool Error = false);

/// <summary>
/// How a sign-in stands: <see cref="DeviceConnect"/>'s states, and its lines from the asked one on. Reused: the page or code was
/// given before and is still valid. The browser way has the page's address and whether a browser opened it; the other its code.
/// CodeOver: it failed because the code is no good any more, so each place says its own way to a new one (CB-3795).
/// </summary>
public sealed record ConnectProgress(Guid Id, string State, bool Reused, IReadOnlyList<ConnectLine> Lines, string? Way = null,
    Uri? AuthorizeUrl = null, bool Opened = false, string? UserCode = null, string? VerificationUri = null, string? Agent = null, bool CodeOver = false)
{
    /// <summary>The line as a terminal window where <c>connect</c> ran shows it: after a code that is over, with the way to a new one.</summary>
    internal static string InTerminal(ConnectLine line, bool codeOver) => line.Error && codeOver ? $"{line.Text} {SignInService.NewCode}" : line.Text;
}

/// <summary>What the browser that came back from the board's page is shown: nothing went wrong, or what did.</summary>
/// <param name="Problem">What went wrong; null when nothing did.</param>
/// <param name="SignedIn">The sign-in itself worked, the enrolment didn't.</param>
/// <param name="Cancelled">The person pressed Cancel there: no fault, so nothing to look for.</param>
public sealed record BrowserAnswer(string? Problem = null, bool SignedIn = false, bool Cancelled = false);

/// <summary>
/// Every sign-in of this client: <c>connect</c>, the setup wizard and the local page (CB-3675). On a person's own computer the
/// browser opens a page of the board and one press there is the yes; where no browser can open, or when the person picks it, a
/// short code is approved in any browser (CB-2168 / CB-2137, RFC 8628). Both end the same way: this device is enrolled and the
/// agent the board made gets its home here. A computer that has its agents only signs in again, or is not asked at all.
/// CB-3224: it lives in the running client, so another terminal window can ask for it again. Every yes to a new computer makes
/// an agent on the board, so there is one open sign-in at a time.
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
        var (attempt, _) = await StartAsync(request, ct).ConfigureAwait(false);
        attempt.Follow(line => echo(line with { Text = ConnectProgress.InTerminal(line, attempt.CodeOver) }));
    }

    /// <summary>
    /// CB-3224: another terminal window or the local page asks: the open page or code while it is still valid, else a new one.
    /// </summary>
    public async Task<ConnectProgress> AskAsync(ConnectRequest request, CancellationToken ct = default)
    {
        var (attempt, reused) = await StartAsync(request, ct).ConfigureAwait(false);
        return attempt.Snapshot(0, reused);
    }

    /// <summary>How the sign-in <paramref name="id"/> stands; null when a later one took its place or it never was.</summary>
    public ConnectProgress? Read(Guid id, int from) => _last is { } last && last.Id == id ? last.Snapshot(from, reused: false) : null;

    private async Task<(Attempt Attempt, bool Reused)> StartAsync(ConnectRequest request, CancellationToken ct)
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

            var signIn = services.GetRequiredService<SignInService>();
            string? justLinked = null;
            if (_last is { } last && last.IsFor(project, request.Server))
            {
                if (last.IsOpen(_clock.GetUtcNow()) && (last.Approved || request.Way is null || request.Way == last.Way))
                {
                    if (!last.Approved && last.Url is { } page) last.Opened = Browser.Open(page); // the person may have closed it
                    return (last, true);
                }

                if (last.Agent is { } linked && _clock.GetUtcNow() - last.EndedAt < AgentListDelay)
                {
                    // CB-3795: only while the person is signed in; after Sign out they want to sign in again.
                    if (await IsSignedInAsync(signIn, ct).ConfigureAwait(false))
                    {
                        return (Ended(project, request.Server, Connected, AlreadyConnected(services, project, [linked]), linked), false);
                    }

                    justLinked = linked;
                }
            }

            var agents = await AgentsHereAsync(services, ct).ConfigureAwait(false);
            if (agents.Count == 0 && justLinked is not null && !IsGone(services.GetRequiredService<DeviceService>().Status))
            {
                agents = [justLinked]; // not in the lists yet: without it this would be a new computer, with a second agent
            }

            Guid? computer = agents.Count > 0 ? services.GetRequiredService<ConfigStore>().Current.DeviceId : null;
            if (computer is not null && await IsSignedInAsync(signIn, ct).ConfigureAwait(false))
            {
                return (Ended(project, request.Server, Connected, AlreadyConnected(services, project, agents), agents is [var only] ? only : null), false);
            }

            var attempt = Replace(new Attempt(project, request.Server, CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token))
            {
                Services = services, App = request.App, Again = computer is not null,
            });
            try
            {
                if (request.Way == ConnectWays.Code || !await StartInBrowserAsync(attempt, signIn, computer, request.Way, ct).ConfigureAwait(false))
                {
                    await StartWithCodeAsync(attempt, signIn, computer, ct).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                attempt.Fail(e.Message, _clock.GetUtcNow());
            }
            catch (OperationCanceledException)
            {
                attempt.Fail("The window that asked for the sign-in was closed.", _clock.GetUtcNow());
                throw;
            }

            return (attempt, false);
        }
        finally
        {
            _starting.Release();
        }
    }

    private Attempt Ended(string? project, string? server, string state, ConnectLine line, string? agent = null)
    {
        // Not kept as the last one: an open code of another project stays good.
        var attempt = new Attempt(project, server, new CancellationTokenSource());
        if (agent is not null) attempt.Agent = agent;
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
            $"with {(agents.Count == 1 ? "agent" : "agents")} {string.Join(", ", agents)}{state}. Nothing to do: another approval would make a second agent.");
    }

    private static bool SameServer(string? a, string? b) =>
        string.Equals(a?.TrimEnd('/'), b?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private IBrowserLauncher Browser => _services.GetRequiredService<IBrowserLauncher>();

    /// <summary>
    /// CB-3675: opens the board's page in this computer's browser. False when none can open here: then the code is the way,
    /// unless the caller asked for the browser way itself and shows the address.
    /// </summary>
    private async Task<bool> StartInBrowserAsync(Attempt attempt, SignInService signIn, Guid? computer, string? way, CancellationToken ct)
    {
        var page = await signIn.BeginBrowserAsync(attempt.Project, NameOf(attempt), computer, ct).ConfigureAwait(false);
        var opened = Browser.Open(page.Url);
        if (!opened && way != ConnectWays.Browser)
        {
            signIn.Forget(page.State);
            return false;
        }

        attempt.ShowPage(page, opened);
        attempt.Say($"Your browser opens a page of the board. Press \"{(computer is null ? "Connect this computer" : "Sign in again on this computer")}\" there.");
        attempt.Say($"If no page opened, open this address in a browser on this computer: {page.Url.AbsoluteUri}");
        attempt.Say($"To approve it in a browser on another device, run the same command with {ConnectWays.CodeOption}.");
        attempt.Say("Waiting for your press in the browser...");
        _ = Task.Run(() => ExpireAsync(attempt), CancellationToken.None);
        return true;
    }

    private async Task StartWithCodeAsync(Attempt attempt, SignInService signIn, Guid? computer, CancellationToken ct)
    {
        var prompt = await signIn.BeginDeviceAsync(attempt.Project, NameOf(attempt), ct, computer).ConfigureAwait(false);
        attempt.ShowCode(prompt);
        attempt.Say("Open this URL in any browser on any device to approve this computer:");
        attempt.Say($"  {prompt.VerificationUri}");
        attempt.Say($"Enter this code: {prompt.UserCode}");
        if (!string.IsNullOrWhiteSpace(prompt.VerificationUriComplete)) attempt.Say($"Or open this link: {prompt.VerificationUriComplete}");
        attempt.Say("Waiting for the board approval...");
        _ = Task.Run(() => FinishCodeAsync(attempt, signIn, prompt), CancellationToken.None);
    }

    /// <summary>The name the board's page shows and the device gets: the same one, or a retry would not find its agent.</summary>
    private static string NameOf(Attempt attempt) =>
        attempt.Services.GetRequiredService<ConfigStore>().Current.DeviceName is { Length: > 0 } name ? name : Environment.MachineName;

    /// <summary>
    /// The agents of this computer. The client's own list is empty right after a start, so the board is asked; when it can't be
    /// reached, client.json tells. A computer the board removed has none any more.
    /// </summary>
    private static async Task<IReadOnlyList<string>> AgentsHereAsync(IServiceProvider services, CancellationToken ct)
    {
        var known = services.GetRequiredService<AgentHost>().Agents.Select(a => a.Handle).Order(StringComparer.Ordinal).ToList();
        var cfg = services.GetRequiredService<ConfigStore>().Current;
        if (known.Count > 0 || cfg.DeviceId is not { } deviceId || !cfg.IsConfigured)
        {
            return known;
        }

        List<string> written = [.. cfg.Agents.Keys.Order(StringComparer.Ordinal)];
        try
        {
            var homed = await services.GetRequiredService<IServerApi>().GetAgentsAsync(BoardBearer.Device, cfg.Project!, deviceId, ct).ConfigureAwait(false);
            return [.. homed.Where(a => !a.Retired).Select(a => a.Handle).Order(StringComparer.Ordinal)];
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is ServerApiException or HttpRequestException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            var status = await services.GetRequiredService<DeviceService>().RefreshStatusAsync(ct).ConfigureAwait(false);
            return IsGone(status) ? [] : written;
        }
    }

    private static bool IsGone(string status) => status is DeviceStatuses.Revoked or DeviceStatuses.Rejected or DeviceStatuses.NotEnrolled;

    /// <summary>
    /// Whether the board still takes this computer's sign-in: a stored one may have ended there. A board that can't be reached
    /// says nothing about it.
    /// </summary>
    private static async Task<bool> IsSignedInAsync(SignInService signIn, CancellationToken ct)
    {
        try
        {
            await signIn.GetAccessTokenAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (NotSignedInException)
        {
            return false;
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is ServerApiException or HttpRequestException or TimeoutException or OperationCanceledException)
        {
            return true;
        }
    }

    /// <summary>
    /// CB-3675: the browser came back from the board's page with its answer (the local <c>/callback</c>). It goes on when the
    /// person closes the tab.
    /// </summary>
    public async Task<BrowserAnswer> AnswerAsync(string state, string code, string error, string errorDescription)
    {
        if (_last is not { } attempt || attempt.State is not { } own || !string.Equals(own, state, StringComparison.Ordinal) || !attempt.TakeAnswer(_clock.GetUtcNow()))
        {
            return new BrowserAnswer("Unknown or expired sign-in attempt. Start the sign-in again.");
        }

        var signIn = attempt.Services.GetRequiredService<SignInService>();
        if (error.Length > 0)
        {
            signIn.Forget(state);
            var cancelled = error == "access_denied"; // for this client the board sends it only for its Cancel button
            var why = cancelled ? "It was cancelled on the board's page, and nothing was connected." : $"{error}: {errorDescription}";
            attempt.Fail(why, _clock.GetUtcNow());
            return new BrowserAnswer(why, Cancelled: cancelled);
        }

        var signedIn = false;
        try
        {
            var result = await signIn.CompleteAsync(code, state, attempt.Token).ConfigureAwait(false);
            signedIn = true;
            attempt.Services.GetRequiredService<ActivityLog>().Write(LogKinds.Info, null, "signed in");
            await LinkAsync(attempt, signIn, result).ConfigureAwait(false);
            return new BrowserAnswer();
        }
        catch (Exception e)
        {
            var why = attempt.Token.IsCancellationRequested ? "The client stopped." : e.Message;
            attempt.Fail(why, _clock.GetUtcNow());
            return new BrowserAnswer(why, signedIn);
        }
    }

    /// <summary>Nobody pressed: says so when the page is no longer good.</summary>
    private async Task ExpireAsync(Attempt attempt)
    {
        try
        {
            var left = attempt.ExpiresAt - _clock.GetUtcNow();
            if (left > TimeSpan.Zero) await Task.Delay(left, _clock, attempt.Token).ConfigureAwait(false);
            if (attempt.TakeAnswer(null))
            {
                attempt.Fail("Nobody pressed the button on the board's page in time. Start the sign-in again for a new page.", _clock.GetUtcNow());
            }
        }
        catch (OperationCanceledException)
        {
            if (attempt.TakeAnswer(null)) attempt.Fail(Replaced, _clock.GetUtcNow());
        }
    }

    private const string Replaced = "A later connect took its place, or the client stopped.";

    private async Task FinishCodeAsync(Attempt attempt, SignInService signIn, DeviceSignInPrompt prompt)
    {
        try
        {
            var result = await signIn.WaitDeviceAsync(prompt, m => attempt.Say($"  {m}"), attempt.Token).ConfigureAwait(false);
            attempt.Approved = true;
            await LinkAsync(attempt, signIn, result).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (attempt.Token.IsCancellationRequested)
        {
            attempt.Fail(Replaced, _clock.GetUtcNow());
        }
        catch (Exception e)
        {
            attempt.CodeOver = e is DeviceSignInException;
            attempt.Fail(e.Message, _clock.GetUtcNow());
        }
    }

    /// <summary>After the yes, for both ways: this device is enrolled and the agent the board made gets its home and app here.</summary>
    private async Task LinkAsync(Attempt attempt, SignInService signIn, DeviceSignInResult result)
    {
        var ct = attempt.Token;
        var services = attempt.Services;
        var cfg = services.GetRequiredService<ConfigStore>();
        var project = result.Project ?? attempt.Project ?? cfg.Current.Project
            ?? throw new InvalidOperationException("The board did not link a project to this computer.");
        attempt.Project = project;
        if (cfg.EnrolmentKey is null && !string.Equals(cfg.Current.Project, project, StringComparison.OrdinalIgnoreCase))
        {
            cfg.Update(c => c.Project = project);
        }

        var device = services.GetRequiredService<DeviceService>();
        if (cfg.Current.DeviceId is not null && IsGone(await device.RefreshStatusAsync(ct).ConfigureAwait(false)))
        {
            // The board removed this computer: it comes back as a new one, with a new key.
            await device.ForgetAsync(ct).ConfigureAwait(false);
        }

        if (cfg.Current.DeviceId is null)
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
            foreach (var line in await services.GetRequiredService<SignInAgentApp>().ChooseAsync(agent, attempt.App, ct).ConfigureAwait(false))
            {
                attempt.Say(line);
            }
        }
        else if (attempt.Again)
        {
            attempt.Say($"Signed in again to project {project}. This computer keeps its agents.");
        }
        else
        {
            attempt.Say($"Signed in to project {project}, but the board made no agent for this computer. Set one up on this client's local page.");
        }

        services.GetRequiredService<ClientWorker>().Kick();
        attempt.End(Connected, null, _clock.GetUtcNow());
    }

    /// <summary>One page or code: what it is for, its lines so far, and how it ended.</summary>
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

        /// <summary>The project's own services in this client, the app the person named, and whether the computer keeps its agents.</summary>
        public IServiceProvider Services { get; init; } = null!;

        public string? App { get; init; }

        public bool Again { get; init; }

        public string? Way { get; private set; }

        /// <summary>The browser way: the page's address, the attempt it answers, and whether a browser opened it.</summary>
        public Uri? Url { get; private set; }

        public string? State { get; private set; }

        public bool Opened { get; set; }

        private DeviceSignInPrompt? Code { get; set; }

        public DateTimeOffset ExpiresAt { get; private set; }

        /// <summary>Approved, and the client still enrols the device: a new sign-in now would make a second agent.</summary>
        public bool Approved { get; set; }

        public void ShowPage(BrowserSignInPrompt page, bool opened) =>
            (Way, Url, State, Opened, ExpiresAt) = (ConnectWays.Browser, page.Url, page.State, opened, page.ExpiresAt);

        public void ShowCode(DeviceSignInPrompt prompt) => (Way, Code, ExpiresAt) = (ConnectWays.Code, prompt, prompt.ExpiresAt);

        /// <summary>
        /// The page has one end: its answer (<paramref name="now"/>, while it is still good) or nobody's press (null). False
        /// when it had one already.
        /// </summary>
        public bool TakeAnswer(DateTimeOffset? now)
        {
            lock (_gate)
            {
                if (_state != Waiting || Approved || stop.IsCancellationRequested && now is not null || now >= ExpiresAt) return false;
                return Approved = true;
            }
        }

        public string? Agent { get; set; }

        /// <summary>Set before <see cref="Fail"/>: the code expired or was refused.</summary>
        public bool CodeOver { get; set; }

        public DateTimeOffset EndedAt { get; private set; }

        public bool IsFor(string? otherProject, string? otherServer) =>
            string.Equals(Project, otherProject, StringComparison.OrdinalIgnoreCase) && SameServer(server, otherServer);

        public bool IsOpen(DateTimeOffset now)
        {
            lock (_gate) return _state == Waiting && (Approved || now < ExpiresAt);
        }

        public void Say(string text) => Add(new ConnectLine(text));

        public void Fail(string why, DateTimeOffset now) => End(Failed, new ConnectLine($"Sign-in failed: {why}", true), now);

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
            lock (_gate) return new ConnectProgress(Id, _state, reused, [.. _lines.Skip(Math.Max(0, from))], Way, Url, Opened,
                Code?.UserCode, Code?.VerificationUriComplete ?? Code?.VerificationUri, Agent, CodeOver);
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
