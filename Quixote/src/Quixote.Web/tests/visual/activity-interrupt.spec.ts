import path from "node:path";
import { expect, test, type Route } from "@playwright/test";

const PROOF_DIR = process.env.QUIXOTE_PROOF_DIR || "";
if (PROOF_DIR) test.use({ video: "on" });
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
  const startPayloads: Array<{ providerId: string; cwd: string }> = [];
  let currentState: "Working" | "Stalled" | "Offline" | "Ready" = "Working";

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

  await page.route("**/api/session/start", async (route) => {
    const body = route.request().postDataJSON() as { providerId: string; cwd: string };
    startPayloads.push(body);
    currentState = "Ready";
    await route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        state: "Ready",
        reason: null,
        providerId: body.providerId,
        cwd: body.cwd,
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
    });
  });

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

  // Single icon-only Stop/Send button while Working (no separate chat-cancel button, fixed 34x34 size)
  await expect(input).toBeEnabled();
  await expect(page.getByTestId("chat-cancel")).toHaveCount(0);
  await expect(sendBtn).toHaveAttribute("data-mode", "stop");
  await expect(sendBtn).toHaveAttribute("aria-label", "Cancel turn");
  expect(await sendBtn.boundingBox()).toMatchObject({ width: 34, height: 34 });
  await expect(sendBtn).toBeEnabled();
  await input.fill("Interrupt while working");
  await expect(sendBtn).toHaveAttribute("data-mode", "send");
  await expect(sendBtn).toHaveAttribute("aria-label", "Cancel and send");
  expect(await sendBtn.boundingBox()).toMatchObject({ width: 34, height: 34 });
  await sendBtn.click();
  await expect.poll(() => sentPrompts).toEqual(["Interrupt while working"]);

  // Enabled while Stalled (Stop when draft empty, Send when draft entered)
  currentState = "Stalled";
  await page.reload();
  await expect(input).toBeEnabled();
  await expect(sendBtn).toHaveAttribute("data-mode", "stop");
  await input.fill("Interrupt while stalled");
  await expect(sendBtn).toHaveAttribute("data-mode", "send");
  await expect(sendBtn).toBeEnabled();
  await sendBtn.click();
  await expect.poll(() => sentPrompts).toEqual([
    "Interrupt while working",
    "Interrupt while stalled",
  ]);

  // Offline cold thread: composer stays enabled, no session controls, send auto-starts then prompts
  currentState = "Offline";
  await page.reload();
  await expect(input).toBeEnabled();
  await expect(page.getByTestId("session-start")).toHaveCount(0);
  await expect(page.getByTestId("session-stop")).toHaveCount(0);
  await expect(page.getByTestId("connection-status")).toHaveCount(0);
  await expect(sendBtn).toHaveAttribute("data-mode", "send");
  await expect(sendBtn).toHaveAttribute("aria-label", "Send");
  await expect(sendBtn).toBeDisabled();
  await input.fill("Start from offline");
  await expect(sendBtn).toBeEnabled();
  await input.press("Enter");
  await expect.poll(() => startPayloads).toEqual([{ providerId: "copilot", cwd: "." }]);
  await expect.poll(() => sentPrompts).toEqual([
    "Interrupt while working",
    "Interrupt while stalled",
    "Start from offline",
  ]);
});

test("restore a pending permission and interrupt without losing the replacement turn", async ({ page }) => {
  // Drive the real event handlers while controlling delivery independently of HTTP.
  await page.addInitScript(() => {
    class SessionEvents extends EventTarget {
      constructor() {
        super();
        Object.assign(window, { sessionEvents: this });
        queueMicrotask(() => this.dispatchEvent(new Event("open")));
      }
      set onopen(handler: EventListener) {
        this.addEventListener("open", handler);
      }
      close() {}
    }
    Object.assign(window, { EventSource: SessionEvents });
  });
  const emit = (type: string, data: object) =>
    page.evaluate(({ type, data }) => {
      const { sessionEvents } = window as Window & { sessionEvents: EventTarget };
      sessionEvents.dispatchEvent(new MessageEvent(type, { data: JSON.stringify(data) }));
    }, { type, data });

  const timestamp = new Date().toISOString();
  const first = { id: "u1", role: "user", text: "Edit the plan", timestamp };
  const draft = { id: "a1", role: "assistant", text: "Checking the plan.", timestamp };
  const second = { id: "u2", role: "user", text: "Just read it instead", timestamp };
  const answer = { id: "a2", role: "assistant", text: "The deadline is Friday.", timestamp };
  const ready = { sessionId: "s", state: "Ready", messages: [first, draft], pendingPermissions: [] };
  const options = [{ optionId: "once", name: "Allow once", kind: "allow_once" }];
  await page.route("**/api/health", (route) => route.fulfill({ json: { providers: [] } }));
  const initial = Promise.withResolvers<void>();
  await page.route("**/api/session", async (route) => {
    await initial.promise;
    await route.fulfill({
      json: {
        ...ready,
        state: "WaitingPermission",
        pendingPermissions: [{ requestId: "edit", title: "Edit plan.txt", options }],
      },
    });
  });
  const prompt = Promise.withResolvers<Route>();
  await page.route("**/api/session/prompt", (route) => prompt.resolve(route));
  await page.route("**/api/session/permissions/*", (route) => route.fulfill({ json: { resolved: true } }));

  // The host sends state immediately on connection, before the full snapshot can arrive.
  const opening = page.waitForRequest("**/api/session");
  await page.goto("/");
  await opening;
  const status = page.getByTestId("connection-status");
  await emit("state", { state: "Working" });
  await emit("text_chunk", { messageId: draft.id, text: draft.text });
  await emit("state", { state: "WaitingPermission" });
  await expect(status).toHaveAttribute("data-state", "WaitingPermission");
  initial.resolve();
  await expect(page.getByText(first.text)).toBeVisible();
  await expect(page.getByText(draft.text)).toHaveCount(1);
  await expect(page.getByText("Edit plan.txt")).toBeVisible();
  if (PROOF_DIR) await page.screenshot({ path: path.join(PROOF_DIR, "interrupt-1-edit.png") });
  await page.getByTestId("chat-input").fill(second.text);
  await page.getByTestId("chat-send").click();
  const replacement = await prompt.promise;
  expect(replacement.request().postDataJSON()).toEqual({ text: second.text });

  // Release the cancelled edit’s snapshot only after the read permission appears.
  const stale = Promise.withResolvers<Route>();
  await page.route("**/api/session", (route) => stale.resolve(route), { times: 1 });
  await emit("permission_resolved", { requestId: "edit", optionId: null });
  await emit("state", { state: "Ready" });
  await emit("turn_completed", { stopReason: "cancelled" });
  const refresh = await stale.promise;
  await emit("state", { state: "Working" });
  await emit("permission_requested", { requestId: "read", title: "Read plan.txt", options });
  await expect(page.getByText("Read plan.txt")).toBeVisible();
  await refresh.fulfill({ json: ready });
  const response = await refresh.request().response();
  await response!.finished();

  await expect(status).toHaveAttribute("data-state", "WaitingPermission");
  await expect(page.getByText(second.text)).toBeVisible();
  await expect(page.getByText("Edit plan.txt")).toHaveCount(0);
  if (PROOF_DIR) await page.screenshot({ path: path.join(PROOF_DIR, "interrupt-2-read.png") });
  const decision = page.waitForRequest("**/api/session/permissions/*");
  await page.getByRole("button", { name: "Allow once" }).click();
  const request = await decision;
  expect(request.method()).toBe("POST");
  expect(new URL(request.url()).pathname).toBe("/api/session/permissions/read");
  expect(request.postDataJSON()).toEqual({ optionId: "once" });
  await expect(page.getByText("Read plan.txt")).toHaveCount(0);

  await page.route("**/api/session", (route) =>
    route.fulfill({ json: { ...ready, messages: [first, draft, second, answer] } }));
  await emit("state", { state: "Working" });
  await emit("text_chunk", { messageId: answer.id, text: "The deadline" });
  await expect(page.getByTestId("message:assistant:a2")).toContainText("The deadline");
  await emit("state", { state: "Ready" });
  await emit("turn_completed", { stopReason: "end_turn" });
  await replacement.fulfill({ json: { stopReason: "end_turn" } });
  await expect(page.getByTestId("message:assistant:a2")).toContainText(answer.text);
  await expect(status).toHaveCount(0);
  await expect(page.getByTestId("chat-send")).toHaveAttribute("data-mode", "send");
  await expect(page.getByRole("article")).toHaveCount(4);
  await expect(page.getByRole("article")).toContainText([first.text, draft.text, second.text, answer.text]);
  if (PROOF_DIR) await page.screenshot({ path: path.join(PROOF_DIR, "interrupt-3-reply.png") });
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
