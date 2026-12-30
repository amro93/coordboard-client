import { expect, test, type Page, type Route } from "@playwright/test";
import { mockConsole, state } from "./mocks";

// CB-3131: when the client stops answering, the page says so and shows no last values as if they were live.

const banner = (page: Page) => page.getByTestId("not-answering");
const header = (page: Page) => page.getByRole("banner");

/** The first answer is good; `answer` handles each later read (its number starts at 2). */
async function afterOneGoodAnswer(page: Page, answer: (route: Route, read: number) => Promise<void>) {
  const reads = { count: 0 };
  await mockConsole(page);
  await page.route(/\/api\/local\/state(\?.*)?$/, async (route) => {
    reads.count += 1;
    if (reads.count === 1) await route.fulfill({ json: state });
    else await answer(route, reads.count);
  });
  return reads;
}

test("a stopped client shows the banner and unknown statuses; a good answer removes it", async ({ page }) => {
  test.setTimeout(60_000);
  await page.setViewportSize({ width: 360, height: 740 });
  let stopped = true;
  await afterOneGoodAnswer(page, (route) => (stopped ? route.abort("connectionrefused") : route.fulfill({ json: state })));
  await page.goto("/#/agents");

  const row = page.getByRole("row").filter({ hasText: "dev-agent" }).first();
  await expect(row).toContainText("working");
  await expect(header(page)).toContainText("connected");
  await expect(banner(page)).toHaveCount(0);

  await expect(banner(page)).toBeVisible({ timeout: 15_000 });
  await expect(page.getByRole("alert").filter({ hasText: "The client on this computer is not answering" })).toBeVisible();
  await expect(header(page)).not.toContainText("connected");
  await expect(header(page)).not.toContainText("metrics live");
  await expect(row).toContainText("unknown");
  await expect(row).not.toContainText("working");
  await expect(row).not.toContainText("DEV-12");
  const box = await banner(page).boundingBox();
  expect(box!.x).toBeGreaterThanOrEqual(0);
  expect(box!.x + box!.width).toBeLessThanOrEqual(360);
  expect(await banner(page).evaluate((el) => el.scrollWidth <= el.clientWidth)).toBe(true);

  stopped = false;
  await expect(banner(page)).toHaveCount(0, { timeout: 15_000 });
  await expect(row).toContainText("working");
  await expect(header(page)).toContainText("connected");
});

test("a client that hangs shows the banner when its last answer is too old", async ({ page }) => {
  test.setTimeout(60_000);
  await afterOneGoodAnswer(page, () => new Promise<void>(() => undefined));
  await page.goto("/#/overview");
  await expect(page.getByTestId("kpi-agents")).toContainText("1 working now");

  await expect(banner(page)).toBeVisible({ timeout: 17_000 });
  await expect(page.getByTestId("kpi-agents")).not.toContainText("working");
});

test("one slow answer inside the limit shows no banner", async ({ page }) => {
  test.setTimeout(60_000);
  let slow: Route | null = null;
  const reads = await afterOneGoodAnswer(page, async (route, read) => {
    if (read === 2) slow = route;
    else await route.fulfill({ json: state });
  });
  await page.goto("/#/agents");
  await expect(header(page)).toContainText("connected");

  await expect.poll(() => reads.count, { timeout: 10_000 }).toBe(2);
  await page.waitForTimeout(6_000);
  await expect(banner(page)).toHaveCount(0);
  await slow!.fulfill({ json: state });

  // Past the limit of the first answer: the slow one counts.
  await expect.poll(() => reads.count, { timeout: 10_000 }).toBeGreaterThanOrEqual(3);
  await expect(banner(page)).toHaveCount(0);
  await expect(header(page)).toContainText("connected");
});
