import { expect, test } from "@playwright/test";
import { keepStreamOpen } from "./open-stream";

function mockHealth(page: import("@playwright/test").Page) {
  return page.route("**/api/health", (route) =>
    route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        status: "ok",
        providers: [{ id: "copilot", displayName: "Copilot", available: true }],
      }),
    }),
  );
}

test("chat renders inline error cards for failed-to-load and missing window folders without breaking chat", async ({
  page,
}) => {
  await keepStreamOpen(page);
  await mockHealth(page);
  await page.route("**/api/session*", (route) =>
    route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        state: "Ready",
        reason: null,
        providerId: "copilot",
        workingDirectory: "/tmp/quixote",
        messages: [
          {
            id: "m1",
            role: "window",
            text: "Broken Manifest Window",
            windowId: "w_broken",
            timestamp: "2026-12-30T20:00:00Z",
          },
          {
            id: "m2",
            role: "window",
            text: "Missing Folder Window",
            windowId: "w_missing",
            timestamp: "2026-12-30T20:00:01Z",
          },
        ],
        windows: [
          {
            id: "w_broken",
            type: "html",
            title: "Broken Manifest Window",
            loadError: "window.json: forbidden field 'host'",
            payload: {},
            updatedAt: "2026-12-30T20:00:00Z",
          },
        ],
        activity: [],
        pendingPermissions: [],
        activePlan: null,
      }),
    }),
  );

  await page.goto("/");

  const brokenCard = page.getByTestId("window-load-error-w_broken");
  await expect(brokenCard).toBeVisible();
  await expect(brokenCard).toHaveAttribute("role", "alert");
  await expect(brokenCard).toContainText("Broken Manifest Window");
  await expect(brokenCard).toContainText("window.json: forbidden field 'host'");

  const missingCard = page.getByTestId("window-load-error-w_missing");
  await expect(missingCard).toBeVisible();
  await expect(missingCard).toHaveAttribute("role", "alert");
  await expect(missingCard).toContainText("Missing Folder Window");
  await expect(missingCard).toContainText("missing or could not be loaded");

  // Chat composer stays usable alongside broken window cards.
  const composer = page.locator("textarea").first();
  await expect(composer).toBeEnabled();
  await composer.fill("Still able to chat");
  await expect(composer).toHaveValue("Still able to chat");
});

test("manifest-only republish reloads the iframe when renderIdentity changes", async ({
  page,
}) => {
  await page.addInitScript(() => {
    const sources: EventTarget[] = [];
    class ControlledEventSource extends EventTarget {
      onmessage: ((ev: MessageEvent) => void) | null = null;
      constructor() {
        super();
        sources.push(this);
      }
      close() {}
    }
    Object.assign(window, {
      EventSource: ControlledEventSource,
      __emitSse: (eventName: string, payload: unknown) => {
        const data = JSON.stringify(payload);
        for (const src of sources) {
          const ev = new MessageEvent(eventName, { data });
          src.dispatchEvent(ev);
          if (eventName === "message") (src as ControlledEventSource).onmessage?.(ev);
        }
      },
    });
  });

  await mockHealth(page);

  let frameLoadCount = 0;
  const frameSrcs: string[] = [];

  await page.route("**/api/windows/w_folder/frame*", (route) => {
    frameLoadCount += 1;
    frameSrcs.push(route.request().url());
    return route.fulfill({
      status: 200,
      contentType: "text/html; charset=utf-8",
      body: `<!doctype html><html><body><div id="load-num">load-${frameLoadCount}</div></body></html>`,
    });
  });

  const baseWindow = {
    id: "w_folder",
    type: "html",
    title: "Folder App",
    contentHash: "hash-v1",
    libs: [] as string[],
    frameToken: "tok-1",
    internetApproved: false,
    payload: { html: "<div>same-html</div>", height: 180 },
    updatedAt: "2026-12-30T20:00:00Z",
  };

  await page.route("**/api/session*", (route) =>
    route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        state: "Ready",
        reason: null,
        providerId: "copilot",
        workingDirectory: "/tmp/quixote",
        messages: [
          {
            id: "m1",
            role: "window",
            text: "Folder App",
            windowId: "w_folder",
            timestamp: "2026-12-30T20:00:00Z",
          },
        ],
        windows: [baseWindow],
        activity: [],
        pendingPermissions: [],
        activePlan: null,
      }),
    }),
  );

  await page.goto("/");

  const frame = page.frameLocator('iframe[title="Folder App"]');
  await expect(frame.locator("#load-num")).toHaveText("load-1");
  expect(frameLoadCount).toBe(1);

  // Republish with identical HTML but a new contentHash + libs (manifest-only change).
  await page.evaluate((updatedWindow) => {
    (window as unknown as { __emitSse: (e: string, p: unknown) => void }).__emitSse(
      "window_patched",
      updatedWindow,
    );
  }, {
    ...baseWindow,
    contentHash: "hash-v2",
    libs: ["chart"],
    updatedAt: "2026-12-30T20:00:05Z",
  });

  await expect(frame.locator("#load-num")).toHaveText("load-2");
  expect(frameLoadCount).toBe(2);
  expect(frameSrcs[0]).not.toBe(frameSrcs[1]);
});
