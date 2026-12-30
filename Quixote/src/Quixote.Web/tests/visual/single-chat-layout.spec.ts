import path from "node:path";
import { expect, test, type Page } from "@playwright/test";
import { mockHost } from "../simulation/mock-host";

const PROOF_DIR = process.env.QUIXOTE_PROOF_DIR || "";
if (PROOF_DIR) test.use({ video: "on" });

async function openChat(page: Page, state = "Ready") {
  await page.addInitScript(() => {
    class SessionEvents extends EventTarget {
      constructor() {
        super();
        Object.assign(window, { sessionEvents: this });
      }
      close() {}
    }
    Object.assign(window, { EventSource: SessionEvents });
  });
  await page.route("**/api/health", (route) =>
    route.fulfill({
      json: { providers: [{ id: "claude", displayName: "Claude" }, { id: "copilot", displayName: "Copilot" }] },
    }),
  );
  await page.route("**/api/session", (route) =>
    route.fulfill({ json: { sessionId: "s", state, providerId: "copilot", messages: [], pendingPermissions: [] } }),
  );
  await page.goto("/");
  await expect(page.getByTestId("connection-status")).toHaveAttribute("data-state", state);
  return (id: string) =>
    page.evaluate((id) => {
      const { sessionEvents } = window as unknown as { sessionEvents: EventTarget };
      const data = { id, title: `Report ${id}`, kind: "app", content: "<h1>Report</h1>" };
      sessionEvents.dispatchEvent(new MessageEvent("window.open", { data: JSON.stringify(data) }));
    }, id);
}

async function proof(page: Page, name: string) {
  if (!PROOF_DIR) return;
  for (const [size, width] of [["desktop", 900], ["narrow", 420]] as const) {
    await page.setViewportSize({ width, height: 720 });
    for (const theme of ["light", "dark"]) {
      await page.evaluate((t) => (document.documentElement.dataset.theme = t), theme);
      await page.screenshot({ path: path.join(PROOF_DIR, `${name}-${size}-${theme}.png`), animations: "disabled" });
    }
  }
}

test("a single chat has no rail or tabs", async ({ page }) => {
  await openChat(page);
  await expect(page.getByTestId("workspace-sidebar")).toHaveCount(0);
  await expect(page.getByRole("tab")).toHaveCount(0);
  await expect(page.getByTestId("provider-select").locator('[aria-pressed="true"]')).toHaveAttribute("value", "copilot");
  const pane = await page.locator(".workspace-chat-pane").boundingBox();
  expect(pane!.x).toBe(0); // the chat list is inside the Chat tab
  expect((await page.getByTestId("message-list").boundingBox())!.x).toBe(138); // 58px chat list, 80px margin
  await proof(page, "single-chat");
});

test("tabs appear with another window and plain chat returns after the last one closes", async ({ page }) => {
  const openWindow = await openChat(page);
  await openWindow("a");
  await openWindow("b");
  await expect(page.getByRole("tab")).toHaveCount(3);
  await expect(page.getByTestId("workspace-sidebar")).toHaveCount(0);
  await proof(page, "with-windows");

  await page.getByRole("button", { name: "Close Report b" }).first().click();
  await expect(page.getByRole("tab", { name: "Report a" })).toBeFocused();
  await page.getByRole("tab", { name: "Report a" }).hover();
  await page.mouse.down();
  await page.mouse.move(900, 400, { steps: 5 });
  await page.mouse.move(page.viewportSize()!.width - 20, 400, { steps: 5 });
  await page.mouse.up();
  await expect(page.locator(".flexlayout__splitter")).toHaveCount(1);
  await page.getByRole("button", { name: "Close Report a" }).first().click();
  await expect(page.getByRole("tab")).toHaveCount(0);
  await expect(page.locator(".flexlayout__splitter")).toHaveCount(0);
  await expect(page.getByTestId("chat-input")).toBeFocused();
});

test("focus is not lost when the session cannot send yet after the last tab closes", async ({ page }) => {
  const openWindow = await openChat(page, "Starting");
  await openWindow("a");
  await page.getByRole("button", { name: "Close Report a" }).first().click();
  await expect(page.getByTestId("chat-input")).toBeFocused();
});

test("the provider picker keeps the picked provider while a send starts the session", async ({ page }) => {
  const host = await mockHost(page, "Offline");
  Object.assign(host.world.session, { providerId: "other" });
  host.world.holdPrompt = true;
  await page.reload();
  await page.getByTestId("connection-status").and(page.locator('[data-state="Offline"]')).waitFor();
  await page.getByTestId("provider-select").locator('[value="claude"]').click();
  const prompt = page.waitForRequest("**/api/session/prompt");
  await page.getByTestId("chat-input").fill("hi");
  await page.getByTestId("chat-input").press("Enter");
  expect((await prompt).postDataJSON()).toMatchObject({ providerId: "claude" });
});
