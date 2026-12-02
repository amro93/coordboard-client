// CB-421: the console's command palette (Ctrl/Cmd+K) and the shortcut list (?). Both are dialogs with
// the shared focus contract (useDialog), so a keyboard user can open, move through, run and close them
// without a mouse. The palette lists pages and the console's own actions; the shortcut list names the
// keys.

import { useEffect, useId, useMemo, useState, type KeyboardEvent } from "react";
import { useTranslation } from "react-i18next";
import { NAV_ITEMS, PAGE_SHORTCUTS, type ConsoleRoute } from "@/lib/router";
import { useDialog } from "@/lib/use-dialog";
import { cn } from "@/lib/cn";

export type PaletteAction = {
  id: string;
  label: string;
  hint?: string;
  keywords?: string;
  run: () => void;
};

/** Page shortcuts in a stable order, with the page labels the console shows. */
export function pageShortcuts(labels: Record<ConsoleRoute, string>): { key: string; label: string }[] {
  return Object.entries(PAGE_SHORTCUTS)
    .map(([key, route]) => ({ key, label: labels[route] }))
    .sort((a, b) => a.label.localeCompare(b.label));
}

export function CommandPalette({ actions, onClose }: { actions: PaletteAction[]; onClose: () => void }) {
  const { t } = useTranslation();
  const ref = useDialog<HTMLDivElement>(onClose);
  const listId = useId();
  const titleId = useId();
  const [query, setQuery] = useState("");
  const [active, setActive] = useState(0);

  const filtered = useMemo(() => {
    const q = query.trim().toLowerCase();
    if (!q) return actions;
    return actions.filter((action) => `${action.label} ${action.hint ?? ""} ${action.keywords ?? ""}`.toLowerCase().includes(q));
  }, [actions, query]);

  useEffect(() => setActive(0), [query]);

  const run = (action: PaletteAction | undefined) => {
    if (!action) return;
    action.run();
    onClose();
  };

  const onKeyDown = (event: KeyboardEvent<HTMLInputElement>) => {
    if (event.key === "ArrowDown") {
      event.preventDefault();
      setActive((current) => (filtered.length === 0 ? 0 : (current + 1) % filtered.length));
    } else if (event.key === "ArrowUp") {
      event.preventDefault();
      setActive((current) => (filtered.length === 0 ? 0 : (current - 1 + filtered.length) % filtered.length));
    } else if (event.key === "Enter") {
      event.preventDefault();
      run(filtered[active]);
    }
  };

  const activeId = filtered[active] ? `${listId}-${filtered[active].id}` : undefined;

  return (
    <div
      className="fixed inset-0 z-[70] flex items-start justify-center bg-black/40 p-4 pt-[12vh]"
      role="presentation"
      onClick={onClose}
    >
      <div
        ref={ref}
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        tabIndex={-1}
        className="w-full max-w-lg overflow-hidden rounded-xl border bg-card shadow-2xl"
        onClick={(event) => event.stopPropagation()}
        data-testid="command-palette"
      >
        <h2 id={titleId} className="sr-only">
          {t("palette.title")}
        </h2>
        <input
          data-autofocus
          role="combobox"
          aria-expanded="true"
          aria-controls={listId}
          aria-autocomplete="list"
          aria-activedescendant={activeId}
          aria-label={t("palette.title")}
          placeholder={t("palette.placeholder")}
          value={query}
          onChange={(event) => setQuery(event.target.value)}
          onKeyDown={onKeyDown}
          className="w-full border-b bg-transparent px-4 py-3 text-sm outline-none placeholder:text-muted-foreground"
        />
        {filtered.length === 0 ? (
          <p role="status" className="px-4 py-6 text-sm text-muted-foreground">
            {t("palette.empty")}
          </p>
        ) : (
          <ul id={listId} role="listbox" aria-label={t("palette.list")} className="max-h-80 overflow-y-auto p-1.5">
            {filtered.map((action, index) => (
              <li
                key={action.id}
                id={`${listId}-${action.id}`}
                role="option"
                aria-selected={index === active}
                onMouseMove={() => setActive(index)}
                onClick={() => run(action)}
                className={cn(
                  "flex cursor-pointer items-baseline justify-between gap-3 rounded-md px-3 py-2 text-sm",
                  index === active ? "bg-muted text-foreground" : "text-muted-foreground",
                )}
              >
                <span className="min-w-0 truncate font-medium">{action.label}</span>
                {action.hint && <span className="shrink-0 font-mono text-[11px] text-muted-foreground">{action.hint}</span>}
              </li>
            ))}
          </ul>
        )}
        <p className="border-t px-4 py-2 text-[11px] text-muted-foreground">
          <kbd className="rounded border px-1">↑</kbd> <kbd className="rounded border px-1">↓</kbd> {t("palette.move")}
          {" · "}
          <kbd className="rounded border px-1">Enter</kbd> {t("palette.run")}
          {" · "}
          <kbd className="rounded border px-1">Esc</kbd> {t("palette.close")}
        </p>
      </div>
    </div>
  );
}

export function ShortcutsDialog({ onClose }: { onClose: () => void }) {
  const { t } = useTranslation();
  const ref = useDialog<HTMLDivElement>(onClose);
  const titleId = useId();
  const labels = Object.fromEntries(NAV_ITEMS.map((item) => [item.key, t(item.labelKey)])) as Record<ConsoleRoute, string>;

  return (
    <div className="fixed inset-0 z-[70] flex items-center justify-center bg-black/40 p-4" role="presentation" onClick={onClose}>
      <div
        ref={ref}
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        tabIndex={-1}
        className="w-full max-w-md rounded-xl border bg-card p-5 shadow-2xl"
        onClick={(event) => event.stopPropagation()}
        data-testid="shortcuts-dialog"
      >
        <h2 id={titleId} className="text-base font-semibold">
          {t("shortcuts.title")}
        </h2>
        <p className="mt-1 text-xs text-muted-foreground">{t("shortcuts.intro")}</p>

        <dl className="mt-4 grid grid-cols-[auto_1fr] items-baseline gap-x-4 gap-y-2 text-sm">
          <dt className="flex gap-1">
            <kbd className="rounded border px-1.5 py-0.5 font-mono text-[11px]">Ctrl</kbd>
            <kbd className="rounded border px-1.5 py-0.5 font-mono text-[11px]">K</kbd>
          </dt>
          <dd>{t("shortcuts.palette")}</dd>
          <dt className="flex gap-1">
            <kbd className="rounded border px-1.5 py-0.5 font-mono text-[11px]">?</kbd>
          </dt>
          <dd>{t("shortcuts.help")}</dd>
          <dt className="flex gap-1">
            <kbd className="rounded border px-1.5 py-0.5 font-mono text-[11px]">Esc</kbd>
          </dt>
          <dd>{t("shortcuts.close")}</dd>
        </dl>

        <h3 className="mt-5 text-xs font-semibold uppercase tracking-wide text-muted-foreground">{t("shortcuts.goTo")}</h3>
        <p className="mb-2 text-xs text-muted-foreground">
          {t("shortcuts.goToHint", { key: "g" })}
        </p>
        <ul className="grid grid-cols-2 gap-x-4 gap-y-1 text-sm" data-testid="shortcut-pages">
          {pageShortcuts(labels).map((item) => (
            <li key={item.key} className="flex items-baseline justify-between gap-2">
              <span className="text-muted-foreground">{item.label}</span>
              <kbd className="rounded border px-1.5 py-0.5 font-mono text-[11px]">{item.key}</kbd>
            </li>
          ))}
        </ul>

        <div className="mt-5 flex justify-end">
          <button
            type="button"
            data-autofocus
            onClick={onClose}
            className="rounded-md border bg-card px-3 py-1.5 text-xs font-medium hover:bg-muted focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary"
          >
            {t("shortcuts.done")}
          </button>
        </div>
      </div>
    </div>
  );
}