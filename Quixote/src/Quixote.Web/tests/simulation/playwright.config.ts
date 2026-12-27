import { defineConfig } from "@playwright/test";
import base from "../../playwright.config";

export default defineConfig({
  ...base,
  testDir: ".",
  workers: 1,
  use: { ...base.use, trace: "on" },
  webServer: { ...base.webServer, cwd: process.cwd(), reuseExistingServer: false },
});
