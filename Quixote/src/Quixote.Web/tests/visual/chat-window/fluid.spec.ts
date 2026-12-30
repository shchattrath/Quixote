import { expect, test } from "@playwright/test";
import { chatsHost } from "../../simulation/chats-host";

// Frame times while the list opens and shuts quickly and an answer streams in. Timing is only fair on its own: --workers=1.
test("the chat list stays smooth while an answer streams", async ({ page }) => {
  const host = await chatsHost(page);
  host.chats[0].log = Array.from({ length: 60 }, (_, i): [number, string] => [i % 2, "A line of conversation that wraps when the pane gets narrow. ".repeat(3)]);
  await page.goto("/");
  await expect(page.getByTestId("message-list")).toContainText("A line of conversation");
  const frames = await page.evaluate(async () => {
    const stream = (window as any).stream as EventTarget;
    const toggle = document.querySelector<HTMLElement>('[data-testid="chat-list-toggle"]')!;
    const times: number[] = [];
    let last = performance.now();
    for (let frame = 0; frame < 180; frame++) {
      const now = await new Promise<number>(requestAnimationFrame);
      if (frame) times.push(now - last);
      last = now;
      stream.dispatchEvent(new MessageEvent("text_chunk", { data: '{"messageId":"live","text":"more words "}' }));
      if (frame % 12 === 0) toggle.click();
    }
    return times.sort((a, b) => a - b);
  });
  const p95 = frames[Math.floor(frames.length * 0.95)];
  console.log(`frames: p95 ${p95.toFixed(1)} ms, worst ${frames[frames.length - 1].toFixed(1)} ms`);
  await expect(page.getByTestId("message-list")).toContainText("more words more words");
  expect(p95).toBeLessThanOrEqual(20);
  expect(frames[frames.length - 1]).toBeLessThanOrEqual(50);
});

test("the conversation scrolls without a scroll bar over the text", async ({ page }) => {
  const host = await chatsHost(page);
  host.chats[0].log = Array.from({ length: 60 }, (_, i): [number, string] => [i % 2, "A line of conversation. ".repeat(3)]);
  await page.goto("/");
  const thread = page.locator(".cw-thread");
  await expect(thread).toContainText("A line of conversation");
  await expect(thread).toHaveCSS("scrollbar-width", "none");
  expect(await thread.evaluate((el) => el.scrollHeight > el.clientHeight && el.scrollTop > 0)).toBe(true);
});
