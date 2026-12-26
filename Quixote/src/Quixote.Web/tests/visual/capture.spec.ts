import { expect, test } from "@playwright/test";

test("starts a session, sends a prompt, and allows cancel while prompt is in flight", async ({ page }) => {
  let started = false;

  await page.route("**/api/events", async (route) => {
    await route.fulfill({
      status: 200,
      headers: { "Content-Type": "text/event-stream", "Cache-Control": "no-cache" },
      body: ": connected\n\n",
    });
  });

  await page.route("**/api/health", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        status: "ok",
        providers: [{ id: "copilot", displayName: "GitHub Copilot", supportsConfigOptions: true }],
      }),
    });
  });

  await page.route("**/api/session", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        state: started ? "Ready" : "Offline",
        reason: null,
        providerId: started ? "copilot" : null,
        cwd: started ? "." : null,
        sessionId: started ? "sess-1" : null,
        messages: started
          ? [
              { id: "m1", role: "thought", text: "Checking repository...", timestamp: "2026-12-24T17:00:00Z" },
              { id: "m2", role: "tool", text: "git status", toolCallId: "t1", toolKind: "shell", toolStatus: "completed", timestamp: "2026-12-24T17:00:01Z" },
              { id: "m3", role: "assistant", text: "Everything is clean.", timestamp: "2026-12-24T17:00:02Z" },
            ]
          : [],
        pendingPermissions: [],
      }),
    });
  });

  const startPayloads: Array<{ providerId: string; cwd: string }> = [];
  await page.route("**/api/session/start", async (route) => {
    startPayloads.push(route.request().postDataJSON() as { providerId: string; cwd: string });
    started = true;
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        state: "Ready",
        reason: null,
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-1",
        messages: [
          { id: "m1", role: "thought", text: "Checking repository...", timestamp: "2026-12-24T17:00:00Z" },
          { id: "m2", role: "tool", text: "git status", toolCallId: "t1", toolKind: "shell", toolStatus: "completed", timestamp: "2026-12-24T17:00:01Z" },
          { id: "m3", role: "assistant", text: "Everything is clean.", timestamp: "2026-12-24T17:00:02Z" },
        ],
        pendingPermissions: [],
      }),
    });
  });

  let resolvePrompt!: () => void;
  let promptBody: { text?: string } | null = null;
  await page.route("**/api/session/prompt", async (route) => {
    promptBody = route.request().postDataJSON();
    await new Promise<void>((resolve) => {
      resolvePrompt = resolve;
    });
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ stopReason: "end_turn" }),
    });
  });

  let cancelled = false;
  await page.route("**/api/session/cancel", async (route) => {
    cancelled = true;
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ cancelled: true }),
    });
  });

  await page.goto("/");
  await expect(page.getByTestId("connection-status")).toHaveCount(0);
  await expect(page.getByTestId("session-start")).toHaveCount(0);
  await expect(page.getByTestId("session-stop")).toHaveCount(0);
  await expect(page.getByTestId("cold-thread-bar")).toHaveCount(0);
  await expect(page.getByTestId("chat-input")).toBeEnabled();
  await expect(page.getByTestId("chat-input")).toHaveAttribute("placeholder", "Ask anything…");

  const sendBoxIdle = await page.getByTestId("chat-send").boundingBox();
  expect(sendBoxIdle).toMatchObject({ width: 34, height: 34 });

  // Sending from an offline conversation starts the session first, then submits the prompt.
  await page.getByTestId("chat-input").fill("Run tests");
  await page.getByTestId("chat-send").click();
  await expect.poll(() => startPayloads).toEqual([{ providerId: "copilot", cwd: "." }]);
  await expect.poll(() => promptBody?.text).toBe("Run tests");

  const activityStack = page.getByTestId("activity-stack:m1");
  await expect(activityStack).toBeVisible();
  await activityStack.locator("button.activity-stack-toggle").click();
  await expect(page.getByTestId("message:thought:m1")).toBeVisible();
  await expect(page.getByTestId("message:tool:t1")).toContainText("git status");
  await expect(page.getByTestId("message:assistant:m3")).toContainText("Everything is clean.");
  await expect(page.getByTestId("message-list").getByText("Run tests", { exact: true })).toBeVisible();

  // Icon-only Stop button must stay enabled while api.prompt() is still in flight (no busy deadlock).
  await expect(page.getByTestId("chat-send")).toHaveAttribute("data-mode", "stop");
  await expect(page.getByTestId("chat-send")).toHaveAttribute("aria-label", "Cancel turn");
  const sendBoxStop = await page.getByTestId("chat-send").boundingBox();
  expect(sendBoxStop).toMatchObject({ width: 34, height: 34 });
  await expect(page.getByTestId("chat-send")).toBeEnabled();
  await page.getByTestId("chat-send").click();
  await expect.poll(() => cancelled).toBe(true);
  resolvePrompt();
});

test("resolves permissions, allows cancel in WaitingPermission, and restores draft on prompt error", async ({ page }) => {
  let state = "WaitingPermission";

  await page.route("**/api/events", async (route) => {
    await route.fulfill({
      status: 200,
      headers: { "Content-Type": "text/event-stream", "Cache-Control": "no-cache" },
      body: ": connected\n\n",
    });
  });

  await page.route("**/api/health", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        status: "ok",
        providers: [{ id: "claude", displayName: "Claude Code", supportsConfigOptions: false }],
      }),
    });
  });

  await page.route("**/api/session", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        state,
        reason: null,
        providerId: "claude",
        cwd: ".",
        sessionId: "sess-2",
        messages: [],
        pendingPermissions:
          state === "WaitingPermission"
            ? [
                {
                  requestId: "perm-1",
                  title: "Run shell command",
                  detail: "npm test",
                  options: [{ optionId: "allow_once", name: "Allow once", kind: "allow" }],
                },
              ]
            : [],
      }),
    });
  });

  let resolvedOption: string | null | undefined;
  await page.route("**/api/session/permissions/perm-1", async (route) => {
    resolvedOption = route.request().postDataJSON()?.optionId;
    state = "Ready";
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ resolved: true }),
    });
  });

  await page.route("**/api/session/prompt", async (route) => {
    await route.fulfill({
      status: 500,
      contentType: "application/json",
      body: JSON.stringify({ error: "Provider disconnected" }),
    });
  });

  await page.goto("/");
  await expect(page.getByTestId("connection-status")).toHaveAttribute("data-state", "WaitingPermission");
  await expect(page.getByTestId("chat-send")).toHaveAttribute("data-mode", "stop");
  await expect(page.getByTestId("chat-send")).toBeEnabled();

  await page.getByTestId("permission-option:perm-1:allow_once").click();
  await expect.poll(() => resolvedOption).toBe("allow_once");

  // Reload in Ready state and verify prompt failure restores draft and reverts state.
  await page.reload();
  await expect(page.getByTestId("connection-status")).toHaveCount(0);
  await page.getByTestId("chat-input").fill("Keep my draft");
  await page.getByTestId("chat-send").click();

  await expect(page.getByTestId("status-banner")).toContainText("Provider disconnected");
  await expect(page.getByTestId("connection-status")).toHaveCount(0);
  await expect(page.getByTestId("chat-input")).toHaveValue("Keep my draft");
  await expect(page.getByTestId("chat-send")).toHaveAttribute("data-mode", "send");
});
