import path from "node:path";
import { expect, test } from "@playwright/test";

const PROOF_DIR = process.env.QUIXOTE_PROOF_DIR || "";
const HUGE_HEREDOC = `cat << 'EOF' > /tmp/castle.html\n${"<div>castle-wall-segment-0123456789</div>\n".repeat(260)}EOF`;

test("10 KB permission command stays compact & scrollable with crisp 1-line banner", async ({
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
        state: "WaitingPermission",
        reason: `Waiting for permission: ${HUGE_HEREDOC}`,
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-perm",
        messages: [
          {
            id: "u1",
            role: "user",
            text: "Create a 3D castle html file",
            timestamp: "2026-12-25T11:47:00.000Z",
          },
        ],
        pendingPermissions: [
          {
            requestId: "perm-huge",
            title: `Run shell command: ${HUGE_HEREDOC.slice(0, 400)}`,
            detail: HUGE_HEREDOC,
            options: [{ optionId: "allow_once", name: "Allow once", kind: "allow_once" }],
          },
        ],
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

  const banner = page.getByTestId("status-banner");
  await expect(banner).toBeVisible();
  await expect(banner).toContainText("Permission needed");
  await expect(banner).not.toContainText("castle-wall-segment");

  const bannerBox = await banner.boundingBox();
  expect(bannerBox).not.toBeNull();
  expect(bannerBox!.height).toBeLessThanOrEqual(64);

  const permDetail = page.locator(".perm-detail");
  await expect(permDetail).toBeVisible();
  const detailBox = await permDetail.boundingBox();
  expect(detailBox).not.toBeNull();
  expect(detailBox!.height).toBeLessThanOrEqual(180);

  const isScrollable = await permDetail.evaluate(
    (el) => el.scrollHeight > el.clientHeight && getComputedStyle(el).overflowY === "auto",
  );
  expect(isScrollable).toBe(true);

  if (PROOF_DIR) {
    await page.evaluate(() => {
      document.documentElement.dataset.theme = "light";
    });
    await page.screenshot({ path: path.join(PROOF_DIR, "permission-compact-light.png") });
    await page.evaluate(() => {
      document.documentElement.dataset.theme = "dark";
    });
    await page.screenshot({ path: path.join(PROOF_DIR, "permission-compact-dark.png") });
  }
});

test("Activity Stack collapses/expands and shows live Thinking timer while Working", async ({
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
        cwd: ".",
        sessionId: "sess-stack",
        messages: [
          {
            id: "u1",
            role: "user",
            text: "Build a 3D castle",
            timestamp: "2026-12-25T11:47:00.000Z",
          },
          {
            id: "t1",
            role: "thought",
            text: "Planning the castle geometry and projection",
            timestamp: "2026-12-25T11:47:02.000Z",
          },
          {
            id: "tool1",
            role: "tool",
            text: "Creating /Users/shchattrath/.copilot/session-state/abc/files/castle.html",
            timestamp: "2026-12-25T11:47:04.000Z",
            toolCallId: "tc-1",
            toolKind: "edit",
            toolStatus: "completed",
          },
          {
            id: "info1",
            role: "assistant",
            text: "Info: /Users/shchattrath/.copilot/session-state/abc/files/castle.html",
            timestamp: "2026-12-25T11:47:05.000Z",
          },
          {
            id: "tool2",
            role: "tool",
            text: 'qx win html --id castle --title "3D Castle" --file castle.html',
            timestamp: "2026-12-25T11:47:06.000Z",
            toolCallId: "tc-2",
            toolKind: "execute",
            toolStatus: "completed",
          },
          {
            id: "a1",
            role: "assistant",
            text: "Here is your 3D castle.",
            timestamp: "2026-12-25T11:47:08.000Z",
          },
          {
            id: "u2",
            role: "user",
            text: "Now add a moat",
            timestamp: "2026-12-25T11:48:00.000Z",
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

  // First turn's 4 activity items are grouped into one collapsed ActivityStack
  const stack = page.getByTestId("activity-stack:t1");
  await expect(stack).toBeVisible();
  const toggle = stack.locator("button.activity-stack-toggle");
  await expect(toggle).toHaveAttribute("aria-expanded", "false");
  await expect(toggle).toContainText("4 steps");
  await expect(toggle).toContainText("qx win html");

  // Expand to inspect all 4 steps
  await toggle.click();
  await expect(toggle).toHaveAttribute("aria-expanded", "true");
  await expect(stack.locator("ol.activity-stack-list li")).toHaveCount(4);
  await expect(stack).toContainText("castle.html");

  // Final assistant reply stays standalone outside the stack
  await expect(page.getByTestId("message:assistant:a1")).toContainText("Here is your 3D castle.");

  // Second turn is Working with no thought/tool chunks yet -> live "Thinking… Xs" bar
  const liveThinking = page.getByTestId("activity-stack:thinking-live");
  await expect(liveThinking).toBeVisible();
  await expect(liveThinking).toContainText(/Thinking… \d+s/);

  if (PROOF_DIR) {
    await page.evaluate(() => {
      document.documentElement.dataset.theme = "light";
    });
    await page.screenshot({ path: path.join(PROOF_DIR, "activity-stack-light.png") });
    await page.evaluate(() => {
      document.documentElement.dataset.theme = "dark";
    });
    await page.screenshot({ path: path.join(PROOF_DIR, "activity-stack-dark.png") });
  }
});

test("Composer stays enabled and interrupts via POST /api/session/prompt while Working or Stalled", async ({
  page,
}) => {
  const sentPrompts: string[] = [];
  let currentState: "Working" | "Stalled" | "Offline" = "Working";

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
        state: currentState,
        reason: currentState === "Stalled" ? "No output for 45s" : null,
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-interrupt",
        messages: [
          {
            id: "u1",
            role: "user",
            text: "First long task",
            timestamp: "2026-12-25T11:47:00.000Z",
          },
        ],
        pendingPermissions: [],
      }),
    }),
  );

  await page.route("**/api/session/prompt", async (route) => {
    const body = route.request().postDataJSON() as { text: string };
    sentPrompts.push(body.text);
    await route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({ ok: true }),
    });
  });

  await page.route("**/api/events", (route) =>
    route.fulfill({
      status: 200,
      headers: { "content-type": "text/event-stream", "cache-control": "no-cache" },
      body: ": connected\n\n",
    }),
  );

  await page.goto("/");

  const input = page.getByTestId("chat-input");
  const sendBtn = page.getByTestId("chat-send");
  const cancelBtn = page.getByTestId("chat-cancel");

  // Enabled while Working
  await expect(input).toBeEnabled();
  await expect(cancelBtn).toBeVisible();
  await input.fill("Interrupt while working");
  await expect(sendBtn).toBeEnabled();
  await sendBtn.click();
  await expect.poll(() => sentPrompts).toEqual(["Interrupt while working"]);

  // Enabled while Stalled
  currentState = "Stalled";
  await page.reload();
  await expect(input).toBeEnabled();
  await input.fill("Interrupt while stalled");
  await expect(sendBtn).toBeEnabled();
  await sendBtn.click();
  await expect.poll(() => sentPrompts).toEqual([
    "Interrupt while working",
    "Interrupt while stalled",
  ]);

  // Disabled when Offline
  currentState = "Offline";
  await page.reload();
  await expect(input).toBeDisabled();
  await expect(sendBtn).toBeDisabled();
});
