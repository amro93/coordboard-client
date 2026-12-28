import { useEffect, useState } from "react";
import { useMutation } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { restartClient } from "@/api/local";
import { ConfirmDialog } from "@/components/confirm-dialog";
import { Button } from "@/components/ui";

/** Where the page lives once the client listens on `port`: same path and place on the page. */
export function addressOnPort(port: number, from: Location = window.location): string {
  return `${from.protocol}//${from.hostname}:${port}${from.pathname}${from.search}${from.hash}`;
}

/**
 * CB-3462: the port in client.json is another one than the client listens on. The client takes it at its next start;
 * until then this page and the open sessions go on working on the old one. The button restarts the client, and the
 * page moves to the new port as soon as the client answers there.
 */
export function PortPending({ port, savedPort }: { port: number; savedPort: number }) {
  const { t } = useTranslation();
  const [asking, setAsking] = useState(false);
  const [moving, setMoving] = useState(false);
  const restart = useMutation({
    mutationFn: () => restartClient(),
    onSuccess: () => setMoving(true),
  });

  useEffect(() => {
    if (!moving) return;
    const target = addressOnPort(savedPort);
    let stopped = false;
    const look = async () => {
      try {
        // Another origin: the answer can't be read, but a client that answers at all is up.
        await fetch(`${window.location.protocol}//${window.location.hostname}:${savedPort}/`, { mode: "no-cors", cache: "no-store" });
        if (!stopped) window.location.assign(target);
      } catch {
        // Not listening yet.
      }
    };
    const timer = window.setInterval(look, 2000);
    return () => {
      stopped = true;
      window.clearInterval(timer);
    };
  }, [moving, savedPort]);

  return (
    <div className="mt-1 grid gap-1.5 text-xs" data-testid="port-pending" role="status">
      <p className="text-status-waiting-text">{t("build.portNextStart", { port: savedPort, now: port })}</p>
      {moving ? (
        <p className="text-muted-foreground" data-testid="port-moving">
          {t("build.portMoving", { port: savedPort })}{" "}
          <a className="underline" href={addressOnPort(savedPort)}>{addressOnPort(savedPort)}</a>
        </p>
      ) : (
        <div>
          <Button hint={t("hint.portRestart")} onClick={() => setAsking(true)} disabled={restart.isPending} data-testid="port-restart">
            {t("build.portRestart")}
          </Button>
        </div>
      )}
      {restart.error && <p className="text-status-stuck-text">{t("common.error", { message: restart.error.message })}</p>}
      {asking && (
        <ConfirmDialog
          title={t("build.portRestartConfirmTitle", { port: savedPort })}
          body={t("build.portRestartConfirm", { port: savedPort })}
          confirmLabel={t("build.portRestart")}
          variant="primary"
          onCancel={() => setAsking(false)}
          onConfirm={() => {
            setAsking(false);
            restart.mutate();
          }}
        />
      )}
    </div>
  );
}
