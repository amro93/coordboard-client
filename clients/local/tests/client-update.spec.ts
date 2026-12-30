import { expect, test, type Page } from "@playwright/test";
import { mockConsole, stateWith } from "./mocks";

// CB-728: the Devices page's Update button: shown when the board offers a newer client build, it installs the build
// (the client stops and starts the new one), shows a failure, and the page shows the last update's outcome.

const latest = { version: "10.0.0+bbbbbbb", file: "coordboard-client-win-x64.zip", size: 1234, sha256: "a".repeat(64), os: "win-x64" };

async function offerBuild(page: Page) {
  await page.route(/\/api\/local\/update\/available(\?.*)?$/, (route) =>
    route.fulfill({ json: { current: "1.4.2", latest, updateAvailable: true, updating: false, lastUpdate: null, error: null } }),
  );
}

const stamp = (version: string) => new Date(Date.UTC(2026, 11, 26, 20, 27, version.length)).toISOString();
const outcome = (to: string, result: "updated" | "rolled_back", reason: string | null = null) =>
  ({ from: "1.4.2", to, outcome: result, reason, at: stamp(to), reported: true });

/** A client that is updated: what it answers is changed by the test. `down` is a client that is stopped. */
async function client(page: Page) {
  const now = { version: "1.4.2", lastUpdate: null as unknown, down: false, posts: 0 };
  await mockConsole(page);
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) =>
    now.down ? route.abort() : route.fulfill({ json: { ...stateWith(1), version: now.version, lastUpdate: now.lastUpdate } }),
  );
  await page.route(/\/api\/local\/update\/available(\?.*)?$/, (route) =>
    now.down
      ? route.abort()
      : route.fulfill({
          json: { current: now.version, latest, updateAvailable: now.version !== latest.version, updating: now.posts === 1 && now.version === "1.4.2" && !now.lastUpdate, lastUpdate: now.lastUpdate, error: null },
        }),
  );
  await page.route(/\/api\/local\/update$/, async (route) => {
    now.posts++;
    await route.fulfill({
      json: { outcome: "updating", detail: "Updating to 10.0.0+bbbbbbb.", current: "1.4.2", latest: latest.version, newDir: "C:/b/coordboard-cb-client-bbbbbbb" },
    });
  });
  return now;
}

const row = (page: Page) => page.getByTestId("build-update");
const question = (page: Page) => page.getByRole("dialog", { name: "Update the client to 10.0.0+bbbbbbb?" });

async function pressUpdate(page: Page) {
  await page.goto("/#/devices");
  await expect(row(page)).toContainText("Update available: 10.0.0+bbbbbbb");
  await page.getByTestId("build-update-button").click();
  await expect(question(page)).toBeVisible();
  await page.getByTestId("confirm-yes").click();
  await expect(question(page)).toHaveCount(0);
  await expect(page.getByTestId("build-update-progress")).toContainText("Restarting with 10.0.0+bbbbbbb");
}

test("CB-2707: after the restart the page shows by itself that the client is updated, in one line", async ({ page }) => {
  await page.clock.install();
  const now = await client(page);
  await pressUpdate(page);
  await expect(row(page)).not.toContainText("Update available");
  await expect(page.getByTestId("build-update-button")).toHaveCount(0);
  expect(now.posts).toBe(1);

  now.down = true;
  await page.clock.runFor(12_000);
  await expect(page.getByTestId("build-update-progress")).toBeVisible();
  Object.assign(now, { down: false, version: latest.version });
  await page.clock.runFor(12_000);
  // The new client answers before the outcome is written.
  await expect(page.getByTestId("build-update-progress")).toHaveCount(0);
  now.lastUpdate = outcome(latest.version, "updated");
  await page.clock.runFor(6_000);
  await expect(page.getByTestId("build-update-last")).toContainText("Updated to 10.0.0+bbbbbbb");
  await expect(row(page).locator("> *")).toHaveCount(1);

  // An hour later on the same page it is still right.
  await page.clock.runFor(130_000);
  await expect(page.getByTestId("build-update-slow")).toHaveCount(0);
  await expect(row(page).locator("> *")).toHaveCount(1);
});

test("CB-4201: the offer links to its notes, and the question names the release's warning", async ({ page }) => {
  await client(page);
  let news: Record<string, unknown> = {
    notes: "https://github.com/amro93/coordboard-client/releases/tag/v10.0.0",
    warning: "Please read first: what an agent may do.\nLinux: do not press Update.",
  };
  let posts = 0;
  page.on("request", (r) => { if (r.method() === "POST" && r.url().endsWith("/api/local/update")) posts++; });
  await page.route(/\/api\/local\/update\/available(\?.*)?$/, (route) =>
    route.fulfill({ json: { current: "1.4.2", latest: { ...latest, ...news }, updateAvailable: true, updating: false, lastUpdate: null, error: null } }));
  await page.goto("/#/devices");
  const link = row(page).getByRole("link", { name: "What is new" });
  await expect(link).toHaveAttribute("href", "https://github.com/amro93/coordboard-client/releases/tag/v10.0.0");
  await expect(link).toHaveAttribute("target", "_blank");
  await page.getByTestId("build-update-button").click();
  await expect(question(page).getByTestId("confirm-warning").locator("p")).toHaveText(["Please read first: what an agent may do.", "Linux: do not press Update."]);
  await expect(question(page)).toHaveAccessibleDescription(/^Please read first.*do not press Update\..*The client stops/);
  await page.getByTestId("confirm-cancel").click();
  expect(posts).toBe(0);

  // A version without notes, and an address that is none: no link and no empty box; the offer is as before.
  for (news of [{}, { notes: null, warning: null }, { notes: "javascript:alert(1)", warning: "" }]) {
    await page.reload();
    await expect(row(page)).toContainText("Update available: 10.0.0+bbbbbbb");
    await expect(page.getByTestId("build-update-notes")).toHaveCount(0);
    await page.getByTestId("build-update-button").click();
    await expect(question(page)).toBeVisible();
    await expect(page.getByTestId("confirm-warning")).toHaveCount(0);
    await page.getByTestId("confirm-cancel").click();
  }
});

test("CB-2707: a rollback is said with its reason, and Update can be pressed again", async ({ page }) => {
  await page.clock.install();
  const now = await client(page);
  await pressUpdate(page);
  now.lastUpdate = outcome(latest.version, "rolled_back", "the new build did not answer on port 7788 within 90 seconds");
  await page.clock.runFor(12_000);
  await expect(page.getByTestId("build-update-last")).toContainText("was rolled back to 1.4.2");
  await expect(page.getByTestId("build-update-last")).toContainText("did not answer on port 7788");
  await expect(page.getByTestId("build-update-progress")).toHaveCount(0);
  await expect(page.getByTestId("build-update-button")).toBeEnabled();
});

test("CB-2707: a client that does not come back is said after two minutes, with the command", async ({ page }) => {
  await page.clock.install();
  const now = await client(page);
  await pressUpdate(page);
  now.down = true;
  await page.clock.runFor(110_000);
  await expect(page.getByTestId("build-update-slow")).toHaveCount(0);
  await page.clock.runFor(15_000);
  await expect(page.getByTestId("build-update-slow")).toContainText("has not finished after 2 minutes");
  await expect(page.getByTestId("build-update-slow")).toContainText("coordboard-client");
  Object.assign(now, { down: false, version: latest.version, lastUpdate: outcome(latest.version, "updated") });
  await page.clock.runFor(60_000);
  await expect(page.getByTestId("build-update-slow")).toHaveCount(0);
  await expect(page.getByTestId("build-update-last")).toContainText("Updated to 10.0.0+bbbbbbb");
});

test("CB-2707: the client may stop before it answers the press: no error stays once it is back", async ({ page }) => {
  await page.clock.install();
  const now = await client(page);
  await page.route(/\/api\/local\/update$/, (route) => route.abort());
  await page.goto("/#/devices");
  await page.getByTestId("build-update-button").click();
  await page.getByTestId("confirm-yes").click();
  await expect(page.getByTestId("build-update-result")).toBeVisible();
  Object.assign(now, { version: latest.version, lastUpdate: outcome(latest.version, "updated") });
  await page.clock.runFor(12_000);
  await expect(page.getByTestId("build-update-result")).toHaveCount(0);
  await expect(page.getByTestId("build-update-last")).toContainText("Updated to 10.0.0+bbbbbbb");
});

test("CB-2707: leaving the page during an update and coming back shows the same", async ({ page }) => {
  await page.clock.install();
  const now = await client(page);
  await pressUpdate(page);
  const leaveAndReturn = async () => {
    await page.evaluate(() => { window.location.hash = "#/audit"; });
    await expect(row(page)).toHaveCount(0);
    await page.evaluate(() => { window.location.hash = "#/devices"; });
    await expect(row(page)).toBeVisible();
  };
  await page.clock.runFor(1_000);
  await leaveAndReturn();
  await expect(page.getByTestId("build-update-progress")).toContainText("Restarting with 10.0.0+bbbbbbb");
  await expect(page.getByTestId("build-update-button")).toHaveCount(0);

  now.down = true;
  await page.clock.runFor(125_000);
  await expect(page.getByTestId("build-update-slow")).toBeVisible();
  await leaveAndReturn();
  await expect(page.getByTestId("build-update-progress")).toBeVisible();
  Object.assign(now, { down: false, version: latest.version, lastUpdate: outcome(latest.version, "updated") });
  await page.clock.runFor(60_000);
  await expect(page.getByTestId("build-update-progress")).toHaveCount(0);
  await expect(page.getByTestId("build-update-slow")).toHaveCount(0);
  await expect(page.getByTestId("build-update-button")).toHaveCount(0);
  await expect(page.getByTestId("build-update-last")).toContainText("1.4.2 to 10.0.0+bbbbbbb");
});

test("CB-2707: leaving the page while the new version is still loading and coming back shows no Update button", async ({ page }) => {
  await page.clock.install();
  const now = await client(page);
  let answer = () => {};
  const answered = new Promise<void>((resolve) => { answer = resolve; });
  await page.route(/\/api\/local\/update$/, async (route) => {
    now.posts++;
    await answered;
    await route.fulfill({ json: { outcome: "updating", detail: "Updating.", current: "1.4.2", latest: latest.version, newDir: "C:/b/x" } });
  });
  await page.goto("/#/devices");
  await page.getByTestId("build-update-button").click();
  await page.getByTestId("confirm-yes").click();
  await expect(page.getByTestId("build-update-progress")).toContainText("Loading the new version");
  await page.evaluate(() => { window.location.hash = "#/audit"; });
  await expect(row(page)).toHaveCount(0);
  await page.evaluate(() => { window.location.hash = "#/devices"; });
  await expect(row(page)).toBeVisible();
  await page.clock.runFor(8_000);
  await expect(page.getByTestId("build-update-button")).toHaveCount(0);
  await expect(page.getByTestId("build-update-progress")).toBeVisible();
  answer();
  Object.assign(now, { version: latest.version, lastUpdate: outcome(latest.version, "updated") });
  await page.clock.runFor(12_000);
  await expect(page.getByTestId("build-update-progress")).toHaveCount(0);
});

test("CB-2707: a build that is refused before the restart is said once, with its reason", async ({ page }) => {
  await page.clock.install();
  const now = await client(page);
  await page.route(/\/api\/local\/update$/, async (route) => {
    now.posts = 2;
    now.lastUpdate = outcome(latest.version, "rolled_back", "the new build was tried and did not run");
    await route.fulfill({ json: { outcome: "failed", detail: "The update was refused: it did not run.", current: "1.4.2", latest: latest.version } });
  });
  await page.goto("/#/devices");
  await page.getByTestId("build-update-button").click();
  await page.getByTestId("confirm-yes").click();
  await page.clock.runFor(12_000);
  await expect(page.getByTestId("build-update-last")).toContainText("the new build was tried and did not run");
  await expect(page.getByTestId("build-update-result")).toHaveCount(0);
  await expect(page.getByTestId("build-update-button")).toBeEnabled();
});

test("CB-2707: a question left open while another window updates does not come back with the next version", async ({ page }) => {
  await page.clock.install();
  const now = await client(page);
  let offered = latest;
  await page.route(/\/api\/local\/update\/available(\?.*)?$/, (route) =>
    route.fulfill({ json: { current: now.version, latest: offered, updateAvailable: now.version !== offered.version, updating: false, lastUpdate: now.lastUpdate, error: null } }));
  await page.goto("/#/devices");
  await page.getByTestId("build-update-button").click();
  await expect(question(page)).toBeVisible();
  Object.assign(now, { version: latest.version, lastUpdate: outcome(latest.version, "updated") });
  await page.clock.runFor(12_000);
  await expect(question(page)).toHaveCount(0);
  offered = { ...latest, version: "10.0.0+ccccccc" };
  await page.clock.runFor(61_000);
  await page.evaluate(() => { document.dispatchEvent(new Event("visibilitychange", { bubbles: true })); });
  await expect(row(page)).toContainText("Update available: 10.0.0+ccccccc");
  await expect(page.getByRole("dialog")).toHaveCount(0);
});

test("a failed update says why and leaves the button usable", async ({ page }) => {
  await mockConsole(page);
  await offerBuild(page);
  await page.route(/\/api\/local\/update$/, (route) =>
    route.fulfill({
      json: { outcome: "failed", detail: "The downloaded build was refused: its SHA-256 does not match the board's. Nothing was changed.", current: "1.4.2", latest: latest.version },
    }),
  );
  await page.goto("/#/devices");

  await page.getByTestId("build-update-button").click();
  await page.getByTestId("confirm-yes").click();
  await expect(page.getByRole("alert").filter({ hasText: "SHA-256" })).toBeVisible();
  await expect(page.getByTestId("build-update-button")).toBeEnabled();
});

test("up to date: no Update button; the last update's rollback is shown with its reason", async ({ page }) => {
  await mockConsole(page);
  const state = {
    ...stateWith(1),
    lastUpdate: {
      from: "10.0.0+aaaaaaa", to: "10.0.0+bbbbbbb", outcome: "rolled_back",
      reason: "the new build did not answer on port 7788 within 90 seconds", at: new Date().toISOString(), reported: true,
    },
  };
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) => route.fulfill({ json: state }));
  await page.route(/\/api\/local\/update\/available(\?.*)?$/, (route) =>
    route.fulfill({ json: { current: "1.4.2", latest: { ...latest, version: "1.4.2" }, updateAvailable: false, updating: false, lastUpdate: null, error: null } }),
  );
  await page.goto("/#/devices");

  await expect(page.getByTestId("build-update")).toContainText("Up to date");
  await expect(page.getByTestId("build-update-button")).toHaveCount(0);
  await expect(page.getByTestId("build-update-last")).toContainText("rolled back to 10.0.0+aaaaaaa");
  await expect(page.getByTestId("build-update-last")).toContainText("did not answer on port 7788");
});
