using System.Runtime.CompilerServices;
using System.Text;

namespace Coordboard.Client.Server;

/// <summary>Minimal text/event-stream reader: <c>id:</c>, <c>event:</c>, <c>data:</c> (multi-line), comments (<c>:</c>) ignored.</summary>
public static class SseReader
{
    /// <summary>
    /// Reads the stream until it closes. <paramref name="idleTimeout"/> (CB-89) fails the read when no complete line
    /// arrives for that long, so a half-open connection cannot look connected while nothing is delivered; the server
    /// sends a heartbeat comment every 15 s, so 45 s is a dead stream. <c>Id</c> is the event's SSE id (CB-352: the
    /// project's push sequence).
    /// </summary>
    public static async IAsyncEnumerable<(string Event, string? Id, string Data)> ReadAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken ct,
        TimeSpan? idleTimeout = null)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string? name = null;
        string? id = null;
        var data = new StringBuilder();
        while (true)
        {
            var line = await ReadLineAsync(reader, idleTimeout, ct);
            if (line is null)
            {
                yield break;
            }

            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    yield return (name ?? "message", id, data.ToString());
                }

                name = null;
                id = null;
                data.Clear();
                continue;
            }

            if (line[0] == ':')
            {
                continue; // heartbeat / comment
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? "" : line[(colon + 1)..];
            if (value.StartsWith(' '))
            {
                value = value[1..];
            }

            switch (field)
            {
                case "event":
                    name = value;
                    break;
                case "id":
                    id = value;
                    break;
                case "data":
                    if (data.Length > 0)
                    {
                        data.Append('\n');
                    }

                    data.Append(value);
                    break;
                default:
                    break; // retry: not used
            }
        }
    }

    private static async Task<string?> ReadLineAsync(StreamReader reader, TimeSpan? idleTimeout, CancellationToken ct)
    {
        if (idleTimeout is not { } idle)
        {
            return await reader.ReadLineAsync(ct).ConfigureAwait(false);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(idle);
        try
        {
            return await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"no event from the push stream for {idle.TotalSeconds:0}s");
        }
    }
}
