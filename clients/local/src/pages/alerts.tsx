// CB-681 (sop-v2/09 §4, 12 §4): the supervisor alerts R1-R10, with each rule's severity, age, evidence and runbook.
// The running client evaluates them; this page only reads GET /api/local/alerts.

import { useTranslation } from "react-i18next";
import { severityOrder, useAlerts, type AlertSeverity, type AlertView } from "@/api/alerts";
import { Card, Empty, Td, Th } from "@/components/ui";
import { PageHeading } from "@/pages/pages";
import { cn } from "@/lib/cn";

const severityClass: Record<AlertSeverity, string> = {
  critical: "border-status-stuck text-status-stuck-text",
  warning: "border-status-waiting-text text-status-waiting-text",
  info: "border-border text-muted-foreground",
};

function Severity({ severity }: { severity: AlertSeverity }) {
  const { t } = useTranslation();
  return (
    <span className={cn("inline-flex rounded-full border px-2 py-0.5 text-[11px] font-semibold uppercase tracking-wide", severityClass[severity])} data-testid={`alert-severity-${severity}`}>
      {t(`alerts.severity.${severity}`)}
    </span>
  );
}

function Rule({ alert }: { alert: AlertView }) {
  const { t } = useTranslation();
  return (
    <tr className={cn("border-t", alert.firing ? "bg-muted/40" : "")} data-testid={`alert-${alert.rule.toLowerCase()}`}>
      <Td>
        <span className="font-mono font-semibold">{alert.rule}</span>
      </Td>
      <Td>
        <span className="font-medium">{alert.title}</span>
        {!alert.firing && <span className="ml-2 text-muted-foreground">({t("alerts.clear")})</span>}
      </Td>
      <Td>
        <Severity severity={alert.severity} />
      </Td>
      <Td>{alert.evidence}</Td>
      <Td className="whitespace-nowrap tabular-nums">{alert.firing ? t("alerts.age", { value: alert.ageSeconds === null ? "—" : alert.ageSeconds < 60 ? `${alert.ageSeconds}s` : alert.ageSeconds < 3600 ? `${Math.floor(alert.ageSeconds / 60)} min` : `${(alert.ageSeconds / 3600).toFixed(1)} h` }) : "—"}</Td>
      <Td>
        {/* CB-681 review fix: a link only when the machine has the board's web address; otherwise the section name. */}
        {alert.runbookUrl ? (
          <a
            href={alert.runbookUrl}
            target="_blank"
            rel="noreferrer"
            title={alert.runbookLabel}
            className="font-medium text-primary-text underline-offset-2 hover:underline"
            data-testid={`alert-runbook-${alert.runbook.toLowerCase()}`}
          >
            {t("alerts.runbook", { rule: alert.runbook })}
          </a>
        ) : (
          <span className="font-medium" title={t("alerts.runbookNoLink")} data-testid={`alert-runbook-${alert.runbook.toLowerCase()}`}>
            {alert.runbookLabel}
          </span>
        )}
      </Td>
    </tr>
  );
}

export function AlertsPage() {
  const { t } = useTranslation();
  const alerts = useAlerts();
  const list = [...(alerts.data?.alerts ?? [])].sort(
    (a, b) => Number(b.firing) - Number(a.firing) || severityOrder[a.severity] - severityOrder[b.severity] || a.rule.localeCompare(b.rule),
  );
  const firing = list.filter((a) => a.firing);
  const counts = {
    critical: firing.filter((a) => a.severity === "critical").length,
    warning: firing.filter((a) => a.severity === "warning").length,
    info: firing.filter((a) => a.severity === "info").length,
  };

  return (
    <div className="grid gap-4">
      <PageHeading title={t("nav.alerts")} subtitle={t("page.alerts.subtitle")} />
      {alerts.error ? (
        <p className="text-sm text-status-stuck-text">{String(alerts.error)}</p>
      ) : alerts.isLoading ? (
        <p className="text-sm text-muted-foreground">{t("common.loading")}</p>
      ) : (
        <>
          <div className="grid gap-2 sm:grid-cols-4">
            <Card title={t("alerts.tile.firing")}>
              <p className="text-2xl font-semibold tabular-nums" data-testid="alerts-firing">{firing.length}</p>
            </Card>
            <Card title={t("alerts.severity.critical")}>
              <p className="text-2xl font-semibold tabular-nums text-status-stuck-text" data-testid="alerts-critical">{counts.critical}</p>
            </Card>
            <Card title={t("alerts.severity.warning")}>
              <p className="text-2xl font-semibold tabular-nums text-status-waiting-text" data-testid="alerts-warning">{counts.warning}</p>
            </Card>
            <Card title={t("alerts.severity.info")}>
              <p className="text-2xl font-semibold tabular-nums" data-testid="alerts-info">{counts.info}</p>
            </Card>
          </div>
          <Card title={t("alerts.title")}>
            {list.length === 0 ? (
              <Empty>{t("alerts.none")}</Empty>
            ) : (
              <div className="overflow-x-auto">
                <table className="w-full text-sm" data-testid="alerts-table">
                  <thead>
                    <tr>
                      <Th>{t("alerts.col.rule")}</Th>
                      <Th>{t("alerts.col.alert")}</Th>
                      <Th>{t("alerts.col.severity")}</Th>
                      <Th>{t("alerts.col.evidence")}</Th>
                      <Th>{t("alerts.col.age")}</Th>
                      <Th>{t("alerts.col.runbook")}</Th>
                    </tr>
                  </thead>
                  <tbody>
                    {list.map((alert) => (
                      <Rule key={alert.id} alert={alert} />
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </Card>
          {alerts.data && (
            <p className="text-xs text-muted-foreground">
              {t("alerts.evaluated", { when: new Date(alerts.data.evaluatedAt).toLocaleTimeString() })}{" "}
              {alerts.data.scope === "machine" && <span data-testid="alerts-scope">{t("alerts.scope")}</span>}
            </p>
          )}
        </>
      )}
    </div>
  );
}