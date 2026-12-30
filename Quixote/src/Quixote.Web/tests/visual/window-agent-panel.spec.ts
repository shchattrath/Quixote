import { expect, test } from "@playwright/test";
import { mockHost } from "../simulation/mock-host";

const base = { hasAgent: true, working: true, queued: 0, error: null, pendingPermissions: [] as object[] };
const messages = [
  { id: "1", role: "user", timestamp: "2026-01-01T10:00:00Z", text: "[Window Action: windowId=w1, action=refresh, revision=1] Refresh the numbers\n{}" },
  { id: "2", role: "thought", timestamp: "2026-01-01T10:00:00Z", text: "The totals come from the sales file, so I will read it first." },
  { id: "3", role: "tool", timestamp: "2026-01-01T10:00:00Z", text: "Read sales.csv", toolStatus: "completed" },
  { id: "4", role: "assistant", timestamp: "2026-01-01T10:00:00Z", text: "Found **12 new rows**. Updating the table now." },
];

for (const [name, width] of [["wide", 1280], ["narrow", 620]] as const) {
  test(`window agent stays tucked away until opened (${name})`, async ({ page }) => {
    await page.setViewportSize({ width, height: 760 });
    const host = await mockHost(page, "Ready");
    let view: object = { ...base, messages };
    const posts: { path: string; body: unknown }[] = [];
    await page.route("**/api/windows/w1/agent**", (route) => {
      const request = route.request();
      if (request.method() === "GET") return route.fulfill({ json: view });
      posts.push({ path: new URL(request.url()).pathname, body: request.postDataJSON() });
      return route.fulfill({ json: { ok: true } });
    });
    await host.emit("window.open", { id: "w1", title: "Sales", kind: "app", content: "<style>body{font:14px/1.5 system-ui,sans-serif;margin:24px}input{font:inherit;padding:6px 10px;border:1px solid #cfc6b5;border-radius:8px;background:transparent;color:inherit}</style><h2>Sales report</h2><input id='note' placeholder='Add a note'>" });

    const button = page.getByTestId("window-agent-button");
    const panel = page.getByTestId("window-agent-panel");
    await expect(button).toContainText("Open chat");
    const warning = page.getByTestId("window-approval-toggle");
    await expect(warning).toHaveCount(0);
    await expect(panel).toHaveCount(0);

    // A permission request changes the button but never opens the panel by itself.
    view = { ...base, messages, pendingPermissions: [{ requestId: "p1", title: "Run a command", detail: "python totals.py", options: [{ optionId: "allow", name: "Allow", kind: "allow_once" }, { optionId: "deny", name: "Deny", kind: "reject_once" }] }] };
    await host.emit("window_agent", { windowId: "w1" });
    await expect(button).toHaveText("Open chat");
    await expect(warning).toBeVisible();
    await expect(page.getByTestId("window-approval-bubble")).toHaveCount(0);
    await expect(panel).toHaveCount(0);

    // Opening the panel must not reload the window.
    const frame = page.getByTestId("subwindow-iframe-w1").contentFrame();
    await frame.locator("#note").fill("kept");
    await button.click();
    await expect(panel.locator("header")).toHaveText("Open chat");
    await expect(panel).toContainText("Refresh the numbers");
    await expect(panel).not.toContainText("Window Action:");
    await expect(frame.locator("#note")).toHaveValue("kept");
    await expect(panel.locator("strong", { hasText: "12 new rows" })).toBeVisible();
    await page.screenshot({ path: `test-results/agent-panel-${name}.png`, animations: "disabled" });
    await page.evaluate(() => (document.documentElement.dataset.theme = "dark"));
    await page.screenshot({ path: `test-results/agent-panel-${name}-dark.png`, animations: "disabled" });
    await page.evaluate(() => (document.documentElement.dataset.theme = "light"));

    await warning.click();
    const bubble = page.getByTestId("window-approval-bubble");
    await expect(bubble).toContainText("Needs approval");
    await page.screenshot({ path: `test-results/agent-approval-${name}.png`, animations: "disabled" });
    await bubble.getByRole("button", { name: "Allow" }).click();
    await warning.click();
    // Once nothing is waiting, the warning is gone.
    view = { ...base, messages };
    await host.emit("window_agent", { windowId: "w1" });
    await expect(warning).toHaveCount(0);
    await panel.getByLabel("Message this agent").fill("Only this month");
    await panel.getByRole("button", { name: "Queue follow-up" }).click();
    await panel.getByRole("button", { name: "Cancel turn" }).click();
    await expect.poll(() => posts).toEqual([
      { path: "/api/windows/w1/agent/permissions/p1", body: { optionId: "allow" } },
      { path: "/api/windows/w1/agent/stop", body: {} },
    ]);
    await panel.getByRole("button", { name: "Hide chat" }).click();
    await expect(panel).toHaveCount(0);
  });
}

test("a busy window agent queues follow-ups like the main chat, and can be interrupted", async ({ page }) => {
  const host = await mockHost(page, "Ready");
  let view: object = { ...base, messages, endedTurns: 0, lastStopReason: null };
  const posts: unknown[] = [];
  await page.route("**/api/windows/w1/agent**", (route) => {
    const request = route.request();
    if (request.method() === "GET") return route.fulfill({ json: view });
    posts.push(request.postDataJSON());
    return route.fulfill({ json: { ok: true } });
  });
  await host.emit("window.open", { id: "w1", title: "Sales", kind: "app", content: "<p>Sales</p>" });
  const button = page.getByTestId("window-agent-button");
  const panel = page.getByTestId("window-agent-panel");
  const input = panel.getByLabel("Message this agent");
  const queued = panel.getByTestId("queued-item");
  await button.click();
  for (const text of ["/allow-all", "then totals", "then chart"]) {
    await input.fill(text);
    await input.press("Enter");
  }
  await expect(queued).toHaveCount(3);
  expect(posts).toEqual([]);

  await panel.getByRole("button", { name: "Remove: then chart" }).click();
  await panel.getByRole("button", { name: "Interrupt and send: then totals" }).click();
  await expect.poll(() => posts).toEqual([{ text: "then totals", interrupt: true }]);

  // The queue survives hiding the chat, and drains only after a turn ends cleanly.
  await panel.getByRole("button", { name: "Hide chat" }).click();
  view = { ...base, messages, endedTurns: 1, lastStopReason: "cancelled" };
  await host.emit("window_agent", { windowId: "w1" });
  view = { ...base, working: false, messages, endedTurns: 2, lastStopReason: "end_turn" };
  await host.emit("window_agent", { windowId: "w1" });
  await expect.poll(() => posts).toEqual([{ text: "then totals", interrupt: true }, { text: "/allow-all" }]);
  await button.click();
  await expect(queued).toHaveCount(0);
});

test("the approval bubble stays reachable on a short inline window card", async ({ page }) => {
  const win = { id: "w3", type: "html", title: "Tiny", status: "ready", version: 1, updatedAt: "2026-12-27T10:00:00Z", frameToken: "t", payload: { html: "<p></p>", height: 120 } };
  await mockHost(page, "Ready");
  await page.route("**/api/session", (route) => route.fulfill({ json: {
    state: "Ready", reason: null, providerId: "copilot", cwd: ".", sessionId: "s", pendingPermissions: [], windows: { w3: win },
    messages: [{ id: "c1", role: "window", text: "Tiny", windowId: "w3", timestamp: "2026-12-27T10:00:00Z" }],
  } }));
  await page.route("**/api/windows/w3/frame**", (route) => route.fulfill({ contentType: "text/html", body: "<p>tiny</p>" }));
  await page.route("**/api/windows/w3/agent", (route) => route.fulfill({ json: {
    ...base, messages: [], pendingPermissions: [{ requestId: "p1", title: "Run a command", detail: "ls", options: [{ optionId: "allow", name: "Allow", kind: "allow_once" }] }],
  } }));
  await page.goto("/");
  await page.getByTestId("window-approval-toggle").click();
  // Something else scrolling, such as a streaming chat, leaves the bubble open.
  await page.evaluate(() => document.body.appendChild(document.createElement("div")).dispatchEvent(new Event("scroll")));
  await expect(page.getByTestId("window-approval-bubble")).toBeVisible();
  // trial: fails if the button is clipped away or covered
  await page.getByTestId("window-approval-bubble").getByRole("button", { name: "Allow" }).click({ trial: true });
  await page.screenshot({ path: "test-results/agent-approval-inline.png", animations: "disabled" });
});
