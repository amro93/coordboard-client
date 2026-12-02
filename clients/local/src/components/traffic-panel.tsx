import { useEffect, useMemo, useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import type { TFunction } from "i18next";
import { getMetrics, METRICS_STREAM, type MetricPoint } from "@/api/local";
import { Card, Empty, Td, Th } from "@/components/ui";
import { time } from "@/lib/format";

type Tool = {
  name: string;
  calls: number;
  errors: number;
  sum: number;
  max: number;
  buckets: Map<number | "inf", number>;
};

const pointKey = (p: MetricPoint) => `${p.series}|${p.agent}|${p.minute}`;

function bucketBounds(): (number | "inf")[] {
  return [10, 25, 50, 100, 250, 500, 1000, 2500, 5000, 10000, "inf"];
}

/** p50/p95 from the latency buckets: the upper bound of the bucket where the cumulative count crosses p. */
function percentile(buckets: Map<number | "inf", number>, p: number): number | "inf" | null {
  const total = [...buckets.values()].reduce((a, b) => a + b, 0);
  if (total === 0) return null;
  const bounds = [...buckets.keys()].filter((b): b is number => b !== "inf").sort((a, b) => a - b);
  let cumulative = 0;
  for (const bound of bounds) {
    cumulative += buckets.get(bound) ?? 0;
    if (cumulative >= total * p) return bound;
  }
  return "inf";
}

function ms(value: number | "inf" | null, t: TFunction<"local">): string {
  if (value == null) return t("common.none");
  return value === "inf" ? t("traffic.over10s") : t("traffic.ms", { value: Math.round(value) });
}

function toolsOf(points: MetricPoint[]): Tool[] {
  const byName = new Map<string, Tool>();
  const tool = (name: string) => {
    let t = byName.get(name);
    if (!t) {
      t = { name, calls: 0, errors: 0, sum: 0, max: 0, buckets: new Map(bucketBounds().map((b) => [b, 0])) };
      byName.set(name, t);
    }
    return t;
  };
  for (const p of points) {
    if (p.series.startsWith("tool:")) {
      const t = tool(p.series.slice("tool:".length));
      t.calls += p.count;
      t.sum += p.sum;
      t.max = Math.max(t.max, p.max);
    } else if (p.series.startsWith("toolerror:")) {
      tool(p.series.slice("toolerror:".length)).errors += p.count;
    } else if (p.series.startsWith("toolbucket:")) {
      const rest = p.series.slice("toolbucket:".length);
      const cut = rest.lastIndexOf(":");
      if (cut <= 0) continue;
      const name = rest.slice(0, cut);
      const raw = rest.slice(cut + 1);
      const bound: number | "inf" = raw === "inf" ? "inf" : Number(raw);
      const t = tool(name);
      t.buckets.set(bound, (t.buckets.get(bound) ?? 0) + p.count);
    }
  }
  return [...byName.values()].filter((t) => t.calls > 0).sort((a, b) => b.calls - a.calls || a.name.localeCompare(b.name));
}

/** CB-418: Traffic — per-tool calls, p50/p95 and errors, hub events/s and busy refusals, live from the metrics stream. */
export function TrafficPanel() {
  const { t } = useTranslation();
  const { data, error } = useQuery({ queryKey: ["metrics", "last-hour"], queryFn: () => getMetrics() });
  const [points, setPoints] = useState<Map<string, MetricPoint>>(new Map());

  useEffect(() => {
    if (!data) return;
    setPoints(new Map(data.map((p) => [pointKey(p), p])));
  }, [data]);

  useEffect(() => {
    const stream = new EventSource(METRICS_STREAM);
    stream.onmessage = (event) => {
      try {
        const point = JSON.parse(event.data) as MetricPoint;
        setPoints((current) => {
          const next = new Map(current);
          next.set(pointKey(point), point);
          return next;
        });
      } catch {
        // not a metric point (a heartbeat or a comment)
      }
    };
    return () => stream.close();
  }, []);

  const all = useMemo(() => [...points.values()], [points]);
  const tools = useMemo(() => toolsOf(all), [all]);
  const total = (series: string) => all.filter((p) => p.series === series).reduce((sum, p) => sum + p.count, 0);
  const hubPerSecond = total("hub_events") / 3600;
  const latest = all.reduce((max, p) => (p.minute > max ? p.minute : max), 0);

  if (error) {
    return <Card title={t("traffic.title")}><p className="text-[12.5px] text-status-waiting-text">{t("traffic.error", { message: error.message })}</p></Card>;
  }

  return (
    <Card title={t("traffic.title")}>
      <p className="mb-3 text-[12px] text-muted-foreground">{t("traffic.note")}</p>
      <div className="mb-3 grid grid-cols-2 gap-2 sm:grid-cols-3 lg:grid-cols-6">
        <Kpi label={t("traffic.calls")} value={tools.reduce((n, x) => n + x.calls, 0).toLocaleString()} />
        <Kpi label={t("traffic.errors")} value={tools.reduce((n, x) => n + x.errors, 0).toLocaleString()} />
        <Kpi label={t("traffic.hub")} value={hubPerSecond.toFixed(2)} />
        <Kpi label={t("traffic.slotRefusals")} value={total("slot_refusals").toLocaleString()} />
        <Kpi label={t("traffic.runs")} value={total("runs").toLocaleString()} />
        <Kpi label={t("traffic.runErrors")} value={total("run_errors").toLocaleString()} />
      </div>

      {tools.length === 0 ? (
        <Empty>{t("traffic.empty")}</Empty>
      ) : (
        <div className="max-h-80 overflow-auto">
          <table className="w-full">
            <caption className="sr-only">{t("traffic.title")}</caption>
            <thead>
              <tr className="border-b">
                <Th>{t("traffic.tool")}</Th>
                <Th>{t("traffic.calls")}</Th>
                <Th>{t("traffic.p50")}</Th>
                <Th>{t("traffic.p95")}</Th>
                <Th>{t("traffic.errors")}</Th>
                <Th>{t("traffic.errorRate")}</Th>
              </tr>
            </thead>
            <tbody>
              {tools.map((tool) => (
                <tr key={tool.name} className="border-b last:border-0">
                  <Td className="font-mono">{tool.name}</Td>
                  <Td>{tool.calls.toLocaleString()}</Td>
                  <Td>{ms(percentile(tool.buckets, 0.5), t)}</Td>
                  <Td>{ms(percentile(tool.buckets, 0.95), t)}</Td>
                  <Td className={tool.errors > 0 ? "text-status-waiting-text" : undefined}>{tool.errors.toLocaleString()}</Td>
                  <Td>{tool.calls === 0 ? t("common.none") : t("traffic.percent", { value: ((tool.errors / tool.calls) * 100).toFixed(1) })}</Td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}

      <p className="mt-2 text-[11.5px] text-muted-foreground">
        {latest > 0 ? t("traffic.updated", { when: time(new Date(latest * 60_000).toISOString()) }) : t("common.loading")}
        {" · "}
        {t("traffic.wakes")}: {total("wakes").toLocaleString()} · {t("traffic.reconnects")}: {total("reconnects").toLocaleString()}
      </p>
    </Card>
  );
}

function Kpi({ label, value }: { label: string; value: string }) {
  return (
    <div className="rounded-lg border border-border px-2 py-1.5">
      <p className="text-[11px] text-muted-foreground">{label}</p>
      <p className="text-[15px] font-semibold tabular-nums">{value}</p>
    </div>
  );
}