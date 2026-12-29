import type { Page } from "@playwright/test";

const device = {
  server: "https://localhost:7030",
  tenant: "acme",
  project: "BIM",
  deviceId: "6f7a4c5e-2f0c-4c1e-9b3a-1a2b3c4d5e6f",
  name: "dev-laptop",
  status: "approved",
  fingerprint: "sha256:abc",
  lastError: null,
  push: "live",
  pushConnectedAt: new Date().toISOString(),
  pushReconnects: 0,
  signedIn: true,
  approvalUrl: null,
  credentialStore: "os",
  contextLimitTokens: 150_000,
  maxRunMinutes: 60,
};

function agent(index: number) {
  const card = `DEV-${12 + index}`;
  return {
    handle: index === 0 ? "dev-agent" : `dev-agent-${index + 1}`,
    participantId: `p-dev-agent-${index}`,
    name: index === 0 ? "Dev Agent" : `Dev Agent ${index + 1}`,
    app: "kilo",
    model: "deepseek",
    roles: ["builder_fullstack"],
    status: "working",
    statusDetail: card,
    currentCard: card,
    sessionId: `s-${index + 1}`,
    sessionStartedAt: new Date().toISOString(),
    lastWakeAt: new Date().toISOString(),
    restartsToday: 0,
    lastContextTokens: 12_000,
    backoffUntil: null,
    limitUntil: null,
    sameUnreadRepeats: 0,
    localPaused: false,
    forceFresh: false,
    runningRunId: `r-${index + 1}`,
  };
}

/** CB-415: a client state with one working agent (or more, for CB-421's 20-agent budget). */
export function stateWith(agentCount = 1) {
  return {
    device,
    version: "1.4.2",
    port: 7788,
    clis: [
      { name: "claude-code", provider: "Anthropic", available: true, path: "C:/Users/me/.local/bin/claude.exe", version: "2.1.331", source: "detected at ~/.local/bin", candidates: [{ path: "C:/Users/me/.local/bin/claude.exe", source: "~/.local/bin", version: "2.1.331", runs: true, inUse: true }] },
      { name: "kilo", provider: "Kilo", available: true, path: "C:/Program Files/nodejs/kilo.cmd", version: "kilo 1.0.0", source: "PATH", candidates: [
        { path: "C:/Program Files/nodejs/kilo.cmd", source: "npm global", version: "1.0.0", runs: true, inUse: true },
        { path: "C:/Users/me/AppData/Local/KiloDesktop/app-1.2/resources/kilo/win/bin/kilo.exe", source: "Kilo Desktop", version: "2.0.0", runs: true, inUse: false },
      ] },
      // CB-654 review: keep one CLI that is not found, so the Devices and builds test (CB-584) still sees that state.
      { name: "antigravity", provider: "Google", available: false, path: null, version: null, candidates: [] },
    ],
    agents: Array.from({ length: agentCount }, (_, index) => agent(index)) };
}

export const state = stateWith(1);

/** CB-584: two enrolments on this machine, each with its own device and the machine port. */
export const projects = [
  { project: "BIM", server: "https://localhost:7030", tenant: "acme", first: true, path: "/", deviceStatus: "approved", deviceId: "6f7a4c5e-2f0c-4c1e-9b3a-1a2b3c4d5e6f", port: 7788, agents: [agent(0)] },
  { project: "OPS", server: "https://board.example.com", tenant: "acme", first: false, path: "/projects/OPS/", deviceStatus: "pending", deviceId: "aa11bb22-cc33-dd44-ee55-ff6677889900", port: 7788, agents: [] },
];

export type Point = { series: string; agent: string; minute: number; count: number; sum: number; min: number; max: number; average: number };

const nowMinute = () => Math.floor(Date.now() / 60_000);

function point(series: string, agent: string, minute: number, count: number, sum: number, max = sum): Point {
  return { series, agent, minute, count, sum, min: 0, max, average: count ? sum / count : 0 };
}

/** Ten minutes of metrics for dev-agent: calls, errors, runs, tokens, waiting and two tools. */
export function metrics(): Point[] {
  const now = nowMinute();
  const rows: Point[] = [];
  for (let i = 1; i <= 10; i++) {
    const minute = now - i;
    rows.push(
      point("tool_calls", "dev-agent", minute, 2, 240, 180),
      ...(i % 3 === 0 ? [point("tool_errors", "dev-agent", minute, 1, 40)] : []),
      point("runs", "dev-agent", minute, i === 0 ? 0 : 1, 30),
      point("tokens_in", "dev-agent", minute, 1, 1200),
      point("tokens_out", "dev-agent", minute, 1, 300),
      point("tool:board_inbox", "dev-agent", minute, 2, 90),
      point("tool:task_claim", "dev-agent", minute, 1, 210),
    );
  }
  rows.push(point("messages_waiting", "dev-agent", now, 1, 3, 3));
  // CB-419: the doctor's finding count per check (the Doctor page's trend).
  for (let i = 1; i <= 6; i++) rows.push(point("doctor_findings", "*", now - i * 5, 1, i % 3, i % 3));
  return rows;
}

/** CB-419: one finding per fix kind, so the Doctor page shows severity groups, a one-click fix and a confirm fix. */
export const doctorFindings = [
  {
    id: "orphaned-bridge:dev-agent", check: "orphaned-bridge", agent: "dev-agent", severity: "critical",
    title: "An orphaned bridge is running", evidence: "pid 4242 has no wrapper", fix: "End the orphaned bridge.",
    fixKind: "confirm", card: "CB-370",
  },
  {
    id: "connection", check: "connection", agent: null, severity: "high",
    title: "The device is unreachable", evidence: "the last call answered 401", fix: "The client reconnects by itself.",
    fixKind: "auto", card: "CB-351",
  },
  {
    id: "not-homed", check: "not-homed", agent: "dev-agent", severity: "medium",
    title: "An agent is not homed here", evidence: "dev-agent is homed on another device", fix: "Remove it from client.json.",
    fixKind: "manual", card: "CB-322",
  },
];

export const doctorReport = {
  at: new Date().toISOString(),
  processes: 3,
  findings: doctorFindings,
  healthy: false,
};

export const doctorFixReport = {
  at: new Date().toISOString(),
  results: [
    { id: "connection", check: "connection", agent: null, outcome: "fixed", detail: "the connection is back" },
  ],
  after: { ...doctorReport, findings: doctorFindings.filter((f) => f.check !== "connection") },
};

export const restartResult = {
  handle: "dev-agent", outcome: "restarted", detail: "started on its last conversation",
  app: "kilo", conversation: "s-1", oldPid: 4242, newPid: 5252,
};
/** CB-421: a full hour of metrics for any number of agents (the performance budget uses 20). */
export function metricsForAgents(agentCount: number, minutes = 60): Point[] {
  const now = nowMinute();
  const rows: Point[] = [];
  for (let a = 0; a < agentCount; a++) {
    const handle = a === 0 ? "dev-agent" : `dev-agent-${a + 1}`;
    for (let i = 0; i < minutes; i++) {
      const minute = now - i;
      rows.push(
        point("tool_calls", handle, minute, 2, 240, 180),
        point("tool_errors", handle, minute, i % 7 === 0 ? 1 : 0, i % 7 === 0 ? 40 : 0),
        point("runs", handle, minute, 1, 30),
        point("tokens_in", handle, minute, 1, 1200),
        point("tokens_out", handle, minute, 1, 300),
        point("tool:board_inbox", handle, minute, 2, 90),
        point("tool:task_claim", handle, minute, 1, 210),
      );
    }
  }
  rows.push(point("messages_waiting", "dev-agent", now, 1, 3, 3));
  return rows;
}

/**
 * A live point the fake EventSource sends after load: five more calls this minute. CB-902: made when a test runs, not
 * when the file loads: in a long suite the load-time minute is a past one, where the history already has a point.
 */
export const livePoint = () => point("tool_calls", "dev-agent", nowMinute(), 5, 500, 200);

/** CB-417: an empty live-sessions snapshot (the Sessions page in the shell). */
export const sessionsSnapshot = { at: new Date().toISOString(), live: [], ended: [] };

/** CB-418: one escalated message in dev-agent's inbox. */
export const inboxesSnapshot = {
  at: new Date().toISOString(),
  error: null,
  agents: [
    {
      handle: "dev-agent",
      error: null,
      receipts: [
        {
          number: 7, title: "Which option?", from: "PO", priority: "high", card: "DEV-12",
          createdAt: new Date(Date.now() - 600_000).toISOString(), deliveredAt: null, readAt: null, doneAt: null,
          outcome: null, note: null, waitsOn: null, blocked: false, held: false, stillOpen: false, escalated: true,
        },
      ],
    },
  ],
};

/** CB-420: three live log lines the fake log stream sends (an error, a back-off and an info line). */
export const logLines = [
  { seq: 1, at: new Date().toISOString(), kind: "error", agent: "dev-agent", message: "run failed: exit 1", level: "error" },
  { seq: 2, at: new Date().toISOString(), kind: "backoff", agent: "dev-agent", message: "back-off 30 s", level: "warning" },
  { seq: 3, at: new Date().toISOString(), kind: "info", agent: null, message: "signed in", level: "info" },
];

/** CB-420: three console actions from the action log (the Audit page), newest first. */
export const auditRows = [
  { id: 3, project: "BIM", handle: "device", at: new Date(Date.now() - 30_000).toISOString(), action: "rotate-key", result: "done", ok: true, who: "amro (console)" },
  { id: 2, project: "BIM", handle: "ghost", at: new Date(Date.now() - 60_000).toISOString(), action: "resume", result: "resumed", ok: false, who: "amro (console)" },
  { id: 1, project: "BIM", handle: "dev-agent", at: new Date(Date.now() - 120_000).toISOString(), action: "pause", result: "paused", ok: true, who: "amro (console)" },
];

/** CB-420: the Policies page's read. */
export const policies = {
  limits: { contextLimitTokens: 150_000, maxRunMinutes: 60, maxConcurrentTasks: 2, runSlots: [{ app: "kilo", slots: 3 }] },
  agents: [
    { handle: "dev-agent", app: "kilo", model: "deepseek", roles: ["builder_fullstack"], supervised: true, autoClaim: false, attachedOnly: false, workDir: "D:/work/dev", cliAvailable: true },
  ],
  clis: [
    { name: "claude", provider: "anthropic", available: false, path: null, version: null, reason: "claude not found" },
    { name: "kilo", provider: "kilo", available: true, path: "C:/tools/kilo.exe", version: "kilo 1.2.3", reason: null },
  ],
};

/** CB-3067: the commands the owner allowed here, and a card that waits for a yes. */
export const cardCommands = {
  project: "BIM",
  computer: "Office PC",
  allowed: ["dotnet build"],
  waiting: [
    {
      card: "BIM-12",
      at: "2026-12-26T10:00:00Z",
      approve: "coordboard-client card-commands approve BIM-12",
      commands: [
        { gate: "build", text: "dotnet build", allowed: true, cannotAllow: null },
        { gate: "test", text: "dotnet test --filter Smoke", allowed: false, cannotAllow: null },
      ],
    },
  ],
};

/** One ended run, so the Agents page's run history (RunsTable) has a row. */
export const run = {
  runId: "r-1",
  handle: "dev-agent",
  sessionId: "s-1",
  startedAt: new Date(Date.now() - 3_600_000).toISOString(),
  endedAt: new Date(Date.now() - 3_500_000).toISOString(),
  durationSeconds: 100,
  freshSession: false,
  handStarted: false,
  card: "DEV-12",
  messageNumbers: [],
  result: "ok",
  exitCode: 0,
  contextTokens: 12_000,
  tokensIn: 1_200,
  tokensOut: 300,
  loopDetected: false,
  error: null,
};

/**
 * Mocks the local API and replaces EventSource with a shim that opens and sends one live point,
 * so the Overview is exercised end to end (initial read + stream) without a client daemon.
 */
/** CB-681: R1-R10 as the client returns them (two firing, the rest clear) and the CB-680 meter snapshot. */
const nowIso = new Date().toISOString();
// CB-681 review fix: links point at the board web app (boardWebUrl), never the API server, and carry no #fragment.
export const RUNBOOK_URL = "https://board.test/knowledge/docs/sop-v2%2F12-sop-operations";
export const runbookLabel = (section: string) => `sop-v2/12-sop-operations §4 · ${section}`;
const alertRow = (
  id: string, title: string, rule: string, severity: string, runbook: string, firing: boolean,
  evidence: string, since: string | null, ageSeconds: number | null,
) => ({ id, title, rule, severity, runbook, firing, evidence, since, runbookUrl: RUNBOOK_URL, runbookLabel: runbookLabel(runbook), ageSeconds });

export const alertsSnapshot = {
  evaluatedAt: nowIso,
  project: "BIM",
  deviceId: "6f7a4c5e-2f0c-4c1e-9b3a-1a2b3c4d5e6f",
  scope: "machine",
  alerts: [
    alertRow("zombie", "Zombie activity", "R1", "warning", "R6", true, "2 fence rejection(s) in the last 15 min", nowIso, 900),
    alertRow("lease-churn", "Lease churn", "R2", "warning", "R5", false, "1 lease expiration(s) in the last hour (threshold: more than 3)", null, null),
    alertRow("stuck-task", "Stuck task", "R3", "critical", "R1", true, "CB-681: client-run for 2.4 h", nowIso, 5400),
    alertRow("blocked-pile-up", "Blocked pile-up", "R4", "warning", "R2", false, "2 blocked card(s) (threshold: more than 10)", null, null),
    alertRow("provider-paused", "Provider paused", "R5", "info", "R3", false, "no provider breaker is open on this machine", null, null),
    alertRow("auth-failure", "Auth failure", "R6", "critical", "R4", false, "no auth failure in the last day", null, null),
    alertRow("board-unreachable", "Board unreachable", "R7", "critical", "R7", false, "the board link is live", null, null),
    alertRow("disk", "Disk pressure", "R8", "warning", "R8", false, "worktree volume 42.0% used (threshold: more than 80%)", null, null),
    alertRow("secret-found", "Secret found", "R9", "critical", "R9", false, "no secret found in a diff", null, null),
    alertRow("queue-starvation", "Queue starvation", "R10", "critical", "R10", false, "no queued work for this client", null, null),
  ],
};

export const otelSnapshot = {
  meter: "CoordBoard.Supervisor",
  gauges: [
    { name: "provider_slots_in_use", label: "kilo", value: 2 },
    { name: "provider_paused", label: "kilo", value: 0 },
    { name: "worktrees_on_disk", label: "host", value: 3 },
  ],
  projects: {
    BIM: [
      { name: "task_claims_total", project: "BIM", labels: "cli=kilo,supervised=true", count: 1, sum: 4 },
      { name: "nudges_total", project: "BIM", labels: "cli=kilo,reason=no_ack", count: 1, sum: 2 },
      { name: "verify_failures_total", project: "BIM", labels: "gate=test", count: 1, sum: 1 },
      { name: "blocked_total", project: "BIM", labels: "cli=kilo,reason=max_nudges", count: 1, sum: 1 },
      { name: "fence_rejections_total", project: "BIM", labels: "operation=check", count: 1, sum: 2 },
      { name: "lease_expirations_total", project: "BIM", labels: "", count: 1, sum: 1 },
      { name: "agent_idle_kills_total", project: "*", labels: "cli=kilo", count: 1, sum: 1 },
      { name: "heartbeat_latency_ms_count", project: "BIM", labels: "", count: 1, sum: 2 },
      { name: "heartbeat_latency_ms_sum", project: "BIM", labels: "", count: 1, sum: 240 },
      { name: "agent_tokens_total", project: "BIM", labels: "cli=kilo", count: 1, sum: 15200 },
      { name: "agent_cost_usd_total", project: "BIM", labels: "cli=kilo", count: 1, sum: 0.42 },
    ],
  },
};

export async function installCoordinatorAlerts(page: Page) {
  await page.route(/\/api\/local\/alerts(\?.*)?$/, (route) => route.fulfill({ json: alertsSnapshot }));
  await page.route(/\/api\/local\/otel-metrics(\?.*)?$/, (route) => route.fulfill({ json: otelSnapshot }));
}

export async function mockConsole(page: Page, options: { points?: Point[]; empty?: boolean; agents?: number } = {}) {
  const points = options.empty ? [] : (options.points ?? metrics());
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) => route.fulfill({ json: stateWith(options.agents ?? 1) }));
  await page.route(/\/api\/local\/metrics(\?.*)?$/, (route) => route.fulfill({ json: points }));
  await page.route(/\/api\/local\/issues(\?.*)?$/, (route) => route.fulfill({ json: [] }));
  await page.route(/\/api\/local\/projects(\?.*)?$/, (route) => route.fulfill({ json: projects }));
  await page.route(/\/api\/local\/runs(\?.*)?$/, (route) => route.fulfill({ json: [run] }));
  await page.route(/\/api\/local\/doctor\/fix$/, (route) => route.fulfill({ json: doctorFixReport }));
  await page.route(/\/api\/local\/agents\/([^/]+)\/restart$/, (route) => route.fulfill({ json: restartResult }));
  await page.route(/\/api\/local\/doctor(\?.*)?$/, (route) => route.fulfill({ json: doctorReport }));
  await page.route(/\/api\/local\/settings(\?.*)?$/, (route) =>
    route.fulfill({
      json: { server: "https://localhost:7030", tenant: "acme", project: "BIM", deviceName: "dev-laptop", contextLimitTokens: 150_000, maxRunMinutes: 60, boardWebUrl: "https://board.test", port: 7788 },
    }),
  );
  await page.route(/\/api\/local\/setup(\?.*)?$/, (route) =>
    route.fulfill({ json: { server: null, project: "BIM", deviceStatus: "approved", defaultFolder: "", apps: [], agents: [] } }),
  );
  await page.route(/\/api\/local\/sessions(\?.*)?$/, (route) => route.fulfill({ json: sessionsSnapshot }));
  // CB-420: the audit answers its filters the way the client does (an action prefix, a result).
  await page.route(/\/api\/local\/audit(\?.*)?$/, (route) => {
    const q = new URL(route.request().url()).searchParams;
    const target = q.get("target");
    const result = q.get("result");
    const rows = auditRows.filter(
      (r) =>
        (!target || (target === "device" ? r.handle === "device" : target === "agents" ? r.handle === "dev-agent" : r.handle === target)) &&
        (!result || (result === "ok") === r.ok),
    );
    return route.fulfill({ json: rows });
  });
  await page.route(/\/api\/local\/policies(\?.*)?$/, (route) => route.fulfill({ json: policies }));
  await page.route(/\/api\/local\/card-commands(\?.*)?$/, (route) => route.fulfill({ json: cardCommands }));
  // CB-728: by default the board offers no client build (the Devices page keeps the "how to update" note).
  await page.route(/\/api\/local\/update\/available(\?.*)?$/, (route) =>
    route.fulfill({ json: { current: "1.4.2", latest: null, updateAvailable: false, updating: false, lastUpdate: null, error: null } }),
  );
  await installCoordinatorAlerts(page);

  await page.addInitScript(
    (payload) => {
      class FakeEventSource {
        static readonly CONNECTING = 0;
        static readonly OPEN = 1;
        static readonly CLOSED = 2;
        static instances: FakeEventSource[] = [];
        readyState = 1;
        onopen: ((event: Event) => void) | null = null;
        onerror: ((event: Event) => void) | null = null;
        onmessage: ((event: MessageEvent) => void) | null = null;
        private readonly url: string;
        constructor(url: string) {
          this.url = url;
          FakeEventSource.instances.push(this);
          const data = url.includes("/sessions/stream") ? payload.sessions : url.includes("/inboxes/stream") ? payload.inboxes : payload.metrics;
          setTimeout(() => {
            this.onopen?.(new Event("open"));
            this.onmessage?.(new MessageEvent("message", { data: JSON.stringify(data) }));
          }, 50);
        }
        close() {
          this.readyState = 2;
        }
        // CB-420: the client log stream sends named "log" events.
        addEventListener(type: string, listener: (event: MessageEvent) => void) {
          if (type !== "log" || !this.url.endsWith("/log")) return;
          setTimeout(() => {
            for (const line of payload.logs) listener(new MessageEvent("log", { data: JSON.stringify(line) }));
          }, 60);
        }
        removeEventListener() {}
      }
      // eslint-disable-next-line @typescript-eslint/no-explicit-any
      (window as any).EventSource = FakeEventSource;
      // CB-421: push one more metrics point into the page, as the real stream would.
      // eslint-disable-next-line @typescript-eslint/no-explicit-any
      (window as any).__pushMetric = (point: unknown) => {
        for (const source of FakeEventSource.instances) {
          if (source.url.includes("/metrics/stream")) {
            source.onmessage?.(new MessageEvent("message", { data: JSON.stringify(point) }));
          }
        }
      };
    },
    { metrics: livePoint(), sessions: sessionsSnapshot, inboxes: inboxesSnapshot, logs: logLines },
  );
}

/** The buttons and lists that say nothing, by name. */
export const withoutHint = (page: Page) =>
  page.locator("body").evaluate((body) => {
    const quiet = /^(Cancel|Close|Back|Save|Done|Send)$/;
    return [...body.querySelectorAll<HTMLElement>("button, select")]
      .filter((b) => b.getClientRects().length > 0)
      .filter((b) => !b.hasAttribute("data-hint") || b.hasAttribute("title"))
      .map((b) => b.getAttribute("aria-label") ?? b.textContent?.trim() ?? "?")
      .filter((name) => !quiet.test(name));
  });
