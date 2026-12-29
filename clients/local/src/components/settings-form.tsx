import { useState, type FormEvent } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { getSettings, saveSettings, type Settings } from "@/api/local";
import { HttpAddressSetting } from "@/components/http-address-setting";
import { Button } from "@/components/ui";
import { projectKeyValid } from "@/lib/project-key";

function Field({ label, value, onChange, type = "text" }: { label: string; value: string; onChange: (v: string) => void; type?: string }) {
  return (
    <label className="grid gap-1 text-xs">
      <span className="text-muted-foreground">{label}</span>
      <input className="rounded-md border bg-background px-2 py-1.5 text-sm" type={type} value={value} onChange={(e) => onChange(e.target.value)} />
    </label>
  );
}

export function SettingsForm({ onDone }: { onDone: () => void }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const { data } = useQuery({ queryKey: ["settings"], queryFn: getSettings });
  if (!data) return <p className="text-sm text-muted-foreground">{t("common.loading")}</p>;
  return (
    <>
      <SettingsFields initial={data} onDone={onDone} onSaved={() => queryClient.invalidateQueries()} />
      <HttpAddressSetting />
    </>
  );
}

function SettingsFields({ initial, onDone, onSaved }: { initial: Settings; onDone: () => void; onSaved: () => void }) {
  const { t } = useTranslation();
  const [form, setForm] = useState(initial);
  const save = useMutation({
    mutationFn: (s: Settings) => saveSettings(s),
    onSuccess: () => {
      onSaved();
      onDone();
    },
  });
  const set = (k: keyof Settings) => (v: string) =>
    setForm((f) => ({
      ...f,
      [k]: k === "contextLimitTokens" || k === "maxRunMinutes" || k === "kiloAutoStartMinutes" || k === "port" ? (v ? Number(v) : null) : v || null,
    }));
  const retarget = (form.server ?? "") !== (initial.server ?? "") || (form.project ?? "") !== (initial.project ?? "");
  const portChanged = (form.port ?? null) !== (initial.port ?? null);
  const keyProblem = !!form.project?.trim() && !projectKeyValid(form.project);

  const submit = (e: FormEvent) => {
    e.preventDefault();
    if (keyProblem) return;
    save.mutate(form);
  };

  return (
    <form className="grid gap-3" onSubmit={submit}>
      <div className="grid gap-3 sm:grid-cols-2">
        <Field label={t("settings.server")} value={form.server ?? ""} onChange={set("server")} type="url" />
        <Field label={t("settings.tenant")} value={form.tenant ?? ""} onChange={set("tenant")} />
        <Field label={t("settings.project")} value={form.project ?? ""} onChange={set("project")} />
        <Field label={t("settings.deviceName")} value={form.deviceName ?? ""} onChange={set("deviceName")} />
        <Field label={t("settings.contextLimit")} value={String(form.contextLimitTokens ?? "")} onChange={set("contextLimitTokens")} type="number" />
        <Field label={t("settings.maxRun")} value={String(form.maxRunMinutes ?? "")} onChange={set("maxRunMinutes")} type="number" />
        <Field label={t("settings.kiloAutoStart")} value={String(form.kiloAutoStartMinutes ?? 0)} onChange={set("kiloAutoStartMinutes")} type="number" />
        <Field label={t("settings.boardWebUrl")} value={form.boardWebUrl ?? ""} onChange={set("boardWebUrl")} type="url" />
        <Field label={t("settings.port")} value={String(form.port ?? "")} onChange={set("port")} type="number" />
      </div>
      <label className="flex items-start gap-2 text-xs">
        <input
          type="checkbox"
          className="mt-0.5"
          checked={form.autoInstallClaudeAcp ?? true}
          onChange={(e) => setForm((f) => ({ ...f, autoInstallClaudeAcp: e.target.checked }))}
        />
        {t("settings.autoInstallClaudeAcp")}
      </label>
      <p className="text-xs text-muted-foreground">{t("settings.autoInstallClaudeAcpHint")}</p>
      <p className="text-xs text-muted-foreground">{t("settings.portHint")}</p>
      {portChanged && (
        <p className="text-xs text-status-waiting-text" data-testid="settings-port-restart" role="status">
          {t("settings.portRestart", { now: initial.listeningPort ?? initial.port })}
        </p>
      )}
      <p className="text-xs text-muted-foreground">{t("settings.boardWebUrlHint")}</p>
      {keyProblem && <p className="text-xs text-status-stuck-text">{t("settings.projectKeyRule")}</p>}
      {retarget && initial.server && <p className="text-xs text-status-waiting-text">{t("settings.retargetWarning")}</p>}
      {save.error && <p className="text-xs text-status-stuck-text">{t("common.error", { message: save.error.message })}</p>}
      <div className="flex gap-2">
        <button type="submit" disabled={keyProblem} className="rounded-md bg-primary px-3 py-1.5 text-xs font-medium text-primary-foreground disabled:opacity-50">
          {t("common.save")}
        </button>
        <Button onClick={onDone}>{t("common.cancel")}</Button>
      </div>
    </form>
  );
}
