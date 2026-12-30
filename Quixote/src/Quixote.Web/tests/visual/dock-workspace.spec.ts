import { expect, test, type Page, type Route } from "@playwright/test";
import { mockHost } from "../simulation/mock-host";
import { dragOut } from "./drag-out";

// Stands in for the host: opens windows by event, and serves a frame that saves through the real bridge.
async function openApp(page: Page) {
  const serve = async (route: Route) => {
    const url = route.request().url();
    if (url.includes("/frame")) {
      await route.fulfill({
        contentType: "text/html",
        body: `<button onclick="parent.postMessage({type:'qx:rpc',rid:'1',op:'commitState',payload:{state:{a:1},expectedRevision:0}},'*')">Save</button><p id=out>idle</p>
          <script>addEventListener('message',e=>{if(e.data.type==='qx:rpc_res')out.textContent=e.data.ok?'saved':'failed'})</script>`,
      });
      return;
    }
    await route.fulfill({ json: { ok: true, revision: 1 } });
  };
  const host = await mockHost(page, "Ready");
  // Page routes serve the main window; the context route serves popped-out ones.
  await page.context().route("**/api/windows/**", serve);
  await page.route("**/api/windows/**", serve);
  const open = (id: string) =>
    host.emit("window.open", { id, title: `Report ${id}`, kind: "html", content: "<p>x</p>", frameUrl: `/api/windows/${id}/frame?token=t` });
  // The main page does the saving, even for a popped-out window.
  const saves: string[] = [];
  page.on("request", (r) => r.method() === "PUT" && saves.push(new URL(r.url()).pathname));
  return { open, saves };
}

async function dragTab(page: Page, name: string, x: number, y: number) {
  await page.getByRole("tab", { name }).hover();
  await page.mouse.down();
  await page.mouse.move(x - 180, y, { steps: 5 });
  await page.mouse.move(x, y, { steps: 5 });
  await page.mouse.up();
}

test("split, drag, maximize and close keep the chat usable", async ({ page }) => {
  await page.setViewportSize({ width: 1200, height: 800 });
  const { open } = await openApp(page);
  await page.getByTestId("chat-input").fill("half written");
  await open("a");
  await open("b");
  await page.getByRole("tab", { name: "Chat" }).click();
  await expect(page.getByTestId("chat-input")).toHaveValue("half written");

  await dragTab(page, "Report b", 1180, 400);
  await expect(page.locator(".flexlayout__splitter")).toHaveCount(1);
  await expect(page.getByTestId("chat-input")).toBeVisible();
  await expect(page.getByTestId("subwindow-runner-b")).toBeVisible();
  expect((await page.getByTestId("chat-input").boundingBox())!.width).toBeGreaterThan(200);

  await page.getByRole("button", { name: /maximize/i }).first().click();
  await expect(page.getByTestId("subwindow-runner-b")).toBeHidden();
  await page.getByRole("button", { name: /restore|minimize/i }).first().click();
  await expect(page.getByTestId("subwindow-runner-b")).toBeVisible();

  await page.getByRole("button", { name: "Close Report b" }).click();
  await page.getByRole("tab", { name: "Report a" }).click(); // Only the selected tab offers Close.
  await page.getByRole("button", { name: "Close Report a" }).click();
  await expect(page.getByRole("tab")).toHaveCount(0);
  await expect(page.getByTestId("chat-input")).toBeVisible();
});

test("a popped-out window can save, follows the theme, and comes back when closed", async ({ page }) => {
  const { open, saves } = await openApp(page);
  await open("a");
  const [popout] = await Promise.all([page.waitForEvent("popup"), dragOut(page, "Report a")]);
  const frame = popout.frameLocator("iframe");
  await frame.getByRole("button", { name: "Save" }).click();
  await expect(frame.locator("#out")).toHaveText("saved");
  expect(saves).toEqual(["/api/windows/a/state"]);

  await page.evaluate(() => (document.documentElement.dataset.theme = "dark"));
  await expect(popout.locator("html")).toHaveAttribute("data-theme", "dark");

  await popout.close({ runBeforeUnload: true });
  await expect(page.getByRole("tab", { name: "Report a" })).toBeVisible();
  await expect(page.locator(".flexlayout__float_window")).toHaveCount(0);
  await expect(page.frameLocator('[data-testid="subwindow-iframe-a"]').getByRole("button", { name: "Save" })).toBeVisible();
  // A returned tab can be dragged out again.
  await Promise.all([page.waitForEvent("popup"), dragOut(page, "Report a")]);
});

test("three panes in a small window all stay on screen, with the send button inside the message box", async ({ page }) => {
  await page.setViewportSize({ width: 1200, height: 800 });
  const { open } = await openApp(page);
  await open("a");
  await dragTab(page, "Report a", 1180, 400);
  await expect(page.locator(".flexlayout__splitter")).toHaveCount(1);
  await open("b"); // A new window joins the other side.
  // Drag one tab of the right-hand group to that group's far edge, making a third column.
  await dragTab(page, "Report a", 1180, 400);
  await expect(page.locator(".flexlayout__splitter")).toHaveCount(2);
  await page.setViewportSize({ width: 700, height: 600 });
  const spill = () => page.locator(".dock-pane .subwindow-toolbar").evaluateAll((bars) =>
    bars.flatMap((bar) => [...bar.querySelectorAll("button")].filter((b) => b.getBoundingClientRect().right > bar.getBoundingClientRect().right + 1)).length);
  await expect.poll(async () => Math.max(...(await page.locator(".flexlayout__tabset").evaluateAll((els) => els.map((e) => e.getBoundingClientRect().right))))).toBeLessThanOrEqual(701);
  expect(await spill()).toBe(0);
  const card = (await page.getByTestId("chat-composer").boundingBox())!;
  const send = (await page.getByRole("button", { name: "Send" }).boundingBox())!;
  expect(send.x + send.width).toBeLessThanOrEqual(card.x + card.width);
});

test("a tab replaces the chat, and returning to the chat keeps it", async ({ page }) => {
  const { open } = await openApp(page);
  await open("a");
  await page.getByRole("tab", { name: "Report a" }).click();
  await expect(page.getByTestId("message-list")).toBeHidden();
  await page.getByRole("tab", { name: "Chat" }).click();
  await expect(page.getByTestId("message-list")).toBeVisible();
});

for (const [where, y] of [["onto the chat", 400], ["onto the chat's tab bar", 0]] as const) {
  test(`dragging a tab back ${where} rejoins one group and keeps it on screen`, async ({ page }) => {
    await page.setViewportSize({ width: 1200, height: 800 });
    const { open } = await openApp(page);
    await open("a");
    await dragTab(page, "Report a", 1180, 400);
    await expect(page.locator(".flexlayout__splitter")).toHaveCount(1);
    const bar = (await page.getByRole("tab", { name: "Chat" }).boundingBox())!;
    await dragTab(page, "Report a", y ? 300 : bar.x + bar.width + 300, y || bar.y + bar.height / 2);
    await expect(page.locator(".flexlayout__splitter")).toHaveCount(0);
    await expect(page.getByRole("tab", { name: "Report a" })).toHaveAttribute("aria-selected", "true");
    await expect(page.getByTestId("subwindow-runner-a")).toBeVisible();
  });
}

test("a popped-out window answers agent tool calls and keeps its internet setting", async ({ page }) => {
  const { open } = await openApp(page);
  const results: string[] = [];
  page.on("request", (r) => r.url().includes("/result") && results.push(r.postData()!));
  await page.context().route("**/frame?**", (route) =>
    route.fulfill({
      contentType: "text/html",
      body: `<script>addEventListener('message',e=>{if(e.data.type==='qx:tool_call')parent.postMessage({type:'qx:tool_result',requestId:e.data.requestId,ok:true,result:'pong'},'*')})</script><p>ready</p>`,
    }),
  );
  await page.unroute("**/api/windows/**");
  await page.route("**/api/windows/**", (route) => route.fulfill({ json: { ok: true } }));
  await open("a");
  await page.getByTestId("subwindow-internet-toggle").click();
  await expect(page.getByTestId("subwindow-internet-toggle")).toHaveText(/HTTPS On/);

  const [popout] = await Promise.all([page.waitForEvent("popup"), dragOut(page, "Report a")]);
  await expect(popout.getByTestId("subwindow-internet-toggle")).toHaveText(/HTTPS On/);
  await expect(popout.frameLocator("iframe").getByText("ready")).toBeVisible();
  await page.evaluate(() =>
    window.dispatchEvent(new CustomEvent("quixote:window_tool_call", { detail: { windowId: "a", requestId: "r1", name: "ping" } })));
  await expect.poll(() => results.join()).toContain("pong");
});

test("a popped-out tab dragged back still takes clicks", async ({ page }) => {
  const { open } = await openApp(page);
  await open("a");
  await open("b");
  const [popout] = await Promise.all([page.waitForEvent("popup"), dragOut(page, "Report b")]);
  await popout.locator(".flexlayout__tab_button").first().waitFor();
  // Playwright cannot drag between windows; both share one script realm, so hand the drag over by events.
  await popout.evaluate(() => {
    const data = new DataTransfer();
    document.querySelector(".flexlayout__tab_button")!.dispatchEvent(new DragEvent("dragstart", { bubbles: true, cancelable: true, dataTransfer: data }));
    (window.opener as any).draggedData = data;
  });
  await page.evaluate(() => {
    const target = document.querySelector(".flexlayout__layout")!;
    const r = target.getBoundingClientRect();
    const at = { bubbles: true, cancelable: true, dataTransfer: (window as any).draggedData, clientX: r.x + r.width / 2, clientY: r.y + r.height / 2 };
    for (const type of ["dragenter", "dragover", "drop"]) target.dispatchEvent(new DragEvent(type, at));
  });
  await expect(page.getByRole("tab", { name: "Report b" })).toBeVisible();
  await expect.poll(() => page.evaluate(() => [...document.querySelectorAll("iframe")].map((f) => f.style.pointerEvents).includes("none"))).toBe(false);
  await page.frameLocator('iframe[title="Report b"]').getByRole("button", { name: "Save" }).click({ timeout: 3000 });
});

test("open tabs come back after the page reloads", async ({ page }) => {
  const host = await mockHost(page, "Ready");
  const report = (id: string, status = "ready") => ({ id, title: `Report ${id}`, type: "code", status, version: 1, payload: { code: "x" } });
  Object.assign(host.world.session, { windows: { a: report("a"), b: report("b") } });
  await page.reload();
  await page.getByTestId("connection-status").and(page.locator('[data-state="Ready"]')).waitFor();
  for (const id of ["a", "b"]) await host.emit("window.open", { id, title: `Report ${id}`, kind: "app", content: "<p>x</p>" });
  await page.getByRole("tab", { name: "Report a" }).click();
  await expect(page.getByTestId("subwindow-runner-a")).toBeVisible();

  Object.assign(host.world.session, { windows: { a: report("a"), b: report("b", "closed") } });
  await page.reload();

  await expect(page.getByTestId("subwindow-runner-a")).toBeVisible();
  await expect(page.getByRole("tab", { name: "Report b" })).toHaveCount(0);
});

test("switching light and dark does not reload a tab", async ({ page }) => {
  const { open } = await openApp(page);
  await open("a");
  const frame = page.getByTestId("subwindow-iframe-a");
  const before = await frame.getAttribute("src");
  const theme = await page.locator("html").getAttribute("data-theme");
  await page.getByTestId("settings-button").click();
  await page.getByTestId("theme-toggle").click();
  await expect(page.locator("html")).not.toHaveAttribute("data-theme", theme!);
  expect(await frame.getAttribute("src")).toBe(before);
});

test("only a release outside the app opens a tab in its own window, and Chat never leaves", async ({ page }) => {
  const { open } = await openApp(page);
  await open("a");
  let popups = 0;
  page.on("popup", () => popups++);
  await expect(page.locator('[title*="popout" i], [aria-label*="popout" i]')).toHaveCount(0);
  await dragOut(page, "Report a", { screenX: 200, screenY: 200 });
  await dragOut(page, "Chat");
  await expect(page.getByRole("tab")).toHaveCount(2);
  // A tab drag whose dragend never arrived must not be popped out by the next, unrelated drag.
  await page.getByRole("tab", { name: "Chat" }).click();
  const dataTransfer = await page.evaluateHandle(() => new DataTransfer());
  await page.getByRole("tab", { name: "Report a" }).dispatchEvent("dragstart", { dataTransfer });
  const input = page.getByTestId("chat-input");
  await input.dispatchEvent("dragstart", { dataTransfer });
  await input.dispatchEvent("dragend", { dataTransfer, screenX: -200, screenY: -200 });
  await expect(page.getByRole("tab")).toHaveCount(2);
  expect(popups).toBe(0);
  await page.evaluate(() => {
    const open = window.open.bind(window);
    window.open = (url, target, features) => ((document.body.dataset.features = features), open(url, target, features));
  });
  await Promise.all([page.waitForEvent("popup"), dragOut(page, "Report a", { screenX: 3000, screenY: 300 })]);
  await expect(page.getByRole("tab", { name: "Report a" })).toHaveCount(0);
  // The new window opens where the tab was let go.
  await expect(page.locator("body")).toHaveAttribute("data-features", /^left=2960,top=280,/);
});

test("dragging a tab puts no plain text on the drag, so the desktop gets no stray file", async ({ page }) => {
  const { open } = await openApp(page);
  await open("a");
  const dataTransfer = await page.evaluateHandle(() => new DataTransfer());
  await page.getByRole("tab", { name: "Report a" }).dispatchEvent("dragstart", { dataTransfer });
  expect(await dataTransfer.evaluate((data) => [...data.types])).toEqual(["application/x-quixote-tab"]);
});

test("Chat can be dragged around inside Quixote, but not closed or taken out", async ({ page }) => {
  await page.setViewportSize({ width: 1200, height: 800 });
  const { open } = await openApp(page);
  await open("a");
  let popups = 0;
  page.on("popup", () => popups++);
  await page.getByRole("tab", { name: "Chat" }).click();
  await page.getByTestId("chat-input").fill("half typed");
  await dragTab(page, "Chat", 1180, 400);
  await expect(page.locator(".flexlayout__splitter")).toHaveCount(1);
  const chat = (await page.getByRole("tab", { name: "Chat" }).boundingBox())!;
  const report = (await page.getByRole("tab", { name: "Report a" }).boundingBox())!;
  expect(chat.x).toBeGreaterThan(report.x);
  await expect(page.getByTestId("chat-input")).toHaveValue("half typed");
  await page.screenshot({ path: "test-results/chat-dragged.png", animations: "disabled" });
  await dragOut(page, "Chat");
  await expect(page.getByRole("tab", { name: "Chat" })).toBeVisible();
  await expect(page.locator(".flexlayout__tab_button", { hasText: "Chat" }).locator(".flexlayout__tab_button_trailing")).toHaveCount(0);
  expect(popups).toBe(0);
});

test("Chat cannot be dropped into a popped-out window", async ({ page }) => {
  const { open } = await openApp(page);
  await open("a");
  await open("b");
  const [popout] = await Promise.all([page.waitForEvent("popup"), dragOut(page, "Report b")]);
  await popout.locator(".flexlayout__tab_button").first().waitFor();
  const dropInPopout = async (name: string) => {
    const tab = page.getByRole("tab", { name });
    const data = await page.evaluateHandle(() => ((window as any).draggedData = new DataTransfer()));
    await tab.dispatchEvent("dragstart", { dataTransfer: data });
    await popout.evaluate(() => {
      const target = document.querySelector(".flexlayout__layout")!;
      const r = target.getBoundingClientRect();
      const at = { bubbles: true, cancelable: true, dataTransfer: (window.opener as any).draggedData, clientX: r.x + r.width / 2, clientY: r.y + r.height / 2 };
      for (const type of ["dragenter", "dragover", "drop"]) target.dispatchEvent(new DragEvent(type, at));
    });
    if (await tab.count()) await tab.dispatchEvent("dragend", { dataTransfer: data });
  };
  await dropInPopout("Chat");
  await expect(page.getByRole("tab", { name: "Chat" })).toBeVisible();
  await expect(popout.locator(".flexlayout__tab_button", { hasText: "Chat" })).toHaveCount(0);
  // The same hand-over does move an ordinary tab, so the refusal above is real.
  await dropInPopout("Report a");
  await expect(popout.locator(".flexlayout__tab_button", { hasText: "Report a" })).toHaveCount(1);
});
