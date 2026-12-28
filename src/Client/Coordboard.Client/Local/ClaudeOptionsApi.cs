using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Claude;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;

namespace Coordboard.Client.Local;

/// <summary>
/// CB-3616: an agent's own start options for Claude Code, on this computer only. The signed-in local page reads and changes them;
/// the client's command line, the board and the agents have no way here. The action log names the agent, not the values.
/// </summary>
public static class ClaudeOptionsApi
{
    /// <summary>What a person chose. <c>Confirmed</c>: the unknown options they said they know.</summary>
    public sealed record Choice(Dictionary<string, JsonElement>? Options, Dictionary<string, string?>? Extra, List<string>? Confirmed);

    public sealed record PreviewRequest(string? Start, Dictionary<string, JsonElement>? Options, Dictionary<string, string?>? Extra);

    public sealed record OldArgsAnswer(bool Take);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Map(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var agent = app.MapGroup("/api/local/agents/{handle}/claude-options");

        agent.MapGet("", async (string handle, AgentHost host, ConfigStore config, CancellationToken ct) =>
        {
            if (NotClaude(host, config, handle) is { } no) return no;
            var local = config.Current.Agents.GetValueOrDefault(handle);
            var help = await host.ClaudeOptions.HelpAsync(host.ClaudeOptions.Program(), ct);
            return Results.Json(new
            {
                Installed = new { Program = host.ClaudeOptions.Program(), help?.Version, OptionsRead = help is not null },
                Options = ClaudeOptionCatalog.Options.Select(o => new
                {
                    o.Name,
                    Group = o.Group.ToString().ToLowerInvariant(),
                    Kind = o.Kind.ToString().ToLowerInvariant(),
                    o.What,
                    o.Example,
                    o.Reason,
                    o.Choices,
                    Run = o.Starts.HasFlag(ClaudeStartKind.Run),
                    Window = o.Starts.HasFlag(ClaudeStartKind.Window),
                    Console = o.Starts.HasFlag(ClaudeStartKind.Console),
                    Missing = o.Group == ClaudeOptionGroup.Free && help is not null && !help.Options.Contains(o.Name),
                    CanBeOff = o.Negative is not null,
                }),
                Chosen = local?.ClaudeOptions ?? [],
                Extra = local?.ClaudeExtraOptions ?? [],
                BoardModel = host.Find(handle)?.Model,
                RunsWithOld = RunsWithOld(host, handle),
                OldArgs = host.ClaudeOptions.OldArgs(handle, host.Find(handle)?.RunArgs),
            }, Json);
        });

        agent.MapPut("", async (string handle, Choice choice, AgentHost host, ConfigStore config, CancellationToken ct) =>
            NotClaude(host, config, handle)
                ?? Answer(await host.ClaudeOptions.SaveAsync(handle, choice.Options ?? [], choice.Extra ?? [], choice.Confirmed ?? [], ct)))
            .Audited("claude-options", c => c.HttpContext.GetRouteValue("handle")?.ToString());

        agent.MapPost("/preview", async (string handle, PreviewRequest ask, AgentHost host, ConfigStore config, CancellationToken ct) =>
        {
            if (NotClaude(host, config, handle) is { } no) return no;
            if ((ask.Start ?? "run") is not ("run" or "resume" or "window" or "console"))
            {
                return Results.Problem(detail: "start is one of run, resume, window, console.", statusCode: 400);
            }

            // What the page shows before it is saved: an unknown option counts as confirmed for the installed version.
            var version = ask.Extra is { Count: > 0 } ? (await host.ClaudeOptions.HelpAsync(host.ClaudeOptions.Program(), ct))?.Version : null;
            var extras = ask.Extra?.ToDictionary(e => e.Key, e => new ClaudeExtraOption { Value = e.Value, Version = version }, StringComparer.Ordinal);
            return Results.Json(await host.ClaudeOptions.PreviewAsync(host, handle, ask.Start ?? "run", ask.Options, extras, AgentWindowOpener.CurrentClientExe(), ct), Json);
        });

        agent.MapPost("/old-args", async (string handle, OldArgsAnswer answer, AgentHost host, ConfigStore config, CancellationToken ct) =>
            NotClaude(host, config, handle)
                ?? Answer(await host.ClaudeOptions.SettleOldAsync(handle, host.Find(handle)?.RunArgs, answer.Take, ct)))
            .Audited("claude-old-args", c => c.HttpContext.GetRouteValue("handle")?.ToString());
    }

    /// <summary>CB-3617: whether a session that goes on now began before the options were changed.</summary>
    private static bool RunsWithOld(AgentHost host, string handle)
    {
        var console = host.Console?.IsOpen(handle) == true;
        if (console && host.ClaudeOptions.ChangedSinceStart(handle, ClaudeStartKind.Console)) return true;
        if (host.AttachedFor(handle) is not null) return host.ClaudeOptions.ChangedSinceStart(handle, ClaudeStartKind.Window);
        // With the console open, a wake runs in its session.
        return !console && host.IsWakeRunning(handle) && host.ClaudeOptions.ChangedSinceStart(handle, ClaudeStartKind.Run);
    }

    private static IResult Answer(IReadOnlyList<ClaudeOptionNote> problems) => problems.Count == 0
        ? Results.Json(new { saved = true }, Json)
        : Results.Json(new { status = 400, detail = string.Join(' ', problems.Select(p => p.Message)), problems }, Json, statusCode: StatusCodes.Status400BadRequest);

    private static IResult? NotClaude(AgentHost host, ConfigStore config, string handle)
    {
        if (host.Find(handle) is not { } agent) return Results.NotFound();
        var local = config.Current.Agents.GetValueOrDefault(handle)?.App;
        var app = local is { Length: > 0 } && local != AgentLocalConfig.AttachedSessionApp ? local : agent.App;
        return DefaultAdapters.NormalizeApp(app ?? "") == ClaudeOptions.App
            ? null
            : Results.Problem(detail: $"@{handle} does not run Claude Code, so it has no Claude start options.", statusCode: 409);
    }
}
