using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-362: a plan-first run is read-only through the tool list, not Claude Code's <c>--permission-mode plan</c>. Plan
/// mode refuses the board MCP tools, so the agent could neither write <c>plan-&lt;KEY&gt;</c> nor ask for approval; the
/// disallowed-tools list keeps the board tools callable and only removes the editing tools.
/// </summary>
public sealed class PlanModeTests
{
    [Fact]
    public void A_plan_first_run_disallows_the_editing_tools_but_keeps_the_board_tools_callable()
    {
        var adapter = new TemplateAdapter("claude-code", DefaultAdapters.All["claude-code"]);

        var spec = adapter.Build(new RunContext(
            "claude-api-1", "ACME", "sonnet", Guid.NewGuid(), FreshSession: true,
            "prompt", @"D:\work", "tok", "http://127.0.0.1:7789/mcp", ReadOnly: true));

        spec.Args.ShouldNotContain("--permission-mode", "--permission-mode plan blocks the board MCP tools");

        // Headless Claude Code refuses an MCP tool the run has not allowed, whatever the folder's settings say.
        var allowedIdx = spec.Args.ToList().IndexOf("--allowedTools");
        allowedIdx.ShouldBeGreaterThanOrEqualTo(0);
        spec.Args[allowedIdx + 1].Split(' ', StringSplitOptions.RemoveEmptyEntries).ShouldContain("mcp__coordboard");

        var idx = spec.Args.ToList().IndexOf("--disallowedTools");
        idx.ShouldBeGreaterThanOrEqualTo(0);
        var denied = spec.Args[idx + 1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        denied.ShouldContain("Edit");
        denied.ShouldContain("Write");
        denied.ShouldContain("MultiEdit");
        denied.ShouldContain("NotebookEdit");
        denied.ShouldContain("Bash");
        denied.ShouldNotContain("mcp__coordboard", "the agent must still write plan-<KEY> and call approval_request");
    }

    [Fact]
    public void A_normal_build_run_has_no_read_only_arguments()
    {
        var adapter = new TemplateAdapter("claude-code", DefaultAdapters.All["claude-code"]);

        var spec = adapter.Build(new RunContext(
            "claude-api-1", "ACME", "sonnet", Guid.NewGuid(), FreshSession: false,
            "prompt", @"D:\work", "tok", "http://127.0.0.1:7789/mcp", ReadOnly: false));

        spec.Args.ShouldNotContain("--permission-mode");
        spec.Args.ShouldNotContain("--disallowedTools");
        TemplateAdapter.AllowsBoardTools(spec.Args).ShouldBeTrue("CB-588: every headless run allows the board tools");
    }

    [Fact]
    public void Prompt_builder_explains_plan_doc_and_approval_request_when_plan_required()
    {
        var card = new CurrentCard("CB-362", "Add migration", "doing", null, PlanRequired: true);
        var claim = new ClaimResponse([], null, "", card, false);

        var prompt = PromptBuilder.Build("claude-api-1", "ACME", null, null, claim);

        prompt.ShouldContain("Plan first (read-only)");
        prompt.ShouldContain("plan-CB-362");
        prompt.ShouldContain("plan_request");
        prompt.ShouldContain("approval_request");
        prompt.ShouldContain("kind=\"plan\"");
        // CB-2606: the plan request names the board tool first; the hidden permission tool only as the older fallback.
        prompt.IndexOf("plan_request", StringComparison.Ordinal).ShouldBeLessThan(prompt.IndexOf("approval_request", StringComparison.Ordinal));
        prompt.ShouldNotContain("--permission-mode plan");
    }
}