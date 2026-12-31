using System.Diagnostics;
using System.Text;

namespace Coordboard.Client.Security;

/// <summary>Runs a helper CLI. Secrets go through stdin only, never the argument list (visible to other processes).</summary>
public interface ICommandRunner
{
    Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> args, string? stdin, CancellationToken ct);
}

public sealed record CommandResult(int ExitCode, string StdOut, string StdErr);

/// <param name="sessionBus">CB-4427: the D-Bus session the helper is started in; null: this process's own.</param>
public sealed class SystemCommandRunner(string? sessionBus = null) : ICommandRunner
{
    public async Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> args, string? stdin, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            InheritedHandles = [],
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        if (sessionBus is not null)
        {
            psi.Environment["DBUS_SESSION_BUS_ADDRESS"] = sessionBus;
        }

        using var p = Process.Start(psi)!;
        // Drain the output pipes while stdin is written, then wait for the exit status.
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        if (stdin is not null)
        {
            await p.StandardInput.WriteAsync(stdin.AsMemory(), ct);
        }

        p.StandardInput.Close();
        try
        {
            var status = await p.WaitForExitStatusAsync(ct);
            return new CommandResult(status.ExitCode, await outTask, await errTask);
        }
        catch (OperationCanceledException)
        {
            // CB-1255: a helper waiting on a locked keyring's unlock prompt must not outlive the caller that gave up on it.
            try { p.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* already exited */ }

            throw;
        }
    }
}

/// <summary>macOS login keychain through the <c>security</c> CLI (generic passwords, service "coordboard").</summary>
public sealed class MacKeychainCredentialStore(ICommandRunner runner) : ICredentialStore
{
    private const string Service = "coordboard";

    public string Name => "macOS Keychain";

    public string Requirements => "the security tool and an unlocked login keychain";

    public async Task<byte[]?> GetAsync(string key, CancellationToken ct = default)
    {
        var r = await runner.RunAsync("security", ["find-generic-password", "-s", Service, "-a", key, "-w"], null, ct);
        if (r.ExitCode != 0)
        {
            return null; // 44 = not found
        }

        return Convert.FromBase64String(r.StdOut.Trim());
    }

    public async Task SetAsync(string key, byte[] secret, CancellationToken ct = default)
    {
        ValidateKey(key);
        // `security -i` reads commands from stdin, so the secret never appears on a command line.
        var command = $"add-generic-password -U -s {Service} -a \"{key}\" -l \"coordboard {key}\" -w {Convert.ToBase64String(secret)}\n";
        var r = await runner.RunAsync("security", ["-i"], command, ct);
        if (r.ExitCode != 0 || r.StdErr.Contains("error", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Keychain write failed: {Base64Url.Without(r.StdErr, secret)}");
        }
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        var r = await runner.RunAsync("security", ["delete-generic-password", "-s", Service, "-a", key], null, ct);
        return r.ExitCode == 0;
    }

    private static void ValidateKey(string key)
    {
        if (key.Any(c => c is '"' or '\n' or '\r' or '\\'))
        {
            throw new ArgumentException("Credential key contains characters the keychain command cannot take.", nameof(key));
        }
    }
}

/// <summary>
/// Linux Secret Service through <c>secret-tool</c> (libsecret): attributes service=coordboard, account=key. CB-1624: on a
/// machine without secret-tool (a headless server) a read finds nothing and a write says what to install, instead of the
/// process start failing with a bare "No such file or directory".
/// </summary>
public sealed class SecretToolCredentialStore(ICommandRunner runner) : ICredentialStore
{
    public const string NotInstalled = "secret-tool is not installed: install libsecret-tools (Debian/Ubuntu) or libsecret (Fedora) to keep client secrets in the Secret Service";

    public string Name => "Secret Service (secret-tool)";

    public string Requirements =>
        "secret-tool (libsecret-tools on Debian and Ubuntu) and a running, unlocked Secret Service keyring such as GNOME Keyring "
        + "or KDE Wallet in your session";

    public async Task<byte[]?> GetAsync(string key, CancellationToken ct = default)
    {
        var r = await RunAsync(["lookup", "service", "coordboard", "account", key], null, ct).ConfigureAwait(false);
        if (r.ExitCode != 0 || string.IsNullOrWhiteSpace(r.StdOut))
        {
            return null;
        }

        return Convert.FromBase64String(r.StdOut.Trim());
    }

    public async Task SetAsync(string key, byte[] secret, CancellationToken ct = default)
    {
        var r = await RunAsync(["store", $"--label=coordboard {key}", "service", "coordboard", "account", key], Convert.ToBase64String(secret), ct)
            .ConfigureAwait(false);
        if (r.ExitCode != 0)
        {
            throw new InvalidOperationException($"secret-tool store failed: {Base64Url.Without(r.StdErr, secret)}");
        }
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        var existed = await GetAsync(key, ct).ConfigureAwait(false) is not null;
        var r = await RunAsync(["clear", "service", "coordboard", "account", key], null, ct).ConfigureAwait(false);
        return existed && r.ExitCode == 0;
    }

    private async Task<CommandResult> RunAsync(IReadOnlyList<string> args, string? stdin, CancellationToken ct)
    {
        try
        {
            return await runner.RunAsync("secret-tool", args, stdin, ct).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new CommandResult(127, "", NotInstalled); // 127: the shell's "command not found"
        }
    }
}

internal static class Base64Url
{
    /// <summary>CB-1968: a helper's error text without the secret it was given, should it repeat its input.</summary>
    public static string Without(string text, byte[] secret) =>
        (secret.Length == 0 ? text : text.Replace(Convert.ToBase64String(secret), "***", StringComparison.Ordinal)).Trim();

    public static string Encode(ReadOnlySpan<byte> data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Encode(string text) => Encode(Encoding.UTF8.GetBytes(text));

    public static byte[] Decode(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + ((4 - (s.Length % 4)) % 4), '=');
        return Convert.FromBase64String(s);
    }
}
