using System.Text;
using System.Text.Json;
using Coordboard.Client.Config;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-2892: asks an agent app itself whether it is signed in on this computer. Only for apps with a command that answers this
/// from the computer, without a model call: Claude Code (<c>claude auth status</c>) and Codex (<c>codex login status</c>).
/// </summary>
public sealed class AppSignIn(IProcessRunner runner, Func<string, DateTimeOffset?>? changedAt = null)
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>Whether the app has such a command.</summary>
    public static bool CanAsk(string app) => DefaultAdapters.NormalizeApp(app) is "claude-code" or "codex";

    /// <summary>
    /// When the app's saved sign-in last changed; null when it is not in a file (the Mac's keychain, a key in the environment). An
    /// app can call itself signed in with a sign-in the provider refuses, so a "yes" alone is no proof of a new one.
    /// </summary>
    public DateTimeOffset? ChangedAt(string app) => (changedAt ?? FileChangedAt)(DefaultAdapters.NormalizeApp(app));

    /// <summary>The app's own answer; null when it gave none that can be read.</summary>
    public async Task<bool?> AskAsync(string app, CancellationToken ct)
    {
        var key = DefaultAdapters.NormalizeApp(app);
        (string Command, string[] Args)? ask = key switch
        {
            "claude-code" => ("claude", ["auth", "status"]),
            "codex" => ("codex", ["login", "status"]),
            _ => null,
        };
        if (ask is not { } command) return null;

        IAgentProcess? process = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Limit);
            process = runner.Start(new ProcessSpec(command.Command, command.Args, null, new Dictionary<string, string>(StringComparer.Ordinal), null));
            var said = new StringBuilder();
            await foreach (var line in process.Output.ReadAllAsync(limit.Token).ConfigureAwait(false)) said.AppendLine(line);
            var code = await process.Exit.WaitAsync(limit.Token).ConfigureAwait(false);
            return key == "codex" ? OfCodex(said.ToString(), code) : OfClaude(said.ToString());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            process?.Kill();
            return null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null; // not installed, or it can't be started: nothing is known
        }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>Claude Code answers in JSON: <c>{"loggedIn": true, ...}</c>. Nothing else in it is read: it can name an account.</summary>
    private static bool? OfClaude(string said)
    {
        var (from, to) = (said.IndexOf('{', StringComparison.Ordinal), said.LastIndexOf('}'));
        if (from < 0 || to < from) return null;
        try
        {
            using var doc = JsonDocument.Parse(said[from..(to + 1)]);
            return doc.RootElement.TryGetProperty("loggedIn", out var yes) && yes.ValueKind is JsonValueKind.True or JsonValueKind.False ? yes.GetBoolean() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Codex answers with its exit code; "not logged in" tells a no from a command that failed.</summary>
    private static bool? OfCodex(string said, int code) =>
        code == 0 ? true : said.Contains("not logged in", StringComparison.OrdinalIgnoreCase) ? false : null;

    private static DateTimeOffset? FileChangedAt(string key)
    {
        var file = key switch
        {
            "claude-code" => Path.Combine(ClaudeWorkCheck.DefaultConfigDir, ".credentials.json"),
            "codex" => Path.Combine(
                Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } home
                    ? home
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"),
                "auth.json"),
            _ => null,
        };
        try
        {
            return file is not null && File.Exists(file) ? new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
