import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import {
  agentAction, getActions, getAgentLog, getRuns, getSessions, getPolicies,
  openApp, openWorktree, startKiloSession, type Agent,
} from "@/api/local";
import { Button, DotText, Empty, StatusBadge, Td, Th } from "@/components/ui";
import { ClaudeOptionsDialog } from "@/components/claude-options";
import { ConfirmDialog } from "@/components/confirm-dialog";
import { StartModeDialog } from "@/components/start-mode";
import { cn } from "@/lib/cn";
import { duration, time } from "@/lib/format";
import { useDialog } from "@/lib/use-dialog";

/** CB-416: the selected agent's drawer: current card, context, session timeline (runs and detach reasons), last tool
 * calls, the actions that exist today (each disruptively confirmed where it changes the session) and their local log. */
export function AgentDrawer({ agent, projectUrl = null, asRoot = false, onClose }: { agent: Agent; projectUrl?: string | null; asRoot?: boolean; onClose: () => void }) {
  const { t } = useTranslation();
  const drawer = useDialog<HTMLElement>(onClose);
  const queryClient = useQueryClient();
  const sessions = useQuery({ queryKey: ["sessions"], queryFn: getSessions, refetchInterval: 5_000 });
  const runs = useQuery({ queryKey: ["runs", agent.handle], queryFn: () => getRuns(agent.handle), refetchInterval: 5_000 });
  const toolCalls = useQuery({ queryKey: ["agent-log", agent.handle], queryFn: () => getAgentLog(agent.handle), refetchInterval: 5_000 });
  const actionLog = useQuery({ queryKey: ["actions", agent.handle], queryFn: () => getActions(agent.handle), refetchInterval: 5_000 });
  const policies = useQuery({ queryKey: ["policies"], queryFn: getPolicies }); // CB-3244: the limit that counts, not only this computer's
  const [confirm, setConfirm] = useState<{ label: string; hint: string; run: () => void; pauses: boolean } | null>(null);
  // CB-582: interrupt and send-message need the operator's words; both ask first.
  const [messageDialog, setMessageDialog] = useState<"interrupt" | "send-message" | null>(null);
  const [startOptions, setStartOptions] = useState(false);
  // CB-3615: the start that waits for the answer "with checks, or bypass?".
  const [asking, setAsking] = useState<{ label: string; start: () => Promise<unknown> } | null>(null);
  const [pending, setPending] = useState<string | null>(null);
  // CB-89: the action's outcome (a wake answers Started, Paused, AtLimit, NothingNew, ...) and a failure's reason.
  const [result, setResult] = useState<string | null>(null);

  const action = useMutation({
    mutationFn: async ({ label, call }: { label: string; call: () => Promise<unknown> }) => {
      setPending(label);
      return await call();
    },
    onSuccess: (data) => {
      setResult(data && typeof data === "object" && "result" in data ? String((data as { result: string }).result) : null);
    },
    onError: (e) => setResult(e instanceof Error ? e.message : String(e)),
    onSettled: () => {
      setPending(null);
      setConfirm(null);
      queryClient.invalidateQueries({ queryKey: ["actions", agent.handle] });
      queryClient.invalidateQueries({ queryKey: ["state"] });
      queryClient.invalidateQueries({ queryKey: ["sessions"] });
      queryClient.invalidateQueries({ queryKey: ["runs", agent.handle] });
    },
  });

  const run = (label: string, hint: string, call: () => Promise<unknown>, disruptive: boolean, starts = false, pauses = false) => {
    if (starts && agent.startMode) setAsking({ label, start: call });
    else if (disruptive) setConfirm({ label, hint, run: () => action.mutate({ label, call }), pauses });
    else action.mutate({ label, call });
  };

  const paused = agent.status === "paused";
  // CB-3132: the run itself, not the status: a paused agent, or one at its limit, still finishes the turn under way.
  const running = agent.runningRunId != null;
  const isKilo = agent.canManageKilo === true || ["kilo", "kilo-code", "kilo code"].includes((agent.app ?? "").toLowerCase());
  const hasSession = agent.sessionId !== null || running;
  const buttons: { label: string; hint: string; disruptive: boolean; enabled?: boolean; starts?: boolean; pauses?: boolean; call: () => Promise<unknown> }[] = [
    { label: t("drawer.start"), hint: t("hint.start"), disruptive: false, starts: true, call: () => agentAction(agent.handle, "wake") },
    ...(isKilo
      ? [{
          label: hasSession ? t("drawer.restartKilo") : t("drawer.startKilo"),
          hint: hasSession ? t("hint.restartKilo") : t("hint.startKilo"),
          disruptive: hasSession,
          call: () => startKiloSession(agent.handle, hasSession),
        }]
      : []),
    paused
      ? { label: t("drawer.resume"), hint: t("hint.resume"), disruptive: false, call: () => agentAction(agent.handle, "resume") }
      : { label: t("drawer.pause"), hint: t("hint.pause"), disruptive: true, pauses: true, call: () => agentAction(agent.handle, "pause") },
    { label: t("drawer.fresh"), hint: t("hint.fresh"), disruptive: true, starts: true, call: () => agentAction(agent.handle, "fresh") },
    { label: t("drawer.revoke"), hint: t("hint.revoke"), disruptive: true, call: () => agentAction(agent.handle, "revoke-token") },
    { label: t("drawer.stop"), hint: t("hint.stop"), disruptive: true, enabled: running, call: () => agentAction(agent.handle, "stop") },
    { label: t("drawer.kill"), hint: t("hint.kill"), disruptive: true, enabled: running, call: () => agentAction(agent.handle, "kill") },
    { label: t("drawer.openWorktree"), hint: t("hint.openWorktree"), disruptive: false, call: () => openWorktree(agent.handle) },
    { label: t("drawer.openApp"), hint: t("hint.openApp"), disruptive: false, call: () => openApp(agent.handle) },
  ];

  // In this order: a paused agent is not woken again right after its run has ended.
  const pauseAndStop = () => action.mutate({
    label: t("drawer.pauseAndStop"),
    call: async () => {
      await agentAction(agent.handle, "pause");
      return await agentAction(agent.handle, "stop");
    },
  });

  // CB-3131: while the client does not answer, nobody knows whether these sessions still live.
  const live = agent.status === "unknown" ? [] : (sessions.data?.live.filter((l) => l.session.handle === agent.handle) ?? []);
  const ended = sessions.data?.ended.filter((e) => e.handle === agent.handle).slice(-10).reverse() ?? [];
  const timeline = [
    ...live.map((l) => ({ key: `live-${l.session.runId}`, at: l.session.startedAt, kind: t("drawer.live"), what: `${l.session.kind} · ${l.session.app ?? ""}`, note: l.session.stale ?? (l.heartbeatAgeSeconds != null ? duration(t, l.heartbeatAgeSeconds) : t("common.none")), ok: !l.session.stale })),
    ...ended.map((e) => ({ key: `ended-${e.runId}`, at: e.startedAt, kind: t("drawer.ended"), what: e.kind, note: e.reason, ok: false })),
    ...(runs.data ?? []).slice(-10).map((r) => ({ key: r.runId, at: r.startedAt, kind: t("drawer.run"), what: r.card ?? t("common.none"), note: `${duration(t, r.durationSeconds)} · ${r.result ?? t("common.none")}`, ok: !r.error })),
  ].sort((a, b) => new Date(b.at).getTime() - new Date(a.at).getTime()).slice(0, 20);

  const context = agent.lastContextTokens != null ? `${agent.lastContextTokens.toLocaleString()}${policies.data?.limits.contextLimitTokens ? ` / ${policies.data.limits.contextLimitTokens.toLocaleString()}` : ""}` : t("common.none");

  return (
    <>
      <div className="fixed inset-0 z-40 bg-black/30" role="presentation" onClick={onClose} />
      <aside
        ref={drawer}
        id="agent-drawer"
        role="dialog"
        aria-modal="true"
        aria-labelledby="agent-drawer-title"
        tabIndex={-1}
        data-testid="agent-drawer"
        className="fixed inset-y-0 right-0 z-50 w-full max-w-xl overflow-y-auto border-l bg-background p-4 shadow-2xl"
      >
        <header className="mb-3 flex items-start justify-between gap-3">
          <div>
            <h2 id="agent-drawer-title" className="text-base font-semibold">{agent.handle}</h2>
            <p className="text-[12px] text-muted-foreground">
              {[agent.app, agent.model, ...agent.roles].filter(Boolean).join(" · ")}
            </p>
          </div>
          <Button onClick={onClose} data-testid="drawer-close">{t("drawer.close")}</Button>
        </header>

        <dl className="mb-4 grid grid-cols-[7rem_1fr] gap-x-3 gap-y-1 text-[12.5px]">
          <dt className="text-muted-foreground">{t("agents.status")}</dt><dd><StatusBadge status={agent.status} detail={agent.statusDetail} /></dd>
          <dt className="text-muted-foreground">{t("drawer.currentCard")}</dt><dd className="font-mono">{agent.currentCard ?? t("common.none")}</dd>
          <dt className="text-muted-foreground">{t("drawer.context")}</dt><dd className="tabular-nums">{context}</dd>
          <dt className="text-muted-foreground">{t("drawer.session")}</dt><dd className="font-mono">{agent.sessionId ?? t("common.none")}</dd>
          {agent.startMode && (
            <>
              <dt className="text-muted-foreground">{t("startMode.label")}</dt>
              <dd data-testid="drawer-start-mode">
                {agent.startMode !== "checks" ? (
                  <span className="inline-flex flex-wrap items-center gap-2">
                    <DotText tone="bad">{t(agent.startMode === "auto" ? "startMode.isAuto" : "startMode.isBypass")}</DotText>
                    <Button hint={t("hint.backToChecks")}
                      disabled={pending != null}
                      onClick={() => run(t("startMode.back"), t("hint.backToChecks"), () => agentAction(agent.handle, "with-checks"), false)}
                      data-testid="start-mode-back"
                    >
                      {t("startMode.back")}
                    </Button>
                  </span>
                ) : t("startMode.isChecks")}
              </dd>
            </>
          )}
        </dl>

        <section className="mb-4" aria-labelledby="drawer-actions">
          <h3 id="drawer-actions" className="mb-2 text-[12.5px] font-semibold">{t("drawer.actions")}</h3>
          <div className="flex flex-wrap gap-1.5">
            {buttons.map((b) => (
              <Button
                hint={b.hint}
                disabledHint={pending != null ? undefined : t("hint.notRunning")}
                key={b.label}
                variant={b.disruptive ? "danger" : "default"}
                disabled={pending != null || b.enabled === false}
                onClick={() => run(b.label, b.hint, b.call, b.disruptive, b.starts, b.pauses)}
                data-testid={`action-${b.label.toLowerCase().replace(/\s+/g, "-")}`}
              >
                {b.label}
              </Button>
            ))}
          </div>
          {pending && <p className="mt-1 text-[11.5px] text-muted-foreground">{t("drawer.running", { action: pending })}</p>}
          {!pending && result && <p data-testid="action-result" className="mt-1 text-[11.5px] text-muted-foreground">{result}</p>}
          <div className="mt-1.5 flex flex-wrap gap-1.5">
            <Button hint={t("hint.interrupt")} disabledHint={pending != null ? undefined : t("hint.notRunning")} variant="danger" disabled={!running || pending != null} onClick={() => setMessageDialog("interrupt")} data-testid="action-interrupt">
              {t("drawer.interrupt")}
            </Button>
            <Button hint={t("hint.sendMessage")} disabled={pending != null} onClick={() => setMessageDialog("send-message")} data-testid="action-send-message">
              {t("drawer.sendMessage")}
            </Button>
            {/* CB-3617: the client has start options for Claude Code only. */}
            {/^claude\b/i.test(agent.app ?? "") && (
              <Button hint={t("hint.startOptions")} onClick={() => setStartOptions(true)} data-testid="action-start-options">{t("claude.open")}</Button>
            )}
          </div>
        </section>

        <section className="mb-4" aria-labelledby="drawer-timeline">
          <h3 id="drawer-timeline" className="mb-2 text-[12.5px] font-semibold">{t("drawer.timeline")}</h3>
          {timeline.length === 0 ? <Empty>{t("drawer.noTimeline")}</Empty> : (
            <ul className="space-y-1 text-[12px]" data-testid="drawer-timeline">
              {timeline.map((i) => (
                <li key={i.key} className="flex items-start gap-2 border-b pb-1 last:border-0">
                  <span className={cn("mt-1.5 size-1.5 shrink-0 rounded-full", i.ok ? "bg-status-ok" : "bg-status-stuck")} aria-hidden />
                  <span className="w-16 shrink-0 text-muted-foreground">{time(i.at)}</span>
                  <span className="w-14 shrink-0">{i.kind}</span>
                  <span className="min-w-0">{i.what}<span className="ml-1 text-muted-foreground">{i.note}</span></span>
                </li>
              ))}
            </ul>
          )}
        </section>

        <section className="mb-4" aria-labelledby="drawer-tools">
          <h3 id="drawer-tools" className="mb-2 text-[12.5px] font-semibold">{t("drawer.toolCalls")}</h3>
          {(toolCalls.data ?? []).length === 0 ? <Empty>{t("drawer.noTools")}</Empty> : (
            <ul className="max-h-40 space-y-0.5 overflow-auto font-mono text-[11.5px]" data-testid="drawer-tools">
              {(toolCalls.data ?? []).slice(-15).reverse().map((e) => (
                <li key={e.seq} className="flex gap-2"><span className="text-muted-foreground">{time(e.at)}</span><span>{e.message}</span></li>
              ))}
            </ul>
          )}
        </section>

        <section aria-labelledby="drawer-action-log">
          <h3 id="drawer-action-log" className="mb-2 text-[12.5px] font-semibold">{t("drawer.actionLog")}</h3>
          {(actionLog.data ?? []).length === 0 ? <Empty>{t("drawer.noActions")}</Empty> : (
            <table className="w-full" data-testid="drawer-action-log">
              <thead><tr className="border-b"><Th>{t("drawer.when")}</Th><Th>{t("drawer.action")}</Th><Th>{t("drawer.result")}</Th></tr></thead>
              <tbody>
                {(actionLog.data ?? []).slice().reverse().map((a) => (
                  <tr key={a.id} className="border-b last:border-0">
                    <Td>{time(a.at)}</Td>
                    <Td>{a.action}</Td>
                    <Td><span className={a.ok ? "text-status-ok-text" : "text-status-stuck-text"}>{a.ok ? t("drawer.ok") : t("drawer.failed")}</span> {a.result}</Td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
          <p className="mt-2 text-[11px] text-muted-foreground">{t("drawer.actionLogNote")}</p>
        </section>
      </aside>

      {startOptions && <ClaudeOptionsDialog handle={agent.handle} onClose={() => setStartOptions(false)} />}
      {confirm && (
        <ConfirmDialog
          action={confirm.label}
          body={`${confirm.hint} ${confirm.pauses && running ? t("drawer.pauseGoesOn") : t("drawer.confirmBody")}`}
          confirmLabel={confirm.pauses && running ? t("drawer.pauseOnly") : undefined}
          also={confirm.pauses && running ? { label: t("drawer.pauseAndStop"), onConfirm: pauseAndStop } : undefined}
          onConfirm={confirm.run}
          onCancel={() => setConfirm(null)}
        />
      )}
      {asking && (
        <StartModeDialog
          handle={agent.handle}
          last={agent.startMode ?? "checks"}
          boardUrl={projectUrl}
          asRoot={asRoot}
          onClose={() => setAsking(null)}
          onChecks={() => {
            const { label, start } = asking;
            setAsking(null);
            action.mutate({ label, call: async () => { await agentAction(agent.handle, "with-checks"); return await start(); } });
          }}
        />
      )}
      {messageDialog && (
        <MessageDialog
          action={messageDialog === "interrupt" ? t("drawer.interrupt") : t("drawer.sendMessage")}
onSend={(text) => {
            const kind = messageDialog;
            setMessageDialog(null);
            action.mutate({
              label: kind === "interrupt" ? t("drawer.interrupt") : t("drawer.sendMessage"),
              call: () => agentAction(agent.handle, kind, text),
            });
          }}
          onCancel={() => setMessageDialog(null)}
        />
      )}
    </>
  );
}


/** CB-582: interrupt and send-message collect the operator's words first; the action then runs like any other. */
function MessageDialog({ action, onSend, onCancel }: { action: string; onSend: (text: string) => void; onCancel: () => void }) {
  const { t } = useTranslation();
  const ref = useDialog<HTMLDivElement>(onCancel);
  const [text, setText] = useState("");
  return (
    <div className="fixed inset-0 z-[60] flex items-center justify-center bg-black/40 p-4" role="presentation" onClick={onCancel}>
      <div
        ref={ref}
        role="dialog"
        aria-modal="true"
        aria-label={action}
        tabIndex={-1}
        className="w-full max-w-md rounded-lg border bg-card p-4 shadow-xl"
        onClick={(event) => event.stopPropagation()}
      >
        <h2 className="text-sm font-semibold">{t("drawer.messageTitle", { action })}</h2>
        <textarea
          data-testid="action-message"
          aria-label={t("drawer.message")}
          value={text}
          onChange={(event) => setText(event.target.value)}
          className="mt-2 h-24 w-full rounded-md border bg-background p-2 text-[12.5px]"
        />
        <div className="mt-3 flex justify-end gap-2">
          <Button onClick={onCancel} data-testid="message-cancel">{t("drawer.cancel")}</Button>
          <Button disabled={!text.trim()} onClick={() => onSend(text.trim())} data-testid="message-send">{t("drawer.send")}</Button>
        </div>
      </div>
    </div>
  );
}

