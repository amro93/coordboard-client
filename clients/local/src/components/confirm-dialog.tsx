import { useId } from "react";
import { useTranslation } from "react-i18next";
import { Button } from "@/components/ui";
import { useDialog } from "@/lib/use-dialog";

/** CB-416/CB-421: a disruptive console action asks before it runs (D17 v2). The dialog keeps the
 * keyboard inside it, closes on Escape and returns the focus, and the safe choice starts focused. */
export function ConfirmDialog({ action, onConfirm, onCancel }: { action: string; onConfirm: () => void; onCancel: () => void }) {
  const { t } = useTranslation();
  const ref = useDialog<HTMLDivElement>(onCancel);
  const titleId = useId();
  const bodyId = useId();
  return (
    <div className="fixed inset-0 z-[60] flex items-center justify-center bg-black/40 p-4" role="presentation" onClick={onCancel}>
      <div
        ref={ref}
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        aria-describedby={bodyId}
        tabIndex={-1}
        className="w-full max-w-sm rounded-lg border bg-card p-4 shadow-xl"
        onClick={(event) => event.stopPropagation()}
      >
        <h2 id={titleId} className="text-sm font-semibold">{t("drawer.confirmTitle", { action })}</h2>
        <p id={bodyId} className="mt-1 text-[12.5px] text-muted-foreground">{t("drawer.confirmBody")}</p>
        <div className="mt-4 flex justify-end gap-2">
          <Button onClick={onCancel} data-autofocus data-testid="confirm-cancel">{t("drawer.cancel")}</Button>
          <Button variant="danger" onClick={onConfirm} data-testid="confirm-yes">{t("drawer.confirm")}</Button>
        </div>
      </div>
    </div>
  );
}