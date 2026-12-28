import { expect, test } from "@playwright/test";
import fs from "node:fs";

// Runs the bridge script the host really injects, not a stand-in copy of it.
const source = fs.readFileSync(new URL("../../../Quixote.Host/HtmlWindowFrameRenderer.cs", import.meta.url), "utf8");
const bridge = source
  .slice(source.indexOf("<script data-quixote-bridge>"), source.lastIndexOf("</script>") + 9)
  .replace(/\{\{\{[\s\S]*?\}\}\}/g, "null");

test("the real window bridge passes Escape to the app unless the window used it", async ({ page }) => {
  await page.setContent(`<iframe></iframe><script>window.escapes = 0; addEventListener("message", (e) => { if (e.data?.type === "qx:escape") window.escapes++; });</script>`);
  await page.locator("iframe").evaluate((frame: HTMLIFrameElement, script) => {
    frame.srcdoc = `${script}<input id="plain"><input id="own" onkeydown="if(event.key==='Escape')event.preventDefault()">`;
  }, bridge);
  const frame = page.frameLocator("iframe");
  const escapes = () => page.evaluate(() => (window as unknown as { escapes: number }).escapes);

  await frame.locator("#own").press("Escape");
  await frame.locator("#plain").press("Escape");

  await expect.poll(escapes).toBe(1);
});
