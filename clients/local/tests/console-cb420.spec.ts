import { expect, test, type Page } from "@playwright/test";
import AxeBuilder from "@axe-core/playwright";
import { cardCommands, mockConsole } from "./mocks";

// CB-420: the console's Logs (filters, search, export), Audit and Policies pages.

async function open(page: Page, name: string) {
  // CB-634: the axe scans below run in the light theme explicitly; a previous test must not decide it.
  await page.addInitScript(() => localStorage.setItem("coordboard.console.theme", "light"));
  await mockConsole(page);
  await page.goto("/");
  await page.getByRole("navigation", { name: "Console pages" }).first().getByRole("link", { name }).first().click();
  await expect(page.getByRole("heading", { name, level: 2, exact: true })).toBeVisible();
}

async function expectAccessible(page: Page) {
  const results = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
  const serious = results.violations.filter((v) => v.impact === "serious" || v.impact === "critical");
  expect(serious, JSON.stringify(serious.map((v) => ({ id: v.id, impact: v.impact, help: v.help })), null, 2)).toEqual([]);
}

test.describe("console logs, audit and policies (CB-420)", () => {
  test("Logs: the live log filters by level, agent and kind, searches, and exports with the filters", async ({ page }) => {
    await open(page, "Logs");
    const log = page.getByRole("log", { name: "Live log" });
    await expect(log).toContainText("run failed: exit 1");
    await expect(log).toContainText("signed in");
    await expect(page.getByText("3 of 3 lines")).toBeVisible();

    await page.getByRole("group", { name: "Level" }).getByRole("button", { name: "Errors" }).click();
    await expect(log).toContainText("run failed: exit 1");
    await expect(log).not.toContainText("back-off 30 s");
    await expect(page.getByText("1 of 3 lines")).toBeVisible();

    const exportLink = page.getByRole("link", { name: "Export CSV" });
    await expect(exportLink).toHaveAttribute("href", /\/api\/local\/logs\?level=error&format=csv$/);

    await page.getByRole("group", { name: "Level" }).getByRole("button", { name: "All" }).click();
    await page.getByRole("group", { name: "Agent" }).getByRole("button", { name: "dev-agent" }).click();
    await expect(log).not.toContainText("signed in");
    await page.getByRole("group", { name: "Kind" }).getByRole("button", { name: "backoff" }).click();
    await expect(page.getByText("1 of 3 lines")).toBeVisible();
    await expect(exportLink).toHaveAttribute("href", /agent=dev-agent&kind=backoff&format=csv$/);

    await page.getByRole("group", { name: "Agent" }).getByRole("button", { name: "All" }).click();
    await page.getByRole("group", { name: "Kind" }).getByRole("button", { name: "All" }).click();
    await page.getByRole("searchbox", { name: "Search the log" }).fill("SIGNED");
    await expect(log).toContainText("signed in");
    await expect(page.getByText("1 of 3 lines")).toBeVisible();
    await page.getByRole("searchbox", { name: "Search the log" }).fill("nothing like this");
    await expect(log).toContainText("No line matches the filters.");

    // The export is a download of the client's CSV.
    await expect(exportLink).toHaveAttribute("download", "");
    await expectAccessible(page);
  });

  test("Audit: every console action with who, target and result, filtered and exported", async ({ page }) => {
    await open(page, "Audit");
    const table = page.getByRole("table");
    await expect(table).toContainText("rotate-key");
    await expect(table).toContainText("This device");
    await expect(table).toContainText("dev-agent");
    await expect(table).toContainText("amro (console)");
    await expect(table.getByRole("row")).toHaveCount(4);

    await page.getByRole("group", { name: "Result" }).getByRole("button", { name: "Failed" }).click();
    await expect(table.getByRole("row")).toHaveCount(2);
    await expect(table).toContainText("ghost");
    await expect(table).not.toContainText("rotate-key");
    await expect(page.getByRole("link", { name: "Export CSV" })).toHaveAttribute("href", /\/api\/local\/audit\?result=failed&format=csv$/);

    await page.getByRole("group", { name: "Result" }).getByRole("button", { name: "All" }).click();
    await page.getByRole("group", { name: "Target" }).getByRole("button", { name: "This device" }).click();
    await expect(table.getByRole("row")).toHaveCount(2);
    await expect(table).toContainText("rotate-key");
    await page.getByRole("group", { name: "Target" }).getByRole("button", { name: "Agents" }).click();
    const failed = page.getByRole("group", { name: "Result" }).getByRole("button", { name: "Failed" });
    await failed.click();
    // CB-634: the chip transitions its colours; axe must see the final theme value, not a mid-transition frame.
    await expect(failed).toHaveCSS("color", "rgb(255, 255, 255)");
    await expect(page.getByText("No console actions yet.")).toBeVisible();
    await expectAccessible(page);
  });

  test("CB-3814: a command that can't be allowed is to be changed on the board, no approve line for its card", async ({ page }) => {
    await open(page, "Policies");
    const never = { gate: "smoke", text: "dotnet test", allowed: false, cannotAllow: "it has a line break" };
    await page.route(/\/api\/local\/card-commands(\?.*)?$/, (route) =>
      route.fulfill({ json: { ...cardCommands, waiting: cardCommands.waiting.map((w) => ({ ...w, commands: [...w.commands, never] })) } }));
    await page.reload();
    const waiting = page.getByTestId("commands-waiting");
    await expect(waiting).toContainText("smoke: can't be allowed: it has a line break");
    await expect(waiting).toContainText("Change that command on the board");
    await expect(waiting).not.toContainText("card-commands approve");
  });

  test("Policies: the limits, each agent's app, model, roles and switches, and the CLI self-check", async ({ page }) => {
    await open(page, "Policies");
    const limits = page.locator("section", { has: page.getByRole("heading", { name: "Limits on this machine" }) });
    await expect(limits).toContainText("150.0k");
    await expect(limits).toContainText("60 minutes");
    await expect(limits).toContainText("kilo: 3");

    const agents = page.locator("section", { has: page.getByRole("heading", { name: "Agents", exact: true }) });
    await expect(agents).toContainText("dev-agent");
    await expect(agents).toContainText("deepseek");
    await expect(agents).toContainText("builder_fullstack");
    await expect(agents).toContainText("D:/work/dev");

    // CB-3067: the commands from the board that may run here, and the card that waits, with what to type. No button.
    const commands = page.locator("section", { has: page.getByRole("heading", { name: "Commands from the board" }) });
    await expect(commands).toContainText("run on Office PC only after you allowed their exact text here");
    await expect(commands.getByTestId("commands-waiting")).toContainText("BIM-12 waits for your yes");
    await expect(commands.getByTestId("commands-waiting")).toContainText("test: dotnet test --filter Smoke");
    await expect(commands.getByTestId("commands-waiting")).not.toContainText("build: dotnet build");
    await expect(commands.getByTestId("commands-waiting")).toContainText("coordboard-client card-commands approve BIM-12");
    await expect(commands).toContainText("Allowed for this project");
    await expect(commands.getByRole("button")).toHaveCount(0);

    const clis = page.locator("section", { has: page.getByRole("heading", { name: "Agent CLIs" }) });
    await expect(clis).toContainText("Disabled: claude not found");
    await expect(clis).toContainText("kilo 1.2.3");
    await expectAccessible(page);
  });
});
