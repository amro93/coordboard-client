using System.Globalization;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;

namespace Coordboard.Client.Security;

/// <summary>
/// CB-4427: the client's CLI secret for a command in another D-Bus session than the client's. On a Linux computer without a
/// desktop the client runs in a session of its own, which holds its keyring; a shell beside it finds no secret there. When
/// this shell's own keyring has none, the secret is read once more over the message bus of the client that runs with the same
/// client.json, as the guide tells a person to do by hand (<see cref="LocalClientMessage.TakeBus"/>). Only the bus of a
/// process of the same user is taken, so it opens nothing this user could not open before; the address is given to that one
/// lookup only and is not kept.
/// </summary>
internal static class RunningClientKeyring
{
    private const string BusVariable = "DBUS_SESSION_BUS_ADDRESS";

    public static async Task<string?> CliSecretAsync(ConfigStore config, int port, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        var key = CredentialKeys.CliSecret(port);
        if (await CredentialVault.ForCurrentOs().GetStringAsync(key, ct).ConfigureAwait(false) is { } own)
        {
            return own;
        }

        return OperatingSystem.IsLinux() && ClientPid(config.FilePath, port) is { } pid
               && Bus(pid, Environment.ProcessId, Read) is { } bus && bus != Environment.GetEnvironmentVariable(BusVariable)
            ? await new CredentialVault(new SecretToolCredentialStore(new SystemCommandRunner(bus))).GetStringAsync(key, ct).ConfigureAwait(false)
            : null;
    }

    /// <summary>The process of the client that runs with this client.json and listens on <paramref name="port"/>, or null.</summary>
    internal static int? ClientPid(string? configPath, int port) =>
        configPath is not null && ListeningPort.ReadFile(configPath) is { } entry && entry.Port == port && ClientInstanceLock.IsHeld(configPath)
            ? entry.Pid
            : null;

    /// <summary>
    /// The message bus in the environment of <paramref name="pid"/>, or null: it has none, can't be read, or belongs to another
    /// user than <paramref name="self"/> (root may read every process, but must not go to another user's keyring by itself).
    /// </summary>
    /// <param name="pid">The client.</param>
    /// <param name="self">This process.</param>
    /// <param name="read">A file of <c>/proc/N</c>, or null.</param>
    internal static string? Bus(int pid, int self, Func<int, string, string?> read)
    {
        if (User(read(pid, "status")) is not { } owner || owner != User(read(self, "status")))
        {
            return null;
        }

        var entry = read(pid, "environ")?.Split('\0').FirstOrDefault(e => e.StartsWith(BusVariable + "=", StringComparison.Ordinal));
        return entry?[(BusVariable.Length + 1)..] is { Length: > 0 } bus ? bus : null;
    }

    /// <summary>The user ids in a <c>/proc/N/status</c> (real, effective, saved, file system).</summary>
    private static string? User(string? status) =>
        status?.Split('\n').FirstOrDefault(l => l.StartsWith("Uid:", StringComparison.Ordinal))?.Trim();

    private static string? Read(int pid, string file)
    {
        try
        {
            return File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/{file}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null; // it ended, or this user may not look
        }
    }
}
