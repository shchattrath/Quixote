import { expect, test, type Page } from "@playwright/test";
import fs from "node:fs";

// The bridge script the host really injects, run against a host that checks revisions like the real one.
const source = fs.readFileSync(new URL("../../../Quixote.Host/HtmlWindowFrameRenderer.cs", import.meta.url), "utf8");
const bridge = source
  .match(/<script data-quixote-bridge>[\s\S]*?<\/script>/)![0]
  .replace(/\{\{\{[\s\S]*?\}\}\}/g, "null");

async function openBridge(page: Page) {
  await page.setContent(`<iframe></iframe>`);
  await page.evaluate((html) => {
    const host = ((window as any).host = { revision: 0, state: {} as unknown });
    const frame = document.querySelector("iframe")!;
    window.addEventListener("message", (e) => {
      const m = e.data;
      if (m?.type !== "qx:rpc") return;
      const reply = (body: object) => frame.contentWindow!.postMessage({ type: "qx:rpc_res", rid: m.rid, ...body }, "*");
      if (m.op === "getState") return reply({ ok: true, result: { state: host.state, revision: host.revision } });
      if (m.payload.expectedRevision !== host.revision)
        return reply({ ok: false, error: { code: m.payload.expectedRevision == null ? "INVALID_ARGS" : "STALE_REVISION", currentRevision: host.revision } });
      host.state = m.payload.state;
      reply({ ok: true, result: { revision: ++host.revision } });
    });
    frame.srcdoc = html;
  }, bridge);
  const frame = page.frames()[1];
  await frame.waitForFunction(() => Boolean((window as any).quixote));
  return { frame, host: () => page.evaluate(() => (window as any).host) };
}

test("saves that name no revision are kept, including quick ones", async ({ page }) => {
  const { frame, host } = await openBridge(page);
  await frame.evaluate(async () => {
    const qx = (window as any).quixote;
    await qx.getState();
    const state = { expenses: ["cabin"] };
    const first = qx.commitState(state);
    state.expenses.push("gas");
    await Promise.all([first, qx.commitState(state)]);
    await qx.commitState({ state: { expenses: ["cabin", "gas", "food"] } });
  });
  expect(await host()).toEqual({ revision: 3, state: { expenses: ["cabin", "gas", "food"] } });
});

test("a change made elsewhere is not overwritten", async ({ page }) => {
  const { frame, host } = await openBridge(page);
  await frame.evaluate(() => (window as any).quixote.getState());
  await page.evaluate(() => Object.assign((window as any).host, { revision: 5, state: { theirs: true } }));
  const codes = await frame.evaluate(async () => {
    const save = () => (window as any).quixote.commitState({ mine: true }).catch((e: any) => e.code);
    return [await save(), await save()];
  });
  expect(codes).toEqual(["STALE_REVISION", "STALE_REVISION"]);
  expect((await host()).state).toEqual({ theirs: true });
});

test("a window that never read its state still cannot save over it", async ({ page }) => {
  const { frame, host } = await openBridge(page);
  const code = await frame.evaluate(() => (window as any).quixote.commitState({ a: 1 }).catch((e: any) => e.code));
  expect(code).toBe("INVALID_ARGS");
  expect((await host()).revision).toBe(0);
});
