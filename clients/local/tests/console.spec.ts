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
    await page.getByRole("button", { name: "Appearance" }).click();
    await expect(page.getByRole("region", { name: "Appearance" })).toBeVisible();
    await page.getByRole("button", { name: "Dark", exact: true }).click();
    await expect(page.locator("html")).toHaveClass(/dark/);
    await expect.poll(() => page.evaluate(() => localStorage.getItem("fsh.theme"))).toBe("dark");

    await page.reload();
    await expect(page.locator("html")).toHaveClass(/dark/);
    await page.getByRole("button", { name: "Appearance" }).click();
    await page.getByRole("button", { name: "Light", exact: true }).click();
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

  test("renders CB-419's Doctor page with severity groups, a trend, owned fixes and the sunset plan", async ({ page }) => {
    await mockConsole(page);
    await page.goto("/#/doctor");
    await expect(page).toHaveURL(/#\/doctor$/);
    await expect(page.getByRole("heading", { name: "Doctor", level: 2 }).first()).toBeVisible();

    // Findings are grouped by severity, with their evidence and the card to follow.
    await expect(page.getByRole("heading", { name: /critical \(1\)/i })).toBeVisible();
    await expect(page.getByRole("heading", { name: /high \(1\)/i })).toBeVisible();
    await expect(page.getByRole("heading", { name: /medium \(1\)/i })).toBeVisible();
    await expect(page.getByTestId("finding-orphaned-bridge:dev-agent")).toContainText("CB-370");
    await expect(page.getByTestId("finding-orphaned-bridge:dev-agent")).toContainText("pid 4242");

    // The trend chart has an accessible name; the sunset plan from CB-378 is listed.
    await expect(page.getByRole("img", { name: /finding count per minute/i })).toBeVisible();
    await expect(page.getByTestId("doctor-sunset")).toContainText("CB-341");
    await expect(page.getByTestId("doctor-sunset")).toContainText("invariant");

    // Only the client-owned fix has a one-click button; it runs, verifies and shows its result.
    await expect(page.getByTestId("fix-connection")).toBeVisible();
    await expect(page.getByTestId("fix-not-homed")).toHaveCount(0);
    await page.getByTestId("fix-connection").click();
    await expect(page.getByTestId("doctor-fix-results")).toContainText("fixed");

    // A disruptive fix asks first, then records its result.
    await page.getByTestId("restart-orphaned-bridge:dev-agent").click();
    await expect(page.getByRole("dialog")).toBeVisible();
    await page.getByTestId("confirm-yes").click();
    await expect(page.getByTestId("doctor-restart-result")).toContainText("restarted");

    const results = await new AxeBuilder({ page })
      .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"])
      .analyze();
    const serious = results.violations.filter((v) => v.impact === "serious" || v.impact === "critical");
    expect(serious, JSON.stringify(serious.map((v) => ({ id: v.id, impact: v.impact, help: v.help })), null, 2)).toEqual([]);
  });

  test("CB-416: the agent drawer confirms a disruptive action and records it", async ({ page }) => {
    const actions: unknown[] = [];
    await mockConsole(page);
    await page.route("**/api/local/actions**", (r) =>
      r.request().method() === "GET"
        ? r.fulfill({ json: actions })
        : r.fulfill({ status: 204 }),
    );
    await page.route("**/api/local/agents/dev-agent/pause", (r) => {
      actions.push({ id: 1, project: "ACME", handle: "dev-agent", at: new Date().toISOString(), action: "pause", result: "paused", ok: true });
      return r.fulfill({ status: 204 });
    });
    await page.route("**/api/local/agents/dev-agent/log**", (r) =>
      r.fulfill({ json: [{ seq: 1, at: new Date().toISOString(), kind: "proxy", agent: "dev-agent", message: "tools/call board_inbox" }] }),
    );
    await page.route("**/api/local/runs**", (r) => r.fulfill({ json: [] }));
    await page.route("**/api/local/settings", (r) =>
      r.fulfill({ json: { server: null, tenant: null, project: "ACME", deviceName: "dev", contextLimitTokens: 200_000, maxRunMinutes: 30 } }),
    );

    await page.goto("/#/agents");
    await page.getByRole("cell", { name: "dev-agent" }).click();
    const drawer = page.getByTestId("agent-drawer");
    await expect(drawer).toBeVisible();
    await expect(drawer).toContainText("Last tool calls");
    await expect(page.getByTestId("drawer-tools")).toContainText("tools/call board_inbox");

    await page.getByTestId("action-pause").click();
    await expect(page.getByRole("dialog", { name: /Pause/ })).toBeVisible();
    await page.getByTestId("confirm-yes").click();
    await expect(page.getByTestId("drawer-action-log")).toContainText("pause");
    await expect(page.getByTestId("drawer-action-log")).toContainText("paused");

    await page.getByTestId("drawer-close").click();
    await expect(page.getByTestId("agent-drawer")).toHaveCount(0);
  });
});
test.describe("devices and builds", () => {
  test("shows every enrolment with its device and port, the client build and the CLI check, and no update button", async ({ page }) => {
    await mockConsole(page);
    await page.goto("/#/devices");

    await expect(page.getByRole("heading", { name: "Devices", level: 2 })).toBeVisible();
    // The two enrolments with their state, device and the machine port.
    const projects = page.getByTestId("projects");
    await expect(projects).toContainText("BIM");
    await expect(projects).toContainText("OPS");
    await expect(projects).toContainText("approved");
    await expect(projects).toContainText("pending");
    await expect(projects).toContainText("device 6f7a4c5e");
    await expect(projects).toContainText("device aa11bb22");
    await expect(projects).toContainText("port 7788");

// The build and the agent CLIs (CB-501): version, port, found and missing.
    await expect(page.getByText("Build and CLIs", { exact: true })).toBeVisible();
    await expect(page.getByText("1.4.2", { exact: true })).toBeVisible();
    await expect(page.getByText("7788", { exact: true }).first()).toBeVisible();
    await expect(page.getByTestId("clis")).toContainText("claude-code");
    await expect(page.getByTestId("clis")).toContainText("2.1.331");
    await expect(page.getByTestId("clis")).toContainText("kilo");
    await expect(page.getByTestId("clis")).toContainText("not found");

    // CB-728: the board offers no build here, so the "how to update" note stays and there is no update button.
    await expect(page.getByText(/run the installer again/i)).toBeVisible();
    await expect(page.getByRole("button", { name: /update/i })).toHaveCount(0);
  });

  test("CB-1568: adding a project refuses a malformed key before the browser sign-in starts", async ({ page }) => {
    await mockConsole(page);
    let posted = 0;
    await page.route(/\/api\/local\/projects$/, (route) => {
      if (route.request().method() !== "POST") return route.fallback();
      posted++;
      return route.fulfill({ json: { path: "/projects/EXPENS/" } });
    });
    await page.goto("/#/devices");

    await page.getByRole("button", { name: "Add a project" }).first().click();
    await page.getByLabel("Board address").fill("https://board.test");
    await page.getByLabel("Project key").first().fill("EXP-ENS");
    await expect(page.getByText("A project key is 2-10 letters or digits (for example BIM).")).toBeVisible();
    await expect(page.getByRole("button", { name: "Add a project" }).last()).toBeDisabled();

    await page.getByLabel("Project key").first().fill("EXPENS");
    await expect(page.getByText("A project key is 2-10 letters or digits (for example BIM).")).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Add a project" }).last()).toBeEnabled();
    expect(posted).toBe(0);

    // CB-3389: adding it opens the new project's own page on Devices, where the setup form is (it landed on the Overview).
    await page.getByRole("button", { name: "Add a project" }).last().click();
    await expect(page).toHaveURL(/\/projects\/EXPENS\/\?setup=1#\/devices$/);
    expect(posted).toBe(1);
  });
});
