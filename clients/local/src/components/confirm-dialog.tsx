import { useId, useRef } from "react";
import { useTranslation } from "react-i18next";
import { Button } from "@/components/ui";
import { useDialog } from "@/lib/use-dialog";

/** CB-416/CB-421: a disruptive console action asks before it runs (D17 v2). The dialog keeps the
 * keyboard inside it, closes on Escape and returns the focus, and the safe choice starts focused.
 *
 * CB-3459: every question of the page is asked here, never in the browser's own box. A caller may give its own
 * title, text and the word on the button that does it (Update, Install, Remove ...); without them the dialog asks
 * "<action>?" as before. The action runs once, also after a double click. */
export function ConfirmDialog({
  action,
  title,
  body,
  confirmLabel,
  variant = "danger",
  onConfirm,
  onCancel,
}: {
  action: string;
  /** The question in the heading; default "<action>?". */
  title?: string;
  /** What happens, in a sentence or two; default: the console's text about a running session. */
  body?: string;
  /** The word on the button that does it; default "Yes, do it". */
  confirmLabel?: string;
  /** "danger" for what cannot be taken back, "primary" for the rest. */
  variant?: "danger" | "primary";
  onConfirm: () => void;
  onCancel: () => void;
}) {
  const { t } = useTranslation();
  const ref = useDialog<HTMLDivElement>(onCancel);
  const titleId = useId();
  const bodyId = useId();
  const confirmed = useRef(false);
  const confirmOnce = () => {
    if (confirmed.current) return;
    confirmed.current = true;
    onConfirm();
    // A caller that leaves the dialog open (the action failed) may be asked again a moment later.
    window.setTimeout(() => {
      confirmed.current = false;
    }, 600);
  };
  return (
    <div className="fixed inset-0 z-[60] flex items-center justify-center bg-black/40 p-4" role="presentation" onClick={onCancel}>
      <div
        ref={ref}
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        aria-describedby={bodyId}
        tabIndex={-1}
        className="max-h-full w-full max-w-sm overflow-y-auto rounded-lg border bg-card p-4 shadow-xl"
        onClick={(event) => event.stopPropagation()}
        data-testid="confirm-dialog"
      >
        <h2 id={titleId} className="break-words text-sm font-semibold">{title ?? t("drawer.confirmTitle", { action })}</h2>
        <p id={bodyId} className="mt-1 break-words text-[12.5px] text-muted-foreground">{body ?? t("drawer.confirmBody")}</p>
        <div className="mt-4 flex flex-wrap justify-end gap-2">
          <Button onClick={onCancel} data-autofocus data-testid="confirm-cancel">{t("drawer.cancel")}</Button>
          <Button variant={variant} onClick={confirmOnce} data-testid="confirm-yes">{confirmLabel ?? t("drawer.confirm")}</Button>
        </div>
      </div>
    </div>
  );
}
