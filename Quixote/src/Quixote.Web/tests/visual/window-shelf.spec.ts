import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { expect, test } from "@playwright/test";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, "../../../../..");
const shelfRoot = path.join(repoRoot, "Quixote/src/Quixote.Host/shelf");
const proofDir = path.join(repoRoot, "docs/pr-proofs/window-shelf");

function buildShelfDoc(theme: "light" | "dark") {
  const preactJs = fs.readFileSync(path.join(shelfRoot, "preact-htm/preact.umd.js"), "utf8");
  const hooksJs = fs.readFileSync(path.join(shelfRoot, "preact-htm/hooks.umd.js"), "utf8");
  const htmJs = fs.readFileSync(path.join(shelfRoot, "preact-htm/htm.umd.js"), "utf8");
  const uiCss = fs.readFileSync(path.join(shelfRoot, "quixote-ui/quixote-ui.css"), "utf8");

  return `<!doctype html>
<html data-theme="${theme}">
<head>
  <meta charset="utf-8">
  <meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: blob:; connect-src 'none'; form-action 'none';">
  <style>
    :root, :root[data-theme="light"] { --canvas:#f3efe6; --surface:#f8f5ee; --ink:#2d2a25; --muted:#797165; --code-bg:#efefe9; --code-border:#d2d1c9; }
    :root[data-theme="dark"] { --canvas:#1c1714; --surface:#251f1b; --ink:#eee6dc; --muted:#a99c8d; --code-bg:#201d1b; --code-border:#3c3632; }
    body { margin:0; background:var(--canvas); color:var(--ink); font-family:system-ui,sans-serif; }
  </style>
  <style data-quixote-shelf="quixote-ui@1.0.0">${uiCss}</style>
  <script data-quixote-shelf="preact-htm@10.25.4+htm-3.1.1">${preactJs}</script>
  <script data-quixote-shelf="preact-htm@10.25.4+htm-3.1.1">${hooksJs}</script>
  <script data-quixote-shelf="preact-htm@10.25.4+htm-3.1.1">${htmJs}</script>
</head>
<body>
  <div id="root"></div>
  <script>
    (() => {
    const { h, render } = window.preact;
    const { useState } = window.preactHooks;
    const html = window.htm.bind(h);
    function App() {
      const [count, setCount] = useState(0);
      return html\`
        <div class="qx-app">
          <div class="qx-card qx-stack">
            <div class="qx-row">
              <strong>Offline Shelf Counter</strong>
              <span class="qx-badge">preact-htm + quixote-ui</span>
            </div>
            <p class="qx-muted">Rendered offline with strict connect-src 'none'.</p>
            <div class="qx-row">
              <span data-testid="count">Count: \${count}</span>
              <button class="qx-btn qx-btn-primary" data-testid="inc" onClick=\${() => setCount(c => c + 1)}>+1</button>
            </div>
          </div>
        </div>
      \`;
    }
    render(html\`<\${App} />\`, document.getElementById("root"));
    })();
  </script>
</body>
</html>`;
}

test("window shelf: preact-htm + quixote-ui run interactively offline with zero network calls", async ({ page }) => {
  fs.mkdirSync(proofDir, { recursive: true });
  const externalRequests: string[] = [];
  page.on("request", (req) => {
    const url = req.url();
    if (!url.startsWith("data:") && !url.startsWith("about:")) {
      externalRequests.push(url);
    }
  });

  await page.setViewportSize({ width: 520, height: 240 });
  await page.setContent(buildShelfDoc("light"));
  await expect(page.getByTestId("count")).toHaveText("Count: 0");
  await page.getByTestId("inc").click();
  await expect(page.getByTestId("count")).toHaveText("Count: 1");
  await page.screenshot({ path: path.join(proofDir, "shelf-light.png") });

  await page.setContent(buildShelfDoc("dark"));
  await page.getByTestId("inc").click();
  await page.getByTestId("inc").click();
  await expect(page.getByTestId("count")).toHaveText("Count: 2");
  await page.screenshot({ path: path.join(proofDir, "shelf-dark.png") });

  expect(externalRequests).toEqual([]);
});
