using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Coordboard.Client.Config;

namespace Coordboard.Client.Agents;

/// <summary>Everything an adapter needs to start one run.</summary>
public sealed record RunContext(
    string Handle,
    string Project,
    string? Model,
    Guid SessionId,
    bool FreshSession,
    string Prompt,
    string? WorkDir,
    string LocalToken,
    string McpUrl,
    bool IsSupervised = false,
    bool ReadOnly = false,
    string? CliSessionId = null,
    string? TraceParent = null,
    int MaxRunMinutes = 0,
    // CB-3616: the agent's own start options (Claude Code only), already checked.
    Claude.ClaudeStartArgs? Claude = null);

/// <summary>A process to start. Secrets travel only in <see cref="Env"/>, never in files.</summary>
public sealed record ProcessSpec(
    string FileName,
    IReadOnlyList<string> Args,
    string? WorkDir,
    IReadOnlyDictionary<string, string> Env,
    string? StdIn,
    // CB-2351: the input stays open for more messages (JSON lines) until the client closes it.
    bool TakesMessages = false,
    // CB-3303: whose agent this is. Its process is written down, so a client that starts can end what a killed one left.
    Acp.AcpProcessOwner? Owner = null);

/// <summary>What the adapter read from the agent app's output during a run.</summary>
public sealed class RunUsage
{
    public long? ContextTokens { get; set; }

    /// <summary>CB-2645: the app compacted the conversation and named no new size since: any size known before is out of date.</summary>
    public bool ContextCompacted { get; set; }

    public long? TokensIn { get; set; }

    public long? TokensOut { get; set; }

    public bool LimitHit { get; set; }

    public DateTimeOffset? LimitUntil { get; set; }

    public string LimitWindow { get; set; } = "5h";

    /// <summary>CB-3822: Claude Code's own word on the window that refused last; it names the exact reset.</summary>
    public System.Text.Json.JsonElement? RefusedWindow { get; set; }

    /// <summary>The agent's last message text (used as its progress note in the next hand-over).</summary>
    public string? LastText { get; set; }

    /// <summary>
    /// CB-670: the tools this run's config denies (Kilo: kilo.json), so the Kilo parser can read a "no such tool" answer
    /// as a permission denial. Set once per run from the run's work folder.
    /// </summary>
    public IReadOnlyCollection<string>? DeniedTools { get; set; }

    /// <summary>CB-670: the output said the run has no such tool and the config denied it.</summary>
    public bool PermissionDenied { get; set; }

    /// <summary>CB-670: which denied tool the output said it did not have.</summary>
    public string? DeniedTool { get; set; }

    /// <summary>
    /// CB-504: the app itself reported the denial (Antigravity's <c>result.denied_actions[]</c> or its "auto-denied"
    /// stderr), so the run failed even though it exited 0 and may have done other work. Unlike Kilo's inferred denial
    /// (CB-670), this one is never read from the model's own words.
    /// </summary>
    public bool DenialReported { get; set; }

    /// <summary>CB-2304 part 5: the commands and file operations the app refused this run (Claude's permission_denials), for the board report.</summary>
    public IReadOnlyList<PermissionDenial> RefusedCommands { get; set; } = [];

    public HashSet<string> ToolsUsed { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// CB-496: tool calls this run made, as the app's output shows them; null when the app's output doesn't show tool
    /// calls (then the supervisor's no-progress guard relies on the loop detector and the commits only).
    /// </summary>
    public int? ToolCalls { get; set; }

    /// <summary>CB-2351: whether the turn has ended and what still runs in the background, for apps whose output says so.</summary>
    public RunActivity Activity { get; set; } = RunActivity.None;

    /// <summary>CB-2351: whether the turn that answers the run's prompt has ended.</summary>
    internal bool PromptAnswered { get; set; }

    public HashSet<string> FilesWritten { get; } = new(StringComparer.Ordinal);
    public List<string> CommandsRun { get; } = [];
    public List<string> Commits { get; } = [];
    public List<string> Tests { get; } = [];
    public HashSet<string> PendingBashToolIds { get; } = new(StringComparer.Ordinal);
    public decimal? CostUsd { get; set; }
    /// <summary>CB-2624: <see cref="CostUsd"/> is the whole session's cost so far, not this run's (<see cref="SessionCost"/> says for which apps).</summary>
    public bool CostIsSessionTotal { get; set; }

    /// <summary>CB-3760: whether this run is charged by use (<see cref="RunPayer"/>); null: the app doesn't say, or not clearly.</summary>
    public bool? PaidByUse => RunPayer.Of(AppSaysPaidByUse, PlanExceeded);

    /// <summary>What the app's start line says about it.</summary>
    internal bool? AppSaysPaidByUse { get; set; }

    /// <summary>The app said during the run that it works on extra usage beyond the subscription.</summary>
    internal bool PlanExceeded { get; set; }

    public string? TranscriptPath { get; set; }
    /// <summary>CB-503: external CLI session ID captured from the output stream (e.g. Kilo's <c>sessionID</c>).</summary>
    public string? ExternalSessionId { get; set; }
    /// <summary>
    /// CB-3635: the conversation Claude Code says it works in. From its start line only: a run that could not resume names one in
    /// its result line too. Apart from <see cref="ExternalSessionId"/>, which also tells a run that began from one that did not (CB-32).
    /// </summary>
    internal string? ClaudeConversation { get; set; }
    /// <summary>CB-3497: Claude Code could not resume: it has no conversation with that id (never had it, or not for this folder).</summary>
    internal bool ConversationMissing { get; set; }
    /// <summary>Goose streams assistant text in fragments of one message; the parser appends fragments with the same id.</summary>
    internal string? LastStreamMessageId { get; set; }
    /// <summary>An ACP turn's streamed agent text chunks (joined for <see cref="LastText"/>).</summary>
    internal System.Text.StringBuilder? AcpText { get; set; }
    /// <summary>The tool-call ids an ACP turn reported, so updates of one call count it once.</summary>
    internal HashSet<string>? AcpToolIds { get; set; }
    /// <summary>CB-503: error message from the last parsed JSON error event, used for limit-pattern matching.</summary>
    public string? LastErrorMessage { get; set; }

    /// <summary>
    /// CB-1261: the run started without the board's tools (why, e.g. "the coordboard MCP server failed"), as the app's own
    /// start line says (Claude Code's <c>system/init</c>). Every board call of such a run fails, so the host stops it at
    /// once, backs off and tells the board once, instead of restarting it into the same failure. Null when the tools are
    /// there or the app's output doesn't say.
    /// </summary>
    public string? BoardToolsMissing { get; set; }

    /// <summary>CB-2483: the app's own error says it is not signed in on this computer (<see cref="SignInFailure"/>).</summary>
    public bool SignedOut { get; set; }

    /// <summary>CB-2497: Claude Code's tool calls still without an outcome (id to tool and what it touches), newest 64.</summary>
    internal Dictionary<string, (string Tool, string? Target)> OpenToolCalls { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// CB-2497: calls that were refused for a missing rule, and calls of the same kinds that went through, in the order the
    /// output shows them. The host takes them out after every line.
    /// </summary>
    public Queue<WorkToolOutcome> WorkOutcomes { get; } = new();
}

public interface IAgentAdapter
{
    string App { get; }

    ProcessSpec Build(RunContext ctx);

    void ParseLine(string line, RunUsage usage, DateTimeOffset now);

    /// <summary>
    /// CB-1298: the app's output shows every tool call, so a run that printed none made none. The host starts such a run's
    /// <see cref="RunUsage.ToolCalls"/> at 0, not null: a silent turn (an app that exits at once, or prints nothing it
    /// parses) is then a turn with no tool calls, which the no-progress guard counts, instead of an app that can't tell.
    /// </summary>
    bool CountsToolCalls { get; }
}

public interface IAdapterFactory
{
    IAgentAdapter For(string app);
}

public sealed class AdapterFactory(ConfigStore config, IOutputParserRegistry? parsers = null) : IAdapterFactory
{
    public IAgentAdapter For(string app) =>
        new TemplateAdapter(DefaultAdapters.NormalizeApp(app), DefaultAdapters.Resolve(config.Current, app), parsers);
}

/// <summary>
/// Adapter driven by a command template from <c>client.json</c> (or the built-in defaults). The
/// local token and MCP URL are passed as <c>COORDBOARD_AGENT_TOKEN</c> / <c>COORDBOARD_MCP_URL</c>.
/// </summary>
public sealed class TemplateAdapter(string app, AdapterConfig template, IOutputParserRegistry? parsers = null, bool? windows = null) : IAgentAdapter
{
    public string App { get; } = app;

    private readonly IOutputParser _parser = (parsers ?? OutputParserRegistry.Default).For(template.Parser)
        ?? (parsers ?? OutputParserRegistry.Default).For("text")
        ?? throw new InvalidOperationException($"No output parser registry entry for '{template.Parser}' or the text fallback.");

    // CB-435: the app's own limit patterns, when configured, replace the built-in phrases. A pattern that does not
    // compile is skipped (named in InvalidLimitPatterns, which the host logs) so the adapter still runs.
    private readonly (Regex[] Valid, List<string> Invalid) _limits = CompileLimits(template.LimitPatterns);

    private Regex[] _limitPatterns => _limits.Valid;

    /// <summary>CB-435 review: configured limit patterns that are not valid regular expressions (skipped).</summary>
    public IReadOnlyList<string> InvalidLimitPatterns => _limits.Invalid;

    private static (Regex[], List<string>) CompileLimits(IEnumerable<string>? patterns) =>
        (OutputParsers.CompileLimitPatterns(patterns, out var invalid), invalid);

    public ProcessSpec Build(RunContext ctx)
    {
        if (string.IsNullOrWhiteSpace(template.Command))
        {
            throw new InvalidOperationException($"No command is configured for agent app '{App}'. Set adapters.{App}.command in client.json.");
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["{sessionId}"] = ctx.SessionId.ToString(),
            ["{cliSessionId}"] = ctx.CliSessionId ?? "",
            [PromptPlace] = ctx.Prompt,
            ["{model}"] = ctx.Model ?? "",
            ["{handle}"] = ctx.Handle,
            ["{project}"] = ctx.Project,
            ["{mcpUrl}"] = ctx.McpUrl,
            ["{workDir}"] = ctx.WorkDir ?? "",
        };
        var needsCliSession = template.ResumeArgs.Any(a => a.Contains("{cliSessionId}", StringComparison.Ordinal));
        var canResume = !ctx.FreshSession && template.ResumeArgs.Count > 0 && (!needsCliSession || !string.IsNullOrWhiteSpace(ctx.CliSessionId));
        var argTemplate = canResume ? template.ResumeArgs : template.FreshArgs;
        var promptOnInput = PromptGoesToInput(argTemplate);
        var args = argTemplate.Where(a => !promptOnInput || a != PromptPlace).Select(a => Fill(a, values)).ToList();
        // CB-1254: an unsupervised run uses the folder's .mcp.json; a folder without the board server gets it inline too,
        // or the run has no board tools and no approval_request (its permission-prompt tool) and fails at once. CB-3461: so does
        // one in a folder linked for another agent, or it would join the board as that one.
        if ((ctx.IsSupervised || ctx.Claude?.StrictMcp == true || !FolderOwner.ClaudeJoinsAs(ctx.Handle, ctx.WorkDir, ctx.Project))
            && string.Equals(App, "claude-code", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("--mcp-config");
            args.Add(BuildMcpConfigJson(ctx.McpUrl));
        }

        if (!string.IsNullOrWhiteSpace(ctx.Model))
        {
            args.AddRange(template.ModelArgs.Select(a => Fill(a, values)));
        }
        if (ctx.ReadOnly && template.ReadOnlyArgs.Count > 0)
        {
            // CB-3615: a client.json written before PowerShell was refused too still gets it, or a plan-first run edits through it.
            args.AddRange(template.ReadOnlyArgs.Select(a => a == "Edit Write MultiEdit NotebookEdit Bash" ? a + " PowerShell" : Fill(a, values)));
        }

        // CB-588: a client.json adapter written before the allow was a default still gets it, or every board tool
        // call of a headless run in a folder without settings would be refused.
        if (string.Equals(App, "claude-code", StringComparison.OrdinalIgnoreCase) && !AllowsBoardTools(args))
        {
            args.Add("--allowedTools");
            args.Add(BoardToolsAllow);
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        // CB-2375: an approval_request is answered after up to the project's Approval wait; Claude Code gave up after 60 s.
        // A value in client.json (adapters.claude-code.env) wins.
        if (string.Equals(App, "claude-code", StringComparison.OrdinalIgnoreCase))
        {
            env[BoardCallLimits.ClaudeVariable] = BoardCallLimits.ClaudeToolTimeout(Environment.GetEnvironmentVariable(BoardCallLimits.ClaudeVariable));
            env[BoardCallLimits.ClaudeStartVariable] = BoardCallLimits.ClaudeStartTimeout(Environment.GetEnvironmentVariable(BoardCallLimits.ClaudeStartVariable)); // CB-1259
            env[BackgroundWork.ClaudeVariable] = BackgroundWork.ClaudeLimit(Environment.GetEnvironmentVariable(BackgroundWork.ClaudeVariable), ctx.MaxRunMinutes); // CB-2351
        }

        foreach (var (k, v) in template.Env)
        {
            env[k] = Fill(v, values);
        }

        foreach (var (k, v) in ctx.Claude?.Env ?? new Dictionary<string, string>())
        {
            env[k] = v; // CB-3615: after client.json's own, so nothing there takes the git lock out by accident
        }

        env["COORDBOARD_AGENT_TOKEN"] = ctx.LocalToken;
        env["COORDBOARD_MCP_URL"] = ctx.McpUrl;
        env["COORDBOARD_PROJECT"] = ctx.Project;
        env["COORDBOARD_AGENT"] = ctx.Handle;
        env["COORDBOARD_SESSION_ID"] = ctx.SessionId.ToString();
        // CB-680: the child's board calls join this attempt's trace.
        if (ctx.IsSupervised && !string.IsNullOrWhiteSpace(ctx.TraceParent))
        {
            env["TRACEPARENT"] = ctx.TraceParent;
        }

        var stdin = promptOnInput || string.Equals(template.PromptVia, "stdin", StringComparison.OrdinalIgnoreCase) ? ctx.Prompt : null;
        // CB-2351: a run that waits for a background command takes the board's messages meanwhile.
        var takesMessages = stdin is not null && string.Equals(App, "claude-code", StringComparison.OrdinalIgnoreCase) && CanStreamInput(args);
        if (takesMessages)
        {
            args.AddRange(["--input-format", "stream-json"]);
            stdin = ClaudeMessage(stdin!);
        }

        // CB-3616: before the client's own arguments, one argument per option.
        var chosen = string.Equals(App, "claude-code", StringComparison.OrdinalIgnoreCase) ? ctx.Claude : null;
        return new ProcessSpec(chosen?.Program ?? template.Command, chosen?.Before(args) ?? args, ctx.WorkDir, env, stdin, takesMessages);
    }

    private const string PromptPlace = "{prompt}";

    /// <summary>
    /// CB-3066: the apps that read their whole task from standard input when the command line has none, tried with several
    /// lines: Kilo Code 7.8.40 and OpenCode 2.6.4. Any other app keeps it as an argument, which a batch file then refuses.
    /// </summary>
    private static readonly string[] ReadsTaskFromInput = ["kilo-code", "opencode"];

    /// <summary>
    /// CB-3066: a batch file can't take the task as an argument (<see cref="SafeStart"/>). Judged by the file that is really
    /// started and at every run, so it also holds for a client.json that has the task among its arguments.
    /// </summary>
    private bool PromptGoesToInput(List<string> argTemplate) =>
        (windows ?? OperatingSystem.IsWindows())
        && argTemplate.Contains(PromptPlace)
        && ReadsTaskFromInput.Contains(App, StringComparer.OrdinalIgnoreCase)
        && SafeStart.IsBatchFile(CommandResolver.Resolve(template.Command));

    /// <summary>CB-2351: Claude Code takes streamed input only in print mode with streamed output; a command line with its own input format is left alone.</summary>
    private static bool CanStreamInput(List<string> args)
    {
        var output = args.IndexOf("--output-format");
        return (args.Contains("-p") || args.Contains("--print"))
            && ((output >= 0 && output + 1 < args.Count && args[output + 1] == "stream-json") || args.Contains("--output-format=stream-json"))
            && !args.Exists(a => a.StartsWith("--input-format", StringComparison.Ordinal));
    }

    /// <summary>CB-2351: one user message as Claude Code's streamed input takes it (one JSON line).</summary>
    public static string ClaudeMessage(string text) =>
        JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = new[] { new { type = "text", text } } } }) + "\n";

    public bool CountsToolCalls => _parser.CountsToolCalls;

    public void ParseLine(string line, RunUsage usage, DateTimeOffset now)
    {
        // An ACP turn's neutral lines ({"acp":{...}}) fill RunUsage directly; the app parser does not see them.
        var acp = OutputParsers.TryParseAcpLine(line, usage, out var acpAgentError);
        if (!acp)
        {
            _parser.ParseLine(line, usage);
        }

        // CB-2483: whatever the limit settings say.
        if (acp ? acpAgentError && SignInFailure.Is(usage.LastErrorMessage) : OutputParsers.SaysSignedOut(line, usage))
        {
            usage.SignedOut = true;
        }

        // JSON-speaking apps: only their error lines (and non-JSON stderr) can announce a usage limit,
        // so an agent writing about "limits" in its own text is never mistaken for one.
        if (string.Equals(template.LimitDetection, "off", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (acp)
        {
            // An ACP error line is checked like a headless error line (the app's own patterns, else the shared phrases).
            // A failed tool's output is the tool's text (a grep hit for "usage limit"), never a limit announcement.
            if (acpAgentError && usage.LastErrorMessage is { Length: > 0 } acpError)
            {
                if (_limitPatterns.Length > 0)
                {
                    if (_limitPatterns.Any(r => OutputParsers.SafeIsMatch(r, "Error: " + acpError)))
                    {
                        OutputParsers.DetectLimit(acpError, usage, now, anyPhrase: true);
                    }
                }
                else
                {
                    OutputParsers.DetectLimit(acpError, usage, now);
                }
            }

            return;
        }

        if (_limitPatterns.Length > 0)
        {
            var errText = usage.LastErrorMessage;
            if (_limitPatterns.Any(r => OutputParsers.SafeIsMatch(r, line)
                || (errText is { Length: > 0 } && OutputParsers.SafeIsMatch(r, "Error: " + errText))))
            {
                OutputParsers.DetectLimit(errText ?? line, usage, now, anyPhrase: true);
            }
        }
        else if (template.Parser is "text" || OutputParsers.IsErrorOrPlainLine(line))
        {
            OutputParsers.DetectLimit(line, usage, now);
        }
    }

    private static string Fill(string template, Dictionary<string, string> values)
    {
        var s = template;
        foreach (var (k, v) in values)
        {
            s = s.Replace(k, v, StringComparison.Ordinal);
        }

        return s;
    }

    /// <summary>CB-588: the Claude Code allow rule for every tool of the board MCP server.</summary>
    public const string BoardToolsAllow = "mcp__coordboard";

    /// <summary>CB-588: true when the Claude Code arguments already allow the board MCP server's tools.</summary>
    public static bool AllowsBoardTools(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (args[i] is "--allowedTools" or "--allowed-tools"
                && args[i + 1].Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).Contains(BoardToolsAllow, StringComparer.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>CB-499: inline --mcp-config pointing directly at the board MCP endpoint; token travels via env.</summary>
    public static string BuildMcpConfigJson(string mcpUrl) =>
        JsonSerializer.Serialize(new
        {
            mcpServers = new
            {
                coordboard = new
                {
                    type = "http",
                    url = mcpUrl,
                    headers = new Dictionary<string, string>
                    {
                        ["Authorization"] = "Bearer ${COORDBOARD_AGENT_TOKEN}",
                    },
                },
            },
        });
}

public static partial class OutputParsers
{
    /// <summary>
    /// CB-1298: the parsers whose app output shows every tool call (each sets <see cref="RunUsage.ToolCalls"/> on its
    /// first line and counts each call). Codex and plain text don't, so their count stays unknown (null).
    /// </summary>
    public static bool CountsToolCalls(string? parser) =>
        (parser ?? "").ToLowerInvariant() is "claude-stream-json" or "kilo-json" or "opencode-json" or "codex-json" or "antigravity-stream-json" or "goose-stream-json";

    /// <summary>
    /// Claude Code <c>--output-format stream-json</c>: <c>assistant</c> lines carry per-turn usage (the
    /// context size = input + cache read + cache creation); the final <c>result</c> line carries totals.
    /// </summary>
    public static void ParseClaudeStreamJson(string line, RunUsage usage)
    {
        if (!TryParse(line, out var root))
        {
            usage.BoardToolsMissing ??= ClaudePromptToolMissing(line);
            if (SaysNoConversation(line)) usage.ConversationMissing = true;
            return;
        }

        var type = Str(root, "type");
        usage.ToolCalls ??= 0; // CB-496: Claude Code's stream shows every tool call
        if (type == "system" && Str(root, "subtype") == "init")
        {
            usage.ClaudeConversation = Str(root, "session_id") ?? usage.ClaudeConversation;
            usage.BoardToolsMissing = ClaudeBoardToolsMissing(root);
            usage.AppSaysPaidByUse = RunPayer.OfClaudeStart(root); // CB-3760
            usage.Activity = usage.Activity with { TurnEnded = false };
        }
        else if (type == "rate_limit_event")
        {
            if (RunPayer.ClaudeBeyondPlan(root)) usage.PlanExceeded = true; // CB-3760
            if (root.TryGetProperty("rate_limit_info", out var info) && info.ValueKind == JsonValueKind.Object)
            {
                if (ProviderLimits.IsRejected(info)) usage.RefusedWindow = info;
                else if (usage.RefusedWindow is { } before && Str(before, "rateLimitType") == Str(info, "rateLimitType")) usage.RefusedWindow = null;
            }
        }
        else if (type == "system" && Str(root, "subtype") == "background_tasks_changed"
                 && root.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array)
        {
            usage.Activity = usage.Activity with { Background = [.. tasks.EnumerateArray().Select(t => BackgroundWork.Name(t.ValueKind == JsonValueKind.Object ? Str(t, "description") : null))] };
        }
        else if (type == "system" && Str(root, "subtype") == "permission_denied")
        {
            ClaudeOutcome(usage, Str(root, "tool_use_id"), Str(root, "tool_name"), Str(root, "message"), error: true);
        }
        else if (type == "assistant" && root.TryGetProperty("message", out var msg))
        {
            usage.Activity = usage.Activity with { TurnEnded = false };
            if (msg.TryGetProperty("usage", out var u))
            {
                usage.ContextTokens = Num(u, "input_tokens") + Num(u, "cache_read_input_tokens") + Num(u, "cache_creation_input_tokens") + Num(u, "output_tokens");
            }
            if (msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in content.EnumerateArray())
                {
                    var blockType = Str(c, "type");
                    if (blockType == "text" && Str(c, "text") is { Length: > 0 } text)
                    {
                        usage.LastText = text;
                    }
                    else if (blockType == "tool_use" && Str(c, "name") is { Length: > 0 } toolName)
                    {
                        usage.ToolsUsed.Add(toolName);
                        usage.ToolCalls = (usage.ToolCalls ?? 0) + 1;
                        if (c.TryGetProperty("input", out var inp) && inp.ValueKind == JsonValueKind.Object)
                        {
                            if (Str(c, "id") is { Length: > 0 } callId)
                            {
                                if (usage.OpenToolCalls.Count >= 64) usage.OpenToolCalls.Clear(); // calls whose result never came
                                usage.OpenToolCalls[callId] = (toolName, Str(inp, "file_path") ?? Str(inp, "notebook_path") ?? Str(inp, "path") ?? Str(inp, "command"));
                            }
                            if (toolName is "Write" or "Edit" or "MultiEdit" or "NotebookEdit"
                                && (Str(inp, "file_path") ?? Str(inp, "path")) is { Length: > 0 } filePath)
                            {
                                usage.FilesWritten.Add(Doctor.PortablePath.FileName(filePath)); // CB-1624: a Windows path in the transcript on any OS
                            }
                            else if (toolName == "Bash" && Str(inp, "command") is { Length: > 0 } cmd)
                            {
                                var sanitized = RunSummaryBuilder.SanitizeCommand(cmd);
                                if (sanitized.Length > 0 && usage.CommandsRun.Count < 16)
                                    usage.CommandsRun.Add(sanitized);
                                if (Str(c, "id") is { Length: > 0 } toolId)
                                    usage.PendingBashToolIds.Add(toolId);
                            }
                        }
                    }
                }
            }
        }
        else if (type == "user" && root.TryGetProperty("message", out var userMsg)
                 && userMsg.TryGetProperty("content", out var userContent) && userContent.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in userContent.EnumerateArray())
            {
                if (Str(c, "type") != "tool_result") continue;
                var toolUseId = Str(c, "tool_use_id");
                ClaudeOutcome(usage, toolUseId, null, c.TryGetProperty("content", out var said) ? ResultText(said) : null,
                    c.TryGetProperty("is_error", out var bad) && bad.ValueKind == JsonValueKind.True);
                if (toolUseId is not null && !usage.PendingBashToolIds.Remove(toolUseId)) continue;
                if (c.TryGetProperty("content", out var rc))
                {
                    if (rc.ValueKind == JsonValueKind.String && rc.GetString() is { Length: > 0 } s)
                        RunSummaryBuilder.ExtractBashSignals(s, usage);
                    else if (rc.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in rc.EnumerateArray())
                        {
                            if (Str(item, "text") is { Length: > 0 } ts)
                                RunSummaryBuilder.ExtractBashSignals(ts, usage);
                        }
                    }
                }
            }
        }
        else if (type == "result")
        {
            // CB-3497: Claude Code 2.1.358 names the reason; an older one only has the text.
            if (Str(root, "startup_failure_reason") == "resume_target_not_found"
                || (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array
                    && errors.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.String && SaysNoConversation(e.GetString()!))))
            {
                usage.ConversationMissing = true;
            }

            // CB-2351: a resumed conversation that lost a background command first reports that, with an empty result line of
            // its own (no turns), and only then takes the prompt. The run has not even begun, so its turn has not ended.
            var promptStillWaits = !usage.PromptAnswered
                && root.TryGetProperty("origin", out var origin) && Str(origin, "kind") == "task-notification"
                && root.TryGetProperty("num_turns", out var turns) && turns.ValueKind == JsonValueKind.Number && turns.TryGetInt32(out var count) && count == 0;
            if (!promptStillWaits)
            {
                usage.PromptAnswered = true;
                usage.Activity = usage.Activity with { TurnEnded = true };
            }

            if (root.TryGetProperty("usage", out var total))
            {
                usage.TokensIn = Num(total, "input_tokens") + Num(total, "cache_read_input_tokens") + Num(total, "cache_creation_input_tokens");
                usage.TokensOut = Num(total, "output_tokens");
            }

            if (root.TryGetProperty("total_cost_usd", out var cost) && cost.ValueKind == JsonValueKind.Number && cost.TryGetDecimal(out var d))
            {
                usage.CostUsd = d;
                usage.CostIsSessionTotal = true; // CB-2624
            }

            if (Str(root, "transcript_path") is { Length: > 0 } tp)
            {
                usage.TranscriptPath = tp;
            }

            if (Str(root, "result") is { Length: > 0 } text)
            {
                usage.LastText = text;
            }

            // CB-2304 part 5: what the run was refused (names and first words only; see PermissionDenialReport).
            // A run can have several result lines (CB-2351): the refusals of each are added, none replaces another.
            usage.RefusedCommands = [.. usage.RefusedCommands, .. PermissionDenialReport.FromResultLine(line)];
        }
    }

    private static bool SaysNoConversation(string text) =>
        text.TrimStart().StartsWith("No conversation found with session ID", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// CB-2497: a call's outcome. Claude Code names a refusal twice (its own event at once, then the call's result): the
    /// first one takes the call off the open list, so it counts once.
    /// </summary>
    private static void ClaudeOutcome(RunUsage usage, string? id, string? tool, string? message, bool error)
    {
        var refused = error && ClaudeWorkCheck.IsMissingRule(message);
        if (id is null || !usage.OpenToolCalls.TryGetValue(id, out var call))
        {
            if (!refused || tool is null) return; // its result after the event, or a call never seen
            call = (tool, null);
        }
        else
        {
            usage.OpenToolCalls.Remove(id);
        }

        // CB-2685: a refusal that names its parts is judged by those parts only: "git commit; gh pr list" with only gh refused is not git's.
        var kind = refused ? ClaudeWorkCheck.KindOfRefusal(call.Tool, call.Target, message) : ClaudeWorkCheck.KindOf(call.Tool, call.Target);
        if (kind != WorkToolKind.Other && (refused || !error)) usage.WorkOutcomes.Enqueue(new WorkToolOutcome(kind, call.Tool, call.Target, refused));
    }

    private static string? ResultText(JsonElement content) => content.ValueKind switch
    {
        JsonValueKind.String => content.GetString(),
        JsonValueKind.Array => content.EnumerateArray().Select(i => Str(i, "text")).FirstOrDefault(t => t is not null),
        _ => null,
    };

    /// <summary>
    /// CB-1259: why a run ended at its start because Claude Code did not find the tool it asks for permissions with, or null.
    /// It says so in plain text: "MCP tool mcp__coordboard__approval_request (passed via --permission-prompt-tool) not found.
    /// Available MCP tools: ...". The start line can't tell: a server that is still starting is fine there. When other board
    /// tools are named, the connection is there and only this tool is missing.
    /// </summary>
    public static string? ClaudePromptToolMissing(string line)
    {
        var board = $"mcp__{Setup.McpConfigWriter.ServerName}__";
        const string Said = "(passed via --permission-prompt-tool) not found";
        var at = line.IndexOf(Said, StringComparison.Ordinal);
        if (at < 0 || !line[..at].Contains(board, StringComparison.Ordinal))
        {
            return null;
        }

        return line[(at + Said.Length)..].Contains(board, StringComparison.Ordinal)
            ? "the board's tool list has no approval_request, the tool Claude Code asks for permissions with (check the agent's roles and access rules on the board)"
            : "the board's tools did not come in the time Claude Code waits for them at the start";
    }

    /// <summary>
    /// CB-1261: why Claude Code's <c>system/init</c> line shows the run without the board's tools, or null. The line lists
    /// <c>mcp_servers</c> (name and status) and <c>tools</c>. The board server counts as missing when it failed, needs
    /// sign-in or is turned off, or when it is not listed and no <c>mcp__coordboard__</c> tool is there. Pending (still
    /// starting) and connected are fine; a line without <c>mcp_servers</c> says nothing.
    /// </summary>
    public static string? ClaudeBoardToolsMissing(JsonElement init)
    {
        if (!init.TryGetProperty("mcp_servers", out var servers) || servers.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var server in servers.EnumerateArray())
        {
            if (!string.Equals(Str(server, "name"), Setup.McpConfigWriter.ServerName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var status = (Str(server, "status") ?? "").ToLowerInvariant();
            return status is "failed" or "needs-auth" or "disabled"
                ? $"the {Setup.McpConfigWriter.ServerName} MCP server {(status == "needs-auth" ? "needs sign-in" : status)}"
                : null;
        }

        var boardTool = $"mcp__{Setup.McpConfigWriter.ServerName}__";
        if (init.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array
            && tools.EnumerateArray().Any(t => t.ValueKind == JsonValueKind.String && (t.GetString() ?? "").StartsWith(boardTool, StringComparison.Ordinal)))
        {
            return null;
        }

        return $"the {Setup.McpConfigWriter.ServerName} MCP server is not in the run's MCP config";
    }

    /// <summary>Codex <c>exec --json</c>: <c>turn.completed</c> carries usage; <c>agent_message</c> items carry text.</summary>
    public static void ParseCodexJson(string line, RunUsage usage)
    {
        usage.LastErrorMessage = null;
        if (!TryParse(line, out var root))
        {
            return;
        }

        var type = Str(root, "type");
        if (type == "thread.started")
        {
            if (Str(root, "thread_id") is { Length: > 0 } thread)
            {
                usage.ExternalSessionId = thread;
            }

            usage.ToolCalls ??= 0;
        }
        else if (type == "turn.completed")
        {
            usage.ToolCalls ??= 0;
            if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
            {
                // OpenAI's input_tokens already include cached_input_tokens (a detail, not an addition).
                var input = Num(u, "input_tokens");
                var output = Num(u, "output_tokens");
                usage.TokensIn = (usage.TokensIn ?? 0) + input;
                usage.TokensOut = (usage.TokensOut ?? 0) + output;
                usage.ContextTokens = input + output;
            }
        }
        else if (type == "item.completed" && root.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object)
        {
            ParseCodexItem(item, usage);
        }
        else if (type is "turn.failed" or "error")
        {
            string? msg = null;
            if (root.TryGetProperty("error", out var err))
            {
                msg = err.ValueKind == JsonValueKind.String ? err.GetString() : Str(err, "message") ?? Str(err, "type");
            }

            msg ??= Str(root, "message");
            if (!string.IsNullOrWhiteSpace(msg))
            {
                usage.LastText = msg;
                usage.LastErrorMessage = msg;
            }
        }
    }

    private static void ParseCodexItem(JsonElement item, RunUsage usage)
    {
        usage.ToolCalls ??= 0;
        var kind = Str(item, "type");
        if (kind is "agent_message" or "assistant_message")
        {
            if (Str(item, "text") is { Length: > 0 } text)
            {
                usage.LastText = text;
            }

            return;
        }

        if (kind == "error")
        {
            if ((Str(item, "message") ?? Str(item, "text")) is { Length: > 0 } error)
            {
                usage.LastText = error;
                usage.LastErrorMessage = error;
            }

            return;
        }

        if (kind is not ("command_execution" or "file_change" or "mcp_tool_call"))
        {
            return;
        }

        usage.ToolsUsed.Add(kind);
        usage.ToolCalls = (usage.ToolCalls ?? 0) + 1;
        if (kind == "command_execution")
        {
            if (Str(item, "command") is { Length: > 0 } command)
            {
                var sanitized = RunSummaryBuilder.SanitizeCommand(command);
                if (sanitized.Length > 0 && usage.CommandsRun.Count < 16)
                {
                    usage.CommandsRun.Add(sanitized);
                }
            }

            if (Str(item, "aggregated_output") is { Length: > 0 } output)
            {
                RunSummaryBuilder.ExtractBashSignals(output, usage);
            }

            if (Str(item, "status") is "failed" or "error")
            {
                if (Str(item, "aggregated_output") is { Length: > 0 } failure)
                {
                    usage.LastErrorMessage = failure;
                }
            }
        }
        else if (kind == "file_change" && item.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array)
        {
            foreach (var change in changes.EnumerateArray())
            {
                if (Str(change, "path") is { Length: > 0 } path)
                {
                    usage.FilesWritten.Add(Doctor.PortablePath.FileName(path));
                }
            }
        }
        else if (kind == "mcp_tool_call")
        {
            if (item.TryGetProperty("error", out var err) && err.ValueKind != JsonValueKind.Null)
            {
                var msg = err.ValueKind == JsonValueKind.String ? err.GetString() : Str(err, "message");
                if (!string.IsNullOrWhiteSpace(msg))
                {
                    usage.LastErrorMessage = msg;
                }
            }
        }
    }

    /// <summary>CB-503: Kilo <c>run --format json</c>: <c>text</c>, <c>tool_use</c>, <c>step_finish</c>, and <c>error</c> events.</summary>
    public static void ParseKiloJson(string line, RunUsage usage)
    {
        usage.LastErrorMessage = null;
        if (!TryParse(line, out var root))
        {
            return;
        }

        if (Str(root, "sessionID") is { Length: > 0 } sid)
        {
            usage.ExternalSessionId = sid;
        }

        var type = Str(root, "type");
        usage.ToolCalls ??= 0;
        if (type == "text" && root.TryGetProperty("part", out var textPart) && Str(textPart, "text") is { Length: > 0 } text)
        {
            usage.LastText = text;
            // CB-670: 7.8.40 removes a denied tool, so there is no tool_use to flag; a "no such tool" answer the run's
            // config denied is a permission denial.
            // The flag follows the latest text (a later "done" clears it) and a tool call clears it too (below).
            usage.PermissionDenied = KiloCli.ExplainsMissingTool(text, usage.DeniedTools);
            usage.DeniedTool = usage.PermissionDenied
                ? usage.DeniedTools?.FirstOrDefault(d => text.Contains(d, StringComparison.OrdinalIgnoreCase))
                : null;
            if (usage.PermissionDenied) usage.LastErrorMessage = text;
        }
        else if (type == "tool_use" && root.TryGetProperty("part", out var part))
        {
            if (Str(part, "tool") is { Length: > 0 } toolName)
            {
                // CB-670 review: a tool call after the "no such tool" answer means the run carried on, not a denial.
                usage.PermissionDenied = false;
                usage.DeniedTool = null;
                usage.ToolsUsed.Add(toolName);
                usage.ToolCalls = (usage.ToolCalls ?? 0) + 1;
                if (part.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.Object)
                {
                    if (state.TryGetProperty("input", out var inp) && inp.ValueKind == JsonValueKind.Object)
                    {
                        if ((Str(inp, "filePath") ?? Str(inp, "file_path") ?? Str(inp, "path")) is { Length: > 0 } filePath
                            && toolName is "write" or "edit" or "apply_patch")
                        {
                            usage.FilesWritten.Add(Doctor.PortablePath.FileName(filePath)); // CB-1624: a Windows path in the transcript on any OS
                        }
                        if (Str(inp, "command") is { Length: > 0 } cmd && toolName is "bash" or "background_process")
                        {
                            var sanitized = RunSummaryBuilder.SanitizeCommand(cmd);
                            if (sanitized.Length > 0 && usage.CommandsRun.Count < 16)
                                usage.CommandsRun.Add(sanitized);
                        }
                    }

                    if (Str(state, "output") is { Length: > 0 } output && toolName is "bash" or "background_process")
                    {
                        RunSummaryBuilder.ExtractBashSignals(output, usage);
                    }
                }
            }
        }
        else if (type == "step_finish" && root.TryGetProperty("part", out var sf))
        {
            if (sf.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Number && cost.TryGetDecimal(out var d))
            {
                usage.CostUsd = (usage.CostUsd ?? 0m) + d;
            }
            if (sf.TryGetProperty("tokens", out var t) && t.ValueKind == JsonValueKind.Object)
            {
                var input = Num(t, "input");
                var output = Num(t, "output");
                var cacheRead = t.TryGetProperty("cache", out var c) && c.ValueKind == JsonValueKind.Object ? Num(c, "read") : 0;
                usage.TokensIn = (usage.TokensIn ?? 0) + input + cacheRead;
                usage.TokensOut = (usage.TokensOut ?? 0) + output;
                usage.ContextTokens = input + cacheRead + output;
            }
        }
        else if (type == "error" && root.TryGetProperty("error", out var err))
        {
            var msg = err.TryGetProperty("data", out var data) ? Str(data, "message") : null;
            msg ??= Str(err, "name");
            if (!string.IsNullOrWhiteSpace(msg))
            {
                usage.LastText = msg;
                usage.LastErrorMessage = msg;
            }
        }
    }

    /// <summary>
    /// Reads one neutral ACP turn line written by <c>AcpTurnProcess</c>: <c>{"acp":{"text|usage|tool|error":...}}</c>.
    /// Returns true when the line was one (so the app's own parser must not see it). Text chunks are joined; usage fills
    /// context/in/out/cost; tool calls count once per id (commands, files written and bash signals as in headless output);
    /// an error sets <see cref="RunUsage.LastErrorMessage"/> for limit detection.
    /// </summary>
    public static bool TryParseAcpLine(string line, RunUsage usage) => TryParseAcpLine(line, usage, out _);

    /// <param name="line">One output line of the run.</param>
    /// <param name="usage">The run's usage, filled from the line.</param>
    /// <param name="agentError">
    /// True only for an <c>{"acp":{"error":...}}</c> line (the agent or the client failed the turn). A failed tool call's
    /// output also sets <see cref="RunUsage.LastErrorMessage"/>, but it is the tool's own text, so it never counts here.
    /// </param>
    public static bool TryParseAcpLine(string line, RunUsage usage, out bool agentError)
    {
        agentError = false;
        if (!line.StartsWith("{\"acp\":", StringComparison.Ordinal))
        {
            return false;
        }

        if (!TryParse(line, out var root) || !root.TryGetProperty("acp", out var acp) || acp.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        usage.LastErrorMessage = null;
        usage.ToolCalls ??= 0;
        if (Str(acp, "session") is { Length: > 0 } sessionId)
        {
            usage.ExternalSessionId = sessionId;
        }

        if (Str(acp, "text") is { Length: > 0 } text)
        {
            usage.AcpText ??= new System.Text.StringBuilder();
            usage.AcpText.Append(text);
            usage.LastText = usage.AcpText.ToString();
        }

        if (acp.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
        {
            var context = LongOrNull(u, "contextTokens");
            if (context is { } size)
            {
                usage.ContextTokens = size > 0 ? size : null;
                usage.ContextCompacted = size == 0;
            }

            var input = LongOrNull(u, "inputTokens");
            if (input is not null) usage.TokensIn = input;
            var output = LongOrNull(u, "outputTokens");
            if (output is not null) usage.TokensOut = output;
            if (u.TryGetProperty("costUsd", out var cost) && cost.ValueKind == JsonValueKind.Number && cost.TryGetDecimal(out var d))
            {
                usage.CostUsd = d;
                usage.CostIsSessionTotal = true; // CB-2624
            }
        }

        if (acp.TryGetProperty("tool", out var tool) && tool.ValueKind == JsonValueKind.Object)
        {
            var id = Str(tool, "id");
            usage.AcpToolIds ??= new HashSet<string>(StringComparer.Ordinal);
            var first = id is not { Length: > 0 } || usage.AcpToolIds.Add(id);
            var name = Str(tool, "name") ?? Str(tool, "kind") ?? "tool";
            var kind = Str(tool, "kind") ?? "";
            if (first)
            {
                usage.ToolCalls = (usage.ToolCalls ?? 0) + 1;
            }

            usage.ToolsUsed.Add(name);
            if (Str(tool, "command") is { Length: > 0 } command)
            {
                var sanitized = RunSummaryBuilder.SanitizeCommand(command);
                if (sanitized.Length > 0 && usage.CommandsRun.Count < 16 && !usage.CommandsRun.Contains(sanitized))
                {
                    usage.CommandsRun.Add(sanitized);
                }
            }

            if (IsWriteTool(name, kind) && tool.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in files.EnumerateArray())
                {
                    if (f.ValueKind == JsonValueKind.String && f.GetString() is { Length: > 0 } path)
                    {
                        usage.FilesWritten.Add(Doctor.PortablePath.FileName(path));
                    }
                }
            }

            if (Str(tool, "output") is { Length: > 0 } bashOutput && IsShellTool(name, kind))
            {
                RunSummaryBuilder.ExtractBashSignals(bashOutput, usage);
            }

            if (tool.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True)
            {
                usage.LastErrorMessage = Str(tool, "error") ?? Str(tool, "output") ?? "a tool call failed";
            }
        }

        if (Str(acp, "error") is { Length: > 0 } error)
        {
            usage.LastText = error;
            usage.LastErrorMessage = error;
            agentError = true;
        }

        return true;
    }

    private static bool IsWriteTool(string name, string kind) =>
        kind.Contains("edit", StringComparison.OrdinalIgnoreCase) || kind.Contains("write", StringComparison.OrdinalIgnoreCase)
        || name.Contains("write", StringComparison.OrdinalIgnoreCase) || name.Contains("edit", StringComparison.OrdinalIgnoreCase)
        || name.Contains("patch", StringComparison.OrdinalIgnoreCase) || name.Contains("create", StringComparison.OrdinalIgnoreCase);

    private static bool IsShellTool(string name, string kind) =>
        kind.Contains("execute", StringComparison.OrdinalIgnoreCase)
        || name.Contains("shell", StringComparison.OrdinalIgnoreCase) || name.Contains("bash", StringComparison.OrdinalIgnoreCase)
        || name.Contains("terminal", StringComparison.OrdinalIgnoreCase) || name.Contains("command", StringComparison.OrdinalIgnoreCase);

    private static long? LongOrNull(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    /// <summary>
    /// OpenCode 2.6 (<c>opencode run --format json --auto &lt;message&gt;</c>): the same JSONL event shape as Kilo (both are
    /// sst/opencode): <c>text</c>, <c>tool_use</c> and <c>step_finish</c> events, every line carrying <c>sessionID</c> (the
    /// <c>--session</c> resume id). OpenCode 2 names the shell tool <c>shell</c>, writes files with <c>path</c>, reports
    /// reasoning tokens beside output, and puts a failed model's message at <c>error.message</c> (<c>error.type</c> as the
    /// code). V1-shaped <c>data.message</c> and <c>name</c> errors are read as well.
    /// </summary>
    public static void ParseOpenCodeJson(string line, RunUsage usage)
    {
        usage.LastErrorMessage = null;
        if (!TryParse(line, out var root))
        {
            return;
        }

        if (Str(root, "sessionID") is { Length: > 0 } sid)
        {
            usage.ExternalSessionId = sid;
        }

        var type = Str(root, "type");
        usage.ToolCalls ??= 0;
        if (type == "text" && root.TryGetProperty("part", out var textPart) && Str(textPart, "text") is { Length: > 0 } text)
        {
            usage.LastText = text;
            // Same CB-670 rule as Kilo: a tool removed by the run's opencode.json deny makes the model answer "I don't
            // have a `shell` tool"; when the config denied it, that answer is a permission denial.
            usage.PermissionDenied = KiloCli.ExplainsMissingTool(text, usage.DeniedTools);
            usage.DeniedTool = usage.PermissionDenied
                ? usage.DeniedTools?.FirstOrDefault(d => text.Contains(d, StringComparison.OrdinalIgnoreCase))
                : null;
            if (usage.PermissionDenied) usage.LastErrorMessage = text;
        }
        else if (type == "tool_use" && root.TryGetProperty("part", out var part))
        {
            if (Str(part, "tool") is { Length: > 0 } toolName)
            {
                usage.PermissionDenied = false;
                usage.DeniedTool = null;
                usage.ToolsUsed.Add(toolName);
                usage.ToolCalls = (usage.ToolCalls ?? 0) + 1;
                if (part.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.Object)
                {
                    if (state.TryGetProperty("input", out var inp) && inp.ValueKind == JsonValueKind.Object)
                    {
                        if ((Str(inp, "path") ?? Str(inp, "filePath") ?? Str(inp, "file_path")) is { Length: > 0 } filePath
                            && toolName is "write" or "edit" or "apply_patch")
                        {
                            usage.FilesWritten.Add(Doctor.PortablePath.FileName(filePath));
                        }

                        if (Str(inp, "command") is { Length: > 0 } cmd && toolName is "shell" or "bash" or "background_process")
                        {
                            var sanitized = RunSummaryBuilder.SanitizeCommand(cmd);
                            if (sanitized.Length > 0 && usage.CommandsRun.Count < 16)
                                usage.CommandsRun.Add(sanitized);
                        }
                    }

                    if (toolName is "shell" or "bash" or "background_process"
                        && (Str(state, "output") ?? Str(state, "error")) is { Length: > 0 } output)
                    {
                        RunSummaryBuilder.ExtractBashSignals(output, usage);
                    }
                }
            }
        }
        else if (type == "step_finish" && root.TryGetProperty("part", out var sf))
        {
            if (sf.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Number && cost.TryGetDecimal(out var d))
            {
                usage.CostUsd = (usage.CostUsd ?? 0m) + d;
            }

            if (sf.TryGetProperty("tokens", out var t) && t.ValueKind == JsonValueKind.Object)
            {
                var input = Num(t, "input");
                var output = Num(t, "output");
                var reasoning = Num(t, "reasoning");
                var cacheRead = t.TryGetProperty("cache", out var c) && c.ValueKind == JsonValueKind.Object ? Num(c, "read") : 0;
                usage.TokensIn = (usage.TokensIn ?? 0) + input + cacheRead;
                usage.TokensOut = (usage.TokensOut ?? 0) + output + reasoning;
                usage.ContextTokens = input + cacheRead + output + reasoning;
            }
        }
        else if (type == "error")
        {
            string? msg = null;
            if (root.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.String)
                {
                    msg = err.GetString();
                }
                else if (err.ValueKind == JsonValueKind.Object)
                {
                    msg = err.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object ? Str(data, "message") : null;
                    msg ??= Str(err, "message") ?? Str(err, "name");
                }
            }

            msg ??= Str(root, "message");
            if (!string.IsNullOrWhiteSpace(msg))
            {
                usage.LastText = msg;
                usage.LastErrorMessage = msg;
            }
        }
    }

    /// <summary>
    /// CB-504: Antigravity <c>agy -p … --output-format stream-json</c> (1.5.22): <c>init</c> and every event carry
    /// <c>conversation_id</c> (the resume id); a tool call is a <c>step_update</c> with <c>step_type:"tool"</c> (ACTIVE,
    /// then DONE with <c>tool_info.output</c> or ERROR with <c>tool_info.error</c>); text arrives as <c>text_delta</c>;
    /// the run ends with <c>result</c> (<c>status</c>, <c>response</c>, <c>error</c>, <c>usage</c>,
    /// <c>denied_actions[]</c>). A soft deny (status SUCCESS, exit 0, <c>denied_actions</c> not empty) and the stderr
    /// "auto-denied" diagnosis mark the run <see cref="RunUsage.DenialReported"/>.
    /// </summary>
    public static void ParseAntigravityStreamJson(string line, RunUsage usage)
    {
        usage.LastErrorMessage = null;
        if (!TryParse(line, out var root))
        {
            // stdout and stderr arrive together: agy's soft-deny diagnosis is a plain stderr line.
            if (AntigravityCli.DeniedTool(line) is { } stderrTool)
            {
                MarkDenied(usage, stderrTool == "a tool" ? usage.DeniedTool : stderrTool, line.Trim());
            }

            return;
        }

        usage.ToolCalls ??= 0; // CB-496: agy's stream shows every tool step
        if (Str(root, "conversation_id") is { Length: > 0 } sid)
        {
            usage.ExternalSessionId = sid;
        }

        var ev = Str(root, "event");
        if (ev == "step_update" && root.TryGetProperty("step_update", out var step) && step.ValueKind == JsonValueKind.Object)
        {
            var state = Str(step, "state");
            var stepType = Str(step, "step_type");
            if (stepType == "tool" && Str(step, "tool_name") is { Length: > 0 } tool)
            {
                var info = step.TryGetProperty("tool_info", out var ti) && ti.ValueKind == JsonValueKind.Object ? ti : default;
                if (state == "ACTIVE")
                {
                    usage.ToolsUsed.Add(tool);
                    usage.ToolCalls = (usage.ToolCalls ?? 0) + 1;
                    var target = AntigravityCli.Target(info);
                    // 1.5.22 advertises write_to_file/replace_file_content but reports the step as write_file (cli-versions.md).
                    if (target is { Length: > 0 } && tool is "write_file" or "write_to_file" or "replace_file_content" or "multi_replace_file_content" or "edit_file")
                    {
                        usage.FilesWritten.Add(Doctor.PortablePath.FileName(target));
                    }
                    else if (target is { Length: > 0 } && tool is "run_command" or "run_terminal_command")
                    {
                        var sanitized = RunSummaryBuilder.SanitizeCommand(target);
                        if (sanitized.Length > 0 && usage.CommandsRun.Count < 16)
                            usage.CommandsRun.Add(sanitized);
                    }
                }
                else if (state == "DONE" && tool is "run_command" or "run_terminal_command" && Str(info, "output") is { Length: > 0 } output)
                {
                    RunSummaryBuilder.ExtractBashSignals(output, usage);
                }
            }
            else if (stepType == "agent_response" && state == "DONE"
                     && step.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
            {
                usage.ContextTokens = Num(u, "input_tokens") + Num(u, "cache_read_tokens") + Num(u, "output_tokens");
            }
        }
        else if (ev == "result" && root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object)
        {
            if (Str(result, "conversation_id") is { Length: > 0 } rid)
            {
                usage.ExternalSessionId = rid;
            }

            var (tokIn, tokOut) = AntigravityCli.Tokens(result);
            if (tokIn is not null)
            {
                usage.TokensIn = tokIn;
                usage.TokensOut = tokOut;
            }

            if (Str(result, "response") is { Length: > 0 } text)
            {
                usage.LastText = text;
            }

            if (Str(result, "status") != "SUCCESS" && Str(result, "error") is { Length: > 0 } error)
            {
                usage.LastText = error;
                usage.LastErrorMessage = error;
            }

            if (AntigravityCli.DeniedActions(result) is { Count: > 0 } denied)
            {
                MarkDenied(usage, denied[0], $"permission denied: {string.Join(", ", denied)}");
            }
        }
    }

    /// <summary>
    /// Goose <c>run --output-format stream-json</c> (the headless fallback when ACP cannot open): one JSON object per
    /// message or event. Handles both the envelope (<c>{"type":"message","message":{...}}</c>) and a bare message
    /// (<c>{"role":"assistant","content":[...]}</c>), camelCase and snake_case usage fields, and Goose's content blocks
    /// (<c>text</c>, <c>toolRequest</c>, <c>toolResponse</c>, <c>thinking</c>). ACP is the primary path for Goose; this
    /// parser keeps the MCP fallback at parity (session id, context tokens, tool calls, files, commands, cost).
    /// </summary>
    public static void ParseGooseStreamJson(string line, RunUsage usage)
    {
        usage.LastErrorMessage = null;
        if (!TryParse(line, out var root))
        {
            // The banner (non-quiet runs) carries the session id on a non-JSON line:
            // "   \____)    20261219_2 · /path" — the id --resume --session-id takes.
            if (GooseBannerSession().Match(line) is { Success: true } banner)
            {
                usage.ExternalSessionId = banner.Groups["id"].Value;
            }

            return;
        }

        usage.ToolCalls ??= 0;
        if ((Str(root, "session_id") ?? Str(root, "sessionId")) is { Length: > 0 } sid)
        {
            usage.ExternalSessionId = sid;
        }

        var type = Str(root, "type");
        var hasError = root.TryGetProperty("error", out var err) && err.ValueKind != JsonValueKind.Null;
        if (type is "error" or "failed" || hasError)
        {
            var msg = err.ValueKind == JsonValueKind.String ? err.GetString()
                : err.ValueKind == JsonValueKind.Object ? Str(err, "message") ?? Str(err, "error") : Str(root, "message");
            msg ??= Str(root, "message");
            if (!string.IsNullOrWhiteSpace(msg))
            {
                usage.LastText = msg;
                usage.LastErrorMessage = msg;
            }

            usage.LastStreamMessageId = null;
            return;
        }

        if (root.TryGetProperty("message", out var envelope) && envelope.ValueKind == JsonValueKind.Object)
        {
            ParseGooseMessage(envelope, usage);
            return;
        }

        if (root.TryGetProperty("role", out _) || root.TryGetProperty("content", out _))
        {
            ParseGooseMessage(root, usage);
        }
        else if (type == "complete")
        {
            // The turn's totals: snake_case on the wire, camelCase in newer builds.
            ParseGooseUsage(root, usage);
        }
        else if (type is "text" or "assistant" or "result" && Str(root, "text") is { Length: > 0 } text)
        {
            usage.LastText = text;
        }
    }

    private static void ParseGooseMessage(JsonElement message, RunUsage usage)
    {
        if ((Str(message, "session_id") ?? Str(message, "sessionId")) is { Length: > 0 } sid)
        {
            usage.ExternalSessionId = sid;
        }

        if (message.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object
            && metadata.TryGetProperty("usage", out var metaUsage) && metaUsage.ValueKind == JsonValueKind.Object)
        {
            ParseGooseUsage(metaUsage, usage);
        }

        if (message.TryGetProperty("usage", out var directUsage) && directUsage.ValueKind == JsonValueKind.Object)
        {
            ParseGooseUsage(directUsage, usage);
        }

        var role = Str(message, "role");
        if (!message.TryGetProperty("content", out var content))
        {
            if (Str(message, "text") is { Length: > 0 } plain)
            {
                usage.LastText = plain;
            }

            return;
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            if (role is null or "assistant" && content.GetString() is { Length: > 0 } text)
            {
                usage.LastText = text;
            }

            return;
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var builder = new System.Text.StringBuilder();
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var blockType = Str(block, "type");
            if (blockType is "text" or "Text" or "output_text")
            {
                if (Str(block, "text") is { Length: > 0 } t)
                {
                    builder.Append(t);
                }
            }
            else if (blockType is "toolRequest" or "tool_use" or "toolCall")
            {
                ParseGooseToolRequest(block, usage);
            }
            else if (blockType is "toolResponse" or "tool_result")
            {
                ParseGooseToolResponse(block, usage);
            }
            else if (blockType == "error")
            {
                var msg = Str(block, "message") ?? Str(message, "message");
                if (!string.IsNullOrWhiteSpace(msg))
                {
                    usage.LastText = msg;
                    usage.LastErrorMessage = msg;
                    usage.LastStreamMessageId = null;
                }
            }
        }

        if (builder.Length > 0)
        {
            var id = Str(message, "id");
            if (id is not null && id == usage.LastStreamMessageId && role == "assistant" && usage.LastText is { Length: > 0 } prev)
            {
                usage.LastText = prev + builder.ToString();
            }
            else
            {
                usage.LastText = builder.ToString();
                usage.LastStreamMessageId = id;
            }
        }
    }

    private static void ParseGooseUsage(JsonElement u, RunUsage usage)
    {
        static long? N(JsonElement e, params string[] names)
        {
            foreach (var n in names)
            {
                if (e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var x))
                {
                    return x;
                }
            }

            return null;
        }

        // Goose's input_tokens already include cache_read_input_tokens (total = input + output), unlike Claude Code's.
        var input = N(u, "inputTokens", "input_tokens");
        var output = N(u, "outputTokens", "output_tokens");
        if (input is not null)
        {
            usage.TokensIn = (usage.TokensIn ?? 0) + input;
        }

        if (output is not null)
        {
            usage.TokensOut = (usage.TokensOut ?? 0) + output;
        }

        var total = N(u, "totalTokens", "total_tokens");
        if (total is not null)
        {
            usage.ContextTokens = total;
        }
        else if (input is not null)
        {
            usage.ContextTokens = input + (output ?? 0);
        }

        foreach (var key in new[] { "cost", "costUsd", "totalCostUsd" })
        {
            if (u.TryGetProperty(key, out var cost) && cost.ValueKind == JsonValueKind.Number && cost.TryGetDecimal(out var d))
            {
                usage.CostUsd = (usage.CostUsd ?? 0m) + d;
                break;
            }
        }
    }

    private static void ParseGooseToolRequest(JsonElement block, RunUsage usage)
    {
        var call = block.TryGetProperty("toolCall", out var tc) && tc.ValueKind == JsonValueKind.Object ? tc : block;
        var value = call.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Object ? v : call;
        var name = Str(call, "name") ?? Str(block, "name") ?? Str(block, "toolName") ?? Str(value, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        usage.ToolsUsed.Add(name);
        usage.ToolCalls = (usage.ToolCalls ?? 0) + 1;
        if (!value.TryGetProperty("arguments", out var args))
        {
            args = value.TryGetProperty("input", out var inp) ? inp : default;
        }

        if (args.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var parsed = JsonDocument.Parse(args.GetString()!);
                args = parsed.RootElement.Clone();
            }
            catch (JsonException)
            {
                args = default;
            }
        }

        if (args.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if ((Str(args, "path") ?? Str(args, "file_path") ?? Str(args, "filePath")) is { Length: > 0 } path
            && (name.Contains("write", StringComparison.OrdinalIgnoreCase) || name.Contains("edit", StringComparison.OrdinalIgnoreCase)))
        {
            usage.FilesWritten.Add(Doctor.PortablePath.FileName(path));
        }

        if (Str(args, "command") is { Length: > 0 } command
            && (name.Contains("shell", StringComparison.OrdinalIgnoreCase) || name.Contains("bash", StringComparison.OrdinalIgnoreCase)
                || name.Contains("command", StringComparison.OrdinalIgnoreCase) || name.Contains("terminal", StringComparison.OrdinalIgnoreCase)))
        {
            var sanitized = RunSummaryBuilder.SanitizeCommand(command);
            if (sanitized.Length > 0 && usage.CommandsRun.Count < 16)
            {
                usage.CommandsRun.Add(sanitized);
            }
        }
    }

    private static void ParseGooseToolResponse(JsonElement block, RunUsage usage)
    {
        var result = block.TryGetProperty("toolResult", out var tr) && tr.ValueKind == JsonValueKind.Object ? tr : block;
        var value = result.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Object ? v : result;
        var text = new System.Text.StringBuilder();
        void Add(string? s)
        {
            if (!string.IsNullOrEmpty(s))
            {
                text.AppendLine(s);
            }
        }

        // Goose 1.64: toolResult.value.structuredContent.{stdout,stderr} and content[].text.
        if (value.TryGetProperty("structuredContent", out var structured) && structured.ValueKind == JsonValueKind.Object)
        {
            Add(Str(structured, "stdout"));
            Add(Str(structured, "stderr"));
        }

        if (value.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in content.EnumerateArray())
            {
                Add(Str(item, "text"));
            }
        }

        Add(Str(value, "output"));
        if (text.Length > 0)
        {
            RunSummaryBuilder.ExtractBashSignals(text.ToString(), usage);
        }
    }

    private static void MarkDenied(RunUsage usage, string? tool, string message)
    {
        usage.PermissionDenied = true;
        usage.DenialReported = true;
        usage.DeniedTool = tool ?? usage.DeniedTool;
        usage.LastErrorMessage = message;
    }

    /// <summary>
    /// Recognises "usage limit reached" style messages from any agent app and when the limit resets
    /// (epoch after a '|', an ISO time, or "try again in N minutes/hours"); unknown reset = 1 hour.
    /// </summary>
    public static void DetectLimit(string line, RunUsage usage, DateTimeOffset now, bool anyPhrase = false)
    {
        // anyPhrase: the caller already matched the line against the app's own limit patterns (CB-435).
        if (!anyPhrase && !LimitPhrase().IsMatch(line) && !ProviderLimits.IsUsageLimit(line))
        {
            return;
        }

        usage.LimitHit = true;
        // CB-3822: the time the app names for the window that refused, before anything read from words.
        if (usage.RefusedWindow is { } refused && ProviderLimits.Rejected(refused, now) is { } named)
        {
            (usage.LimitUntil, usage.LimitWindow) = named;
            return;
        }

        // CB-767: the reset and the window come from the shared provider-limit reader (a plan quota is "quota"). Of a JSON line
        // only the message: a date in another field is not the reset (CB-3822).
        var said = TryParse(line, out var root) ? MessageOf(root) ?? line : line;
        var until = ProviderLimits.ResetAt(said, now) ?? now + RestTimes.UsageLimit;
        usage.LimitUntil = until;
        usage.LimitWindow = ProviderLimits.Window(said, until, now);
    }

    /// <summary>CB-435: compiles configured limit patterns (case-insensitive, 100 ms match timeout); invalid ones are returned in <paramref name="invalid"/>.</summary>
    public static Regex[] CompileLimitPatterns(IEnumerable<string>? patterns, out List<string> invalid)
    {
        invalid = [];
        var compiled = new List<Regex>();
        foreach (var p in patterns ?? [])
        {
            if (string.IsNullOrWhiteSpace(p))
            {
                continue;
            }

            try
            {
                compiled.Add(new Regex(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)));
            }
            catch (ArgumentException)
            {
                invalid.Add(p);
            }
        }

        return [.. compiled];
    }

    /// <summary>CB-435: a pattern that times out on a line counts as no match, so reading a run's output never throws.</summary>
    public static bool SafeIsMatch(Regex pattern, string line)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        try
        {
            return pattern.IsMatch(line);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>CB-2483: an error event of the app, or a plain line before the run used any tool, says the app is not signed in.</summary>
    public static bool SaysSignedOut(string line, RunUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        if (!SignInFailure.Is(line) || !IsErrorOrPlainLine(line)) return false;
        if (!TryParse(line, out var root)) return (usage.ToolCalls ?? 0) == 0;
        // An app says this in a sentence; a long text is the agent's own last answer.
        return MessageOf(root) is { Length: <= 500 } message && SignInFailure.Is(message);
    }

    /// <summary>The message itself, not the rest of the event. Claude Code: result; Codex: message or error.message; Kilo: error.data.message.</summary>
    private static string? MessageOf(JsonElement root)
    {
        var message = Str(root, "result") ?? Str(root, "message") ?? Str(root, "error");
        if (message is null && root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            message = Str(error, "message") ?? (error.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object ? Str(data, "message") : null);
        }

        return message;
    }

    public static bool IsErrorOrPlainLine(string line)
    {
        if (!TryParse(line, out var root))
        {
            return true;
        }

        var type = Str(root, "type");
        return type is "error" or "turn.failed"
               || (type == "result" && root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True)
               // CB-504: Antigravity ends a failed run with event:"result", result.status:"ERROR".
               || (Str(root, "event") == "result" && root.TryGetProperty("result", out var r) && Str(r, "status") is { } status && status != "SUCCESS");
    }

    private static bool TryParse(string line, out JsonElement root)
    {
        root = default;
        var t = line.AsSpan().Trim();
        if (t.Length == 0 || t[0] != '{')
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            root = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    [GeneratedRegex(@"hit your limit|usage limit|weekly limit|quota exceeded|out of (credits|quota)", RegexOptions.IgnoreCase)]
    private static partial Regex LimitPhrase();

    [GeneratedRegex(@"^\s*\\____\)\s+(?<id>[A-Za-z0-9_-]{1,128})\s+·", RegexOptions.CultureInvariant)]
    private static partial Regex GooseBannerSession();



}
