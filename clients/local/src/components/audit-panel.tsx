// CB-420: the Audit page: every action taken in the console (or through the coordboard-client command line), with who,
// when, the target and the result, from the client's local action log (CB-416's, the one the agent drawer shows).
// Filters, a text search and a CSV export.

import { useState } from "react";
import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { auditExportUrl, getAudit } from "@/api/local";
import { Chips, ExportLink, SearchBox } from "@/components/filters";
import { Card, DotText, Empty, Td, Th } from "@/components/ui";
import { ago } from "@/lib/format";

export function AuditPanel() {
  const { t } = useTranslation();
  const [target, setTarget] = useState("all");
  const [result, setResult] = useState("all");
  const [q, setQ] = useState("");
  const filters = { target, result, q: q.trim() };
  const audit = useQuery({
    queryKey: ["audit", filters],
    queryFn: () => getAudit(filters),
    refetchInterval: 5_000,
    placeholderData: keepPreviousData,
  });
  const rows = audit.data ?? [];
  const all = { value: "all", label: t("log.filter.all") };

  return (
    <Card title={t("audit.title")} actions={<ExportLink href={auditExportUrl(filters)} label={t("audit.export")} />}>
      <div className="mb-3 grid gap-2">
        <Chips
          label={t("audit.filter.target")}
          value={target}
          onChange={setTarget}
          options={[all, { value: "agents", label: t("audit.target.agents") }, { value: "device", label: t("audit.target.device") }]}
        />
        <Chips
          label={t("audit.filter.result")}
          value={result}
          onChange={setResult}
          options={[all, { value: "ok", label: t("audit.result.ok") }, { value: "failed", label: t("audit.result.failed") }]}
        />
        <SearchBox label={t("audit.search")} value={q} onChange={setQ} />
      </div>
      {audit.isError ? (
        <Empty>{t("audit.error")}</Empty>
      ) : rows.length === 0 ? (
        <Empty>{audit.isPending ? t("common.loading") : t("audit.empty")}</Empty>
      ) : (
        <div className="max-h-[32rem] overflow-auto">
          <table className="w-full">
            <thead>
              <tr>
                <Th>{t("audit.when")}</Th>
                <Th>{t("audit.who")}</Th>
                <Th>{t("audit.action")}</Th>
                <Th>{t("audit.target")}</Th>
                <Th>{t("audit.result")}</Th>
                <Th>{t("audit.detail")}</Th>
              </tr>
            </thead>
            <tbody>
              {rows.map((r) => (
                <tr key={r.id} className="border-t">
                  <Td title={new Date(r.at).toLocaleString()}>{ago(t, r.at)}</Td>
                  <Td>{r.who ?? t("audit.console")}</Td>
                  <Td className="font-mono">{r.action}</Td>
                  <Td>{r.handle === "device" ? t("audit.target.device") : r.handle}</Td>
                  <Td className="font-medium">
                    <DotText tone={r.ok ? "ok" : "bad"}>{r.ok ? t("audit.result.ok") : t("audit.result.failed")}</DotText>
                  </Td>
                  <Td className="break-words text-muted-foreground">{r.result}</Td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </Card>
  );
}
