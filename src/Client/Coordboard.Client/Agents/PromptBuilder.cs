using System.Text;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>A run cut off by a client stop or restart: the card and the messages it was handling.</summary>
/// <summary>A run that was cut off. <paramref name="Died"/> (CB-3801): its program ended by itself with an error. <paramref name="NoBoardTools"/> (CB-1259): it had no board tools and did nothing. <paramref name="Unseen"/> (CB-3497): it never reached the agent.</summary>
public sealed record InterruptedRun(string? Card, IReadOnlyList<long> Messages, bool Died = false, bool NoBoardTools = false, bool Unseen = false);

/// <summary>CB-32: the session continues on a new card.</summary>
public sealed record CardChange(string From, string To);

/// <summary>Builds the run prompt: role brief (fresh session) + hand-over note + claimed batch + current card.</summary>
public static class PromptBuilder
{
    public static string Build(string handle, string project, string? roleBrief, string? handover, ClaimResponse claim, InterruptedRun? interrupted = null,
        CardChange? cardChange = null, string? app = null, bool includeGuidance = false)
    {
        var sb = new StringBuilder();
        sb.Append("You are ").Append(handle).Append(" on the coordboard project ").Append(project).AppendLine(".");
        if (cardChange is not null)
        {
            // CB-32: the session continues on the new card; say so first, so the agent does not keep working the old one.
            sb.Append("You finished or left ").Append(cardChange.From).Append("; you are now on ").Append(cardChange.To)
                .AppendLine(" (same session: what you read and decided is still here; the old card's work is done or handed over).");
        }
        if (!string.IsNullOrWhiteSpace(roleBrief))
        {
            sb.AppendLine().AppendLine("## Your role").AppendLine(roleBrief.Trim());
        }

        if (!string.IsNullOrWhiteSpace(handover))
        {
            sb.AppendLine().AppendLine("## Hand-over from your previous session").AppendLine(handover.Trim());
        }

        if (claim.CurrentCard is { } card)
        {
            sb.AppendLine().AppendLine("## Current card");
            sb.Append(card.Key);
            if (!string.IsNullOrWhiteSpace(card.Title))
            {
                sb.Append(" — ").Append(card.Title);
            }

            if (!string.IsNullOrWhiteSpace(card.Status))
            {
                sb.Append(" (").Append(card.Status).Append(')');
            }

            sb.AppendLine();
            if (claim.TaskToken is not null)
            {
                sb.AppendLine("You have a per-task token for this card: call board_context to read its context, and when finished call board_ack (outcome: \"done\" or \"blocked\", summary: \"...\").");
                sb.AppendLine("If your CLI has no MCP support, run `coordboard-client board-context` and `coordboard-client board-ack --outcome done|blocked --summary \"...\"`.");
            }
            else if (claim.CardClaimed)
            {
                sb.AppendLine("The board claimed this card for you: start on it now (no task_claim needed). Read it with task_get first.");
            }

            if (!string.IsNullOrWhiteSpace(card.Prompt))
            {
                sb.AppendLine(card.Prompt.Trim());
            }

            // CB-3340: a supervised run never gets here with such a card; its per-task token can't write a plan.
            if (card.PlanRequired && !card.Supervised)
            {
                sb.AppendLine()
                    .AppendLine("## Plan first (read-only)")
                    .Append("This card requires an approved plan before you may change code (this run is read-only: the editing tools are disabled). ")
                    .Append("Write the plan as a card doc named `plan-").Append(card.Key).Append("` (`doc_put`), ")
                    .Append("then call `plan_request` with `doc=\"plan-").Append(card.Key).Append("`\" (a board tool, so it works where Claude Code hides approval_request; ")
                    .Append("on a board without it, call `approval_request` with `kind=\"plan\"` and the same doc), ")
                    .AppendLine("and end your turn to wait for PO approval.");
            }
        }

        if (interrupted is not null)
        {
            sb.AppendLine().AppendLine("## Your last run was interrupted");
            sb.Append(interrupted.Unseen ? "It could not start, so nothing was done in it"
                : interrupted.NoBoardTools ? "It started without the board's tools and was ended before you could work"
                : interrupted.Died ? "Your program ended with an error while you were working"
                : "The coord client stopped (a restart or an update) while you were working");
            if (!string.IsNullOrWhiteSpace(interrupted.Card))
            {
                sb.Append(" on ").Append(interrupted.Card);
            }

            sb.AppendLine(". Continue where you left off: check what you already did (git status, the card) before redoing anything.");
            if (interrupted.Messages.Count > 0)
            {
                sb.Append(interrupted.Unseen ? "These messages were meant for it and are not settled yet: " : "You had read these messages and not settled them yet: ")
                    .Append(string.Join(", ", interrupted.Messages.Select(n => "#" + n)))
                    .AppendLine(". Settle each one (board_done, board_blocked or board_wait), see board_inbox.");
            }
        }

        sb.AppendLine().Append("## New messages (").Append(claim.Messages.Count).AppendLine(")");
        if (claim.Messages.Count == 0 && (interrupted is not null || claim.CardClaimed))
        {
            sb.AppendLine("None.");
        }
        else if (claim.Messages.Count == 0 && claim.CurrentCard is null && claim.WorkWaiting)
        {
            // CB-543: the agent claims for itself; the board's notices say work is waiting.
            sb.AppendLine("None. You have no card in progress and the board's notices say work is waiting: run task_claim to take your next card (or review / merge turn), then start on it.");
        }
        else if (claim.Messages.Count == 0)
        {
            sb.AppendLine("None: a person woke you by hand. Continue your work: your current card, else setup_current / task_claim for the next one.");
        }

        foreach (var m in claim.Messages)
        {
            sb.Append('#').Append(m.Number);
            if (string.Equals(m.Priority, "high", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append(" [high]");
            }

            if (!string.IsNullOrWhiteSpace(m.From))
            {
                sb.Append(" from ").Append(m.From);
            }

            if (!string.IsNullOrWhiteSpace(m.Title))
            {
                sb.Append(" — ").Append(m.Title);
            }

            if (!string.IsNullOrWhiteSpace(m.Card))
            {
                sb.Append(" (card ").Append(m.Card).Append(')');
            }

            if (m.StillOpen)
            {
                sb.Append(" (still open)");
            }

            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(m.Body))
            {
                sb.AppendLine(m.Body.Trim());
            }

            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(claim.Notices))
        {
            sb.Append("Notices: ").AppendLine(claim.Notices.Trim()).AppendLine();
        }

        sb.AppendLine("## How to work");
        sb.AppendLine("Work only on your current card (or the card task_claim hands you). Never build a Backlog card: Backlog cards are not built until the project manager plans them into a sprint.");
        sb.AppendLine("Settle every message above (board_done, board_reply, board_blocked or board_to_card), then end your turn.");
        sb.AppendLine("Do not wait or poll for new work: the client wakes you when there is something new.");
        if (includeGuidance)
        {
            sb.AppendLine().AppendLine(WorkGuidance.For(app));
        }

        return sb.ToString();
    }
}

/// <summary>The ≤ 2 000-character hand-over note written when a fresh session replaces an old one (SOP 12).</summary>
public static class HandoverNote
{
    public const int MaxLength = 2000;

    public static string Build(
        string reason,
        Guid? previousSession,
        string? previousCard,
        CurrentCard? currentCard,
        RunRecord? lastRun,
        string? lastProgressNote)
    {
        var sb = new StringBuilder();
        sb.Append("Fresh session (").Append(reason).AppendLine(").");
        if (previousSession is { } s)
        {
            sb.Append("Previous session ").Append(s);
            if (!string.IsNullOrWhiteSpace(previousCard))
            {
                sb.Append(" worked on ").Append(previousCard);
            }

            sb.AppendLine(".");
        }

        if (lastRun is not null)
        {
            sb.Append("Last run: ").Append(lastRun.Result ?? "unknown");
            if (lastRun.EndedAt is { } end)
            {
                sb.Append(" at ").Append(end.ToString("u", System.Globalization.CultureInfo.InvariantCulture));
            }

            if (lastRun.ContextTokens is { } c)
            {
                sb.Append(", context ").Append(c).Append(" tokens");
            }

            sb.AppendLine(".");
        }

        if (currentCard is not null)
        {
            sb.Append("Current card: ").Append(currentCard.Key);
            if (!string.IsNullOrWhiteSpace(currentCard.Title))
            {
                sb.Append(" — ").Append(currentCard.Title);
            }

            if (!string.IsNullOrWhiteSpace(currentCard.Status))
            {
                sb.Append(" (").Append(currentCard.Status).Append(')');
            }

            sb.AppendLine(". Read its history with task_get and check the branch with git before you continue.");
        }

        if (!string.IsNullOrWhiteSpace(lastProgressNote))
        {
            sb.AppendLine("Your last progress note:");
            sb.AppendLine(lastProgressNote.Trim());
        }

        var text = sb.ToString().TrimEnd();
        return text.Length <= MaxLength ? text : text[..(MaxLength - 1)] + "…";
    }
}
