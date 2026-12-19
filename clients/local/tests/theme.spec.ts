import { expect, test } from "@playwright/test";
import { mockConsole } from "./mocks";

test.describe("theme and appearance (ported from the dashboard)", () => {
  test("follows the system preference by default and tracks it while set to system", async ({ page }) => {
    await page.emulateMedia({ colorScheme: "dark" });
    await mockConsole(page);
    await page.goto("/");

    await expect(page.locator("html")).toHaveClass(/dark/);
    await page.emulateMedia({ colorScheme: "light" });
    await expect(page.locator("html")).not.toHaveClass(/dark/);
    await page.reload();
    await expect(page.locator("html")).not.toHaveClass(/dark/);
    expect(await page.evaluate(() => localStorage.getItem("fsh.theme"))).toBeNull();
  });

  test("a mode change is applied on <html> and survives reload", async ({ page }) => {
    await mockConsole(page);
    await page.goto("/");
    await expect(page.locator("html")).not.toHaveClass(/dark/);

    await page.getByRole("button", { name: "Appearance" }).click();
    await page.getByRole("button", { name: "Dark", exact: true }).click();
    await expect(page.locator("html")).toHaveClass(/dark/);
    await expect(page.getByRole("button", { name: "Dark", exact: true })).toHaveAttribute("aria-pressed", "true");
    await expect.poll(() => page.evaluate(() => localStorage.getItem("fsh.theme"))).toBe("dark");

    await page.reload();
    await expect(page.locator("html")).toHaveClass(/dark/);

    await page.getByRole("button", { name: "Appearance" }).click();
    await page.getByRole("button", { name: "System", exact: true }).click();
    await expect.poll(() => page.evaluate(() => localStorage.getItem("fsh.theme"))).toBe("system");
    await page.emulateMedia({ colorScheme: "dark" });
    await expect(page.locator("html")).toHaveClass(/dark/);
    await page.emulateMedia({ colorScheme: "light" });
    await expect(page.locator("html")).not.toHaveClass(/dark/);
  });

  test("an accent change lands on <html> (accent-<id>) and survives reload", async ({ page }) => {
    await mockConsole(page);
    await page.goto("/");

    await page.getByRole("button", { name: "Appearance" }).click();
    await page.getByRole("button", { name: "Indigo accent" }).click();
    await expect(page.locator("html")).toHaveClass(/accent-indigo/);
    await expect(page.getByRole("button", { name: "Indigo accent" })).toHaveAttribute("aria-pressed", "true");
    await expect.poll(() => page.evaluate(() => localStorage.getItem("fsh.accent"))).toBe("indigo");

    await page.reload();
    await expect(page.locator("html")).toHaveClass(/accent-indigo/);

    await page.getByRole("button", { name: "Appearance" }).click();
    await page.getByRole("button", { name: "Emerald accent" }).click();
    await expect(page.locator("html")).toHaveClass(/accent-emerald/);
    await expect(page.locator("html")).not.toHaveClass(/accent-indigo/);
  });

  test("font, density and reduced motion apply to <html> and survive reload", async ({ page }) => {
    await mockConsole(page);
    await page.goto("/");
    await page.getByRole("button", { name: "Appearance" }).click();

    await page.getByLabel("Font").selectOption("outfit");
    await expect.poll(() => page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue("--font-sans"))).toContain("Outfit");
    await page.getByLabel("Density").selectOption("compact");
    await expect(page.locator("html")).toHaveClass(/density-compact/);
    await page.getByLabel("Reduce motion").check();
    await expect(page.locator("html")).toHaveClass(/reduce-motion/);

    await page.reload();
    await expect(page.locator("html")).toHaveClass(/density-compact/);
    await expect(page.locator("html")).toHaveClass(/reduce-motion/);
    await expect.poll(() => page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue("--font-sans"))).toContain("Outfit");
  });

  test("existing pages render in both modes", async ({ page }) => {
    for (const mode of ["light", "dark"] as const) {
      await page.addInitScript((m) => localStorage.setItem("fsh.theme", m), mode);
      await mockConsole(page);
      for (const route of ["overview", "agents", "devices"]) {
        await page.goto(`/?mode=${mode}#/${route}`);
        await expect(page.locator("main")).toBeVisible();
        if (mode === "dark") {
          await expect(page.locator("html")).toHaveClass(/dark/);
        } else {
          await expect(page.locator("html")).not.toHaveClass(/dark/);
        }
        await expect(page.getByRole("banner")).toBeVisible();
      }
    }
  });
});
