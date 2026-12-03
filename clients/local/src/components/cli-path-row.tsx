import { useState } from "react";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { clearCliPath, setCliPath, type CliStatus } from "@/api/local";
import { Button } from "@/components/ui";

/** CB-655: one agent CLI in the Devices and builds card: its self-check and a path setting validated by --version. */
export function CliPathRow({ cli }: { cli: CliStatus }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [path, setPath] = useState(cli.path ?? "");
  const [error, setError] = useState<string | null>(null);

  const invalidate = () => {
    queryClient.invalidateQueries({ queryKey: ["state"] });
    queryClient.invalidateQueries({ queryKey: ["actions"] });
  };
  const save = useMutation({
    mutationFn: () => setCliPath(cli.name, path),
    onSuccess: () => {
      setError(null);
      invalidate();
    },
    onError: (e) => setError((e as Error).message),
  });
  const clear = useMutation({
    mutationFn: () => clearCliPath(cli.name),
    onSuccess: () => {
      setError(null);
      setPath("");
      invalidate();
    },
    onError: (e) => setError((e as Error).message),
  });

  return (
    <li className="space-y-1.5 rounded-md border px-3 py-2">
      <div className="flex flex-wrap items-center gap-2">
        <span className="font-medium">{cli.name}</span>
        <span className="text-xs text-muted-foreground">{cli.provider}</span>
        <code className="font-mono text-xs">{cli.version ?? "?"}</code>
        <span className={cli.available ? "text-status-ok-text" : "text-status-stuck-text"}>
          {cli.available ? t("build.found") : t("build.missing")}
        </span>
        {cli.source && <span className="text-xs text-muted-foreground">{t("build.source", { source: cli.source })}</span>}
      </div>
      <div className="flex flex-wrap items-center gap-1.5">
        <input
          aria-label={t("build.path", { cli: cli.name })}
          value={path}
          onChange={(event) => setPath(event.target.value)}
          placeholder={cli.path ?? t("build.pathHint")}
          className="min-w-64 flex-1 rounded-md border bg-background px-2 py-1 font-mono text-[12px]"
          data-testid={`cli-path-${cli.name}`}
        />
        <Button onClick={() => save.mutate()} disabled={save.isPending} data-testid={`cli-save-${cli.name}`}>
          {t("build.checkAndSave")}
        </Button>
        {cli.path && (
          <Button onClick={() => clear.mutate()} disabled={clear.isPending} data-testid={`cli-clear-${cli.name}`}>
            {t("build.clear")}
          </Button>
        )}
      </div>
      {error && <p className="text-[11.5px] text-status-stuck-text" role="alert">{error}</p>}
    </li>
  );
}