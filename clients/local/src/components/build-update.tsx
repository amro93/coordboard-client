import { useEffect, useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { getUpdateAvailable, startUpdate, type ClientUpdateAvailability, type ClientUpdateOutcome, type ClientUpdateResult } from "@/api/local";
import { ConfirmDialog } from "@/components/confirm-dialog";
import { Button } from "@/components/ui";

/** The client gives a new build 90 seconds, then the old one comes back: after this the person should look. */
const SLOW_AFTER_MS = 120_000;

/**
 * CB-728: the Devices page's update row. When the board offers a newer client build, one button installs it: the client
 * stops, the new build starts in a new window with the same agents on their conversations, and a build that does not
 * start rolls back. Shows the last update's outcome. Without a build on the board, the CB-584 "how to update" note stays.
 * CB-2707: `version` and `lastUpdate` come with the page's state, which is asked again every few seconds, so they are the
 * first to say that the client is back: then the press is over and the page shows how it ended, without a reload.
 */
export function BuildUpdate({ version, lastUpdate }: { version: string | null; lastUpdate: ClientUpdateOutcome | null }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const available = useQuery({
    queryKey: ["update-available"],
    queryFn: getUpdateAvailable,
    staleTime: 60_000,
    // Whoever comes back to the page sees what the client does now, not an answer from before the press.
    refetchOnMount: "always",
    // Started in another window or before a change of page: ask until it is over.
    refetchInterval: (query) => (query.state.data?.updating ? 5_000 : false),
  });
  const update = useMutation<ClientUpdateResult, Error>({
    mutationFn: startUpdate,
    // The press is kept with the answer about the build, so it is still known after a change of page; the client's next
    // answer decides.
    onMutate: async () => {
      await queryClient.cancelQueries({ queryKey: ["update-available"] });
      queryClient.setQueryData<ClientUpdateAvailability>(["update-available"], (known) => known && { ...known, updating: true });
    },
    onSettled: () => {
      queryClient.invalidateQueries({ queryKey: ["update-available"] });
      queryClient.invalidateQueries({ queryKey: ["actions"] });
    },
  });
  const [asking, setAsking] = useState(false);
  const [slow, setSlow] = useState(false);
  // What the page knew when Update was pressed; null while no update of this page is under way.
  const [pressed, setPressed] = useState<{ version: string | null; lastAt: string | null } | null>(null);
  // An update that ended while this page was open: the outcome after `lastAt` is its result, not an old note.
  const [ended, setEnded] = useState<{ lastAt: string | null } | null>(null);

  const data = available.data;
  const last = lastUpdate ?? data?.lastUpdate ?? null;
  const result = update.data;
  const started = result?.outcome === "updating";
  // Also without an answer to the press: the client may stop before the answer is out.
  const back = pressed !== null && ((last !== null && last.at !== pressed.lastAt) || version !== pressed.version);
  const running = update.isPending || started || (data?.updating === true && version !== data.latest?.version);

  // Loading the build may take its time; the restart may not.
  const restarting = running && !update.isPending;

  const { reset } = update;
  useEffect(() => {
    if (!back) return;
    setPressed(null);
    setEnded({ lastAt: pressed.lastAt });
    reset();
    queryClient.invalidateQueries({ queryKey: ["update-available"] });
  }, [back, pressed, reset, queryClient]);

  useEffect(() => {
    setSlow(false);
    if (!restarting) return;
    const timer = setTimeout(() => setSlow(true), SLOW_AFTER_MS);
    return () => clearTimeout(timer);
  }, [restarting]);

  const offered = data?.updateAvailable && data.latest && data.latest.version !== version ? data.latest : null;
  // A question whose offer is gone, or that another window has answered, is closed: it must not come back by itself.
  const askable = offered !== null && !running;
  useEffect(() => {
    if (!askable) setAsking(false);
  }, [askable]);
  const news = ended !== null && last !== null && last.at !== ended.lastAt;
  const justUpdated = news && last.outcome === "updated";

  return (
    <div className="grid gap-1.5" data-testid="build-update">
      {running ? (
        <p role="status" data-testid="build-update-progress">
          {update.isPending ? t("build.updateLoading") : t("build.updateStarted", { version: result?.latest ?? data?.latest?.version ?? "" })}
        </p>
      ) : available.isLoading ? (
        <span className="text-muted-foreground">{t("build.updateChecking")}</span>
      ) : offered ? (
        <div className="flex flex-wrap items-center gap-2">
          <span>{t("build.updateAvailable", { version: offered.version })}</span>
          {offered.notes?.startsWith("https://") && (
            <a className="underline" href={offered.notes} target="_blank" rel="noreferrer" data-testid="build-update-notes">
              {t("build.whatIsNew")}
            </a>
          )}
          <Button hint={t("hint.update")} onClick={() => setAsking(true)} data-testid="build-update-button">{t("build.updateButton")}</Button>
        </div>
      ) : justUpdated ? null : data?.latest ? (
        <span className="text-status-ok-text">{t("build.upToDate")}</span>
      ) : (
        <span>{t("build.updateHint")}</span>
      )}
      {asking && offered && !running && (
        <ConfirmDialog
          title={t("build.updateConfirmTitle", { version: offered.version })}
          body={t("build.updateConfirm")}
          warning={offered.warning}
          confirmLabel={t("build.updateButton")}
          variant="primary"
          onConfirm={() => {
            setAsking(false);
            setEnded(null);
            setPressed({ version, lastAt: last?.at ?? null });
            update.mutate();
          }}
          onCancel={() => setAsking(false)}
        />
      )}
      {restarting && slow && (
        <p className="text-[11.5px] text-status-stuck-text" role="alert" data-testid="build-update-slow">
          {t("build.updateSlow")} <code className="font-mono">coordboard-client</code>
        </p>
      )}
      {!running && data?.error && (
        <p className="text-[11.5px] text-muted-foreground" data-testid="build-update-feed-error">
          {t("build.updateFeedError", { message: data.error })}
        </p>
      )}
      {result && !started && (
        <p
          className={result.outcome === "failed" || result.outcome === "busy" ? "text-[11.5px] text-status-stuck-text" : "text-[11.5px] text-status-ok-text"}
          role={result.outcome === "failed" || result.outcome === "busy" ? "alert" : "status"}
          data-testid="build-update-result"
        >
          {result.detail}
        </p>
      )}
      {update.error && (
        <p className="text-[11.5px] text-status-stuck-text" role="alert" data-testid="build-update-result">
          {t("common.error", { message: update.error.message })}
        </p>
      )}
      {!running && last && (
        <p
          className={justUpdated ? "text-status-ok-text" : last.outcome === "updated" ? "text-[11.5px] text-muted-foreground" : "text-[11.5px] text-status-stuck-text"}
          role={news ? "status" : undefined}
          data-testid="build-update-last"
        >
          {justUpdated
            ? t("build.updateDone", { version: last.to, at: new Date(last.at).toLocaleString() })
            : last.outcome === "updated"
              ? t("build.lastUpdated", { from: last.from, to: last.to, at: new Date(last.at).toLocaleString() })
              : t("build.lastRolledBack", { from: last.from, to: last.to, reason: last.reason ?? "", at: new Date(last.at).toLocaleString() })}
        </p>
      )}
    </div>
  );
}
