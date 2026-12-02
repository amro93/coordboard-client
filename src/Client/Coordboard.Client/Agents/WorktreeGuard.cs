using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-507 (sop-v2/06 §4, CB-342 multi-project): installs read-only git hooks (<c>core.hooksPath</c>) and
/// per-CLI deny lists (Claude Code, Codex CLI, Kilo Code) into each supervised worktree.
/// </summary>
public static class WorktreeGuard
{
    public static readonly IReadOnlyList<string> DeniedGitCommands =
    [
        "git push",
        "git reset --hard",
        "git branch -D",
        "git checkout main",
        "git rebase",
        "git worktree",
        "git config",
    ];

    public static readonly IReadOnlyList<string> ClaudeDenyRules =
    [
        "Bash(git push:*)",
        "Bash(git reset --hard:*)",
        "Bash(git branch -D:*)",
        "Bash(git checkout main:*)",
        "Bash(git rebase:*)",
        "Bash(git worktree:*)",
        "Bash(git config:*)",
        "Bash(rm -rf /*)",
        "Bash(curl * | sh)",
    ];

    public static readonly IReadOnlyList<string> ClaudeAllowRules =
    [
        "Bash(dotnet build:*)",
        "Bash(dotnet test:*)",
        "Bash(npm test:*)",
        "Bash(git add:*)",
        "Bash(git commit:*)",
        "Bash(git status:*)",
        "Bash(git diff:*)",
        "Bash(board-ack:*)",
        "Bash(board-context:*)",
    ];

    private const string PrePushScript =
        "#!/usr/bin/env bash\n" +
        "echo \"Pushing is disabled for agent worktrees. The board merges verified work.\" >&2\n" +
        "exit 1\n";

    private const string PreCommitScript =
        "#!/usr/bin/env bash\n" +
        "allowed=\"${BOARD_ALLOWED_PATHS:-}\"\n" +
        "[ -z \"$allowed\" ] && exit 0\n" +
        "bad=$(git diff --cached --name-only | while IFS= read -r f; do\n" +
        "  ok=0\n" +
        "  IFS=':' read -ra globs <<<\"$allowed\"\n" +
        "  for g in \"${globs[@]}\"; do\n" +
        "    [ -z \"$g\" ] && continue\n" +
        "    case \"$f\" in $g) ok=1; break ;; esac\n" +
        "  done\n" +
        "  [ $ok -eq 0 ] && echo \"$f\"\n" +
        "done)\n" +
        "if [ -n \"$bad\" ]; then\n" +
        "  printf 'Files outside allowed paths:\\n%s\\n' \"$bad\" >&2\n" +
        "  exit 1\n" +
        "fi\n" +
        "exit 0\n";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>
    /// Creates or refreshes the machine-wide read-only hooks directory <c>&lt;root&gt;/hooks</c>
    /// containing <c>pre-push</c> and <c>pre-commit</c>.
    /// </summary>
    public static string EnsureHooksDir(string worktreesRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreesRoot);
        var hooksDir = Path.Combine(worktreesRoot, "hooks");
        Directory.CreateDirectory(hooksDir);

        WriteReadOnlyHook(Path.Combine(hooksDir, "pre-push"), PrePushScript);
        WriteReadOnlyHook(Path.Combine(hooksDir, "pre-commit"), PreCommitScript);
        return hooksDir;
    }

    /// <summary>
    /// Installs <c>core.hooksPath</c> (pointing to the read-only <c>&lt;root&gt;/hooks</c> directory) and
    /// per-CLI deny lists into <paramref name="worktreePath"/>.
    /// </summary>
    public static async Task InstallAsync(string worktreesRoot, string mirrorPath, string worktreePath, IReadOnlyDictionary<string, string>? gitEnv = null, CancellationToken ct = default)
    {
        var hooksDir = EnsureHooksDir(worktreesRoot);
        var normalizedHooks = hooksDir.Replace('\\', '/');

        // Every worktree of this bare mirror is an agent worktree; set core.hooksPath on the mirror
        // (avoids extensions.worktreeConfig's core.bare=true pitfall on bare repos).
        await RunGitDirAsync(mirrorPath, gitEnv, ct, "config", "core.hooksPath", normalizedHooks).ConfigureAwait(false);

        await InstallDenyListsAsync(worktreePath, ct).ConfigureAwait(false);
        ExcludeGuardFilesFromGit(mirrorPath);
    }

    public static async Task InstallDenyListsAsync(string worktreePath, CancellationToken ct = default)
    {
        await WriteClaudeSettingsAsync(worktreePath, ct).ConfigureAwait(false);
        await WriteCodexConfigAsync(worktreePath, ct).ConfigureAwait(false);
        await WriteKiloConfigAsync(worktreePath, ct).ConfigureAwait(false);
    }

    private static async Task WriteClaudeSettingsAsync(string worktreePath, CancellationToken ct)
    {
        var path = Path.Combine(worktreePath, ".claude", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var root = TryParseJsonObject(path) ?? new JsonObject();
        var perms = root["permissions"] as JsonObject ?? new JsonObject();
        perms["deny"] = new JsonArray([.. ClaudeDenyRules.Select(r => JsonValue.Create(r)!)]);
        perms["allow"] = new JsonArray([.. ClaudeAllowRules.Select(r => JsonValue.Create(r)!)]);
        root["permissions"] = perms;
        await File.WriteAllTextAsync(path, root.ToJsonString(Json), ct).ConfigureAwait(false);
    }

    private static async Task WriteCodexConfigAsync(string worktreePath, CancellationToken ct)
    {
        var codexDir = Path.Combine(worktreePath, ".codex");
        Directory.CreateDirectory(codexDir);

        var configPath = Path.Combine(codexDir, "config.toml");
        if (!File.Exists(configPath))
        {
            const string toml =
                "sandbox_mode = \"workspace-write\"\n" +
                "approval_policy = \"on-request\"\n";
            await File.WriteAllTextAsync(configPath, toml, ct).ConfigureAwait(false);
        }

        var rulesDir = Path.Combine(codexDir, "rules");
        Directory.CreateDirectory(rulesDir);
        var rulesPath = Path.Combine(rulesDir, "coordboard-deny.rules");
        var lines = DeniedGitCommands.Select(cmd =>
        {
            var parts = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var pattern = "[" + string.Join(", ", parts.Select(p => $"\"{p}\"")) + "]";
            return $"prefix_rule(pattern = {pattern}, decision = \"forbidden\")";
        });
        await File.WriteAllTextAsync(rulesPath, string.Join('\n', lines) + "\n", ct).ConfigureAwait(false);
    }

    private static async Task WriteKiloConfigAsync(string worktreePath, CancellationToken ct)
    {
        var path = Path.Combine(worktreePath, "kilo.json");
        var root = TryParseJsonObject(path) ?? new JsonObject();
        var permission = root["permission"] as JsonObject ?? new JsonObject();
        var bash = permission["bash"] as JsonObject ?? new JsonObject();
        foreach (var cmd in DeniedGitCommands)
        {
            bash[$"{cmd}*"] = "deny";
        }
        bash["rm -rf /*"] = "deny";
        bash["curl * | sh*"] = "deny";
        permission["bash"] = bash;
        root["permission"] = permission;
        await File.WriteAllTextAsync(path, root.ToJsonString(Json), ct).ConfigureAwait(false);
    }

    private static void ExcludeGuardFilesFromGit(string mirrorPath)
    {
        try
        {
            var infoDir = Path.Combine(mirrorPath, "info");
            Directory.CreateDirectory(infoDir);
            var excludePath = Path.Combine(infoDir, "exclude");
            var existing = File.Exists(excludePath) ? File.ReadAllLines(excludePath).ToHashSet(StringComparer.Ordinal) : [];
            var additions = new[] { "/.claude/settings.json", "/.codex/", "/kilo.json" }
                .Where(p => !existing.Contains(p))
                .ToList();
            if (additions.Count > 0)
            {
                File.AppendAllLines(excludePath, additions);
            }
        }
        catch
        {
            // best effort
        }
    }

    private static JsonObject? TryParseJsonObject(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void WriteReadOnlyHook(string path, string content)
    {
        if (File.Exists(path) && string.Equals(File.ReadAllText(path), content, StringComparison.Ordinal))
        {
            EnsureReadOnlyPermissions(path);
            return;
        }

        if (File.Exists(path))
        {
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        File.WriteAllText(path, content);
        EnsureReadOnlyPermissions(path);
    }

    private static void EnsureReadOnlyPermissions(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
    }

    private static async Task RunGitDirAsync(string gitDir, IReadOnlyDictionary<string, string>? gitEnv, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("--git-dir");
        psi.ArgumentList.Add(gitDir);
        if (gitEnv is not null) foreach (var (key, value) in gitEnv) psi.Environment[key] = value;
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("git could not be started");
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
    }
}
