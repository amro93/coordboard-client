import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { Line, LineChart, ResponsiveContainer, Tooltip, XAxis, YAxis } from "recharts";
import {
  fixDoctor,
  getDoctor,
  installCli,
  restartAgent,
  type AppRestartResult,
  type CliInstallResult,
  type DoctorFinding,
  type DoctorFixReport,
} from "@/api/local";
import { SERIES, type LiveMetrics } from "@/api/metrics";
import { ChartCard } from "@/components/charts";
import { ConfirmDialog } from "@/components/confirm-dialog";
import { Button, Card, Td, Th } from "@/components/ui";
import { SUNSET } from "@/lib/doctor-sunset";
import { clockLabel, findingTrend, formatNumber } from "@/lib/metrics-view";
import { time } from "@/lib/format";
import { cn } from "@/lib/cn";

const severityColor: Record<DoctorFinding["severity"], string> = {
  critical: "bg-status-stuck",
  high: "bg-status-stuck",
  medium: "bg-status-waiting",
  low: "bg-status-idle",
};

const SEVERITIES: DoctorFinding["severity"][] = ["critical", "high", "medium", "low"];

function Finding({
  f,
  pending,
  onFix,
  onRestart,
  onInstall,
}: {
  f: DoctorFinding;
  pending: boolean;
  onFix: () => void;
  onRestart: () => void;
  onInstall: () => void;
}) {
  const { t } = useTranslation();
  // D17 v2/CB-419: a one-click button only for a fix the client owns (auto). A disruptive fix asks first (confirm)
  // and only when there is an app to restart; a manual finding carries its instructions and no button.
  const owned = f.fixKind === "auto";
  const restartable = f.fixKind === "confirm" && f.agent !== null;
  return (
    <li className="grid gap-1 border-t border-border py-2 first:border-t-0" data-testid={`finding-${f.id}`}>
      <div className="flex flex-wrap items-center gap-2 text-sm">
        <span aria-hidden="true" className={cn("size-2 rounded-full", severityColor[f.severity])} />
        <span className="text-xs uppercase text-muted-foreground">{t(`doctor.severity.${f.severity}`)}</span>
        <span className="font-medium">{f.title}</span>
        {f.card && <span className="font-mono text-xs text-muted-foreground">{f.card}</span>}
        <span className="ml-auto flex items-center gap-1.5">
          <span className="text-xs text-muted-foreground">{t(`doctor.fixKind.${f.fixKind}`)}</span>
          {owned && (
            <Button onClick={onFix} disabled={pending} data-testid={`fix-${f.id}`}>
              {pending ? t("doctor.fixing") : t("doctor.fixNow")}
            </Button>
          )}
          {restartable && (
            <Button onClick={onRestart} disabled={pending} data-testid={`restart-${f.id}`}>
              {t("doctor.restart")}
            </Button>
          )}
          {f.installCli && (
            <Button onClick={onInstall} disabled={pending} data-testid={`install-${f.id}`}>
              {pending ? t("build.installing") : t("build.install")}
            </Button>
          )}
        </span>
      </div>
      <p className="text-xs text-muted-foreground">
        <span className="font-medium">{t("doctor.evidence")}:</span> {f.evidence}
      </p>
      <p className="text-xs">
        <span className="font-medium">{t("doctor.fix")}:</span> {f.fix}
      </p>
    </li>
  );
}

/** The last hour of the doctor's finding counts, live from the metrics stream (CB-414). */
function FindingTrend({ metrics }: { metrics: LiveMetrics }) {
  const { t } = useTranslation();
  const rows = findingTrend(metrics.points, 60);
  const hasRuns = metrics.points.some((p) => p.series === SERIES.doctorFindings);
  const state = metrics.loading ? "loading" : metrics.error ? "error" : hasRuns ? "ready" : "empty";
  return (
    <ChartCard
      title={t("doctor.trend.title")}
      subtitle={t("doctor.trend.subtitle")}
      state={state}
      error={metrics.error}
      table={
        <table className="w-full">
          <thead>
            <tr>
              <Th>{t("overview.charts.minute")}</Th>
              <Th>{t("doctor.trend.findings")}</Th>
            </tr>
          </thead>
          <tbody>
            {rows.map((r) => (
              <tr key={r.minute}>
                <Td>{clockLabel(r.minute)}</Td>
                <Td>{r.findings}</Td>
              </tr>
            ))}
          </tbody>
        </table>
      }
    >
      <div role="img" aria-label={t("doctor.trend.name")}>
        <ResponsiveContainer width="100%" height={220}>
          <LineChart data={rows} margin={{ top: 8, right: 8, bottom: 0, left: -12 }}>
            <XAxis dataKey="minute" tickFormatter={clockLabel} stroke="var(--muted-foreground)" fontSize={11} />
            <YAxis allowDecimals={false} tickFormatter={formatNumber} stroke="var(--muted-foreground)" fontSize={11} />
            <Tooltip
              formatter={(value) => [formatNumber(Number(value)), t("doctor.trend.findings")]}
              labelFormatter={(minute) => clockLabel(Number(minute))}
              contentStyle={{
                backgroundColor: "var(--card)",
                border: "1px solid var(--border)",
                borderRadius: 8,
                color: "var(--foreground)",
                fontSize: 12,
              }}
            />
            <Line type="monotone" dataKey="findings" stroke="var(--chart-1)" strokeWidth={2} dot={false} isAnimationActive={false} />
          </LineChart>
        </ResponsiveContainer>
      </div>
    </ChartCard>
  );
}

/** The sunset plan from CB-378: which heuristic checks go when their card ships, and the two invariants that stay. */
function SunsetTable() {
  const { t } = useTranslation();
  return (
    <Card title={t("doctor.sunset.title")}>
      <p className="mb-2 text-xs text-muted-foreground">{t("doctor.sunset.subtitle")}</p>
      <div className="overflow-x-auto">
        <table className="w-full" data-testid="doctor-sunset">
          <thead>
            <tr>
              <Th>{t("doctor.sunset.check")}</Th>
              <Th>{t("doctor.sunset.retiredBy")}</Th>
              <Th>{t("doctor.sunset.state")}</Th>
              <Th>{t("doctor.sunset.because")}</Th>
            </tr>
          </thead>
          <tbody>
            {SUNSET.map((row) => (
              <tr key={row.check}>
                <Td className="font-mono">{row.check}</Td>
                <Td>{row.retiredBy.length > 0 ? row.retiredBy.join(" + ") : t("doctor.sunset.invariant")}</Td>
                <Td>{t(`doctor.sunset.state.${row.state}`)}</Td>
                <Td className="text-muted-foreground">{row.because}</Td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <p className="mt-2 text-xs text-muted-foreground">{t("doctor.sunset.newer")}</p>
    </Card>
  );
}

/**
 * CB-419: the Doctor page. Findings are grouped by severity with their evidence and the card to follow; a trend chart
 * shows the last hour's finding counts; only a fix the client owns has a one-click button (the rest ask first or say
 * what to do by hand); and the sunset plan from CB-378 lists which heuristic checks are temporary.
 * CB-368: read-only checks; CB-369: `doctor --fix` applies the client-owned fixes and verifies them; CB-371: a fix's
 * outcome is reported to the board.
 */
export function DoctorPanel({ metrics }: { metrics: LiveMetrics }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [pending, setPending] = useState<string | null>(null);
  const [confirm, setConfirm] = useState<DoctorFinding | null>(null);
  // CB-3459: the page's own dialog asks before an install, not the browser's confirm box.
  const [installAsk, setInstallAsk] = useState<{ findingId: string; cli: string } | null>(null);
  const [fixed, setFixed] = useState<DoctorFixReport | null>(null);
  const [restarted, setRestarted] = useState<AppRestartResult | null>(null);
  const [installed, setInstalled] = useState<CliInstallResult | null>(null);

  // The check starts a process scan (about a second), so it runs once a minute, not with the 3 s state poll.
  const report = useQuery({ queryKey: ["doctor"], queryFn: getDoctor, refetchInterval: 60_000 });

  const fix = useMutation({
    mutationFn: async (findingId: string) => {
      setPending(findingId);
      return fixDoctor();
    },
    onSuccess: (result) => {
      setFixed(result);
      setRestarted(null);
    },
    onSettled: () => {
      setPending(null);
      void queryClient.invalidateQueries({ queryKey: ["doctor"] });
    },
  });

  const install = useMutation({
    mutationFn: async ({ findingId, cli }: { findingId: string; cli: string }) => {
      setPending(findingId);
      return installCli(cli);
    },
    onSuccess: (result) => {
      setInstalled(result);
      setFixed(null);
      setRestarted(null);
    },
    onSettled: () => {
      setPending(null);
      void queryClient.invalidateQueries({ queryKey: ["doctor"] });
      void queryClient.invalidateQueries({ queryKey: ["state"] });
      void queryClient.invalidateQueries({ queryKey: ["actions"] });
    },
  });

  const restart = useMutation({
    mutationFn: async (finding: DoctorFinding) => {
      setPending(finding.id);
      return restartAgent(finding.agent!);
    },
    onSuccess: (result) => {
      setRestarted(result);
      setFixed(null);
    },
    onSettled: () => {
      setPending(null);
      setConfirm(null);
      void queryClient.invalidateQueries({ queryKey: ["doctor"] });
      void queryClient.invalidateQueries({ queryKey: ["state"] });
    },
  });

  const data = report.data;
  const groups = SEVERITIES.map((severity) => ({
    severity,
    findings: data?.findings.filter((f) => f.severity === severity) ?? [],
  })).filter((g) => g.findings.length > 0);

  return (
    <div className="grid gap-4">
      <Card
        title={t("doctor.title")}
        actions={
          <Button onClick={() => void report.refetch()} disabled={report.isFetching}>
            {report.isFetching ? t("doctor.checking") : t("doctor.checkNow")}
          </Button>
        }
      >
        <p className="mb-2 text-xs text-muted-foreground">
          {t("doctor.subtitle")} {t("doctor.reported")}
        </p>
        {data && (
          <p className="mb-2 text-xs text-muted-foreground">
            {t("doctor.summary", { count: data.findings.length, processes: data.processes, time: time(data.at) })}
          </p>
        )}
        {data?.findings.length === 0 && <p className="text-sm text-status-ok-text">{t("doctor.healthy")}</p>}
        {groups.map((g) => (
          <section key={g.severity} className="mb-3" aria-labelledby={`doctor-${g.severity}`}>
            <h3 id={`doctor-${g.severity}`} className="mb-1 flex items-center gap-1.5 text-xs font-semibold uppercase">
              <span aria-hidden="true" className={cn("size-2 rounded-full", severityColor[g.severity])} />
              {t(`doctor.severity.${g.severity}`)} ({g.findings.length})
            </h3>
            <ul>
              {g.findings.map((f) => (
                <Finding
                  key={f.id}
                  f={f}
                  pending={pending === f.id}
                  onFix={() => fix.mutate(f.id)}
                  onRestart={() => setConfirm(f)}
                  onInstall={() => {
                    if (f.installCli) setInstallAsk({ findingId: f.id, cli: f.installCli });
                  }}
                />
              ))}
            </ul>
          </section>
        ))}
        {(fix.isError || restart.isError || install.isError) && (
          <p role="alert" className="text-sm text-status-stuck-text">
            {t("common.error", { message: (fix.error ?? restart.error ?? install.error)!.message })}
          </p>
        )}
        <div aria-live="polite" className="mt-2 grid gap-2">
          {fixed && (
            <section className="rounded-md border p-2" data-testid="doctor-fix-results">
              <p className="text-sm font-medium">{t("doctor.fixResults", { count: fixed.results.length })}</p>
              <ul className="mt-1 grid gap-1 text-xs">
                {fixed.results.map((r) => (
                  <li key={`${r.check}:${r.id}`}>
                    <span className="font-mono">{r.check}</span> · {r.outcome} — {r.detail}
                  </li>
                ))}
              </ul>
            </section>
          )}
          {restarted && (
            <section className="rounded-md border p-2" data-testid="doctor-restart-result">
              <p className="text-sm font-medium">
                {t("doctor.restartResult", { handle: restarted.handle })}: {restarted.outcome}
              </p>
              <p className="text-xs text-muted-foreground">{restarted.detail}</p>
            </section>
          )}
          {installed && (
            <section className="rounded-md border p-2" data-testid="doctor-install-result">
              <p className={installed.ok ? "text-sm text-status-ok-text" : "text-sm text-status-stuck-text"}>{installed.detail}</p>
              {installed.signIn && <p className="text-xs text-muted-foreground">{installed.signIn}</p>}
            </section>
          )}
        </div>
        {report.error && <p className="text-sm text-status-stuck-text">{t("common.error", { message: report.error.message })}</p>}
      </Card>

      <FindingTrend metrics={metrics} />
      <SunsetTable />

      {confirm && (
        <ConfirmDialog
          action={t("doctor.restartAction", { handle: confirm.agent })}
          onConfirm={() => restart.mutate(confirm)}
          onCancel={() => setConfirm(null)}
        />
      )}
      {installAsk && (
        <ConfirmDialog
          action={t("build.install")}
          title={t("build.installConfirmTitle")}
          body={t("build.installConfirm", { cli: installAsk.cli })}
          confirmLabel={t("build.install")}
          variant="primary"
          onConfirm={() => {
            // The finding goes through mutate(arg), not through the state this callback closes over.
            const ask = installAsk;
            setInstallAsk(null);
            install.mutate(ask);
          }}
          onCancel={() => setInstallAsk(null)}
        />
      )}
    </div>
  );
}