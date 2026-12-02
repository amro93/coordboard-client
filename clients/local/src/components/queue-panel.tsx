import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { getQueue } from "@/api/local";
import { Card, Empty, Td, Th } from "@/components/ui";
import { time } from "@/lib/format";
import { cn } from "@/lib/cn";

export function QueuePanel({ handle }: { handle: string }) {
  const { t } = useTranslation();
  const { data = [] } = useQuery({ queryKey: ["queue", handle], queryFn: () => getQueue(handle), refetchInterval: 5_000 });

  return (
    <Card title={t("queue.title", { handle })}>
      {data.length === 0 ? (
        <Empty>{t("queue.empty")}</Empty>
      ) : (
        <div className="max-h-80 overflow-auto">
          <table className="w-full">
            <thead>
              <tr className="border-b">
                <Th>{t("queue.message")}</Th>
                <Th>{t("queue.from")}</Th>
                <Th>{t("queue.card")}</Th>
                <Th>{t("queue.state")}</Th>
                <Th>{t("queue.claimed")}</Th>
              </tr>
            </thead>
            <tbody>
              {data.map((m, i) => (
                <tr key={`${m.number}-${i}`} className="border-b last:border-0">
                  <Td>
                    <span className={cn("font-mono", m.priority === "high" && "font-semibold text-primary-text")}>#{m.number}</span> {m.title}
                  </Td>
                  <Td>{m.from ?? "—"}</Td>
                  <Td className="font-mono">{m.card ?? "—"}</Td>
                  <Td>{m.state}</Td>
                  <Td>{time(m.claimedAt)}</Td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      <p className="mt-2 text-xs text-muted-foreground">{t("queue.note")}</p>
    </Card>
  );
}
