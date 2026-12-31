using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Coordboard.Client.Config;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents.Claude;

/// <summary>What the board's old free text of arguments holds: what can be taken over, and what can't, with the reason.</summary>
public sealed record ClaudeOldArgs(string Text, IReadOnlyDictionary<string, JsonElement> Offered, IReadOnlyList<ClaudeOptionNote> NotTaken);

/// <summary>One argument of a start and who set it: you, the board or the client.</summary>
public sealed record ClaudePreviewArg(string Text, string From);

/// <summary>What a start will be, with every secret hidden.</summary>
public sealed record ClaudePreview(string Start, string? Program, IReadOnlyList<ClaudePreviewArg> Args, string? Line, JsonNode? Console,
    IReadOnlyList<ClaudeOptionNote> Problems, IReadOnlyList<ClaudeOptionNote> Notes)
{
    /// <summary>CB-3879: the shell <see cref="Line"/> can be pasted into (<see cref="PastedCommand"/>); null without a line.</summary>
    public string? Shell { get; init; }

    /// <summary>The permission mode the console's session is set to right after it opens; null: its own.</summary>
    public string? Mode { get; init; }
}

/// <summary>
/// CB-3616: each agent's own start options for Claude Code on this computer: saved in the client's settings, checked when they are
/// saved and again at every start, shown before a start. Only the signed-in local page changes them; the board and agents can't.
/// </summary>
public sealed class ClaudeOptions(ConfigStore config, ClaudeHelp? help = null)
{
    public const string App = "claude-code";
    private const string Hidden = "•••";

    private readonly ClaudeHelp _help = help ?? new ClaudeHelp();

    // CB-3617: the options each agent's last start of a kind began with.
    private readonly ConcurrentDictionary<(string Handle, ClaudeStartKind Start), string> _startedWith = new();

    /// <summary>
    /// The agent's options for one start; <see cref="ClaudeStartArgs.Error"/> says why it must not start. <paramref name="starts"/>
    /// false: nothing starts with them, so <see cref="ChangedSinceStart"/> goes on comparing with the last real start.
    /// </summary>
    public async Task<ClaudeStartArgs> ForStartAsync(string handle, ClaudeStartKind start, string? boardModel, string? program, CancellationToken ct = default,
        bool starts = true)
    {
        var local = config.Current.Agents.GetValueOrDefault(handle);
        var saved = Saved(local);
        var args = local?.ClaudeOptions is not { Count: > 0 } && local?.ClaudeExtraOptions is not { Count: > 0 }
            ? ClaudeStartArgs.None with { BoardModel = boardModel }
            : await BuildAsync(local.ClaudeOptions, local.ClaudeExtraOptions, start, boardModel, program, ct).ConfigureAwait(false);
        if (starts && args.Error is null) _startedWith[(handle, start)] = saved;
        return args;
    }

    /// <summary>
    /// CB-3617: whether the options were changed since the agent's last start of this kind. False when this client did not see that
    /// start (it was restarted since). Whether that session still goes on is the caller's to know.
    /// </summary>
    public bool ChangedSinceStart(string handle, ClaudeStartKind start) =>
        _startedWith.TryGetValue((handle, start), out var with) && with != Saved(config.Current.Agents.GetValueOrDefault(handle));

    /// <summary>Whether a session that goes on now began before the options were changed.</summary>
    public bool RunsWithOld(AgentHost host, string handle)
    {
        ArgumentNullException.ThrowIfNull(host);
        var console = host.Console?.IsOpen(handle) == true;
        if (console && ChangedSinceStart(handle, ClaudeStartKind.Console)) return true;
        if (host.AttachedFor(handle) is not null) return ChangedSinceStart(handle, ClaudeStartKind.Window);
        // With the console open, a wake runs in its session.
        return !console && host.IsWakeRunning(handle) && ChangedSinceStart(handle, ClaudeStartKind.Run);
    }

    /// <summary>The saved options as one text that is the same for the same options, whatever their order.</summary>
    private static string Saved(AgentLocalConfig? local) => JsonSerializer.Serialize(new
    {
        Options = new SortedDictionary<string, JsonElement>(local?.ClaudeOptions ?? [], StringComparer.Ordinal),
        Extra = new SortedDictionary<string, ClaudeExtraOption>(local?.ClaudeExtraOptions ?? [], StringComparer.Ordinal),
    });

    /// <summary>The same from what is known already, for a report: nothing is started to find out more.</summary>
    public ClaudeStartArgs ForReport(string handle, string? boardModel, string? program)
    {
        var local = config.Current.Agents.GetValueOrDefault(handle);
        return ClaudeStartArgs.Build(local?.ClaudeOptions, local?.ClaudeExtraOptions,
            Context(ClaudeStartKind.Run, boardModel, program, _help.Known(ClaudeStartArgs.RealProgram(program))));
    }

    /// <summary>
    /// CB-3617: the saved options for the board to show, in the list's order. Secrets are hidden, and of the text added to the
    /// instructions the board hears only that there is one.
    /// </summary>
    public IReadOnlyList<StartOptionItem> ForBoard(string handle)
    {
        var local = config.Current.Agents.GetValueOrDefault(handle);
        var order = ClaudeOptionCatalog.Options.Select((o, i) => (o.Name, i)).ToDictionary(x => x.Name, x => x.i, StringComparer.Ordinal);
        return [
            .. (local?.ClaudeOptions ?? []).Where(o => o.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                .Select(o => (Option: ClaudeOptionCatalog.Find(o.Key), o.Key, o.Value))
                .OrderBy(o => o.Option is null ? int.MaxValue : order[o.Option.Name]).ThenBy(o => o.Key, StringComparer.Ordinal)
                .Select(o => new StartOptionItem(o.Option?.Name ?? ClaudeStartArgs.Short(o.Key),
                    o.Option?.Name == "append-system-prompt" ? "…" : Value(o.Key, Text(o.Value)), o.Option?.What)),
            .. (local?.ClaudeExtraOptions ?? []).OrderBy(e => e.Key, StringComparer.Ordinal)
                .Select(e => new StartOptionItem(ClaudeStartArgs.Short(e.Key), e.Value?.Value is { } v ? Value(e.Key, v) : null, null)),
        ];

        // The name and the value travel apart, so a value whose name says that it is a secret is hidden here, all of it.
        static string Value(string name, string value) => ReportRedactor.NamesSecret(name) ? ReportRedactor.Mask : ClaudeStartArgs.Short(value);

        static string Text(JsonElement v) => v.ValueKind == JsonValueKind.Array ? string.Join(", ", v.EnumerateArray().Select(Text))
            : v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText();
    }

    private async Task<ClaudeStartArgs> BuildAsync(IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, ClaudeExtraOption>? extras,
        ClaudeStartKind start, string? boardModel, string? program, CancellationToken ct) =>
        ClaudeStartArgs.Build(options, extras, Context(start, boardModel, program, await HelpAsync(program, ct).ConfigureAwait(false))) with { BoardModel = boardModel };

    private ClaudeStartContext Context(ClaudeStartKind start, string? boardModel, string? program, ClaudeHelpText? text) =>
        new(config.Current, config.FilePath, start, boardModel, program, text);

    /// <summary>What the installed program says about its options (null: it could not say).</summary>
    public Task<ClaudeHelpText?> HelpAsync(string? program, CancellationToken ct = default) => _help.ReadAsync(ClaudeStartArgs.RealProgram(program), ct);

    /// <summary>The program a run or a window of Claude Code starts on this computer; null when it is not installed.</summary>
    public string? Program() =>
        DefaultAdapters.Resolve(config.Current, App).Command is { Length: > 0 } command ? CommandResolver.TryFind(command) : null;

    /// <summary>
    /// Saves the options, all or none. A person confirms an option the client does not know (<paramref name="confirmed"/>); it then
    /// counts for the installed version only.
    /// </summary>
    public async Task<IReadOnlyList<ClaudeOptionNote>> SaveAsync(string handle, IReadOnlyDictionary<string, JsonElement> options,
        IReadOnlyDictionary<string, string?> extras, IReadOnlyCollection<string> confirmed, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(extras);
        ArgumentNullException.ThrowIfNull(confirmed);
        var text = await HelpAsync(Program(), ct).ConfigureAwait(false);
        var before = config.Current.Agents.GetValueOrDefault(handle)?.ClaudeExtraOptions;
        var problems = new List<ClaudeOptionNote>();
        var extra = new Dictionary<string, ClaudeExtraOption>(StringComparer.Ordinal);
        foreach (var (name, value) in extras)
        {
            var kept = before?.GetValueOrDefault(name) is { } old && old.Value == value && old.Version == text?.Version;
            if (ClaudeStartArgs.ExtraProblem(name, value) is { } wrong) problems.Add(new(name, wrong));
            else if (text?.Version is null) problems.Add(new(name, $"{name}: Claude Code's own list of options could not be read, so an option this client doesn't know can't be saved."));
            else if (!text.Options.Contains(name)) problems.Add(new(name, $"{name}: this Claude Code ({text.Version}) doesn't have it."));
            else if (!kept && !confirmed.Contains(name)) problems.Add(new(name, $"{name}: this client doesn't know this option. Confirm that you know what it does."));
            else extra[name] = new ClaudeExtraOption { Value = value, Version = text.Version };
        }

        // Every kind of start is asked: an option may be fine for one and wrong for another.
        var saved = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (written, value) in options.Where(o => o.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)))
        {
            // A name that is refused stays as it was written, so the checks below name it.
            var name = ClaudeStartArgs.Refusal(written, out var option) is null ? option!.Name : written;
            if (!saved.TryAdd(name, value.Clone())) problems.Add(new(name, $"{name}: it is set twice."));
        }

        foreach (var start in new[] { ClaudeStartKind.Run, ClaudeStartKind.Window, ClaudeStartKind.Console })
        {
            var program = start == ClaudeStartKind.Console ? null : Program();
            problems.AddRange(ClaudeStartArgs.Build(saved, null, Context(start, null, program, start == ClaudeStartKind.Console ? null : text)).Problems);
        }

        problems = [.. problems.Distinct()];
        if (problems.Count > 0) return problems;
        config.Update(c =>
        {
            var agent = Entry(c, handle);
            agent.ClaudeOptions = saved.Count == 0 ? null : saved;
            agent.ClaudeExtraOptions = extra.Count == 0 ? null : extra;
        });
        return [];
    }

    /// <summary>
    /// The command of a start from the options given (null: the saved ones), built by the start's own code. What only the run itself
    /// decides (a supervised run, a card that needs a plan first) is said in a note. <paramref name="opener"/> opens the windows, so it
    /// says which conversation one opens on (CB-3881).
    /// </summary>
    public async Task<ClaudePreview> PreviewAsync(AgentHost host, string handle, string start, IReadOnlyDictionary<string, JsonElement>? options,
        IReadOnlyDictionary<string, ClaudeExtraOption>? extras, string? clientExe, AgentWindowOpener opener, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(opener);
        var cfg = config.Current;
        var local = cfg.Agents.GetValueOrDefault(handle);
        var agent = host.Find(handle);
        var kind = start switch { "window" => ClaudeStartKind.Window, "console" => ClaudeStartKind.Console, _ => ClaudeStartKind.Run };
        var program = kind == ClaudeStartKind.Console ? ConsoleProgram(local) : Program();
        var chosen = await BuildAsync(options ?? local?.ClaudeOptions, extras ?? local?.ClaudeExtraOptions, kind, agent?.Model, program, ct).ConfigureAwait(false);
        // CB-3615: the board's last word; a start asks again. CB-4345: same start guidance as a real start.
        // CB-4195: a window's line names files. They are written for it, so that it works when a person pastes it.
        var env = host.LockFor(handle, write: kind == ClaudeStartKind.Window && chosen.Error is null);
        chosen = host.Decided(chosen, agent?.StartMode, env, await host.NoAutoAsync(chosen, program, ct).ConfigureAwait(false)).WithGuidance(kind, program);
        chosen = host.WithOwnersRules(handle, chosen, folder: null, write: false); // CB-4490
        if (chosen.Error is not null) return new(start, null, [], null, null, chosen.Problems, chosen.Notes);
        if (kind == ClaudeStartKind.Console)
        {
            var meta = chosen.Meta is null ? null : JsonNode.Parse(ReportRedactor.RedactKeepLines(chosen.Meta.ToJsonString()));
            return new(start, null, [], null, meta, [], chosen.Notes) { Mode = chosen.Mode };
        }

        IReadOnlyList<string> args;
        var notes = chosen.Notes;
        if (kind == ClaudeStartKind.Window)
        {
            // A work folder that is not there yet is made by the start, not by looking at it.
            var workDir = local?.WorkDir is { Length: > 0 } dir && Directory.Exists(dir) ? dir : null;
            var (conversation, folder) = await opener.ConversationAsync(handle, workDir, ct).ConfigureAwait(false);
            if (ClaudeWindow.Plan(config, handle, folder ?? local?.WorkDir ?? Path.GetTempPath(), conversation, clientExe, out var refusal, chosen) is not { } window)
            {
                return new(start, null, [], null, null, [new("", refusal!)], chosen.Notes);
            }

            args = window.Args;
            try
            {
                window.Write();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                notes = [.. notes, new("", $"This line does not work yet: a file it names could not be written ({e.Message})")];
            }
        }
        else
        {
            var spec = new TemplateAdapter(App, DefaultAdapters.Resolve(cfg, App)).Build(new RunContext(handle, cfg.Project ?? "", agent?.Model,
                agent?.SessionId ?? Guid.Empty, FreshSession: start != "resume", "", local?.WorkDir, Hidden, host.McpUrl, Claude: chosen));
            args = spec.Args;
            notes = [.. notes, new("", "The client can add to a run when it starts: the board's connection for a supervised run, and the refused editing tools for a card that needs a plan first."),
                new("", "This line leaves out the client's lock that refuses a push to main, a deletion and a forced push: the client puts it in the environment of a run, not in the command. An agent you start with this line works without that lock.")];
        }

        var exe = chosen.Program ?? program ?? "claude";
        var own = chosen.Args.ToHashSet(StringComparer.Ordinal);
        var ownAppend = chosen.Args.Any(a => a.StartsWith("--append-system-prompt=", StringComparison.Ordinal));
        // The value behind "--some-key" as an argument of its own is hidden by that name. All is hidden before the line is quoted: a
        // search in the quoted line could take one of its quotes.
        var shown = args.Select((a, i) => new ClaudePreviewArg(
            i > 0 && args[i - 1].StartsWith('-') && args[i - 1].AsSpan().IndexOfAny('=', ' ') < 0 && ReportRedactor.NamesSecret(args[i - 1])
                ? ReportRedactor.Mask : ClaudeStartArgs.Show(a, withText: true),
            own.Contains(a) || (ownAppend && a.StartsWith("--append-system-prompt=", StringComparison.Ordinal))
                ? "you"
                : agent?.Model is { Length: > 0 } && (a == "--model" || (i > 0 && args[i - 1] == "--model")) ? "board" : "client")).ToList();
        return new(start, exe, shown, PastedCommand.Line(exe, [.. shown.Select(a => a.Text)], PastedCommand.Shell), null, [], notes) { Shell = PastedCommand.Shell };
    }

    /// <summary>The Claude Code the console's adapter starts, when the client chose it; null: the adapter's own.</summary>
    internal static string? ConsoleProgram(AgentLocalConfig? local) =>
        AcpProgram(Acp.AcpRegistry.For(App, local?.Acp, local?.AcpEnv).Command);

    /// <summary>The Claude Code an ACP command names in its environment.</summary>
    internal static string? AcpProgram(Acp.AcpAgentCommand? command) =>
        command?.Environment?.FirstOrDefault(e => e.Key.Equals("CLAUDE_CODE_EXECUTABLE", StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>The board's old free text for this agent while a person has not taken it over or thrown it away; else null.</summary>
    public ClaudeOldArgs? OldArgs(string handle, string? text) =>
        string.IsNullOrWhiteSpace(text) || config.Current.Agents.GetValueOrDefault(handle)?.ClaudeOldArgsSettled == Hash(text) ? null : ReadOld(text);

    /// <summary>
    /// Ends the offer of the old text: <paramref name="take"/> adds the options it offers where the person has none of their own yet.
    /// A value that fails the checks ends nothing.
    /// </summary>
    public async Task<IReadOnlyList<ClaudeOptionNote>> SettleOldAsync(string handle, string? text, bool take, CancellationToken ct = default)
    {
        if (OldArgs(handle, text) is not { } old) return [];
        if (take && old.Offered.Count > 0)
        {
            var local = config.Current.Agents.GetValueOrDefault(handle);
            var options = new Dictionary<string, JsonElement>(local?.ClaudeOptions ?? [], StringComparer.Ordinal);
            foreach (var (name, value) in old.Offered) options.TryAdd(name, value);
            var extras = (local?.ClaudeExtraOptions ?? []).ToDictionary(e => e.Key, e => e.Value.Value, StringComparer.Ordinal);
            if (await SaveAsync(handle, options, extras, [], ct).ConfigureAwait(false) is { Count: > 0 } problems) return problems;
        }

        config.Update(c => Entry(c, handle).ClaudeOldArgsSettled = Hash(text!));
        return [];
    }

    /// <summary>The old text cut into words without a shell. Nothing is dropped: what can't be taken over is named with its reason.</summary>
    internal static ClaudeOldArgs ReadOld(string text)
    {
        var offered = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var not = new List<ClaudeOptionNote>();
        var words = AgentStartFallback.SplitArgs(text);
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            if (!word.StartsWith('-') || word.Trim('-').Length == 0)
            {
                not.Add(new(ClaudeStartArgs.Show(word), "It belongs to no option."));
                continue;
            }

            var at = word.IndexOf('=', StringComparison.Ordinal);
            var name = (at > 0 ? word[..at] : word).TrimStart('-');
            var values = at > 0 ? [word[(at + 1)..]] : new List<string>();
            var refusal = ClaudeStartArgs.Refusal(name, out var option);
            var off = option is not null && ClaudeOptionCatalog.IsNegative(option, name); // the word itself says "off" here
            if (off) refusal = null;
            var flag = option is { Group: ClaudeOptionGroup.Free, Kind: ClaudeOptionKind.Flag };
            // A list takes every word up to the next option, any other option one.
            while (!flag && at <= 0 && i + 1 < words.Count && !words[i + 1].StartsWith('-') && (values.Count == 0 || option?.Kind == ClaudeOptionKind.List))
            {
                values.Add(words[++i]);
            }

            if (refusal is null && offered.ContainsKey(option!.Name)) refusal = "It is given twice.";
            if (refusal is null && !flag && values.Count == 0) refusal = "Its value is missing.";
            if (refusal is not null)
            {
                not.Add(new(ClaudeStartArgs.Show(string.Join(' ', [at > 0 ? word : "--" + name, .. at > 0 ? [] : values])), refusal));
                continue;
            }

            offered[option!.Name] = option.Kind switch
            {
                ClaudeOptionKind.Flag => JsonSerializer.SerializeToElement(!off),
                ClaudeOptionKind.List => JsonSerializer.SerializeToElement(values.SelectMany(v => option.Repeat ? [v] : Parts(v)).ToArray()),
                ClaudeOptionKind.Number when decimal.TryParse(values[0], System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var n) =>
                    JsonSerializer.SerializeToElement(n),
                _ => JsonSerializer.SerializeToElement(values[0]),
            };
        }

        return new(ReportRedactor.RedactKeepLines(text), offered, not);
    }

    /// <summary>"Read,Bash(git push *) Edit" as its rules: a comma or a space inside brackets belongs to the rule.</summary>
    private static List<string> Parts(string value)
    {
        var parts = new List<string>();
        var depth = 0;
        var part = new StringBuilder();
        foreach (var c in value + ",")
        {
            if (depth == 0 && c is ',' or ' ')
            {
                if (part.Length > 0) parts.Add(part.ToString());
                part.Clear();
                continue;
            }

            depth += c switch { '(' => 1, ')' => -1, _ => 0 };
            part.Append(c);
        }

        if (part.Length > 0) parts.Add(part.ToString().TrimEnd(',')); // a bracket that never closed
        return parts;
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static AgentLocalConfig Entry(ClientConfig c, string handle)
    {
        if (!c.Agents.TryGetValue(handle, out var agent)) c.Agents[handle] = agent = new AgentLocalConfig();
        return agent;
    }
}
