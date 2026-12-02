import type { ReactNode } from "react";
import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { getAgentReport, type AgentReport } from "@/api/local";
import { Card, Dl, Td, Th } from "@/components/ui";
import { duration, time } from "@/lib/format";

const MODE_KEYS = {
  "client-run": "report.mode.client-run",
  "run-attached": "report.mode.run-attached",
  "mcp-attached": "report.mode.mcp-attached",
} as const satisfies Record<AgentReport["mode"], string>;

const mono = (v: string | null | undefined, none: string): ReactNode => (v ? <code className="font-mono text-xs">{v}</code> : none);

/** CB-357: the selected agent's block of the board's Connected client page: how it runs here and how to open it. */
export function AgentReportPanel({ handle }: { handle: string }) {
  const { t } = useTranslation();
  const { data } = useQuery({ queryKey: ["report", handle], queryFn: () => getAgentReport(handle), refetchInterval: 5_000 });
  if (!data) return null;
  const r = data.report;
  const headless = r.mode === "client-run";
  const items: [ReactNode, ReactNode][] = [];
  if (headless) {
    items.push([t("report.freshRun"), mono(r.command, t("common.none"))]);
    if (r.resumeRunCommand) items.push([t("report.resumedRun"), mono(r.resumeRunCommand, t("common.none"))]);
    items.push([t("report.cliFound"), r.cliFoundAt ? <>{r.cliFoundVia}: {mono(r.cliFoundAt, t("common.none"))}</> : t("report.cliMissing")]);
  } else {
    items.push([t("report.wrapper"), <>{mono(r.wrapperCommand, t("common.none"))}{r.wrapperPid ? ` ${t("report.pid", { pid: r.wrapperPid })}` : ""}</>]);
    if (r.mode === "mcp-attached") items.push([t("report.mcpSettings"), mono(r.mcpSettingsFile, t("common.none"))]);
    items.push([t("report.attachedSince"), time(r.attachedAt)]);
  }
  items.push([t("report.status"), `${r.status}${r.statusReason ? `: ${r.statusReason}` : ""}${r.statusSince ? ` (${time(r.statusSince)})` : ""}`]);
  items.push([t("report.workFolder"), <>{mono(r.workDir, t("common.none"))}{r.branch ? ` · ${r.branch}` : ""}</>]);
  items.push([t("report.session"), <>{mono(r.sessionId, t("common.none"))}{r.sessionStartedAt ? ` · ${time(r.sessionStartedAt)}` : ""}</>]);
  if (r.transcriptPath) items.push([t("report.transcript"), mono(r.transcriptPath, t("common.none"))]);
  if (r.resumeCommand) items.push([t("report.openCommand"), mono(r.resumeCommand, t("common.none"))]);
  items.push([t("report.nextWake"), time(r.nextWakeAt)]);

  return (
    <Card title={t("report.title", { handle })}>
      <p className="mb-1 text-sm font-medium">{t(MODE_KEYS[r.mode], { app: r.app ?? "—" })}</p>
      <p className="mb-3 text-xs text-muted-foreground">{headless ? t("report.headless") : t("report.interactive")}</p>
      <Dl items={items} />
      {!headless && !r.resumeCommand && <p className="mt-2 text-xs text-muted-foreground">{t("report.openWindow")}</p>}
      {data.runs.length > 0 && (
        <div className="mt-3 overflow-x-auto">
          <p className="mb-1 text-xs font-semibold text-muted-foreground">{t("report.lastRuns")}</p>
          <table className="w-full">
            <thead>
              <tr className="border-b">
                <Th>{t("runs.start")}</Th>
                <Th>{t("runs.duration")}</Th>
                <Th>{t("runs.result")}</Th>
                <Th>{t("queue.card")}</Th>
              </tr>
            </thead>
            <tbody>
              {data.runs.map((run) => (
                <tr key={run.runId} className="border-b last:border-0">
                  <Td>{time(run.startedAt)}</Td>
                  <Td>{duration(t, run.durationSeconds)}</Td>
                  <Td>{run.result ?? "…"}{run.exitCode !== null ? ` (${run.exitCode})` : ""}</Td>
                  <Td className="font-mono">{run.card ?? "—"}</Td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </Card>
  );
}
