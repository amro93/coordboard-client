import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { getHttpAddress, saveHttpAddress } from "@/api/local";
import { ago } from "@/lib/format";

/** CB-3350: the old per-agent HTTP address: this computer's switch, saved at once, and which agents still call it. */
export function HttpAddressSetting() {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const { data } = useQuery({ queryKey: ["http-address"], queryFn: getHttpAddress, retry: false });
  // What was just chosen, shown at once and until the client's own answer is read again.
  const [chosen, setChosen] = useState<boolean | null>(null);
  const save = useMutation({
    mutationFn: (on: boolean) => saveHttpAddress(on),
    onSettled: async () => {
      await queryClient.invalidateQueries({ queryKey: ["http-address"] });
      setChosen(null);
    },
  });
  if (!data || typeof data.on !== "boolean") return null; // an older client

  return (
    <section className="mt-4 grid gap-2 border-t pt-3 text-xs" data-testid="http-address">
      <label className="flex items-start gap-2">
        <input
          type="checkbox"
          className="mt-0.5"
          checked={chosen ?? data.on}
          disabled={save.isPending}
          onChange={(e) => {
            setChosen(e.target.checked);
            save.mutate(e.target.checked);
          }}
        />
        {t("httpAddress.label")}
      </label>
      <p className="text-muted-foreground">{t("httpAddress.hint")}</p>
      {!data.allowed && <p className="text-status-waiting-text">{t("httpAddress.workspaceOff")}</p>}
      {data.agents.length === 0 ? (
        <p className="text-muted-foreground">{t("httpAddress.nobody")}</p>
      ) : (
        <ul className="grid gap-1">
          {data.agents.map((a) => (
            <li key={a.handle} title={new Date(a.lastSeen).toLocaleString()}>
              {t("httpAddress.agent", { handle: a.handle, calls: a.calls.toLocaleString(), first: new Date(a.firstSeen).toLocaleDateString(), last: ago(t, a.lastSeen) })}
            </li>
          ))}
        </ul>
      )}
      {save.error && <p className="text-status-stuck-text">{t("common.error", { message: save.error.message })}</p>}
    </section>
  );
}
