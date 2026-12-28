import { expect, test } from "@playwright/test";
import { mockHost } from "../simulation/mock-host";

test("a long chat with activity rows cannot be scrolled past the input", async ({ page }) => {
  const host = await mockHost(page, "Ready");
  const timestamp = "2026-12-27T10:00:00Z";
  host.world.session.messages = Array.from({ length: 20 }, (_, i) => [
    { id: `t${i}`, role: "tool", text: `Read file ${i}`, toolStatus: "completed", timestamp },
    { id: `a${i}`, role: "assistant", text: "Done.\n\nMore.\n\nMore.", timestamp },
  ]).flat();
  await page.reload();
  await expect(page.locator(".activity-stack")).toHaveCount(20);
  const spill = await page.evaluate(() =>
    [...document.querySelectorAll<HTMLElement>(".dock-host *")]
      .filter((el) => !el.matches(".chat-thread, .sr-only") && !el.closest(".chat-thread"))
      .filter((el) => ["auto", "scroll"].includes(getComputedStyle(el).overflowY) && el.scrollHeight > el.clientHeight + 1)
      .map((el) => `${el.className} ${el.scrollHeight}/${el.clientHeight}`),
  );
  expect(spill).toEqual([]);
});
