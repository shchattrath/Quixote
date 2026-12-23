import { expect, test } from "@playwright/test";

test.beforeEach(async ({ page }) => {
  const framing = { systemPrompt: "Keep my instructions", role: "worker", instructions: "" };
  const agents = ["Coder", "Writer"].map(name => ({
    name, id: name.toLowerCase(), framing, runtimeState: "Running", role: "worker",
    pending: { prompts: [], handoffs: [], approvals: [{ requestId: "1", command: "npm test" }] },
  }));
  await page.route("**/api/state", route => route.fulfill({ json: {
    agents, isAvailable: true, capabilityNames: ["AgentLifecycle"], lead: { name: "Quixote", framing },
    deliveryStates: [], messages: [], notes: [], roomControl: null,
  } }));
  await page.goto("/");
  await expect(page.getByLabel(/Open chat with Coder/)).toBeVisible();
});

for (const direct of [true, false]) {
  test(`${direct ? "Direct" : "Room"} sends once and preserves newer drafts`, async ({ page }) => {
    let posts = 0;
    let release!: () => void;
    const gate = new Promise<void>(resolve => { release = resolve; });
    await page.route("**/messages", async route => {
      posts++;
      await gate;
      await route.fulfill({ json: {} });
    });
    const coder = page.getByLabel(/Open chat with Coder/);
    const room = page.getByRole("tab", { name: "Room" });
    if (direct) await coder.click();
    const input = page.getByLabel(direct ? "Message Coder" : "Room message", { exact: true });
    await input.fill("First");
    await input.press("Enter");
    await input.press("Enter");
    await expect.poll(() => posts).toBe(1);
    await input.fill("Edited");
    await input.fill("First");
    await page.getByLabel(/Open chat with Writer/).click();
    await expect(page.getByLabel("Message Writer")).toHaveValue("");
    await (direct ? room : coder).click();
    const other = page.getByLabel(direct ? "Room message" : "Message Coder", { exact: true });
    await expect(other).toHaveValue("");
    await other.fill("Second");
    const response = page.waitForResponse(/messages$/);
    release();
    await response;
    await expect(other).toHaveValue("Second");
    await (direct ? coder : room).click();
    await expect(page.getByRole("button", { name: "Send", exact: true })).toBeEnabled();
    await expect(input).toHaveValue("First");
    expect(posts).toBe(1);
  });
}

test("approval remains exclusive across navigation and stale state", async ({ page }) => {
  const choices: boolean[] = [];
  let release!: () => void;
  const gate = new Promise<void>(resolve => { release = resolve; });
  await page.route("**/approvals/**", async route => {
    choices.push(route.request().postDataJSON().accept);
    await gate;
    await route.fulfill({ json: {} });
  });
  const coder = page.getByLabel(/Open chat with Coder/);
  await coder.click();
  await page.getByText("Allow", { exact: true }).click();
  await page.getByLabel(/Open chat with Writer/).click();
  await expect(page.getByText("Deny", { exact: true })).toBeEnabled();
  await coder.click();
  const deny = page.getByText("Deny", { exact: true });
  await expect(deny).toBeDisabled();
  await deny.dispatchEvent("click");
  release();
  await expect(page.getByText("Allowed", { exact: true })).toBeVisible();
  await expect(deny).toBeDisabled();
  expect(choices).toEqual([true]);
});

test("abandoning creation preserves worker prompt", async ({ page }) => {
  await page.getByRole("tab", { name: "Agents" }).click();
  const coder = page.locator(".agent-list-item").filter({ hasText: "Coder" });
  await coder.click();
  const prompt = page.getByLabel("System prompt");
  await expect(prompt).toHaveValue("Keep my instructions");
  await prompt.fill("My unsaved edit");
  await page.getByText("+ New").click();
  await expect(prompt).toHaveValue(/focused worker/);
  await coder.click();
  await expect(prompt).toHaveValue("My unsaved edit");
});

test("failed approval unlocks a retry", async ({ page }) => {
  let attempts = 0;
  await page.route("**/approvals/**", route => route.fulfill({
    status: ++attempts === 1 ? 503 : 200, json: {},
  }));
  await page.getByLabel(/Open chat with Coder/).click();
  await page.getByText("Deny", { exact: true }).click();
  await expect(page.getByRole("alert")).toBeVisible();
  await expect(page.getByText("Allow", { exact: true })).toBeEnabled();
  await page.getByText("Deny", { exact: true }).click();
  await expect(page.getByText("Denied", { exact: true })).toBeVisible();
  expect(attempts).toBe(2);
});
