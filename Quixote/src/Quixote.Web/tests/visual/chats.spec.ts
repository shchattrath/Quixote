import { expect, test, type Page } from "@playwright/test";
import { chatsHost, PERMISSION } from "../simulation/chats-host";

async function openChats(page: Page) {
  const host = await chatsHost(page);
  await page.goto("/");
  await expect(page.getByTestId("message-list")).toContainText("Revenue rose");
  return host;
}
const row = (page: Page, id: string) => page.getByTestId(`chat-row-${id}`);
const go = (page: Page, id: string) => row(page, id).locator(".cw-go");
const options = async (page: Page, id: string, action: "Rename" | "Delete") => {
  await row(page, id).click({ button: "right" });
  await page.getByRole("group", { name: "Chat options" }).getByRole("button", { name: action }).click();
};

test("chats are switched, created, renamed and deleted", async ({ page }) => {
  const host = await openChats(page);
  const input = page.getByTestId("chat-input");
  await expect(go(page, "sales")).toHaveAttribute("aria-current", "page");

  // Unsent text stays with its own chat.
  await input.fill("half typed");
  await go(page, "build").click();
  await expect(page).toHaveURL(/thread=build/);
  await expect(page.getByTestId("message-list")).toContainText("broken import");
  await expect(input).toHaveValue("");
  await go(page, "sales").click();
  await expect(input).toHaveValue("half typed");

  await page.getByTestId("new-chat").click();
  await expect(page).toHaveURL(/thread=new1/);
  await expect(input).toBeFocused();

  await options(page, "new1", "Rename");
  await page.getByLabel("Chat name").fill("Ideas");
  await page.getByLabel("Chat name").press("Enter");
  await expect(go(page, "new1")).toHaveAccessibleName("Ideas");
  await expect.poll(() => host.calls.find((c) => c.method === "PATCH")?.body.title).toBe("Ideas");

  // F2 renames from the keyboard, and Escape keeps the old name.
  await go(page, "new1").press("F2");
  await page.getByLabel("Chat name").fill("Nope");
  await page.getByLabel("Chat name").press("Escape");
  await expect(go(page, "new1")).toHaveAccessibleName("Ideas");

  await options(page, "new1", "Delete");
  await expect(row(page, "new1")).toHaveCount(0);
  await expect(page).toHaveURL(/thread=sales/);
  await expect.poll(() => host.calls.some((c) => c.method === "DELETE" && c.path === "/api/threads/new1")).toBe(true);
});

test("a rename or delete the host refuses is undone and explained", async ({ page }) => {
  const host = await openChats(page);
  host.fail = /^(PATCH|DELETE) /;
  await options(page, "build", "Rename");
  await page.getByLabel("Chat name").fill("Other");
  await page.getByLabel("Chat name").press("Enter");
  await expect(page.getByRole("alert")).toContainText("The host said no.");
  await expect(go(page, "build")).toHaveAccessibleName("Fix the build");
  await options(page, "build", "Delete");
  await expect.poll(() => host.calls.filter((c) => c.method === "DELETE").length).toBe(1);
  await expect(row(page, "build")).toHaveCount(1);
});

test("a preview opens for another chat, takes a reply, and closes on Escape", async ({ page }) => {
  const host = await openChats(page);
  const peek = page.getByTestId("chat-peek");
  await go(page, "build").click({ modifiers: ["ControlOrMeta"] });
  await expect(peek).toContainText("broken import");
  await peek.getByLabel("Reply to Fix the build").fill("thanks");
  await peek.getByLabel("Reply to Fix the build").press("Enter");
  await expect.poll(() => host.calls.find((c) => c.path === "/api/session/prompt")).toMatchObject({ thread: "build", body: { text: "thanks" } });
  await expect(page).not.toHaveURL(/thread=build/);
  await page.keyboard.press("Escape");
  await expect(peek).toHaveCount(0);

  await go(page, "build").press("ControlOrMeta+Enter");
  await expect(peek.getByLabel("Reply to Fix the build")).toBeFocused();
  await peek.getByRole("button", { name: "Open" }).click();
  await expect(page).toHaveURL(/thread=build/);
});

test("a permission request elsewhere opens its preview without taking focus, and is answered there", async ({ page }) => {
  const host = await openChats(page);
  const input = page.getByTestId("chat-input");
  await input.focus();
  host.get("build").pending = PERMISSION;
  await host.push();
  await expect(page.getByTestId("chat-peek")).toContainText("npm test");
  await expect(input).toBeFocused();
  await page.getByTestId("chat-peek").getByRole("button", { name: "Allow once" }).click();
  await expect.poll(() => host.calls.find((c) => c.path === "/api/session/permissions/p1")).toMatchObject({ thread: "build", body: { optionId: "once" } });
});

test("switching chats changes only the Chat tab: no reload, and tabs keep what was typed", async ({ page }) => {
  await openChats(page);
  const list = page.getByTestId("chat-list");
  await expect(page.locator(".workspace-chat-pane").getByTestId("chat-list")).toBeVisible();
  await page.evaluate(() => {
    Object.assign(window, { sameDocument: true });
    (window as any).stream.dispatchEvent(
      new MessageEvent("window.open", { data: JSON.stringify({ id: "w1", title: "Notes", kind: "html", content: "<input aria-label='note'>" }) }),
    );
  });
  const note = page.frameLocator('iframe[title="Notes"]').getByLabel("note");
  await note.fill("typed in a tab");
  await page.getByTestId("workspace-tab-chat").first().click();
  await go(page, "build").click();
  await expect(page).toHaveURL(/thread=build/);
  await page.getByTestId("workspace-tab-w1").first().click();
  await expect(note).toHaveValue("typed in a tab");
  expect(await page.evaluate(() => (window as any).sameDocument)).toBe(true);
  await expect(page.getByRole("button", { name: /own window/ })).toHaveCount(0);
});

test("a queued message stays with its chat and waits there", async ({ page }) => {
  const host = await openChats(page);
  const input = page.getByTestId("chat-input");
  await expect(page.getByTestId("connection-status")).toHaveAttribute("data-state", "Ready");
  await page.evaluate(() => (window as any).stream.dispatchEvent(new MessageEvent("state", { data: '{"state":"Working"}' })));
  await input.fill("after this turn");
  await input.press("Enter");
  await expect(page.getByTestId("queued-item")).toContainText("after this turn");
  await go(page, "build").click();
  await expect(page.getByTestId("queued-item")).toHaveCount(0);
  await go(page, "sales").click();
  await expect(page.getByTestId("queued-item")).toContainText("after this turn");
  await expect(page.locator(".follow-up-queue")).toContainText("you left this chat");
  // A reload keeps it too.
  await page.reload();
  await expect(page.getByTestId("queued-item")).toContainText("after this turn");
  expect(host.calls.filter((c) => c.path === "/api/session/prompt")).toEqual([]);
});

test("the chat list starts shut, stays as you left it, and shows the menu button on touch", async ({ page, browser, baseURL }) => {
  await openChats(page);
  const toggle = page.getByTestId("chat-list-toggle");
  await expect(toggle).toHaveAttribute("aria-expanded", "false");
  await toggle.click();
  await page.reload();
  await expect(toggle).toHaveAttribute("aria-expanded", "true");
  await expect(row(page, "build").locator(".cw-more")).toHaveCSS("opacity", "0");

  const touch = await browser.newContext({ hasTouch: true, isMobile: true, viewport: { width: 900, height: 700 }, baseURL });
  const phone = await touch.newPage();
  await openChats(phone);
  await phone.getByTestId("chat-list-toggle").click();
  await expect(row(phone, "build").locator(".cw-more")).toHaveCSS("opacity", "1");
  await touch.close();
});

test("a reload brings tabs back without covering the chat you were reading", async ({ page }) => {
  await openChats(page);
  const win = { id: "w1", title: "Notes", type: "html", status: "open", version: 1, payload: { html: "<p>n</p>" }, updatedAt: "2026-12-29T10:00:00Z" };
  await page.route("**/api/windows?*", (route) => route.fulfill({ json: [win] }));
  await page.evaluate(() => sessionStorage.setItem("quixote-tabs", JSON.stringify({ ids: ["w1"], active: "chat" })));
  await page.reload();
  await expect(page.getByTestId("workspace-tab-w1").first()).toBeVisible();
  await expect(page.getByTestId("chat-input")).toBeVisible();
});

test("deleting the open chat keeps its unsent text out of the next one", async ({ page }) => {
  await openChats(page);
  const input = page.getByTestId("chat-input");
  await input.fill("meant for the report");
  await options(page, "sales", "Delete");
  await expect(page).toHaveURL(/thread=build/);
  await expect(input).toHaveValue("");
});

test("a window's own chat is offered only once it has the page to itself", async ({ page }) => {
  const host = await chatsHost(page);
  host.chats[0].log = [[2, "w"]];
  host.windows = [{ id: "w", type: "html", title: "Checks", status: "ready", version: 1, updatedAt: "2026-12-30T10:00:00Z", frameToken: "t", payload: { html: "<p></p>" } } as any];
  host.agents.w = { hasAgent: true, working: false, queued: 0, error: null, messages: [], pendingPermissions: [PERMISSION] };
  await page.goto("/");
  const button = page.getByTestId("window-agent-button");
  // A request still shows inline, so it can be answered.
  await expect(page.getByTestId("window-approval-toggle")).toBeVisible();
  await expect(button).toBeHidden();
  await page.getByLabel("Open fullscreen").click();
  await expect(button).toBeVisible();
  await page.keyboard.press("Escape");
  await expect(button).toBeHidden();
  await page.getByTestId("window-open-as-tab").click();
  await expect(button).toBeVisible();
});

test("a starting assistant is announced in the conversation, not in a bar", async ({ page }) => {
  const host = await openChats(page);
  await host.emit("state", { threadId: "sales", state: "Starting", reason: "Starting Claude..." });
  await expect(page.getByTestId("message-list")).toContainText("Starting Claude...");
  await expect(page.getByTestId("status-banner")).toHaveCount(0);
});

test("two chats asking with the same request id each open their preview", async ({ page }) => {
  const host = await openChats(page);
  host.get("build").pending = PERMISSION;
  await host.push();
  await expect(page.getByTestId("chat-peek")).toHaveAccessibleName("Preview of Fix the build");
  await page.getByRole("button", { name: "Dismiss preview" }).click();
  host.get("trip").pending = PERMISSION;
  await host.push();
  await expect(page.getByTestId("chat-peek")).toHaveAccessibleName("Preview of Trip ideas");
});

test("Escape in the message box closes the row menu, and deleting keeps keyboard focus", async ({ page }) => {
  await openChats(page);
  await row(page, "build").click({ button: "right" });
  await page.getByTestId("chat-input").focus();
  await page.keyboard.press("Escape");
  await expect(page.getByRole("group", { name: "Chat options" })).toHaveCount(0);
  await options(page, "build", "Delete");
  await expect(row(page, "build")).toHaveCount(0);
  await expect(go(page, "sales")).toBeFocused();
});

test("the chat list line reads as plain text, without Markdown marks", async ({ page }) => {
  const host = await openChats(page);
  host.get("build").log = [[0, "There are **5 items** in `my_dir`, see [notes](https://example.com)."]];
  await host.push();
  await expect(row(page, "build")).toContainText("There are 5 items in my_dir, see notes.");
});
