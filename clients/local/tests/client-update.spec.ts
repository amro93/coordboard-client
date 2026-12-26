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

  await expect(page.getByTestId("build-update-result")).toContainText("Updating to 10.0.0+bbbbbbb");
  await expect(page.getByTestId("build-update-button")).toBeDisabled();
  await expect(page.getByTestId("build-update-button")).toHaveText("Updating…");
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
  await expect(page.getByTestId("confirm-dialog")).toHaveCount(0);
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
