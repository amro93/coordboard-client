using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

namespace Coordboard.Client;

/// <summary>
/// <c>coordboard-client run &lt;handle&gt; -- &lt;command&gt;</c>: asks the running client for a local token
/// (authenticated with the per-boot CLI secret from the OS credential store) and starts the command
/// with <c>COORDBOARD_AGENT_TOKEN</c> / <c>COORDBOARD_MCP_URL</c> in its environment — never a file.
/// </summary>
public static class RunCommand
{
    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config)
    {
        var sep = Array.IndexOf(args, "--");
        var handle = args.FirstOrDefault(a => !a.StartsWith('-'));
        if (handle is null || sep < 0 || sep == args.Length - 1 || Array.IndexOf(args, handle) > sep)
        {
            Console.Error.WriteLine("usage: coordboard-client run <handle> [--takeover] -- <command> [args]");
            return 2;
        }

        var port = config.Current.Port;
        var store = CredentialStoreFactory.CreateForCurrentOs();
        var cliSecret = await store.GetStringAsync(CredentialKeys.CliSecret(port));
        if (cliSecret is null)
        {
            Console.Error.WriteLine($"coordboard-client is not running on port {port}. Start it first.");
            return 3;
        }

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        http.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, cliSecret);
        using var attach = await http.PostAsJsonAsync("/api/local/attach", new AttachRequest(handle, Environment.ProcessId, Takeover: Array.IndexOf(args, "--takeover") is >= 0 and var t && t < sep));
        if (!attach.IsSuccessStatusCode)
        {
            Console.Error.WriteLine($"attach refused: {await attach.Content.ReadAsStringAsync()}");
            return 4;
        }

        var info = await attach.Content.ReadFromJsonAsync<JsonElement>();
        var runId = info.GetProperty("runId").GetGuid();
        var psi = new ProcessStartInfo(CommandResolver.Resolve(args[sep + 1])) { UseShellExecute = false };
        foreach (var a in args[(sep + 2)..])
        {
            psi.ArgumentList.Add(a);
        }

        psi.Environment["COORDBOARD_AGENT_TOKEN"] = info.GetProperty("token").GetString();
        psi.Environment["COORDBOARD_MCP_URL"] = info.GetProperty("mcpUrl").GetString();
        psi.Environment["COORDBOARD_PROJECT"] = config.Current.Project;
        psi.Environment["COORDBOARD_AGENT"] = handle;
        psi.Environment["COORDBOARD_SESSION_ID"] = info.GetProperty("sessionId").GetString();

        var exit = 1;
        try
        {
            using var process = Process.Start(psi)!;
            await process.WaitForExitAsync();
            exit = process.ExitCode;
        }
        finally
        {
            using var _ = await http.PostAsJsonAsync($"/api/local/attach/{runId}/end", new DetachRequest(exit));
        }

        return exit;
    }
}
