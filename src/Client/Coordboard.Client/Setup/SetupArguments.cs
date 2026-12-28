namespace Coordboard.Client.Setup;

/// <summary>
/// CB-2610: the options of <c>coordboard-client setup</c>, checked before anything starts or is saved, so that a mistyped
/// one is refused by its name instead of being ignored.
/// </summary>
public static class SetupArguments
{
    /// <summary>The public guide every outcome of setup names (the page of CB-1575, no sign-in needed).</summary>
    public const string Docs = "https://coordboard.com/setup-guide";

    /// <summary>Takes an agent that another computer has: the terminal's word for <see cref="AgentSetupRequest.HomeExisting"/>.</summary>
    public const string Move = "--move";

    private static readonly string[] WithValue = ["--server", "--project", "--port", "--app", "--folder", "--handle", "--config"];
    private static readonly string[] Flags = ["--yes", Move, ConnectWays.CodeOption];

    /// <summary>What is wrong with <paramref name="args"/> in one line, or null when setup knows them all.</summary>
    public static string? Problem(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (Flags.Contains(arg, StringComparer.Ordinal))
            {
                continue;
            }

            if (WithValue.Contains(arg, StringComparer.Ordinal))
            {
                if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    return $"{arg} needs a value.";
                }

                if (ValueProblem(arg, args[i + 1]) is { } wrong)
                {
                    return wrong;
                }

                i++;
                continue;
            }

            var known = WithValue.Concat(Flags).ToList();
            return $"Unknown option '{arg}'.{Hint(arg, known)} setup knows {string.Join(", ", known)}.";
        }

        return null;
    }

    /// <summary>A value setup could never use is refused here, not by a question that nobody may be there to answer.</summary>
    private static string? ValueProblem(string option, string value) => option switch
    {
        "--server" when !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") =>
            $"--server must be the board's http(s) address, e.g. https://board.example.com (got '{value}').",
        "--project" when ProjectKey.Problem(value) is { } problem => $"--project: {problem}",
        "--app" when AgentApps.Find(value) is null => $"--app must be one of: {string.Join(", ", AgentApps.Known.Select(a => a.Key))} (got '{value}').",
        "--folder" when !Path.IsPathFullyQualified(value) => $"--folder must be a full path, e.g. {Path.GetFullPath(value)} (got '{value}').",
        _ => null,
    };

    private static string Hint(string arg, List<string> known)
    {
        if (arg.Split('=', 2) is [var name, var value] && WithValue.Contains(name, StringComparer.Ordinal))
        {
            return $" Write it with a space: {name} {value}.";
        }

        var nearest = known.MinBy(k => Distance(arg, k))!;
        return Distance(arg, nearest) <= 2 ? $" Did you mean {nearest}?" : "";
    }

    /// <summary>The number of letters to add, drop or change to get from one word to the other (Levenshtein).</summary>
    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }

        return row[b.Length];
    }
}
