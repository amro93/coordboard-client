import { Fragment, useEffect, useState } from "react";
import { useTranslation } from "react-i18next";
import { SESSIONS_STREAM, type LiveSessionRow, type SessionsSnapshot } from "@/api/local";
import { Card, Empty, Td, Th } from "@/components/ui";
import { ago, duration, shortId } from "@/lib/format";
import { cn } from "@/lib/cn";
import { HintButton } from "@/components/tooltip";

/** An age (seconds) for the heartbeat colour: fresh, late, or looks dead (CB-417). */
function ageColor(seconds: number | null): string {
  if (seconds === null) return "text-muted-foreground";
  if (seconds < 20) return "text-status-ok-text";
  if (seconds < 45) return "text-status-waiting-text";
  return "text-status-stuck-text";
}

/**
 * CB-417 (D22): the console's Live sessions page. One row per session lease the client holds (a run it started, a run
 * wrapper, a stdio shim, an HTTP MCP session), its heartbeat and last tool call ages, the board server it uses, and on
 * open its process tree and output tail; stale sessions are marked with the reason, and the sessions that ended in the
 * last 30 minutes say why. The client pushes the list (SSE); the page only counts the ages up locally.
 */
export function LiveSessionsPanel() {
  const { t } = useTranslation();
  const [snapshot, setSnapshot] = useState<SessionsSnapshot | null>(null);
  const [connected, setConnected] = useState(false);
  const [skew, setSkew] = useState(0); // the client's clock minus this page's, so ages don't drift
  const [now, setNow] = useState(() => Date.now());
  const [open, setOpen] = useState<string | null>(null);

  useEffect(() => {
    const source = new EventSource(SESSIONS_STREAM);
    source.onopen = () => setConnected(true);
    source.onerror = () => setConnected(false);
    source.onmessage = (ev: MessageEvent<string>) => {
      const next = JSON.parse(ev.data) as SessionsSnapshot;
      setSnapshot(next);
      setSkew(Date.parse(next.at) - Date.now());
    };
    return () => source.close();
  }, []);

  useEffect(() => {
    const id = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(id);
  }, []);

  const serverNow = now + skew;
  const ageOf = (iso: string | null | undefined) => (iso ? Math.max(0, Math.round((serverNow - Date.parse(iso)) / 1000)) : null);
  const live = snapshot?.live ?? [];
  const ended = snapshot?.ended ?? [];

  return (
    <Card
      title={
        <span className="inline-flex items-center gap-2">
          {t("sessions.title", { count: live.length })}
          <span className={cn("text-xs font-normal", connected ? "text-status-ok-text" : "text-status-waiting-text")}>
            {connected ? t("log.connected") : t("log.disconnected")}
          </span>
        </span>
      }
    >
      <div data-testid="live-sessions">
        {!snapshot ? (
          <Empty>{t("common.loading")}</Empty>
        ) : live.length === 0 ? (
          <Empty>{t("sessions.empty")}</Empty>
        ) : (
          <div className="overflow-x-auto">
            <table className="w-full">
              <caption className="sr-only">{t("sessions.title", { count: live.length })}</caption>
              <thead>
                <tr className="border-b">
                  <Th>{t("sessions.agent")}</Th>
                  <Th>{t("sessions.kind")}</Th>
                  <Th>{t("sessions.card")}</Th>
                  <Th>{t("sessions.started")}</Th>
                  <Th>{t("sessions.heartbeat")}</Th>
                  <Th>{t("sessions.lastCall")}</Th>
                  <Th>{t("sessions.process")}</Th>
                </tr>
              </thead>
              <tbody>
                {live.map((row) => (
                  <SessionRows
                    key={row.session.runId}
                    row={row}
                    open={open === row.session.runId}
                    onToggle={() => setOpen((cur) => (cur === row.session.runId ? null : row.session.runId))}
                    heartbeatAge={ageOf(row.session.lastHeartbeatAt)}
                    callAge={ageOf(row.session.lastCallAt)}
                    serverNow={serverNow}
                  />
                ))}
              </tbody>
            </table>
          </div>
        )}

        {ended.length > 0 && (
          <div className="mt-4" data-testid="ended-sessions">
            <h3 className="mb-1.5 text-xs font-semibold text-muted-foreground">{t("sessions.ended")}</h3>
            <div className="overflow-x-auto">
              <table className="w-full">
                <caption className="sr-only">{t("sessions.ended")}</caption>
                <thead>
                  <tr className="border-b">
                    <Th>{t("sessions.agent")}</Th>
                    <Th>{t("sessions.kind")}</Th>
                    <Th>{t("sessions.endedAt")}</Th>
                    <Th>{t("sessions.reason")}</Th>
                  </tr>
                </thead>
                <tbody>
                  {ended.map((e) => (
                    <tr key={e.runId} className="border-t">
                      <Td className="font-medium">{e.handle}</Td>
                      <Td>{t(`sessions.kinds.${e.kind}` as "sessions.kinds.run", { defaultValue: e.kind })}</Td>
                      <Td>{ago(t, e.endedAt, serverNow)}</Td>
                      <Td className="text-muted-foreground">{e.reason}</Td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          </div>
        )}
      </div>
    </Card>
  );
}

function SessionRows({
  row,
  open,
  onToggle,
  heartbeatAge,
  callAge,
  serverNow,
}: {
  row: LiveSessionRow;
  open: boolean;
  onToggle: () => void;
  heartbeatAge: number | null;
  callAge: number | null;
  serverNow: number;
}) {
  const { t } = useTranslation();
  const s = row.session;
  const stale = s.stale !== null && s.stale !== undefined;
  // An HTTP session beats every 15 s; a session without heartbeats shows its last tool call's age instead.
  const age = s.kind === "mcp-http" ? heartbeatAge : null;
  return (
    <Fragment>
      <tr className={cn("border-b hover:bg-muted/40", stale && "bg-status-stuck/10")} data-testid={`session-${s.handle}`}>
        <Td className="font-medium">
          <HintButton
            hint={t("hint.sessionDetails")}
            type="button"
            aria-expanded={open}
            aria-controls={`session-details-${s.runId}`}
            onClick={onToggle}
            className="rounded-sm text-left font-medium underline-offset-2 hover:underline focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary"
          >
            {s.handle}
          </HintButton>
          {s.app && <span className="ml-1 text-muted-foreground">({s.app})</span>}
          {stale && (
            <p className="mt-0.5 font-normal text-status-stuck-text" data-testid="session-stale">
              {s.stale}
            </p>
          )}
        </Td>
        <Td title={row.server}>
          {t(`sessions.kinds.${s.kind}` as "sessions.kinds.run", { defaultValue: s.kind })}
          <p className="max-w-64 truncate text-muted-foreground">{row.server}</p>
        </Td>
        <Td>{s.card ?? t("common.none")}</Td>
        <Td>{ago(t, s.startedAt, serverNow)}</Td>
        <Td className={ageColor(age)} title={s.lastHeartbeatAt ?? undefined}>
          {age === null ? t("common.none") : duration(t, age)}
        </Td>
        <Td title={s.lastCallAt ?? undefined}>{callAge === null ? t("common.none") : duration(t, callAge)}</Td>
        <Td>{s.pid ?? t("common.none")}</Td>
      </tr>
      {open && (
        <tr className="border-b bg-muted/20" id={`session-details-${s.runId}`}>
          <td colSpan={7} className="px-2 py-2 text-xs">
            <div className="grid gap-3 md:grid-cols-2">
              <div>
                <h4 className="mb-1 font-semibold">{t("sessions.tree")}</h4>
                {row.processes.length === 0 ? (
                  <Empty>{t("sessions.noTree")}</Empty>
                ) : (
                  <ul className="font-mono" data-testid="session-tree">
                    {row.processes.map((p) => (
                      <li key={p.pid} style={{ paddingLeft: `${depthOf(row, p.pid) * 12}px` }}>
                        {p.name} <span className="text-muted-foreground">({p.pid})</span>
                      </li>
                    ))}
                  </ul>
                )}
                {s.command && <p className="mt-1 break-all text-muted-foreground">{s.command}</p>}
                <p className="mt-1 text-muted-foreground">
                  {t("sessions.ids", { session: shortId(s.sessionId), run: shortId(s.runId) })}
                </p>
              </div>
              <div>
                <h4 className="mb-1 font-semibold">{t("sessions.tail")}</h4>
                {s.outputTail.length === 0 ? (
                  <Empty>{t("sessions.noTail")}</Empty>
                ) : (
                  <pre className="max-h-48 overflow-auto whitespace-pre-wrap rounded bg-muted p-2" data-testid="session-tail">
                    {s.outputTail.join("\n")}
                  </pre>
                )}
              </div>
            </div>
          </td>
        </tr>
      )}
    </Fragment>
  );
}

/** How deep a process sits under the session's own process (for the tree's indent). */
function depthOf(row: LiveSessionRow, pid: number): number {
  let depth = 0;
  let current = row.processes.find((p) => p.pid === pid);
  while (current && current.pid !== row.processes[0]?.pid && depth < 10) {
    const parent = current.parentPid;
    current = row.processes.find((p) => p.pid === parent);
    depth++;
  }
  return depth;
}
