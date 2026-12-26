import { readdirSync, readFileSync, statSync } from "node:fs";
import { join } from "node:path";
import { expect, test, type Locator, type Page } from "@playwright/test";
import { mockConsole, stateWith } from "./mocks";

// CB-3459 (PO, 2026-12-26): the page asks in its own dialog, never in the browser's confirm box. The five places that
// used window.confirm are walked the same way: open, cancel, Esc, a click beside it, confirm once (also after a
// double click), keyboard only, and a screen of 360 px.

interface Place {
  name: string;
  path: string;
  /** Extra mocks the place needs, on top of mockConsole. */
  arrange?: (page: Page) => Promise<void>;
  /** The button that asks. */
  trigger: (page: Page) => Locator;
  /** The request the confirmed action sends. */
  request: { method: string; url: RegExp; json: unknown };
  title: string;
  /** The text the browser's box showed before; the dialog shows the same. */
  text: string;
  /** The word on the button that does it. */
  action: string;
  /** False where the button that asked is switched off while its action runs, as before this card: it cannot hold the
   * focus then. Cancel and Esc give the focus back in every place. */
  focusBackAfterConfirm?: boolean;
}

const latest = { version: "10.0.0+bbbbbbb", file: "coordboard-client-win-x64.zip", size: 1234, sha256: "a".repeat(64), os: "win-x64" };

function stateWithKiloMissing() {
  const s = stateWith(1);
  const kilo = s.clis.find((c) => c.name === "kilo") as { available: boolean; path: string | null; version: string | null; candidates: unknown[] };
  Object.assign(kilo, { available: false, path: null, version: null, candidates: [] });
  return s;
}

const installResult = {
  cli: "kilo-code", outcome: "installed", ok: true, detail: "Kilo Code 7.8.40 installed.", path: "C:/tools/kilo.cmd", version: "kilo 7.8.40", signIn: null, output: [],
};

const PLACES: Place[] = [
  {
    name: "update the client",
    path: "/#/devices",
    arrange: async (page) => {
      await page.route(/\/api\/local\/update\/available(\?.*)?$/, (route) =>
        route.fulfill({ json: { current: "1.4.2", latest, updateAvailable: true, updating: false, lastUpdate: null, error: null } }),
      );
    },
    trigger: (page) => page.getByTestId("build-update-button"),
    request: {
      method: "POST",
      url: /\/api\/local\/update$/,
      json: { outcome: "updating", detail: "Updating to 10.0.0+bbbbbbb.", current: "1.4.2", latest: latest.version, newDir: "C:/b/new" },
    },
    title: "Update the client",
    text: "Update the client to 10.0.0+bbbbbbb? The client stops and the new build starts in a new window; its agents come back on the same conversations. If the new build does not start, this build comes back.",
    action: "Update",
    focusBackAfterConfirm: false,
  },
  {
    name: "install an agent app (Devices)",
    path: "/#/devices",
    arrange: async (page) => {
      const state = stateWithKiloMissing();
      await page.route(/\/api\/local\/state(\?.*)?$/, (route) => route.fulfill({ json: state }));
    },
    trigger: (page) => page.getByTestId("cli-install-kilo"),
    request: { method: "POST", url: /\/api\/local\/clis\/kilo\/install$/, json: installResult },
    title: "Install an agent app",
    text: "Install kilo? It asks the PO for approval on the board and installs only after Approve. You will sign in yourself afterwards.",
    action: "Install",
    focusBackAfterConfirm: false,
  },
  {
    name: "install an agent app (Doctor)",
    path: "/#/doctor",
    arrange: async (page) => {
      const report = {
        at: new Date().toISOString(),
        processes: 3,
        healthy: false,
        findings: [
          {
            id: "acp-adapter-missing:claude-main", check: "acp-adapter", agent: "claude-main", severity: "medium",
            title: "Claude ACP adapter not installed", evidence: "claude-agent-acp was not found", fix: "Install it from this page.",
            fixKind: "manual", card: "CB-2205", installCli: "claude-agent-acp",
          },
        ],
      };
      await page.route(/\/api\/local\/doctor(\?.*)?$/, (route) => route.fulfill({ json: report }));
    },
    trigger: (page) => page.getByTestId("install-acp-adapter-missing:claude-main"),
    request: { method: "POST", url: /\/api\/local\/clis\/claude-agent-acp\/install$/, json: { ...installResult, cli: "claude-agent-acp" } },
    title: "Install an agent app",
    text: "Install claude-agent-acp? It asks the PO for approval on the board and installs only after Approve. You will sign in yourself afterwards.",
    action: "Install",
    focusBackAfterConfirm: false,
  },
  {
    name: "new device key",
    path: "/#/devices",
    trigger: (page) => page.getByTestId("device-rotate"),
    request: { method: "POST", url: /\/api\/local\/device\/rotate$/, json: { fingerprint: "sha256:new" } },
    title: "New device key",
    text: "Make a new device key now? The old key stops working at once.",
    action: "Rotate key",
  },
  {
    name: "remove a project from this computer",
    path: "/#/devices",
    trigger: (page) => page.getByTestId("project-remove-OPS"),
    request: { method: "DELETE", url: /\/api\/local\/projects\/OPS$/, json: {} },
    title: "Remove OPS from this computer",
    text: "Stop serving OPS here? Its device key, sign-in and agents are deleted on this machine; the other projects keep running.",
    action: "Remove",
    focusBackAfterConfirm: false,
  },
];

interface Watch {
  /** The requests of the confirmed action. */
  sent: string[];
  /** Browser boxes (alert, confirm, prompt) the page opened: must stay empty. */
  browserBoxes: string[];
}

async function open(page: Page, place: Place): Promise<Watch> {
  const watch: Watch = { sent: [], browserBoxes: [] };
  page.on("dialog", (d) => {
    watch.browserBoxes.push(`${d.type()}: ${d.message()}`);
    void d.dismiss();
  });
  await mockConsole(page);
  await place.arrange?.(page);
  await page.route(place.request.url, async (route) => {
    if (route.request().method() !== place.request.method) {
      await route.fallback();
      return;
    }
    watch.sent.push(route.request().url());
    // Slow enough that a second click would arrive while the first request still runs.
    await new Promise((r) => setTimeout(r, 400));
    await route.fulfill({ json: place.request.json });
  });
  await page.goto(place.path);
  await expect(place.trigger(page)).toBeVisible();
  return watch;
}

const inside = (dialog: Locator) => dialog.evaluate((el) => el.contains(document.activeElement));

for (const place of PLACES) {
  test.describe(`asks in the page's dialog: ${place.name}`, () => {
    test("shows a title, the same text as before, the action's own button and Cancel", async ({ page }) => {
      const watch = await open(page, place);

      await place.trigger(page).click();

      const dialog = page.getByRole("dialog", { name: place.title, exact: true });
      await expect(dialog).toBeVisible();
      await expect(dialog.getByText(place.text, { exact: true })).toBeVisible();
      await expect(dialog.getByRole("button", { name: place.action, exact: true })).toBeVisible();
      // The safe choice has the focus.
      await expect(dialog.getByRole("button", { name: "Cancel", exact: true })).toBeFocused();
      expect(watch.browserBoxes).toEqual([]);
      expect(watch.sent).toEqual([]);
    });

    test("Cancel changes nothing and gives the focus back", async ({ page }) => {
      const watch = await open(page, place);
      await place.trigger(page).click();
      const dialog = page.getByRole("dialog", { name: place.title, exact: true });

      await dialog.getByRole("button", { name: "Cancel", exact: true }).click();

      await expect(dialog).toHaveCount(0);
      await expect(place.trigger(page)).toBeFocused();
      expect(watch.sent).toEqual([]);
      expect(watch.browserBoxes).toEqual([]);
    });

    test("Esc changes nothing and gives the focus back", async ({ page }) => {
      const watch = await open(page, place);
      await place.trigger(page).click();
      const dialog = page.getByRole("dialog", { name: place.title, exact: true });
      await expect(dialog).toBeVisible();

      await page.keyboard.press("Escape");

      await expect(dialog).toHaveCount(0);
      await expect(place.trigger(page)).toBeFocused();
      expect(watch.sent).toEqual([]);
    });

    test("a click beside the dialog changes nothing", async ({ page }) => {
      const watch = await open(page, place);
      await place.trigger(page).click();
      const dialog = page.getByRole("dialog", { name: place.title, exact: true });
      await expect(dialog).toBeVisible();

      await page.mouse.click(4, 4);

      await expect(dialog).toHaveCount(0);
      expect(watch.sent).toEqual([]);
    });

    test("the action runs once, also after a double click", async ({ page }) => {
      const watch = await open(page, place);
      await place.trigger(page).click();
      const dialog = page.getByRole("dialog", { name: place.title, exact: true });

      await dialog.getByRole("button", { name: place.action, exact: true }).dblclick();

      await expect(dialog).toHaveCount(0);
      await expect.poll(() => watch.sent.length).toBe(1);
      // Long enough for a second request to have shown itself.
      await page.waitForTimeout(700);
      expect(watch.sent).toHaveLength(1);
      expect(watch.browserBoxes).toEqual([]);
    });

    test("works with the keyboard alone, and Tab stays in the dialog", async ({ page }) => {
      const watch = await open(page, place);
      await place.trigger(page).focus();
      await page.keyboard.press("Enter");
      const dialog = page.getByRole("dialog", { name: place.title, exact: true });
      await expect(dialog).toBeVisible();

      for (let i = 0; i < 5; i++) {
        await page.keyboard.press("Tab");
        expect(await inside(dialog)).toBe(true);
      }
      await page.keyboard.press("Shift+Tab");
      expect(await inside(dialog)).toBe(true);

      await dialog.getByRole("button", { name: place.action, exact: true }).focus();
      await page.keyboard.press("Enter");

      await expect(dialog).toHaveCount(0);
      await expect.poll(() => watch.sent.length).toBe(1);
      if (place.focusBackAfterConfirm !== false) await expect(place.trigger(page)).toBeFocused();
    });

    test("fits a screen of 360 px", async ({ page }) => {
      await page.setViewportSize({ width: 360, height: 640 });
      await open(page, place);
      await place.trigger(page).click();
      const dialog = page.getByRole("dialog", { name: place.title, exact: true });
      await expect(dialog).toBeVisible();

      for (const part of [dialog, dialog.getByRole("button", { name: place.action, exact: true }), dialog.getByRole("button", { name: "Cancel", exact: true })]) {
        const box = await part.boundingBox();
        expect(box).not.toBeNull();
        expect(box!.x).toBeGreaterThanOrEqual(0);
        expect(box!.x + box!.width).toBeLessThanOrEqual(360);
        expect(box!.y).toBeGreaterThanOrEqual(0);
        expect(box!.y + box!.height).toBeLessThanOrEqual(640);
      }
    });
  });
}

test("an upgrade asks with its own title, text and button", async ({ page }) => {
  await mockConsole(page);
  const state = stateWith(1);
  state.clis.push({
    name: "claude-agent-acp", provider: "anthropic", available: true, path: "C:/npm/claude-agent-acp.cmd",
    version: "0.118.0", pinnedVersion: "0.118.1", upgradeAvailable: true, reason: null,
  });
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) => route.fulfill({ json: state }));
  await page.goto("/#/devices");

  await page.getByTestId("cli-upgrade-claude-agent-acp").click();

  const dialog = page.getByRole("dialog", { name: "Upgrade an agent app", exact: true });
  await expect(dialog.getByText("Upgrade claude-agent-acp to 0.118.1? It asks the PO for approval on the board and upgrades only after Approve.", { exact: true })).toBeVisible();
  await expect(dialog.getByRole("button", { name: "Upgrade", exact: true })).toBeVisible();
});

test("while the client restarts the page says so, as before", async ({ page }) => {
  const place = PLACES[0];
  await open(page, place);
  await place.trigger(page).click();

  await page.getByRole("dialog", { name: place.title, exact: true }).getByRole("button", { name: "Update", exact: true }).click();

  await expect(page.getByTestId("build-update-result")).toContainText("Updating to 10.0.0+bbbbbbb");
  await expect(page.getByTestId("build-update-button")).toBeDisabled();
  await expect(page.getByTestId("build-update-button")).toHaveText("Updating…");
});

// Keeps it so: no browser box in the page's source. The app has no lint step, so this test reads the files.
test("no window.confirm, alert or prompt is left in clients/local/src", () => {
  const root = join(process.cwd(), "src");
  const files: string[] = [];
  const walk = (dir: string) => {
    for (const name of readdirSync(dir)) {
      const full = join(dir, name);
      if (statSync(full).isDirectory()) walk(full);
      else if (/\.(ts|tsx)$/.test(name)) files.push(full);
    }
  };
  walk(root);
  expect(files.length).toBeGreaterThan(30);

  // A call of the browser's own box: confirm(...), alert(...), prompt(...), bare or on window / globalThis / self.
  const box = /(^|[^.\w$])(?:(?:window|globalThis|self)\s*\.\s*)?(confirm|alert|prompt)\s*\(/;
  const found: string[] = [];
  for (const file of files) {
    readFileSync(file, "utf8").split("\n").forEach((line, index) => {
      const code = line.replace(/\/\/.*$/, "");
      if (box.test(code)) found.push(`${file.slice(root.length + 1)}:${index + 1}: ${line.trim()}`);
    });
  }
  expect(found).toEqual([]);
});
