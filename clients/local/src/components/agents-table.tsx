import { useMutation, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { agentAction, type Agent, type AgentAction } from "@/api/local";
import { Button, Card, Empty, StatusBadge, Td, Th } from "@/components/ui";
import { ago, tokens } from "@/lib/format";
import { cn } from "@/lib/cn";

export function AgentsTable({ agents, selected, onSelect }: { agents: Agent[]; selected: string | null; onSelect: (h: string) => void }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const action = useMutation({
    mutationFn: ({ handle, act }: { handle: string; act: AgentAction }) => agentAction(handle, act),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ["state"] }),
  });
  const run = (handle: string, act: AgentAction) => action.mutate({ handle, act });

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
                <Th>{t("agents.actions")}</Th>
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
                    <div className="font-medium">{a.handle}</div>
                    <div className="text-muted-foreground">{[a.app, a.model].filter(Boolean).join(" · ")}</div>
                  </Td>
                  <Td>
                    <StatusBadge status={a.status} detail={a.statusDetail} />
                  </Td>
                  <Td className="font-mono">{a.currentCard ?? t("common.none")}</Td>
                  <Td title={a.sessionId ?? undefined}>
                    {ago(t, a.sessionStartedAt)}
                    {a.forceFresh && <span className="ml-1 text-status-waiting">({t("agents.freshPending")})</span>}
                  </Td>
                  <Td>{ago(t, a.lastWakeAt)}</Td>
                  <Td>{a.restartsToday}</Td>
                  <Td>{tokens(a.lastContextTokens)}</Td>
                  <Td>
                    <div className="flex flex-wrap gap-1" onClick={(e) => e.stopPropagation()}>
                      {a.status === "paused" ? (
                        <Button onClick={() => run(a.handle, "resume")}>{t("agents.resume")}</Button>
                      ) : (
                        <Button onClick={() => run(a.handle, "pause")}>{t("agents.pause")}</Button>
                      )}
                      <Button onClick={() => run(a.handle, "wake")}>{t("agents.wake")}</Button>
                      <Button onClick={() => run(a.handle, "fresh")}>{t("agents.fresh")}</Button>
                      <Button
                        variant="danger"
                        onClick={() => {
                          if (window.confirm(t("agents.revokeConfirm", { handle: a.handle }))) run(a.handle, "revoke-token");
                        }}
                      >
                        {t("agents.revoke")}
                      </Button>
                    </div>
                  </Td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      {action.error && <p className="mt-2 text-xs text-status-stuck">{t("common.error", { message: action.error.message })}</p>}
    </Card>
  );
}
