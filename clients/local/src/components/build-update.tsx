import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { getUpdateAvailable, startUpdate, type ClientUpdateOutcome, type ClientUpdateResult } from "@/api/local";
import { Button } from "@/components/ui";
import { ConfirmDialog } from "@/components/confirm-dialog";

/**
 * CB-728: the Devices page's update row. When the board offers a newer client build, one button installs it: the client
 * stops, the new build starts in a new window with the same agents on their conversations, and a build that does not
 * start rolls back. Shows the last update's outcome. Without a build on the board, the CB-584 "how to update" note stays.
 */
export function BuildUpdate({ lastUpdate }: { lastUpdate: ClientUpdateOutcome | null }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  // CB-3459: the page's own dialog asks, not the browser's confirm box.
  const [asking, setAsking] = useState(false);
  const available = useQuery({ queryKey: ["update-available"], queryFn: getUpdateAvailable, staleTime: 60_000 });
  const update = useMutation<ClientUpdateResult, Error>({
    mutationFn: startUpdate,
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ["update-available"] });
      queryClient.invalidateQueries({ queryKey: ["actions"] });
    },
  });

  const data = available.data;
  const last = lastUpdate ?? data?.lastUpdate ?? null;
  const result = update.data;
  const started = result?.outcome === "updating";
  const busy = update.isPending || started || data?.updating === true;

  return (
    <div className="grid gap-1.5" data-testid="build-update">
      {available.isLoading ? (
        <span className="text-muted-foreground">{t("build.updateChecking")}</span>
      ) : data?.updateAvailable && data.latest ? (
        <div className="flex flex-wrap items-center gap-2">
          <span>{t("build.updateAvailable", { version: data.latest.version })}</span>
          <Button
            onClick={() => setAsking(true)}
            disabled={busy}
            data-testid="build-update-button"
          >
            {busy ? t("build.updating") : t("build.updateButton")}
          </Button>
        </div>
      ) : data && data.latest && !data.updateAvailable ? (
        <span className="text-status-ok-text">{t("build.upToDate")}</span>
      ) : (
        <span>{t("build.updateHint")}</span>
      )}
      {data?.error && (
        <p className="text-[11.5px] text-muted-foreground" data-testid="build-update-feed-error">
          {t("build.updateFeedError", { message: data.error })}
        </p>
      )}
      {result && (
        <p
          className={result.outcome === "failed" || result.outcome === "busy" ? "text-[11.5px] text-status-stuck-text" : "text-[11.5px] text-status-ok-text"}
          role={result.outcome === "failed" || result.outcome === "busy" ? "alert" : "status"}
          data-testid="build-update-result"
        >
          {started ? t("build.updateStarted", { version: result.latest ?? "" }) : result.detail}
        </p>
      )}
      {update.error && (
        <p className="text-[11.5px] text-status-stuck-text" role="alert" data-testid="build-update-result">
          {t("common.error", { message: update.error.message })}
        </p>
      )}
      {last && (
        <p
          className={last.outcome === "updated" ? "text-[11.5px] text-muted-foreground" : "text-[11.5px] text-status-stuck-text"}
          data-testid="build-update-last"
        >
          {last.outcome === "updated"
            ? t("build.lastUpdated", { from: last.from, to: last.to, at: new Date(last.at).toLocaleString() })
            : t("build.lastRolledBack", { from: last.from, to: last.to, reason: last.reason ?? "", at: new Date(last.at).toLocaleString() })}
        </p>
      )}
      {asking && (
        <ConfirmDialog
          action={t("build.updateButton")}
          title={t("build.updateConfirmTitle")}
          body={t("build.updateConfirm", { version: data?.latest?.version ?? "" })}
          confirmLabel={t("build.updateButton")}
          variant="primary"
          onConfirm={() => {
            setAsking(false);
            update.mutate();
          }}
          onCancel={() => setAsking(false)}
        />
      )}
    </div>
  );
}
