import { expect, test } from "@playwright/test";
import { evidence } from "./evidence";
import { mockHost } from "./mock-host";

// Actions inside "blind user" blocks were written by a fresh agent that saw only the screen and the request.
test("normal: ask for more while the assistant is busy", async ({ page }) => {
  const host = await mockHost(page, "Working");
  // blind user
  await page.getByRole("textbox", { name: "Message" }).fill("also add tests");
  await page.getByRole("textbox", { name: "Message" }).press("Enter");
  // checks
  await evidence(page, "while busy", host.world.posts);
  expect(host.world.posts).toEqual([]);
  await host.endTurn();
  await expect.poll(host.prompts).toEqual(["also add tests"]);
  await evidence(page, "after the turn ended", host.world.posts);
  expect(host.world.posts).toHaveLength(1);
});

test("variation: queue two, drop the first", async ({ page }) => {
  const host = await mockHost(page, "Working");
  // blind user
  await page.getByRole("textbox", { name: "Message" }).fill("write docs");
  await page.getByRole("textbox", { name: "Message" }).press("Enter");
  await page.getByRole("textbox", { name: "Message" }).fill("run linter");
  await page.getByRole("textbox", { name: "Message" }).press("Enter");
  await page.getByRole("listitem").filter({ hasText: "write docs" }).getByRole("button", { name: /remove|delete|discard|cancel|dequeue/i }).click();
  // checks
  await evidence(page, "while busy", host.world.posts);
  expect(host.world.posts).toEqual([]);
  await host.endTurn();
  await expect.poll(host.prompts).toEqual(["run linter"]);
  await evidence(page, "after the turn ended", host.world.posts);
});

test("recovery: the running turn fails with a message waiting", async ({ page }) => {
  const host = await mockHost(page, "Working");
  // blind user
  await page.getByRole("textbox", { name: "Message" }).fill("deploy notes");
  await page.getByRole("textbox", { name: "Message" }).press("Enter");
  // checks
  await host.endTurn("The turn failed");
  await expect(page.getByText("Queue paused: turn failed")).toBeVisible();
  await evidence(page, "after the turn failed", host.world.posts);
  expect(host.prompts()).toEqual([]);
  // blind user, after being shown the new screen
  await page.getByRole('button', { name: 'Send now: deploy notes' }).click();
  // checks
  await expect.poll(host.prompts).toEqual(["deploy notes"]);
  await evidence(page, "after Send now", host.world.posts);
  expect(host.world.posts).toHaveLength(1);
});
