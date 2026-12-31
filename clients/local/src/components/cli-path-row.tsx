import { useState } from "react";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { clearCliPath, installCli, recheckClis, setCliPath, type CliInstallResult, type CliStatus } from "@/api/local";
import { ConfirmDialog } from "@/components/confirm-dialog";
import { Button } from "@/components/ui";

/** CB-3177: for an app that was installed or changed by hand while the client runs. */
export function RecheckClis() {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const recheck = useMutation({
    mutationFn: recheckClis,
    onSettled: () => queryClient.invalidateQueries({ queryKey: ["state"] }),
  });
  return (
    <>
      <Button hint={t("hint.cliRecheck")} onClick={() => recheck.mutate()} disabled={recheck.isPending} data-testid="cli-recheck">
        {t(recheck.isPending ? "build.rechecking" : "build.recheck")}
      </Button>
      {recheck.error && <p className="w-full text-[11.5px] text-status-stuck-text [overflow-wrap:anywhere]" role="alert">{(recheck.error as Error).message}</p>}
    </>
  );
}

/** CB-655: one agent CLI in the Devices and builds card: its self-check and a path setting validated by --version. */
export function CliPathRow({ cli }: { cli: CliStatus }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [path, setPath] = useState(cli.path ?? "");
  const [error, setError] = useState<string | null>(null);
  const [install, setInstall] = useState<CliInstallResult | null>(null);
  const [asking, setAsking] = useState(false);

  const invalidate = () => {
    queryClient.invalidateQueries({ queryKey: ["state"] });
    queryClient.invalidateQueries({ queryKey: ["actions"] });
  };
  const save = useMutation({
    mutationFn: () => setCliPath(cli.name, path),
    onSuccess: () => {
      setError(null);
      invalidate();
    },
    onError: (e) => setError((e as Error).message),
  });
  const choose = useMutation({
    mutationFn: (path: string) => setCliPath(cli.name, path),
    onSuccess: () => { setError(null); invalidate(); },
    onError: (e) => setError((e as Error).message),
  });
  const clear = useMutation({
    mutationFn: () => clearCliPath(cli.name),
    onSuccess: () => {
      setError(null);
      setPath("");
      invalidate();
    },
    onError: (e) => setError((e as Error).message),
  });
  const installMutation = useMutation({
    mutationFn: () => installCli(cli.name),
    onSuccess: (result) => {
      setError(null);
      setInstall(result);
      invalidate();
    },
    onError: (e) => {
      setInstall(null);
      setError((e as Error).message);
    },
  });

  return (
    // CB-2981: paths and versions stand in most of the texts here; each may break anywhere, or it widens the page.
    <li className="space-y-1.5 rounded-md border px-3 py-2 [overflow-wrap:anywhere]">
      <div className="flex flex-wrap items-center gap-2">
        <span className="font-medium">{cli.name}</span>
        <span className="text-xs text-muted-foreground">{cli.provider}</span>
        <code className="font-mono text-xs">{cli.version ?? "?"}</code>
        <span className={cli.available ? "text-status-ok-text" : "text-status-stuck-text"}>
          {cli.available
            ? t("build.found")
            : cli.path
              ? t("build.foundNotReady", { reason: cli.reason ?? t("build.candidateFailed") })
              : cli.candidates?.length
                ? t("build.foundNotReady", { reason: t("build.candidateFailed") })
                : t("build.missing")}
        </span>
        {cli.upgradeAvailable && cli.pinnedVersion && (
          <span className="text-xs text-status-waiting-text" data-testid={`cli-pinned-${cli.name}`}>
            {t("build.pinnedVersion", { version: cli.pinnedVersion })}
          </span>
        )}
        {cli.source && <span className="text-xs text-muted-foreground">{t("build.source", { source: cli.source })}</span>}
      </div>
      <div className="flex flex-wrap items-center gap-1.5">
        <input
          aria-label={t("build.path", { cli: cli.name })}
          value={path}
          onChange={(event) => setPath(event.target.value)}
          placeholder={cli.path ?? t("build.pathHint")}
          className="min-w-0 flex-[1_1_16rem] rounded-md border bg-background px-2 py-1 font-mono text-[12px]"
          data-testid={`cli-path-${cli.name}`}
        />
        <Button hint={t("hint.cliSave")} onClick={() => save.mutate()} disabled={save.isPending} data-testid={`cli-save-${cli.name}`}>
          {t("build.checkAndSave")}
        </Button>
        {cli.path && (
          <Button hint={t("hint.cliClear")} onClick={() => clear.mutate()} disabled={clear.isPending} data-testid={`cli-clear-${cli.name}`}>
            {t("build.clear")}
          </Button>
        )}
        {(!cli.available || cli.upgradeAvailable) && (
          <Button
            hint={cli.upgradeAvailable ? t("hint.upgrade") : t("hint.install")}
            onClick={() => setAsking(true)}
            disabled={installMutation.isPending}
            data-testid={cli.upgradeAvailable ? `cli-upgrade-${cli.name}` : `cli-install-${cli.name}`}
          >
            {installMutation.isPending ? t("build.installing") : cli.upgradeAvailable ? t("build.upgrade") : t("build.install")}
          </Button>
        )}
      </div>
      {asking && (
        <ConfirmDialog
          title={cli.upgradeAvailable
            ? t("build.upgradeConfirmTitle", { cli: cli.name, version: cli.pinnedVersion ?? "" })
            : t("build.installConfirmTitle", { cli: cli.name })}
          body={cli.upgradeAvailable ? t("build.upgradeConfirm") : t("build.installConfirm")}
          confirmLabel={cli.upgradeAvailable ? t("build.upgrade") : t("build.install")}
          variant="primary"
          onConfirm={() => {
            setAsking(false);
            installMutation.mutate();
          }}
          onCancel={() => setAsking(false)}
        />
      )}
      {cli.candidates && cli.candidates.length > 0 && (
        <ul className="space-y-1 border-t pt-1.5" data-testid={`cli-candidates-${cli.name}`}>
          {cli.candidates.map((candidate) => (
            <li key={candidate.path} className="flex flex-wrap items-center gap-2 text-[11.5px]">
              <code className="min-w-0 flex-[1_1_16rem] break-all font-mono">{candidate.path}</code>
              <span className="text-muted-foreground">{candidate.version ?? "?"}</span>
              <span className="text-muted-foreground">{candidate.source}</span>
              {candidate.inUse ? (
                <span className="text-status-ok-text">{t("build.inUse")}</span>
              ) : candidate.runs ? (
                <Button hint={t("hint.cliUse")} onClick={() => choose.mutate(candidate.path)} disabled={choose.isPending} data-testid={`cli-use-${cli.name}-${candidate.source}`}>
                  {t("build.use")}
                </Button>
              ) : (
                <span className="text-status-stuck-text">{t("build.candidateFailed")}</span>
              )}
            </li>
          ))}
        </ul>
      )}
      {error && <p className="text-[11.5px] text-status-stuck-text" role="alert">{error}</p>}
      {install && (
        <div className="text-[11.5px]" role={install.ok ? "status" : "alert"}>
          <p className={install.ok ? "text-status-ok-text" : "text-status-stuck-text"} data-testid={`cli-install-result-${cli.name}`}>{install.detail}</p>
          {install.signIn && <p className="text-muted-foreground">{install.signIn}</p>}
        </div>
      )}
    </li>
  );
}