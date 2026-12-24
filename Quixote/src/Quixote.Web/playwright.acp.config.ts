import { defineConfig } from "@playwright/test";

export default defineConfig({
  testDir: "./tests/acp",
  outputDir: "./test-results/acp",
  timeout: 90_000,
  expect: { timeout: 15_000 },
  reporter: "list",
  use: { video: "on" },
});
