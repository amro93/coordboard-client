import { test, expect } from "@playwright/test";
import { mockConsole } from "./mocks";

test("the automatic Claude ACP adapter install is on by default and can be turned off (CB-2286)", async ({ page }) => {
  await mockConsole(page);
  const saved: Array<{ autoInstallClaudeAcp?: boolean }> = [];
  await page.route(/\/api\/local\/settings(\?.*)?$/, (route) => {
    if (route.request().method() === "PUT") {
      saved.push(route.request().postDataJSON());
      return route.fulfill({ status: 204 });
    }
    return route.fulfill({ json: { server: "https://localhost:7030", tenant: "acme", project: "BIM", deviceName: "dev-laptop", port: 7788 } });
  });

  await page.goto("/#/devices");
  const box = page.getByLabel("Install the Claude ACP adapter automatically");
  await expect(box).toBeChecked();

  await box.uncheck();
  await page.getByRole("button", { name: "Save", exact: true }).click();
  await expect.poll(() => saved.length).toBe(1);
  expect(saved[0].autoInstallClaudeAcp).toBe(false);
});
