using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;

namespace Coordboard.Client.Agents;

/// <summary>A usage limit read from an attached session: the provider's words and when it resets.</summary>
public sealed record AttachedLimitHit(string Error, DateTimeOffset Until);

/// <summary>
/// CB-794: an ATTACHED Claude Code or Antigravity session (a person's own window, or a hand-attached agent) that hits the
/// provider's usage limit was invisible: the client kept reporting it working. This reads what such a session writes
/// (Claude Code's transcript, Antigravity's logs: <see cref="AdapterConfig.SessionLogs"/>) and, on a usage limit, takes
/// the same path as a Kilo session's limit (CB-767, <see cref="AgentHost.ReportSessionLimitAsync"/>): the agent is limited
/// until the reset, its card goes back with a WIP note and the provider breaker trips. The app's
/// <see cref="AdapterConfig.LimitPatterns"/> replace the built-in phrases, so a new provider adds patterns, not code.
/// </summary>
public sealed partial class AttachedLimitWatcher
{
    /// <summary>
    /// The built-in places, per app, when its adapter names no <see cref="AdapterConfig.SessionLogs"/>: the app catalog's
    /// entries (Claude Code's transcripts, Antigravity's logs).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> DefaultSessionLogs = AgentAppCatalog.Default.All
        .Where(p => p.SessionLogs.Count > 0)
        .ToDictionary(p => p.Key, p => p.SessionLogs.ToArray(), StringComparer.Ordinal);

    /// <summary>Files older than this are not read (an old conversation's limit is long over).</summary>
    public static readonly TimeSpan Recent = TimeSpan.FromHours(1);

    // A file's creation time comes from a coarser clock than DateTime.UtcNow: a file made just after the start can read
    // a few milliseconds before it.
    private static readonly TimeSpan CreationSlack = TimeSpan.FromSeconds(2);

    private const int MaxFilesPerPattern = 20;
    private const int MaxReadBytes = 1 << 20;

    private readonly AgentHost _host;
    private readonly ConfigStore _config;
    private readonly TimeProvider _clock;
    private readonly ActivityLog _log;
    private readonly string _home;
    private readonly string _appData;
    private readonly string _localAppData;
    private readonly IAgentAppCatalog _apps;
    private readonly DateTime _startedUtc = DateTime.UtcNow;

    // CB-1624: when a log file was created (tests set it: Linux keeps no settable creation time).
    private readonly Func<string, DateTime> _createdUtc;
    private readonly Dictionary<(string Handle, string Path), long> _offsets = [];

    public AttachedLimitWatcher(AgentHost host, ConfigStore config, TimeProvider clock, ActivityLog log,
        string? home = null, string? appData = null, string? localAppData = null, Func<string, DateTime>? createdUtc = null, IAgentAppCatalog? apps = null)
    {
        _host = host;
        _createdUtc = createdUtc ?? File.GetCreationTimeUtc;
        _config = config;
        _clock = clock;
        _log = log;
        _home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _appData = appData ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        _localAppData = localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _apps = apps ?? AgentAppCatalog.Default;
    }

    /// <summary>One pass over every attached Claude Code / Antigravity agent; returns the handles it limited.</summary>
    public async Task<IReadOnlyList<string>> TickAsync(CancellationToken ct)
    {
        var limited = new List<string>();
        var cfg = _config.Current;
        foreach (var a in _host.Agents)
        {
            if (_host.AttachedFor(a.Handle) is null || _host.KiloSession(a.Handle) is not null)
            {
                continue; // a Kilo session has its own watch (CB-767); a run the client started classifies its own output
            }

            var local = cfg.Agents.GetValueOrDefault(a.Handle);
            var app = DefaultAdapters.NormalizeApp(local?.App is { Length: > 0 } la && la != AgentLocalConfig.AttachedSessionApp ? la : a.App ?? "generic");
            var template = DefaultAdapters.Resolve(cfg, app);
            if (string.Equals(template.LimitDetection, "off", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var profile = _apps.For(app);
            IEnumerable<string>? logs = template.SessionLogs.Count > 0 ? template.SessionLogs
                : profile.SessionLogs.Count > 0 ? profile.SessionLogs
                : DefaultSessionLogs.GetValueOrDefault(app);
            if (logs is null)
            {
                continue;
            }

            var workDir = string.IsNullOrWhiteSpace(local?.WorkDir) ? null : local!.WorkDir;
            var patterns = OutputParsers.CompileLimitPatterns(template.LimitPatterns, out _);
            var hit = Scan(a.Handle, app, profile, logs, workDir, patterns);
            var now = _clock.GetUtcNow();
            string? card;
            lock (a.Gate)
            {
                if (hit is null || a.LimitUntil > now)
                {
                    continue; // nothing new, or already limited (the reset wake brings it back)
                }

                card = a.Card?.Key ?? a.SessionCard;
            }

            _log.Write(LogKinds.Limit, a.Handle, $"attached {app} session hit the provider's usage limit until {hit.Until:u}");
            await _host.ReportSessionLimitAsync(a.Handle, workDir, card, hit.Error, hit.Until, ct).ConfigureAwait(false);
            limited.Add(a.Handle);
        }

        return limited;
    }

    private AttachedLimitHit? Scan(string handle, string app, AgentAppProfile profile, IEnumerable<string> logs, string? workDir, Regex[] patterns)
    {
        var claudeTranscript = profile.Conversations == AgentConversationKind.ClaudeCode;
        AttachedLimitHit? hit = null;
        foreach (var pattern in logs)
        {
            var expanded = Expand(pattern, workDir);
            if (expanded is null)
            {
                continue;
            }

            foreach (var file in Files(expanded))
            {
                foreach (var line in NewLines(handle, file))
                {
                    var found = claudeTranscript && file.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
                        ? ClaudeEntry(line, patterns, _clock.GetUtcNow())
                        : TextLine(line, patterns, _clock.GetUtcNow());
                    if (found is null && !claudeTranscript && IsTransient(line) && Matches(line, patterns))
                    {
                        _log.Write(LogKinds.Limit, handle, $"attached {app} session: a transient rate limit (retried by the app), not a usage limit");
                    }

                    hit = found ?? hit; // the last limit line wins: it has the latest reset
                }
            }
        }

        return hit;
    }

    private string? Expand(string pattern, string? workDir)
    {
        if (pattern.Contains("{workdirSlug}", StringComparison.Ordinal) && workDir is null)
        {
            return null;
        }

        return pattern.Replace("{home}", _home, StringComparison.Ordinal)
            .Replace("{appdata}", _appData, StringComparison.Ordinal)
            .Replace("{localappdata}", _localAppData, StringComparison.Ordinal)
            .Replace("{workdirSlug}", workDir is null ? "" : AgentReportBuilder.ProjectSlug(workDir), StringComparison.Ordinal);
    }

    private static IEnumerable<string> Files(string pattern)
    {
        var dir = Path.GetDirectoryName(pattern);
        var name = Path.GetFileName(pattern);
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name) || !Directory.Exists(dir))
        {
            return [];
        }

        try
        {
            var since = DateTime.UtcNow - Recent;
            return new DirectoryInfo(dir).EnumerateFiles(name, SearchOption.TopDirectoryOnly)
                .Where(f => f.LastWriteTimeUtc >= since)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(MaxFilesPerPattern)
                .Select(f => f.FullName)
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// The whole lines written since the last pass. A file met for the first time is read from its end (its old lines
    /// are history), unless it was created after the watcher started (a new conversation: read it all).
    /// </summary>
    private List<string> NewLines(string handle, string file)
    {
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = fs.Length;
            if (!_offsets.TryGetValue((handle, file), out var offset))
            {
                offset = _createdUtc(file) >= _startedUtc - CreationSlack ? 0 : length;
            }

            if (length < offset)
            {
                offset = 0; // truncated or replaced
            }

            if (length - offset > MaxReadBytes)
            {
                offset = length - MaxReadBytes;
            }

            fs.Seek(offset, SeekOrigin.Begin);
            var buffer = new byte[length - offset];
            fs.ReadExactly(buffer);
            var end = Array.LastIndexOf(buffer, (byte)'\n');
            _offsets[(handle, file)] = end < 0 ? offset : offset + end + 1; // a half-written last line is read next pass
            return end < 0 ? [] : [.. Encoding.UTF8.GetString(buffer, 0, end).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// A Claude Code transcript entry: only an API error (<c>isApiErrorMessage</c>) counts, never the conversation's own
    /// text (a card about limits must not limit the agent). A rejected <c>quotaLimits</c> gives the exact reset; else
    /// the words (the app's patterns, or the built-in phrases) and the reset they name.
    /// </summary>
    public static AttachedLimitHit? ClaudeEntry(string line, IReadOnlyList<Regex> patterns, DateTimeOffset now)
    {
        if (!line.Contains("\"isApiErrorMessage\":true", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("isApiErrorMessage", out var api) || api.ValueKind != JsonValueKind.True)
            {
                return null; // the words only appear inside the conversation (a tool result quoting a transcript)
            }

            var text = Text(root) ?? "";
            if (root.TryGetProperty("quotaLimits", out var q) && q.ValueKind == JsonValueKind.Object
                && q.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String && st.GetString() == "rejected"
                && q.TryGetProperty("resetsAt", out var r) && r.TryGetInt64(out var secs))
            {
                var until = DateTimeOffset.FromUnixTimeSeconds(secs);
                var type = q.TryGetProperty("rateLimitType", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                var window = type is not null && type.Contains("seven_day", StringComparison.Ordinal) ? " (weekly limit)" : "";
                return until > now ? new AttachedLimitHit(text + window, until) : null;
            }

            return Matches(text, patterns) ? new AttachedLimitHit(text, ProviderLimits.ResetAt(text, now) ?? now.AddHours(1)) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A retry sooner than this is a transient rate limit the app retries by itself, not a used-up quota.</summary>
    public static readonly TimeSpan ShortRetry = TimeSpan.FromMinutes(5);

    /// <summary>
    /// A log line (Antigravity): the app's patterns, or the built-in phrases (RESOURCE_EXHAUSTED, Quota exceeded…). Google
    /// logs every 429 as RESOURCE_EXHAUSTED, also a per-minute (or per-second) quota the app retries by itself: a quota
    /// metric per minute/second, or a retryDelay under <see cref="ShortRetry"/>, is transient (<see cref="IsTransient"/>)
    /// and limits nothing. A daily or plan quota, or one with no retryDelay, is a limit.
    /// </summary>
    public static AttachedLimitHit? TextLine(string line, IReadOnlyList<Regex> patterns, DateTimeOffset now)
    {
        if (!Matches(line, patterns) || IsTransient(line))
        {
            return null;
        }

        var until = ProviderLimits.ResetAt(line, now) ?? (RetryDelay(line) is { } delay ? now + delay : null);
        var said = line.Length > 400 ? line[..400] : line;
        return new AttachedLimitHit(said.Trim(), until ?? now.AddHours(1));
    }

    /// <summary>Whether a quota line is a transient rate limit: a per-minute/per-second quota, or a short retryDelay.</summary>
    public static bool IsTransient(string line) =>
        PerShortWindowRegex().IsMatch(line) || RetryDelay(line) is { } delay && delay < ShortRetry;

    private static TimeSpan? RetryDelay(string line) =>
        RetryDelayRegex().Match(line) is { Success: true } m && int.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out var secs) && secs > 0
            ? TimeSpan.FromSeconds(secs)
            : null;

    private static bool Matches(string text, IReadOnlyList<Regex> patterns) =>
        patterns.Count > 0 ? patterns.Any(p => OutputParsers.SafeIsMatch(p, text)) : ProviderLimits.IsUsageLimit(text);

    private static string? Text(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("content", out var c))
        {
            return null;
        }

        if (c.ValueKind == JsonValueKind.String)
        {
            return c.GetString();
        }

        if (c.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var part in c.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
            {
                return t.GetString();
            }
        }

        return null;
    }

    // Google's RetryInfo: "retryDelay": "37s" (or retryDelay:37s in a log line).
    [GeneratedRegex(@"retry_?delay""?\s*[:=]\s*""?(\d+)(?:\.\d+)?s", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RetryDelayRegex();

    // "requests per minute", "per_minute", "PerMinutePerProject", "tokens per second".
    [GeneratedRegex(@"per[ _]?(minute|second)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PerShortWindowRegex();
}
