using System.Text.RegularExpressions;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-721 slice 2: the ask-a-connected-agent loop. When the launcher gives up starting an agent and no run recipe
/// (board or learned) can start it, the client posts one message to a connected agent that may help — the project's
/// monitor / scrum-master role, else the PM — saying what it tried, the exact error and the machine, and asking how
/// to run the agent. The answer is a run recipe the client tries once. Pure logic: posting, reading the thread and
/// starting the process stay with <see cref="AgentHost"/> and <see cref="KiloSessionManager"/>.
/// </summary>
public static class AgentStartAsk
{
    /// <summary>CB-721 guard rail: at most one ask per agent per hour.</summary>
    public static readonly TimeSpan AskInterval = TimeSpan.FromHours(1);

    private static readonly Regex MessageNumber = new(@"#(\d+)", RegexOptions.Compiled);
    private static readonly Regex ThreadLine = new(@"^#(\d+)\s+(\S+)\s+->\s+(.+?):\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex ThreadEntry = new(@"^#\d+\s.*\s->\s", RegexOptions.Compiled);
    private static readonly Regex ThreadHead = new(@"^Thread #\d+ \((\d+) messages\)$", RegexOptions.Compiled);
    private static readonly Regex Sponsor = new(@";\s*sponsor\s+([^;]+)", RegexOptions.Compiled);
    private static readonly Regex AgentsLine = new(@"^(\S+)\s+\[(\w+)[^\]]*\][^\n]*?; roles ([^;]*)", RegexOptions.Compiled);

    /// <summary>
    /// CB-721 rework round 3: one participant of the project as the board lists it (the <c>agents</c> tool): every
    /// agent of every device and every person, with their kind and roles. The client's own agent list holds only
    /// the agents homed on this device, so who may answer an ask is decided from this list, never from that one.
    /// CB-4169: also the name the board shows and, for an agent, the name of its sponsor (the person who answers for it).
    /// </summary>
    public sealed record BoardParticipant(string Handle, bool IsPerson, IReadOnlyList<string> Roles, string? Sponsor = null, string? Name = null);

    /// <summary>
    /// CB-721 rework round 3: reads the board's <c>agents</c> answer, one participant per line:
    /// <c>handle [human|agent, ...] state: name; roles a, b; ...</c> (<c>roles -</c> is none). Lines that do not
    /// match are skipped, so an unreadable answer gives an empty list and no reply is trusted. CB-4169: so is a line with
    /// "; roles " twice: the first one may be part of a name somebody chose.
    /// </summary>
    public static IReadOnlyList<BoardParticipant> ParseParticipants(string? agentsText)
    {
        var list = new List<BoardParticipant>();
        foreach (var line in (agentsText ?? "").Split('\n'))
        {
            var match = AgentsLine.Match(line.Trim());
            if (!match.Success || line.Split("; roles ").Length != 2)
            {
                continue;
            }

            var head = line[..line.IndexOf("; roles ", StringComparison.Ordinal)];
            var name = head.LastIndexOf(": ", StringComparison.Ordinal) is var at and >= 0 ? head[(at + 2)..].Trim() : null;
            var sponsor = Sponsor.Match(line) is { Success: true } s ? s.Groups[1].Value.Trim() : null;

            var roles = match.Groups[3].Value.Trim() is "-" or ""
                ? []
                : match.Groups[3].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            list.Add(new BoardParticipant(match.Groups[1].Value,
                string.Equals(match.Groups[2].Value, "human", StringComparison.OrdinalIgnoreCase), roles, sponsor, name));
        }

        return list;
    }

    /// <summary>
    /// Who the ask goes to: the scrum-master role (the monitor holds it) when any agent of the project holds it (the
    /// board's list, CB-721 rework round 3), else the project manager. The board delivers a role post to one
    /// available holder. CB-4169: never to <paramref name="self"/>, the agent it goes out as: when that one alone holds the
    /// roles, the board would refuse the post, so it goes to the agent's sponsor, else to every person of the project.
    /// </summary>
    public static string PickRecipient(IEnumerable<BoardParticipant> participants, string self)
    {
        ArgumentNullException.ThrowIfNull(participants);
        ArgumentException.ThrowIfNullOrWhiteSpace(self);
        var all = participants.ToList();
        var others = all.Where(p => !IsSame(p.Handle, self)).ToList();
        if (others.Exists(p => !p.IsPerson && Holds(p, "scrum_master")))
        {
            return "role:scrum_master";
        }

        var people = others.Where(p => p.IsPerson).ToList();
        if (people.Count == 0 || others.Exists(p => Holds(p, "project_manager")))
        {
            return "role:project_manager";
        }

        var sponsor = all.Find(p => IsSame(p.Handle, self))?.Sponsor;
        var named = sponsor is null ? [] : people.Where(p => IsSame(p.Name, sponsor)).ToList();
        return string.Join(", ", (named.Count == 1 ? named : people).Select(p => p.Handle));
    }

    private static bool IsSame(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool Holds(BoardParticipant p, string role) => p.Roles.Any(r => IsSame(r, role));

    /// <summary>Composes the ask: the agent, the machine, what was tried, the exact error, and how to answer.</summary>
    public static (string Title, string Body) BuildAsk(string handle, string machine, string tried, string error,
        string expectedCommand)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        ArgumentException.ThrowIfNullOrWhiteSpace(machine);
        ArgumentException.ThrowIfNullOrWhiteSpace(tried);
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        return ($"How to run {handle}? The client cannot start it",
            $"""
            The client on {machine} cannot start {handle}: {tried}. The exact error is: {error}.

            How should it run {handle}? Reply in this thread with the run recipe:
            command: <the {expectedCommand} command or its full path, e.g. {expectedCommand}>

            A full path counts only when a person answers: it decides what runs on that computer. An agent can name the command alone, or ask a person to answer here. The client runs the command as `serve` on its own port, so no arguments are needed. It tries a recipe once and says here how it went. If the person who answers for that computer sets the run recipe on the agent's page instead, the client picks it up on its own.
            """);
    }

    /// <summary>True when the client may ask about this agent now: never asked, or the last ask is an hour old.</summary>
    public static bool ShouldAsk(DateTimeOffset? lastAskedAt, DateTimeOffset now) =>
        lastAskedAt is null || now - lastAskedAt.Value >= AskInterval;

    /// <summary>
    /// CB-721 rework round 2: the subcommand a reply recipe's args must start with. The client starts Kilo with
    /// <c>kilo serve</c> itself, so a reply may only supply serve arguments — never another subcommand (no install,
    /// no attach, nothing else the CLI could do on this device).
    /// </summary>
    public const string ReplyArgsSubcommand = "serve";

    /// <summary>
    /// CB-721 rework round 3: whether a reply's sender may supply the run recipe, decided from the board's list of
    /// the project's participants (<see cref="ParseParticipants"/>), not from the agents homed on this device.
    /// Trusted: a person, a holder of the role the ask was posted to (<paramref name="askedRole"/>), or a project
    /// manager. Not trusted: any other agent (on this device or another), and a sender the board does not list.
    /// A null list (the board could not be read) trusts no one. Null <paramref name="askedRole"/> is an ask posted
    /// before the recipient was recorded: only a project manager or a person is trusted then.
    /// </summary>
    public static bool IsTrustedReplySender(string sender, string? askedRole, IReadOnlyList<BoardParticipant>? participants)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sender);
        var known = participants?.FirstOrDefault(p => string.Equals(p.Handle, sender, StringComparison.OrdinalIgnoreCase));
        if (known is null)
        {
            return false; // the board does not list the sender (or could not be read): trust no one.
        }

        if (known.IsPerson)
        {
            return true;
        }

        return known.Roles.Any(r =>
            (askedRole is not null && string.Equals(r, askedRole, StringComparison.OrdinalIgnoreCase))
            || string.Equals(r, "project_manager", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// CB-4169: why the command of a trusted sender's reply can't be used, or null. A full path decides what runs on this
    /// computer, which on the board only a person may set (the run recipe, CB-1463): an agent, also the asked one, can name
    /// only the command, which is then looked up on this computer's own PATH.
    /// </summary>
    public static string? CheckReplyCommand(string command, string sender, IReadOnlyList<BoardParticipant>? participants)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(sender);
        return command.IndexOfAny(['/', '\\', ':']) < 0 || participants?.Any(p => p.IsPerson && IsSame(p.Handle, sender)) == true
            ? null
            : $"{sender} is an agent, and a path ({command}) counts only from a person";
    }

    /// <summary>
    /// CB-721 rework round 2: whether a reply's args are acceptable. The args must carry no shell characters and
    /// must start with the serve subcommand (or be empty): anything else is not a way to run the agent and the
    /// reply is rejected. CB-721 rework round 3: accepted args are still never run: the client always starts the
    /// recipe's command as <c>serve --port &lt;its own port&gt;</c>.
    /// </summary>
    public static (bool Valid, string? Reason) ValidateReplyArgs(string? args)
    {
        if (AgentStartFallback.HasShellCharacters(args))
        {
            return (false, "the reply's args contain shell characters");
        }

        var first = AgentStartFallback.SplitArgs(args).FirstOrDefault();
        if (first is not null && !string.Equals(first, ReplyArgsSubcommand, StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"the reply's args must start with the {ReplyArgsSubcommand} subcommand, not '{first}'");
        }

        return (true, null);
    }

    /// <summary>
    /// Reads a run recipe out of a reply: a <c>command:</c> line and an optional <c>args:</c> line. The command is
    /// returned raw: the caller validates it with <see cref="AgentStartFallback.ResolveRecipe(string?, string?, string, string, IReadOnlyCollection{string}?)"/>
    /// (no shell characters, installed on this device, the agent's own app CLI) and the args with
    /// <see cref="ValidateReplyArgs"/> (no shell characters, only the serve subcommand) before trying it — and
    /// only takes a reply from a trusted sender (see <see cref="IsTrustedReplySender"/>).
    /// </summary>
    public static (string? Command, string? Args, string? Reason) ParseReply(string? body, string expectedCommand)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedCommand);
        string? command = null;
        string? args = null;
        foreach (var line in (body ?? "").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("command:", StringComparison.OrdinalIgnoreCase) && command is null)
            {
                command = trimmed["command:".Length..].Trim();
            }
            else if (trimmed.StartsWith("args:", StringComparison.OrdinalIgnoreCase) && args is null)
            {
                args = trimmed["args:".Length..].Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(command))
        {
            return (null, null, "the reply has no run recipe (no command: line)");
        }

        return (command, args ?? "", null);
    }

    /// <summary>Best effort: the posted ask's message number out of the board_post answer (e.g. "posted #12345 ...").</summary>
    public static long? TryParseMessageNumber(string? boardPostResult)
    {
        if (string.IsNullOrWhiteSpace(boardPostResult))
        {
            return null;
        }

        var match = MessageNumber.Match(boardPostResult);
        return match.Success && long.TryParse(match.Groups[1].Value, out var number) ? number : null;
    }

    /// <summary>
    /// The replies in a <c>board_thread</c> text after the ask itself, in order: (message number, sender, body).
    /// A message body may run over several lines. CB-4169: the board marks each line after the first with "| " (CB-3057), so
    /// only marked lines belong to the message above them, and what somebody writes in a message can't pass for a reply of
    /// somebody else. A board from before the marks shows a body's lines bare: when the thread then has more or fewer entries
    /// than its head says, no reply counts.
    /// </summary>
    public static IReadOnlyList<(long Number, string Sender, string Body)> FindReplies(string? threadText, long askNumber)
    {
        var replies = new List<(long, string, string)>();
        if (string.IsNullOrWhiteSpace(threadText))
        {
            return replies;
        }

        int? said = null;
        var entries = 0;
        var inReply = false;
        // A CRLF thread (a Windows checkout or a reply typed on Windows) must not leave '\r' in reply bodies.
        foreach (var line in threadText.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (said is null && entries == 0 && ThreadHead.Match(line) is { Success: true } head)
            {
                said = int.TryParse(head.Groups[1].Value, out var count) ? count : null;
                continue;
            }

            if (inReply && line.StartsWith('|'))
            {
                var last = replies[^1];
                replies[^1] = (last.Item1, last.Item2, last.Item3 + "\n" + (line.StartsWith("| ", StringComparison.Ordinal) ? line[2..] : line[1..]));
                continue;
            }

            inReply = false; // any other line ends the message above it, also one that is no message ("Closed by ...")
            if (ThreadEntry.IsMatch(line))
            {
                entries++;
            }

            var match = ThreadLine.Match(line);
            if (match.Success)
            {
                if (!long.TryParse(match.Groups[1].Value, out var number) || number == askNumber)
                {
                    continue;
                }

                var rest = match.Groups[4].Value;
                var body = rest.Contains(" | ", StringComparison.Ordinal)
                    ? rest[(rest.IndexOf(" | ", StringComparison.Ordinal) + 3)..]
                    : rest;
                replies.Add((number, match.Groups[2].Value, body));
                inReply = true;
            }
        }

        return said == entries ? replies : [];
    }
}
