import { expect, test } from "@playwright/test";

const DEFAULT_CSP =
  "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
  "img-src data: blob:; font-src data:; connect-src 'none'; object-src 'none'; " +
  "base-uri 'none'; form-action 'none'; frame-ancestors 'self'";

const APPROVED_CSP =
  "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
  "img-src https: data: blob:; media-src https: data: blob:; font-src https: data:; " +
  "connect-src https:; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'self'";

function buildFrameDocument(internetApproved: boolean): string {
  return `<!doctype html>
<html>
<head><meta charset="utf-8"></head>
<body>
  <form id="habit-form">
    <input id="habit-input" type="text" value="Run 5k" />
    <button id="save-btn" type="submit">Save Habit</button>
  </form>
  <button id="download-btn" type="button">Download CSV</button>
  <button id="confirm-btn" type="button">Confirm Reset</button>
  <button id="fetch-ext-btn" type="button">Fetch External</button>
  <button id="fetch-local-btn" type="button">Fetch Loopback</button>
  <button id="req-net-btn" type="button">Request Internet</button>
  <div id="status">ready</div>
  <div id="has-net">${internetApproved ? "yes" : "no"}</div>
  <script>
    let rev = 0;
    let seq = 0;
    const pending = {};
    window.addEventListener("message", (e) => {
      const m = e.data;
      if (m && m.type === "qx:rpc_res" && m.rid && pending[m.rid]) {
        const p = pending[m.rid];
        delete pending[m.rid];
        m.ok ? p.resolve(m.result) : p.reject(new Error(m.error?.message || "err"));
      }
    });
    function rpc(op, payload) {
      return new Promise((resolve, reject) => {
        const rid = "r" + (++seq);
        pending[rid] = { resolve, reject };
        parent.postMessage({ type: "qx:rpc", id: "w_sandbox", rid, op, payload }, "*");
      });
    }
    const status = document.getElementById("status");
    document.getElementById("habit-form").addEventListener("submit", async (e) => {
      e.preventDefault();
      const val = document.getElementById("habit-input").value;
      const res = await rpc("commitState", { state: { habit: val }, expectedRevision: rev });
      rev = res.revision;
      status.textContent = "saved:" + val + ":rev" + rev;
    });
    document.getElementById("download-btn").addEventListener("click", () => {
      const blob = new Blob(["item,amount\\nCoffee,5\\n"], { type: "text/csv" });
      const url = URL.createObjectURL(blob);
      const a = document.createElement("a");
      a.href = url;
      a.download = "split.csv";
      document.body.appendChild(a);
      a.click();
      a.remove();
      status.textContent = "downloaded";
    });
    document.getElementById("confirm-btn").addEventListener("click", () => {
      const ok = window.confirm("Reset all items?");
      status.textContent = ok ? "confirmed:yes" : "confirmed:no";
    });
    document.getElementById("fetch-ext-btn").addEventListener("click", async () => {
      try {
        const res = await fetch("https://example.test/rates.json");
        const data = await res.json();
        status.textContent = "ext:" + data.rate;
      } catch (err) {
        status.textContent = "ext:blocked";
      }
    });
    document.getElementById("fetch-local-btn").addEventListener("click", async () => {
      try {
        await fetch("http://127.0.0.1:43123/api/session");
        status.textContent = "local:allowed";
      } catch (err) {
        status.textContent = "local:blocked";
      }
    });
    document.getElementById("req-net-btn").addEventListener("click", () => {
      parent.postMessage({ type: "qx:request_internet", id: "w_sandbox", reason: "Load exchange rates" }, "*");
    });
  </script>
</body>
</html>`;
}

test("sandboxed window supports forms, downloads, confirm, per-window internet approval, and blocks loopback", async ({
  page,
}) => {
  let internetApproved = false;
  let stateRev = 0;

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
          w_sandbox: {
            id: "w_sandbox",
            type: "html",
            title: "Sandbox Test",
            status: "ready",
            payload: { html: "<p>test</p>" },
            version: 1,
            updatedAt: new Date().toISOString(),
            placement: "inline",
            frameToken: "tok_sandbox",
            state: {},
            revision: 0,
            stateSchemaVersion: 1,
            internetApproved,
          },
        },
      }),
    });
  });

  await page.route("**/api/events", async (route) => {
    const openPayload = JSON.stringify({
      id: "w_sandbox",
      title: "Sandbox Test",
      kind: "html",
      content: "<p>test</p>",
      frameUrl: "/api/windows/w_sandbox/frame?token=tok_sandbox",
    });
    await route.fulfill({
      status: 200,
      contentType: "text/event-stream",
      body: `event: window.open\ndata: ${openPayload}\n\n`,
    });
  });

  await page.route("**/api/windows/w_sandbox/frame*", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "text/html; charset=utf-8",
      headers: {
        "Content-Security-Policy": internetApproved ? APPROVED_CSP : DEFAULT_CSP,
      },
      body: buildFrameDocument(internetApproved),
    });
  });

  await page.route("**/api/windows/w_sandbox/state", async (route) => {
    if (route.request().method() === "PUT") {
      stateRev += 1;
      await route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ ok: true, revision: stateRev }),
      });
      return;
    }
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ ok: true, state: {}, revision: stateRev, stateSchemaVersion: 1 }),
    });
  });

  await page.route("**/api/windows/w_sandbox/internet", async (route) => {
    const body = route.request().postDataJSON() as { approved: boolean };
    internetApproved = Boolean(body.approved);
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ ok: true, internetApproved }),
    });
  });

  await page.route("https://example.test/rates.json", async (route) => {
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      headers: { "Access-Control-Allow-Origin": "*" },
      body: JSON.stringify({ rate: 4.25 }),
    });
  });

  await page.goto("/");

  // Open the workspace tab for w_sandbox
  const tab = page.getByRole("tab", { name: /Sandbox Test/i }).first();
  if (await tab.isVisible()) {
    await tab.click();
  }

  const frame = page.frameLocator('[data-testid="subwindow-iframe-w_sandbox"]');
  await expect(frame.locator("#status")).toHaveText("ready");

  // 1. Form submit saves state
  await frame.locator("#save-btn").click();
  await expect(frame.locator("#status")).toHaveText("saved:Run 5k:rev1");

  // 2. File really downloads
  const [download] = await Promise.all([
    page.waitForEvent("download"),
    frame.locator("#download-btn").click(),
  ]);
  expect(download.suggestedFilename()).toBe("split.csv");
  await expect(frame.locator("#status")).toHaveText("downloaded");

  // 3. confirm() dialog works
  page.once("dialog", async (dialog) => {
    expect(dialog.type()).toBe("confirm");
    expect(dialog.message()).toBe("Reset all items?");
    await dialog.accept();
  });
  await frame.locator("#confirm-btn").click();
  await expect(frame.locator("#status")).toHaveText("confirmed:yes");

  // 4. External internet is blocked before approval
  await frame.locator("#fetch-ext-btn").click();
  await expect(frame.locator("#status")).toHaveText("ext:blocked");

  // 5. Loopback Quixote API is blocked before approval
  await frame.locator("#fetch-local-btn").click();
  await expect(frame.locator("#status")).toHaveText("local:blocked");

  // 6. Request internet -> app-UI banner appears outside iframe -> Allow reloads frame with HTTPS enabled
  await frame.locator("#req-net-btn").click();
  const banner = page.locator('[data-testid="internet-banner:w_sandbox"]');
  await expect(banner).toBeVisible();
  await expect(banner).toContainText("Load exchange rates");
  await page.locator('[data-testid="internet-allow:w_sandbox"]').click();
  await expect(banner).toBeHidden();
  await expect(frame.locator("#has-net")).toHaveText("yes");

  // 7. External HTTPS works after approval
  await frame.locator("#fetch-ext-btn").click();
  await expect(frame.locator("#status")).toHaveText("ext:4.25");

  // 8. Loopback Quixote API STILL blocked after approval
  await frame.locator("#fetch-local-btn").click();
  await expect(frame.locator("#status")).toHaveText("local:blocked");
});
