// Hand-written types for the client's local API (src/Client/Coordboard.Client/Local/LocalApi.cs).

// CB-342: the client serves several projects; another project's page is /projects/{key}/ and its API lives under it.
export const PROJECT_PREFIX = (() => {
  const m = /^\/projects\/([^/]+)/.exec(window.location.pathname);
  return m ? `/projects/${m[1]}` : "";
})();

const BASE = `${PROJECT_PREFIX}/api/local`;

/** The client's own words, and "unknown": the page's word while the client does not answer (CB-3131). */
export type AgentStatus = "working" | "idle" | "waiting" | "stuck" | "paused" | "at limit" | "no session" | "unknown";

export type DeviceState = {
  server: string | null;
  tenant: string | null;
  project: string | null;
  deviceId: string | null;
  name: string;
  status: string;
  fingerprint: string | null;
  lastError: string | null;
  push: string;
  pushConnectedAt: string | null;
  pushReconnects: number;
  signedIn: boolean;
  /** CB-292: "Signed in", "Signed out" (the board ended the sign-in) or "Not signed in". */
  signInState?: string;
  signInNotice?: string | null;
  approvalUrl: string | null;
  /** CB-3615: the project on the board (absent from an older client). */
  projectUrl?: string | null;
  /** CB-4349: the client runs as root, where Claude Code refuses bypass mode. */
  runsAsRoot?: boolean;
  credentialStore: string;
  contextLimitTokens: number;
  maxRunMinutes: number;
};

export type Agent = {
  handle: string;
  participantId: string;
  name: string | null;
  app: string | null;
  canManageKilo?: boolean;
  model: string | null;
  roles: string[];
  status: AgentStatus;
  statusDetail: string | null;
  currentCard: string | null;
  sessionId: string | null;
  sessionStartedAt: string | null;
  lastWakeAt: string | null;
  restartsToday: number;
  lastContextTokens: number | null;
  backoffUntil: string | null;
  limitUntil: string | null;
  sameUnreadRepeats: number;
  localPaused: boolean;
  forceFresh: boolean;
  runningRunId: string | null;
  /** CB-3615: how a Claude Code agent starts next; null or absent for other apps. */
  startMode?: "checks" | "bypass" | "auto" | null;
};

/** CB-584: the machine's build and the CLIs, with the device and agents. The CLI shape is CB-420's CliStatus below. */
export type ClientState = {
  device: DeviceState; version: string | null; port: number; clis: CliStatus[]; agents: Agent[];
  /** CB-3462: the port in client.json when the client listens on another one (it takes this one at its next start); absent from an older client. */
  savedPort?: number | null;
  /** CB-728: the last update from the board (absent before the first one). */
  lastUpdate?: ClientUpdateOutcome | null;
  /** CB-2919: the agents whose command rules need the person (absent from an older client). */
  rules?: AgentRules[];
};

/** CB-2919: a Claude Code agent that waits for the yes, gets no work, or may change files outside its work folder. */
export type AgentRules = { handle: string; canWork: boolean; why: string | null; waitsForYes: boolean; wider: string | null };

/** CB-728: what the last update did (written by the update helper, reported to the board once). */
export type ClientUpdateOutcome = {
  from: string; to: string; outcome: "updated" | "rolled_back"; reason: string | null; at: string; reported: boolean;
};
/** CB-728: the board's newest client build for this machine. */
export type ClientBuildManifest = { version: string; file: string; size: number; sha256: string; os?: string | null; notes?: string | null; warning?: string | null };
export type ClientUpdateAvailability = {
  current: string | null; latest: ClientBuildManifest | null; updateAvailable: boolean; updating: boolean;
  lastUpdate: ClientUpdateOutcome | null; error: string | null;
};
export type ClientUpdateResult = {
  outcome: "updating" | "up-to-date" | "no-build" | "busy" | "failed"; detail: string; current: string | null; latest: string | null;
  newDir?: string | null;
};
// The build is the machine's, not a project's: no project prefix.
export const getUpdateAvailable = () => apiFetch<ClientUpdateAvailability>("/api/local/update/available");
export const startUpdate = () => apiFetch<ClientUpdateResult>("/api/local/update", { method: "POST" });
/** CB-3462: restarts the client on the same build, so it takes the port client.json has now. */
export const restartClient = () => apiFetch<{ restarting: boolean }>("/api/local/restart", { method: "POST" });

export type Run = {
  runId: string;
  handle: string;
  sessionId: string;
  startedAt: string;
  endedAt: string | null;
  durationSeconds: number | null;
  freshSession: boolean;
  handStarted: boolean;
  card: string | null;
  messageNumbers: number[];
  result: string | null;
  exitCode: number | null;
  contextTokens: number | null;
  tokensIn: number | null;
  tokensOut: number | null;
  loopDetected: boolean;
  error: string | null;
};

export type QueueItem = {
  number: number;
  priority: string;
  from: string | null;
  title: string | null;
  card: string | null;
  stillOpen: boolean;
  claimedAt: string;
  sessionId: string;
  state: string;
};

export type LogLevel = "error" | "warning" | "info";
/** CB-420: `level` comes from the kind (error, stuck, timeout, loop = error; backoff, limit = warning; else info). */
export type LogEntry = { seq: number; at: string; kind: string; agent: string | null; message: string; level?: LogLevel };

export type Settings = {
  server: string | null;
  tenant: string | null;
  project: string | null;
  deviceName: string | null;
  contextLimitTokens: number | null;
  maxRunMinutes: number | null;
  /** CB-681: the board web app, where the alert runbooks are read; null means the console shows the section only. */
  boardWebUrl: string | null;
  /** CB-720: auto-start a Kilo session when work waits with no session for N minutes (0 = off). */
  kiloAutoStartMinutes?: number | null;
  /** The local port (1024-65535); a change applies after the client restarts. */
  port?: number | null;
  /** CB-3462: the port the running client listens on; absent from an older client. */
  listeningPort?: number | null;
  /** CB-2286: install the Claude ACP adapter (and a private Node.js when needed) without a click or an approval. */
  autoInstallClaudeAcp?: boolean | null;
};

export type AgentAction = "pause" | "resume" | "fresh" | "revoke-token" | "wake" | "with-checks" | "stop" | "kill" | "interrupt" | "send-message";

/** Setup wizard step 3 (SOP 30): an agent app the client knows, found on PATH or not. */
export type DetectedApp = { key: string; name: string; configFile: string; command: string | null; path: string | null; found: boolean;
  /** CB-3387: the app's name for `link --app` when this page can't connect it; an older client does not send it. */
  byHand?: string | null;
};

export type SetupInfo = {
  server: string | null;
  project: string | null;
  deviceStatus: string;
  defaultFolder: string;
  /** CB-1450: where project folders go by default (Documents/coordboard); an older client does not send it. */
  folderRoot?: string;
  apps: DetectedApp[];
  agents: { handle: string; app: string | null; workDir: string | null }[];
};

export type ConnectionTest = { ok: boolean; detail: string };

export type AgentSetupResult = {
  handle: string;
  app: string;
  folder: string;
  created: boolean;
  gitInit: boolean;
  cloned?: boolean;
  configFile: string;
  test: ConnectionTest;
  instructionsFile?: string | null;
  hasInstructions?: boolean;
};

export class ApiRequestError extends Error {
  readonly status: number;
  /** CB-3617: which option each reason is about, when the client says so. */
  readonly problems: ClaudeOptionNote[];
  constructor(status: number, message: string, problems: ClaudeOptionNote[] = []) {
    super(message);
    this.status = status;
    this.problems = problems;
  }
}

export async function apiFetch<T>(path: string, init?: RequestInit): Promise<T> {
  const res = await fetch(path, {
    credentials: "same-origin",
    ...init,
    headers: { "Content-Type": "application/json", ...(init?.headers ?? {}) },
  });
  if (!res.ok) {
    let message = res.statusText;
    let problems: ClaudeOptionNote[] = [];
    try {
      const problem = (await res.json()) as { detail?: string; title?: string; problems?: ClaudeOptionNote[] };
      message = problem.detail ?? problem.title ?? message;
      problems = problem.problems ?? [];
    } catch {
      // not JSON
    }
    throw new ApiRequestError(res.status, message, problems);
  }
  if (res.status === 204) return undefined as T;
  const text = await res.text();
  return (text ? JSON.parse(text) : undefined) as T;
}

export const getState = () => apiFetch<ClientState>(`${BASE}/state`);

/** CB-342: one project this client serves (the first is the top level of client.json). */
export type Project = {
  project: string | null;
  server: string | null;
  tenant: string | null;
  first: boolean;
  path: string;
  deviceStatus: string | null;
  /** CB-584: this enrolment's device key and the machine port its page is served on. */
  deviceId: string | null;
  port: number;
  agents: Agent[];
};

// The projects list is the client's own (never under a project's prefix).
export const getProjects = () => apiFetch<Project[]>("/api/local/projects");
export const addProject = (body: { server: string; project: string; tenant?: string; name?: string }) =>
  apiFetch<{ path: string }>("/api/local/projects", { method: "POST", body: JSON.stringify(body) });
export const removeProject = (project: string) =>
  apiFetch<void>(`/api/local/projects/${encodeURIComponent(project)}`, { method: "DELETE" });
export const getRuns = (handle?: string) =>
  apiFetch<Run[]>(`${BASE}/runs${handle ? `?handle=${encodeURIComponent(handle)}` : ""}`);
export const getQueue = (handle: string) => apiFetch<QueueItem[]>(`${BASE}/agents/${encodeURIComponent(handle)}/queue`);
/** CB-357: how an agent runs on this client (the same block as the board's Connected client page). */
export type AgentReport = {
  handle: string;
  mode: "client-run" | "run-attached" | "mcp-attached";
  app: string | null;
  command: string | null;
  resumeRunCommand: string | null;
  cliFoundAt: string | null;
  cliFoundVia: string | null;
  workDir: string | null;
  branch: string | null;
  sessionId: string | null;
  sessionStartedAt: string | null;
  transcriptPath: string | null;
  resumeCommand: string | null;
  wrapperPid: number | null;
  wrapperCommand: string | null;
  attachedAt: string | null;
  mcpSettingsFile: string | null;
  status: string;
  statusReason: string | null;
  statusSince: string | null;
  nextWakeAt: string | null;
};
export const getAgentReport = (handle: string) =>
  apiFetch<{ report: AgentReport; runs: Run[] }>(`${BASE}/agents/${encodeURIComponent(handle)}/report`);
export const getIssues = () => apiFetch<LogEntry[]>(`${BASE}/issues`);
export const setCliPath = (cli: string, path: string) =>
  apiFetch<CliStatus>(`${BASE}/clis/${encodeURIComponent(cli)}/path`, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ path }) });
export const clearCliPath = (cli: string) =>
  apiFetch<void>(`${BASE}/clis/${encodeURIComponent(cli)}/path`, { method: "DELETE" });
/** CB-3177: looks for every agent CLI again; answers when that is done. */
export const recheckClis = () => apiFetch<CliStatus[]>(`${BASE}/clis/recheck`, { method: "POST" });
/** CB-89: the outcome of one console action (a wake answers Started, Paused, AtLimit, NothingNew, ...). */
export type AgentActionResult = { ok: boolean; result: string };
/** CB-656: install a missing CLI; the client asks the PO on the board first and installs only after Approve. */
export type CliInstallResult = {
  cli: string;
  outcome: "installed" | "already-available" | "refused" | "approval-pending" | "missing-prerequisite" | "failed";
  detail: string;
  ok: boolean;
  path?: string | null;
  version?: string | null;
  signIn?: string | null;
  output?: string[] | null;
};
export const installCli = (cli: string) =>
  apiFetch<CliInstallResult>(`${BASE}/clis/${encodeURIComponent(cli)}/install`, { method: "POST" });
/** CB-669: the operator's text goes in the request body, never the URL. */
export const agentAction = (handle: string, action: AgentAction, message?: string) =>
  apiFetch<AgentActionResult>(`${BASE}/agents/${encodeURIComponent(handle)}/${action}`, {
    method: "POST",
    ...(message === undefined ? {} : { body: JSON.stringify({ message }) }),
  });
export const rotateKey = () => apiFetch<{ fingerprint: string }>(`${BASE}/device/rotate`, { method: "POST" });
export const enrollDevice = () => apiFetch<unknown>(`${BASE}/device/enroll`, { method: "POST" });
/** CB-3675: a sign-in that runs: the board's page in the browser, or a short code to approve in any browser. */
export type SignInProgress = {
  id: string;
  state: "waiting" | "connected" | "failed";
  way: "browser" | "code" | null;
  authorizeUrl: string | null;
  opened: boolean;
  userCode: string | null;
  verificationUri: string | null;
  lines: { text: string; error: boolean }[];
};
export const signIn = (code: boolean) => apiFetch<SignInProgress>(`${BASE}/signin${code ? "?code=true" : ""}`, { method: "POST" });
export const getSignIn = (id: string) => apiFetch<SignInProgress>(`${BASE}/connect/${id}`);
export const signOut = () => apiFetch<void>(`${BASE}/signout`, { method: "POST" });
export const getSettings = () => apiFetch<Settings>(`${BASE}/settings`);
export const saveSettings = (s: Settings) => apiFetch<void>(`${BASE}/settings`, { method: "PUT", body: JSON.stringify(s) });
/** CB-3350: the old per-agent HTTP address: on here, set by a person, allowed by the workspace, and who called it. */
export type HttpAddress = {
  on: boolean;
  set: boolean;
  allowed: boolean;
  agents: { handle: string; firstSeen: string; lastSeen: string; calls: number }[];
};
export const getHttpAddress = () => apiFetch<HttpAddress>(`${BASE}/settings/http-address`);
export const saveHttpAddress = (on: boolean) => apiFetch<void>(`${BASE}/settings/http-address`, { method: "PUT", body: JSON.stringify({ on }) });
export const getSetup = () => apiFetch<SetupInfo>(`${BASE}/setup`);
export type FolderSource = "create" | "choose" | "clone";
export type AgentSetupRequest = { app: string; folder: string; handle?: string; source: FolderSource; cloneUrl?: string; writeInstructions?: boolean };
/** CB-1450: opens this computer's own folder window. No folder and no reason: the person closed it. */
export const pickFolder = (start: string) =>
  apiFetch<{ folder: string | null; unavailable: string | null }>(`${BASE}/setup/pick-folder`, { method: "POST", body: JSON.stringify({ start }) });
export const setupAgent = (req: AgentSetupRequest) =>
  apiFetch<AgentSetupResult>(`${BASE}/setup/agent`, { method: "POST", body: JSON.stringify(req) });
export const testAgent = (handle: string) =>
  apiFetch<ConnectionTest>(`${BASE}/setup/test`, { method: "POST", body: JSON.stringify({ handle }) });
export const writeStarterInstructions = (handle: string) =>
  apiFetch<{ file: string }>(`${BASE}/setup/instructions`, { method: "POST", body: JSON.stringify({ handle }) });
export const LOG_STREAM = `${BASE}/log`;

/** CB-417: one live session (a lease the client holds). */
export type LiveSession = {
  handle: string;
  app: string | null;
  kind: "client-run" | "run" | "mcp-stdio" | "mcp-http";
  runId: string;
  sessionId: string;
  card: string | null;
  startedAt: string;
  lastHeartbeatAt: string | null;
  lastCallAt: string | null;
  pid: number | null;
  command: string | null;
  /** Why it looks dead (its process is gone, or no heartbeat for 45 s), else null. */
  stale: string | null;
  outputTail: string[];
};
export type SessionProcess = { pid: number; parentPid: number; name: string };
export type LiveSessionRow = {
  session: LiveSession;
  heartbeatAgeSeconds: number | null;
  lastCallAgeSeconds: number | null;
  server: string;
  processes: SessionProcess[];
};
export type EndedSession = { handle: string; kind: string; runId: string; startedAt: string; endedAt: string; reason: string };
export type SessionsSnapshot = { at: string; live: LiveSessionRow[]; ended: EndedSession[] };
export const getSessions = () => apiFetch<SessionsSnapshot>(`${BASE}/sessions`);
/** CB-417: pushed snapshots of the live sessions (SSE): a new one when they change, at least every 10 s. */
export const SESSIONS_STREAM = `${BASE}/sessions/stream`;

/** CB-368: one problem the doctor found on this device. */
export type DoctorFinding = {
  id: string;
  check: string;
  agent: string | null;
  severity: "critical" | "high" | "medium" | "low";
  title: string;
  evidence: string;
  fix: string;
  fixKind: "auto" | "confirm" | "manual";
  card: string | null;
  /** CB-2205: the CLI this finding's install button installs through the PO-approved flow. */
  installCli?: string | null;
};
/** CB-371: `confirm` = findings whose fix waits for a person's OK (the console prompt). */
export type DoctorReport = { at: string; processes: number; findings: DoctorFinding[]; healthy: boolean; confirm?: DoctorFinding[] };
export const getDoctor = () => apiFetch<DoctorReport>(`${BASE}/doctor`);

/** CB-419: what `doctor --fix` did with one finding; `outcome` is fixed, failed or not-auto (CB-369). */
export type DoctorFixResult = { id: string; check: string; agent: string | null; outcome: string; detail: string };
export type DoctorFixReport = { at: string; results: DoctorFixResult[]; after: DoctorReport };
/** CB-369: runs the client-owned (auto) fixes only, verifies each and reports the outcome. */
export const fixDoctor = () => apiFetch<DoctorFixReport>(`${BASE}/doctor/fix`, { method: "POST" });

/** CB-370: stopping and re-attaching an agent's app; `outcome` is restarted, refused, start-failed or not-verified. */
export type AppRestartResult = {
  handle: string;
  outcome: string;
  detail: string;
  app?: string | null;
  conversation?: string | null;
  oldPid?: number | null;
  newPid?: number | null;
  command?: string | null;
};
/** CB-419: the confirmed fix for a disruptive finding: restart the agent's app on its conversation. */
export const restartAgent = (handle: string) =>
  apiFetch<AppRestartResult>(`${BASE}/agents/${encodeURIComponent(handle)}/restart`, {
    method: "POST",
    body: JSON.stringify({ confirm: true }),
  });

/** CB-720: starting or restarting a Kilo session from the client service. */
export type KiloSessionActionResult = {
  handle: string;
  outcome: string;
  detail: string;
  port?: number | null;
  conversation?: string | null;
};
export const startKiloSession = async (handle: string, restart = false): Promise<{ result: string }> => {
  const res = await apiFetch<KiloSessionActionResult>(
    `${BASE}/agents/${encodeURIComponent(handle)}/kilo-session/start?restart=${restart ? "true" : "false"}`,
    { method: "POST" },
  );
  return { result: `${res.outcome}: ${res.detail}` };
};

/** CB-418: one of an agent's message receipts on the board (GET /agents/{handle}/receipts). */
export type InboxReceipt = {
  number: number;
  title: string;
  from: string;
  priority: string;
  card: string | null;
  createdAt: string;
  deliveredAt: string | null;
  readAt: string | null;
  doneAt: string | null;
  outcome: string | null;
  note: string | null;
  waitsOn: string | null;
  blocked: boolean;
  held: boolean;
  stillOpen: boolean;
  escalated: boolean;
};
export type InboxAgent = { handle: string; receipts: InboxReceipt[]; error: string | null };
export type Inboxes = { at: string; agents: InboxAgent[]; error: string | null };
export const getInboxes = () => apiFetch<Inboxes>(`${BASE}/inboxes`);

/** CB-414: one per-minute metric point (CB-418's Traffic page reads them, one series/agent/minute). */
export type MetricPoint = { series: string; agent: string; minute: number; count: number; sum: number; min: number; max: number; average: number };
export const getMetrics = (from?: string, to?: string) => {
  const q = new URLSearchParams();
  if (from) q.set("from", from);
  if (to) q.set("to", to);
  return apiFetch<MetricPoint[]>(`${BASE}/metrics${q.toString() ? `?${q}` : ""}`);
};
/** CB-418: the live metric stream (SSE); every point is the whole minute's aggregate so far. */
export const METRICS_STREAM = `${BASE}/metrics/stream`;
/** CB-418: the Inboxes page's live snapshot stream (SSE, a new one every 5 s). */
export const INBOXES_STREAM = `${BASE}/inboxes/stream`;

/** CB-416: one console action from the local action log (client state db). */
/** CB-420: `handle` is the target (an agent, a project or "device"); `who` the person (null in older rows). */
export type ActionRecord = { id: number; project: string; handle: string; at: string; action: string; result: string; ok: boolean; who?: string | null };
export const getActions = (handle?: string, max = 100) => {
  const q = new URLSearchParams();
  if (handle) q.set("handle", handle);
  q.set("max", String(max));
  return apiFetch<ActionRecord[]>(`${BASE}/actions?${q}`);
};
/** CB-416: the agent's recent messages the proxy logged ("tools/call <tool>"). */
export const getAgentLog = (handle: string, max = 50) =>
  apiFetch<LogEntry[]>(`${BASE}/agents/${encodeURIComponent(handle)}/log?max=${max}`);
export const openWorktree = (handle: string) =>
  apiFetch<void>(`${BASE}/agents/${encodeURIComponent(handle)}/open-worktree`, { method: "POST" });
export const openApp = (handle: string) =>
  apiFetch<void>(`${BASE}/agents/${encodeURIComponent(handle)}/open-app`, { method: "POST" });

/** CB-420: the filters the Logs and Audit pages send (each optional; "all" or empty = no filter). */
function query(filters: Record<string, string | undefined>, format?: "csv"): string {
  const q = new URLSearchParams();
  for (const [k, v] of Object.entries(filters)) if (v && v !== "all") q.set(k, v);
  if (format) q.set("format", format);
  return q.toString() ? `?${q}` : "";
}

export type LogFilters = { agent?: string; kind?: string; level?: string; q?: string };
/** CB-420: the whole log buffer (up to 2000 lines) as CSV, with the page's filters. */
export const logsExportUrl = (f: LogFilters) => `${BASE}/logs${query(f, "csv")}`;

/** CB-420: the Audit page reads CB-416's action log, newest first; target = all | agents | device | one handle. */
export type AuditFilters = { target?: string; result?: string; q?: string };
export const getAudit = (f: AuditFilters) => apiFetch<ActionRecord[]>(`${BASE}/audit${query(f)}`);
export const auditExportUrl = (f: AuditFilters) => `${BASE}/audit${query(f, "csv")}`;

/** CB-420: the Policies page: this machine's limits, each agent's app/model/roles/switches, and the agent CLIs (CB-501). */
export type CliCandidate = { path: string; source: string; version: string | null; runs: boolean; inUse: boolean };
export type CliStatus = {
  name: string; provider: string; available: boolean; path: string | null; version: string | null; reason: string | null;
  source?: string | null; candidates?: CliCandidate[] | null;
  /** CB-2205: the recipe's pinned version and whether the installed one is older. */
  pinnedVersion?: string | null; upgradeAvailable?: boolean;
};
export type AgentPolicy = {
  handle: string;
  app: string | null;
  model: string | null;
  roles: string[];
  supervised: boolean;
  autoClaim: boolean;
  attachedOnly: boolean;
  workDir: string | null;
  cliAvailable: boolean | null;
};
export type Policies = {
  limits: { contextLimitTokens: number; maxRunMinutes: number; maxConcurrentTasks: number; runSlots: { app: string; slots: number }[] };
  agents: AgentPolicy[];
  clis: CliStatus[];
};
export const getPolicies = () => apiFetch<Policies>(`${BASE}/policies`);

/** CB-3067: one command from the board; cannotAllow says why no yes is possible for it (a sign that is not shown). */
export type CommandRow = { gate: string; text: string; allowed: boolean; cannotAllow: string | null };
/** CB-3067: a card, or the merge step ("(merge)"), that was not run here, and what the owner types to allow it. */
export type CommandsWaiting = { card: string; at: string; approve: string; commands: CommandRow[] };
/** CB-3067: the commands from the board that the owner of this computer allowed for the project, and what waits. */
export type CardCommands = { project: string | null; computer: string; allowed: string[]; waiting: CommandsWaiting[] };
export const getCardCommands = () => apiFetch<CardCommands>(`${BASE}/card-commands`);

/** CB-3616/CB-3617: Claude Code's start options for one agent on this computer. */
export type ClaudeValue = string | number | boolean | string[];
export type ClaudeOptionNote = { option: string; message: string };
export type ClaudeOptionInfo = {
  name: string;
  /** free: a person may choose it; client: the client sets it; permissions: it skips or widens the permission checks. */
  group: "free" | "client" | "permissions";
  kind: "flag" | "text" | "choice" | "number" | "list";
  what: string;
  example: string | null;
  reason: string | null;
  choices: string[] | null;
  run: boolean;
  window: boolean;
  console: boolean;
  /** The installed Claude Code doesn't have it. */
  missing: boolean;
  /** It can also be switched off by name (chrome). */
  canBeOff: boolean;
};
export type ClaudeOptionsState = {
  installed: { program: string | null; version: string | null; optionsRead: boolean };
  options: ClaudeOptionInfo[];
  chosen: Record<string, ClaudeValue>;
  extra: Record<string, { value: string | null; version: string | null }>;
  boardModel: string | null;
  /** A session that goes on now began before the last change. */
  runsWithOld: boolean;
  oldArgs: { text: string; offered: Record<string, ClaudeValue>; notTaken: ClaudeOptionNote[] } | null;
};
export type ClaudeStart = "run" | "resume" | "window" | "console";
export type ClaudePreview = {
  start: ClaudeStart;
  /** The whole command with secrets hidden; null for the console, or while something is wrong. */
  line: string | null;
  /** The shell the line can be pasted into. */
  shell: "sh" | "powershell" | null;
  /** What the console's session gets instead of arguments. */
  console: unknown;
  mode: string | null;
  problems: ClaudeOptionNote[];
  notes: ClaudeOptionNote[];
};
export type ClaudeChoice = { options: Record<string, ClaudeValue>; extra: Record<string, string | null> };
const claudeOptions = (handle: string) => `${BASE}/agents/${encodeURIComponent(handle)}/claude-options`;
export const getClaudeOptions = (handle: string) => apiFetch<ClaudeOptionsState>(claudeOptions(handle));
/** `confirmed`: the options this client doesn't know and the person said they know. */
export const saveClaudeOptions = (handle: string, choice: ClaudeChoice & { confirmed: string[] }) =>
  apiFetch<{ saved: boolean }>(claudeOptions(handle), { method: "PUT", body: JSON.stringify(choice) });
export const previewClaudeOptions = (handle: string, start: ClaudeStart, choice: ClaudeChoice) =>
  apiFetch<ClaudePreview>(`${claudeOptions(handle)}/preview`, { method: "POST", body: JSON.stringify({ start, ...choice }) });
export const settleClaudeOldArgs = (handle: string, take: boolean) =>
  apiFetch<{ saved: boolean }>(`${claudeOptions(handle)}/old-args`, { method: "POST", body: JSON.stringify({ take }) });
