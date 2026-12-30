import { test, expect } from "@playwright/test";

// The composer is off while a provider needs sign-in, so the banner Retry is the only way back.
test("has no Start button; sign-in required recovers through Retry", async ({ page }) => {
  let started = false;
  const snapshot = () => ({
    state: started ? "Offline" : "AuthRequired",
    reason: started ? null : "Run `copilot login`, then retry.",
    providerId: "copilot",
    cwd: ".",
    sessionId: null,
    messages: [],
    pendingPermissions: [],
  });
  await page.route("**/api/health", (route) =>
    route.fulfill({ json: { status: "ok", providers: [{ id: "copilot", displayName: "GitHub Copilot" }] } }),
  );
  await page.route("**/api/session", (route) => route.fulfill({ json: snapshot() }));
  await page.route("**/api/session/start", (route) => {
    started = true;
    return route.fulfill({ json: snapshot() });
  });

  await page.goto("/");
  await expect(page.getByRole("button", { name: "Retry" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Start", exact: true })).toHaveCount(0);
  await page.getByRole("button", { name: "Retry" }).click();
  await expect.poll(() => started).toBe(true);
});
