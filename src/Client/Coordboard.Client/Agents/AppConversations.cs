using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Coordboard.Client.Config;

namespace Coordboard.Client.Agents;

/// <summary>An app's own conversation an agent works in, as last seen by the client (CB-370).</summary>
public sealed record AppConversation(string App, string Id, string WorkDir, DateTimeOffset SeenAt);

/// <summary>
/// CB-370: finds the conversation an agent's app works in, so a restart resumes it instead of starting a blank one.
/// Claude Code: the newest transcript (<c>&lt;session&gt;.jsonl</c>) of the agent's folder in <c>~/.claude/projects</c>.
/// Kilo: <c>kilo session list --format json</c> run in the folder, newest top-level session whose folder is the agent's
/// (every worktree of one repository is one Kilo project, CB-571, so the list is filtered by folder).
/// </summary>
public sealed class AppConversationLocator
{
    /// <summary>Runs a command in a folder and answers its standard output, or null when it failed.</summary>
    public delegate Task<string?> RunCommand(string fileName, IReadOnlyList<string> args, string workDir, CancellationToken ct);

    private readonly string _userProfile;
    private readonly Func<string, string?> _find;
    private readonly RunCommand _run;

    /// <param name="userProfile">The user's home folder (Claude Code's transcripts); tests replace it.</param>
    /// <param name="find">Finds an app's executable (<see cref="CommandResolver.TryFind"/>); tests replace it.</param>
    /// <param name="run">Runs <c>kilo session list</c>; tests replace it.</param>
    public AppConversationLocator(string? userProfile = null, Func<string, string?>? find = null, RunCommand? run = null)
    {
        _userProfile = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _find = find ?? CommandResolver.TryFind;
        _run = run ?? RunAsync;
    }

    /// <summary>The apps a restart can resume on their conversation.</summary>
    public static bool CanResume(string app) => DefaultAdapters.NormalizeApp(app) is "claude-code" or "kilo-code";

    /// <summary>The arguments that open the app on <paramref name="conversation"/> (interactive, in its own console).</summary>
    public static IReadOnlyList<string> ResumeArgs(string app, string conversation) => DefaultAdapters.NormalizeApp(app) switch
    {
        "claude-code" => ["--resume", conversation],
        "kilo-code" => ["--session", conversation],
        _ => throw new ArgumentException($"{app} can't be resumed on a conversation", nameof(app)),
    };

    /// <summary>The app's current conversation in <paramref name="workDir"/>, or null when none is found.</summary>
    public async Task<string?> LocateAsync(string app, string workDir, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workDir);
        return DefaultAdapters.NormalizeApp(app) switch
        {
            "claude-code" => LatestClaudeSession(workDir),
            "kilo-code" => await LatestKiloSessionAsync(workDir, ct).ConfigureAwait(false),
            _ => null,
        };
    }

    private string? LatestClaudeSession(string workDir)
    {
        var dir = Path.Combine(_userProfile, ".claude", "projects", AgentReportBuilder.ProjectSlug(workDir));
        try
        {
            return Directory.Exists(dir)
                ? new DirectoryInfo(dir).EnumerateFiles("*.jsonl")
                    .Where(f => Guid.TryParse(Path.GetFileNameWithoutExtension(f.Name), out _))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Select(f => Path.GetFileNameWithoutExtension(f.Name))
                    .FirstOrDefault()
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<string?> LatestKiloSessionAsync(string workDir, CancellationToken ct)
    {
        var kilo = _find("kilo");
        if (kilo is null)
        {
            return null;
        }

        var json = await _run(kilo, ["session", "list", "--format", "json"], workDir, ct).ConfigureAwait(false);
        return json is null ? null : ParseKiloSessions(json, workDir);
    }

    /// <summary>
    /// The newest top-level session of <paramref name="workDir"/> in the output of <c>kilo session list --format json</c>
    /// (an array of sessions with <c>id</c>, <c>directory</c>, <c>parentID</c> and <c>time.updated</c> or <c>updated</c>).
    /// A session with no folder in the list counts as the folder's (older Kilo builds). Public for tests.
    /// </summary>
    public static string? ParseKiloSessions(string json, string workDir)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var want = Normalize(workDir);
            return doc.RootElement.EnumerateArray()
                .Where(s => s.ValueKind == JsonValueKind.Object)
                .Select(s => (Id: Str(s, "id"), Dir: Str(s, "directory"), Parent: Str(s, "parentID") ?? Str(s, "parentId"), Updated: Updated(s)))
                .Where(s => s.Id is not null && s.Parent is null && (s.Dir is null || string.Equals(Normalize(s.Dir), want, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(s => s.Updated)
                .Select(s => s.Id)
                .FirstOrDefault();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static double Updated(JsonElement s)
    {
        static double Of(JsonElement v) => v.ValueKind switch
        {
            JsonValueKind.Number => v.GetDouble(),
            JsonValueKind.String when DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) => t.ToUnixTimeMilliseconds(),
            JsonValueKind.String when double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) => n,
            _ => 0,
        };

        if (s.TryGetProperty("time", out var time) && time.ValueKind == JsonValueKind.Object && time.TryGetProperty("updated", out var tu))
        {
            return Of(tu);
        }

        return s.TryGetProperty("updated", out var u) ? Of(u) : 0;
    }

    private static string Normalize(string dir) => dir.Replace('\\', '/').TrimEnd('/');

    private static async Task<string?> RunAsync(string fileName, IReadOnlyList<string> args, string workDir, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        try
        {
            using var p = Process.Start(psi);
            if (p is null)
            {
                return null;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var stdout = p.StandardOutput.ReadToEndAsync(timeout.Token);
            _ = p.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                p.Kill(entireProcessTree: true);
                return null;
            }

            return p.ExitCode == 0 ? await stdout.ConfigureAwait(false) : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
