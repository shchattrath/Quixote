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

  await list.getByRole("button", { name: "New chat", exact: true }).dblclick();
  await list.getByLabel("Chat name").fill("Ideas");
  await list.getByLabel("Chat name").press("Enter");
  await expect(list.getByRole("button", { name: "Ideas", exact: true })).toBeVisible();

  page.on("dialog", (dialog) => void dialog.accept());
  await list.getByRole("button", { name: "Delete Ideas" }).click();
  await expect(page).toHaveURL(/thread=t1/);
  await expect(list.getByRole("button", { name: "Ideas", exact: true })).toHaveCount(0);
});

test("a chat opens in its own window with only itself", async ({ page }) => {
  await openChats(page);
  const [popup] = await Promise.all([
    page.waitForEvent("popup"),
    page.getByRole("button", { name: "Open Fix the build in its own window" }).click(),
  ]);
  await expect(popup).toHaveURL(/thread=t2&solo=1/);
  await expect(popup.getByTestId("chat-input")).toBeVisible();
  await expect(popup.getByTestId("chat-list")).toHaveCount(0);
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
