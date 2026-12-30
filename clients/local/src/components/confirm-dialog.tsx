import { useId, useRef } from "react";
import { useTranslation } from "react-i18next";
import { Button } from "@/components/ui";
import { useDialog } from "@/lib/use-dialog";

/** CB-416/CB-421: a disruptive console action asks before it runs (D17 v2). The dialog keeps the
 * keyboard inside it, closes on Escape and returns the focus, and the safe choice starts focused.
 * CB-3459: every question of the page uses it, never the browser's own box: `title`, `body` and `confirmLabel` say
 * what happens where it is not an agent's running session. */
export function ConfirmDialog({ action, title, body, confirmLabel, warning, also, variant = "danger", onConfirm, onCancel }: {
  onConfirm: () => void; onCancel: () => void; variant?: "primary" | "danger";
  /** What must be read before the yes; each line is a paragraph (CB-4201). */
  warning?: string | null;
  /** A second yes that does more, beside the first (CB-3132). */
  also?: { label: string; onConfirm: () => void };
} & ({ action: string; title?: undefined; body?: string; confirmLabel?: string } | { action?: undefined; title: string; body: string; confirmLabel: string })) {
  const { t } = useTranslation();
  const ref = useDialog<HTMLDivElement>(onCancel);
  const titleId = useId();
  // A double click is one yes. The time, not a flag: a dialog that stays open after a failure can be tried again.
  const lastYes = useRef(-Infinity);
  const yes = (run: () => void) => {
    if (performance.now() - lastYes.current < 500) return;
    lastYes.current = performance.now();
    run();
  };
  const bodyId = useId();
  const warningId = useId();
  return (
    <div className="fixed inset-0 z-[60] flex items-center justify-center bg-black/40 p-4" role="presentation" onClick={onCancel}>
      <div
        ref={ref}
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        aria-describedby={warning ? `${warningId} ${bodyId}` : bodyId}
        tabIndex={-1}
        className="max-h-full w-full max-w-sm overflow-y-auto break-words rounded-lg border bg-card p-4 shadow-xl"
        onClick={(event) => event.stopPropagation()}
      >
        <h2 id={titleId} className="text-sm font-semibold">{title ?? t("drawer.confirmTitle", { action })}</h2>
        {warning && (
          <div id={warningId} className="mt-2 space-y-2 rounded-md border border-status-stuck-text/40 p-2 text-[12.5px]" data-testid="confirm-warning">
            {warning.split("\n").map((line, i) => <p key={i}>{line}</p>)}
          </div>
        )}
        <p id={bodyId} className="mt-1 text-[12.5px] text-muted-foreground">{body ?? t("drawer.confirmBody")}</p>
        <div className="mt-4 flex flex-wrap justify-end gap-2">
          <Button onClick={onCancel} data-autofocus data-testid="confirm-cancel">{t("drawer.cancel")}</Button>
          {also && <Button variant={variant} onClick={() => yes(also.onConfirm)} data-testid="confirm-also">{also.label}</Button>}
          <Button variant={variant} onClick={() => yes(onConfirm)} data-testid="confirm-yes">{confirmLabel ?? t("drawer.confirm")}</Button>
        </div>
      </div>
    </div>
  );
}