import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { ApiRequestError, getState, type Agent } from "@/api/local";
import { useLiveMetrics } from "@/api/metrics";
import { CommandPalette, ShortcutsDialog, type PaletteAction } from "@/components/command-palette";
import { RulesNotice } from "@/components/rules-notice";
import { Shell } from "@/components/shell";
import { NAV_ITEMS, PAGE_SHORTCUTS, goToRoute, useConsoleRoute } from "@/lib/router";
import { useAnswering } from "@/lib/use-answering";
import { useTheme } from "@/components/theme/theme-provider";
import { OverviewPage } from "@/pages/overview";
import { AgentsPage, AuditPage, DevicesPage, DoctorPage, InboxesPage, LogsPage, PoliciesPage, SessionsPage, TrafficPage } from "@/pages/pages";
import { AlertsPage } from "@/pages/alerts";
import { DashboardsPage } from "@/pages/dashboards";

export function App() {
  const { t } = useTranslation();
  const route = useConsoleRoute();
  const { resolved: resolvedTheme, setMode } = useTheme();
  const [selected, setSelected] = useState<string | null>(null);
  const [paletteOpen, setPaletteOpen] = useState(false);
  const [helpOpen, setHelpOpen] = useState(false);
  const sequence = useRef<{ at: number } | null>(null);
  // The client is on this computer: it is read without a network too (networkMode), or its state would only look old.
  const state = useQuery({ queryKey: ["state"], queryFn: getState, refetchInterval: 5_000, networkMode: "always" });
  const answering = useAnswering(state.dataUpdatedAt, state.errorUpdatedAt);
  const metrics = useLiveMetrics(60);

  const toggleTheme = useCallback(() => {
    setMode(resolvedTheme === "dark" ? "light" : "dark");
  }, [resolvedTheme, setMode]);

  // CB-421: Ctrl/Cmd+K opens the command palette, ? opens the shortcut list, and `g` + a letter
  // jumps to a page. Typing in a field never triggers a shortcut.
  useEffect(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === "k") {
        event.preventDefault();
        setHelpOpen(false);
        setPaletteOpen((open) => !open);
        return;
      }
      const target = event.target instanceof HTMLElement ? event.target : null;
      const typing =
        target !== null &&
        (target.tagName === "INPUT" ||
          target.tagName === "TEXTAREA" ||
          target.tagName === "SELECT" ||
          target.isContentEditable);
      if (typing || event.altKey || event.ctrlKey || event.metaKey) return;
      if (event.key === "Escape") {
        setPaletteOpen(false);
        setHelpOpen(false);
        return;
      }
      if (paletteOpen || helpOpen) return;
      if (event.key === "?") {
        event.preventDefault();
        setHelpOpen(true);
        return;
      }
      if (event.key.toLowerCase() === "g") {
        sequence.current = { at: Date.now() };
        return;
      }
      if (sequence.current && Date.now() - sequence.current.at <= 1_500) {
        const next = PAGE_SHORTCUTS[event.key.toLowerCase()];
        sequence.current = null;
        if (next) {
          event.preventDefault();
          goToRoute(next);
        }
      }
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [paletteOpen, helpOpen]);

  useEffect(() => {
    const current = NAV_ITEMS.find((item) => item.key === route);
    document.title = `${current ? t(current.labelKey) : t("shell.title")} · ${t("shell.title")}`;
  }, [route, t]);

  const actions = useMemo<PaletteAction[]>(() => {
    const pages: PaletteAction[] = NAV_ITEMS.map((item) => ({
      id: `page-${item.key}`,
      label: t(item.labelKey),
      hint: `#/${item.key}`,
      keywords: `${item.key} page`,
      run: () => goToRoute(item.key),
    }));
    return [
      ...pages,
      {
        id: "theme",
        label: t("palette.theme"),
        hint: resolvedTheme === "dark" ? t("shell.theme.light") : t("shell.theme.dark"),
        keywords: "theme dark light appearance",
        run: toggleTheme,
      },
      {
        id: "shortcuts",
        label: t("shortcuts.title"),
        hint: "?",
        keywords: "keyboard help shortcuts",
        run: () => setHelpOpen(true),
      },
    ];
  }, [t, resolvedTheme, toggleTheme]);

  // CB-3131: what the agents and the board connection did at the last good answer says nothing about now.
  const data = state.data;
  const agents = useMemo<Agent[]>(
    () => (answering ? (data?.agents ?? []) : (data?.agents ?? []).map((a) => ({ ...a, status: "unknown", statusDetail: null, currentCard: null }))),
    [data, answering],
  );
  const device = data ? (answering ? data.device : { ...data.device, push: t("status.unknown"), lastError: null }) : null;

  if (state.error instanceof ApiRequestError && state.error.status === 401) {
    return (
      <main className="mx-auto max-w-lg p-10">
        <h1 className="mb-3 text-lg font-semibold">{t("auth.title")}</h1>
        <p className="text-sm text-muted-foreground">{t("auth.body")}</p>
      </main>
    );
  }

  const setupRequested = new URLSearchParams(window.location.search).has("setup");
  const handle = selected && agents.some((a) => a.handle === selected) ? selected : null;

  const page = (() => {
    switch (route) {
      case "overview":
        return <OverviewPage agents={agents} metrics={metrics} />;
      case "agents":
        return <AgentsPage agents={agents} projectUrl={device?.projectUrl ?? null} asRoot={device?.runsAsRoot === true} selected={handle} onSelect={(h) => setSelected((cur) => (cur === h ? null : h))} />;
      case "sessions":
        return <SessionsPage />;
      case "alerts":
        return <AlertsPage />;
      case "dashboards":
        return <DashboardsPage />;
      case "doctor":
        return <DoctorPage metrics={metrics} />;
      case "logs":
        return <LogsPage />;
      case "devices":
        return <DevicesPage device={device} answering={answering} setupRequested={setupRequested}
          version={state.data?.version ?? null} port={state.data?.port ?? null} savedPort={state.data?.savedPort ?? null} clis={state.data?.clis ?? []}
          lastUpdate={state.data?.lastUpdate ?? null} />;
      case "inboxes":
        return <InboxesPage />;
      case "traffic":
        return <TrafficPage />;
      case "policies":
        return <PoliciesPage />;
      case "audit":
        return <AuditPage />;
      default:
        return <OverviewPage agents={agents} metrics={metrics} />;
    }
  })();

  return (
    <>
      <Shell
        route={route}
        device={device}
        agentCount={agents.length}
        answering={answering}
        metricsLive={answering && metrics.live}
        onOpenPalette={() => setPaletteOpen(true)}
        onOpenHelp={() => setHelpOpen(true)}
      >
        {(route === "overview" || route === "agents") && <RulesNotice rules={state.data?.rules ?? []} />}
        {page}
      </Shell>
      {paletteOpen && <CommandPalette actions={actions} onClose={() => setPaletteOpen(false)} />}
      {helpOpen && <ShortcutsDialog onClose={() => setHelpOpen(false)} />}
    </>
  );
}