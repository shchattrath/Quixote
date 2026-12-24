import { execFileSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const desktopRoot = path.resolve(__dirname, "..");
const repoRoot = path.resolve(desktopRoot, "..", "..", "..");
const webRoot = path.join(repoRoot, "Quixote", "src", "Quixote.Web");
const runnerProject = path.join(repoRoot, "Quixote", "src", "Quixote.Runner", "Quixote.Runner.csproj");
const bridgeProject = path.join(repoRoot, "AgentEngine", "src", "GroupChAIt.McpBridge", "GroupChAIt.McpBridge.csproj");
const stagedRoot = path.join(desktopRoot, "staged-resources");

function defaultRid() {
  if (process.env.QUIXOTE_RID) return process.env.QUIXOTE_RID;
  if (process.platform === "darwin" && process.arch === "arm64") return "osx-arm64";
  if (process.platform === "win32" && process.arch === "x64") return "win-x64";
  throw new Error(`Unsupported target platform/arch: ${process.platform}/${process.arch}. Set QUIXOTE_RID to override.`);
}

function run(cmd, args, cwd) {
  console.log(`> ${cmd} ${args.join(" ")}`);
  execFileSync(cmd, args, { cwd, stdio: "inherit" });
}

const rid = defaultRid();
const isWinRid = rid.startsWith("win-");
// Node cannot execFile a Windows .cmd shim. Run the invoking npm CLI with Node.
function runNpm(args) {
  if (process.env.npm_execpath) {
    run(process.execPath, [process.env.npm_execpath, ...args], webRoot);
  } else if (process.platform === "win32") {
    run("cmd.exe", ["/d", "/c", "npm", ...args], webRoot);
  } else {
    run("npm", args, webRoot);
  }
}

fs.rmSync(stagedRoot, { recursive: true, force: true });
fs.mkdirSync(stagedRoot, { recursive: true });

if (!fs.existsSync(path.join(webRoot, "node_modules"))) {
  runNpm(["ci"]);
}
runNpm(["run", "build"]);

const stagedWeb = path.join(stagedRoot, "wwwroot");
fs.cpSync(path.join(webRoot, "dist"), stagedWeb, { recursive: true });

const stagedRunner = path.join(stagedRoot, "runner");
const stagedBridge = path.join(stagedRoot, "mcp-bridge");

// Self-contained publish without NativeAOT/trimming so the packaged app runs without a .NET SDK.
run(
  "dotnet",
  ["publish", runnerProject, "-c", "Release", "-r", rid, "--self-contained", "true", "-o", stagedRunner],
  repoRoot,
);
run(
  "dotnet",
  ["publish", bridgeProject, "-c", "Release", "-r", rid, "--self-contained", "true", "-o", stagedBridge],
  repoRoot,
);

if (!isWinRid && process.platform !== "win32") {
  fs.chmodSync(path.join(stagedRunner, "Quixote.Runner"), 0o755);
  fs.chmodSync(path.join(stagedBridge, "GroupChAIt.McpBridge"), 0o755);
}

console.log(`Staged Quixote desktop resources for ${rid} in ${stagedRoot}`);
