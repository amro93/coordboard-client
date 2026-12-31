import { useId } from "react";
import { useTranslation } from "react-i18next";
import { Button } from "@/components/ui";
import { useDialog } from "@/lib/use-dialog";

/**
 * CB-3615: before a Claude Code agent starts: with permission checks, or in bypass mode? This page knows the computer, not the
 * person in front of it, so it takes "with checks" itself and opens the board for bypass, where the person confirms it.
 */
export function StartModeDialog({ handle, last, boardUrl, asRoot, onChecks, onClose }: {
  handle: string; last: "checks" | "bypass" | "auto"; boardUrl: string | null; asRoot: boolean; onChecks: () => void; onClose: () => void;
}) {
  const { t } = useTranslation();
  const ref = useDialog<HTMLDivElement>(onClose);
  const id = useId();
  return (
    <div className="fixed inset-0 z-[60] flex items-center justify-center bg-black/40 p-4" role="presentation" onClick={onClose}>
      <div
        ref={ref}
        role="dialog"
        aria-modal="true"
        aria-labelledby={id}
        tabIndex={-1}
        data-testid="start-mode"
        className="max-h-full w-full max-w-md overflow-y-auto break-words rounded-lg border bg-card p-4 shadow-xl"
        onClick={(event) => event.stopPropagation()}
      >
        <h2 id={id} className="text-sm font-semibold">{t("startMode.title", { handle })}</h2>
        <p className="mt-1 text-[12.5px] text-muted-foreground">{t(last === "bypass" ? "startMode.lastBypass" : last === "auto" ? "startMode.lastAuto" : "startMode.lastChecks")}</p>
        <p className="mt-3 text-[12.5px]">{t("startMode.checksHint")}</p>
        <p className="mt-2 text-[12.5px]">{t(asRoot ? "startMode.asRoot" : "startMode.bypassHint")}</p>
        <div className="mt-4 flex flex-wrap justify-end gap-2">
          <Button onClick={onClose} data-testid="start-mode-cancel">{t("drawer.cancel")}</Button>
          {asRoot && <Button disabled hint={t("startMode.asRoot")} disabledHint={t("startMode.asRoot")} data-testid="start-mode-bypass">{t("startMode.bypassName")}</Button>}
          {boardUrl && !asRoot && (
            <a
              href={`${boardUrl}/team/${encodeURIComponent(handle)}`}
              target="_blank"
              rel="noreferrer"
              onClick={onClose}
              data-testid="start-mode-bypass"
              className="inline-flex items-center rounded-md border px-2.5 py-1 text-[12.5px] font-medium hover:bg-accent"
            >
              {t("startMode.bypass")}
            </a>
          )}
          <Button hint={t("hint.startChecks")} variant="primary" onClick={onChecks} data-autofocus data-testid="start-mode-checks">{t("startMode.checks")}</Button>
        </div>
      </div>
    </div>
  );
}
