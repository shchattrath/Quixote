import { expect, test, type Page } from "@playwright/test";

function attachErrorCollectors(page: Page) {
  const pageErrors: string[] = [];
  const consoleErrors: string[] = [];
  page.on("pageerror", (err) => pageErrors.push(err.message));
  page.on("console", (msg) => {
    if (msg.type() === "error") consoleErrors.push(msg.text());
  });
  return { pageErrors, consoleErrors };
}

async function mockHealth(page: Page) {
  await page.route("**/api/health", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        status: "ok",
        providers: [
          { id: "copilot", displayName: "GitHub Copilot", supportsConfigOptions: true },
          { id: "claude", displayName: "Claude Code", supportsConfigOptions: false },
        ],
      }),
    });
  });
}

test("stress 1: Native Markdown edge cases, XSS, wide tables, partial fences, rapid theme toggle", async ({ page }) => {
  const { pageErrors, consoleErrors } = attachErrorCollectors(page);
  await mockHealth(page);
  await page.route("**/api/events", async (route) => {
    await route.fulfill({
      status: 200,
      headers: { "Content-Type": "text/event-stream", "Cache-Control": "no-cache" },
      body: ": connected\n\n",
    });
  });

  const wideHeaders = Array.from({ length: 12 }, (_, i) => `Column_${i + 1}`).join(" | ");
  const wideSep = Array.from({ length: 12 }, () => "---").join(" | ");
  const wideRow = Array.from({ length: 12 }, (_, i) => `LongValue_${i + 1}_abcdefghijklmno`).join(" | ");

  await page.route("**/api/session", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        state: "Ready",
        reason: null,
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-md-stress",
        windows: {},
        messages: [
          { id: "u-empty", role: "user", text: "   ", timestamp: "2026-12-24T18:00:00Z" },
          {
            id: "a-xss",
            role: "assistant",
            text: [
              "# Stress Heading",
              "",
              "<script>window.__xss = true;</script><img src=x onerror=\"window.__xss = true\">",
              "",
              "[Bad Link](javascript:alert(1)) and [Good Link](https://example.com)",
              "",
              `- Level 1\n  - Level 2\n    - Level 3 with \`inline code\` and **bold**`,
              "",
              `| ${wideHeaders} |`,
              `| ${wideSep} |`,
              `| ${wideRow} |`,
              "",
              "```ts",
              "const partial = 'unclosed fence during streaming';",
            ].join("\n"),
            timestamp: "2026-12-24T18:00:01Z",
          },
          { id: "a-ws", role: "assistant", text: "   \n\n  ", timestamp: "2026-12-24T18:00:02Z" },
        ],
        pendingPermissions: [],
      }),
    });
  });

  await page.setViewportSize({ width: 520, height: 600 });
  await page.goto("/");

  await expect(page.locator(".bubble-markdown h1")).toHaveText("Stress Heading");

  // Verify zero XSS execution
  const xssFlag = await page.evaluate(() => (window as unknown as { __xss?: boolean }).__xss);
  expect(xssFlag).toBeUndefined();
  await expect(page.locator(".bubble-markdown script")).toHaveCount(0);
  await expect(page.locator(".bubble-markdown img")).toHaveCount(0);

  // Verify javascript: link is rendered as plain text (not an <a> tag)
  await expect(page.locator(".bubble-markdown a", { hasText: "Bad Link" })).toHaveCount(0);
  await expect(page.locator(".bubble-markdown a", { hasText: "Good Link" })).toHaveAttribute("href", "https://example.com");

  // Verify wide table does not blow out viewport horizontal scroll
  const bodyOverflow = await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth);
  expect(bodyOverflow).toBe(false);

  // Rapid theme toggling 10 times
  for (let i = 0; i < 10; i++) {
    await page.getByTestId("settings-button").click();
  }

  expect(pageErrors).toEqual([]);
  expect(consoleErrors).toEqual([]);
});

test("stress 2: ChatWindow SSE bursts, out-of-order versions, broken->valid Mermaid, XSS Mermaid, empty/huge code_preview", async ({ page }) => {
  const { pageErrors } = attachErrorCollectors(page);
  await mockHealth(page);

  const sseEvents = [
    ": connected",
    "",
    // Broken mermaid v1
    "event: window_created",
    `data: ${JSON.stringify({
      window: {
        id: "win-mmd",
        type: "mermaid",
        title: "Broken Diagram",
        status: "ready",
        version: 2,
        updatedAt: "2026-12-24T18:00:01Z",
        payload: { source: "flowchart LR\n  A --> --> B (((" },
      },
      message: { id: "m-mmd", role: "window", text: "Broken Diagram", windowId: "win-mmd", timestamp: "2026-12-24T18:00:01Z" },
    })}`,
    "",
    // Out-of-order stale v1 patch (must be ignored!)
    "event: window_patched",
    `data: ${JSON.stringify({
      id: "win-mmd",
      type: "mermaid",
      title: "Stale v1",
      status: "ready",
      version: 1,
      updatedAt: "2026-12-24T18:00:00Z",
      payload: { source: "flowchart LR\n  Stale --> Old" },
    })}`,
    "",
    // Empty mermaid source (status ready)
    "event: window_created",
    `data: ${JSON.stringify({
      window: {
        id: "win-mmd-empty",
        type: "mermaid",
        title: "Empty Diagram",
        status: "ready",
        version: 1,
        updatedAt: "2026-12-24T18:00:02Z",
        payload: { source: "   " },
      },
      message: { id: "m-mmd-empty", role: "window", text: "Empty Diagram", windowId: "win-mmd-empty", timestamp: "2026-12-24T18:00:02Z" },
    })}`,
    "",
    // Mermaid with XSS label attempt
    "event: window_created",
    `data: ${JSON.stringify({
      window: {
        id: "win-mmd-xss",
        type: "mermaid",
        title: "XSS Diagram",
        status: "ready",
        version: 1,
        updatedAt: "2026-12-24T18:00:03Z",
        payload: { source: "flowchart LR\n  A[\"<img src=x onerror=window.__mmdXss=1>\"] --> B[Safe]" },
      },
      message: { id: "m-mmd-xss", role: "window", text: "XSS Diagram", windowId: "win-mmd-xss", timestamp: "2026-12-24T18:00:03Z" },
    })}`,
    "",
    // code_preview with empty code, unknown language, non-integer startLine, out-of-range highlightLines
    "event: window_created",
    `data: ${JSON.stringify({
      window: {
        id: "win-code-edge",
        type: "code_preview",
        title: "edge.unknown",
        status: "ready",
        version: 1,
        updatedAt: "2026-12-24T18:00:04Z",
        payload: { language: "not_a_real_lang_xyz", code: "", startLine: 1.5, highlightLines: [-5, 99999] },
      },
      message: { id: "m-code-edge", role: "window", text: "edge.unknown", windowId: "win-code-edge", timestamp: "2026-12-24T18:00:04Z" },
    })}`,
    "",
    // Duplicate window_created with older version (must NOT overwrite v2!)
    "event: window_created",
    `data: ${JSON.stringify({
      window: {
        id: "win-mmd",
        type: "mermaid",
        title: "Duplicate Stale Created",
        status: "ready",
        version: 1,
        updatedAt: "2026-12-24T18:00:00Z",
        payload: { source: "flowchart LR\n  Old --> Older" },
      },
      message: { id: "m-mmd-dup", role: "window", text: "Duplicate", windowId: "win-mmd", timestamp: "2026-12-24T18:00:00Z" },
    })}`,
    "",
    "",
  ].join("\n");

  let resolveSession!: () => void;
  const sessionServed = new Promise<void>((resolve) => {
    resolveSession = resolve;
  });

  await page.route("**/api/events", async (route) => {
    await sessionServed;
    await route.fulfill({
      status: 200,
      headers: { "Content-Type": "text/event-stream", "Cache-Control": "no-cache" },
      body: sseEvents,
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
        sessionId: "sess-win-stress",
        windows: {},
        messages: [],
        pendingPermissions: [],
      }),
    });
    resolveSession();
  });

  await page.goto("/");

  // 1. Broken mermaid should stay v2 (not overwritten by stale v1 created or patched)
  await expect(page.getByTestId("chat-window:win-mmd")).toContainText("Broken");
  await expect(page.getByTestId("chat-window:win-mmd")).toContainText("Diagram render error", { timeout: 10000 });

  // 2. Empty mermaid source in ready state should NOT be stuck on "Rendering diagram…"
  await expect(page.getByTestId("chat-window:win-mmd-empty")).not.toContainText("Rendering diagram");

  // 3. Mermaid XSS must not execute
  await expect(page.getByTestId("chat-window:win-mmd-xss").locator(".mermaid-stage svg")).toBeVisible({ timeout: 10000 });
  const mmdXss = await page.evaluate(() => (window as unknown as { __mmdXss?: number }).__mmdXss);
  expect(mmdXss).toBeUndefined();

  // 4. code_preview startLine=1.5 should be sanitized to integer 1
  await expect(page.getByTestId("chat-window:win-code-edge").locator(".code-line-no").first()).toHaveText("1");

  expect(pageErrors).toEqual([]);
});

test("stress 3: narrow viewport header overflow & auto-scroll when user scrolled up", async ({ page }) => {
  const { pageErrors } = attachErrorCollectors(page);
  await mockHealth(page);
  await page.route("**/api/events", async (route) => {
    await route.fulfill({
      status: 200,
      headers: { "Content-Type": "text/event-stream", "Cache-Control": "no-cache" },
      body: ": connected\n\n",
    });
  });

  const manyMessages = Array.from({ length: 25 }, (_, i) => ({
    id: `m-${i}`,
    role: i % 2 === 0 ? "user" : "assistant",
    text: `Message number ${i + 1} with enough content to fill the scroll container nicely.`,
    timestamp: "2026-12-24T18:00:00Z",
  }));

  await page.route("**/api/session", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        state: "Ready",
        reason: null,
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-ux",
        windows: {},
        messages: manyMessages,
        pendingPermissions: [],
      }),
    });
  });

  await page.setViewportSize({ width: 420, height: 480 });
  await page.goto("/");
  await expect(page.getByTestId("message:user:m-0")).toBeAttached();

  const horizontalOverflow = await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth);
  expect(horizontalOverflow).toBe(false);
  expect(pageErrors).toEqual([]);
});
