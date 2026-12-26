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

test("a newer build on the board shows an Update button that starts the update", async ({ page }) => {
  await mockConsole(page);
  await offerBuild(page);
  const posts: string[] = [];
  await page.route(/\/api\/local\/update$/, async (route) => {
    posts.push(route.request().method());
    await route.fulfill({
      json: { outcome: "updating", detail: "Updating to 10.0.0+bbbbbbb.", current: "1.4.2", latest: latest.version, newDir: "C:/b/coordboard-cb-client-bbbbbbb" },
    });
  });
  await page.goto("/#/devices");

  const row = page.getByTestId("build-update");
  await expect(row).toContainText("Update available: 10.0.0+bbbbbbb");
  await expect(row).not.toContainText(/run the installer again/i);
  await page.getByTestId("build-update-button").click();
  await page.getByTestId("confirm-yes").click();

  await expect(page.getByTestId("build-update-running")).toContainText("10.0.0+bbbbbbb");
  await expect(page.getByTestId("build-update-button")).toHaveCount(0);
  await expect(row).not.toContainText("Update available");
  expect(posts).toEqual(["POST"]);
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

test("declining the confirmation starts nothing", async ({ page }) => {
  await mockConsole(page);
  await offerBuild(page);
  let posted = false;
  await page.route(/\/api\/local\/update$/, (route) => {
    posted = true;
    return route.fulfill({ json: {} });
  });
  await page.goto("/#/devices");

  await page.getByTestId("build-update-button").click();
  await page.getByTestId("confirm-cancel").click();
  await expect(page.getByTestId("confirm-yes")).toHaveCount(0);
  await expect(page.getByTestId("build-update-running")).toHaveCount(0);
  await expect(page.getByTestId("build-update-result")).toHaveCount(0);
  expect(posted).toBe(false);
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

// CB-2707: a client that is updated under the open page: it answers with the old build, then not at all, then again.
type Last = { from: string; to: string; outcome: "updated" | "rolled_back"; reason: string | null; at: string; reported: boolean };
async function updatingClient(page: Page) {
  const client = { up: true, version: "1.4.2", offered: true, last: null as Last | null };
  await mockConsole(page);
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) =>
    client.up ? route.fulfill({ json: { ...stateWith(1), version: client.version, lastUpdate: client.last } }) : route.abort("connectionrefused"),
  );
  await page.route(/\/api\/local\/update\/available(\?.*)?$/, (route) =>
    client.up
      ? route.fulfill({ json: { current: client.version, latest, updateAvailable: client.offered, updating: false, lastUpdate: client.last, error: null } })
      : route.abort("connectionrefused"),
  );
  await page.route(/\/api\/local\/update$/, (route) =>
    route.fulfill({ json: { outcome: "updating", detail: "Updating.", current: "1.4.2", latest: latest.version, newDir: "C:/b/new" } }),
  );
  return client;
}

async function pressUpdate(page: Page) {
  await page.getByTestId("build-update-button").click();
  await page.getByTestId("confirm-yes").click();
  await expect(page.getByTestId("build-update-running")).toBeVisible();
}

test("CB-2707: when the new client is up, the page says so by itself and drops what it said during the update", async ({ page }) => {
  await page.clock.install();
  const client = await updatingClient(page);
  await page.goto("/#/devices");
  await pressUpdate(page);

  client.up = false;
  await page.clock.runFor(15_000);
  await expect(page.getByTestId("build-update-running")).toContainText("no answer yet");

  client.up = true;
  client.version = latest.version;
  client.offered = false;
  client.last = { from: "1.4.2", to: latest.version, outcome: "updated", reason: null, at: new Date().toISOString(), reported: false };
  await page.clock.runFor(10_000);

  const row = page.getByTestId("build-update");
  await expect(page.getByTestId("build-update-done")).toContainText("Updated to 10.0.0+bbbbbbb");
  await expect(page.getByTestId("build-update-running")).toHaveCount(0);
  await expect(page.getByTestId("build-update-button")).toHaveCount(0);
  await expect(row).not.toContainText("Update available");
  await expect(page.getByTestId("build-update-last")).toHaveCount(0);
});

test("CB-2707: an update that went back says so with the reason, and Update can be pressed again", async ({ page }) => {
  await page.clock.install();
  const client = await updatingClient(page);
  await page.goto("/#/devices");
  await pressUpdate(page);

  client.up = false;
  await page.clock.runFor(15_000);
  client.up = true;
  client.last = { from: "1.4.2", to: latest.version, outcome: "rolled_back", reason: "the new build did not answer", at: new Date().toISOString(), reported: false };
  await page.clock.runFor(10_000);

  await expect(page.getByTestId("build-update-done")).toContainText("went back to 1.4.2");
  await expect(page.getByTestId("build-update-done")).toContainText("the new build did not answer");
  await expect(page.getByTestId("build-update-running")).toHaveCount(0);
  await expect(page.getByTestId("build-update-button")).toBeEnabled();
});

test("CB-2707: a client that stays away is named after three minutes, with the command that starts it", async ({ page }) => {
  await page.clock.install();
  const client = await updatingClient(page);
  await page.goto("/#/devices");
  await pressUpdate(page);

  client.up = false;
  await page.clock.runFor(60_000);
  await expect(page.getByTestId("build-update-running")).not.toContainText("coordboard-client serve");
  await page.clock.runFor(150_000);
  await expect(page.getByTestId("build-update-running")).toContainText("coordboard-client serve");
  await expect(page.getByTestId("build-update-running")).toHaveAttribute("role", "alert");
});

test("CB-2707: leaving the page and coming back during an update still shows it, and its result", async ({ page }) => {
  await page.clock.install();
  const client = await updatingClient(page);
  await page.goto("/#/devices");
  await pressUpdate(page);
  await page.goto("/#/logs");
  await expect(page.getByTestId("build-update")).toHaveCount(0);
  await page.goto("/#/devices");
  await expect(page.getByTestId("build-update-running")).toBeVisible();

  client.version = latest.version;
  client.offered = false;
  client.last = { from: "1.4.2", to: latest.version, outcome: "updated", reason: null, at: new Date().toISOString(), reported: false };
  await page.clock.runFor(10_000);
  await expect(page.getByTestId("build-update-done")).toContainText("Updated to 10.0.0+bbbbbbb");
});

test("CB-2707: a page that only watched the update asks the board again when another build answers", async ({ page }) => {
  await page.clock.install();
  const client = await updatingClient(page);
  await page.goto("/#/devices");
  await expect(page.getByTestId("build-update")).toContainText("Update available");

  client.version = latest.version;
  client.offered = false;
  client.last = { from: "1.4.2", to: latest.version, outcome: "updated", reason: null, at: new Date().toISOString(), reported: false };
  await page.clock.runFor(10_000);
  await expect(page.getByTestId("build-update")).toContainText("Up to date");
  await expect(page.getByTestId("build-update-button")).toHaveCount(0);
});
