using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Coordboard.Client.Hosting;
using Coordboard.Client.Config;

namespace Coordboard.Client.Agents;

public enum WorktreeOutcome
{
    Done,
    Blocked,
    Failed,
    Cancelled,
}

public sealed record WorktreeSpec(
    string Tenant,
    string Project,
    string Repo,
    string RemoteUrl,
    string CardKey,
    long Fence,
    string? BaseCommit = null,
    string? BaseRef = null,
    string? SourceRepoDir = null);

public sealed record ActiveLeaseKey(string Project, string Repo, string CardKey, long Fence);

public sealed record JanitorReport(int RemovedWorktrees, int PrunedBranches, double DiskUsedPercent, bool DiskAlert);

public interface IDiskSpaceProbe
{
    /// <summary>Returns used disk percentage (0-100) for the volume containing <paramref name="path"/>, or null if unknown.</summary>
    double? UsedPercent(string path);
}

public sealed class SystemDiskSpaceProbe : IDiskSpaceProbe
{
    public double? UsedPercent(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return null;
            var drive = new DriveInfo(root);
            if (!drive.IsReady || drive.TotalSize <= 0) return null;
            var used = drive.TotalSize - drive.AvailableFreeSpace;
            return Math.Round(100.0 * used / drive.TotalSize, 1);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// CB-506 (sop-v2/06 §1-3, CB-342 multi-project): manages bare mirrors and per-card worktrees on this machine.
/// Layout:
/// <list type="bullet">
///   <item><c>&lt;root&gt;/mirrors/&lt;tenant&gt;/&lt;repo&gt;-&lt;urlHash&gt;.git</c> — bare mirror shared across projects in the same tenant with the same repo URL, never across tenants.</item>
///   <item><c>&lt;root&gt;/wt/&lt;project&gt;/&lt;repo&gt;/&lt;card&gt;-f&lt;fence&gt;</c> — one worktree per card attempt on branch <c>agent/&lt;card&gt;</c>.</item>
/// </list>
/// </summary>
public sealed partial class WorktreeManager(
    ConfigStore config,
    TimeProvider clock,
    ActivityLog log,
    IDiskSpaceProbe? disk = null,
    WorktreeLeftovers? leftovers = null,
    IReadOnlyDictionary<string, string>? gitEnv = null,
    SupervisorMetrics? metrics = null)
{
    private readonly SupervisorMetrics _metrics = metrics ?? new SupervisorMetrics(new SupervisorAlertEvents(clock));

    public static readonly TimeSpan OrphanAge = TimeSpan.FromHours(6);
    public static readonly TimeSpan BlockedRetention = TimeSpan.FromHours(72);
    public static readonly TimeSpan FailedBranchRetention = TimeSpan.FromDays(14);
    public const double DiskAlertThresholdPercent = 80.0;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly IDiskSpaceProbe _disk = disk ?? new SystemDiskSpaceProbe();
    private readonly WorktreeLeftovers _leftovers = leftovers ?? new WorktreeLeftovers(new GitCli());
    private readonly IReadOnlyDictionary<string, string>? _gitEnv = gitEnv;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _mirrorLocks = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex("[^a-zA-Z0-9._-]+")]
    private static partial Regex UnsafeSegment();

    private sealed record WorktreeMeta(
        string Tenant,
        string Project,
        string Repo,
        string MirrorPath,
        string WorktreePath,
        string Branch,
        string CardKey,
        long Fence,
        string State,
        DateTimeOffset UpdatedAt,
        string? SourceRepoDir = null);

    public string Root => config.Current.EffectiveWorktreesRoot();

    /// <summary>CB-681: the worktree volume's used percentage (the disk alert), read on demand.</summary>
    public double DiskUsedPercent => _disk.UsedPercent(Root) ?? 0.0;

    public string MirrorPath(string tenant, string repo, string remoteUrl)
    {
        var t = Safe(string.IsNullOrWhiteSpace(tenant) ? "default" : tenant);
        var r = Safe(repo);
        var hash = UrlHash(remoteUrl);
        return Path.Combine(Root, "mirrors", t, $"{r}-{hash}.git");
    }

    public string WorktreePath(string project, string repo, string cardKey, long fence) =>
        Path.Combine(Root, "wt", Safe(project), Safe(repo), $"{Safe(cardKey)}-f{fence}");

    public static string BranchName(string cardKey) => $"agent/{cardKey}";

    private string MetaPath(string project, string repo, string cardKey, long fence) =>
        Path.Combine(Root, "state", Safe(project), Safe(repo), $"{Safe(cardKey)}-f{fence}.json");

    public async Task<string> EnsureAsync(WorktreeSpec spec, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var mirror = MirrorPath(spec.Tenant, spec.Repo, spec.RemoteUrl);
        var wt = WorktreePath(spec.Project, spec.Repo, spec.CardKey, spec.Fence);
        var branch = BranchName(spec.CardKey);

        if (Directory.Exists(Path.Combine(wt, ".git")) || File.Exists(Path.Combine(wt, ".git")))
        {
            await WorktreeGuard.InstallAsync(Root, mirror, wt, _gitEnv, ct).ConfigureAwait(false);
            await WriteMetaAsync(spec, mirror, wt, branch, "active", ct).ConfigureAwait(false);
            return wt;
        }

        var gate = _mirrorLocks.GetOrAdd(mirror, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Directory.Exists(Path.Combine(wt, ".git")) || File.Exists(Path.Combine(wt, ".git")))
            {
                await WorktreeGuard.InstallAsync(Root, mirror, wt, _gitEnv, ct).ConfigureAwait(false);
                await WriteMetaAsync(spec, mirror, wt, branch, "active", ct).ConfigureAwait(false);
                return wt;
            }

            await EnsureMirrorAsync(mirror, spec.RemoteUrl, ct).ConfigureAwait(false);
            await PruneOtherFencesAsync(mirror, spec, ct).ConfigureAwait(false);

            Directory.CreateDirectory(Path.GetDirectoryName(wt)!);
            var branchExists = await GitDirSucceedsAsync(mirror, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}").ConfigureAwait(false);
            if (branchExists)
            {
                await RunGitDirAsync(mirror, ct, "worktree", "add", wt, branch).ConfigureAwait(false);
            }
            else
            {
                var startPoint = await ResolveStartPointAsync(mirror, spec.BaseCommit, spec.BaseRef, ct).ConfigureAwait(false);
                await RunGitDirAsync(mirror, ct, "worktree", "add", "-b", branch, wt, startPoint).ConfigureAwait(false);
            }

            await WorktreeGuard.InstallAsync(Root, mirror, wt, _gitEnv, ct).ConfigureAwait(false);
            await WriteMetaAsync(spec, mirror, wt, branch, "active", ct).ConfigureAwait(false);
            return wt;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// CB-506: brings <c>agent/&lt;card&gt;</c> commits from the bare mirror back into <paramref name="sourceRepoDir"/>
    /// (local fetch, never a remote push) so hand-over, review and merge in the project checkout can resolve the hashes.
    /// </summary>
    public async Task<bool> SyncBranchToSourceAsync(WorktreeSpec spec, string? sourceRepoDir = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var target = sourceRepoDir ?? spec.SourceRepoDir;
        if (string.IsNullOrWhiteSpace(target) || !Directory.Exists(target)) return false;
        var mirror = MirrorPath(spec.Tenant, spec.Repo, spec.RemoteUrl);
        if (!Directory.Exists(mirror)) return false;
        var branch = BranchName(spec.CardKey);
        var gate = _mirrorLocks.GetOrAdd(mirror, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await GitDirSucceedsAsync(mirror, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}").ConfigureAwait(false))
                return false;
            return await GitSucceedsAsync(target, ct, "fetch", mirror, $"+refs/heads/{branch}:refs/heads/{branch}").ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task CompleteAsync(WorktreeSpec spec, WorktreeOutcome outcome, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var mirror = MirrorPath(spec.Tenant, spec.Repo, spec.RemoteUrl);
        var wt = WorktreePath(spec.Project, spec.Repo, spec.CardKey, spec.Fence);
        var branch = BranchName(spec.CardKey);
        var gate = _mirrorLocks.GetOrAdd(mirror, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (outcome == WorktreeOutcome.Blocked)
            {
                await WriteMetaAsync(spec, mirror, wt, branch, "blocked", ct).ConfigureAwait(false);
                return;
            }

            var reason = outcome switch
            {
                WorktreeOutcome.Done => "complete: done",
                WorktreeOutcome.Cancelled => "complete: cancelled",
                _ => "complete: failed",
            };
            await PreserveAndSyncBeforeRemoveAsync(mirror, wt, spec.CardKey, branch, spec.SourceRepoDir, reason, ct).ConfigureAwait(false);
            if (outcome == WorktreeOutcome.Done)
            {
                // Keep branch until merged; state file no longer needed once worktree is removed.
                TryDeleteFile(MetaPath(spec.Project, spec.Repo, spec.CardKey, spec.Fence));
            }
            else
            {
                var state = outcome == WorktreeOutcome.Cancelled ? "cancelled" : "failed";
                await WriteMetaAsync(spec, mirror, wt, branch, state, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<JanitorReport> RunJanitorAsync(IReadOnlyCollection<ActiveLeaseKey>? liveLeases = null, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var live = liveLeases?.ToHashSet() ?? [];
        var removed = 0;
        var prunedBranches = 0;

        var metaByWt = LoadAllMeta();

        // 1. Scan all worktrees under <root>/wt/<project>/<repo>/<card>-f<fence>
        var wtRoot = Path.Combine(Root, "wt");
        if (Directory.Exists(wtRoot))
        {
            foreach (var projDir in Directory.EnumerateDirectories(wtRoot))
            {
                foreach (var repoDir in Directory.EnumerateDirectories(projDir))
                {
                    foreach (var dir in Directory.EnumerateDirectories(repoDir))
                    {
                        ct.ThrowIfCancellationRequested();
                        var meta = metaByWt.GetValueOrDefault(Path.GetFullPath(dir));
                        if (meta is not null && live.Contains(new ActiveLeaseKey(meta.Project, meta.Repo, meta.CardKey, meta.Fence)))
                            continue;

                        var age = now - (meta?.UpdatedAt ?? new DateTimeOffset(Directory.GetLastWriteTimeUtc(dir), TimeSpan.Zero));
                        var threshold = meta?.State == "blocked" ? BlockedRetention : OrphanAge;
                        if (age < threshold) continue;

                        if (meta is not null && Directory.Exists(meta.MirrorPath))
                        {
                            var gate = _mirrorLocks.GetOrAdd(meta.MirrorPath, _ => new SemaphoreSlim(1, 1));
                            await gate.WaitAsync(ct).ConfigureAwait(false);
                            try
                            {
                                if (meta.State != "blocked")
                                {
                                    await PreserveAndSyncBeforeRemoveAsync(
                                        meta.MirrorPath, dir, meta.CardKey, meta.Branch, meta.SourceRepoDir,
                                        "janitor: orphan worktree > 6h", ct).ConfigureAwait(false);
                                }
                                else
                                {
                                    await RemoveWorktreeDirAsync(meta.MirrorPath, dir, ct).ConfigureAwait(false);
                                }
                            }
                            finally
                            {
                                gate.Release();
                            }
                        }
                        else
                        {
                            if (meta?.State != "blocked")
                            {
                                _leftovers.Keep(dir, meta?.CardKey, null, "janitor: orphan worktree > 6h");
                            }
                            TryDeleteDir(dir);
                        }

                        if (meta is not null && meta.State != "blocked")
                        {
                            TryDeleteFile(MetaPath(meta.Project, meta.Repo, meta.CardKey, meta.Fence));
                        }
                        removed++;
                    }
                }
            }
        }

        // 2. Prune failed/cancelled branches older than 14 days
        foreach (var (metaFile, meta) in LoadMetaFiles())
        {
            ct.ThrowIfCancellationRequested();
            if (meta.State is not ("failed" or "cancelled")) continue;
            if (now - meta.UpdatedAt < FailedBranchRetention) continue;
            if (Directory.Exists(meta.MirrorPath))
            {
                var gate = _mirrorLocks.GetOrAdd(meta.MirrorPath, _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (await GitDirSucceedsAsync(meta.MirrorPath, ct, "branch", "-D", meta.Branch).ConfigureAwait(false))
                        prunedBranches++;
                }
                finally
                {
                    gate.Release();
                }
            }
            TryDeleteFile(metaFile);
        }

        // 3. Prune stale worktree admin entries in every mirror
        var mirrorsRoot = Path.Combine(Root, "mirrors");
        if (Directory.Exists(mirrorsRoot))
        {
            foreach (var tenantDir in Directory.EnumerateDirectories(mirrorsRoot))
            {
                foreach (var mirror in Directory.EnumerateDirectories(tenantDir, "*.git"))
                {
                    ct.ThrowIfCancellationRequested();
                    var gate = _mirrorLocks.GetOrAdd(mirror, _ => new SemaphoreSlim(1, 1));
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        await GitDirSucceedsAsync(mirror, ct, "worktree", "prune").ConfigureAwait(false);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }
            }
        }

        var usedPct = _disk.UsedPercent(Root) ?? 0.0;
        // CB-680: the janitor's health as machine gauges (one report per machine).
        _metrics.WorktreesOnDisk(CountWorktrees(wtRoot), VolumeUsedBytes(Root));
        var alert = usedPct > DiskAlertThresholdPercent;
        if (alert)
        {
            log.Write(LogKinds.Error, null, $"worktree janitor: disk usage {usedPct:0.0}% exceeds {DiskAlertThresholdPercent:0}% at {Root}");
        }
        else if (removed > 0 || prunedBranches > 0)
        {
            log.Write(LogKinds.Info, null, $"worktree janitor: removed {removed} worktree(s), pruned {prunedBranches} branch(es)");
        }

        return new JanitorReport(removed, prunedBranches, usedPct, alert);
    }

    /// <summary>CB-680: the worktrees on disk (wt/project/repo/card-fence), for the machine gauge.</summary>
    private static int CountWorktrees(string wtRoot)
    {
        try
        {
            return Directory.Exists(wtRoot)
                ? Directory.EnumerateDirectories(wtRoot)
                    .SelectMany(Directory.EnumerateDirectories)
                    .SelectMany(Directory.EnumerateDirectories)
                    .Count()
                : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>CB-680: bytes used on the volume that holds the worktrees (the janitor's disk gauge).</summary>
    private static long VolumeUsedBytes(string root)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!);
            return drive.IsReady ? drive.TotalSize - drive.AvailableFreeSpace : 0;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private async Task EnsureMirrorAsync(string mirror, string remoteUrl, CancellationToken ct)
    {
        if (Directory.Exists(mirror))
        {
            await RunGitDirAsync(mirror, ct, "fetch", "--prune", "origin").ConfigureAwait(false);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(mirror)!);
        await RunGitNoDirAsync(ct, "clone", "--bare", remoteUrl, mirror).ConfigureAwait(false);
        // Ensure origin fetch refspec exists so subsequent `git fetch --prune origin` updates origin/* refs.
        await GitDirSucceedsAsync(mirror, ct, "config", "remote.origin.fetch", "+refs/heads/*:refs/remotes/origin/*").ConfigureAwait(false);
        await GitDirSucceedsAsync(mirror, ct, "fetch", "--prune", "origin").ConfigureAwait(false);
    }

    private async Task PruneOtherFencesAsync(string mirror, WorktreeSpec spec, CancellationToken ct)
    {
        var repoDir = Path.Combine(Root, "wt", Safe(spec.Project), Safe(spec.Repo));
        if (Directory.Exists(repoDir))
        {
            var prefix = $"{Safe(spec.CardKey)}-f";
            foreach (var dir in Directory.EnumerateDirectories(repoDir, prefix + "*"))
            {
                if (!dir.EndsWith($"-f{spec.Fence}", StringComparison.OrdinalIgnoreCase))
                {
                    await RemoveWorktreeDirAsync(mirror, dir, ct).ConfigureAwait(false);
                }
            }
        }
        await GitDirSucceedsAsync(mirror, ct, "worktree", "prune").ConfigureAwait(false);
    }

    private async Task PreserveAndSyncBeforeRemoveAsync(
        string mirror, string wt, string cardKey, string branch, string? sourceRepoDir, string reason, CancellationToken ct)
    {
        _leftovers.Keep(wt, cardKey, null, reason);
        if (!string.IsNullOrWhiteSpace(sourceRepoDir) && Directory.Exists(sourceRepoDir) && Directory.Exists(mirror)
            && await GitDirSucceedsAsync(mirror, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}").ConfigureAwait(false))
        {
            await GitSucceedsAsync(sourceRepoDir, ct, "fetch", mirror, $"+refs/heads/{branch}:refs/heads/{branch}").ConfigureAwait(false);
        }
        await RemoveWorktreeDirAsync(mirror, wt, ct).ConfigureAwait(false);
    }

    private async Task RemoveWorktreeDirAsync(string mirror, string wt, CancellationToken ct)
    {
        // CB-506 (integrator fix): `git worktree remove --force` follows a junction or directory symlink inside the
        // worktree and deletes what it points at (an agent's node_modules junction to a shared folder would empty that
        // folder). Unlink every such link first, without following it, so only the worktree's own files are removed.
        UnlinkReparsePoints(wt);
        if (Directory.Exists(mirror))
        {
            await GitDirSucceedsAsync(mirror, ct, "worktree", "remove", "--force", wt).ConfigureAwait(false);
            await GitDirSucceedsAsync(mirror, ct, "worktree", "prune").ConfigureAwait(false);
        }
        TryDeleteDir(wt);
    }

    private async Task<string> ResolveStartPointAsync(string mirror, string? baseCommit, string? baseRef, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(baseCommit)) return baseCommit;
        if (!string.IsNullOrWhiteSpace(baseRef))
        {
            var originRef = $"origin/{baseRef}";
            if (await GitDirSucceedsAsync(mirror, ct, "rev-parse", "--verify", "--quiet", originRef).ConfigureAwait(false))
                return originRef;
            if (await GitDirSucceedsAsync(mirror, ct, "rev-parse", "--verify", "--quiet", baseRef).ConfigureAwait(false))
                return baseRef;
        }
        foreach (var candidate in new[] { "origin/main", "origin/master", "main", "master", "HEAD" })
        {
            if (await GitDirSucceedsAsync(mirror, ct, "rev-parse", "--verify", "--quiet", candidate).ConfigureAwait(false))
                return candidate;
        }
        return "HEAD";
    }

    private async Task WriteMetaAsync(WorktreeSpec spec, string mirror, string wt, string branch, string state, CancellationToken ct)
    {
        var meta = new WorktreeMeta(spec.Tenant, spec.Project, spec.Repo, mirror, Path.GetFullPath(wt), branch, spec.CardKey, spec.Fence, state, clock.GetUtcNow(), spec.SourceRepoDir);
        var path = MetaPath(spec.Project, spec.Repo, spec.CardKey, spec.Fence);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(meta, Json), ct).ConfigureAwait(false);
    }

    private Dictionary<string, WorktreeMeta> LoadAllMeta()
    {
        var map = new Dictionary<string, WorktreeMeta>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, meta) in LoadMetaFiles())
        {
            map[Path.GetFullPath(meta.WorktreePath)] = meta;
        }
        return map;
    }

    private List<(string Path, WorktreeMeta Meta)> LoadMetaFiles()
    {
        var stateRoot = Path.Combine(Root, "state");
        var list = new List<(string, WorktreeMeta)>();
        if (!Directory.Exists(stateRoot)) return list;
        foreach (var file in Directory.EnumerateFiles(stateRoot, "*.json", SearchOption.AllDirectories))
        {
            try
            {
                var meta = JsonSerializer.Deserialize<WorktreeMeta>(File.ReadAllText(file), Json);
                if (meta is not null) list.Add((file, meta));
            }
            catch
            {
                // ignore corrupt metadata file
            }
        }
        return list;
    }

    private static string Safe(string s) => UnsafeSegment().Replace(s.Trim(), "_");

    private static string UrlHash(string url)
    {
        var norm = url.Trim().TrimEnd('/').ToLowerInvariant();
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(norm));
        return Convert.ToHexString(bytes)[..8].ToLowerInvariant();
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    /// <summary>
    /// CB-506: removes every junction and directory symlink under <paramref name="root"/> (the link only, never its
    /// target) and never descends into one, so a later recursive delete or git cleanup cannot reach a shared folder.
    /// </summary>
    internal static void UnlinkReparsePoints(string root)
    {
        if (!Directory.Exists(root)) return;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(dir); } catch { continue; /* best effort */ }
            foreach (var child in children)
            {
                FileAttributes attrs;
                try { attrs = File.GetAttributes(child); } catch { continue; }
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    // Non-recursive delete of a reparse point removes the link itself.
                    try { Directory.Delete(child, recursive: false); } catch { /* best effort */ }
                }
                else
                {
                    pending.Push(child);
                }
            }
        }
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { /* best effort */ }
    }

    private async Task RunGitAsync(string dir, CancellationToken ct, params string[] args)
    {
        var (code, _, err) = await ExecGitAsync(dir, ct, args).ConfigureAwait(false);
        if (code != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({code}): {err}");
    }

    private async Task RunGitNoDirAsync(CancellationToken ct, params string[] args)
    {
        var (code, _, err) = await ExecGitAsync(null, ct, args).ConfigureAwait(false);
        if (code != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({code}): {err}");
    }

    private async Task<bool> GitSucceedsAsync(string dir, CancellationToken ct, params string[] args)
    {
        var (code, _, _) = await ExecGitAsync(dir, ct, args).ConfigureAwait(false);
        return code == 0;
    }

    // CB-623: a bare mirror is addressed explicitly (--git-dir) so safe.bareRepository=explicit cannot refuse it.
    private async Task RunGitDirAsync(string gitDir, CancellationToken ct, params string[] args)
    {
        var (code, _, err) = await ExecGitDirAsync(gitDir, ct, args).ConfigureAwait(false);
        if (code != 0) throw new InvalidOperationException($"git --git-dir={gitDir} {string.Join(' ', args)} failed ({code}): {err}");
    }

    private async Task<bool> GitDirSucceedsAsync(string gitDir, CancellationToken ct, params string[] args)
    {
        var (code, _, _) = await ExecGitDirAsync(gitDir, ct, args).ConfigureAwait(false);
        return code == 0;
    }

    private async Task<(int Code, string Out, string Err)> ExecGitDirAsync(string gitDir, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("--git-dir");
        psi.ArgumentList.Add(gitDir);
        if (_gitEnv is not null) foreach (var (key, value) in _gitEnv) psi.Environment[key] = value;
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("git could not be started");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        return (p.ExitCode, (await stdout.ConfigureAwait(false)).Trim(), (await stderr.ConfigureAwait(false)).Trim());
    }

    private async Task<(int Code, string Out, string Err)> ExecGitAsync(string? dir, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        if (dir is not null)
        {
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(dir);
        }
        if (_gitEnv is not null) foreach (var (key, value) in _gitEnv) psi.Environment[key] = value;
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("git could not be started");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        return (p.ExitCode, (await stdout.ConfigureAwait(false)).Trim(), (await stderr.ConfigureAwait(false)).Trim());
    }
}
