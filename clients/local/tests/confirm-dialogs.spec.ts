import { readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";
import { expect, test, type Page } from "@playwright/test";
import { mockConsole, stateWith } from "./mocks";

// CB-3459: the client's page asks with its own dialog, never with the browser's box.

const project = (key: string, first: boolean) => ({
  project: key, server: "https://localhost:7030", tenant: "acme", path: first ? "/" : `/projects/${key}/`, first,
  deviceId: "6f7a4c5e-2f0c-4c1e-9b3a-1a2b3c4d5e6f", deviceStatus: "approved", port: 7788, agents: [],
});

type Place = { name: string; open: (page: Page) => Promise<void>; call: RegExp; title: string; confirm: string };

const places: Place[] = [
  {
    name: "update the client", title: "Update the client?", confirm: "Update", call: /\/api\/local\/update$/,
    open: (page) => page.getByTestId("build-update-button").click(),
  },
  {
    name: "install an agent CLI", title: "Install kilo?", confirm: "Install", call: /\/api\/local\/clis\/kilo\/install$/,
    open: (page) => page.getByTestId("cli-install-kilo").click(),
  },
  {
    name: "make a new device key", title: "Rotate key?", confirm: "Rotate key", call: /\/api\/local\/device\/rotate$/,
    open: (page) => page.getByRole("button", { name: "Rotate key" }).click(),
  },
  {
    name: "remove a project", title: "Remove CB?", confirm: "Remove", call: /\/api\/local\/projects\/CB$/,
    open: (page) => page.getByTestId("projects").getByRole("button", { name: "Remove" }).click(),
  },
];

async function open(page: Page, place: Place) {
  const calls: string[] = [];
  let browserBoxes = 0;
  page.on("dialog", (dialog) => {
    browserBoxes++;
    return dialog.dismiss();
  });
  await mockConsole(page);
  const state = stateWith(1);
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) =>
    route.fulfill({ json: { ...state, clis: [{ name: "kilo", available: false, path: null, version: null, candidates: [] }] } }),
  );
  await page.route(/\/api\/local\/update\/available(\?.*)?$/, (route) =>
    route.fulfill({ json: { current: "1.4.2", latest: { version: "2.0.0", file: "f", size: 1, sha256: "a" }, updateAvailable: true, updating: false, lastUpdate: null, error: null } }),
  );
  await page.route(/\/api\/local\/projects$/, (route) => route.fulfill({ json: [project("BIM", true), project("CB", false)] }));
  await page.route(place.call, (route) => {
    calls.push(route.request().method());
    return route.fulfill({ status: 500, json: { detail: "stopped by the test" } });
  });
  await page.goto("/#/devices");
  await place.open(page);
  return { calls, boxes: () => browserBoxes };
}

for (const place of places) {
  test(`CB-3459: ${place.name}: our dialog; Cancel, Esc and a click beside it change nothing; a double click acts once`, async ({ page }) => {
    await page.setViewportSize({ width: 360, height: 740 });
    const { calls, boxes } = await open(page, place);
    const dialog = page.getByRole("dialog", { name: place.title });
    await expect(dialog).toBeVisible();
    expect(boxes()).toBe(0);
    const box = (await dialog.boundingBox())!;
    expect(box.x).toBeGreaterThanOrEqual(0);
    expect(box.x + box.width).toBeLessThanOrEqual(360);
    await expect(page.getByTestId("confirm-yes")).toHaveText(place.confirm);

    // The keyboard starts on the safe choice, stays inside, and comes back to the button.
    await expect(page.getByTestId("confirm-cancel")).toBeFocused();
    await page.keyboard.press("Tab");
    await expect(page.getByTestId("confirm-yes")).toBeFocused();
    await page.keyboard.press("Tab");
    await expect(page.getByTestId("confirm-cancel")).toBeFocused();
    await page.keyboard.press("Escape");
    await expect(dialog).toHaveCount(0);
    expect(await page.evaluate(() => document.activeElement?.tagName)).toBe("BUTTON");

    await place.open(page);
    await page.getByTestId("confirm-cancel").click();
    await expect(dialog).toHaveCount(0);
    await place.open(page);
    await page.mouse.click(4, 4);
    await expect(dialog).toHaveCount(0);
    expect(calls).toEqual([]);

    await place.open(page);
    await page.getByTestId("confirm-yes").dblclick();
    await expect(dialog).toHaveCount(0);
    await expect.poll(() => calls.length).toBe(1);
  });
}

test("CB-3459: no browser box is left in the client's page", () => {
  const root = "src";
  const found = readdirSync(root, { recursive: true, encoding: "utf8" })
    .filter((file) => /\.tsx?$/.test(file))
    .filter((file) => /\bwindow\.(confirm|alert|prompt)\s*\(|(^|[^.\w])(confirm|alert|prompt)\(/m.test(readFileSync(join(root, file), "utf8")));
  expect(found).toEqual([]);
});
