import { expect, test, type Page } from "@playwright/test";
import { mockConsole } from "./mocks";

// CB-1450: the folder step for a person who may have no repository: make a folder, use one, or copy a project.
type Sent = { app: string; folder: string; handle?: string; source: string; cloneUrl?: string };

const ROOT = "C:\\Users\\ada\\Documents\\coordboard";

async function open(page: Page, options: { agents?: { handle: string; app: string; workDir: string | null }[]; refuse?: string; hasGit?: boolean } = {}) {
  await mockConsole(page);
  await page.route(/\/api\/local\/setup(\?.*)?$/, (route) =>
    route.fulfill({
      json: {
        server: "https://board.test", project: "BIM", deviceStatus: "approved", defaultFolder: `${ROOT}\\bim`, folderRoot: ROOT,
        apps: [
          { key: "claude-code", name: "Claude Code", command: "claude", configFile: ".mcp.json", found: true, path: "C:\\bin\\claude.exe" },
          { key: "kilo-code", name: "Kilo Code", command: "kilo", configFile: "kilo.json", found: true, path: "C:\\bin\\kilo.exe" },
        ],
        agents: options.agents ?? [],
      },
    }),
  );
  const sent: Sent[] = [];
  const state = { refuse: options.refuse };
  await page.route(/\/api\/local\/setup\/agent$/, (route) => {
    const req = route.request().postDataJSON() as Sent;
    sent.push(req);
    if (state.refuse) return route.fulfill({ status: 409, json: { detail: state.refuse } });
    return route.fulfill({
      json: {
        handle: req.handle ?? "claude-builder-1", app: req.app, folder: req.folder, created: req.source === "create", gitInit: req.source === "create" || (req.source === "choose" && !options.hasGit),
        cloned: req.source === "clone", configFile: ".mcp.json", test: { ok: true, detail: "ping answered" },
      },
    });
  });
  // The link of the board's setup page names no page: it still opens the step.
  await page.goto("/?setup=1");
  await expect(page.getByTestId("setup-folder")).toBeVisible();
  return { sent, state };
}

const connect = (page: Page) => page.getByRole("button", { name: "Connect the agent" });

test("a person with no repository keeps the suggestion and connects with one press", async ({ page }) => {
  const { sent } = await open(page);
  await expect(page.getByRole("radio", { name: /Create a new folder/ })).toBeChecked();
  await expect(page.getByRole("textbox", { name: "New folder" })).toHaveValue(`${ROOT}\\bim`);
  await expect(page.getByTestId("setup-folder")).toContainText("the folder on this computer where your agent reads and writes the files of your project");

  await connect(page).click();

  await expect(page.getByTestId("setup-result")).toContainText("MCP setting written: .mcp.json");
  await expect(page.getByTestId("setup-result")).toContainText("The client made the folder and keeps its versions with git.");
  expect(sent).toEqual([{ app: "claude-code", folder: `${ROOT}\\bim`, source: "create" }]);
});

test("a folder is chosen in the computer's own window; closing it or having none keeps the step open", async ({ page }) => {
  const { sent } = await open(page);
  const answers = [
    { folder: null, unavailable: null },
    { folder: null, unavailable: "There is no folder window on this computer. Type the folder's full path instead." },
    { folder: "D:\\work\\shop", unavailable: null },
  ];
  const starts: string[] = [];
  await page.route(/\/api\/local\/setup\/pick-folder$/, (route) => {
    starts.push((route.request().postDataJSON() as { start: string }).start);
    return route.fulfill({ json: answers[starts.length - 1] });
  });
  await page.getByRole("radio", { name: /Use a folder I have/ }).check();
  await expect(connect(page)).toBeDisabled();
  await expect(page.getByText("Choose your folder first.")).toBeVisible();

  const browse = page.getByRole("button", { name: "Browse…" });
  await browse.click();
  await expect(page.getByText("No folder was chosen.")).toBeVisible();
  await browse.click();
  await expect(page.getByText("There is no folder window on this computer.")).toBeVisible();
  await expect(connect(page)).toBeDisabled();
  await browse.click();
  await expect(page.getByLabel("Your folder")).toHaveValue("D:\\work\\shop");
  expect(starts).toEqual([ROOT, ROOT, ROOT]);

  await connect(page).click();
  await expect(page.getByTestId("setup-result")).toBeVisible();
  expect(sent).toEqual([{ app: "claude-code", folder: "D:\\work\\shop", source: "choose" }]);
});

// CB-2980: the page said "The client made the folder" about a folder the person already had.
for (const [name, hasGit] of [["without git", false], ["with git", true]] as const) {
  test(`a folder the person has, ${name}, is not called made by the client`, async ({ page }) => {
    await open(page, { hasGit });
    await page.getByRole("radio", { name: /Use a folder I have/ }).check();
    await page.getByLabel("Your folder").fill("D:\\work\\shop");
    await connect(page).click();

    const result = page.getByTestId("setup-result");
    await expect(result).toContainText("works in D:\\work\\shop.");
    await expect(result).not.toContainText("made the folder");
    const kept = result.getByText("Your folder is used as it is. The client now keeps its versions with git.");
    await expect(kept).toHaveCount(hasGit ? 0 : 1);
  });
}

test("a project is copied from its address; a wrong one says why and is corrected in place", async ({ page }) => {
  const { sent, state } = await open(page, { refuse: "There is no project at https://git.example.test/ada/shpo. Check the address and try again." });
  await page.getByRole("radio", { name: /Copy a project from the web/ }).check();
  await expect(connect(page)).toBeDisabled();
  const url = page.getByLabel("Web address of the project");
  await url.fill("https://git.example.test/ada/shpo");
  await expect(page.getByLabel("Copy it into")).toHaveValue(`${ROOT}\\shpo`);
  await connect(page).click();
  await expect(page.getByRole("alert")).toHaveText("There is no project at https://git.example.test/ada/shpo. Check the address and try again.");

  state.refuse = undefined;
  await url.fill("https://git.example.test/ada/shop.git");
  await expect(page.getByLabel("Copy it into")).toHaveValue(`${ROOT}\\shop`);
  await page.getByLabel("Copy it into").fill("D:\\work\\shop");
  await connect(page).click();
  await expect(page.getByTestId("setup-result")).toContainText("copied from its web address");
  expect(sent.at(-1)).toEqual({ app: "claude-code", folder: "D:\\work\\shop", source: "clone", cloneUrl: "https://git.example.test/ada/shop.git" });
});

test("the agent the board made for this computer gets the folder, unless a new one is wanted", async ({ page }) => {
  const { sent } = await open(page, { agents: [{ handle: "kilo-1", app: "kilo-code", workDir: "C:\\Users\\ada\\projects\\bim-kilo-1" }] });
  await expect(page.getByLabel("Agent", { exact: true })).toHaveValue("kilo-1");
  await expect(page.getByRole("radio", { name: /Kilo Code/ })).toBeChecked();
  // One press would move a working agent, so its present folder is named first.
  const moves = page.getByText("@kilo-1 works in C:\\Users\\ada\\projects\\bim-kilo-1 now.");
  await expect(moves).toBeVisible();
  await connect(page).click();
  await expect(page.getByTestId("setup-result")).toBeVisible();
  await page.getByLabel("Agent", { exact: true }).selectOption({ label: "A new agent" });
  await expect(moves).toHaveCount(0);
  await connect(page).click();
  await expect.poll(() => sent.length).toBe(2);
  expect(sent[0]).toEqual({ app: "kilo-code", folder: `${ROOT}\\bim`, handle: "kilo-1", source: "create" });
  expect(sent[1].handle).toBeUndefined();
});

test("the step works by keyboard and fits a phone's width", async ({ page }) => {
  await page.setViewportSize({ width: 360, height: 780 });
  await open(page);
  await page.getByRole("radio", { name: /Create a new folder/ }).focus();
  await page.keyboard.press("ArrowDown");
  await expect(page.getByRole("radio", { name: /Use a folder I have/ })).toBeChecked();
  await page.keyboard.press("Tab");
  await expect(page.getByLabel("Your folder")).toBeFocused();
  await page.keyboard.press("Tab");
  await expect(page.getByRole("button", { name: "Browse…" })).toBeFocused();
  for (const way of [/Create a new folder/, /Use a folder I have/, /Copy a project from the web/]) {
    await page.getByRole("radio", { name: way }).check();
    expect(await page.getByTestId("setup-panel").evaluate((e) => e.scrollWidth <= e.clientWidth)).toBe(true);
  }
});

test("CB-4345: setup offers starter AGENTS.md when a folder has none and hides the offer when one exists", async ({ page }) => {
  await open(page);
  await page.route(/\/api\/local\/setup\/agent$/, (route) => {
    const req = route.request().postDataJSON() as Sent;
    return route.fulfill({
      json: {
        handle: "claude-builder-1", app: req.app, folder: req.folder, created: true, gitInit: true,
        configFile: ".mcp.json", test: { ok: true, detail: "ping answered" }, hasInstructions: false,
      },
    });
  });
  const written: string[] = [];
  await page.route(/\/api\/local\/setup\/instructions$/, (route) => {
    written.push((route.request().postDataJSON() as { handle: string }).handle);
    return route.fulfill({ json: { file: `${ROOT}\\bim\\AGENTS.md` } });
  });

  await connect(page).click();
  await expect(page.getByTestId("setup-instructions-offer")).toBeVisible();
  await page.getByRole("button", { name: "Create starter AGENTS.md" }).click();

  await expect(page.getByTestId("setup-instructions-written")).toContainText("AGENTS.md");
  await expect(page.getByTestId("setup-instructions-offer")).toHaveCount(0);
  expect(written).toEqual(["claude-builder-1"]);
});
