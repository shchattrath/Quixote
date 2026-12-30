import { expect, test } from "@playwright/test";
import { evidence } from "./evidence";
import { mockHost } from "./mock-host";

// Actions inside "blind user" blocks were written by a fresh agent that saw only the screen and the request.
test("normal: send while offline starts the session once", async ({ page }) => {
  const host = await mockHost(page, "Offline");
  await evidence(page, "before, offline", host.world.posts);
  // blind user
  await page.getByRole('textbox', { name: 'Message' }).fill('hello');
  await page.getByRole('textbox', { name: 'Message' }).press('Enter');
  // checks
  await expect.poll(host.prompts).toEqual(["hello"]);
  expect(host.world.posts[0].body).toMatchObject({ providerId: "claude" });
  await evidence(page, "after", host.world.posts);
});

test("variation: writing while starting keeps the text and sends nothing", async ({ page }) => {
  const host = await mockHost(page, "Starting");
  // blind user
  await page.getByRole('textbox', { name: 'Message' }).fill('plan my day');
  await page.getByRole('textbox', { name: 'Message' }).press('Enter');
  // checks
  await evidence(page, "while starting", host.world.posts);
  await host.setState("Ready");
  await expect(page.getByTestId("chat-send")).toBeEnabled();
  await expect(page.getByTestId("chat-input")).toHaveValue("plan my day");
  expect(host.world.posts).toEqual([]);
  await evidence(page, "once ready", host.world.posts);
});

test("recovery: the first send fails, the user sends again", async ({ page }) => {
  const host = await mockHost(page, "Ready");
  host.world.failNextPrompt = true;
  // blind user
  await page.getByRole('textbox', { name: 'Message' }).fill('buy milk');
  await page.getByRole('textbox', { name: 'Message' }).press('Enter');
  // checks
  await expect(page.getByTestId("chat-input")).toHaveValue("buy milk");
  await evidence(page, "after the failure", host.world.posts);
  expect(host.world.posts).toHaveLength(1);
  // blind user, after being shown the new screen
  await page.getByRole('button', { name: 'Send' }).click();
  // checks
  await expect.poll(host.prompts).toEqual(["buy milk", "buy milk"]);
  await expect(page.getByTestId("chat-input")).toHaveValue("");
  await evidence(page, "after sending again", host.world.posts);
});
