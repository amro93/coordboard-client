// CB-420: the filter controls of the Logs and Audit pages: a labelled group of toggle chips (one value) and a search box.

import { useTranslation } from "react-i18next";
import { cn } from "@/lib/cn";
import { HintButton } from "@/components/tooltip";

export type ChipOption = { value: string; label: string };

export function Chips({ label, options, value, onChange }: { label: string; options: ChipOption[]; value: string; onChange: (value: string) => void }) {
  const { t } = useTranslation();
  return (
    <div role="group" aria-label={label} className="flex flex-wrap items-center gap-1">
      <span className="mr-1 text-xs text-muted-foreground">{label}</span>
      {options.map((o) => (
        <HintButton
          hint={t("hint.filter", { filter: label, option: o.label })}
          key={o.value}
          type="button"
          aria-pressed={value === o.value}
          onClick={() => onChange(o.value)}
          className={cn(
            "rounded-full border px-2 py-0.5 text-xs transition-colors",
            value === o.value ? "border-transparent bg-primary text-primary-foreground" : "bg-card hover:bg-muted",
          )}
        >
          {o.label}
        </HintButton>
      ))}
    </div>
  );
}

export function SearchBox({ label, value, onChange }: { label: string; value: string; onChange: (value: string) => void }) {
  return (
    <input
      type="search"
      aria-label={label}
      placeholder={label}
      value={value}
      onChange={(e) => onChange(e.target.value)}
      className="w-56 rounded-md border bg-background px-2 py-1 text-xs"
    />
  );
}

/** A download link styled as a button (the export runs on the client, with the page's filters). */
export function ExportLink({ href, label }: { href: string; label: string }) {
  return (
    <a
      href={href}
      download
      className="inline-flex items-center rounded-md border bg-card px-2.5 py-1 text-xs font-medium transition-colors hover:bg-muted"
    >
      {label}
    </a>
  );
}
