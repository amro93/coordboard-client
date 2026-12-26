import { expect, test } from "@playwright/test";
import { mockConsole, stateWith } from "./mocks";

// CB-656: a missing CLI has an Install button. The client asks the PO on the board first; the page shows the result and
// a refusal installs nothing.

/** The shared state with Kilo missing (it has an install recipe; the shared mock finds it). */
function stateWithKiloMissing() {
  const s = stateWith(1);
  const kilo = s.clis.find((c) => c.name === "kilo") as {
    available: boolean;
    path: string | null;
    version: string | null;
    candidates: unknown[];
  };
  Object.assign(kilo, { available: false, path: null, version: null, candidates: [] });
  return s;
}

test("a missing CLI can be installed after the PO's approval", async ({ page }) => {
  await mockConsole(page);
  const state = stateWithKiloMissing();
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) => route.fulfill({ json: state }));
  const posts: string[] = [];
  await page.route(/\/api\/local\/clis\/kilo\/install$/, async (route) => {
    posts.push(route.request().url());
    await route.fulfill({
      json: {
        cli: "kilo-code",
        outcome: "installed",
        ok: true,
        detail: "Kilo Code 7.8.40 installed at C:/tools/kilo.cmd; its path is saved and the status is refreshed.",
        path: "C:/tools/kilo.cmd",
        version: "kilo 7.8.40",
        signIn: "run `kilo` in a terminal and sign in if it asks (the client never handles your credentials).",
        output: [],
      },
    });
  });

  await page.goto("/#/devices");
  await page.getByTestId("cli-install-kilo").click();
  await page.getByTestId("confirm-yes").click();

  await expect.poll(() => posts.length).toBe(1);
  const result = page.getByTestId("cli-install-result-kilo");
  await expect(result).toContainText("installed");
  await expect(result).toContainText("7.8.40");
  await expect(page.getByText("run `kilo` in a terminal", { exact: false })).toBeVisible();
});

test("a refused install says nothing was installed", async ({ page }) => {
  await mockConsole(page);
  const state = stateWithKiloMissing();
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) => route.fulfill({ json: state }));
  await page.route(/\/api\/local\/clis\/kilo\/install$/, (route) =>
    route.fulfill({
      json: {
        cli: "kilo-code",
        outcome: "refused",
        ok: false,
        detail: "The PO refused the install (approval #4): no. Nothing was installed.",
        path: null,
        version: null,
        signIn: null,
        output: [],
      },
    }),
  );

  await page.goto("/#/devices");
  await page.getByTestId("cli-install-kilo").click();
  await page.getByTestId("confirm-yes").click();

  await expect(page.getByTestId("cli-install-result-kilo")).toContainText("Nothing was installed");
});

test("an outdated CLI shows Upgrade and upgrades through the same approval", async ({ page }) => {
  await mockConsole(page);
  const state = stateWith(1);
  state.clis.push({
    name: "claude-agent-acp", provider: "anthropic", available: true, path: "C:/npm/claude-agent-acp.cmd",
    version: "0.118.0", pinnedVersion: "0.118.1", upgradeAvailable: true, reason: null,
  });
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) => route.fulfill({ json: state }));
  const posts: string[] = [];
  await page.route(/\/api\/local\/clis\/claude-agent-acp\/install$/, async (route) => {
    posts.push(route.request().url());
    await route.fulfill({
      json: {
        cli: "claude-agent-acp",
        outcome: "installed",
        ok: true,
        detail: "Claude ACP adapter upgraded from 0.118.0 to 0.118.1 at C:/npm/claude-agent-acp.cmd; its path is saved and the status is refreshed.",
        path: "C:/npm/claude-agent-acp.cmd",
        version: "0.118.1",
        signIn: "run `claude` in a terminal and sign in if it asks (the client never handles your credentials).",
        output: [],
      },
    });
  });

  await page.goto("/#/devices");
  await expect(page.getByTestId("cli-pinned-claude-agent-acp")).toContainText("0.118.1");
  await page.getByTestId("cli-upgrade-claude-agent-acp").click();
  await expect(page.getByRole("dialog", { name: "Upgrade claude-agent-acp to 0.118.1?" })).toBeVisible();
  await page.getByTestId("confirm-yes").click();

  await expect.poll(() => posts.length).toBe(1);
  await expect(page.getByTestId("cli-install-result-claude-agent-acp")).toContainText("upgraded from 0.118.0");
});

test("the doctor offers the missing Claude ACP adapter with the same install flow", async ({ page }) => {
  await mockConsole(page);
  const report = {
    at: new Date().toISOString(),
    processes: 3,
    healthy: false,
    findings: [
      {
        id: "acp-adapter-missing:claude-main", check: "acp-adapter", agent: "claude-main", severity: "medium",
        title: "Claude ACP adapter not installed",
        evidence: "claude-main runs Claude Code and its ACP command 'claude-agent-acp' was not found on PATH or at a saved path; the live console and ACP wakes fall back to MCP-only",
        fix: "Install the Claude ACP adapter from this page or Devices and builds (Install), or run `coordboard-client cli install claude-agent-acp`; the board asks for the PO's approval first.",
        fixKind: "manual", card: "CB-2205", installCli: "claude-agent-acp",
      },
    ],
  };
  await page.route(/\/api\/local\/doctor(\?.*)?$/, (route) => route.fulfill({ json: report }));
  const posts: string[] = [];
  let releaseInstall!: () => void;
  const installGate = new Promise<void>((resolve) => {
    releaseInstall = resolve;
  });
  await page.route(/\/api\/local\/clis\/claude-agent-acp\/install$/, async (route) => {
    posts.push(route.request().url());
    await installGate;
    await route.fulfill({
      json: {
        cli: "claude-agent-acp",
        outcome: "installed",
        ok: true,
        detail: "Claude ACP adapter 0.118.1 installed at C:/npm/claude-agent-acp.cmd; its path is saved and the status is refreshed.",
        path: "C:/npm/claude-agent-acp.cmd",
        version: "0.118.1",
        signIn: "run `claude` in a terminal and sign in if it asks (the client never handles your credentials).",
        output: [],
      },
    });
  });

  await page.goto("/#/doctor");
  await expect(page.getByTestId("finding-acp-adapter-missing:claude-main")).toContainText("Claude ACP adapter not installed");
  const installButton = page.getByTestId("install-acp-adapter-missing:claude-main");
  await installButton.click();
  await page.getByTestId("confirm-yes").click();

  await expect.poll(() => posts.length).toBe(1);
  await expect(installButton).toBeDisabled();
  await expect(installButton).toContainText("Installing");
  await installButton.evaluate((el) => (el as HTMLButtonElement).click());
  await page.waitForTimeout(100);
  expect(posts.length).toBe(1);
  releaseInstall();

  await expect(page.getByTestId("doctor-install-result")).toContainText("0.118.1");
  await expect(installButton).toBeEnabled();
});
