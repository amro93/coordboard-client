// CB-414/CB-415: the client's per-minute metrics and their live stream. The Overview reads the
// last hour once, then keeps it current from the SSE stream (no polling). A point is the whole
// aggregate of one minute for one series and one agent.

import { useEffect, useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { PROJECT_PREFIX, apiFetch } from "@/api/local";

// The metrics API lives under the page's project folder (CB-342), like every local API call.
const LOCAL_API = `${PROJECT_PREFIX}/api/local`;
export const METRICS_PATH = `${LOCAL_API}/metrics`;
export const METRICS_STREAM_PATH = `${LOCAL_API}/metrics/stream`;

export type MetricPoint = {
  series: string;
  agent: string;
  /** Unix minutes (CB-414: at.ToUnixTimeSeconds() / 60). */
  minute: number;
  count: number;
  sum: number;
  min: number;
  max: number;
  average: number;
};

export const SERIES = {
  toolCalls: "tool_calls",
  toolErrors: "tool_errors",
  wakes: "wakes",
  wakesStarted: "wakes_started",
  runs: "runs",
  runErrors: "run_errors",
  tokensIn: "tokens_in",
  tokensOut: "tokens_out",
  messagesWaiting: "messages_waiting",
  hubEvents: "hub_events",
  reconnects: "reconnects",
  doctorFindings: "doctor_findings",
} as const;

/** The client-side participant in a point (series not about one agent). */
export const CLIENT_AGENT = "*";

export async function getMetrics(windowMinutes = 60): Promise<MetricPoint[]> {
  const to = new Date();
  const from = new Date(to.getTime() - windowMinutes * 60_000);
  const params = new URLSearchParams({ from: from.toISOString(), to: to.toISOString() });
  return apiFetch<MetricPoint[]>(`${METRICS_PATH}?${params.toString()}`);
}

export type LiveMetrics = {
  points: MetricPoint[];
  loading: boolean;
  error: string | null;
  /** The SSE stream is open (a new point reaches the page within about a second). */
  live: boolean;
};

const keyOf = (p: MetricPoint) => `${p.series}\u0000${p.agent}\u0000${p.minute}`;

/** Drops points that left the window, so a page open for hours keeps only the last hour (review r1). */
function prune(points: MetricPoint[], windowMinutes: number): MetricPoint[] {
  const keepFrom = Math.floor(Date.now() / 60_000) - windowMinutes + 1;
  return points.length === 0 ? points : points.filter((p) => p.minute >= keepFrom);
}

/** Replaces a minute's point in place, or inserts it in order; never re-sorts the whole window. */
function mergeOne(points: MetricPoint[], point: MetricPoint): MetricPoint[] {
  const k = keyOf(point);
  const index = points.findIndex((p) => keyOf(p) === k);
  if (index >= 0) {
    const next = [...points];
    next[index] = point;
    return next;
  }
  const at = points.findIndex(
    (p) => p.minute > point.minute || (p.minute === point.minute && (p.series > point.series || (p.series === point.series && p.agent > point.agent))),
  );
  const next = [...points];
  next.splice(at === -1 ? next.length : at, 0, point);
  return next;
}

/**
 * CB-902: the first read may answer after the stream already grew a minute's point. A minute's count only grows, so the
 * read never replaces a point that already counts more (the stream's newer value would go back to the older one).
 */
function mergeRead(points: MetricPoint[], point: MetricPoint): MetricPoint[] {
  const k = keyOf(point);
  const existing = points.find((p) => keyOf(p) === k);
  return existing && existing.count >= point.count ? points : mergeOne(points, point);
}

function parsePoint(data: string): MetricPoint | null {
  try {
    const p = JSON.parse(data) as Partial<MetricPoint>;
    if (
      typeof p.series === "string" &&
      typeof p.agent === "string" &&
      typeof p.minute === "number" &&
      typeof p.count === "number" &&
      typeof p.sum === "number"
    ) {
      return { series: p.series, agent: p.agent, minute: p.minute, count: p.count, sum: p.sum, min: p.min ?? 0, max: p.max ?? 0, average: p.average ?? (p.count ? p.sum / p.count : 0) };
    }
  } catch {
    // a heartbeat or a malformed line: ignore it
  }
  return null;
}

/**
 * The last `windowMinutes` of metrics, live. The first read comes from GET /api/local/metrics; the
 * SSE stream then replaces a minute's point as it grows, so the page never polls.
 */
export function useLiveMetrics(windowMinutes = 60): LiveMetrics {
  const query = useQuery({
    queryKey: ["metrics", windowMinutes],
    queryFn: () => getMetrics(windowMinutes),
    refetchOnWindowFocus: false,
    staleTime: 60_000,
  });
  const [points, setPoints] = useState<MetricPoint[]>([]);
  const [live, setLive] = useState(false);

  useEffect(() => {
    if (query.data && query.data.length > 0) {
      setPoints((prev) => query.data.reduce(mergeRead, prune(prev, windowMinutes)));
    }
  }, [query.data]);

  useEffect(() => {
    const source = new EventSource(METRICS_STREAM_PATH);
    source.onopen = () => setLive(true);
    source.onerror = () => setLive(false); // EventSource reconnects by itself
    source.onmessage = (event) => {
      const point = parsePoint(event.data);
      if (point) setPoints((prev) => mergeOne(prune(prev, windowMinutes), point));
    };
    return () => {
      source.close();
      setLive(false);
    };
  }, []);

  return {
    points,
    loading: query.isLoading,
    error: query.error ? (query.error instanceof Error ? query.error.message : String(query.error)) : null,
    live,
  };
}