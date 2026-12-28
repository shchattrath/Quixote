import { expect, test } from "@playwright/test";
import fs from "node:fs";

// Runs the bridge script the host really injects, not a stand-in copy of it.
const source = fs.readFileSync(new URL("../../../Quixote.Host/HtmlWindowFrameRenderer.cs", import.meta.url), "utf8");
const bridge = source
  .match(/<script data-quixote-bridge>[\s\S]*?<\/script>/)![0]
  .replace(/\{\{\{[\s\S]*?\}\}\}/g, "null");

test("the real window bridge passes Escape to the app unless the window used it", async ({ page }) => {
  await page.setContent(`<iframe></iframe><script>window.escapes = 0; addEventListener("message", (e) => { if (e.data?.type === "qx:escape") window.escapes++; });</script>`);
  await page.locator("iframe").evaluate((frame: HTMLIFrameElement, script) => {
    frame.srcdoc = `${script}<input id="plain"><input id="own" onkeydown="if(event.key==='Escape')event.preventDefault()"><input id="global"><dialog><input id="modal"></dialog><script>addEventListener("keydown", (e) => { if (e.target.id === "global") e.preventDefault(); })</script>`;
  }, bridge);
  const frame = page.frameLocator("iframe");
  const escapes = () => page.evaluate(() => (window as unknown as { escapes: number }).escapes);

  await frame.locator("#own").press("Escape");
  await frame.locator("#global").press("Escape");
  await frame.locator("dialog").evaluate((dialog: HTMLDialogElement) => dialog.showModal());
  await frame.locator("#modal").press("Escape");
  await frame.locator("#plain").press("Escape");

  await expect.poll(escapes).toBe(1);
  await page.waitForTimeout(100); // nothing late from the handled presses
  expect(await escapes()).toBe(1);
});
