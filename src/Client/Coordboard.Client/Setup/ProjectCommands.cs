using System.Text.Json;
using System.Text.RegularExpressions;
using Coordboard.Client.Agents;

namespace Coordboard.Client.Setup;

/// <summary>
/// CB-2493: the commands a project asks for its agents, from <c>.coordboard/agent-commands.json</c>
/// (<c>{"version":1,"reading":true,"commands":["npm ci"]}</c>). Read from <c>origin/main</c> only, so a branch or an unsaved file cannot add
/// one. A command is a plain line: no shell signs, no git, no bare star, nothing a refusal names. It may end with
/// <c> *</c> to take arguments. The file alone allows nothing: the list needs the yes, and a changed list needs a new one.
/// </summary>
public static partial class ProjectCommands
{
    public const string FileName = ".coordboard/agent-commands.json";
    public const string Source = "origin/main";
    public const int MaxCommands = 40;
    public const int MaxLength = 200;

    /// <summary>
    /// CB-3501: stands in the list for <c>"reading":true</c>: commands that only read need no answer (<see cref="Agents.ReadingCommands"/>).
    /// It is part of what a person says yes to, but no rule in an agent's settings; no command of the file can be written like it.
    /// </summary>
    public const string Reading = "(reading)";

    /// <summary>What the switch allows, as the list shows it.</summary>
    public static readonly string[] ReadingLines =
    [
        "Read files, alone or in a chain: cat, head, tail, sed -n with line numbers, grep, ls, wc, cut, sort, uniq, echo, cd, pwd",
        "Read git: status, log, show, diff, grep, ls-files, ls-tree, ls-remote origin, rev-parse, branch --list, worktree list, submodule status",
        "Fetch from git: git fetch origin, git fetch origin main",
        "Reading only in the agent's own work copies and in folders named on this computer; files that hold secrets always ask",
        "The client can't see in which folder an earlier command ended. A path without its full start may then be another file of that name",
        "Not covered there: a link, a file refused by its full path, and a secret file that only git's history still holds",
    ];

    /// <summary>CB-3501: the parts of the project's queue script that ask, or hold a place; its run starts any command.</summary>
    [GeneratedRegex(@"^bash [A-Za-z0-9._/-]*gate-lock\.sh (status|report|wait|release)( \*)?$")]
    private static partial Regex QueuePart();

    /// <summary>Programs that run a script: allowed only with a script of the repository named right after them.</summary>
    private static readonly HashSet<string> ScriptRunners = new(StringComparer.OrdinalIgnoreCase) { "bash", "sh", "node", "python", "python3" };

    /// <summary>Programs that take any command, reach another computer or remove files.</summary>
    private static readonly HashSet<string> Never = new(StringComparer.OrdinalIgnoreCase)
    {
        "git", "gh", "cmd", "powershell", "pwsh", "zsh", "fish", "dash", "ksh", "wsl", "sudo", "su", "env", "xargs", "eval", "exec", "source",
        "command", "builtin", "nohup", "timeout", "time", "nice", "stdbuf", "start", "ssh", "scp", "curl", "wget", "rm", "del", "rmdir", "npx", "coordboard-client", "claude",
        "pnpx", "bunx", "uvx", "pipx", "dnx", "py", "pyw", "perl", "ruby", "php", "lua", "awk", "gawk", "busybox", "osascript", "cscript", "wscript", "mshta", "rundll32",
    };

    /// <summary>Words that make a package manager, go or dotnet run a program or code of any kind.</summary>
    private static readonly Dictionary<string, string[]> RunsAnything = new(StringComparer.OrdinalIgnoreCase)
    {
        ["npm"] = ["exec", "x", "explore", "init", "innit", "create"], // init and create fetch a package and run it
        ["pnpm"] = ["exec", "dlx", "create"],
        ["yarn"] = ["exec", "dlx", "node", "create"],
        ["bun"] = ["x", "-e", "--eval", "exec", "create"],
        ["go"] = ["run"],
        ["deno"] = ["eval", "run"],
        ["uv"] = ["run", "x"],
        ["dotnet"] = ["exec", "fsi", "script", "tool"],
    };

    [GeneratedRegex("^[A-Za-z0-9 ._:/=@,+*-]+$")]
    private static partial Regex Plain();

    /// <summary>The project's commands on <c>origin/main</c> of the repository at <paramref name="folder"/>; none when it has no such file.</summary>
    public static IReadOnlyList<string> Read(IGitCommands git, string folder, Action<string>? skipped = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        var text = git.Run(folder, "show", $"{Source}:{FileName}");
        return string.IsNullOrWhiteSpace(text) ? [] : Parse(text, skipped);
    }

    /// <summary>The commands a file's text names; an entry that is not a plain command is left out and told to <paramref name="skipped"/>.</summary>
    public static IReadOnlyList<string> Parse(string text, Action<string>? skipped = null)
    {
        var found = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version) || version != 1
                || !doc.RootElement.TryGetProperty("commands", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                skipped?.Invoke($"{FileName} is not in the form this client knows");
                return [];
            }

            foreach (var item in list.EnumerateArray())
            {
                var command = item.ValueKind == JsonValueKind.String ? item.GetString()! : "";
                if (found.Count == MaxCommands)
                {
                    skipped?.Invoke($"{FileName} names more than {MaxCommands} commands: the rest is left out");
                    break;
                }

                if (Refusal(command) is { } why) skipped?.Invoke($"{FileName}: an entry is left out: {why}");
                else if (!found.Contains(command, StringComparer.Ordinal)) found.Add(command);
            }

            if (doc.RootElement.TryGetProperty("reading", out var reading) && reading.ValueKind == JsonValueKind.True) found.Add(Reading);
        }
        catch (JsonException)
        {
            skipped?.Invoke($"{FileName} is not valid JSON");
            return [];
        }

        return found;
    }

    /// <summary>
    /// The one command the check tries the test script with (<c>"check":"bash scripts/test.sh --show"</c> in the same file):
    /// something quick that starts no tests. It gives no right of its own: one the list does not cover is left out.
    /// </summary>
    public static string? ReadTrial(IGitCommands git, string folder, IReadOnlyList<string> commands, Action<string>? skipped = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        var text = git.Run(folder, "show", $"{Source}:{FileName}");
        return string.IsNullOrWhiteSpace(text) ? null : ParseTrial(text, commands, skipped);
    }

    /// <summary>The <c>check</c> of a file's text, or null when it has none that can be tried.</summary>
    public static string? ParseTrial(string text, IReadOnlyList<string> commands, Action<string>? skipped = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("check", out var c)) return null;
            var command = c.ValueKind == JsonValueKind.String ? c.GetString()! : "";
            var why = Refusal(command)
                      ?? (command.EndsWith('*') ? "it needs a whole command, without a star"
                          : Script([command]) is null ? "it runs no script of the repository"
                          : !HeadlessPermissions.Permits(Rules(commands), HeadlessPermissions.AllDenies(), "Bash", command) ? "no command of the list covers it" : null);
            if (why is null) return command;
            skipped?.Invoke($"{FileName}: the check's command is left out: {why}");
        }
        catch (JsonException)
        {
            // Parse has said so already
        }

        return null;
    }

    /// <summary>Why a command cannot be on the list, or null when it can.</summary>
    public static string? Refusal(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Length is 0 or > MaxLength || command != command.Trim()) return "empty, too long, or with spaces around it";
        if (!Plain().IsMatch(command)) return "it has a sign that is not allowed in a plain command";
        var star = command.IndexOf('*', StringComparison.Ordinal);
        if (star >= 0 && (star != command.Length - 1 || !command.EndsWith(" *", StringComparison.Ordinal))) return "a star may only stand alone at the end";
        if (command.EndsWith(":*", StringComparison.Ordinal)) return "a star may only stand alone at the end";
        var words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (string.Join(' ', words) != command) return "it has double spaces";
        var program = words[0];
        if (program.Contains('=', StringComparison.Ordinal) || program.Contains('/', StringComparison.Ordinal) || program.Contains(':', StringComparison.Ordinal)) return "it must start with a program name";
        if (Never.Contains(program) || Never.Contains(Path.GetFileNameWithoutExtension(program))) return $"{program} is never on the list";
        if (words.Length == 1 || words[1] == "*") return "it must say what the program does";
        if (ScriptRunners.Contains(Path.GetFileNameWithoutExtension(program)) && !IsRepositoryScript(words[1])) return $"{program} may only run a script of the repository";
        if (RunsAnything.TryGetValue(Path.GetFileNameWithoutExtension(program), out var any) && words.Skip(1).Any(w => any.Contains(w, StringComparer.OrdinalIgnoreCase)))
            return $"{program} would run any program this way";
        if (command.Contains("gate-lock", StringComparison.OrdinalIgnoreCase) && !QueuePart().IsMatch(command)) return "the test queue has its own rules";
        var bare = star < 0 ? command : command[..^2];
        return HeadlessPermissions.AllDenies().Any(d => HeadlessPermissions.Covers(d, "Bash", bare)) ? "a refusal names it" : null;
    }

    /// <summary>The rules for the commands, in both shells.</summary>
    public static IEnumerable<string> Rules(IEnumerable<string> commands) => commands.Where(c => c != Reading).SelectMany(c => new[] { $"Bash({c})", $"PowerShell({c})" });

    /// <summary>The first command that runs a script of the repository, as its path; null when there is none.</summary>
    public static (string Command, string Path)? Script(IEnumerable<string> commands)
    {
        foreach (var c in commands)
        {
            var words = c.Split(' ');
            if (words.Length > 1 && ScriptRunners.Contains(words[0]) && IsRepositoryScript(words[1])) return (c, words[1]);
        }

        return null;
    }

    private static bool IsRepositoryScript(string path) =>
        path.Contains('.', StringComparison.Ordinal) && path[0] is not ('-' or '/' or '~') && !path.Contains("..", StringComparison.Ordinal) && !path.Contains(':', StringComparison.Ordinal);
}
