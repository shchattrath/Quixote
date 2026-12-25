import path from "node:path";
import { expect, test } from "@playwright/test";

const PROOF_DIR = process.env.QUIXOTE_PROOF_DIR || "";

test("renders slash-command replies as quiet inline system notes and supports Allow all (session)", async ({
  page,
}) => {
  const prompts: string[] = [];
  const permResponses: Array<{
    requestId: string;
    optionId: string | null;
    allowAllForSession?: boolean;
  }> = [];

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
        reason: "Permission needed",
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-slash",
        messages: [
          {
            id: "u1",
            role: "user",
            text: "/allow-all",
            timestamp: "2026-12-25T11:47:00.000Z",
          },
          {
            id: "a1",
            role: "assistant",
            text: "Auto-approving all tool permissions for this session.",
            timestamp: "2026-12-25T11:47:01.000Z",
          },
          {
            id: "u2",
            role: "user",
            text: "/tmp/build.log is failing, explain why",
            timestamp: "2026-12-25T11:48:00.000Z",
          },
          {
            id: "a2",
            role: "assistant",
            text: "Sure — running the suite now.",
            timestamp: "2026-12-25T11:48:02.000Z",
          },
        ],
        pendingPermissions: [
          {
            requestId: "perm-1",
            title: "Run npm test",
            detail: "npm test",
            options: [
              { optionId: "allow_always", name: "Allow always", kind: "allow_always" },
              { optionId: "allow_once", name: "Allow once", kind: "allow_once" },
            ],
          },
        ],
      }),
    }),
  );

  await page.route("**/api/session/prompt", async (route) => {
    const body = route.request().postDataJSON() as { text: string };
    prompts.push(body.text);
    await route.fulfill({ contentType: "application/json", body: JSON.stringify({ ok: true }) });
  });

  await page.route("**/api/session/permissions/*", async (route) => {
    const requestId = route.request().url().split("/").pop() ?? "";
    const body = route.request().postDataJSON() as {
      optionId: string | null;
      allowAllForSession?: boolean;
    };
    permResponses.push({
      requestId,
      optionId: body.optionId,
      allowAllForSession: body.allowAllForSession,
    });
    await route.fulfill({ contentType: "application/json", body: JSON.stringify({ resolved: true }) });
  });

  await page.route("**/api/events", (route) =>
    route.fulfill({
      status: 200,
      headers: { "content-type": "text/event-stream", "cache-control": "no-cache" },
      body: ": connected\n\n",
    }),
  );

  await page.goto("/");

  // Slash-command reply renders as a quiet inline system note, not a chat bubble
  const slashReply = page.getByTestId("message:assistant:a1");
  await expect(slashReply).toBeVisible();
  await expect(slashReply).toHaveAttribute("data-system-note", "true");
  await expect(slashReply).toHaveClass(/system-note/);

  // Normal assistant reply still renders as a full Markdown bubble
  const normalReply = page.getByTestId("message:assistant:a2");
  await expect(normalReply).toBeVisible();
  await expect(normalReply).toHaveClass(/bubble agent/);

  // Allow all (session) button is visible and does not overflow at 420px
  const allowAllBtn = page.getByTestId("permission-allow-all:perm-1");
  await expect(allowAllBtn).toBeVisible();

  if (PROOF_DIR) {
    await page.evaluate(() => {
      document.documentElement.dataset.theme = "light";
    });
    await page.screenshot({ path: path.join(PROOF_DIR, "slash-notes-allow-all-light.png") });
    await page.evaluate(() => {
      document.documentElement.dataset.theme = "dark";
    });
    await page.screenshot({ path: path.join(PROOF_DIR, "slash-notes-allow-all-dark.png") });
  }

  // Verify 420px narrow viewport has zero horizontal overflow
  await page.setViewportSize({ width: 420, height: 480 });
  const hasOverflow = await page.evaluate(
    () => document.documentElement.scrollWidth > document.documentElement.clientWidth,
  );
  expect(hasOverflow).toBe(false);

  // Clicking Allow all (session) uses session-scoped allow_once without sending a new prompt
  await allowAllBtn.click();
  await expect.poll(() => permResponses).toEqual([
    { requestId: "perm-1", optionId: "allow_once", allowAllForSession: true },
  ]);
  expect(prompts).toEqual([]);
});
