using Coordboard.Client.Agents;
using Coordboard.Client.Config;

namespace Coordboard.Client;

/// <summary>
/// CB-655: <c>coordboard-client cli set-path &lt;cli&gt; &lt;path&gt;</c>, <c>cli clear-path &lt;cli&gt;</c> and <c>cli
/// status</c>. A path is saved only after it runs <c>--version</c>; clearing it falls back to PATH.
/// </summary>
public static class CliCommand
{
    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, TextWriter output, TextWriter error)
    {
        if (args.Length < 2)
        {
            error.WriteLine("usage: coordboard-client cli set-path <cli> <path> | cli clear-path <cli> | cli status");
            return 2;
        }

        var action = args[0].Trim().ToLowerInvariant();
        var name = args[1].Trim();
        var registry = new AgentCliRegistry([new ClaudeCodeCli(), new KiloCli()],
            configuredPath: n => config.Current.AgentClis.TryGetValue(n, out var p) ? p.Path : null);
        var paths = new CliPathService(config, registry);
        switch (action)
        {
            case "set-path":
                if (args.Length < 3)
                {
                    error.WriteLine("usage: coordboard-client cli set-path <cli> <path>");
                    return 2;
                }

                try
                {
                    var status = await paths.SetAsync(name, args[2]).ConfigureAwait(false);
                    output.WriteLine($"{status.Name}: {status.Path} ({status.Version}) - using the setting");
                    return 0;
                }
                catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    error.WriteLine($"refused, nothing saved: {e.Message}");
                    return 1;
                }

            case "clear-path":
                paths.Clear(name);
                output.WriteLine($"{name}: path cleared; PATH/detection is used");
                return 0;

            case "status":
                foreach (var status in await registry.CheckAllAsync().ConfigureAwait(false))
                {
                    output.WriteLine($"{status.Name}: {(status.Available ? "found" : "missing")} {status.Path ?? "-"} {status.Version ?? ""} ({(status.Source ?? "detected")})");
                }

                return 0;

            default:
                error.WriteLine("usage: coordboard-client cli set-path <cli> <path> | cli clear-path <cli> | cli status");
                return 2;
        }
    }
}