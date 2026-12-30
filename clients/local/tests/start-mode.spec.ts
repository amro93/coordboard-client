import { expect, test, type Page } from "@playwright/test";
import { mockConsole, state, withoutHint } from "./mocks";

// CB-3615: before a Claude Code agent starts, the client's own page asks: with permission checks, or bypass mode? It takes
// "with checks" itself; bypass opens the board, where the person confirms it.

const BOARD = "https://board.test/projects/BIM";

async function open(page: Page, startMode: "checks" | "bypass" | null, runsAsRoot = false) {
  await mockConsole(page);
  const calls: string[] = [];
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) => route.fulfill({
    json: { ...state, device: { ...state.device, projectUrl: BOARD, runsAsRoot }, agents: state.agents.map((a) => ({ ...a, startMode })) },
  }));
  await page.route(/\/api\/local\/agents\/dev-agent\/(wake|fresh|with-checks)(\?.*)?$/, async (route) => {
    calls.push(route.request().url().split("?")[0].split("/").pop()!);
    await route.fulfill({ json: { ok: true, result: "Started" } });
  });
  await page.goto("/#/agents");
  await page.getByRole("button", { name: "dev-agent" }).click();
  return { calls, drawer: page.getByTestId("agent-drawer"), question: page.getByTestId("start-mode") };
}

test("Start asks; with checks stores the answer first and then starts", async ({ page }) => {
  const { calls, drawer, question } = await open(page, "checks");
  await expect(drawer.getByTestId("drawer-start-mode")).toHaveText("with permission checks");
  await drawer.getByRole("button", { name: "Start / resume" }).click();
  await expect(question).toContainText("Last time: with permission checks.");
  await expect(question.getByTestId("start-mode-checks")).toBeFocused();
  expect(await withoutHint(page)).toEqual([]);
  expect(calls).toEqual([]);
  await question.getByTestId("start-mode-checks").click();
  await expect.poll(() => calls).toEqual(["with-checks", "wake"]);
});

test("closing the question starts nothing, by button and by Escape", async ({ page }) => {
  const { calls, drawer, question } = await open(page, "checks");
  await drawer.getByRole("button", { name: "Start / resume" }).click();
  await question.getByTestId("start-mode-cancel").click();
  await expect(question).toHaveCount(0);
  await drawer.getByRole("button", { name: "Start / resume" }).click();
  await page.keyboard.press("Escape");
  await expect(question).toHaveCount(0);
  expect(calls).toEqual([]);
});

test("CB-4349: where the client runs as root, bypass is grey and the question says why", async ({ page }) => {
  const { calls, drawer, question } = await open(page, "checks", true);
  await drawer.getByRole("button", { name: "Start / resume" }).click();
  await expect(question).toContainText("this client runs as root");
  await expect(question.getByRole("button", { name: "Bypass mode" })).toBeDisabled();
  await expect(question.getByRole("link")).toHaveCount(0);
  expect(await withoutHint(page)).toEqual([]);
  await question.getByTestId("start-mode-checks").click();
  await expect.poll(() => calls).toEqual(["with-checks", "wake"]);
});

test("bypass is chosen on the board: the page links there and starts nothing", async ({ page }) => {
  const { calls, drawer, question } = await open(page, "checks");
  await drawer.getByRole("button", { name: "Start / resume" }).click();
  await expect(question.getByTestId("start-mode-bypass")).toHaveAttribute("href", `${BOARD}/team/dev-agent`);
  expect(calls).toEqual([]);
});

test("an agent in bypass mode is marked, and Back to checks starts nothing", async ({ page }) => {
  const { calls, drawer } = await open(page, "bypass");
  await expect(drawer.getByTestId("drawer-start-mode")).toContainText("in bypass mode");
  await drawer.getByTestId("start-mode-back").click();
  await expect.poll(() => calls).toEqual(["with-checks"]);
});

test("an agent of another app starts without the question", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 800 });
  const other = await open(page, null);
  await other.drawer.getByRole("button", { name: "Start / resume" }).click();
  await expect(other.question).toHaveCount(0);
  await expect.poll(() => other.calls).toEqual(["wake"]);
});

test("the question fits a phone", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 800 });
  const { drawer, question } = await open(page, "bypass");
  await drawer.getByRole("button", { name: "Start / resume" }).click();
  await expect(question).toBeInViewport({ ratio: 1 });
  // The list of agents behind it is wider than a phone; what counts here is the question.
  expect(await question.evaluate((e) => e.scrollWidth <= e.clientWidth)).toBe(true);
});
