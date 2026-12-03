import { expect, test } from "@playwright/test";
import { mockConsole, stateWith } from "./mocks";

// CB-656: a missing CLI has an Install button. The client asks the PO on the board first; the page shows the result and
// a refusal installs nothing.

/** The shared state with Kilo missing (it has an install recipe; the shared mock finds it). */
function stateWithKiloMissing() {
  const s = stateWith(1);
  const kilo = s.clis.find((c) => c.name === "kilo") as {
    available: boolean;
    path: string | null;
    version: string | null;
    candidates: unknown[];
  };
  Object.assign(kilo, { available: false, path: null, version: null, candidates: [] });
  return s;
}

test("a missing CLI can be installed after the PO's approval", async ({ page }) => {
  await mockConsole(page);
  const state = stateWithKiloMissing();
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) => route.fulfill({ json: state }));
  const posts: string[] = [];
  await page.route(/\/api\/local\/clis\/kilo\/install$/, async (route) => {
    posts.push(route.request().url());
    await route.fulfill({
      json: {
        cli: "kilo-code",
        outcome: "installed",
        ok: true,
        detail: "Kilo Code 7.8.40 installed at C:/tools/kilo.cmd; its path is saved and the status is refreshed.",
        path: "C:/tools/kilo.cmd",
        version: "kilo 7.8.40",
        signIn: "run `kilo` in a terminal and sign in if it asks (the client never handles your credentials).",
        output: [],
      },
    });
  });
  page.on("dialog", (dialog) => dialog.accept());

  await page.goto("/#/devices");
  await page.getByTestId("cli-install-kilo").click();

  await expect.poll(() => posts.length).toBe(1);
  const result = page.getByTestId("cli-install-result-kilo");
  await expect(result).toContainText("installed");
  await expect(result).toContainText("7.8.40");
  await expect(page.getByText("run `kilo` in a terminal", { exact: false })).toBeVisible();
});

test("a refused install says nothing was installed", async ({ page }) => {
  await mockConsole(page);
  const state = stateWithKiloMissing();
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) => route.fulfill({ json: state }));
  await page.route(/\/api\/local\/clis\/kilo\/install$/, (route) =>
    route.fulfill({
      json: {
        cli: "kilo-code",
        outcome: "refused",
        ok: false,
        detail: "The PO refused the install (approval #4): no. Nothing was installed.",
        path: null,
        version: null,
        signIn: null,
        output: [],
      },
    }),
  );
  page.on("dialog", (dialog) => dialog.accept());

  await page.goto("/#/devices");
  await page.getByTestId("cli-install-kilo").click();

  await expect(page.getByTestId("cli-install-result-kilo")).toContainText("Nothing was installed");
});