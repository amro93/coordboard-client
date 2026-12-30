// CB-415: the console shell — left navigation, the header (project, device, connection, theme) and the
// page area. The navigation is real links on the URL hash, so back/forward and deep links work without a
// routing dependency; aria-current marks the page.

import { useEffect, useRef, useState, type ReactNode } from "react";
import type { TFunction } from "i18next";
import { useTranslation } from "react-i18next";
import type { DeviceState } from "@/api/local";
import { NAV_ITEMS, type ConsoleRoute } from "@/lib/router";
import { AppearanceSection } from "@/components/appearance-section";
import { cn } from "@/lib/cn";
import { HintButton } from "@/components/tooltip";

function NavLink({ route, label, current }: { route: ConsoleRoute; label: string; current: boolean }) {
  return (
    <a
      href={`#/${route}`}
      aria-current={current ? "page" : undefined}
      className={cn(
        "flex items-center gap-2 rounded-md px-3 py-1.5 text-sm transition-colors",
        "hover:bg-muted focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary",
        current ? "bg-muted font-semibold text-foreground" : "text-muted-foreground",
      )}
    >
      <span aria-hidden className={cn("size-1.5 rounded-full", current ? "bg-primary" : "bg-border")} />
      <span>{label}</span>
    </a>
  );
}

function connection(device: DeviceState | null, answering: boolean, t: TFunction<"local">) {
  if (!answering) return { label: t("status.unknown"), tone: "bg-status-idle", detail: null as string | null };
  if (!device) return { label: t("shell.connection.unknown"), tone: "bg-status-waiting", detail: null as string | null };
  if (device.lastError) return { label: t("shell.connection.error"), tone: "bg-status-stuck", detail: device.lastError };
  if (device.push === "live") return { label: t("shell.connection.live"), tone: "bg-status-ok", detail: null };
  return { label: t("shell.connection.reconnecting"), tone: "bg-status-waiting", detail: device.push };
}

export function Shell({
  route,
  device,
  agentCount,
  answering,
  metricsLive,
  onOpenPalette,
  onOpenHelp,
  children,
}: {
  route: ConsoleRoute;
  device: DeviceState | null;
  agentCount: number;
  /** CB-3131: false while the client on this computer does not answer. */
  answering: boolean;
  metricsLive: boolean;
  onOpenPalette: () => void;
  onOpenHelp: () => void;
  children: ReactNode;
}) {
  const { t } = useTranslation();
  const [appearanceOpen, setAppearanceOpen] = useState(false);
  const appearanceButton = useRef<HTMLButtonElement>(null);
  const conn = connection(device, answering, t);

  useEffect(() => {
    if (!appearanceOpen) return undefined;
    const onKeyDown = (event: KeyboardEvent) => {
      // CB-3840: the first Escape closes the text of a button (the tooltip marks the key as used); the next one the panel.
      if (event.key !== "Escape" || event.defaultPrevented) return;
      if (document.getElementById("appearance-panel")?.contains(document.activeElement)) appearanceButton.current?.focus();
      setAppearanceOpen(false);
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [appearanceOpen]);
  const nav = NAV_ITEMS.map((item) => ({ ...item, label: t(item.labelKey) }));

  return (
    <div className="min-h-dvh bg-background text-foreground">
      <a
        href="#console-main"
        className="sr-only rounded-md focus:not-sr-only focus:absolute focus:left-3 focus:top-3 focus:z-50 focus:bg-card focus:px-3 focus:py-2 focus:shadow"
      >
        {t("shell.skipToContent")}
      </a>

      <div className="mx-auto flex min-h-dvh max-w-[100rem]">
        <aside className="sticky top-0 hidden h-dvh w-56 shrink-0 flex-col border-r bg-card/60 px-3 py-4 md:flex">
          <div className="mb-4 px-3">
            <p className="text-sm font-semibold">{t("shell.title")}</p>
            <p className="truncate text-xs text-muted-foreground">{device?.project ?? t("shell.noProject")}</p>
          </div>
          <nav aria-label={t("shell.nav.aria")} className="flex flex-col gap-0.5">
            {nav.map((item) => (
              <NavLink key={item.key} route={item.key} label={item.label} current={item.key === route} />
            ))}
          </nav>
          <div className="mt-auto px-3 pt-4 text-[11px] text-muted-foreground">
            {device?.name && <p className="truncate" title={device.name}>{device.name}</p>}
            <p>{t("shell.agents", { count: agentCount })}</p>
          </div>
        </aside>

        <div className="flex min-w-0 flex-1 flex-col">
          <header className="sticky top-0 z-10 border-b bg-background/95 px-4 py-3 backdrop-blur md:px-6">
            <div className="flex flex-wrap items-center justify-between gap-3">
              <div className="min-w-0">
                <h1 className="text-base font-semibold md:text-lg">{t("shell.title")}</h1>
                <p className="flex flex-wrap items-center gap-x-3 gap-y-1 text-xs text-muted-foreground">
                  <span className="inline-flex min-w-0 items-center gap-1.5">
                    <span aria-hidden className={cn("size-2 shrink-0 rounded-full", conn.tone)} />
                    <span className="shrink-0">{conn.label}</span>
                    {conn.detail && <span className="max-w-[22rem] truncate" title={conn.detail}>{conn.detail}</span>}
                  </span>
                  <span aria-hidden>·</span>
                  <span className="truncate">{device?.project ?? t("shell.noProject")}</span>
                  <span aria-hidden>·</span>
                  <span className="truncate">{device?.name ?? t("shell.noDevice")}</span>
                  <span aria-hidden>·</span>
                  <span className={cn("inline-flex items-center gap-1", metricsLive ? "text-status-ok-text" : "text-muted-foreground")}>
                    <span aria-hidden className={cn("size-1.5 rounded-full", metricsLive ? "bg-status-ok" : "bg-status-idle")} />
                    {t("shell.metrics", { state: metricsLive ? t("shell.metrics.live") : t("shell.metrics.idle") })}
                  </span>
                </p>
              </div>
              <div className="flex flex-wrap items-center gap-2">
                <HintButton
                  hint={t("shortcuts.palette")}
                  type="button"
                  onClick={onOpenPalette}
                  aria-keyshortcuts="Control+K Meta+K"
                  className="inline-flex items-center gap-2 rounded-md border bg-card px-2.5 py-1.5 text-xs font-medium hover:bg-muted focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary"
                >
                  <span aria-hidden className="font-mono text-[11px]">⌘K</span>
                  <span>{t("shell.paletteShort")}</span>
                </HintButton>
                <HintButton
                  hint={t("shell.shortcuts")}
                  type="button"
                  onClick={onOpenHelp}
                  aria-label={t("shell.shortcuts")}
                  aria-keyshortcuts="Shift+/"
                  className="inline-flex size-7 items-center justify-center rounded-md border bg-card text-xs font-medium hover:bg-muted focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary"
                >
                  <span aria-hidden>?</span>
                </HintButton>
                <HintButton
                  ref={appearanceButton}
                  hint={t("hint.appearance")}
                  type="button"
                  onClick={() => setAppearanceOpen((open) => !open)}
                  aria-expanded={appearanceOpen}
                  aria-controls="appearance-panel"
                  className="inline-flex items-center gap-2 rounded-md border bg-card px-2.5 py-1.5 text-xs font-medium hover:bg-muted focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary"
                >
                  <span aria-hidden>◐</span>
                  <span>{t("shell.appearance")}</span>
                </HintButton>
              </div>
            </div>

            {/* In the sticky header, so it stays in view on a scrolled page. */}
            {!answering && (
              <div role="alert" data-testid="not-answering" className="mt-2 rounded-md border border-status-stuck/40 bg-status-stuck/10 px-3 py-2 text-sm break-words">
                <p className="font-semibold">{t("shell.notAnswering.title")}</p>
                <p className="text-xs">{t("shell.notAnswering.body")}</p>
              </div>
            )}

            {appearanceOpen && <AppearanceSection />}

            <nav aria-label={t("shell.nav.aria")} className="mt-2 flex gap-1 overflow-x-auto md:hidden">
              {nav.map((item) => (
                <a
                  key={item.key}
                  href={`#/${item.key}`}
                  aria-current={item.key === route ? "page" : undefined}
                  className={cn(
                    "shrink-0 rounded-md px-2.5 py-1 text-xs",
                    item.key === route ? "bg-muted font-semibold" : "text-muted-foreground hover:bg-muted",
                  )}
                >
                  {item.label}
                </a>
              ))}
            </nav>
          </header>

          <main id="console-main" tabIndex={-1} className="min-w-0 flex-1 px-4 py-5 outline-none md:px-6">
            {children}
          </main>
        </div>
      </div>
    </div>
  );
}