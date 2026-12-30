import { useEffect, useId, useLayoutEffect, useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import {
  ApiRequestError, getClaudeOptions, pickFolder, previewClaudeOptions, saveClaudeOptions, settleClaudeOldArgs,
  type ClaudeOptionInfo, type ClaudeOptionNote, type ClaudeOptionsState, type ClaudePreview, type ClaudeStart,
} from "@/api/local";
import { ConfirmDialog } from "@/components/confirm-dialog";
import { Tooltip } from "@/components/tooltip";
import { Button } from "@/components/ui";
import { choiceOf, draftOf, exampleOf, firstValue, groupOf, isBlank, matches, OPTION_GROUPS, sameCommands, type Draft } from "@/lib/claude-options";
import { cn } from "@/lib/cn";
import { useDialog } from "@/lib/use-dialog";

const STARTS: ClaudeStart[] = ["run", "resume", "window", "console"];
const FIELD = "w-full min-w-0 rounded-md border bg-background px-2 py-1.5 font-mono text-xs";
const fieldId = (name: string) => `claude-option-${name}`;

/** CB-3617: a Claude Code agent's start options, chosen from the client's explained list, with the finished command below. */
export function ClaudeOptionsDialog({ handle, onClose }: { handle: string; onClose: () => void }) {
  const { t } = useTranslation();
  const titleId = useId();
  const [dirty, setDirty] = useState(false);
  const [asking, setAsking] = useState(false);
  const close = () => (dirty ? setAsking(true) : onClose());
  const ref = useDialog<HTMLDivElement>(close);
  const state = useQuery({ queryKey: ["claude-options", handle], queryFn: () => getClaudeOptions(handle), refetchInterval: 10_000 });

  return (
    <>
      <div className="fixed inset-0 z-[55] flex items-center justify-center bg-black/40 sm:p-4" role="presentation" onClick={close}>
        <div
          ref={ref}
          role="dialog"
          aria-modal="true"
          aria-labelledby={titleId}
          tabIndex={-1}
          data-testid="claude-options"
          className="flex h-full w-full max-w-2xl flex-col border bg-card shadow-xl sm:h-auto sm:max-h-full sm:rounded-lg"
          onClick={(event) => event.stopPropagation()}
        >
          <header className="flex items-start justify-between gap-3 border-b px-4 py-3">
            <h2 id={titleId} className="min-w-0 break-words text-sm font-semibold">{t("claude.title", { handle })}</h2>
            <Button onClick={close} data-testid="claude-close">{t("drawer.close")}</Button>
          </header>
          {state.data ? (
            <Editor handle={handle} state={state.data} onDirty={setDirty} />
          ) : (
            <p role="status" className="p-4 text-sm text-muted-foreground">
              {state.error ? t("common.error", { message: state.error.message }) : t("common.loading")}
            </p>
          )}
        </div>
      </div>
      {asking && (
        <ConfirmDialog
          title={t("claude.leave.title")}
          body={t("claude.leave.body")}
          confirmLabel={t("claude.leave.yes")}
          onConfirm={onClose}
          onCancel={() => setAsking(false)}
        />
      )}
    </>
  );
}

function Editor({ handle, state, onDirty }: { handle: string; state: ClaudeOptionsState; onDirty: (dirty: boolean) => void }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [saved, setSaved] = useState<Draft>(() => draftOf(state));
  const [draft, setDraft] = useState<Draft>(saved);
  const [refused, setRefused] = useState<ClaudeOptionNote[]>([]);
  const [search, setSearch] = useState("");
  const [focus, setFocus] = useState<string | null>(null);
  const [message, setMessage] = useState("");

  const dirty = JSON.stringify(draft) !== JSON.stringify(saved);
  // CB-4059: in the same step as the change. An effect comes a moment later, and an Escape before it closed without asking.
  useLayoutEffect(() => onDirty(dirty), [dirty, onDirty]);

  // A field that appears takes the focus; one that goes gives it to the search.
  useEffect(() => {
    if (focus === null) return;
    document.getElementById(focus)?.focus();
    setFocus(null);
  }, [focus]);

  const infos = new Map(state.options.map((o) => [o.name, o]));
  const choice = choiceOf(draft, state.options);
  const shown = useDebounced(JSON.stringify(choice), 400);
  const preview = useQuery({
    queryKey: ["claude-preview", handle, state.boardModel, shown],
    queryFn: () => Promise.all(STARTS.map((start) => previewClaudeOptions(handle, start, JSON.parse(shown) as typeof choice))),
    placeholderData: (before) => before,
  });

  const change = (next: Draft) => {
    setDraft(next);
    setRefused([]);
    setMessage("");
  };
  const setOption = (name: string, value: string | boolean) => change({ ...draft, options: { ...draft.options, [name]: value } });
  const without = <T,>(all: Record<string, T>, name: string) => Object.fromEntries(Object.entries(all).filter(([n]) => n !== name));
  const add = (o: ClaudeOptionInfo) => {
    setOption(o.name, firstValue(o));
    setFocus(fieldId(o.name));
  };
  const remove = (kind: "options" | "extra", name: string) => {
    change({ ...draft, [kind]: without(draft[kind] as Record<string, unknown>, name) } as Draft);
    setFocus("claude-search");
  };

  const reload = async () => {
    const fresh = await queryClient.fetchQuery({ queryKey: ["claude-options", handle], queryFn: () => getClaudeOptions(handle), staleTime: 0 });
    const next = draftOf(fresh);
    setSaved(next);
    setDraft(next);
  };
  const fail = (e: Error) => {
    const problems = e instanceof ApiRequestError ? e.problems : [];
    setRefused(problems.length > 0 ? problems : [{ option: "", message: t("common.error", { message: e.message }) }]);
  };
  const save = useMutation({
    mutationFn: () => saveClaudeOptions(handle, { ...choice, confirmed: Object.entries(draft.extra).filter(([, e]) => e.known).map(([n]) => n) }),
    onSuccess: async () => {
      await reload();
      setMessage(t("claude.saved"));
    },
    onError: fail,
  });
  const settle = useMutation({
    mutationFn: (take: boolean) => settleClaudeOldArgs(handle, take),
    onSuccess: async (_, take) => {
      setRefused([]);
      await reload();
      setMessage(t(take ? "claude.old.taken" : "claude.old.dropped"));
    },
    onError: fail,
  });
  const busy = save.isPending || settle.isPending;
  const trySave = () => {
    const blank = Object.keys(draft.options).filter((n) => isBlank(draft.options[n]));
    if (blank.length > 0) {
      setRefused(blank.map((option) => ({ option, message: t("claude.blank") })));
      setFocus(fieldId(blank[0]));
      return;
    }
    save.mutate();
  };

  // What saving refused, and what the preview already knows: each reason stands once, at its field.
  const problems = unique([...refused, ...(preview.data ?? []).flatMap((p) => p.problems.filter((x) => x.option !== ""))]);
  const at = (name: string) => problems.filter((p) => p.option === name);
  const elsewhere = problems.filter((p) => !(p.option in draft.options) && !(p.option in draft.extra));

  // Known options in the list's order, then what was written into the file by hand and the client doesn't know.
  const names = Object.keys(draft.options);
  const chosen = [...state.options.map((o) => o.name).filter((n) => names.includes(n)), ...names.filter((n) => !infos.has(n))];
  const extras = Object.keys(draft.extra);
  const offered = state.options.filter((o) => o.group === "free" && !names.includes(o.name) && matches(o, search));
  const fixed = state.options.filter((o) => o.group === "client" && matches(o, search));
  const barred = state.options.filter((o) => o.group === "permissions" && matches(o, search));

  return (
    <>
      <div className="min-h-0 flex-1 space-y-5 overflow-y-auto p-4 text-[12.5px]">
        <div className="space-y-1">
          <p>{t("claude.intro")}</p>
          <p className="text-muted-foreground">
            {state.installed.optionsRead ? t("claude.installed", { version: state.installed.version ?? "" }) : t("claude.notRead")}
          </p>
          {state.runsWithOld && <p data-testid="claude-runs-old" className="rounded-md border border-status-waiting/50 px-3 py-2">{t("claude.runsOld")}</p>}
        </div>

        {state.oldArgs && (
          <section aria-labelledby="claude-old" className="space-y-2 rounded-md border px-3 py-2" data-testid="claude-old-args">
            <h3 id="claude-old" className="font-semibold">{t("claude.old.title")}</h3>
            <p>{t("claude.old.body")}</p>
            <code className="block whitespace-pre-wrap font-mono text-xs [overflow-wrap:anywhere]">{state.oldArgs.text}</code>
            {Object.keys(state.oldArgs.offered).length > 0 && (
              <p>{t("claude.old.offered", { names: Object.keys(state.oldArgs.offered).map((n) => `--${n}`).join(", ") })}</p>
            )}
            {state.oldArgs.notTaken.length > 0 && (
              <>
                <p>{t("claude.old.not")}</p>
                <Notes notes={state.oldArgs.notTaken} named />
              </>
            )}
            {dirty && <p className="text-muted-foreground">{t("claude.old.saveFirst")}</p>}
            <div className="flex flex-wrap gap-2">
              {Object.keys(state.oldArgs.offered).length > 0 && (
                <Button hint={t("hint.oldTake")} disabledHint={busy ? undefined : t("hint.saveFirst")} variant="primary" disabled={busy || dirty} onClick={() => settle.mutate(true)}>{t("claude.old.take")}</Button>
              )}
              <Button hint={t("hint.oldDrop")} disabledHint={busy ? undefined : t("hint.saveFirst")} disabled={busy || dirty} onClick={() => settle.mutate(false)}>{t("claude.old.drop")}</Button>
            </div>
          </section>
        )}

        <section aria-labelledby="claude-chosen" className="space-y-2" data-testid="claude-chosen">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <h3 id="claude-chosen" className="font-semibold">{t("claude.chosen")}</h3>
            {names.length + extras.length > 0 && (
              <Button hint={t("hint.allDefault")} onClick={() => { change({ options: {}, extra: {} }); setFocus("claude-search"); }}>{t("claude.allDefault")}</Button>
            )}
          </div>
          {names.length + extras.length === 0 && <p className="text-muted-foreground">{t("claude.noneChosen")}</p>}
          {chosen.map((name) => (
            <ChosenOption
              key={name}
              name={name}
              info={infos.get(name)}
              value={draft.options[name]}
              problems={at(name)}
              version={state.installed.version}
              onChange={(v) => setOption(name, v)}
              onRemove={() => remove("options", name)}
            />
          ))}
          {extras.map((name) => (
            <Row key={name} name={name} what={t("claude.unknown.mark")} problems={at(name)} onRemove={() => remove("extra", name)}>
              <input
                id={fieldId(name)}
                aria-label={t("claude.valueOf", { name })}
                aria-describedby={`${fieldId(name)}-what ${fieldId(name)}-problem`}
                aria-invalid={at(name).length > 0}
                className={FIELD}
                value={draft.extra[name].value}
                placeholder={t("claude.unknown.noValue")}
                onChange={(e) => change({ ...draft, extra: { ...draft.extra, [name]: { value: e.target.value, known: false } } })}
                spellCheck={false}
              />
              <label className="flex items-start gap-2">
                <input
                  type="checkbox"
                  className="mt-0.5"
                  checked={draft.extra[name].known}
                  onChange={(e) => change({ ...draft, extra: { ...draft.extra, [name]: { ...draft.extra[name], known: e.target.checked } } })}
                />
                <span>{t("claude.unknown.confirm", { version: state.installed.version ?? "" })}</span>
              </label>
            </Row>
          ))}
        </section>

        <section aria-labelledby="claude-list" className="space-y-3">
          <h3 id="claude-list" className="font-semibold">{t("claude.add")}</h3>
          <input
            id="claude-search"
            type="search"
            aria-label={t("claude.search")}
            placeholder={t("claude.searchExample")}
            value={search}
            onChange={(e) => setSearch(e.target.value)}
            className="w-full rounded-md border bg-background px-2 py-1.5 text-xs"
          />
          <p role="status" className={cn("text-muted-foreground", offered.length + fixed.length + barred.length > 0 && "sr-only")}>
            {search && t("claude.found", { count: offered.length + fixed.length + barred.length })}
          </p>
          {OPTION_GROUPS.map((group) => {
            const inGroup = offered.filter((o) => groupOf(o) === group);
            return inGroup.length === 0 ? null : (
              <div key={group}>
                <h4 className="mb-1 text-xs font-medium text-muted-foreground">{t(`claude.group.${group}`)}</h4>
                <ul className="divide-y rounded-md border">
                  {inGroup.map((o) => (
                    <li key={o.name} className="flex items-start justify-between gap-3 px-3 py-2">
                      <div className="min-w-0 space-y-0.5 [overflow-wrap:anywhere]">
                        <code className="font-mono text-xs font-medium">--{o.name}</code>
                        <p>{o.what}</p>
                        {o.missing && <p className="text-muted-foreground">{t("claude.missing", { version: state.installed.version ?? "" })}</p>}
                      </div>
                      <Button hint={t("hint.chooseOption")} disabledHint={t("hint.optionMissing")} aria-label={t("claude.choose", { name: o.name })} disabled={o.missing} onClick={() => add(o)}>{t("claude.chooseShort")}</Button>
                    </li>
                  ))}
                </ul>
              </div>
            );
          })}
          <Fixed title={t("claude.fixed.title")} body={t("claude.fixed.body")} options={fixed} open={search !== ""} />
          <Fixed title={t("claude.barred.title")} body={t("claude.barred.body")} options={barred} open={search !== ""} />
          <UnknownOption
            taken={(name) => name in draft.extra}
            onAdd={(name) => {
              change({ ...draft, extra: { ...draft.extra, [name]: { value: "", known: false } } });
              setFocus(fieldId(name));
            }}
          />
        </section>

        <section aria-labelledby="claude-command" className="space-y-2" data-testid="claude-command">
          <h3 id="claude-command" className="font-semibold">{t("claude.command")}</h3>
          <p className="text-muted-foreground">{t("claude.commandWhat")}</p>
          {preview.error && <p role="alert">{t("common.error", { message: preview.error.message })}</p>}
          {sameCommands(preview.data ?? []).map((group) => <Command key={group[0].start} group={group} />)}
        </section>
      </div>

      <footer className="space-y-2 border-t px-4 py-3 text-[12.5px]">
        {elsewhere.length > 0 && <div role="alert"><Notes notes={elsewhere} /></div>}
        {elsewhere.length === 0 && problems.length > 0 && <p role="alert">{t("claude.wrong")}</p>}
        <div className="flex flex-wrap items-center justify-between gap-2">
          <p role="status" className="min-w-0 text-muted-foreground">{message || (dirty ? t("claude.unsaved") : "")}</p>
          <Button hint={t("hint.saveOptions")} disabledHint={busy ? undefined : t("hint.nothingToSave")} variant="primary" disabled={busy || !dirty} onClick={trySave} data-testid="claude-save">{t("common.save")}</Button>
        </div>
      </footer>
    </>
  );
}

/** One chosen option: its name, what it does, its field and the way back. */
function Row({ name, what, notes, problems, onRemove, children }: {
  name: string; what: string; notes?: string[]; problems: ClaudeOptionNote[]; onRemove: () => void; children: React.ReactNode;
}) {
  const { t } = useTranslation();
  return (
    <div className="space-y-1.5 rounded-md border px-3 py-2" data-testid={`claude-chosen-${name}`}>
      <div className="flex items-start justify-between gap-3">
        <label htmlFor={fieldId(name)} className="min-w-0 font-mono text-xs font-medium [overflow-wrap:anywhere]">--{name}</label>
        <Button hint={t("hint.oneDefault")} className="shrink-0" aria-label={t("claude.defaultOf", { name })} onClick={onRemove}>{t("claude.default")}</Button>
      </div>
      <p id={`${fieldId(name)}-what`} className="[overflow-wrap:anywhere]">{what}</p>
      {children}
      {notes?.map((n) => <p key={n} className="text-muted-foreground">{n}</p>)}
      <div id={`${fieldId(name)}-problem`} role="alert" className="text-status-stuck-text [overflow-wrap:anywhere]">
        {problems.map((p) => <p key={p.message}>{p.message}</p>)}
      </div>
    </div>
  );
}

function ChosenOption({ name, info, value, problems, version, onChange, onRemove }: {
  name: string; info: ClaudeOptionInfo | undefined; value: string | boolean; problems: ClaudeOptionNote[]; version: string | null;
  onChange: (value: string | boolean) => void; onRemove: () => void;
}) {
  const { t } = useTranslation();
  const pick = useMutation({
    mutationFn: pickFolder,
    onSuccess: (r) => {
      if (r.folder) onChange([...String(value).split("\n").filter((l) => l.trim() !== ""), r.folder].join("\n"));
    },
  });
  const common = {
    id: fieldId(name),
    "aria-describedby": `${fieldId(name)}-what ${fieldId(name)}-problem`,
    "aria-invalid": problems.length > 0,
    className: FIELD,
  };

  let field: React.ReactNode;
  if (info?.kind === "flag" || typeof value === "boolean") {
    field = (
      <Tooltip text={t("hint.optionValue")}>
        <select {...common} value={String(value)} onChange={(e) => onChange(e.target.value === "true")}>
          <option value="true">{t("claude.on")}</option>
          {(info?.canBeOff || value === false) && <option value="false">{t("claude.off")}</option>}
        </select>
      </Tooltip>
    );
  } else if (info?.kind === "choice") {
    const choices = info.choices ?? [];
    field = (
      <Tooltip text={t("hint.optionValue")}>
        <select {...common} value={value} onChange={(e) => onChange(e.target.value)}>
          {!choices.includes(value) && <option value={value}>{value}</option>}
          {choices.map((c) => <option key={c} value={c}>{c}</option>)}
        </select>
      </Tooltip>
    );
  } else if (info?.kind === "list" || name === "append-system-prompt") {
    field = (
      <textarea
        {...common}
        rows={Math.min(6, Math.max(2, value.split("\n").length))}
        value={value}
        placeholder={info ? exampleOf(info) : undefined}
        onChange={(e) => onChange(e.target.value)}
        spellCheck={false}
      />
    );
  } else {
    field = (
      <input
        {...common}
        inputMode={info?.kind === "number" ? "decimal" : undefined}
        value={value}
        placeholder={info ? exampleOf(info) : undefined}
        onChange={(e) => onChange(e.target.value)}
        spellCheck={false}
      />
    );
  }

  const works = info && ([["run", info.run], ["window", info.window], ["console", info.console]] as const).filter(([, on]) => on).map(([s]) => t(`claude.start.${s}`));
  const notes = [
    ...(info?.kind === "list" ? [t("claude.perLine")] : []),
    ...(works && works.length < 3 ? [t("claude.onlyIn", { starts: works.join(", ") })] : []),
    ...(info?.missing ? [t("claude.missing", { version: version ?? "" })] : []),
  ];
  const picked = pick.error ? t("common.error", { message: pick.error.message }) : pick.data?.unavailable;
  return (
    <Row name={name} what={info?.what ?? t("claude.unknown.mark")} notes={notes} problems={problems} onRemove={onRemove}>
      {field}
      {name === "add-dir" && (
        <div className="flex flex-wrap items-center gap-2">
          <Button hint={t("hint.browse")} disabled={pick.isPending} onClick={() => pick.mutate("")}>{t("setup.folder.browse")}</Button>
          <span role="status" className="text-muted-foreground">{pick.isPending ? t("setup.folder.browsing") : picked}</span>
        </div>
      )}
    </Row>
  );
}

/** Options nobody can choose here, each with its reason. */
function Fixed({ title, body, options, open }: { title: string; body: string; options: ClaudeOptionInfo[]; open: boolean }) {
  if (options.length === 0) return null;
  return (
    <details key={String(open)} open={open} className="rounded-md border px-3 py-2">
      <summary className="cursor-pointer font-medium">{title}</summary>
      <p className="mt-2">{body}</p>
      <Notes notes={options.map((o) => ({ option: o.name, message: o.reason ?? o.what }))} named />
    </details>
  );
}

function UnknownOption({ taken, onAdd }: { taken: (name: string) => boolean; onAdd: (name: string) => void }) {
  const { t } = useTranslation();
  const [text, setText] = useState("");
  const name = text.trim().replace(/^-+/, "");
  const add = () => {
    if (!name || taken(name)) return;
    onAdd(name);
    setText("");
  };
  return (
    <details className="rounded-md border px-3 py-2">
      <summary className="cursor-pointer font-medium">{t("claude.unknown.title")}</summary>
      <p className="mt-2">{t("claude.unknown.body")}</p>
      <form
        className="mt-2 flex flex-wrap gap-2"
        onSubmit={(e) => {
          e.preventDefault();
          add();
        }}
      >
        <input aria-label={t("claude.unknown.name")} placeholder="--some-option" className={cn(FIELD, "flex-1")} value={text} onChange={(e) => setText(e.target.value)} spellCheck={false} />
        <Button hint={t("hint.unknownAdd")} disabledHint={t("hint.unknownName")} type="submit" disabled={!name || taken(name)}>{t("claude.unknown.add")}</Button>
      </form>
    </details>
  );
}

/** One finished command, with the starts it is for. */
function Command({ group }: { group: ClaudePreview[] }) {
  const { t } = useTranslation();
  const [copied, setCopied] = useState<"yes" | "no" | null>(null);
  const first = group[0];
  const title = group.map((p) => t(`claude.start.${p.start}`)).join(", ");
  const text = first.start === "console" ? consoleText(first, t("claude.consoleMode", { mode: first.mode ?? "" })) : first.line;
  const notes = unique(group.flatMap((p) => p.notes));
  // A reason without an option belongs to this start; the others stand at their fields.
  const why = first.problems.filter((p) => p.option === "");
  const copy = () => {
    navigator.clipboard.writeText(text ?? "").then(() => setCopied("yes"), () => setCopied("no"));
  };
  return (
    <div className="space-y-1.5 rounded-md border px-3 py-2" data-testid={`claude-command-${first.start}`}>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h4 className="font-medium">{title}</h4>
        {text && <Button hint={t("hint.copyCommand")} aria-label={t("claude.copyOf", { start: title })} onClick={copy}>{t("claude.copy")}</Button>}
      </div>
      {text && <pre tabIndex={0} aria-label={title} className="max-h-48 overflow-y-auto whitespace-pre-wrap font-mono text-xs [overflow-wrap:anywhere]">{text}</pre>}
      {first.line && first.shell && <p className="text-muted-foreground">{t(`claude.shell.${first.shell}`)}</p>}
      {!text && first.problems.length === 0 && <p>{t("claude.consoleNone")}</p>}
      {why.length > 0 && <Notes notes={why} />}
      {first.problems.length > why.length && <p>{t("claude.noCommand")}</p>}
      <p role="status" className="text-muted-foreground">{copied && t(copied === "yes" ? "claude.copied" : "claude.notCopied")}</p>
      {notes.length > 0 && <Notes notes={notes} />}
    </div>
  );
}

/** The console takes its options as data, not as a command line. */
function consoleText(p: ClaudePreview, mode: string): string | null {
  const parts = [p.console ? JSON.stringify(p.console, null, 2) : null, p.mode ? mode : null].filter((x) => x !== null);
  return parts.length > 0 ? parts.join("\n") : null;
}

function Notes({ notes, named = false }: { notes: ClaudeOptionNote[]; named?: boolean }) {
  return (
    <ul className="mt-1 list-disc space-y-0.5 pl-4 [overflow-wrap:anywhere]">
      {notes.map((n) => (
        <li key={`${n.option} ${n.message}`}>
          {named && <><code className="font-mono text-xs">{n.option.startsWith("-") ? n.option : `--${n.option}`}</code>: </>}
          {n.message}
        </li>
      ))}
    </ul>
  );
}

const unique = (notes: ClaudeOptionNote[]) => notes.filter((n, i) => notes.findIndex((m) => m.option === n.option && m.message === n.message) === i);

function useDebounced<T>(value: T, ms: number): T {
  const [settled, setSettled] = useState(value);
  useEffect(() => {
    const later = window.setTimeout(() => setSettled(value), ms);
    return () => window.clearTimeout(later);
  }, [value, ms]);
  return settled;
}
