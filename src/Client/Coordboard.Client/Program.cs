using Coordboard.Client;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

var (command, rest) = args.Length > 0 && !args[0].StartsWith('-') ? (args[0], args[1..]) : ("serve", args);
var explicitConfig = Option(rest, "--config");
var configPath = explicitConfig ?? ConfigStore.DefaultPath();
if (explicitConfig is not null && command is "run" or "link" or "doctor" && !File.Exists(configPath))
{
    Console.Error.WriteLine($"client.json not found at {Path.GetFullPath(configPath)}");
    return 2;
}

switch (command)
{
    case "run":
        return await RunCommand.ExecuteAsync(rest, new ConfigStore(configPath));
    case "mcp":
        // SOP 05 step 5: a stdio MCP server for an app the PO runs (stdout is the protocol; logs go to stderr).
        return await McpStdioCommand.ExecuteAsync(rest, new ConfigStore(configPath), Console.In, Console.Out, Console.Error);
    case "link":
        return await Coordboard.Client.Setup.LinkCommand.ExecuteAsync(rest, new ConfigStore(configPath), configPath, Option(rest, "--config") is not null);
    case "doctor":
        // CB-368: check this device's agents, launchers, bridges and connection (the running client does the work).
        return await Coordboard.Client.Doctor.DoctorCommand.ExecuteAsync(rest, new ConfigStore(configPath), Console.Out, Console.Error);
    case "skills":
        return Coordboard.Client.Setup.LinkCommand.InstallSkills(rest);
    case "help" or "--help" or "-h":
        Console.WriteLine("""
            coordboard-client                      run the client (MCP proxy, agent host, local UI on 127.0.0.1:7788)
            coordboard-client connect --server URL --project KEY [--tenant T] [--name "Office PC"]
                                                   set server/project, sign in in the browser (SSO), enrol this device
                                                   (a project admin's device is approved at once), then choose the agent
                                                   app and the repository folder in the local page that opens
            coordboard-client enroll ...           the same as connect
            coordboard-client run <handle> -- <command> [args]
                                                   start an agent by hand with COORDBOARD_AGENT_TOKEN / COORDBOARD_MCP_URL set
            coordboard-client link <handle> --app claude|kilo|antigravity [--folder DIR]
                                                   connect an app you run to the board as that agent (board-connect):
                                                   writes its MCP setting to run `coordboard-client mcp <handle>`
            coordboard-client mcp <handle>         the stdio MCP server those settings start (attaches through the client)
            coordboard-client doctor [--json]      check this device: agents, launchers, bridges, sessions, connection
            coordboard-client skills install       install the board-connect skill for Claude Code, Kilo Code, Antigravity
            Options: --config <path to client.json> (default: per-user app data folder)
            """);
        return 0;
}

var store = new ConfigStore(configPath);
var autoSignIn = false;
if (command is "connect" or "enroll")
{
    var server = Option(rest, "--server");
    var project = Option(rest, "--project");
    if (server is null || project is null)
    {
        Console.Error.WriteLine($"{command} needs --server URL and --project KEY.");
        return 2;
    }

    if (!Uri.TryCreate(server, UriKind.Absolute, out var serverUri) || serverUri.Scheme is not ("http" or "https"))
    {
        Console.Error.WriteLine("--server must be the board's http(s) address, e.g. https://board.example.com.");
        return 2;
    }

    store.Update(c =>
    {
        c.Server = server.TrimEnd('/');
        c.Project = project;
        c.Tenant = Option(rest, "--tenant") ?? c.Tenant;
        c.DeviceName = Option(rest, "--name") ?? c.DeviceName;
    });
    autoSignIn = true;
}
else if (command != "serve")
{
    Console.Error.WriteLine($"Unknown command '{command}'. Try coordboard-client help.");
    return 2;
}

// One client per port: a second start prints the running client's page link (the page secret is stable) and exits.
if (!LocalPortIsFree(store.Current.Port))
{
    if (!await IsCoordboardClientAsync(store.Current.Port))
    {
        Console.Error.WriteLine($"Port {store.Current.Port} on 127.0.0.1 is used by another program. Stop it, or set \"port\" in {configPath}.");
        return 2;
    }

    var running = await LocalAdmin.LoadOrCreateAsync(CredentialStoreFactory.CreateForCurrentOs());
    Console.WriteLine($"coordboard-client is already running on http://127.0.0.1:{store.Current.Port}.");
    Console.WriteLine($"Open the local UI: {running.SignInLink(store.Current.Port)}");
    if (command is "connect" or "enroll")
    {
        Console.WriteLine("The new server and project are saved in client.json; the running client picks them up.");
    }

    return 0;
}

var app = ClientApp.Build([], new ClientOverrides { Config = store });
store.Watch();
var admin = app.Services.GetRequiredService<LocalAdmin>();
var credentials = app.Services.GetRequiredService<ICredentialStore>();
var port = store.Current.Port;
var cliKey = CredentialKeys.CliSecret(port);
await credentials.SetStringAsync(cliKey, admin.CliSecret);

app.Lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine($"coordboard-client listening on http://127.0.0.1:{port} (config: {configPath})");
    Console.WriteLine($"Open the local UI: {admin.SignInLink(port)}");
    if (autoSignIn)
    {
        _ = Task.Run(async () =>
        {
            var url = await app.Services.GetRequiredService<SignInService>().BeginAsync(CancellationToken.None);
            app.Services.GetRequiredService<IBrowserLauncher>().Open(url);
            Console.WriteLine("Sign in in the browser window that just opened. After the sign-in the local page asks for your agent app and repository folder.");
        });
    }
});

try
{
    await app.RunAsync();
}
finally
{
    await credentials.DeleteAsync(cliKey);
}

return 0;

// The running client answers its local API without a cookie with a 401 that names its sign-in link.
static async Task<bool> IsCoordboardClientAsync(int port)
{
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        using var r = await http.GetAsync(new Uri($"http://127.0.0.1:{port}/api/local/state"));
        return r.StatusCode == System.Net.HttpStatusCode.Unauthorized
               && (await r.Content.ReadAsStringAsync()).Contains("sign-in link the client printed", StringComparison.Ordinal);
    }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
    {
        return false;
    }
}

static bool LocalPortIsFree(int port)
{
    try
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
        l.Start();
        l.Stop();
        return true;
    }
    catch (System.Net.Sockets.SocketException)
    {
        return false;
    }
}

static string? Option(string[] a, string name)
{
    var i = Array.IndexOf(a, name);
    return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
}
