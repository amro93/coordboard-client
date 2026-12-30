using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

namespace Coordboard.Client;

/// <summary>
/// CB-3067: <c>coordboard-client card-commands show | approve &lt;CARD&gt; | approve --merge | revoke</c>. A card's build, test
/// and acceptance commands, and the project's merge commands, come from the board and run on this computer with its owner's
/// rights. They run only after the owner said yes to their exact text, here, in a terminal on this computer. An agent, a
/// script or the board cannot give that yes: without a terminal the command refuses, and nothing else writes the list.
/// </summary>
public static class CardCommandsCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public const string Usage = "card-commands actions: show, approve <CARD>, approve --merge, revoke (each takes --project KEY).";

    public static Task<int> ExecuteAsync(string[] rest, ConfigStore store, TextWriter output, TextWriter error) =>
        ExecuteAsync(rest, store, output, error, Console.IsInputRedirected, Console.In);

    /// <summary>
    /// The testable form: <paramref name="inputRedirected"/> and <paramref name="input"/> stand for the terminal,
    /// <paramref name="localApi"/> for the running client (the CLI secret already set).
    /// </summary>
    public static async Task<int> ExecuteAsync(string[] rest, ConfigStore store, TextWriter output, TextWriter error, bool inputRedirected,
        TextReader input, HttpClient? localApi = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rest);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(input);
        var action = rest.Length > 0 && !rest[0].StartsWith('-') ? rest[0] : "show";
        var merge = rest.Contains("--merge");
        var card = rest.Skip(1).Where((a, i) => !a.StartsWith('-') && rest[i] is not ("--project" or "--config")).FirstOrDefault();
        var asked = Option(rest, "--project") ?? (action == "approve" && card is not null ? ProjectOfCard(store.Current, card) : null);
        var project = ProjectStore(store, asked);
        if (project is null)
        {
            await error.WriteLineAsync(asked is null
                ? "card-commands needs a connected project (coordboard-client connect), or --project KEY."
                : $"this client serves no project {asked}.").ConfigureAwait(false);
            return 2;
        }

        var cfg = project.Current;
        var prefix = cfg.LocalPrefix;
        switch (action)
        {
            case "show":
            {
                await output.WriteLineAsync($"Commands from the board that may run on {CardCommands.Computer(cfg)} for project {cfg.Project}").ConfigureAwait(false);
                await output.WriteLineAsync("  (a card's build, test and acceptance commands, and the project's merge commands; each one is the exact text)").ConfigureAwait(false);
                if (cfg.CardCommandsAllowed.Count == 0) await output.WriteLineAsync("  none: no command from the board runs here.").ConfigureAwait(false);
                foreach (var c in cfg.CardCommandsAllowed) await output.WriteLineAsync("  " + c).ConfigureAwait(false);
                var (overview, why) = await ReadAsync<CardCommandsOverview>(store, localApi, prefix + "/api/local/card-commands", ct).ConfigureAwait(false);
                if (overview is null)
                {
                    await output.WriteLineAsync("What waits for your yes is known to the running client only: " + why).ConfigureAwait(false);
                    return 0;
                }

                if (overview.Waiting.Count == 0) await output.WriteLineAsync("Nothing waits for your yes.").ConfigureAwait(false);
                foreach (var w in overview.Waiting)
                {
                    // The key, the names and the line to type come from the running client, which read them from the board: each
                    // is printed only when every sign of it is shown, as the commands are.
                    var key = CardCommands.Unshowable(w.Card) is null ? w.Card : null;
                    await output.WriteLineAsync($"Waits for your yes: {(w.Card == CardCommandLedger.MergeKey ? "the merge step" : key ?? "(a card whose key is not shown)")}").ConfigureAwait(false);
                    foreach (var c in w.Commands.Where(c => !c.Allowed)) await output.WriteLineAsync($"  {CardCommands.ShownName(c.Gate)}: {Shown(c)}").ConfigureAwait(false);
                    // CB-3814: approve refuses all of them while one can't be allowed, so that line would lead nowhere.
                    if (w.Commands.FirstOrDefault(c => !c.Allowed && Hidden(c) is not null) is { } never)
                        await output.WriteLineAsync($"  {CardCommands.ShownName(never.Gate)} can't be allowed: change it on the board.").ConfigureAwait(false);
                    else if (key is not null) await output.WriteLineAsync($"  to allow: {CardCommandsLocal.ApproveFor(key)}{ProjectArg(store, cfg)}").ConfigureAwait(false);
                }

                return 0;
            }

            case "approve":
            {
                if (inputRedirected)
                {
                    await error.WriteLineAsync("card-commands approve needs a terminal on this computer: type the answer yourself. "
                        + "No agent or script can give it.").ConfigureAwait(false);
                    return 2;
                }

                if (!merge && card is null)
                {
                    await error.WriteLineAsync("card-commands approve needs a card (approve CB-12) or --merge.").ConfigureAwait(false);
                    return 2;
                }

                var path = merge ? "/api/local/card-commands/merge" : "/api/local/card-commands/cards/" + Uri.EscapeDataString(card!);
                var (answer, why) = await ReadAsync<CardCommandsAnswer>(store, localApi, prefix + path, ct).ConfigureAwait(false);
                if (answer is null)
                {
                    await error.WriteLineAsync(why).ConfigureAwait(false);
                    return LocalClientMessage.ExitCode;
                }

                // The card as the owner typed it when the answer's key has a sign that is not shown: nothing of the answer is printed unchecked.
                var shownCard = merge || CardCommands.Unshowable(answer.Card) is null ? answer.Card : card!;
                var what = merge ? $"the merge step of {cfg.Project}" : shownCard;
                if (answer.Problem is not null)
                {
                    await error.WriteLineAsync($"not approved: {answer.Problem}").ConfigureAwait(false);
                    return 1;
                }

                var missing = answer.Commands.Where(c => !c.Allowed).ToList();
                await output.WriteLineAsync($"Commands of {what}, {(answer.Source == "board" ? "as the board has them now" : "as this client read them when it refused them")}:").ConfigureAwait(false);
                foreach (var c in answer.Commands)
                    await output.WriteLineAsync($"  {CardCommands.ShownName(c.Gate)}: {Shown(c)}{(c.Allowed ? "   (already allowed)" : "")}").ConfigureAwait(false);
                if (answer.Commands.Count == 0)
                {
                    await output.WriteLineAsync("  none: nothing to allow.").ConfigureAwait(false);
                    return 0;
                }

                if (missing.FirstOrDefault(c => Hidden(c) is not null) is { } hidden)
                {
                    await error.WriteLineAsync($"not approved: {CardCommands.ShownName(hidden.Gate)} can't be allowed, {Hidden(hidden)}. Have it changed on the board first.").ConfigureAwait(false);
                    return 1;
                }

                if (missing.Count == 0)
                {
                    await output.WriteLineAsync("All of them are allowed here already: nothing was written.").ConfigureAwait(false);
                    return 0;
                }

                await output.WriteLineAsync().ConfigureAwait(false);
                await output.WriteLineAsync($"Each of them runs in a shell on {CardCommands.Computer(cfg)} with your rights, for every card of {cfg.Project} that has the same text.").ConfigureAwait(false);
                await output.WriteAsync($"Type yes to allow {(missing.Count == 1 ? "this command" : $"these {missing.Count.ToString(CultureInfo.InvariantCulture)} commands")}: ").ConfigureAwait(false);
                var typed = (await input.ReadLineAsync(ct).ConfigureAwait(false))?.Trim();
                if (!string.Equals(typed, "yes", StringComparison.Ordinal))
                {
                    await output.WriteLineAsync("not approved: nothing was written.").ConfigureAwait(false);
                    return 1;
                }

                // The texts that were printed, not a second read: what was shown is what is allowed.
                var texts = missing.Select(c => c.Text).Where(t => CardCommands.Unshowable(t) is null).ToList();
                project.Update(c => c.CardCommandsAllowed = [.. c.CardCommandsAllowed.Union(texts, StringComparer.Ordinal)]);
                await output.WriteLineAsync(merge
                    ? "approved. The merge step runs at its next turn."
                    : $"approved. Move {shownCard} to To do on the board: it runs at its next claim.").ConfigureAwait(false);
                return 0;
            }

            case "revoke":
            {
                var had = cfg.CardCommandsAllowed.Count;
                project.Update(c => c.CardCommandsAllowed = []);
                await output.WriteLineAsync($"revoked: {had.ToString(CultureInfo.InvariantCulture)} command{(had == 1 ? "" : "s")} taken off the list of {cfg.Project}. "
                    + "No command from the board runs here until you approve it again.").ConfigureAwait(false);
                return 0;
            }

            default:
                await error.WriteLineAsync(Usage).ConfigureAwait(false);
                return 2;
        }
    }

    /// <summary>Why this row's text can't be allowed: what the running client said, and this terminal's own check of the text.</summary>
    private static string? Hidden(CommandRow c) => c.CannotAllow ?? CardCommands.Unshowable(c.Text);

    private static string Shown(CommandRow c) => Hidden(c) is { } why ? $"(not shown: {why})" : c.Text;

    private static string ProjectArg(ConfigStore store, ClientConfig cfg) =>
        string.Equals(cfg.Project, store.Current.Project, StringComparison.OrdinalIgnoreCase) ? "" : $" --project {cfg.Project}";

    private static string? Option(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    /// <summary>A card key starts with its project's key (CB-12 is of CB), when this client serves that project.</summary>
    private static string? ProjectOfCard(ClientConfig machine, string card)
    {
        var dash = card.LastIndexOf('-');
        if (dash <= 0) return null;
        var key = card[..dash];
        return string.Equals(machine.Project, key, StringComparison.OrdinalIgnoreCase)
               || machine.Projects.Any(p => string.Equals(p.Project, key, StringComparison.OrdinalIgnoreCase)) ? key : null;
    }

    /// <summary>The settings of the project asked for (null: the first one), or null when this client does not serve it.</summary>
    private static ConfigStore? ProjectStore(ConfigStore store, string? project)
    {
        var machine = store.Current;
        if (project is null || string.Equals(project, machine.Project, StringComparison.OrdinalIgnoreCase))
            return machine.Project is null ? null : store;
        var entry = machine.Projects.FirstOrDefault(p => string.Equals(p.Project, project, StringComparison.OrdinalIgnoreCase));
        return entry is null ? null : store.ForEnrolment(entry.Key);
    }

    private static async Task<(T? Value, string Why)> ReadAsync<T>(ConfigStore store, HttpClient? localApi, string path, CancellationToken ct)
        where T : class
    {
        var port = store.LocalPort;
        var owned = localApi is null;
        if (localApi is null)
        {
            var secret = await CredentialVault.ForCurrentOs().GetStringAsync(CredentialKeys.CliSecret(port), ct).ConfigureAwait(false);
            if (secret is null) return (null, await LocalClientMessage.NoKeyAsync(port, ct: ct).ConfigureAwait(false));
            localApi = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"), Timeout = TimeSpan.FromSeconds(60) };
            localApi.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, secret);
        }

        try
        {
            using var response = await localApi.GetAsync(new Uri(path, UriKind.Relative), ct).ConfigureAwait(false);
            var body = await LocalClientMessage.ReadAsync(localApi, response, LocalClientMessage.Has("computer"), ct).ConfigureAwait(false); // CB-2904
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                return (null, $"the client refused the CLI secret ({(int)response.StatusCode}): restart coordboard-client and try again");
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return (null, "the running client is older than this command: update and restart coordboard-client, then try again");
            response.EnsureSuccessStatusCode();
            var value = JsonSerializer.Deserialize<T>(body, Json);
            return value is null ? (null, "the running client gave no answer") : (value, "");
        }
        catch (Exception e) when (LocalClientMessage.IsNoAnswer(e, ct))
        {
            return (null, LocalClientMessage.NoAnswer(e, localApi));
        }
        finally
        {
            if (owned) localApi.Dispose();
        }
    }
}
