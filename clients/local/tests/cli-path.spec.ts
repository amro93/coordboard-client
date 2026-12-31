import { expect, test } from "@playwright/test";
import { auditRows as seededActions, mockConsole } from "./mocks";

// CB-655: each agent CLI on the Devices and builds page has a path setting. Check & save validates it with --version
// (the server refuses a bad one with the reason) and the change lands in the Audit log.


test("the console lists every detected install and marks the one in use", async ({ page }) => {
  await mockConsole(page);
  await page.goto("/#/devices");

  const candidates = page.getByTestId("cli-candidates-kilo");
  await expect(candidates).toBeVisible();
  await expect(candidates).toContainText("npm global");
  await expect(candidates).toContainText("Kilo Desktop");
  await expect(candidates).toContainText("2.0.0");
  await expect(candidates).toContainText("in use");
  const claude = page.getByTestId("cli-candidates-claude-code");
  await expect(claude).toContainText("~/.local/bin");
});
test("CB-3177: Re-check looks for the apps again, says while it does, and says why when it can't", async ({ page }) => {
  await mockConsole(page);
  let fails = false;
  let answer = () => {};
  const held = new Promise<void>((resolve) => (answer = resolve));
  await page.route(/\/api\/local\/clis\/recheck$/, async (route) => {
    expect(route.request().method()).toBe("POST");
    if (fails) return route.fulfill({ status: 500, contentType: "application/problem+json", body: JSON.stringify({ detail: "no room on the disk" }) });
    await held;
    await route.fulfill({ json: [] });
  });
  await page.goto("/#/devices");
  const button = page.getByTestId("cli-recheck");
  await button.click();
  await expect(button).toHaveText("Checking…");
  await expect(button).toBeDisabled();
  const state = page.waitForRequest(/\/api\/local\/state$/);
  answer();
  await state;
  await expect(button).toHaveText("Re-check");
  await expect(page.getByTestId("cli-candidates-kilo")).toBeVisible();

  fails = true;
  await button.click();
  await expect(page.getByRole("alert")).toContainText("no room on the disk");
});
test("a CLI path can be edited, checked and saved, a bad one is refused, and the change is audited", async ({ page }) => {
  await mockConsole(page);
  const posts: string[] = [];
  let saved = false;
  await page.route(/\/api\/local\/clis\/kilo\/path$/, async (route) => {
    const body = JSON.parse(route.request().postData() ?? "{}") as { path?: string };
    posts.push(body.path ?? "");
    if (body.path?.includes("bad"))
    {
      await route.fulfill({
        status: 400,
        contentType: "application/problem+json",
        body: JSON.stringify({ detail: "--version exited 7" }),
      });
      return;
    }

    saved = true;
    await route.fulfill({
      json: { name: "kilo", provider: "kilo", available: true, path: body.path, version: "kilo 1.2.3", reason: null, source: "setting" },
    });
  });
  await page.route(/\/api\/local\/audit(\?.*)?$/, (route) =>
    route.fulfill({
      json: saved
        ? [
            { id: 990, project: "BIM", handle: "cli:kilo", at: new Date().toISOString(), action: "set-path", result: "C:/tools/kilo.exe", ok: true, who: "amro (console)" },
            ...seededActions,
          ]
        : seededActions,
    }),
  );

  await page.goto("/#/devices");
  const input = page.getByTestId("cli-path-kilo");
  await input.fill("C:/tools/kilo.exe");
  await page.getByTestId("cli-save-kilo").click();
  await expect.poll(() => posts).toContain("C:/tools/kilo.exe");

  // A bad path is refused with the server's --version reason and shown, not saved.
  await input.fill("C:/bad/kilo.exe");
  await page.getByTestId("cli-save-kilo").click();
  await expect(page.getByRole("alert")).toContainText("--version exited 7");

  // The change is in the Audit log.
  await page.goto("/#/audit");
  await expect(page.getByText("set-path", { exact: true })).toBeVisible();
  await expect(page.getByText("cli:kilo", { exact: true })).toBeVisible();
});

