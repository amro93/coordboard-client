using Coordboard.Client;
using Coordboard.Client.Local;

namespace Coord.Client.Tests;

/// <summary>CB-528: coordboard-client status shows how an agent runs, its run now and its last runs with their reasons.</summary>
public sealed class StatusCommandTests
{
    [Fact]
    public void Status_names_a_headless_agent_its_run_now_and_why_its_runs_ended()
    {
        var report = """{"handle":"claude-newcard","mode":"client-run","app":"Claude Code","status":"working","statusReason":"on CB-527","workDir":"D:/wt/claude-newcard","branch":"agent/claude-newcard"}""";
        var runs = """
            [
              {"runId":"0193f0d0-0000-7000-8000-000000000003","startedAt":"2026-11-30T05:40:00Z","endedAt":null,"card":"CB-527","handStarted":false},
              {"runId":"0193f0d0-0000-7000-8000-000000000002","startedAt":"2026-11-30T02:30:00Z","endedAt":"2026-11-30T02:31:00Z","card":"CB-431","exitCode":-1,"result":"error","error":"lost: its wrapper ended without ending the run (killed or crashed)","handStarted":false},
              {"runId":"0193f0d0-0000-7000-8000-000000000001","startedAt":"2026-11-30T02:06:00Z","endedAt":"2026-11-30T02:20:00Z","card":"CB-433","exitCode":0,"result":"ok","summary":"reviewed CB-433\nmore","handStarted":false}
            ]
            """;

        var text = StatusCommand.Format("claude-newcard", report, runs);

        text.ShouldContain("claude-newcard: run headless by this client (Claude Code): board pushes start runs this client owns, not any chat");
        text.ShouldContain("status working (on CB-527)");
        text.ShouldContain("run now:");
        text.ShouldContain("CB-527 running");
        text.ShouldContain("last 2 run(s):");
        text.ShouldContain("CB-431 exit -1 error: lost: its wrapper ended");
        text.ShouldContain("CB-433 exit 0 ok: reviewed CB-433");
        text.ShouldNotContain("more");
    }

    [Fact]
    public void A_chat_attaching_as_a_headless_agent_is_told_where_its_work_happens()
    {
        LocalApiNotices.ForAgent(attachedOnly: true, "CB", "cb-monitor").ShouldBeNull();
        var notice = LocalApiNotices.ForAgent(attachedOnly: false, "CB", "claude-newcard")!;
        notice.ShouldContain("claude-newcard is an agent this client runs headless in project CB");
        notice.ShouldContain("coordboard-client status claude-newcard");
    }
}
