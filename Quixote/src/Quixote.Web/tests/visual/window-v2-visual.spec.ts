import { expect, test, type Page } from "@playwright/test";
import { dragTo as dragTab } from "./drag-out";

const LIVE_COUNTER_HTML = `<!doctype html>
<html>
<body style="font-family:sans-serif;padding:12px;margin:0;background:#faf8f5;color:#1f1c18;">
  <div style="display:flex;align-items:center;gap:10px;margin-bottom:8px;">
    <span style="font-size:13px;color:#666;">Ticks:</span>
    <strong id="count" style="font-size:18px;">0</strong>
  </div>
  <input id="note" placeholder="type here" style="width:100%;box-sizing:border-box;padding:6px 8px;border:1px solid #d6cfc5;border-radius:6px;" />
  <script>
    window.__c = 0;
    setInterval(() => {
      window.__c += 1;
      document.getElementById('count').textContent = String(window.__c);
    }, 100);
  </script>
</body>
</html>`;

const SIMPLE_HTML = (label: string, bg: string) => `<!doctype html>
<html>
<body style="font-family:sans-serif;padding:12px;margin:0;background:${bg};color:#1f1c18;">
  <h3 style="margin:0 0 6px 0;font-size:14px;">${label}</h3>
  <p style="margin:0;font-size:12px;color:#555;">Pane content for ${label}</p>
</body>
</html>`;

async function setupMockSession(
  page: Page,
  windows: Array<{ id: string; title: string; status?: string; html: string; height?: number }>,
) {
  let frameFetches = 0;
  const now = "2026-12-30T20:00:00Z";
  const winMap: Record<string, unknown> = {};
  const messages: unknown[] = [];

  for (const w of windows) {
    const rec = {
      id: w.id,
      type: "html",
      title: w.title,
      status: w.status ?? "ready",
      version: 1,
      payload: { html: w.html, height: w.height ?? 170 },
      frameToken: "tok",
      createdAt: now,
      updatedAt: now,
    };
    winMap[w.id] = rec;
    messages.push({
      id: `msg-${w.id}`,
      role: "window",
      text: w.title,
      windowId: w.id,
      timestamp: now,
    });
  }

  await page.route("**/api/health", (route) =>
    route.fulfill({ json: { status: "ok", providers: [{ id: "copilot", displayName: "GitHub Copilot" }] } }),
  );
  await page.route("**/api/threads", (route) =>
    route.fulfill({ json: { defaultThreadId: "", threads: [] } }),
  );
  await page.route("**/api/windows", (route) => route.fulfill({ json: Object.values(winMap) }));
  await page.route("**/api/windows/**", async (route) => {
    const url = route.request().url();
    if (url.includes("/frame")) {
      const id = url.split("/api/windows/")[1]?.split("/")[0] ?? "";
      if (id === "win-live") frameFetches += 1;
      const found = windows.find((w) => w.id === id);
      await route.fulfill({ contentType: "text/html", body: found?.html ?? "<p>ok</p>" });
      return;
    }
    await route.fulfill({ json: { ok: true } });
  });
  await page.route("**/api/session", (route) =>
    route.fulfill({
      json: {
        state: "Ready",
        reason: null,
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-v2-visual",
        windows: winMap,
        messages,
        pendingPermissions: [],
      },
    }),
  );
  await page.route("**/api/events", (route) =>
    route.fulfill({ status: 200, contentType: "text/event-stream", body: ": ok\n\n" }),
  );

  await page.goto("/");
  return { getFrameFetches: () => frameFetches };
}

test("1. inline live window -> pull out right -> split top/bottom -> return to chat", async ({ page }, info) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  const { getFrameFetches } = await setupMockSession(page, [
    { id: "win-live", title: "Live Timer", html: LIVE_COUNTER_HTML, height: 160 },
    { id: "win-notes", title: "Scratch Notes", html: SIMPLE_HTML("Scratch Notes", "#f4f1ea"), height: 140 },
  ]);

  const inlineFrame = page.frameLocator('[data-testid="html-frame:win-live"]');
  await inlineFrame.locator("#note").fill("state persists");
  await expect
    .poll(async () => Number(await inlineFrame.locator("#count").textContent()))
    .toBeGreaterThanOrEqual(2);
  expect(getFrameFetches()).toBe(1);

  await page.screenshot({ path: info.outputPath("01-inline-live.png") });

  // Pull out Live Timer from inline header drag handle to the right side
  const handle = page.locator('[data-testid="window-drag-handle:win-live"]');
  await expect(handle).toBeVisible({ timeout: 5000 });
  const handleBox = (await handle.boundingBox())!;
  await page.mouse.move(handleBox.x + 5, handleBox.y + 5);
  await page.mouse.down();
  await page.mouse.move(handleBox.x + 40, handleBox.y + 10);
  await page.mouse.move(1220, 400, { steps: 8 });
  await page.mouse.up();

  // Verify docked right (if drag-handle didn't dock it, fail visibly so we know!)
  await expect(page.getByTestId("subwindow-runner-win-live")).toBeVisible({ timeout: 3000 });
  await expect(page.locator(".flexlayout__splitter")).toHaveCount(1);
  const dockedFrame = page.frameLocator('[data-testid="subwindow-iframe-win-live"]');
  await expect(dockedFrame.locator("#note")).toHaveValue("state persists");
  expect(getFrameFetches()).toBe(1);

  await page.screenshot({ path: info.outputPath("02-docked-right.png") });

  // Open Scratch Notes as a tab, then split it to bottom of the right pane
  await page.locator('[data-testid="chat-window:win-notes"] [data-testid="window-open-as-tab"]').click();
  await expect(page.getByTestId("subwindow-runner-win-notes")).toBeVisible();
  const rightRunnerBox = (await page.getByTestId("subwindow-runner-win-notes").boundingBox())!;
  await dragTab(
    page,
    "Scratch Notes",
    rightRunnerBox.x + rightRunnerBox.width / 2,
    rightRunnerBox.y + rightRunnerBox.height - 40,
  );
  await expect(page.locator(".flexlayout__splitter")).toHaveCount(2);
  await expect(page.getByTestId("subwindow-runner-win-live")).toBeVisible();
  await expect(page.getByTestId("subwindow-runner-win-notes")).toBeVisible();

  await page.screenshot({ path: info.outputPath("03-split-top-bottom.png") });

  // Test returning Live Timer to chat via keyboard-reachable Return to Chat button
  await page.getByTestId("window-back-to-chat:win-live").click();
  const restoredFrame = page.frameLocator('[data-testid="html-frame:win-live"]');
  await expect(restoredFrame.locator("#note")).toHaveValue("state persists");
  expect(getFrameFetches()).toBe(1);

  await page.screenshot({ path: info.outputPath("04-returned-inline.png") });
});

test("2. folded vs expanded inline window with status pill", async ({ page }, info) => {
  await page.setViewportSize({ width: 1100, height: 750 });
  await setupMockSession(page, [
    { id: "win-live", title: "Live Timer", status: "generating", html: LIVE_COUNTER_HTML, height: 160 },
  ]);

  const inlineFrame = page.frameLocator('[data-testid="html-frame:win-live"]');
  await expect
    .poll(async () => Number(await inlineFrame.locator("#count").textContent()))
    .toBeGreaterThanOrEqual(2);

  await page.screenshot({ path: info.outputPath("05-expanded-inline.png") });

  await page.locator('[data-testid="window-fold:win-live"]').click({ timeout: 5000 });
  const foldWrap = page.locator('[data-testid="chat-window:win-live"] .chat-window-fold');
  await expect(foldWrap).toHaveClass(/is-folded/);
  await page.waitForTimeout(300);

  await page.screenshot({ path: info.outputPath("06-folded-inline.png") });
});

test("3. multi-pane 4 splits in a tighter viewport without spillover", async ({ page }, info) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await setupMockSession(page, [
    { id: "win-a", title: "Pane Alpha", html: SIMPLE_HTML("Pane Alpha", "#faf8f5"), height: 120 },
    { id: "win-b", title: "Pane Beta", html: SIMPLE_HTML("Pane Beta", "#f3f6f8"), height: 120 },
    { id: "win-c", title: "Pane Gamma", html: SIMPLE_HTML("Pane Gamma", "#f8f4f0"), height: 120 },
  ]);

  // Open all 3 as tabs and split into 4 panes (Chat + Alpha + Beta + Gamma)
  await page.locator('[data-testid="chat-window:win-a"] [data-testid="window-open-as-tab"]').click();
  await dragTab(page, "Pane Alpha", 1240, 400);
  await expect(page.locator(".flexlayout__splitter")).toHaveCount(1);

  await page.locator('[data-testid="chat-window:win-b"] [data-testid="window-open-as-tab"]').click();
  await dragTab(page, "Pane Beta", 960, 740);
  await expect(page.locator(".flexlayout__splitter")).toHaveCount(2);

  await page.locator('[data-testid="chat-window:win-c"] [data-testid="window-open-as-tab"]').click();
  await dragTab(page, "Pane Gamma", 1268, 220);
  await expect(page.locator(".flexlayout__splitter")).toHaveCount(3);

  // Shrink to tighter viewport
  await page.setViewportSize({ width: 820, height: 560 });
  await page.waitForTimeout(200);
  await page.screenshot({ path: info.outputPath("07-multipane-tight.png") });

  const maxRight = await page
    .locator(".flexlayout__tabset")
    .evaluateAll((els) => Math.max(...els.map((e) => e.getBoundingClientRect().right)));
  expect(maxRight).toBeLessThanOrEqual(821);

  const maxBottom = await page
    .locator(".flexlayout__tabset")
    .evaluateAll((els) => Math.max(...els.map((e) => e.getBoundingClientRect().bottom)));
  expect(maxBottom).toBeLessThanOrEqual(561);

  const spill = await page.locator(".window-card .window-title").evaluateAll((bars) =>
    bars.flatMap((bar) =>
      [...bar.querySelectorAll("button")].filter(
        (b) => b.getBoundingClientRect().right > bar.getBoundingClientRect().right + 1,
      ),
    ).length,
  );
  expect(spill).toBe(0);

  await page.screenshot({ path: info.outputPath("07-multipane-tight.png") });
});
