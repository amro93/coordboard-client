using System.Text;
using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Coordboard.Client.Hosting;

/// <summary>
/// CB-420: records the console's own actions (device, settings, projects, setup, doctor) in CB-416's local action log
/// (<see cref="AgentStateStore.AddAction"/>), the one log the Agents drawer and the Audit page read. The agent actions
/// record themselves in their handlers.
/// </summary>
/// <summary>CB-420: how an audited call is recorded: ok or not, the result text, or not at all (<paramref name="Skip"/>).</summary>
public sealed record AuditOutcome(bool Ok, string Result, bool Skip = false);

public static class ConsoleAudit
{
    /// <summary>The target of an action that has no agent or project.</summary>
    public const string Device = "device";

    private const int MaxResult = 500;

    /// <summary>The person at the console: the console is reached only from this machine, by its signed-in OS user.</summary>
    public static string Person => $"{Environment.UserName} (console)";

    /// <summary>CB-2286: nobody asked: the client did it by itself.</summary>
    public const string Automatic = "automatic (client)";

    /// <summary>The same person through the <c>coordboard-client</c> command line (the CLI secret, not the console cookie).</summary>
    public static string CliPerson => $"{Environment.UserName} (cli)";

    /// <summary>
    /// Records each call as <paramref name="action"/> on the target <paramref name="target"/> gives (else <see cref="Device"/>):
    /// ok with "done", or failed with the reason (the problem's detail, else the HTTP status, or the thrown error).
    /// <paramref name="outcome"/> reads an answer that carries its own result (a 200 that says what happened); null from it
    /// falls back to the status.
    /// </summary>
    public static TBuilder Audited<TBuilder>(this TBuilder builder, string action, Func<EndpointFilterInvocationContext, string?>? target = null,
        Func<object?, AuditOutcome?>? outcome = null)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            var services = http.RequestServices;
            var on = target?.Invoke(ctx) is { Length: > 0 } t ? t : Device;
            var admin = services.GetService<Local.LocalAdmin>();
            var who = admin is not null && !admin.IsAdmin(http.Request) && admin.IsCli(http.Request) ? CliPerson : Person;
            async Task RecordAsync(bool ok, string result)
            {
                var at = services.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;
                var clipped = result.Length > MaxResult ? result[..MaxResult] : result;
                services.GetService<AgentStateStore>()?.AddAction(services.GetService<ConfigStore>()?.Current.Project, on, at, action, clipped, ok, who);
                // CB-583: the board keeps the same row too (the Audit page reads it while online); offline keeps the local
                // one only, so a failed report never fails the action the person asked for.
                var api = services.GetService<IServerApi>();
                var tokens = services.GetService<IDeviceTokenSource>();
                var cfg = services.GetService<ConfigStore>();
                if (api is null || tokens is null || cfg?.Current is not { Project: { } project, DeviceId: { } device }) return;
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var token = await tokens.GetAsync(timeout.Token);
                    await api.RecordClientActionAsync(token, project, device,
                        new ClientActionReport(on, action, clipped, ok, who, null, at), timeout.Token);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // the board is offline: the local action log still has the row
                }
            }
            object? answer;
            try
            {
                answer = await next(ctx);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                await RecordAsync(false, e.Message);
                throw;
            }

            if (outcome?.Invoke(answer) is { } own)
            {
                if (!own.Skip) await RecordAsync(own.Ok, own.Result);
                return answer;
            }

            var (ok, result) = OutcomeOf(answer);
            await RecordAsync(ok, result);
            return answer;
        });

    /// <summary>An endpoint's answer as an action result: a 4xx/5xx status failed, with the problem's detail.</summary>
    public static (bool Ok, string Result) OutcomeOf(object? answer) => answer switch
    {
        ProblemHttpResult p => (false, p.ProblemDetails.Detail ?? p.ProblemDetails.Title ?? $"HTTP {p.StatusCode}"),
        IStatusCodeHttpResult { StatusCode: >= 400 } s => (false, $"HTTP {s.StatusCode}"),
        _ => (true, "done"),
    };

    /// <summary>
    /// CB-420 (review r1): a restart (CB-370) answers 200 with what it did: ok only when the app was restarted; a restart that
    /// waits for a yes did nothing and is not recorded (the confirmed one is).
    /// </summary>
    public static AuditOutcome? RestartOutcome(object? answer) =>
        answer is IValueHttpResult { Value: Doctor.AppRestartResult r }
            ? new AuditOutcome(r.Outcome == Doctor.RestartOutcomes.Restarted, $"{r.Outcome}: {r.Detail}", r.Outcome == Doctor.RestartOutcomes.NeedsConfirm)
            : null;

    /// <summary>The first argument of type <typeparamref name="T"/> the endpoint was called with (its body), else null.</summary>
    public static T? Arg<T>(this EndpointFilterInvocationContext ctx) where T : class =>
        ctx?.Arguments.OfType<T>().FirstOrDefault();
}

/// <summary>CB-420: CSV for the console's exports (RFC 4180 quoting; a cell that starts like a formula is prefixed with ').</summary>
public static class Csv
{
    public static string Write(IEnumerable<string?[]> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var sb = new StringBuilder();
        foreach (var row in rows)
        {
            sb.AppendJoin(',', row.Select(Cell)).Append("\r\n");
        }

        return sb.ToString();
    }

    private static string Cell(string? value)
    {
        var v = value ?? "";
        if (v.Length > 0 && v[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            v = "'" + v;
        }

        return v.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + v.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : v;
    }
}
