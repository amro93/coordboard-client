using System.Net;
using System.Net.Sockets;
using System.Text;
using Coordboard.Client;
using Coordboard.Client.Config;

namespace Coord.Client.Tests;

/// <summary>
/// CB-766: <c>coordboard-client mcp</c> must read stdin and write stdout as UTF-8 without BOM rather than
/// <c>Console.In</c>/<c>Console.Out</c> (which use the Windows OEM code page and mangle '—', 'é', '→').
/// </summary>
public sealed class McpStdioUtf8Tests
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    [Fact]
    public async Task ExecuteAsync_streams_roundtrip_utf8_without_bom()
    {
        var receivedBodies = new List<string>();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(cts.Token);
            using var stream = client.GetStream();
            var buf = new byte[8192];
            var n = await stream.ReadAsync(buf, cts.Token);
            var raw = Encoding.UTF8.GetString(buf, 0, n);
            var idx = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            receivedBodies.Add(idx >= 0 ? raw[(idx + 4)..] : raw);

            var reply = """{"jsonrpc":"2.0","id":1,"result":{"text":"fixed — café → done"}}""";
            var replyBytes = Utf8NoBom.GetBytes(reply);
            var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {replyBytes.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header, cts.Token);
            await stream.WriteAsync(replyBytes, cts.Token);
        }, cts.Token);

        var line = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"board_status","arguments":{"text":"hello — café → world"}}}""";
        using var stdin = new MemoryStream(Utf8NoBom.GetBytes(line + "\n"));
        using var stdout = new MemoryStream();

        var oldUrl = Environment.GetEnvironmentVariable("COORDBOARD_MCP_URL");
        var oldTok = Environment.GetEnvironmentVariable("COORDBOARD_AGENT_TOKEN");
        var oldAgent = Environment.GetEnvironmentVariable("COORDBOARD_AGENT");
        try
        {
            Environment.SetEnvironmentVariable("COORDBOARD_MCP_URL", $"http://127.0.0.1:{port}/agents/kilo-dev/mcp");
            Environment.SetEnvironmentVariable("COORDBOARD_AGENT_TOKEN", "tok-test");
            Environment.SetEnvironmentVariable("COORDBOARD_AGENT", "kilo-dev");

            var exit = await McpStdioCommand.ExecuteAsync(["kilo-dev"], new ConfigStore(null), stdin, stdout, TextWriter.Null, cts.Token);
            exit.ShouldBe(0);
        }
        finally
        {
            Environment.SetEnvironmentVariable("COORDBOARD_MCP_URL", oldUrl);
            Environment.SetEnvironmentVariable("COORDBOARD_AGENT_TOKEN", oldTok);
            Environment.SetEnvironmentVariable("COORDBOARD_AGENT", oldAgent);
        }

        await serverTask;
        receivedBodies.Single().ShouldContain("hello — café → world");

        var outBytes = stdout.ToArray();
        // No UTF-8 BOM (EF BB BF).
        (outBytes.Length >= 3 && outBytes[0] == 0xEF && outBytes[1] == 0xBB && outBytes[2] == 0xBF).ShouldBeFalse();
        var outText = Utf8NoBom.GetString(outBytes);
        using var doc = System.Text.Json.JsonDocument.Parse(outText);
        doc.RootElement.GetProperty("result").GetProperty("text").GetString().ShouldBe("fixed — café → done");
    }
}
