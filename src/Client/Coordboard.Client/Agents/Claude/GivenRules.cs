using System.Text.Json.Nodes;
using Coordboard.Client.Config;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Agents.Claude;

/// <summary>
/// CB-4490: the owner's allowed commands, given to Claude Code at every start. Claude Code ignores the allow rules of
/// <c>.claude/settings.local.json</c> once git has ever had that file (it may have come from somebody else's branch), and taking the
/// file out of git again doesn't change that: every allowed command then asks. The client keeps the file out of git
/// (<see cref="AgentLink.KeepRulesOutOfGit"/>), but folders exist where it is too late. Not only there: finding out reads the
/// repository's whole history, half a minute in a large one, and elsewhere the same rules twice change nothing.
/// <para>They come from the list the owner said yes to in this client's own settings, never from the file in the repository, are
/// made anew at each start (so they end when the yes is taken back), and bring the client's refusals with them. A person's own deny
/// or ask in any settings file still wins over them.</para>
/// </summary>
public static class GivenRules
{
    /// <summary>The <c>permissions</c> for a start in <paramref name="folder"/>; null when nobody has said yes to the list.</summary>
    public static JsonObject? For(ClientConfig config, string handle, string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        if (HeadlessPermissions.RulesIfApproved(config) is not { } rules) return null;
        return new JsonObject
        {
            ["allow"] = List([.. rules, .. HeadlessPermissions.OwnBranchPush(handle)]),
            ["deny"] = List(HeadlessPermissions.AllDenies()),
        };

        JsonArray List(IEnumerable<string> of) => [.. of.Select(r => (JsonNode?)InFolder(r, folder))];
    }

    /// <summary>
    /// A path rule for the agent's folder ("Edit(/**)") with that folder written out: in a settings file elsewhere "/" is that file's
    /// own place. "//" is Claude Code's word for the root of the file system; on Windows a drive is "/c".
    /// </summary>
    public static string InFolder(string rule, string folder)
    {
        ArgumentNullException.ThrowIfNull(rule);
        const string Own = "Edit(/";
        if (!rule.StartsWith(Own, StringComparison.Ordinal) || rule.StartsWith(Own + "/", StringComparison.Ordinal)) return rule;
        var at = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).Replace('\\', '/');
        if (at.Length > 1 && at[1] == ':') at = "/" + char.ToLowerInvariant(at[0]) + at[2..];
        return $"Edit(/{at}/{rule[Own.Length..]}";
    }
}
