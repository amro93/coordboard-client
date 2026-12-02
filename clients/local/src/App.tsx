import { useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { ApiRequestError, getState } from "@/api/local";
import { useLiveMetrics } from "@/api/metrics";
import { Shell } from "@/components/shell";
import { useConsoleRoute } from "@/lib/router";
import { currentTheme, saveTheme, type Theme } from "@/lib/theme";
import { OverviewPage } from "@/pages/overview";
import { AgentsPage, ComingSoon, DevicesPage, DoctorPage, LogsPage, SessionsPage } from "@/pages/pages";

export function App() {
  const { t } = useTranslation();
  const route = useConsoleRoute();
  const [theme, setTheme] = useState<Theme>(currentTheme);
  const [selected, setSelected] = useState<string | null>(null);
  const state = useQuery({ queryKey: ["state"], queryFn: getState, refetchInterval: 5_000 });
  const metrics = useLiveMetrics(60);

  const toggleTheme = () => {
    const next: Theme = theme === "dark" ? "light" : "dark";
    saveTheme(next);
    setTheme(next);
  };

  if (state.error instanceof ApiRequestError && state.error.status === 401) {
    return (
      <main className="mx-auto max-w-lg p-10">
        <h1 className="mb-3 text-lg font-semibold">{t("auth.title")}</h1>
        <p className="text-sm text-muted-foreground">{t("auth.body")}</p>
      </main>
    );
  }

  const device = state.data?.device ?? null;
  const agents = state.data?.agents ?? [];
  const setupRequested = new URLSearchParams(window.location.search).has("setup");
  const handle = selected && agents.some((a) => a.handle === selected) ? selected : null;

  const page = (() => {
    switch (route) {
      case "overview":
        return <OverviewPage agents={agents} metrics={metrics} />;
      case "agents":
        return <AgentsPage agents={agents} selected={handle} onSelect={(h) => setSelected((cur) => (cur === h ? null : h))} />;
      case "sessions":
        return <SessionsPage />;
      case "doctor":
        return <DoctorPage />;
      case "logs":
        return <LogsPage />;
      case "devices":
        return <DevicesPage device={device} setupRequested={setupRequested} />;
      case "inboxes":
        return <ComingSoon title={t("nav.inboxes")} subtitle={t("page.inboxes.subtitle")} card="CB-418" />;
      case "traffic":
        return <ComingSoon title={t("nav.traffic")} subtitle={t("page.traffic.subtitle")} card="CB-418" />;
      case "policies":
        return <ComingSoon title={t("nav.policies")} subtitle={t("page.policies.subtitle")} card="CB-420" />;
      case "audit":
        return <ComingSoon title={t("nav.audit")} subtitle={t("page.audit.subtitle")} card="CB-420" />;
      default:
        return <OverviewPage agents={agents} metrics={metrics} />;
    }
  })();

  return (
<Shell
      route={route}
      device={device}
      agentCount={agents.length}
      metricsLive={metrics.live}
      theme={theme}
      onToggleTheme={toggleTheme}
    >
      {page}
    </Shell>
  );
}