import { useState } from "react";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { enrollDevice, rotateKey, signIn, signOut, type DeviceState } from "@/api/local";
import { SignInWaiting } from "@/components/sign-in-waiting";
import { ConfirmDialog } from "@/components/confirm-dialog";
import { Button, Card, Dl } from "@/components/ui";
import { SettingsForm } from "@/components/settings-form";

export function DevicePanel({ device }: { device: DeviceState }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [editing, setEditing] = useState(false);
  const [rotating, setRotating] = useState(false);
  const refresh = () => queryClient.invalidateQueries({ queryKey: ["state"] });

  const signInMutation = useMutation({
    mutationFn: signIn,
    onSuccess: ({ authorizeUrl, opened }) => {
      // The client opens the browser itself; this is for a computer where it can't.
      if (authorizeUrl && !opened) window.open(authorizeUrl, "_blank", "noopener");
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
            <Button hint={t("hint.signOut")} onClick={() => signOutMutation.mutate()}>{t("device.signOut")}</Button>
          ) : (
            <Button hint={t("hint.signIn")} disabledHint={t("hint.noServer")} variant="primary" onClick={() => signInMutation.mutate(false)} disabled={!device.server}>
              {t("device.signIn")}
            </Button>
          )}
          {device.status === "not enrolled" && device.signedIn && (
            <Button hint={t("hint.enroll")} variant="primary" onClick={() => enrollMutation.mutate()}>
              {t("device.enroll")}
            </Button>
          )}
          {device.approvalUrl && device.status === "pending" && (
            <a className="inline-flex items-center rounded-md border px-2.5 py-1 text-xs font-medium hover:bg-muted" href={device.approvalUrl} target="_blank" rel="noreferrer">
              {t("device.approve")}
            </a>
          )}
          {device.status === "approved" && (
            <Button hint={t("hint.rotate")} onClick={() => setRotating(true)}>{t("device.rotate")}</Button>
          )}
          <Button hint={t("hint.settings")} onClick={() => setEditing((e) => !e)}>{t("device.settings")}</Button>
        </>
      }
    >
      {rotating && (
        <ConfirmDialog
          title={t("device.rotateConfirmTitle")}
          body={t("device.rotateConfirm")}
          confirmLabel={t("device.rotate")}
          onConfirm={() => {
            setRotating(false);
            rotateMutation.mutate();
          }}
          onCancel={() => setRotating(false)}
        />
      )}
      {signInMutation.data && !device.signedIn && (
        <SignInWaiting key={signInMutation.data.id} started={signInMutation.data} onUse={(code) => signInMutation.mutate(code)} onEnd={refresh} />
      )}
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
    </Card>
  );
}
