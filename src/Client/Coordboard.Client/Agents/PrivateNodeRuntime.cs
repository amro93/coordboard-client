using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Coordboard.Client.Agents;

/// <summary>CB-2286: a private Node.js the client can run: its program, its npm (a script the program runs) and where it is.</summary>
public sealed record PrivateNode(string Version, string Directory, string NodePath, string NpmCliPath);

/// <summary>CB-2286: the private Node.js could not be installed; the message names the cause (the doctor shows it).</summary>
public sealed class PrivateNodeException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// CB-2286: a private copy of a pinned Node.js LTS in the client's own data folder, installed only as the Claude ACP
/// adapter's prerequisite. It comes from the official nodejs.org archive and its SHA-256 (pinned here, from the release's
/// SHASUMS256.txt) is checked before anything is unpacked. It needs no admin rights and never touches the person's own
/// Node.js, PATH or global npm packages. It is unpacked and tried in a staging folder and moved into place last, so a
/// failed install leaves nothing behind.
/// </summary>
public sealed class PrivateNodeRuntime(HttpClient http, IProcessRunner runner, string? platform = null, IReadOnlyDictionary<string, string>? checksums = null)
{
    /// <summary>The pinned Node.js 24 LTS (docs/dev/cli-versions.md). Change it together with <see cref="Checksums"/>.</summary>
    public const string Version = "24.24.0";

    public const string DistUrl = "https://nodejs.org/dist/";

    private const string StagingPrefix = ".staging-";

    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The archive's SHA-256 per platform, from https://nodejs.org/dist/v24.24.0/SHASUMS256.txt.</summary>
    public static readonly IReadOnlyDictionary<string, string> Checksums = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["linux-x64"] = "dde10a3a9dc4b3a942ecd0aef322dd9ed3ad869eebe7988cfba8101efd6ea937",
        ["linux-arm64"] = "b6f6681e3560e4d61ffbcd6686e25640624276f4b6b28015647bbeee0fb9a5a8",
        ["darwin-x64"] = "584e8ea7a28ae61bd74d550c23883026b6febf7c0def35588a0ff62128875272",
        ["darwin-arm64"] = "a729e07b7a04780eaf657544ab0a6d6c25a64a06f835cbc4caf50d9fe4126e14",
        ["win-x64"] = "97cde0e6f2bfc44422cdb37ea507ca06f257b8bd70852ee532d44684e46561fc",
        ["win-arm64"] = "e182bd1026a6811c5ef22d8380dcc0bbb78006f752ee911f830f9b418e0da22f",
    };

    private readonly string _platform = platform ?? CurrentPlatform();
    private readonly IReadOnlyDictionary<string, string> _checksums = checksums ?? Checksums;

    /// <summary>This computer as nodejs.org names it ("linux-x64"); a system with no official build keeps its own name.</summary>
    internal static string CurrentPlatform()
    {
        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "darwin" : OperatingSystem.IsLinux() ? "linux" : "other";
        var name = os + "-" + RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        // The official Linux builds need glibc; on musl (Alpine) they do not start.
        return OperatingSystem.IsLinux() && RuntimeInformation.RuntimeIdentifier.Contains("musl", StringComparison.OrdinalIgnoreCase)
            ? name + "-musl"
            : name;
    }

    public static string ArchiveName(string platform) =>
        $"node-v{Version}-{platform}" + (platform.StartsWith("win-", StringComparison.Ordinal) ? ".zip" : ".tar.gz");

    /// <summary>The installed private Node.js under <paramref name="root"/>, or null.</summary>
    public PrivateNode? Find(string root) => At(Path.Combine(root, FolderName));

    /// <summary>The private Node.js, installed first when it is not there. Throws <see cref="PrivateNodeException"/> with the cause.</summary>
    public async Task<PrivateNode> EnsureAsync(string root, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (Find(root) is { } present && await RunsAsync(present, ct).ConfigureAwait(false)) return present;
        if (!_checksums.TryGetValue(_platform, out var expected))
        {
            throw new PrivateNodeException($"Node.js {Version} has no official build for this system ({_platform}). Install Node.js 22 or newer yourself.");
        }

        var staging = Path.Combine(root, StagingPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            RemoveStaging(root); // left by a client that was killed while it installed
            Directory.CreateDirectory(staging);
            var archive = Path.Combine(staging, ArchiveName(_platform));
            var actual = await DownloadAsync(archive, ct).ConfigureAwait(false);
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new PrivateNodeException(
                    $"the Node.js {Version} archive from nodejs.org has the wrong SHA-256 (expected {expected}, got {actual}); it was deleted and nothing was installed.");
            }

            var unpacked = Path.Combine(staging, "unpacked");
            Directory.CreateDirectory(unpacked);
            await UnpackAsync(archive, unpacked, ct).ConfigureAwait(false);
            var folder = Path.Combine(unpacked, FolderName);
            var node = At(folder) ?? throw new PrivateNodeException($"the Node.js {Version} archive does not hold node and npm where they are expected; nothing was installed.");
            if (!await RunsAsync(node, ct).ConfigureAwait(false))
            {
                throw new PrivateNodeException($"Node.js {Version} for {_platform} does not run on this system; nothing was installed. Install Node.js 22 or newer yourself.");
            }

            var target = Path.Combine(root, FolderName);
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true); // a copy that no longer runs
            Directory.Move(folder, target);
            return At(target)!;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PrivateNodeException($"downloading Node.js {Version} from nodejs.org took longer than {DownloadTimeout.TotalMinutes:0} minutes; nothing was installed.");
        }
        catch (HttpRequestException e)
        {
            throw new PrivateNodeException($"Node.js {Version} could not be downloaded from nodejs.org ({e.Message}); nothing was installed.", e);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new PrivateNodeException($"Node.js {Version} could not be installed in {root} ({e.Message}); nothing was installed.", e);
        }
        finally
        {
            Remove(staging);
        }
    }

    private string FolderName => $"node-v{Version}-{_platform}";

    private PrivateNode? At(string folder)
    {
        var windows = _platform.StartsWith("win-", StringComparison.Ordinal);
        var node = windows ? Path.Combine(folder, "node.exe") : Path.Combine(folder, "bin", "node");
        var npm = windows
            ? Path.Combine(folder, "node_modules", "npm", "bin", "npm-cli.js")
            : Path.Combine(folder, "lib", "node_modules", "npm", "bin", "npm-cli.js");
        return File.Exists(node) && File.Exists(npm) ? new PrivateNode(Version, folder, node, npm) : null;
    }

    private async Task<bool> RunsAsync(PrivateNode node, CancellationToken ct)
    {
        var spec = new ProcessSpec(node.NodePath, ["--version"], node.Directory, new Dictionary<string, string>(StringComparer.Ordinal), null);
        var (exit, lines) = await CliInstallCatalog.RunAsync(runner, spec, VersionTimeout, ct).ConfigureAwait(false);
        return exit == 0 && lines.Any(l => l.Trim() == "v" + Version);
    }

    /// <summary>Saves the archive and returns its SHA-256.</summary>
    private async Task<string> DownloadAsync(string file, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(DownloadTimeout); // the shared HttpClient has no timeout of its own
        using var response = await http.GetAsync(new Uri($"{DistUrl}v{Version}/{ArchiveName(_platform)}"), HttpCompletionOption.ResponseHeadersRead, limit.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var body = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
        await using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(buffer, limit.Token).ConfigureAwait(false)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), limit.Token).ConfigureAwait(false);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static async Task UnpackAsync(string archive, string folder, CancellationToken ct)
    {
        if (archive.EndsWith(".zip", StringComparison.Ordinal))
        {
            await Task.Run(() => ZipFile.ExtractToDirectory(archive, folder), ct).ConfigureAwait(false);
            return;
        }

        await using var file = File.OpenRead(archive);
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
        await TarFile.ExtractToDirectoryAsync(gzip, folder, overwriteFiles: false, ct).ConfigureAwait(false);
    }

    private static void RemoveStaging(string root)
    {
        foreach (var old in Directory.EnumerateDirectories(root, StagingPrefix + "*")) Remove(old);
    }

    private static void Remove(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A file still held (a virus scan): the next install removes the staging folder.
        }
    }
}
