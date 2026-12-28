// Hidden-window check: the real desktop shell lets the UI pop a tab out, and only that.
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { _electron as electron } from "playwright-core";

const desktopRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const tempRoot = fs.mkdtempSync(path.join(os.tmpdir(), "quixote-electron-popout-"));
const env = {
  ...process.env,
  QUIXOTE_DATA_DIR: path.join(tempRoot, "quixote-data"),
  QUIXOTE_AGENTENGINE_DATA_DIR: path.join(tempRoot, "engine-data"),
  QUIXOTE_AGENTENGINE_PIPE_NAME: `qx-pop-${Date.now().toString(36)}`,
  QUIXOTE_ELECTRON_USER_DATA_DIR: path.join(tempRoot, "electron-user-data"),
  QUIXOTE_NO_EXTERNAL_INTEGRATIONS: "1",
  QUIXOTE_ELECTRON_HIDDEN: "1",
};

const app = await electron.launch({ args: [desktopRoot], env });
try {
  const win = await app.firstWindow();
  await win.waitForURL(/^http:\/\/127\.0\.0\.1:\d+\//, { timeout: 25_000 });
  const count = () => app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows().length);

  assert.equal(await win.evaluate(() => window.open("/index.html") === null), true, "other pages stay blocked");
  const [popout] = await Promise.all([app.waitForEvent("window"), win.evaluate(() => void window.open("popout.html?id=t", "t"))]);
  await popout.waitForURL(/popout\.html/);
  assert.equal(await popout.evaluate(() => typeof window.require), "undefined");
  assert.equal(await popout.evaluate(() => window.open("popout.html?id=u", "u") === null), true, "no nested pop-outs");
  assert.equal(await app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows().every((w) => !w.isVisible())), true);
  assert.equal(await count(), 2);

  // Closing the main window takes the pop-out with it, so the app can quit.
  const closed = app.waitForEvent("close");
  await app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows().find((w) => !w.webContents.getURL().includes("popout")).close()).catch(() => {});
  await closed;
  console.log("PASS: desktop pop-out opens hardened, other window.open calls stay blocked, app quits cleanly.");
} finally {
  await app.close().catch(() => {});
  fs.rmSync(tempRoot, { recursive: true, force: true });
}
