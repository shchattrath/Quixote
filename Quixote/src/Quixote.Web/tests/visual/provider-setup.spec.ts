import { expect, test } from "@playwright/test";
import { providerHost } from "./provider-host";

test("downloading then signing in to Claude keeps the draft until it can be sent", async ({ page }) => {
  const host = await providerHost(page);
  await page.goto("/");
  const picker = page.getByTestId("provider-select");
  await expect(picker.getByRole("button")).toHaveText(["Claude", "Codex", "Gemini", "GitHub Copilot"]);
  const header = page.locator(".cw-setup > header");
  const heading = await header.textContent();

  await picker.getByRole("button", { name: "Claude" }).click();
  await expect(header).toHaveText(heading!);
  const setup = page.getByTestId("provider-setup");
  await expect(setup).toContainText("To use this provider, please install the SDK first");

  const input = page.getByTestId("chat-input");
  await input.fill("plan my week");
  await input.press("Enter");
  await expect(input).toHaveValue("plan my week");

  await setup.getByRole("button", { name: "Download" }).click();
  await expect(setup).toContainText("40%");
  host.setup.claude = { state: "signedOut", percent: 0 };
  await setup.getByRole("button", { name: "Sign in with Claude" }).click();

  const signIn = page.getByTestId("provider-signin");
  await expect(header).toContainText("Sign in to Claude");
  await expect(signIn).toContainText("come back to Quixote");
  await signIn.getByRole("button", { name: "Open Claude sign-in" }).click();
  expect(await page.evaluate(() => (window as unknown as { opened: string[] }).opened)).toEqual([host.links().claude]);
  await signIn.getByRole("button", { name: /given a code/ }).click();
  await signIn.getByLabel("Sign-in code").fill(" abc123 ");
  await signIn.getByRole("button", { name: "Continue" }).click();
  await expect(signIn).toContainText("Checking your code");
  expect(host.codes).toEqual(["abc123"]);
  expect(host.prompts).toEqual([]);

  host.setup.claude = { state: "ready", percent: 0 };
  await expect(setup).toContainText("Signed in. Ready to chat.");
  await expect(input).toHaveValue("plan my week");
  await input.press("Enter");
  await expect.poll(() => host.prompts).toMatchObject([{ text: "plan my week", providerId: "claude" }]);
});

test("Gemini gives steps, and Back cancels the sign-in and returns to the picker", async ({ page }) => {
  const host = await providerHost(page);
  host.setup.antigravity = { state: "signedOut", percent: 0 };
  await page.goto("/");
  await page.getByTestId("provider-select").getByRole("button", { name: "Gemini" }).click();
  await page.getByRole("button", { name: "Sign in with Google" }).click();
  await expect(page.getByTestId("provider-signin").getByRole("listitem")).toHaveCount(3);

  await page.getByRole("button", { name: "Back" }).click();
  await expect(page.getByTestId("provider-select")).toBeVisible();
  await expect(page.getByRole("button", { name: "Sign in with Google" })).toBeFocused();
  expect(host.calls).toEqual(["antigravity signin", "antigravity cancel"]);
});

test("a failed download says why and can be retried", async ({ page }) => {
  const host = await providerHost(page);
  host.setup.codex = { state: "missing", percent: 0, error: "Download failed: no connection" };
  await page.goto("/");
  await page.getByTestId("provider-select").getByRole("button", { name: "Codex" }).click();
  await expect(page.getByTestId("provider-setup")).toContainText("no connection");
  await page.getByRole("button", { name: "Retry" }).click();
  await expect(page.getByTestId("provider-setup")).toContainText("Downloading SDK");
});

test("Copilot needs no setup and sends at once", async ({ page }) => {
  const host = await providerHost(page);
  await page.goto("/");
  await expect(page.getByTestId("provider-select")).toBeVisible();
  await expect(page.getByTestId("provider-setup")).toHaveCount(0);
  await page.getByTestId("chat-input").fill("hi");
  await page.getByTestId("chat-input").press("Enter");
  await expect.poll(() => host.prompts).toMatchObject([{ providerId: "copilot" }]);
});

test("a refused message offers a way in without holding the next one back", async ({ page }) => {
  const host = await providerHost(page);
  host.setup.claude = { state: "ready", percent: 0, external: true };
  await page.route(/\/api\/session(\?|$)/, (route) =>
    route.fulfill({ json: { sessionId: null, state: "AuthRequired", providerId: "claude", messages: [], pendingPermissions: [] } }));
  await page.goto("/");
  await page.getByTestId("provider-select").getByRole("button", { name: "Claude" }).click();

  await expect(page.getByTestId("provider-setup").getByRole("button", { name: "Download" })).toBeVisible();
  await page.getByTestId("chat-input").fill("try again");
  await page.getByTestId("chat-input").press("Enter");
  await expect.poll(() => host.prompts).toMatchObject([{ providerId: "claude" }]);
});
