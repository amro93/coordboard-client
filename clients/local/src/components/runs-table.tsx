import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { getRuns } from "@/api/local";
import { Card, Empty, Td, Th } from "@/components/ui";
import { duration, shortId, time, tokens } from "@/lib/format";
import { cn } from "@/lib/cn";

const resultColor: Record<string, string> = {
  ok: "text-status-ok-text",
  error: "text-status-stuck-text",
  killed: "text-status-paused-text",
  loop: "text-status-stuck-text",
  timeout: "text-status-stuck-text",
  stuck: "text-status-stuck-text",
};

export function RunsTable({ handle }: { handle: string | null }) {
  const { t } = useTranslation();
  const { data = [] } = useQuery({
    queryKey: ["runs", { handle }],
    queryFn: () => getRuns(handle ?? undefined),
    refetchInterval: 5_000,
  });

  return (
    <Card title={handle ? t("runs.titleFor", { handle }) : t("runs.title")}>
      {data.length === 0 ? (
        <Empty>{t("runs.empty")}</Empty>
      ) : (
        <div className="max-h-96 overflow-auto">
          <table className="w-full">
            <thead>
              <tr className="border-b">
                <Th>{t("runs.start")}</Th>
                {!handle && <Th>{t("runs.agent")}</Th>}
                <Th>{t("runs.duration")}</Th>
                <Th>{t("runs.result")}</Th>
                <Th>{t("runs.session")}</Th>
                <Th>{t("runs.context")}</Th>
                <Th>{t("runs.tokens")}</Th>
                <Th>{t("runs.loop")}</Th>
                <Th>{t("runs.error")}</Th>
              </tr>
            </thead>
            <tbody>
              {data.map((r) => (
                <tr key={r.runId} className="border-b last:border-0">
                  <Td>{time(r.startedAt)}</Td>
                  {!handle && <Td>{r.handle}</Td>}
                  <Td>{r.endedAt ? duration(t, r.durationSeconds) : t("runs.running")}</Td>
                  <Td className={cn("font-medium", r.result && resultColor[r.result])}>{r.result ?? t("runs.running")}</Td>
                  <Td title={r.sessionId}>
                    {r.handStarted ? t("runs.hand") : r.freshSession ? t("runs.fresh") : t("runs.continued")}{" "}
                    <span className="font-mono text-muted-foreground">{shortId(r.sessionId)}</span>
                  </Td>
                  <Td>{tokens(r.contextTokens)}</Td>
                  <Td>
                    {tokens(r.tokensIn)} / {tokens(r.tokensOut)}
                  </Td>
                  <Td>{r.loopDetected ? "⚠" : ""}</Td>
                  <Td className="max-w-64 truncate text-status-stuck-text" title={r.error ?? undefined}>
                    {r.error}
                  </Td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </Card>
  );
}
