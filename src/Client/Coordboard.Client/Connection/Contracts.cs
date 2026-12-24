namespace Coordboard.Client.Connection;

// CB-1958: the target shape of the client's connection service. Only ITokenProvider and AuthHandler are implemented in the
// spike (Tokens.cs, AuthHandler.cs); the rest are the contracts the later slices implement (plan:
// docs/dev/cb1958-cb1957-client-connections-and-acp.md). Kept here so the slices code against one agreed surface.

/// <summary>CB-1958: one project's (enrolment's) connection to its board: its HTTP client, tokens and one health.</summary>
public interface IBoardConnection
{
    /// <summary>The enrolment key (<c>server/project</c>, lower-cased server authority, upper-cased project).</summary>
    string EnrolmentKey { get; }

    Uri Server { get; }

    string Project { get; }

    string? Tenant { get; }

    /// <summary>The board client: AuthHandler + TenantHandler + one resilience policy over the shared primary handler.</summary>
    HttpClient Http { get; }

    ITokenProvider Tokens { get; }

    /// <summary>The one health of this connection (push stream, last call, last refusal), read by status and doctor.</summary>
    ConnectionHealth Health { get; }

    event EventHandler<ConnectionHealth>? HealthChanged;
}

public enum ConnectionState
{
    Unknown,
    Connected,
    Degraded,
    Unreachable,
    Refused,
}

/// <summary>CB-1958: what every caller reports into and every status page reads from (instead of each loop's own field).</summary>
public sealed record ConnectionHealth(
    ConnectionState State,
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset? LastFailureAt,
    string? LastError,
    int? LastStatus,
    bool PushConnected);

/// <summary>CB-1958: the kinds of secret the vault holds; each kind lives under <c>{enrolmentKey}/{kind}/{id}</c>.</summary>
public enum CredentialKind
{
    DeviceKey,
    RefreshToken,
    AgentSecret,
    MergeCredential,
    CliSecret,
    PageSecret,
    KiloPassword,
}

/// <summary>
/// CB-1958: the one credential store of the client: one key scheme, keys moved from the three old schemes on first start.
/// The OS stores (Windows Credential Manager, libsecret, macOS Keychain) stay behind it as they are.
/// </summary>
public interface ICredentialVault
{
    ValueTask<string?> GetAsync(string enrolmentKey, CredentialKind kind, string id, CancellationToken ct = default);

    ValueTask SetAsync(string enrolmentKey, CredentialKind kind, string id, string secret, CancellationToken ct = default);

    ValueTask DeleteAsync(string enrolmentKey, CredentialKind kind, string id, CancellationToken ct = default);

    /// <summary>Every secret of an enrolment (a removed project forgets them all at once).</summary>
    ValueTask ForgetEnrolmentAsync(string enrolmentKey, CancellationToken ct = default);

    /// <summary>Moves secrets from the old key schemes; idempotent, safe to run on every start.</summary>
    ValueTask<int> MigrateLegacyKeysAsync(CancellationToken ct = default);
}

public enum SessionKind
{
    /// <summary>A run the client started, which talks to the board through the local proxy.</summary>
    Run,

    /// <summary>A session an app holds over the client's HTTP MCP endpoint.</summary>
    McpProxy,
    Attach,
    SupervisedClaim,
    Supervisor,
    AcpConsole,
    Kilo,
}

/// <summary>CB-1958: a live session or lease the client holds for a run, with its own end action.</summary>
public sealed record SessionEntry(Guid RunId, SessionKind Kind, string Project, string Handle, DateTimeOffset StartedAt, DateTimeOffset? ExpiresAt);

/// <summary>
/// CB-1958: every session and lease keyed by run id, with one end path (ends the board side, drops tokens and caches of
/// the run) and one prune of expired entries. Replaces the per-feature dictionaries that today grow without a prune.
/// </summary>
public interface ISessionRegistry
{
    /// <summary>Adds the run, or replaces its entry of the same kind. Refused (<see cref="SessionEndedException"/>) once the run has ended.</summary>
    SessionEntry Register(SessionEntry entry, Func<CancellationToken, ValueTask>? onEnd = null);

    /// <summary>The run has ended: nothing may be started or kept for it any more.</summary>
    bool HasEnded(Guid runId);

    bool TryGet(Guid runId, out SessionEntry? entry);

    IReadOnlyList<SessionEntry> Active(string? project = null);

    /// <summary>
    /// The one end of a run: it counts as ended first, then every end action runs. An action that fails is logged and never
    /// reaches the caller, whose own clean-up goes on.
    /// </summary>
    ValueTask EndAsync(Guid runId, string reason, CancellationToken ct = default);

    /// <summary>Ends every entry past its <see cref="SessionEntry.ExpiresAt"/>; returns how many. Nothing calls it yet: the ACP sessions (CB-1970, CB-1957) will.</summary>
    ValueTask<int> PruneAsync(CancellationToken ct = default);
}

/// <summary>CB-1958: whether a board call may be sent again after a failure (the retry-safety matrix in the plan).</summary>
public enum RetrySafety
{
    /// <summary>Reads (GET/HEAD): retry on timeouts, 408/425/429/5xx and connection errors.</summary>
    Idempotent,

    /// <summary>Writes the board deduplicates (fence, idempotency key, set-state): retried like reads.</summary>
    IdempotentWrite,

    /// <summary>Other writes: only when the board did nothing (connection refused, 429/503 with Retry-After).</summary>
    Unsafe,

    /// <summary>Never retried by the pipeline (streams, tools/call, downloads): the caller owns recovery.</summary>
    Never,
}
