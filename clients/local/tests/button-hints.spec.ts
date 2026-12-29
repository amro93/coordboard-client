import { expect, test, type Page } from "@playwright/test";
import { mockConsole, stateWith, withoutHint } from "./mocks";

// CB-3475 (as CB-3473 on the board): every button and list of the local page says what it does.

const ROUTES = ["overview", "alerts", "dashboards", "agents", "sessions", "inboxes", "traffic", "doctor", "logs", "devices", "policies", "audit"];

const tooltip = (page: Page) => page.locator('[data-slot="tooltip"]');

async function open(page: Page, path: string) {
  await mockConsole(page);
  await page.route("**/api/local/actions**", (route) => route.fulfill({ json: [] }));
  await page.route("**/api/local/agents/dev-agent/log**", (route) => route.fulfill({ json: [] }));
  await page.goto(path);
  await expect(page.getByRole("button", { name: "Appearance" })).toBeVisible();
}

async function openDrawer(page: Page) {
  await page.getByRole("button", { name: "dev-agent" }).click();
  await expect(page.getByTestId("action-pause")).toBeVisible();
}

for (const route of ROUTES) {
  test(`${route}: every button and list says what it does`, async ({ page }) => {
    await open(page, `/#/${route}`);
    await expect(page.getByRole("heading", { level: 2 }).first()).toBeVisible();
    if (route === "doctor") await expect(page.getByTestId("restart-orphaned-bridge:dev-agent")).toBeVisible();
    if (route === "logs") await expect(page.getByRole("group", { name: "Level" })).toBeVisible();
    if (route === "devices") {
      await expect(page.getByTestId("cli-use-kilo-Kilo Desktop")).toBeVisible();
      await page.getByRole("button", { name: "Add a project" }).first().click();
      await page.getByRole("button", { name: "Server and project" }).click();
    }
    expect(await withoutHint(page)).toEqual([]);
  });
}

test("the agent's drawer and the appearance settings: every button and list says what it does", async ({ page }) => {
  await open(page, "/#/agents");
  await page.getByRole("button", { name: "Appearance" }).click();
  await expect(page.locator("#appearance-font")).toBeVisible();
  expect(await withoutHint(page)).toEqual([]);
  await openDrawer(page);
  expect(await withoutHint(page)).toEqual([]);
});

test("it comes on hover and at once with the keyboard; the first Escape closes it, the next one the drawer; it stays inside 360 px", async ({ page }) => {
  await page.setViewportSize({ width: 360, height: 740 });
  await open(page, "/#/agents");
  await openDrawer(page);
  for (const id of ["action-pause", "action-kill", "action-send-message"]) {
    const button = page.getByTestId(id);
    await button.hover();
    await expect(tooltip(page)).toBeVisible();
    const tip = (await tooltip(page).boundingBox())!;
    const at = (await button.boundingBox())!;
    expect(tip.x).toBeGreaterThanOrEqual(0);
    expect(tip.x + tip.width).toBeLessThanOrEqual(360);
    expect(tip.y + tip.height <= at.y || tip.y >= at.y + at.height).toBe(true);
    await page.mouse.move(1, 1, { steps: 5 }); // a real mouse leaves in steps; one jump leaves the text open
    await expect(tooltip(page)).toHaveCount(0);
  }
  await page.getByTestId("action-interrupt").focus();
  await page.keyboard.press("Tab");
  await expect(page.getByTestId("action-send-message")).toBeFocused();
  await expect(tooltip(page)).toContainText("The agent reads your message at its next turn.");
  await page.keyboard.press("Escape");
  await expect(tooltip(page)).toHaveCount(0);
  await expect(page.getByTestId("agent-drawer")).toBeVisible();
  await page.keyboard.press("Escape");
  await expect(page.getByTestId("agent-drawer")).toHaveCount(0);
});

test("CB-3840: in the Appearance panel the first Escape closes only the hint, the next one the panel", async ({ page }) => {
  await open(page, "/");
  const opener = page.getByRole("button", { name: "Appearance" });
  const panel = page.getByTestId("appearance-section");
  await opener.click();
  await page.keyboard.press("Tab");
  const light = panel.getByRole("button", { name: "Light" });
  await expect(light).toBeFocused();
  await expect(tooltip(page)).toBeVisible();
  await page.keyboard.press("Escape");
  await expect(tooltip(page)).toHaveCount(0);
  await expect(panel).toBeVisible();
  await expect(light).toBeFocused();
  await page.keyboard.press("Escape");
  await expect(panel).toHaveCount(0);
  await expect(opener).toBeFocused();
});

test("a grey button gives its reason to the mouse and the keyboard, and does nothing", async ({ page }) => {
  await open(page, "/#/agents");
  const idle = stateWith(1);
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) =>
    route.fulfill({ json: { ...idle, agents: idle.agents.map((a) => ({ ...a, status: "idle", statusDetail: null, runningRunId: null })) } }),
  );
  await page.reload();
  await openDrawer(page);
  const stop = page.getByTestId("action-stop");
  await expect(stop).toBeDisabled();
  await stop.hover({ force: true });
  await expect(tooltip(page)).toContainText("The agent isn't doing anything now.");
  await stop.click({ force: true });
  await stop.focus();
  await page.keyboard.press("Enter");
  await expect(page.getByTestId("confirm-yes")).toHaveCount(0);
});

test("a phone shows no such text, so the question before an action says what it does", async ({ page }) => {
  await page.setViewportSize({ width: 360, height: 740 });
  await open(page, "/#/agents");
  await openDrawer(page);
  await page.getByTestId("action-kill").click();
  await expect(page.getByRole("dialog", { name: /Kill/ })).toContainText("Ends the agent's run at once, without waiting for it.");
});
