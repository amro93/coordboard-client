using System.Text.Json.Nodes;

namespace Coordboard.Client.Agents.Claude;

/// <summary>
/// CB-4402: Claude Code's Auto mode, for an agent in a Claude cloud session: a second model judges each command, and nobody is asked.
/// Bypass mode can't be used there, because the client runs as root. Claude Code's file tools stay inside the agent's folder; a shell
/// command can leave it.
/// </summary>
public static class AutoMode
{
    /// <summary>Set by coordboard-cloud.sh for the client it keeps running, when it was run in a Claude cloud session.</summary>
    public const string CloudVariable = "COORDBOARD_CLOUD_SESSION";

    /// <summary>The first Claude Code with every setting of <see cref="Settings"/> (the last one was denyInsteadOfPrompting).</summary>
    public static readonly Version Needs = new(2, 1, 319);

    /// <summary>Whether this client runs in a Claude cloud session. Claude Code's own variable is there only in what the session itself started.</summary>
    public static bool InCloud(Func<string, string?>? variable = null)
    {
        variable ??= Environment.GetEnvironmentVariable;
        return variable("CLAUDE_CODE_REMOTE") == "true" || variable(CloudVariable) == "1";
    }

    public static bool Knows(string? version) => Version.TryParse(version, out var v) && v >= Needs;

    /// <summary>
    /// What goes with the mode, on the start itself and never in a file of the repository: file tools stay inside the agent's folder,
    /// and what would become a question is refused.
    /// </summary>
    public static JsonObject Settings() => new()
    {
        ["permissions"] = new JsonObject
        {
            ["blockWritesOutsideWorkingDirectories"] = true,
            ["blockReadsOutsideWorkingDirectories"] = true,
            ["denyInsteadOfPrompting"] = true,
        },
    };
}
