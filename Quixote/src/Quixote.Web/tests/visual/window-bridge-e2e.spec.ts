import { expect, test } from "@playwright/test";

test("sandboxed SubwindowRunner iframe bridges getState, commitState, registerTools, send, and onToolCall", async ({ page }) => {
  const calls: Array<{ method: string; url: string; token: string | null; body: unknown }> = [];
  let triggerSseToolCall: (() => void) | null = null;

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

  await page.route("**/api/session", (route) =>
    route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        state: "Ready",
        providerId: "copilot",
        cwd: ".",
        messages: [],
        pendingPermissions: [],
        windows: {
          "draw-guess": {
            id: "draw-guess",
            type: "html",
            title: "Draw & Guess",
            status: "ready",
            payload: { html: "<div>Draw & Guess</div>" },
            version: 1,
            updatedAt: new Date().toISOString(),
            placement: "dock",
            frameToken: "tok_e2e_123",
          },
        },
        availableModels: [],
      }),
    }),
  );

  // Serve the real HtmlWindowFrameRenderer bridge protocol inside the sandboxed iframe
  await page.route("**/api/windows/draw-guess/frame*", (route) =>
    route.fulfill({
      status: 200,
      contentType: "text/html",
      body: `<!doctype html><html><head><script data-quixote-bridge>
        (function(){
          var id="draw-guess",toolHandler=null,rpcSeq=0,pending={},gen=0;
          var sendToHost=function(m){parent.postMessage(m,"*")};
          var rpc=function(op,payload){
            return new Promise(function(resolve,reject){
              var rid="rpc_"+(++rpcSeq);
              pending[rid]={resolve:resolve,reject:reject};
              sendToHost({type:"qx:rpc",id:id,rid:rid,op:op,payload:payload||{}});
            });
          };
          window.quixote={
            id:id,
            getState:function(){return rpc("getState")},
            commitState:function(a,b){var opts=(b!==undefined||!a||typeof a!=="object"||!Object.prototype.hasOwnProperty.call(a,"expectedRevision"))?{state:a,expectedRevision:b}:a;return rpc("commitState",opts)},
            registerTools:function(tools){return rpc("registerTools",{tools:Array.isArray(tools)?tools:[]}).then(function(r){var g=r&&(typeof r.registrationGeneration==="number"?r.registrationGeneration:r.generation);if(typeof g==="number")gen=g;return r})},
            onToolCall:function(fn){toolHandler=typeof fn==="function"?fn:null},
            openLink:function(url){return rpc("openLink",{url:url})},
            askAgent:function(text){return rpc("askAgent",{text:text})},
            send:function(a,b,c){var opts=(typeof a==="string")?{action:a,input:b,summary:c}:(a||{});return rpc("send",opts)}
          };
          window.addEventListener("message",function(e){
            var m=e&&e.data;if(!m||typeof m!=="object")return;
            if(m.type==="qx:rpc_res"&&m.rid&&pending[m.rid]){
              var p=pending[m.rid];delete pending[m.rid];
              if(m.ok)p.resolve(m.result);else p.reject(new Error(m.error&&m.error.message||"err"));
            }else if(m.type==="qx:tool_call"&&m.requestId){
              Promise.resolve().then(function(){return toolHandler({requestId:m.requestId,name:m.tool,tool:m.tool,args:m.args||{},expectedRevision:m.expectedRevision})}).then(function(out){
                sendToHost({type:"qx:tool_result",id:id,requestId:m.requestId,generation:gen,ok:true,result:out.result,nextState:out.nextState,expectedRevision:m.expectedRevision});
              });
            }
          });
        })();
      </script></head><body>
        <div id="status">booting</div>
        <script>
          (async function(){
            const reg = await window.quixote.registerTools([{ name: "get_canvas", description: "Read drawing", mutatesState: false }]);
            const st = await window.quixote.commitState({ strokes: 1 }, 0);
            window.quixote.onToolCall(async ({ tool, name, args, expectedRevision }) => ({
              result: { matchedTool: tool === "get_canvas" && name === "get_canvas", echo: args.hint },
              nextState: { strokes: 2 },
              expectedRevision
            }));
            await window.quixote.send("guess", { hint: "cat" }, "Guess my drawing");
            document.getElementById("status").textContent = "ready:" + reg.registrationGeneration + ":" + st.revision;
          })();
        </script>
      </body></html>`,
    }),
  );

  await page.route("**/api/windows/draw-guess/tools", async (route) => {
    const req = route.request();
    calls.push({ method: req.method(), url: req.url(), token: req.headers()["x-quixote-frame-token"] ?? null, body: req.postDataJSON() });
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ ok: true, windowId: "draw-guess", registrationGeneration: 1, tools: [] }),
    });
  });

  await page.route("**/api/windows/draw-guess/state", async (route) => {
    const req = route.request();
    calls.push({ method: req.method(), url: req.url(), token: req.headers()["x-quixote-frame-token"] ?? null, body: req.postDataJSON() });
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ ok: true, windowId: "draw-guess", revision: 1, stateSchemaVersion: 1 }),
    });
  });

  await page.route("**/api/windows/draw-guess/send", async (route) => {
    const req = route.request();
    calls.push({ method: req.method(), url: req.url(), token: req.headers()["x-quixote-frame-token"] ?? null, body: req.postDataJSON() });
    await route.fulfill({
      status: 202,
      contentType: "application/json",
      body: JSON.stringify({ ok: true, windowId: "draw-guess", action: "guess", revision: 1, queued: false }),
    });
  });

  await page.route("**/api/windows/draw-guess/call/*/result", async (route) => {
    const req = route.request();
    calls.push({ method: req.method(), url: req.url(), token: req.headers()["x-quixote-frame-token"] ?? null, body: req.postDataJSON() });
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ ok: true, revision: 2 }),
    });
  });

  await page.route("**/api/events", (route) => {
    triggerSseToolCall = () => {};
    const openPayload = JSON.stringify({
      id: "draw-guess",
      title: "Draw & Guess",
      type: "html",
      kind: "html",
      content: "<div>Draw & Guess</div>",
      frameToken: "tok_e2e_123",
      frameUrl: "/api/windows/draw-guess/frame?token=tok_e2e_123",
    });
    return route.fulfill({
      status: 200,
      contentType: "text/event-stream",
      body: `event: window.open\ndata: ${openPayload}\n\n`,
    });
  });

  await page.goto("/");

  // Wait for the sandboxed iframe to complete registerTools, commitState, and send
  const frame = page.frameLocator('[data-testid="subwindow-iframe-draw-guess"]');
  await expect(frame.locator("#status")).toHaveText("ready:1:1", { timeout: 10000 });

  expect(calls.some((c) => c.url.endsWith("/tools") && c.token === "tok_e2e_123")).toBe(true);
  expect(calls.some((c) => c.url.endsWith("/state") && c.method === "PUT" && c.token === "tok_e2e_123")).toBe(true);
  expect(calls.some((c) => c.url.endsWith("/send") && c.token === "tok_e2e_123")).toBe(true);

  // Links: only web addresses, and only after the user agrees.
  await page.evaluate(() => { (window as any).opened = []; window.open = (url) => ((window as any).opened.push(String(url)), null); });
  const openLink = (url: string) => frame.locator("body").evaluate((_, u) => (window as any).quixote.openLink(u).then(() => "ok", () => "refused"), url);
  expect(await openLink("javascript:alert(1)")).toBe("refused");
  page.once("dialog", (dialog) => dialog.dismiss());
  await openLink("https://example.com/no");
  page.once("dialog", (dialog) => dialog.accept());
  await openLink("https://example.com/yes");
  expect(await page.evaluate(() => (window as any).opened)).toEqual(["https://example.com/yes"]);

  // A window can ask the main agent, only after the user sees the message and agrees.
  const ask = async () => {
    await frame.locator("body").evaluate((body) => {
      body.onclick = () => (body as any).asked = (window as any).quixote.askAgent("Start the docs task");
    });
    await frame.locator("body").click();
    return frame.locator("body").evaluate((body) => (body as any).asked);
  };
  // Without the user's click a window may not ask at all.
  expect(await frame.locator("body").evaluate(() => (window as any).quixote.askAgent("x").then(() => "ok", () => "refused"))).toBe("refused");
  const prompts: string[] = [];
  page.on("request", (request) => { if (request.method() === "POST" && /prompt/.test(request.url())) prompts.push(request.postData() ?? ""); });
  page.once("dialog", (dialog) => dialog.dismiss());
  expect(await ask()).toMatchObject({ sent: false, result: "cancelled" });
  expect(prompts).toEqual([]);
  page.once("dialog", (dialog) => dialog.accept());
  expect(await ask()).toMatchObject({ sent: false, result: "drafted" });
  // This mock stream drops, so the chat keeps the text in the message box instead.
  await page.getByRole("tab", { name: "Chat" }).click();
  await expect(page.getByTestId("chat-input")).toHaveValue(/From window draw-guess:\nStart the docs task/);

  await page.getByRole("tab", { name: "Draw & Guess" }).click();

  // Dispatch an incoming SSE window_tool_call event and verify the iframe handles it and posts /call/{requestId}/result
  await page.evaluate(() => {
    window.dispatchEvent(
      new CustomEvent("quixote:window_tool_call", {
        detail: {
          requestId: "req_live_99",
          windowId: "draw-guess",
          generation: 1,
          tool: "get_canvas",
          expectedRevision: 1,
          args: { hint: "cat" },
        },
      }),
    );
  });

  await expect.poll(() => calls.some((c) => c.url.includes("/call/req_live_99/result"))).toBe(true);
  const resultCall = calls.find((c) => c.url.includes("/call/req_live_99/result"))!;
  expect(resultCall.token).toBe("tok_e2e_123");
  expect(resultCall.body).toMatchObject({
    ok: true,
    registrationGeneration: 1,
    result: { matchedTool: true, echo: "cat" },
    nextState: { strokes: 2 },
    expectedRevision: 1,
  });
  expect(triggerSseToolCall).not.toBeNull();
});
