import { expect, test } from "@playwright/test";
import { mockConsole, state } from "./mocks";

// CB-582 (sop-v2/16 §7.4): the console's per-agent Stop, Kill, Interrupt and Send message. Each disruptive action asks
// first; interrupt and send message collect the operator's words and post them with the action.

test("stop, kill, interrupt and send a message each ask and call the local action API", async ({ page }) => {
  await mockConsole(page);
  const calls: { action: string; url: string }[] = [];
  await page.route(/\/api\/local\/agents\/dev-agent\/(stop|kill|interrupt|send-message)(\?.*)?$/, async (route) => {
    calls.push({ action: route.request().url().split("?")[0].split("/").pop()!, url: route.request().url() });
    await route.fulfill({ status: 204, body: "" });
  });
  await page.goto("/#/agents");
  await page.getByRole("button", { name: "dev-agent" }).click();
  const drawer = page.getByTestId("agent-drawer");
  await expect(drawer.getByTestId("action-stop")).toBeEnabled();

  // Stop and kill each ask first.
  await drawer.getByTestId("action-stop").click();
  await expect(page.getByTestId("confirm-yes")).toBeVisible();
  await page.getByTestId("confirm-yes").click();
  await expect.poll(() => calls.map((c) => c.action)).toContain("stop");

  await drawer.getByTestId("action-kill").click();
  await expect(page.getByTestId("confirm-yes")).toBeVisible();
  await page.getByTestId("confirm-yes").click();
  await expect.poll(() => calls.map((c) => c.action)).toContain("kill");

  // Interrupt collects the message and sends it with the action.
  await drawer.getByTestId("action-interrupt").click();
  await page.getByTestId("action-message").fill("use the other file");
  await page.getByTestId("message-send").click();
  await expect.poll(() => new URL(calls.find((c) => c.action === "interrupt")!.url).searchParams.get("message"))
    .toBe("use the other file");

  // Send message queues one for the next turn.
  await drawer.getByTestId("action-send-message").click();
  await page.getByTestId("action-message").fill("after the build");
  await page.getByTestId("message-send").click();
  await expect.poll(() => new URL(calls.find((c) => c.action === "send-message")!.url).searchParams.get("message"))
    .toBe("after the build");
});

// CB-89: the console shows what the action did, not just that the button worked (a wake can start, be queued, or be
// refused because the agent is paused, at its limit or has nothing new).
test("a wake shows the outcome the client returned", async ({ page }) => {
  await mockConsole(page);
  await page.route(/\/api\/local\/agents\/dev-agent\/wake(\?.*)?$/, (route) => route.fulfill({ json: { ok: true, result: "Started" } }));
  await page.goto("/#/agents");
  await page.getByRole("button", { name: "dev-agent" }).click();
  const drawer = page.getByTestId("agent-drawer");

  await drawer.getByRole("button", { name: "Start / resume" }).click();

  await expect(drawer.getByTestId("action-result")).toHaveText("Started");
});

test("an action the client refuses shows its reason", async ({ page }) => {
  await mockConsole(page);
  await page.route(/\/api\/local\/agents\/dev-agent\/wake(\?.*)?$/, (route) =>
    route.fulfill({ status: 409, contentType: "application/json", body: JSON.stringify({ detail: "the agent is at its usage limit" }) }),
  );
  await page.goto("/#/agents");
  await page.getByRole("button", { name: "dev-agent" }).click();
  const drawer = page.getByTestId("agent-drawer");

  await drawer.getByRole("button", { name: "Start / resume" }).click();

  await expect(drawer.getByTestId("action-result")).toHaveText("the agent is at its usage limit");
});

test("stop, kill and interrupt are disabled while the agent is idle; send message is always available", async ({ page }) => {
  await mockConsole(page);
  const idle = { ...state, agents: [{ ...state.agents[0], status: "idle" }] };
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) => route.fulfill({ json: idle }));
  await page.goto("/#/agents");
  await page.getByRole("button", { name: "dev-agent" }).click();
  const drawer = page.getByTestId("agent-drawer");
  await expect(drawer.getByTestId("action-stop")).toBeDisabled();
  await expect(drawer.getByTestId("action-kill")).toBeDisabled();
  await expect(drawer.getByTestId("action-interrupt")).toBeDisabled();
  await expect(drawer.getByTestId("action-send-message")).toBeEnabled();
});

