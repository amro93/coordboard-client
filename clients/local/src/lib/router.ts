// CB-415: the console shell's routes. The local page is not a SPA server route (it is served under
// /projects/{key}/), so the page is chosen by the URL hash: #/overview, #/agents, ... A small hand
// written router keeps the console free of a routing dependency and works when the page is embedded.

import { useEffect, useState } from "react";
import type { ParseKeys } from "i18next";

export type ConsoleRoute =
  | "overview"
  | "agents"
  | "sessions"
  | "inboxes"
  | "traffic"
  | "doctor"
  | "logs"
  | "devices"
  | "policies"
  | "alerts"
  | "dashboards"
  | "audit";

export type NavItem = { key: ConsoleRoute; labelKey: ParseKeys<"local"> };

/** The left navigation, in reading order (D22: Overview, Agents, Sessions, Inboxes, Traffic, Doctor, Logs, Devices, Policies, Audit). */
export const NAV_ITEMS: NavItem[] = [
  { key: "overview", labelKey: "nav.overview" },
  { key: "alerts", labelKey: "nav.alerts" },
  { key: "dashboards", labelKey: "nav.dashboards" },
  { key: "agents", labelKey: "nav.agents" },
  { key: "sessions", labelKey: "nav.sessions" },
  { key: "inboxes", labelKey: "nav.inboxes" },
  { key: "traffic", labelKey: "nav.traffic" },
  { key: "doctor", labelKey: "nav.doctor" },
  { key: "logs", labelKey: "nav.logs" },
  { key: "devices", labelKey: "nav.devices" },
  { key: "policies", labelKey: "nav.policies" },
  { key: "audit", labelKey: "nav.audit" },
];

const ROUTES = new Set<string>(NAV_ITEMS.map((i) => i.key));
export const DEFAULT_ROUTE: ConsoleRoute = "overview";

/** CB-421: press `g` then one of these letters to jump to a page. */
export const PAGE_SHORTCUTS: Record<string, ConsoleRoute> = {
  o: "overview",
  a: "agents",
  s: "sessions",
  i: "inboxes",
  t: "traffic",
  d: "doctor",
  l: "logs",
  v: "devices",
  p: "policies",
  r: "alerts",
  b: "dashboards",
  u: "audit",
};

export function routeFromHash(hash: string): ConsoleRoute {
  const key = /^#\/([a-z-]+)/.exec(hash)?.[1] ?? "";
  return ROUTES.has(key) ? (key as ConsoleRoute) : DEFAULT_ROUTE;
}

/** CB-1450: the board links to the setup step (?setup=1): without a page in the link it is the Devices page, which has it. */
export function initialRoute(hash: string, search: string): ConsoleRoute {
  return hash === "" && new URLSearchParams(search).has("setup") ? "devices" : routeFromHash(hash);
}

export function goToRoute(route: ConsoleRoute) {
  window.location.hash = `#/${route}`;
}

/** The current console route, kept in sync with the URL hash (back/forward work). */
export function useConsoleRoute(): ConsoleRoute {
  const [route, setRoute] = useState<ConsoleRoute>(() => initialRoute(window.location.hash, window.location.search));
  useEffect(() => {
    const onChange = () => setRoute(routeFromHash(window.location.hash));
    window.addEventListener("hashchange", onChange);
    return () => window.removeEventListener("hashchange", onChange);
  }, []);
  return route;
}