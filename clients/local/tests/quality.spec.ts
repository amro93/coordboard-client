import { readFileSync, readdirSync, statSync } from "node:fs";
import { join } from "node:path";
import { expect, test } from "@playwright/test";
import AxeBuilder from "@axe-core/playwright";
import { mockConsole, projects, stateWith } from "./mocks";

const NAV = ["overview", "alerts", "dashboards", "agents", "sessions", "inboxes", "traffic", "doctor", "logs", "devices", "policies", "audit"];

test.describe("keyboard and the command palette (CB-421)", () => {
  test("Ctrl+K opens the palette, filters and runs a page", async ({ page }) => {
    await mockConsole(page);
    await page.goto("/");
    await expect(page.getByRole("heading", { name: "Overview", level: 2 })).toBeVisible();

    await page.keyboard.press("Control+k");
    const palette = page.getByTestId("command-palette");
    await expect(palette).toBeVisible();
    await expect(page.getByRole("dialog", { name: "Command palette" })).toBeVisible();

    await page.getByRole("combobox", { name: "Command palette" }).fill("sessions");
    await page.keyboard.press("ArrowDown");
    await page.keyboard.press("ArrowUp");
    await page.keyboard.press("Enter");
    await expect(page).toHaveURL(/#\/sessions$/);
    await expect(palette).toHaveCount(0);
  });

  test("the palette reports nothing matches and Escape closes it", async ({ page }) => {
    await mockConsole(page);
    await page.goto("/");
    await expect(page.getByRole("heading", { name: "Overview", level: 2 })).toBeVisible();

    await page.keyboard.press("Control+k");
    await page.getByRole("combobox", { name: "Command palette" }).fill("nothing-like-this");
    await expect(page.getByText("Nothing matches.")).toBeVisible();
    await page.keyboard.press("Escape");
    await expect(page.getByTestId("command-palette")).toHaveCount(0);
  });

  test("? lists the shortcuts and g then a letter jumps to a page", async ({ page }) => {
    await mockConsole(page);
    await page.goto("/");
    await expect(page.getByRole("heading", { name: "Overview", level: 2 })).toBeVisible();

    await page.keyboard.press("?");
    const help = page.getByTestId("shortcuts-dialog");
    await expect(help).toBeVisible();
    await expect(page.getByRole("dialog", { name: "Keyboard shortcuts" })).toBeVisible();
    await expect(help).toContainText("Ctrl");
    await expect(help).toContainText(/command palette/i);
    await page.keyboard.press("Escape");
    await expect(help).toHaveCount(0);

    await page.keyboard.press("g");
    await page.keyboard.press("a");
    await expect(page).toHaveURL(/#\/agents$/);
    await expect(page.getByRole("heading", { name: "Agents", level: 2 }).first()).toBeVisible();
  });

  test("a shortcut does nothing while typing in a field", async ({ page }) => {
    await mockConsole(page);
    await page.goto("/#/devices");
    const field = page.getByLabel("Device name");
    await expect(field).toBeVisible();
    await field.click();
    await field.press("g");
    await field.press("a");
    await expect(field).toHaveValue(/ga$/);
    await expect(page).toHaveURL(/#\/devices$/);
  });
});

test("Escape closes the confirm question but keeps the agent drawer open", async ({ page }) => {
  await mockConsole(page);
  await page.route("**/api/local/actions**", (route) => route.fulfill({ json: [] }));
  await page.route("**/api/local/agents/dev-agent/log**", (route) => route.fulfill({ json: [] }));
  await page.goto("/#/agents");

  await page.getByRole("button", { name: "dev-agent" }).click();
  const drawer = page.getByTestId("agent-drawer");
  await expect(drawer).toBeVisible();
  await page.getByTestId("action-pause").click();
  const question = page.getByRole("dialog", { name: /Pause/ });
  await expect(question).toBeVisible();

  await page.keyboard.press("Escape");
  await expect(question).toHaveCount(0);
  await expect(drawer).toBeVisible();
});

test.describe("accessible pages (WCAG 2.2 AA)", () => {
  for (const mode of ["light", "dark"] as const) {
    for (const route of NAV) {
      test(`${route} (${mode}) has no serious or critical axe violations`, async ({ page }) => {
        await page.addInitScript((m) => localStorage.setItem("fsh.theme", m), mode);
        await mockConsole(page);
        await page.goto(`/#/${route}`);
        await expect(page.locator("main")).toBeVisible();
        expect(await page.evaluate(() => document.documentElement.classList.contains("dark"))).toBe(mode === "dark");
        // Let the mocked EventSource deliver its first snapshot.
        await page.waitForTimeout(150);

        const results = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"]).analyze();
        const serious = results.violations.filter((v) => v.impact === "serious" || v.impact === "critical");
        expect(serious, JSON.stringify(serious.map((v) => ({ id: v.id, impact: v.impact, help: v.help })), null, 2)).toEqual([]);
      });
    }
  }
});

test.describe("the console fits a 1280 px screen and a laptop", () => {
  for (const viewport of [
    { width: 1280, height: 800 },
    { width: 1366, height: 768 },
  ]) {
    test(`no horizontal scrolling at ${viewport.width}×${viewport.height}`, async ({ page }) => {
      await page.setViewportSize(viewport);
      await mockConsole(page);
      await page.goto("/");
      await expect(page.getByRole("heading", { name: "Overview", level: 2 })).toBeVisible();

      const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
      expect(overflow, "scrollWidth - clientWidth").toBeLessThanOrEqual(1);
      await expect(page.getByRole("navigation", { name: "Console pages" }).first()).toBeVisible();
    });
  }
});

test.describe("the console fits a phone (CB-3840)", () => {
  for (const route of NAV) {
    test(`${route} is not wider than 360 px`, async ({ page }) => {
      await page.setViewportSize({ width: 360, height: 740 });
      await mockConsole(page);
      await page.goto(`/#/${route}`);
      await expect(page.locator("main h2").first()).toBeVisible();
      // A page with a table is only wide once its data is there.
      if (["overview", "agents", "policies"].includes(route)) await expect(page.locator("main").getByText("dev-agent").first()).toBeAttached();
      if (route === "alerts") await expect(page.getByTestId("alerts-table")).toBeAttached();
      if (route === "audit") await expect(page.locator("main table")).toBeAttached();

      const wider = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
      expect(wider, "scrollWidth - clientWidth").toBeLessThanOrEqual(0);
    });
  }

  // CB-2981: what a real computer shows: programs deep in a folder, a long board address, a connection that failed.
  const PATH = "C:\\Users\\ada-with-a-long-name\\AppData\\Local\\Microsoft\\WinGet\\Packages\\Anthropic.ClaudeCode_Microsoft.Winget.Source_8wekyb3d8bbwe\\claude.exe";
  const SERVER = "https://a-long-name-for-the-board.of-this-company.example.com";
  for (const width of [360, 320]) {
    test(`Devices and Overview with long paths and addresses are not wider than ${width} px`, async ({ page }) => {
      await page.setViewportSize({ width, height: 740 });
      await mockConsole(page);
      const client = stateWith(1);
      await page.route(/\/api\/local\/state(\?.*)?$/, (route) =>
        route.fulfill({
          json: {
            ...client,
            device: { ...client.device, server: SERVER, name: "ada-s-computer-with-a-long-name", lastError: `${SERVER}/api/v1/coord/clients/enrolments answered 503` },
            agents: [{ ...client.agents[0], handle: "an-agent-with-a-handle-longer-than-the-line-it-stands-on" }],
            clis: [
              {
                name: "claude-code", provider: "Anthropic", available: true, path: PATH, version: "2.1.331", source: `detected at ${PATH}`,
                candidates: [{ path: PATH, source: `winget ${PATH}`, version: "2.1.331", runs: true, inUse: true }],
              },
              { name: "goose", provider: "goose", available: false, path: PATH, version: null, reason: `${PATH} --version timed out`, candidates: null },
            ],
          },
        }),
      );
      await page.route(/\/api\/local\/setup(\?.*)?$/, (route) =>
        route.fulfill({
          json: {
            server: SERVER, project: "BIM", deviceStatus: "approved", defaultFolder: PATH, folderRoot: PATH, agents: [],
            apps: [
              { key: "claude", name: "Claude Code", command: "claude", configFile: "", found: true, path: PATH },
              { key: "goose", name: "Goose", command: "goose", configFile: "", found: true, path: PATH, byHand: "goose" },
            ],
          },
        }),
      );
      await page.route(/\/api\/local\/projects(\?.*)?$/, (route) => route.fulfill({ json: projects.map((p) => ({ ...p, server: SERVER })) }));
      const wider = () => page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);

      await page.goto("/?setup=1");
      const app = page.getByRole("radio", { name: /^Claude Code/ }).locator("xpath=..");
      await expect(app).toContainText(PATH);
      await expect(page.getByTestId("clis")).toContainText(`detected at ${PATH}`);
      await expect(page.getByTestId("projects")).toContainText(SERVER);
      expect(await wider(), "Devices").toBeLessThanOrEqual(0);
      // The path can be read whole: nothing of it is cut off.
      const cut = await app.evaluate((label) => [label, ...label.querySelectorAll("span")].filter((e) => e.scrollWidth > e.clientWidth + 1 && getComputedStyle(e).display !== "inline").length);
      expect(cut, "cut-off parts of the app's line").toBe(0);

      await page.goto("/#/overview");
      await expect(page.getByText("an-agent-with-a-handle-longer-than-the-line-it-stands-on").first()).toBeAttached();
      expect(await wider(), "Overview").toBeLessThanOrEqual(0);
    });
  }
});

test("CB-2981: a long status in the timeline hides neither the agent's name nor the strip", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await mockConsole(page);
  const client = stateWith(1);
  const detail = "messages waiting since 08:30:12: attach a session, or start the agent's app on its last conversation";
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) =>
    route.fulfill({ json: { ...client, agents: [{ ...client.agents[0], status: "no session", statusDetail: detail }] } }),
  );
  await page.goto("/#/overview");
  const timeline = page.getByRole("img", { name: /^Timeline of agent activity/ });
  const status = timeline.getByTitle(detail);
  await expect(status).toBeVisible();
  const [name, text, strip] = await Promise.all([
    timeline.getByTitle("dev-agent", { exact: true }).boundingBox(),
    status.boundingBox(),
    timeline.getByTitle(/^dev-agent · /).first().boundingBox(),
  ]);
  expect(name!.width).toBeGreaterThan(40);
  expect(text!.x + text!.width).toBeLessThanOrEqual(strip!.x);
});

test("every literal t() key exists in the en-US catalog", () => {
  const root = join(process.cwd(), "src");
  const catalog = JSON.parse(readFileSync(join(root, "locales/en-US/local.json"), "utf8")) as Record<string, string>;
  const files: string[] = [];
  const walk = (dir: string) => {
    for (const name of readdirSync(dir)) {
      const path = join(dir, name);
      if (statSync(path).isDirectory()) walk(path);
      else if (/\.(ts|tsx)$/.test(name)) files.push(path);
    }
  };
  walk(root);

  const keys = new Set<string>();
  for (const file of files) {
    const source = readFileSync(file, "utf8");
    for (const match of source.matchAll(/\bt\(\s*["']([^"'`$]+)["']/g)) keys.add(match[1]);
  }
  const missing = [...keys]
    .filter((key) => !(key in catalog) && !(`${key}_one` in catalog) && !(`${key}_other` in catalog))
    .sort();
  expect(missing, "keys used with t() but missing from en-US/local.json").toEqual([]);
});