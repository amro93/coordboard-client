import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { getSetup, setupAgent, testAgent, writeStarterInstructions, type AgentSetupResult, type DeviceState } from "@/api/local";
import { Button, Card } from "@/components/ui";
import { SetupFolder } from "@/components/setup-folder";
import { Tooltip } from "@/components/tooltip";
import { cn } from "@/lib/cn";
import { copyFolder, firstFolderChoice, folderRequest, type FolderChoice } from "@/lib/setup-folder";

/**
 * Setup wizard step 3 on this computer (SOP 30): pick an agent app the client found installed and the
 * project folder (CB-1450); the client registers the agent, writes its MCP setting and tests the connection.
 */
export function SetupPanel({ device, open }: { device: DeviceState; open: boolean }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const setup = useQuery({ queryKey: ["setup"], queryFn: getSetup });
  const [app, setApp] = useState<string | null>(null);
  const [folder, setFolder] = useState<FolderChoice | null>(null);
  const [agent, setAgent] = useState<string | null>(null);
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
  const writeInstructions = useMutation({
    mutationFn: writeStarterInstructions,
    onSuccess: ({ file }) => setResult((cur) => (cur ? { ...cur, instructionsFile: file, hasInstructions: true } : cur)),
  });

  const data = setup.data;
  if (!data) return null;
  const configured = data.agents.length > 0;
  if (configured && !open && !result) return null;

  const found = data.apps.filter((a) => a.found);
  // CB-1450: approving the computer already made its agent (CB-2168): the one agent here gets the folder, not a second one.
  const only = data.agents.length === 1 ? data.agents[0] : null;
  const chosenAgent = data.agents.find((a) => a.handle === (agent ?? only?.handle)) ?? null;
  // CB-3387: an app this page can't connect is not selectable, and its agent isn't moved to another app unasked.
  const usable = found.filter((a) => !a.byHand);
  const agentApp = found.find((a) => a.key === chosenAgent?.app);
  const chosenApp = app ?? (agentApp ? (agentApp.byHand ? null : agentApp.key) : (usable[0]?.key ?? null));
  const choice = folder ?? firstFolderChoice(data);
  const request = folderRequest(data, choice);
  const shown = { ...choice, copied: choice.copied || copyFolder(data, choice.url) };
  const ready = device.status === "approved";

  return (
    <Card title={t("setup.title")}>
      <div className="grid gap-4 text-sm" data-testid="setup-panel">
        <p className="text-muted-foreground">{t("setup.intro")}</p>
        {!ready && <p className="text-status-waiting-text">{t("setup.notReady", { status: device.status })}</p>}

        <fieldset className="grid gap-2">
          <legend className="mb-1 font-medium">{t("setup.app")}</legend>
          {data.apps.map((a) => (
            <div key={a.key} className="grid gap-1">
              <label
                className={cn(
                  "flex items-center gap-2 rounded-md border px-3 py-2",
                  (!a.found || a.byHand) && "opacity-60",
                  chosenApp === a.key && "border-primary bg-muted",
                )}
              >
                <input type="radio" name="app" value={a.key} disabled={!a.found || !!a.byHand} checked={chosenApp === a.key} onChange={() => setApp(a.key)} />
                {/* CB-2981: a path with no room beside the name stands under it, whole. */}
                <span className="flex min-w-0 flex-wrap items-center gap-x-2">
                  <span className="font-medium">{a.name}</span>
                  <span className={cn("min-w-0 text-xs text-muted-foreground", a.found && "break-all")}>{a.found ? a.path : t("setup.notInstalled", { command: a.key })}</span>
                </span>
              </label>
              {a.found && a.byHand && (
                <div className="grid gap-1 px-3 text-xs" data-testid={`setup-by-hand-${a.key}`}>
                  <p>{t(chosenAgent ? "setup.byHand" : "setup.byHandNew", { name: a.name })}</p>
                  <code className="break-all rounded-md border bg-muted px-2 py-1 font-mono">
                    {`coordboard-client link ${chosenAgent?.handle ?? "<handle>"} --app ${a.byHand} --folder "${request?.folder ?? "<folder>"}"`}
                  </code>
                </div>
              )}
            </div>
          ))}
          {found.length === 0 && <p className="text-status-stuck-text">{t("setup.noApps")}</p>}
        </fieldset>

        {data.agents.length > 0 && (
          <div className="grid gap-1">
            <label htmlFor="setup-agent" className="font-medium">
              {t("setup.agent")}
            </label>
            <Tooltip text={t("hint.setupAgent")}>
              <select id="setup-agent" className="rounded-md border bg-card px-2 py-1.5" value={chosenAgent?.handle ?? ""} onChange={(e) => setAgent(e.target.value)}>
                {data.agents.map((a) => (
                  <option key={a.handle} value={a.handle}>
                    {t("setup.agentKeep", { handle: a.handle })}
                  </option>
                ))}
                <option value="">{t("setup.agentNew")}</option>
              </select>
            </Tooltip>
            {chosenAgent?.workDir && chosenAgent.workDir !== request?.folder && (
              <p className="break-words text-xs text-muted-foreground">{t("setup.agentMoves", { handle: chosenAgent.handle, folder: chosenAgent.workDir })}</p>
            )}
          </div>
        )}

        <SetupFolder
          value={shown}
          start={data.folderRoot ?? data.defaultFolder}
          // The suggestion for a copy follows the web address until the person types a folder of their own.
          onChange={(next) => setFolder({ ...next, copied: next.copied === shown.copied ? choice.copied : next.copied })}
        />

        <div className="flex flex-wrap items-center gap-2">
          <Button
            hint={t("hint.connect")}
            disabledHint={run.isPending ? undefined : t("hint.connectFill")}
            variant="primary"
            disabled={!ready || !chosenApp || !request || run.isPending}
            onClick={() => chosenApp && request && run.mutate({ app: chosenApp, ...request, ...(chosenAgent ? { handle: chosenAgent.handle } : {}) })}
          >
            {!run.isPending ? t("setup.connect") : choice.source === "clone" ? t("setup.copying") : t("setup.working")}
          </Button>
          {choice.source === "choose" && !request && <span className="text-xs text-muted-foreground">{t("setup.folder.required")}</span>}
          {run.error && !run.isPending && (
            <p role="alert" className="text-xs text-status-stuck-text">
              {run.error.message}
            </p>
          )}
        </div>

        {result && (
          <div className="grid gap-1 rounded-md border p-3" data-testid="setup-result">
            <p>{t("setup.registered", { handle: result.handle, folder: result.folder })}</p>
            {result.cloned && <p className="text-xs text-muted-foreground">{t("setup.cloned")}</p>}
            {(result.created || result.gitInit) && !result.cloned && (
              <p className="text-xs text-muted-foreground">{t(result.created ? "setup.created" : "setup.versionsStarted")}</p>
            )}
            <p className="text-xs text-muted-foreground">{t("setup.configWritten", { file: result.configFile })}</p>
            {result.instructionsFile && (
              <p className="text-xs text-muted-foreground" data-testid="setup-instructions-written">
                {t("setup.instructionsWritten", { file: result.instructionsFile })}
              </p>
            )}
            {result.hasInstructions === false && (
              <div className="mt-1 grid gap-1.5 rounded-md border bg-muted/40 p-2 text-xs" data-testid="setup-instructions-offer">
                <p>{t("setup.instructionsOffer")}</p>
                <div className="flex flex-wrap items-center gap-2">
                  <Button
                    hint={t("hint.writeInstructions")}
                    onClick={() => writeInstructions.mutate(result.handle)}
                    disabled={writeInstructions.isPending}
                  >
                    {writeInstructions.isPending ? t("setup.instructionsWriting") : t("setup.instructionsCreate")}
                  </Button>
                  {writeInstructions.error && !writeInstructions.isPending && (
                    <p role="alert" className="text-status-stuck-text">
                      {writeInstructions.error.message}
                    </p>
                  )}
                </div>
              </div>
            )}
            <p className={result.test.ok ? "text-status-working-text" : "text-status-stuck-text"}>
              {result.test.ok ? t("setup.testOk") : t("setup.testFailed", { detail: result.test.detail })}
            </p>
            {!result.test.ok && (
              <div>
                <Button hint={t("hint.retest")} onClick={() => retest.mutate(result.handle)} disabled={retest.isPending}>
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
