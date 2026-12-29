import { useTranslation } from "react-i18next";
import type { Agent } from "@/api/local";
import { Card, Empty, StatusBadge, Td, Th } from "@/components/ui";
import { ago, tokens } from "@/lib/format";
import { cn } from "@/lib/cn";
import { HintButton } from "@/components/tooltip";

export function AgentsTable({ agents, selected, onSelect }: { agents: Agent[]; selected: string | null; onSelect: (h: string) => void }) {
  const { t } = useTranslation();

  return (
    <Card title={t("agents.title")}>
      {agents.length === 0 ? (
        <Empty>{t("agents.empty")}</Empty>
      ) : (
        <div className="overflow-x-auto">
          <table className="w-full">
            <thead>
              <tr className="border-b">
                <Th>{t("agents.handle")}</Th>
                <Th>{t("agents.status")}</Th>
                <Th>{t("agents.card")}</Th>
                <Th>{t("agents.session")}</Th>
                <Th>{t("agents.lastWake")}</Th>
                <Th>{t("agents.restarts")}</Th>
                <Th>{t("agents.context")}</Th>
              </tr>
            </thead>
            <tbody>
              {agents.map((a) => (
                <tr
                  key={a.handle}
                  className={cn("cursor-pointer border-b last:border-0 hover:bg-muted/50", selected === a.handle && "bg-muted")}
                  onClick={() => onSelect(a.handle)}
                >
                  <Td>
                    <HintButton
                      hint={t("hint.openAgent")}
                      type="button"
                      aria-expanded={selected === a.handle}
                      aria-controls={selected === a.handle ? "agent-drawer" : undefined}
                      onClick={(event) => {
                        event.stopPropagation();
                        onSelect(a.handle);
                      }}
                      className="rounded-sm text-left font-medium underline-offset-2 hover:underline focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary"
                    >
                      {a.handle}
                    </HintButton>
                    <div className="text-muted-foreground">{[a.app, a.model].filter(Boolean).join(" · ")}</div>
                  </Td>
                  <Td>
                    <StatusBadge status={a.status} detail={a.statusDetail} />
                  </Td>
                  <Td className="font-mono">{a.currentCard ?? t("common.none")}</Td>
                  <Td title={a.sessionId ?? undefined}>
                    {ago(t, a.sessionStartedAt)}
                    {a.forceFresh && <span className="ml-1 text-status-waiting-text">({t("agents.freshPending")})</span>}
                  </Td>
                  <Td>{ago(t, a.lastWakeAt)}</Td>
                  <Td>{a.restartsToday}</Td>
                  <Td>{tokens(a.lastContextTokens)}</Td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </Card>
  );
}
