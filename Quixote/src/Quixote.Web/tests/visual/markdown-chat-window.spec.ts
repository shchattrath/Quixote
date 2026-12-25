import { expect, test } from "@playwright/test";

test.use({
  viewport: { width: 1280, height: 800 },
  video: { mode: "on", size: { width: 1280, height: 800 } },
});

test("renders Native Markdown, mermaid & code_preview ChatWindows, live window_patched, in Light & Dark modes", async ({ page }) => {
  const initialWindows = {
    "win-mmd": {
      id: "win-mmd",
      type: "mermaid",
      title: "Quixote Request Flow",
      status: "ready",
      version: 1,
      updatedAt: "2026-12-24T18:00:01Z",
      payload: {
        source: "flowchart LR\n  User[User Prompt] --> Host[Quixote.Host]\n  Host --> Agent[ACP Engine]\n  Agent -->|qx win| UI[ChatWindow UI]",
      },
    },
    "win-code": {
      id: "win-code",
      type: "code_preview",
      title: "sessionState.ts",
      status: "ready",
      version: 1,
      updatedAt: "2026-12-24T18:00:02Z",
      payload: {
        language: "typescript",
        filePath: "Quixote.Web/src/sessionState.ts",
        startLine: 10,
        highlightLines: [11, 12],
        code: "export function applyWindowPatched(current: SessionSnapshot, win: ChatWindow) {\n  const windows = { ...(current.windows ?? {}), [win.id]: win };\n  return { ...current, windows };\n}",
      },
    },
  };

  const sseBody = [
    ": connected",
    "",
    "event: window_patched",
    `data: ${JSON.stringify({
      id: "win-mmd",
      type: "mermaid",
      title: "Quixote Request Flow (Patched)",
      status: "ready",
      version: 2,
      updatedAt: "2026-12-24T18:00:05Z",
      payload: {
        source: "flowchart LR\n  User[User Prompt] --> Host[Quixote.Host]\n  Host --> Agent[ACP Engine]\n  Agent -->|qx win patch| UI[ChatWindow UI v2]",
      },
    })}`,
    "",
    "",
  ].join("\n");

  let patched = false;

  await page.route("**/api/events", async (route) => {
    await new Promise((resolve) => setTimeout(resolve, 250));
    patched = true;
    await route.fulfill({
      status: 200,
      headers: { "Content-Type": "text/event-stream", "Cache-Control": "no-cache" },
      body: sseBody,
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
        state: "Ready",
        reason: null,
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-proof",
        windows: patched
          ? {
              ...initialWindows,
              "win-mmd": {
                ...initialWindows["win-mmd"],
                title: "Quixote Request Flow (Patched)",
                version: 2,
                payload: {
                  source: "flowchart LR\n  User[User Prompt] --> Host[Quixote.Host]\n  Host --> Agent[ACP Engine]\n  Agent -->|qx win patch| UI[ChatWindow UI v2]",
                },
              },
            }
          : initialWindows,
        messages: [
          {
            id: "u1",
            role: "user",
            text: "Show me the request flow diagram and the reducer patch.",
            timestamp: "2026-12-24T18:00:00Z",
          },
          {
            id: "a1",
            role: "assistant",
            text: "### Architecture Overview\n\nHere is a **GFM summary** with inline `ChatWindow` state:\n\n| Layer | Responsibility |\n| --- | --- |\n| `Quixote.Host` | Authenticated loopback HTTP + SSE |\n| `Quixote.Web` | Native Markdown + `WINDOW_RENDERERS` |\n\n```ts\nconst status: ChatWindowStatus = \"ready\";\n```",
            timestamp: "2026-12-24T18:00:01Z",
          },
          {
            id: "w1",
            role: "window",
            text: "Quixote Request Flow",
            windowId: "win-mmd",
            timestamp: "2026-12-24T18:00:01Z",
          },
          {
            id: "w2",
            role: "window",
            text: "sessionState.ts",
            windowId: "win-code",
            timestamp: "2026-12-24T18:00:02Z",
          },
        ],
        pendingPermissions: [],
      }),
    });
  });

  await page.addInitScript(() => {
    window.localStorage.setItem("quixote-theme", "light");
  });

  await page.goto("/");
  await expect(page.locator(".bubble-markdown h3")).toHaveText("Architecture Overview");
  await expect(page.locator(".bubble-markdown table")).toBeVisible();
  await expect(page.getByTestId("chat-window:win-mmd")).toContainText("v2");
  await expect(page.getByTestId("chat-window:win-mmd").locator(".mermaid-stage svg")).toBeVisible({ timeout: 10000 });
  await expect(page.getByTestId("chat-window:win-code")).toContainText("applyWindowPatched");
  await expect(page.getByTestId("chat-window:win-code").locator(".code-line.is-highlighted")).toHaveCount(2);

  await page.waitForTimeout(400);
  await page.screenshot({ path: "test-results/proof-light.png", fullPage: false });

  // Switch to dark mode to prove Japandi dark palette + live Mermaid re-theme
  await page.getByTestId("settings-button").click();
  await page.getByTestId("theme-toggle").click();
  await page.keyboard.press("Escape");
  await expect(page.locator("html")).toHaveAttribute("data-theme", "dark");
  await page.waitForTimeout(600);
  await page.screenshot({ path: "test-results/proof-dark.png", fullPage: false });
});
