import { expect, test } from "@playwright/test";
import { evidence } from "./evidence";
import { mockHost } from "./mock-host";

// Actions inside "blind user" blocks were written by a fresh agent that saw only the screen and the request.
test("normal: send a message in a single chat", async ({ page }) => {
  const host = await mockHost(page, "Ready");
  await evidence(page, "before", host.world.posts);
  // blind user
  await page.getByRole('textbox', { name: 'Prompt' }).fill('hello');
  await page.getByRole('textbox', { name: 'Prompt' }).press('Enter');
  // checks
  await expect.poll(host.prompts).toEqual(["hello"]);
  await expect(page.getByTestId("workspace-sidebar")).toHaveCount(0);
  await expect(page.getByTestId("workspace-tabbar")).toHaveCount(0);
  await evidence(page, "after", host.world.posts);
});

test("variation: close both reports, then send a note", async ({ page }) => {
  const host = await mockHost(page, "Ready");
  await host.openWindow("a");
  await host.openWindow("b");
  await evidence(page, "before", host.world.posts);
  // blind user
  await page.getByRole('button', { name: 'Close Report a' }).click();
  await page.getByRole('navigation', { name: 'Workspace windows' }).getByRole('button', { name: 'Close Report b' }).click();
  await page.getByRole('textbox', { name: 'Prompt' }).fill('done');
  await page.getByRole('button', { name: 'Send' }).click();
  // checks
  await expect.poll(host.prompts).toEqual(["done"]);
  await expect(page.getByTestId("workspace-tabbar")).toHaveCount(0);
  await evidence(page, "after", host.world.posts);
});

test("recovery: get back from a report on a narrow window", async ({ page }) => {
  await page.setViewportSize({ width: 420, height: 720 });
  const host = await mockHost(page, "Ready");
  await host.openWindow("a");
  await evidence(page, `before, viewport ${page.viewportSize()!.width}px wide`, host.world.posts);
  // blind user
  await page.getByRole('navigation', { name: 'Workspace windows' }).getByRole('button', { name: 'Chat', exact: true }).click();
  await page.getByRole('textbox', { name: 'Prompt' }).fill('thanks');
  await page.getByRole('button', { name: 'Send', exact: true }).click();
  // checks
  await expect.poll(host.prompts).toEqual(["thanks"]);
  await evidence(page, "after", host.world.posts);
});
