const { spawn } = require("node:child_process");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const readline = require("node:readline");

const DEFAULT_START_TIMEOUT_MS = 30_000;
const DEFAULT_SHUTDOWN_TIMEOUT_MS = 10_000;
const MAX_STDERR_CHARS = 4_000;

function exeName(base, platform = process.platform) {
  return platform === "win32" ? `${base}.exe` : base;
}

function validateReadyMessage(line) {
  let parsed;
  try {
    parsed = JSON.parse(line);
  } catch {
    throw new Error(`Malformed backend readiness output: ${line.slice(0, 120)}`);
  }

  if (!parsed || typeof parsed !== "object" || parsed.type !== "ready" || typeof parsed.url !== "string") {
    throw new Error("Backend readiness message must be a JSON object with type 'ready' and a string 'url'.");
  }

  let uri;
  try {
    uri = new URL(parsed.url);
  } catch {
    throw new Error(`Backend reported an invalid readiness URL: ${parsed.url}`);
  }

  const port = Number(uri.port);
  if (
    uri.protocol !== "http:" ||
    uri.hostname !== "127.0.0.1" ||
    !Number.isInteger(port) ||
    port < 1 ||
    port > 65535 ||
    uri.username ||
    uri.password ||
    uri.search ||
    uri.hash
  ) {
    throw new Error(`Backend readiness URL must be an http://127.0.0.1:<port>/ loopback address, got: ${parsed.url}`);
  }

  return `${uri.origin}/`;
}

function isAllowedExternalUrl(rawUrl) {
  try {
    const uri = new URL(rawUrl);
    return uri.protocol === "http:" || uri.protocol === "https:";
  } catch {
    return false;
  }
}

function buildRuntimeEnvironment(baseEnv = process.env, platform = process.platform, homeDir = os.homedir()) {
  const env = { ...baseEnv };
  if (platform === "darwin") {
    // Finder launches inherit a minimal PATH; include standard Homebrew/user locations without running shell rc files.
    const existing = (env.PATH || "").split(":").filter(Boolean);
    const extras = [
      "/opt/homebrew/bin",
      "/usr/local/bin",
      "/opt/local/bin",
      path.join(homeDir, ".local", "bin"),
      path.join(homeDir, ".npm-global", "bin"),
      path.join(homeDir, ".volta", "bin"),
      path.join(homeDir, ".asdf", "shims"),
    ];
    for (const dir of extras) {
      if (!existing.includes(dir) && fs.existsSync(dir)) {
        existing.push(dir);
      }
    }
    env.PATH = existing.join(":");
    if (!env.DOTNET_ROOT && !env.DOTNET_ROOT_ARM64) {
      for (const candidate of ["/opt/homebrew/opt/dotnet@10/libexec", "/opt/homebrew/opt/dotnet/libexec"]) {
        if (fs.existsSync(path.join(candidate, "dotnet"))) {
          env.DOTNET_ROOT = candidate;
          break;
        }
      }
    }
  }
  return env;
}

// The agent's default folder in the packaged app. Finder would otherwise start it in "/".
// Not under Documents or Desktop, which macOS guards with a permission prompt.
function ensureWorkspace(homeDir = os.homedir()) {
  const dir = path.join(homeDir, "Quixote Workspace");
  fs.mkdirSync(dir, { recursive: true });
  return dir;
}

function resolveRuntimePaths({
  isPackaged,
  resourcesPath,
  desktopRoot,
  env = process.env,
  platform = process.platform,
}) {
  const runnerBinary = exeName("Quixote.Runner", platform);

  if (isPackaged) {
    return {
      runnerPath: env.QUIXOTE_RUNNER_PATH || path.join(resourcesPath, "runner", runnerBinary),
      wwwRootPath: env.QUIXOTE_WWWROOT_PATH || path.join(resourcesPath, "wwwroot"),
    };
  }

  const repoRoot = path.resolve(desktopRoot, "..", "..", "..");
  const stagedRoot = path.join(desktopRoot, "staged-resources");
  const stagedRunner = path.join(stagedRoot, "runner", runnerBinary);
  const stagedWeb = path.join(stagedRoot, "wwwroot");

  const defaultRunner = fs.existsSync(stagedRunner)
    ? stagedRunner
    : path.join(repoRoot, "Quixote", "src", "Quixote.Runner", "bin", "Release", "net10.0", runnerBinary);
  const defaultWeb = fs.existsSync(path.join(stagedWeb, "index.html"))
    ? stagedWeb
    : path.join(repoRoot, "Quixote", "src", "Quixote.Web", "dist");

  return {
    runnerPath: env.QUIXOTE_RUNNER_PATH || defaultRunner,
    wwwRootPath: env.QUIXOTE_WWWROOT_PATH || defaultWeb,
  };
}

class RunnerSupervisor {
  constructor(options) {
    this.runnerPath = options.runnerPath;
    this.wwwRootPath = options.wwwRootPath;
    // The runner starts downloaded agents with this app's own Node.
    this.env = { ...(options.env || buildRuntimeEnvironment()), QUIXOTE_NODE: process.execPath };
    this.cwd = options.cwd;
    this.extraArgs = options.extraArgs || [];
    this.startTimeoutMs = options.startTimeoutMs || DEFAULT_START_TIMEOUT_MS;
    this.shutdownTimeoutMs = options.shutdownTimeoutMs || DEFAULT_SHUTDOWN_TIMEOUT_MS;
    this.onUnexpectedExit = options.onUnexpectedExit || null;

    this.child = null;
    this.readyUrl = null;
    this.stderrTail = "";
    this.stopping = false;
    this.stopPromise = null;
  }

  start() {
    if (this.child) {
      return Promise.reject(new Error("Quixote backend is already running."));
    }
    if (!fs.existsSync(this.runnerPath)) {
      return Promise.reject(new Error(`Quixote backend executable is missing at '${this.runnerPath}'.`));
    }

    this.stopping = false;
    this.stopPromise = null;
    this.readyUrl = null;
    this.stderrTail = "";

    const args = [
      "--wwwroot",
      this.wwwRootPath,
      ...this.extraArgs,
    ];

    const child = spawn(this.runnerPath, args, {
      stdio: ["pipe", "pipe", "pipe"],
      env: this.env,
      cwd: this.cwd,
      windowsHide: true,
    });
    this.child = child;
    // A runner that dies first makes writes fail with an asynchronous EPIPE; the exit handler reports the death.
    child.stdin.on("error", () => {});

    return new Promise((resolve, reject) => {
      let settled = false;
      const finishError = (err) => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        reject(err);
      };
      const finishReady = (url) => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        this.readyUrl = url;
        resolve(url);
      };

      const timer = setTimeout(() => {
        void this.stop();
        finishError(new Error(`Quixote backend timed out after ${Math.round(this.startTimeoutMs / 1000)}s.`));
      }, this.startTimeoutMs);

      child.stderr.setEncoding("utf8");
      child.stderr.on("data", (chunk) => {
        this.stderrTail = (this.stderrTail + chunk).slice(-MAX_STDERR_CHARS);
      });

      const rl = readline.createInterface({ input: child.stdout });
      rl.on("line", (line) => {
        if (settled) return;
        try {
          const url = validateReadyMessage(line);
          finishReady(url);
        } catch (err) {
          void this.stop();
          finishError(err);
        }
      });

      child.on("error", (err) => {
        rl.close();
        this.child = null;
        finishError(new Error(`Failed to launch Quixote backend: ${err.message}`));
      });

      child.on("exit", (code, signal) => {
        rl.close();
        this.child = null;
        const detail = this.stderrTail.trim();
        const exitSummary = signal
          ? `Quixote backend terminated by signal ${signal}.`
          : `Quixote backend exited unexpectedly (code ${code ?? "unknown"}).`;
        const message = detail ? `${exitSummary}\n${detail}` : exitSummary;

        if (!settled) {
          finishError(new Error(message));
          return;
        }

        if (!this.stopping && this.onUnexpectedExit) {
          this.onUnexpectedExit(message);
        }
      });
    });
  }

  sendUiToken(token) {
    const child = this.child;
    if (!child || child.exitCode !== null || !child.stdin || child.stdin.destroyed) {
      return false;
    }
    try {
      child.stdin.write(`${JSON.stringify({ type: "ui_token", token })}\n`);
      return true;
    } catch {
      return false;
    }
  }

  stop() {
    if (this.stopPromise) {
      return this.stopPromise;
    }

    this.stopping = true;
    const child = this.child;
    if (!child || child.exitCode !== null) {
      this.stopPromise = Promise.resolve();
      return this.stopPromise;
    }

    this.stopPromise = new Promise((resolve) => {
      let done = false;
      const finish = () => {
        if (done) return;
        done = true;
        clearTimeout(killTimer);
        clearTimeout(hardTimer);
        resolve();
      };

      child.once("exit", finish);

      try {
        if (child.stdin && !child.stdin.destroyed) {
          child.stdin.end(`${JSON.stringify({ type: "shutdown" })}\n`);
        }
      } catch {
        // Stdin may already be closed; fallback timers below terminate the owned process.
      }

      const killTimer = setTimeout(() => {
        terminateOwnedProcess(child, false);
      }, this.shutdownTimeoutMs);

      const hardTimer = setTimeout(() => {
        terminateOwnedProcess(child, true);
        finish();
      }, this.shutdownTimeoutMs + 2_000);
    });

    return this.stopPromise;
  }
}

function terminateOwnedProcess(child, force) {
  if (!child || child.exitCode !== null) return;
  try {
    if (process.platform === "win32" && child.pid) {
      const killer = spawn("taskkill", ["/PID", String(child.pid), "/T", ...(force ? ["/F"] : [])], {
        stdio: "ignore",
        windowsHide: true,
      });
      killer.unref();
    } else {
      child.kill(force ? "SIGKILL" : "SIGTERM");
    }
  } catch {
  }
}

const MAIN_FRAME_CSP = [
  "default-src 'self'",
  "script-src 'self'",
  "style-src 'self' 'unsafe-inline'",
  "font-src 'self'",
  "img-src 'self' data: blob:",
  "connect-src 'self'",
  "frame-src 'self' blob:",
  "object-src 'none'",
  "base-uri 'self'",
  "frame-ancestors 'none'",
].join("; ");

const SANDBOX_SUBFRAME_CSP = [
  "default-src 'none'",
  "script-src 'unsafe-inline'",
  "style-src 'unsafe-inline'",
  "img-src data: blob:",
  "font-src data:",
  "connect-src 'none'",
  "object-src 'none'",
  "base-uri 'none'",
  "frame-ancestors 'self'",
].join("; ");

function buildCspForRequest(url, allowedOrigin, resourceType, hasExistingCsp = false) {
  if (!allowedOrigin || typeof url !== "string") {
    return null;
  }
  let parsed;
  try {
    parsed = new URL(url);
  } catch {
    return null;
  }
  if (parsed.origin !== allowedOrigin) {
    return null;
  }
  if (resourceType === "mainFrame") {
    return MAIN_FRAME_CSP;
  }
  if (resourceType === "subFrame") {
    if (/^\/api\/windows\/[^/]+\/frame$/.test(parsed.pathname)) {
      return hasExistingCsp ? null : SANDBOX_SUBFRAME_CSP;
    }
    return MAIN_FRAME_CSP;
  }
  return null;
}

/** The one page the UI may open as a second window: its own pop-out shell. */
function isPopoutUrl(url, allowedOrigin) {
  if (!allowedOrigin || typeof url !== "string") return false;
  try {
    const parsed = new URL(url);
    return parsed.origin === allowedOrigin && parsed.pathname === "/popout.html";
  } catch {
    return false;
  }
}

module.exports = {
  RunnerSupervisor,
  buildCspForRequest,
  buildRuntimeEnvironment,
  ensureWorkspace,
  isAllowedExternalUrl,
  isPopoutUrl,
  resolveRuntimePaths,
  validateReadyMessage,
};
