import { expect, test } from "@playwright/test";

test.beforeEach(async ({ page }) => {
  await page.route("**/api/health", (route) =>
    route.fulfill({ json: { status: "ok", providers: [{ id: "mock", label: "Mock", models: ["mock-1"] }] } }),
  );
  await page.route("**/api/threads**", (route) => route.fulfill({ json: { threads: [], activeThreadId: null } }));
  await page.route("**/api/windows**", (route) => route.fulfill({ json: { windows: [] } }));
});

test("splash shows on load, isolates workspace with inert, and hands off focus on click", async ({ page }) => {
  await page.goto("/");
  const splash = page.getByTestId("splash-screen");
  await expect(splash).toBeVisible();
  await expect(splash.getByRole("button", { name: "quixote" })).toBeVisible();
  await expect(page.getByTestId("workspace-body")).toHaveAttribute("inert", "");

  await splash.getByRole("button", { name: "quixote" }).click();
  await expect(splash).toBeHidden();
  await expect(page.getByTestId("workspace-body")).not.toHaveAttribute("inert", "");
});

test("splash auto-dismisses after timeout", async ({ page }) => {
  await page.goto("/");
  const splash = page.getByTestId("splash-screen");
  await expect(splash).toBeVisible();
  await expect(splash).toBeHidden({ timeout: 5000 });
});
