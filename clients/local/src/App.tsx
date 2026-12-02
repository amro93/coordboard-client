import { useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { ApiRequestError, getState } from "@/api/local";
import { DevicePanel } from "@/components/device-panel";
import { SetupPanel } from "@/components/setup-panel";
import { AgentsTable } from "@/components/agents-table";
import { QueuePanel } from "@/components/queue-panel";
import { AgentReportPanel } from "@/components/agent-report-panel";
import { RunsTable } from "@/components/runs-table";
import { IssuesPanel, LiveLog } from "@/components/log-panels";
import { DoctorPanel } from "@/components/doctor-panel";
import { ProjectsPanel } from "@/components/projects-panel";
import { LiveSessionsPanel } from "@/components/live-sessions-panel";

export function App() {
  const { t } = useTranslation();
  const [selected, setSelected] = useState<string | null>(null);
  const state = useQuery({ queryKey: ["state"], queryFn: getState, refetchInterval: 3_000 });

  if (state.error instanceof ApiRequestError && state.error.status === 401) {
    return (
      <main className="mx-auto max-w-lg p-10">
        <h1 className="mb-3 text-lg font-semibold">{t("auth.title")}</h1>
        <p className="text-sm text-muted-foreground">{t("auth.body")}</p>
      </main>
    );
  }

  if (!state.data) {
    return (
      <main className="p-10 text-sm text-muted-foreground">
        {state.error ? t("common.error", { message: state.error.message }) : t("common.loading")}
      </main>
    );
  }

  const { device, agents } = state.data;
  // The sign-in callback of `coordboard-client connect` lands here with ?setup=1 (SOP 30 step 3).
  const setupRequested = new URLSearchParams(window.location.search).has("setup");
  const handle = selected && agents.some((a) => a.handle === selected) ? selected : null;

  return (
    <div className="mx-auto grid max-w-7xl gap-4 p-4 md:p-6">
      <header>
        <h1 className="text-lg font-semibold">{t("app.title")}</h1>
        <p className="text-sm text-muted-foreground">
          {t("app.subtitle")}
          {device.project ? ` · ${device.project}` : ""}
        </p>
      </header>
      <ProjectsPanel />
      <DevicePanel device={device} />
      <SetupPanel device={device} open={setupRequested} />
      <DoctorPanel />
      <AgentsTable agents={agents} selected={handle} onSelect={(h) => setSelected((cur) => (cur === h ? null : h))} />
      {/* CB-417: the console's Live sessions page (the console shell, CB-415, routes it) */}
      <LiveSessionsPanel />
      {handle && <AgentReportPanel handle={handle} />}
      {handle && <QueuePanel handle={handle} />}
      <RunsTable handle={handle} />
      <div className="grid gap-4 lg:grid-cols-2">
        <IssuesPanel />
        <LiveLog />
      </div>
    </div>
  );
}
