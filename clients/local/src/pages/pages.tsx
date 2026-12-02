// CB-415: the shell's pages. Overview is built here; the other navigation targets reuse the panels the
// local page already had, and the pages that a later console card builds (Inboxes, Traffic, Policies,
// Audit) say so instead of showing an empty box.

import { useTranslation } from "react-i18next";
import type { Agent, DeviceState } from "@/api/local";
import { AgentsTable } from "@/components/agents-table";
import { AgentReportPanel } from "@/components/agent-report-panel";
import { QueuePanel } from "@/components/queue-panel";
import { RunsTable } from "@/components/runs-table";
import { LiveSessionsPanel } from "@/components/live-sessions-panel";
import { InboxesPanel } from "@/components/inboxes-panel";
import { TrafficPanel } from "@/components/traffic-panel";
import { IssuesPanel, LiveLog } from "@/components/log-panels";
import { DoctorPanel } from "@/components/doctor-panel";
import { DevicePanel } from "@/components/device-panel";
import { ProjectsPanel } from "@/components/projects-panel";
import { SetupPanel } from "@/components/setup-panel";
import { SettingsForm } from "@/components/settings-form";
import { Card } from "@/components/ui";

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

export function AgentsPage({ agents, selected, onSelect }: { agents: Agent[]; selected: string | null; onSelect: (handle: string) => void }) {
  const { t } = useTranslation();
  return (
    <div className="grid gap-4">
      <PageHeading title={t("nav.agents")} subtitle={t("page.agents.subtitle")} />
      <AgentsTable agents={agents} selected={selected} onSelect={onSelect} />
      {selected && <AgentReportPanel handle={selected} />}
      {selected && <QueuePanel handle={selected} />}
      <RunsTable handle={selected} />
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

export function DoctorPage() {
  const { t } = useTranslation();
  return (
    <div className="grid gap-4">
      <PageHeading title={t("nav.doctor")} subtitle={t("doctor.subtitle")} />
      <DoctorPanel />
    </div>
  );
}

export function LogsPage() {
  const { t } = useTranslation();
  return (
    <div className="grid gap-4">
      <PageHeading title={t("nav.logs")} subtitle={t("page.logs.subtitle")} />
      <div className="grid gap-4 lg:grid-cols-2">
        <IssuesPanel />
        <LiveLog />
      </div>
    </div>
  );
}

export function DevicesPage({ device, setupRequested }: { device: DeviceState | null; setupRequested: boolean }) {
  const { t } = useTranslation();
  return (
    <div className="grid gap-4">
      <PageHeading title={t("nav.devices")} subtitle={t("page.devices.subtitle")} />
      {device && <DevicePanel device={device} />}
      {device && <SetupPanel device={device} open={setupRequested} />}
      <ProjectsPanel />
      <Card title={t("settings.title")}>
        <SettingsForm onDone={() => undefined} />
      </Card>
    </div>
  );
}