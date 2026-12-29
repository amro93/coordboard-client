using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-3501: Claude Code asks for many commands that only read, because a rule can't describe them safely. When the project's
/// list has that switch and a person said yes to it, the client answers such a request itself; every other one goes to the
/// board. Claude Code asks only after its own refusals, so a refused command never gets here. It is a protection against
/// mistakes: an agent can read every file of its account with its Read tool anyway.
/// </summary>
public sealed class ReadingCommands
{
    private readonly ConfigStore _config;
    private readonly IGitCommands _git;
    private readonly ActivityLog _log;
    private readonly Func<string, string?> _runFolder;
    private readonly string _claudeHome;

    /// <summary><paramref name="runFolder"/> names the folder an agent's run works in, when it is not its work folder.</summary>
    public ReadingCommands(ConfigStore config, IGitCommands git, ActivityLog log, Func<string, string?>? runFolder = null, string? claudeHome = null)
    {
        _config = config;
        _git = git;
        _log = log;
        _runFolder = runFolder ?? (_ => null);
        _claudeHome = claudeHome ?? HeadlessPermissions.DefaultClaudeHome;
    }

    /// <summary>The answer to an <c>approval_request</c> for a Bash command that only reads; null for anything else.</summary>
    public byte[]? Answer(string handle, byte[] body)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (!WorkRules.ReadingAllowed(_config.Current)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement is not { ValueKind: JsonValueKind.Object } call || !Is(call, "method", "tools/call") || !call.TryGetProperty("id", out var id)
                || !call.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object || !Is(p, "name", "approval_request")
                || !p.TryGetProperty("arguments", out var args) || args.ValueKind != JsonValueKind.Object || !Is(args, "tool_name", "Bash")
                || args.EnumerateObject().Any(a => a.Name is not ("tool_name" or "input" or "tool_use_id"))
                || !args.TryGetProperty("input", out var input) || CommandOf(input) is not { } command
                || !Allows(handle, command)) return null;
            return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id,
                result = new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(new { behavior = "allow", updatedInput = input }) } } },
            }));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// CB-3949: the same for a request over ACP (the console, a wake turn). Only Claude Code's own shape of a Bash call counts:
    /// the tool's name and its raw input. The title is for people and is not judged. CB-3958: <paramref name="folder"/> is
    /// the one this session works in, since the agent's last run may have been in another; without one the board is asked.
    /// </summary>
    public bool Allows(string handle, Acp.AcpPermissionRequest request, string? folder)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.InputJson is not { Length: > 0 } json || string.IsNullOrWhiteSpace(folder) || !WorkRules.ReadingAllowed(_config.Current)
            || DefaultAdapters.NormalizeApp(_config.Current.Agents.GetValueOrDefault(handle)?.App ?? "") != Claude.ClaudeOptions.App) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement is { ValueKind: JsonValueKind.Object } call && Is(call, "name", "Bash") && Is(call, "kind", "execute")
                && call.TryGetProperty("rawInput", out var input) && CommandOf(input) is { } command && Allows(handle, command, folder);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool Is(JsonElement e, string name, string value) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() == value;

    /// <summary>The command of a Bash call; null when its input has anything this client doesn't know.</summary>
    private static string? CommandOf(JsonElement input) =>
        input.ValueKind == JsonValueKind.Object
        && !input.EnumerateObject().Any(a => a.Name is not ("command" or "description" or "timeout" or "run_in_background"))
        && input.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String ? command.GetString() : null;

    /// <summary>
    /// Whether the command needs no answer from the board. One that passes is written to the client's log.
    /// <paramref name="sessionFolder"/>: where the session works; null for the folder of the agent's run.
    /// </summary>
    public bool Allows(string handle, string command, string? sessionFolder = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        var cfg = _config.Current;
        if (!WorkRules.ReadingAllowed(cfg) || cfg.Agents.GetValueOrDefault(handle)?.WorkDir is not { Length: > 0 } work || !Directory.Exists(work)
            || (sessionFolder is not null && !Directory.Exists(sessionFolder))) return false;
        try
        {
            var folder = sessionFolder ?? (_runFolder(handle) is { Length: > 0 } run && Directory.Exists(run) ? run : work);
            var rules = ClaudeWorkCheck.Evaluate(folder, _claudeHome, [], acpMode: null);
            // CB-3958: a person's own ask rule is a wish to be asked: Read(...) counts like a refusal here, Bash(...) for each part.
            if (rules.Unreadable || ReadingPrograms.AsksFor(command, rules.Ask)) return false;
            if (!ReadingPrograms.OnlyReads(command, folder, new ReadingPlaces(Folders(handle, cfg, folder, work), rules.Deny.Concat(rules.Ask)), _git)) return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false; // not known: the board is asked
        }

        var shown = ReportRedactor.Redact(command.ReplaceLineEndings("; ")) ?? "";
        _log.Write(LogKinds.Run, handle, "only reads, so nobody was asked: " + (shown.Length <= 500 ? shown : shown[..499] + "…"));
        return true;
    }

    /// <summary>
    /// The agent's folder, the folders a person named, and the agent's own other work copies of those repositories: a worktree on
    /// a branch <c>agent/&lt;handle&gt;-&lt;KEY&gt;-&lt;number&gt;</c>. The main checkout and other agents' copies are not among them.
    /// </summary>
    private List<string> Folders(string handle, ClientConfig cfg, string folder, string work)
    {
        var folders = new List<string> { folder, work };
        folders.AddRange(cfg.WorkRulesReadFolders);
        var own = new Regex($"^branch refs/heads/agent/{Regex.Escape(handle)}-{Regex.Escape(cfg.Project ?? "")}-[0-9]");
        foreach (var repository in folders.Where(Directory.Exists).Distinct(StringComparer.Ordinal).ToList())
        {
            string? at = null;
            foreach (var line in (_git.Run(repository, "worktree", "list", "--porcelain") ?? "").Split('\n').Select(l => l.TrimEnd('\r')))
            {
                if (line.StartsWith("worktree ", StringComparison.Ordinal)) at = line["worktree ".Length..];
                else if (at is not null && own.IsMatch(line)) folders.Add(at);
            }
        }

        return folders;
    }
}
