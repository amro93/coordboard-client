import { test, expect } from "@playwright/test";
import { mockConsole } from "./mocks";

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
});
