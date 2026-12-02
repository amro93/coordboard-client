import type { Page } from "@playwright/test";

/** CB-415: a client state with one working agent, as GET /api/local/state answers it. */
export const state = {
  device: {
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
  },
  agents: [
    {
      handle: "dev-agent",
      participantId: "p-dev-agent",
      name: "Dev Agent",
      app: "kilo",
      model: "deepseek",
      roles: ["builder_fullstack"],
      status: "working",
      statusDetail: "DEV-12",
      currentCard: "DEV-12",
      sessionId: "s-1",
      sessionStartedAt: new Date().toISOString(),
      lastWakeAt: new Date().toISOString(),
      restartsToday: 0,
      lastContextTokens: 12_000,
      backoffUntil: null,
      limitUntil: null,
      sameUnreadRepeats: 0,
      localPaused: false,
      forceFresh: false,
      runningRunId: "r-1",
    },
  ],
};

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
  return rows;
}

/** A live point the fake EventSource sends after load: five more calls this minute. */
export const livePoint = point("tool_calls", "dev-agent", nowMinute(), 5, 500, 200);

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
export async function mockConsole(page: Page, options: { points?: Point[]; empty?: boolean } = {}) {
  const points = options.empty ? [] : (options.points ?? metrics());
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) => route.fulfill({ json: state }));
  await page.route(/\/api\/local\/metrics(\?.*)?$/, (route) => route.fulfill({ json: points }));
  await page.route(/\/api\/local\/(issues|projects)(\?.*)?$/, (route) => route.fulfill({ json: [] }));
  await page.route(/\/api\/local\/runs(\?.*)?$/, (route) => route.fulfill({ json: [run] }));
  await page.route(/\/api\/local\/doctor(\?.*)?$/, (route) =>
    route.fulfill({ json: { at: new Date().toISOString(), processes: 0, findings: [], healthy: true } }),
  );
  await page.route(/\/api\/local\/settings(\?.*)?$/, (route) =>
    route.fulfill({
      json: { server: "https://localhost:7030", tenant: "acme", project: "BIM", deviceName: "dev-laptop", contextLimitTokens: 150_000, maxRunMinutes: 60 },
    }),
  );
  await page.route(/\/api\/local\/setup(\?.*)?$/, (route) =>
    route.fulfill({ json: { server: null, project: "BIM", deviceStatus: "approved", defaultFolder: "", apps: [], agents: [] } }),
  );
  await page.route(/\/api\/local\/sessions(\?.*)?$/, (route) => route.fulfill({ json: sessionsSnapshot }));

  await page.addInitScript(
    (payload) => {
      class FakeEventSource {
        static readonly CONNECTING = 0;
        static readonly OPEN = 1;
        static readonly CLOSED = 2;
        readyState = 1;
        onopen: ((event: Event) => void) | null = null;
        onerror: ((event: Event) => void) | null = null;
        onmessage: ((event: MessageEvent) => void) | null = null;
        constructor(url: string) {
          const data = url.includes("/sessions/stream") ? payload.sessions : url.includes("/inboxes/stream") ? payload.inboxes : payload.metrics;
          setTimeout(() => {
            this.onopen?.(new Event("open"));
            this.onmessage?.(new MessageEvent("message", { data: JSON.stringify(data) }));
          }, 50);
        }
        close() {
          this.readyState = 2;
        }
        addEventListener() {}
        removeEventListener() {}
      }
      // eslint-disable-next-line @typescript-eslint/no-explicit-any
      (window as any).EventSource = FakeEventSource;
    },
    { metrics: livePoint, sessions: sessionsSnapshot, inboxes: inboxesSnapshot },
  );
}