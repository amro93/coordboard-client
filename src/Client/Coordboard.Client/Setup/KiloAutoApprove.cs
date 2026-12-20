using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coordboard.Client.Setup;

/// <summary>
/// CB-2176: a headless Kilo session has nobody at the TUI to answer a tool permission prompt, so the client turns
/// Kilo's own auto-approve on in the session's <c>kilo.json</c> when it starts the session (serve, kilo-session and the
/// ACP console). Only missing permission entries are added: an explicit deny or ask already in the folder's config is
/// kept, as are the worktree guards and the board's own refusals (the agent still runs in its folder only).
/// </summary>
public static class KiloAutoApprove
{
    public const string FileName = "kilo.json";

    /// <summary>The Kilo tools a headless session must be able to run without a prompt (CB-2176).</summary>
    public static readonly string[] Tools = ["edit", "bash", "webfetch"];

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    /// <summary>
    /// Adds <c>permission.edit/bash/webfetch = "allow"</c> to the Kilo config at <paramref name="path"/> when no entry
    /// for that tool is set yet. Returns true when the file was created or changed. Throws when the existing file is not
    /// a JSON object (same rule as <see cref="AgentLink.EnsureKiloBoardServer"/>).
    /// </summary>
    public static bool Ensure(string path, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!enabled)
        {
            return false;
        }

        var existing = File.Exists(path) ? File.ReadAllText(path) : null;
        var root = string.IsNullOrWhiteSpace(existing)
            ? []
            : JsonNode.Parse(existing, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
              ?? throw new InvalidOperationException("kilo.json is not a JSON object");
        if (root["permission"] is not JsonObject permission)
        {
            permission = [];
            root["permission"] = permission;
        }

        var changed = false;
        foreach (var tool in Tools)
        {
            if (permission[tool] is null)
            {
                permission[tool] = "allow";
                changed = true;
            }
        }

        if (!changed)
        {
            return false;
        }

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(path, root.ToJsonString(Pretty) + "\n", new UTF8Encoding(false));
        return true;
    }

    /// <summary>True when the folder's Kilo config disables the prompt for all three tools (read by the agent report).</summary>
    public static bool IsOn(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            var root = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
            if (root?["permission"] is not JsonObject permission)
            {
                return false;
            }

            static bool Allow(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var value)
                && value.Equals("allow", StringComparison.OrdinalIgnoreCase);

            return Allow(permission["*"]) || Tools.All(tool => Allow(permission[tool]));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }
}
