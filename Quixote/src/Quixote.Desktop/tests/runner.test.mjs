import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { createRequire } from "node:module";

const require = createRequire(import.meta.url);
const {
  RunnerSupervisor,
  buildCspForRequest,
  buildRuntimeEnvironment,
  isAllowedExternalUrl,
  isPopoutUrl,
  resolveRuntimePaths,
  validateReadyMessage,
  ensureWorkspace,
} = require("../src/runner.js");

test("validateReadyMessage accepts valid loopback HTTP ready payloads and rejects malformed output", () => {
  assert.equal(
    validateReadyMessage('{"type":"ready","url":"http://127.0.0.1:54321/"}'),
    "http://127.0.0.1:54321/",
  );
  assert.throws(() => validateReadyMessage("not-json"));
  assert.throws(() => validateReadyMessage('{"type":"other","url":"http://127.0.0.1:54321/"}'));
  assert.throws(() => validateReadyMessage('{"type":"ready","url":"https://127.0.0.1:54321/"}'));
  assert.throws(() => validateReadyMessage('{"type":"ready","url":"http://evil.example:54321/"}'));
  assert.throws(() => validateReadyMessage('{"type":"ready","url":"http://127.0.0.1/"}'));
  assert.throws(() => validateReadyMessage('{"type":"ready","url":"http://127.0.0.1:54321/?token=secret"}'));
});

test("isAllowedExternalUrl only permits http and https schemes", () => {
  assert.equal(isAllowedExternalUrl("https://github.com/example"), true);
  assert.equal(isAllowedExternalUrl("http://example.com"), true);
  assert.equal(isAllowedExternalUrl("file:///etc/passwd"), false);
  assert.equal(isAllowedExternalUrl("javascript:alert(1)"), false);
  assert.equal(isAllowedExternalUrl("not a url"), false);
});

test("buildCspForRequest applies locked mainFrame CSP and strict sandbox subFrame CSP for window frames", () => {
  const origin = "http://127.0.0.1:54321";
  const mainCsp = buildCspForRequest(`${origin}/`, origin, "mainFrame");
  assert.ok(mainCsp.includes("frame-src 'self'"));
  assert.ok(mainCsp.includes("script-src 'self';"));
  assert.ok(!mainCsp.includes("sha256-"));
  assert.ok(!mainCsp.includes("script-src 'unsafe-inline'"));

  const frameCsp = buildCspForRequest(`${origin}/api/windows/win-1/frame?v=1&theme=light`, origin, "subFrame");
  assert.ok(frameCsp.includes("default-src 'none'"));
  assert.ok(frameCsp.includes("script-src 'unsafe-inline'"));
  assert.ok(frameCsp.includes("connect-src 'none'"));
  assert.ok(frameCsp.includes("frame-ancestors 'self'"));

  assert.equal(buildCspForRequest("https://evil.example/api/windows/win-1/frame", origin, "subFrame"), null);
  assert.equal(buildCspForRequest(`${origin}/api/session`, origin, "xhr"), null);
});

test("resolveRuntimePaths selects platform binaries for packaged bundles", () => {
  const mac = resolveRuntimePaths({
    isPackaged: true,
    resourcesPath: "/Applications/Quixote App.app/Contents/Resources",
    desktopRoot: "/ignored",
    env: {},
    platform: "darwin",
  });
  assert.equal(mac.runnerPath, path.join("/Applications/Quixote App.app/Contents/Resources", "runner", "Quixote.Runner"));
  assert.equal(mac.wwwRootPath, path.join("/Applications/Quixote App.app/Contents/Resources", "wwwroot"));

  const win = resolveRuntimePaths({
    isPackaged: true,
    resourcesPath: "C:\\Program Files\\Quixote\\resources",
    desktopRoot: "/ignored",
    env: {},
    platform: "win32",
  });
  assert.ok(win.runnerPath.endsWith("Quixote.Runner.exe"));
});

test("buildRuntimeEnvironment augments minimal macOS Finder PATH", () => {
  const env = buildRuntimeEnvironment({ PATH: "/usr/bin:/bin" }, "darwin", os.homedir());
  assert.ok(env.PATH.startsWith("/usr/bin:/bin"));
  if (fs.existsSync("/opt/homebrew/bin")) {
    assert.ok(env.PATH.split(":").includes("/opt/homebrew/bin"));
  }
});

test("RunnerSupervisor rejects missing executable and malformed readiness output", async () => {
  const missing = new RunnerSupervisor({
    runnerPath: path.join(os.tmpdir(), "nonexistent-quixote-runner-" + Date.now()),
    wwwRootPath: os.tmpdir(),
  });
  await assert.rejects(() => missing.start(), /missing/i);

  const badScript = path.join(os.tmpdir(), `bad-runner-${Date.now()}.mjs`);
  fs.writeFileSync(badScript, 'console.log("not-valid-ready");\n');
  try {
    const malformed = new RunnerSupervisor({
      runnerPath: process.execPath,
      wwwRootPath: os.tmpdir(),
      mcpBridgePath: os.tmpdir(),
      extraArgs: [badScript],
      startTimeoutMs: 5_000,
    });
    // Override spawn args by passing badScript as first arg? Note RunnerSupervisor puts --wwwroot first,
    // so test via a tiny executable script on Unix or node -e wrapper.
    if (process.platform !== "win32") {
      const shPath = path.join(os.tmpdir(), `bad-runner-${Date.now()}.sh`);
      fs.writeFileSync(shPath, '#!/bin/sh\necho "bad-output"\nsleep 5\n', { mode: 0o755 });
      try {
        const supervisor = new RunnerSupervisor({
          runnerPath: shPath,
          wwwRootPath: os.tmpdir(),
          mcpBridgePath: os.tmpdir(),
          startTimeoutMs: 5_000,
          shutdownTimeoutMs: 1_000,
        });
        await assert.rejects(() => supervisor.start(), /Malformed backend readiness output/);
        await supervisor.stop();
      } finally {
        fs.rmSync(shPath, { force: true });
      }
    }
    void malformed;
  } finally {
    fs.rmSync(badScript, { force: true });
  }
});

test("only the app's own popout.html may open as a second window", () => {
  const origin = "http://127.0.0.1:5000";
  assert.equal(isPopoutUrl(`${origin}/popout.html?id=abc`, origin), true);
  for (const url of [`${origin}/`, `${origin}/api/windows/a/frame`, "http://127.0.0.1:5001/popout.html", "https://example.com/popout.html", "about:blank", "nonsense"]) {
    assert.equal(isPopoutUrl(url, origin), false, url);
  }
  assert.equal(isPopoutUrl(`${origin}/popout.html`, null), false);
});

test("RunnerSupervisor starts the backend in the folder it is given", { skip: process.platform === "win32" }, async () => {
  const dir = fs.realpathSync(fs.mkdtempSync(path.join(os.tmpdir(), "quixote-cwd-")));
  const script = path.join(dir, "runner.sh");
  fs.writeFileSync(script, '#!/bin/sh\npwd -P > "$0.cwd"\necho \'{"type":"ready","url":"http://127.0.0.1:5000/"}\'\nread _\n', { mode: 0o755 });
  const supervisor = new RunnerSupervisor({ runnerPath: script, wwwRootPath: dir, cwd: dir, shutdownTimeoutMs: 1_000 });
  try {
    await supervisor.start();
    assert.equal(fs.readFileSync(`${script}.cwd`, "utf8").trim(), dir);
  } finally {
    await supervisor.stop();
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

test("the packaged app's agent folder is its own, inside home, and can be reused", () => {
  const home = fs.mkdtempSync(path.join(os.tmpdir(), "quixote-home-"));
  try {
    const dir = ensureWorkspace(home);
    assert.equal(dir, path.join(home, "Quixote Workspace"));
    assert.equal(ensureWorkspace(home), dir);
    assert.ok(fs.statSync(dir).isDirectory());
  } finally {
    fs.rmSync(home, { recursive: true, force: true });
  }
});

test("writing to a runner that already died does not raise an uncaught EPIPE", { skip: process.platform === "win32" }, async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "quixote-epipe-"));
  const runnerPath = path.join(dir, "runner");
  fs.writeFileSync(runnerPath, '#!/bin/sh\necho \'{"type":"ready","url":"http://127.0.0.1:5555/"}\'\nexec cat >/dev/null\n', { mode: 0o755 });
  for (const write of [(s) => s.stop(), (s) => s.sendUiToken("token")]) {
    const supervisor = new RunnerSupervisor({ runnerPath, wwwRootPath: dir, env: process.env });
    await supervisor.start();
    supervisor.child.kill("SIGKILL");
    // Block so Node has not yet seen the exit when the write happens.
    Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 300);
    await write(supervisor);
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  fs.rmSync(dir, { recursive: true, force: true });
});
