import { expect, test } from "@playwright/test";

test.beforeEach(async ({ page }) => {
  const framing = { systemPrompt: "Keep my instructions", role: "assistant", instructions: "" };
  const agents = ["Quixote"].map(name => ({
    name, id: name.toLowerCase(), framing, runtimeState: "Running", role: "assistant",
    pending: { prompts: [], handoffs: [], approvals: [{ requestId: "1", command: "npm test" }] },
  }));
  await page.route("**/api/state", route => route.fulfill({ json: {
    agents, isAvailable: true, capabilityNames: ["AgentLifecycle"], lead: { name: "Quixote", framing },
    deliveryStates: [], messages: [], notes: [], roomControl: null,
  } }));
  await page.goto("/");
  await expect(page.getByLabel("Message Quixote")).toBeVisible();
});

test("sending once preserves newer drafts across navigation", async ({ page }) => {
  let posts = 0;
  let release!: () => void;
  const gate = new Promise<void>(resolve => { release = resolve; });
  await page.route("**/messages", async route => {
    posts++;
    await gate;
    await route.fulfill({ json: {} });
  });
  const input = page.getByLabel("Message Quixote");
  await input.fill("First");
  await input.press("Enter");
  await input.press("Enter");
  await expect.poll(() => posts).toBe(1);
  await input.fill("Edited");
  await input.fill("First");
  await page.getByRole("tab", { name: "Agents" }).click();
  const response = page.waitForResponse(/messages$/);
  release();
  await response;
  await page.getByRole("tab", { name: "Chat" }).click();
  await expect(page.getByRole("button", { name: "Send", exact: true })).toBeEnabled();
  await expect(input).toHaveValue("First");
  expect(posts).toBe(1);
});

test("approval remains exclusive across navigation and stale state", async ({ page }) => {
  const choices: boolean[] = [];
  let release!: () => void;
  const gate = new Promise<void>(resolve => { release = resolve; });
  await page.route("**/approvals/**", async route => {
    choices.push(route.request().postDataJSON().accept);
    await gate;
    await route.fulfill({ json: {} });
  });
  await page.getByText("Allow", { exact: true }).click();
  await page.getByRole("tab", { name: "Agents" }).click();
  await page.getByRole("tab", { name: "Chat" }).click();
  const deny = page.getByText("Deny", { exact: true });
  await expect(deny).toBeDisabled();
  await deny.dispatchEvent("click");
  release();
  await expect(page.getByText("Allowed", { exact: true })).toBeVisible();
  await expect(deny).toBeDisabled();
  expect(choices).toEqual([true]);
});

test("failed approval unlocks a retry", async ({ page }) => {
  let attempts = 0;
  await page.route("**/approvals/**", route => route.fulfill({
    status: ++attempts === 1 ? 503 : 200, json: {},
  }));
  await page.getByText("Deny", { exact: true }).click();
  await expect(page.getByRole("alert")).toBeVisible();
  await expect(page.getByText("Allow", { exact: true })).toBeEnabled();
  await page.getByText("Deny", { exact: true }).click();
  await expect(page.getByText("Denied", { exact: true })).toBeVisible();
  expect(attempts).toBe(2);
});
