import { expect, test } from "@playwright/test";
import { mockConsole, state } from "./mocks";

// CB-2919: after an update the page names every agent that waits for the yes to the command list, with the command to type.

const rules = [
  { handle: "claude-old", canWork: true, why: null, waitsForYes: true, wider: null },
  { handle: "claude-bare", canWork: false, why: "waits for the yes to its command list", waitsForYes: true, wider: null },
  { handle: "claude-wide", canWork: true, why: null, waitsForYes: false, wider: "the rule Edit in the user's Claude settings.json" },
];

for (const path of ["overview", "agents"]) {
  test(`the ${path} page names the agents that wait and the command`, async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await mockConsole(page);
    await page.route(/\/api\/local\/state(\?.*)?$/, (route) => route.fulfill({ json: { ...state, rules } }));
    await page.goto(`/#/${path}`);

    await expect(page.getByText("coordboard-client headless-rules approve")).toBeVisible();
    const items = page.getByTestId("rules-notice").getByRole("listitem");
    await expect(items).toHaveCount(3);
    await expect(items.nth(0)).toContainText("Works with old rules, waits for your yes.");
    await expect(items.nth(1)).toContainText("Gets no work: waits for the yes to its command list");
    await expect(items.nth(1)).not.toContainText("Works with old rules");
    await expect(items.nth(2)).toContainText("May change files outside its work folder: the rule Edit in the user's Claude settings.json");
    // The pages' own tables are wider than a phone; the notice is not.
    const box = await page.getByTestId("rules-notice").boundingBox();
    expect(box!.x + box!.width).toBeLessThanOrEqual(390);
  });
}

test("nothing is shown when no agent needs the person", async ({ page }) => {
  await mockConsole(page);
  await page.goto("/#/agents");
  await expect(page.getByRole("heading", { name: "Agents" }).first()).toBeVisible();
  await expect(page.getByTestId("rules-notice")).toHaveCount(0);
});
