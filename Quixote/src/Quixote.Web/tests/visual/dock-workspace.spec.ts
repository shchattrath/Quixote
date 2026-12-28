import { expect, test, type Page, type Route } from "@playwright/test";
import { mockHost } from "../simulation/mock-host";

// Stands in for the host: opens windows by event, and serves a frame that saves through the real bridge.
async function openApp(page: Page) {
  const serve = async (route: Route) => {
    const url = route.request().url();
    if (url.includes("/frame")) {
      await route.fulfill({
        contentType: "text/html",
        body: `<button onclick="parent.postMessage({type:'qx:rpc',rid:'1',op:'commitState',payload:{state:{a:1},expectedRevision:0}},'*')">Save</button><p id=out>idle</p>
          <script>addEventListener('message',e=>{if(e.data.type==='qx:rpc_res')out.textContent=e.data.ok?'saved':'failed'})</script>`,
      });
      return;
    }
    await route.fulfill({ json: { ok: true, revision: 1 } });
  };
  const host = await mockHost(page, "Ready");
  // Page routes serve the main window; the context route serves popped-out ones.
  await page.context().route("**/api/windows/**", serve);
  await page.route("**/api/windows/**", serve);
  const open = (id: string) =>
    host.emit("window.open", { id, title: `Report ${id}`, kind: "html", content: "<p>x</p>", frameUrl: `/api/windows/${id}/frame?token=t` });
  // The main page does the saving, even for a popped-out window.
  const saves: string[] = [];
  page.on("request", (r) => r.method() === "PUT" && saves.push(new URL(r.url()).pathname));
  return { open, saves };
}

test("split, drag, maximize and close keep the chat usable", async ({ page }) => {
  await page.setViewportSize({ width: 1200, height: 800 });
  const { open } = await openApp(page);
  await page.getByTestId("chat-input").fill("half written");
  await open("a");
  await open("b");
  await page.getByRole("tab", { name: "Chat" }).click();
  await expect(page.getByTestId("chat-input")).toHaveValue("half written");

  await page.getByTestId("toggle-split-view").click();
  await expect(page.getByTestId("chat-input")).toBeVisible();
  await expect(page.getByTestId("subwindow-runner-b")).toBeVisible();
  expect((await page.getByTestId("chat-input").boundingBox())!.width).toBeGreaterThan(200);

  await page.getByRole("button", { name: /maximize/i }).first().click();
  await expect(page.getByTestId("subwindow-runner-b")).toBeHidden();
  await page.getByRole("button", { name: /restore|minimize/i }).first().click();
  await expect(page.getByTestId("subwindow-runner-b")).toBeVisible();

  await page.getByRole("button", { name: "Close Report b" }).click();
  await page.getByRole("button", { name: "Close Report a" }).click();
  await expect(page.getByRole("tab")).toHaveCount(0);
  await expect(page.getByTestId("chat-input")).toBeVisible();
});

test("a popped-out window can save, follows the theme, and comes back when closed", async ({ page }) => {
  const { open, saves } = await openApp(page);
  await open("a");
  const [popout] = await Promise.all([page.waitForEvent("popup"), page.locator('[title*="popout" i], [aria-label*="popout" i]').first().click()]);
  const frame = popout.frameLocator("iframe");
  await frame.getByRole("button", { name: "Save" }).click();
  await expect(frame.locator("#out")).toHaveText("saved");
  expect(saves).toEqual(["/api/windows/a/state"]);

  await page.evaluate(() => (document.documentElement.dataset.theme = "dark"));
  await expect(popout.locator("html")).toHaveAttribute("data-theme", "dark");

  await popout.close({ runBeforeUnload: true });
  await expect(page.getByRole("tab", { name: "Report a" })).toBeVisible();
  await expect(page.locator(".flexlayout__float_window, .flexlayout__floating_window")).toHaveCount(0);
  await expect(page.frameLocator('[data-testid="subwindow-iframe-a"]').getByRole("button", { name: "Save" })).toBeVisible();
});
