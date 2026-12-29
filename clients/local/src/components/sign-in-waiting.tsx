import { useEffect } from "react";
import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { getSignIn, type SignInProgress } from "@/api/local";
import { Button } from "@/components/ui";

/** CB-3675: what to do while a sign-in waits for the person: press on the board's page, or approve the code. */
export function SignInWaiting({ started, onUse, onEnd }: { started: SignInProgress; onUse: (code: boolean) => void; onEnd: () => void }) {
  const { t } = useTranslation();
  const { data, error } = useQuery({
    queryKey: ["sign-in", started.id],
    queryFn: () => getSignIn(started.id),
    initialData: started,
    retry: false,
    refetchInterval: (query) => (query.state.data?.state === "waiting" && !query.state.error ? 1000 : false),
  });
  const ended = data.state !== "waiting";
  useEffect(() => {
    if (ended) onEnd();
    // Only when it ends: onEnd is new on every render of the panel.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [ended]);

  if (data.state === "connected") return null;
  const failed = data.state === "failed" || !!error;
  const reason = data.lines.findLast((line) => line.error)?.text ?? error?.message;
  const byCode = data.way === "code";
  return (
    <div className="mb-3 space-y-2 rounded-md border p-3 text-sm" role="status" data-testid="sign-in-waiting">
      {failed ? (
        <p className="text-status-stuck-text">{reason}</p>
      ) : byCode ? (
        <>
          <p>{t("signIn.code")}</p>
          <p className="font-mono text-lg font-semibold tracking-widest" data-testid="sign-in-code">{data.userCode}</p>
        </>
      ) : (
        <p>{t("signIn.browser")}</p>
      )}
      <div className="flex flex-wrap items-center gap-2">
        {!failed && (
          <a className="underline" href={(byCode ? data.verificationUri : data.authorizeUrl) ?? undefined} target="_blank" rel="noreferrer">
            {t("signIn.open")}
          </a>
        )}
        {failed && <Button hint={t(byCode ? "hint.newCode" : "hint.signInAgain")} onClick={() => onUse(byCode)}>{t(byCode ? "signIn.newCode" : "signIn.again")}</Button>}
        <Button hint={t(byCode ? "hint.useBrowser" : "hint.useCode")} onClick={() => onUse(!byCode)}>{t(byCode ? "signIn.useBrowser" : "signIn.useCode")}</Button>
      </div>
    </div>
  );
}
