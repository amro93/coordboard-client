using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

namespace Coordboard.Client.Setup;

/// <summary>The <c>link</c> and <c>skills install</c> commands (SOP 05 step 5): thin argument handling over <see cref="AgentLink"/>.</summary>
public static class LinkCommand
{
    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, string configPath, bool configGiven, CancellationToken ct = default)
    {
        var handle = args.FirstOrDefault(a => !a.StartsWith('-') && !IsValueOf(args, a));
        var app = Option(args, "--app");
        if (handle is null || app is null)
        {
            Console.Error.WriteLine("usage: coordboard-client link <handle> --app claude|kilo|antigravity [--folder DIR] [--config client.json]");
            return 2;
        }

        var folder = Path.GetFullPath(Option(args, "--folder") ?? Directory.GetCurrentDirectory());
        var exe = Environment.ProcessPath ?? "coordboard-client";
        var normalizedApp = DefaultAdapters.NormalizeApp(app);
        try
        {
            string? secret = null;
            if (normalizedApp == "claude-code")
            {
                secret = await LocalAdmin.LoadOrCreateAgentMcpSecretAsync(CredentialStoreFactory.CreateForCurrentOs(), handle, ct).ConfigureAwait(false);
            }

            var written = AgentLink.Link(app, handle, folder, exe, configGiven ? Path.GetFullPath(configPath) : null, config.Current.Port, secret);
            Console.WriteLine(normalizedApp == "claude-code"
                ? $"{handle} linked for {app}: the board server `coordboard` points at http://127.0.0.1:{config.Current.Port}/agents/{handle}/mcp (per-agent secret stored in the OS credential store)."
                : $"{handle} linked for {app}: the board server `coordboard` runs `{exe} mcp {handle}` (no token is written).");
            foreach (var f in written)
            {
                Console.WriteLine($"  wrote {f}");
            }

            Console.WriteLine("Reload the app's MCP servers (Claude Code: /mcp or a new session; Kilo Code and Antigravity: a new chat or restart), then call board_inbox.");
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }
    }

    public static int InstallSkills(string[] args)
    {
        if (args.FirstOrDefault() != "install")
        {
            Console.Error.WriteLine("usage: coordboard-client skills install");
            return 2;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var f in AgentLink.InstallSkills(home))
        {
            Console.WriteLine($"  wrote {f}");
        }

        Console.WriteLine("board-connect is installed for Claude Code, Kilo Code and Antigravity (/board-connect in Antigravity).");
        return 0;
    }

    private static bool IsValueOf(string[] a, string value)
    {
        var i = Array.IndexOf(a, value);
        return i > 0 && a[i - 1].StartsWith("--", StringComparison.Ordinal);
    }

    private static string? Option(string[] a, string name)
    {
        var i = Array.IndexOf(a, name);
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }
}
