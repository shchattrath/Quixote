import { expect, test } from "@playwright/test";
import { chatsHost } from "../simulation/chats-host";

test("a new chat picks its folder in the setup card and sends it; Chat Settings shows it", async ({ page }) => {
  await page.addInitScript(() => {
    window.quixoteDesktop = { chooseFolder: () => Promise.resolve("/Users/sam/notes") };
  });
  await chatsHost(page);
  // A chat nobody has written in has no session yet.
  await page.route(/api\/session\?thread=new1$/, (route) =>
    route.fulfill({ json: { sessionId: null, state: "Offline", providerId: null, messages: [], pendingPermissions: [] } }));
  await page.goto("/");
  await expect(page.getByTestId("message-list")).toContainText("Revenue rose");
  await expect(page.getByRole("dialog", { name: "Chat Settings" })).toHaveCount(0);

  await page.getByTestId("new-chat").click();
  await page.getByRole("button", { name: "Choose folder…" }).click();
  await expect(page.getByTestId("cwd-input")).toHaveText("/Users/sam/notes");

  await page.getByTestId("chat-list-toggle").click();
  await page.locator(".cw-row.is-on .cw-more").click();
  await page.getByRole("button", { name: "Chat Settings…" }).click();
  const settings = page.getByRole("dialog", { name: "Chat Settings" });
  await expect(settings.getByTestId("cwd-input")).toHaveText("/Users/sam/notes");
  await settings.getByRole("button", { name: "Close" }).click();
  await expect(settings).toHaveCount(0);

  const prompt = page.waitForRequest(/\/api\/session\/prompt/);
  await page.getByTestId("chat-input").fill("hi");
  await page.getByTestId("chat-input").press("Enter");
  expect((await prompt).postDataJSON()).toMatchObject({ providerId: "claude", cwd: "/Users/sam/notes" });
});

test("the live step card opens while working, then folds and reopens", async ({ page }) => {
  const host = await chatsHost(page);
  await page.goto("/");
  await expect(page.getByTestId("message-list")).toContainText("Revenue rose");
  await host.emit("state", { state: "Working" });
  await host.emit("tool_update", { id: "t1", title: "Read plan.txt", kind: "read", status: "running" });
  const card = page.getByTestId("activity-stack:tool-t1");
  const head = card.locator(".cw-steps-head");
  await expect(head).toContainText("Working");
  await expect(card.getByTestId("message:tool:t1")).toBeVisible();
  await host.emit("state", { state: "Ready" });
  await expect(head).toContainText("1 step");
  await expect(head).toHaveAttribute("aria-expanded", "false");
  await head.click();
  await expect(card.getByTestId("message:tool:t1")).toBeVisible();
});
