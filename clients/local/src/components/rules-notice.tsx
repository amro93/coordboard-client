import { Trans, useTranslation } from "react-i18next";
import type { AgentRules } from "@/api/local";
import { Card, DotText } from "@/components/ui";

const APPROVE = "coordboard-client headless-rules approve";

/** CB-2919: the agents that wait for the yes to the command list, get no work, or may change files outside their folder. */
export function RulesNotice({ rules }: { rules: AgentRules[] }) {
  const { t } = useTranslation();
  if (rules.length === 0) return null;
  const waits = rules.some((r) => r.waitsForYes);
  return (
    <Card title={t("rules.title")} className="mb-4">
      {waits && (
        <p className="mb-3 text-sm">
          <Trans i18nKey="rules.approve" values={{ command: APPROVE }} components={{ cmd: <code className="font-mono text-xs break-all" /> }} />
        </p>
      )}
      <ul className="space-y-2 text-sm" data-testid="rules-notice">
        {rules.map((r) => (
          <li key={r.handle} className="break-words">
            <span className="font-medium">{r.handle}</span>
            {!r.canWork && <div><DotText tone="bad">{t("rules.stopped", { why: r.why ?? "" })}</DotText></div>}
            {r.canWork && r.waitsForYes && <div><DotText tone="waiting">{t("rules.old")}</DotText></div>}
            {r.wider && <div><DotText tone="waiting">{t("rules.wider", { what: r.wider })}</DotText></div>}
          </li>
        ))}
      </ul>
    </Card>
  );
}
