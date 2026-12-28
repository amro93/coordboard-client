// Presses Update on the client's own page in Edge and watches that page until it says how the update ended.
// usage: node press.mjs <result.json>   (TRIAL_LINK: the sign-in link the client printed; never printed here)
import { createRequire } from "node:module";
import { writeFileSync } from "node:fs";

const { chromium } = createRequire(new URL("../../clients/local/package.json", import.meta.url))("@playwright/test");
const link = process.env.TRIAL_LINK;
const base = new URL(link).origin;
const browser = await chromium.launch({ channel: "msedge" });
const result = { before: null, pressedAt: null, endedAt: null, pageSays: null, neededReload: false, after: null };
try {
  const page = await browser.newPage();
  page.on("dialog", (d) => d.accept());
  await page.goto(link);
  await page.goto(`${base}/#/devices`);
  const state = () => page.evaluate(async () => (await fetch("/api/local/state")).json());
  await page.getByTestId("build-update-button").waitFor({ timeout: 60_000 });
  result.before = await state();
  result.pressedAt = new Date().toISOString();
  await page.getByTestId("build-update-button").click();
  // Clients after 1.2.0 ask in a dialog of their own page.
  await page.getByTestId("confirm-yes").click({ timeout: 3_000 }).catch(() => {});

  // The client ends an update that hangs after 90 seconds; before that it waits for the old client to stop.
  const last = page.getByTestId("build-update-last");
  try {
    await last.waitFor({ timeout: 240_000 });
  } catch {
    result.neededReload = true;
    await page.reload().catch(() => {}); // no client runs: the trial says so
    await last.waitFor({ timeout: 10_000 }).catch(() => {});
  }
  if (await last.isVisible()) {
    result.endedAt = new Date().toISOString();
    result.pageSays = (await last.innerText()).trim();
  }
  // The client connects to the board again on its own.
  for (let i = 0; result.endedAt && i < 60; i++) {
    result.after = await state().catch(() => null);
    if (result.after?.device?.status === "approved" && result.after.agents.length > 0) break;
    await page.waitForTimeout(1_000);
  }
} finally {
  writeFileSync(process.argv[2], JSON.stringify(result, null, 2));
  await browser.close();
}
