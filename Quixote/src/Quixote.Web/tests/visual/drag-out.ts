import type { Page } from "@playwright/test";

/** What a window is held by: its tab, or its own title when it has no tab. */
export const handle = (page: Page, name: string) =>
  page.getByRole("tab", { name }).or(page.locator(".window-card .window-title", { hasText: name })).first();

/** Drags a window by its handle, with a real mouse, once an earlier move has come to rest. */
export async function dragTo(page: Page, name: string, x: number, y: number) {
  await page.waitForFunction(() => !document.querySelector(".is-gliding"));
  const box = (await handle(page, name).boundingBox())!;
  await page.mouse.move(box.x + 24, box.y + box.height / 2);
  await page.mouse.down();
  await page.mouse.move(x - 180, y, { steps: 5 });
  await page.mouse.move(x, y, { steps: 5 });
  await page.mouse.up();
}

// The test mouse can't leave the page, so the last movement and the release are sent with their point on the screen.
export async function dragOut(page: Page, name: string, to = { screenX: -200, screenY: -200 }) {
  const box = (await handle(page, name).boundingBox())!;
  await page.mouse.move(box.x + 24, box.y + box.height / 2);
  await page.mouse.down();
  await page.mouse.move(box.x + 60, box.y + 60, { steps: 3 });
  await page.evaluate((at) => {
    for (const type of ["pointermove", "pointerup"])
      window.dispatchEvent(new PointerEvent(type, { pointerId: 1, isPrimary: true, pointerType: "mouse", clientX: 400, clientY: 300, ...at }));
  }, to);
  await page.mouse.up();
}
