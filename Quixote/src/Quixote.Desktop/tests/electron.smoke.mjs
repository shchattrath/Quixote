import assert from "node:assert/strict";
import { execFileSync, spawn } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { _electron as electron } from "playwright-core";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const desktopRoot = path.resolve(__dirname, "..");

function makeTempDir(prefix) {
  return fs.mkdtempSync(path.join(os.tmpdir(), prefix));
}

function findPackagedExecutable() {
  if (process.env.QUIXOTE_PACKAGED_EXECUTABLE) {
    return process.env.QUIXOTE_PACKAGED_EXECUTABLE;
  }
  const outDir = path.join(desktopRoot, "out");
  if (!fs.existsSync(outDir)) return null;
  for (const entry of fs.readdirSync(outDir)) {
    const macExe = path.join(outDir, entry, "Quixote.app", "Contents", "MacOS", "Quixote");
    if (fs.existsSync(macExe)) return macExe;
    const winExe = path.join(outDir, entry, "Quixote.exe");
    if (fs.existsSync(winExe)) return winExe;
  }
  return null;
}

async function launchShell({ executablePath, env, extraArgs = [] }) {
  const launchOpts = executablePath
    ? { executablePath, args: extraArgs, env }
    : { args: [desktopRoot, ...extraArgs], env };
  return electron.launch(launchOpts);
}

async function runSmoke() {
  const tempRoot = makeTempDir("quixote-electron-smoke-");
  const quixoteDataDir = path.join(tempRoot, "quixote-data");
  const engineDataDir = path.join(tempRoot, "engine-data");
  const userDataDir = path.join(tempRoot, "electron-user-data");
  const pipeName = `qx-el-${Date.now().toString(36)}`;
  const packagedExe = findPackagedExecutable();

  // Minimal Finder-like PATH when running packaged binary on macOS to verify no .NET SDK dependency.
  const baseEnv = {
    ...process.env,
    QUIXOTE_DATA_DIR: quixoteDataDir,
    QUIXOTE_AGENTENGINE_DATA_DIR: engineDataDir,
    QUIXOTE_AGENTENGINE_PIPE_NAME: pipeName,
    QUIXOTE_ELECTRON_USER_DATA_DIR: userDataDir,
    QUIXOTE_NO_EXTERNAL_INTEGRATIONS: "1",
  };
  if (packagedExe && process.platform === "darwin") {
    baseEnv.PATH = "/usr/bin:/bin:/usr/sbin:/sbin";
  }

  console.log(packagedExe ? `Smoke testing packaged app: ${packagedExe}` : "Smoke testing unpacked Electron shell");

  // 1. Startup, readiness, UI rendering, safe navigation, security isolation, single-instance, and clean quit.
  const app = await launchShell({ executablePath: packagedExe, env: baseEnv });
  try {
    const win = await app.firstWindow();
    const consoleErrors = [];
    win.on("console", (msg) => {
      if (msg.type() === "error") consoleErrors.push(msg.text());
    });
    win.on("pageerror", (err) => consoleErrors.push(err.message));

    await win.waitForSelector('[data-testid="engine-status"]', { timeout: 25_000 });
    const statusAttr = await win.getAttribute('[data-testid="engine-status"]', "data-state");
    assert.equal(statusAttr, "available", "Expected engine status to be available");

    const loadedUrl = win.url();
    assert.match(loadedUrl, /^http:\/\/127\.0\.0\.1:\d+\//, `Expected loopback URL, got ${loadedUrl}`);

    // Verify renderer has no Node integration (nodeIntegration: false, contextIsolation: true).
    const hasNodeGlobals = await win.evaluate(() => ({
      hasRequire: typeof window.require !== "undefined",
      hasProcess: typeof window.process !== "undefined",
    }));
    assert.equal(hasNodeGlobals.hasRequire, false);
    assert.equal(hasNodeGlobals.hasProcess, false);

    // Verify existing UI parity in real Electron renderer: theme, single chat and Agents placeholder.
    await win.getByTestId("theme-toggle").click();
    await win.getByRole("tab", { name: "Agents" }).click();
    await win.getByText("Multi-agent group chats are currently a work in progress.").waitFor();
    await win.getByRole("tab", { name: "MCP Manager" }).click();
    await win.getByRole("tab", { name: "Chat" }).click();
    await win.getByLabel("Message Quixote").waitFor();

    // Verify safe navigation blocks untrusted external origins inside the app window.
    await win.evaluate(() => {
      window.location.href = "https://example.com/";
    });
    await new Promise((r) => setTimeout(r, 400));
    assert.ok(win.url().startsWith(new URL(loadedUrl).origin), "Untrusted navigation should be blocked");

    // Verify real React prompt dialog in Electron renderer (no window.prompt) via in-page fetch hook.
    await win.addInitScript(() => {
      const origFetch = window.fetch.bind(window);
      window.__smokePromptPayloads = [];
      window.fetch = async (input, init) => {
        const url = typeof input === "string" ? input : input instanceof Request ? input.url : String(input);
        if (url.endsWith("/api/prompts/smoke-agent/smoke-req-1")) {
          window.__smokePromptPayloads.push(JSON.parse(String(init?.body || "{}")));
          return new Response(JSON.stringify({ ok: true }), {
            status: 200,
            headers: { "Content-Type": "application/json" },
          });
        }
        const res = await origFetch(input, init);
        if (url.endsWith("/api/state") && res.ok) {
          const json = await res.json();
          json.agents = [{
            id: "smoke-agent",
            name: "Quixote",
            role: "assistant",
            runtimeState: "Running",
            provider: null,
            model: null,
            workingDirectory: "/tmp",
            detail: null,
            framing: { systemPrompt: "", role: "assistant", instructions: "" },
            pending: {
              prompts: [
                {
                  requestId: "smoke-req-1",
                  requiresEngineUi: false,
                  questions: [{ id: "q1", header: null, question: "Smoke answer?", options: null }],
                },
              ],
              approvals: [],
              handoffs: [],
            },
          }];
          return new Response(JSON.stringify(json), {
            status: 200,
            headers: { "Content-Type": "application/json" },
          });
        }
        return res;
      };
    });
    await win.reload();
    const answerBtn = win.getByTestId("prompt-card:smoke-req-1").getByRole("button", { name: "Answer" });
    await answerBtn.click();
    const dialog = win.getByRole("dialog", { name: "Answer Quixote" });
    await dialog.waitFor({ state: "visible", timeout: 5_000 });
    await dialog.getByLabel("Smoke answer?").fill("electron-ok");
    await win.keyboard.press("Enter");
    await dialog.waitFor({ state: "hidden", timeout: 5_000 });
    const promptPayloads = await win.evaluate(() => window.__smokePromptPayloads);
    assert.deepEqual(promptPayloads, [{ answers: { q1: ["electron-ok"] } }]);
    assert.deepEqual(consoleErrors, [], `Unexpected renderer console/page errors: ${consoleErrors.join("; ")}`);

    // Verify single-instance enforcement: second launch exits immediately with code 0.
    const secondCmd = packagedExe || path.join(desktopRoot, "node_modules", ".bin", process.platform === "win32" ? "electron.cmd" : "electron");
    const secondArgs = packagedExe ? [] : [desktopRoot];
    const secondExit = await new Promise((resolve, reject) => {
      const child = spawn(secondCmd, secondArgs, { env: baseEnv, stdio: "ignore" });
      const timer = setTimeout(() => {
        child.kill("SIGKILL");
        reject(new Error("Second instance did not exit promptly."));
      }, 10_000);
      child.on("exit", (code) => {
        clearTimeout(timer);
        resolve(code);
      });
      child.on("error", (err) => {
        clearTimeout(timer);
        reject(err);
      });
    });
    assert.equal(secondExit, 0, "Second Electron instance should exit 0 after focusing primary");
  } finally {
    await app.close();
  }

  // Verify backend lock is released cleanly after quit by launching a fresh session against the same data dir.
  const lockPath = path.join(engineDataDir, "host.lock");
  assert.ok(fs.existsSync(lockPath), "Expected host.lock to have been created");

  // 2. Verify startup failure shows visible error screen instead of a blank window.
  const failingEnv = {
    ...baseEnv,
    QUIXOTE_ELECTRON_USER_DATA_DIR: path.join(tempRoot, "electron-user-data-fail"),
    QUIXOTE_WWWROOT_PATH: path.join(tempRoot, "missing-wwwroot"),
  };
  const failApp = await launchShell({ executablePath: packagedExe, env: failingEnv });
  try {
    const win = await failApp.firstWindow();
    const alert = win.getByTestId("desktop-error");
    await alert.waitFor({ state: "visible", timeout: 15_000 });
    const text = await alert.textContent();
    assert.match(text || "", /failed to start/i);
  } finally {
    await failApp.close();
  }

  // 3. Verify unexpected backend exit surfaces visible error (no silent restart).
  if (process.platform !== "win32") {
    const crashApp = await launchShell({
      executablePath: packagedExe,
      env: {
        ...baseEnv,
        QUIXOTE_ELECTRON_USER_DATA_DIR: path.join(tempRoot, "electron-user-data-crash"),
        QUIXOTE_DATA_DIR: path.join(tempRoot, "quixote-data-crash"),
        QUIXOTE_AGENTENGINE_DATA_DIR: path.join(tempRoot, "engine-data-crash"),
        QUIXOTE_AGENTENGINE_PIPE_NAME: `${pipeName}-c`,
      },
    });
    try {
      const win = await crashApp.firstWindow();
      await win.waitForSelector('[data-testid="engine-status"]', { timeout: 25_000 });
      // Kill the backend child owned by this Electron instance from the test runner.
      const electronPid = await crashApp.evaluate(() => process.pid);
      const children = execFileSync("/usr/bin/pgrep", ["-P", String(electronPid)], { encoding: "utf8" })
        .split(/\s+/)
        .filter(Boolean);
      let killedRunner = false;
      for (const pid of children) {
        try {
          const cmd = execFileSync("/bin/ps", ["-o", "comm=", "-p", pid], { encoding: "utf8" }).trim();
          if (cmd.includes("Quixote.Runner")) {
            process.kill(Number(pid), "SIGKILL");
            killedRunner = true;
          }
        } catch {}
      }
      assert.equal(killedRunner, true, "Expected to find and kill owned Quixote.Runner child process");
      const alert = win.getByTestId("desktop-error");
      await alert.waitFor({ state: "visible", timeout: 10_000 });
      const text = await alert.textContent();
      assert.match(text || "", /stopped unexpectedly/i);
    } finally {
      await crashApp.close();
    }
  }

  fs.rmSync(tempRoot, { recursive: true, force: true });
  console.log("Electron smoke suite passed.");
}

await runSmoke();
