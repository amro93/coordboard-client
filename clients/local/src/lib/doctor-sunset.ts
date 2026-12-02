// CB-419: the sunset plan from CB-378 (D17 v2). Each heuristic doctor check is deleted when the card that
// retires it ships; the two invariant checks stay. The console lists the plan so an operator can see which
// findings are temporary and which are permanent.

export type SunsetState = "retiring" | "invariant";

export type SunsetRow = {
  /** The doctor check's name as the report uses it. */
  check: string;
  /** The card(s) that retire the heuristic, empty for an invariant check. */
  retiredBy: string[];
  state: SunsetState;
  /** What makes it safe to delete the check. */
  because: string;
};

export const SUNSET: SunsetRow[] = [
  {
    check: "orphaned-bridge",
    retiredBy: ["CB-366", "CB-334"],
    state: "retiring",
    because: "the job object owns the bridge and the MCP is daemon-hosted, so no bridge can be orphaned.",
  },
  {
    check: "shared-bridge-port",
    retiredBy: ["CB-366", "CB-334"],
    state: "retiring",
    because: "one daemon hosts the MCP, so two launchers no longer share a bridge port.",
  },
  {
    check: "two-launchers",
    retiredBy: ["CB-331", "CB-342"],
    state: "retiring",
    because: "takeover plus one daemon and one launcher path.",
  },
  {
    check: "app-without-board-tools",
    retiredBy: ["CB-341"],
    state: "retiring",
    because: "a session without a lease is known first-hand.",
  },
  {
    check: "lost-run",
    retiredBy: ["CB-341"],
    state: "retiring",
    because: "lease expiry replaces the pid sweep.",
  },
  {
    check: "loop-stopped",
    retiredBy: ["CB-365"],
    state: "retiring",
    because: "the loop window is time-based, not a stopped-run flag.",
  },
  {
    check: "mixed-installs",
    retiredBy: ["CB-342", "CB-338"],
    state: "retiring",
    because: "one install, one config and auto-update.",
  },
  {
    check: "not-homed",
    retiredBy: ["CB-322", "CB-347"],
    state: "retiring",
    because: "the home move and the link-time check cover it.",
  },
  {
    check: "adapter-missing",
    retiredBy: ["CB-372"],
    state: "retiring",
    because: "manifests are checked against the installed app.",
  },
  {
    check: "waiting-for-session",
    retiredBy: [],
    state: "invariant",
    because: "an attached-only agent with unread work and no lease is a real state to report.",
  },
  {
    check: "connection",
    retiredBy: [],
    state: "invariant",
    because: "device approval and a live hub connection are invariants.",
  },
];