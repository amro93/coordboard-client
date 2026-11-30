using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coordboard.Client.Proxy;

/// <summary>
/// CB-408: the board marks a tools/call result whose caller's tool list changed (a role change) with
/// <c>_meta["coordboard/tools_changed"]</c> (CB-405), because a plain request/response endpoint can't push. The client
/// turns that mark into the standard <c>notifications/tools/list_changed</c> for the agent's app: on the session's
/// standalone stream (HTTP hosts) or as its own line (stdio hosts). The daemon's answer to <c>initialize</c> therefore
/// advertises <c>tools.listChanged: true</c>, so the host listens for it.
/// </summary>
public static class ToolListRelay
{
    /// <summary>The board's mark (Modules.Coord ToolsChanged.MetaKey).</summary>
    public const string MetaKey = "coordboard/tools_changed";

    /// <summary>The notification the agent's app gets when its tool list changed.</summary>
    public const string Notification = """{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}""";

    /// <summary>True when one JSON-RPC message (a result) carries the board's tools-changed mark.</summary>
    public static bool Changed(string message)
    {
        if (string.IsNullOrWhiteSpace(message) || !message.Contains(MetaKey, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            return JsonNode.Parse(message) is JsonObject root
                   && root["result"] is JsonObject result
                   && result["_meta"] is JsonObject meta
                   && meta[MetaKey] is { } mark
                   && !(mark is JsonValue v && v.TryGetValue<bool>(out var b) && !b);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>True when any message of a raw answer (a JSON body or the data lines of an event stream) carries the mark.</summary>
    public static bool AnyChanged(string body, string? mediaType) =>
        body.Contains(MetaKey, StringComparison.Ordinal) && McpStdioCommand.Messages(body, mediaType).Any(Changed);

    /// <summary>
    /// An <c>initialize</c> result with <c>capabilities.tools</c> gets <c>listChanged: true</c> (the client sends the
    /// notification); any other message comes back unchanged.
    /// </summary>
    public static string AdvertiseListChanged(string message)
    {
        if (string.IsNullOrWhiteSpace(message) || !message.Contains("\"capabilities\"", StringComparison.Ordinal))
        {
            return message;
        }

        try
        {
            if (JsonNode.Parse(message) is JsonObject root && root["result"] is JsonObject result
                && result["capabilities"] is JsonObject caps && caps["tools"] is JsonObject tools)
            {
                if (tools["listChanged"] is JsonValue lc && lc.TryGetValue<bool>(out var on) && on)
                {
                    return message;
                }

                tools["listChanged"] = true;
                return root.ToJsonString();
            }
        }
        catch (JsonException)
        {
            // not JSON: pass it on as it is
        }

        return message;
    }
}
