import path from "node:path";
import { expect, test } from "@playwright/test";

const PROOF_DIR = process.env.QUIXOTE_PROOF_DIR || "";
const HUGE_HEREDOC = `cat << 'EOF' > /tmp/castle.html\n${"<div>castle-wall-segment-0123456789</div>\n".repeat(260)}EOF`;

test("10 KB permission command stays compact & scrollable with crisp 1-line banner", async ({
  page,
}) => {
  await page.route("**/api/health", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        status: "ok",
        providers: [{ id: "copilot", displayName: "Copilot" }],
      }),
    }),
  );

  await page.route("**/api/session", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        state: "WaitingPermission",
        reason: `Waiting for permission: ${HUGE_HEREDOC}`,
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-perm",
        messages: [
          {
            id: "u1",
            role: "user",
            text: "Create a 3D castle html file",
            timestamp: "2026-12-25T11:47:00.000Z",
          },
        ],
        pendingPermissions: [
          {
            requestId: "perm-huge",
            title: `Run shell command: ${HUGE_HEREDOC.slice(0, 400)}`,
            detail: HUGE_HEREDOC,
            options: [{ optionId: "allow_once", name: "Allow once", kind: "allow_once" }],
          },
        ],
      }),
    }),
  );

  await page.route("**/api/events", (route) =>
    route.fulfill({
      status: 200,
      headers: { "content-type": "text/event-stream", "cache-control": "no-cache" },
      body: ": connected\n\n",
    }),
  );

  await page.goto("/");

  const banner = page.getByTestId("status-banner");
  await expect(banner).toBeVisible();
  await expect(banner).toContainText("Permission needed");
  await expect(banner).not.toContainText("castle-wall-segment");

  const bannerBox = await banner.boundingBox();
  expect(bannerBox).not.toBeNull();
  expect(bannerBox!.height).toBeLessThanOrEqual(64);

  const permDetail = page.locator(".perm-detail");
  await expect(permDetail).toBeVisible();
  const detailBox = await permDetail.boundingBox();
  expect(detailBox).not.toBeNull();
  expect(detailBox!.height).toBeLessThanOrEqual(180);

  const isScrollable = await permDetail.evaluate(
    (el) => el.scrollHeight > el.clientHeight && getComputedStyle(el).overflowY === "auto",
  );
  expect(isScrollable).toBe(true);

  if (PROOF_DIR) {
    await page.evaluate(() => {
      document.documentElement.dataset.theme = "light";
    });
    await page.screenshot({ path: path.join(PROOF_DIR, "permission-compact-light.png") });
    await page.evaluate(() => {
      document.documentElement.dataset.theme = "dark";
    });
    await page.screenshot({ path: path.join(PROOF_DIR, "permission-compact-dark.png") });
  }
});

test("Activity Stack collapses/expands and shows live Thinking timer while Working", async ({
  page,
}) => {
  await page.route("**/api/health", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        status: "ok",
        providers: [{ id: "copilot", displayName: "Copilot" }],
      }),
    }),
  );

  await page.route("**/api/session", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        state: "Working",
        reason: null,
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-stack",
        messages: [
          {
            id: "u1",
            role: "user",
            text: "Build a 3D castle",
            timestamp: "2026-12-25T11:47:00.000Z",
          },
          {
            id: "t1",
            role: "thought",
            text: "Planning the castle geometry and projection",
            timestamp: "2026-12-25T11:47:02.000Z",
          },
          {
            id: "tool1",
            role: "tool",
            text: "Creating /Users/shchattrath/.copilot/session-state/abc/files/castle.html",
            timestamp: "2026-12-25T11:47:04.000Z",
            toolCallId: "tc-1",
            toolKind: "edit",
            toolStatus: "completed",
          },
          {
            id: "info1",
            role: "assistant",
            text: "Info: /Users/shchattrath/.copilot/session-state/abc/files/castle.html",
            timestamp: "2026-12-25T11:47:05.000Z",
          },
          {
            id: "tool2",
            role: "tool",
            text: 'qx win html --id castle --title "3D Castle" --file castle.html',
            timestamp: "2026-12-25T11:47:06.000Z",
            toolCallId: "tc-2",
            toolKind: "execute",
            toolStatus: "completed",
          },
          {
            id: "a1",
            role: "assistant",
            text: "Here is your 3D castle.",
            timestamp: "2026-12-25T11:47:08.000Z",
          },
          {
            id: "u2",
            role: "user",
            text: "Now add a moat",
            timestamp: "2026-12-25T11:48:00.000Z",
          },
        ],
        pendingPermissions: [],
      }),
    }),
  );

  await page.route("**/api/events", (route) =>
    route.fulfill({
      status: 200,
      headers: { "content-type": "text/event-stream", "cache-control": "no-cache" },
      body: ": connected\n\n",
    }),
  );

  await page.goto("/");

  // First turn's 4 activity items are grouped into one collapsed ActivityStack
  const stack = page.getByTestId("activity-stack:t1");
  await expect(stack).toBeVisible();
  const toggle = stack.locator("button.activity-stack-toggle");
  await expect(toggle).toHaveAttribute("aria-expanded", "false");
  await expect(toggle).toContainText("4 steps");
  await expect(toggle).toContainText("qx win html");

  // Expand to inspect all 4 steps
  await toggle.click();
  await expect(toggle).toHaveAttribute("aria-expanded", "true");
  await expect(stack.locator("ol.activity-stack-list li")).toHaveCount(4);
  await expect(stack).toContainText("castle.html");

  // Final assistant reply stays standalone outside the stack
  await expect(page.getByTestId("message:assistant:a1")).toContainText("Here is your 3D castle.");

  // Second turn is Working with no thought/tool chunks yet -> live "Thinking… Xs" bar
  const liveThinking = page.getByTestId("activity-stack:thinking-live");
  await expect(liveThinking).toBeVisible();
  await expect(liveThinking).toContainText(/Thinking… \d+s/);

  if (PROOF_DIR) {
    await page.evaluate(() => {
      document.documentElement.dataset.theme = "light";
    });
    await page.screenshot({ path: path.join(PROOF_DIR, "activity-stack-light.png") });
    await page.evaluate(() => {
      document.documentElement.dataset.theme = "dark";
    });
    await page.screenshot({ path: path.join(PROOF_DIR, "activity-stack-dark.png") });
  }
});

test("Composer stays enabled and interrupts via POST /api/session/prompt while Working or Stalled", async ({
  page,
}) => {
  const sentPrompts: string[] = [];
  let currentState: "Working" | "Stalled" | "Offline" = "Working";

  await page.route("**/api/health", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        status: "ok",
        providers: [{ id: "copilot", displayName: "Copilot" }],
      }),
    }),
  );

  await page.route("**/api/session", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        state: currentState,
        reason: currentState === "Stalled" ? "No output for 45s" : null,
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-interrupt",
        messages: [
          {
            id: "u1",
            role: "user",
            text: "First long task",
            timestamp: "2026-12-25T11:47:00.000Z",
          },
        ],
        pendingPermissions: [],
      }),
    }),
  );

  await page.route("**/api/session/prompt", async (route) => {
    const body = route.request().postDataJSON() as { text: string };
    sentPrompts.push(body.text);
    await route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({ ok: true }),
    });
  });

  await page.route("**/api/events", (route) =>
    route.fulfill({
      status: 200,
      headers: { "content-type": "text/event-stream", "cache-control": "no-cache" },
      body: ": connected\n\n",
    }),
  );

  await page.goto("/");

  const input = page.getByTestId("chat-input");
  const sendBtn = page.getByTestId("chat-send");
  const cancelBtn = page.getByTestId("chat-cancel");

  // Enabled while Working
  await expect(input).toBeEnabled();
  await expect(cancelBtn).toBeVisible();
  await input.fill("Interrupt while working");
  await expect(sendBtn).toBeEnabled();
  await sendBtn.click();
  await expect.poll(() => sentPrompts).toEqual(["Interrupt while working"]);

  // Enabled while Stalled
  currentState = "Stalled";
  await page.reload();
  await expect(input).toBeEnabled();
  await input.fill("Interrupt while stalled");
  await expect(sendBtn).toBeEnabled();
  await sendBtn.click();
  await expect.poll(() => sentPrompts).toEqual([
    "Interrupt while working",
    "Interrupt while stalled",
  ]);

  // Disabled when Offline
  currentState = "Offline";
  await page.reload();
  await expect(input).toBeDisabled();
  await expect(sendBtn).toBeDisabled();
});

test("late GET /api/session from cancelled turn A does not erase turn B or its permission card", async ({
  page,
}) => {
  let holdNextSession = false;
  let heldSessionRequested = false;
  let releaseStaleSession!: () => void;
  const staleSessionReleased = new Promise<void>((resolve) => {
    releaseStaleSession = resolve;
  });
  let answeredPermission: { requestId: string; optionId: string | null } | null = null;

  await page.addInitScript(() => {
    const listeners: Record<string, Array<(e: MessageEvent) => void>> = {};
    class FakeEventSource {
      onopen: (() => void) | null = null;
      onerror: (() => void) | null = null;
      constructor() {
        (window as unknown as { __emitSse: (type: string, data: unknown) => void }).__emitSse = (
          type,
          data,
        ) => {
          for (const fn of listeners[type] ?? []) {
            fn({ data: JSON.stringify(data) } as MessageEvent);
          }
        };
        setTimeout(() => this.onopen?.(), 0);
      }
      addEventListener(type: string, fn: (e: MessageEvent) => void) {
        listeners[type] = listeners[type] ?? [];
        listeners[type].push(fn);
      }
      close() {}
    }
    (window as unknown as { EventSource: typeof FakeEventSource }).EventSource = FakeEventSource;
  });

  await page.route("**/api/health", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        status: "ok",
        providers: [{ id: "copilot", displayName: "Copilot" }],
      }),
    }),
  );

  await page.route("**/api/session", async (route) => {
    if (!holdNextSession) {
      await route.fulfill({
        contentType: "application/json",
        body: JSON.stringify({
          state: "Working",
          reason: null,
          providerId: "copilot",
          cwd: ".",
          sessionId: "sess-race",
          messages: [
            { id: "u-a", role: "user", text: "Turn A", timestamp: "2026-12-25T11:47:00.000Z" },
          ],
          pendingPermissions: [],
        }),
      });
      return;
    }
    // Hold the stale GET /api/session triggered by A's turn_completed
    heldSessionRequested = true;
    await staleSessionReleased;
    await route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        state: "Ready",
        reason: null,
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-race",
        messages: [
          { id: "u-a", role: "user", text: "Turn A", timestamp: "2026-12-25T11:47:00.000Z" },
        ],
        pendingPermissions: [],
      }),
    });
  });

  await page.route("**/api/session/prompt", (route) =>
    route.fulfill({ contentType: "application/json", body: JSON.stringify({ ok: true }) }),
  );

  await page.route("**/api/session/permissions/*", async (route) => {
    const requestId = route.request().url().split("/").pop() ?? "";
    const body = route.request().postDataJSON() as { optionId: string | null };
    answeredPermission = { requestId, optionId: body.optionId };
    await route.fulfill({ contentType: "application/json", body: JSON.stringify({ resolved: true }) });
  });

  await page.goto("/");
  await expect(page.getByTestId("connection-status")).toHaveAttribute("data-state", "Working");

  // Send B while A is working
  await page.getByTestId("chat-input").fill("Turn B");
  await page.getByTestId("chat-send").click();
  await expect(page.getByTestId("message-list")).toContainText("Turn B");

  // Emit turn_completed for A (starts held GET /api/session), then Working + permission_requested for B
  holdNextSession = true;
  await page.evaluate(() => {
    const emit = (window as unknown as { __emitSse: (t: string, d: unknown) => void }).__emitSse;
    emit("turn_completed", { stopReason: "cancelled" });
  });
  await expect.poll(() => heldSessionRequested).toBe(true);

  await page.evaluate(() => {
    const emit = (window as unknown as { __emitSse: (t: string, d: unknown) => void }).__emitSse;
    emit("state", { state: "Working", reason: null });
    emit("permission_requested", {
      requestId: "perm-b",
      title: "Allow Turn B command",
      detail: "echo turn-b",
      options: [{ optionId: "allow_once", name: "Allow once", kind: "allow_once" }],
    });
  });

  const permCard = page.getByTestId("permission-card:perm-b");
  await expect(permCard).toBeVisible();

  // Release A's stale Ready snapshot — must NOT wipe Turn B or perm-b
  releaseStaleSession();
  await page.waitForTimeout(100);

  await expect(page.getByTestId("message-list")).toContainText("Turn B");
  await expect(permCard).toBeVisible();
  await expect(page.getByTestId("connection-status")).toHaveAttribute(
    "data-state",
    "WaitingPermission",
  );

  // User can still answer B's permission
  await page.getByTestId("permission-option:perm-b:allow_once").click();
  await expect.poll(() => answeredPermission).toEqual({
    requestId: "perm-b",
    optionId: "allow_once",
  });
});

test("expanded Activity Stack shows full multi-line plan steps and marks interrupted prior tools", async ({
  page,
}) => {
  await page.route("**/api/health", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        status: "ok",
        providers: [{ id: "copilot", displayName: "Copilot" }],
      }),
    }),
  );

  await page.route("**/api/session", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        state: "Ready",
        reason: null,
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-multiline-interrupted",
        messages: [
          { id: "u1", role: "user", text: "First task", timestamp: "2026-12-25T11:47:00.000Z" },
          {
            id: "t1",
            role: "thought",
            text: "- [completed] Read file\n- [in_progress] Review edits",
            timestamp: "2026-12-25T11:47:01.000Z",
          },
          {
            id: "tool-pending",
            role: "tool",
            text: "npm test",
            timestamp: "2026-12-25T11:47:02.000Z",
            toolCallId: "tc-pending",
            toolKind: "execute",
            toolStatus: "pending",
          },
          {
            id: "u2",
            role: "user",
            text: "Replacement task",
            timestamp: "2026-12-25T11:48:00.000Z",
          },
          {
            id: "a2",
            role: "assistant",
            text: "Replacement done.",
            timestamp: "2026-12-25T11:48:05.000Z",
          },
        ],
        pendingPermissions: [],
      }),
    }),
  );

  await page.route("**/api/events", (route) =>
    route.fulfill({
      status: 200,
      headers: { "content-type": "text/event-stream", "cache-control": "no-cache" },
      body: ": connected\n\n",
    }),
  );

  await page.goto("/");

  // Interrupted prior turn's stack must NOT stay Running
  const stack = page.getByTestId("activity-stack:t1");
  await expect(stack).toHaveAttribute("data-tone", "interrupted");

  // Expanding shows both lines of the multi-line plan and marks the pending tool as interrupted
  await stack.locator("button.activity-stack-toggle").click();
  await expect(stack).toContainText("- [completed] Read file");
  await expect(stack).toContainText("- [in_progress] Review edits");
  await expect(stack.getByTestId("message:tool:tc-pending")).toContainText("interrupted");
});
