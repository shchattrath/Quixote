import { expect, test } from "@playwright/test";

const LIVE_COUNTER_HTML = `<!doctype html>
<html>
<body style="font-family:sans-serif;padding:12px;">
  <div id="count">0</div>
  <input id="note" placeholder="type here" />
  <script>
    window.__c = 0;
    setInterval(() => {
      window.__c += 1;
      document.getElementById('count').textContent = String(window.__c);
    }, 100);
  </script>
</body>
</html>`;

async function openLiveInlineWindow(page: import("@playwright/test").Page) {
  let frameFetches = 0;
  const now = "2026-12-30T20:00:00Z";
  const winRecord = {
    id: "win-live",
    type: "html",
    title: "Live Timer",
    status: "ready",
    version: 1,
    payload: { html: LIVE_COUNTER_HTML, height: 180 },
    frameToken: "tok",
    createdAt: now,
    updatedAt: now,
  };

  await page.route("**/api/health", (route) =>
    route.fulfill({ json: { status: "ok", providers: [{ id: "copilot", displayName: "GitHub Copilot" }] } }),
  );
  await page.route("**/api/threads", (route) =>
    route.fulfill({ json: { defaultThreadId: "", threads: [] } }),
  );
  await page.route("**/api/windows", (route) => route.fulfill({ json: [winRecord] }));
  await page.route("**/api/windows/**", async (route) => {
    const url = route.request().url();
    if (url.includes("/frame")) {
      frameFetches += 1;
      await route.fulfill({ contentType: "text/html", body: LIVE_COUNTER_HTML });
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
        sessionId: "sess-live",
        windows: { "win-live": winRecord },
        messages: [
          {
            id: "msg-win-live",
            role: "window",
            text: "Live Timer",
            windowId: "win-live",
            timestamp: now,
          },
        ],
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

test("moving a live window inline -> docked -> inline preserves iframe state without reload", async ({ page }) => {
  await page.setViewportSize({ width: 1200, height: 800 });
  const { getFrameFetches } = await openLiveInlineWindow(page);

  const inlineFrame = page.frameLocator('[data-testid="html-frame:win-live"]');
  await inlineFrame.locator("#note").fill("survives move");
  await expect
    .poll(async () => Number(await inlineFrame.locator("#count").textContent()))
    .toBeGreaterThanOrEqual(2);
  const countBeforeDock = Number(await inlineFrame.locator("#count").textContent());
  expect(getFrameFetches()).toBe(1);

  // Move inline -> docked tab
  await page.getByTestId("window-open-as-tab").click();
  const dockedFrame = page.frameLocator('[data-testid="subwindow-iframe-win-live"]');
  await expect(dockedFrame.locator("#note")).toHaveValue("survives move");
  const countWhileDocked = Number(await dockedFrame.locator("#count").textContent());
  expect(countWhileDocked).toBeGreaterThanOrEqual(countBeforeDock);
  expect(getFrameFetches()).toBe(1);

  // Move docked -> inline via Return to Chat
  await page.getByTestId("window-back-to-chat:win-live").click();
  const restoredFrame = page.frameLocator('[data-testid="html-frame:win-live"]');
  await expect(restoredFrame.locator("#note")).toHaveValue("survives move");
  const countAfterReturn = Number(await restoredFrame.locator("#count").textContent());
  expect(countAfterReturn).toBeGreaterThanOrEqual(countWhileDocked);
  expect(getFrameFetches()).toBe(1);
});

test("folding an inline window marks it inert while keeping the live timer running", async ({ page }) => {
  await page.setViewportSize({ width: 1200, height: 800 });
  const { getFrameFetches } = await openLiveInlineWindow(page);

  const inlineFrame = page.frameLocator('[data-testid="html-frame:win-live"]');
  await expect
    .poll(async () => Number(await inlineFrame.locator("#count").textContent()))
    .toBeGreaterThanOrEqual(2);
  const beforeFold = Number(await inlineFrame.locator("#count").textContent());

  const foldBtn = page.getByTestId("window-fold:win-live");
  await foldBtn.click();

  const foldWrap = page.locator('[data-testid="chat-window:win-live"] .chat-window-fold');
  await expect(foldWrap).toHaveClass(/is-folded/);
  await expect(foldWrap).toHaveAttribute("aria-hidden", "true");
  expect(await foldWrap.evaluate((el) => (el as HTMLElement & { inert?: boolean }).inert)).toBe(true);

  await page.waitForTimeout(350);
  await foldBtn.click();
  await expect(foldWrap).not.toHaveClass(/is-folded/);
  expect(await foldWrap.evaluate((el) => (el as HTMLElement & { inert?: boolean }).inert)).toBe(false);

  const afterUnfold = Number(await inlineFrame.locator("#count").textContent());
  expect(afterUnfold).toBeGreaterThan(beforeFold);
  expect(getFrameFetches()).toBe(1);
});
