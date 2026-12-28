import { expect, test, type Page } from "@playwright/test";
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const root = join(dirname(fileURLToPath(import.meta.url)), "../../../Quixote.Host/templates");
const read = (path: string) => readFileSync(join(root, path), "utf8");
const example = () => ({ ...JSON.parse(read("agent-tracker/example.json")), updatedAt: new Date().toISOString() });
const proofs = process.env.PROOF_DIR;

// Mock agent and host: `push` is the agent writing data, `saved` is the window state.
async function open(page: Page, data: unknown = example(), width = 420, height = 900, theme = "light") {
  await page.setViewportSize({ width, height });
  const tokens = theme === "dark"
    ? "--canvas:#191512;--surface:#211c18;--ink:#eee7dc;--muted:#a99c8d"
    : "--canvas:#f3efe6;--surface:#f9f6ef;--ink:#2c2822;--muted:#6f685c";
  const bridge = `<script>
    window.saved = null; window.revision = 0; window.fail = []; window.links = [];
    window.quixote = {
      onData: function (cb) { window.push = cb; cb(${JSON.stringify(data).replace(/</g, "\\u003c")}); },
      getState: async function () { return { state: window.saved, revision: window.revision }; },
      commitState: async function (state, revision) {
        var code = window.fail.shift() || (revision !== window.revision && "STALE_REVISION");
        if (code) { var e = new Error(code); e.code = code; throw e; }
        window.saved = state; return { revision: ++window.revision };
      },
      openLink: async function (url) { window.links.push(url); }
    };
  </script>`;
  await page.setContent(
    `<!doctype html><html data-theme="${theme}"><style>:root{${tokens};--sans:system-ui;--serif:Georgia;--mono:monospace}body{margin:0}</style>${bridge}<style>${read("_shared/base.css")}</style><script>${read("_shared/base.js")}</script>${read("agent-tracker/template.html")}</html>`,
  );
}

const push = (page: Page, data: unknown) => page.evaluate((next) => (window as any).push(next), data);
const ops = (page: Page) => page.evaluate(() => (window as any).saved?.ops ?? []);
const titles = (page: Page, list: string) => page.locator(`[data-list="${list}"] > .item .title .grow`).allTextContents();
const overflow = (page: Page) => page.evaluate(() => {
  const wide = document.documentElement.scrollWidth - innerWidth;
  const clipped = [...document.querySelectorAll("button,input,textarea")].filter((el) => {
    const box = el.getBoundingClientRect();
    return box.width > 0 && !el.closest(".wrap") && (box.right > innerWidth + 1 || (el.tagName === "BUTTON" && el.scrollWidth > el.clientWidth + 1));
  }).map((el) => el.textContent);
  return { wide, clipped };
});

async function expandEverything(page: Page) {
  for (const name of [/Needs your decision/, /More details/, /Show more/, /Pop-out window plan/]) {
    await page.getByRole("button", { name }).first().click();
  }
  await page.getByRole("button", { name: "+ Add item" }).click();
}

test("nothing is clipped while resizing with everything expanded", async ({ page }) => {
  const errors: string[] = [];
  page.on("pageerror", (error) => errors.push(error.message));
  const data = example();
  data.now.label = "A-very-long-unbroken-task-name-".repeat(4);
  data.now.steps[1].decision.options = ["Remove the old renderer entirely", "Keep a backup for one release", "Ask me again after the tests", "Averylongunbrokenoptionlabelhere"]
    .map((label, i) => ({ id: String(i), label, explain: "Short explanation." }));
  await open(page, data);
  await expandEverything(page);
  for (const width of [1000, 640, 420, 360, 320, 280, 800]) {
    await page.setViewportSize({ width, height: 700 });
    expect(await overflow(page), `width ${width}`).toEqual({ wide: 0, clipped: [] });
  }
  await page.setViewportSize({ width: 320, height: 300 });
  expect(await overflow(page)).toEqual({ wide: 0, clipped: [] });
  expect(errors).toEqual([]);
});

test("the latest thought reads as text, and the reply sits level with the choices", async ({ page }) => {
  const data = example();
  await open(page, data);
  await expect(page.locator(".thought span").first()).toHaveText(data.thoughts[1]);
  await page.getByRole("button", { name: /Show more/ }).click();
  await expect(page.locator(".thought")).toContainText(data.thoughts[0]);
  await page.getByRole("button", { name: /Needs your decision/ }).click();
  const boxes = await page.locator(".ask .acts > *").evaluateAll((els) => els.map((el) => el.getBoundingClientRect().toJSON()));
  expect(new Set(boxes.map((b) => Math.round(b.y))).size).toBe(1);
  expect(Math.max(...boxes.map((b) => b.width)) - Math.min(...boxes.map((b) => b.width))).toBeLessThanOrEqual(1);
});

test("status follows the data", async ({ page }) => {
  const data = example();
  await open(page, data);
  const status = page.getByRole("status");
  await expect(status).toHaveText("Blocked");
  delete data.now.steps[1].decision;
  await push(page, data);
  await expect(status).toHaveText("Working");
  data.now.steps.forEach((s: any) => (s.status = "done"));
  await push(page, data);
  await expect(status).toHaveText("Ready for review");
  await push(page, { ...data, error: "Tests failed to start." });
  await expect(status).toHaveText("Error");
  await push(page, {});
  await expect(status).toHaveText("Idle");
});

test("an answer is saved as an operation, and a newly asked decision is open again", async ({ page }) => {
  const data = example();
  await open(page, data);
  await page.getByRole("button", { name: /Needs your decision/ }).click();
  await page.getByRole("button", { name: "Keep a backup" }).click();
  await expect(page.getByText("You chose Keep a backup. Tell the agent in chat to continue.")).toBeVisible();
  expect(await ops(page)).toMatchObject([{ n: 1, op: "answer", id: "share/renderer-1", choice: "keep" }]);
  data.now.steps[1].decision.id = "renderer-2";
  await push(page, { ...data, ack: 1 });
  await expect(page.getByRole("button", { name: /Needs your decision/ })).toBeVisible();
});

test("typing a reply survives agent updates, and Enter sends it", async ({ page }) => {
  const data = example();
  await open(page, data);
  await page.getByRole("button", { name: /Needs your decision/ }).click();
  const reply = page.getByPlaceholder("Type here");
  await reply.pressSequentially("keep it ");
  data.thoughts.push("Still looking.");
  data.now.steps.unshift({ id: "extra", label: "A step added mid-typing", status: "done" });
  await push(page, data);
  await expect(reply).toBeFocused();
  await reply.pressSequentially("for now");
  await expect(reply).toHaveValue("keep it for now");
  await reply.press("Enter");
  expect(await ops(page)).toMatchObject([{ op: "answer", text: "keep it for now" }]);
});

test("a new step animates once", async ({ page }) => {
  const data = example();
  await open(page, data);
  await expect(page.locator(".new")).toHaveCount(0);
  data.now.steps.push({ id: "fresh", label: "Update the guide", status: "todo" });
  await push(page, data);
  await expect(page.locator(".new")).toHaveText("○Update the guide");
  await expect(page.locator(".new")).toHaveCount(0, { timeout: 4000 });
});

test("added items and spec edits survive updates, without doubling once the agent applies them", async ({ page }) => {
  const data = example();
  await open(page, data);
  await page.getByRole("button", { name: "+ Add item" }).click();
  await expect(page.getByPlaceholder("Title")).toBeFocused();
  await page.getByPlaceholder("Title").fill("Fix contrast");
  await page.getByPlaceholder("Title").press("Enter");
  await page.getByRole("button", { name: "Write release notes", exact: true }).click();
  await page.getByLabel("Spec for Write release notes").pressSequentially("Short.");
  await page.getByRole("button", { name: /Match|Filter/ }).first().focus();
  await push(page, data);
  await expect.poll(() => ops(page)).toHaveLength(2);
  await expect(page.getByLabel("Spec for Write release notes")).toHaveValue("Short.");
  expect(await titles(page, "upNext")).toContain("Fix contrast");
  const [added] = await ops(page);
  data.upNext.push({ id: added.id, label: "Fix contrast", spec: "" });
  data.upNext[1].spec = "Agent rewrote this.";
  await push(page, { ...data, ack: 2 });
  expect((await titles(page, "upNext")).filter((t) => t === "Fix contrast")).toHaveLength(1);
  await expect(page.getByLabel("Spec for Write release notes")).toHaveValue("Agent rewrote this.");
});

test("a stale save is retried and a failed one says so", async ({ page }) => {
  await open(page);
  await page.getByRole("button", { name: /Needs your decision/ }).click();
  await page.evaluate(() => ((window as any).fail = ["STALE_REVISION"]));
  await page.getByRole("button", { name: "Remove it" }).click();
  await expect.poll(() => ops(page)).toHaveLength(1);
  await page.evaluate(() => ((window as any).fail = ["BOOM"]));
  await page.getByRole("button", { name: "Keep a backup" }).click();
  await expect(page.getByRole("alert")).toContainText("Could not save");
  await page.getByRole("button", { name: "Try again" }).click();
  await expect.poll(() => ops(page)).toMatchObject([{ choice: "keep" }]);
  await expect(page.getByRole("alert")).toHaveCount(0);
});

async function dragPoints(page: Page) {
  const grip = (await page.getByRole("button", { name: /Move Write release notes/ }).boundingBox())!;
  const to = (await page.locator('[data-list="backlog"] > .item').first().boundingBox())!;
  return { x: grip.x + grip.width / 2, y: grip.y + grip.height / 2, tx: to.x + 60, ty: to.y + 4 };
}

test("dragging with a mouse and arrow keys reorders", async ({ page }) => {
  await open(page);
  const p = await dragPoints(page);
  await page.mouse.move(p.x, p.y);
  await page.mouse.down();
  await page.mouse.move(p.tx, p.ty, { steps: 8 });
  await push(page, example()); // an update mid-drag must not cancel it
  await page.mouse.up();
  await expect.poll(() => titles(page, "backlog")).toEqual(["Write release notes", "Canvas layout idea"]);
  const grip = page.getByRole("button", { name: /Move Write release notes/ });
  await grip.press("ArrowUp");
  await expect.poll(() => titles(page, "upNext")).toEqual(["Pop-out window plan", "Write release notes"]);
  await expect(grip).toBeFocused();
  await grip.press("ArrowUp");
  await expect.poll(() => titles(page, "upNext")).toEqual(["Write release notes", "Pop-out window plan"]);
});

test.describe("touch", () => {
  test.use({ hasTouch: true });
  test("dragging with a finger reorders", async ({ page }) => {
    await open(page);
    const p = await dragPoints(page);
    const cdp = await page.context().newCDPSession(page);
    const touch = (type: string, x?: number, y?: number) =>
      cdp.send("Input.dispatchTouchEvent", { type: type as any, touchPoints: x === undefined ? [] : [{ x, y: y! }] });
    await touch("touchStart", p.x, p.y);
    for (let i = 1; i <= 8; i++) await touch("touchMove", p.x + ((p.tx - p.x) * i) / 8, p.y + ((p.ty - p.y) * i) / 8);
    await touch("touchEnd");
    await expect.poll(() => titles(page, "backlog")).toEqual(["Write release notes", "Canvas layout idea"]);
  });
});

test("several moves in a row keep the order the user saw", async ({ page }) => {
  const data = example();
  data.upNext = ["A", "B", "C", "D"].map((x) => ({ id: x, label: x }));
  data.backlog = [];
  await open(page, data);
  const press = async (id: string, key: string, times: number) => {
    for (let i = 0; i < times; i++) await page.getByRole("button", { name: `Move ${id}.` }).press(key);
  };
  await press("D", "ArrowUp", 3);
  await press("C", "ArrowUp", 3);
  await press("D", "ArrowDown", 1);
  expect(await titles(page, "upNext")).toEqual(["C", "A", "D", "B"]);
  await expect.poll(async () => (await ops(page)).length).toBeGreaterThan(0);
  await push(page, data);
  expect(await titles(page, "upNext")).toEqual(["C", "A", "D", "B"]);
});

test("links go through Quixote, links come before review buttons, and data is never HTML", async ({ page }) => {
  const data = example();
  data.now.actions = [{ id: "ok", label: "Approve", primary: true }, ...data.now.actions];
  data.now.label = "<img src=x>";
  await open(page, data);
  const buttons = page.locator(".now .body > .acts button");
  await expect(buttons).toHaveText(["Pull request ↗", "Approve"]);
  await buttons.first().click();
  expect(await page.evaluate(() => (window as any).links)).toEqual(["https://example.com/pull/1"]);
  await expect(page.locator("img, a")).toHaveCount(0);
});

test("proof screenshots", async ({ page }) => {
  test.skip(!proofs, "set PROOF_DIR to capture");
  for (const theme of ["light", "dark"]) {
    for (const width of [320, 420, 900]) {
      await open(page, example(), width, 900, theme);
      await page.screenshot({ path: `${proofs}/${theme}-${width}.png`, fullPage: true });
    }
    await open(page, example(), 420, 900, theme);
    await page.getByRole("button", { name: /Needs your decision/ }).click();
    await page.getByRole("button", { name: /More details/ }).click();
    await page.waitForTimeout(800);
    await page.screenshot({ path: `${proofs}/${theme}-decision.png`, fullPage: true });
  }
});

test("proof video: mock agent run", async ({ browser }) => {
  test.skip(!proofs, "set PROOF_DIR to capture");
  const size = { width: 420, height: 900 };
  const context = await browser.newContext({ viewport: size, recordVideo: { dir: test.info().outputDir, size } });
  const page = await context.newPage();
  const data = example();
  data.now.actions = [];
  const decision = data.now.steps[1].decision;
  delete data.now.steps[1].decision;
  await open(page, data);
  const beat = () => page.waitForTimeout(1500); // pacing for the recording only
  await beat();
  data.now.steps.push({ id: "guide", label: "Update the window guide", status: "todo" });
  await push(page, data);
  await beat();
  data.now.steps[1].decision = decision;
  await push(page, data);
  await beat();
  await page.getByRole("button", { name: /Needs your decision/ }).click();
  await beat();
  await page.getByRole("button", { name: /More details/ }).click();
  await beat();
  await page.getByRole("button", { name: "Remove it" }).click();
  await beat();
  const p = await dragPoints(page);
  await page.mouse.move(p.x, p.y);
  await page.mouse.down();
  await page.mouse.move(p.tx, p.ty, { steps: 40 });
  await page.mouse.up();
  await beat();
  await page.setViewportSize({ width: 320, height: 900 });
  await beat();
  const video = page.video()!;
  await context.close();
  await video.saveAs(`${proofs}/agent-run.webm`);
});

test("Enter in the spec adds the item and closes the form, Shift+Enter is a new line", async ({ page }) => {
  await open(page);
  await page.getByRole("button", { name: "+ Add item" }).click();
  await page.getByLabel("Title", { exact: true }).fill("Write docs");
  const spec = page.getByLabel("Spec", { exact: true });
  await spec.fill("one");
  await spec.press("Shift+Enter");
  await spec.pressSequentially("two");
  await spec.press("Enter");
  await expect(spec).toHaveCount(0);
  expect((await ops(page))[0]).toMatchObject({ op: "add", label: "Write docs", spec: "one\ntwo" });
});

test("Start hands a queued task to the window's own agent", async ({ page }) => {
  await open(page);
  await expect(page.getByRole("button", { name: /^Start / })).toHaveCount(0); // older hosts
  await page.evaluate(() => {
    const q = (window as any).quixote;
    q.id = "tr1";
    q.send = async (...args: unknown[]) => (((window as any).sent ??= []).push(args), { ok: true, queued: false });
  });
  const data = { ...example(), now: null };
  await push(page, data);
  const label = data.upNext[0].label;
  await page.getByRole("button", { name: `Start ${label}` }).click();
  await expect.poll(() => page.evaluate(() => (window as any).sent?.length)).toBe(1);
  const [action, input, instructions] = await page.evaluate(() => (window as any).sent[0]);
  expect(action).toBe("start");
  expect(input).toMatchObject({ label });
  expect(instructions).toContain("qx win data tr1 --json");
  // It moves to Now at once, before the agent has written anything.
  await expect(page.locator(".now")).toContainText(label);
  expect(await overflow(page)).toEqual({ wide: 0, clipped: [] });
});

test("steps written with title and done still show their names", async ({ page }) => {
  const data = example();
  data.now.steps = [{ title: "Draft it", done: true }, { title: "Save it", done: false }] as any;
  await open(page, data);
  await expect(page.locator(".step")).toHaveText(["✓Draft it", "○Save it"]);
});

test("a task left in the queue by the agent is not shown twice", async ({ page }) => {
  const data = example();
  data.upNext = [{ id: data.now.id, label: data.now.label }, ...data.upNext];
  await open(page, data);
  expect(await titles(page, "upNext")).not.toContain(data.now.label);
});

test("an agent that stopped early is not reported as working", async ({ page }) => {
  await open(page);
  await page.evaluate(() => { (window as any).quixote.onAgent = undefined; });
  const data = example();
  data.now.steps = [{ id: "1", label: "Draft", status: "working" }] as any;
  await page.setContent((await page.content()).replace("window.quixote = {", 'window.quixote = { onAgent: function (cb) { cb({ status: "idle", reply: "done", thoughts: [], actions: [] }); },'));
  await push(page, data);
  await expect(page.getByRole("status")).toHaveText("Paused");
});
