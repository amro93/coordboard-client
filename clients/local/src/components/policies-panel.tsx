// CB-420: the Policies page: this machine's limits, each agent's app, model, roles and local switches, and the agent
// CLIs' self-check (CB-501). Read-only: the limits change in Settings (Devices page) or client.json.

import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { getPolicies } from "@/api/local";
import { Card, DotText, Dl, Empty, Td, Th } from "@/components/ui";
import { tokens } from "@/lib/format";

function Yes({ on }: { on: boolean }) {
  const { t } = useTranslation();
  return <span className={on ? "font-medium" : "text-muted-foreground"}>{on ? t("policies.yes") : t("policies.no")}</span>;
}

export function PoliciesPanel() {
  const { t } = useTranslation();
  const { data, isError, isPending } = useQuery({ queryKey: ["policies"], queryFn: getPolicies, refetchInterval: 15_000 });

  if (isError) return <Empty>{t("policies.error")}</Empty>;
  if (isPending || !data) return <Empty>{t("common.loading")}</Empty>;
  const { limits, agents, clis } = data;

  return (
    <div className="grid gap-4">
      <Card title={t("policies.limits")}>
        <Dl
          items={[
            [t("policies.contextLimit"), tokens(limits.contextLimitTokens)],
            [t("policies.maxRun"), t("policies.minutes", { count: limits.maxRunMinutes })],
            [t("policies.maxTasks"), limits.maxConcurrentTasks > 0 ? limits.maxConcurrentTasks : t("policies.noCap")],
            [
              t("policies.runSlots"),
              limits.runSlots.length === 0 ? t("policies.noCap") : limits.runSlots.map((s) => `${s.app}: ${s.slots}`).join(", "),
            ],
          ]}
        />
        <p className="mt-3 text-xs text-muted-foreground">{t("policies.limitsHint")}</p>
      </Card>

      <Card title={t("policies.agents")}>
        {agents.length === 0 ? (
          <Empty>{t("agents.empty")}</Empty>
        ) : (
          <div className="overflow-auto">
            <table className="w-full">
              <thead>
                <tr>
                  <Th>{t("agents.handle")}</Th>
                  <Th>{t("policies.app")}</Th>
                  <Th>{t("policies.model")}</Th>
                  <Th>{t("policies.roles")}</Th>
                  <Th>{t("policies.supervised")}</Th>
                  <Th>{t("policies.autoClaim")}</Th>
                  <Th>{t("policies.attachedOnly")}</Th>
                  <Th>{t("policies.cli")}</Th>
                  <Th>{t("policies.workDir")}</Th>
                </tr>
              </thead>
              <tbody>
                {agents.map((a) => (
                  <tr key={a.handle} className="border-t">
                    <Td className="font-semibold">{a.handle}</Td>
                    <Td>{a.app ?? "—"}</Td>
                    <Td>{a.model ?? "—"}</Td>
                    <Td>{a.roles.length ? a.roles.join(", ") : "—"}</Td>
                    <Td><Yes on={a.supervised} /></Td>
                    <Td><Yes on={a.autoClaim} /></Td>
                    <Td><Yes on={a.attachedOnly} /></Td>
                    <Td>
                      {a.cliAvailable == null ? "—" : (
                        <DotText tone={a.cliAvailable ? "ok" : "bad"}>{a.cliAvailable ? t("policies.cliReady") : t("policies.cliMissing")}</DotText>
                      )}
                    </Td>
                    <Td className="break-all font-mono">{a.workDir ?? "—"}</Td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </Card>

      <Card title={t("policies.clis")}>
        {clis.length === 0 ? (
          <Empty>{t("policies.clisNotChecked")}</Empty>
        ) : (
          <table className="w-full">
            <thead>
              <tr>
                <Th>{t("policies.cliName")}</Th>
                <Th>{t("policies.provider")}</Th>
                <Th>{t("policies.status")}</Th>
                <Th>{t("policies.version")}</Th>
                <Th>{t("policies.path")}</Th>
              </tr>
            </thead>
            <tbody>
              {clis.map((c) => (
                <tr key={c.name} className="border-t">
                  <Td className="font-semibold">{c.name}</Td>
                  <Td>{c.provider}</Td>
                  <Td>
                    <DotText tone={c.available ? "ok" : "bad"}>
                      {c.available ? t("policies.cliReady") : `${t("policies.cliDisabled")}${c.reason ? `: ${c.reason}` : ""}`}
                    </DotText>
                  </Td>
                  <Td>{c.version ?? "—"}</Td>
                  <Td className="break-all font-mono">{c.path ?? "—"}</Td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </Card>
    </div>
  );
}
