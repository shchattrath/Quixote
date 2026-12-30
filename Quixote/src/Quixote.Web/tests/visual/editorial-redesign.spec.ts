import { keepStreamOpen } from "./open-stream";
import { expect, test } from "@playwright/test";

const BASE_MESSAGES = [
  { id: "m1", role: "user", text: "First prompt", timestamp: "2026-12-25T11:00:00Z" },
  { id: "m2", role: "assistant", text: "First response line.", timestamp: "2026-12-25T11:00:05Z" },
  { id: "m3", role: "user", text: "Second prompt", timestamp: "2026-12-25T11:01:00Z" },
  { id: "m4", role: "assistant", text: "Second response line.", timestamp: "2026-12-25T11:01:05Z" },
  { id: "m5", role: "user", text: "Third prompt", timestamp: "2026-12-25T11:02:00Z" },
  { id: "m6", role: "assistant", text: "Third response line.", timestamp: "2026-12-25T11:02:05Z" },
];

async function mountSession(page: import("@playwright/test").Page) {
  await keepStreamOpen(page);
  await page.route("**/api/health", (route) =>
    route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ ok: true, providers: [{ id: "copilot", name: "Copilot", available: true }] }),
    }),
  );
  await page.route("**/api/session", (route) =>
    route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        state: "Ready",
        providerId: "copilot",
        cwd: "/Users/shchattrath/Quixote",
        messages: BASE_MESSAGES,
        pendingPermissions: [],
        windows: {},
      }),
    }),
  );
  await page.route("**/api/session/events", (route) =>
    route.fulfill({
      status: 200,
      contentType: "text/event-stream",
      body: ": keepalive\n\n",
    }),
  );
  await page.route("**/api/session/prompt", (route) =>
    route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ ok: true }),
    }),
  );
  await page.goto("/");
  await expect(page.getByText("Third response line.")).toBeVisible();
}

test("sending from bottom scrolls new prompt into view; scrolled-up stays put", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 720 });
  await mountSession(page);

  const list = page.getByTestId("message-list");
  // Ensure we start at the bottom.
  await list.evaluate((el) => {
    el.scrollTop = el.scrollHeight;
  });

  const input = page.getByLabel("Prompt");
  await input.fill("Please continue");
  await page.getByRole("button", { name: "Send" }).click();

  const sentMsg = page.getByText("Please continue");
  await expect(sentMsg).toBeVisible();

  const [listBox, msgBox] = await Promise.all([list.boundingBox(), sentMsg.boundingBox()]);
  expect(listBox).not.toBeNull();
  expect(msgBox).not.toBeNull();
  expect(msgBox!.y + msgBox!.height).toBeLessThanOrEqual(listBox!.y + listBox!.height + 1);

  // Now scroll all the way to the top and send another prompt — should NOT yank to bottom.
  await list.evaluate((el) => {
    el.scrollTop = 0;
  });
  await page.waitForTimeout(50);

  await input.fill("Another prompt while scrolled up");
  // The first turn is still running, so this one lines up in the queue.
  await page.getByRole("button", { name: "Queue follow-up" }).click();
  await expect(page.getByText("Another prompt while scrolled up")).toBeAttached();

  const scrollTopAfter = await list.evaluate((el) => el.scrollTop);
  expect(scrollTopAfter).toBe(0);
});

test("reading column stays capped at 720px across 1100px breakpoint and markdown line-height is 1.62", async ({
  page,
}) => {
  await mountSession(page);

  for (const width of [1101, 1100]) {
    await page.setViewportSize({ width, height: 720 });
    // The layout resizes its panes just after the window does.
    await expect.poll(async () => (await page.locator(".chat-thread").boundingBox())!.width).toBe(width - 208); // beside the chat list, inside the Chat tab
    const userBox = await page.locator(".bubble.user").first().boundingBox();
    const composerBox = await page.locator(".composer-card").boundingBox();
    expect(userBox).not.toBeNull();
    expect(composerBox).not.toBeNull();
    expect(userBox!.width).toBeLessThanOrEqual(720.5);
    expect(composerBox!.width).toBeLessThanOrEqual(720.5);
    expect(Math.abs(userBox!.x - composerBox!.x)).toBeLessThanOrEqual(1);
    expect(Math.abs(userBox!.width - composerBox!.width)).toBeLessThanOrEqual(1);
  }

  const lineHeight = await page.locator(".bubble-markdown").first().evaluate((el) => {
    const cs = getComputedStyle(el);
    return parseFloat(cs.lineHeight) / parseFloat(cs.fontSize);
  });
  expect(lineHeight).toBeCloseTo(1.62, 2);
});
