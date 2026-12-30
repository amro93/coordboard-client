using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Microsoft.Extensions.Hosting;

namespace Coordboard.Client.Update;

/// <summary>CB-728: where the client reads its builds from (the board's feed; a fake in tests).</summary>
public interface IClientBuildFeed
{
    /// <summary>The build the board offers for this OS, or null when it offers none.</summary>
    Task<ClientBuildManifest?> LatestAsync(CancellationToken ct);

    /// <summary>Copies the build's zip into <paramref name="destination"/>.</summary>
    Task DownloadAsync(ClientBuildManifest build, Stream destination, CancellationToken ct);
}

/// <summary>CB-728: the board's feed, over the first enrolment's device connection (its server, project and device token).</summary>
public sealed class BoardClientBuildFeed(IServerApi api, IDeviceTokenSource tokens, ConfigStore config) : IClientBuildFeed
{
    /// <summary><c>win-x64</c>, <c>linux-x64</c>, <c>win-arm64</c>...: the feed's name for this machine.</summary>
    public static string Os =>
        $"{(OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux")}-{RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}";

    public async Task<ClientBuildManifest?> LatestAsync(CancellationToken ct)
    {
        var project = Project();
        var token = await tokens.GetAsync(ct).ConfigureAwait(false);
        return await api.GetLatestClientBuildAsync(token, project, Os, ct).ConfigureAwait(false);
    }

    public async Task DownloadAsync(ClientBuildManifest build, Stream destination, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(build);
        var project = Project();
        var token = await tokens.GetAsync(ct).ConfigureAwait(false);
        await api.DownloadClientBuildAsync(token, project, build.File, destination, ct).ConfigureAwait(false);
    }

    private string Project() => config.Current is { Project: { } p, DeviceId: not null }
        ? p
        : throw new InvalidOperationException("This client is not connected to a board project yet: connect it first.");
}

/// <summary>CB-728: what the running client is, for the update (its folder, version, process, how it was started).</summary>
public sealed record ClientUpdateContext(
    string CurrentDir,
    string? Version,
    int Pid,
    IReadOnlyList<string> Args,
    string WorkDir,
    int Port,
    string? PointerPath,
    string TempDir)
{
    /// <summary>CB-4183: why no other client can take over from this one (its keyring would be gone); null when one can.</summary>
    public string? CannotBeFollowed { get; init; }

    /// <summary>This process (its exe's folder, its arguments and the folder it was started in).</summary>
    public static ClientUpdateContext ForThisProcess(ConfigStore config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new ClientUpdateContext(
            ClientBuilds.Normalize(AppContext.BaseDirectory),
            AgentReportBuilder.ClientVersion,
            Environment.ProcessId,
            [.. Environment.GetCommandLineArgs().Skip(1)],
            StartDirectory ?? Environment.CurrentDirectory,
            config.Current.Port,
            ClientBuilds.PathFor(config.FilePath),
            Path.GetTempPath())
        {
            CannotBeFollowed = KeyringSession.Problem(),
        };
    }

    /// <summary>The working folder at start (Program sets it first thing; the client may change folders later).</summary>
    public static string? StartDirectory { get; set; }
}

/// <summary>CB-728: starts the new build's helper and stops this client (a fake in tests).</summary>
public interface IUpdateLauncher
{
    /// <summary>CB-2684: runs the new build once; null when it starts and answers <paramref name="version"/>, otherwise why not.</summary>
    Task<string?> TryBuildAsync(string exe, string version, CancellationToken ct);

    /// <summary>Starts <paramref name="exe"/> hidden, with the trampoline off; it outlives this client.</summary>
    void StartHelper(string exe, IReadOnlyList<string> args, string workDir);

    /// <summary>Asks this client to stop cleanly (the Ctrl-C / service-stop path), after the answer has gone out.</summary>
    void StopClient();
}

/// <summary>The real launcher.</summary>
public sealed class ProcessUpdateLauncher(IHostApplicationLifetime lifetime) : IUpdateLauncher
{
    public Task<string?> TryBuildAsync(string exe, string version, CancellationToken ct) => BuildTrial.RunAsync(exe, version, BuildTrial.Timeout, ct);

    public void StartHelper(string exe, IReadOnlyList<string> args, string workDir)
    {
        ArgumentNullException.ThrowIfNull(args);
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workDir, InheritedHandles = [] };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        psi.Environment[ClientBuilds.NoTrampolineVariable] = "1";
        _ = Process.StartAndForget(psi);
    }

    public void StopClient() => _ = Task.Run(async () =>
    {
        await Task.Delay(TimeSpan.FromSeconds(1.5)).ConfigureAwait(false);
        lifetime.StopApplication();
    });
}

/// <summary>CB-728: what an update request did, for the console and the CLI.</summary>
public sealed record ClientUpdateResult(string Outcome, string Detail, string? Current, string? Latest, string? NewDir = null);

public static class ClientUpdateResults
{
    /// <summary>The new build is unpacked and its helper started; this client is stopping.</summary>
    public const string Updating = "updating";
    public const string UpToDate = "up-to-date";
    public const string NoBuild = "no-build";
    public const string Busy = "busy";
    public const string Failed = "failed";
}

/// <summary>CB-728: the console's "is there a newer build" answer.</summary>
public sealed record ClientUpdateAvailability(
    string? Current, ClientBuildManifest? Latest, bool UpdateAvailable, bool Updating, ClientUpdateOutcome? LastUpdate, string? Error);

/// <summary>
/// CB-728: updates the client from the board: reads the feed, downloads the zip, checks its size and SHA-256, unpacks it
/// into a NEW sibling folder (never over the running one), runs the new build once (CB-2684: a build that can't start never
/// stops this client), starts its hidden <c>update-apply</c> helper and asks this client to stop cleanly. The helper switches the pointer, starts the new build the way this one was started
/// and rolls back when it does not come up (<see cref="UpdateApplier"/>).
/// </summary>
public sealed class ClientUpdater(IClientBuildFeed feed, IUpdateLauncher launcher, ClientUpdateContext context, ActivityLog? log = null)
{
    public const string FolderPrefix = "coordboard-cb-client-";
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);
    private int _running;

    public bool IsUpdating => Volatile.Read(ref _running) == 1;

    public ClientUpdateContext Context => context;

    public async Task<ClientUpdateAvailability> AvailableAsync(CancellationToken ct = default)
    {
        var last = ClientBuilds.Read(context.PointerPath)?.LastUpdate;
        try
        {
            var latest = await feed.LatestAsync(ct).ConfigureAwait(false);
            return new ClientUpdateAvailability(context.Version, latest, latest is not null && !SameVersion(latest.Version, context.Version), IsUpdating, last, null);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new ClientUpdateAvailability(context.Version, null, false, IsUpdating, last, e.Message);
        }
    }

    public async Task<ClientUpdateResult> UpdateAsync(CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return new ClientUpdateResult(ClientUpdateResults.Busy, "An update is already running.", context.Version, null);
        }

        var stopping = false;
        string? zip = null;
        string? untried = null;
        ClientBuildManifest? build = null;
        try
        {
            build = await feed.LatestAsync(ct).ConfigureAwait(false);
            if (build is null)
            {
                return new ClientUpdateResult(ClientUpdateResults.NoBuild, "The board offers no client build for this machine.", context.Version, null);
            }

            if (Invalid(build) is { } bad)
            {
                return Failed(build, $"The board's build feed is not valid: {bad}.");
            }

            if (SameVersion(build.Version, context.Version))
            {
                return new ClientUpdateResult(ClientUpdateResults.UpToDate, $"Already up to date ({context.Version}).", context.Version, build.Version);
            }

            if (context.PointerPath is null)
            {
                return Failed(build, "This client has no client.json folder to keep its build pointer in.");
            }

            if (context.CannotBeFollowed is { } alone)
            {
                return Refused(build, alone);
            }

            log?.Write(LogKinds.Info, null, $"update: downloading {build.File} ({build.Version})");
            Directory.CreateDirectory(context.TempDir);
            zip = Path.Combine(context.TempDir, $"coordboard-client-{Guid.NewGuid():N}.zip");
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(DownloadTimeout);
                var file = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await using (file.ConfigureAwait(false))
                {
                    await feed.DownloadAsync(build, file, timeout.Token).ConfigureAwait(false);
                }
            }

            if (Verify(zip, build.Size, build.Sha256) is { } mismatch)
            {
                return Failed(build, $"The downloaded build was refused: {mismatch}. Nothing was changed.");
            }

            var newDir = NewBuildFolder(context.CurrentDir, build.Version, Directory.Exists);
            Unpack(zip, newDir, context.CurrentDir);
            untried = newDir;
            log?.Write(LogKinds.Info, null, $"update: {build.Version} unpacked into {newDir}");
            if (await launcher.TryBuildAsync(ClientBuilds.ExeIn(newDir), build.Version, ct).ConfigureAwait(false) is { } reason)
            {
                return Refused(build, $"the new build was tried before the running client stopped, and {reason}");
            }

            untried = null;

            var helperArgs = new UpdateApplyArgs(context.CurrentDir, newDir, context.Pid, context.WorkDir, context.Port, context.PointerPath,
                context.Version ?? "unknown", build.Version, context.Args).ToArgs();
            launcher.StartHelper(ClientBuilds.ExeIn(newDir), helperArgs, newDir);
            stopping = true;
            launcher.StopClient();
            log?.Write(LogKinds.Info, null, $"update: stopping to start {build.Version}; agents come back on their conversations");
            return new ClientUpdateResult(ClientUpdateResults.Updating,
                $"Updating to {build.Version}: the client stops now and the new build starts in a new window. If it does not start, the current build comes back.",
                context.Version, build.Version, newDir);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log?.Write(LogKinds.Error, null, $"update failed: {e.Message}");
            return Failed(build, $"The update failed: {e.Message}. Nothing was changed.");
        }
        finally
        {
            if (zip is not null)
            {
                TryDelete(zip);
            }

            if (untried is not null)
            {
                RemoveBuild(untried);
            }

            if (!stopping)
            {
                Volatile.Write(ref _running, 0);
            }
        }
    }

    /// <summary>CB-2684: the new build can't run here: this client goes on, and the board hears why like for a rollback.</summary>
    private ClientUpdateResult Refused(ClientBuildManifest build, string why)
    {
        log?.Write(LogKinds.Error, null, $"update to {build.Version} refused: {why}");
        try
        {
            var pointer = ClientBuilds.Read(context.PointerPath) ?? new ClientBuildPointer(context.CurrentDir, null, null);
            ClientBuilds.Write(context.PointerPath!, pointer with
            {
                LastUpdate = new ClientUpdateOutcome(context.Version ?? "unknown", build.Version, ClientUpdateOutcomes.RolledBack, why, DateTimeOffset.UtcNow),
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Write(LogKinds.Error, null, $"update: the outcome could not be saved, so the board does not get it: {e.Message}");
        }

        return Failed(build, $"The update to {build.Version} was refused: {why}. The running client keeps running.");
    }

    private void RemoveBuild(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Write(LogKinds.Error, null, $"update: could not remove {dir}: {e.Message}");
        }
    }

    private ClientUpdateResult Failed(ClientBuildManifest? build, string detail) =>
        new(ClientUpdateResults.Failed, detail, context.Version, build?.Version);

    /// <summary>Two versions name the same build: the same <c>x.y.z+sha7</c>, or the same 7-character commit.</summary>
    public static bool SameVersion(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        if (string.Equals(AgentReportBuilder.ShortVersion(a.Trim()), AgentReportBuilder.ShortVersion(b.Trim()), StringComparison.OrdinalIgnoreCase)) return true;
        var ca = Commit(a);
        var cb = Commit(b);
        return ca is { Length: >= 7 } && cb is { Length: >= 7 } && string.Equals(ca, cb, StringComparison.OrdinalIgnoreCase);
    }

    private static string? Commit(string v)
    {
        var plus = v.IndexOf('+', StringComparison.Ordinal);
        var c = (plus < 0 ? v : v[(plus + 1)..]).Trim();
        return c.Length >= 7 && c.All(char.IsAsciiHexDigit) ? c[..7] : null;
    }

    private static string? Invalid(ClientBuildManifest b)
    {
        if (string.IsNullOrWhiteSpace(b.Version)) return "no version";
        if (string.IsNullOrWhiteSpace(b.File) || b.File.IndexOfAny(['/', '\\', ':']) >= 0 || b.File.Contains("..", StringComparison.Ordinal)) return "a bad file name";
        if (b.Size <= 0) return "no size";
        if (b.Sha256 is not { Length: 64 } || !b.Sha256.All(char.IsAsciiHexDigit)) return "no SHA-256";
        return null;
    }

    /// <summary>Null when the file has the size and SHA-256 the feed named; otherwise why not (and the file is deleted).</summary>
    public static string? Verify(string file, long size, string sha256)
    {
        ArgumentNullException.ThrowIfNull(sha256);
        string? problem;
        var length = new FileInfo(file).Length;
        if (length != size)
        {
            problem = $"its size is {length.ToString(CultureInfo.InvariantCulture)} bytes, the board said {size.ToString(CultureInfo.InvariantCulture)}";
        }
        else
        {
            using var stream = File.OpenRead(file);
            var actual = Convert.ToHexStringLower(SHA256.HashData(stream));
            problem = string.Equals(actual, sha256.Trim(), StringComparison.OrdinalIgnoreCase) ? null : "its SHA-256 does not match the board's";
        }

        if (problem is not null)
        {
            TryDelete(file);
        }

        return problem;
    }

    /// <summary>
    /// A new folder next to <paramref name="currentDir"/> for <paramref name="version"/>: <c>coordboard-cb-client-&lt;sha7&gt;</c>,
    /// with <c>-2</c>, <c>-3</c>... when that name is taken (an existing folder is never reused or overwritten).
    /// </summary>
    public static string NewBuildFolder(string currentDir, string version, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(exists);
        var parent = Path.GetDirectoryName(ClientBuilds.Normalize(currentDir)) ?? ClientBuilds.Normalize(currentDir);
        var tag = Commit(version) ?? new string([.. version.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '-')]);
        var name = FolderPrefix + tag;
        var candidate = Path.Combine(parent, name);
        for (var n = 2; exists(candidate) || ClientBuilds.SameDir(candidate, currentDir); n++)
        {
            candidate = Path.Combine(parent, $"{name}-{n.ToString(CultureInfo.InvariantCulture)}");
        }

        return candidate;
    }

    /// <summary>
    /// Unpacks the build zip into <paramref name="targetDir"/>, a folder that must not exist yet and must not be (or be inside)
    /// the running build's folder. Every entry is checked before anything is written: one that would land outside the
    /// folder refuses the whole zip. A zip whose files sit in one top folder is unpacked from inside it. The build must
    /// have the client's exe. Unpacked into a temp folder first and moved into place, so a half build is never left.
    /// </summary>
    public static void Unpack(string zipPath, string targetDir, string runningDir)
    {
        var target = ClientBuilds.Normalize(targetDir);
        var running = ClientBuilds.Normalize(runningDir);
        if (ClientBuilds.SameDir(target, running) || IsInside(target, running))
        {
            throw new InvalidOperationException("the new build would be unpacked into the running client's folder");
        }

        if (Directory.Exists(target) || File.Exists(target))
        {
            throw new InvalidOperationException($"{target} already exists");
        }

        using var archive = ZipFile.OpenRead(zipPath);
        var names = archive.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
        var strip = CommonTopFolder(names);
        var partial = $"{target}.partial-{Guid.NewGuid():N}";
        var plan = new List<(ZipArchiveEntry Entry, string Path, bool IsDir)>();
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (strip is not null) name = name[strip.Length..];
            if (name.Length == 0) continue;
            var isDir = name.EndsWith('/');
            var dest = Path.GetFullPath(Path.Combine(partial, name.TrimEnd('/')));
            if (Path.IsPathRooted(name) || name.Contains(':', StringComparison.Ordinal) || !IsInside(dest, partial))
            {
                throw new InvalidDataException($"the build's zip has an entry outside its folder ({entry.FullName}); it was refused");
            }

            plan.Add((entry, dest, isDir));
        }

        if (!plan.Any(p => !p.IsDir && string.Equals(Path.GetRelativePath(partial, p.Path), ClientBuilds.ExeName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException($"the build's zip has no {ClientBuilds.ExeName}");
        }

        try
        {
            Directory.CreateDirectory(partial);
            foreach (var (entry, dest, isDir) in plan)
            {
                if (isDir)
                {
                    Directory.CreateDirectory(dest);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, overwrite: false);
            }

            if (!OperatingSystem.IsWindows())
            {
                var exe = ClientBuilds.ExeIn(partial);
                File.SetUnixFileMode(exe, File.GetUnixFileMode(exe) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }

            Directory.Move(partial, target);
        }
        catch
        {
            try
            {
                if (Directory.Exists(partial)) Directory.Delete(partial, recursive: true);
            }
            catch (IOException)
            {
                // best effort: a leftover partial folder is never used
            }

            throw;
        }
    }

    private static bool IsInside(string path, string dir)
    {
        var d = ClientBuilds.Normalize(dir) + Path.DirectorySeparatorChar;
        return ClientBuilds.Normalize(path).StartsWith(d, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>"x/" when every entry sits in the one top folder x and the exe is not at the root; else null.</summary>
    private static string? CommonTopFolder(IReadOnlyList<string> names)
    {
        if (names.Count == 0 || names.Any(n => string.Equals(n, ClientBuilds.ExeName, StringComparison.OrdinalIgnoreCase))) return null;
        var first = names[0];
        var slash = first.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0) return null;
        var top = first[..(slash + 1)];
        return top != "../" && names.All(n => n.StartsWith(top, StringComparison.Ordinal)) ? top : null;
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // a temp file; the OS cleans it up
        }
    }
}
