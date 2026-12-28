import { expect, test } from "@playwright/test";
import { mockConsole, stateWith } from "./mocks";

// CB-3675: Sign in opens the board's page; a short code only when the person picks it.
test("sign in waits for the press on the board's page, and a code can be used instead", async ({ page }) => {
  await mockConsole(page);
  let signedIn = false;
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) => {
    const state = stateWith(1);
    return route.fulfill({ json: { ...state, device: { ...state.device, signedIn } } });
  });
  const sent: unknown[] = [];
  const base = { reused: false, lines: [], opened: true, agent: null };
  const inBrowser = { ...base, id: "00000000-0000-0000-0000-000000000001", state: "waiting", way: "browser", authorizeUrl: "https://board.test/connect/authorize?x=1", userCode: null, verificationUri: null };
  const byCode = { ...base, id: "00000000-0000-0000-0000-000000000002", state: "waiting", way: "code", authorizeUrl: null, userCode: "CODE-1", verificationUri: "https://board.test/connect/verify" };
  await page.route(/\/api\/local\/signin$/, (route) => {
    const body = route.request().postDataJSON() as { code: boolean };
    sent.push(body);
    return route.fulfill({ json: body.code ? byCode : inBrowser });
  });
  await page.route(/\/api\/local\/connect\//, (route) =>
    route.fulfill({ json: route.request().url().endsWith("1") ? inBrowser : { ...byCode, state: signedIn ? "connected" : "waiting" } }),
  );

  await page.goto("/#/devices");
  await page.getByRole("button", { name: "Sign in to coordboard" }).click();
  const waiting = page.getByTestId("sign-in-waiting");
  await expect(waiting).toContainText("Press the button on the board's page");
  await expect(waiting.getByRole("link", { name: "Open the board's page" })).toHaveAttribute("href", inBrowser.authorizeUrl);

  await waiting.getByRole("button", { name: "Use a code instead" }).click();
  await expect(page.getByTestId("sign-in-code")).toHaveText("CODE-1");
  expect(sent).toEqual([{ code: false }, { code: true }]);

  signedIn = true;
  await expect(waiting).toBeHidden();
  await expect(page.getByRole("button", { name: "Sign out" })).toBeVisible();
});
