// The window building block: one live instance moves between chat, docks and back.
import { expect, test, type Page, type TestInfo } from "@playwright/test";
import { mockHost } from "../simulation/mock-host";

// A live window: a timer, a typed field, a canvas and a boot id that changes on any reload.
const html = `<style>body{font-family:Bitter,serif;font-weight:500;margin:8px}</style>
<h3 id="title">Counter</h3><p id="boot"></p><p id="count">0</p><input id="note"><canvas id="c" width="40" height="40"></canvas><button id="btn">Press</button>
<script>boot.textContent=Math.random();let n=0;setInterval(()=>count.textContent=++n,100);c.getContext('2d').fillRect(0,0,40,40)</script>`;

const win = { id: "w", title: "Counter", type: "html", version: 1, status: "open", payload: { html }, updatedAt: new Date(0).toISOString() };

async function open(page: Page) {
  const host = await mockHost(page, "Ready");
  const messages = [{ id: "mw", role: "window", windowId: "w", text: "", timestamp: win.updatedAt }];
  await page.route("**/api/session", (r) =>
    r.fulfill({ json: { sessionId: "s", state: "Ready", providerId: "claude", cwd: ".", messages, windows: { w: win }, pendingPermissions: [] } }));
  let loads = 0;
  await page.route("**/api/windows/w/**", (r) => {
    if (r.request().resourceType() === "document") loads++;
    return r.fulfill({ contentType: "text/html", body: html });
  });
  const errors: string[] = [];
  page.on("pageerror", (e) => errors.push(e.message)); // before the reload, so errors while starting count too
  await page.reload();
  await page.waitForFunction(() => "stream" in window); // events sent before the app listens are lost
  return { host, errors, loads: () => loads };
}

const live = (page: Page) => page.getByTestId("window-live:w");
const frame = (page: Page) => live(page).frameLocator("iframe");
const shot = (page: Page, info: TestInfo, name: string) => page.screenshot({ path: info.outputPath(`${name}.png`) });

// Real mouse, so flexlayout's own drag overlay and drop targets are exercised.
async function drag(page: Page, from: string, x: number, y: number) {
  const box = (await page.locator(`[data-testid="${from}"]`).locator("visible=true").first().boundingBox())!;
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.down();
  await page.mouse.move(x, y, { steps: 12 });
  await page.mouse.move(x + 2, y + 2, { steps: 2 });
  await page.mouse.up();
}

async function noStuckOverlay(page: Page) {
  await expect(page.getByTestId("window-landing")).not.toHaveClass(/is-on/);
  await expect(page.locator(".window-shield, .window-ghost, .is-held").locator("visible=true")).toHaveCount(0);
}

test("one live instance survives inline, right dock, top dock and back to chat", async ({ page }, info) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  const app = await open(page);
  await frame(page).locator("#note").fill("half written");
  const boot = await frame(page).locator("#boot").textContent();
  const loads = app.loads();
  let last = 0;
  const same = async (stage: string) => {
    await expect(page.locator('iframe[title="Counter"]')).toHaveCount(1);
    await expect(frame(page).locator("#boot")).toHaveText(boot!);
    await expect(frame(page).locator("#note")).toHaveValue("half written");
    await expect.poll(async () => Number(await frame(page).locator("#count").textContent())).toBeGreaterThan(last);
    last = Number(await frame(page).locator("#count").textContent());
    expect(app.loads()).toBe(loads);
    await noStuckOverlay(page);
    await shot(page, info, stage);
  };
  await same("1-inline");

  await drag(page, "window-drag-handle:w", 1260, 400);
  await expect(page.getByTestId("subwindow-runner-w")).toBeVisible();
  await page.waitForTimeout(500); // the glide
  expect((await live(page).boundingBox())!.x).toBeGreaterThan(600);
  await same("2-right-half");

  await drag(page, "window-drag-handle:w", 600, 75); // the top edge
  await page.waitForTimeout(500);
  expect((await live(page).boundingBox())!.y).toBeLessThan(200);
  await same("3-top-half");

  // Bring it back to the gap it left in the chat, by hand.
  const title = (await page.getByTestId("window-drag-handle:w").locator("visible=true").boundingBox())!;
  const spot = await page.locator('[data-window-spot="w"]').evaluate((el) => el.getBoundingClientRect().toJSON());
  await page.mouse.move(title.x + 30, title.y + 12);
  await page.mouse.down();
  await page.mouse.move(700, 500, { steps: 8 });
  const card = (await page.getByTestId("window-float:w").boundingBox())!;
  await page.mouse.move(700 + spot.x - card.x, 500 + spot.y - card.y, { steps: 12 });
  await expect(page.getByTestId("window-landing")).toHaveAttribute("data-zone", "chat");
  await shot(page, info, "4-over-its-place");
  await page.mouse.up();
  await expect(page.getByTestId("subwindow-runner-w")).toHaveCount(0);
  await same("5-back-inline");
  expect(app.errors).toEqual([]);
});

test("back to chat works from the keyboard and restores focus", async ({ page }) => {
  await open(page);
  await drag(page, "window-drag-handle:w", 1260, 360);
  await page.getByTestId("window-back-to-chat:w").focus();
  await page.keyboard.press("Enter");
  await expect(page.getByTestId("chat-window:w")).toBeInViewport();
  await expect.poll(() => page.evaluate(() => !!document.activeElement?.closest('[data-testid="chat-window:w"]'))).toBe(true);
});

test("a cancelled drag leaves nothing behind", async ({ page }) => {
  const app = await open(page);
  await expect(frame(page).locator("#boot")).not.toBeEmpty();
  const loads = app.loads();
  const box = (await page.getByTestId("window-drag-handle:w").boundingBox())!;
  await page.mouse.move(box.x + 5, box.y + 5);
  await page.mouse.down();
  await page.mouse.move(box.x + 200, box.y + 100, { steps: 8 });
  await page.keyboard.press("Escape");
  await page.mouse.up();
  await noStuckOverlay(page);
  await expect(page.getByTestId("subwindow-runner-w")).toHaveCount(0);
  await expect(page.getByTestId("chat-window:w")).toBeVisible();
  expect(app.loads()).toBe(loads);
});

test("folding while generating keeps the window alive and out of the tab order", async ({ page }, info) => {
  const app = await open(page);
  await frame(page).locator("#note").fill("kept");
  const boot = await frame(page).locator("#boot").textContent();
  await app.host.setState("Busy");
  const status = page.getByTestId("window-status:w");
  await expect(status).toHaveAttribute("aria-live", "polite");
  await app.host.emit("window_patched", { ...win, version: 2, status: "generating" });
  await expect(status).toHaveText("writing…");
  await shot(page, info, "1-open-generating");

  const region = page.getByTestId("window-fold-region:w");
  await page.getByTestId("window-fold:w").click();
  await expect(region).toHaveAttribute("inert", "");
  await expect(region).toHaveAttribute("aria-hidden", "true");
  await expect.poll(async () => (await region.boundingBox())?.height ?? 0).toBeLessThan(2);
  await page.getByTestId("window-fold:w").focus();
  for (let i = 0; i < 8; i++) {
    await page.keyboard.press("Tab");
    expect(await region.evaluate((el) => el.contains(document.activeElement))).toBe(false);
  }
  await app.host.emit("window_patched", { ...win, version: 3, status: "open" });
  await expect(status).toHaveText(/open|ready/i);
  await shot(page, info, "2-folded");

  await page.getByTestId("window-fold:w").click();
  await expect(region).not.toHaveAttribute("inert");
  await expect(frame(page).locator("#note")).toHaveValue("kept");
  await expect(frame(page).locator("#boot")).toHaveText(boot!);
  await shot(page, info, "3-expanded");
});

test("folding animates, and reduced motion is respected", async ({ page }) => {
  await open(page);
  const region = page.getByTestId("window-fold-region:w");
  await expect(region).toHaveCSS("transition-property", /grid-template-rows/);
  await page.emulateMedia({ reducedMotion: "reduce" });
  await expect(region).toHaveCSS("transition-duration", /^(0s|1e-0\ds)/);
});

for (const [name, width, height] of [["wide", 1600, 1000], ["narrow", 720, 800], ["short", 1200, 480]] as const) {
  test(`four panes do not spill over: ${name}`, async ({ page }, info) => {
    await page.setViewportSize({ width: 1600, height: 1000 });
    const app = await open(page);
    for (const id of ["a", "b", "c"]) await app.host.openWindow(id);
    await page.getByRole("tab", { name: "Chat" }).click();
    await drag(page, "workspace-tab-a", 1580, 500);
    await drag(page, "workspace-tab-b", 1200, 960);
    await drag(page, "workspace-tab-c", 300, 960);
    await expect(page.locator(".flexlayout__tabset")).toHaveCount(4);
    await page.setViewportSize({ width, height });
    await expect(page.locator(".is-gliding")).toHaveCount(0);
    await shot(page, info, name);

    const dock = (await page.getByTestId("dock-host").boundingBox())!;
    const panes = await page.locator(".flexlayout__tabset").evaluateAll((els) => els.map((e) => e.getBoundingClientRect().toJSON()));
    for (const p of panes) {
      expect(p.left).toBeGreaterThanOrEqual(dock.x - 1);
      expect(p.top).toBeGreaterThanOrEqual(dock.y - 1);
      expect(p.right).toBeLessThanOrEqual(dock.x + dock.width + 1);
      expect(p.bottom).toBeLessThanOrEqual(dock.y + dock.height + 1);
    }
    for (let i = 0; i < panes.length; i++)
      for (let j = i + 1; j < panes.length; j++) {
        const a = panes[i], b = panes[j];
        const overlap = Math.max(0, Math.min(a.right, b.right) - Math.max(a.left, b.left)) * Math.max(0, Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top));
        expect(overlap).toBeLessThan(4);
      }
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth && document.documentElement.scrollHeight <= innerHeight)).toBe(true);
  });
}

test("window titles use a loaded Bitter 600", async ({ page }) => {
  await open(page);
  const title = page.getByTestId("chat-window:w").locator(".chat-window-title");
  await expect(title).toHaveCSS("font-family", /Bitter/);
  await expect(title).toHaveCSS("font-weight", "600");
  expect(await page.evaluate(async () => (await document.fonts.load("600 16px Bitter")).length)).toBeGreaterThan(0);
});

for (const [side, x, y] of [["left", 20, 400], ["right", 1260, 400], ["top", 640, 62], ["bottom", 640, 780]] as const) {
  test(`one drag from the chat docks on the ${side}, where the preview showed`, async ({ page }) => {
    await page.setViewportSize({ width: 1280, height: 800 });
    const app = await open(page);
    const title = (await page.getByTestId("window-drag-handle:w").boundingBox())!;
    await page.mouse.move(title.x + 60, title.y + title.height / 2);
    await page.mouse.down();
    await page.mouse.move(x, y, { steps: 8 });
    const landing = page.getByTestId("window-landing");
    await expect(landing).toHaveAttribute("data-side", side);
    const promised = (await landing.evaluate((el) => ({ x: el.style.left, y: el.style.top, w: el.style.width, h: el.style.height })));
    await page.mouse.up();
    await expect(page.locator(".flexlayout__splitter")).toHaveCount(1);
    await expect(page.locator(".is-gliding")).toHaveCount(0);
    const dock = (await page.getByTestId("dock-host").boundingBox())!;
    const pane = (await page.locator('.dock-pane[data-glide="w"]').boundingBox())!;
    for (const [got, want] of [[pane.x - dock.x, promised.x], [pane.y - dock.y, promised.y], [pane.width, promised.w], [pane.height, promised.h]] as const)
      expect(Math.abs(got - parseFloat(want))).toBeLessThan(8);
    expect(app.errors).toEqual([]);
  });
}

test("twelve windows on one page can still be moved, docked and closed", async ({ page }, info) => {
  await page.setViewportSize({ width: 1600, height: 1000 });
  const app = await open(page);
  const ids = Array.from({ length: 12 }, (_, i) => `n${i + 1}`);
  for (const id of ids) await app.host.openWindow(id);
  await page.getByRole("tab", { name: "Chat" }).click();
  // Six out of the tabs, floating over each other; three of those then go to an edge.
  for (const [i, id] of ids.slice(0, 6).entries()) {
    await drag(page, `workspace-tab-${id}`, 420 + i * 130, 260 + i * 60);
    await expect(page.getByTestId(`window-float:${id}`)).toBeInViewport({ ratio: 1 });
  }
  await drag(page, "window-drag-handle:n6", 1580, 500);
  await expect(page.locator(".is-gliding")).toHaveCount(0); // a moving pane passes over the others
  await drag(page, "window-drag-handle:n5", 20, 500);
  await expect(page.locator(".is-gliding")).toHaveCount(0); // a moving pane passes over the others
  await drag(page, "window-drag-handle:n4", 800, 980);
  await expect(page.locator(".window-float")).toHaveCount(3);
  await page.waitForTimeout(600);
  await shot(page, info, "twelve");
  await noStuckOverlay(page);
  const panes = await page.locator(".flexlayout__tabset").evaluateAll((els) => els.map((e) => e.getBoundingClientRect().toJSON()));
  expect(panes).toHaveLength(4);
  for (const p of panes) expect(p.width > 150 && p.height > 150 && p.right <= 1601 && p.bottom <= 1001).toBe(true);
  for (const id of ids.slice(0, 6)) await expect(page.getByTestId(`subwindow-runner-${id}`)).toBeVisible();
  const last = page.getByTestId("window-float:n3"); // on top of the pile
  await last.hover({ position: { x: 60, y: 60 } });
  await last.getByRole("button", { name: "Close Report n3" }).click();
  await expect(page.getByTestId("window-float:n3")).toHaveCount(0);
  await expect(page.locator(".window-float")).toHaveCount(2);
  expect(app.errors).toEqual([]);
});

const say = (page: Page, msg: object) => frame(page).locator("body").evaluate((_, m) => parent.postMessage(m, "*"), msg);
const patch = (app: Awaited<ReturnType<typeof open>>, more: object) => app.host.emit("window_patched", { ...win, version: 2, ...more });

for (const clicked of [false, true]) {
  test(`a page cannot make its window follow the mouse unless it is pressed there${clicked ? ", even just after a click elsewhere" : ""}`, async ({ page }) => {
    await open(page);
    await expect(frame(page).locator("#boot")).not.toBeEmpty();
    const box = (await live(page).boundingBox())!;
    // From the page's own timer, so the test itself does not count as a press.
    await frame(page).locator("body").evaluate((_, wait) => setTimeout(() => {
      for (const [phase, by] of [["down", 0], ["move", 200], ["move", 260]] as const)
        parent.postMessage({ type: "qx:drag", id: "w", phase, pointer: 999, x: 50 + by, y: 50 + by, screenX: 50 + by, screenY: 50 + by }, "*");
      document.body.dataset.tried = "yes";
    }, wait), clicked ? 1500 : 6000); // a press counts for about five seconds
    if (clicked) await page.mouse.click(600, 90);
    await page.mouse.move(box.x + 200, box.y + 60);
    // Nothing may touch the page while it tries: asking it anything would count as a press.
    await page.waitForTimeout(clicked ? 2000 : 6500);
    await expect(page.locator(".window-float, .is-held")).toHaveCount(0);
    await expect(frame(page).locator("body")).toHaveAttribute("data-tried", "yes");
    await page.mouse.move(600, 500, { steps: 5 });
    await expect(page.locator(".window-float")).toHaveCount(0);
    await noStuckOverlay(page);
  });
}

test("Escape puts a floating window back where it was", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await open(page);
  await drag(page, "window-drag-handle:w", 700, 300);
  const card = page.getByTestId("window-float:w");
  await page.waitForTimeout(500);
  const before = (await card.boundingBox())!;
  await page.mouse.move(before.x + 100, before.y + 15);
  await page.mouse.down();
  await page.mouse.move(before.x + 20, before.y + 120, { steps: 6 });
  await page.keyboard.press("Escape");
  await page.mouse.up();
  await page.waitForTimeout(500);
  const after = (await card.boundingBox())!;
  expect([after.x, after.y].map(Math.round)).toEqual([before.x, before.y].map(Math.round));
  await noStuckOverlay(page);
});

test("a page that is replaced while it is dragged by its own content lets go with the mouse", async ({ page }) => {
  const app = await open(page);
  const small = html.replace("<style>", '<script type="application/json" data-quixote-options>{"layout":"centered"}</script><style>');
  await patch(app, { payload: { html: small } });
  await expect(page.locator(".chat-window.is-centered")).toBeVisible();
  const box = (await live(page).boundingBox())!;
  await page.mouse.move(box.x + 200, box.y + 20);
  await page.mouse.down();
  const tell = (phase: string, by: number) => say(page, { type: "qx:drag", id: "w", phase, pointer: 1, x: 200 + by, y: 20 + by, screenX: 200 + by, screenY: 20 + by });
  await tell("down", 0);
  await tell("move", 100);
  await expect(page.locator(".is-held")).toHaveCount(1);
  await patch(app, { version: 3, payload: { html: `${small}<p>changed</p>` } });
  await page.mouse.move(600, 420, { steps: 4 });
  await page.mouse.up();
  await page.mouse.move(700, 300, { steps: 4 });
  await noStuckOverlay(page);
  await expect(page.locator(".is-held")).toHaveCount(0);
  expect(app.errors).toEqual([]);
});

test("a window closed between the press and the first movement is let go without an error", async ({ page }) => {
  const app = await open(page);
  const title = (await page.getByTestId("window-drag-handle:w").boundingBox())!;
  await page.mouse.move(title.x + 60, title.y + 10);
  await page.mouse.down();
  await patch(app, { status: "closed" });
  await page.waitForTimeout(300);
  await page.mouse.move(700, 300, { steps: 6 });
  await page.mouse.up();
  await expect(page.locator(".window-float, .is-held")).toHaveCount(0);
  await noStuckOverlay(page);
  expect(app.errors).toEqual([]);
});

for (const [where, x, y] of [["open space", 700, 420], ["an edge", 1260, 400]] as const) {
  test(`a window closed while it is held stays closed: ${where}`, async ({ page }) => {
    await page.setViewportSize({ width: 1280, height: 800 });
    const app = await open(page);
    const title = (await page.getByTestId("window-drag-handle:w").boundingBox())!;
    await page.mouse.move(title.x + 60, title.y + 10);
    await page.mouse.down();
    await page.mouse.move(700, 300, { steps: 6 });
    await expect(page.locator(".is-held")).toHaveCount(1);
    await app.host.emit("window_patched", { ...win, version: 2, status: "closed" });
    await expect(page.locator(".window-float")).toHaveCount(0);
    await page.mouse.move(x, y, { steps: 6 });
    await page.mouse.up();
    await expect(page.locator(".window-float, .subwindow-runner")).toHaveCount(0);
    await noStuckOverlay(page);
    expect(app.errors).toEqual([]);
  });
}

test("a new page does not keep the last one's status or its fold", async ({ page }) => {
  const app = await open(page);
  await expect(frame(page).locator("#boot")).not.toBeEmpty();
  await say(page, { type: "qx:status", id: "w", text: "3 of 5" });
  await say(page, { type: "qx:fold", id: "w" });
  await expect(page.getByTestId("window-status:w")).toHaveText("3 of 5");
  await expect(page.getByTestId("window-fold-region:w")).toHaveClass(/is-folded/);
  await patch(app, { payload: { html: `${html}<p>new</p>` } });
  await expect(page.getByTestId("window-status:w")).not.toHaveText("3 of 5");
  await expect(page.getByTestId("window-fold-region:w")).not.toHaveClass(/is-folded/);
});

test("long titles and statuses stay inside a small window, with every button in reach", async ({ page }, info) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  const app = await open(page);
  const small = html.replace("<style>", '<script type="application/json" data-quixote-options>{"layout":"centered","width":250}</script><style>');
  await patch(app, { title: "Weekly grocery shopping plan for everyone", payload: { html: small } });
  await expect(page.locator(".chat-window.is-centered")).toBeVisible();
  await drag(page, "window-drag-handle:w", 700, 420);
  const card = page.getByTestId("window-float:w");
  await expect(card).toHaveCSS("width", "250px");
  let version = 2;
  const inside = async (stage: string) => {
    await shot(page, info, stage);
    const box = (await card.boundingBox())!;
    for (const part of await card.locator(".window-title button, .window-name, .window-status").all()) {
      if (!(await part.isVisible())) continue;
      const b = (await part.boundingBox())!;
      expect(b.x).toBeGreaterThanOrEqual(box.x);
      expect(b.x + b.width).toBeLessThanOrEqual(box.x + box.width + 1);
    }
  };
  const back = card.getByTestId("window-back-to-chat:w");
  const spot = async () => Math.round((await back.boundingBox())!.x);
  for (const [title, status] of [["Weekly grocery shopping plan for everyone", ""], ["Weekly grocery shopping plan for everyone", "Waiting for the third supplier to reply"], ["Bread", ""], ["Spending", ""], ["Bread", "Waiting for the third supplier to reply"]]) {
    await patch(app, { version: ++version, title, payload: { html: small } });
    await say(page, { type: "qx:status", id: "w", text: status });
    await page.mouse.move(5, 5);
    await page.waitForTimeout(250);
    const rest = await spot();
    if (status) expect((await card.locator(".window-status").boundingBox())!.width).toBeGreaterThan(30);
    await shot(page, info, `${title.slice(0, 5)}-${status ? "status" : "quiet"}-rest`);
    await card.hover({ position: { x: 100, y: 20 } });
    await page.waitForTimeout(250);
    expect(await spot()).toBe(rest); // the button you reach for stays put
    for (const tool of await card.locator(".title-tools button:visible").all()) expect((await tool.boundingBox())!.width).toBeGreaterThan(18);
    await inside(`${title.slice(0, 5)}-${status ? "status" : "quiet"}-hovered`);
  }
  await patch(app, { version: ++version, title: "Weekly grocery shopping plan for everyone", payload: { html: small } });
  await say(page, { type: "qx:status", id: "w", text: "Waiting for the third supplier to reply" });
  const before = await page.locator('iframe[title*="grocery"]').count();
  await card.getByTestId("subwindow-reload").click();
  expect(before).toBe(1);
  await page.mouse.move(5, 5);
  await page.waitForTimeout(250);
  expect((await card.locator(".window-name").boundingBox())!.width).toBeGreaterThan(30);
  await shot(page, info, "at-rest");
});
