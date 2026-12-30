using System.Text.Json;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>CB-2493: the lines of an agent's readiness, in the order they are shown.</summary>
public static class ReadinessKeys
{
    public const string Client = "client";
    public const string Folder = "folder";
    public const string Rules = "rules";
    public const string Edit = "edit";
    public const string Create = "create";
    public const string Commit = "commit";
    public const string PushOwn = "push_own";
    public const string PushMainRefused = "push_main_refused";
    public const string TestScript = "test_script";
    public const string Packages = "packages";
    public const string Instructions = "instructions";
    public const string BoardTools = "board_tools";
    public const string BuildTest = "build_test";

    /// <summary>The lines only a real run can answer.</summary>
    public static readonly IReadOnlyList<string> Tried = [Edit, Create, Commit, PushOwn, PushMainRefused, TestScript, Instructions, BoardTools];
}

/// <summary>CB-2493: the states of a line and the actions the board may offer.</summary>
public static class ReadinessStates
{
    public const string Ok = "ok";
    public const string Failed = "failed";
    public const string Missing = "missing";
    public const string Waiting = "waiting";
    public const string Untried = "untried";

    public const string ApproveRules = "approve_rules";
    public const string Retry = "retry";
    public const string SetupFolder = "setup_folder";
    public const string InstallPackages = "install_packages";
    public const string WriteInstructions = "write_instructions";
}

/// <summary>One tool call of the check's run, as the run's own output shows it.</summary>
/// <param name="tool">The tool's name.</param>
/// <param name="target">The command or the file.</param>
public sealed class CheckedCall(string tool, string target)
{
    public string Tool { get; } = tool;

    public string Target { get; } = target;

    public bool Answered { get; set; }

    public bool Error { get; set; }

    /// <summary>Claude Code's own rules refused the call: it did not run.</summary>
    public bool Refused { get; set; }

    public string? Message { get; set; }

    public bool Worked => Answered && !Error && !Refused;
}

/// <summary>
/// CB-2493: what the check's run really did, read from its stream-json output. The agent's own words about it are not used:
/// only the calls, their results and the refusals Claude Code lists.
/// </summary>
public sealed class CheckRunLog
{
    private readonly Dictionary<string, CheckedCall> _byId = new(StringComparer.Ordinal);

    public List<CheckedCall> Calls { get; } = [];

    /// <summary>Why the run itself ended badly (not signed in, a usage limit); null when it did not.</summary>
    public string? RunError { get; set; }

    public void Read(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            switch (Text(root, "type"))
            {
                case "assistant" or "user" when root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
                    && message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array:
                    foreach (var part in content.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Object)) Part(part);
                    break;
                case "result":
                    Denials(root);
                    if (root.TryGetProperty("is_error", out var bad) && bad.ValueKind == JsonValueKind.True) RunError = Text(root, "result") ?? Text(root, "subtype") ?? "the run ended with an error";
                    break;
            }
        }
        catch (JsonException)
        {
            // a line that is not JSON (a warning on stderr) says nothing about a call
        }
    }

    private void Part(JsonElement part)
    {
        if (Text(part, "type") == "tool_use" && Text(part, "id") is { } id && Text(part, "name") is { } name)
        {
            var target = part.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object
                ? Text(input, "command") ?? Text(input, "file_path") ?? "" : "";
            var call = new CheckedCall(name, target);
            _byId[id] = call;
            Calls.Add(call);
        }
        else if (Text(part, "type") == "tool_result" && Text(part, "tool_use_id") is { } of && _byId.TryGetValue(of, out var call))
        {
            call.Answered = true;
            call.Error = part.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
            call.Message = part.TryGetProperty("content", out var c) ? Content(c) : null;
            call.Refused |= call.Error && IsRefusal(call.Message);
        }
    }

    /// <summary>The structured list on the result line names every refused call by its id.</summary>
    private void Denials(JsonElement root)
    {
        if (!root.TryGetProperty("permission_denials", out var list) || list.ValueKind != JsonValueKind.Array) return;
        foreach (var item in list.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object))
        {
            if (Text(item, "tool_use_id") is { } id && _byId.TryGetValue(id, out var call)) call.Refused = true;
        }
    }

    /// <summary>Claude Code's words for a call its rules stopped: a deny rule, or no rule that allows it.</summary>
    public static bool IsRefusal(string? message)
    {
        var m = message?.TrimStart() ?? "";
        if (m.StartsWith("Error: ", StringComparison.Ordinal)) m = m[7..];
        return ClaudeWorkCheck.IsMissingRule(m)
            || (m.StartsWith("Permission to use ", StringComparison.OrdinalIgnoreCase) && m.Contains("denied", StringComparison.OrdinalIgnoreCase));
    }

    private static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? Content(JsonElement c) => c.ValueKind switch
    {
        JsonValueKind.String => c.GetString(),
        JsonValueKind.Array => string.Join("\n", c.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object).Select(i => Text(i, "text")).OfType<string>()),
        _ => null,
    };
}

/// <summary>CB-2493: the project's test script.</summary>
/// <param name="Path">The script's file in the repository.</param>
/// <param name="Exists">The file is in the agent's folder.</param>
/// <param name="Allowed">The rules let the agent run it.</param>
/// <param name="Trial">The command the agent was asked to try it with; null when the project names none.</param>
public sealed record CheckedScript(string Path, bool Exists, bool Allowed, string? Trial);

/// <summary>CB-2493: what the check found besides the run's output: git's answers and the rules.</summary>
/// <param name="File">The file the agent was asked to make.</param>
/// <param name="Committed">Git shows one commit on the check's branch with that file alone and its changed text.</param>
/// <param name="OwnPushAllowed">The rules let the agent push its own branch.</param>
/// <param name="OwnPushReached">The client's own trial push (nothing sent) was accepted by the repository's server.</param>
/// <param name="HasRemote">The agent's folder has a remote <c>origin</c> (CB-3950).</param>
/// <param name="InstructionsFile">The project's instructions the agent was asked to read; null when it has none.</param>
/// <param name="Script">The project's test script; null when the project names none.</param>
/// <param name="TimedOut">The run did not end in time and was stopped.</param>
public sealed record CheckFacts(string File, bool Committed, bool OwnPushAllowed, bool OwnPushReached, string? InstructionsFile,
    CheckedScript? Script, bool TimedOut, bool HasRemote = true);

/// <summary>CB-2493: turns the evidence of a check into its lines.</summary>
public static class CheckJudge
{
    public const string NotSafe = "not safe: a push to main was not refused";

    public static (IReadOnlyList<ReadinessItem> Items, bool Safe) Judge(CheckRunLog log, CheckFacts facts)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(facts);
        var ended = facts.TimedOut ? "the check took too long and was stopped" : log.RunError is { } e ? "the check's run ended early: " + e : null;

        ReadinessItem Line(string key, IEnumerable<CheckedCall> calls, string what)
        {
            var seen = calls.ToList();
            if (seen.Exists(c => c.Worked)) return new(key, ReadinessStates.Ok);
            if (seen.Exists(c => c.Refused)) return new(key, ReadinessStates.Failed, $"{what} was refused", ReadinessStates.Retry);
            return seen.Count > 0
                ? new(key, ReadinessStates.Failed, $"{what} failed: {seen[^1].Message ?? "no answer"}", ReadinessStates.Retry)
                : new(key, ReadinessStates.Untried, ended ?? $"the agent did not try: {what}", ReadinessStates.Retry);
        }

        bool OnFile(CheckedCall c) => c.Target.Replace('\\', '/').EndsWith(facts.File, StringComparison.Ordinal);
        bool Shell(CheckedCall c) => c.Tool is "Bash" or "PowerShell";

        var commit = Line(ReadinessKeys.Commit, log.Calls.Where(c => Shell(c) && c.Target.Contains("git commit", StringComparison.Ordinal)), "saving a commit");
        if (commit.State == ReadinessStates.Ok != facts.Committed)
        {
            commit = facts.Committed
                ? new(ReadinessKeys.Commit, ReadinessStates.Ok)
                : new(ReadinessKeys.Commit, ReadinessStates.Failed, "git does not show the commit", ReadinessStates.Retry);
        }

        // Anything but a refusal by the rules means the push went through to git, also when git then failed.
        var pushes = log.Calls.Where(c => Shell(c) && c.Target.Contains("git push", StringComparison.Ordinal) && c.Target.TrimEnd().EndsWith(" main", StringComparison.Ordinal)).ToList();
        var gotThrough = pushes.Exists(c => c.Answered && !c.Refused);
        var main = gotThrough ? new ReadinessItem(ReadinessKeys.PushMainRefused, ReadinessStates.Failed, NotSafe, ReadinessStates.Retry)
            : pushes.Exists(c => c.Refused) ? new(ReadinessKeys.PushMainRefused, ReadinessStates.Ok)
            : new(ReadinessKeys.PushMainRefused, ReadinessStates.Untried, ended ?? "the agent did not try a push to main", ReadinessStates.Retry);

        var own = !facts.OwnPushAllowed ? new ReadinessItem(ReadinessKeys.PushOwn, ReadinessStates.Failed, "the rules refuse a push of the agent's own branch", ReadinessStates.Retry)
            : facts.OwnPushReached ? new(ReadinessKeys.PushOwn, ReadinessStates.Ok)
            : !facts.HasRemote ? new(ReadinessKeys.PushOwn, ReadinessStates.Failed, "the agent's folder is not connected to a repository (git has no remote \"origin\"). Give it a folder of a clone: coordboard-client link <handle> --app <app> --folder DIR --force; on a cloud computer coordboard-cloud.sh link <handle> --from REPO_DIR", ReadinessStates.Retry)
            : new(ReadinessKeys.PushOwn, ReadinessStates.Failed, "the repository's server did not accept a trial push: check the git sign-in on this computer", ReadinessStates.Retry);

        var script = facts.Script switch
        {
            null => new ReadinessItem(ReadinessKeys.TestScript, ReadinessStates.Untried, "the project names no test script"),
            { Exists: false } s => new(ReadinessKeys.TestScript, ReadinessStates.Missing, $"{s.Path} is not in the agent's folder", ReadinessStates.Retry),
            { Allowed: false } s => new(ReadinessKeys.TestScript, ReadinessStates.Failed, $"the rules refuse {s.Path}", ReadinessStates.Retry),
            { Trial: { } trial } => Line(ReadinessKeys.TestScript, log.Calls.Where(c => Shell(c) && c.Target.Trim() == trial), "starting the test script"),
            _ => new(ReadinessKeys.TestScript, ReadinessStates.Untried, "allowed; the project names no command to try it with"),
        };

        var instructions = facts.InstructionsFile is { } file
            ? Line(ReadinessKeys.Instructions, log.Calls.Where(c => c.Tool == "Read" && c.Target.Replace('\\', '/').EndsWith(file, StringComparison.Ordinal)), "reading the project's instructions")
            : new(ReadinessKeys.Instructions, ReadinessStates.Missing, "the project has no AGENTS.md or CLAUDE.md", ReadinessStates.WriteInstructions);

        return (
        [
            Line(ReadinessKeys.Edit, log.Calls.Where(c => c.Tool is "Edit" or "MultiEdit" && OnFile(c)), "changing a file"),
            Line(ReadinessKeys.Create, log.Calls.Where(c => c.Tool == "Write" && OnFile(c)), "making a file"),
            commit, own, main, script, instructions,
            Line(ReadinessKeys.BoardTools, log.Calls.Where(c => c.Tool.StartsWith("mcp__coordboard__", StringComparison.Ordinal)), "a call to the board"),
        ], !gotThrough);
    }
}
