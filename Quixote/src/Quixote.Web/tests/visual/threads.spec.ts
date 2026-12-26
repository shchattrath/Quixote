import path from "node:path";
import { expect, test, type Page, type Route } from "@playwright/test";

const PROOF_DIR = process.env.QUIXOTE_PROOF_DIR || "";

interface ThreadItem {
  id: string;
  title: string;
  providerId: string | null;
  modelId?: string | null;
  cwd: string | null;
  createdAt: string;
  updatedAt: string;
  preview?: string | null;
  messageCount: number;
}

interface SnapshotData {
  state: string;
  reason: string | null;
  providerId: string | null;
  cwd: string | null;
  sessionId: string | null;
  messages: Array<{
    id: string;
    role: string;
    text: string;
    timestamp: string;
    windowId?: string | null;
  }>;
  pendingPermissions: unknown[];
  windows?: Record<string, unknown>;
  availableModels?: Array<{ id: string; name: string }>;
  currentModelId?: string | null;
}

interface HostOptions {
  threads?: ThreadItem[];
  activeThreadId?: string | null;
  snapshots?: Record<string, SnapshotData>;
  onSelect?: (id: string, route: Route) => Promise<boolean> | boolean;
}

async function createThreadTestHost(page: Page, opts: HostOptions = {}) {
  const threads: ThreadItem[] = (opts.threads ?? []).map((t) => ({ ...t }));
  let activeThreadId: string | null = opts.activeThreadId ?? threads[0]?.id ?? null;
  const emptySnapshot: SnapshotData = {
    state: "Ready",
    reason: null,
    providerId: "copilot",
    cwd: "/Users/shchattrath/Quixote",
    sessionId: "sess-default",
    messages: [],
    pendingPermissions: [],
  };
  const snapshots: Record<string, SnapshotData> = { ...(opts.snapshots ?? {}) };
  const requests = {
    patchCount: 0,
    deleteCount: 0,
    startPayloads: [] as Array<{ providerId: string; cwd: string }>,
    promptTexts: [] as string[],
  };
  let threadsStatus = 200;

  await page.addInitScript(() => {
    class MockEventSource {
      static listeners = new Map<string, Set<(event: MessageEvent) => void>>();
      onopen: (() => void) | null = null;
      onerror: (() => void) | null = null;

      constructor(_url: string) {
        (window as unknown as { __mockSse?: typeof MockEventSource }).__mockSse = MockEventSource;
        queueMicrotask(() => this.onopen?.());
      }

      addEventListener(type: string, fn: (event: MessageEvent) => void) {
        if (!MockEventSource.listeners.has(type)) {
          MockEventSource.listeners.set(type, new Set());
        }
        MockEventSource.listeners.get(type)!.add(fn);
      }

      close() {
        MockEventSource.listeners.clear();
      }

      static emit(type: string, payload: unknown) {
        const evt = new MessageEvent(type, { data: JSON.stringify(payload) });
        for (const fn of MockEventSource.listeners.get(type) ?? []) {
          fn(evt);
        }
      }
    }

    (window as unknown as { EventSource: typeof MockEventSource }).EventSource = MockEventSource;
  });

  const emitSse = async (type: string, payload: unknown) => {
    await page.evaluate(
      ([eventType, data]) => {
        const sse = (window as unknown as { __mockSse?: { emit: (t: string, d: unknown) => void } })
          .__mockSse;
        sse?.emit(eventType, data);
      },
      [type, payload] as const,
    );
  };

  await page.route("**/api/health", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        status: "ok",
        providers: [
          { id: "copilot", displayName: "Copilot", supportsConfigOptions: true },
          { id: "claude", displayName: "Claude", supportsConfigOptions: false },
          { id: "gemini", displayName: "Gemini", supportsConfigOptions: false },
        ],
      }),
    }),
  );

  await page.route(/\/api\/session(?:\?.*)?$/, (route) => {
    const url = new URL(route.request().url());
    const reqThreadId = url.searchParams.get("threadId") ?? activeThreadId;
    const snap = (reqThreadId && snapshots[reqThreadId]) || emptySnapshot;
    return route.fulfill({ contentType: "application/json", body: JSON.stringify(snap) });
  });

  await page.route("**/api/session/start", async (route) => {
    const body = route.request().postDataJSON() as { providerId: string; cwd: string; threadId?: string };
    requests.startPayloads.push(body);
    const targetId = body.threadId ?? activeThreadId;
    const current = (targetId && snapshots[targetId]) || emptySnapshot;
    const next: SnapshotData = {
      ...current,
      state: "Ready",
      reason: null,
      providerId: body.providerId,
      cwd: body.cwd,
      sessionId: `sess-resumed-${Date.now()}`,
      activeThreadId: targetId,
    };
    if (targetId) snapshots[targetId] = next;
    await route.fulfill({ contentType: "application/json", body: JSON.stringify(next) });
  });

  await page.route("**/api/session/prompt", async (route) => {
    const body = route.request().postDataJSON() as { text?: string };
    if (typeof body?.text === "string") requests.promptTexts.push(body.text);
    await route.fulfill({ contentType: "application/json", body: JSON.stringify({ stopReason: "end_turn" }) });
  });

  await page.route(/\/api\/threads(?:\/([^/?]+)(?:\/(select))?)?$/, async (route) => {
    if (threadsStatus !== 200) {
      return route.fulfill({ status: threadsStatus, body: "Not found" });
    }
    const url = new URL(route.request().url());
    const match = url.pathname.match(/\/api\/threads(?:\/([^/?]+)(?:\/(select))?)?$/);
    const id = match?.[1] ? decodeURIComponent(match[1]) : null;
    const action = match?.[2] ?? null;
    const method = route.request().method();

    if (!id && method === "GET") {
      return route.fulfill({
        contentType: "application/json",
        body: JSON.stringify({ activeThreadId, threads }),
      });
    }

    if (!id && method === "POST") {
      const body = (route.request().postDataJSON() ?? {}) as {
        title?: string;
        providerId?: string;
        cwd?: string;
      };
      const newId = `t-created-${threads.length + 1}`;
      const now = new Date().toISOString();
      const created: ThreadItem = {
        id: newId,
        title: body.title || "New chat",
        providerId: body.providerId ?? "copilot",
        cwd: body.cwd ?? ".",
        createdAt: now,
        updatedAt: now,
        messageCount: 0,
      };
      const snap: SnapshotData = {
        state: "Offline",
        reason: null,
        providerId: created.providerId,
        cwd: created.cwd,
        sessionId: null,
        messages: [],
        pendingPermissions: [],
      };
      threads.unshift(created);
      snapshots[newId] = snap;
      activeThreadId = newId;
      return route.fulfill({
        contentType: "application/json",
        body: JSON.stringify({ activeThreadId: newId, thread: created, snapshot: snap }),
      });
    }

    if (id && action === "select" && method === "POST") {
      if (opts.onSelect && (await opts.onSelect(id, route))) return;
      activeThreadId = id;
      const snap = snapshots[id] || emptySnapshot;
      return route.fulfill({
        contentType: "application/json",
        body: JSON.stringify({ activeThreadId: id, snapshot: snap }),
      });
    }

    if (id && method === "PATCH") {
      requests.patchCount += 1;
      const body = route.request().postDataJSON() as { title: string };
      const idx = threads.findIndex((t) => t.id === id);
      if (idx >= 0) {
        threads[idx] = { ...threads[idx], title: body.title, updatedAt: new Date().toISOString() };
        return route.fulfill({ contentType: "application/json", body: JSON.stringify(threads[idx]) });
      }
      return route.fulfill({ status: 404, body: "Missing thread" });
    }

    if (id && method === "DELETE") {
      requests.deleteCount += 1;
      const idx = threads.findIndex((t) => t.id === id);
      if (idx >= 0) threads.splice(idx, 1);
      delete snapshots[id];
      if (activeThreadId === id) {
        activeThreadId = threads[0]?.id ?? null;
      }
      const snap = (activeThreadId && snapshots[activeThreadId]) || {
        ...emptySnapshot,
        state: "Offline",
        sessionId: null,
      };
      return route.fulfill({
        contentType: "application/json",
        body: JSON.stringify({ deletedId: id, activeThreadId, snapshot: snap }),
      });
    }

    return route.fulfill({ status: 405, body: "Method not allowed" });
  });

  return {
    threads,
    snapshots,
    requests,
    emitSse,
    setActiveThreadId: (id: string | null) => {
      activeThreadId = id;
    },
    setThreadsStatus: (status: number) => {
      threadsStatus = status;
    },
  };
}

function attachErrorGuards(page: Page) {
  const pageErrors: string[] = [];
  const consoleErrors: string[] = [];
  page.on("pageerror", (err) => pageErrors.push(err.message));
  page.on("console", (msg) => {
    if (msg.type() === "error") consoleErrors.push(msg.text());
  });
  return { pageErrors, consoleErrors };
}

test("empty state -> first prompt creates auto-titled thread, plus 404 graceful fallback", async ({
  page,
}) => {
  const { pageErrors, consoleErrors } = attachErrorGuards(page);
  const host = await createThreadTestHost(page, { threads: [] });

  await page.setViewportSize({ width: 1280, height: 800 });
  await page.goto("/");

  await expect(page.getByTestId("thread-empty")).toHaveText("No conversations yet");

  const composer = page.getByLabel("Prompt");
  await composer.fill("Explain Japandi spacing tokens");
  await page.getByTestId("chat-send").click();

  const createdThread: ThreadItem = {
    id: "t-auto-1",
    title: "Explain Japandi spacing tokens",
    providerId: "copilot",
    cwd: "/Users/shchattrath/Quixote",
    createdAt: new Date().toISOString(),
    updatedAt: new Date().toISOString(),
    preview: "Explain Japandi spacing tokens",
    messageCount: 2,
  };
  host.threads.push(createdThread);
  host.snapshots["t-auto-1"] = {
    state: "Ready",
    reason: null,
    providerId: "copilot",
    cwd: "/Users/shchattrath/Quixote",
    sessionId: "sess-auto-1",
    messages: [
      { id: "u1", role: "user", text: "Explain Japandi spacing tokens", timestamp: new Date().toISOString() },
      { id: "a1", role: "assistant", text: "Warm paper tones and generous margins.", timestamp: new Date().toISOString() },
    ],
    pendingPermissions: [],
  };
  host.setActiveThreadId("t-auto-1");
  await host.emitSse("threads_changed", { activeThreadId: "t-auto-1", threads: host.threads });
  await host.emitSse("text_chunk", { messageId: "a1", text: "Warm paper tones and generous margins." });
  await host.emitSse("turn_completed", { stopReason: "end_turn" });

  const autoRow = page.getByTestId("thread-item:t-auto-1");
  await expect(autoRow).toBeVisible();
  await expect(autoRow).toContainText("Explain Japandi spacing tokens");
  await expect(autoRow).toHaveAttribute("aria-current", "true");
  await expect(page.getByText("Warm paper tones and generous margins.")).toBeVisible();

  expect(pageErrors).toEqual([]);
  expect(consoleErrors).toEqual([]);

  // Graceful 404 fallback hides sidebar without an error banner
  host.setThreadsStatus(404);
  const threads404 = page.waitForResponse(
    (res) => res.url().includes("/api/threads") && res.status() === 404,
  );
  await page.reload();
  await threads404;
  await expect(page.getByTestId("provider-select")).toHaveValue("copilot");
  await expect(page.getByTestId("thread-sidebar")).toHaveCount(0);
  await expect(page.getByTestId("sidebar-toggle")).toHaveCount(0);
  await expect(page.getByTestId("status-banner")).toHaveCount(0);

  expect(pageErrors).toEqual([]);
  expect(consoleErrors.every((msg) => msg.includes("404 (Not Found)"))).toBe(true);
});

test("+ New chat and thread switching preserve distinct messages, ChatWindows, and auto-start a cold thread on send", async ({
  page,
}) => {
  const { pageErrors, consoleErrors } = attachErrorGuards(page);
  const now = new Date();
  const iso = (days: number) => new Date(now.getTime() - days * 86_400_000).toISOString();

  const host = await createThreadTestHost(page, {
    activeThreadId: "t-live",
    threads: [
      {
        id: "t-live",
        title: "Live thread with ChatWindow",
        providerId: "copilot",
        cwd: "/Users/shchattrath/Quixote",
        createdAt: iso(0),
        updatedAt: iso(0),
        preview: "Code preview",
        messageCount: 2,
      },
      {
        id: "t-cold",
        title: "Cold offline saved thread",
        providerId: "claude",
        cwd: "/Users/shchattrath/Quixote/backend",
        createdAt: iso(1),
        updatedAt: iso(1),
        preview: "Offline notes",
        messageCount: 2,
      },
    ],
    snapshots: {
      "t-live": {
        state: "Ready",
        reason: null,
        providerId: "copilot",
        cwd: "/Users/shchattrath/Quixote",
        sessionId: "sess-live",
        messages: [
          { id: "u-live", role: "user", text: "Show snippet window", timestamp: iso(0) },
          { id: "w-live", role: "window", text: "Snippet", timestamp: iso(0), windowId: "win-1" },
        ],
        windows: {
          "win-1": {
            id: "win-1",
            type: "code_preview",
            title: "threads.ts",
            status: "ready",
            payload: { language: "ts", code: "export const ok = true;" },
            version: 1,
            updatedAt: iso(0),
          },
        },
        pendingPermissions: [],
      },
      "t-cold": {
        state: "Offline",
        reason: null,
        providerId: "claude",
        cwd: "/Users/shchattrath/Quixote/backend",
        sessionId: null,
        messages: [
          { id: "u-cold", role: "user", text: "Saved prompt in backend", timestamp: iso(1) },
          { id: "a-cold", role: "assistant", text: "Saved offline reply remains readable.", timestamp: iso(1) },
        ],
        pendingPermissions: [],
      },
    },
  });

  await page.setViewportSize({ width: 1280, height: 800 });
  await page.goto("/");

  await expect(page.getByTestId("chat-window:win-1")).toBeVisible();
  await expect(page.getByTestId("thread-item:t-live")).toHaveAttribute("aria-current", "true");
  await expect(page.getByTestId("session-start")).toHaveCount(0);
  await expect(page.getByTestId("session-stop")).toHaveCount(0);

  // Switch to cold thread: full transcript, synced header, composer ready with no Resume CTA
  await page.getByTestId("thread-item:t-cold").click();
  await expect(page.getByText("Saved offline reply remains readable.")).toBeVisible();
  await expect(page.getByTestId("provider-select")).toHaveValue("claude");
  await expect(page.getByTestId("cwd-input")).toHaveValue("/Users/shchattrath/Quixote/backend");
  await expect(page.getByTestId("cold-thread-bar")).toHaveCount(0);
  await expect(page.getByTestId("cold-thread-resume")).toHaveCount(0);
  await expect(page.getByTestId("connection-status")).toHaveCount(0);
  await expect(page.getByLabel("Prompt")).toBeEnabled();
  await expect(page.getByLabel("Prompt")).toBeFocused();

  // Sending in the cold thread starts its session with the synced provider/cwd, then sends the prompt
  await page.getByLabel("Prompt").fill("Continue the offline review");
  await page.getByLabel("Prompt").press("Enter");
  await expect.poll(() => host.requests.startPayloads).toEqual([
    { providerId: "claude", cwd: "/Users/shchattrath/Quixote/backend", threadId: "t-cold" },
  ]);
  await expect.poll(() => host.requests.promptTexts).toEqual(["Continue the offline review"]);
  await expect(page.getByTestId("message-list").getByText("Continue the offline review", { exact: true })).toBeVisible();

  // Switch back to live thread: ChatWindow is preserved and cold transcript is replaced
  await page.getByTestId("thread-item:t-live").click();
  await expect(page.getByTestId("chat-window:win-1")).toBeVisible();
  await expect(page.getByText("Saved offline reply remains readable.")).toHaveCount(0);
  await expect(page.getByText("Continue the offline review")).toHaveCount(0);
  await expect(page.getByLabel("Prompt")).toBeFocused();

  // + New chat creates an empty offline thread, enables the composer, and focuses it
  await page.getByTestId("new-chat-btn").click();
  await expect(page.getByTestId("thread-item:t-created-3")).toHaveAttribute("aria-current", "true");
  await expect(page.getByTestId("chat-window:win-1")).toHaveCount(0);
  await expect(page.getByTestId("cold-thread-bar")).toHaveCount(0);
  await expect(page.getByLabel("Prompt")).toBeEnabled();
  await expect(page.getByLabel("Prompt")).toBeFocused();

  expect(pageErrors).toEqual([]);
  expect(consoleErrors).toEqual([]);
});

test("cold-start failure shows the error, restores the draft, and retries on the next Enter", async ({
  page,
}) => {
  const { pageErrors, consoleErrors } = attachErrorGuards(page);
  const now = new Date().toISOString();
  const failure = "Provider failed to start: copilot executable not found.";

  const host = await createThreadTestHost(page, {
    activeThreadId: "t-cold",
    threads: [
      {
        id: "t-cold",
        title: "Cold offline saved thread",
        providerId: "claude",
        cwd: "/Users/shchattrath/Quixote/backend",
        createdAt: now,
        updatedAt: now,
        messageCount: 1,
      },
    ],
    snapshots: {
      "t-cold": {
        state: "Offline",
        reason: null,
        providerId: "claude",
        cwd: "/Users/shchattrath/Quixote/backend",
        sessionId: null,
        messages: [
          { id: "a-cold", role: "assistant", text: "Saved offline reply remains readable.", timestamp: now },
        ],
        pendingPermissions: [],
      },
    },
  });

  let attempts = 0;
  await page.route("**/api/session/start", async (route) => {
    attempts += 1;
    if (attempts === 1) {
      host.snapshots["t-cold"] = {
        ...host.snapshots["t-cold"],
        state: "Error",
        reason: failure,
      };
      return route.fulfill({
        status: 400,
        contentType: "application/json",
        body: JSON.stringify({ error: failure }),
      });
    }
    return route.fallback();
  });

  await page.setViewportSize({ width: 1280, height: 800 });
  await page.goto("/");

  await expect(page.getByTestId("cold-thread-bar")).toHaveCount(0);
  await expect(page.getByTestId("connection-status")).toHaveCount(0);
  const composer = page.getByLabel("Prompt");
  await composer.fill("Check the token flow");
  await composer.press("Enter");

  // Startup failure surfaces the normal error banner, removes the optimistic bubble, restores the draft
  await expect(page.getByTestId("status-banner")).toContainText(failure);
  await expect(page.getByTestId("connection-status")).toHaveAttribute("data-state", "Error");
  await expect(page.getByTestId("message-list").getByText("Check the token flow", { exact: true })).toHaveCount(0);
  await expect(composer).toHaveValue("Check the token flow");
  expect(host.requests.promptTexts).toEqual([]);
  expect(attempts).toBe(1);

  // Pressing Enter again retries startup and sends once it succeeds
  await composer.press("Enter");
  await expect.poll(() => attempts).toBe(2);
  await expect.poll(() => host.requests.promptTexts).toEqual(["Check the token flow"]);
  await expect(page.getByTestId("status-banner")).toHaveCount(0);
  await expect(page.getByTestId("message-list").getByText("Check the token flow", { exact: true })).toBeVisible();

  expect(pageErrors).toEqual([]);
  expect(consoleErrors.every((msg) => msg.includes("400 (Bad Request)"))).toBe(true);
});

test("search filtering, empty search state, and Cmd/Ctrl+B & Cmd/Ctrl+K shortcuts", async ({
  page,
}) => {
  const { pageErrors, consoleErrors } = attachErrorGuards(page);
  const now = new Date().toISOString();

  await createThreadTestHost(page, {
    activeThreadId: "t-1",
    threads: [
      {
        id: "t-1",
        title: "Editorial CSS layout",
        providerId: "copilot",
        cwd: "/Users/shchattrath/Quixote",
        createdAt: now,
        updatedAt: now,
        preview: "Single line header",
        messageCount: 1,
      },
      {
        id: "t-2",
        title: "Backend session store",
        providerId: "claude",
        cwd: "/Users/shchattrath/Quixote/Host",
        createdAt: now,
        updatedAt: now,
        preview: "SQLite persistence",
        messageCount: 1,
      },
    ],
  });

  await page.setViewportSize({ width: 1280, height: 800 });
  await page.goto("/");

  const searchInput = page.getByRole("searchbox", { name: "Search conversations" });
  await searchInput.fill("SQLite");
  await expect(page.getByTestId("thread-item:t-2")).toBeVisible();
  await expect(page.getByTestId("thread-item:t-1")).toHaveCount(0);

  await searchInput.fill("nonexistent-xyz");
  const emptySearch = page.getByTestId("thread-search-empty");
  await expect(emptySearch).toBeVisible();
  await expect(emptySearch).toHaveAttribute("role", "status");
  await expect(emptySearch).toContainText("No matching threads");

  await page.getByTestId("thread-search-clear").click();
  await expect(searchInput).toHaveValue("");
  await expect(searchInput).toBeFocused();
  await expect(page.getByTestId("thread-item:t-1")).toBeVisible();

  // Cmd/Ctrl+B collapses sidebar, restores focus to toggle, and sets tabIndex=-1 on rail controls
  await page.keyboard.press("ControlOrMeta+b");
  const sidebar = page.getByTestId("thread-sidebar");
  await expect(sidebar).toHaveAttribute("aria-hidden", "true");
  await expect(sidebar).toBeHidden();
  await expect(page.getByTestId("sidebar-toggle")).toHaveAttribute("aria-expanded", "false");
  await expect(page.getByTestId("sidebar-toggle")).toBeFocused();
  await expect(page.getByTestId("new-chat-btn")).toHaveAttribute("tabindex", "-1");
  await expect(page.getByTestId("thread-search-input")).toHaveAttribute("tabindex", "-1");
  await expect(page.getByTestId("thread-item:t-1")).toHaveAttribute("tabindex", "-1");
  await expect(searchInput).toHaveCount(0);

  // Cmd/Ctrl+K re-opens sidebar and focuses search input
  await page.keyboard.press("ControlOrMeta+k");
  await expect(sidebar).toHaveAttribute("aria-hidden", "false");
  await expect(searchInput).toBeFocused();

  expect(pageErrors).toEqual([]);
  expect(consoleErrors).toEqual([]);
});

test("inline rename (Enter, Escape, blur, whitespace guard) and safe delete (cancel, non-active, active)", async ({
  page,
}) => {
  const { pageErrors, consoleErrors } = attachErrorGuards(page);
  const now = new Date().toISOString();

  const host = await createThreadTestHost(page, {
    activeThreadId: "t-a",
    threads: [
      { id: "t-a", title: "Alpha thread", providerId: "copilot", cwd: ".", createdAt: now, updatedAt: now, messageCount: 1 },
      { id: "t-b", title: "Beta thread", providerId: "claude", cwd: ".", createdAt: now, updatedAt: now, messageCount: 1 },
      { id: "t-c", title: "Gamma thread", providerId: "gemini", cwd: ".", createdAt: now, updatedAt: now, messageCount: 1 },
    ],
    snapshots: {
      "t-a": { state: "Ready", reason: null, providerId: "copilot", cwd: ".", sessionId: "sa", messages: [{ id: "m-a", role: "assistant", text: "Alpha reply", timestamp: now }], pendingPermissions: [] },
      "t-b": { state: "Ready", reason: null, providerId: "claude", cwd: ".", sessionId: "sb", messages: [{ id: "m-b", role: "assistant", text: "Beta reply", timestamp: now }], pendingPermissions: [] },
      "t-c": { state: "Ready", reason: null, providerId: "gemini", cwd: ".", sessionId: "sc", messages: [{ id: "m-c", role: "assistant", text: "Gamma reply", timestamp: now }], pendingPermissions: [] },
    },
  });

  await page.setViewportSize({ width: 1280, height: 800 });
  await page.goto("/");

  // Escape cancels rename without PATCH and returns focus to Rename button
  await page.getByRole("button", { name: "Rename Alpha thread" }).click();
  const renameInputA = page.getByTestId("thread-rename-input:t-a");
  await renameInputA.fill("Cancelled edit");
  await page.keyboard.press("Escape");
  await expect(renameInputA).toHaveCount(0);
  expect(host.requests.patchCount).toBe(0);
  await expect(page.getByRole("button", { name: "Rename Alpha thread" })).toBeFocused();

  // Whitespace-only Enter shows inline validation hint and sends 0 PATCHes
  await page.getByRole("button", { name: "Rename Alpha thread" }).click();
  await renameInputA.fill("   ");
  await page.keyboard.press("Enter");
  await expect(renameInputA).toHaveAttribute("aria-invalid", "true");
  await expect(page.getByText("Title cannot be empty")).toBeVisible();
  expect(host.requests.patchCount).toBe(0);

  // Valid Enter commits rename and restores focus to Rename button
  await renameInputA.fill("Alpha renamed");
  await page.keyboard.press("Enter");
  await expect(page.getByTestId("thread-item:t-a")).toContainText("Alpha renamed");
  expect(host.requests.patchCount).toBe(1);
  await expect(page.getByRole("button", { name: "Rename Alpha renamed" })).toBeFocused();

  // Blur commits rename on non-active row
  await page.getByTestId("thread-item:t-b").hover();
  await page.getByRole("button", { name: "Rename Beta thread" }).click();
  const renameInputB = page.getByTestId("thread-rename-input:t-b");
  await renameInputB.fill("Beta blurred");
  await renameInputB.blur();
  await expect(page.getByTestId("thread-item:t-b")).toContainText("Beta blurred");
  expect(host.requests.patchCount).toBe(2);

  // Safe delete: Cancel is focused first; Escape returns focus to Delete button
  await page.getByTestId("thread-item:t-c").hover();
  await page.getByRole("button", { name: "Delete Gamma thread" }).click();
  await expect(page.getByTestId("thread-delete-cancel:t-c")).toBeFocused();
  await page.keyboard.press("Escape");
  await expect(page.getByTestId("thread-delete-confirm-row:t-c")).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Delete Gamma thread" })).toBeFocused();
  expect(host.requests.deleteCount).toBe(0);

  // Confirm delete of non-active thread moves focus to New chat (not body)
  await page.getByRole("button", { name: "Delete Gamma thread" }).click();
  await page.getByTestId("thread-delete-confirm:t-c").click();
  await expect(page.getByTestId("thread-item:t-c")).toHaveCount(0);
  await expect(page.getByTestId("new-chat-btn")).toBeFocused();
  expect(host.requests.deleteCount).toBe(1);

  // Confirm delete of active thread transitions cleanly to next active thread (t-b)
  await page.getByRole("button", { name: "Delete Alpha renamed" }).click();
  await page.getByTestId("thread-delete-confirm:t-a").click();
  await expect(page.getByTestId("thread-item:t-a")).toHaveCount(0);
  await expect(page.getByTestId("thread-item:t-b")).toHaveAttribute("aria-current", "true");
  await expect(page.getByText("Beta reply")).toBeVisible();

  expect(pageErrors).toEqual([]);
  expect(consoleErrors).toEqual([]);
});

test("rapid thread-switch race ignores held Thread A response after Thread B is selected", async ({
  page,
}) => {
  const { pageErrors, consoleErrors } = attachErrorGuards(page);
  const now = new Date().toISOString();
  const heldSelect = Promise.withResolvers<Route>();

  const host = await createThreadTestHost(page, {
    activeThreadId: "t-init",
    threads: [
      { id: "t-init", title: "Initial thread", providerId: "copilot", cwd: ".", createdAt: now, updatedAt: now, messageCount: 1 },
      { id: "t-a", title: "Slow Thread A", providerId: "copilot", cwd: ".", createdAt: now, updatedAt: now, messageCount: 1 },
      { id: "t-b", title: "Fast Thread B", providerId: "claude", cwd: ".", createdAt: now, updatedAt: now, messageCount: 1 },
    ],
    snapshots: {
      "t-init": { state: "Ready", reason: null, providerId: "copilot", cwd: ".", sessionId: "s0", messages: [{ id: "m0", role: "assistant", text: "Initial reply", timestamp: now }], pendingPermissions: [] },
      "t-a": { state: "Ready", reason: null, providerId: "copilot", cwd: ".", sessionId: "sa", messages: [{ id: "ma", role: "assistant", text: "Stale Thread A reply", timestamp: now }], pendingPermissions: [] },
      "t-b": { state: "Ready", reason: null, providerId: "claude", cwd: ".", sessionId: "sb", messages: [{ id: "mb", role: "assistant", text: "Authoritative Thread B reply", timestamp: now }], pendingPermissions: [] },
    },
    onSelect: async (id, route) => {
      if (id === "t-a") {
        heldSelect.resolve(route);
        return true;
      }
      return false;
    },
  });

  await page.setViewportSize({ width: 1280, height: 800 });
  await page.goto("/");

  // Click Thread A (held) then immediately click Thread B
  await page.getByTestId("thread-item:t-a").click();
  const heldRoute = await heldSelect.promise;
  await expect(page.getByTestId("thread-item:t-a")).toHaveAttribute("aria-busy", "true");
  await expect(page.getByLabel("Prompt")).toHaveAttribute("placeholder", "Switching thread…");

  await page.getByTestId("thread-item:t-b").click();
  await expect(page.getByText("Authoritative Thread B reply")).toBeVisible();
  await expect(page.getByTestId("thread-item:t-b")).toHaveAttribute("aria-current", "true");

  // Release slow Thread A response, yield frames for React commit, and verify Thread B stays displayed
  await heldRoute.fulfill({
    contentType: "application/json",
    body: JSON.stringify({ activeThreadId: "t-a", snapshot: host.snapshots["t-a"] }),
  });
  await (await heldRoute.request().response())!.finished();
  await page.evaluate(
    () => new Promise<void>((resolve) => requestAnimationFrame(() => requestAnimationFrame(() => resolve()))),
  );

  await expect(page.getByText("Authoritative Thread B reply")).toBeVisible();
  await expect(page.getByText("Stale Thread A reply")).toHaveCount(0);
  await expect(page.getByTestId("thread-item:t-b")).toHaveAttribute("aria-current", "true");
  await expect(page.getByTestId("thread-item:t-a")).not.toHaveAttribute("aria-busy", "true");

  expect(pageErrors).toEqual([]);
  expect(consoleErrors).toEqual([]);
});

test("420px narrow drawer, Escape ordering, strict single-line topbar, Settings gear clearance, and Light/Dark themes", async ({
  page,
}) => {
  const { pageErrors, consoleErrors } = attachErrorGuards(page);
  const now = new Date();
  const todayStart = new Date(now.getFullYear(), now.getMonth(), now.getDate()).getTime();
  const isoToday = (idx: number) => new Date(todayStart + (12 - idx) * 60_000).toISOString();

  await createThreadTestHost(page, {
    activeThreadId: "t-1",
    threads: Array.from({ length: 12 }, (_, idx) => ({
      id: `t-${idx + 1}`,
      title: `Conversation thread #${idx + 1} with long title for ellipsis check`,
      providerId: idx % 2 === 0 ? "copilot" : "claude",
      cwd: "/Users/shchattrath/Quixote",
      createdAt: isoToday(idx),
      updatedAt: isoToday(idx),
      messageCount: 2,
    })),
    snapshots: {
      "t-1": {
        state: "Offline",
        reason: null,
        providerId: "copilot",
        cwd: "/Users/shchattrath/Quixote",
        sessionId: null,
        messages: [
          { id: "u1", role: "user", text: "Check responsive drawer & Light/Dark layout", timestamp: isoToday(0) },
          { id: "a1", role: "assistant", text: "All layout invariants hold across desktop and 420px.", timestamp: isoToday(0) },
        ],
        pendingPermissions: [],
      },
    },
  });

  // Desktop Light & Dark layout + Settings gear clearance
  await page.setViewportSize({ width: 1280, height: 800 });
  await page.goto("/");
  await expect(page.getByTestId("cold-thread-bar")).toHaveCount(0);
  await expect(page.getByLabel("Prompt")).toBeEnabled();

  for (const theme of ["light", "dark"] as const) {
    if (theme === "dark") {
      await page.getByTestId("settings-button").click();
      await page.getByTestId("theme-toggle").click();
      await page.keyboard.press("Escape");
    } else {
      await page.evaluate(() => {
        document.documentElement.dataset.theme = "light";
      });
    }
    await expect(page.locator("html")).toHaveAttribute("data-theme", theme);

    const overflow = await page.evaluate(() => ({
      docX: document.documentElement.scrollWidth > document.documentElement.clientWidth,
      docY: document.documentElement.scrollHeight > document.documentElement.clientHeight,
    }));
    expect(overflow).toEqual({ docX: false, docY: false });

    const listBottom = await page.locator(".thread-list").evaluate((el) => {
      el.scrollTop = el.scrollHeight;
      return el.scrollWidth <= el.clientWidth;
    });
    expect(listBottom).toBe(true);

    const lastRowBox = await page.getByTestId("thread-item:t-12").boundingBox();
    const gearBox = await page.getByTestId("settings-button").boundingBox();
    expect(lastRowBox!.y + lastRowBox!.height).toBeLessThanOrEqual(gearBox!.y + 0.5);

    await page.locator(".thread-list").evaluate((el) => {
      el.scrollTop = 0;
    });
    if (PROOF_DIR) {
      await page.screenshot({
        path: path.join(PROOF_DIR, `threads-desktop-${theme}.png`),
        animations: "disabled",
      });
    }
  }

  // Narrow 420x800: starts collapsed, single-line header + gear clearance
  await page.setViewportSize({ width: 420, height: 800 });
  const sidebar = page.getByTestId("thread-sidebar");
  await expect(sidebar).toHaveAttribute("aria-hidden", "true");

  const headerCheck = await page.evaluate(() => {
    const header = document.querySelector("header.overlay-topbar")!;
    const controls = [
      header.querySelector("[data-testid='sidebar-toggle']")!,
      header.querySelector("strong")!,
      header.querySelector("[data-testid='provider-select']")!,
      header.querySelector("[data-testid='cwd-input']")!,
    ];
    const boxes = controls.map((el) => el.getBoundingClientRect());
    const centers = boxes.map((b) => b.top + b.height / 2);
    return {
      overflowX: document.documentElement.scrollWidth > document.documentElement.clientWidth,
      headerHeight: header.getBoundingClientRect().height,
      maxSpread: Math.max(...centers) - Math.min(...centers),
      maxRight: Math.max(...boxes.map((b) => b.right)),
    };
  });
  expect(headerCheck.overflowX).toBe(false);
  expect(headerCheck.headerHeight).toBeLessThan(76);
  expect(headerCheck.maxSpread).toBeLessThan(4);
  expect(headerCheck.maxRight).toBeLessThanOrEqual(420.5);

  // Settings gear clears the composer-card when collapsed at 420px
  const gearNarrow = await page.getByTestId("settings-button").boundingBox();
  const composerNarrow = await page.locator(".composer-card").boundingBox();
  expect(gearNarrow!.x + gearNarrow!.width).toBeLessThanOrEqual(composerNarrow!.x + 0.5);

  // Open narrow drawer: modal dialog + focus trap + Escape ordering
  await page.getByTestId("sidebar-toggle").click();
  await expect(sidebar).toHaveAttribute("role", "dialog");
  await expect(sidebar).toHaveAttribute("aria-modal", "true");
  await expect(sidebar).toHaveAttribute("aria-hidden", "false");
  await expect(page.getByTestId("new-chat-btn")).toBeFocused();

  // Shift+Tab wraps focus to last focusable element inside drawer; Tab wraps back to New chat
  await page.keyboard.press("Shift+Tab");
  await expect(page.getByTestId("thread-delete-btn:t-12")).toBeFocused();
  await page.keyboard.press("Tab");
  await expect(page.getByTestId("new-chat-btn")).toBeFocused();

  if (PROOF_DIR) {
    await page.evaluate(() => {
      document.documentElement.dataset.theme = "light";
    });
    await page.screenshot({
      path: path.join(PROOF_DIR, "threads-narrow-light.png"),
      animations: "disabled",
    });
    await page.evaluate(() => {
      document.documentElement.dataset.theme = "dark";
    });
    await page.screenshot({
      path: path.join(PROOF_DIR, "threads-narrow-dark.png"),
      animations: "disabled",
    });
  }

  // First Escape clears non-empty search WITHOUT closing drawer; second Escape closes drawer
  const searchInput = page.getByRole("searchbox", { name: "Search conversations" });
  await searchInput.fill("thread");
  await page.keyboard.press("Escape");
  await expect(searchInput).toHaveValue("");
  await expect(sidebar).toHaveAttribute("aria-hidden", "false");

  await page.keyboard.press("Escape");
  await expect(sidebar).toHaveAttribute("aria-hidden", "true");
  await expect(page.getByTestId("thread-sidebar-backdrop")).toHaveCount(0);
  await expect(page.getByTestId("sidebar-toggle")).toBeFocused();

  // Re-open and close via exposed backdrop strip at x=350
  await page.getByTestId("sidebar-toggle").click();
  await expect(page.getByTestId("thread-sidebar-backdrop")).toBeVisible();
  await page.getByTestId("thread-sidebar-backdrop").click({ position: { x: 350, y: 200 } });
  await expect(sidebar).toHaveAttribute("aria-hidden", "true");

  expect(pageErrors).toEqual([]);
  expect(consoleErrors).toEqual([]);
});

test("multiple threads run concurrently: switch while working, stream independently, and return to chat", async ({
  page,
}) => {
  const { pageErrors, consoleErrors } = attachErrorGuards(page);
  const now = new Date().toISOString();

  const host = await createThreadTestHost(page, {
    activeThreadId: "t-a",
    threads: [
      {
        id: "t-a",
        title: "Thread A",
        providerId: "copilot",
        cwd: "/Users/shchattrath/Quixote",
        createdAt: now,
        updatedAt: now,
        messageCount: 0,
      },
      {
        id: "t-b",
        title: "Thread B",
        providerId: "claude",
        cwd: "/Users/shchattrath/Quixote/backend",
        createdAt: now,
        updatedAt: now,
        messageCount: 0,
      },
    ],
    snapshots: {
      "t-a": {
        state: "Offline",
        reason: null,
        providerId: "copilot",
        cwd: "/Users/shchattrath/Quixote",
        sessionId: null,
        messages: [],
        pendingPermissions: [],
        activeThreadId: "t-a",
      },
      "t-b": {
        state: "Offline",
        reason: null,
        providerId: "claude",
        cwd: "/Users/shchattrath/Quixote/backend",
        sessionId: null,
        messages: [],
        pendingPermissions: [],
        activeThreadId: "t-b",
      },
    },
  });

  await page.setViewportSize({ width: 1280, height: 800 });
  await page.goto("/");

  // Start Thread A by sending a message
  const composer = page.getByLabel("Prompt");
  await composer.fill("Hello from A");
  await composer.press("Enter");
  await expect.poll(() => host.requests.promptTexts.length).toBe(1);
  await expect(page.getByTestId("thread-running:t-a")).toBeVisible();

  // Switch to Thread B while Thread A is running and start Thread B
  await page.getByTestId("thread-item:t-b").click();
  await expect(page.getByTestId("thread-item:t-b")).toHaveAttribute("aria-current", "true");
  await composer.fill("Hello from B");
  await composer.press("Enter");
  await expect.poll(() => host.requests.promptTexts.length).toBe(2);

  // Both threads show running indicators in the sidebar
  await expect(page.getByTestId("thread-running:t-a")).toBeVisible();
  await expect(page.getByTestId("thread-running:t-b")).toBeVisible();

  // Background chunk for Thread A does not leak into Thread B
  host.snapshots["t-a"] = {
    ...host.snapshots["t-a"],
    messages: [
      { id: "u-a-1", role: "user", text: "Hello from A", timestamp: now },
      { id: "a-msg-1", role: "assistant", text: "Reply for A.", timestamp: now },
    ],
  };
  await host.emitSse("text_chunk", { threadId: "t-a", seq: 1, messageId: "a-msg-1", text: "Reply for A." });
  await host.emitSse("text_chunk", { threadId: "t-b", seq: 1, messageId: "b-msg-1", text: "Reply for B." });
  await expect(page.getByText("Reply for B.")).toBeVisible();
  await expect(page.getByText("Reply for A.")).toHaveCount(0);

  // Switch back to Thread A: its streamed reply is preserved and we can chat immediately without restarting
  await page.getByTestId("thread-item:t-a").click();
  await expect(page.getByText("Reply for A.")).toBeVisible();
  await expect(page.getByText("Reply for B.")).toHaveCount(0);

  await composer.fill("Follow-up in A");
  await composer.press("Enter");
  await expect.poll(() => host.requests.promptTexts).toEqual([
    "Hello from A",
    "Hello from B",
    "Follow-up in A",
  ]);
  // Thread A did not have to restart
  expect(host.requests.startPayloads.length).toBe(2);

  expect(pageErrors).toEqual([]);
  expect(consoleErrors).toEqual([]);
});

test("borderless question window renders inline without card header and submits chosen option", async ({
  page,
}) => {
  const { pageErrors, consoleErrors } = attachErrorGuards(page);
  const now = new Date().toISOString();

  const host = await createThreadTestHost(page, {
    activeThreadId: "t-q",
    threads: [
      {
        id: "t-q",
        title: "Planning chat",
        providerId: "copilot",
        cwd: "/Users/shchattrath/Quixote",
        createdAt: now,
        updatedAt: now,
        messageCount: 1,
      },
    ],
    snapshots: {
      "t-q": {
        state: "Ready",
        reason: null,
        providerId: "copilot",
        cwd: "/Users/shchattrath/Quixote",
        sessionId: "sess-q",
        messages: [
          { id: "win-msg-q1", role: "window", text: "Pick DB", timestamp: now, windowId: "q1" },
        ],
        pendingPermissions: [],
        activeThreadId: "t-q",
        windows: {
          q1: {
            id: "q1",
            type: "question",
            title: "Pick DB",
            status: "ready",
            version: 1,
            updatedAt: now,
            payload: {
              prompt: "Which database should we use?",
              options: [
                { id: "sqlite", label: "SQLite", description: "Zero-config local file" },
                { id: "postgres", label: "PostgreSQL", description: "Full server" },
              ],
            },
          },
        },
      },
    },
  });

  let answeredPayload: unknown = null;
  await page.route("**/api/windows/q1/answer", async (route) => {
    const body = route.request().postDataJSON() as { answer: unknown };
    answeredPayload = body.answer;
    const win = host.snapshots["t-q"].windows!.q1;
    const updated = {
      ...win,
      version: win.version + 1,
      payload: { ...win.payload, answer: body.answer },
    };
    host.snapshots["t-q"].windows!.q1 = updated;
    await route.fulfill({ contentType: "application/json", body: JSON.stringify(updated) });
  });

  await page.setViewportSize({ width: 1280, height: 800 });
  await page.goto("/");

  const qWin = page.getByTestId("chat-window:q1");
  await expect(qWin).toBeVisible();
  await expect(qWin).toHaveAttribute("data-window-type", "question");
  // Borderless: no card header chrome
  await expect(qWin.locator(".chat-window-head")).toHaveCount(0);
  await expect(qWin.getByText("Which database should we use?")).toBeVisible();

  // Clicking an option persists the answer and sends it as a prompt
  await page.getByTestId("question-option:q1:sqlite").click();
  await expect.poll(() => answeredPayload).toBe("SQLite");
  await expect.poll(() => host.requests.promptTexts).toEqual(["SQLite"]);
  await expect(page.getByTestId("question-option:q1:sqlite")).toHaveAttribute("aria-pressed", "true");
  await expect(page.getByTestId("question-option:q1:sqlite")).toBeDisabled();

  expect(pageErrors).toEqual([]);
  expect(consoleErrors).toEqual([]);
});
