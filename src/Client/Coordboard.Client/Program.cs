using Coordboard.Client;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

var (command, rest) = args.Length > 0 && !args[0].StartsWith('-') ? (args[0], args[1..]) : ("serve", args);
var configPath = Option(rest, "--config") ?? ConfigStore.DefaultPath();

switch (command)
{
    case "run":
        return await RunCommand.ExecuteAsync(rest, new ConfigStore(configPath));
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

var app = ClientApp.Build([], new ClientOverrides { Config = store });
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

static string? Option(string[] a, string name)
{
    var i = Array.IndexOf(a, name);
    return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
}
