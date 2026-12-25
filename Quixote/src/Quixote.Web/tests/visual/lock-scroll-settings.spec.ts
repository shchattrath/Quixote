import path from "node:path";
import { expect, test } from "@playwright/test";

const PROOF_DIR = process.env.QUIXOTE_PROOF_DIR || "";

test("locks outer window scroll with long transcript and toggles theme from bottom-left Settings", async ({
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

  const messages = Array.from({ length: 24 }, (_, idx) => ({
    id: `m-${idx}`,
    role: idx % 2 === 0 ? "user" : "assistant",
    text:
      idx % 2 === 0
        ? `User prompt #${idx / 2 + 1}: explain how the layout scroll container stays pinned.`
        : `Assistant response #${Math.floor(idx / 2) + 1}: Only the inner transcript scrolls while the header, composer, and bottom-left Settings button remain anchored inside the viewport.`,
    timestamp: `2026-12-25T11:${String(idx).padStart(2, "0")}:00.000Z`,
  }));

  await page.route("**/api/session", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        state: "Ready",
        reason: null,
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-scroll",
        messages,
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

  await page.setViewportSize({ width: 1280, height: 720 });
  await page.goto("/");
  await expect(page.getByTestId("message:assistant:m-23")).toBeVisible();

  // Outer document must not scroll even with a long transcript
  const scrollMetrics = await page.evaluate(() => {
    window.scrollTo(0, 500);
    const thread = document.querySelector(".chat-thread") as HTMLElement | null;
    return {
      docScrollHeight: document.documentElement.scrollHeight,
      docClientHeight: document.documentElement.clientHeight,
      windowScrollY: window.scrollY,
      threadScrollHeight: thread?.scrollHeight ?? 0,
      threadClientHeight: thread?.clientHeight ?? 0,
    };
  });

  expect(scrollMetrics.docScrollHeight).toBeLessThanOrEqual(scrollMetrics.docClientHeight);
  expect(scrollMetrics.windowScrollY).toBe(0);
  expect(scrollMetrics.threadScrollHeight).toBeGreaterThan(scrollMetrics.threadClientHeight);

  // Header and composer remain pinned inside the viewport
  const headerBox = await page.locator("header.topbar").boundingBox();
  const composerBox = await page.locator("footer.composer").boundingBox();
  expect(headerBox).not.toBeNull();
  expect(composerBox).not.toBeNull();
  expect(headerBox!.y).toBeGreaterThanOrEqual(0);
  expect(composerBox!.y + composerBox!.height).toBeLessThanOrEqual(720.5);

  // Theme toggle is no longer in the top header
  await expect(page.locator("header.topbar").getByRole("switch")).toHaveCount(0);
  await expect(page.locator("header.topbar").getByRole("button", { name: /Switch to/i })).toHaveCount(0);

  // Bottom-left gear button opens Settings popover
  const settingsBtn = page.getByTestId("settings-button");
  await expect(settingsBtn).toBeVisible();
  const btnBox = await settingsBtn.boundingBox();
  expect(btnBox).not.toBeNull();
  expect(btnBox!.x).toBeLessThan(60);
  expect(btnBox!.y + btnBox!.height).toBeGreaterThan(640);

  await settingsBtn.click();
  const panel = page.getByTestId("settings-panel");
  await expect(panel).toBeVisible();

  const themeSwitch = page.getByTestId("theme-toggle");
  await expect(themeSwitch).toBeFocused();

  // Toggle theme from Settings popover
  const beforeTheme = await page.evaluate(() => document.documentElement.dataset.theme);
  if (PROOF_DIR && beforeTheme === "light") {
    await page.screenshot({ path: path.join(PROOF_DIR, "lock-scroll-settings-light.png") });
  }
  await themeSwitch.click();
  const afterTheme = await page.evaluate(() => document.documentElement.dataset.theme);
  expect(afterTheme).not.toBe(beforeTheme);
  if (PROOF_DIR && afterTheme === "dark") {
    await page.screenshot({ path: path.join(PROOF_DIR, "lock-scroll-settings-dark.png") });
  }

  // Escape closes Settings and returns focus to gear button
  await page.keyboard.press("Escape");
  await expect(panel).toBeHidden();
  await expect(settingsBtn).toBeFocused();

  // Narrow viewport (420px): zero overflow and gear does not overlap composer card
  await page.setViewportSize({ width: 420, height: 640 });
  const narrowCheck = await page.evaluate(() => ({
    overflowX: document.documentElement.scrollWidth > document.documentElement.clientWidth,
    overflowY: document.documentElement.scrollHeight > document.documentElement.clientHeight,
  }));
  expect(narrowCheck.overflowX).toBe(false);
  expect(narrowCheck.overflowY).toBe(false);
  const narrowBtnBox = await settingsBtn.boundingBox();
  const narrowCardBox = await page.locator(".composer-card").boundingBox();
  expect(narrowBtnBox).not.toBeNull();
  expect(narrowCardBox).not.toBeNull();
  expect(narrowBtnBox!.x + narrowBtnBox!.width).toBeLessThanOrEqual(narrowCardBox!.x);
});
