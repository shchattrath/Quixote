import { expect, test } from "@playwright/test";

test("ActivityStack accumulates thoughts, tools, and intermediary Info lines into a 1-line live preview dropdown", async ({ page }) => {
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

  let releaseEvents!: () => void;
  const eventsGate = new Promise<void>((resolve) => {
    releaseEvents = resolve;
  });

  const sseBody = [
    ": connected",
    "",
    "event: tool_update",
    `data: ${JSON.stringify({ id: "t-exec", title: 'qx win html --id castle --title "3D Castle"', kind: "execute", status: "running" })}`,
    "",
    "",
  ].join("\n");

  await page.route("**/api/events", async (route) => {
    await eventsGate;
    await route.fulfill({
      status: 200,
      headers: { "Content-Type": "text/event-stream", "Cache-Control": "no-cache" },
      body: sseBody,
    });
  });

  await page.route("**/api/session", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        state: "Ready",
        reason: null,
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-activity",
        windows: {
          "win-castle": {
            id: "win-castle",
            type: "code_preview",
            title: "3D Castle",
            status: "ready",
            version: 1,
            updatedAt: "2026-12-25T11:48:00Z",
            payload: { language: "html", code: "<canvas id='castle'></canvas>" },
          },
        },
        messages: [
          { id: "u1", role: "user", text: "Make a 3D castle window", timestamp: "2026-12-25T11:47:00Z" },
          { id: "th1", role: "thought", text: "Designing a 3D castle with Canvas projection", timestamp: "2026-12-25T11:47:01Z" },
          {
            id: "t1",
            role: "tool",
            text: "Creating /Users/shchattrath/.copilot/session-state/abc/files/castle.html",
            toolCallId: "t1",
            toolKind: "edit",
            toolStatus: "completed",
            timestamp: "2026-12-25T11:47:02Z",
          },
          {
            id: "info1",
            role: "assistant",
            text: "Info: /Users/shchattrath/.copilot/session-state/abc/files/castle.html",
            timestamp: "2026-12-25T11:47:03Z",
          },
          {
            id: "w1",
            role: "window",
            text: "3D Castle",
            windowId: "win-castle",
            timestamp: "2026-12-25T11:48:00Z",
          },
          { id: "a-final", role: "assistant", text: "Here is your 3D castle!", timestamp: "2026-12-25T11:48:01Z" },
        ],
        pendingPermissions: [],
      }),
    });
  });

  await page.goto("/");

  // 1. Collapsed by default, showing 3 steps and shortened basename
  const stack = page.getByTestId("activity-stack:activity:th1");
  await expect(stack).toHaveAttribute("data-tone", "completed");
  await expect(stack).toContainText("info · castle.html");
  await expect(stack).toContainText("3 steps");

  // 2. ChatWindow and final assistant reply remain standalone outside the stack
  await expect(page.getByTestId("chat-window:win-castle")).toBeVisible();
  await expect(page.getByTestId("message:assistant:a-final")).toContainText("Here is your 3D castle!");

  // 3. Expanding reveals all 3 ordered steps
  await stack.getByRole("button").click();
  await expect(stack.getByRole("button")).toHaveAttribute("aria-expanded", "true");
  await expect(page.getByTestId("message:thought:th1")).toBeVisible();
  await expect(page.getByTestId("message:tool:t1")).toContainText("Creating castle.html");

  // 4. Live SSE tool_update creates a new running activity stack at the end
  releaseEvents();
  const liveStack = page.getByTestId("activity-stack:activity:tool-t-exec");
  await expect(liveStack).toHaveAttribute("data-tone", "running");
  await expect(liveStack).toContainText('execute · qx win html --id castle --title "3D Castle"');
  await expect(liveStack).toContainText("1 step");
});
