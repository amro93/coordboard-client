using System.Diagnostics;
using System.Text.RegularExpressions;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Security;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-676: <see cref="IMergeBoard"/> over the board's device-token merge endpoints. It claims one turn (the board names
/// this device), resolves the push credential from the OS store into the merge spec for the push process only, checks the
/// approved range against the source branch, and reports each outcome back. Nothing here logs or stores the credential.
/// </summary>
public sealed partial class MergeBoardApi(
    IServerApi api, ConfigStore config, ICredentialVault credentials, CardCommandLedger? commands = null, TimeProvider? clock = null) : IMergeBoard
{
    private MergeSpec? _spec;
    private string? _sourceTip;
    // CB-3067: the turn an older board gave and this computer gave back for a command that is not allowed: (card, list).
    private (string Card, string Allowed)? _givenBack;

    [GeneratedRegex(@"(?<name>\d{14}_[A-Za-z0-9_]+)\.(?:cs|Designer\.cs)$")]
    private static partial Regex MigrationName();

    public async Task<MergeTurn?> ClaimAsync(CancellationToken ct)
    {
        var cfg = config.Current;
        var merge = cfg.MergeWorker;
        if (!merge.Enabled || string.IsNullOrWhiteSpace(cfg.Project)) return null;
        var handle = merge.CredentialHandle?.Trim();
        if (string.IsNullOrWhiteSpace(handle)) return null;
        var workDir = WorkDir(cfg);
        if (workDir is null) return null;
        var secret = await credentials.GetStringAsync(CredentialKeys.MergeCredential(cfg.Project!, handle), ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(secret)) return null;

        var queue = await api.GetMergeQueueAsync(BoardBearer.Device, cfg.Project!, ct).ConfigureAwait(false);
        if (queue is not { CanClaim: true, Card: not null }) return null;

        // CB-3067: look at the commands before the turn is claimed. A turn that can't run here is not claimed and given back
        // at every poll; it waits in the queue until the owner of this computer allows its commands.
        if (queue.VerifyCommands is { } shown && Refuse(cfg, shown)) return null;
        var allowed = string.Join('\n', cfg.CardCommandsAllowed);
        if (_givenBack is { } back && back.Card == queue.Card && back.Allowed == allowed) return null;

        var turn = await api.ClaimMergeAsync(BoardBearer.Device, cfg.Project!, handle, ct).ConfigureAwait(false);
        if (turn is null) return null;
        // An older board shows the commands only with the turn: give it back once, with the reason, and don't take it again
        // as long as the allowed list is the same.
        if (CardCommands.CheckMerge(cfg, turn.VerifyCommands) is { } refusal)
        {
            Refuse(cfg, turn.VerifyCommands);
            _givenBack = (turn.Card, allowed);
            await api.ReportMergeReleaseAsync(BoardBearer.Device, cfg.Project!, turn.Card, $"{refusal.Gate}: {refusal.Reason}", ct).ConfigureAwait(false);
            return null;
        }

        _givenBack = null;
        commands?.Settled(cfg.Project!, CardCommandLedger.MergeKey);
        var (source, tip, reason) = await ResolveSourceAsync(workDir, turn, ct).ConfigureAwait(false);
        if (reason is not null)
        {
            await api.ReportMergeReleaseAsync(BoardBearer.Device, cfg.Project!, turn.Card, reason, ct).ConfigureAwait(false);
            return null;
        }

        var spec = new MergeSpec(workDir, turn.Repo, turn.TargetBranch, source, turn.Card, "merge-worker", turn.VerifyCommands,
            Credential: new MergeCredential(secret));
        _spec = spec;
        _sourceTip = tip;
        return new MergeTurn(spec);
    }

    /// <summary>CB-3067: true when a merge command is not allowed here; it is noted for the local page and the terminal command.</summary>
    private bool Refuse(ClientConfig cfg, IReadOnlyList<string> verify)
    {
        if (CardCommands.CheckMerge(cfg, verify) is null) return false;
        commands?.Refused(cfg.Project!, CardCommandLedger.MergeKey, CardCommands.OfMerge(verify), (clock ?? TimeProvider.System).GetUtcNow());
        return true;
    }

    public async Task MergedAsync(string card, string mergeCommit, string cardSpec, CancellationToken ct)
    {
        var (project, token) = await ContextAsync(ct).ConfigureAwait(false);
        var spec = _spec;
        var repo = spec?.Repo ?? "repo";
        var rebased = $"{repo} {_sourceTip ?? spec?.SourceBranch ?? mergeCommit}";
        var gate = spec is { VerifyCommands.Count: > 0 } ? "green" : "not_run";
        var migrations = await MigrationsAsync(spec, mergeCommit, ct).ConfigureAwait(false);
        await api.ReportMergeDoneAsync(token, project, card, mergeCommit, rebased, gate, migrations, ct).ConfigureAwait(false);
    }

    public async Task AlreadyMergedAsync(string card, string? mergeCommit, string cardSpec, CancellationToken ct)
    {
        var (project, token) = await ContextAsync(ct).ConfigureAwait(false);
        var spec = _spec;
        var rebased = _sourceTip is null ? null : $"{spec?.Repo ?? "repo"} {_sourceTip}";
        await api.ReportMergeAlreadyAsync(token, project, card, mergeCommit, rebased, ct).ConfigureAwait(false);
    }

    public async Task ConflictAsync(string card, string detail, CancellationToken ct)
    {
        var (project, token) = await ContextAsync(ct).ConfigureAwait(false);
        await api.ReportMergeConflictAsync(token, project, card, detail, ct).ConfigureAwait(false);
    }

    public async Task VerifyFailedAsync(string card, string detail, CancellationToken ct)
    {
        var (project, token) = await ContextAsync(ct).ConfigureAwait(false);
        await api.ReportMergeVerifyFailedAsync(token, project, card, detail, ct).ConfigureAwait(false);
    }

    public async Task ReleaseAsync(string card, string reason, CancellationToken ct)
    {
        var (project, token) = await ContextAsync(ct).ConfigureAwait(false);
        await api.ReportMergeReleaseAsync(token, project, card, reason, ct).ConfigureAwait(false);
    }

    private async Task<(string Project, string Token)> ContextAsync(CancellationToken ct)
    {
        var project = config.Current.Project ?? throw new InvalidOperationException("This client is not enrolled in a project.");
        return (project, BoardBearer.Device); // CB-1958: AuthHandler sends the device token and renews it after a 401
    }

    /// <summary>The project checkout: the configured folder, else the first agent folder on this machine.</summary>
    private static string? WorkDir(ClientConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.MergeWorker.WorkDir) && Directory.Exists(cfg.MergeWorker.WorkDir))
            return cfg.MergeWorker.WorkDir;
        foreach (var agent in cfg.Agents.Values)
        {
            if (!string.IsNullOrWhiteSpace(agent.WorkDir) && Directory.Exists(agent.WorkDir)) return agent.WorkDir;
        }
        return null;
    }

    /// <summary>
    /// The branch to merge and its tip. A source branch the folder has (the builder's <c>agent/&lt;handle&gt;</c>) wins;
    /// otherwise the latest approved commit is used. Refuses when the tip adds commits outside the approved range or a
    /// commit that does not carry the card key.
    /// </summary>
    private static async Task<(string Source, string Tip, string? Reason)> ResolveSourceAsync(string workDir, MergeWorkerTurn turn,
        CancellationToken ct)
    {
        // The folder may not have fetched the builder's branch yet (the merge worker fetches again before the push).
        _ = await GitAsync(workDir, ct, "fetch", "--quiet", "origin").ConfigureAwait(false);
        var branch = turn.SourceBranch;
        var branchTip = string.IsNullOrWhiteSpace(branch) ? null : await RevParseAsync(workDir, branch, ct).ConfigureAwait(false);
        var source = branch;
        if (branchTip is null && branch is { Length: > 0 })
        {
            branchTip = await RevParseAsync(workDir, "origin/" + branch, ct).ConfigureAwait(false);
            if (branchTip is not null) source = "origin/" + branch;
        }
        source = string.IsNullOrWhiteSpace(source) || branchTip is null ? turn.ApprovedRange.LastOrDefault() ?? "HEAD" : source;
        var tip = branchTip ?? (source == "HEAD" ? null : await RevParseAsync(workDir, source, ct).ConfigureAwait(false));
        if (tip is null) return (source, "", $"the approved commits are not in {workDir}: fetch the repository first");
        if (turn.ApprovedRange.Count == 0) return (source, tip, null);
        if (turn.ApprovedRange.Any(a => tip.StartsWith(a, StringComparison.OrdinalIgnoreCase)
                                        || a.StartsWith(tip, StringComparison.OrdinalIgnoreCase)))
            return (source, tip, null);

        // A descendant is allowed only when every extra commit carries the card key.
        var approvedTip = turn.ApprovedRange[^1];
        if (!await IsAncestorAsync(workDir, approvedTip, tip, ct).ConfigureAwait(false))
            return (source, tip, $"{source} is not the approved tip {approvedTip}: rebase it onto the target and hand it over again");
        var subjects = await SubjectsAsync(workDir, approvedTip, tip, ct).ConfigureAwait(false);
        var wrong = subjects.FirstOrDefault(s => !s.Contains(turn.Card, StringComparison.OrdinalIgnoreCase));
        if (wrong is not null)
            return (source, tip, $"{source} adds a commit that does not carry {turn.Card}: {wrong}");
        return (source, tip, null);
    }

    private static async Task<string?> RevParseAsync(string dir, string rev, CancellationToken ct)
    {
        var (code, output) = await GitAsync(dir, ct, "rev-parse", "--verify", rev + "^{commit}").ConfigureAwait(false);
        return code == 0 ? output.Trim() : null;
    }

    private static async Task<bool> IsAncestorAsync(string dir, string ancestor, string tip, CancellationToken ct)
    {
        var (code, _) = await GitAsync(dir, ct, "merge-base", "--is-ancestor", ancestor, tip).ConfigureAwait(false);
        return code == 0;
    }

    private static async Task<IReadOnlyList<string>> SubjectsAsync(string dir, string from, string to, CancellationToken ct)
    {
        var (code, output) = await GitAsync(dir, ct, "log", "--format=%s", $"{from}..{to}").ConfigureAwait(false);
        return code == 0 ? output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
    }

    /// <summary>EF migrations the squash adds (the names, not the paths), or "none".</summary>
    private static async Task<string> MigrationsAsync(MergeSpec? spec, string mergeCommit, CancellationToken ct)
    {
        if (spec is null) return "none";
        var (code, output) = await GitAsync(spec.WorkDir, ct, "diff", "--name-only", $"{mergeCommit}^", mergeCommit, "--",
            "src/Host/FSH.Starter.Migrations.PostgreSQL").ConfigureAwait(false);
        if (code != 0) return "none";
        var names = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(p => MigrationName().Match(p.Trim()))
            .Where(m => m.Success).Select(m => m.Groups["name"].Value).Distinct(StringComparer.Ordinal).ToList();
        return names.Count == 0 ? "none" : string.Join(", ", names);
    }

    private static async Task<(int Code, string Output)> GitAsync(string dir, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, InheritedHandles = [],
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEndAsync(ct);
        var error = p.StandardError.ReadToEndAsync(ct);
        try
        {
            var status = await p.WaitForExitStatusAsync(ct).ConfigureAwait(false);
            _ = await error.ConfigureAwait(false);
            return (status.ExitCode, await output.ConfigureAwait(false));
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

            return (-1, "");
        }
    }
}