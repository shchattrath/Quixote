import { expect, test } from "@playwright/test";
import { mockHost } from "../simulation/mock-host";

const base = { hasAgent: true, working: true, queued: 0, error: null, pendingPermissions: [] as object[] };
const messages = [
  { id: "1", role: "user", text: "[Window Action: windowId=w1, action=refresh, revision=1] Refresh the numbers\n{}" },
  { id: "2", role: "thought", text: "The totals come from the sales file, so I will read it first." },
  { id: "3", role: "tool", text: "Read sales.csv", toolStatus: "completed" },
  { id: "4", role: "assistant", text: "Found 12 new rows. Updating the table now." },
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
    await host.emit("window.open", { id: "w1", title: "Sales", kind: "app", content: "<h1>Sales report</h1><input id='note'>" });

    const button = page.getByTestId("window-agent-button");
    const panel = page.getByTestId("window-agent-panel");
    await expect(button).toHaveText("Working");
    await expect(panel).toHaveCount(0);

    // A permission request changes the button but never opens the panel by itself.
    view = { ...base, messages, pendingPermissions: [{ requestId: "p1", title: "Run a command", detail: "python totals.py", options: [{ optionId: "allow", name: "Allow" }, { optionId: "deny", name: "Deny" }] }] };
    await host.emit("window_agent", { windowId: "w1" });
    await expect(button).toHaveText("Needs your OK");
    await expect(panel).toHaveCount(0);

    // Opening the panel must not reload the window.
    const frame = page.getByTestId("subwindow-iframe-w1").contentFrame();
    await frame.locator("#note").fill("kept");
    await button.click();
    await expect(panel.locator("header")).toContainText(/Chat\s*Sales/);
    await expect(panel).toContainText("Refresh the numbers");
    await expect(panel).not.toContainText("Window Action:");
    await expect(frame.locator("#note")).toHaveValue("kept");
    await page.screenshot({ path: `test-results/agent-panel-${name}.png` });

    await panel.getByRole("button", { name: "Allow" }).click();
    await panel.getByLabel("Message this agent").fill("Only this month");
    await panel.getByRole("button", { name: "Send to agent" }).click();
    await panel.getByRole("button", { name: "Stop" }).click();
    await expect.poll(() => posts).toEqual([
      { path: "/api/windows/w1/agent/permissions/p1", body: { optionId: "allow" } },
      { path: "/api/windows/w1/agent/message", body: { text: "Only this month" } },
      { path: "/api/windows/w1/agent/stop", body: {} },
    ]);
    await panel.getByRole("button", { name: "Hide chat" }).click();
    await expect(panel).toHaveCount(0);
  });
}
