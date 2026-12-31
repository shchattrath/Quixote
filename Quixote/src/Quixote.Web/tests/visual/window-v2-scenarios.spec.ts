// The four core scenarios of the Windows v2 design, played on the real app with the host's real page bridge.
import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { expect, test, type Page, type TestInfo } from "@playwright/test";
import { renderWindow } from "../simulation/bridge";
import { mockHost } from "../simulation/mock-host";

const pages = resolve(dirname(fileURLToPath(import.meta.url)), "../simulation/windows-v2");
const at = new Date(0).toISOString();
const say = (id: string, role: string, text: string) => ({ id, role, text, timestamp: at });

async function open(page: Page, id: string, title: string, ask: string, answer: string, own?: { html: string; height?: number }) {
  await page.emulateMedia({ colorScheme: "dark" });
  const html = own?.html ?? readFileSync(resolve(pages, `${id}.html`), "utf8");
  const win = { id, title, type: "html", version: 1, status: "ready", payload: { html, height: own?.height }, updatedAt: at };
  const messages = [say("u", "user", ask), say("a", "agent", answer), { ...say("w", "window", ""), windowId: id }];
  const session = { sessionId: "s", state: "Ready", providerId: "claude", cwd: ".", messages, windows: { [id]: win }, pendingPermissions: [] };
  let loads = 0;
  await page.setViewportSize({ width: 960, height: 520 }); // the stage of the design
  const host = await mockHost(page, "Ready");
  await page.route("**/api/session", (r) => r.fulfill({ json: session }));
  await page.route("**/api/windows", (r) => r.fulfill({ json: [win] }));
  await page.route(`**/api/windows/${id}/frame**`, (r) => {
    loads++;
    return r.fulfill({ contentType: "text/html", body: renderWindow(id, html) });
  });
  await page.reload();
  const card = page.getByTestId(`chat-window:${id}`);
  const float = page.getByTestId(`window-float:${id}`);
  return { host, card, float, frame: page.frameLocator(`iframe[title="${title}"]`), status: page.getByTestId(`window-status:${id}`).first(), loads: () => loads };
}
const shot = (page: Page, info: TestInfo, name: string) => page.screenshot({ path: info.outputPath(`${name}.png`) });
const settled = async (page: Page) => {
  await page.waitForTimeout(60);
  await page.waitForFunction(() => document.getAnimations().every((a) => a.playState !== "running"));
};
const box = async (target: { boundingBox(): Promise<{ x: number; y: number; width: number; height: number } | null> }) => (await target.boundingBox())!;

test("1: grows as it talks", async ({ page }, info) => {
  const { card, frame, status, float } = await open(page, "saturday", "Saturday", "Plan my Saturday", "Building your day as I go.");
  await expect(status).toHaveText("writing…");
  await expect(frame.locator(".row")).toHaveCount(2);
  // Usable while it is still being written.
  await frame.locator(".row").first().click();
  await expect(frame.locator(".row span").first()).toHaveClass("done");
  await expect(status).toHaveText("writing…");
  await shot(page, info, "1-a");
  const before = (await box(card)).height;
  await expect(frame.locator(".row")).toHaveCount(4);
  await expect(status).toHaveText("ready");
  await expect.poll(async () => Math.round((await box(card)).height - before)).toBe(66); // two rows of 33
  await page.mouse.move(900, 20);
  await settled(page);
  expect(Math.round((await box(card)).width)).toBe(440);
  await shot(page, info, "1-b");
  // Pulled out it takes its own width, ticks and all.
  const c = await box(card);
  await page.mouse.move(c.x + 30, c.y + 26);
  await page.mouse.down();
  await page.mouse.move(c.x + 200, c.y + 60, { steps: 8 });
  await page.mouse.up();
  await settled(page);
  expect(Math.round((await box(float)).width)).toBe(380);
  await expect(frame.locator(".row span").first()).toHaveClass("done");
  await shot(page, info, "1-c-float");
});

test("2: pick a sketch", async ({ page }, info) => {
  const { card, frame, status } = await open(page, "spending", "Spending", "Show my spending", "Which shape suits you?");
  const sketches = page.getByTestId("window-sketches:spending");
  await expect(sketches.getByRole("button")).toHaveText(["Bars", "Total", "List"]);
  await expect(card).toHaveCount(0);
  await settled(page);
  await shot(page, info, "2-a");
  await sketches.getByRole("button", { name: "Bars" }).click();
  await expect(frame.getByText("Travel")).toBeVisible();
  await expect(status).toHaveText("example");
  await expect(sketches).toHaveCount(0);
  // The chat follows a window that grows at its end.
  await expect.poll(async () => {
    const list = await box(page.getByTestId("message-list"));
    const c = await box(card);
    return c.y + c.height <= list.y + list.height;
  }).toBe(true);
  await page.mouse.move(900, 20);
  await settled(page);
  await shot(page, info, "2-b");
  for (const [name, text] of [["Total", "3 520 zł"], ["List", "2 100 zł"]]) {
    await frame.getByRole("button", { name: "Other shapes" }).click();
    await sketches.getByRole("button", { name }).click();
    await expect(frame.getByText(text)).toBeVisible();
  }
});

test("3: pull it out, dock it, send it back", async ({ page }, info) => {
  const { card, frame, float, loads } = await open(page, "bread", "Bread", "Time the bread", "Take it wherever you like.");
  await expect(frame.locator("#time")).not.toHaveText("35:00");
  await settled(page);
  await shot(page, info, "3-a");
  // By the number itself: the whole card is the handle.
  const c = await box(card);
  await page.mouse.move(c.x + 60, c.y + c.height - 40);
  await page.mouse.down();
  await page.mouse.move(c.x + 160, c.y + 60, { steps: 10 });
  await page.mouse.move(c.x + 260, c.y + 90, { steps: 5 });
  await page.mouse.up();
  await expect(float).toBeVisible();
  await settled(page);
  expect(Math.round((await box(float)).width)).toBe(250);
  await page.mouse.move(5, 5);
  await page.waitForTimeout(250);
  await shot(page, info, "3-b-float");

  const f = await box(float);
  await page.mouse.move(f.x + 60, f.y + f.height - 40);
  await page.mouse.down();
  await page.mouse.move(930, 250, { steps: 12 });
  await expect(page.getByTestId("window-landing")).toHaveAttribute("data-side", "right");
  await page.waitForTimeout(300);
  await shot(page, info, "3-c-preview");
  await page.mouse.up();
  await settled(page);
  await page.mouse.move(5, 5);
  await page.waitForTimeout(250);
  await shot(page, info, "3-d-docked");
  const pane = await box(page.locator('[data-glide="bread"]'));
  expect(Math.abs(pane.width - 960 * 0.42)).toBeLessThan(6);
  const stage = await box(page.getByTestId("dock-host"));
  expect(Math.round(pane.y - stage.y)).toBe(12);
  expect(Math.round(520 - pane.y - pane.height)).toBe(12);
  expect(Math.round(960 - pane.x - pane.width)).toBe(12);

  await page.getByRole("button", { name: "Return Bread to chat" }).click();
  await settled(page);
  await expect(card.locator("iframe")).toBeVisible();
  await expect(page.locator('[data-glide="bread"]')).toHaveCount(0);
  expect(await frame.locator("#time").textContent()).not.toBe("35:00");
  expect(loads()).toBe(1); // the same timer all the way
});

test("4: folds into a line", async ({ page }, info) => {
  const { card, status } = await open(page, "photos", "Photos", "Download the photos", "Started. I will keep it tucked here.");
  await expect(status).toHaveText(/^\d+ of 240$/);
  await page.waitForTimeout(900);
  const full = (await box(card)).height;
  await shot(page, info, "4-a");
  await expect(page.getByTestId("window-fold-region:photos")).toHaveAttribute("aria-hidden", "true", { timeout: 4000 });
  await settled(page);
  const folded = (await box(card)).height;
  expect(full - folded).toBeGreaterThanOrEqual(15); // the bar and its margin
  const seen = await status.textContent();
  await expect(status).not.toHaveText(seen!); // the line stays live
  await shot(page, info, "4-b-folded");
  await expect(status).toHaveText("✓ all 240", { timeout: 12_000 });
  await card.locator(".window-name").click();
  await settled(page);
  expect((await box(card)).height).toBe(full);
});

const pull = async (page: Page, id: string, x: number, y: number) => {
  await settled(page);
  const t = await box(page.getByTestId(`window-drag-handle:${id}`).locator("visible=true").first());
  await page.mouse.move(t.x + 60, t.y + t.height / 2);
  await page.mouse.down();
  await page.mouse.move(x - 30, y, { steps: 6 });
  await page.mouse.move(x, y, { steps: 4 });
  await page.mouse.up();
  await settled(page);
};
const FILLS = `<style>html,body{height:100%;margin:0}body{min-height:420px}</style><canvas></canvas>`;

test("a page as tall as its frame keeps its size through the chat, every side and back", async ({ page }) => {
  const { card, float, loads } = await open(page, "budget", "Budget", "My budget", "Here.", { html: FILLS, height: 560 });
  await page.setViewportSize({ width: 1400, height: 1000 });
  const tall = async (where: typeof card) => Math.round((await box(where.locator("iframe"))).height);
  const back = () => page.getByRole("button", { name: "Return Budget to chat" }).click();
  await expect.poll(() => tall(card)).toBe(560);
  await pull(page, "budget", 400, 200);
  await expect(float).toBeVisible();
  expect(await tall(float)).toBe(560);
  await back();
  // One side is taller than the window's own height, the other shorter.
  for (const [x, y] of [[1395, 500], [700, 995]]) {
    await expect(card.locator("iframe")).toBeVisible();
    await pull(page, "budget", x, y);
    await expect(float).toHaveCount(0);
    const pane = page.locator('.dock-pane[data-glide="budget"]');
    expect(await tall(pane)).not.toBe(560);
    await back();
    await expect(card.locator("iframe")).toBeVisible();
    await settled(page);
    expect(await tall(card)).toBe(560);
  }
  await pull(page, "budget", 400, 200);
  await expect(float).toBeVisible();
  expect(await tall(float)).toBe(560);
  expect(loads()).toBe(1);
});

test("a page that grew while docked comes back at its new height", async ({ page }) => {
  const { card, frame } = await open(page, "list", "List", "My list", "Here.", { html: `<style>body{margin:0}</style><div id="d" style="height:200px"></div>` });
  await expect.poll(async () => (await box(card.locator("iframe"))).height).toBe(200);
  await pull(page, "list", 955, 300);
  await frame.locator("#d").evaluate((el) => (el.style.height = "300px"));
  await page.getByRole("button", { name: "Return List to chat" }).click();
  await expect(card.locator("iframe")).toBeVisible();
  await expect.poll(async () => (await box(card.locator("iframe"))).height).toBe(300);
});

test("a long reply on one line does not push the page out of its window", async ({ page }) => {
  await page.setViewportSize({ width: 700, height: 500 });
  const html = `<style>html,body{height:100%}body{display:grid;grid-template-rows:minmax(0,1fr) auto}canvas{display:block;width:100%;height:100%}
    footer{display:grid}form,#line{display:flex}input{flex:1}#text{flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}</style>
    <main><canvas></canvas></main><footer><form><input><button type="button">Send</button></form><div id="line"><button type="button">Open chat</button><span id="text"></span></div></footer>`;
  await page.route("**/w", (r) => r.fulfill({ contentType: "text/html", body: renderWindow("model", html) }));
  await page.goto("/w");
  for (const text of ["Done.", "I made the lobby taller. ".repeat(40)]) {
    await page.locator("#text").evaluate((el, t) => (el.textContent = t), text);
    expect((await box(page.locator("canvas"))).width).toBe(700);
    const send = await box(page.getByRole("button", { name: "Send" }));
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(700);
    expect(send.x + send.width).toBeLessThanOrEqual(700);
  }
});
