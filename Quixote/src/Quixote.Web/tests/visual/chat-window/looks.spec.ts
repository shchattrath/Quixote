import { expect, test, type Page } from "@playwright/test";
import { chatsHost, PERMISSION } from "../../simulation/chats-host";
import { demoPage, expectSame, openReference } from "./same";

// The approved demo and the app, side by side in one browser: not one pixel may differ.
test.use({ deviceScaleFactor: 2 });

const asking = { ...PERMISSION };
const need = (page: Page, name: string) => page.evaluate((n) => (0, eval)(`need(${JSON.stringify(n)},"perm")`), name);
const run = (page: Page, code: string) => page.evaluate((c) => void (0, eval)(c), code);

for (const width of [420, 700, 1100]) {
  for (const theme of ["light", "dark"] as const) {
    test(`the chat window looks like the demo, ${width} px wide, ${theme}`, async ({ page, browser, baseURL }, info) => {
      await page.setViewportSize({ width, height: 640 });
      await page.addInitScript((t) => localStorage.setItem("quixote-theme", t), theme);
      const host = await chatsHost(page);
      await page.goto("/");
      await expect(page.getByTestId("message-list")).toContainText("Revenue rose");
      const demo = await demoPage(browser, baseURL!);
      await openReference(demo, page, theme === "dark");
      const same = (name: string, options = {}) => expectSame(info, name, page, demo, options);

      await same("shut");

      await page.getByTestId("chat-list-toggle").click();
      await demo.locator(".tog").click();
      await same("open");

      // Another chat asks: its preview opens beside the bar.
      host.get("build").pending = asking;
      await host.push();
      await need(demo, "Fix the build");
      await expect(page.getByTestId("chat-peek")).toBeVisible();
      await same("preview, bar open");
      await page.getByTestId("chat-list-toggle").click();
      await demo.locator(".tog").click();
      await same("preview, bar shut");

      // Going to that chat shows the request in the conversation.
      await page.getByTestId("chat-peek").getByText("Open ⤢").click();
      await demo.locator("#peek .open").click();
      await page.evaluate(() => (document.activeElement as HTMLElement).blur());
      await expect(page.getByTestId("permission-card:p1")).toBeVisible();
      await same("request in the conversation", { stop: true });

      // Working, here and in the bar.
      host.get("build").pending = null;
      host.get("build").status = "working";
      await host.emit("permission_resolved", { requestId: "p1" });
      await host.emit("state", { state: "Working" });
      await host.push();
      await run(demo, `on.ask=null;on.busy=true;update(on)`);
      await expect(page.getByLabel("Working", { exact: true })).toBeVisible();
      await same("working", { stop: true });

      // Options.
      await page.getByTestId("chat-list-toggle").click();
      await demo.locator(".tog").click();
      await page.getByTestId("chat-row-trip").hover();
      await page.getByTestId("chat-row-trip").getByLabel(/^Options/).click();
      await demo.locator(".row", { hasText: "Trip ideas" }).hover();
      await demo.locator(".row", { hasText: "Trip ideas" }).locator(".more").click();
      await run(demo, `document.querySelector("#menu").insertAdjacentHTML("afterbegin","<button>Chat Settings…</button>")`);
      await expect(page.getByText("Rename")).toBeVisible();
      await same("options", { stop: true });
      await page.keyboard.press("Escape");
      await demo.locator("header").click();
      await page.getByTestId("chat-title").click();

      // A new reply elsewhere, and an empty chat.
      host.get("meal").log.push([0, "Here is an update for you."]);
      await host.push();
      await run(demo, `{const c=chats.find(c=>c.name=="Meal plan");c.log.push([0,"Here is an update for you."]);c.fresh=true;paint(c)}`);
      await same("new reply", { stop: true });
      await page.getByTestId("new-chat").click();
      await demo.locator(".new").click();
      // The setup card took the greeting's place, so both are left out of the comparison.
      await expect(page.getByText("Select a provider and starting directory")).toBeVisible();
      await page.addStyleTag({ content: ".cw-thread > .cw-setup { visibility: hidden }" });
      await demo.addStyleTag({ content: ".hello { visibility: hidden }" });
      await expect(page.getByTestId("chat-input")).toBeFocused();
      await expect(demo.locator("main input")).toBeFocused();
      await page.getByTestId("chat-title").hover();
      await demo.locator("header").hover();
      await same("new chat");
      await demo.context().close();
    });
  }
}
