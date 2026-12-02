import { expect, test } from "@playwright/test";
import AxeBuilder from "@axe-core/playwright";
import { mockConsole } from "./mocks";

test.describe("console shell", () => {
  test("shows the navigation, the header and the Overview from the metrics stream", async ({ page }) => {
    await mockConsole(page);
    await page.goto("/");

    await expect(page.getByRole("heading", { name: "coordboard console", level: 1 })).toBeVisible();
    for (const label of ["Overview", "Agents", "Sessions", "Inboxes", "Traffic", "Doctor", "Logs", "Devices", "Policies", "Audit"]) {
      await expect(page.getByRole("navigation", { name: "Console pages" }).first().getByRole("link", { name: label }).first()).toBeVisible();
    }

    // Header: project, device and the live connection/metrics indicators.
    await expect(page.getByRole("banner")).toContainText("BIM");
    await expect(page.getByRole("banner")).toContainText("dev-laptop");
    await expect(page.getByRole("banner")).toContainText("connected");
    await expect(page.getByRole("banner")).toContainText("metrics live");

    // The Overview reads the last hour, then the stream's point raises calls 20 -> 25 without polling.
    await expect(page.getByRole("heading", { name: "Overview", level: 2 })).toBeVisible();
    await expect(page.getByTestId("kpi-calls")).toContainText("Tool calls");
    await expect(page.getByTestId("kpi-calls")).toContainText("25");
    await expect(page.getByTestId("kpi-errors")).toContainText("3");
    await expect(page.getByTestId("kpi-runs")).toContainText("10");
    await expect(page.getByTestId("kpi-agents")).toContainText("1");

    // The charts have accessible names; the timeline shows the agent.
    await expect(page.getByRole("img", { name: /calls and errors per minute/i })).toBeVisible();
    await expect(page.getByRole("img", { name: /average wait time in milliseconds/i })).toBeVisible();
    await expect(page.getByRole("img", { name: /input and output tokens per agent/i })).toBeVisible();
    await expect(page.getByRole("img", { name: /timeline of agent activity/i })).toBeVisible();
    await expect(page.getByRole("img", { name: /timeline of agent activity/i })).toContainText("dev-agent");
  });

  test("navigates pages with real links and the URL hash", async ({ page }) => {
    await mockConsole(page);
    await page.goto("/");

    await page.getByRole("navigation", { name: "Console pages" }).first().getByRole("link", { name: "Agents" }).first().click();
    await expect(page).toHaveURL(/#\/agents$/);
    await expect(page.getByRole("heading", { name: "Agents", level: 2 }).first()).toBeVisible();
    await expect(page.getByRole("table").first()).toContainText("dev-agent");

    // The run history (RunsTable) is kept on the Agents page, all agents when none is selected.
    const runsCard = page.locator("section", { has: page.getByRole("heading", { name: "Runs", level: 2 }) });
    await expect(runsCard).toContainText("dev-agent");
    await expect(runsCard).toContainText("ok");

    await page.getByRole("navigation", { name: "Console pages" }).first().getByRole("link", { name: "Devices" }).first().click();
    await expect(page.getByRole("heading", { name: "Devices", level: 2 })).toBeVisible();

    await page.getByRole("navigation", { name: "Console pages" }).first().getByRole("link", { name: "Overview" }).first().click();
    await expect(page.getByRole("heading", { name: "Overview", level: 2 })).toBeVisible();
  });

  test("switches the theme and remembers it", async ({ page }) => {
    await mockConsole(page);
    await page.goto("/");

    await expect(page.locator("html")).not.toHaveClass(/dark/);
    await page.getByRole("button", { name: "Switch to the dark theme" }).click();
    await expect(page.locator("html")).toHaveClass(/dark/);
    await expect(page.getByRole("button", { name: "Switch to the light theme" })).toBeVisible();
    await expect.poll(() => page.evaluate(() => localStorage.getItem("coordboard.console.theme"))).toBe("dark");

    await page.reload();
    await expect(page.locator("html")).toHaveClass(/dark/);
    await page.getByRole("button", { name: "Switch to the light theme" }).click();
    await expect(page.locator("html")).not.toHaveClass(/dark/);
  });

  test("shows an explicit empty state when there are no metrics", async ({ page }) => {
    await mockConsole(page, { empty: true });
    await page.goto("/");
    await expect(page.getByText(/No metrics in the last hour yet/).first()).toBeVisible();
  });

  test("has no serious or critical accessibility violations", async ({ page }) => {
    await mockConsole(page);
    await page.goto("/");
    await expect(page.getByRole("heading", { name: "Overview", level: 2 })).toBeVisible();

    const results = await new AxeBuilder({ page })
      .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"])
      .analyze();
    const serious = results.violations.filter((v) => v.impact === "serious" || v.impact === "critical");
    expect(serious, JSON.stringify(serious.map((v) => ({ id: v.id, impact: v.impact, help: v.help })), null, 2)).toEqual([]);
  });

  test("renders CB-417's Live sessions page in the shell and is accessible", async ({ page }) => {
    await mockConsole(page);
    await page.goto("/");
    await page.getByRole("navigation", { name: "Console pages" }).first().getByRole("link", { name: "Sessions" }).first().click();
    await expect(page).toHaveURL(/#\/sessions$/);
    await expect(page.getByRole("heading", { name: "Sessions", level: 2, exact: true })).toBeVisible();
    await expect(page.getByTestId("live-sessions")).toContainText("No live session");

    const results = await new AxeBuilder({ page })
      .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"])
      .analyze();
    const serious = results.violations.filter((v) => v.impact === "serious" || v.impact === "critical");
    expect(serious, JSON.stringify(serious.map((v) => ({ id: v.id, impact: v.impact, help: v.help })), null, 2)).toEqual([]);
  });

  test("renders CB-418's Inboxes and Traffic pages in the shell", async ({ page }) => {
    await mockConsole(page);
    await page.goto("/");
    const nav = page.getByRole("navigation", { name: "Console pages" }).first();
    await nav.getByRole("link", { name: "Inboxes" }).first().click();
    await expect(page).toHaveURL(/#\/inboxes$/);
    await expect(page.getByRole("heading", { name: "Inboxes", level: 2, exact: true })).toBeVisible();
    await expect(page.getByTestId("inbox-dev-agent")).toContainText("Which option?");

    await nav.getByRole("link", { name: "Traffic" }).first().click();
    await expect(page).toHaveURL(/#\/traffic$/);
    await expect(page.getByRole("heading", { name: "Traffic", level: 2, exact: true })).toBeVisible();

    const results = await new AxeBuilder({ page })
      .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"])
      .analyze();
    const serious = results.violations.filter((v) => v.impact === "serious" || v.impact === "critical");
    expect(serious, JSON.stringify(serious.map((v) => ({ id: v.id, impact: v.impact, help: v.help })), null, 2)).toEqual([]);
  });
});