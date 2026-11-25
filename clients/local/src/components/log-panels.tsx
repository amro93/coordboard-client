import { useEffect, useRef, useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { getIssues, LOG_STREAM, type LogEntry } from "@/api/local";
import { Button, Card, Empty } from "@/components/ui";
import { time } from "@/lib/format";
import { cn } from "@/lib/cn";

const kindColor: Record<string, string> = {
  error: "text-status-stuck",
  loop: "text-status-stuck",
  timeout: "text-status-stuck",
  stuck: "text-status-stuck",
  backoff: "text-status-waiting",
  limit: "text-status-limit",
  push: "text-status-working",
  run: "text-status-ok",
};

function Line({ e }: { e: LogEntry }) {
  return (
    <div className="flex gap-2 font-mono text-xs leading-5">
      <span className="shrink-0 text-muted-foreground">{time(e.at)}</span>
      <span className={cn("w-16 shrink-0", kindColor[e.kind])}>{e.kind}</span>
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

export function LiveLog() {
  const { t } = useTranslation();
  const [entries, setEntries] = useState<LogEntry[]>([]);
  const [connected, setConnected] = useState(false);
  const [follow, setFollow] = useState(true);
  const box = useRef<HTMLDivElement>(null);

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
  }, [entries, follow]);

  return (
    <Card
      title={
        <span className="inline-flex items-center gap-2">
          {t("log.title")}
          <span className={cn("text-xs font-normal", connected ? "text-status-ok" : "text-status-waiting")}>
            {connected ? t("log.connected") : t("log.disconnected")}
          </span>
        </span>
      }
      actions={<Button onClick={() => setFollow((f) => !f)}>{follow ? t("log.pause") : t("log.follow")}</Button>}
    >
      <div ref={box} className="h-72 overflow-auto rounded-md bg-muted/40 p-2">
        {entries.map((e) => (
          <Line key={e.seq} e={e} />
        ))}
      </div>
    </Card>
  );
}
