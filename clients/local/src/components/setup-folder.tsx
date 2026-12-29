import { useMutation } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { pickFolder, type FolderSource } from "@/api/local";
import { Button } from "@/components/ui";
import { cn } from "@/lib/cn";
import type { FolderChoice } from "@/lib/setup-folder";

const SOURCES: FolderSource[] = ["create", "choose", "clone"];
const INPUT = "min-w-0 flex-1 rounded-md border bg-card px-2 py-1.5 font-mono text-xs";

/**
 * CB-1450: the project folder for a person who may have none: a new one (the default), one they have, or a copy of a
 * project from the web, each said in plain words. Browse opens this computer's own folder window through the client.
 */
export function SetupFolder({ value, start, onChange }: { value: FolderChoice; start: string; onChange: (next: FolderChoice) => void }) {
  const { t } = useTranslation();
  const pick = useMutation({
    mutationFn: pickFolder,
    onSuccess: (r) => {
      if (r.folder) onChange({ ...value, source: "choose", chosen: r.folder });
    },
  });
  const problem = pick.error ? t("common.error", { message: pick.error.message }) : pick.data?.unavailable ?? (pick.data && !pick.data.folder ? t("setup.folder.none") : null);

  return (
    <fieldset className="grid gap-2" data-testid="setup-folder">
      <legend className="mb-1 font-medium">{t("setup.folder")}</legend>
      <p className="text-xs text-muted-foreground">{t("setup.folderWhat")}</p>
      {SOURCES.map((source) => (
        <div key={source} className={cn("grid gap-2 rounded-md border px-3 py-2", value.source === source && "border-primary bg-muted")}>
          <label className="flex items-start gap-2">
            <input type="radio" name="folder-source" className="mt-1" checked={value.source === source} onChange={() => onChange({ ...value, source })} />
            <span className="grid min-w-0 gap-0.5">
              <span className="font-medium">{t(`setup.folder.${source}`)}</span>
              <span className="text-xs text-muted-foreground">{t(`setup.folder.${source}Hint`)}</span>
            </span>
          </label>

          {value.source === source && source === "create" && (
            <label className="grid gap-1 text-xs">
              {t("setup.folder.name")}
              <input className={INPUT} value={value.created} onChange={(e) => onChange({ ...value, created: e.target.value })} spellCheck={false} />
            </label>
          )}

          {value.source === source && source === "choose" && (
            <div className="grid gap-1 text-xs">
              <label htmlFor="setup-folder-path">{t("setup.folder.path")}</label>
              <div className="flex flex-wrap gap-2">
                <input id="setup-folder-path" className={INPUT} value={value.chosen} onChange={(e) => onChange({ ...value, chosen: e.target.value })} spellCheck={false} />
                <Button hint={t("hint.browse")} disabledHint={t("setup.folder.browsing")} onClick={() => pick.mutate(value.chosen || start)} disabled={pick.isPending}>
                  {t("setup.folder.browse")}
                </Button>
              </div>
              <p role="status" className="text-muted-foreground">
                {pick.isPending ? t("setup.folder.browsing") : problem}
              </p>
            </div>
          )}

          {value.source === source && source === "clone" && (
            <div className="grid gap-2 text-xs">
              <label className="grid gap-1">
                {t("setup.folder.url")}
                <input
                  className={INPUT}
                  value={value.url}
                  placeholder="https://github.com/owner/project"
                  onChange={(e) => onChange({ ...value, url: e.target.value })}
                  spellCheck={false}
                />
              </label>
              <label className="grid gap-1">
                {t("setup.folder.into")}
                <input className={INPUT} value={value.copied} onChange={(e) => onChange({ ...value, copied: e.target.value })} spellCheck={false} />
              </label>
            </div>
          )}
        </div>
      ))}
    </fieldset>
  );
}
