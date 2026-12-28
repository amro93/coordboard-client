import type { ClaudeChoice, ClaudeOptionInfo, ClaudeOptionsState, ClaudePreview, ClaudeValue } from "@/api/local";

/** CB-3617: what the person has in the fields; a list is one entry per line, so a comma inside an entry stays in it. */
export type Draft = { options: Record<string, string | boolean>; extra: Record<string, { value: string; known: boolean }> };

/** The groups of the list, in the page's order; an option a newer client adds goes to the last one. */
export const OPTION_GROUPS = ["thinking", "words", "access", "other"] as const;
export type OptionGroup = (typeof OPTION_GROUPS)[number];

const GROUP_OF: Record<string, OptionGroup> = {
  model: "thinking",
  effort: "thinking",
  "fallback-model": "thinking",
  agent: "thinking",
  autocompact: "thinking",
  "max-budget-usd": "thinking",
  "append-system-prompt": "words",
  name: "words",
  "add-dir": "access",
  tools: "access",
  allowedTools: "access",
  disallowedTools: "access",
  "strict-mcp-config": "access",
  "permission-mode": "access",
  "disable-slash-commands": "access",
  chrome: "access",
  ide: "access",
};

export const groupOf = (o: ClaudeOptionInfo): OptionGroup => GROUP_OF[o.name] ?? "other";

/** An example as the field takes it: a list one entry per line. */
export const exampleOf = (o: ClaudeOptionInfo) => (o.kind === "list" ? (o.example ?? "").split(", ").join("\n") : (o.example ?? ""));

/** What a field starts with when its option is chosen. */
export function firstValue(o: ClaudeOptionInfo): string | boolean {
  if (o.kind === "flag") return true;
  if (o.kind !== "choice") return "";
  return o.example && o.choices?.includes(o.example) ? o.example : (o.choices?.[0] ?? "");
}

const shown = (v: ClaudeValue): string | boolean => (typeof v === "boolean" ? v : Array.isArray(v) ? v.join("\n") : String(v));

export function draftOf(state: ClaudeOptionsState): Draft {
  return {
    options: Object.fromEntries(Object.entries(state.chosen).map(([name, v]) => [name, shown(v)])),
    // A yes to an unknown option counts for the installed version only.
    extra: Object.fromEntries(
      Object.entries(state.extra).map(([name, e]) => [name, { value: e.value ?? "", known: e.version !== null && e.version === state.installed.version }]),
    ),
  };
}

export const isBlank = (v: string | boolean) => typeof v === "string" && v.trim() === "";

/** What the client gets. A field nobody filled in yet is left out; saving asks for it first. */
export function choiceOf(draft: Draft, infos: ClaudeOptionInfo[]): ClaudeChoice {
  const kinds = new Map(infos.map((o) => [o.name, o.kind]));
  const options: Record<string, ClaudeValue> = {};
  for (const [name, v] of Object.entries(draft.options)) {
    if (typeof v === "boolean") options[name] = v;
    else if (!isBlank(v)) options[name] = valueOf(kinds.get(name), v);
  }
  const extra = Object.fromEntries(Object.entries(draft.extra).map(([name, e]) => [name, e.value.trim() === "" ? null : e.value]));
  return { options, extra };
}

function valueOf(kind: ClaudeOptionInfo["kind"] | undefined, text: string): ClaudeValue {
  if (kind === "list") return text.split("\n").map((l) => l.trim()).filter((l) => l !== "");
  // What is no number goes as it is: the client names the field and what it expects.
  if (kind === "number") return Number.isFinite(Number(text)) ? Number(text) : text;
  return kind === "text" ? text : text.trim();
}

/** Whether an option or its explanation has every word of the search. */
export function matches(o: ClaudeOptionInfo, search: string): boolean {
  const text = `--${o.name} ${o.what} ${o.reason ?? ""}`.toLowerCase();
  return search.toLowerCase().split(/\s+/).every((w) => text.includes(w));
}

/** The starts with the same command stand together, so only what differs is shown. */
export function sameCommands(previews: ClaudePreview[]): ClaudePreview[][] {
  const groups = new Map<string, ClaudePreview[]>();
  for (const p of previews) {
    const key = JSON.stringify([p.start === "console", p.line, p.console, p.mode, p.problems]);
    groups.set(key, [...(groups.get(key) ?? []), p]);
  }
  return [...groups.values()];
}
