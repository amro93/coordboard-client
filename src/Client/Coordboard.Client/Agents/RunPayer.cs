using System.Text.Json;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-3760: whether a run is charged by use, from what the app itself says. The cost an app reports is a figure at API prices,
/// also under a subscription, so nothing is ever read from the amount.
/// <para>
/// Not sure is "not known" (null): a wrong "paid" would stop an agent that costs nothing extra (the board's spending limit). Only
/// this yes, no or not known leaves this class, never the word the app used for its sign-in.
/// </para>
/// <list type="bullet">
/// <item>Claude Code names the source of its key when it starts (<c>apiKeySource</c>, described in the type ApiKeySource of its Agent
/// SDK). It says <c>none</c> for a subscription, but also for Bedrock, Vertex and a gateway's token, so <c>served_by_anthropic</c> has to
/// be true as well (tried with 2.1.358). A key used with another server can belong to a plan with a fixed price: not known.</item>
/// <item>Kilo, OpenCode, Goose, Codex and every app over ACP: their output doesn't say how they are signed in: not known.</item>
/// </list>
/// </summary>
internal static class RunPayer
{
    /// <summary>A run that went on beyond its subscription is charged in part, and the app doesn't say how much: not known.</summary>
    public static bool? Of(bool? appSays, bool planExceeded) => appSays is false && planExceeded ? null : appSays;

    /// <summary>Claude Code's <c>system/init</c> line.</summary>
    public static bool? OfClaudeStart(JsonElement init)
    {
        if (!IsTrue(init, "served_by_anthropic")) return null;
        return init.TryGetProperty("apiKeySource", out var source) && source.ValueKind == JsonValueKind.String
            ? source.GetString() switch
            {
                "ANTHROPIC_API_KEY" or "apiKeyHelper" or "/login managed key" => true,
                "none" => false,
                _ => null,
            }
            : null;
    }

    /// <summary>Claude Code's <c>rate_limit_event</c>: the subscription is used up and extra usage is charged.</summary>
    public static bool ClaudeBeyondPlan(JsonElement line) =>
        line.TryGetProperty("rate_limit_info", out var info) && info.ValueKind == JsonValueKind.Object
        && (IsTrue(info, "isUsingOverage") || IsTrue(info, "overageInUse"));

    private static bool IsTrue(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
