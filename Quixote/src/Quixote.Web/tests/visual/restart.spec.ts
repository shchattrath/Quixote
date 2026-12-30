// What the page shows after Quixote is quit and opened again. A relaunch is a new tab in the same browser
// profile: what the page kept for the tab is gone, and the host has only what it saved.
import { expect, test, type BrowserContext, type Page } from "@playwright/test";
import { mockHost } from "../simulation/mock-host";

const at = "2026-12-29T10:00:00Z";
const map = { id: "map", type: "html", title: "Map", status: "ready", payload: { html: "<p>map</p>" }, version: 1, updatedAt: at };
const messages = [
  { id: "m1", role: "user", text: "plan the trip", timestamp: at },
  { id: "m2", role: "assistant", text: "Here is the plan.", timestamp: at },
  { id: "m3", role: "window", text: "Map", timestamp: at, windowId: "map" },
];

// The host as it is right after starting: history and windows from disk, no agent running.
async function open(page: Page, saved: object[] = messages) {
  const host = await mockHost(page, "Ready");
  Object.assign(host.world.session, { state: "Offline", sessionId: null, messages: saved, windows: saved.length ? { map } : {} });
  await page.reload();
  await expect(page.getByTestId("connection-status")).toHaveAttribute("data-state", "Offline");
  return host;
}

async function relaunch(context: BrowserContext, old: Page) {
  await old.close();
  const page = await context.newPage();
  return { page, host: await open(page) };
}

test("a first launch shows an empty chat that is ready to type in", async ({ page }) => {
  const host = await open(page, []);
  await expect(page.getByTestId("chat-input")).toBeEditable();
  await expect(page.getByTestId("chat-input")).toHaveValue("");
  await expect(page.getByTestId("chat-window:map")).toHaveCount(0);
  await expect(page.getByRole("tab")).toHaveCount(0);
  expect(host.world.posts).toEqual([]);
});

test("a relaunch shows the saved chat and window, sends nothing by itself, and takes the next message", async ({ context, page }) => {
  await open(page);
  const again = await relaunch(context, page);
  await expect(again.page.getByText("Here is the plan.")).toBeVisible();
  await expect(again.page.getByTestId("chat-window:map")).toBeVisible();
  await expect(again.page.getByRole("button", { name: "Stop", exact: true })).toHaveCount(0);
  expect(again.host.world.posts).toEqual([]);

  await again.page.getByTestId("chat-input").fill("and book it");
  await again.page.getByTestId("chat-input").press("Enter");
  await expect.poll(again.host.prompts).toEqual(["and book it"]);
});

test("unsent text survives a page reload but not a relaunch", async ({ context, page }) => {
  await open(page);
  await page.getByTestId("chat-input").fill("half typed");
  await page.reload();
  await expect(page.getByTestId("chat-input")).toHaveValue("half typed");

  const again = await relaunch(context, page);
  await expect(again.page.getByTestId("chat-input")).toHaveValue("");
  expect(again.host.world.posts).toEqual([]);
});

test("a queued follow-up is not sent by itself, and is gone after a relaunch", async ({ context, page }) => {
  const host = await open(page);
  await host.setState("Working");
  await page.getByTestId("chat-input").fill("do this next");
  await page.getByTestId("chat-input").press("Enter");
  await expect(page.getByText("do this next")).toBeVisible();

  const again = await relaunch(context, page);
  await expect(again.page.getByText("do this next")).toHaveCount(0);
  expect(again.host.world.posts).toEqual([]);
  expect(host.prompts()).toEqual([]);
});

test("an open window tab survives a page reload but not a relaunch, and the window stays in the chat", async ({ context, page }) => {
  await open(page);
  await page.getByRole("button", { name: "Open Map as tab" }).click();
  await expect(page.getByRole("tab", { name: "Map" })).toBeVisible();
  await page.reload();
  await expect(page.getByRole("tab", { name: "Map" })).toBeVisible();

  const again = await relaunch(context, page);
  await expect(again.page.getByTestId("chat-window:map")).toBeVisible();
  await expect(again.page.getByRole("tab", { name: "Map" })).toHaveCount(0);
});

// Only true when the address is the same, which today it is not: see RestartTests.TheAppKeepsItsAddress.
test("the theme and a closed chat list are remembered at the same address", async ({ context, page }) => {
  await open(page);
  await page.evaluate(() => localStorage.setItem("quixote-theme", "light"));
  await page.getByTestId("chat-list-toggle").click();
  const again = await relaunch(context, page);
  await expect(again.page.locator("html")).toHaveAttribute("data-theme", "light");
  await expect(again.page.getByTestId("chat-list-toggle")).toHaveAttribute("aria-expanded", "false");
});
