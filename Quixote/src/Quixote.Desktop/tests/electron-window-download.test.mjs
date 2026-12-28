import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { _electron as electron } from "playwright-core";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const desktopRoot = path.resolve(__dirname, "..");

async function run() {
  const tempRoot = fs.mkdtempSync(path.join(os.tmpdir(), "quixote-electron-download-"));
  const downloadTarget = path.join(tempRoot, "electron-split.csv");
  const env = {
    ...process.env,
    QUIXOTE_DATA_DIR: path.join(tempRoot, "quixote-data"),
    QUIXOTE_AGENTENGINE_DATA_DIR: path.join(tempRoot, "engine-data"),
    QUIXOTE_ELECTRON_USER_DATA_DIR: path.join(tempRoot, "electron-user-data"),
    QUIXOTE_NO_EXTERNAL_INTEGRATIONS: "1",
    QUIXOTE_ELECTRON_HIDDEN: "1",
  };

  const app = await electron.launch({ args: [desktopRoot], env });
  try {
    const win = await app.firstWindow();
    win.on("console", (msg) => console.log(`[electron console:${msg.type()}]`, msg.text()));
    win.on("pageerror", (err) => console.log(`[electron pageerror]`, err.message));

    // Confirm the Electron window stays hidden (nothing popped up on screen).
    const allHidden = await app.evaluate(({ BrowserWindow }) =>
      BrowserWindow.getAllWindows().every((w) => !w.isVisible()),
    );
    assert.equal(allHidden, true, "Expected Electron window to stay hidden during test");

    await win.waitForURL(/^http:\/\/127\.0\.0\.1:\d+\//, { timeout: 25_000 });
    const origin = new URL(win.url()).origin;

    // 1. Verify forged-Origin local request without X-Quixote-Ui-Token is refused (403).
    const forgedRes = await fetch(`${origin}/api/windows/nonexistent/internet`, {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        Origin: origin,
      },
      body: JSON.stringify({ approved: true }),
    });
    assert.equal(forgedRes.status, 403, `Expected 403 for forged-Origin request, got ${forgedRes.status}`);

    // 2. Verify top-level Electron UI request passes the UI-token auth gate (404 window not found, not 403).
    const uiStatus = await win.evaluate(async () => {
      const res = await fetch("/api/windows/nonexistent/internet", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ approved: true }),
      });
      return res.status;
    });
    assert.equal(uiStatus, 404, `Expected 404 (auth passed, window missing) from Electron UI, got ${uiStatus}`);

    // 3. Mount a sandboxed iframe with PR #130's sandbox attribute and trigger a real Electron file download.
    await win.evaluate(() => {
      const html = `<!doctype html><html><body>
        <a id="dl" download="electron-split.csv" href="data:text/csv;charset=utf-8,item%2Camount%0ACoffee%2C4.50%0A">Export CSV</a>
      </body></html>`;
      const iframe = document.createElement("iframe");
      iframe.id = "electron-download-test-frame";
      iframe.setAttribute("sandbox", "allow-scripts allow-forms allow-downloads allow-modals");
      iframe.src = URL.createObjectURL(new Blob([html], { type: "text/html" }));
      document.body.appendChild(iframe);
    });

    // Attach Electron main-process will-download handler synchronously to capture the real file download without an OS dialog.
    await app.evaluate(({ session }, savePath) => {
      globalThis.__electronDownloadResult = null;
      session.defaultSession.once("will-download", (_event, item) => {
        item.setSavePath(savePath);
        const filename = item.getFilename();
        item.once("done", (_e, state) => {
          globalThis.__electronDownloadResult = { filename, state, savePath: item.getSavePath() };
        });
      });
    }, downloadTarget);

    await win.frameLocator("#electron-download-test-frame").locator("#dl").click();

    let dlResult = null;
    for (let i = 0; i < 40; i++) {
      dlResult = await app.evaluate(() => globalThis.__electronDownloadResult);
      if (dlResult) break;
      await new Promise((r) => setTimeout(r, 150));
    }
    assert.ok(dlResult, "Expected Electron will-download to fire and complete");
    assert.equal(dlResult.state, "completed", `Expected download state completed, got ${dlResult.state}`);
    assert.equal(dlResult.filename, "electron-split.csv");
    assert.ok(fs.existsSync(downloadTarget), "Expected downloaded file to exist on disk");
    const content = fs.readFileSync(downloadTarget, "utf8");
    assert.equal(content, "item,amount\nCoffee,4.50\n");

    console.log("PASS: Hidden Electron shell verified real file download (electron-split.csv) + UI-only token auth gate.");
  } finally {
    await app.close();
    fs.rmSync(tempRoot, { recursive: true, force: true });
  }
}

run().catch((err) => {
  console.error(err);
  process.exit(1);
});
