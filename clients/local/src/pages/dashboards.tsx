// CB-681 (sop-v2/09 §5): the four dashboards over the CB-680 meter snapshot — Fleet, Quality, Reliability, Cost.
// The snapshot is the running client's in-memory aggregate (GET /api/local/otel-metrics); a collector still gets the
// same instruments. The page only reads and groups it.

import { useTranslation } from "react-i18next";
import { labelOf, useOtelMetrics, type MetricSample } from "@/api/alerts";
import { Card, Empty, Td, Th } from "@/components/ui";
import { PageHeading } from "@/pages/pages";

const byName = (samples: MetricSample[], name: string) => samples.filter((s) => s.name === name);

function Sum({ samples, name }: { samples: MetricSample[]; name: string }) {
  return <span className="tabular-nums">{Math.round(byName(samples, name).reduce((total, s) => total + s.sum, 0)).toLocaleString()}</span>;
}

type Row = { key: string; project: string; label: string; value: string };

function MetricTable({ rows, head }: { rows: Row[]; head: [string, string, string] }) {
  return (
    <div className="overflow-x-auto">
      <table className="w-full text-sm">
        <thead>
          <tr>
            <Th>{head[0]}</Th>
            <Th>{head[1]}</Th>
            <Th className="text-right">{head[2]}</Th>
          </tr>
        </thead>
        <tbody>
          {rows.map((row) => (
            <tr key={row.key} className="border-t">
              <Td className="font-mono">{row.project}</Td>
              <Td>{row.label}</Td>
              <Td className="text-right tabular-nums">{row.value}</Td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

export function DashboardsPage() {
  const { t } = useTranslation();
  const metrics = useOtelMetrics();
  const snapshot = metrics.data;
  const samples = snapshot ? Object.values(snapshot.projects).flat() : [];
  const gauges = snapshot?.gauges ?? [];
  const nothing = samples.length === 0 && gauges.length === 0;

  const group = (name: string, label: string): Row[] => {
    const rows = new Map<string, { key: string; project: string; label: string; sum: number }>();
    for (const s of byName(samples, name)) {
      const value = labelOf(s.labels, label);
      const key = `${s.project}|${value}`;
      const seen = rows.get(key);
      rows.set(key, { key, project: s.project, label: value, sum: (seen?.sum ?? 0) + s.sum });
    }
    return [...rows.values()]
      .map((row) => ({ key: row.key, project: row.project, label: row.label, value: name === "agent_cost_usd_total" ? row.sum.toFixed(2) : Math.round(row.sum).toLocaleString() }))
      .sort((a, b) => a.project.localeCompare(b.project) || a.label.localeCompare(b.label));
  };

  const heartbeat = (() => {
    const count = byName(samples, "heartbeat_latency_ms_count").reduce((total, s) => total + s.count, 0);
    const sum = byName(samples, "heartbeat_latency_ms_sum").reduce((total, s) => total + s.sum, 0);
    return count ? `${(sum / count).toFixed(0)} ms (${count.toLocaleString()})` : "—";
  })();

  return (
    <div className="grid gap-4">
      <PageHeading title={t("nav.dashboards")} subtitle={t("page.dashboards.subtitle")} />
      {metrics.error ? (
        <p className="text-sm text-status-stuck-text">{String(metrics.error)}</p>
      ) : metrics.isLoading ? (
        <p className="text-sm text-muted-foreground">{t("common.loading")}</p>
      ) : nothing ? (
        <Empty>{t("dashboards.none")}</Empty>
      ) : (
        <>
          <div className="grid gap-4 lg:grid-cols-2">
            <Card title={t("dashboards.fleet")} className="lg:col-span-1">
              <div data-testid="dashboard-fleet" className="grid gap-3">
                <MetricTable head={[t("dashboards.col.project"), t("dashboards.col.metric"), t("dashboards.col.value")]} rows={[
                  ...[...new Set(byName(samples, "task_claims_total").map((s) => s.project))].map((project) => ({
                    key: `claims|${project}`,
                    project,
                    label: t("dashboards.claims"),
                    value: Math.round(byName(samples, "task_claims_total").filter((s) => s.project === project).reduce((total, s) => total + s.sum, 0)).toLocaleString(),
                  })),
                  ...gauges.filter((g) => g.name === "provider_slots_in_use").map((g) => ({ key: `slots|${g.label}`, project: t("dashboards.machine"), label: t("dashboards.slots", { provider: g.label }), value: String(g.value) })),
                  ...gauges.filter((g) => g.name === "provider_paused" && g.value > 0).map((g) => ({ key: `paused|${g.label}`, project: t("dashboards.machine"), label: t("dashboards.paused", { provider: g.label }), value: String(g.value) })),
                ]} />
              </div>
            </Card>
            <Card title={t("dashboards.quality")}>
              <div data-testid="dashboard-quality" className="grid gap-3">
                <p className="text-xs text-muted-foreground">{t("dashboards.nudges")}</p>
                <MetricTable head={[t("dashboards.col.project"), t("dashboards.col.reason"), t("dashboards.col.count")]} rows={group("nudges_total", "reason")} />
                <p className="text-xs text-muted-foreground">{t("dashboards.verify")}</p>
                <MetricTable head={[t("dashboards.col.project"), t("dashboards.col.gate"), t("dashboards.col.count")]} rows={group("verify_failures_total", "gate")} />
                <p className="text-xs text-muted-foreground">{t("dashboards.blocked")}</p>
                <MetricTable head={[t("dashboards.col.project"), t("dashboards.col.reason"), t("dashboards.col.count")]} rows={group("blocked_total", "reason")} />
              </div>
            </Card>
            <Card title={t("dashboards.reliability")}>
              <dl className="grid grid-cols-[1fr_max-content] gap-x-4 gap-y-1.5 text-sm" data-testid="dashboard-reliability">
                <dt>{t("dashboards.fences")}</dt>
                <dd className="text-right"><Sum samples={samples} name="fence_rejections_total" /></dd>
                <dt>{t("dashboards.leases")}</dt>
                <dd className="text-right"><Sum samples={samples} name="lease_expirations_total" /></dd>
                <dt>{t("dashboards.idleKills")}</dt>
                <dd className="text-right"><Sum samples={samples} name="agent_idle_kills_total" /></dd>
                <dt>{t("dashboards.heartbeat")}</dt>
                <dd className="text-right tabular-nums">{heartbeat}</dd>
              </dl>
            </Card>
            <Card title={t("dashboards.cost")}>
              <div data-testid="dashboard-cost" className="grid gap-3">
                <p className="text-xs text-muted-foreground">{t("dashboards.tokens")}</p>
                <MetricTable head={[t("dashboards.col.project"), t("dashboards.col.cli"), t("dashboards.col.tokens")]} rows={group("agent_tokens_total", "cli")} />
                <p className="text-xs text-muted-foreground">{t("dashboards.usd")}</p>
                <MetricTable head={[t("dashboards.col.project"), t("dashboards.col.cli"), t("dashboards.col.cost")]} rows={group("agent_cost_usd_total", "cli")} />
              </div>
            </Card>
          </div>
          <p className="text-xs text-muted-foreground">{t("dashboards.meter", { meter: snapshot?.meter ?? "CoordBoard.Supervisor" })}</p>
        </>
      )}
    </div>
  );
}