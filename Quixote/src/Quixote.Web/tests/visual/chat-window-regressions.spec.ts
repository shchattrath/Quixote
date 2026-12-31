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
  // Install a controllable FakeEventSource before mountBase so we can push real text_chunk & state events.
  await page.addInitScript(() => {
    const sources: Array<{ emit: (type: string, data: unknown) => void }> = [];
    (window as unknown as { __fakeSources: typeof sources }).__fakeSources = sources;
    class FakeEventSource extends EventTarget {
      readyState = 1;
      url: string;
      onopen: ((e: Event) => void) | null = null;
      onmessage: ((e: MessageEvent) => void) | null = null;
      onerror: ((e: Event) => void) | null = null;
      constructor(url: string) {
        super();
        this.url = url;
        sources.push({
          emit: (type: string, data: unknown) => {
            const ev = new MessageEvent(type, { data: JSON.stringify(data) });
            this.dispatchEvent(ev);
            if (type === "message" && this.onmessage) this.onmessage(ev);
          },
        });
      }
      close() {
        this.readyState = 2;
      }
    }
    Object.defineProperty(window, "EventSource", { value: FakeEventSource, configurable: true, writable: true });
  });
  await page.route("**/api/health", (route) =>
    route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        ok: true,
        providers: [{ id: "copilot", name: "Copilot", available: true }],
      }),
    }),
  );
  await mockThreads(page, [{ id: "t1", title: "Chat", status: "working" }]);
  const longHistory = Array.from({ length: 12 }, (_, i) => ({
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

  const emitChunk = async (id: string, text: string) => {
    await page.evaluate(
      ({ id, text }) => {
        const srcs = (window as unknown as { __fakeSources: Array<{ emit: (t: string, d: unknown) => void }> }).__fakeSources;
        for (const s of srcs) s.emit("text_chunk", { messageId: id, text, timestamp: "2026-12-30T10:01:00Z" });
      },
      { id, text },
    );
  };

  // 1. Starts pinned at the bottom and follows real streamed text_chunk events across line wraps
  await expect.poll(async () =>
    thread.evaluate((el) => Math.abs(el.scrollHeight - el.scrollTop - el.clientHeight)),
  ).toBeLessThanOrEqual(4);

  const initialHeight = await thread.evaluate((el) => el.scrollHeight);
  for (let i = 0; i < 6; i++) {
    await emitChunk("stream-1", `Chunk ${i}: ${"streaming wrapped tokens smoothly across lines ".repeat(3)}\n`);
  }
  await expect.poll(async () => thread.evaluate((el) => el.scrollHeight)).toBeGreaterThan(initialHeight);
  await expect.poll(async () =>
    thread.evaluate((el) => Math.abs(el.scrollHeight - el.scrollTop - el.clientHeight)),
  ).toBeLessThanOrEqual(4);

  // 2. Real upward wheel breaks auto-scroll and keeps reading position fixed while more chunks arrive
  const box = (await thread.boundingBox())!;
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.wheel(0, -240);
  await expect.poll(async () =>
    thread.evaluate((el) => el.scrollHeight - el.scrollTop - el.clientHeight),
  ).toBeGreaterThan(20);

  const pinnedTop = await thread.evaluate((el) => el.scrollTop);
  await emitChunk("stream-2", "New message arriving while reader is scrolled up.");
  await expect(page.locator(".cw-new-divider")).toBeVisible();
  const afterChunkTop = await thread.evaluate((el) => el.scrollTop);
  expect(Math.abs(afterChunkTop - pinnedTop)).toBeLessThanOrEqual(4);

  const pill = page.locator(".cw-jump-bottom");
  await expect(pill).toBeVisible();
  await expect(pill).toContainText("New messages");

  // 3. Queuing a follow-up while scrolled up keeps reading position AND preserves the New divider
  await page.getByTestId("chat-input").fill("queued follow-up");
  await page.getByTestId("chat-send").click();
  await expect(page.getByTestId("queued-item")).toBeVisible();
  await expect(page.locator(".cw-new-divider")).toBeVisible();
  const afterQueueTop = await thread.evaluate((el) => el.scrollTop);
  expect(Math.abs(afterQueueTop - pinnedTop)).toBeLessThanOrEqual(4);

  // 4. Manually scrolling back to bottom clears both the pill and the New divider
  await thread.evaluate((el) => {
    el.scrollTop = el.scrollHeight;
  });
  await expect(pill).toBeHidden();
  await expect(page.locator(".cw-new-divider")).toBeHidden();
});
