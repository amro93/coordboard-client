import { useEffect, useMemo, useRef, useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { getIssues, LOG_STREAM, logsExportUrl, type LogEntry, type LogLevel } from "@/api/local";
import { Chips, ExportLink, SearchBox } from "@/components/filters";
import { Button, Card, DotText, Empty } from "@/components/ui";
import { time } from "@/lib/format";
import { cn } from "@/lib/cn";

const kindColor: Record<string, string> = {
  error: "text-status-stuck-text",
  loop: "text-status-stuck-text",
  timeout: "text-status-stuck-text",
  stuck: "text-status-stuck-text",
  backoff: "text-status-waiting-text",
  limit: "text-status-limit-text",
  push: "text-status-working-text",
  run: "text-status-ok-text",
};

const kindKeys = {
  error: "log.kind.error",
  loop: "log.kind.loop",
  timeout: "log.kind.timeout",
  stuck: "log.kind.stuck",
  backoff: "log.kind.backoff",
  limit: "log.kind.limit",
  push: "log.kind.push",
  run: "log.kind.run",
} as const;

function Line({ e }: { e: LogEntry }) {
  const { t } = useTranslation();
  const key = kindKeys[e.kind as keyof typeof kindKeys];
  return (
    <div className="flex gap-2 font-mono text-xs leading-5">
      <span className="shrink-0 text-muted-foreground">{time(e.at)}</span>
      <span className={cn("w-16 shrink-0", kindColor[e.kind])}>{key ? t(key) : e.kind}</span>
      {e.agent && <span className="shrink-0 font-semibold">{e.agent}</span>}
      <span className="min-w-0 break-words">{e.message}</span>
    </div>
  );
}

export function IssuesPanel() {
  const { t } = useTranslation();
  const { data = [] } = useQuery({ queryKey: ["issues"], queryFn: getIssues, refetchInterval: 5_000 });
  return (
    <Card title={t("issues.title")}>
      {data.length === 0 ? (
        <Empty>{t("issues.empty")}</Empty>
      ) : (
        <div className="max-h-72 overflow-auto">
          {data.map((e) => (
            <Line key={e.seq} e={e} />
          ))}
        </div>
      )}
    </Card>
  );
}

// CB-420: the same levels the client gives each kind (LogKinds.LevelOf), for entries from an older client.
const errorKinds = new Set(["error", "stuck", "timeout", "loop"]);
const levelOf = (e: LogEntry): LogLevel => e.level ?? (errorKinds.has(e.kind) ? "error" : e.kind === "backoff" || e.kind === "limit" ? "warning" : "info");

const matches = (e: LogEntry, agent: string, kind: string, level: string, q: string) =>
  (agent === "all" || e.agent === agent) &&
  (kind === "all" || e.kind === kind) &&
  (level === "all" || levelOf(e) === level) &&
  (!q || [e.message, e.agent ?? "", e.kind].some((s) => s.toLowerCase().includes(q.toLowerCase())));

/** CB-420: the live log with filters (agent, kind, level), a text search and a CSV export of the whole buffer. */
export function LiveLog() {
  const { t } = useTranslation();
  const [entries, setEntries] = useState<LogEntry[]>([]);
  const [connected, setConnected] = useState(false);
  const [follow, setFollow] = useState(true);
  const [agent, setAgent] = useState("all");
  const [kind, setKind] = useState("all");
  const [level, setLevel] = useState("all");
  const [q, setQ] = useState("");
  const box = useRef<HTMLDivElement>(null);
  const agents = useMemo(() => [...new Set(entries.map((e) => e.agent).filter((a): a is string => !!a))].sort(), [entries]);
  const kinds = useMemo(() => [...new Set(entries.map((e) => e.kind))].sort(), [entries]);
  const shown = useMemo(() => entries.filter((e) => matches(e, agent, kind, level, q.trim())), [entries, agent, kind, level, q]);
  const all = { value: "all", label: t("log.filter.all") };

  useEffect(() => {
    const source = new EventSource(LOG_STREAM);
    source.onopen = () => setConnected(true);
    source.onerror = () => setConnected(false);
    source.addEventListener("log", (ev) => {
      const entry = JSON.parse((ev as MessageEvent<string>).data) as LogEntry;
      setEntries((prev) => (prev.some((p) => p.seq === entry.seq) ? prev : [...prev, entry].slice(-1000)));
    });
    return () => source.close();
  }, []);

  useEffect(() => {
    if (follow && box.current) box.current.scrollTop = box.current.scrollHeight;
  }, [shown, follow]);

  return (
    <Card
      title={
        <span className="inline-flex items-center gap-2">
          {t("log.title")}
          <span className="text-xs font-normal">
            <DotText tone={connected ? "ok" : "waiting"}>{connected ? t("log.connected") : t("log.disconnected")}</DotText>
          </span>
        </span>
      }
      actions={
        <>
          <ExportLink href={logsExportUrl({ agent, kind, level, q: q.trim() })} label={t("log.export")} />
          <Button hint={follow ? t("hint.logPause") : t("hint.logFollow")} aria-pressed={!follow} onClick={() => setFollow((f) => !f)}>{follow ? t("log.pause") : t("log.follow")}</Button>
        </>
      }
    >
      <div className="mb-3 grid gap-2">
        <Chips
          label={t("log.filter.level")}
          value={level}
          onChange={setLevel}
          options={[all, ...(["error", "warning", "info"] as const).map((l) => ({ value: l, label: t(`log.level.${l}`) }))]}
        />
        <Chips label={t("log.filter.agent")} value={agent} onChange={setAgent} options={[all, ...agents.map((a) => ({ value: a, label: a }))]} />
        <Chips label={t("log.filter.kind")} value={kind} onChange={setKind} options={[all, ...kinds.map((k) => ({ value: k, label: k }))]} />
        <div className="flex items-center gap-2">
          <SearchBox label={t("log.search")} value={q} onChange={setQ} />
          <span className="text-xs text-muted-foreground" aria-live="polite">
            {t("log.shown", { shown: shown.length, total: entries.length })}
          </span>
        </div>
      </div>
      <div ref={box} role="log" aria-label={t("log.title")} aria-live="polite" aria-relevant="additions" className="h-96 overflow-auto rounded-md bg-muted/40 p-2">
        {shown.length === 0 ? (
          <Empty>{entries.length === 0 ? t("log.empty") : t("log.noMatch")}</Empty>
        ) : (
          shown.map((e) => <Line key={e.seq} e={e} />)
        )}
      </div>
    </Card>
  );
}
