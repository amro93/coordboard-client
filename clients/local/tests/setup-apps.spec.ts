import { expect, test, type Page } from "@playwright/test";
import { mockConsole, stateWith } from "./mocks";

// CB-3387: the form offers only what "Connect the agent" can do, and says the whole command for the other apps.
const FOLDER = "/home/ada/coordboard/bim";
type App = { key: string; name: string; found: boolean; byHand?: string };

async function open(page: Page, apps: App[], agents: { handle: string; app: string; workDir: string | null }[] = []) {
  await mockConsole(page);
  await page.route(/\/api\/local\/setup(\?.*)?$/, (route) =>
    route.fulfill({
      json: {
        server: "https://board.test", project: "BIM", deviceStatus: "approved", defaultFolder: FOLDER, folderRoot: "/home/ada/coordboard",
        apps: apps.map((a) => ({ command: a.key, configFile: "", path: a.found ? `/usr/local/bin/${a.key}` : null, ...a })),
        agents,
      },
    }),
  );
  await page.goto("/?setup=1");
  await expect(page.getByTestId("setup-panel")).toBeVisible();
}

const GOOSE: App = { key: "goose", name: "Goose", found: true, byHand: "goose" };
const OPENCODE: App = { key: "opencode", name: "OpenCode", found: true };
const connect = (page: Page) => page.getByRole("button", { name: "Connect the agent" });

test("OpenCode as the only app is chosen and can be connected", async ({ page }) => {
  await open(page, [OPENCODE, { ...GOOSE, found: false }]);
  await expect(page.getByRole("radio", { name: /OpenCode/ })).toBeChecked();
  await expect(connect(page)).toBeEnabled();
  await expect(page.getByTestId("setup-by-hand-goose")).toHaveCount(0); // not installed: nothing to connect by hand
});

test("an app this page can't connect is not selectable and shows the command with agent and folder", async ({ page }) => {
  await open(page, [GOOSE], [{ handle: "coord-client-1", app: "goose", workDir: null }]);
  await expect(page.getByRole("radio", { name: /Goose/ })).toBeDisabled();
  await expect(page.getByRole("radio", { name: /Goose/ })).not.toBeChecked();
  await expect(connect(page)).toBeDisabled();
  const hint = page.getByTestId("setup-by-hand-goose");
  await expect(hint).toContainText("This page can't connect Goose yet");
  await expect(hint.locator("code")).toHaveText(`coordboard-client link coord-client-1 --app goose --folder "${FOLDER}"`);
  await expect(page.getByText("No supported agent app was found")).toHaveCount(0);
});

test("an agent whose app needs the command is not moved to another app by itself", async ({ page }) => {
  await open(page, [OPENCODE, GOOSE], [{ handle: "coord-client-1", app: "goose", workDir: null }]);
  await expect(page.getByRole("radio", { name: /OpenCode/ })).not.toBeChecked();
  await expect(connect(page)).toBeDisabled();
  await page.getByRole("radio", { name: /OpenCode/ }).check();
  await expect(connect(page)).toBeEnabled();
});

test("the list of apps says that an app is there when only its check failed", async ({ page }) => {
  await mockConsole(page);
  const clis = [
    { name: "opencode", provider: "opencode", available: false, path: "/usr/local/bin/opencode", version: null, reason: "--version timed out", source: "PATH", candidates: null },
    { name: "goose", provider: "goose", available: false, path: null, version: null, reason: "goose not found; looked at PATH", source: null, candidates: null },
  ];
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) => route.fulfill({ json: { ...stateWith(1), clis } }));
  await page.goto("/#/devices");
  const rows = page.getByTestId("clis").getByRole("listitem");
  await expect(rows.filter({ hasText: "opencode" })).toContainText("found, but not ready: --version timed out");
  await expect(rows.filter({ hasText: "goose" })).toContainText("not found");
});
