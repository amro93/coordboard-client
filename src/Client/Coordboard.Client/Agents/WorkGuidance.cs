using System.Text;
using Coordboard.Client.Config;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-4345: the one place for the short start rules every agent gets so it finishes work with few approval questions —
/// shared by headless runs, console sessions, open windows, and offered as the first content of <c>AGENTS.md</c> when a
/// work folder has none.
/// </summary>
public static class WorkGuidance
{
    /// <summary>Hard character budget for the start text so it stays short and fits inside <see cref="Claude.ClaudeStartArgs.MaxLength"/>.</summary>
    public const int Budget = 900;

    /// <summary>Heading line of the guidance (used to detect whether a prompt already carries it).</summary>
    public const string Heading = "Work with few permission questions:";

    /// <summary>Starter instructions file offered when a folder has neither <c>AGENTS.md</c> nor <c>CLAUDE.md</c>.</summary>
    public const string FileName = "AGENTS.md";

    /// <summary>Project instruction files recognised in a work folder; never overwritten without being asked.</summary>
    public static readonly IReadOnlyList<string> InstructionFiles = ["AGENTS.md", "CLAUDE.md"];

    private sealed record ToolWords(string FileTools, string ReadTools, string ShellTool);

    private static readonly Dictionary<string, ToolWords> AppTools = new(StringComparer.Ordinal)
    {
        ["claude-code"] = new("Write/Edit", "Read/Grep/Glob", "Bash"),
        ["kilo-code"] = new("write/edit", "read/grep/glob", "bash"),
        ["opencode"] = new("write/edit", "read/grep/glob", "bash"),
        ["codex"] = new("apply_patch", "your reading tools", "shell"),
        ["gemini-cli"] = new("write_file/replace", "read_file/grep/glob", "run_shell_command"),
        ["antigravity"] = new("write_to_file/replace_file_content/multi_replace_file_content", "view_file/grep_search/find_by_name", "run_command"),
        ["goose"] = new("text_editor", "text_editor", "shell"),
    };

    private static readonly ToolWords GenericTools = new("your file tools", "your reading tools", "the shell");

    /// <summary>
    /// The short start text for <paramref name="app"/>, worded in that app's tools (null or unknown uses app-neutral words).
    /// </summary>
    public static string For(string? app)
    {
        var key = string.IsNullOrWhiteSpace(app) ? "" : DefaultAdapters.NormalizeApp(app);
        return Render(AppTools.GetValueOrDefault(key) ?? GenericTools);
    }

    /// <summary>
    /// Single-line form of <see cref="For"/> (no line breaks), used for window command lines where a shell or AppleScript
    /// would split at a newline.
    /// </summary>
    public static string ForSingleLine(string? app) =>
        For(app)
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ');

    /// <summary>
    /// Single-line, batch-safe form of <see cref="For"/> (no line breaks or cmd.exe metacharacters <c>"%&amp;|&lt;&gt;^!</c>),
    /// used only when Windows launches an app through a <c>.cmd</c>/<c>.bat</c> wrapper.
    /// </summary>
    public static string ForBatch(string? app) =>
        ForSingleLine(app)
            .Replace("<branch name>", "BRANCH", StringComparison.Ordinal);

    /// <summary>
    /// Combines optional user-supplied start instructions with <paramref name="guidance"/>. Uses a single space when
    /// <paramref name="singleLine"/> is true so batch wrappers and window command lines never receive a line break.
    /// </summary>
    public static string Combine(string? userPrompt, string guidance, bool singleLine = false) =>
        string.IsNullOrWhiteSpace(userPrompt) ? guidance : $"{userPrompt.TrimEnd()}{(singleLine ? " " : "\n\n")}{guidance}";

    /// <summary>Prepends <see cref="For"/> to <paramref name="prompt"/> when it is not already present.</summary>
    public static string Prepend(string? app, string prompt) =>
        prompt.Contains(Heading, StringComparison.Ordinal) ? prompt : $"{For(app)}\n\n{prompt}";

    /// <summary>The existing <c>AGENTS.md</c> or <c>CLAUDE.md</c> in <paramref name="folder"/>, or null when neither exists.</summary>
    public static string? ExistingInstructionsFile(string? folder) =>
        string.IsNullOrWhiteSpace(folder) ? null : InstructionFiles.FirstOrDefault(f => File.Exists(Path.Combine(folder, f)));

    /// <summary>Starter content offered for a new <c>AGENTS.md</c> in a folder that has none.</summary>
    public static string AgentsFile(string? app = null) =>
        "# Agent rules\n\n" + For(app) + "\n";

    /// <summary>
    /// Writes a starter <c>AGENTS.md</c> into <paramref name="folder"/> only when neither <c>AGENTS.md</c> nor
    /// <c>CLAUDE.md</c> exists. Uses <see cref="FileMode.CreateNew"/> so an existing file is never modified or overwritten.
    /// </summary>
    public static bool TryWriteStarter(string folder, string? app, out string path, out string? existing)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        existing = ExistingInstructionsFile(folder);
        if (existing is not null)
        {
            path = Path.Combine(folder, existing);
            return false;
        }

        path = Path.Combine(folder, FileName);
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            writer.Write(AgentsFile(app));
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            existing = FileName;
            return false;
        }
    }

    private static string Render(ToolWords t)
    {
        var shellCall = t.ShellTool == "the shell" ? "shell" : t.ShellTool;
        return string.Join('\n',
            Heading,
            $"- Change files with {t.FileTools} and only inside your own work folder.",
            $"- Read and search files with {t.ReadTools}, not {t.ShellTool}.",
            $"- Run one command per {shellCall} call; never type multi-step scripts or heredocs into {t.ShellTool}.",
            "- Keep temporary files in a git-ignored folder inside your own work folder, never /tmp.",
            "- Collect files before sending them so you do not ask once per file.",
            "- Push your own branch with exactly: git push origin <branch name>, as a command of its own (no HEAD, no commit hash, no ':' form, no force).",
            "- When an action must ask for approval, send one short command.");
    }
}
