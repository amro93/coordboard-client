import { expect, test } from "@playwright/test";
import { mockConsole, state } from "./mocks";

// CB-582 (sop-v2/16 §7.4): the console's per-agent Stop, Kill, Interrupt and Send message. Each disruptive action asks
// first; interrupt and send message collect the operator's words and post them with the action.

test("stop, kill, interrupt and send a message each ask and call the local action API", async ({ page }) => {
  await mockConsole(page);
  const calls: { action: string; url: string; body: string | null }[] = [];
  await page.route(/\/api\/local\/agents\/dev-agent\/(stop|kill|interrupt|send-message)(\?.*)?$/, async (route) => {
    calls.push({
      action: route.request().url().split("?")[0].split("/").pop()!,
      url: route.request().url(),
      body: route.request().postData(),
    });
    await route.fulfill({ json: { ok: true, result: "ok" } });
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

  // CB-669: interrupt collects the message and carries it in the JSON body; the URL has no message.
  await drawer.getByTestId("action-interrupt").click();
  await page.getByTestId("action-message").fill("use the other file");
  await page.getByTestId("message-send").click();
  await expect.poll(() => calls.find((c) => c.action === "interrupt")?.body).not.toBeNull();
  const interrupt = calls.find((c) => c.action === "interrupt")!;
  expect(new URL(interrupt.url).searchParams.has("message")).toBe(false);
  expect(JSON.parse(interrupt.body!)).toEqual({ message: "use the other file" });

  // Send message queues one for the next turn, the same way.
  await drawer.getByTestId("action-send-message").click();
  await page.getByTestId("action-message").fill("after the build");
  await page.getByTestId("message-send").click();
  await expect.poll(() => calls.find((c) => c.action === "send-message")?.body).not.toBeNull();
  const sent = calls.find((c) => c.action === "send-message")!;
  expect(new URL(sent.url).searchParams.has("message")).toBe(false);
  expect(JSON.parse(sent.body!)).toEqual({ message: "after the build" });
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

test("CB-720: Kilo agent shows Start Kilo session and calls /kilo-session/start", async ({ page }) => {
  await mockConsole(page);
  const kilo = {
    ...state,
    agents: [{ ...state.agents[0], app: "kilo", status: "no session", sessionId: null }],
  };
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) => route.fulfill({ json: kilo }));
  let called = false;
  await page.route(/\/api\/local\/agents\/dev-agent\/kilo-session\/start(\?.*)?$/, (route) => {
    called = true;
    return route.fulfill({ json: { handle: "dev-agent", outcome: "started", detail: "started Kilo session on port 47800" } });
  });
  await page.goto("/#/agents");
  await page.getByRole("button", { name: "dev-agent" }).click();
  const drawer = page.getByTestId("agent-drawer");

  await drawer.getByRole("button", { name: "Start Kilo session" }).click();

  await expect.poll(() => called).toBe(true);
  await expect(drawer.getByTestId("action-result")).toHaveText("started: started Kilo session on port 47800");
});

test("CB-720: attached-session agent with canManageKilo shows Restart Kilo session", async ({ page }) => {
  await mockConsole(page);
  const attachedKilo = {
    ...state,
    agents: [{ ...state.agents[0], app: "attached-session", canManageKilo: true, status: "working", sessionId: "ses_1" }],
  };
  await page.route(/\/api\/local\/state(\?.*)?$/, (route) => route.fulfill({ json: attachedKilo }));
  let restartParam = "";
  await page.route(/\/api\/local\/agents\/dev-agent\/kilo-session\/start(\?.*)?$/, (route) => {
    restartParam = new URL(route.request().url()).searchParams.get("restart") ?? "";
    return route.fulfill({ json: { handle: "dev-agent", outcome: "restarted", detail: "restarted Kilo session on port 47800" } });
  });
  await page.goto("/#/agents");
  await page.getByRole("button", { name: "dev-agent" }).click();
  const drawer = page.getByTestId("agent-drawer");

  await drawer.getByRole("button", { name: "Restart Kilo session" }).click();
  await expect(page.getByTestId("confirm-yes")).toBeVisible();
  await page.getByTestId("confirm-yes").click();

  await expect.poll(() => restartParam).toBe("true");
  await expect(drawer.getByTestId("action-result")).toHaveText("restarted: restarted Kilo session on port 47800");
});

