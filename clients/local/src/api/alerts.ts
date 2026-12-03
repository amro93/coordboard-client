// CB-681 (sop-v2/09 §4-5): the supervisor's alerts R1-R10 and the CB-680 meter snapshot the Dashboards page reads.
// Both are read-only local endpoints; the alerts are evaluated by the running client from its own and board data.

import { useQuery } from "@tanstack/react-query";
import { PROJECT_PREFIX, apiFetch } from "@/api/local";

const LOCAL_API = `${PROJECT_PREFIX}/api/local`;
export const ALERTS_PATH = `${LOCAL_API}/alerts`;
export const OTEL_METRICS_PATH = `${LOCAL_API}/otel-metrics`;

export type AlertSeverity = "info" | "warning" | "critical";

export type AlertView = {
  id: string;
  title: string;
  rule: string;
  severity: AlertSeverity;
  runbook: string;
  firing: boolean;
  evidence: string;
  since: string | null;
  /** CB-681: absolute URL on the board web app, or null when this machine has no boardWebUrl (the label still names the section). */
  runbookUrl: string | null;
  /** The runbook section to work the rule by, e.g. "sop-v2/12-sop-operations §4 · R6". */
  runbookLabel: string;
  ageSeconds: number | null;
};

export type AlertSnapshot = {
  evaluatedAt: string;
  project: string | null;
  deviceId: string | null;
  /** "machine": the counters are this client process's view, shared by every project it serves (CB-342). */
  scope: string;
  alerts: AlertView[];
};

export type MetricSample = { name: string; project: string; labels: string; count: number; sum: number };
export type GaugeSample = { name: string; label: string; value: number };
export type OtelSnapshot = {
  meter: string;
  gauges: GaugeSample[];
  projects: Record<string, MetricSample[]>;
};

export const getAlerts = () => apiFetch<AlertSnapshot>(ALERTS_PATH);
export const getOtelMetrics = () => apiFetch<OtelSnapshot>(OTEL_METRICS_PATH);

/** The alert list, refreshed every 10 s (it is a small in-memory read; the meter snapshot is not streamed). */
export function useAlerts() {
  return useQuery({ queryKey: ["alerts"], queryFn: getAlerts, refetchInterval: 10_000 });
}

export function useOtelMetrics() {
  return useQuery({ queryKey: ["otel-metrics"], queryFn: getOtelMetrics, refetchInterval: 30_000 });
}

export const severityOrder: Record<AlertSeverity, number> = { critical: 0, warning: 1, info: 2 };

export function formatAge(seconds: number | null): string {
  if (seconds === null) return "—";
  if (seconds < 60) return `${seconds}s`;
  if (seconds < 3600) return `${Math.floor(seconds / 60)} min`;
  return `${(seconds / 3600).toFixed(1)} h`;
}

/** The value of a labelled sample ("project=kilo,cli=kilo" -> "kilo"); "*" when the label is absent. */
export function labelOf(labels: string, key: string): string {
  const part = labels.split(",").find((p) => p.startsWith(`${key}=`));
  return part ? part.slice(key.length + 1) : "*";
}