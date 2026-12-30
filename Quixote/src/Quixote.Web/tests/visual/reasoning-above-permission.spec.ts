import path from "node:path";
import { expect, test } from "@playwright/test";

const PROOF_DIR = process.env.QUIXOTE_PROOF_DIR || "";

test("keeps latest agent reasoning visible above permission card across sequential WaitingPermission prompts", async ({
  page,
}) => {
  await page.addInitScript(() => {
    const listeners: Record<string, Array<(e: MessageEvent) => void>> = {};
    class FakeEventSource {
      onopen: (() => void) | null = null;
      onerror: (() => void) | null = null;
      constructor() {
        (window as unknown as { __emitSse: (type: string, data: unknown) => void }).__emitSse = (
          type,
          data,
        ) => {
          for (const fn of listeners[type] ?? []) {
            fn({ data: JSON.stringify(data) } as MessageEvent);
          }
        };
        setTimeout(() => this.onopen?.(), 0);
      }
      addEventListener(type: string, fn: (e: MessageEvent) => void) {
        listeners[type] = listeners[type] ?? [];
        listeners[type].push(fn);
      }
      close() {}
    }
    (window as unknown as { EventSource: typeof FakeEventSource }).EventSource = FakeEventSource;
  });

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
        sessionId: "sess-reasoning-perm",
        messages: [
          {
            id: "u1",
            role: "user",
            text: "Clean up stale build files and run tests",
            timestamp: "2026-12-25T11:47:00.000Z",
          },
          {
            id: "t1",
            role: "thought",
            text: "First I need to remove the stale dist/ cache so the test run validates a clean build.",
            timestamp: "2026-12-25T11:47:01.000Z",
          },
          {
            id: "tool1",
            role: "tool",
            text: "rm -rf dist/",
            timestamp: "2026-12-25T11:47:02.000Z",
            toolCallId: "tc-1",
            toolKind: "execute",
            toolStatus: "pending",
          },
        ],
        pendingPermissions: [
          {
            requestId: "perm-1",
            title: "Run rm -rf dist/",
            detail: "rm -rf dist/",
            options: [{ optionId: "allow_once", name: "Allow once", kind: "allow_once" }],
          },
        ],
      }),
    }),
  );

  await page.goto("/");

  // Reasoning strip is visible directly above the permission card even though the latest item is a tool call
  await expect(page.getByTestId("message:thought:t1")).toBeVisible();
  // Folding the live card keeps the latest reasoning above the request.
  await page.getByTestId("activity-stack:t1").locator("button.cw-steps-head").click();
  const reasoning = page.getByTestId("activity-stack-reasoning");
  const permCard = page.getByTestId("permission-card:perm-1");
  await expect(reasoning).toBeVisible();
  await expect(reasoning).toContainText("remove the stale dist/ cache");
  await expect(permCard).toBeVisible();

  const [reasoningBox, permBox] = await Promise.all([
    reasoning.boundingBox(),
    permCard.boundingBox(),
  ]);
  expect(reasoningBox).not.toBeNull();
  expect(permBox).not.toBeNull();
  expect(reasoningBox!.y + reasoningBox!.height).toBeLessThanOrEqual(permBox!.y + 2);
  expect(reasoningBox!.height).toBeLessThanOrEqual(110);

  if (PROOF_DIR) {
    await page.evaluate(() => {
      document.documentElement.dataset.theme = "light";
    });
    await page.screenshot({ path: path.join(PROOF_DIR, "reasoning-above-permission-light.png") });
    await page.evaluate(() => {
      document.documentElement.dataset.theme = "dark";
    });
    await page.screenshot({ path: path.join(PROOF_DIR, "reasoning-above-permission-dark.png") });
  }

  // Sequential second permission updates the reasoning strip live
  await page.evaluate(() => {
    const emit = (window as unknown as { __emitSse: (t: string, d: unknown) => void }).__emitSse;
    emit("permission_resolved", { requestId: "perm-1", optionId: "allow_once" });
    emit("thought_chunk", {
      messageId: "t2",
      text: "Dist is clean. Now running the full Playwright suite to verify no regressions.",
    });
    emit("permission_requested", {
      requestId: "perm-2",
      title: "Run npx playwright test",
      detail: "npx playwright test",
      options: [{ optionId: "allow_once", name: "Allow once", kind: "allow_once" }],
    });
  });

  await expect(reasoning).toContainText("Now running the full Playwright suite");
  await expect(page.getByTestId("permission-card:perm-2")).toBeVisible();

  // Verify 420px narrow viewport has zero horizontal overflow
  await page.setViewportSize({ width: 420, height: 480 });
  const hasOverflow = await page.evaluate(
    () => document.documentElement.scrollWidth > document.documentElement.clientWidth,
  );
  expect(hasOverflow).toBe(false);
});
