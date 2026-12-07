import { expect, test } from "@playwright/test";
import { livePoint, metricsForAgents, mockConsole } from "./mocks";

// CB-421: the console's performance budget, enforced in the suite. The test runs against the Vite dev
// server (the larger, unminified bundle), so a green result is a stricter promise than production.
// It paints in under a second and one live point reaches the page while 20 agents are on the charts,
// without a long task over 250 ms.

test("first paint < 1 s and a live update stays smooth with 20 agents", async ({ page }) => {
  await mockConsole(page, { agents: 20, points: metricsForAgents(20) });
  // Headless Chromium exposes no paint-timing entries here, so the first frame after the app's first
  // content is the measurement: a MutationObserver sees the root gain children and the next frame
  // records when it could be painted.
  await page.addInitScript(() => {
    const record = () => {
      const root = document.getElementById("root");
      if (!root || root.childElementCount === 0) return false;
      requestAnimationFrame(() => {
        const target = window as unknown as { __firstContent?: number };
        if (target.__firstContent === undefined) target.__firstContent = performance.now();
      });
      return true;
    };
    const observer = new MutationObserver(() => {
      if (record()) observer.disconnect();
    });
    observer.observe(document.documentElement, { childList: true, subtree: true });
  });

  await page.goto("http://localhost:4177/");
  await expect(page.getByRole("heading", { name: "Overview", level: 2 })).toBeVisible();

  const fcp = await page.evaluate(() => {
    const marker = (window as unknown as { __firstContent?: number }).__firstContent;
    const navigation = performance.getEntriesByType("navigation")[0] as PerformanceNavigationTiming | undefined;
    return marker ?? navigation?.domContentLoadedEventEnd ?? Number.NaN;
  });
  expect(fcp, "first content (ms)").toBeGreaterThan(0);
  expect(fcp, "first content (ms)").toBeLessThan(1_000);

  await page.evaluate(() => {
    // CB-902: a long task is kept with its start, so only the ones during the live update count below; the
    // charts' first render of 20 agents (before the update) is the first-paint budget's, not this one's.
    const longTasks: { start: number; duration: number }[] = [];
    (window as unknown as { __longTasks: typeof longTasks }).__longTasks = longTasks;
    try {
      new PerformanceObserver((list) => {
        for (const entry of list.getEntries()) longTasks.push({ start: entry.startTime, duration: entry.duration });
      }).observe({ type: "longtask" });
    } catch {
      // Long Task API absent: the update budget below still runs.
    }
  });

  const before = await page.getByTestId("kpi-calls").innerText();
  // Measure inside the page: from the stream's point to the DOM change, without Playwright's
  // round-trip (which under a loaded CI machine is not a property of the console).
  const elapsed = await page.evaluate((point) => {
    const target = document.querySelector('[data-testid="kpi-calls"]');
    const previous = target?.textContent ?? "";
    const started = performance.now();
    (window as unknown as { __updateStarted: number }).__updateStarted = started;
    return new Promise<number>((resolve) => {
      if (!target) {
        resolve(0);
        return;
      }
      const observer = new MutationObserver(() => {
        if (target.textContent !== previous) {
          observer.disconnect();
          resolve(performance.now() - started);
        }
      });
      observer.observe(target, { childList: true, subtree: true, characterData: true });
      (window as unknown as { __pushMetric: (p: unknown) => void }).__pushMetric(point);
      window.setTimeout(() => {
        observer.disconnect();
        resolve(performance.now() - started);
      }, 5_000);
    });
  }, { ...livePoint(), count: 500, sum: 50_000 });
  await expect(page.getByTestId("kpi-calls")).not.toHaveText(before);
  expect(elapsed, "live update (ms)").toBeLessThan(500);

  const longest = await page.evaluate(async () => {
    // Long-task entries arrive after the task: give the observer two frames to deliver them.
    await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)));
    const w = window as unknown as { __longTasks?: { start: number; duration: number }[]; __updateStarted: number };
    const during = (w.__longTasks ?? []).filter((t) => t.start + t.duration >= w.__updateStarted).map((t) => t.duration);
    return during.length === 0 ? 0 : Math.max(...during);
  });
  expect(longest, "longest long task during the live update (ms)").toBeLessThan(250);
});