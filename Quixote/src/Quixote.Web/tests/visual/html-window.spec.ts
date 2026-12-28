import { expect, test } from "@playwright/test";

const INTERACTIVE_FRAME_HTML = `<!doctype html>
<html>
<head>
<meta charset="utf-8">
<style>
  body { margin: 0; padding: 14px; font-family: var(--sans, system-ui, sans-serif); background: var(--code-bg, #efefe9); color: var(--ink, #2d2a25); }
  .card { display: flex; flex-direction: column; gap: 10px; }
  .row { display: flex; align-items: center; gap: 10px; }
  button { padding: 6px 12px; border-radius: 6px; border: 1px solid var(--code-border, #d2d1c9); background: var(--surface, #f8f5ee); color: var(--ink, #2d2a25); cursor: pointer; }
  .badge { padding: 2px 8px; border-radius: 999px; background: var(--code-head, #e5e5df); font-size: 12px; }
</style>
</head>
<body>
  <div class="card">
    <div class="row">
      <strong id="label">Initial</strong>
      <span class="badge" id="theme-badge">light</span>
    </div>
    <div class="row">
      <button id="inc" type="button">Clicks: <span id="count">0</span></button>
      <button id="boom" type="button">Trigger Error</button>
    </div>
  </div>
  <script>
    let clicks = 0;
    document.getElementById("inc").addEventListener("click", () => {
      clicks += 1;
      document.getElementById("count").textContent = String(clicks);
    });
    document.getElementById("boom").addEventListener("click", () => {
      window.parent.postMessage({ type: "qx:error", id: "win-html", message: "Widget exploded", stack: "at boom:1:1" }, "*");
    });
    window.addEventListener("message", (event) => {
      const msg = event.data;
      if (!msg || typeof msg !== "object") return;
      if (msg.type === "qx:data" && msg.data && typeof msg.data.label === "string") {
        document.getElementById("label").textContent = msg.data.label;
      }
      if (msg.type === "qx:theme") {
        document.getElementById("theme-badge").textContent = msg.theme;
        if (msg.tokens) {
          for (const [k, v] of Object.entries(msg.tokens)) {
            document.documentElement.style.setProperty(k, v);
          }
        }
      }
    });
    document.addEventListener("keydown", (event) => {
      if (event.key === "Escape" && !event.defaultPrevented) {
        window.parent.postMessage({ type: "qx:escape", id: "win-html" }, "*");
      }
    });
  </script>
</body>
</html>`;

test("type: html window supports live qx:data patch without reload, theme sync, error banner, view source, and fullscreen", async ({ page }) => {
  let releasePatch!: () => void;
  const patchGate = new Promise<void>((resolve) => {
    releasePatch = resolve;
  });

  const initialWindow = {
    id: "win-html",
    type: "html",
    title: "Interactive Counter Widget",
    status: "ready",
    version: 1,
    updatedAt: "2026-12-24T20:00:00Z",
    frameToken: "tok-html-1",
    payload: {
      html: "<div>Counter widget</div>",
      height: 360,
      data: { label: "v1-data" },
    },
  };

  const patchedWindow = {
    ...initialWindow,
    version: 2,
    updatedAt: "2026-12-24T20:00:05Z",
    payload: {
      html: "<div>Counter widget</div>",
      height: 360,
      data: { label: "v2-live-patch" },
    },
  };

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
        sessionId: "sess-html",
        windows: { "win-html": initialWindow },
        messages: [
          ...Array.from({ length: 18 }, (_, i) => ({
            id: `filler-${i}`,
            role: i % 2 === 0 ? "user" : "assistant",
            text: `Overflow filler message ${i + 1} to ensure the flex transcript scrolls.`,
            timestamp: "2026-12-24T19:59:00Z",
          })),
          { id: "w1", role: "window", text: "Interactive Counter Widget", windowId: "win-html", timestamp: "2026-12-24T20:00:00Z" },
        ],
        pendingPermissions: [],
      }),
    });
  });

  await page.route("**/api/events", async (route) => {
    await patchGate;
    await route.fulfill({
      status: 200,
      headers: { "Content-Type": "text/event-stream", "Cache-Control": "no-cache" },
      body: [": connected", "", "event: window_patched", `data: ${JSON.stringify(patchedWindow)}`, "", ""].join("\n"),
    });
  });

  await page.route("**/api/windows/win-html/frame*", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "text/html; charset=utf-8",
      body: INTERACTIVE_FRAME_HTML,
    });
  });

  await page.addInitScript(() => window.localStorage.setItem("quixote-theme", "light"));
  await page.goto("/");

  const iframe = page.getByTestId("html-frame:win-html");
  await expect(iframe).toHaveAttribute("sandbox", "allow-scripts allow-forms allow-downloads allow-modals");
  await expect(iframe).toHaveAttribute("src", /token=tok-html-1/);

  // Regression: .chat-window must not be crushed by flex-shrink inside an overflowing transcript
  const cardBox = await page.getByTestId("chat-window:win-html").boundingBox();
  expect(cardBox?.height ?? 0).toBeGreaterThanOrEqual(200);

  // Regression: payload.height initializes inline iframe height (360px instead of default 280px)
  await expect(iframe).toHaveCSS("height", "360px");

  const frame = page.frameLocator('[data-testid="html-frame:win-html"]');
  await expect(frame.locator("#label")).toHaveText("v1-data");
  await expect(frame.locator("#theme-badge")).toHaveText("light");

  // Mutate local DOM state inside iframe
  await frame.locator("#inc").click();
  await expect(frame.locator("#count")).toHaveText("1");

  // Trigger data-only window_patched: label updates, click count stays 1 (no reload!)
  releasePatch();
  await expect(frame.locator("#label")).toHaveText("v2-live-patch");
  await expect(frame.locator("#count")).toHaveText("1");

  // Toggle dark mode: theme syncs live without reload
  await page.getByTestId("settings-button").click();
  await page.getByTestId("theme-toggle").click();
  await page.keyboard.press("Escape");
  await expect(frame.locator("#theme-badge")).toHaveText("dark");
  await expect(frame.locator("#count")).toHaveText("1");

  // Trigger qx:error -> surfaces copyable error banner in ChatWindowCard
  await frame.locator("#boom").click();
  await expect(page.getByTestId("window-error:win-html")).toContainText("Widget exploded");

  // View source toggle
  await page.getByRole("button", { name: "View source" }).click();
  await expect(page.getByTestId("chat-window:win-html")).toContainText("Counter widget");

  // Fullscreen open preserves iframe state (count stays 1)
  await page.getByRole("button", { name: "Open fullscreen" }).click();
  await expect(page.getByTestId("chat-window-modal:win-html")).toBeVisible();
  await expect(frame.locator("#count")).toHaveText("1");

  // Click inside iframe so focus moves to child document, then press Escape -> qx:escape closes fullscreen & preserves state (count becomes 2)
  await frame.locator("#inc").click();
  await expect(frame.locator("#count")).toHaveText("2");
  await page.keyboard.press("Escape");
  await expect(page.getByTestId("chat-window-modal:win-html")).toHaveCount(0);
  await expect(frame.locator("#count")).toHaveText("2");
  await expect(page.getByRole("button", { name: "Open fullscreen" })).toBeFocused();
});
