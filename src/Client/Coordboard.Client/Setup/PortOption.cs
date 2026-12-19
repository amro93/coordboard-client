using System.Globalization;
using System.Net.Sockets;
using Coordboard.Client.Config;

namespace Coordboard.Client.Setup;

/// <summary>The outcome of reading (and applying) a <c>--port N</c> option.</summary>
public sealed record PortOptionResult(bool Ok, int Port, bool Requested, string? Error);

/// <summary>
/// The local port setting shared by <c>serve</c>, <c>connect</c> and <c>setup</c>: <c>--port N</c> is a whole number
/// from 1024 to 65535, saved in client.json, and refused when another program already listens on it on 127.0.0.1 (a
/// coordboard-client already there is handled as "already running" by the caller, not as a conflict).
/// </summary>
public static class PortOption
{
    public const int Min = 1024;
    public const int Max = 65535;

    /// <summary>Reads <c>--port N</c> from <paramref name="args"/>; null when the option is absent.</summary>
    public static bool TryRead(string[] args, out int? port, out string? error)
    {
        port = null;
        error = null;
        var i = Array.IndexOf(args, "--port");
        if (i < 0)
        {
            return true;
        }

        if (i + 1 >= args.Length)
        {
            error = "--port needs a number from 1024 to 65535.";
            return false;
        }

        var raw = args[i + 1];
        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value is < Min or > Max)
        {
            error = $"--port must be a number from 1024 to 65535 (got '{raw}').";
            return false;
        }

        port = value;
        return true;
    }

    /// <summary>Validates --port and checks that another program is not listening on it; does not save anything.</summary>
    public static async Task<PortOptionResult> ResolveAsync(string[] args, int currentPort, Func<int, bool>? isFree = null,
        Func<int, Task<bool>>? isCoordboardClient = null, CancellationToken ct = default)
    {
        if (!TryRead(args, out var requested, out var error))
        {
            return new PortOptionResult(false, currentPort, true, error);
        }

        if (requested is not { } port)
        {
            return new PortOptionResult(true, currentPort, false, null);
        }

        var free = (isFree ?? IsFree)(port);
        if (!free && !await (isCoordboardClient ?? (p => IsCoordboardClientAsync(p)))(port).ConfigureAwait(false))
        {
            return new PortOptionResult(false, currentPort, true,
                $"Port {port} on 127.0.0.1 is used by another program. Stop it, or choose another --port.");
        }

        return new PortOptionResult(true, port, true, null);
    }

    /// <summary>Resolves --port, then saves it in client.json when the option was given and valid.</summary>
    public static async Task<PortOptionResult> ApplyAsync(ConfigStore store, string[] args, Func<int, bool>? isFree = null,
        Func<int, Task<bool>>? isCoordboardClient = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var result = await ResolveAsync(args, store.Current.Port, isFree, isCoordboardClient, ct).ConfigureAwait(false);
        if (result.Ok && result.Requested && result.Port != store.Current.Port)
        {
            store.Update(c => c.Port = result.Port);
        }

        return result;
    }

    /// <summary>True when 127.0.0.1:<paramref name="port"/> can be bound right now.</summary>
    public static bool IsFree(int port)
    {
        try
        {
            var listener = new TcpListener(System.Net.IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>True when a coordboard-client's local API answers on the port (a 401 naming its sign-in link).</summary>
    public static async Task<bool> IsCoordboardClientAsync(int port, CancellationToken ct = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var r = await http.GetAsync(new Uri($"http://127.0.0.1:{port}/api/local/state"), ct).ConfigureAwait(false);
            return r.StatusCode == System.Net.HttpStatusCode.Unauthorized
                   && (await r.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Contains("sign-in link the client printed", StringComparison.Ordinal);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return false;
        }
    }
}
