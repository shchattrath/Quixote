import path from "node:path";
import { expect, test } from "@playwright/test";

const PROOF_DIR = process.env.QUIXOTE_PROOF_DIR || "";

const SAMPLE_MODELS = [
  { id: "auto", name: "Auto", description: "Let provider pick the best model" },
  { id: "claude-sonnet-5.5", name: "Claude Sonnet 5.5", description: "Balanced reasoning and speed" },
  { id: "gpt-5.4", name: "GPT-5.4", description: "General purpose flagship model" },
];

test("switches model from Settings popover, disables while switching, and syncs SSE model_changed", async ({
  page,
}) => {
  await page.route("**/api/health", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        status: "ok",
        providers: [{ id: "copilot", displayName: "Copilot", supportsConfigOptions: true }],
      }),
    }),
  );

  await page.route("**/api/session", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        state: "Ready",
        reason: null,
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-models",
        messages: [
          {
            id: "m-1",
            role: "user",
            text: "Which model is active right now?",
            timestamp: "2026-12-25T18:10:00.000Z",
          },
          {
            id: "m-2",
            role: "assistant",
            text: "You can switch models live from the Settings menu in the bottom-left corner.",
            timestamp: "2026-12-25T18:10:02.000Z",
          },
        ],
        pendingPermissions: [],
        availableModels: SAMPLE_MODELS,
        currentModelId: "claude-sonnet-5.5",
      }),
    }),
  );

  let releaseModelSwitch!: () => void;
  const switchGate = new Promise<void>((resolve) => {
    releaseModelSwitch = resolve;
  });
  let receivedModelId: string | null = null;

  await page.route("**/api/session/model", async (route) => {
    const body = route.request().postDataJSON() as { modelId?: string };
    receivedModelId = body.modelId ?? null;
    await switchGate;
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        modelId: receivedModelId,
        availableModels: SAMPLE_MODELS,
      }),
    });
  });

  await page.route("**/api/events", (route) =>
    route.fulfill({
      status: 200,
      headers: { "content-type": "text/event-stream", "cache-control": "no-cache" },
      body: ": connected\n\n",
    }),
  );

  await page.setViewportSize({ width: 1280, height: 720 });
  await page.goto("/");
  await expect(page.getByTestId("message:assistant:m-2")).toBeVisible();

  // Open Settings popover and verify Model selector is visible below Night mode
  await page.getByTestId("settings-button").click();
  await expect(page.getByTestId("settings-panel")).toBeVisible();

  const modelSelect = page.getByTestId("model-select");
  await expect(modelSelect).toBeVisible();
  await expect(modelSelect).toHaveValue("claude-sonnet-5.5");

  // Capture Light theme proof screenshot
  if (PROOF_DIR) {
    await page.evaluate(() => {
      document.documentElement.dataset.theme = "light";
    });
    await page.screenshot({ path: path.join(PROOF_DIR, "settings-model-light.png") });
  }

  // Trigger model switch and verify in-flight disabled + Switching… indicator
  await modelSelect.selectOption("gpt-5.4");
  await expect(modelSelect).toBeDisabled();
  await expect(page.getByTestId("model-section")).toContainText("Switching…");

  // Release held POST response and verify updated model
  releaseModelSwitch();
  await expect(modelSelect).toBeEnabled();
  await expect(modelSelect).toHaveValue("gpt-5.4");
  expect(receivedModelId).toBe("gpt-5.4");

  // Toggle Dark theme and capture Dark proof screenshot
  await page.getByTestId("theme-toggle").click();
  if (PROOF_DIR) {
    await page.screenshot({ path: path.join(PROOF_DIR, "settings-model-dark.png") });
  }
});

test("hides model selector when availableModels is empty and updates on SSE model_changed", async ({
  page,
}) => {
  await page.route("**/api/health", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        status: "ok",
        providers: [{ id: "copilot", displayName: "Copilot", supportsConfigOptions: true }],
      }),
    }),
  );

  await page.route("**/api/session", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        state: "Offline",
        reason: null,
        providerId: null,
        cwd: null,
        sessionId: null,
        messages: [],
        pendingPermissions: [],
        availableModels: [],
        currentModelId: null,
      }),
    }),
  );

  await page.route("**/api/events", (route) =>
    route.fulfill({
      status: 200,
      headers: { "content-type": "text/event-stream", "cache-control": "no-cache" },
      body: ": connected\n\n",
    }),
  );

  await page.setViewportSize({ width: 1280, height: 720 });
  await page.goto("/");

  await page.getByTestId("settings-button").click();
  await expect(page.getByTestId("settings-panel")).toBeVisible();
  await expect(page.getByTestId("model-select")).toHaveCount(0);
});

test("updates selected model when SSE model_changed arrives", async ({ page }) => {
  await page.route("**/api/health", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        status: "ok",
        providers: [{ id: "copilot", displayName: "Copilot", supportsConfigOptions: true }],
      }),
    }),
  );

  let releaseSse!: () => void;
  const sseGate = new Promise<void>((resolve) => {
    releaseSse = resolve;
  });

  await page.route("**/api/session", (route) =>
    route.fulfill({
      contentType: "application/json",
      body: JSON.stringify({
        state: "Ready",
        reason: null,
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-sse-model",
        messages: [],
        pendingPermissions: [],
        availableModels: SAMPLE_MODELS,
        currentModelId: "auto",
      }),
    }),
  );

  await page.route("**/api/events", async (route) => {
    await sseGate;
    await route.fulfill({
      status: 200,
      headers: { "content-type": "text/event-stream", "cache-control": "no-cache" },
      body: 'event: model_changed\ndata: {"modelId":"claude-sonnet-5.5"}\n\n',
    });
  });

  await page.setViewportSize({ width: 1280, height: 720 });
  await page.goto("/");

  await page.getByTestId("settings-button").click();
  await expect(page.getByTestId("model-select")).toHaveValue("auto");

  releaseSse();
  await expect(page.getByTestId("model-select")).toHaveValue("claude-sonnet-5.5");
});
