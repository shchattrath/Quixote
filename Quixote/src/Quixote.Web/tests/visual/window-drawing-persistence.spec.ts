import { expect, test } from "@playwright/test";

const DRAWING_WINDOW_HTML = `<!doctype html>
<html>
<head><meta charset="utf-8"><style>body{font-family:sans-serif;padding:8px;}</style></head>
<body>
  <div id="status">Loading</div>
  <div id="count">0</div>
  <button id="draw">Draw</button>
  <button id="undo">Undo</button>
  <button id="retry" style="display:none">Retry</button>
  <script>
    (function () {
      let pending = new Map();
      let seq = 0;
      function rpc(op, payload) {
        const rid = 'r' + (++seq);
        return new Promise((resolve, reject) => {
          pending.set(rid, { resolve, reject });
          parent.postMessage({ type: 'qx:rpc', rid, op, payload }, '*');
        });
      }
      window.addEventListener('message', (e) => {
        const m = e.data;
        if (m && m.type === 'qx:rpc_res' && pending.has(m.rid)) {
          const p = pending.get(m.rid);
          pending.delete(m.rid);
          if (m.ok) p.resolve(m.result);
          else p.reject(Object.assign(new Error(m.error?.message || 'error'), m.error || {}));
        }
      });
      window.quixote = {
        getState: () => rpc('getState', {}),
        commitState: (arg) => rpc('commitState', arg),
      };

      let strokes = [];
      let rev = 0;
      const statusEl = document.getElementById('status');
      const countEl = document.getElementById('count');
      const retryBtn = document.getElementById('retry');

      function render() {
        countEl.textContent = String(strokes.length);
      }

      async function save(nextStrokes) {
        statusEl.textContent = 'Saving';
        try {
          const res = await window.quixote.commitState({ state: { strokes: nextStrokes }, expectedRevision: rev });
          strokes = nextStrokes;
          rev = res.revision;
          retryBtn.style.display = 'none';
          statusEl.textContent = 'Saved rev ' + rev;
          render();
        } catch (err) {
          statusEl.textContent = 'Save failed: ' + (err.code || err.message);
          retryBtn.style.display = 'inline-block';
        }
      }

      document.getElementById('draw').onclick = () => save([...strokes, { id: strokes.length + 1 }]);
      document.getElementById('undo').onclick = () => save(strokes.slice(0, -1));
      retryBtn.onclick = async () => {
        const latest = await window.quixote.getState();
        rev = latest.revision;
        await save([...(latest.state?.strokes || []), { id: 'recovered' }]);
      };

      window.quixote.getState().then((res) => {
        strokes = res.state?.strokes || [];
        rev = res.revision || 0;
        statusEl.textContent = 'Loaded rev ' + rev;
        render();
      }).catch((e) => {
        statusEl.textContent = 'Load failed: ' + (e.code || e.message);
      });
    })();
  </script>
</body>
</html>`;

test("drawing window supports draw, undo, reload, and STALE_REVISION save-failure feedback", async ({ page }) => {
  let serverState: { strokes: unknown[] } = { strokes: [] };
  let serverRev = 0;
  let forceConflictOnce = false;

  await page.route("**/api/health", (route) =>
    route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        status: "ok",
        providers: [{ id: "copilot", displayName: "Copilot", available: true }],
      }),
    }),
  );

  await page.route("**/api/session", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        state: "Ready",
        reason: null,
        providerId: "copilot",
        cwd: "/tmp",
        sessionId: "sess-1",
        messages: [],
        pendingPermissions: [],
        windows: {
          win_draw: {
            id: "win_draw",
            type: "html",
            title: "Sketchpad",
            placement: "dock",
            status: "ready",
            payload: { html: "<div>Sketchpad</div>" },
            version: 1,
            revision: serverRev,
            stateSchemaVersion: 1,
            state: serverState,
            frameToken: "tok_draw",
            updatedAt: new Date().toISOString(),
          },
        },
        availableModels: [],
        currentModelId: null,
      }),
    });
  });

  await page.route("**/api/events", async (route) => {
    const openPayload = JSON.stringify({
      id: "win_draw",
      title: "Sketchpad",
      type: "html",
      kind: "html",
      content: "<div>Sketchpad</div>",
      frameToken: "tok_draw",
      frameUrl: "/api/windows/win_draw/frame?token=tok_draw",
    });
    await route.fulfill({
      status: 200,
      contentType: "text/event-stream",
      body: `event: window.open\ndata: ${openPayload}\n\n`,
    });
  });

  await page.route("**/api/windows/win_draw/frame**", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "text/html; charset=utf-8",
      body: DRAWING_WINDOW_HTML,
    });
  });

  await page.route("**/api/windows/win_draw/state", async (route) => {
    const req = route.request();
    expect(req.headers()["x-quixote-frame-token"]).toBe("tok_draw");
    if (req.method() === "GET") {
      await route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ ok: true, windowId: "win_draw", state: serverState, revision: serverRev, stateSchemaVersion: 1 }),
      });
      return;
    }
    const body = JSON.parse(req.postData() || "{}");
    if (forceConflictOnce || body.expectedRevision !== serverRev) {
      forceConflictOnce = false;
      serverRev += 1;
      await route.fulfill({
        status: 409,
        contentType: "application/json",
        body: JSON.stringify({
          ok: false,
          error: { code: "STALE_REVISION", message: "State revision mismatch.", currentRevision: serverRev },
        }),
      });
      return;
    }
    serverState = body.state;
    serverRev += 1;
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ ok: true, revision: serverRev, stateSchemaVersion: 1 }),
    });
  });

  await page.goto("/");
  const frame = page.frameLocator('[data-testid="subwindow-iframe-win_draw"]');

  // 1. Initial load
  await expect(frame.locator("#status")).toHaveText("Loaded rev 0");
  await expect(frame.locator("#count")).toHaveText("0");

  // 2. Draw two strokes
  await frame.locator("#draw").click();
  await expect(frame.locator("#status")).toHaveText("Saved rev 1");
  await frame.locator("#draw").click();
  await expect(frame.locator("#status")).toHaveText("Saved rev 2");
  await expect(frame.locator("#count")).toHaveText("2");

  // 3. Undo one stroke
  await frame.locator("#undo").click();
  await expect(frame.locator("#status")).toHaveText("Saved rev 3");
  await expect(frame.locator("#count")).toHaveText("1");

  // 4. Reload restores persisted state (rev 3, 1 stroke)
  await page.reload();
  const reloadedFrame = page.frameLocator('[data-testid="subwindow-iframe-win_draw"]');
  await expect(reloadedFrame.locator("#status")).toHaveText("Loaded rev 3");
  await expect(reloadedFrame.locator("#count")).toHaveText("1");

  // 5. Save failure feedback (409 STALE_REVISION) + recovery via getState()
  forceConflictOnce = true;
  await reloadedFrame.locator("#draw").click();
  await expect(reloadedFrame.locator("#status")).toHaveText("Save failed: STALE_REVISION");
  await expect(reloadedFrame.locator("#retry")).toBeVisible();
  await expect(reloadedFrame.locator("#count")).toHaveText("1");

  // Retry re-reads getState() (rev 4) and saves cleanly (rev 5, 2 strokes)
  await reloadedFrame.locator("#retry").click();
  await expect(reloadedFrame.locator("#status")).toHaveText("Saved rev 5");
  await expect(reloadedFrame.locator("#count")).toHaveText("2");
});
