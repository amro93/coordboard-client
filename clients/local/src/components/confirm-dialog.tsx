import { useTranslation } from "react-i18next";
import { Button } from "@/components/ui";

/** CB-416: a disruptive console action asks before it runs (D17 v2). */
export function ConfirmDialog({ action, onConfirm, onCancel }: { action: string; onConfirm: () => void; onCancel: () => void }) {
  const { t } = useTranslation();
  return (
    <div className="fixed inset-0 z-[60] flex items-center justify-center bg-black/40 p-4" role="presentation" onClick={onCancel}>
      <div
        role="dialog"
        aria-modal="true"
        aria-labelledby="confirm-title"
        className="w-full max-w-sm rounded-lg border bg-card p-4 shadow-xl"
        onClick={(e) => e.stopPropagation()}
      >
        <h2 id="confirm-title" className="text-sm font-semibold">{t("drawer.confirmTitle", { action })}</h2>
        <p className="mt-1 text-[12.5px] text-muted-foreground">{t("drawer.confirmBody")}</p>
        <div className="mt-4 flex justify-end gap-2">
          <Button onClick={onCancel} data-testid="confirm-cancel">{t("drawer.cancel")}</Button>
          <Button variant="danger" onClick={onConfirm} data-testid="confirm-yes" autoFocus>{t("drawer.confirm")}</Button>
        </div>
      </div>
    </div>
  );
}