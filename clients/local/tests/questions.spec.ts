import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { expect, test, type Page } from "@playwright/test";
import { mockConsole, stateWith } from "./mocks";

// CB-3459: every question is the page's own dialog, never the browser's box: Cancel, Esc and a click beside it do
// nothing, the action runs once, the keyboard stays inside and goes back to the button, and it fits a 360 px screen.

const SRC = fileURLToPath(new URL("../src", import.meta.url));

test("no page of the console opens a box of the browser", () => {
  const files = readdirSync(SRC, { recursive: true, encoding: "utf8" }).filter((f) => /\.tsx?$/.test(f));
  expect(files.length).toBeGreaterThan(30);
  const found = files.filter((f) => /(^|[^.\w])(window\.)?(confirm|alert|prompt)\(/m.test(readFileSync(join(SRC, f), "utf8")));
  expect(found).toEqual([]);
});

type Question = { name: string; page: string; button: (page: Page) => ReturnType<Page["getByRole"]>; title: string; says: string; yes: string; sends: RegExp; method: string };
const QUESTIONS: Question[] = [
  { name: "update", page: "devices", button: (p) => p.getByTestId("build-update-button"), title: "Update the client to 9.9.9?", says: "The client stops and the new build starts", yes: "Update", sends: /\/api\/local\/update$/, method: "POST" },
  { name: "install", page: "devices", button: (p) => p.getByTestId("cli-install-kilo"), title: "Install kilo?", says: "It asks the PO for approval", yes: "Install", sends: /\/clis\/kilo\/install$/, method: "POST" },
  { name: "new key", page: "devices", button: (p) => p.getByRole("button", { name: "Rotate key" }), title: "Make a new device key now?", says: "The old key stops working at once.", yes: "Rotate key", sends: /\/api\/local\/device\//, method: "POST" },
  { name: "remove project", page: "devices", button: (p) => p.getByTestId("projects").getByRole("button", { name: "Remove" }), title: "Stop serving OPS here?", says: "are deleted on this machine", yes: "Remove", sends: /\/api\/local\/projects\//, method: "DELETE" },
];

async function serve(page: Page, q: Question) {
  await mockConsole(page);
  const state = stateWith(1);
  const clis = state.clis.map((c) => (c.name === "kilo" ? { ...c, available: false, path: null, version: null, reason: "not found", candidates: [] } : c));
  await page.route(/\/api\/local\/state(\?.*)?$/, (r) => r.fulfill({ json: { ...state, clis, device: { ...state.device, status: "approved" } } }));
  await page.route(/\/api\/local\/update\/available$/, (r) =>
    r.fulfill({ json: { current: "1.4.2", latest: { version: "9.9.9", file: "f.zip", size: 1, sha256: "a".repeat(64) }, updateAvailable: true, updating: false, lastUpdate: null, error: null } }));
  const sent: string[] = [];
  page.on("request", (r) => { if (r.method() === q.method && q.sends.test(new URL(r.url()).pathname)) sent.push(r.url()); });
  await page.route((url) => q.sends.test(url.pathname), (r) => (r.request().method() === q.method ? r.fulfill({ json: { outcome: "busy", detail: "test", ok: true, output: [] } }) : r.fallback()));
  const boxes: string[] = [];
  page.on("dialog", (d) => { boxes.push(d.message()); void d.dismiss(); });
  await page.setViewportSize({ width: 360, height: 640 });
  await page.goto(`/#/${q.page}`);
  await expect(q.button(page)).toBeVisible();
  return { sent, boxes };
}

for (const q of QUESTIONS) {
  test(`${q.name}: Cancel, Esc and a click beside it change nothing; the yes runs it once`, async ({ page }) => {
    const { sent, boxes } = await serve(page, q);
    const button = q.button(page);
    const dialog = page.getByRole("dialog");
    const closes = [
      () => page.getByTestId("confirm-cancel").click(),
      () => page.keyboard.press("Escape"),
      () => page.mouse.click(5, 5),
    ];
    for (const close of closes) {
      await button.focus();
      await page.keyboard.press("Enter");
      await expect(dialog).toContainText(q.title);
      await expect(dialog).toContainText(q.says);
      await expect(page.getByTestId("confirm-cancel")).toBeFocused();
      await page.keyboard.press("Tab");
      await expect(page.getByTestId("confirm-yes")).toBeFocused();
      await page.keyboard.press("Tab");
      await expect(page.getByTestId("confirm-cancel")).toBeFocused();
      const box = (await dialog.boundingBox())!;
      expect(box.x).toBeGreaterThanOrEqual(0);
      expect(box.x + box.width).toBeLessThanOrEqual(360);
      expect(box.y + box.height).toBeLessThanOrEqual(640);
      await close();
      await expect(dialog).toHaveCount(0);
      await expect(button).toBeFocused();
    }
    expect(sent).toEqual([]);

    await button.click();
    await expect(page.getByTestId("confirm-yes")).toHaveText(q.yes);
    await page.getByTestId("confirm-yes").evaluate((el) => { (el as HTMLButtonElement).click(); (el as HTMLButtonElement).click(); });
    await expect(dialog).toHaveCount(0);
    await expect.poll(() => sent.length).toBe(1);
    await page.waitForTimeout(200);
    expect(sent).toHaveLength(1);
    expect(boxes).toEqual([]);
  });
}
