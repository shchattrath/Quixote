const { app, BrowserWindow, dialog, ipcMain, Menu, session, shell } = require("electron");
const crypto = require("node:crypto");
const path = require("node:path");
const {
  RunnerSupervisor,
  buildCspForRequest,
  buildRuntimeEnvironment,
  ensureWorkspace,
  isAllowedExternalUrl,
  isPopoutUrl,
  resolveRuntimePaths,
} = require("./runner");

// Allow isolated smoke tests to scope userData so single-instance locking stays real per profile.
const customUserData = process.env.QUIXOTE_ELECTRON_USER_DATA_DIR;
if (customUserData) {
  app.setPath("userData", path.resolve(customUserData));
}

const gotSingleInstanceLock = app.requestSingleInstanceLock();
if (!gotSingleInstanceLock) {
  app.quit();
  process.exit(0);
}

let mainWindow = null;
let supervisor = null;
let allowedOrigin = null;
const uiApprovalToken = crypto.randomBytes(32).toString("hex");
let isQuitting = false;
let shutdownComplete = false;

function escapeHtml(text) {
  return String(text)
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;");
}

function buildErrorDataUrl(title, message) {
  const html = `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
<title>${escapeHtml(title)}</title>
<style>
  body { margin: 0; font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif; background: #f3efe6; color: #2d2a25; display: grid; place-items: center; min-height: 100vh; padding: 24px; box-sizing: border-box; }
  main { max-width: 560px; width: 100%; background: #fbf9f4; border: 1px solid #cfc6b5; border-radius: 10px; padding: 24px; box-shadow: 0 12px 28px rgba(70, 61, 48, 0.08); }
  h1 { margin: 0 0 10px; font-size: 20px; color: #9a5147; }
  p { margin: 0 0 12px; line-height: 1.5; color: #4f4a41; }
  pre { margin: 0; padding: 12px; background: #f3efe6; border: 1px solid #ddd6c8; border-radius: 6px; white-space: pre-wrap; word-break: break-word; font-size: 12px; }
</style>
</head>
<body>
<main role="alert" data-testid="desktop-error">
  <h1>${escapeHtml(title)}</h1>
  <p>Quixote could not keep its local backend running. Close the app and relaunch once the issue is resolved.</p>
  <pre>${escapeHtml(message)}</pre>
</main>
</body>
</html>`;
  return `data:text/html;charset=utf-8,${encodeURIComponent(html)}`;
}

function showErrorScreen(title, message) {
  if (!mainWindow || mainWindow.isDestroyed()) return;
  void mainWindow.loadURL(buildErrorDataUrl(title, message));
}

function buildApplicationMenu() {
  const isMac = process.platform === "darwin";
  const template = [
    ...(isMac
      ? [{
          label: app.name,
          submenu: [
            { role: "about" },
            { type: "separator" },
            { role: "hide" },
            { role: "hideOthers" },
            { role: "unhide" },
            { type: "separator" },
            { role: "quit" },
          ],
        }]
      : []),
    {
      label: "Edit",
      submenu: [
        { role: "undo" },
        { role: "redo" },
        { type: "separator" },
        { role: "cut" },
        { role: "copy" },
        { role: "paste" },
        ...(isMac ? [{ role: "pasteAndMatchStyle" }] : []),
        { role: "delete" },
        { role: "selectAll" },
      ],
    },
    {
      label: "View",
      submenu: [
        { role: "reload" },
        { role: "forceReload" },
        { type: "separator" },
        { role: "resetZoom" },
        { role: "zoomIn" },
        { role: "zoomOut" },
        { type: "separator" },
        { role: "togglefullscreen" },
      ],
    },
    {
      label: "Window",
      submenu: [
        { role: "minimize" },
        ...(isMac ? [{ role: "zoom" }] : []),
        { role: "close" },
      ],
    },
  ];
  Menu.setApplicationMenu(Menu.buildFromTemplate(template));
}

function configureSecurityPolicies() {
  session.defaultSession.setPermissionRequestHandler((_webContents, _permission, callback) => {
    callback(false);
  });

  session.defaultSession.webRequest.onBeforeSendHeaders((details, callback) => {
    if (
      allowedOrigin &&
      mainWindow &&
      !mainWindow.isDestroyed() &&
      details.webContentsId === mainWindow.webContents.id &&
      details.frame?.parent === null &&
      ["GET", "POST", "PATCH", "DELETE"].includes(details.method)
    ) {
      try {
        const parsed = new URL(details.url);
        const provider = /^\/api\/providers\/[^/]+(\/(install|signin|code|cancel))?$/.test(parsed.pathname);
        if (parsed.origin === allowedOrigin && (provider || details.method !== "GET" && /^\/api\/(windows\/[^/]+\/(internet|agent\/(message|stop|permissions\/[^/]+))|threads(\/[^/]+)?|session\/(start|stop|prompt|cancel|config|model|permissions\/[^/]+))$/.test(parsed.pathname))) {
          callback({
            requestHeaders: {
              ...details.requestHeaders,
              "X-Quixote-Ui-Token": uiApprovalToken,
            },
          });
          return;
        }
      } catch {
        // Fall through without attaching token.
      }
    }
    callback({ requestHeaders: details.requestHeaders });
  });

  session.defaultSession.webRequest.onHeadersReceived((details, callback) => {
    const existingHeaders = details.responseHeaders ?? {};
    const hasExistingCsp = Object.keys(existingHeaders).some(
      (key) => key.toLowerCase() === "content-security-policy",
    );
    const csp = buildCspForRequest(details.url, allowedOrigin, details.resourceType, hasExistingCsp);
    if (!csp) {
      callback({ cancel: false });
      return;
    }

    const headers = Object.fromEntries(
      Object.entries(existingHeaders).filter(
        ([key]) => key.toLowerCase() !== "content-security-policy",
      ),
    );
    headers["Content-Security-Policy"] = [csp];
    callback({ responseHeaders: headers });
  });
}

function webPreferences() {
  return {
    nodeIntegration: false,
    contextIsolation: true,
    sandbox: true,
    webSecurity: true,
    allowRunningInsecureContent: false,
    devTools: !app.isPackaged,
  };
}

function guardContents(contents, allowPopout) {
  contents.setWindowOpenHandler(({ url }) => {
    if (allowPopout && isPopoutUrl(url, allowedOrigin)) {
      return {
        action: "allow",
        overrideBrowserWindowOptions: {
          show: process.env.QUIXOTE_ELECTRON_HIDDEN !== "1",
          title: "Quixote",
          backgroundColor: "#f3efe6",
          autoHideMenuBar: true,
          webPreferences: webPreferences(),
        },
      };
    }
    if (isAllowedExternalUrl(url)) {
      void shell.openExternal(url);
    }
    return { action: "deny" };
  });

  contents.on("will-navigate", (event, targetUrl) => {
    if (targetUrl.startsWith("data:text/html;")) {
      return;
    }
    if (!allowedOrigin) {
      event.preventDefault();
      return;
    }
    try {
      const parsed = new URL(targetUrl);
      if (parsed.origin === allowedOrigin) {
        return;
      }
      event.preventDefault();
      if (isAllowedExternalUrl(targetUrl)) {
        void shell.openExternal(targetUrl);
      }
    } catch {
      event.preventDefault();
    }
  });
}

function createMainWindow() {
  const win = new BrowserWindow({
    width: 1280,
    height: 840,
    minWidth: 680,
    minHeight: 520,
    show: process.env.QUIXOTE_ELECTRON_HIDDEN !== "1",
    title: "Quixote",
    backgroundColor: "#f3efe6",
    // Only the main window can ask for a folder; pop-outs get no preload.
    webPreferences: { ...webPreferences(), preload: path.join(__dirname, "preload.js") },
  });

  guardContents(win.webContents, true);

  // Pop-outs: same locked-down settings as the main window, same link rules, no pop-outs of their own.
  win.webContents.on("did-create-window", (child) => {
    guardContents(child.webContents, false);
    const destroy = () => {
      if (!child.isDestroyed()) child.destroy();
    };
    win.once("closed", destroy);
    child.once("closed", () => win.removeListener("closed", destroy));
  });

  win.on("closed", () => {
    mainWindow = null;
  });

  return win;
}

app.on("second-instance", () => {
  if (!mainWindow || mainWindow.isDestroyed()) return;
  if (mainWindow.isMinimized()) {
    mainWindow.restore();
  }
  mainWindow.show();
  mainWindow.focus();
});

// Preserve close-to-shutdown behavior on both Windows and macOS (no background/tray execution).
app.on("window-all-closed", () => {
  app.quit();
});

app.on("before-quit", (event) => {
  if (shutdownComplete) return;
  event.preventDefault();
  if (isQuitting) return;
  isQuitting = true;

  const stop = supervisor ? supervisor.stop() : Promise.resolve();
  void stop.finally(() => {
    shutdownComplete = true;
    app.quit();
  });
});

// The page asks, the person picks: it only ever learns the one folder chosen in the system dialog.
ipcMain.handle("quixote:choose-folder", async (event, current) => {
  const contents = mainWindow && !mainWindow.isDestroyed() ? mainWindow.webContents : null;
  if (!contents || event.sender !== contents || event.senderFrame !== contents.mainFrame) return null;
  if (!allowedOrigin || new URL(event.senderFrame.url).origin !== allowedOrigin) return null;
  const { canceled, filePaths } = await dialog.showOpenDialog(mainWindow, {
    title: "Choose folder",
    properties: ["openDirectory", "createDirectory"],
    defaultPath: typeof current === "string" && path.isAbsolute(current) ? current : undefined,
  });
  return canceled ? null : (filePaths[0] ?? null);
});

async function boot() {
  buildApplicationMenu();
  configureSecurityPolicies();
  mainWindow = createMainWindow();

  const runtimePaths = resolveRuntimePaths({
    isPackaged: app.isPackaged,
    resourcesPath: process.resourcesPath,
    desktopRoot: path.resolve(__dirname, ".."),
  });

  const extraArgs = [];
  if (process.env.QUIXOTE_NO_EXTERNAL_INTEGRATIONS === "1") {
    extraArgs.push("--no-external-integrations");
  }

  try {
    supervisor = new RunnerSupervisor({
      ...runtimePaths,
      env: buildRuntimeEnvironment(),
      cwd: app.isPackaged ? ensureWorkspace(app.getPath("home")) : undefined,
      extraArgs,
      onUnexpectedExit: (message) => {
        showErrorScreen("Quixote backend stopped unexpectedly", message);
      },
    });

    const readyUrl = await supervisor.start();
    allowedOrigin = new URL(readyUrl).origin;
    supervisor.sendUiToken(uiApprovalToken);
    if (mainWindow && !mainWindow.isDestroyed()) {
      await mainWindow.loadURL(readyUrl);
    }
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error);
    console.error("[Quixote.Desktop] Startup failed:", message);
    showErrorScreen("Quixote failed to start", message);
  }
}

void app.whenReady().then(boot);
