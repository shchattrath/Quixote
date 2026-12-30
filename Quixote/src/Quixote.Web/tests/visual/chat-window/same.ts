import { readFileSync, writeFileSync } from "node:fs";
import { expect, type Browser, type Page, type TestInfo } from "@playwright/test";

const reference = readFileSync(new URL("./reference.html", import.meta.url), "utf8")
  // The real window fills its tab, so it has no frame of its own.
  .replace("border:1px solid var(--line);border-radius:14px}\nnav", "}\nnav")
  // Tests decide when a chat asks.
  .replace('setTimeout(()=>need("Fix the build","perm"),1200);', "")
  // The user asked for a larger side bar: it is wider, so previews and rows sit further along.
  .replace("?47:184", "?58:Math.min(264,app.clientWidth/2)")
  .replace("list.scrollTop+21", "list.scrollTop+27")
  .replace("list.scrollTop+32", "list.scrollTop+40")
  // The app's own copy of the font, so both draw the same letters.
  .replace("<head>", `<head>${[400, 500, 600].map((w) => `<link rel="stylesheet" href="/node_modules/@fontsource/bitter/latin-${w}.css">`).join("")}`);

/** The approved demo, in the same browser and at the same size as the app's chat window. */
export async function openReference(page: Page, app: Page, dark: boolean) {
  const { x, y, width, height } = (await app.getByTestId("chat-window").boundingBox())!;
  await page.setViewportSize({ width: Math.ceil(x + width), height: Math.ceil(y + height) });
  await page.route("**/reference.html", (route) => route.fulfill({ contentType: "text/html", body: reference }));
  await page.goto("/reference.html");
  await page.addStyleTag({ content: `body{padding:${y}px 0 0 ${x}px}#app{height:${height}px!important}.ctl{display:none!important}main{--side:clamp(12px,calc((100% - 700px) / 4),80px);padding:calc(var(--side)*2/3) var(--side)!important}nav{width:min(264px,50%)!important}.shut nav{width:58px!important}.tog,.new{height:38px!important;padding:0 12px!important;font-size:15.5px!important}.new b{width:21px!important;height:21px!important;margin-right:10px!important}#pill{height:54px!important}.row{height:54px!important;gap:8px!important;padding:0 3px 0 6px!important}.av{width:34px!important;height:34px!important;border-radius:10px!important;font-size:14px!important}.t{font-size:15px!important}.t small{font-size:13px!important}.busy .av{border-radius:50%!important}#thread .m{font-size:15.5px}#thread .m.me{margin-block:20px;padding:9px 15px}#thread .m.me:first-child{margin-top:0}.new b{color:transparent!important;position:relative}.new b::before,.new b::after{content:"";position:absolute;top:calc(50% - 1px);left:calc(50% - 4.5px);width:9px;height:2px;background:#fff}.new b::after{transform:rotate(90deg)}` }); // the wider margins and larger side bar the user picked over the demo's
  if (dark) await page.evaluate(() => document.getElementById("app")!.classList.add("dark"));
  await page.evaluate(() => document.fonts.ready);
}

/**
 * Every pixel, compared in the browser itself. A colour channel may be off by 25 of 255, the usual
 * allowance (pixelmatch's 0.1) for how two pages smooth the same curve; all but a handful of pixels must be within it.
 * `stop`: the app's send button is a Stop button now. The demo has none, so that button is covered in both.
 */
export async function expectSame(info: TestInfo, name: string, app: Page, demo: Page, { stop = false } = {}) {
  const shot = { animations: "disabled", caret: "hide", scale: "device" } as const;
  let actual = Buffer.alloc(0), wanted = Buffer.alloc(0);
  let result = { differing: -1, sizes: "", diff: "" };
  await expect(async () => {
    actual = await app.getByTestId("chat-window").screenshot({ ...shot, mask: stop ? [app.getByTestId("chat-send")] : [] });
    wanted = await demo.locator("#app").screenshot({ ...shot, mask: stop ? [demo.locator("main .say button")] : [] });
    result = await demo.evaluate(async ([a, b]) => {
      const read = async (data: string) => {
        const image = await createImageBitmap(await (await fetch(`data:image/png;base64,${data}`)).blob());
        const canvas = new OffscreenCanvas(image.width, image.height);
        const context = canvas.getContext("2d")!;
        context.drawImage(image, 0, 0);
        return { canvas, context, data: context.getImageData(0, 0, image.width, image.height) };
      };
      const [x, y] = [await read(a), await read(b)];
      const sizes = [x, y].map((i) => `${i.data.width}x${i.data.height}`).join(" vs ");
      if (x.data.width !== y.data.width || x.data.height !== y.data.height) return { differing: -1, sizes, diff: "" };
      let differing = 0;
      for (let i = 0; i < x.data.data.length; i += 4) {
        const off = [0, 1, 2].some((c) => Math.abs(x.data.data[i + c] - y.data.data[i + c]) > 25);
        if (off) differing++;
        x.data.data.set(off ? [255, 0, 0, 255] : [x.data.data[i], x.data.data[i + 1], x.data.data[i + 2], 70], i);
      }
      x.context.putImageData(x.data, 0, 0);
      const bytes = new Uint8Array(await (await x.canvas.convertToBlob()).arrayBuffer());
      return { differing, sizes, diff: btoa(bytes.reduce((s, c) => s + String.fromCharCode(c), "")) };
    }, [actual.toString("base64"), wanted.toString("base64")] as const);
    // Up to 6: Bitter's "y" and "g" tails end a pixel apart in the app's reply box and the demo's.
    expect(result.differing).toBeGreaterThanOrEqual(0);
    expect(result.differing).toBeLessThanOrEqual(6);
  }).toPass({ timeout: 4000 }).catch(async () => {
    const keep = (kind: string, data: Buffer) => writeFileSync(info.outputPath(`${name}-${kind}.png`), data);
    keep("app", actual);
    keep("demo", wanted);
    if (result.diff) keep("diff", Buffer.from(result.diff, "base64"));
  });
  const message = `${name}: pixels that differ from the demo (${result.sizes})`;
  expect.soft(result.differing, message).toBeGreaterThanOrEqual(0);
  expect.soft(result.differing, message).toBeLessThanOrEqual(6);
}

export const demoPage = async (browser: Browser, baseURL: string) =>
  (await browser.newContext({ baseURL, deviceScaleFactor: 2 })).newPage();
