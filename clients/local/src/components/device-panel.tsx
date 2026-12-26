import { useState } from "react";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { enrollDevice, rotateKey, signIn, signOut, type DeviceState } from "@/api/local";
import { Button, Card, Dl } from "@/components/ui";
import { SettingsForm } from "@/components/settings-form";
import { ConfirmDialog } from "@/components/confirm-dialog";

export function DevicePanel({ device }: { device: DeviceState }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [editing, setEditing] = useState(false);
  // CB-3459: the page's own dialog asks, not the browser's confirm box.
  const [askRotate, setAskRotate] = useState(false);
  const refresh = () => queryClient.invalidateQueries({ queryKey: ["state"] });

  const signInMutation = useMutation({
    mutationFn: signIn,
    onSuccess: ({ authorizeUrl }) => {
      // The client also opens the system browser; this is the fallback when it could not.
      window.open(authorizeUrl, "_blank", "noopener");
    },
  });
  const signOutMutation = useMutation({ mutationFn: signOut, onSuccess: refresh });
  const enrollMutation = useMutation({ mutationFn: enrollDevice, onSuccess: refresh });
  const rotateMutation = useMutation({ mutationFn: rotateKey, onSuccess: refresh });
  const error = signInMutation.error ?? signOutMutation.error ?? enrollMutation.error ?? rotateMutation.error;

  return (
    <Card
      title={t("device.title")}
      actions={
        <>
          {device.signedIn ? (
            <Button onClick={() => signOutMutation.mutate()}>{t("device.signOut")}</Button>
          ) : (
            <Button variant="primary" onClick={() => signInMutation.mutate()} disabled={!device.server}>
              {t("device.signIn")}
            </Button>
          )}
          {device.status === "not enrolled" && device.signedIn && (
            <Button variant="primary" onClick={() => enrollMutation.mutate()}>
              {t("device.enroll")}
            </Button>
          )}
          {device.approvalUrl && device.status === "pending" && (
            <a className="inline-flex items-center rounded-md border px-2.5 py-1 text-xs font-medium hover:bg-muted" href={device.approvalUrl} target="_blank" rel="noreferrer">
              {t("device.approve")}
            </a>
          )}
          {device.status === "approved" && (
            <Button onClick={() => setAskRotate(true)} data-testid="device-rotate">
              {t("device.rotate")}
            </Button>
          )}
          <Button onClick={() => setEditing((e) => !e)}>{t("device.settings")}</Button>
        </>
      }
    >
      {editing ? (
        <SettingsForm onDone={() => setEditing(false)} />
      ) : (
        <Dl
          items={[
            [t("device.server"), device.server ?? t("common.none")],
            [t("device.tenant"), device.tenant ?? t("common.none")],
            [t("device.project"), device.project ?? t("common.none")],
            [t("device.name"), device.name],
            [t("device.status"), <span key="s" className="font-medium">{device.status}</span>],
            [t("device.fingerprint"), <code key="f" className="font-mono text-xs">{device.fingerprint ?? t("common.none")}</code>],
            [t("device.push"), device.push],
            [t("device.credentialStore"), device.credentialStore],
            [t("device.signedIn"), device.signedIn ? t("device.signedIn") : device.signInState === "Signed out" ? t("device.signedOutByBoard") : t("device.signedOut")],
          ]}
        />
      )}
      {device.status === "pending" && <p className="mt-3 text-sm text-status-waiting-text">{t("device.pendingHint")}</p>}
      {device.lastError && <p className="mt-3 whitespace-pre-line text-xs text-status-stuck-text">{device.lastError}</p>}
      {error && <p className="mt-3 whitespace-pre-line text-xs text-status-stuck-text">{t("common.error", { message: error.message })}</p>}
      {askRotate && (
        <ConfirmDialog
          action={t("device.rotate")}
          title={t("device.rotateConfirmTitle")}
          body={t("device.rotateConfirm")}
          confirmLabel={t("device.rotate")}
          onConfirm={() => {
            setAskRotate(false);
            rotateMutation.mutate();
          }}
          onCancel={() => setAskRotate(false)}
        />
      )}
    </Card>
  );
}
