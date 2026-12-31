import { expect, test, type Page } from "@playwright/test";
import { dragOut } from "./drag-out";
import fs from "node:fs";
import { mockHost } from "../simulation/mock-host";

// The bridge script the host really injects, not a stand-in copy of it.
const source = fs.readFileSync(new URL("../../../Quixote.Host/HtmlWindowFrameRenderer.cs", import.meta.url), "utf8");
const bridge = source
  .match(/<script data-quixote-bridge>[\s\S]*?<\/script>/)![0]
  .replace(/\{\{\{[\s\S]*?\}\}\}/g, "null");

const form = `<input id="note"><input id="secret" type="password"><input id="done" type="checkbox"><select id="pick"><option>a</option><option>b</option></select>
  <input type="checkbox" name="fruit" class="apple"><input type="checkbox" name="fruit" class="pear"><input type="radio" name="size" class="small"><input type="radio" name="size" class="big">
  <input id="quick" onkeydown="if(event.key==='Enter')this.value=''">`;

async function openWindow(page: Page) {
  await mockHost(page, "Ready");
  const win = { id: "w", title: "Form", type: "html", version: 1, status: "open", payload: { html: form }, updatedAt: new Date(0).toISOString() };
  const messages = [
    ...Array.from({ length: 30 }, (_, i) => ({ id: `m${i}`, role: "assistant", text: `line ${i}`, timestamp: win.updatedAt })),
    { id: "mw", role: "window", windowId: "w", text: "", timestamp: win.updatedAt },
  ];
  await page.route("**/api/session", (route) =>
    route.fulfill({ json: { sessionId: "s", state: "Ready", providerId: "claude", cwd: ".", messages, windows: { w: win }, pendingPermissions: [] } }));
  await page.route("**/api/windows/**", (route) => route.fulfill({ contentType: "text/html", body: `<!doctype html>${bridge}${form}` }));
  await page.reload();
  return { inline: page.frameLocator('[data-testid="html-frame:w"]'), tab: page.frameLocator('[data-testid="subwindow-iframe-w"]') };
}

test("what you typed stays when you switch tabs and follows the window into a tab and back", async ({ page }) => {
  const { inline, tab } = await openWindow(page);
  await inline.locator("#note").fill("half written");
  await inline.locator("#secret").fill("hunter2");
  await inline.locator("#done").check();
  await inline.locator("#pick").selectOption("b");
  await inline.locator(".apple").check();
  await inline.locator(".big").check();
  await inline.locator("#quick").fill("gone soon");
  await inline.locator("#quick").press("Enter"); // the window clears it itself

  await page.getByTestId("window-open-as-tab").click();
  await expect(tab.locator("#note")).toHaveValue("half written");
  await expect(tab.locator("#done")).toBeChecked();
  await expect(tab.locator("#pick")).toHaveValue("b");
  await expect(tab.locator("#secret")).toHaveValue("hunter2"); // the same live window moved; nothing was copied or stored
  await expect(tab.locator(".apple")).toBeChecked();
  await expect(tab.locator(".pear")).not.toBeChecked();
  await expect(tab.locator(".big")).toBeChecked();
  await expect(tab.locator("#quick")).toHaveValue("");

  // One copy: the card points at the tab instead of running a second one.
  await page.getByRole("tab", { name: "Chat" }).click();
  await expect(page.getByText("This window is open in a tab.")).toBeVisible();
  await expect(page.locator('[data-testid="html-frame:w"]')).toHaveCount(0);
  await page.getByRole("button", { name: "Show tab" }).click();
  await tab.locator("#note").fill("finished in the tab");

  await page.getByRole("tab", { name: "Form" }).getByTitle("Close").click();
  await expect(inline.locator("#note")).toHaveValue("finished in the tab");
});

test("chat keeps your place and your typing while a tab is in front", async ({ page }) => {
  const { inline } = await openWindow(page);
  await inline.locator("#note").fill("still here");
  const thread = page.getByTestId("message-list");
  await page.getByTestId("window-open-as-tab").waitFor();
  await page.evaluate(() =>
    (window as any).stream.dispatchEvent(new MessageEvent("window.open", { data: JSON.stringify({ id: "other", title: "Other", kind: "app", content: "<p>o</p>" }) })));
  await page.getByRole("tab", { name: "Chat" }).click();
  await expect(inline.locator("#note")).toHaveValue("still here");

  await thread.evaluate((el) => (el.scrollTop = 40));
  await page.getByRole("tab", { name: "Other" }).click();
  await page.getByRole("tab", { name: "Chat" }).click();
  await expect.poll(() => thread.evaluate((el) => el.scrollTop)).toBe(40);
  await expect(inline.locator("#note")).toHaveValue("still here");
});

test("what you typed follows the window into a popped-out window", async ({ page }) => {
  const { tab } = await openWindow(page);
  await page.context().route("**/api/windows/**", (route) => route.fulfill({ contentType: "text/html", body: `<!doctype html>${bridge}${form}` }));
  await page.getByTestId("window-open-as-tab").click();
  await tab.locator("#note").fill("taking this with me");
  const [popout] = await Promise.all([page.waitForEvent("popup"), dragOut(page, "Form")]);
  await expect(popout.frameLocator("iframe").locator("#note")).toHaveValue("taking this with me");
});
