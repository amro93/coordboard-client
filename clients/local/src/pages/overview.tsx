// CB-415: the Overview. Everything here comes from the metrics stream (the last hour, then live):
// KPI tiles with the change over the window, calls and errors per minute, the wait-time distribution,
// tokens per agent and a per-agent activity timeline. No polling.

import { useMemo } from "react";
import { useTranslation } from "react-i18next";
import type { Agent } from "@/api/local";
import { SERIES, type LiveMetrics } from "@/api/metrics";
import { AgentTimeline, CallsErrorsChart, ChartCard, KpiTile, LatencyChart, TokensChart, type ChartState } from "@/components/charts";
import {
  agentActivity,
  callsAndErrors,
  countOf,
  formatChange,
  formatMs,
  formatNumber,
  latestGauge,
  sumOf,
  toolLatencies,
  tokensByAgent,
  trendOf,
  windowPoints,
} from "@/lib/metrics-view";

const WINDOW_MINUTES = 60;

export function OverviewPage({ agents, metrics }: { agents: Agent[]; metrics: LiveMetrics }) {
  const { t } = useTranslation();
  const points = windowPoints(metrics.points, WINDOW_MINUTES);
  const base: ChartState = metrics.loading ? "loading" : metrics.error ? "error" : points.length === 0 ? "empty" : "ready";
  const chartState = (empty: boolean): ChartState => (base === "ready" && empty ? "empty" : base);

  const calls = countOf(points, SERIES.toolCalls);
  const errors = countOf(points, SERIES.toolErrors);
  const runs = countOf(points, SERIES.runs);
  const tokensIn = sumOf(points, SERIES.tokensIn);
  const tokensOut = sumOf(points, SERIES.tokensOut);
  const waiting = latestGauge(points, SERIES.messagesWaiting);
  const working = agents.filter((a) => a.status === "working").length;

  const callsTrend = trendOf(points, SERIES.toolCalls, WINDOW_MINUTES);
  const errorsTrend = trendOf(points, SERIES.toolErrors, WINDOW_MINUTES);
  const runsTrend = trendOf(points, SERIES.runs, WINDOW_MINUTES);
  const direction = (change: number | null): "up" | "down" | "flat" => (change === null || change === 0 ? "flat" : change > 0 ? "up" : "down");
  const trendText = (change: number | null) => (change === null ? t("overview.kpi.new") : formatChange(change));

  // CB-421: the charts and the timeline are rebuilt only when the metrics or the agents change, not
  // on every render (a 20-agent window must stay responsive while the live points arrive).
  const { callSeries, latencies, tokens, activity, statuses } = useMemo(() => {
    const handles = agents.map((a) => a.handle);
    return {
      callSeries: callsAndErrors(points, WINDOW_MINUTES),
      latencies: toolLatencies(points),
      tokens: tokensByAgent(points),
      activity: agentActivity(points, handles, WINDOW_MINUTES),
      statuses: Object.fromEntries(agents.map((a) => [a.handle, { status: a.status, detail: a.statusDetail }])),
    };
  }, [points, agents]);

  return (
    <div className="grid gap-4">
      <div className="flex flex-wrap items-end justify-between gap-2">
        <div>
          <h2 className="text-lg font-semibold">{t("overview.title")}</h2>
          <p className="text-sm text-muted-foreground">{t("overview.subtitle")}</p>
        </div>
        <p className="text-xs text-muted-foreground">{t("overview.window", { minutes: WINDOW_MINUTES })}</p>
      </div>

      <div className="grid gap-3 sm:grid-cols-2 xl:grid-cols-3">
        <KpiTile
          testId="kpi-calls"
          label={t("overview.kpi.calls")}
          value={formatNumber(calls)}
          trend={{ text: trendText(callsTrend.change), direction: direction(callsTrend.change) }}
        />
        <KpiTile
          testId="kpi-errors"
          label={t("overview.kpi.errors")}
          value={formatNumber(errors)}
          tone={errors > 0 ? "bad" : "default"}
          trend={{ text: trendText(errorsTrend.change), direction: direction(errorsTrend.change), good: false }}
          hint={calls > 0 ? t("overview.kpi.errorRate", { rate: Math.round((errors / calls) * 100) }) : undefined}
        />
        <KpiTile
          testId="kpi-runs"
          label={t("overview.kpi.runs")}
          value={formatNumber(runs)}
          trend={{ text: trendText(runsTrend.change), direction: direction(runsTrend.change), good: true }}
        />
        <KpiTile
          testId="kpi-tokens"
          label={t("overview.kpi.tokens")}
          value={formatNumber(tokensIn + tokensOut)}
          hint={t("overview.kpi.tokensHint", { input: formatNumber(tokensIn), output: formatNumber(tokensOut) })}
        />
        <KpiTile
          testId="kpi-waiting"
          label={t("overview.kpi.waiting")}
          value={formatNumber(waiting)}
          tone={waiting > 0 ? "warn" : "default"}
          hint={t("overview.kpi.waitingHint")}
        />
        <KpiTile
          testId="kpi-agents"
          label={t("overview.kpi.agents")}
          value={String(agents.length)}
          hint={agents.some((a) => a.status === "unknown") ? t("overview.kpi.unknown") : t("overview.kpi.working", { count: working })}
        />
      </div>

      <div className="grid gap-4 xl:grid-cols-2">
        <ChartCard
          title={t("overview.charts.callsTitle")}
          subtitle={t("overview.charts.callsSubtitle")}
          state={chartState(!callSeries.some((p) => p.calls > 0 || p.errors > 0))}
          error={metrics.error}
          className="xl:col-span-2"
          table={
            <table className="w-full">
              <caption className="sr-only">{t("overview.charts.callsSubtitle")}</caption>
              <thead>
                <tr>
                  <th scope="col" className="text-left font-medium">{t("overview.charts.minute")}</th>
                  <th scope="col" className="text-left font-medium">{t("overview.charts.calls")}</th>
                  <th scope="col" className="text-left font-medium">{t("overview.charts.errors")}</th>
                </tr>
              </thead>
              <tbody>
                {callSeries.filter((p) => p.calls > 0 || p.errors > 0).map((p) => (
                  <tr key={p.minute}>
                    <td>{new Date(p.minute * 60_000).toLocaleTimeString(undefined, { hour: "2-digit", minute: "2-digit" })}</td>
                    <td>{p.calls}</td>
                    <td>{p.errors}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          }
        >
          <CallsErrorsChart data={callSeries} />
        </ChartCard>

        <ChartCard
          title={t("overview.charts.latencyTitle")}
          subtitle={t("overview.charts.latencySubtitle")}
          state={chartState(latencies.length === 0)}
          error={metrics.error}
          table={
            <table className="w-full">
              <caption className="sr-only">{t("overview.charts.latencySubtitle")}</caption>
              <thead>
                <tr>
                  <th scope="col" className="text-left font-medium">{t("overview.charts.tool")}</th>
                  <th scope="col" className="text-left font-medium">{t("overview.charts.calls")}</th>
                  <th scope="col" className="text-left font-medium">{t("overview.charts.average")}</th>
                </tr>
              </thead>
              <tbody>
                {latencies.map((l) => (
                  <tr key={l.tool}>
                    <td>{l.tool}</td>
                    <td>{l.calls}</td>
                    <td>{formatMs(l.averageMs, t)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          }
        >
          <LatencyChart data={latencies} />
        </ChartCard>

        <ChartCard
          title={t("overview.charts.tokensTitle")}
          subtitle={t("overview.charts.tokensSubtitle")}
          state={chartState(tokens.length === 0)}
          error={metrics.error}
          table={
            <table className="w-full">
              <caption className="sr-only">{t("overview.charts.tokensSubtitle")}</caption>
              <thead>
                <tr>
                  <th scope="col" className="text-left font-medium">{t("overview.charts.agent")}</th>
                  <th scope="col" className="text-left font-medium">{t("overview.charts.tokensIn")}</th>
                  <th scope="col" className="text-left font-medium">{t("overview.charts.tokensOut")}</th>
                </tr>
              </thead>
              <tbody>
                {tokens.map((r) => (
                  <tr key={r.agent}>
                    <td>{r.agent}</td>
                    <td>{Math.round(r.input)}</td>
                    <td>{Math.round(r.output)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          }
        >
          <TokensChart data={tokens} />
        </ChartCard>

        <ChartCard
          title={t("overview.timeline.title")}
          subtitle={t("overview.timeline.subtitle")}
          state={chartState(activity.length === 0)}
          error={metrics.error}
          className="xl:col-span-2"
        >
          <AgentTimeline rows={activity} statuses={statuses} />
        </ChartCard>
      </div>
    </div>
  );
}