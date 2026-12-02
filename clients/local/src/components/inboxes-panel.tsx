import { useEffect, useState } from "react";
import { useTranslation } from "react-i18next";
import type { TFunction } from "i18next";
import { INBOXES_STREAM, type Inboxes, type InboxAgent, type InboxReceipt } from "@/api/local";
import { Card, Empty, Td, Th } from "@/components/ui";
import { cn } from "@/lib/cn";
import { ago } from "@/lib/format";

const BUCKETS = [5, 15, 60, 240, Number.POSITIVE_INFINITY] as const;

function bucketOf(minutes: number): number {
  return BUCKETS.find((b) => minutes < b) ?? Number.POSITIVE_INFINITY;
}

function bucketKey(bucket: number): "inboxes.bucket.5" | "inboxes.bucket.15" | "inboxes.bucket.60" | "inboxes.bucket.240" | "inboxes.bucket.more" {
  if (bucket === 5) return "inboxes.bucket.5";
  if (bucket === 15) return "inboxes.bucket.15";
  if (bucket === 60) return "inboxes.bucket.60";
  if (bucket === 240) return "inboxes.bucket.240";
  return "inboxes.bucket.more";
}

function minutesBetween(from: string, now: number): number {
  return Math.max(0, Math.round((now - new Date(from).getTime()) / 60_000));
}

function State({ r, t }: { r: InboxReceipt; t: TFunction<"local"> }) {
  const text = r.blocked ? t("inboxes.blocked") : r.held ? t("inboxes.held") : r.stillOpen ? t("inboxes.stillOpen") : r.readAt ? t("inboxes.read") : t("inboxes.unread");
  return <span className={cn("rounded px-1.5 py-0.5 text-[11px]", r.blocked || r.held ? "bg-[var(--color-warning)]/15 text-[var(--color-warning)]" : r.readAt ? "bg-[var(--color-muted)]" : "bg-[var(--color-primary)]/15 text-[var(--color-primary)]")}>{text}</span>;
}

/** One agent's inbox: open messages, a waiting-time histogram and the read/settle times of recent receipts (CB-418). */
function AgentInbox({ agent, now }: { agent: InboxAgent; now: number }) {
  const { t } = useTranslation();
  const open = agent.receipts.filter((r) => !r.doneAt);
  const settled = agent.receipts.filter((r) => r.doneAt && now - new Date(r.doneAt).getTime() < 24 * 3600_000);
  const unread = open.filter((r) => !r.readAt).length;
  const escalated = open.filter((r) => r.escalated || r.priority === "high").length;
  const blocked = open.filter((r) => r.blocked || r.held).length;
  const oldest = open.reduce((max, r) => Math.max(max, minutesBetween(r.createdAt, now)), 0);
  const counts = new Map<number, number>(BUCKETS.map((b) => [b, 0]));
  for (const r of open) counts.set(bucketOf(minutesBetween(r.createdAt, now)), (counts.get(bucketOf(minutesBetween(r.createdAt, now))) ?? 0) + 1);
  const peak = Math.max(1, ...counts.values());
  const settleMinutes = settled
    .filter((r) => r.createdAt && r.doneAt)
    .map((r) => Math.max(0, Math.round((new Date(r.doneAt!).getTime() - new Date(r.createdAt).getTime()) / 60_000)));
  const avgSettle = settleMinutes.length ? Math.round(settleMinutes.reduce((a, b) => a + b, 0) / settleMinutes.length) : null;

  return (
    <section className="rounded-xl border border-[var(--color-border)] p-3" data-testid={`inbox-${agent.handle}`} aria-label={agent.handle}>
      <header className="mb-2 flex flex-wrap items-baseline justify-between gap-2">
        <h3 className="text-[13.5px] font-semibold">{agent.handle}</h3>
        <p className="flex flex-wrap gap-2 text-[12px] text-[var(--color-muted-foreground)]">
          <span>{t("inboxes.open")}: <strong className="text-[var(--color-foreground)]">{open.length}</strong></span>
          <span>{t("inboxes.unread")}: <strong className="text-[var(--color-foreground)]">{unread}</strong></span>
          {escalated > 0 && <span className="text-[var(--color-warning)]">{t("inboxes.escalated")}: <strong>{escalated}</strong></span>}
          {blocked > 0 && <span className="text-[var(--color-warning)]">{t("inboxes.blocked")}: <strong>{blocked}</strong></span>}
          {open.length > 0 && <span>{t("inboxes.oldest")}: <strong className="text-[var(--color-foreground)]">{t("inboxes.minutes", { count: oldest })}</strong></span>}
          <span>{t("inboxes.settled")}: <strong className="text-[var(--color-foreground)]">{settled.length}</strong>{avgSettle != null ? ` · ${t("inboxes.minutes", { count: avgSettle })}` : ""}</span>
        </p>
      </header>

      {agent.error ? (
        <p className="text-[12.5px] text-[var(--color-warning)]">{t("inboxes.error", { message: agent.error })}</p>
      ) : open.length === 0 ? (
        <Empty>{t("inboxes.noOpen")}</Empty>
      ) : (
        <>
          <div className="mb-3" aria-label={t("inboxes.waitHistogram")}>
            <p className="mb-1 text-[11.5px] font-medium text-[var(--color-muted-foreground)]">{t("inboxes.waitHistogram")}</p>
            <div className="flex h-16 items-end gap-1">
              {BUCKETS.map((b) => {
                const count = counts.get(b) ?? 0;
                return (
                  <div key={b} className="flex min-w-0 flex-1 flex-col items-center gap-1" title={`${t(bucketKey(b))}: ${count}`}>
                    <div className="flex h-14 w-full items-end">
                      <div className="w-full rounded-t bg-[var(--color-primary)]/60" style={{ height: `${count === 0 ? 0 : Math.max(4, (count / peak) * 56)}px` }} />
                    </div>
                    <span className="text-[10px] text-[var(--color-muted-foreground)]">{count}</span>
                  </div>
                );
              })}
            </div>
            <div className="flex gap-1 text-[10px] text-[var(--color-muted-foreground)]">
              {BUCKETS.map((b) => <span key={b} className="min-w-0 flex-1 text-center">{t(bucketKey(b))}</span>)}
            </div>
          </div>

          <div className="max-h-64 overflow-auto">
            <table className="w-full">
              <thead>
                <tr className="border-b">
                  <Th>{t("inboxes.message")}</Th>
                  <Th>{t("inboxes.from")}</Th>
                  <Th>{t("inboxes.card")}</Th>
                  <Th>{t("inboxes.state")}</Th>
                  <Th>{t("inboxes.oldest")}</Th>
                </tr>
              </thead>
              <tbody>
                {open.map((r) => (
                  <tr key={r.number} className="border-b last:border-0">
                    <Td title={r.title}>
                      <span className={cn("font-mono", (r.escalated || r.priority === "high") && "font-semibold text-[var(--color-warning)]")}>#{r.number}</span> {r.title}
                    </Td>
                    <Td>{r.from}</Td>
                    <Td className="font-mono">{r.card ?? "—"}</Td>
                    <Td><State r={r} t={t} /></Td>
                    <Td>{t("inboxes.minutes", { count: minutesBetween(r.createdAt, now) })}</Td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>

          {settled.length > 0 && (
            <p className="mt-2 text-[11.5px] text-[var(--color-muted-foreground)]">
              {settled.slice(0, 5).map((r) => `#${r.number} ${ago(t, r.doneAt)}`).join(" · ")}
            </p>
          )}
        </>
      )}
    </section>
  );
}

/** CB-418: Inboxes — per-agent waiting, read and settle times, escalations and impediments, from the board. */
export function InboxesPanel() {
  const { t } = useTranslation();
  const [data, setData] = useState<Inboxes | null>(null);
  const [streamError, setStreamError] = useState<string | null>(null);
  useEffect(() => {
    const stream = new EventSource(INBOXES_STREAM);
    stream.onmessage = (event) => {
      try {
        setData(JSON.parse(event.data) as Inboxes);
        setStreamError(null);
      } catch {
        // not a snapshot
      }
    };
    stream.onerror = () => setStreamError("stream closed");
    return () => stream.close();
  }, []);
  const now = Date.now();

  if (streamError && !data) {
    return <Card title={t("inboxes.title")}><p className="text-[12.5px] text-[var(--color-warning)]">{t("inboxes.unavailable", { message: streamError })}</p></Card>;
  }
  if (!data) {
    return <Card title={t("inboxes.title")}><p className="text-[12.5px] text-[var(--color-muted-foreground)]">{t("common.loading")}</p></Card>;
  }
  return (
    <Card title={t("inboxes.title")}>
      <p className="mb-3 text-[12px] text-[var(--color-muted-foreground)]">{t("inboxes.note")}</p>
      {data.error ? (
        <p className="text-[12.5px] text-[var(--color-warning)]">{t("inboxes.unavailable", { message: data.error })}</p>
      ) : data.agents.every((a) => a.receipts.length === 0) ? (
        <Empty>{t("inboxes.empty")}</Empty>
      ) : (
        <div className="grid gap-3 lg:grid-cols-2">
          {data.agents.map((agent) => <AgentInbox key={agent.handle} agent={agent} now={now} />)}
        </div>
      )}
    </Card>
  );
}