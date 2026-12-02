// CB-415: turning the flat minute points into what the Overview shows (KPI tiles, series per minute,
// a latency distribution and per-agent activity). Kept free of React so the maths is easy to read.

import type { TFunction } from "i18next";
import type { MetricPoint } from "@/api/metrics";
import { CLIENT_AGENT, SERIES } from "@/api/metrics";

export const nowMinute = () => Math.floor(Date.now() / 60_000);

export const inWindow = (point: MetricPoint, windowMinutes: number, now = nowMinute()) =>
  point.minute >= now - windowMinutes + 1 && point.minute <= now;

export function windowPoints(points: MetricPoint[], windowMinutes: number): MetricPoint[] {
  const now = nowMinute();
  return points.filter((p) => inWindow(p, windowMinutes, now));
}

/** Number of events of one series (a count series: tool calls, errors, runs). */
export function countOf(points: MetricPoint[], series: string): number {
  return points.filter((p) => p.series === series).reduce((total, p) => total + p.count, 0);
}

/** The measured total of one series (latency ms, tokens, run seconds). */
export function sumOf(points: MetricPoint[], series: string): number {
  return points.filter((p) => p.series === series).reduce((total, p) => total + p.sum, 0);
}

/** The latest gauge reading (messages waiting is a gauge, so the latest minute per agent, not a sum over time). */
export function latestGauge(points: MetricPoint[], series: string): number {
  const latest = new Map<string, MetricPoint>();
  for (const p of points) {
    if (p.series !== series) continue;
    const seen = latest.get(p.agent);
    if (!seen || p.minute > seen.minute) latest.set(p.agent, p);
  }
  return [...latest.values()].reduce((total, p) => total + p.max, 0);
}

export type Trend = { current: number; previous: number; change: number | null };

/** The last half of the window against the half before it (the KPI tile's trend). */
export function trendOf(points: MetricPoint[], series: string, windowMinutes: number): Trend {
  const now = nowMinute();
  const half = Math.floor(windowMinutes / 2);
  const currentFrom = now - half + 1;
  const previousFrom = now - windowMinutes + 1;
  const current = points.filter((p) => p.series === series && p.minute >= currentFrom).reduce((t, p) => t + p.count, 0);
  const previous = points
    .filter((p) => p.series === series && p.minute >= previousFrom && p.minute < currentFrom)
    .reduce((t, p) => t + p.count, 0);
  return { current, previous, change: previous === 0 ? (current === 0 ? 0 : null) : (current - previous) / previous };
}

/** One number per minute: the series' count that minute (missing minutes are zero). */
export function perMinute(points: MetricPoint[], series: string, windowMinutes: number): { minute: number; value: number }[] {
  const now = nowMinute();
  const buckets = new Map<number, number>();
  for (let m = now - windowMinutes + 1; m <= now; m++) buckets.set(m, 0);
  for (const p of points) {
    if (p.series === series && buckets.has(p.minute)) buckets.set(p.minute, (buckets.get(p.minute) ?? 0) + p.count);
  }
  return [...buckets.entries()].sort((a, b) => a[0] - b[0]).map(([minute, value]) => ({ minute, value }));
}

/** Calls and errors on the same minute axis, for the calls/errors chart. */
export function callsAndErrors(points: MetricPoint[], windowMinutes: number): { minute: number; calls: number; errors: number }[] {
  const calls = new Map(perMinute(points, SERIES.toolCalls, windowMinutes).map((p) => [p.minute, p.value]));
  const errors = new Map(perMinute(points, SERIES.toolErrors, windowMinutes).map((p) => [p.minute, p.value]));
  return [...calls.keys()].map((minute) => ({ minute, calls: calls.get(minute) ?? 0, errors: errors.get(minute) ?? 0 }));
}

export type ToolLatency = { tool: string; calls: number; averageMs: number };

/**
 * The wait-time distribution: per tool, how many calls and their average latency (CB-414 stores a
 * minute's count and sum, so the honest aggregate is the mean; `board_wait` is the long-poll wait).
 */
export function toolLatencies(points: MetricPoint[], limit = 8): ToolLatency[] {
  const byTool = new Map<string, { calls: number; sum: number }>();
  for (const p of points) {
    if (!p.series.startsWith("tool:")) continue;
    const tool = p.series.slice(5);
    const seen = byTool.get(tool) ?? { calls: 0, sum: 0 };
    byTool.set(tool, { calls: seen.calls + p.count, sum: seen.sum + p.sum });
  }
  return [...byTool.entries()]
    .map(([tool, v]) => ({ tool, calls: v.calls, averageMs: v.calls ? v.sum / v.calls : 0 }))
    .filter((t) => t.calls > 0)
    .sort((a, b) => b.calls - a.calls)
    .slice(0, limit)
    .sort((a, b) => b.averageMs - a.averageMs);
}

export type AgentTokens = { agent: string; input: number; output: number };

/** Tokens in and out per agent in the window (the client's own row is left out). */
export function tokensByAgent(points: MetricPoint[]): AgentTokens[] {
  const byAgent = new Map<string, AgentTokens>();
  for (const p of points) {
    if (p.agent === CLIENT_AGENT) continue;
    if (p.series !== SERIES.tokensIn && p.series !== SERIES.tokensOut) continue;
    const row = byAgent.get(p.agent) ?? { agent: p.agent, input: 0, output: 0 };
    if (p.series === SERIES.tokensIn) row.input += p.sum;
    else row.output += p.sum;
    byAgent.set(p.agent, row);
  }
  return [...byAgent.values()].sort((a, b) => b.input + b.output - (a.input + a.output));
}

export type AgentActivity = { agent: string; cells: { minute: number; calls: number }[]; total: number };

/** A per-minute activity strip for each agent (calls), the Overview's status timeline. */
export function agentActivity(points: MetricPoint[], agents: string[], windowMinutes: number): AgentActivity[] {
  const now = nowMinute();
  return agents.map((agent) => {
    const buckets = new Map<number, number>();
    for (let m = now - windowMinutes + 1; m <= now; m++) buckets.set(m, 0);
    for (const p of points) {
      if (p.agent !== agent || p.series !== SERIES.toolCalls || !buckets.has(p.minute)) continue;
      buckets.set(p.minute, (buckets.get(p.minute) ?? 0) + p.count);
    }
    const cells = [...buckets.entries()].sort((a, b) => a[0] - b[0]).map(([minute, calls]) => ({ minute, calls }));
    return { agent, cells, total: cells.reduce((t, c) => t + c.calls, 0) };
  });
}

export type FindingTrendPoint = { minute: number; findings: number };

/**
 * CB-419: the doctor's findings over time. A doctor run records its number of findings; when a minute had more
 * than one run the highest count wins (the metric keeps the minute's max). A minute without a run shows 0.
 */
export function findingTrend(points: MetricPoint[], windowMinutes: number): FindingTrendPoint[] {
  const now = nowMinute();
  const buckets = new Map<number, number>();
  for (let m = now - windowMinutes + 1; m <= now; m++) buckets.set(m, 0);
  for (const p of points) {
    if (p.series !== SERIES.doctorFindings || !buckets.has(p.minute)) continue;
    buckets.set(p.minute, Math.max(buckets.get(p.minute) ?? 0, p.max));
  }
  return [...buckets.entries()].sort((a, b) => a[0] - b[0]).map(([minute, findings]) => ({ minute, findings }));
}

export function formatNumber(value: number): string {
  if (!Number.isFinite(value)) return "—";
  if (Math.abs(value) >= 1_000_000) return `${(value / 1_000_000).toFixed(value >= 10_000_000 ? 0 : 1)}M`;
  if (Math.abs(value) >= 1_000) return `${(value / 1_000).toFixed(value >= 10_000 ? 0 : 1)}k`;
  return Math.round(value).toLocaleString();
}

export function formatMs(ms: number, t: TFunction<"local">): string {
  if (!Number.isFinite(ms)) return t("common.none");
  if (ms >= 1000) return t("time.duration.seconds", { count: (ms / 1000).toFixed(1) });
  return t("time.duration.milliseconds", { value: Math.round(ms) });
}

export function formatChange(change: number): string {
  const pct = Math.round(change * 100);
  return `${pct > 0 ? "+" : ""}${pct}%`;
}

export function clockLabel(minute: number): string {
  return new Date(minute * 60_000).toLocaleTimeString(undefined, { hour: "2-digit", minute: "2-digit" });
}