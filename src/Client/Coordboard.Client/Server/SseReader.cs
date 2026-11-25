using System.Runtime.CompilerServices;
using System.Text;

namespace Coordboard.Client.Server;

/// <summary>Minimal text/event-stream reader: <c>event:</c>, <c>data:</c> (multi-line), comments (<c>:</c>) ignored.</summary>
public static class SseReader
{
    public static async IAsyncEnumerable<(string Event, string Data)> ReadAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string? name = null;
        var data = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
            {
                yield break;
            }

            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    yield return (name ?? "message", data.ToString());
                }

                name = null;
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
                case "data":
                    if (data.Length > 0)
                    {
                        data.Append('\n');
                    }

                    data.Append(value);
                    break;
                default:
                    break; // id / retry: not used
            }
        }
    }
}
