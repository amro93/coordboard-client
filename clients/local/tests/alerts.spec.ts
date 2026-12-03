import { expect, test } from "@playwright/test";
import { mockConsole } from "./mocks";

// CB-681 (sop-v2/09 §4-5, 12 §4): the Alerts page shows R1-R10 with severity, evidence, age and the runbook link; the
// Dashboards page groups the CB-680 meters into Fleet, Quality, Reliability and Cost.

test("the Alerts page shows every rule and the firing ones first, each with its runbook link", async ({ page }) => {
  await mockConsole(page);
  await page.goto("/#/alerts");

  await expect(page.getByRole("heading", { name: "Alerts", level: 2 })).toBeVisible();
  await expect(page.getByTestId("alerts-firing")).toHaveText("2");
  await expect(page.getByTestId("alerts-critical")).toHaveText("1");
  await expect(page.getByTestId("alerts-warning")).toHaveText("1");

  // All ten rules are listed; the two firing ones lead.
  await expect(page.getByTestId("alerts-table").getByRole("row")).toHaveCount(11);
  const rows = page.getByTestId("alerts-table").locator("tbody tr");
  await expect(rows.first()).toContainText("R3");
  await expect(rows.nth(1)).toContainText("R1");

  const zombie = page.getByTestId("alert-r1");
  await expect(zombie).toContainText("Zombie activity");
  await expect(zombie).toContainText("2 fence rejection(s)");
  await expect(zombie).toContainText("15 min");
  await expect(zombie.getByTestId("alert-runbook-r6")).toHaveAttribute(
    "href",
    "https://localhost:7030/knowledge/docs/sop-v2%2F12-sop-operations#r6",
  );

  await expect(page.getByTestId("alert-r2")).toContainText("clear");
  await expect(page.getByTestId("alert-r10").getByTestId("alert-runbook-r10")).toBeVisible();
});

test("the Dashboards page groups the meters into fleet, quality, reliability and cost", async ({ page }) => {
  await mockConsole(page);
  await page.goto("/#/dashboards");

  await expect(page.getByRole("heading", { name: "Dashboards", level: 2 })).toBeVisible();
  await expect(page.getByTestId("dashboard-fleet")).toContainText("claims");
  await expect(page.getByTestId("dashboard-fleet")).toContainText("kilo slots in use");

  await expect(page.getByTestId("dashboard-quality")).toContainText("no_ack");
  await expect(page.getByTestId("dashboard-quality")).toContainText("test");
  await expect(page.getByTestId("dashboard-quality")).toContainText("max_nudges");

  const reliability = page.getByTestId("dashboard-reliability");
  await expect(reliability).toContainText("Fence rejections");
  await expect(reliability).toContainText("2");
  await expect(reliability).toContainText("240 ms (1)");

  const cost = page.getByTestId("dashboard-cost");
  await expect(cost).toContainText("15,200");
  await expect(cost).toContainText("0.42");
  await expect(page.getByText("Meter CoordBoard.Supervisor.")).toBeVisible();
});

test("the navigation and the command palette reach both pages", async ({ page }) => {
  await mockConsole(page);
  await page.goto("/");
  const nav = page.getByRole("navigation", { name: "Console pages" }).first();
  await nav.getByRole("link", { name: "Alerts" }).first().click();
  await expect(page).toHaveURL(/#\/alerts$/);
  await nav.getByRole("link", { name: "Dashboards" }).first().click();
  await expect(page).toHaveURL(/#\/dashboards$/);

  await page.keyboard.press("g");
  await page.keyboard.press("r");
  await expect(page).toHaveURL(/#\/alerts$/);
});