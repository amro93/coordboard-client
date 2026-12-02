import { defineConfig, devices } from "@playwright/test";

/**
 * Playwright for the local console (CB-415). Tests run against the Vite dev server on port 5177;
 * the local API and the metrics stream are mocked with `page.route` / an EventSource shim, so no
 * coord-client daemon is needed. See clients/local/tests/.
 */
export default defineConfig({
  testDir: "./tests",
  fullyParallel: true,
  forbidOnly: !!process.env.CI,
  retries: process.env.CI ? 2 : 0,
  workers: process.env.CI ? 2 : 4,
  reporter: process.env.CI ? [["github"], ["html", { open: "never" }]] : "list",
  use: {
    baseURL: "http://localhost:5177",
    // CB-634: no transitions in the tests; a colour scan must never race a theme transition.
    reducedMotion: "reduce",
    trace: "on-first-retry",
    actionTimeout: 10_000,
    navigationTimeout: 15_000,
  },
  expect: { timeout: 10_000 },
  projects: [{ name: "chromium", use: { ...devices["Desktop Chrome"] } }],
  // The console tests run against the dev server; CB-421's performance budget runs against the
  // production preview, because first paint is a promise about the build a client ships, not HMR.
  webServer: [
    {
      command: "npm run dev",
      url: "http://localhost:5177",
      reuseExistingServer: !process.env.CI,
      timeout: 60_000,
      stdout: "ignore",
      stderr: "pipe",
    },
    {
      command: "npm run preview:built",
      url: "http://localhost:4177",
      reuseExistingServer: !process.env.CI,
      timeout: 120_000,
      stdout: "ignore",
      stderr: "pipe",
    },
  ],
});