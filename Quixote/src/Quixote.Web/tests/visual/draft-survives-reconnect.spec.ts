import path from "node:path";
import { expect, test, type Page, type Route } from "@playwright/test";

const PROOF_DIR = process.env.QUIXOTE_PROOF_DIR || "";
if (PROOF_DIR) test.use({ video: "on" });

async function openChat(page: Page, state: string) {
  await page.addInitScript(() => {
    class SessionEvents extends EventTarget {
      onopen: (() => void) | null = null;
      onerror: (() => void) | null = null;
      constructor() {
        super();
        Object.assign(window, { sessionEvents: this });
      }
      close() {}
    }
    Object.assign(window, { EventSource: SessionEvents });
  });
  const prompts: Route[] = [];
  await page.route("**/api/health", (route) =>
    route.fulfill({ json: { providers: [{ id: "claude", displayName: "Claude" }] } }),
  );
  await page.route("**/api/session", (route) =>
    route.fulfill({ json: { sessionId: "s", state, providerId: "claude", messages: [], pendingPermissions: [] } }),
  );
  await page.route("**/api/session/prompt", (route) => {
    prompts.push(route); // held until the test releases it
  });
  await page.goto("/");
  await expect(page.getByTestId("connection-status")).toHaveAttribute("data-state", state);

  const emit = (type: "open" | "error" | "state", next?: string) =>
    page.evaluate(
      ([type, next]) => {
        const source = (window as unknown as { sessionEvents: EventTarget & Record<string, () => void> })
          .sessionEvents;
        if (type === "state") {
          source.dispatchEvent(new MessageEvent("state", { data: JSON.stringify({ state: next }) }));
        } else source[`on${type}`]();
      },
      [type, next ?? ""] as const,
    );
  return { prompts, emit };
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

test("typing works while Starting but nothing is sent", async ({ page }) => {
  const { prompts } = await openChat(page, "Starting");
  const input = page.getByTestId("chat-input");
  await input.fill("keep me");
  await input.press("Enter");
  await expect(input).toHaveValue("keep me");
  await expect(page.getByTestId("chat-send")).toBeDisabled();
  expect(prompts).toHaveLength(0);
  await proof(page, "starting-draft");
});

for (const state of ["Offline", "Error"]) {
  test(`a draft typed while ${state} waits for the user, then one send starts the session`, async ({ page }) => {
    const { prompts, emit } = await openChat(page, state);
    const input = page.getByTestId("chat-input");
    await input.fill("keep me");
    await emit("error");
    await input.press("Enter");
    await expect(page.getByTestId("chat-send")).toBeDisabled();
    await emit("open");
    await expect(page.getByTestId("chat-send")).toBeEnabled();
    await expect(input).toHaveValue("keep me");
    expect(prompts).toHaveLength(0);
    await input.press("Enter");
    await expect.poll(() => prompts.length).toBe(1);
    expect(prompts[0].request().postDataJSON()).toEqual({ text: "keep me", providerId: "claude", cwd: "." });
  });
}

test("draft survives two reconnects and a failed send, including edits during the request", async ({ page }) => {
  const { prompts, emit } = await openChat(page, "Ready");
  const input = page.getByTestId("chat-input");
  await input.fill("first idea");
  for (let i = 0; i < 2; i++) {
    await emit("error");
    await expect(page.getByTestId("chat-send")).toBeDisabled();
    await input.press("Enter");
    await emit("open");
    await expect(page.getByTestId("chat-send")).toBeEnabled();
  }
  await expect(input).toHaveValue("first idea");
  expect(prompts).toHaveLength(0);

  await input.press("Enter");
  await expect.poll(() => prompts.length).toBe(1);
  await expect(input).toBeEnabled();
  await input.fill("typed meanwhile");
  await prompts[0].fulfill({ status: 500, json: { error: "send failed" } });
  await expect(input).toHaveValue("first idea\ntyped meanwhile");
  expect(prompts).toHaveLength(1);
  await proof(page, "failed-send");
});
