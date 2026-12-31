import { expect, test } from "@playwright/test";
import { keepStreamOpen } from "./open-stream";

function mockThreads(
  page: import("@playwright/test").Page,
  threads: Array<{
    id: string;
    title: string;
    status: "idle" | "working" | "waiting_permission";
    tail?: Array<{ id: string; role: "user" | "assistant"; text: string }>;
  }>,
) {
  return page.route("**/api/threads", (route) => {
    if (route.request().method() !== "GET") return route.continue();
    return route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ threads, maxRunning: 4 }),
    });
  });
}

async function mountBase(page: import("@playwright/test").Page) {
  await keepStreamOpen(page);
  await page.route("**/api/health", (route) =>
    route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        ok: true,
        providers: [
          { id: "copilot", name: "Copilot", available: true },
          { id: "claude", name: "Claude", available: true },
        ],
      }),
    }),
  );
  await page.route("**/api/threads/*/events", (route) =>
    route.fulfill({ status: 200, contentType: "text/event-stream", body: ": keepalive\n\n" }),
  );
  await page.route("**/api/session/events", (route) =>
    route.fulfill({ status: 200, contentType: "text/event-stream", body: ": keepalive\n\n" }),
  );
}

test("delete confirmation cancels cleanly and confirms once", async ({ page }) => {
  await mountBase(page);
  await mockThreads(page, [
    { id: "t1", title: "Alpha Chat", status: "idle" },
    { id: "t2", title: "Beta Chat", status: "idle" },
  ]);
  await page.route("**/api/threads/*/session", (route) =>
    route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ state: "Ready", providerId: "copilot", cwd: "/tmp", messages: [], pendingPermissions: [], windows: {} }),
    }),
  );
  let deleteCalls = 0;
  await page.route("**/api/threads/t1", (route) => {
    if (route.request().method() === "DELETE") {
      deleteCalls += 1;
      return route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify({ defaultThreadId: "t2" }) });
    }
    return route.continue();
  });

  await page.goto("/");
  await page.getByRole("button", { name: "Show chats" }).click();
  await page.getByRole("button", { name: "Options for Alpha Chat" }).click();

  page.once("dialog", (d) => d.dismiss());
  await page.getByRole("button", { name: "Delete" }).click();
  expect(deleteCalls).toBe(0);
  await expect(page.getByTestId("chat-row-t1")).toBeVisible();

  await page.getByRole("button", { name: "Options for Alpha Chat" }).click({ force: true });
  page.once("dialog", (d) => d.accept());
  await page.getByRole("button", { name: "Delete" }).click({ force: true });
  await expect.poll(() => deleteCalls).toBe(1);
});

test("touch preview menu item opens peek without modifier keys", async ({ page }) => {
  await mountBase(page);
  await mockThreads(page, [
    { id: "t1", title: "Alpha Chat", status: "idle" },
    { id: "t2", title: "Beta Chat", status: "idle", tail: [{ id: "m1", role: "assistant", text: "Hi from Beta" }] },
  ]);
  await page.route("**/api/threads/*/session", (route) =>
    route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ state: "Ready", providerId: "copilot", cwd: "/tmp", messages: [], pendingPermissions: [], windows: {} }),
    }),
  );

  await page.goto("/");
  await page.getByRole("button", { name: "Show chats" }).click();
  const betaOpts = page.getByRole("button", { name: "Options for Beta Chat" });
  await expect(betaOpts).toBeVisible();
  await betaOpts.click({ force: true });
  await page.getByRole("button", { name: "Preview" }).click({ force: true });
  await expect(page.getByTestId("chat-peek")).toBeVisible();
  await expect(page.getByTestId("chat-peek")).toContainText("Hi from Beta");
});

test("cancel turn stays reachable when user types a draft", async ({ page }) => {
  await mountBase(page);
  await mockThreads(page, [{ id: "t1", title: "Working Chat", status: "working" }]);
  const sessionBody = JSON.stringify({
    state: "Working",
    providerId: "copilot",
    cwd: "/tmp",
    messages: [{ id: "u1", role: "user", text: "Run task", timestamp: "2026-12-30T10:00:00Z" }],
    pendingPermissions: [],
    windows: {},
  });
  await page.route("**/api/threads", (route) =>
    route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ activeThreadId: "t1", threads: [{ threadId: "t1", title: "Chat", state: "Working" }] }),
    }),
  );
  await page.route("**/api/threads/t1/session", (route) =>
    route.fulfill({ status: 200, contentType: "application/json", body: sessionBody }),
  );
  await page.route("**/api/session", (route) =>
    route.fulfill({ status: 200, contentType: "application/json", body: sessionBody }),
  );

  await page.goto("/");
  const input = page.getByTestId("chat-input");
  await expect(input).toBeVisible();
  await input.fill("follow up while working");
  await expect(page.getByTestId("chat-cancel")).toBeVisible();
  await expect(page.getByTestId("chat-send")).toHaveAttribute("aria-label", "Queue follow-up");
});

test("delayed chat read does not borrow another chat's Working state", async ({ page }) => {
  await mountBase(page);
  await mockThreads(page, [
    { id: "t1", title: "Working Chat", status: "working" },
    { id: "t2", title: "Idle Chat", status: "idle" },
  ]);
  let releaseT2!: () => void;
  const t2Held = new Promise<void>((r) => {
    releaseT2 = r;
  });
  await page.route("**/api/threads", (route) =>
    route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ activeThreadId: "t1", threads: [{ threadId: "t1", title: "Chat", state: "Working" }] }),
    }),
  );
  await page.route("**/api/threads/t1/session", (route) =>
    route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ state: "Working", providerId: "copilot", cwd: "/tmp", messages: [], pendingPermissions: [] }),
    }),
  );
  await page.route("**/api/threads/t2/session", async (route) => {
    await t2Held;
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ state: "Ready", providerId: "copilot", cwd: "/tmp", messages: [], pendingPermissions: [], windows: {} }),
    });
  });

  await page.goto("/");
  await page.getByTestId("chat-row-t2").locator(".cw-go").click();
  await expect(page.getByTestId("chat-send")).toHaveAttribute("data-mode", "send");
  releaseT2();
});

test("narrow viewport keeps long user bubbles inside thread", async ({ page }) => {
  await page.setViewportSize({ width: 420, height: 720 });
  await mountBase(page);
  await mockThreads(page, [{ id: "t1", title: "Narrow Chat", status: "idle" }]);
  const narrowBody = JSON.stringify({
    state: "Ready",
    providerId: "copilot",
    cwd: "/tmp",
    messages: [
      {
        id: "u1",
        role: "user",
        text: "This is a very long user message that should wrap cleanly inside the narrow conversation column without overflowing",
        timestamp: "2026-12-30T10:00:00Z",
      },
    ],
    pendingPermissions: [],
    windows: {},
  });
  await page.route("**/api/threads", (route) =>
    route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ activeThreadId: "t1", threads: [{ threadId: "t1", title: "Chat", state: "Working" }] }),
    }),
  );
  await page.route("**/api/threads/t1/session", (route) =>
    route.fulfill({ status: 200, contentType: "application/json", body: narrowBody }),
  );
  await page.route("**/api/session", (route) =>
    route.fulfill({ status: 200, contentType: "application/json", body: narrowBody }),
  );

  await page.goto("/");
  const threadBox = await page.locator(".cw-thread").boundingBox();
  const bubbleBox = await page.getByText("This is a very long user message").boundingBox();
  expect(threadBox).not.toBeNull();
  expect(bubbleBox).not.toBeNull();
  expect(bubbleBox!.x).toBeGreaterThanOrEqual(threadBox!.x - 1);
  expect(bubbleBox!.x + bubbleBox!.width).toBeLessThanOrEqual(threadBox!.x + threadBox!.width + 1);
});

test("streaming auto-scrolls to bottom and breaks on upward wheel", async ({ page }) => {
  await page.setViewportSize({ width: 420, height: 500 });
  await mountBase(page);
  await mockThreads(page, [{ id: "t1", title: "Chat", status: "working" }]);
  const longHistory = Array.from({ length: 14 }, (_, i) => ({
    id: `m${i}`,
    role: i % 2 === 0 ? "user" : "assistant",
    text: `Message ${i}: ${"lorem ipsum dolor sit amet ".repeat(4)}`,
    timestamp: "2026-12-30T10:00:00Z",
  }));
  const body = JSON.stringify({
    sessionId: "t1",
    state: "Working",
    providerId: "copilot",
    cwd: "/tmp",
    messages: longHistory,
    pendingPermissions: [],
    windows: {},
  });
  await page.route("**/api/threads/t1/session", (route) =>
    route.fulfill({ status: 200, contentType: "application/json", body }),
  );
  await page.route("**/api/session", (route) =>
    route.fulfill({ status: 200, contentType: "application/json", body }),
  );

  await page.goto("/");
  const thread = page.locator(".cw-thread");
  await expect(thread).toBeVisible();

  // 1. Starts pinned at the bottom
  await expect.poll(async () =>
    thread.evaluate((el) => Math.abs(el.scrollHeight - el.scrollTop - el.clientHeight)),
  ).toBeLessThanOrEqual(4);

  // 2. Upward scroll moves scrollTop away from bottom, stays there, and shows styled jump pill
  await thread.evaluate((el) => {
    el.dispatchEvent(new WheelEvent("wheel", { deltaY: -180, bubbles: true }));
    el.scrollTop = Math.max(0, el.scrollTop - 180);
  });
  await expect.poll(async () =>
    thread.evaluate((el) => el.scrollHeight - el.scrollTop - el.clientHeight),
  ).toBeGreaterThan(20);

  const pill = page.locator(".cw-jump-bottom");
  await expect(pill).toBeVisible();
  const styles = await pill.evaluate((el) => {
    const cs = getComputedStyle(el);
    return { bg: cs.backgroundColor, color: cs.color, paddingLeft: cs.paddingLeft, radius: cs.borderRadius };
  });
  expect(styles.bg).toBe("rgb(135, 82, 61)");
  expect(styles.color).toBe("rgb(255, 255, 255)");
  expect(styles.paddingLeft).toBe("12px");
  expect(styles.radius).toBe("999px");

  // 3. Clicking the pill scrolls back to the bottom
  await pill.click();
  await expect.poll(async () =>
    thread.evaluate((el) => Math.abs(el.scrollHeight - el.scrollTop - el.clientHeight)),
  ).toBeLessThanOrEqual(4);

  // 4. Queuing a follow-up while scrolled up does not snap back to the bottom
  await thread.evaluate((el) => {
    el.dispatchEvent(new WheelEvent("wheel", { deltaY: -220, bubbles: true }));
    el.scrollTop = Math.max(0, el.scrollTop - 220);
  });
  const beforeQueueTop = await thread.evaluate((el) => el.scrollTop);
  await page.getByTestId("chat-input").fill("queued follow-up");
  await page.getByTestId("chat-send").click();
  await expect(page.getByTestId("queued-item")).toBeVisible();
  const afterQueueBox = await thread.boundingBox();
  expect(afterQueueBox?.height ?? 0).toBeGreaterThan(200);
  const afterQueueDist = await thread.evaluate((el) => el.scrollHeight - el.scrollTop - el.clientHeight);
  const afterQueueTop = await thread.evaluate((el) => el.scrollTop);
  expect(afterQueueDist).toBeGreaterThan(20);
  expect(Math.abs(afterQueueTop - beforeQueueTop)).toBeLessThanOrEqual(4);
});
