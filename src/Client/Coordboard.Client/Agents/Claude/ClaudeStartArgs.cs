using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Coordboard.Client.Config;

namespace Coordboard.Client.Agents.Claude;

/// <summary>An option the client does not know: its value (null: none) and the Claude Code version a person confirmed it for.</summary>
public sealed class ClaudeExtraOption
{
    public string? Value { get; set; }

    public string? Version { get; set; }
}

/// <summary>What is wrong with an option, or why it was left out.</summary>
public sealed record ClaudeOptionNote(string Option, string Message);

/// <summary>Everything the checks need besides the options themselves.</summary>
/// <param name="Config">The client's settings (the folders agents may work in).</param>
/// <param name="ConfigFile">The settings file, whose folder no agent gets.</param>
/// <param name="Start">The kind of start.</param>
/// <param name="BoardModel">The model the board set for the agent; it wins.</param>
/// <param name="Program">The full path of the program that will run; null when it is not known.</param>
/// <param name="Help">What that program says about its options; null when it could not say.</param>
public sealed record ClaudeStartContext(ClientConfig Config, string? ConfigFile, ClaudeStartKind Start, string? BoardModel = null, string? Program = null, ClaudeHelpText? Help = null);

/// <summary>
/// CB-3616: an agent's chosen options, checked and turned into what one kind of start takes. The one place that does it, so a run
/// without a window, a window, the console and the preview can't drift apart. Every option is one argument
/// (<c>--name=value</c>): Claude Code reads a value that looks like an option as a value then, and a list never swallows the next one.
/// </summary>
/// <param name="Args">The arguments of <c>claude</c>; empty for the console.</param>
/// <param name="Meta">The console's <c>_meta</c> of session/new and session/load; null when there is nothing to say.</param>
/// <param name="Program">The program to start instead of a <c>claude.cmd</c>, which would read the arguments a second time.</param>
/// <param name="StrictMcp">Only servers given on the command line count, so the board's has to be given there.</param>
/// <param name="Problems">Why the agent must not start.</param>
/// <param name="Notes">What was left out, and why.</param>
public sealed partial record ClaudeStartArgs(
    IReadOnlyList<string> Args,
    JsonObject? Meta,
    string? Program,
    bool StrictMcp,
    IReadOnlyList<ClaudeOptionNote> Problems,
    IReadOnlyList<ClaudeOptionNote> Notes)
{
    public const int MaxLength = 8000;

    /// <summary>The console's permission mode (ACP's name for it), set right after its session opens; null: nobody chose one.</summary>
    public string? Mode { get; init; }

    /// <summary>CB-3615: the start asks nothing: a person chose bypass mode for this agent on this computer.</summary>
    public bool Bypass { get; init; }

    /// <summary>CB-4402: the start is in Auto mode, with <see cref="AutoMode.Settings"/>: a question of the agent is refused, not asked.</summary>
    public bool Auto { get; init; }

    /// <summary>CB-4490: the owner's allowed commands (<see cref="GivenRules"/>), when Claude Code would ignore the folder's own file.</summary>
    public JsonObject? Rules { get; init; }

    /// <summary>CB-4490: the file a run gets <see cref="StartSettings"/> in: too long for a command line, and a claude.cmd would break its quotes.</summary>
    public string? RulesFile { get; init; }

    /// <summary>CB-3615: the permission mode on the command line; null: not decided yet (<see cref="WithMode"/>).</summary>
    public string? PermissionMode { get; init; }

    /// <summary>CB-3615: a person chose the permission mode among this agent's own start options.</summary>
    public bool ModeChosen { get; init; }

    /// <summary>CB-3615: what the agent's environment gets: the second lock inside git (<see cref="GitLock"/>).</summary>
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();

    /// <summary>CB-4311: the model the board set for the agent, for a window's command line (a run's adapter adds it itself); null: none.</summary>
    public string? BoardModel { get; init; }

    /// <summary>CB-4345: the client's short work guidance appended to the start (run, window, console); null when not applied.</summary>
    public string? StartGuidance { get; init; }

    /// <summary>CB-4345: join user <c>--append-system-prompt</c> and <see cref="StartGuidance"/> with a space (no line break) for batch wrappers and window command lines.</summary>
    public bool SingleLineGuidance { get; init; }

    public static ClaudeStartArgs None { get; } = new([], null, null, false, [], []);

    /// <summary>The problems in one sentence each; null when the agent may start.</summary>
    public string? Error => Problems.Count == 0 ? null : string.Join(' ', Problems.Select(p => p.Message));

    public static ClaudeStartArgs Build(
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, ClaudeExtraOption>? extras, ClaudeStartContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (options is not { Count: > 0 } && extras is not { Count: > 0 }) return None;

        var problems = new List<ClaudeOptionNote>();
        var notes = new List<ClaudeOptionNote>();
        var chosen = new Dictionary<ClaudeOption, IReadOnlyList<string>>();
        foreach (var (name, value) in options ?? new Dictionary<string, JsonElement>())
        {
            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            if (Refusal(name, out var option) is { } refusal)
            {
                problems.Add(new(name, refusal));
            }
            else if (chosen.ContainsKey(option!))
            {
                problems.Add(new(option!.Name, $"{option.Name}: it is set twice."));
            }
            else if (Values(option!, value, ctx, out var values) is { } wrong)
            {
                problems.Add(new(option!.Name, $"{option.Name}: {wrong}"));
            }
            else
            {
                chosen[option!] = values;
            }
        }

        var confirmed = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, extra) in extras ?? new Dictionary<string, ClaudeExtraOption>())
        {
            if (ExtraProblem(name, extra?.Value) is { } wrong)
            {
                problems.Add(new(name, wrong));
            }
            else if (ctx.Help is null || !ctx.Help.Options.Contains(name))
            {
                notes.Add(new(name, $"{name}: left out, because {(ctx.Help is null ? "Claude Code's own list of options could not be read" : $"{Installed(ctx.Help)} doesn't have it")}."));
            }
            else if (extra!.Version is null || extra.Version != ctx.Help.Version)
            {
                notes.Add(new(name, $"{name}: left out, because it was not confirmed for {Installed(ctx.Help)}. Confirm it again on the client's page."));
            }
            else
            {
                confirmed[name] = extra.Value;
            }
        }

        var real = RealProgram(ctx.Program);
        var batch = OperatingSystem.IsWindows() && ctx.Start != ClaudeStartKind.Console && IsBatch(real);
        var args = new List<string>();
        var console = new JsonObject();
        var extraArgs = new JsonObject();
        string? added = null;
        string? mode = null;
        foreach (var option in ClaudeOptionCatalog.Options.Where(chosen.ContainsKey))
        {
            var values = chosen[option];
            if (option.Kind == ClaudeOptionKind.Flag && values[0] == "false" && option.Negative is null) continue;
            if (!option.Starts.HasFlag(ctx.Start))
            {
                notes.Add(new(option.Name, $"{option.Name}: it has no effect in {Words(ctx.Start)}."));
                continue;
            }

            if (option.Name == "model" && !string.IsNullOrWhiteSpace(ctx.BoardModel))
            {
                notes.Add(new(option.Name, $"model: the model set on the board ({ctx.BoardModel}) wins."));
                continue;
            }

            var written = option.Kind == ClaudeOptionKind.Flag && values[0] == "false" ? option.Negative! : option.Name;
            if (ctx.Help is { } help && !help.Options.Contains(written))
            {
                if (option.Limits)
                {
                    problems.Add(new(option.Name, $"{option.Name}: {Installed(help)} doesn't have it. It limits the agent, so the agent does not start without it: update Claude Code or take the option out."));
                }
                else
                {
                    notes.Add(new(option.Name, $"{option.Name}: left out, {Installed(help)} doesn't have it."));
                }

                continue;
            }

            if (ctx.Start == ClaudeStartKind.Run && OwnSetting(ctx, option, "--" + written, values) is { } own)
            {
                if (option.Limits)
                {
                    problems.Add(new(option.Name, $"{option.Name}: the setting adapters.{ClaudeOptions.App} in this computer's client.json has {own} already, which would win. This option limits the agent, so the agent does not start: take one of the two out."));
                    continue;
                }

                notes.Add(new(option.Name, $"{option.Name}: the setting adapters.{ClaudeOptions.App} in this computer's client.json has {own} already, and that one is used."));
            }

            if (batch && values.Any(v => v.AsSpan().IndexOfAny("\r\n\"%&|<>^!") >= 0))
            {
                problems.Add(new(option.Name, $"{option.Name}: Claude Code starts through {Path.GetFileName(real)} here, which can't take a line break, a quote or one of % & | < > ^ ! in a value."));
                continue;
            }

            if (ctx.Start == ClaudeStartKind.Console)
            {
                if (option.Name == "append-system-prompt") added = values[0];
                else if (option.Name == "permission-mode") mode = values[0] == "manual" ? "default" : values[0];
                else AddToConsole(option, values, console, extraArgs);
            }
            else if (option.Kind == ClaudeOptionKind.Flag)
            {
                args.Add("--" + written);
            }
            else if (option.Repeat)
            {
                args.AddRange(values.Select(v => $"--{written}={v}"));
            }
            else
            {
                args.Add($"--{written}={string.Join(',', values)}");
            }
        }

        foreach (var (name, value) in confirmed)
        {
            if (batch && value is not null && value.AsSpan().IndexOfAny("\r\n\"%&|<>^!") >= 0)
            {
                problems.Add(new(name, $"{name}: Claude Code starts through {Path.GetFileName(real)} here, which can't take a quote or one of % & | < > ^ ! in a value."));
            }
            else if (ctx.Start == ClaudeStartKind.Console)
            {
                extraArgs[name] = value;
            }
            else
            {
                args.Add(value is null ? "--" + name : $"--{name}={value}");
            }
        }

        // One wrong value: nothing of the options is used.
        if (problems.Count > 0) return new([], null, null, false, problems, notes);

        if (extraArgs.Count > 0) console["extraArgs"] = extraArgs;
        JsonObject? meta = null;
        if (console.Count > 0) meta = new JsonObject { ["claudeCode"] = new JsonObject { ["options"] = console } };
        if (added is not null) (meta ??= [])["systemPrompt"] = new JsonObject { ["append"] = added };
        return new(args, meta, args.Count > 0 && !string.Equals(real, ctx.Program, StringComparison.Ordinal) ? real : null,
            args.Contains("--strict-mcp-config"), problems, notes) { Mode = mode };
    }

    private const string ModeOption = "--permission-mode";
    private const string AppendPromptOption = "--append-system-prompt";
    private const string AppendPromptPrefix = AppendPromptOption + "=";
    public const string BypassMode = "bypassPermissions";
    public const string AutoModeName = "auto";
    public const string SettingsOption = "--settings";

    /// <summary>
    /// CB-4345: adds the short work guidance for Claude Code to every start (run, window, console). On Windows through a
    /// <c>.cmd</c>/<c>.bat</c> wrapper, uses the real <c>claude.exe</c> behind it when present (just as <see cref="Build"/>
    /// does for user options), or the single-line batch-safe form when only the batch file exists. Window starts also use
    /// the single-line form so shell wrappers and macOS AppleScript never split at a newline.
    /// </summary>
    public ClaudeStartArgs WithGuidance(ClaudeStartKind start, string? program = null, bool? windows = null)
    {
        if (Problems.Count > 0) return this;
        var win = windows ?? OperatingSystem.IsWindows();
        var real = RealProgram(program, win);
        var batch = win && start != ClaudeStartKind.Console && IsBatch(real);
        var singleLine = batch || start == ClaudeStartKind.Window;
        var guidance = batch
            ? WorkGuidance.ForBatch(ClaudeOptions.App)
            : singleLine
                ? WorkGuidance.ForSingleLine(ClaudeOptions.App)
                : WorkGuidance.For(ClaudeOptions.App);
        if (start == ClaudeStartKind.Console)
        {
            var meta = Meta?.DeepClone().AsObject() ?? new JsonObject();
            var existing = meta["systemPrompt"]?["append"]?.GetValue<string>();
            meta["systemPrompt"] = new JsonObject { ["append"] = WorkGuidance.Combine(existing, guidance) };
            return this with { Meta = meta, StartGuidance = guidance };
        }

        var resolvedProgram = Program ?? (real is not null && !string.Equals(real, program, StringComparison.Ordinal) ? real : null);
        return this with
        {
            Program = resolvedProgram,
            StartGuidance = guidance,
            SingleLineGuidance = singleLine,
        };
    }

    /// <summary>CB-3910: why bypass mode can't be used here, the same words before a start and in an open console.</summary>
    public const string BypassAsRoot = "bypass mode was chosen, but the client runs as root here and Claude Code refuses bypass mode for root. Run the client as a normal user, or choose \"with permission checks\".";

    /// <summary>
    /// CB-3898: why bypass mode can't be used with these options here (<see cref="Server.BypassUse"/>); null when nothing here stands
    /// against it. An agent that can't use it starts with permission checks.
    /// </summary>
    public string? NoBypass(bool? root = null) =>
        root ?? RunsAsRoot ? Server.BypassUse.Root : ChosenMode is not null ? Server.BypassUse.OwnOption : null;

    private string? ChosenMode => Mode ?? Args.FirstOrDefault(a => Named(a) == ModeOption)?[(ModeOption.Length + 1)..];

    public static bool RunsAsRoot => !OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess;

    /// <summary>
    /// CB-3615: the one place that says how a start asks. Always said, for a run, a window and the console: a mode in a settings
    /// file, or the last mode of a continued conversation, would win otherwise. With checks a mode the person chose on this
    /// computer stays (all of them ask, or allow less). Bypass is refused before the start where Claude Code refuses it itself,
    /// and where this computer's own options say something else.
    /// </summary>
    public ClaudeStartArgs WithMode(bool bypass, bool? root = null)
    {
        if (Problems.Count > 0) return this;
        var chosen = ChosenMode;
        var wrong = !bypass ? null
            : root ?? RunsAsRoot
                ? BypassAsRoot
            : chosen is not null
                ? $"bypass mode was chosen on the board, but this agent's own start options say permission-mode {(chosen == "default" ? "manual" : chosen)}. Take that option out, or choose \"with permission checks\"."
            : null;
        if (wrong is not null) return this with { Problems = [new("permission-mode", wrong)] };
        return this with
        {
            Bypass = bypass,
            ModeChosen = chosen is not null,
            PermissionMode = bypass ? BypassMode : chosen ?? "manual",
            Mode = bypass ? BypassMode : Mode ?? "default",
        };
    }

    /// <summary>
    /// CB-4402: the start in Auto mode. Its settings go with it: for the console among the session's options, for a run on the command
    /// line, for a window in its settings file.
    /// </summary>
    public ClaudeStartArgs WithAuto()
    {
        if (Problems.Count > 0) return this;
        var meta = Meta?.DeepClone().AsObject() ?? [];
        var claude = Child(meta, "claudeCode");
        Child(claude, "options")["settings"] = AutoMode.Settings();
        return this with { Auto = true, PermissionMode = AutoModeName, Mode = AutoModeName, Meta = meta };
    }

    /// <summary>
    /// CB-4490: the start with the owner's allowed commands, beside what Auto mode brings. Not in bypass mode, which asks nobody.
    /// </summary>
    /// <param name="rules">What <see cref="GivenRules.For"/> made.</param>
    /// <param name="file">Where the start writes them for a run.</param>
    public ClaudeStartArgs WithRules(JsonObject rules, string file)
    {
        if (Problems.Count > 0 || Bypass) return this;
        var with = this with { Rules = rules, RulesFile = file };
        var meta = Meta?.DeepClone().AsObject() ?? [];
        Child(Child(meta, "claudeCode"), "options")["settings"] = with.StartSettings();
        return with with { Meta = meta };
    }

    /// <summary>The settings that go with the start itself: Auto mode's and the owner's rules; null when it has neither.</summary>
    public JsonObject? StartSettings()
    {
        if (!Auto && Rules is null) return null;
        var settings = Auto ? AutoMode.Settings() : [];
        foreach (var (name, value) in Rules ?? []) Child(settings, "permissions")[name] = value?.DeepClone();
        return settings;
    }

    private static JsonObject Child(JsonObject of, string name)
    {
        if (of[name] is JsonObject child) return child;
        of[name] = child = [];
        return child;
    }

    /// <summary>CB-3615: the arguments of a run as it will start, for the checks whether it can work.</summary>
    public static IReadOnlyList<string> RunArgs(IReadOnlyList<string> own, bool bypass) => None.WithMode(bypass, root: false).Before(own);

    /// <summary>Why the option <paramref name="name"/> can't be chosen in the list; null with the option when it can.</summary>
    public static string? Refusal(string name, out ClaudeOption? option)
    {
        option = ClaudeOptionCatalog.Find(name);
        if (option is null)
        {
            return ClaudeOptionCatalog.FindRelated(name) is { } related
                ? $"{Short(name)}: use {related.Name} and its own value."
                : $"{Short(name)}: this client doesn't know this option. It can be given as an unknown option on the client's page.";
        }

        if (option.Group != ClaudeOptionGroup.Free) return $"{option.Name}: it can't be chosen. {option.Reason}";
        // "no-chrome": true would read as "chrome": true.
        return ClaudeOptionCatalog.IsNegative(option, name) ? $"{option.Negative}: use {option.Name} with the value false." : null;
    }

    /// <summary>Whether <paramref name="model"/> can be a model's name: nothing a shell or <c>claude.cmd</c> would read as something else.</summary>
    public static bool IsModelName(string model) => ModelName().IsMatch(model);

    /// <summary>What is wrong with an option the client does not know; null when it may be given (once confirmed).</summary>
    public static string? ExtraProblem(string name, string? value)
    {
        if (ClaudeOptionCatalog.FindRelated(name) is { } known)
        {
            return known.Group == ClaudeOptionGroup.Free
                ? $"{known.Name}: this client knows this option. Choose it in the list."
                : $"{known.Name}: it can't be chosen. {known.Reason}";
        }

        if (!OptionName().IsMatch(name)) return $"{Short(name)}: not an option name. Expected: small letters, digits and single dashes, like some-option.";
        if (name.Contains("danger", StringComparison.Ordinal) || name.Contains("bypass", StringComparison.Ordinal))
        {
            return $"{name}: its name says that it switches checks off. It can't be chosen.";
        }

        return value is null ? null : TextProblem(value, lines: false) is { } wrong ? $"{name}: {wrong}" : null;
    }

    /// <summary>The program behind npm's <c>claude.cmd</c>; any other program is itself.</summary>
    public static string? RealProgram(string? program, bool? windows = null)
    {
        if (!(windows ?? OperatingSystem.IsWindows()) || !IsBatch(program)) return program;
        var real = Path.Combine(Path.GetDirectoryName(program) ?? "", "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe");
        return File.Exists(real) ? real : program;
    }

    /// <summary>
    /// What this computer's adapter setting says about <paramref name="option"/> itself, when that is another value; null when
    /// both can stand. A plan-first run's own plan mode is stricter than any choice, so it is no conflict.
    /// </summary>
    private static string? OwnSetting(ClaudeStartContext ctx, ClaudeOption option, string written, IReadOnlyList<string> values)
    {
        if (AddsUp(written)) return null;
        var own = DefaultAdapters.Resolve(ctx.Config, ClaudeOptions.App);
        var wanted = option.Kind == ClaudeOptionKind.Flag ? null : string.Join(',', values);
        foreach (var args in new[] { own.FreshArgs, own.ResumeArgs, own.ReadOnlyArgs, string.IsNullOrWhiteSpace(ctx.BoardModel) ? [] : own.ModelArgs })
        {
            for (var i = 0; i < args.Count; i++)
            {
                if (option.Name == "permission-mode" && Named(args[i]) == "--dangerously-skip-permissions") return "--dangerously-skip-permissions";
                if (Named(args[i]) != written || wanted is null) continue;
                // A list goes on until the next option: "--tools Read Bash" gives both, however it is written.
                var after = args.Skip(i + 1).TakeWhile(a => !a.StartsWith('-')).Take(option.Kind == ClaudeOptionKind.List ? int.MaxValue : 1);
                var value = args[i].Length > written.Length
                    ? string.Join(',', after.Where(_ => option.Kind == ClaudeOptionKind.List).Prepend(args[i][(written.Length + 1)..]))
                    : string.Join(',', after);
                if (value != wanted && !(option.Name == "permission-mode" && value == "plan" && ReferenceEquals(args, own.ReadOnlyArgs))) return written;
            }
        }

        return null;
    }

    /// <summary>CB-4402: whether the arguments name a settings file or text: Claude Code takes only one.</summary>
    public static bool GivesSettings(IEnumerable<string> args) => args.Any(a => Named(a) == SettingsOption);

    private static string Named(string arg) => arg.IndexOf('=', StringComparison.Ordinal) is > 0 and var at ? arg[..at] : arg;

    /// <summary>Of these Claude Code takes every one given, not the last.</summary>
    private static bool AddsUp(string name) => name is "--allowedTools" or "--disallowedTools" or "--add-dir" or "--betas";

    /// <summary>
    /// The chosen options before the client's own arguments. An option the client (or this computer's adapter setting) gives
    /// itself is not given twice: of two values Claude Code takes the last. Lists of allowed and refused tools add up. An own value that would undo a
    /// chosen limit never gets here: <see cref="Build"/> refuses the start.
    /// </summary>
    public IReadOnlyList<string> Before(IReadOnlyList<string> own)
    {
        ArgumentNullException.ThrowIfNull(own);
        IReadOnlyList<string> combined;
        if (PermissionMode is null)
        {
            combined = [.. Args.Where(a => Named(a) is var name && (AddsUp(name) || !own.Any(o => Named(o) == name))), .. own];
        }
        else
        {
            // CB-3615: the mode is said once, here. Of the client's or this computer's own arguments only a stricter one stays.
            var (rest, strict) = WithoutMode(own);
            combined = [.. Args.Where(a => Named(a) is var name && name != ModeOption && (AddsUp(name) || !rest.Any(o => Named(o) == name))),
                .. strict ? Array.Empty<string>() : [$"{ModeOption}={PermissionMode}"],
                // CB-4402: a window brings them in its own file.
                .. GivesSettings(rest) || StartSettings() is not { } settings ? Array.Empty<string>()
                    : [$"{SettingsOption}={RulesFile ?? settings.ToJsonString()}"], .. rest];
        }

        if (string.IsNullOrEmpty(StartGuidance)) return combined;
        // CB-4345: merge into an existing --append-system-prompt so Claude Code gets both in one flag;
        // otherwise append at the end so leading argument order stays unchanged.
        var list = combined.ToList();
        var at = list.FindIndex(a => Named(a) == AppendPromptOption);
        if (at >= 0)
        {
            if (list[at].StartsWith(AppendPromptPrefix, StringComparison.Ordinal))
            {
                list[at] = AppendPromptPrefix + WorkGuidance.Combine(list[at][AppendPromptPrefix.Length..], StartGuidance, SingleLineGuidance);
            }
            else if (at + 1 < list.Count)
            {
                list[at + 1] = WorkGuidance.Combine(list[at + 1], StartGuidance, SingleLineGuidance);
            }
            else
            {
                list[at] = AppendPromptPrefix + StartGuidance;
            }
        }
        else
        {
            list.Add(AppendPromptPrefix + StartGuidance);
        }

        return list;
    }

    /// <summary>The arguments without anything that skips the checks or names a mode; <c>plan</c> and <c>dontAsk</c> stay (Strict).</summary>
    private static (IReadOnlyList<string> Args, bool Strict) WithoutMode(IReadOnlyList<string> own)
    {
        var rest = new List<string>();
        var strict = false;
        for (var i = 0; i < own.Count; i++)
        {
            if (own[i] is "--dangerously-skip-permissions" or "--allow-dangerously-skip-permissions") continue;
            if (Named(own[i]) != ModeOption)
            {
                rest.Add(own[i]);
                continue;
            }

            var value = own[i].Length > ModeOption.Length ? own[i][(ModeOption.Length + 1)..] : i + 1 < own.Count ? own[++i] : "";
            if (value is not ("plan" or "dontAsk")) continue;
            strict = true;
            rest.Add($"{ModeOption}={value}");
        }

        return (rest, strict);
    }

    /// <summary>
    /// A command line for a person to read or for the board: secrets masked, and the text added to the instructions left out
    /// (<paramref name="withText"/>: kept, for the preview on this computer).
    /// </summary>
    public static string Show(string arg, bool withText = false)
    {
        ArgumentNullException.ThrowIfNull(arg);
        const string Added = "--append-system-prompt=";
        // The whole value, also one with spaces: the redactor's patterns take its first word only.
        var at = arg.AsSpan().IndexOfAny('=', ' ');
        if (arg.StartsWith('-') && at > 0 && at < arg.Length - 1 && ReportRedactor.NamesSecret(arg[..at])) return arg[..(at + 1)] + ReportRedactor.Mask;
        return !withText && arg.StartsWith(Added, StringComparison.Ordinal) ? Added + "…" : ReportRedactor.RedactKeepLines(arg);
    }

    private static string? Values(ClaudeOption option, JsonElement value, ClaudeStartContext ctx, out IReadOnlyList<string> values)
    {
        values = [];
        switch (option.Kind)
        {
            case ClaudeOptionKind.Flag:
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return "expected yes or no (true or false).";
                values = [value.ValueKind == JsonValueKind.True ? "true" : "false"];
                return null;
            case ClaudeOptionKind.Number:
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var number) || number <= 0) return "expected a number above 0.";
                values = [number.ToString("0.######", CultureInfo.InvariantCulture)];
                return values[0] == "0" ? "expected a number above 0." : null;
            case ClaudeOptionKind.List:
                List<string> items = [];
                foreach (var item in value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [value])
                {
                    if (item.ValueKind != JsonValueKind.String) return "expected a list of texts.";
                    items.Add(item.GetString()!.Trim());
                }

                if (items.Count == 0) return "the list is empty.";
                for (var i = 0; i < items.Count; i++)
                {
                    var use = items[i];
                    if ((TextProblem(items[i], lines: false) ?? ItemProblem(option.Name, items[i], ctx, out use)) is { } wrong) return wrong;
                    items[i] = use;
                }

                if (items.Sum(i => i.Length) > MaxLength) return $"longer than {MaxLength} characters.";
                values = [.. items.Distinct(StringComparer.Ordinal)];
                return null;
            default:
                var text = value.ValueKind == JsonValueKind.Number && option.Name == "autocompact" ? value.GetRawText()
                    : value.ValueKind == JsonValueKind.String ? value.GetString()! : null;
                if (text is null) return "expected a text.";
                if (option.Kind == ClaudeOptionKind.Choice)
                {
                    values = [text];
                    if (option.Choices!.Contains(text, StringComparer.Ordinal)) return null;
                    return option.Name == "permission-mode" && text is "bypassPermissions" or "acceptEdits" or "auto"
                        ? $"'{text}' asks less than normal and can't be chosen. Expected one of {string.Join(", ", option.Choices!)}."
                        : $"'{Short(text)}' is not one of {string.Join(", ", option.Choices!)}.";
                }

                var added = option.Name == "append-system-prompt";
                var limit = added ? MaxLength - WorkGuidance.For(ClaudeOptions.App).Length - 2 : MaxLength;
                if ((TextProblem(text, lines: added, dash: added, maxLength: limit) ?? ItemProblem(option.Name, text, ctx, out text)) is { } bad) return bad;
                values = [text];
                return null;
        }
    }

    private static string? TextProblem(string text, bool lines, bool dash = false, int maxLength = MaxLength)
    {
        if (string.IsNullOrWhiteSpace(text)) return "the value is empty.";
        if (text.Length > maxLength)
            return maxLength < MaxLength
                ? $"longer than {maxLength} characters (counted with the client's start rules against the {MaxLength}-character budget)."
                : $"longer than {MaxLength} characters.";
        if (text.Any(c => char.IsControl(c) && !(lines && c is '\n' or '\r' or '\t'))) return lines ? "it holds a control character." : "it holds a line break or a control character.";
        return !dash && text.StartsWith('-') ? "a value can't start with a dash." : null;
    }

    private static string? ItemProblem(string option, string item, ClaudeStartContext ctx, out string use)
    {
        use = item;
        switch (option)
        {
            case "model" or "fallback-model":
                return ModelName().IsMatch(item) ? null : $"'{Short(item)}' is not a model name. Expected for example opus.";
            case "agent":
                return AgentName().IsMatch(item) ? null : $"'{Short(item)}' is not the name of an agent.";
            case "betas":
                return AgentName().IsMatch(item) ? null : $"'{Short(item)}' is not the name of a test feature.";
            case "name":
                return item.Length <= 200 ? null : "longer than 200 characters.";
            case "autocompact":
                return item == "auto" || (long.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out var size) && size is >= 100_000 and <= 100_000_000)
                    ? null : $"'{Short(item)}' is neither auto nor a number from 100000.";
            case "tools":
                return ToolName().IsMatch(item) ? null : $"'{Short(item)}' is not the name of a built-in tool. Expected for example Read.";
            case "allowedTools":
                return NarrowAllow().IsMatch(item) ? null
                    : $"'{Short(item)}' would allow too much without asking. Allowed here: Read, Grep, Glob, LS, TodoWrite, WebSearch, WebFetch(domain:example.com) " +
                      "or one MCP tool by its whole name (mcp__server__tool). Commands are allowed with the command rules (coordboard-client headless-rules).";
            case "disallowedTools":
                if (!RefuseRule().IsMatch(item)) return $"'{Short(item)}' is not a tool rule. Expected for example WebFetch or Bash(git push *).";
                return item.StartsWith("mcp__coordboard", StringComparison.OrdinalIgnoreCase) || item.StartsWith("mcp__*", StringComparison.Ordinal)
                    ? $"'{Short(item)}' would cut the agent off the board." : null;
            case "add-dir":
                return FolderProblem(item, ctx, out use);
            case "debug-file":
                return LogProblem(item, out use);
            default:
                return null;
        }
    }

    private static string? FolderProblem(string folder, ClaudeStartContext ctx, out string full)
    {
        full = folder;
        if (!Path.IsPathFullyQualified(folder)) return $"'{Short(folder)}' is not a whole path. Expected for example {(OperatingSystem.IsWindows() ? @"D:\Repos\docs" : "/home/me/docs")}.";
        string real;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (!Directory.Exists(full)) return $"the folder '{Short(full)}' does not exist.";
            real = RealFolder(full);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return $"the folder '{Short(folder)}' can't be read.";
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var settings = ctx.ConfigFile is { Length: > 0 } file ? Path.GetDirectoryName(Path.GetFullPath(file)) : null;
        var roots = RunSettingsApplier.WorkRoots(ctx.Config).Where(Path.IsPathFullyQualified).ToList();

        // The place itself and the place behind its links: both must be fine, compared with the other places in the same two ways.
        foreach (var place in new[] { full, real }.Distinct(StringComparer.Ordinal))
        {
            if (Path.GetPathRoot(place) is { } root && Path.TrimEndingDirectorySeparator(root) == Path.TrimEndingDirectorySeparator(place)) return "a whole drive can't be given.";
            if (Both(home).Any(h => Contains(place, h))) return "the home folder can't be given.";
            if (Both(settings).Any(s => Contains(place, s) || Contains(s, place)))
            {
                return "the client's own settings folder can't be given.";
            }

            if (!roots.SelectMany(Both).Any(r => Contains(r, place)))
            {
                return $"the folder '{Short(place)}' is outside the folders agents may work in ({(roots.Count > 0 ? string.Join(", ", roots) : "none is set")}).";
            }
        }

        return null;

        static IEnumerable<string> Both(string? place)
        {
            if (string.IsNullOrEmpty(place)) yield break;
            place = Path.TrimEndingDirectorySeparator(Path.GetFullPath(place));
            yield return place;
            string behind;
            try
            {
                behind = RealFolder(place);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                yield break;
            }

            if (behind != place) yield return behind;
        }
    }

    private static bool Contains(string outer, string inner)
    {
        var how = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        outer = Path.TrimEndingDirectorySeparator(outer);
        inner = Path.TrimEndingDirectorySeparator(inner);
        return string.Equals(outer, inner, how) || inner.StartsWith(outer + Path.DirectorySeparatorChar, how);
    }

    /// <summary>The folder with every link on the way to it followed, also the links on the way to a link's own target.</summary>
    private static string RealFolder(string full)
    {
        var place = Path.GetPathRoot(full) ?? "";
        var rest = new Stack<string>();
        Push(full[place.Length..]);
        var links = 0;
        while (rest.TryPop(out var part))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                place = Path.GetDirectoryName(place) ?? place;
                continue;
            }

            var next = Path.Combine(place, part);
            if (new DirectoryInfo(next).LinkTarget is not { } target)
            {
                place = next;
                continue;
            }

            // The target is walked like any other path: from its own root, or from the folder the link lies in.
            if (++links > 64) throw new IOException("too many links, or links in a circle");
            var root = Path.GetPathRoot(target) ?? "";
            if (root.Length > 0) place = Path.IsPathFullyQualified(target) ? root : Path.GetPathRoot(place) ?? root;
            Push(target[root.Length..]);
        }

        return Path.TrimEndingDirectorySeparator(place);

        void Push(string path)
        {
            foreach (var p in path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Reverse()) rest.Push(p);
        }
    }

    /// <summary>
    /// The client's log folder, the only place a debug log is written to; <c>mcp</c> keeps its log there too. CB-4427: the user's
    /// data folder is created when it is missing (a new Linux user), because its path is "" then and the log landed in the
    /// folder the app was started in.
    /// </summary>
    public static string LogFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "coordboard-cb", "logs");

    private static string? LogProblem(string item, out string full)
    {
        full = item;
        try
        {
            full = Path.GetFullPath(item, LogFolder);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException)
        {
            return $"'{Short(item)}' is not a file name.";
        }

        return Contains(LogFolder, full) && Path.GetExtension(full) is ".log" or ".txt" && Path.GetFileName(full).IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            ? null : $"'{Short(item)}' is not a .log or .txt file in the client's log folder ({LogFolder}). A name alone is enough.";
    }

    /// <summary>The adapter's fields (claude-agent-acp, <c>_meta.claudeCode.options</c>); what has none goes in as an extra argument.</summary>
    private static void AddToConsole(ClaudeOption option, IReadOnlyList<string> values, JsonObject console, JsonObject extraArgs)
    {
        switch (option.Name)
        {
            case "model" or "effort" or "agent":
                console[option.Name] = values[0];
                break;
            case "add-dir":
                console["additionalDirectories"] = List();
                break;
            case "allowedTools" or "disallowedTools" or "tools" or "betas":
                console[option.Name] = List();
                break;
            case "max-budget-usd":
                console["maxBudgetUsd"] = decimal.Parse(values[0], CultureInfo.InvariantCulture);
                break;
            case "strict-mcp-config":
                console["strictMcpConfig"] = true;
                break;
            default:
                extraArgs[option.Name] = option.Kind == ClaudeOptionKind.Flag ? null : string.Join(',', values);
                break;
        }

        JsonArray List() => new([.. values.Select(v => (JsonNode)v)]);
    }

    private static bool IsBatch(string? program) =>
        Path.GetExtension(program) is { } e && (e.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || e.Equals(".bat", StringComparison.OrdinalIgnoreCase));

    private static string Installed(ClaudeHelpText help) => help.Version is null ? "the installed Claude Code" : $"this Claude Code ({help.Version})";

    private static string Words(ClaudeStartKind start) => start switch
    {
        ClaudeStartKind.Run => "a run without a window",
        ClaudeStartKind.Window => "a window",
        _ => "the console",
    };

    /// <summary>A value for a message: masked and cut.</summary>
    internal static string Short(string value)
    {
        var s = ReportRedactor.RedactKeepLines(new string([.. value.Select(c => char.IsControl(c) ? ' ' : c)]));
        return s.Length > 100 ? s[..100] + "…" : s;
    }

    [GeneratedRegex(@"\A[a-z][a-z0-9]*(-[a-z0-9]+)*\z")]
    private static partial Regex OptionName();

    [GeneratedRegex(@"\A[A-Za-z0-9][\w.:/@-]*(\[\w+\])?\z")]
    private static partial Regex ModelName();

    [GeneratedRegex(@"\A[A-Za-z0-9][\w.:@/-]*\z")]
    private static partial Regex AgentName();

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]*\z")]
    private static partial Regex ToolName();

    [GeneratedRegex(@"\A(Read|Grep|Glob|LS|TodoWrite|WebSearch|WebFetch\(domain:[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)+\)|mcp__[A-Za-z0-9-]+(_[A-Za-z0-9-]+)*__[A-Za-z0-9-]+(_+[A-Za-z0-9-]+)*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex NarrowAllow();

    [GeneratedRegex(@"\A([A-Za-z][A-Za-z0-9_]*(\([^()]+\))?|mcp__[A-Za-z0-9_-]+(__\*)?|mcp__\*.*)\z")]
    private static partial Regex RefuseRule();
}
