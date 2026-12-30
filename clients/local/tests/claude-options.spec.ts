import { expect, test, type Page } from "@playwright/test";
import { mockConsole, stateWith, withoutHint } from "./mocks";

// CB-3617: Claude's start options are chosen from an explained list, and the finished command stands below.
type Choice = { options: Record<string, unknown>; extra: Record<string, string | null>; confirmed?: string[]; start?: string };

const option = (name: string, kind: string, what: string, more: object = {}) => ({
  name, group: "free", kind, what, example: null, reason: null, choices: null, run: true, window: true, console: true, missing: false, canBeOff: false, ...more,
});
const OPTIONS = [
  option("model", "text", "The model Claude uses. The model set on the board wins.", { example: "opus" }),
  option("effort", "choice", "How hard Claude thinks.", { example: "high", choices: ["low", "medium", "high", "xhigh", "max"] }),
  option("add-dir", "list", "One more folder the agent may read and write in.", { example: "D:\\Repos\\docs" }),
  option("disallowedTools", "list", "Tools Claude may not use.", { example: "WebFetch, Bash(git push *)" }),
  option("append-system-prompt", "text", "Text added to Claude's instructions.", { example: "Answer in short sentences." }),
  option("max-budget-usd", "number", "The most money one run may cost, in US dollars.", { example: "5", window: false }),
  option("chrome", "flag", "Claude in Chrome on or off.", { example: "true", console: false, canBeOff: true }),
  option("betas", "list", "Test features of the API.", { missing: true }),
  option("resume", "text", "Set by the client.", { group: "client", reason: "The client chooses the conversation." }),
  option("dangerously-skip-permissions", "text", "Not available here.", { group: "permissions", reason: "It switches the permission checks off." }),
];

/** A client that checks one value, the budget, and builds a command as the real one does. */
async function open(page: Page, start: { chosen?: Record<string, unknown>; runsWithOld?: boolean; oldArgs?: object | null; app?: string } = {}) {
  await mockConsole(page);
  const state = stateWith(1);
  state.agents[0].app = start.app ?? "claude-code";
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) => route.fulfill({ json: state }));
  await page.route(/\/api\/local\/(actions|agents\/[^/]+\/log)(\?.*)?$/, (route) => route.fulfill({ json: [] }));
  const s = { chosen: start.chosen ?? {}, extra: {} as Record<string, { value: string | null; version: string }>, oldArgs: start.oldArgs ?? null, saved: [] as Choice[], settled: [] as boolean[] };
  const wrong = (c: Choice) =>
    "max-budget-usd" in c.options && typeof c.options["max-budget-usd"] !== "number" ? [{ option: "max-budget-usd", message: "max-budget-usd: expected a number above 0." }] : [];
  await page.route(/\/claude-options$/, (route) => {
    if (route.request().method() === "PUT") {
      const c = route.request().postDataJSON() as Choice;
      s.saved.push(c);
      const problems = wrong(c);
      if (problems.length > 0) return route.fulfill({ status: 400, json: { status: 400, detail: problems[0].message, problems } });
      s.chosen = c.options;
      s.extra = Object.fromEntries(Object.entries(c.extra).map(([n, value]) => [n, { value, version: "2.1.358" }]));
      return route.fulfill({ json: { saved: true } });
    }
    return route.fulfill({
      json: {
        installed: { program: "/usr/bin/claude", version: "2.1.358", optionsRead: true }, options: OPTIONS, chosen: s.chosen, extra: s.extra,
        boardModel: null, runsWithOld: start.runsWithOld ?? false, oldArgs: s.oldArgs,
      },
    });
  });
  await page.route(/\/claude-options\/preview$/, (route) => {
    const c = route.request().postDataJSON() as Choice;
    const args = Object.entries(c.options).map(([n, v]) => `--${n}=${Array.isArray(v) ? v.join(",") : String(v)}`);
    const problems = wrong(c);
    const console = c.start === "console";
    const line = ["claude", ...args, ...(c.start === "window" ? [] : ["-p", c.start === "resume" ? "--resume" : "--session-id"]), "Bearer", "•••"].join(" ");
    return route.fulfill({
      json: { start: c.start, program: "claude", args: [], line: console || problems.length > 0 ? null : line, shell: console || problems.length > 0 ? null : "powershell", console: console && args.length > 0 ? { claudeCode: { options: c.options } } : null, mode: null, problems, notes: [] },
    });
  });
  await page.route(/\/claude-options\/old-args$/, (route) => {
    const { take } = route.request().postDataJSON() as { take: boolean };
    s.settled.push(take);
    if (take) s.chosen = { ...s.chosen, effort: "max" };
    s.oldArgs = null;
    return route.fulfill({ json: { saved: true } });
  });
  await page.goto("/#/agents");
  await page.getByRole("button", { name: "dev-agent", exact: true }).first().click();
  await expect(page.getByTestId("agent-drawer")).toBeVisible();
  return s;
}

const dialog = (page: Page) => page.getByTestId("claude-options");
const openOptions = async (page: Page) => {
  await page.getByTestId("action-start-options").click();
  await expect(dialog(page).getByRole("heading", { name: "Chosen options" })).toBeVisible();
  // CB-4059: the mouse still stands where the button was, beside or on a field: its hint would open and take the first Escape.
  await page.mouse.move(1, 1, { steps: 5 });
  await expect(page.locator("[data-slot=tooltip]")).toHaveCount(0);
};

test("options are chosen, seen in the command, saved, and there again", async ({ page }) => {
  const s = await open(page);
  await openOptions(page);
  await page.getByRole("searchbox", { name: "Search the options" }).fill("folder");
  await expect(page.getByRole("button", { name: "Choose effort" })).toHaveCount(0);
  await page.getByRole("button", { name: "Choose add-dir" }).click();
  await expect(page.getByLabel("--add-dir")).toBeFocused();
  await expect(page.getByLabel("--add-dir")).toHaveAttribute("placeholder", "D:\\Repos\\docs");
  await page.getByLabel("--add-dir").fill("D:\\My docs\nD:\\Repos\\docs");
  await page.getByRole("searchbox").fill("");
  await page.getByRole("button", { name: "Choose effort" }).click();
  await page.getByLabel("--effort").selectOption("max");
  await page.getByRole("button", { name: "Choose max-budget-usd" }).click();
  await page.getByLabel("--max-budget-usd").fill("5");

  // A new and a continued run differ, so each has its command; no key is shown.
  await expect(page.getByTestId("claude-command-run")).toContainText("--effort=max");
  await expect(page.getByTestId("claude-command-resume")).toContainText("--resume");
  await expect(page.getByTestId("claude-command-console")).toContainText('"effort": "max"');
  await expect(page.getByTestId("claude-command-run")).toContainText("•••");
  // CB-3879: each shell reads quotes in its own way, so the page names the one the line is for.
  await expect(page.getByTestId("claude-command-run")).toContainText("To paste into PowerShell, not into the Command Prompt (cmd).");
  await expect(page.getByTestId("claude-command-console")).not.toContainText("To paste into");

  await page.getByTestId("claude-save").click();
  await expect(dialog(page)).toContainText("Saved. It counts from the next run.");
  expect(s.saved).toEqual([{ options: { "add-dir": ["D:\\My docs", "D:\\Repos\\docs"], effort: "max", "max-budget-usd": 5 }, extra: {}, confirmed: [] }]);

  await page.getByTestId("claude-close").click();
  await openOptions(page);
  await expect(page.getByLabel("--add-dir")).toHaveValue("D:\\My docs\nD:\\Repos\\docs");
  await expect(page.getByLabel("--effort")).toHaveValue("max");

  await page.getByRole("button", { name: "Back to default: effort" }).click();
  await expect(page.getByLabel("--effort")).toHaveCount(0);
  await page.getByRole("button", { name: "All back to default" }).click();
  await page.getByTestId("claude-save").click();
  await expect.poll(() => s.saved.length).toBe(2);
  expect(s.saved[1].options).toEqual({});
});

test("a wrong value and an empty one stand at their field, and nothing is saved", async ({ page }) => {
  const s = await open(page);
  await openOptions(page);
  await page.getByRole("button", { name: "Choose max-budget-usd" }).click();
  await page.getByTestId("claude-save").click();
  const row = page.getByTestId("claude-chosen-max-budget-usd");
  await expect(row.getByRole("alert")).toHaveText("Fill this in, or go back to the default.");
  expect(s.saved).toEqual([]);

  await page.getByLabel("--max-budget-usd").fill("five");
  await expect(row.getByRole("alert")).toHaveText("max-budget-usd: expected a number above 0.");
  await expect(page.getByLabel("--max-budget-usd")).toHaveAttribute("aria-invalid", "true");
  await expect(page.getByTestId("claude-command")).toContainText("No command yet");
  await page.getByTestId("claude-save").click();
  await expect.poll(() => s.saved.length).toBe(1);
  await expect(row.getByRole("alert")).toHaveText("max-budget-usd: expected a number above 0.");
  expect(s.chosen).toEqual({});
});

test("what the client sets and what skips the checks is named with its reason and can't be chosen", async ({ page }) => {
  await open(page);
  await openOptions(page);
  await page.getByText("Set by the client", { exact: true }).click();
  await expect(dialog(page)).toContainText("The client chooses the conversation.");
  await page.getByText("Skips or widens the permission checks").click();
  await expect(dialog(page)).toContainText("Bypass mode is not a start option");
  await expect(page.getByRole("button", { name: /Choose (resume|dangerously)/ })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Choose betas" })).toBeDisabled();
  expect(await withoutHint(page)).toEqual([]);
  await expect(dialog(page)).toContainText("The installed Claude Code (2.1.358) doesn't have this option.");
});

test("an option the client does not know is saved with the person's yes, which a new value takes back", async ({ page }) => {
  const s = await open(page);
  await openOptions(page);
  await page.getByText("An option that is not in the list").click();
  await page.getByLabel("Name of the option").fill("--new-thing");
  await page.getByRole("button", { name: "Add", exact: true }).click();
  const yes = page.getByRole("checkbox", { name: /I know what this option does/ });
  await yes.check();
  await page.getByLabel("Value of new-thing").fill("7");
  await expect(yes).not.toBeChecked();
  await yes.check();
  await page.getByTestId("claude-save").click();
  await expect.poll(() => s.saved.length).toBe(1);
  expect(s.saved[0]).toEqual({ options: {}, extra: { "new-thing": "7" }, confirmed: ["new-thing"] });
});

test("the old text is offered once, and a running session with old options is said", async ({ page }) => {
  const s = await open(page, {
    runsWithOld: true,
    oldArgs: { text: "--effort max --settings x.json", offered: { effort: "max" }, notTaken: [{ option: "--settings x.json", message: "It can't be chosen." }] },
  });
  await openOptions(page);
  await expect(page.getByTestId("claude-runs-old")).toContainText("still has the options from before the last change");
  await expect(page.getByTestId("claude-old-args")).toContainText("--settings x.json: It can't be chosen.");
  await page.getByRole("button", { name: "Take them over" }).click();
  await expect(page.getByTestId("claude-old-args")).toHaveCount(0);
  await expect(page.getByLabel("--effort")).toHaveValue("max");
  expect(s.settled).toEqual([true]);
});

test("closing with unsaved changes asks first, also with Escape", async ({ page }) => {
  await open(page, { chosen: { effort: "low" } });
  await openOptions(page);
  await page.getByLabel("--effort").selectOption("high");
  await page.keyboard.press("Escape");
  await expect(page.getByRole("dialog", { name: "Close without saving?" })).toBeVisible();
  await page.getByTestId("confirm-cancel").click();
  await expect(page.getByLabel("--effort")).toHaveValue("high");
  await page.getByTestId("claude-close").click();
  await page.getByTestId("confirm-yes").click();
  await expect(dialog(page)).toHaveCount(0);
  await expect(page.getByTestId("agent-drawer")).toBeVisible();
});

test("CB-4059: an Escape in the same moment as a change asks too", async ({ page }) => {
  await open(page, { chosen: { effort: "low" } });
  await openOptions(page);
  await page.getByLabel("--effort").evaluate((el: HTMLSelectElement) => {
    el.value = "high";
    el.dispatchEvent(new Event("change", { bubbles: true }));
    document.activeElement!.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true }));
  });
  await expect(page.getByRole("dialog", { name: "Close without saving?" })).toBeVisible();
  await expect(dialog(page)).toBeVisible();
});

test("only a Claude Code agent has start options", async ({ page }) => {
  await open(page, { app: "kilo" });
  await expect(page.getByTestId("action-send-message")).toBeVisible();
  await expect(page.getByTestId("action-start-options")).toHaveCount(0);
});

test("the page works by keyboard and fits a phone's width", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await open(page, { chosen: { "append-system-prompt": "x".repeat(300) } });
  await page.getByTestId("action-start-options").focus();
  await page.keyboard.press("Enter");
  await page.getByRole("button", { name: "Choose effort" }).focus();
  await page.keyboard.press("Enter");
  await expect(page.getByLabel("--effort")).toBeFocused();
  await expect(page.getByTestId("claude-command-run")).toContainText("--effort=high");
  expect(await dialog(page).evaluate((e) => [e, ...e.querySelectorAll("*")].every((x) => x.getBoundingClientRect().right <= window.innerWidth))).toBe(true);
});
