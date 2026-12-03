import { expect, test } from "@playwright/test";
import { auditRows as seededActions, mockConsole } from "./mocks";

// CB-655: each agent CLI on the Devices and builds page has a path setting. Check & save validates it with --version
// (the server refuses a bad one with the reason) and the change lands in the Audit log.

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

