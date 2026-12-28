using System.Collections.Frozen;

namespace Coordboard.Client.Agents.Claude;

/// <summary>The kinds of start an option works for.</summary>
[Flags]
public enum ClaudeStartKind
{
    None = 0,

    /// <summary>A run without a window.</summary>
    Run = 1,

    /// <summary>Claude Code in a window of its own.</summary>
    Window = 2,

    /// <summary>The console over ACP (claude-agent-acp).</summary>
    Console = 4,
}

public enum ClaudeOptionGroup
{
    /// <summary>A person may choose it.</summary>
    Free,

    /// <summary>The client sets it, or its way of running an agent rules it out.</summary>
    Client,

    /// <summary>It skips or widens the permission checks: named, and refused.</summary>
    Permissions,
}

public enum ClaudeOptionKind
{
    /// <summary>true: the option is given; false: it is not (with a <see cref="ClaudeOption.Negative"/>: that one is).</summary>
    Flag,
    Text,
    Choice,
    Number,
    List,
}

/// <summary>CB-3616: one start option of Claude Code, as the client knows it.</summary>
/// <param name="Name">The option without its dashes.</param>
/// <param name="Group">Who may choose it.</param>
/// <param name="Kind">What its value looks like.</param>
/// <param name="What">What it does, in a sentence for a person.</param>
/// <param name="Example">An example of its value.</param>
/// <param name="Starts">The kinds of start that take it.</param>
/// <param name="Reason">Why it can't be chosen (not <see cref="ClaudeOptionGroup.Free"/>).</param>
/// <param name="Choices">The values a <see cref="ClaudeOptionKind.Choice"/> takes.</param>
/// <param name="OtherNames">Its other spellings and its short form, without dashes.</param>
/// <param name="Negative">The option that says the opposite.</param>
/// <param name="Limits">It limits the agent: where the installed Claude Code lacks it, the agent does not start.</param>
/// <param name="Repeat">Each value of the list is given with its own option, so a comma in a value stays in it.</param>
public sealed record ClaudeOption(
    string Name,
    ClaudeOptionGroup Group,
    ClaudeOptionKind Kind,
    string What,
    string? Example = null,
    ClaudeStartKind Starts = ClaudeStartKind.None,
    string? Reason = null,
    IReadOnlyList<string>? Choices = null,
    IReadOnlyList<string>? OtherNames = null,
    string? Negative = null,
    bool Limits = false,
    bool Repeat = false);

/// <summary>
/// CB-3616: Claude Code's start options in three groups: a person may choose it, the client sets it, or it skips the permission
/// checks (refused here; CB-3615 decides about those). Written from <c>claude --help</c> of 2.1.348 and tried with it.
/// </summary>
public static class ClaudeOptionCatalog
{
    private const ClaudeStartKind Cli = ClaudeStartKind.Run | ClaudeStartKind.Window;
    private const ClaudeStartKind All = Cli | ClaudeStartKind.Console;

    private const string ReadsOutput = "The client reads the run's output in one fixed form.";
    private const string ChoosesConversation = "The client chooses the conversation.";
    private const string AsksOnBoard = "Questions go to the board's Approvals page.";
    private const string OutOfSight = "Claude would run where the client can't see or stop it, or in another folder.";
    private const string OwnInstructions = "It would replace the agent's instructions, load a file the client can't check, or change how its messages arrive.";
    private const string NoStart = "It does not start an agent.";
    private const string SkipsChecks = "It switches the permission checks off.";
    private const string LeavesOutRules = "It can leave out settings files or hooks, and with them the refusals the client wrote.";
    private const string ForeignCode = "It loads foreign code with hooks and tools.";

    public static IReadOnlyList<ClaudeOption> Options { get; } =
    [
        Free("model", ClaudeOptionKind.Text, "The model Claude uses. The model set on the board wins.", "opus", All),
        Free("effort", ClaudeOptionKind.Choice, "How hard Claude thinks.", "high", All) with { Choices = ["low", "medium", "high", "xhigh", "max"] },
        Free("fallback-model", ClaudeOptionKind.List, "Models to use when the first one is busy.", "sonnet, haiku", All),
        Free("name", ClaudeOptionKind.Text, "The name shown for the conversation.", "Reviews", All) with { OtherNames = ["n"] },
        Free("add-dir", ClaudeOptionKind.List, "One more folder the agent may read and write in.", @"D:\Repos\docs", All) with { Repeat = true },
        Free("append-system-prompt", ClaudeOptionKind.Text, "Text added to Claude's instructions. It counts from the next new conversation.", "Answer in short sentences.", All),
        Free("autocompact", ClaudeOptionKind.Text, "The size at which Claude shortens the conversation: auto, or a number of tokens from 100000.", "200000", All),
        Free("disallowedTools", ClaudeOptionKind.List, "Tools Claude may not use.", "WebFetch, Bash(git push *)", All) with { OtherNames = ["disallowed-tools"], Limits = true },
        Free("allowedTools", ClaudeOptionKind.List, "Tools Claude uses without asking. Only reading and searching tools, one named web address or one named MCP tool.",
            "Read, Grep, WebFetch(domain:example.com)", All) with { OtherNames = ["allowed-tools"] },
        Free("tools", ClaudeOptionKind.List, "The only built-in tools Claude gets.", "Read, Grep, Glob", All) with { Limits = true },
        Free("max-budget-usd", ClaudeOptionKind.Number, "The most money one run may cost, in US dollars.", "5", ClaudeStartKind.Run | ClaudeStartKind.Console) with { Limits = true },
        Free("agent", ClaudeOptionKind.Text, "Which of your prepared agents answers.", "reviewer", All),
        Free("betas", ClaudeOptionKind.List, "Test features of the API.", "context-1m-2025-08-07", All) with { Repeat = true },
        Free("chrome", ClaudeOptionKind.Flag, "Claude in Chrome on or off.", "true", Cli) with { Negative = "no-chrome" },
        Free("disable-slash-commands", ClaudeOptionKind.Flag, "No skills and no slash commands.", "true", All),
        Free("exclude-dynamic-system-prompt-sections", ClaudeOptionKind.Flag, "Makes better use of the prompt cache.", "true", All),
        Free("ide", ClaudeOptionKind.Flag, "Connects to the open code editor.", "true", ClaudeStartKind.Window),
        Free("ax-screen-reader", ClaudeOptionKind.Flag, "Output a screen reader can read.", "true", ClaudeStartKind.Window),
        Free("debug-file", ClaudeOptionKind.Text, "Writes a log for finding faults into the client's log folder.", "claude-debug.log", All),
        Free("strict-mcp-config", ClaudeOptionKind.Flag, "Only the board's tools, no other MCP servers.", "true", All) with { Limits = true },
        Free("permission-mode", ClaudeOptionKind.Choice, "How Claude asks before it does something. With plan, a run without a window can't use the board's tools. The console gets it when it opens; it has no dontAsk, so with dontAsk it does not open.", "manual", All) with { Choices = ["plan", "manual", "dontAsk"], Limits = true },

        Client(ReadsOutput, "print", "p"), Client(ReadsOutput, "output-format"), Client(ReadsOutput, "input-format"), Client(ReadsOutput, "verbose"),
        Client(ReadsOutput, "replay-user-messages"), Client(ReadsOutput, "include-partial-messages"), Client(ReadsOutput, "include-hook-events"),
        Client(ReadsOutput, "forward-subagent-text"), Client(ReadsOutput, "json-schema"), Client(ReadsOutput, "debug", "d"),
        Client("A window with it ends at once (tried with 2.1.348), and in a run nobody would read its suggestions.", "prompt-suggestions"),
        Client(ChoosesConversation, "resume", "r"), Client(ChoosesConversation, "continue", "c"), Client(ChoosesConversation, "session-id"),
        Client(ChoosesConversation, "fork-session"), Client(ChoosesConversation, "from-pr"), Client(ChoosesConversation, "teleport"),
        Client(ChoosesConversation, "allow-account-switch"), Client(ChoosesConversation, "no-session-persistence", "session-persistence"),
        Client(AsksOnBoard, "permission-prompt-tool"), Client(AsksOnBoard, "permission-prompts"),
        Client("It connects the agent to the board. Another one could start programs of its own.", "mcp-config"),
        Client(OutOfSight, "background", "bg"), Client(OutOfSight, "cloud"), Client(OutOfSight, "desktop"), Client(OutOfSight, "environment"),
        Client(OutOfSight, "remote-control"), Client(OutOfSight, "remote-control-session-name-prefix"), Client(OutOfSight, "tmux"),
        Client(OutOfSight, "worktree", "w"),
        Client(OwnInstructions, "file"), Client(OwnInstructions, "brief"), Client(OwnInstructions, "system-prompt"),
        Client(OwnInstructions, "system-prompt-file"), Client(OwnInstructions, "append-system-prompt-file"), Client(OwnInstructions, "system-prompt-snapshot"),
        Client(NoStart, "help", "h"), Client(NoStart, "version", "v"),

        Permissions(SkipsChecks, "dangerously-skip-permissions"), Permissions(SkipsChecks, "allow-dangerously-skip-permissions"),
        Permissions("It can switch the permission checks off, add allow rules and start programs through hooks.", "settings"),
        Permissions(LeavesOutRules, "setting-sources"), Permissions(LeavesOutRules, "bare"), Permissions(LeavesOutRules, "safe-mode"),
        Permissions(LeavesOutRules, "restricted"),
        Permissions(ForeignCode, "plugin-dir"), Permissions(ForeignCode, "plugin-url"),
        Permissions("It can define helpers with a permission mode of their own.", "agents"),
    ];

    // By every spelling, without dashes and case, so "Allowed-Tools", "allowed_tools" and "allowedTools" are one option.
    private static readonly FrozenDictionary<string, ClaudeOption> ByName = Options
        .SelectMany(o => new[] { o.Name, o.Negative }.Concat(o.OtherNames ?? []).Where(n => n is not null).Select(n => (Key: Fold(n!), Option: o)))
        .DistinctBy(x => x.Key)
        .ToFrozenDictionary(x => x.Key, x => x.Option, StringComparer.Ordinal);

    /// <summary>The option <paramref name="name"/> stands for, however it is written; null when the client does not know it.</summary>
    public static ClaudeOption? Find(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return ByName.GetValueOrDefault(Fold(name));
    }

    /// <summary>The same, also for the <c>no-</c> form of a known option, which the client does not offer.</summary>
    public static ClaudeOption? FindRelated(string name) =>
        Find(name) ?? (Fold(name) is ['n', 'o', .. var rest] ? ByName.GetValueOrDefault(rest) : null);

    /// <summary>Whether <paramref name="name"/> is the switched-off form of <paramref name="option"/> (<c>no-chrome</c>).</summary>
    public static bool IsNegative(ClaudeOption option, string name) => option.Negative is { } no && Fold(no) == Fold(name);

    private static string Fold(string name) => new([.. name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    private static ClaudeOption Free(string name, ClaudeOptionKind kind, string what, string example, ClaudeStartKind starts) =>
        new(name, ClaudeOptionGroup.Free, kind, what, example, starts);

    private static ClaudeOption Client(string reason, string name, params string[] otherNames) =>
        new(name, ClaudeOptionGroup.Client, ClaudeOptionKind.Text, "Set by the client.", Reason: reason, OtherNames: otherNames);

    private static ClaudeOption Permissions(string reason, string name) =>
        new(name, ClaudeOptionGroup.Permissions, ClaudeOptionKind.Text, "Not available here.", Reason: reason);
}
