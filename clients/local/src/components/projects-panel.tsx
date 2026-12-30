import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { addProject, getProjects, PROJECT_PREFIX, removeProject } from "@/api/local";
import { ConfirmDialog } from "@/components/confirm-dialog";
import { Button, Card } from "@/components/ui";
import { cn } from "@/lib/cn";
import { projectKeyValid } from "@/lib/project-key";

// CB-342: the projects this client serves, each with its agents; one is shown on the page, the others are a click away.
export function ProjectsPanel({ answering }: { answering: boolean }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const projects = useQuery({ queryKey: ["projects"], queryFn: getProjects, refetchInterval: 5_000 });
  const [adding, setAdding] = useState(false);
  const [removing, setRemoving] = useState<string | null>(null);
  const [server, setServer] = useState("");
  const [project, setProject] = useState("");
  const [tenant, setTenant] = useState("");
  const refresh = () => queryClient.invalidateQueries({ queryKey: ["projects"] });
  const add = useMutation({
    mutationFn: (body: { server: string; project: string; tenant?: string }) => addProject(body),
    onSuccess: (r) => {
      setAdding(false);
      // CB-3389: the new project's own page, on Devices, where the sign-in and enrolment are (r.path ends with a slash).
      window.location.assign(`${r.path.replace(/\/+$/, "")}/?setup=1#/devices`);
    },
  });
  const remove = useMutation({ mutationFn: (key: string) => removeProject(key), onSuccess: refresh });

  const list = projects.data ?? [];
  if (list.length === 0 && !adding) return null;
  const here = PROJECT_PREFIX ? decodeURIComponent(PROJECT_PREFIX.slice("/projects/".length)) : null;

  return (
    <Card
      title={t("projects.title")}
      actions={<Button hint={t("hint.projectForm")} onClick={() => setAdding((a) => !a)}>{t("projects.add")}</Button>}
    >
      <p className="mb-3 text-xs text-muted-foreground">{t("projects.hint")}</p>
      <ul className="grid gap-1.5" data-testid="projects">
        {list.map((p) => {
          const current = here ? p.project?.toLowerCase() === here.toLowerCase() : p.first;
          return (
            <li key={p.project ?? p.path} className={cn("flex flex-wrap items-center gap-2 rounded-md border px-3 py-2 text-sm", current && "border-primary")}>
              <a className="font-medium hover:underline" href={p.path}>
                {p.project}
              </a>
              {p.first && <span className="text-xs text-muted-foreground">{t("projects.first")}</span>}
              <span className="text-xs text-muted-foreground">{p.server}</span>
              <span className="text-xs text-muted-foreground">{p.deviceStatus}</span>
              <span className="text-xs text-muted-foreground" title={p.deviceId ?? undefined}>
                {t("projects.device", { id: p.deviceId ? p.deviceId.slice(0, 8) : "—" })}
              </span>
              <span className="text-xs text-muted-foreground">{t("projects.port", { port: p.port })}</span>
              <span className="text-xs">{t("projects.agents", { count: p.agents.length })}</span>
              <span className="truncate text-xs text-muted-foreground">{p.agents.map((a) => `${a.handle} (${answering ? a.status : t("status.unknown")})`).join(", ")}</span>
              {!p.first && p.project && (
                <Button
                  hint={t("hint.projectRemove")}
                  variant="danger"
                  className="ml-auto"
                  disabled={remove.isPending}
                  onClick={() => setRemoving(p.project)}
                >
                  {t("projects.remove")}
                </Button>
              )}
            </li>
          );
        })}
      </ul>
      {removing && (
        <ConfirmDialog
          title={t("projects.removeConfirmTitle", { project: removing })}
          body={t("projects.removeConfirm")}
          confirmLabel={t("projects.remove")}
          onConfirm={() => {
            setRemoving(null);
            remove.mutate(removing);
          }}
          onCancel={() => setRemoving(null)}
        />
      )}
      {adding && (
        <form
          className="mt-3 grid gap-2 sm:grid-cols-4"
          onSubmit={(e) => {
            e.preventDefault();
            if (!projectKeyValid(project)) return;
            add.mutate({ server: server.trim(), project: project.trim(), tenant: tenant.trim() || undefined });
          }}
        >
          <input aria-label={t("projects.server")} placeholder={t("projects.server")} className="rounded-md border bg-background px-2 py-1.5 text-sm" value={server} onChange={(e) => setServer(e.target.value)} />
          <input
            aria-label={t("projects.project")}
            placeholder={t("projects.project")}
            aria-invalid={project.trim().length > 0 && !projectKeyValid(project)}
            aria-describedby={project.trim().length > 0 && !projectKeyValid(project) ? "projects-key-rule" : undefined}
            className="rounded-md border bg-background px-2 py-1.5 text-sm"
            value={project}
            onChange={(e) => setProject(e.target.value)}
          />
          <input aria-label={t("projects.tenant")} placeholder={t("projects.tenant")} className="rounded-md border bg-background px-2 py-1.5 text-sm" value={tenant} onChange={(e) => setTenant(e.target.value)} />
          <Button hint={t("hint.projectAdd")} disabledHint={add.isPending ? undefined : t("hint.projectFill")} type="submit" variant="primary" disabled={!server.trim() || !projectKeyValid(project) || add.isPending}>
            {t("projects.add")}
          </Button>
          {project.trim().length > 0 && !projectKeyValid(project) && (
            <p id="projects-key-rule" className="text-xs text-status-stuck-text sm:col-span-4">
              {t("projects.keyRule")}
            </p>
          )}
          {add.error && <p className="text-xs text-status-stuck-text sm:col-span-4">{add.error.message}</p>}
        </form>
      )}
    </Card>
  );
}
