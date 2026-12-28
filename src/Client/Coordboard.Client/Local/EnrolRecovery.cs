using System.Net;
using System.Text;
using System.Text.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Local;

/// <summary>
/// CB-1568: what an enrolment refusal means, from what the client already knows (the project and tenant the person
/// asked for, the tenant the sign-in is for, and the projects that sign-in can open). Never asks or says whether a
/// project the person cannot access exists; the server keeps its one "not found, or you have no access" answer.
/// </summary>
public sealed record EnrolDiagnosis(
    string NormalizedProject,
    bool InvalidFormat,
    string? TenantMismatch,
    string? SuggestedProject,
    IReadOnlyList<AccessibleProject> Accessible,
    bool AccessibleKnown,
    IReadOnlyList<string> Causes,
    IReadOnlyList<string> Steps);

/// <summary>CB-1568: the recovery page behind a refused device enrolment (and a failed browser sign-in).</summary>
public static class EnrolRecovery
{
    public const string EnrolTitle = "Device enrolment failed";
    public const string SignInTitle = "Sign-in failed";
    public const string CancelledTitle = "Sign-in cancelled";

    private const int MaxListedProjects = 20;

    /// <summary>The <c>tenant</c> claim of a signed-in access token (the organisation the person actually signed in to).</summary>
    public static string? TokenTenant(string? accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return null;
        }

        var parts = accessToken.Split('.');
        if (parts.Length != 3)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(Base64Url.Decode(parts[1]));
            return doc.RootElement.TryGetProperty("tenant", out var tenant) && tenant.ValueKind == JsonValueKind.String
                ? tenant.GetString()
                : null;
        }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The likely causes and the next steps for a refused enrolment or sign-in, from the client's own view.</summary>
    public static EnrolDiagnosis Diagnose(
        ClientConfig cfg,
        string? serverMessage,
        string? signedInTenant,
        IReadOnlyList<AccessibleProject>? accessible,
        string? lookupProblem = null)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        var raw = cfg.Project?.Trim() ?? string.Empty;
        var key = ProjectKey.Normalize(cfg.Project);
        var tenant = string.IsNullOrWhiteSpace(cfg.Tenant) ? null : cfg.Tenant.Trim();
        var invalidFormat = ProjectKey.Problem(cfg.Project) is not null;
        var signedIn = string.IsNullOrWhiteSpace(signedInTenant) ? null : signedInTenant.Trim();
        var mismatch = signedIn is not null && tenant is not null
                       && !string.Equals(signedIn, tenant, StringComparison.OrdinalIgnoreCase)
            ? signedIn
            : null;
        var projects = accessible?.Where(p => !string.IsNullOrWhiteSpace(p.Key)).ToList() ?? [];
        var known = accessible is not null;
        var exact = projects.Any(p => string.Equals(ProjectKey.Normalize(p.Key), key, StringComparison.Ordinal));
        var suggestion = invalidFormat || exact || !known ? null : Nearest(key, projects);

        var causes = new List<string>();
        var steps = new List<string>();
        var connect = ConnectCommand(cfg, key.Length > 0 ? key : "KEY");

        if (invalidFormat)
        {
            causes.Add($"The project key \"{raw}\" is not in the format the board uses: {ProjectKey.Rule}.");
            steps.Add($"Fix the project key and connect again, for example: {connect}.");
        }

        if (mismatch is { } actual)
        {
            causes.Add($"You are signed in to organisation \"{actual}\", but this client is set to tenant \"{tenant}\". " +
                       "The project is looked up in the organisation you signed in to.");
            steps.Add($"Sign in to \"{tenant}\" (the organisation this connection is set to), or connect with --tenant {actual} " +
                      "if that is the organisation you meant.");
        }

        if (invalidFormat)
        {
            // The format cause and step say everything for a malformed key.
        }
        else if (suggestion is { } close)
        {
            causes.Add($"The key \"{key}\" was not recognised; it looks like a spelling mistake for \"{close}\".");
            steps.Add($"Check the spelling and connect again with: {ConnectCommand(cfg, close)}.");
        }
        else if (exact)
        {
            causes.Add($"Your account can open project \"{key}\", so the refusal did not come from the project key. " +
                       "The project may be archived, or this device may be refused for another reason.");
            steps.Add($"Check the project's state on the board, or ask a project admin to check that \"{key}\" accepts this device, then connect again: {connect}.");
        }
        else if (!string.IsNullOrWhiteSpace(serverMessage) || known)
        {
            causes.Add("The project key may be mistyped, the project may belong to another organisation (tenant), or your account may not have access to the project.");
            steps.Add("Check the key spelling; the board looks it up in capitals, without spaces or punctuation.");
        }

        if (known && projects.Count == 0)
        {
            var where = mismatch ?? tenant ?? signedIn ?? "the server's default organisation";
            causes.Add($"This sign-in can open no projects in organisation \"{where}\".");
            steps.Add($"Check that you signed in to the right organisation (use --tenant <organisation> when you connect), " +
                      "and ask a project admin to add you to the project.");
        }
        else if (mismatch is null && tenant is not null && !exact)
        {
            steps.Add($"Check that the project belongs to tenant \"{tenant}\"; if it is in another organisation, sign in to that organisation and connect with --tenant <organisation>.");
        }
        else if (mismatch is null && tenant is null && !exact && !invalidFormat)
        {
            steps.Add("If the project belongs to a specific organisation, connect with --tenant <organisation> so the sign-in goes to that organisation.");
        }

        if (!invalidFormat && !exact)
        {
            steps.Add("If the key is right and you expect to have access, ask a project admin to add you to the project, then connect again.");
        }

        if (known && projects.Count > 0 && !exact)
        {
            steps.Add("Or pick one of the projects this sign-in can access below and connect again with its key.");
        }

        if (lookupProblem is not null)
        {
            causes.Add($"The list of projects this sign-in can access could not be read ({lookupProblem}).");
        }

        return new EnrolDiagnosis(key, invalidFormat, mismatch, suggestion, projects, known, causes, steps);
    }

    /// <summary>The failure page: the entered project/tenant, the board's answer, likely causes, next steps and the projects this sign-in can open.</summary>
    public static string Render(
        ClientConfig cfg,
        string title,
        string message,
        string? signedInTenant = null,
        IReadOnlyList<AccessibleProject>? accessible = null,
        string? lookupProblem = null,
        string? intro = null)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        var diagnosis = Diagnose(cfg, message, signedInTenant, accessible, lookupProblem);
        var html = new StringBuilder();
        html.Append("<!doctype html><meta charset=utf-8><title>").Append(E(title)).Append("</title>");
        html.Append("<body style=\"font-family:system-ui;margin:3rem;max-width:56rem;line-height:1.5\">");
        html.Append("<h1>").Append(E(title)).Append("</h1>");
        if (!string.IsNullOrWhiteSpace(intro))
        {
            html.Append("<p>").Append(E(intro)).Append("</p>");
        }

        html.Append("<p><strong>You asked to connect this computer to:</strong></p><dl>");
        Row(html, "Project", string.IsNullOrWhiteSpace(cfg.Project) ? "(not set)" : cfg.Project);
        Row(html, "Organisation / tenant", string.IsNullOrWhiteSpace(cfg.Tenant) ? "(the server's default)" : cfg.Tenant);
        Row(html, "Server", string.IsNullOrWhiteSpace(cfg.Server) ? "(not set)" : cfg.Server);
        if (!string.IsNullOrWhiteSpace(signedInTenant))
        {
            Row(html, "Signed in to organisation", signedInTenant);
        }

        html.Append("</dl>");
        if (!string.IsNullOrWhiteSpace(message))
        {
            html.Append("<p><strong>The board answered:</strong> ").Append(E(message)).Append("</p>");
        }

        if (diagnosis.Causes.Count > 0)
        {
            html.Append("<h2>Likely causes</h2><ul>");
            foreach (var cause in diagnosis.Causes)
            {
                html.Append("<li>").Append(E(cause)).Append("</li>");
            }

            html.Append("</ul>");
        }

        if (diagnosis.Steps.Count > 0)
        {
            html.Append("<h2>Next steps</h2><ol>");
            foreach (var step in diagnosis.Steps)
            {
                html.Append("<li>").Append(E(step)).Append("</li>");
            }

            html.Append("</ol>");
        }

        html.Append("<h2>Projects this sign-in can access</h2>");
        if (!diagnosis.AccessibleKnown)
        {
            html.Append("<p>Your accessible projects could not be read right now. " +
                        "The client never lists projects you have no access to.</p>");
        }
        else if (diagnosis.Accessible.Count == 0)
        {
            html.Append("<p>This sign-in can open no projects in this organisation.</p>");
        }
        else
        {
            html.Append("<ul>");
            foreach (var project in diagnosis.Accessible.Take(MaxListedProjects))
            {
                html.Append("<li><code>").Append(E(project.Key)).Append("</code>");
                if (!string.IsNullOrWhiteSpace(project.Name))
                {
                    html.Append(" — ").Append(E(project.Name));
                }

                html.Append("<br><code>").Append(E(ConnectCommand(cfg, ProjectKey.Normalize(project.Key)))).Append("</code></li>");
            }

            html.Append("</ul>");
            if (diagnosis.Accessible.Count > MaxListedProjects)
            {
                html.Append("<p>…and ").Append(diagnosis.Accessible.Count - MaxListedProjects).Append(" more on the board.</p>");
            }
        }

        html.Append("<p><a href=\"/\">Back to the client</a></p></body>");
        return html.ToString();
    }

    /// <summary>CB-3795: after Cancel on the board's page. The person did it, so there is no cause to look for: only how to start again.</summary>
    public static string RenderCancelled() =>
        "<!doctype html><html lang=en><meta charset=utf-8><meta name=viewport content=\"width=device-width,initial-scale=1\"><title>" + CancelledTitle + "</title>" +
        "<body style=\"font-family:system-ui;margin:3rem 1.5rem;max-width:40rem;line-height:1.5\"><h1>" + CancelledTitle + "</h1>" +
        "<p>You cancelled it on the board's page. Nothing was connected.</p>" +
        "<p>To start again, press <strong>Sign in to coordboard</strong> on this client's page, or run the same command again in the terminal.</p>" +
        "<p><a href=\"/\">Open this client's page</a></p></body></html>";

    /// <summary>
    /// CB-1568: the same guidance as one plain-text line block, for the local API's Problem detail (the console's
    /// Enrol device action).
    /// </summary>
    public static string Summary(
        ClientConfig cfg,
        string message,
        string? signedInTenant = null,
        IReadOnlyList<AccessibleProject>? accessible = null,
        string? lookupProblem = null)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        var diagnosis = Diagnose(cfg, message, signedInTenant, accessible, lookupProblem);
        var text = new StringBuilder();
        text.Append("Project \"").Append(cfg.Project ?? "(not set)").Append("\" in organisation \"")
            .Append(string.IsNullOrWhiteSpace(cfg.Tenant) ? "the server's default" : cfg.Tenant).Append("\" could not be enrolled. ")
            .Append(message ?? string.Empty);
        if (diagnosis.Causes.Count > 0)
        {
            text.Append("\nLikely causes: ").Append(string.Join(" ", diagnosis.Causes));
        }

        if (diagnosis.Steps.Count > 0)
        {
            text.Append("\nNext steps: ").Append(string.Join(" ", diagnosis.Steps.Select((step, i) => $"{i + 1}. {step}")));
        }

        if (diagnosis.AccessibleKnown && diagnosis.Accessible.Count > 0)
        {
            text.Append("\nProjects this sign-in can access: ")
                .Append(string.Join(", ", diagnosis.Accessible.Select(p => p.Key)));
            text.Append("\nConnect again with one of them:");
            foreach (var project in diagnosis.Accessible)
            {
                text.Append("\n  ").Append(ConnectCommand(cfg, ProjectKey.Normalize(project.Key)));
            }
        }

        return text.ToString();
    }

    private static void Row(StringBuilder html, string label, string value) =>
        html.Append("<dt><strong>").Append(E(label)).Append("</strong></dt><dd>").Append(E(value)).Append("</dd>");

    private static string E(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);

    private static string ConnectCommand(ClientConfig cfg, string project)
    {
        var server = string.IsNullOrWhiteSpace(cfg.Server) ? "URL" : cfg.Server.Trim();
        var tenant = string.IsNullOrWhiteSpace(cfg.Tenant) ? string.Empty : $" --tenant {cfg.Tenant.Trim()}";
        return $"coordboard-client connect --server {server} --project {project}{tenant}";
    }

    /// <summary>The closest accessible project to a mistyped key (edit distance within what the key length allows).</summary>
    private static string? Nearest(string key, IReadOnlyList<AccessibleProject> projects)
    {
        if (key.Length < 3)
        {
            return null;
        }

        var max = key.Length >= 5 ? 2 : 1;
        string? best = null;
        var bestDistance = max + 1;
        foreach (var project in projects)
        {
            var candidate = ProjectKey.Normalize(project.Key);
            if (candidate.Length == 0)
            {
                continue;
            }

            var distance = EditDistance(key, candidate);
            if (distance < bestDistance || (distance == bestDistance && best is not null && string.CompareOrdinal(candidate, best) < 0))
            {
                bestDistance = distance;
                best = candidate;
            }
        }

        return bestDistance <= max ? best : null;
    }

    private static int EditDistance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}
