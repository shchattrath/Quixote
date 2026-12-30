import { expect, test } from "@playwright/test";

test("a window can message an agent only right after a click in it", async ({ page }) => {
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
            const say = () => window.quixote.send("guess", {}, "Guess");
            const button = document.body.appendChild(document.createElement("button"));
            button.textContent = "send";
            button.onclick = say;
            setInterval(() => say().catch(() => {}), 300);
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

  // Nothing here may run script in the page: Playwright counts that as a user gesture.
  await page.waitForTimeout(2000);
  const sends = () => calls.filter((c) => c.url.endsWith("/send")).length;
  expect(calls.some((c) => c.url.endsWith("/state"))).toBe(true);
  expect(sends()).toBe(0);

  // A click elsewhere in the app opens nothing for the window.
  await page.getByRole("banner").getByText("Quixote").click();
  await page.waitForTimeout(1000);
  expect(sends()).toBe(0);

  await page.frameLocator('[data-testid="subwindow-iframe-draw-guess"]').getByRole("button", { name: "send" }).click();
  await expect.poll(sends).toBeGreaterThan(0);
});
