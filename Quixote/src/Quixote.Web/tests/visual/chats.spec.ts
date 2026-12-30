import { expect, test, type Page } from "@playwright/test";
import { mockHost } from "../simulation/mock-host";

async function openChats(page: Page) {
  await mockHost(page, "Ready");
  let threads = [
    { id: "t1", title: "Sales report", preview: "", updatedAt: "2026-12-29T10:00:00Z", messageCount: 2, status: "idle" },
    { id: "t2", title: "Fix the build", preview: "", updatedAt: "2026-12-28T10:00:00Z", messageCount: 4, status: "working" },
  ];
  const calls: string[] = [];
  await page.context().route("**/api/**", (route) => {
    const request = route.request();
    const url = new URL(request.url());
    calls.push(`${request.method()} ${url.pathname}${url.search}`);
    if (url.pathname === "/api/session")
      return route.fulfill({ json: { threadId: url.searchParams.get("thread") ?? "t1", sessionId: "s", state: "Ready", providerId: "claude", cwd: ".", messages: [], pendingPermissions: [] } });
    if (url.pathname === "/api/health") return route.fulfill({ json: { providers: [{ id: "claude", displayName: "Claude" }] } });
    if (request.method() === "POST" && url.pathname === "/api/threads") {
      threads = [{ ...threads[0], id: "t3", title: "New chat" }, ...threads];
      return route.fulfill({ json: threads[0] });
    }
    if (request.method() === "PATCH") threads = threads.map((t) => (url.pathname.endsWith(t.id) ? { ...t, title: request.postDataJSON().title } : t));
    if (request.method() === "DELETE") {
      threads = threads.filter((t) => !url.pathname.endsWith(t.id));
      return route.fulfill({ json: { deletedId: "x", defaultThreadId: threads[0].id } });
    }
    return route.fulfill({ json: { threads, defaultThreadId: threads.some((t) => t.id === "t1") ? "t1" : threads[0].id, maxRunning: 1 } });
  });
  // page.route from mockHost would answer first.
  await page.unroute("**/api/**");
  await page.reload();
  return calls;
}

test("chats are listed, switched, created, renamed and deleted", async ({ page }) => {
  const calls = await openChats(page);
  const list = page.getByTestId("chat-list");
  const input = page.getByTestId("chat-input");
  await expect(list.getByRole("button", { name: "Sales report", exact: true })).toHaveAttribute("aria-current", "page");
  await expect(list).toContainText("working");
  await expect(list).toContainText("1 chats are busy, the most at once.");
  await page.screenshot({ path: "test-results/chat-list.png", animations: "disabled" });

  // Unsent text stays with its own chat.
  await input.fill("half typed");
  await list.getByRole("button", { name: /^Fix the build/ }).first().click();
  await expect(page).toHaveURL(/thread=t2/);
  await expect(input).toHaveValue("");
  await expect.poll(() => calls).toContain("GET /api/session?thread=t2");
  await list.getByRole("button", { name: "Sales report", exact: true }).click();
  await expect(input).toHaveValue("half typed");

  await page.getByTestId("new-chat").click();
  await expect(page).toHaveURL(/thread=t3/);

  await page.getByTestId("chat-row-t3").getByRole("button", { name: "New chat", exact: true }).dblclick();
  await list.getByLabel("Chat name").fill("Ideas");
  await list.getByLabel("Chat name").press("Enter");
  await expect(list.getByRole("button", { name: "Ideas", exact: true })).toBeVisible();

  page.on("dialog", (dialog) => void dialog.accept());
  await list.getByRole("button", { name: "Delete Ideas" }).click();
  await expect(page).toHaveURL(/thread=t1/);
  await expect(list.getByRole("button", { name: "Ideas", exact: true })).toHaveCount(0);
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
  await list.getByRole("button", { name: /^Fix the build/ }).first().click();
  await expect(page).toHaveURL(/thread=t2/);
  await page.getByTestId("workspace-tab-w1").first().click();
  await expect(note).toHaveValue("typed in a tab");
  expect(await page.evaluate(() => (window as any).sameDocument)).toBe(true);
  await expect(page.getByRole("button", { name: /own window/ })).toHaveCount(0);
});

test("a queued message stays with its chat and waits there", async ({ page }) => {
  const calls = await openChats(page);
  const list = page.getByTestId("chat-list");
  const input = page.getByTestId("chat-input");
  await expect(page.getByTestId("connection-status")).toHaveAttribute("data-state", "Ready");
  await page.evaluate(() => (window as any).stream.dispatchEvent(new MessageEvent("state", { data: '{"state":"Working"}' })));
  await input.fill("after this turn");
  await input.press("Enter");
  await expect(page.getByTestId("chat-composer")).toContainText("after this turn");
  await list.getByRole("button", { name: /^Fix the build/ }).first().click();
  await expect(page.getByTestId("chat-composer")).not.toContainText("after this turn");
  await list.getByRole("button", { name: "Sales report", exact: true }).click();
  await expect(page.getByTestId("chat-composer")).toContainText("after this turn");
  await expect(page.getByTestId("chat-composer")).toContainText("you left this chat");
  // A reload keeps it too.
  await page.reload();
  await expect(page.getByTestId("chat-composer")).toContainText("after this turn");
  expect(calls.filter((call) => call.startsWith("POST /api/session/prompt"))).toEqual([]);
});

test("the chat list collapses, stays collapsed, and lies over a narrow chat", async ({ page }) => {
  await openChats(page);
  const list = page.getByTestId("chat-list");
  const toggle = page.getByTestId("chat-list-toggle");
  await toggle.click();
  await expect(toggle).toHaveAttribute("aria-expanded", "false");
  await expect(list.getByTestId("new-chat")).toHaveCount(0);
  await page.reload();
  await expect(toggle).toHaveAttribute("aria-expanded", "false");
  await toggle.click();
  await expect(list.getByTestId("new-chat")).toBeVisible();

  await page.setViewportSize({ width: 420, height: 700 });
  await expect(toggle).toHaveAttribute("aria-expanded", "false");
  await toggle.click();
  await expect(list.getByTestId("new-chat")).toBeVisible();
  await page.screenshot({ path: "test-results/chat-list-narrow.png", animations: "disabled" });
  await page.keyboard.press("Tab");
  await page.keyboard.press("Escape");
  await expect(toggle).toHaveAttribute("aria-expanded", "false");
  await expect(toggle).toBeFocused();
  await toggle.click();
  await list.getByRole("button", { name: /^Fix the build/ }).first().click();
  await expect(page).toHaveURL(/thread=t2/);
  await expect(toggle).toHaveAttribute("aria-expanded", "false");
  await expect(toggle).toBeFocused();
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
  await expect(page).toHaveURL(/thread=t1/);
  await input.fill("meant for the report");
  page.on("dialog", (dialog) => void dialog.accept());
  await page.getByRole("button", { name: "Delete Sales report" }).click();
  await expect(page).toHaveURL(/thread=t2/);
  await expect(input).toHaveValue("");
});

test("delete shows on hover or keyboard focus, and always on touch", async ({ page, browser }) => {
  await openChats(page);
  const remove = page.getByRole("button", { name: "Delete Fix the build" });
  await expect(remove).toHaveCSS("opacity", "0");
  await page.getByTestId("chat-row-t2").hover();
  await expect(remove).toHaveCSS("opacity", "1");
  await page.mouse.move(600, 300);
  await remove.focus();
  await expect(remove).toHaveCSS("outline-offset", "-2px");
  await expect(remove).toHaveCSS("opacity", "1");

  const touch = await browser.newContext({ hasTouch: true, isMobile: true, viewport: { width: 900, height: 700 }, baseURL: new URL(page.url()).origin });
  const phone = await touch.newPage();
  await openChats(phone);
  await expect(phone.getByRole("button", { name: "Delete Fix the build" })).toHaveCSS("opacity", "1");
  await touch.close();
});
