using System.Collections.Concurrent;
using System.Text.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Agents;

public enum CliFailureKind
{
    None,
    Transient,
    RateLimited,
    UsageLimit,
    Auth,
    PermissionDenied,
    ModelNotFound,
    AgentFailure,
}

public sealed record CliCommandSpec(
    string FileName,
    IReadOnlyList<string> ArgumentList,
    string? WorkDir,
    IReadOnlyDictionary<string, string> Env,
    string? StdIn = null);

public sealed record CliEvent(
    string? SessionId = null,
    string? ToolName = null,
    string? ToolTarget = null,
    bool ToolError = false,
    string? Text = null,
    bool TurnCompleted = false,
    bool IsError = false,
    string? ErrorMessage = null,
    CliFailureKind FailureKind = CliFailureKind.None,
    bool PermissionDenied = false,
    decimal? CostUsd = null,
    long? TokensIn = null,
    long? TokensOut = null,
    string? AckStatus = null); // CB-500: the agent acked the task (done, blocked) in its stream (the fake agent's board_ack line)

/// <summary>
/// CB-670: what a run's CLI configuration allows, so the parser can read a "no such tool" answer as a denial. Kilo
/// 7.8.40 removes a denied tool instead of failing a tool call, and the model then says it has no such tool.
/// </summary>
public sealed record CliRunContext(string? Workdir = null, IReadOnlyCollection<string>? DeniedTools = null);

public sealed record CliCandidate(string Path, string Source, string? Version, bool Runs, bool InUse);

public sealed record CliStatus(
    string Name,
    string Provider,
    bool Available,
    string? Path,
    string? Version,
    string? Reason,
    string? Source = null,
    IReadOnlyList<CliCandidate>? Candidates = null,
    string? PinnedVersion = null,
    bool UpgradeAvailable = false);

/// <summary>Vendor-neutral contract for supervised spawn-per-turn agent CLIs (CB-501, sop-v2/05).</summary>
public interface IAgentCli
{
    string Name { get; }
    string Provider { get; }
    string Command { get; }

    CliCommandSpec Build(string workdir, string prompt, string? sessionId = null, string? model = null, IReadOnlyDictionary<string, string>? env = null);

    CliEvent? Parse(string line, CliRunContext? context = null);

    CliFailureKind ClassifyStderr(string line);
}

public sealed class ClaudeCodeCli : IAgentCli
{
    public string Name => "claude-code";
    public string Provider => "anthropic";
    public string Command => "claude";

    public CliCommandSpec Build(string workdir, string prompt, string? sessionId = null, string? model = null, IReadOnlyDictionary<string, string>? env = null)
    {
        var args = new List<string> { "-p", prompt, "--output-format", "stream-json", "--verbose" };
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            args.Add("--resume");
            args.Add(sessionId);
        }

        if (!string.IsNullOrWhiteSpace(model))
        {
            args.Add("--model");
            args.Add(model);
        }

        if (env is not null && env.TryGetValue("COORDBOARD_MCP_URL", out var mcpUrl) && !string.IsNullOrWhiteSpace(mcpUrl))
        {
            args.Add("--mcp-config");
            args.Add(TemplateAdapter.BuildMcpConfigJson(mcpUrl));
        }

        // CB-588: headless Claude Code refuses an MCP tool it has not been allowed; the board decides each call itself.
        args.Add("--allowedTools");
        args.Add(TemplateAdapter.BoardToolsAllow);

        return new CliCommandSpec(Command, args, workdir, env ?? new Dictionary<string, string>(StringComparer.Ordinal));
    }

    public CliEvent? Parse(string line, CliRunContext? context = null)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var sessionId = Str(root, "session_id");
            var type = Str(root, "type");

            if (type == "rate_limit_event")
            {
                // Quota telemetry only (cli-versions.md); never treat as a failure/limit.
                return new CliEvent(SessionId: sessionId);
            }

            if (type == "assistant" && root.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                string? text = null;
                string? tool = null;
                string? target = null;
                foreach (var block in content.EnumerateArray())
                {
                    var bt = Str(block, "type");
                    if (bt == "text")
                    {
                        text = Str(block, "text") ?? text;
                    }
                    else if (bt == "tool_use")
                    {
                        tool = Str(block, "name") ?? tool;
                        if (block.TryGetProperty("input", out var inp) && inp.ValueKind == JsonValueKind.Object)
                        {
                            target = Str(inp, "file_path") ?? Str(inp, "path") ?? Str(inp, "command") ?? target;
                        }
                    }
                }

                return new CliEvent(SessionId: sessionId, ToolName: tool, ToolTarget: target, Text: text);
            }

            if (type == "result")
            {
                var isErr = root.TryGetProperty("is_error", out var ie) && ie.ValueKind == JsonValueKind.True;
                var denied = root.TryGetProperty("permission_denials", out var pd) && pd.ValueKind == JsonValueKind.Array && pd.GetArrayLength() > 0;
                var resultText = Str(root, "result");
                decimal? cost = root.TryGetProperty("total_cost_usd", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetDecimal(out var cd) ? cd : null;
                long? tokIn = null;
                long? tokOut = null;
                if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                {
                    tokIn = Num(u, "input_tokens") + Num(u, "cache_read_input_tokens") + Num(u, "cache_creation_input_tokens");
                    tokOut = Num(u, "output_tokens");
                }

                var kind = denied
                    ? CliFailureKind.PermissionDenied
                    : isErr
                        ? AgentCliClassifier.ClassifyText(resultText ?? "")
                        : CliFailureKind.None;
                if (isErr && kind == CliFailureKind.None)
                {
                    kind = CliFailureKind.AgentFailure;
                }

                return new CliEvent(
                    SessionId: sessionId,
                    Text: resultText,
                    TurnCompleted: true,
                    IsError: isErr,
                    ErrorMessage: isErr ? resultText : null,
                    FailureKind: kind,
                    PermissionDenied: denied,
                    CostUsd: cost,
                    TokensIn: tokIn,
                    TokensOut: tokOut);
            }

            return sessionId is not null ? new CliEvent(SessionId: sessionId) : null;
        }
    }

    public CliFailureKind ClassifyStderr(string line) => AgentCliClassifier.ClassifyText(line);

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
}

public sealed class KiloCli : IAgentCli
{
    public string Name => "kilo-code";
    public string Provider => "kilo";
    public string Command => "kilo";

    public CliCommandSpec Build(string workdir, string prompt, string? sessionId = null, string? model = null, IReadOnlyDictionary<string, string>? env = null)
    {
        var args = new List<string> { "run", "--auto", "--format", "json", prompt };
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            args.Add("--session");
            args.Add(sessionId);
        }

        if (!string.IsNullOrWhiteSpace(model))
        {
            args.Add("--model");
            args.Add(model);
        }

        return new CliCommandSpec(Command, args, workdir, env ?? new Dictionary<string, string>(StringComparer.Ordinal));
    }

    public CliEvent? Parse(string line, CliRunContext? context = null)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var sessionId = Str(root, "sessionID");
            var type = Str(root, "type");

            if (type == "text" && root.TryGetProperty("part", out var textPart))
            {
                var text = Str(textPart, "text");
                // CB-670: on 7.8.40 a denied tool is removed, so there is no tool_use to flag; the model just says it
                // has no such tool. When the run's config denied a tool the text names, that is a permission denial.
                var denied = ExplainsMissingTool(text, context?.DeniedTools);
                return new CliEvent(SessionId: sessionId, Text: text, PermissionDenied: denied,
                    FailureKind: denied ? CliFailureKind.PermissionDenied : CliFailureKind.None);
            }

            if (type == "tool_use" && root.TryGetProperty("part", out var part))
            {
                var tool = Str(part, "tool");
                var status = part.TryGetProperty("state", out var st) ? Str(st, "status") : null;
                var toolErr = string.Equals(status, "error", StringComparison.OrdinalIgnoreCase);
                var errMsg = toolErr && st.ValueKind == JsonValueKind.Object ? (Str(st, "error") ?? Str(st, "output")) : null;
                var denied = toolErr && errMsg is not null
                    && (errMsg.Contains("prevents you from using", StringComparison.OrdinalIgnoreCase)
                        || errMsg.Contains("permission", StringComparison.OrdinalIgnoreCase));
                return new CliEvent(
                    SessionId: sessionId,
                    ToolName: tool,
                    ToolError: toolErr,
                    ErrorMessage: errMsg,
                    PermissionDenied: denied,
                    FailureKind: denied ? CliFailureKind.PermissionDenied : CliFailureKind.None);
            }

            if (type == "step_finish" && root.TryGetProperty("part", out var sf))
            {
                var reason = Str(sf, "reason");
                var done = string.Equals(reason, "stop", StringComparison.OrdinalIgnoreCase);
                decimal? cost = sf.TryGetProperty("cost", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetDecimal(out var cd) ? cd : null;
                long? tokIn = null;
                long? tokOut = null;
                if (sf.TryGetProperty("tokens", out var t) && t.ValueKind == JsonValueKind.Object)
                {
                    tokIn = Num(t, "input");
                    tokOut = Num(t, "output");
                }

                return new CliEvent(SessionId: sessionId, TurnCompleted: done, CostUsd: cost, TokensIn: tokIn, TokensOut: tokOut);
            }

            if (type == "error")
            {
                string? msg = null;
                if (root.TryGetProperty("error", out var err))
                {
                    if (err.TryGetProperty("data", out var data))
                    {
                        msg = Str(data, "message");
                    }

                    msg ??= Str(err, "name");
                }

                var kind = AgentCliClassifier.ClassifyText(msg ?? "");
                if (kind == CliFailureKind.None)
                {
                    kind = CliFailureKind.AgentFailure;
                }

                return new CliEvent(SessionId: sessionId, IsError: true, ErrorMessage: msg, FailureKind: kind);
            }

            return sessionId is not null ? new CliEvent(SessionId: sessionId) : null;
        }
    }

    public CliFailureKind ClassifyStderr(string line) => AgentCliClassifier.ClassifyText(line);

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    /// <summary>
    /// CB-670: the run context from the project's own config (kilo.json or .kilo/kilo.json): permission/permissions
    /// entries set to deny/never/off/false are the tools this run does not have.
    /// </summary>
    public static CliRunContext ContextFromProject(string workdir)
    {
        var denied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in new[] { Path.Combine(workdir, "kilo.json"), Path.Combine(workdir, ".kilo", "kilo.json") })
        {
            if (!File.Exists(file)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file),
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var section in new[] { "permission", "permissions" })
                {
                    if (!doc.RootElement.TryGetProperty(section, out var perms) || perms.ValueKind != JsonValueKind.Object) continue;
                    foreach (var p in perms.EnumerateObject())
                    {
                        if (IsDenied(p.Value)) denied.Add(p.Name);
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            {
                // A config the client cannot read is treated as nothing denied; the run's own output still shows the failure.
            }
        }

        return new CliRunContext(workdir, denied);
    }

    private static bool IsDenied(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.False => true,
        JsonValueKind.True => false,
        // A granular tool config denies the tool only through its catch-all: "bash": {"git push *": "deny", "*": "allow"}
        // still lets bash run, so bash is not a denied tool.
        JsonValueKind.Object => v.TryGetProperty("*", out var any) && IsDenied(any),
        JsonValueKind.String => v.GetString()?.Trim().ToLowerInvariant() is "deny" or "never" or "off" or "false" or "disabled",
        _ => false,
    };

    /// <summary>
    /// CB-670: only the "I do not have a &lt;tool&gt; tool" / "there is no &lt;tool&gt; tool" answer at the start of a
    /// sentence counts. Talk about a denied rule ("git push is denied here, so I stopped at the commit") is not a denial.
    /// </summary>
    internal static bool ExplainsMissingTool(string? text, IReadOnlyCollection<string>? deniedTools)
    {
        if (string.IsNullOrWhiteSpace(text) || deniedTools is not { Count: > 0 }) return false;
        foreach (var tool in deniedTools.Where(d => !string.IsNullOrWhiteSpace(d)))
        {
            var name = System.Text.RegularExpressions.Regex.Escape(tool);
            // The tool may be quoted (`shell`) or followed by an aside ("(or bash/terminal)"), as OpenCode 2 words it.
            var pattern = $@"(?:^|[\.\!\?\n])\s*(?:sorry[, ]*|unfortunately[, ]*)?(?:i\s+(?:do\s+not|don[’']t)\s+have\s+(?:a|an|the|any)\s+[`""']?{name}[`""']?(?:\s*\([^)]*\))?(?:\s+tool)?|there\s+is\s+no\s+[`""']?{name}[`""']?(?:\s+tool)?)";
            if (System.Text.RegularExpressions.Regex.IsMatch(text, pattern,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Codex CLI 0.179 (<c>codex exec --json -</c>, prompt on stdin): JSONL events <c>thread.started</c> (thread_id), item
/// events (<c>agent_message</c>, <c>command_execution</c>, <c>file_change</c>, <c>mcp_tool_call</c>), <c>turn.completed</c>
/// usage and <c>turn.failed</c>/<c>error</c>. Resumed with <c>exec resume &lt;sessionId&gt; --json -</c>. There is no ACP and
/// headless Codex cannot route permissions through the board (sandbox plus <c>-a never</c> only; documented gap).
/// </summary>
public sealed class CodexCli : IAgentCli
{
    public string Name => "codex";
    public string Provider => "openai";
    public string Command => "codex";

    public CliCommandSpec Build(string workdir, string prompt, string? sessionId = null, string? model = null, IReadOnlyDictionary<string, string>? env = null)
    {
        var args = new List<string> { "exec" };
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            args.Add("resume");
            args.Add(sessionId);
        }

        args.Add("--json");
        if (!string.IsNullOrWhiteSpace(model))
        {
            args.Add("--model");
            args.Add(model);
        }

        args.Add("-");
        return new CliCommandSpec(Command, args, workdir, env ?? new Dictionary<string, string>(StringComparer.Ordinal), prompt);
    }

    public CliEvent? Parse(string line, CliRunContext? context = null)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var type = Str(root, "type");
            if (type == "thread.started")
            {
                return new CliEvent(SessionId: Str(root, "thread_id"));
            }

            if (type == "item.completed" && root.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object)
            {
                var kind = Str(item, "type");
                if (kind is "agent_message" or "assistant_message")
                {
                    return new CliEvent(Text: Str(item, "text"));
                }

                if (kind == "error")
                {
                    var msg = Str(item, "message") ?? Str(item, "text");
                    var kindOf = AgentCliClassifier.ClassifyText(msg ?? "");
                    return new CliEvent(Text: msg, IsError: true, ErrorMessage: msg,
                        FailureKind: kindOf == CliFailureKind.None ? CliFailureKind.AgentFailure : kindOf);
                }

                if (kind is "command_execution" or "file_change" or "mcp_tool_call")
                {
                    var target = kind switch
                    {
                        "command_execution" => Str(item, "command"),
                        "file_change" => item.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array
                            ? changes.EnumerateArray().Select(c => Str(c, "path")).FirstOrDefault(p => p is { Length: > 0 })
                            : null,
                        _ => (Str(item, "server") is { Length: > 0 } server ? server + "." : "") + (Str(item, "tool") ?? ""),
                    };
                    var status = Str(item, "status");
                    var toolError = status is "failed" or "error";
                    var errMsg = toolError ? Str(item, "aggregated_output") ?? (item.TryGetProperty("error", out var e) && e.ValueKind != JsonValueKind.Null
                        ? (e.ValueKind == JsonValueKind.String ? e.GetString() : Str(e, "message")) : null) : null;
                    return new CliEvent(ToolName: kind, ToolTarget: target, ToolError: toolError, ErrorMessage: errMsg);
                }

                return null;
            }

            if (type is "turn.failed" or "error")
            {
                string? msg = null;
                if (root.TryGetProperty("error", out var err))
                {
                    msg = err.ValueKind == JsonValueKind.String ? err.GetString() : Str(err, "message") ?? Str(err, "type");
                }

                msg ??= Str(root, "message");
                var kindOf = AgentCliClassifier.ClassifyText(msg ?? "");
                return new CliEvent(IsError: true, ErrorMessage: msg,
                    FailureKind: kindOf == CliFailureKind.None ? CliFailureKind.AgentFailure : kindOf);
            }

            if (type == "turn.completed")
            {
                long? tokIn = null;
                long? tokOut = null;
                if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                {
                    tokIn = Num(u, "input_tokens");
                    tokOut = Num(u, "output_tokens");
                }

                return new CliEvent(TurnCompleted: true, TokensIn: tokIn, TokensOut: tokOut);
            }

            return null;
        }
    }

    public CliFailureKind ClassifyStderr(string line) => AgentCliClassifier.ClassifyText(line);

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
}

/// <summary>
/// OpenCode 2.6 (npm <c>@opencode/cli</c>): <c>opencode run --format json --auto &lt;message&gt;</c>, resumed with
/// <c>--session &lt;id&gt;</c>. The event stream is the sst/opencode shape Kilo uses (text, tool_use, step_finish, each with
/// sessionID) with OpenCode 2's names (<c>shell</c>, tokens' <c>reasoning</c>) and errors at <c>error.message</c>.
/// </summary>
public sealed class OpenCodeCli : IAgentCli
{
    public string Name => "opencode";
    public string Provider => "opencode";
    public string Command => "opencode";

    public CliCommandSpec Build(string workdir, string prompt, string? sessionId = null, string? model = null, IReadOnlyDictionary<string, string>? env = null)
    {
        var args = new List<string> { "run", "--format", "json", "--auto" };
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            args.Add("--session");
            args.Add(sessionId);
        }

        if (!string.IsNullOrWhiteSpace(model))
        {
            args.Add("--model");
            args.Add(model);
        }

        args.Add(prompt);
        return new CliCommandSpec(Command, args, workdir, env ?? new Dictionary<string, string>(StringComparer.Ordinal));
    }

    public CliEvent? Parse(string line, CliRunContext? context = null)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var sessionId = Str(root, "sessionID");
            var type = Str(root, "type");
            if (type == "text" && root.TryGetProperty("part", out var textPart))
            {
                var text = Str(textPart, "text");
                var denied = KiloCli.ExplainsMissingTool(text, context?.DeniedTools);
                return new CliEvent(SessionId: sessionId, Text: text, PermissionDenied: denied,
                    FailureKind: denied ? CliFailureKind.PermissionDenied : CliFailureKind.None);
            }

            if (type == "tool_use" && root.TryGetProperty("part", out var part))
            {
                var tool = Str(part, "tool");
                var status = part.TryGetProperty("state", out var st) ? Str(st, "status") : null;
                var toolErr = string.Equals(status, "error", StringComparison.OrdinalIgnoreCase);
                var errMsg = toolErr && st.ValueKind == JsonValueKind.Object ? (Str(st, "error") ?? Str(st, "output")) : null;
                var denied = toolErr && errMsg is not null
                    && (errMsg.Contains("prevents you from using", StringComparison.OrdinalIgnoreCase)
                        || errMsg.Contains("permission", StringComparison.OrdinalIgnoreCase));
                return new CliEvent(
                    SessionId: sessionId,
                    ToolName: tool,
                    ToolError: toolErr,
                    ErrorMessage: errMsg,
                    PermissionDenied: denied,
                    FailureKind: denied ? CliFailureKind.PermissionDenied : CliFailureKind.None);
            }

            if (type == "step_finish" && root.TryGetProperty("part", out var sf))
            {
                var reason = Str(sf, "reason");
                var done = string.Equals(reason, "stop", StringComparison.OrdinalIgnoreCase);
                decimal? cost = sf.TryGetProperty("cost", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetDecimal(out var cd) ? cd : null;
                long? tokIn = null;
                long? tokOut = null;
                if (sf.TryGetProperty("tokens", out var t) && t.ValueKind == JsonValueKind.Object)
                {
                    var cacheRead = t.TryGetProperty("cache", out var cache) && cache.ValueKind == JsonValueKind.Object ? Num(cache, "read") : 0;
                    tokIn = Num(t, "input") + cacheRead;
                    tokOut = Num(t, "output") + Num(t, "reasoning");
                }

                return new CliEvent(SessionId: sessionId, TurnCompleted: done, CostUsd: cost, TokensIn: tokIn, TokensOut: tokOut);
            }

            if (type == "error")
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
                        msg ??= Str(err, "message") ?? Str(err, "name") ?? Str(err, "type");
                    }
                }

                msg ??= Str(root, "message");
                var kind = AgentCliClassifier.ClassifyText(msg ?? "");
                if (kind == CliFailureKind.None)
                {
                    kind = CliFailureKind.AgentFailure;
                }

                return new CliEvent(SessionId: sessionId, IsError: true, ErrorMessage: msg, FailureKind: kind);
            }

            return null;
        }
    }

    public CliFailureKind ClassifyStderr(string line) => AgentCliClassifier.ClassifyText(line);

    /// <summary>
    /// The tools <c>opencode.json</c> (or <c>opencode.jsonc</c>) in the run's folder denies outright: OpenCode 2 hides a
    /// denied tool, so the model answers "I don't have a `shell` tool"; a test can then read it as a permission denial.
    /// </summary>
    public static CliRunContext ContextFromProject(string workdir)
    {
        var denied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in new[] { Path.Combine(workdir, "opencode.json"), Path.Combine(workdir, "opencode.jsonc") })
        {
            if (!File.Exists(file))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file),
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                // OpenCode 2: permissions: [{ action, resource, effect }].
                if (doc.RootElement.TryGetProperty("permissions", out var perms) && perms.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in perms.EnumerateArray())
                    {
                        if (p.ValueKind != JsonValueKind.Object
                            || !string.Equals(Str(p, "effect"), "deny", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var resource = Str(p, "resource");
                        if ((resource is null || resource == "*") && Str(p, "action") is { Length: > 0 } action)
                        {
                            denied.Add(action);
                        }
                    }
                }

                // V1-shaped permission: { "shell": "deny", ... }.
                if (doc.RootElement.TryGetProperty("permission", out var legacy) && legacy.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in legacy.EnumerateObject())
                    {
                        if (p.Value.ValueKind == JsonValueKind.String && string.Equals(p.Value.GetString(), "deny", StringComparison.OrdinalIgnoreCase))
                        {
                            denied.Add(p.Name);
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            {
                // A config the client cannot read is treated as nothing denied; the output still shows the failure.
            }
        }

        return new CliRunContext(workdir, denied);
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
}

/// <summary>
/// CB-504 (sop-v2/05 §3.4): Antigravity (<c>agy</c> 1.5.22) headless, <c>agy -p &lt;prompt&gt; --output-format stream-json</c>,
/// resumed with <c>--conversation &lt;id&gt;</c>. Tool permissions come from the CLI's own settings file
/// (<c>permissions.allow</c> in <c>~/.gemini/antigravity-cli/settings.json</c>); the client never passes
/// <c>--dangerously-skip-permissions</c>. A tool the settings do not allow is soft-denied: the run goes on, exits 0 and
/// reports <c>result.status:"SUCCESS"</c> with <c>denied_actions[]</c>. That is a failure here, not a finished turn.
/// The event shapes are pinned by the fixtures in docs/dev/cli-versions.md (they differ from the pack's sketch: fields sit
/// inside <c>step_update</c> and <c>result</c>).
/// </summary>
public sealed class AntigravityCli : IAgentCli
{
    /// <summary>The Antigravity desktop app's launcher (a GUI: opened detached on a folder).</summary>
    public const string AppCommand = "antigravity";

    /// <summary>
    /// The Antigravity CLI (a terminal app: runs in its working folder). On Linux the install puts only this one on
    /// PATH (CB-1577).
    /// </summary>
    public const string CliCommand = "agy";

    public string Name => "antigravity";
    public string Provider => "google";
    public string Command => CliCommand;

    public CliCommandSpec Build(string workdir, string prompt, string? sessionId = null, string? model = null, IReadOnlyDictionary<string, string>? env = null)
    {
        var args = new List<string> { "-p", prompt, "--output-format", "stream-json" };
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            args.Add("--conversation");
            args.Add(sessionId);
        }

        if (!string.IsNullOrWhiteSpace(model))
        {
            args.Add("--model");
            args.Add(model);
        }

        return new CliCommandSpec(Command, args, workdir, env ?? new Dictionary<string, string>(StringComparer.Ordinal));
    }

    public CliEvent? Parse(string line, CliRunContext? context = null)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        if (!line.TrimStart().StartsWith('{'))
        {
            // The headless diagnosis on stderr ("... was auto-denied ...") is the same soft deny the result reports.
            return DeniedTool(line) is { } stderrTool
                ? new CliEvent(ToolName: stderrTool, PermissionDenied: true, FailureKind: CliFailureKind.PermissionDenied, ErrorMessage: line.Trim())
                : null;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var sessionId = Str(root, "conversation_id");
            switch (Str(root, "event"))
            {
                case "init":
                    return new CliEvent(SessionId: sessionId);
                case "step_update" when root.TryGetProperty("step_update", out var step) && step.ValueKind == JsonValueKind.Object:
                {
                    sessionId ??= Str(step, "conversation_id");
                    var state = Str(step, "state");
                    if (Str(step, "step_type") == "tool")
                    {
                        var tool = Str(step, "tool_name");
                        var info = step.TryGetProperty("tool_info", out var ti) && ti.ValueKind == JsonValueKind.Object ? ti : default;
                        if (state == "ERROR")
                        {
                            var err = info.ValueKind == JsonValueKind.Object && info.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object ? e : default;
                            var message = err.ValueKind == JsonValueKind.Object ? Str(err, "message") : null;
                            var denied = message is not null && message.Contains("permission", StringComparison.OrdinalIgnoreCase);
                            return new CliEvent(SessionId: sessionId, ToolName: tool, ToolError: true, ErrorMessage: message, PermissionDenied: denied,
                                FailureKind: denied ? CliFailureKind.PermissionDenied : CliFailureKind.None);
                        }

                        // A tool step is reported ACTIVE then DONE; the ACTIVE one is the call (counted once).
                        return state == "ACTIVE"
                            ? new CliEvent(SessionId: sessionId, ToolName: tool, ToolTarget: Target(info))
                            : sessionId is not null ? new CliEvent(SessionId: sessionId) : null;
                    }

                    return new CliEvent(SessionId: sessionId, Text: Str(step, "text_delta"));
                }

                case "result" when root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object:
                {
                    sessionId = Str(result, "conversation_id") is { Length: > 0 } rid ? rid : sessionId;
                    var error = Str(result, "error");
                    var isErr = Str(result, "status") != "SUCCESS";
                    var deniedTools = DeniedActions(result);
                    var denied = deniedTools.Count > 0;
                    var kind = denied
                        ? CliFailureKind.PermissionDenied
                        : isErr
                            ? AgentCliClassifier.ClassifyText(error ?? "")
                            : CliFailureKind.None;
                    if (isErr && kind == CliFailureKind.None)
                    {
                        kind = CliFailureKind.AgentFailure;
                    }

                    var (tokIn, tokOut) = Tokens(result);
                    return new CliEvent(
                        SessionId: string.IsNullOrEmpty(sessionId) ? null : sessionId,
                        Text: Str(result, "response"),
                        TurnCompleted: true,
                        // CB-504: a soft deny exits 0 with status SUCCESS; the turn did not do what it was asked.
                        IsError: isErr || denied,
                        ErrorMessage: isErr ? error : denied ? $"permission denied: {string.Join(", ", deniedTools)}" : null,
                        FailureKind: kind,
                        PermissionDenied: denied,
                        TokensIn: tokIn,
                        TokensOut: tokOut);
                }

                default:
                    return sessionId is { Length: > 0 } ? new CliEvent(SessionId: sessionId) : null;
            }
        }
    }

    public CliFailureKind ClassifyStderr(string line) =>
        DeniedTool(line) is not null ? CliFailureKind.PermissionDenied : AgentCliClassifier.ClassifyText(line);

    /// <summary>The tools a <c>result</c> lists in <c>denied_actions[].action</c>.</summary>
    internal static List<string> DeniedActions(JsonElement result) =>
        result.TryGetProperty("denied_actions", out var da) && da.ValueKind == JsonValueKind.Array
            ? [.. da.EnumerateArray().Select(a => Str(a, "action") ?? Str(a, "display_name")).OfType<string>()]
            : [];

    /// <summary>
    /// The tool named in agy's headless soft-deny diagnosis (stderr): <c>a tool required the "write_file" permission
    /// that headless mode cannot prompt for, so it was auto-denied</c>. Null for any other line.
    /// </summary>
    internal static string? DeniedTool(string? line)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.Contains("auto-denied", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var m = System.Text.RegularExpressions.Regex.Match(line, "required the \"([^\"]+)\" permission",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        return m.Success ? m.Groups[1].Value : "a tool";
    }

    /// <summary>Input (+ cache reads) and output (+ thinking) tokens of a <c>usage</c> object.</summary>
    internal static (long? In, long? Out) Tokens(JsonElement owner)
    {
        if (!owner.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        return (Num(u, "input_tokens") + Num(u, "cache_read_tokens"), Num(u, "output_tokens") + Num(u, "thinking_tokens"));
    }

    /// <summary>The file or command a tool step works on (<c>tool_info.parameters</c>; 1.5.22 capitalises the keys).</summary>
    internal static string? Target(JsonElement info)
    {
        if (info.ValueKind != JsonValueKind.Object || !info.TryGetProperty("parameters", out var p) || p.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var key in new[] { "Path", "path", "TargetFile", "AbsolutePath", "CommandLine", "Command", "command" })
        {
            if (Str(p, key) is { Length: > 0 } v) return v;
        }

        return null;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
}

/// <summary>
/// Goose 1.64 headless (<c>goose run --output-format stream-json --text &lt;prompt&gt;</c>), resumed with
/// <c>--resume --session-id &lt;id&gt;</c>. The id is on the non-quiet banner line (<c>\____)   20261219_2 · /work</c>);
/// the turn's usage is the final <c>complete</c> line; tool calls and responses are message content blocks. ACP
/// (<c>goose acp</c>, mode <c>approve</c>) is the primary path; this is the headless fallback.
/// </summary>
public sealed partial class GooseCli : IAgentCli
{
    public string Name => "goose";
    public string Provider => "goose";
    public string Command => "goose";

    public CliCommandSpec Build(string workdir, string prompt, string? sessionId = null, string? model = null, IReadOnlyDictionary<string, string>? env = null)
    {
        var args = new List<string> { "run", "--output-format", "stream-json" };
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            args.Add("--resume");
            args.Add("--session-id");
            args.Add(sessionId);
        }

        args.Add("--text");
        args.Add(prompt);
        if (!string.IsNullOrWhiteSpace(model))
        {
            args.Add("--model");
            args.Add(model);
        }

        return new CliCommandSpec(Command, args, workdir, env ?? new Dictionary<string, string>(StringComparer.Ordinal));
    }

    public CliEvent? Parse(string line, CliRunContext? context = null)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        if (!line.TrimStart().StartsWith('{'))
        {
            var banner = BannerSession().Match(line);
            return banner.Success ? new CliEvent(SessionId: banner.Groups[1].Value) : null;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var sessionId = Str(root, "session_id") ?? Str(root, "sessionId");
            var type = Str(root, "type");
            if (type is "error" or "failed" || (root.TryGetProperty("error", out var topError) && topError.ValueKind != JsonValueKind.Null))
            {
                root.TryGetProperty("error", out var err);
                var msg = err.ValueKind == JsonValueKind.String ? err.GetString()
                    : err.ValueKind == JsonValueKind.Object ? Str(err, "message") ?? Str(err, "error") : Str(root, "message");
                msg ??= Str(root, "message");
                var kind = AgentCliClassifier.ClassifyText(msg ?? "");
                if (kind == CliFailureKind.None)
                {
                    kind = CliFailureKind.AgentFailure;
                }

                return new CliEvent(SessionId: sessionId, IsError: true, ErrorMessage: msg, FailureKind: kind);
            }

            if (type == "complete")
            {
                return new CliEvent(
                    SessionId: sessionId,
                    TurnCompleted: true,
                    CostUsd: Cost(root),
                    TokensIn: Long(root, "input_tokens", "inputTokens"),
                    TokensOut: Long(root, "output_tokens", "outputTokens"));
            }

            var message = root.TryGetProperty("message", out var envelope) && envelope.ValueKind == JsonValueKind.Object ? envelope
                : root.TryGetProperty("role", out _) || root.TryGetProperty("content", out _) ? root : default;
            if (message.ValueKind != JsonValueKind.Object)
            {
                return sessionId is { Length: > 0 } ? new CliEvent(SessionId: sessionId) : null;
            }

            sessionId = Str(message, "session_id") ?? Str(message, "sessionId") ?? sessionId;
            if (!message.TryGetProperty("content", out var content))
            {
                return sessionId is { Length: > 0 } ? new CliEvent(SessionId: sessionId) : null;
            }

            string? text = null;
            string? tool = null;
            string? target = null;
            string? error = null;
            if (content.ValueKind == JsonValueKind.String)
            {
                text = content.GetString();
            }
            else if (content.ValueKind == JsonValueKind.Array)
            {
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
                        builder.Append(Str(block, "text"));
                    }
                    else if (blockType is "toolRequest" or "tool_use" or "toolCall")
                    {
                        var call = block.TryGetProperty("toolCall", out var tc) && tc.ValueKind == JsonValueKind.Object ? tc : block;
                        var value = call.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Object ? v : call;
                        // One event per line carries the first tool request; the adapter parser reads every block.
                        tool ??= Str(value, "name") ?? Str(call, "name") ?? Str(block, "name");
                        if (value.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.Object)
                        {
                            target ??= Str(args, "path") ?? Str(args, "file_path") ?? Str(args, "Path") ?? Str(args, "command") ?? Str(args, "cmd");
                        }
                        else if (value.TryGetProperty("input", out var inp) && inp.ValueKind == JsonValueKind.Object)
                        {
                            target ??= Str(inp, "path") ?? Str(inp, "file_path") ?? Str(inp, "command");
                        }
                    }
                    else if (blockType == "error")
                    {
                        error = Str(block, "message");
                    }
                }

                if (builder.Length > 0)
                {
                    text = builder.ToString();
                }
            }

            if (error is not null)
            {
                var kind = AgentCliClassifier.ClassifyText(error);
                return new CliEvent(SessionId: sessionId, Text: error, IsError: true, ErrorMessage: error,
                    FailureKind: kind == CliFailureKind.None ? CliFailureKind.AgentFailure : kind);
            }

            return text is not null || tool is not null || sessionId is { Length: > 0 }
                ? new CliEvent(SessionId: sessionId, ToolName: tool, ToolTarget: target, Text: text)
                : null;
        }
    }

    public CliFailureKind ClassifyStderr(string line) => AgentCliClassifier.ClassifyText(line);

    [System.Text.RegularExpressions.GeneratedRegex(@"^\s*\\____\)\s+([A-Za-z0-9_-]{1,128})\s+·", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex BannerSession();

    private static decimal? Cost(JsonElement root)
    {
        foreach (var key in new[] { "cost", "costUsd", "totalCostUsd" })
        {
            if (root.TryGetProperty(key, out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetDecimal(out var d))
            {
                return d;
            }
        }

        return null;
    }

    private static long? Long(JsonElement e, params string[] names)
    {
        foreach (var name in names)
        {
            if (e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n))
            {
                return n;
            }
        }

        return null;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>
/// CB-500 (sop-v2/13 §3): the adapter for <c>fake-agent</c> (src/Client/Coordboard.FakeAgent), the deterministic stand-in
/// the supervisor's chaos tests run instead of a real CLI. Its stream is Claude Code's stream-json plus a
/// <c>board_ack</c> line. A card picks the behaviour with the label <c>fake-mode:&lt;mode&gt;</c>; the run gets it as FAKE_MODE.
/// Not registered in production: the chaos suite adds it to the registry.
/// </summary>
public sealed class FakeAgentCli(string? command = null) : IAgentCli
{
    /// <summary>The modes fake-agent knows (kept equal to Coordboard.FakeAgent.Program.Modes; a test checks it).</summary>
    public static readonly string[] Modes =
        ["happy", "no_ack", "hang", "crash", "loop", "ack_blocked", "rate_limit", "usage_limit", "bad_scope", "failing_tests", "slow_ack", "disk_full", "stderr_flood"];

    public const string LabelPrefix = "fake-mode:";

    private static readonly ClaudeCodeCli Stream = new();

    public string Name => "fake-agent";
    public string Provider => "fake";
    public string Command { get; } = command ?? Environment.GetEnvironmentVariable("COORDBOARD_FAKE_AGENT") ?? "fake-agent";

    /// <summary>The card's mode from its labels (<c>fake-mode:hang</c>), or null when it names none or an unknown one.</summary>
    public static string? ModeFor(IEnumerable<string> labels) =>
        labels.Where(l => l.StartsWith(LabelPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(l => l[LabelPrefix.Length..].Trim().ToLowerInvariant())
            .FirstOrDefault(m => Modes.Contains(m, StringComparer.Ordinal));

    /// <summary>The run environment for a mode (FAKE_MODE, plus whatever else the test sets).</summary>
    public static Dictionary<string, string> Env(string mode, IReadOnlyDictionary<string, string>? extra = null)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["FAKE_MODE"] = mode };
        foreach (var (k, v) in extra ?? new Dictionary<string, string>())
        {
            env[k] = v;
        }

        return env;
    }

    public CliCommandSpec Build(string workdir, string prompt, string? sessionId = null, string? model = null, IReadOnlyDictionary<string, string>? env = null)
    {
        var args = new List<string> { "-p", prompt, "--output-format", "stream-json" };
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            args.Add("--resume");
            args.Add(sessionId);
        }

        return new CliCommandSpec(Command, args, workdir, env ?? new Dictionary<string, string>(StringComparer.Ordinal));
    }

    public CliEvent? Parse(string line, CliRunContext? context = null)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.Contains("\"board_ack\"", StringComparison.Ordinal))
        {
            return Stream.Parse(line, context);
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("type", out var t) && t.GetString() == "board_ack")
            {
                string? Str(string n) => root.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                return new CliEvent(SessionId: Str("session_id"), Text: Str("note"), AckStatus: Str("status"));
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return Stream.Parse(line, context);
    }

    public CliFailureKind ClassifyStderr(string line) => AgentCliClassifier.ClassifyText(line);
}

internal static partial class AgentCliClassifier
{
    /// <summary>
    /// CB-488: the usage-cap texts of the CLIs (docs/reference/agent-cli-limits.md): Claude Code 2.1.331 says "You've hit
    /// your limit · resets …", "Usage limit reached", "Claude AI usage limit reached|&lt;epoch&gt;" or "You've reached your
    /// &lt;model&gt; limit"; Kilo and gateways say usage limit, quota or credits; Antigravity 1.5.22 "individual quota
    /// reached" (CB-504). A context limit is not a usage cap.
    /// </summary>
    [System.Text.RegularExpressions.GeneratedRegex(
        @"hit your limit|reached your [\w .-]*limit|\b(usage|weekly|daily|monthly|5-hour|session|spend|credit) limit\b|out of (extra usage|credits)|insufficient (credits|balance)|quota (?:exceeded|reached)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex UsageCap();

    public static CliFailureKind ClassifyText(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return CliFailureKind.None;
        }

        if (line.Contains("unrecognized_model", StringComparison.OrdinalIgnoreCase)
            || line.Contains("model not found", StringComparison.OrdinalIgnoreCase)
            // CB-504: Antigravity 1.5.22 "model X is not recognized as a known model or custom model in settings".
            || line.Contains("not recognized as a known model", StringComparison.OrdinalIgnoreCase))
        {
            return CliFailureKind.ModelNotFound;
        }

        if (line.Contains("not logged in", StringComparison.OrdinalIgnoreCase)
            || line.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
            || line.Contains("invalid api key", StringComparison.OrdinalIgnoreCase)
            || line.Contains("authentication", StringComparison.OrdinalIgnoreCase))
        {
            return CliFailureKind.Auth;
        }

        if (UsageCap().IsMatch(line))
        {
            return CliFailureKind.UsageLimit;
        }

        if (line.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || line.Contains("429", StringComparison.OrdinalIgnoreCase)
            || line.Contains("overloaded", StringComparison.OrdinalIgnoreCase))
        {
            return CliFailureKind.RateLimited;
        }

        if (line.Contains("permission", StringComparison.OrdinalIgnoreCase)
            || line.Contains("denied", StringComparison.OrdinalIgnoreCase))
        {
            return CliFailureKind.PermissionDenied;
        }

        if (line.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || line.Contains("connection reset", StringComparison.OrdinalIgnoreCase))
        {
            return CliFailureKind.Transient;
        }

        return CliFailureKind.None;
    }
}

/// <summary>Per-machine registry of agent CLIs; checks availability and version at startup (CB-501).</summary>
public sealed class AgentCliRegistry
{
    private readonly Dictionary<string, IAgentCli> _clis;
    private readonly Dictionary<string, CliInstallRecipe> _recipes;
    private readonly IProcessRunner _runner;
    private readonly Func<string, string?> _find;
    private readonly Func<string, string?>? _configuredPath;
    private readonly Func<IAgentCli, CancellationToken, Task<IReadOnlyList<CliInstall>>> _installs;
    private readonly Func<CliInstallRecipe, CancellationToken, Task<IReadOnlyList<CliInstall>>> _recipeInstalls;
    private readonly TimeSpan _checkTimeout;
    private readonly ConcurrentDictionary<string, CliStatus> _statuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CliStatus> _recipeStatuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string?> _settings = new(StringComparer.OrdinalIgnoreCase); // CB-3177: the paths as last seen

    public AgentCliRegistry(IEnumerable<IAgentCli> clis, IProcessRunner? runner = null, Func<string, string?>? find = null, TimeSpan? checkTimeout = null, Func<string, string?>? configuredPath = null,
        Func<IAgentCli, CancellationToken, Task<IReadOnlyList<CliInstall>>>? installs = null,
        Func<CliInstallRecipe, CancellationToken, Task<IReadOnlyList<CliInstall>>>? recipeInstalls = null)
    {
        _configuredPath = configuredPath;
        _clis = clis.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        // CB-2205: an installable CLI with no run adapter yet (the Claude ACP adapter) is checked from its recipe.
        _recipes = CliInstallCatalog.All
            .Where(r => !_clis.ContainsKey(DefaultAdapters.NormalizeApp(r.Cli)))
            .ToDictionary(r => DefaultAdapters.NormalizeApp(r.Cli), StringComparer.OrdinalIgnoreCase);
        _runner = runner ?? new SystemProcessRunner();
        _find = find ?? CommandResolver.TryFindUnconfigured;
        _installs = installs ?? ((cli, ct) => CliDetection.FindAsync(cli, _runner, ct));
        _recipeInstalls = recipeInstalls ?? ((recipe, ct) => CliInstallCatalog.RecipeLocationsAsync(recipe, _runner, ct));
        _checkTimeout = checkTimeout ?? TimeSpan.FromSeconds(10);
        // CB-655 MUST: every start/lookup resolves through CommandResolver, so seed the setting here (a run must use
        // the same path the status shows, not the bare name on PATH). CB-2205: recipe commands too (the ACP adapter).
        foreach (var cli in _clis.Values) CommandResolver.SetConfigured(cli.Command, _configuredPath?.Invoke(cli.Name));
        foreach (var recipe in CliInstallCatalog.All)
        {
            if (!_clis.Values.Any(c => string.Equals(c.Command, recipe.Command, StringComparison.OrdinalIgnoreCase)))
                CommandResolver.SetConfigured(recipe.Command, _configuredPath?.Invoke(recipe.Cli));
        }

        foreach (var name in _clis.Keys.Concat(_recipes.Keys)) _settings[name] = Setting(name);
    }

    private string? Setting(string name) => _configuredPath?.Invoke(name) is { Length: > 0 } path ? path : null;

    public IReadOnlyList<CliStatus> Statuses => _statuses.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>CB-2205: cached statuses of installable recipes with no run adapter yet (the Claude ACP adapter).</summary>
    public IReadOnlyList<CliStatus> RecipeStatuses => _recipeStatuses.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>CB-2205: every CLI status — run adapters and adapterless recipes (for the local page and the device report).</summary>
    public IReadOnlyList<CliStatus> AllStatuses =>
        [.. _statuses.Values.Concat(_recipeStatuses.Values).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)];

    public IAgentCli? Get(string name) => _clis.GetValueOrDefault(DefaultAdapters.NormalizeApp(name));

    public bool IsAvailable(string name) =>
        _statuses.TryGetValue(DefaultAdapters.NormalizeApp(name), out var s) && s.Available;

    private readonly object _checkGate = new();
    private Task<IReadOnlyList<CliStatus>>? _check;
    private Task<IReadOnlyList<CliStatus>>? _recipeCheck;

    /// <summary>
    /// CB-557: the machine's self-check, run once whoever asks first (every project's worker asks; one check runs). A
    /// failed or cancelled check is run again on the next call. CB-3387: an app that was not there and is now (installed
    /// after the client started) is checked on the next call, so no list keeps saying "not found" until a restart.
    /// </summary>
    public Task<IReadOnlyList<CliStatus>> EnsureCheckedAsync(CancellationToken ct = default)
    {
        lock (_checkGate)
        {
            if (_check is null || _check.IsFaulted || _check.IsCanceled)
            {
                _check = Task.Run(() => CheckAllAsync(ct), CancellationToken.None);
            }
            else if (_check.IsCompletedSuccessfully && AppearedSince() is { Count: > 0 } appeared)
            {
                _check = Task.Run(() => CheckAgainAsync(appeared), CancellationToken.None);
            }

            return _check;
        }
    }

    /// <summary>CB-3387: true once the start-up check has ended, so a caller that must not wait for it can tell.</summary>
    public bool HasChecked
    {
        get
        {
            lock (_checkGate) return _check?.IsCompleted == true;
        }
    }

    /// <summary>The apps nothing was found of at the last check and that are on PATH now. One that is there and fails is not tried again.</summary>
    private List<IAgentCli> AppearedSince() =>
        [.. _clis.Values.Where(c => _statuses.TryGetValue(c.Name, out var s) && !s.Available && s.Path is null && s.Candidates is null or { Count: 0 }
            && _find(c.Command) is not null)];

    private async Task<IReadOnlyList<CliStatus>> CheckAgainAsync(List<IAgentCli> clis)
    {
        foreach (var cli in clis)
        {
            _statuses[cli.Name] = CliInstallCatalog.WithPin(await CheckOneAsync(cli, CancellationToken.None).ConfigureAwait(false));
        }

        return Statuses;
    }

    public async Task<IReadOnlyList<CliStatus>> CheckAllAsync(CancellationToken ct = default)
    {
        foreach (var cli in _clis.Values)
        {
            _statuses[cli.Name] = CliInstallCatalog.WithPin(await CheckOneAsync(cli, ct).ConfigureAwait(false));
        }

        return Statuses;
    }

    /// <summary>CB-2205: the adapterless recipes' self-check, run once in the background (like the agents' check).</summary>
    public Task<IReadOnlyList<CliStatus>> EnsureRecipesCheckedAsync(CancellationToken ct = default)
    {
        lock (_checkGate)
        {
            if (_recipeCheck is null || _recipeCheck.IsFaulted || _recipeCheck.IsCanceled)
            {
                _recipeCheck = Task.Run(() => CheckRecipesAsync(ct), CancellationToken.None);
            }

            return _recipeCheck;
        }
    }

    public async Task<IReadOnlyList<CliStatus>> CheckRecipesAsync(CancellationToken ct = default)
    {
        foreach (var recipe in _recipes.Values)
        {
            _recipeStatuses[recipe.Cli] = CliInstallCatalog.WithPin(await CheckRecipeAsync(recipe, ct).ConfigureAwait(false));
        }

        return RecipeStatuses;
    }

    private async Task<CliStatus> CheckOneAsync(IAgentCli cli, CancellationToken ct)
    {
        // CB-654: every candidate, in the order the status uses: the setting, PATH, then the known install places.
        var paths = new List<(string Path, string Source)>();
        void Add(string? path, string source)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (!paths.Any(p => string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase))) paths.Add((path, source));
        }

        var configured = _configuredPath?.Invoke(cli.Name);
        Add(configured, "setting");
        Add(_find(cli.Command), "PATH");
        try
        {
            foreach (var install in await _installs(cli, ct).ConfigureAwait(false)) Add(install.Path, install.Source);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A missing npm or desktop folder never hides the other candidates.
        }

        var checkedCandidates = new List<CliCandidate>();
        var checkedStatuses = new List<CliStatus>();
        foreach (var (path, source) in paths)
        {
            var status = await CheckPathAsync(cli, path, source, ct).ConfigureAwait(false);
            checkedStatuses.Add(status);
            checkedCandidates.Add(new CliCandidate(path, source, status.Version, status.Available, false));
        }

        var chosen = checkedCandidates.FirstOrDefault(c => c.Runs && c.Source == "setting")
            ?? checkedCandidates.FirstOrDefault(c => c.Runs && c.Source == "PATH")
            ?? checkedCandidates.Where(c => c.Runs).OrderByDescending(c => CliInstallCatalog.ParseVersion(c.Version)).FirstOrDefault();

        if (chosen is null)
        {
            CommandResolver.SetConfigured(cli.Command, null);
            // A single failed candidate (a timeout, a wrong setting) keeps that exact reason.
            if (checkedStatuses.Count == 1) return checkedStatuses[0] with { Candidates = checkedCandidates };
            return new CliStatus(cli.Name, cli.Provider, Available: false, Path: null, Version: null,
                Reason: $"{cli.Command} not found; looked at {string.Join(", ", CliDetection.KnownPlaces(cli).Concat(paths.Select(p => p.Source)).Distinct(StringComparer.Ordinal))}",
                Source: configured is { Length: > 0 } ? "setting" : null, Candidates: checkedCandidates);
        }

        // MUST 1: whatever the source, a run starts exactly the path the status shows.
        CommandResolver.SetConfigured(cli.Command, chosen.Path);
        var used = checkedCandidates.Select(c => c with { InUse = string.Equals(c.Path, chosen.Path, StringComparison.OrdinalIgnoreCase) }).ToList();
        var usedSource = chosen.Source is "setting" or "PATH" ? chosen.Source : $"detected at {chosen.Source}";
        return new CliStatus(cli.Name, cli.Provider, Available: true, Path: chosen.Path, Version: chosen.Version,
            Reason: null, Source: usedSource, Candidates: used);
    }

    /// <summary>
    /// CB-2205: an installable recipe with no run adapter yet (the Claude ACP adapter): its saved path, PATH, then the
    /// recipe's own install locations (npm global read from <c>npm prefix -g</c>), so an already installed adapter is
    /// reported with its version and never offered Install again.
    /// </summary>
    private async Task<CliStatus> CheckRecipeAsync(CliInstallRecipe recipe, CancellationToken ct)
    {
        var paths = new List<(string Path, string Source)>();
        void Add(string? path, string source)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (!paths.Any(p => string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase))) paths.Add((path, source));
        }

        var configured = _configuredPath?.Invoke(recipe.Cli);
        Add(configured, "setting");
        Add(_find(recipe.Command), "PATH");
        var lookedAt = new List<string> { "setting", "PATH" };
        try
        {
            foreach (var location in await _recipeInstalls(recipe, ct).ConfigureAwait(false))
            {
                lookedAt.Add(location.Source);
                if (File.Exists(location.Path)) Add(location.Path, location.Source);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A missing npm never hides the saved path or PATH candidate.
        }

        var checkedCandidates = new List<CliCandidate>();
        var checkedStatuses = new List<CliStatus>();
        foreach (var (path, source) in paths)
        {
            var status = await CheckPathAsync(recipe.Cli, recipe.Provider, null, path, source, ct).ConfigureAwait(false);
            checkedStatuses.Add(status);
            checkedCandidates.Add(new CliCandidate(path, source, status.Version, status.Available, false));
        }

        var chosen = checkedCandidates.FirstOrDefault(c => c.Runs && c.Source == "setting")
            ?? checkedCandidates.FirstOrDefault(c => c.Runs && c.Source == "PATH")
            ?? checkedCandidates.Where(c => c.Runs).OrderByDescending(c => CliInstallCatalog.ParseVersion(c.Version)).FirstOrDefault();
        if (chosen is null)
        {
            CommandResolver.SetConfigured(recipe.Command, null);
            if (checkedStatuses.Count == 1) return checkedStatuses[0] with { Candidates = checkedCandidates };
            return new CliStatus(recipe.Cli, recipe.Provider, Available: false, Path: null, Version: null,
                Reason: $"{recipe.Command} not found; looked at {string.Join(", ", lookedAt.Distinct(StringComparer.OrdinalIgnoreCase))}",
                Source: configured is { Length: > 0 } ? "setting" : null, Candidates: checkedCandidates);
        }

        CommandResolver.SetConfigured(recipe.Command, chosen.Path);
        var used = checkedCandidates.Select(c => c with { InUse = string.Equals(c.Path, chosen.Path, StringComparison.OrdinalIgnoreCase) }).ToList();
        var usedSource = chosen.Source is "setting" or "PATH" ? chosen.Source : $"detected at {chosen.Source}";
        return new CliStatus(recipe.Cli, recipe.Provider, Available: true, Path: chosen.Path, Version: chosen.Version,
            Reason: null, Source: usedSource, Candidates: used);
    }

    /// <summary>CB-655: validate a path the user set (a wrong one is refused with the --version error, never saved).</summary>
    public async Task<CliStatus> CheckAsync(string name, string path, CancellationToken ct = default)
    {
        var cli = Get(name) ?? throw new InvalidOperationException($"unknown agent CLI {name}");
        var status = CliInstallCatalog.WithPin(await CheckPathAsync(cli, path, "setting", ct).ConfigureAwait(false));
        _statuses.TryAdd(cli.Name, status); // CB-3177: a path that is refused does not replace what is known
        return status;
    }

    /// <summary>
    /// CB-3177: looks for one app again now, once the checks that run have ended, so that an app installed by hand is seen before
    /// an install is asked for. Null for an app nobody here knows.
    /// </summary>
    public async Task<CliStatus?> CheckNowAsync(string name, CancellationToken ct = default)
    {
        name = DefaultAdapters.NormalizeApp(name);
        await Settled.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        ct.ThrowIfCancellationRequested();
        if (_clis.TryGetValue(name, out var cli))
            return _statuses[cli.Name] = CliInstallCatalog.WithPin(await CheckOneAsync(cli, ct).ConfigureAwait(false));
        if (_recipes.TryGetValue(name, out var recipe))
            return _recipeStatuses[recipe.Cli] = CliInstallCatalog.WithPin(await CheckRecipeAsync(recipe, ct).ConfigureAwait(false));
        return null;
    }

    /// <summary>
    /// CB-3387: a path that was just checked and saved is the app's status at once, also for an app without a run adapter (the
    /// Claude ACP adapter): the new check only follows, and until then the list said "not installed" right after its install.
    /// CB-3177: it keeps the installs that were found before.
    /// </summary>
    public void Remember(CliStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var name = DefaultAdapters.NormalizeApp(status.Name);
        if (_clis.TryGetValue(name, out var cli)) _statuses[cli.Name] = WithInstalls(_statuses, cli.Name);
        else if (_recipes.TryGetValue(name, out var recipe)) _recipeStatuses[recipe.Cli] = WithInstalls(_recipeStatuses, recipe.Cli);

        CliStatus WithInstalls(ConcurrentDictionary<string, CliStatus> known, string key)
        {
            var found = known.GetValueOrDefault(key)?.Candidates ?? [];
            if (status is { Path: { } path, Candidates: null })
            {
                bool IsIt(CliCandidate c) => string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase);
                if (!found.Any(IsIt)) found = [new CliCandidate(path, "setting", status.Version, status.Available, true), .. found];
                status = status with { Candidates = [.. found.Select(c => c with { InUse = IsIt(c) })] };
            }

            return CliInstallCatalog.WithPin(status);
        }
    }

    /// <summary>CB-3177: ends when the checks that were started have ended, however they ended.</summary>
    public Task Settled
    {
        get
        {
            lock (_checkGate)
            {
                return AfterAsync(Task.WhenAll(_check ?? Task.CompletedTask, _recipeCheck ?? Task.CompletedTask),
                    () => Task.FromResult<IReadOnlyList<CliStatus>>([]));
            }
        }
    }

    /// <summary>CB-3177: checks every app and recipe again, for the page's Re-check; ends when both checks have.</summary>
    public Task RecheckAsync()
    {
        lock (_checkGate)
        {
            var (check, recipes) = (_check ?? Task.CompletedTask, _recipeCheck ?? Task.CompletedTask);
            _check = Task.Run(() => AfterAsync(check, () => CheckAllAsync()));
            _recipeCheck = Task.Run(() => AfterAsync(recipes, () => CheckRecipesAsync()));
            return Task.WhenAll(_check, _recipeCheck);
        }
    }

    /// <summary>CB-3177: the path about to be saved by the client itself, which checks again on its own.</summary>
    internal void Expect(string name, string? path) => _settings[DefaultAdapters.NormalizeApp(name)] = path;

    /// <summary>
    /// CB-3177: client.json changed. When a path in it did (<c>coordboard-client cli set-path</c> in a terminal, an edit by hand),
    /// everything is checked again. True when it did.
    /// </summary>
    public bool FollowSettings()
    {
        var changed = false;
        foreach (var (name, was) in _settings)
        {
            var now = Setting(name);
            if (string.Equals(was, now, StringComparison.Ordinal)) continue;
            _settings[name] = now;
            changed = true;
        }

        if (changed) Invalidate();
        return changed;
    }

    /// <summary>
    /// CB-655: a path change invalidates the cached self-check. CB-3387: every check that had been started runs again by
    /// itself, once the one still running has ended (so an old answer never comes last), and the apps keep their last known
    /// status until then: dropping them made every other app "not found" for as long as the client ran. False when no check of
    /// both kinds had been started, so none follows by itself.
    /// </summary>
    public bool Invalidate()
    {
        lock (_checkGate)
        {
            var follows = _check is not null && _recipeCheck is not null;
            if (_check is { } check) _check = Task.Run(() => AfterAsync(check, () => CheckAllAsync()));
            if (_recipeCheck is { } recipes) _recipeCheck = Task.Run(() => AfterAsync(recipes, () => CheckRecipesAsync()));
            return follows;
        }
    }

    private static async Task<IReadOnlyList<CliStatus>> AfterAsync(Task earlier, Func<Task<IReadOnlyList<CliStatus>>> check)
    {
        await earlier.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return await check().ConfigureAwait(false);
    }

    private Task<CliStatus> CheckPathAsync(IAgentCli cli, string path, string source, CancellationToken ct) =>
        CheckPathAsync(cli.Name, cli.Provider, cli.ClassifyStderr, path, source, ct);

    private async Task<CliStatus> CheckPathAsync(string name, string provider, Func<string, CliFailureKind>? classify, string path, string source, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_checkTimeout);
        IAgentProcess? proc = null;
        try
        {
            proc = _runner.Start(new ProcessSpec(path, ["--version"], null, new Dictionary<string, string>(StringComparer.Ordinal), null));
            string? firstLine = null;
            await foreach (var line in proc.Output.ReadAllAsync(timeoutCts.Token).ConfigureAwait(false))
            {
                if (firstLine is null && !string.IsNullOrWhiteSpace(line))
                {
                    firstLine = line.Trim();
                }
            }

            var code = await proc.Exit.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            if (code != 0)
            {
                return new CliStatus(name, provider, Available: false, Path: path, Version: firstLine, Reason: $"--version exited {code}", Source: source);
            }

            if (classify?.Invoke(firstLine ?? "") == CliFailureKind.Auth)
            {
                return new CliStatus(name, provider, Available: false, Path: path, Version: firstLine, Reason: "signed out", Source: source);
            }

            return new CliStatus(name, provider, Available: true, Path: path, Version: firstLine, Reason: null, Source: source);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try
            {
                proc?.Kill();
                if (proc is not null)
                {
                    await proc.Exit.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is InvalidOperationException or TimeoutException or ObjectDisposedException)
            {
                // Best effort kill and wait on a timed-out --version check.
            }

            return new CliStatus(name, provider, Available: false, Path: path, Version: null, Reason: "--version timed out", Source: source);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return new CliStatus(name, provider, Available: false, Path: path, Version: null, Reason: e.Message, Source: source);
        }
        finally
        {
            proc?.Dispose();
        }
    }
}

