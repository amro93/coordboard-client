import type { TFunction } from "i18next";

export function ago(t: TFunction<"local">, iso: string | null, now = Date.now()): string {
  if (!iso) return t("common.none");
  const s = Math.max(0, Math.round((now - new Date(iso).getTime()) / 1000));
  if (s < 60) return t("time.secondsAgo", { count: s });
  if (s < 3600) return t("time.minutesAgo", { count: Math.floor(s / 60) });
  if (s < 86400) return t("time.hoursAgo", { count: Math.floor(s / 3600) });
  return t("time.daysAgo", { count: Math.floor(s / 86400) });
}

export function duration(t: TFunction<"local">, seconds: number | null): string {
  if (seconds == null) return t("common.none");
  const s = Math.round(seconds);
  if (s < 60) return t("time.duration.seconds", { count: s });
  const m = Math.floor(s / 60);
  if (m < 60) return t("time.duration.minutes", { minutes: m, seconds: s % 60 });
  return t("time.duration.hours", { hours: Math.floor(m / 60), minutes: m % 60 });
}

export function tokens(n: number | null | undefined): string {
  if (n == null) return "—";
  if (n >= 1_000_000) return `${(n / 1_000_000).toFixed(1)}M`;
  if (n >= 1_000) return `${(n / 1_000).toFixed(1)}k`;
  return `${n}`;
}

export function time(iso: string | null): string {
  return iso ? new Date(iso).toLocaleTimeString() : "—";
}

export function shortId(id: string | null): string {
  return id ? id.slice(-8) : "—";
}