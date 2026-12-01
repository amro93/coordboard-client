import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { getDoctor, type DoctorFinding } from "@/api/local";
import { Button, Card } from "@/components/ui";
import { time } from "@/lib/format";
import { cn } from "@/lib/cn";

const severityColor: Record<DoctorFinding["severity"], string> = {
  critical: "bg-status-stuck",
  high: "bg-status-stuck",
  medium: "bg-status-waiting",
  low: "bg-status-idle",
};

function Finding({ f }: { f: DoctorFinding }) {
  const { t } = useTranslation();
  return (
    <li className="grid gap-1 border-t border-border py-2 first:border-t-0">
      <div className="flex flex-wrap items-center gap-2 text-sm">
        <span className={cn("size-2 rounded-full", severityColor[f.severity])} />
        <span className="text-xs uppercase text-muted-foreground">{t(`doctor.severity.${f.severity}`)}</span>
        <span className="font-medium">{f.title}</span>
        {f.card && <span className="font-mono text-xs text-muted-foreground">{f.card}</span>}
      </div>
      <p className="text-xs text-muted-foreground">
        <span className="font-medium">{t("doctor.evidence")}:</span> {f.evidence}
      </p>
      <p className="text-xs">
        <span className="font-medium">{t("doctor.fix")}</span> ({t(`doctor.fixKind.${f.fixKind}`)}): {f.fix}
      </p>
    </li>
  );
}

/**
 * CB-368: the doctor's findings for this device, most severe first. CB-371: fixes that wait for a person's OK are shown
 * first as a prompt. Read-only: auto fixes run with `doctor --fix` (CB-369).
 */
export function DoctorPanel() {
  const { t } = useTranslation();
  // The check starts a process scan (about a second), so it runs once a minute, not with the 3 s state poll.
  const report = useQuery({ queryKey: ["doctor"], queryFn: getDoctor, refetchInterval: 60_000 });
  const data = report.data;
  return (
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
      {data?.confirm && data.confirm.length > 0 && (
        <div role="alert" className="mb-3 rounded-md border border-status-waiting p-2">
          <p className="text-sm font-medium">{t("doctor.confirmTitle", { count: data.confirm.length })}</p>
          <p className="mb-1 text-xs text-muted-foreground">{t("doctor.confirmBody")}</p>
          <ul>
            {data.confirm.map((f) => (
              <Finding key={f.id} f={f} />
            ))}
          </ul>
        </div>
      )}
      {data && (
        <p className="mb-2 text-xs text-muted-foreground">
          {t("doctor.summary", { count: data.findings.length, processes: data.processes, time: time(data.at) })}
        </p>
      )}
      {data?.findings.length === 0 && <p className="text-sm text-status-ok">{t("doctor.healthy")}</p>}
      {data && data.findings.length > 0 && (
        <ul>
          {data.findings.map((f) => (
            <Finding key={f.id} f={f} />
          ))}
        </ul>
      )}
      {report.error && <p className="text-sm text-status-stuck">{t("common.error", { message: report.error.message })}</p>}
    </Card>
  );
}
