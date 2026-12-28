using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Coordboard.Client.Update;

/// <summary>CB-728: what the last update did, written by the <c>update-apply</c> helper and reported once by the next client.</summary>
public sealed record ClientUpdateOutcome(string From, string To, string Outcome, string? Reason, DateTimeOffset At, bool Reported = false);

/// <summary>CB-728: the outcomes of <see cref="ClientUpdateOutcome.Outcome"/>.</summary>
public static class ClientUpdateOutcomes
{
    /// <summary>The new build started and answered with its version.</summary>
    public const string Updated = "updated";

    /// <summary>The new build did not start (or did not answer in time): the previous build runs again.</summary>
    public const string RolledBack = "rolled_back";
}

/// <summary>
/// CB-728: <c>client-build.json</c> next to client.json: the build folder that runs (<paramref name="Active"/>), the one
/// before it (a rollback target) and the last update's outcome.
/// </summary>
public sealed record ClientBuildPointer(string Active, string? Previous, ClientUpdateOutcome? LastUpdate);

/// <summary>
/// CB-728: the client's builds live side by side in their own folders (<c>coordboard-cb-client-&lt;sha&gt;</c>); one pointer
/// file names the active one. Every build starts with a trampoline: a start script, an MCP setting or a terminal tab that
/// names an older build's exe runs the active build instead, with the same arguments and console, so an update never
/// needs a start-script edit (CB-693).
/// </summary>
public static class ClientBuilds
{
    public const string FileName = "client-build.json";

    /// <summary>Set for a child the trampoline started (and for the update helper): no second hop.</summary>
    public const string NoTrampolineVariable = "COORDBOARD_NO_TRAMPOLINE";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>The client's executable name on this OS.</summary>
    public static string ExeName => OperatingSystem.IsWindows() ? "coordboard-client.exe" : "coordboard-client";

    public static string ExeIn(string dir) => Path.Combine(dir, ExeName);

    /// <summary>
    /// What starts the build in <paramref name="dir"/>, or null when nothing does: its exe or, for a .NET tool (CB-3446), the
    /// command dotnet made for it. A tool's folder (<c>~/.dotnet/tools/.store/coordboard-client/.../any</c>) has only the dll;
    /// the command is beside <c>.store</c>.
    /// </summary>
    public static string? StartFileIn(string dir, Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(fileExists);
        var exe = ExeIn(dir);
        if (fileExists(exe)) return exe;
        if (!fileExists(Path.Combine(dir, "coordboard-client.dll"))) return null; // removed, or another tool version by now
        for (var d = new DirectoryInfo(Normalize(dir)); d.Parent is { } parent; d = parent)
        {
            if (d.Name == ".store") return fileExists(ExeIn(parent.FullName)) ? ExeIn(parent.FullName) : null;
        }

        return null;
    }

    /// <summary>The pointer file next to <paramref name="configPath"/> (client.json); null when the config has no file.</summary>
    public static string? PathFor(string? configPath) =>
        string.IsNullOrWhiteSpace(configPath) ? null : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? ".", FileName);

    /// <summary>The pointer, or null when there is none or it can't be read (a broken pointer never stops the client).</summary>
    public static ClientBuildPointer? Read(string? path)
    {
        if (path is null || !File.Exists(path)) return null;
        try
        {
            var p = JsonSerializer.Deserialize<ClientBuildPointer>(File.ReadAllText(path), Json);
            return p is { Active.Length: > 0 } ? p : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Writes the pointer atomically: a temp file next to it, then a move over the old one.</summary>
    public static void Write(string path, ClientBuildPointer pointer)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(pointer);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".");
        var temp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(pointer, Json));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Sets <see cref="ClientUpdateOutcome.Reported"/> on the last update (the board has it).</summary>
    public static void MarkReported(string path)
    {
        if (Read(path) is { LastUpdate: { Reported: false } last } p)
        {
            Write(path, p with { LastUpdate = last with { Reported = true } });
        }
    }

    /// <summary>
    /// The exe the trampoline should run instead of this one, or null to run here: there is a pointer, its active build
    /// is another folder than <paramref name="currentDir"/>, that build can be started, and the trampoline is not switched
    /// off (<see cref="NoTrampolineVariable"/>). Pure, for tests.
    /// </summary>
    public static string? TrampolineTarget(ClientBuildPointer? pointer, string currentDir, bool disabled, Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(fileExists);
        if (disabled || pointer is null || string.IsNullOrWhiteSpace(pointer.Active)) return null;
        if (SameDir(pointer.Active, currentDir)) return null;
        return StartFileIn(pointer.Active, fileExists);
    }

    public static bool SameDir(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public static string Normalize(string dir) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));

    /// <summary>
    /// The trampoline itself: runs <paramref name="exe"/> with the same arguments, the same console and stdio (nothing
    /// redirected) and returns its exit code. Ctrl-C reaches both; this process only waits for the child to finish.
    /// </summary>
    public static int Run(string exe, IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Environment.CurrentDirectory, InheritedHandles = [] };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        psi.Environment[NoTrampolineVariable] = "1";
        Console.CancelKeyPress += (_, e) => e.Cancel = true; // the child handles Ctrl-C; this one waits for it
        using var child = Process.Start(psi)!;
        return child.WaitForExitStatus().ExitCode;
    }
}
