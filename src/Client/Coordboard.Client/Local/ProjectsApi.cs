using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;

namespace Coordboard.Client.Local;

/// <summary>
/// CB-342: the projects this client serves, for the local page and the CLI (<c>connect --add</c>, <c>remove</c>). The
/// first project is client.json's top level; the others are its <c>projects</c> list, each served under
/// <c>/projects/{key}/</c> with its own agents, sign-in and device. Answered by the app itself only (not inside a project).
/// </summary>
public static class ProjectsApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public sealed record ProjectView(
        string? Project, string? Server, string? Tenant, bool First, string Path, string? DeviceStatus, Guid? DeviceId, int Port,
        IReadOnlyList<AgentView> Agents);

    public sealed record AddProjectRequest(string? Server, string? Project, string? Tenant, string? Name);

    public static void Map(IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/local/projects");

        api.MapGet("", (HttpContext ctx) =>
        {
            if (Machine(ctx) is not { } m) return NotHere();
            var (config, enrolments) = m;
            var list = new List<ProjectView>();
            if (config.Current.IsConfigured) list.Add(ViewOf(ctx.RequestServices, config.Current, first: true));
            list.AddRange(enrolments.All.Select(e => ViewOf(e.Services, e.Config.Current, first: false)));
            return Results.Json(list, Json);
        });

        api.MapPost("", async (AddProjectRequest req, HttpContext ctx) =>
        {
            if (Machine(ctx) is not { } m) return NotHere();
            var (config, enrolments) = m;
            if (Add(config, req.Server, req.Project, req.Tenant, req.Name) is { } error) return Results.Problem(detail: error, statusCode: 400);
            await enrolments.SyncAsync(ctx.RequestAborted).ConfigureAwait(false);
            return Results.Json(new { path = "/projects/" + Uri.EscapeDataString(req.Project!.Trim()) }, Json);
        }).Audited("project-add", c => c.Arg<AddProjectRequest>()?.Project?.Trim()); // CB-420

        api.MapDelete("/{project}", async (string project, HttpContext ctx) =>
        {
            if (Machine(ctx) is not { } m) return NotHere();
            var (config, enrolments) = m;
            if (Remove(config, project) is { } error) return Results.Problem(detail: error, statusCode: 400);
            await enrolments.SyncAsync(ctx.RequestAborted).ConfigureAwait(false);
            return Results.NoContent();
        }).Audited("project-remove", c => c.HttpContext.GetRouteValue("project")?.ToString());

        // CB-4428: coordboard is about to be removed from this computer (coordboard-cloud.sh remove): every project's board takes
        // the computer off. What a board refuses comes back with the reason; nothing on this computer changes here.
        api.MapPost("/sign-out", async (HttpContext ctx) =>
        {
            if (Machine(ctx) is not { } m) return NotHere();
            var devices = new[] { ctx.RequestServices }.Concat(m.Enrolments.All.Select(e => e.Services))
                .Select(s => s.GetRequiredService<DeviceService>()).ToList();
            var answers = await Task.WhenAll(devices.Select(d => d.SignOutOfBoardAsync(ctx.RequestAborted))).ConfigureAwait(false);
            return Results.Json(answers.OfType<BoardSignOut>(), Json);
        }).Audited("board-sign-out");
    }

    /// <summary>
    /// Adds one more project to client.json (null) or says why not. The first project, when the client has none yet;
    /// a project key that is already served is refused (each project is one enrolment, and its key names its addresses).
    /// </summary>
    public static string? Add(ConfigStore config, string? server, string? project, string? tenant, string? name)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(project)) return "server and project are required";
        if (!Uri.TryCreate(server.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return "server must be the board's http(s) address, e.g. https://board.example.com";
        if (Setup.ProjectKey.Problem(project) is { } keyProblem) return keyProblem;
        var key = Setup.ProjectKey.Normalize(project);
        var cur = config.Current;
        if (string.Equals(cur.Project, key, StringComparison.OrdinalIgnoreCase)
            || cur.Projects.Any(p => string.Equals(p.Project, key, StringComparison.OrdinalIgnoreCase)))
            return $"this client already serves project {key}";
        config.Update(c =>
        {
            if (!c.IsConfigured)
            {
                c.Server = server.Trim().TrimEnd('/');
                c.Project = key;
                c.Tenant = string.IsNullOrWhiteSpace(tenant) ? c.Tenant : tenant.Trim();
                c.DeviceName = string.IsNullOrWhiteSpace(name) ? c.DeviceName : name.Trim();
                return;
            }

            c.Projects.Add(new EnrolmentConfig
            {
                Server = server.Trim().TrimEnd('/'),
                Project = key,
                Tenant = string.IsNullOrWhiteSpace(tenant) ? null : tenant.Trim(),
                DeviceName = string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
            });
        });
        return null;
    }

    /// <summary>Removes another project (null) or says why not; its keys and saved agents are deleted when it stops.</summary>
    public static string? Remove(ConfigStore config, string project)
    {
        ArgumentNullException.ThrowIfNull(config);
        var cur = config.Current;
        if (string.Equals(cur.Project, project, StringComparison.OrdinalIgnoreCase))
            return $"{project} is this client's first project: change it on the settings page, or stop the client and edit client.json";
        if (!cur.Projects.Any(p => string.Equals(p.Project, project, StringComparison.OrdinalIgnoreCase)))
            return $"this client does not serve project {project}";
        config.Update(c => c.Projects.RemoveAll(p => string.Equals(p.Project, project, StringComparison.OrdinalIgnoreCase)));
        return null;
    }

    // The app's own services (the machine); inside a project's container there are no enrolments.
    private static (ConfigStore Config, Enrolments Enrolments)? Machine(HttpContext ctx) =>
        ctx.RequestServices.GetService<Enrolments>() is { } e ? (ctx.RequestServices.GetRequiredService<ConfigStore>(), e) : null;

    private static IResult NotHere() =>
        Results.Problem(detail: "The projects list is on the client itself: /api/local/projects.", statusCode: 404);

    private static ProjectView ViewOf(IServiceProvider services, ClientConfig cfg, bool first)
    {
        var host = services.GetRequiredService<AgentHost>();
        var device = services.GetService<DeviceService>();
        return new ProjectView(cfg.Project, cfg.Server, cfg.Tenant, first, first ? "/" : cfg.LocalPrefix + "/", device?.Status.ToString(),
            cfg.DeviceId, services.GetRequiredService<ConfigStore>().LocalPort,
            [.. host.Agents.Select(host.View).OrderBy(a => a.Handle, StringComparer.Ordinal)]);
    }
}

