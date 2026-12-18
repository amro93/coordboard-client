using Coordboard.Client.Agents;

namespace Coord.Client.Tests;

/// <summary>
/// CB-613: the wake prompt names up to three open items (board-made fields only), STOP/PAUSED first and alone, and the
/// same text is used by the Kilo push and the headless wake.
/// </summary>
public sealed class WakePromptTests
{
    private static WakePeek Peek(bool paused, bool stop, params WakeItem[] items) =>
        new("fp-1", paused, stop, items, items.Length);

    private static readonly WakeItem Review = new("review", "high", "kilo-dev-4", "CB-594", "Tighten the review gate");
    private static readonly WakeItem Ask = new("ask", "normal", "claude-ba", "CB-610", "Fix the flaky test");

    [Fact]
    public void One_item_is_named_with_its_kind_card_sender_and_card_title()
    {
        var prompt = WakePrompt.Build(Peek(false, false, Review));

        prompt.ShouldBe("[coordboard] 1 item: high review CB-594 (kilo-dev-4): Tighten the review gate. " +
                        "Run board_inbox and settle each; with no card in progress, run task_claim. " +
                        "The list may be out of date: board_inbox is the source of truth.");
    }

    [Fact]
    public void More_than_three_items_names_three_then_the_rest_as_a_count()
    {
        var items = new[]
        {
            Review, Ask,
            new WakeItem("event", "normal", "board", "CB-596", "Merge queue"),
            new WakeItem("notice", "info", "board", "CB-597", "Sprint 6 progress"),
            new WakeItem("system", "info", "board", null, "Board note"),
        };

        var prompt = WakePrompt.Build(Peek(false, false, items));

        prompt.ShouldStartWith("[coordboard] 5 items: ");
        prompt.ShouldContain("high review CB-594 (kilo-dev-4)");
        prompt.ShouldContain("CB-610");
        prompt.ShouldContain("CB-596");
        prompt.ShouldContain("+2 more");
        prompt.ShouldNotContain("CB-597"); // the fourth item is only counted
    }

    [Fact]
    public void Stop_and_paused_come_first_and_say_only_that()
    {
        var stop = WakePrompt.Build(Peek(false, true, Review));
        stop.ShouldStartWith("[coordboard] STOP:");
        stop.ShouldNotContain("board_inbox");
        stop.ShouldNotContain("task_claim");

        var paused = WakePrompt.Build(Peek(true, false, Review));
        paused.ShouldStartWith("[coordboard] PAUSED:");
        paused.ShouldNotContain("board_inbox");
        paused.ShouldNotContain("task_claim");
    }

    [Fact]
    public void A_card_title_is_one_line_and_cut_to_sixty_characters()
    {
        var longTitle = new string('x', 80) + "\n\ta second line";
        var prompt = WakePrompt.Build(Peek(false, false, new WakeItem("card", "normal", null, "CB-1", longTitle)));

        prompt.ShouldNotContain("\n");
        prompt.ShouldNotContain("\t");
        prompt.ShouldNotContain(new string('x', 61));
    }

    [Fact]
    public void The_Kilo_push_uses_the_same_text_as_the_headless_wake()
    {
        var peek = Peek(false, false, Review);
        KiloSessionPusher.Prompt(peek).ShouldBe(WakePrompt.Build(peek));
    }
}