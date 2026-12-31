using System.Text;
using System.Text.Json.Nodes;

namespace Coordboard.Client.Agents.Claude;

/// <summary>
/// CB-3615 (PO decision #712, answer 1A): the second lock, inside git, for every Claude Code agent this client starts. The refused
/// commands of the list look at how a command is written; a git hook sees the push itself. A push to main, a deletion and a forced
/// push are refused however they are written (a script, an alias, <c>git -C</c>). It stops mistakes, not intent: <c>--no-verify</c>
/// or another <c>core.hooksPath</c> gets past it.
/// <para>
/// Git reads the setting from the agent's environment, so no repository and no user setting is changed. The setting takes the place
/// of the project's own hooks folder, so every hook here calls the project's own hook of the same name.
/// </para>
/// </summary>
public static class GitLock
{
    /// <summary>How many settings the environment already held, for the hooks: with that many git reads the project's own hooks folder.</summary>
    public const string Before = "COORDBOARD_GIT_CONFIG_COUNT";

    private const string Count = "GIT_CONFIG_COUNT";
    private const string PrePush = "pre-push";

    /// <summary>
    /// The hooks git runs in a working copy. Left out are <c>reference-transaction</c> and <c>post-index-change</c>: git runs them
    /// for nearly every command, and starting a shell each time would slow the agent down a lot.
    /// </summary>
    public static readonly IReadOnlyList<string> Hooks =
    [
        "applypatch-msg", "pre-applypatch", "post-applypatch", "pre-commit", "pre-merge-commit", "prepare-commit-msg", "commit-msg",
        "post-commit", "pre-rebase", "post-checkout", "post-merge", PrePush, "pre-auto-gc", "post-rewrite", "sendemail-validate",
    ];

    // Finds the project's own hook: as git would without the client's setting. -ef: never this file itself.
    private const string Own =
        "own() {\n" +
        "  dir=$(GIT_CONFIG_COUNT=${COORDBOARD_GIT_CONFIG_COUNT:-0} git config --type=path --get core.hooksPath 2>/dev/null)\n" +
        "  [ -n \"$dir\" ] || dir=$(git rev-parse --git-common-dir)/hooks\n" +
        "  hook=\"$dir/${0##*/}\"\n" +
        "  [ -x \"$hook\" ] && ! [ \"$hook\" -ef \"$0\" ]\n" +
        "}\n";

    private const string Head = "#!/bin/sh\n# Written by coordboard-client for the agents it starts; written again at every start.\n" + Own;

    private const string PassOn = Head + "own || exit 0\nexec \"$hook\" \"$@\"\n";

    // A line per ref: <local ref> <local hash> <remote ref> <remote hash>, read from its end: a local ref written as an expression
    // can hold spaces. A deletion has a local hash of zeros, a new ref a remote one.
    // An unknown remote commit is no ancestor either: git itself refuses that push unless it is forced.
    private const string Push = Head +
        "lines=$(cat)\n" +
        "refuse() {\n" +
        "  echo \"coordboard: this push is refused: $1. An agent pushes its own branch and hands the card over; the board merges it.\" >&2\n" +
        "  exit 1\n" +
        "}\n" +
        "while read -r line; do\n" +
        "  [ -n \"$line\" ] || continue\n" +
        "  old=${line##* }; line=${line% *}; ref=${line##* }; line=${line% *}; new=${line##* }\n" +
        "  case \"$ref\" in refs/heads/main | refs/heads/master) refuse \"it changes ${ref#refs/heads/}\" ;; esac\n" +
        "  case \"$new\" in *[!0]*) ;; *) refuse \"it deletes $ref\" ;; esac\n" +
        "  case \"$old\" in *[!0]*) git merge-base --is-ancestor \"$old\" \"$new\" 2>/dev/null || refuse \"it replaces commits of $ref (a forced push)\" ;; esac\n" +
        "done <<LINES\n$lines\nLINES\n" +
        "own || exit 0\n" +
        "[ -n \"$lines\" ] || exec \"$hook\" \"$@\" </dev/null\n" +
        "printf '%s\\n' \"$lines\" | \"$hook\" \"$@\"\n";

    /// <summary>
    /// Writes the hooks into <paramref name="folder"/> (again when one was changed) and returns what the agent's environment gets.
    /// <paramref name="current"/>: the environment the agent inherits; its own git settings stay.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Install(string folder, Func<string, string?>? current = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        Directory.CreateDirectory(folder);
        foreach (var hook in Hooks) Write(Path.Combine(folder, hook), hook == PrePush ? Push : PassOn);
        return Env(folder, current);
    }

    /// <summary>What <see cref="Install"/> gives the agent's environment, without writing anything (CB-3881: for a preview).</summary>
    public static IReadOnlyDictionary<string, string> Env(string folder, Func<string, string?>? current = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        current ??= Environment.GetEnvironmentVariable;
        // A client that was itself started by an agent has the setting already: the hooks still have to find the project's own.
        var had = int.TryParse(current(Before) ?? current(Count), out var n) && n >= 0 ? n : 0;
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Before] = $"{had}",
            [Count] = $"{had + 1}",
            [$"GIT_CONFIG_KEY_{had}"] = "core.hooksPath",
            [$"GIT_CONFIG_VALUE_{had}"] = Path.GetFullPath(folder).Replace('\\', '/'),
        };
    }

    /// <summary>The same for a window, which gets no environment of its own: a settings file for Claude Code's <c>--settings</c>.</summary>
    /// <param name="env">The environment.</param>
    /// <param name="with">CB-4402: other settings for the same file.</param>
    public static string Settings(IReadOnlyDictionary<string, string> env, JsonObject? with = null)
    {
        ArgumentNullException.ThrowIfNull(env);
        var settings = with ?? [];
        settings["env"] = new JsonObject([.. env.Select(e => KeyValuePair.Create(e.Key, (JsonNode?)e.Value))]);
        return settings.ToJsonString();
    }

    private static void Write(string path, string script)
    {
        if (!File.Exists(path) || File.ReadAllText(path) != script)
        {
            // Beside it, then over it: another agent may be running the hook right now.
            var beside = $"{path}.{Guid.NewGuid():N}";
            File.WriteAllText(beside, script, new UTF8Encoding(false));
            Runnable(beside); // before the move: git skips a hook that is not executable
            File.Move(beside, path, overwrite: true);
        }

        Runnable(path);
    }

    private static void Runnable(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }
}
