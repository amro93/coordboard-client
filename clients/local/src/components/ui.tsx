import type { ButtonHTMLAttributes, ReactNode } from "react";
import { useTranslation } from "react-i18next";
import type { ParseKeys } from "i18next";
import { cn } from "@/lib/cn";
import type { AgentStatus } from "@/api/local";
import { HintButton, type HintProps } from "@/components/tooltip";

type ButtonProps = ButtonHTMLAttributes<HTMLButtonElement> & HintProps & { variant?: "default" | "primary" | "danger" };

export function Button({ variant = "default", className, ...props }: ButtonProps) {
  return (
    <HintButton
      type="button"
      className={cn(
        "inline-flex items-center rounded-md border px-2.5 py-1 text-xs font-medium transition-colors disabled:opacity-50",
        variant === "default" && "bg-card hover:bg-muted",
        variant === "primary" && "border-transparent bg-primary text-primary-foreground hover:opacity-90",
        variant === "danger" && "border-status-stuck/40 text-status-stuck-text hover:bg-status-stuck/10",
        className,
      )}
      {...props}
    />
  );
}

export function Card({ title, actions, children, className }: { title: ReactNode; actions?: ReactNode; children: ReactNode; className?: string }) {
  return (
    <section className={cn("rounded-lg border bg-card", className)}>
      <header className="flex flex-wrap items-center justify-between gap-2 border-b px-4 py-2.5">
        <h2 className="text-sm font-semibold">{title}</h2>
        {actions && <div className="flex flex-wrap gap-1.5">{actions}</div>}
      </header>
      <div className="p-4">{children}</div>
    </section>
  );
}

const statusKeys = {
  working: "status.working",
  idle: "status.idle",
  waiting: "status.waiting",
  stuck: "status.stuck",
  paused: "status.paused",
  "at limit": "status.atLimit",
  "no session": "status.noSession",
  unknown: "status.unknown",
} as const satisfies Record<AgentStatus, ParseKeys<"local">>;

const statusColors: Record<AgentStatus, string> = {
  working: "bg-status-working",
  idle: "bg-status-idle",
  waiting: "bg-status-waiting",
  stuck: "bg-status-stuck",
  paused: "bg-status-paused",
  "at limit": "bg-status-limit",
  "no session": "bg-status-waiting",
  unknown: "bg-status-idle",
};

export function StatusBadge({ status, detail }: { status: AgentStatus; detail?: string | null }) {
  const { t } = useTranslation();
  const key = statusKeys[status];
  return (
    <span className="inline-flex min-w-0 items-center gap-1.5 text-xs" title={detail ?? undefined}>
      <span className={cn("size-2 shrink-0 rounded-full", statusColors[status] ?? "bg-status-idle")} />
      <span className="shrink-0 font-medium">{key ? t(key) : status}</span>
      {detail && <span className="truncate text-muted-foreground">{detail}</span>}
    </span>
  );
}

export function Th({ children, className, scope = "col" }: { children?: ReactNode; className?: string; scope?: "col" | "row" }) {
  return <th scope={scope} className={cn("px-2 py-1.5 text-left text-xs font-medium text-muted-foreground", className)}>{children}</th>;
}

export function Td({ children, className, title }: { children?: ReactNode; className?: string; title?: string }) {
  return (
    <td className={cn("px-2 py-1.5 align-top text-xs", className)} title={title}>
      {children}
    </td>
  );
}

export function Empty({ children }: { children: ReactNode }) {
  return <p className="text-sm text-muted-foreground">{children}</p>;
}

export function Dl({ items }: { items: [ReactNode, ReactNode][] }) {
  return (
    <dl className="grid grid-cols-[max-content_1fr] gap-x-4 gap-y-1.5 text-sm">
      {items.map(([k, v], i) => (
        <div key={i} className="contents">
          <dt className="text-muted-foreground">{k}</dt>
          <dd className="min-w-0 break-all">{v}</dd>
        </div>
      ))}
    </dl>
  );
}

/** CB-420: a state as a colored dot next to text in the normal color (status colors as text fail WCAG contrast). */
export function DotText({ tone, children }: { tone: "ok" | "bad" | "waiting"; children: ReactNode }) {
  return (
    <span className="inline-flex items-center gap-1.5">
      <span
        aria-hidden="true"
        className={cn("size-2 shrink-0 rounded-full", tone === "ok" ? "bg-status-ok" : tone === "bad" ? "bg-status-stuck" : "bg-status-waiting")}
      />
      <span>{children}</span>
    </span>
  );
}
