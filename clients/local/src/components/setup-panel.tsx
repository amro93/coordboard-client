import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { getSetup, setupAgent, testAgent, type AgentSetupResult, type DeviceState } from "@/api/local";
import { Button, Card } from "@/components/ui";
import { cn } from "@/lib/cn";

/**
 * Setup wizard step 3 on this computer (SOP 30): pick an agent app the client found installed and the
 * repository folder; the client registers the agent, writes its MCP setting and tests the connection.
 */
export function SetupPanel({ device, open }: { device: DeviceState; open: boolean }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const setup = useQuery({ queryKey: ["setup"], queryFn: getSetup });
  const [app, setApp] = useState<string | null>(null);
  const [folder, setFolder] = useState<string | null>(null);
  const [result, setResult] = useState<AgentSetupResult | null>(null);

  const run = useMutation({
    mutationFn: setupAgent,
    onSuccess: (r) => {
      setResult(r);
      void queryClient.invalidateQueries({ queryKey: ["state"] });
      void queryClient.invalidateQueries({ queryKey: ["setup"] });
    },
  });
  const retest = useMutation({
    mutationFn: testAgent,
    onSuccess: (test) => setResult((cur) => (cur ? { ...cur, test } : cur)),
  });

  const data = setup.data;
  if (!data) return null;
  const configured = data.agents.length > 0;
  if (configured && !open && !result) return null;

  const found = data.apps.filter((a) => a.found);
  const chosenApp = app ?? found[0]?.key ?? null;
  const chosenFolder = folder ?? data.defaultFolder;
  const ready = device.status === "approved";

  return (
    <Card title={t("setup.title")}>
      <div className="grid gap-4 text-sm" data-testid="setup-panel">
        <p className="text-muted-foreground">{t("setup.intro")}</p>
        {!ready && <p className="text-status-waiting-text">{t("setup.notReady", { status: device.status })}</p>}

        <fieldset className="grid gap-2">
          <legend className="mb-1 font-medium">{t("setup.app")}</legend>
          {data.apps.map((a) => (
            <label
              key={a.key}
              className={cn(
                "flex items-center gap-2 rounded-md border px-3 py-2",
                !a.found && "opacity-60",
                chosenApp === a.key && "border-primary bg-muted",
              )}
            >
              <input type="radio" name="app" value={a.key} disabled={!a.found} checked={chosenApp === a.key} onChange={() => setApp(a.key)} />
              <span className="font-medium">{a.name}</span>
              <span className="truncate text-xs text-muted-foreground">{a.found ? a.path : t("setup.notInstalled", { command: a.key })}</span>
            </label>
          ))}
          {found.length === 0 && <p className="text-status-stuck-text">{t("setup.noApps")}</p>}
        </fieldset>

        <label className="grid gap-1">
          <span className="font-medium">{t("setup.folder")}</span>
          <input
            className="rounded-md border bg-card px-2 py-1.5 font-mono text-xs"
            value={chosenFolder}
            onChange={(e) => setFolder(e.target.value)}
            spellCheck={false}
          />
          <span className="text-xs text-muted-foreground">{t("setup.folderHint")}</span>
        </label>

        <div className="flex flex-wrap items-center gap-2">
          <Button
            variant="primary"
            disabled={!ready || !chosenApp || !chosenFolder.trim() || run.isPending}
            onClick={() => chosenApp && run.mutate({ app: chosenApp, folder: chosenFolder.trim() })}
          >
            {run.isPending ? t("setup.working") : t("setup.connect")}
          </Button>
          {run.error && <span className="text-xs text-status-stuck-text">{t("common.error", { message: run.error.message })}</span>}
        </div>

        {result && (
          <div className="grid gap-1 rounded-md border p-3" data-testid="setup-result">
            <p>{t("setup.registered", { handle: result.handle, folder: result.folder })}</p>
            {result.created && <p className="text-xs text-muted-foreground">{t("setup.created")}</p>}
            <p className="text-xs text-muted-foreground">{t("setup.configWritten", { file: result.configFile })}</p>
            <p className={result.test.ok ? "text-status-working-text" : "text-status-stuck-text"}>
              {result.test.ok ? t("setup.testOk") : t("setup.testFailed", { detail: result.test.detail })}
            </p>
            {!result.test.ok && (
              <div>
                <Button onClick={() => retest.mutate(result.handle)} disabled={retest.isPending}>
                  {t("setup.retest")}
                </Button>
              </div>
            )}
            {result.test.ok && <p className="text-xs text-muted-foreground">{t("setup.backToBoard")}</p>}
          </div>
        )}
      </div>
    </Card>
  );
}
