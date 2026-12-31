// What a window keeps while it travels: its page, its agent, its approvals and its own chat. The page bridge is the host's own.
import { expect, test, type Page } from "@playwright/test";
import { renderWindow } from "../simulation/bridge";
import { chatsHost, PERMISSION } from "../simulation/chats-host";

const at = "2026-12-30T10:00:00Z";
const PAGE = `<style>body{margin:0;height:200px}</style><input id="note"><button id="talk" onclick="quixote.openChat()">Talk</button>`;
const agent = (more: object = {}) => ({ hasAgent: true, working: false, queued: 0, error: null, messages: [], pendingPermissions: [], endedTurns: 0, ...more });

async function open(page: Page, html = PAGE) {
  await page.setViewportSize({ width: 1400, height: 800 });
  const errors: string[] = [];
  page.on("pageerror", (e) => errors.push(e.message));
  const host = await chatsHost(page);
  host.chats[0].log.push([2, "w"]);
  const win = { id: "w", type: "html", title: "Checks", status: "ready", version: 1, updatedAt: at, frameToken: "t", payload: { html } };
  host.windows = [win as any];
  let loads = 0;
  host.frames.w = (theme) => (loads++, renderWindow("w", (host.windows[0].payload as { html: string }).html, theme));
  host.agents.w = agent();
  const sent: string[] = [];
  await page.route("**/api/windows/w/agent/**", (r) => (sent.push(r.request().postDataJSON()?.text), r.fulfill({ json: { ok: true } })));
  await page.goto("/");
  const frame = page.frameLocator('iframe[title="Checks"]');
  await expect(frame.locator("body")).toBeVisible();
  return {
    host, errors, sent, frame, loads: () => loads,
    card: page.getByTestId("chat-window:w"),
    pane: page.getByTestId("subwindow-runner-w"),
    setAgent: async (next: object) => {
      host.agents.w = agent(next);
      await host.emit("window_agent", { windowId: "w" });
    },
    patch: (more: object) => {
      Object.assign(host.windows[0], more);
      return host.emit("window_patched", host.windows[0]);
    },
    /** As if the page said it, without touching the page. */
    say: (msg: object) => frame.locator("body").evaluate((_, m) => parent.postMessage({ id: "w", ...m }, "*"), msg),
  };
}
async function drag(page: Page, x: number, y: number) {
  await page.waitForFunction(() => !document.querySelector(".is-gliding"));
  const handle = page.getByTestId("window-drag-handle:w").locator("visible=true");
  let b = (await handle.boundingBox())!;
  // A page that is still finding its height moves the title away from under the mouse.
  await expect.poll(async () => {
    const last = b.y;
    await page.waitForTimeout(60);
    b = (await handle.boundingBox())!;
    return b.y === last;
  }).toBe(true);
  await page.mouse.move(b.x + 40, b.y + b.height / 2);
  await page.mouse.down();
  await page.mouse.move(x - 180, y, { steps: 5 });
  await page.mouse.move(x, y, { steps: 5 });
  await page.mouse.up();
}
/** A second window in the same chat. */
async function addOther(page: Page, host: Awaited<ReturnType<typeof chatsHost>>) {
  host.frames.o = () => "<p>hi</p>";
  host.windows.push({ id: "o", type: "html", title: "Other", status: "ready", version: 1, updatedAt: at, payload: { html: "<p>hi</p>" } } as any);
  host.chats[0].log.push([2, "o"]);
  await page.reload();
  await expect(page.frameLocator('iframe[title="Checks"]').locator("#note")).toBeVisible();
  await expect(page.frameLocator('iframe[title="Other"]').locator("p")).toBeVisible();
}
const toEdge = (page: Page) => drag(page, 1390, 400);
const back = (page: Page) => page.getByRole("button", { name: "Return Checks to chat" }).click();

test("a window goes back to the chat it came from, still running, after another chat was opened", async ({ page }) => {
  const { frame, card, pane, loads, errors } = await open(page);
  await frame.locator("#note").fill("half written");
  await toEdge(page);
  await expect(pane).toBeVisible();
  await page.getByTestId("chat-row-build").locator(".cw-go").click();
  await expect(page.getByTestId("message-list")).toContainText("broken import");
  await back(page);
  await expect(page).toHaveURL(/thread=sales/);
  await expect(card).toBeInViewport();
  await expect(pane).toHaveCount(0);
  await expect(frame.locator("#note")).toHaveValue("half written");
  await expect(page.getByTestId("window-fold:w")).toBeFocused();
  expect(loads()).toBe(1);
  expect(errors).toEqual([]);
});

test("the way back is still known after Quixote is reloaded in another chat", async ({ page }) => {
  const { card, pane } = await open(page);
  await toEdge(page);
  await expect(pane).toBeVisible();
  await page.getByTestId("chat-row-build").locator(".cw-go").click();
  await expect(page.getByTestId("message-list")).toContainText("broken import");
  await page.reload();
  await expect(pane).toBeVisible();
  await back(page);
  await expect(page).toHaveURL(/thread=sales/);
  await expect(card).toBeInViewport();
});

test("a window whose chat was deleted goes back to the chat that took it over", async ({ page }) => {
  const { host, card, pane, errors } = await open(page);
  await toEdge(page);
  await expect(pane).toBeVisible();
  await page.getByTestId("chat-row-trip").locator(".cw-go").click();
  await expect(page.getByTestId("message-list")).toContainText("Kraków");
  // As the host does it: the windows of a deleted chat move to the default one, which need not be the first in the list.
  host.chats.shift();
  host.defaultId = "meal";
  host.get("meal").log.push([2, "w"]);
  await host.push();
  await back(page);
  await expect(page).toHaveURL(/thread=meal/);
  await expect(card).toBeInViewport();
  await expect(pane).toHaveCount(0);
  expect(errors).toEqual([]);
});

test("a page cannot fold away a request for approval, and the user still can", async ({ page }) => {
  const { say, setAgent, card } = await open(page);
  const region = page.getByTestId("window-fold-region:w");
  await say({ type: "qx:fold" });
  await expect(region).toHaveClass(/is-folded/);
  await setAgent({ pendingPermissions: [PERMISSION] });
  await expect(region).not.toHaveClass(/is-folded/);
  await expect(card.getByTestId("window-approval-toggle")).toBeVisible();
  await say({ type: "qx:fold" });
  await expect(region).not.toHaveClass(/is-folded/);
  await page.getByTestId("window-fold:w").click();
  await expect(region).toHaveClass(/is-folded/);
});

test("a page cannot fold away its own request for the internet", async ({ page }) => {
  const { say } = await open(page);
  const region = page.getByTestId("window-fold-region:w");
  await say({ type: "qx:fold" });
  await expect(region).toHaveClass(/is-folded/);
  await say({ type: "qx:request_internet", reason: "prices" });
  await expect(region).not.toHaveClass(/is-folded/);
  await say({ type: "qx:fold" });
  await expect(region).not.toHaveClass(/is-folded/);
  await page.getByTestId("internet-deny:w").click();
  await expect(page.getByTestId("internet-banner:w")).toHaveCount(0);
});

const SKETCHED = `<script type="application/json" data-quixote-options>{"sketches":[{"label":"One","shape":[20,40]},{"label":"Two","shape":[60]}]}</script>${PAGE}`;

test("only the user switches chats: not a page that asks for a sketch, nor an agent that closes its window", async ({ page }) => {
  const { host, pane, patch, say, errors } = await open(page);
  await patch({ version: 2, payload: { html: SKETCHED } });
  const reopen = async () => {
    await page.getByTestId("chat-row-sales").locator(".cw-go").click();
    await page.getByTestId("window-sketches:w").getByRole("button", { name: "One" }).click();
    await expect(page.getByTestId("window-sketches:w")).toHaveCount(0);
    await toEdge(page);
    await expect(pane).toBeVisible();
    await page.getByTestId("chat-row-build").locator(".cw-go").click();
    await expect(page.getByTestId("message-list")).toContainText("broken import");
  };
  await reopen();
  await say({ type: "qx:sketches" });
  await expect(pane).toHaveCount(0);
  await expect(page).toHaveURL(/thread=build/);
  await reopen();
  await patch({ status: "closed" });
  await expect(pane).toHaveCount(0);
  await page.waitForTimeout(300);
  await expect(page).toHaveURL(/thread=build/);
  expect(host.windows).toHaveLength(1);
  expect(errors).toEqual([]);
});

test("going back shows the chat, also when another tab covers it", async ({ page }) => {
  const { host, card } = await open(page);
  await addOther(page, host);
  const chat = page.getByRole("tab", { name: "Chat" });
  await page.getByRole("button", { name: "Open Other as tab" }).click();
  await chat.click();
  await toEdge(page);
  await expect(page.getByTestId("subwindow-runner-w")).toBeVisible();
  await page.getByRole("tab", { name: "Other" }).click();
  await expect(chat).toHaveAttribute("aria-selected", "false");
  await back(page);
  await expect(chat).toHaveAttribute("aria-selected", "true");
  await expect(card).toBeInViewport();
});

test("a pane that closes under a held window is no place to land", async ({ page }) => {
  const { host, errors } = await open(page);
  await addOther(page, host);
  await toEdge(page);
  await expect(page.getByTestId("subwindow-runner-w")).toBeVisible();
  const title = (await page.getByTestId("window-drag-handle:o").locator("visible=true").boundingBox())!;
  await page.mouse.move(title.x + 30, title.y + 8);
  await page.mouse.down();
  await page.mouse.move(1000, 780, { steps: 6 });
  await host.emit("window_patched", { ...host.windows[0], status: "closed" });
  await expect(page.getByTestId("subwindow-runner-w")).toHaveCount(0);
  await page.mouse.move(900, 400, { steps: 3 });
  await page.mouse.up();
  await expect(page.getByTestId("window-float:o")).toBeVisible();
  await expect(page.locator(".is-held")).toHaveCount(0);
  expect(errors).toEqual([]);
});

test("a follow-up is sent once per finished turn, wherever the window is, and its chat stays open", async ({ page }) => {
  const { frame, sent, setAgent, pane, card, errors } = await open(page);
  await toEdge(page);
  await setAgent({ working: true });
  await frame.locator("#talk").click();
  const panel = pane.getByTestId("window-agent-panel");
  await expect(panel).toBeVisible();
  for (const text of ["first", "second"]) {
    await panel.getByRole("textbox").fill(text);
    await panel.getByRole("textbox").press("Enter");
  }
  await expect(panel.getByTestId("queued-item")).toHaveCount(2);
  await drag(page, 700, 300);
  await expect(page.getByTestId("window-float:w").getByTestId("window-agent-panel")).toBeVisible();
  await setAgent({ endedTurns: 1, lastStopReason: "end_turn" });
  await expect.poll(() => sent).toEqual(["first"]);
  await setAgent({ working: true, endedTurns: 1 });
  await page.waitForTimeout(500);
  expect(sent).toEqual(["first"]);
  await setAgent({ endedTurns: 2, lastStopReason: "end_turn" });
  await expect.poll(() => sent).toEqual(["first", "second"]);
  await setAgent({ working: true, endedTurns: 2 });
  await panel.getByRole("textbox").fill("third");
  await panel.getByRole("textbox").press("Enter");
  await page.getByTestId("window-back-to-chat:w").locator("visible=true").click();
  await expect(card).toBeInViewport();
  await setAgent({ endedTurns: 3, lastStopReason: "end_turn" });
  await expect.poll(() => sent).toEqual(["first", "second", "third"]);
  expect(errors).toEqual([]);
});

test("internet access taken away while the window moves also reaches its page", async ({ page }) => {
  const { host, card, pane, loads } = await open(page);
  let answer = () => {};
  await page.route("**/api/windows/w/internet", async (r) => {
    const { approved } = r.request().postDataJSON();
    if (!approved) await new Promise<void>((go) => (answer = go));
    await r.fulfill({ json: { ok: true, internetApproved: approved } });
  });
  await toEdge(page);
  const toggle = page.getByTestId("subwindow-internet-toggle");
  await toggle.click();
  await expect(toggle).toHaveAccessibleName(/revoke/);
  await expect.poll(loads).toBe(2);
  await toggle.click();
  await back(page);
  await expect(card).toBeVisible();
  await expect(pane).toHaveCount(0);
  expect(loads()).toBe(2);
  answer();
  await expect.poll(loads).toBe(3);
  await page.waitForTimeout(300);
  expect(loads()).toBe(3); // once, not once per place that shows it
  expect(host.windows).toHaveLength(1);
});

test("a script error is shown wherever the window is, and leaves with the page that made it", async ({ page }) => {
  const { patch, card, pane, frame } = await open(page, `${PAGE}<script>setTimeout(() => { throw new Error("no model") }, 50)</script>`);
  await expect(card.getByRole("alert")).toContainText("no model");
  await toEdge(page);
  await expect(pane.getByRole("alert")).toContainText("no model");
  await patch({ version: 2, payload: { html: `${PAGE}<p>fixed</p>` } });
  await expect(frame.locator("p")).toHaveText("fixed");
  await expect(pane.getByRole("alert")).toHaveCount(0);
});

test("a fresh copy of a page starts without the error of the last one", async ({ page }) => {
  const { host, card, say, loads } = await open(page);
  const ids = Array.from({ length: 12 }, (_, i) => `n${i}`);
  host.windows.push(...ids.map((id) => ({ id, type: "html", title: id, status: "ready", version: 1, updatedAt: at, payload: { html: "<p>hi</p>" } }) as any));
  for (const id of ids) host.frames[id] = () => "<p>hi</p>";
  host.get("build").log = ids.map((id) => [2, id]);
  await page.reload();
  await expect.poll(loads).toBe(2);
  await expect(page.frameLocator('iframe[title="Checks"]').locator("#note")).toBeVisible();
  await say({ type: "qx:error", message: "old trouble" });
  await expect(card.getByRole("alert")).toContainText("old trouble");
  await page.getByTestId("chat-row-build").locator(".cw-go").click();
  await expect(page.getByTestId("chat-window:n11")).toBeAttached();
  await page.getByTestId("chat-row-trip").locator(".cw-go").click();
  await expect(page.locator('iframe[title="Checks"]')).toHaveCount(0); // thirteen are hidden, so the oldest is let go
  await page.getByTestId("chat-row-sales").locator(".cw-go").click();
  await expect.poll(loads).toBe(3);
  await expect(card).toBeVisible();
  await expect(card.getByRole("alert")).toHaveCount(0);
});

test("a window that failed says so, whatever its page last said", async ({ page }) => {
  const { patch, say } = await open(page);
  await say({ type: "qx:status", text: "All good" });
  const status = page.getByTestId("window-status:w").first();
  await expect(status).toHaveText("All good");
  await patch({ version: 2, status: "error", error: "Could not load" });
  await expect(status).toHaveText("error");
});

test("a window caught on its way back to the chat stays in the hand", async ({ page }) => {
  const { pane } = await open(page);
  await drag(page, 700, 350);
  const float = page.getByTestId("window-float:w");
  await expect(float).toBeVisible();
  const title = float.getByTestId("window-drag-handle:w");
  // The journey takes under half a second, so all of it happens in the page.
  await title.evaluate(async (el) => {
    document.querySelector<HTMLElement>('[data-testid="window-back-to-chat:w"]')!.click();
    document.querySelector<HTMLElement>('[data-testid="window-back-to-chat:w"]')!.click();
    await new Promise((go) => setTimeout(go, 120));
    const b = el.getBoundingClientRect();
    const send = (on: EventTarget, type: string, by: number) =>
      on.dispatchEvent(new PointerEvent(type, { bubbles: true, isPrimary: true, pointerId: 5, button: 0, buttons: type === "pointerup" ? 0 : 1, clientX: b.left + 30 + by, clientY: b.top + 10 + by }));
    send(el, "pointerdown", 0);
    for (const by of [10, 40, 80]) send(window, "pointermove", by);
    await new Promise((go) => setTimeout(go, 700));
    send(window, "pointermove", 90);
    send(window, "pointerup", 90);
  });
  await page.waitForTimeout(300);
  await expect(float).toBeVisible();
  await expect(pane).toBeVisible();
  await expect(page.locator(".is-returning, .is-held")).toHaveCount(0);
});

test("a page can move or drop only what was picked up on it", async ({ page }) => {
  const { say, card } = await open(page);
  const title = (await card.getByTestId("window-drag-handle:w").boundingBox())!;
  await page.mouse.move(title.x + 60, title.y + 10);
  await page.mouse.down();
  await page.mouse.move(700, 500, { steps: 6 });
  await expect(page.locator(".is-held")).toHaveCount(1);
  const held = await page.locator(".is-held").boundingBox();
  for (const pointer of [1, -1, -2]) for (const phase of ["move", "up", "cancel"])
    await say({ type: "qx:drag", phase, pointer, x: 5, y: 5, screenX: 5, screenY: 5 });
  await page.waitForTimeout(100);
  expect(await page.locator(".is-held").boundingBox()).toEqual(held);
  // Leaving Quixote with the button down: no release will ever come.
  await page.evaluate(() => {
    document.hasFocus = () => false;
    window.dispatchEvent(new Event("blur"));
  });
  await expect(page.locator(".is-held")).toHaveCount(0);
  await page.mouse.up();
});

test("only so many pages keep running out of sight", async ({ page }) => {
  const { host } = await open(page);
  const ids = Array.from({ length: 16 }, (_, i) => `n${i}`);
  host.windows = ids.map((id) => ({ id, type: "html", title: id, status: "ready", version: 1, updatedAt: at, payload: { html: "<p>hi</p>" } }) as any);
  for (const id of ids) host.frames[id] = () => "<p>hi</p>";
  host.get("build").log = ids.map((id) => [2, id]);
  host.get("trip").log.push([2, "w"]);
  await page.reload();
  await page.getByTestId("chat-row-build").locator(".cw-go").click();
  await expect(page.getByTestId("chat-window:n15")).toBeAttached();
  await page.getByTestId("chat-row-trip").locator(".cw-go").click();
  await expect(page.getByTestId("message-list")).toContainText("Kraków");
  await page.getByTestId("chat-row-sales").locator(".cw-go").click();
  await expect.poll(() => page.locator(".qx-window-pool-parking > *").count()).toBe(12);
  await page.getByTestId("chat-row-build").locator(".cw-go").click();
  await expect(page.frameLocator('iframe[title="n0"]').locator("p")).toHaveText("hi");
});

test("scrolling up without a wheel stops the chat from following while a reply comes in", async ({ page }) => {
  const { host } = await open(page);
  host.get("build").log = Array.from({ length: 30 }, (_, i) => [i % 2, `Message ${i}: ${"lorem ipsum dolor ".repeat(12)}`]);
  host.get("build").status = "working";
  await page.getByTestId("chat-row-build").locator(".cw-go").click();
  const thread = page.locator(".cw-thread");
  await expect(thread).toContainText("Message 29");
  const gap = () => thread.evaluate((el) => el.scrollHeight - el.scrollTop - el.clientHeight);
  await expect.poll(gap).toBeLessThanOrEqual(4);
  // The reply grows in the same frame as the scroll, so the chat hears about the growth first.
  await thread.evaluate(async (el) => {
    const row = [...el.children].reverse().find((c) => c instanceof HTMLElement && c.offsetHeight > 20) as HTMLElement;
    for (let i = 1; i <= 40; i++) {
      await new Promise(requestAnimationFrame);
      el.scrollTop -= 5;
      row.style.paddingBottom = `${i * 2}px`;
    }
    await new Promise((go) => setTimeout(go, 200));
  });
  expect(await gap()).toBeGreaterThan(150);
});

/** One page on its own, exactly as the host sends it. */
async function alone(page: Page, html: string, width = 700, height = 500) {
  await page.setViewportSize({ width, height });
  await page.route("**/alone", (r) => r.fulfill({ contentType: "text/html", body: renderWindow("a", html) }));
  await page.goto("/alone");
}
const width = async (page: Page, css: string) => Math.round((await page.locator(css).first().boundingBox())!.width);

test("keeping a long line in view does not squeeze buttons, side bars or columns", async ({ page }) => {
  await alone(page, `<style>header{display:flex;justify-content:space-between}header .t{display:flex;gap:4px}header button{width:90px;flex:none}</style>
    <header><div class="name">${"A long name that wraps over lines ".repeat(8)}</div><div class="t"><button>One</button><button>Two</button><button id="last">Three</button></div></header>`);
  const last = (await page.locator("#last").boundingBox())!;
  expect(last.x + last.width).toBeLessThanOrEqual(700);
  await alone(page, `<style>body{display:flex;overflow-x:auto}section div{width:220px}</style>${"<section><div>Card</div></section>".repeat(6)}`);
  expect(await width(page, "section")).toBe(220);
  await alone(page, `<style>body{display:flex}nav button{width:200px}main{width:900px}</style><nav><button>Home</button></nav><main>Text</main>`);
  expect(await width(page, "nav")).toBe(200);
});

test("a small card taller than its window can be scrolled, and shows no scrollbar otherwise", async ({ page }) => {
  const centered = '<script type="application/json" data-quixote-options>{"note":"a < b","layout":"centered"}</script>';
  await alone(page, `${centered}<div style="height:600px">Tall</div><p id="end">End</p>`, 400, 300);
  const overflow = () => page.evaluate(() => getComputedStyle(document.documentElement).overflowY);
  await expect.poll(overflow).toBe("auto");
  await page.mouse.move(100, 100);
  await page.mouse.wheel(0, 900);
  await expect(page.locator("#end")).toBeInViewport();
  await page.setViewportSize({ width: 400, height: 900 });
  await expect.poll(overflow).toBe("visible");
});

test("text a page lets people select is selected, not dragged", async ({ page }) => {
  const centered = '<script type="application/json" data-quixote-options>{"layout":"centered"}</script>';
  await alone(page, `${centered}<p id="plain">Drag me here</p><p id="copy" style="user-select:text">Copy this code</p>`);
  await page.evaluate(() => {
    (window as any).drags = 0;
    addEventListener("message", (e) => e.data?.type === "qx:drag" && (window as any).drags++);
  });
  for (const [css, drags] of [["#copy", false], ["#plain", true]] as const) {
    const b = (await page.locator(css).boundingBox())!;
    await page.mouse.move(b.x + 2, b.y + b.height / 2);
    await page.mouse.down();
    await page.mouse.move(b.x + 90, b.y + b.height / 2, { steps: 4 });
    await page.mouse.up();
    await page.waitForTimeout(50);
    expect(await page.evaluate(() => (window as any).drags > 0)).toBe(drags);
    if (!drags) expect(await page.evaluate(() => String(getSelection()))).not.toBe("");
  }
});
