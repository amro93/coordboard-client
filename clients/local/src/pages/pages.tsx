// CB-415: the shell's pages. Overview is built here; the other navigation targets reuse the panels the
// local page already had. CB-420: Logs (filters, search, export), Policies and Audit.

import { useTranslation } from "react-i18next";
import { PortPending } from "@/components/port-pending";
import type { Agent, CliStatus, ClientUpdateOutcome, DeviceState } from "@/api/local";
import type { LiveMetrics } from "@/api/metrics";
import { AgentsTable } from "@/components/agents-table";
import { AgentDrawer } from "@/components/agent-drawer";
import { RunsTable } from "@/components/runs-table";
import { LiveSessionsPanel } from "@/components/live-sessions-panel";
import { InboxesPanel } from "@/components/inboxes-panel";
import { TrafficPanel } from "@/components/traffic-panel";
import { IssuesPanel, LiveLog } from "@/components/log-panels";
import { AuditPanel } from "@/components/audit-panel";
import { PoliciesPanel } from "@/components/policies-panel";
import { DoctorPanel } from "@/components/doctor-panel";
import { DevicePanel } from "@/components/device-panel";
import { ProjectsPanel } from "@/components/projects-panel";
import { SetupPanel } from "@/components/setup-panel";
import { SettingsForm } from "@/components/settings-form";
import { Card, Dl } from "@/components/ui";
import { CliPathRow, RecheckClis } from "@/components/cli-path-row";
import { BuildUpdate } from "@/components/build-update";

export function PageHeading({ title, subtitle }: { title: string; subtitle?: string }) {
  return (
    <div className="mb-1">
      <h2 className="text-lg font-semibold">{title}</h2>
      {subtitle && <p className="text-sm text-muted-foreground">{subtitle}</p>}
    </div>
  );
}

export function ComingSoon({ title, subtitle, card }: { title: string; subtitle: string; card: string }) {
  const { t } = useTranslation();
  return (
    <div className="grid gap-4">
      <PageHeading title={title} subtitle={subtitle} />
      <div className="rounded-lg border border-dashed bg-card p-8 text-center">
        <p className="text-sm font-medium">{t("page.comingSoon")}</p>
        <p className="mt-1 text-xs text-muted-foreground">{t("page.comingSoonCard", { card })}</p>
      </div>
    </div>
  );
}

export function AgentsPage({ agents, projectUrl, asRoot, selected, onSelect }: { agents: Agent[]; projectUrl?: string | null; asRoot?: boolean; selected: string | null; onSelect: (handle: string) => void }) {
  const { t } = useTranslation();
  const agent = agents.find((a) => a.handle === selected) ?? null;
  return (
    <div className="grid gap-4">
      <PageHeading title={t("nav.agents")} subtitle={t("page.agents.subtitle")} />
      <AgentsTable agents={agents} selected={selected} onSelect={onSelect} />
      <RunsTable handle={selected} />
      {agent && <AgentDrawer agent={agent} projectUrl={projectUrl} asRoot={asRoot} onClose={() => onSelect(agent.handle)} />}
    </div>
  );
}

export function SessionsPage() {
  const { t } = useTranslation();
  return (
    <div className="grid gap-4">
      <PageHeading title={t("nav.sessions")} subtitle={t("page.sessions.subtitle")} />
      <LiveSessionsPanel />
    </div>
  );
}

export function InboxesPage() {
  return <InboxesPanel />;
}

export function TrafficPage() {
  return <TrafficPanel />;
}

export function DoctorPage({ metrics }: { metrics: LiveMetrics }) {
  const { t } = useTranslation();
  return (
    <div className="grid gap-4">
      <PageHeading title={t("nav.doctor")} subtitle={t("doctor.subtitle")} />
      <DoctorPanel metrics={metrics} />
    </div>
  );
}

export function LogsPage() {
  const { t } = useTranslation();
  return (
    <div className="grid gap-4">
      <PageHeading title={t("nav.logs")} subtitle={t("page.logs.subtitle")} />
      <LiveLog />
      <IssuesPanel />
    </div>
  );
}

export function PoliciesPage() {
  const { t } = useTranslation();
  return (
    <div className="grid gap-4">
      <PageHeading title={t("nav.policies")} subtitle={t("page.policies.subtitle")} />
      <PoliciesPanel />
    </div>
  );
}

export function AuditPage() {
  const { t } = useTranslation();
  return (
    <div className="grid gap-4">
      <PageHeading title={t("nav.audit")} subtitle={t("page.audit.subtitle")} />
      <AuditPanel />
    </div>
  );
}

export function DevicesPage({ device, answering, setupRequested, version, port, savedPort = null, clis, lastUpdate = null }: {
  device: DeviceState | null; answering: boolean; setupRequested: boolean; version: string | null; port: number | null; savedPort?: number | null;
  clis: CliStatus[]; lastUpdate?: ClientUpdateOutcome | null;
}) {
  const { t } = useTranslation();
  return (
    <div className="grid gap-4">
      <PageHeading title={t("nav.devices")} subtitle={t("page.devices.subtitle")} />
      {/* CB-1450: whoever comes from the board's setup sees the step first. */}
      {device && setupRequested && <SetupPanel device={device} open />}
      {device && <DevicePanel device={device} />}
      <Card title={t("build.title")} >
        <Dl
          items={[
            [t("build.version"), <code key="v" className="font-mono text-xs">{version ?? t("common.none")}</code>],
            [t("build.port"), (
              <div key="p">
                <code className="font-mono text-xs">{port ?? t("common.none")}</code>
                {/* CB-3462: a port saved for the next start, with the restart that takes it. */}
                {port !== null && savedPort !== null && savedPort !== port && <PortPending port={port} savedPort={savedPort} />}
              </div>
            )],
            [t("build.update"), <BuildUpdate key="u" version={version} lastUpdate={lastUpdate} />],
          ]}
        />
        <div className="mt-4 flex flex-wrap items-center justify-between gap-2">
          <h3 className="text-xs font-semibold uppercase tracking-wide text-muted-foreground">{t("build.clis")}</h3>
          <RecheckClis />
        </div>
        {clis.length === 0 ? (
          <p className="mt-1 text-xs text-muted-foreground">{t("build.noClis")}</p>
        ) : (
          <ul className="mt-1 grid gap-1 text-sm" data-testid="clis">
            {clis.map((c) => (
              <CliPathRow key={c.name} cli={c} />
            ))}
          </ul>
        )}
      </Card>
      {device && !setupRequested && <SetupPanel device={device} open={false} />}
      <ProjectsPanel answering={answering} />
      <Card title={t("settings.title")}>
        <SettingsForm onDone={() => undefined} />
      </Card>
    </div>
  );
}


