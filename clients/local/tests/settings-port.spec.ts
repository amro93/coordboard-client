import { test, expect } from "@playwright/test";
import { mockConsole, stateWith } from "./mocks";

test.describe("local port setting", () => {
  test("shows the port, warns that a change needs a restart, and saves the new port", async ({ page }) => {
    await mockConsole(page);
    const saved: Array<{ port?: number; server?: string }> = [];
    await page.route(/\/api\/local\/settings(\?.*)?$/, (route) => {
      if (route.request().method() === "PUT") {
        saved.push(route.request().postDataJSON());
        return route.fulfill({ status: 204 });
      }
      return route.fulfill({
        json: {
          server: "https://localhost:7030",
          tenant: "acme",
          project: "BIM",
          deviceName: "dev-laptop",
          contextLimitTokens: 150_000,
          maxRunMinutes: 60,
          boardWebUrl: "https://board.test",
          port: 7788,
        },
      });
    });

    await page.goto("/#/devices");
    const port = page.getByLabel("Local port");
    await expect(port).toBeVisible();
    await expect(port).toHaveValue("7788");
    await expect(page.getByTestId("settings-port-restart")).toHaveCount(0);

    await port.fill("9090");
    const notice = page.getByTestId("settings-port-restart");
    await expect(notice).toBeVisible();
    await expect(notice).toContainText(/restart/i);
    await expect(notice).toContainText(/port/i);

    await page.getByRole("button", { name: "Save", exact: true }).click();
    await expect.poll(() => saved.length).toBe(1);
    expect(saved[0].port).toBe(9090);
    expect(saved[0].server).toBe("https://localhost:7030");
  });

  // CB-3462: a port saved while the client runs counts from its next start. The page says so where the port is shown,
  // and restarts the client when asked.
  async function withSavedPort(page: import("@playwright/test").Page, savedPort: number | null | undefined) {
    await mockConsole(page);
    await page.route(/\/api\/local\/state(\?.*)?$/, async (route) => {
      const state = { ...stateWith(1), port: 7788 } as Record<string, unknown>;
      if (savedPort !== undefined) state.savedPort = savedPort;
      await route.fulfill({ json: state });
    });
  }

  test("a saved port is shown as from the next start, and the button restarts the client and moves the page (CB-3462)", async ({ page }) => {
    await withSavedPort(page, 7784);
    let restarts = 0;
    await page.route(/\/api\/local\/restart$/, (route) => {
      restarts++;
      return route.fulfill({ json: { restarting: true } });
    });
    // The client on its new port: it answers only after the restart.
    await page.route(/^https?:\/\/[^/]+:7784\//, (route) =>
      restarts > 0 ? route.fulfill({ contentType: "text/html", body: "<title>client on 7784</title><p>client on 7784</p>" }) : route.abort());

    await page.goto("/#/devices");
    const pending = page.getByTestId("port-pending");
    await expect(pending).toContainText("Port 7784 from the next start");
    await expect(pending).toContainText("listens on 7788");
    await expect(pending).toContainText("this page and open sessions go on working");

    await page.getByTestId("port-restart").click();
    const dialog = page.getByRole("dialog");
    await expect(dialog).toContainText("Restart the client on port 7784?");
    await dialog.getByTestId("confirm-cancel").click();
    await expect(dialog).toHaveCount(0);
    expect(restarts).toBe(0);

    await page.getByTestId("port-restart").click();
    await page.getByRole("dialog").getByTestId("confirm-yes").dblclick(); // a double click is one restart
    await expect(page).toHaveURL(/:7784\/.*#\/devices$/, { timeout: 15_000 });
    await expect(page.getByText("client on 7784")).toBeVisible();
    expect(restarts).toBe(1);
  });

  test("while the client is not back yet, the page says where it moves and gives the link (CB-3462)", async ({ page }) => {
    await withSavedPort(page, 7784);
    await page.route(/\/api\/local\/restart$/, (route) => route.fulfill({ json: { restarting: true } }));
    await page.route(/^https?:\/\/[^/]+:7784\//, (route) => route.abort());

    await page.goto("/#/devices");
    await page.getByTestId("port-restart").click();
    await page.getByRole("dialog").getByTestId("confirm-yes").click();

    const moving = page.getByTestId("port-moving");
    await expect(moving).toContainText("This page moves to port 7784 by itself");
    await expect(moving.getByRole("link")).toHaveAttribute("href", /:7784\/.*#\/devices$/);
    await expect(page.getByTestId("port-restart")).toHaveCount(0);
  });

  test("a restart the client refuses is said, and the button stays (CB-3462)", async ({ page }) => {
    await withSavedPort(page, 7784);
    await page.route(/\/api\/local\/restart$/, (route) =>
      route.fulfill({ status: 409, json: { detail: "This client can't restart itself: stop it and start it again." } }));

    await page.goto("/#/devices");
    await page.getByTestId("port-restart").click();
    await page.getByRole("dialog").getByTestId("confirm-yes").click();

    await expect(page.getByTestId("port-pending")).toContainText("This client can't restart itself");
    await expect(page.getByTestId("port-restart")).toBeVisible();
  });

  for (const [name, saved] of [["the same port", 7788], ["an older client that names none", undefined]] as const) {
    test(`no note with ${name} (CB-3462)`, async ({ page }) => {
      await withSavedPort(page, saved);
      await page.goto("/#/devices");
      // In the list, where the note would stand; the form below it has a field of the same name once the settings arrive.
      await expect(page.getByRole("term").filter({ hasText: "Local port" })).toBeVisible();
      await expect(page.getByTestId("port-pending")).toHaveCount(0);
    });
  }
});
