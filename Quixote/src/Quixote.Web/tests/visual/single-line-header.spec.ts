import path from "node:path";
import { expect, test } from "@playwright/test";

const PROOF_DIR = process.env.QUIXOTE_PROOF_DIR || "";

test("header stays strictly single-line with zero overflow across wide, medium, and narrow widths", async ({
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
        cwd: "/Users/shchattrath/Quixote",
        sessionId: "sess-header",
        messages: [
          {
            id: "u1",
            role: "user",
            text: "Check header layout",
            timestamp: "2026-12-25T11:47:00.000Z",
          },
          {
            id: "a1",
            role: "assistant",
            text: "Header controls stay on a single row at every viewport width.",
            timestamp: "2026-12-25T11:47:02.000Z",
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
  await expect(page.getByTestId("connection-status")).toHaveAttribute("data-state", "Working");
  await expect(page.getByTestId("session-start")).toHaveCount(0);
  await expect(page.getByTestId("session-stop")).toHaveCount(0);

  const widths = [1280, 768, 420, 360];
  for (const width of widths) {
    await page.setViewportSize({ width, height: 680 });

    const headerBox = await page.locator("header.overlay-topbar").boundingBox();
    expect(headerBox).not.toBeNull();
    expect(headerBox!.height).toBeLessThan(76);

    const locators = [
      page.locator("header.overlay-topbar strong"),
      page.getByTestId("connection-status"),
      page.getByTestId("provider-select"),
      page.getByTestId("cwd-input"),
    ];

    const boxes = await Promise.all(locators.map((loc) => loc.boundingBox()));
    for (const box of boxes) {
      expect(box).not.toBeNull();
      expect(box!.x + box!.width).toBeLessThanOrEqual(width + 0.5);
    }

    const firstCenterY = boxes[0]!.y + boxes[0]!.height / 2;
    for (const box of boxes.slice(1)) {
      const centerY = box!.y + box!.height / 2;
      expect(Math.abs(centerY - firstCenterY)).toBeLessThan(4);
    }

    const hasHorizontalOverflow = await page.evaluate(
      () => document.documentElement.scrollWidth > document.documentElement.clientWidth,
    );
    expect(hasHorizontalOverflow).toBe(false);

    if (PROOF_DIR && width === 1280) {
      await page.evaluate(() => {
        document.documentElement.dataset.theme = "light";
      });
      await page.screenshot({ path: path.join(PROOF_DIR, "single-line-header-light.png") });
      await page.evaluate(() => {
        document.documentElement.dataset.theme = "dark";
      });
      await page.screenshot({ path: path.join(PROOF_DIR, "single-line-header-dark.png") });
      await page.evaluate(() => {
        document.documentElement.dataset.theme = "light";
      });
    }

    if (PROOF_DIR && width === 360) {
      await page.screenshot({ path: path.join(PROOF_DIR, "single-line-header-narrow-360.png") });
    }
  }
});
