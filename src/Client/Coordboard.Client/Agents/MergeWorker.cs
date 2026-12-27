using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Coordboard.Client.Agents;

/// <summary>CB-511: what a deterministic merge of one card needs; credentials are fetched by the caller per merge.</summary>
public sealed record MergeSpec(
    string WorkDir,
    string Repo,
    string TargetBranch,
    string SourceBranch,
    string Card,
    string Agent,
    IReadOnlyList<string> VerifyCommands,
    int RetryCount = 1,
    MergeCredential? Credential = null);

/// <summary>CB-662: merge-only credentials, for the one push process only (environment, never a file or argv).</summary>
public sealed class MergeCredential(string header)
{
    public string Header { get; } = header;

    /// <summary>A record's ToString would print the header; the credential never appears in logs, errors or diagnostics.</summary>
    public override string ToString() => "MergeCredential(redacted)";
}

public enum MergeOutcome
{
    Merged, AlreadyMerged, Conflict, VerifyFailed, PushFailed, LockedOut,

    /// <summary>CB-3067: a merge command is not allowed on this computer: nothing was fetched, run or pushed.</summary>
    NotAllowed,
}

public sealed record MergeResult(MergeOutcome Outcome, string? MergeCommit, string Detail);

/// <summary>
/// CB-511 (sop-v2/08 §2): the deterministic merge worker. One advisory lock per repository and target branch serializes
/// merges (even across projects sharing a repository); it checks for the Board-Task trailer first, squash-merges the card
/// onto a detached worktree of the target, verifies, pushes fast-forward only, and is idempotent: a crash after push is
/// AlreadyMerged on the next run. Build/test commands are the caller's verify commands; no push credential lives in the agent
/// process (the caller supplies the remote/credential before the push).
/// </summary>
/// <remarks>
/// CB-3067: the board's merge commands run here only when the owner of this computer allowed each of them
/// (<see cref="CardCommands"/>). The check is the first thing a merge does, and a worker without settings allows nothing.
/// </remarks>
public sealed class MergeWorker(Coordboard.Client.Config.ConfigStore? config = null)
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.Ordinal);
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromMinutes(20);

    public async Task<MergeResult> MergeAsync(MergeSpec spec, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        // CB-3067: before the lock, the fetch and the first process. The settings are read now, so a yes taken back counts.
        if (CardCommands.CheckMerge(config?.Current, spec.VerifyCommands) is { } refusal)
            return new MergeResult(MergeOutcome.NotAllowed, null, $"{refusal.Gate}: {refusal.Reason}");
        var lockKey = $"{spec.Repo}:{spec.TargetBranch}";
        var gate = Locks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(LockTimeout, ct).ConfigureAwait(false))
            return new MergeResult(MergeOutcome.LockedOut, null, $"another merge holds {lockKey} for over {LockTimeout.TotalMinutes:0} min");
        try
        {
            // CB-662: the in-process semaphore does not stop a second client process on the same machine, so every merge
            // also takes the OS file lock for its repository and target branch and holds it until the merge ends.
            await using var fileLock = await AcquireFileLockAsync(spec, ct).ConfigureAwait(false);
            if (fileLock is null)
                return new MergeResult(MergeOutcome.LockedOut, null, $"another client process holds {lockKey} for over {LockTimeout.TotalMinutes:0} min");
            return await MergeLockedAsync(spec, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>CB-662: the lock file a merge of this repository and target branch takes (also what a second process opens).</summary>
    internal static string LockFilePath(MergeSpec spec)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{spec.Repo}:{spec.TargetBranch}")))[..32];
        return Path.Combine(Path.GetTempPath(), "coordboard-merge-locks", hash + ".lock");
    }

    private async Task<FileStream?> AcquireFileLockAsync(MergeSpec spec, CancellationToken ct)
    {
        var path = LockFilePath(spec);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var deadline = DateTime.UtcNow + LockTimeout;
        while (DateTime.UtcNow < deadline)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { await Task.Delay(100, ct).ConfigureAwait(false); }
        }
        return null;
    }

    private async Task<MergeResult> MergeLockedAsync(MergeSpec spec, CancellationToken ct)
    {
        var trailer = $"Board-Task: {spec.Card}:";
        var fetch = await GitAsync(spec.WorkDir, ct, "fetch", "origin").ConfigureAwait(false);
        if (fetch.Code != 0) return new MergeResult(MergeOutcome.PushFailed, null, $"fetch failed: {fetch.Err}");
        if (await TrailerCommitAsync(spec, trailer, ct).ConfigureAwait(false) is { } existingCommit)
            return new MergeResult(MergeOutcome.AlreadyMerged, existingCommit, "the card's Board-Task trailer is already on the target");

        var worktree = Path.Combine(Path.GetTempPath(), "coord-merge-" + Guid.NewGuid().ToString("N")[..12]);
        try
        {
            var add = await GitAsync(spec.WorkDir, ct, "worktree", "add", "--detach", worktree, $"origin/{spec.TargetBranch}").ConfigureAwait(false);
            if (add.Code != 0) return new MergeResult(MergeOutcome.PushFailed, null, $"cannot check out {spec.TargetBranch}: {add.Err}");

            var merge = await GitAsync(worktree, ct, "merge", "--squash", spec.SourceBranch).ConfigureAwait(false);
            if (merge.Code != 0)
            {
                var conflicts = await GitAsync(worktree, ct, "diff", "--name-only", "--diff-filter=U").ConfigureAwait(false);
                var detail = conflicts.Out.Trim();
                if (detail.Length == 0) detail = merge.Err.Trim();
                _ = await GitAsync(worktree, ct, "reset", "--hard", $"origin/{spec.TargetBranch}").ConfigureAwait(false);
                return new MergeResult(MergeOutcome.Conflict, null, detail);
            }

            var subject = await SubjectAsync(spec, ct).ConfigureAwait(false);
            var commit = await GitAsync(worktree, ct,
                "-c", "user.name=coordboard", "-c", "user.email=coordboard@localhost",
                "commit", "-m", subject, "-m", $"Board-Task: {spec.Card}:{spec.TargetBranch}\nBoard-Agent: {spec.Agent}").ConfigureAwait(false);
            if (commit.Code != 0) return new MergeResult(MergeOutcome.PushFailed, null, $"cannot commit the squash: {commit.Err}");

            var head = await GitAsync(worktree, ct, "rev-parse", "HEAD").ConfigureAwait(false);
            var mergeCommit = head.Out.Trim();

            foreach (var command in spec.VerifyCommands)
            {
                var run = await ShellAsync(worktree, command, ct).ConfigureAwait(false);
                if (run.Code != 0) return new MergeResult(MergeOutcome.VerifyFailed, mergeCommit, $"{command}: {Tail(run.Out + "\n" + run.Err)}");
            }

            var push = await GitEnvAsync(worktree, PushEnv(spec.Credential), ct, "push", "origin", $"HEAD:{spec.TargetBranch}").ConfigureAwait(false);
            if (push.Code != 0) return new MergeResult(MergeOutcome.PushFailed, mergeCommit, push.Err.Trim());

            // A crash after this point is fine: the next run sees the trailer on the target and answers AlreadyMerged.
            return new MergeResult(MergeOutcome.Merged, mergeCommit, $"squash merged {spec.Card} onto {spec.TargetBranch}");
        }
        finally
        {
            _ = await GitAsync(spec.WorkDir, CancellationToken.None, "worktree", "remove", "--force", worktree).ConfigureAwait(false);
        }
    }

    private async Task<string> SubjectAsync(MergeSpec spec, CancellationToken ct)
    {
        var log = await GitAsync(spec.WorkDir, ct, "log", "--reverse", "--format=%s", "-n", "1",
            $"origin/{spec.TargetBranch}..{spec.SourceBranch}").ConfigureAwait(false);
        var raw = log.Out.Trim();
        var prefix = spec.Card + ":";
        if (raw.StartsWith(prefix, StringComparison.Ordinal)) return raw;
        return raw.Length == 0 ? $"{spec.Card}: merge {spec.SourceBranch}" : $"{spec.Card}: {raw}";
    }

    private async Task<string?> TrailerCommitAsync(MergeSpec spec, string trailer, CancellationToken ct)
    {
        // Ask the remote first when possible; a local origin's main is what the push fast-forwards.
        var log = await GitAsync(spec.WorkDir, ct, "log", "--format=%H", "-n", "1", $"origin/{spec.TargetBranch}", "--grep", trailer).ConfigureAwait(false);
        var hash = log.Out.Trim();
        return log.Code == 0 && hash.Length > 0 ? hash : null;
    }

    private Task<(int Code, string Out, string Err)> GitAsync(string dir, CancellationToken ct, params string[] args) =>
        GitEnvAsync(dir, null, ct, args);

    private async Task<(int Code, string Out, string Err)> GitEnvAsync(string dir, IReadOnlyDictionary<string, string>? env,
        CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, InheritedHandles = [] };
        if (env is not null) foreach (var (key, value) in env) psi.Environment[key] = value;
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        return await RunAsync(psi, ct).ConfigureAwait(false);
    }

    private static Dictionary<string, string>? PushEnv(MergeCredential? credential) => credential is null
        ? null
        : new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_CONFIG_COUNT"] = "1",
            ["GIT_CONFIG_KEY_0"] = "http.extraHeader",
            ["GIT_CONFIG_VALUE_0"] = credential.Header,
        };

    private async Task<(int Code, string Out, string Err)> ShellAsync(string dir, string command, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh")
        {
            WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, InheritedHandles = [],
        };
        psi.ArgumentList.Add(OperatingSystem.IsWindows() ? "/c" : "-c");
        psi.ArgumentList.Add(command);
        return await RunAsync(psi, ct).ConfigureAwait(false);
    }

    private async Task<(int Code, string Out, string Err)> RunAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        using var p = Process.Start(psi)!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CommandTimeout);
        var output = p.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = p.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            var status = await p.WaitForExitStatusAsync(timeout.Token).ConfigureAwait(false);
            return (status.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try
            {
                p.Kill(entireProcessTree: true);
                await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // already exited
            }

            return (-1, "", "the merge command timed out");
        }
    }

    private static string Tail(string text) => text.Length <= 4000 ? text.Trim() : text[^4000..].Trim();
}