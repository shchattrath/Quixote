import { expect, test } from "@playwright/test";

test("starts a session, sends a prompt, and renders assistant/thought/tool messages", async ({ page }) => {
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
        providers: [{ id: "copilot", displayName: "GitHub Copilot" }],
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

  await page.route("**/api/session/start", async (route) => {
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

  let promptBody: { text?: string } | null = null;
  await page.route("**/api/session/prompt", async (route) => {
    promptBody = route.request().postDataJSON();
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ stopReason: "end_turn" }),
    });
  });

  await page.goto("/");
  await expect(page.getByTestId("connection-status")).toHaveAttribute("data-state", "Offline");

  await page.getByTestId("session-start").click();
  await expect(page.getByTestId("connection-status")).toHaveAttribute("data-state", "Ready");
  await expect(page.getByTestId("message:thought:m1")).toBeVisible();
  await expect(page.getByTestId("message:tool:t1")).toContainText("git status");
  await expect(page.getByTestId("message:assistant:m3")).toContainText("Everything is clean.");

  await page.getByTestId("chat-input").fill("Run tests");
  await page.getByTestId("chat-send").click();
  await expect.poll(() => promptBody?.text).toBe("Run tests");
});

test("resolves pending permission requests and supports cancel on stalled turns", async ({ page }) => {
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
        providers: [{ id: "claude", displayName: "Claude Code" }],
      }),
    });
  });

  await page.route("**/api/session", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        state: "Stalled",
        reason: "No output for 30s",
        providerId: "claude",
        cwd: ".",
        sessionId: "sess-2",
        messages: [],
        pendingPermissions: [
          {
            requestId: "perm-1",
            title: "Run shell command",
            detail: "npm test",
            options: [{ optionId: "allow_once", name: "Allow once", kind: "allow" }],
          },
        ],
      }),
    });
  });

  let resolvedOption: string | null | undefined;
  await page.route("**/api/session/permissions/perm-1", async (route) => {
    resolvedOption = route.request().postDataJSON()?.optionId;
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ resolved: true }),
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
  await expect(page.getByTestId("connection-status")).toHaveAttribute("data-state", "Stalled");
  await expect(page.getByTestId("status-banner")).toContainText("No output for 30s");

  await page.getByTestId("permission-option:perm-1:allow_once").click();
  await expect.poll(() => resolvedOption).toBe("allow_once");

  await page.getByTestId("chat-cancel").click();
  await expect.poll(() => cancelled).toBe(true);
});
