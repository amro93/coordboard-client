// CB-415: the Overview's charts. Recharts draws them; the colours come from the console's theme tokens
// (--chart-*), so one palette works in light and dark and the chart follows the theme toggle.
// Every chart has an accessible name and a text alternative (the <details> table), and the page shows
// explicit loading, error and empty states instead of an empty box.

import type { ReactNode } from "react";
import { useTranslation } from "react-i18next";
import { Bar, BarChart, CartesianGrid, Line, LineChart, ResponsiveContainer, Tooltip, XAxis, YAxis } from "recharts";
import type { AgentActivity, AgentTokens, ToolLatency } from "@/lib/metrics-view";
import { clockLabel, formatMs, formatNumber } from "@/lib/metrics-view";
import { cn } from "@/lib/cn";
import type { AgentStatus } from "@/api/local";
import { StatusBadge } from "@/components/ui";

const AXIS = { stroke: "var(--muted-foreground)", fontSize: 11 };
const tooltipStyle = {
  backgroundColor: "var(--card)",
  border: "1px solid var(--border)",
  borderRadius: 8,
  color: "var(--foreground)",
  fontSize: 12,
  padding: "6px 10px",
};

export type ChartState = "loading" | "error" | "empty" | "ready";

export function ChartCard({
  title,
  subtitle,
  state,
  error,
  children,
  table,
  className,
}: {
  title: string;
  subtitle?: string;
  state: ChartState;
  error?: string | null;
  children: ReactNode;
  table?: ReactNode;
  className?: string;
}) {
  const { t } = useTranslation();
  return (
    <section className={cn("rounded-lg border bg-card p-4", className)}>
      <header className="mb-3">
        <h2 className="text-sm font-semibold">{title}</h2>
        {subtitle && <p className="mt-0.5 text-xs text-muted-foreground">{subtitle}</p>}
      </header>
      {state === "loading" && <ChartSkeleton />}
      {state === "error" && (
        <p role="alert" className="text-sm text-status-stuck-text">
          {t("common.error", { message: error ?? t("overview.charts.unavailable") })}
        </p>
      )}
      {state === "empty" && <p className="text-sm text-muted-foreground">{t("overview.charts.empty")}</p>}
      {state === "ready" && (
        <>
          {children}
          {table && (
            <details className="mt-2 text-xs text-muted-foreground">
              <summary className="cursor-pointer select-none">{t("overview.charts.data")}</summary>
              <div className="mt-2 overflow-x-auto">{table}</div>
            </details>
          )}
        </>
      )}
    </section>
  );
}

export function ChartSkeleton() {
  const { t } = useTranslation();
  return (
    <div role="status" className="flex h-[220px] items-end gap-1">
      <span className="sr-only">{t("common.loading")}</span>
      {[38, 62, 45, 78, 54, 88, 40, 66, 50, 72, 58, 84].map((h, i) => (
        <div key={i} className="flex-1 animate-pulse rounded-sm bg-muted motion-reduce:animate-none" style={{ height: `${h}%` }} />
      ))}
    </div>
  );
}

export function KpiTile({
  label,
  value,
  hint,
  trend,
  tone = "default",
  testId,
}: {
  label: string;
  value: string;
  hint?: string;
  trend?: { text: string; direction: "up" | "down" | "flat"; good?: boolean };
  tone?: "default" | "good" | "bad" | "warn";
  testId?: string;
}) {
  const { t } = useTranslation();
  return (
    <div data-testid={testId} className="rounded-lg border bg-card p-4">
      <p className="text-xs font-medium text-muted-foreground">{label}</p>
      <p
        className={cn(
          "mt-1 text-2xl font-semibold tabular-nums",
          tone === "good" && "text-status-ok-text",
          tone === "bad" && "text-status-stuck-text",
          tone === "warn" && "text-status-waiting-text",
        )}
      >
        {value}
      </p>
      <div className="mt-1 flex items-center gap-2 text-xs">
        {trend ? (
          <span
            className={cn(
              "inline-flex items-center gap-0.5 font-medium",
              trend.direction === "flat" && "text-muted-foreground",
              trend.direction === "up" && (trend.good === undefined ? "text-muted-foreground" : trend.good ? "text-status-ok-text" : "text-status-stuck-text"),
              trend.direction === "down" && (trend.good === undefined ? "text-muted-foreground" : trend.good ? "text-status-stuck-text" : "text-status-ok-text"),
            )}
          >
            <span aria-hidden>{trend.direction === "up" ? "▲" : trend.direction === "down" ? "▼" : "■"}</span>
            {trend.text}
          </span>
        ) : (
          <span className="text-muted-foreground">{t("overview.kpi.noTrend")}</span>
        )}
        {hint && <span className="truncate text-muted-foreground">{hint}</span>}
      </div>
    </div>
  );
}

export function CallsErrorsChart({ data }: { data: { minute: number; calls: number; errors: number }[] }) {
  const { t } = useTranslation();
  return (
    <div role="img" aria-label={t("overview.charts.callsAria")}>
      <ResponsiveContainer width="100%" height={220}>
        <LineChart data={data} margin={{ top: 4, right: 8, bottom: 0, left: -12 }}>
          <CartesianGrid strokeDasharray="3 3" stroke="var(--border)" vertical={false} />
          <XAxis dataKey="minute" tickFormatter={clockLabel} tickLine={false} axisLine={{ stroke: "var(--border)" }} minTickGap={40} {...AXIS} />
          <YAxis allowDecimals={false} tickLine={false} axisLine={false} width={36} {...AXIS} />
          <Tooltip labelFormatter={(v) => clockLabel(Number(v))} contentStyle={tooltipStyle} />
          <Line
            type="monotone"
            dataKey="calls"
            name={t("overview.charts.calls")}
            stroke="var(--chart-1)"
            strokeWidth={2}
            dot={false}
            isAnimationActive={false}
          />
          <Line
            type="monotone"
            dataKey="errors"
            name={t("overview.charts.errors")}
            stroke="var(--chart-3)"
            strokeWidth={2}
            dot={false}
            isAnimationActive={false}
          />
        </LineChart>
      </ResponsiveContainer>
    </div>
  );
}

export function LatencyChart({ data }: { data: ToolLatency[] }) {
  const { t } = useTranslation();
  const rows = data.map((d) => ({ ...d, label: formatMs(d.averageMs, t) }));
  return (
    <div role="img" aria-label={t("overview.charts.latencyAria")}>
      <ResponsiveContainer width="100%" height={Math.max(160, rows.length * 30)}>
        <BarChart data={rows} layout="vertical" margin={{ top: 0, right: 12, bottom: 0, left: 8 }}>
          <CartesianGrid strokeDasharray="3 3" stroke="var(--border)" horizontal={false} />
          <XAxis type="number" tickFormatter={(v) => formatMs(Number(v), t)} tickLine={false} axisLine={{ stroke: "var(--border)" }} {...AXIS} />
          <YAxis type="category" dataKey="tool" width={104} tickLine={false} axisLine={false} {...AXIS} />
          <Tooltip formatter={(value) => formatMs(Number(value), t)} contentStyle={tooltipStyle} />
          <Bar dataKey="averageMs" name={t("overview.charts.latency")} fill="var(--chart-2)" radius={[0, 4, 4, 0]} isAnimationActive={false} />
        </BarChart>
      </ResponsiveContainer>
    </div>
  );
}

export function TokensChart({ data }: { data: AgentTokens[] }) {
  const { t } = useTranslation();
  const rows = data.map((d) => ({ agent: d.agent, input: Math.round(d.input), output: Math.round(d.output) }));
  return (
    <div role="img" aria-label={t("overview.charts.tokensAria")}>
      <ResponsiveContainer width="100%" height={Math.max(160, rows.length * 32)}>
        <BarChart data={rows} layout="vertical" margin={{ top: 0, right: 12, bottom: 0, left: 8 }}>
          <CartesianGrid strokeDasharray="3 3" stroke="var(--border)" horizontal={false} />
          <XAxis type="number" tickFormatter={(v) => formatNumber(Number(v))} tickLine={false} axisLine={{ stroke: "var(--border)" }} {...AXIS} />
          <YAxis type="category" dataKey="agent" width={104} tickLine={false} axisLine={false} {...AXIS} />
          <Tooltip formatter={(value) => formatNumber(Number(value))} contentStyle={tooltipStyle} />
          <Bar dataKey="input" name={t("overview.charts.tokensIn")} stackId="tokens" fill="var(--chart-1)" isAnimationActive={false} />
          <Bar dataKey="output" name={t("overview.charts.tokensOut")} stackId="tokens" fill="var(--chart-4)" radius={[0, 4, 4, 0]} isAnimationActive={false} />
        </BarChart>
      </ResponsiveContainer>
    </div>
  );
}

const cellTone = (calls: number) => {
  if (calls <= 0) return "bg-muted";
  if (calls >= 10) return "bg-status-working";
  if (calls >= 3) return "bg-status-working/70";
  return "bg-status-working/40";
};

export function AgentTimeline({
  rows,
  statuses,
}: {
  rows: AgentActivity[];
  statuses: Record<string, { status: AgentStatus; detail?: string | null }>;
}) {
  const { t } = useTranslation();
  const anyActivity = rows.some((r) => r.total > 0);
  return (
    <div role="img" aria-label={t("overview.timeline.aria")}>
      {!anyActivity && <p className="mb-3 text-xs text-muted-foreground">{t("overview.timeline.quiet")}</p>}
      <div className="grid gap-2">
        {rows.map((row) => {
          const status = statuses[row.agent] ?? { status: "no session" as AgentStatus };
          return (
            // CB-3840: on a phone the strip stands under the name; beside it there is no room for sixty minutes.
            <div key={row.agent} className="grid items-center gap-x-3 gap-y-1 sm:grid-cols-[12rem_1fr]">
              <div className="flex min-w-0 items-center gap-2">
                {/* CB-2981: a long status ("messages waiting since ...") is shortened; it neither hides the name nor runs over the strip. */}
                <span className="truncate text-xs font-medium sm:max-w-[60%] sm:shrink-0" title={row.agent}>
                  {row.agent}
                </span>
                <span className="hidden min-w-0 sm:flex">
                  <StatusBadge status={status.status} detail={status.detail} />
                </span>
              </div>
              <div className="flex h-5 gap-px">
                {row.cells.map((cell) => (
                  <span
                    key={cell.minute}
                    className={cn("min-w-[2px] flex-1 rounded-[1px]", cellTone(cell.calls))}
                    title={t("overview.timeline.cell", { agent: row.agent, time: clockLabel(cell.minute), count: cell.calls })}
                  />
                ))}
              </div>
            </div>
          );
        })}
      </div>
      <div className="mt-2 flex justify-between sm:pl-[13.5rem] text-[10px] text-muted-foreground">
        <span>{t("overview.timeline.hourAgo")}</span>
        <span>{t("overview.timeline.now")}</span>
      </div>
    </div>
  );
}