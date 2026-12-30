import { expect, test } from "@playwright/test";

test("a blank working directory box shows which folder the agent will use", async ({ page }) => {
  await page.route("**/api/health", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        status: "ok",
        providers: [{ id: "copilot", displayName: "Copilot" }],
        defaultCwd: "/Users/sam/Quixote Workspace",
      }),
    }),
  );
  await page.route("**/api/session", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({ state: "Offline", cwd: null, messages: [], pendingPermissions: [] }),
    }),
  );
  await page.goto("/");

  const box = page.getByTestId("cwd-input");
  await expect(box).toHaveAttribute("placeholder", "Quixote Workspace");
  await expect(box).toHaveAttribute("title", "Working directory: /Users/sam/Quixote Workspace");
});
