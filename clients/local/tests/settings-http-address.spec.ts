import { test, expect } from "@playwright/test";
import { mockConsole } from "./mocks";

test("the old HTTP address is switched at once and names the agents that still call it (CB-3350)", async ({ page }) => {
  await mockConsole(page);
  let on = true;
  const saved: unknown[] = [];
  await page.route(/\/api\/local\/settings\/http-address$/, (route) => {
    if (route.request().method() === "PUT") {
      saved.push(route.request().postDataJSON());
      on = route.request().postDataJSON().on;
      return route.fulfill({ json: { from: !on, to: on } });
    }
    return route.fulfill({
      json: { on, set: saved.length > 0, allowed: false, agents: [{ handle: "claude-costs", firstSeen: "2026-12-01T08:00:00Z", lastSeen: "2026-12-29T08:00:00Z", calls: 41 }] },
    });
  });

  await page.goto("/#/devices");
  const part = page.getByTestId("http-address");
  await expect(part).toContainText("claude-costs");
  await expect(part).toContainText("The workspace has switched this address off");
  const box = page.getByLabel("Let agents use the old HTTP address");
  await expect(box).toBeChecked();
  await box.uncheck();
  await expect(box).not.toBeChecked();
  expect(saved).toEqual([{ on: false }]);
});
