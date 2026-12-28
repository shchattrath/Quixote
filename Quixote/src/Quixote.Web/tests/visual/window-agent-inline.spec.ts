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

const page_ = `<!doctype html><head>${bridge}</head><body style="font:14px sans-serif">
<h3>Now: match window themes</h3><div id="line">Nothing running</div><button id="more">Expand</button>
<script>window.quixote.onAgent(a => line.textContent = a.status + ": " + a.thoughts.join(" / ") + " " + a.actions.map(x => x.text).join(", "));
more.onclick = () => window.quixote.openChat();</script></body>`;

test("a window can draw its own agent and open the chat", async ({ page }) => {
  const host = await mockHost(page, "Ready");
  let view = {
    hasAgent: true, working: true, queued: 0, error: null, pendingPermissions: [] as object[],
    messages: [
      { id: "1", role: "thought", text: "Old turn" },
      { id: "2", role: "user", text: "Match the themes" },
      { id: "3", role: "thought", text: "Comparing the two stylesheets" },
      { id: "5", role: "thought", text: "Picking one palette" },
      { id: "4", role: "tool", text: "Read styles.css", toolStatus: "completed" },
    ],
  };
  await page.route("**/api/windows/w2/agent", (route) => route.fulfill({ json: view }));
  await page.route("**/api/windows/w2/frame**", (route) => route.fulfill({ contentType: "text/html", body: page_ }));
  await host.emit("window.open", { id: "w2", title: "Tracker", kind: "app", content: "", frameUrl: "/api/windows/w2/frame?token=t" });

  const frame = page.getByTestId("subwindow-iframe-w2").contentFrame();
  const button = page.getByTestId("window-agent-button");
  await expect(frame.locator("#line")).toHaveText("working: Comparing the two stylesheets / Picking one palette Read styles.css");
  await expect(button).toHaveCount(0);

  // An approval brings Quixote's own button back; the window only learns that one is waiting.
  view = { ...view, pendingPermissions: [{ requestId: "p1", title: "Run tests", options: [] }] };
  await host.emit("window_agent", { windowId: "w2" });
  await expect(frame.locator("#line")).toContainText("needs_approval");
  await expect(button).toHaveText("Needs your OK");

  await frame.locator("#more").click();
  await expect(page.getByTestId("window-agent-panel")).toContainText("Run tests");
  await page.screenshot({ path: "test-results/agent-inline.png" });
});
