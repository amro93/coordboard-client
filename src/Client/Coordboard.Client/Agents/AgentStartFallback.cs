namespace Coordboard.Client.Agents;

/// <summary>A board run recipe resolved to something this device can start, or the reason it cannot be used.</summary>
public sealed record ResolvedRunRecipe(string ExePath, IReadOnlyList<string> Args, string Command);

/// <summary>
/// CB-721: the fallback launcher. When the client's own launcher gives up starting an agent, the board's run recipe
/// for that agent (kept on <see cref="AgentState.RunCommand"/> / <see cref="AgentState.RunArgs"/> by CB-727) is the
/// next thing to try — but only under the card's guard rails:
/// <list type="bullet">
/// <item>the recipe names the agent's own app CLI (the resolved executable's file name must be that CLI): a recipe
/// can never start anything else;</item>
/// <item>the command must exist on this device and carry no shell characters (the board already refuses them on save;
/// the client re-checks because a board admin sets them);</item>
/// <item>the recipe never chooses a folder: the caller runs it in the agent's own work folder;</item>
/// <item>the recipe is executed as an argument list, never through a shell: <see cref="SplitArgs"/> keeps shell
/// characters inside one argument inert.</item>
/// </list>
/// This class only resolves and validates: starting the process stays with the launcher that owns the app (for Kilo,
/// <see cref="KiloSessionManager"/>), so the normal serve-ready and attach flow still applies. Asking a connected
/// agent for a recipe and raising the doctor incident are the next slices, not this one.
/// </summary>
public static class AgentStartFallback
{
    private static readonly char[] ShellCharacters = [';', '|', '&', '$', '`', '>', '<', '\n', '\r'];

    /// <summary>True when <paramref name="value"/> carries a character a shell would interpret.</summary>
    public static bool HasShellCharacters(string? value) =>
        value is not null && value.IndexOfAny(ShellCharacters) >= 0;

    /// <summary>
    /// Resolves the board's run recipe for <paramref name="agent"/> to an executable this device can start.
    /// Returns the recipe, or null with the reason it cannot be used (no recipe, shell characters, not installed,
    /// or not the agent's own app CLI).
    /// </summary>
    public static (ResolvedRunRecipe? Recipe, string? Reason) ResolveRecipe(AgentState agent, string expectedCommand,
        IReadOnlyCollection<string>? extraFlags = null)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return ResolveRecipe(agent.RunCommand, agent.RunArgs, agent.Handle, expectedCommand, extraFlags);
    }

    /// <summary>
    /// CB-1463: the flags a run recipe may carry with no client.json entry, and whether each takes a value. Anything else
    /// (another app's flags, a folder or a config to load) needs <c>allowedRunFlags</c> on this machine.
    /// </summary>
    private static readonly Dictionary<string, Func<string?, bool>?> BuiltInFlags = new(StringComparer.Ordinal)
    {
        ["--port"] = v => int.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p) && p is >= 1024 and <= 65535,
        ["--hostname"] = v => v is "localhost" or "127.0.0.1",
        ["--print-logs"] = null,
        ["--log-level"] = v => v is { Length: > 0 and <= 10 } && v.All(char.IsAsciiLetter),
    };

    /// <summary>
    /// CB-1463: checks a recipe's arguments against the allow-list: an optional <c>serve</c> subcommand, then only
    /// built-in flags (with a valid value) or flags this machine lists in <c>allowedRunFlags</c>. Returns the reason
    /// a recipe is refused, or null when it may run.
    /// </summary>
    public static string? CheckArgs(string? args, IReadOnlyCollection<string>? extraFlags = null)
    {
        var words = SplitArgs(args);
        var i = words.Count > 0 && string.Equals(words[0], AgentStartAsk.ReplyArgsSubcommand, StringComparison.Ordinal) ? 1 : 0;
        while (i < words.Count)
        {
            var word = words[i];
            var eq = word.IndexOf('=', StringComparison.Ordinal);
            var flag = eq > 0 ? word[..eq] : word;
            if (!flag.StartsWith('-'))
            {
                return $"run argument '{word}' is not a flag: a recipe is '{AgentStartAsk.ReplyArgsSubcommand}' and allowed flags only";
            }

            if (BuiltInFlags.TryGetValue(flag, out var valid))
            {
                if (valid is null)
                {
                    if (eq > 0)
                    {
                        return $"run flag {flag} takes no value";
                    }

                    i++;
                    continue;
                }

                var value = eq > 0 ? word[(eq + 1)..] : words.ElementAtOrDefault(i + 1);
                if (!valid(value))
                {
                    return $"run flag {flag} has a value this device does not accept ('{value}')";
                }

                i += eq > 0 ? 1 : 2;
                continue;
            }

            if (extraFlags is not null && extraFlags.Contains(flag, StringComparer.Ordinal))
            {
                // A flag this machine allows: its value (the next word, when it is not a flag) goes with it.
                i += eq < 0 && i + 1 < words.Count && !words[i + 1].StartsWith('-') ? 2 : 1;
                continue;
            }

            return $"run flag {flag} is not on this device's allow-list (allowedRunFlags in client.json)";
        }

        return null;
    }

    /// <summary>Resolves an explicit run recipe (command + args, e.g. one learned from an answer) the same way.</summary>
    public static (ResolvedRunRecipe? Recipe, string? Reason) ResolveRecipe(string? command, string? args,
        string handle, string expectedCommand, IReadOnlyCollection<string>? extraFlags = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        var trimmed = command?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return (null, $"no run recipe on the board for {handle}");
        }

        if (HasShellCharacters(trimmed))
        {
            return (null, $"run recipe command for {handle} contains shell characters");
        }

        var exe = CommandResolver.TryFind(trimmed);
        if (exe is null)
        {
            return (null, $"run recipe command {trimmed} is not installed on this device");
        }

        var exeName = Path.GetFileNameWithoutExtension(exe);
        if (!string.Equals(exeName, expectedCommand, StringComparison.OrdinalIgnoreCase))
        {
            return (null, $"run recipe command {trimmed} is not the {expectedCommand} CLI");
        }

        if (CheckArgs(args, extraFlags) is { } refused)
        {
            return (null, $"run recipe for {handle} refused: {refused}");
        }

        return (new ResolvedRunRecipe(exe, SplitArgs(args), trimmed), null);
    }

    /// <summary>
    /// Splits <paramref name="args"/> into an argument list (no shell): whitespace separates, double quotes group,
    /// and a backslash stays literal (Windows paths). Characters a shell would interpret stay inside one argument.
    /// </summary>
    public static IReadOnlyList<string> SplitArgs(string? args)
    {
        if (string.IsNullOrWhiteSpace(args))
        {
            return [];
        }

        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        var hasContent = false;
        foreach (var c in args)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
                hasContent = true;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (hasContent)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    hasContent = false;
                }
            }
            else
            {
                current.Append(c);
                hasContent = true;
            }
        }

        if (hasContent)
        {
            result.Add(current.ToString());
        }

        return result;
    }
}
