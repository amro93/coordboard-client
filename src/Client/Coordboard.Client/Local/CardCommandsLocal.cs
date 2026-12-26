using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Server;

namespace Coordboard.Client.Local;

/// <summary>CB-3067: one command as the local page and the terminal show it. CannotAllow: why no yes is possible for it.</summary>
public sealed record CommandRow(string Gate, string Text, bool Allowed, string? CannotAllow);

/// <summary>CB-3067: a card, or the merge step, that was not run here and what its owner types to allow it.</summary>
public sealed record WaitingRow(string Card, DateTimeOffset At, string Approve, IReadOnlyList<CommandRow> Commands);

/// <summary>CB-3067: the commands allowed on this computer for the project, and what waits for a yes.</summary>
public sealed record CardCommandsOverview(string? Project, string Computer, IReadOnlyList<string> Allowed, IReadOnlyList<WaitingRow> Waiting);

/// <summary>
/// CB-3067: the commands of one card (or of the merge step) as the board has them now. Source: <c>board</c> (read just now)
/// or <c>refused</c> (what this client read when it refused them, because the board no longer shows them to it).
/// </summary>
public sealed record CardCommandsAnswer(string? Project, string Computer, string Card, string? Source, IReadOnlyList<CommandRow> Commands, string? Problem);

/// <summary>
/// CB-3067: what the local page and <c>coordboard-client card-commands</c> read from the running client. Read-only: nothing
/// here allows a command. The yes is typed in a terminal, and the terminal command writes the list.
/// </summary>
public static class CardCommandsLocal
{
    public const string MergeApprove = "coordboard-client card-commands approve --merge";

    public static string ApproveFor(string card) =>
        card == CardCommandLedger.MergeKey ? MergeApprove : $"coordboard-client card-commands approve {card}";

    public static IReadOnlyList<CommandRow> Rows(ClientConfig config, IEnumerable<CardCommand> commands) =>
        [.. commands.Select(c => new CommandRow(c.Gate, c.Text, CardCommands.IsAllowed(config, c.Text), CardCommands.Unshowable(c.Text)))];

    public static CardCommandsOverview Overview(ClientConfig config, CardCommandLedger ledger)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(ledger);
        return new(config.Project, CardCommands.Computer(config), [.. config.CardCommandsAllowed],
            [.. ledger.Waiting(config).Select(w => new WaitingRow(w.Card, w.At, ApproveFor(w.Card), Rows(config, w.Commands)))]);
    }

    /// <summary>The card's commands, read from the board through each agent homed here until one of them holds the card.</summary>
    public static async Task<CardCommandsAnswer> ForCardAsync(string card, ClientConfig config, CardCommandLedger ledger, IServerApi api, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(api);
        var computer = CardCommands.Computer(config);
        if (config.Project is not { } project) return new(null, computer, card, null, [], "this client is not connected to a project");
        string? problem = null;
        foreach (var handle in config.Agents.Keys.Order(StringComparer.Ordinal))
        {
            try
            {
                if (await api.GetCardRunAsync(BoardBearer.Device, project, handle, card, ct).ConfigureAwait(false) is { } run)
                    return new(project, computer, run.Card, "board", Rows(config, CardCommands.OfSpec(run.Spec)), null);
            }
            catch (Exception e) when (e is ServerApiException or HttpRequestException or InvalidOperationException)
            {
                problem = e.Message; // not this agent's card, or the board can't be reached: the next one, then what was refused
            }
        }

        if (ledger.RefusedFor(project, card) is { } refused) return new(project, computer, card, "refused", Rows(config, refused), null);
        return new(project, computer, card, null, [],
            $"no agent on this computer holds {card}, so its commands can't be read here"
            + (problem is null ? "" : $" ({problem})") + ". They are shown once a supervised agent here was given the card.");
    }

    /// <summary>The project's merge commands, as the merge queue shows them to this computer.</summary>
    public static async Task<CardCommandsAnswer> ForMergeAsync(ClientConfig config, CardCommandLedger ledger, IServerApi api, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(api);
        var computer = CardCommands.Computer(config);
        const string card = CardCommandLedger.MergeKey;
        if (config.Project is not { } project) return new(null, computer, card, null, [], "this client is not connected to a project");
        string? problem = null;
        try
        {
            if ((await api.GetMergeQueueAsync(BoardBearer.Device, project, ct).ConfigureAwait(false))?.VerifyCommands is { } shown)
                return new(project, computer, card, "board", Rows(config, CardCommands.OfMerge(shown)), null);
        }
        catch (Exception e) when (e is ServerApiException or HttpRequestException or InvalidOperationException)
        {
            problem = e.Message;
        }

        if (ledger.RefusedFor(project, card) is { } refused) return new(project, computer, card, "refused", Rows(config, refused), null);
        return new(project, computer, card, null, [],
            "the board does not show this computer the project's merge commands"
            + (problem is null ? "" : $" ({problem})") + ". They are shown once this computer is the project's merge worker.");
    }
}
