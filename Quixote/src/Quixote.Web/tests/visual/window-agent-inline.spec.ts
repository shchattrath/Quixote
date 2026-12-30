import { readFileSync } from "node:fs";
import { expect, test } from "@playwright/test";
import { mockHost } from "../simulation/mock-host";

// The bridge the real host injects, taken from its source so this cannot drift from it.
const bridge = readFileSync(new URL("../../../Quixote.Host/HtmlWindowFrameRenderer.cs", import.meta.url), "utf8")
  .match(/<script data-quixote-bridge>[\s\S]*?<\/script>/)![0]
  .replace("{{{idJson}}}", '"w2"')
  .replace("{{{themeJson}}}", '"light"')
  .replace("{{{initialDataJson}}}", "{}")
  .replace('{{{(internetApproved ? "true" : "false")}}}', "false");

const page_ = `<!doctype html><head><meta charset="utf-8">${bridge}</head><body style="font:14px/1.6 system-ui,sans-serif;margin:24px;color:#2c2925">
<h3>Now: match window themes</h3><div id="line">Nothing running</div><button id="more" style="font:inherit;padding:4px 12px;border:1px solid #cfc6b5;border-radius:8px;background:#fff">Show more</button>
<script>window.quixote.onAgent(a => (line.dataset.status = a.status, line.textContent = a.thoughts.at(-1) + " · " + a.actions.map(x => x.text).join(", ")));
more.onclick = () => window.quixote.openChat();</script></body>`;

test("a window can draw its own agent and open the chat", async ({ page }) => {
  const host = await mockHost(page, "Ready");
  let view = {
    hasAgent: true, working: true, queued: 0, error: null, pendingPermissions: [] as object[],
    messages: [
      { id: "1", timestamp: "2026-12-27T10:00:00Z", role: "thought", text: "Old turn" },
      { id: "2", timestamp: "2026-12-27T10:01:00Z", role: "user", text: "Match the themes" },
      { id: "3", timestamp: "2026-12-27T10:02:00Z", role: "thought", text: "Comparing the two stylesheets" },
      { id: "5", timestamp: "2026-12-27T10:03:00Z", role: "thought", text: "Picking one palette" },
      { id: "4", timestamp: "2026-12-27T10:04:00Z", role: "tool", text: "Read styles.css", toolStatus: "completed" },
    ],
  };
  await page.route("**/api/windows/w2/agent", (route) => route.fulfill({ json: view }));
  await page.route("**/api/windows/w2/frame**", (route) => route.fulfill({ contentType: "text/html", body: page_ }));
  await host.emit("window.open", { id: "w2", title: "Tracker", kind: "app", content: "", frameUrl: "/api/windows/w2/frame?token=t" });

  const frame = page.getByTestId("subwindow-iframe-w2").contentFrame();
  const button = page.getByTestId("window-agent-button");
  await expect(frame.locator("#line")).toHaveText("Picking one palette · Read styles.css");
  await expect(frame.locator("#line")).toHaveAttribute("data-status", "working");
  await expect(button).toHaveCount(0);

  // An approval brings Quixote's own button back; the window only learns that one is waiting.
  view = { ...view, pendingPermissions: [{ requestId: "p1", title: "Run tests", options: [{ optionId: "allow", name: "Allow", kind: "allow_once" }, { optionId: "deny", name: "Deny", kind: "reject_once" }] }] };
  await host.emit("window_agent", { windowId: "w2" });
  await expect(frame.locator("#line")).toHaveAttribute("data-status", "needs_approval");
  await expect(button).toHaveText("Open chat");
  const warning = page.getByTestId("window-approval-toggle");
  await expect(warning).toBeVisible();

  // The same is visible from any other tab, on the window's tab.
  await page.getByRole("tab", { name: "Chat" }).click();
  await expect(page.getByRole("tab", { name: /Tracker/ }).getByRole("img", { name: "Needs your OK" })).toBeVisible();
  await page.getByRole("tab", { name: /Tracker/ }).click();

  await frame.locator("#more").click();
  await expect(page.getByTestId("window-agent-panel")).toBeVisible();
  await warning.click();
  await expect(page.getByTestId("window-approval-bubble")).toContainText("Run tests");
  await page.screenshot({ path: "test-results/agent-inline.png", animations: "disabled" });
});

test("a window shown inside the chat gets the same agent status and chat panel", async ({ page }) => {
  const win = { id: "w2", type: "html", title: "Tracker", status: "ready", version: 1, updatedAt: "2026-12-27T10:00:00Z", frameToken: "t", payload: { html: "<p></p>", height: 200 } };
  await mockHost(page, "Ready");
  await page.route("**/api/session", (route) => route.fulfill({ json: {
    state: "Ready", reason: null, providerId: "copilot", cwd: ".", sessionId: "s", pendingPermissions: [], windows: { w2: win },
    messages: [{ id: "c1", role: "window", text: "Tracker", windowId: "w2", timestamp: "2026-12-27T10:00:00Z" }],
  } }));
  await page.route("**/api/windows/w2/agent", (route) => route.fulfill({ json: {
    hasAgent: true, working: true, queued: 0, error: null, pendingPermissions: [],
    messages: [
      { id: "1", timestamp: "2026-12-27T10:00:00Z", role: "user", text: "Match the themes" },
      { id: "2", timestamp: "2026-12-27T10:01:00Z", role: "thought", text: "Picking one palette" },
    ],
  } }));
  await page.route("**/api/windows/w2/frame**", (route) => route.fulfill({ contentType: "text/html", body: page_ }));
  await page.goto("/");

  const frame = page.getByTestId("html-frame:w2").contentFrame();
  await expect(frame.locator("#line")).toHaveAttribute("data-status", "working");
  await expect(page.getByTestId("window-agent-button")).toHaveCount(0);

  await frame.locator("#more").click();
  await expect(page.getByTestId("window-agent-panel")).toContainText("Match the themes");
  await page.screenshot({ path: "test-results/agent-inline-card.png", animations: "disabled" });
});

test("a window open in a tab follows the agent's changes", async ({ page }) => {
  const host = await mockHost(page, "Ready");
  const body = () => `<!doctype html><head>${bridge}</head><body><p id="line"></p><input id="typed">
<script>window.quixote.onData(d => line.textContent = d.line || "empty");</script></body>`;
  await page.route("**/api/windows/w2/frame**", (route) => route.fulfill({ contentType: "text/html", body: body() }));
  await host.emit("window.open", { id: "w2", title: "Tracker", kind: "app", content: "old", frameUrl: "/api/windows/w2/frame?token=t" });
  const frame = page.getByTestId("subwindow-iframe-w2").contentFrame();
  await expect(frame.locator("#line")).toHaveText("empty");
  await frame.locator("#typed").fill("still here");

  // The event the real host sends when an agent runs `qx win data`.
  const patched = (version: number, line: string) => ({ id: "w2", type: "html", title: "Tracker", status: "ready", version, updatedAt: "2026-12-27T10:00:00Z", payload: { html: "old", data: { line } } });
  await host.emit("window_patched", patched(2, "step one"));
  await expect(frame.locator("#line")).toHaveText("step one");
  await host.emit("window_patched", patched(3, "step two"));
  await expect(frame.locator("#line")).toHaveText("step two");
  await expect(frame.locator("#typed")).toHaveValue("still here"); // no reload

  await host.emit("window_patched", { ...patched(4, "step two"), title: "Renamed" });
  await expect(page.getByRole("tab", { name: "Renamed" })).toBeVisible();
  await host.emit("window_closed", { id: "w2" });
  await expect(page.getByTestId("subwindow-iframe-w2")).toHaveCount(0);
  await expect(page.getByRole("tab", { name: "Renamed" })).toHaveCount(0);
});
