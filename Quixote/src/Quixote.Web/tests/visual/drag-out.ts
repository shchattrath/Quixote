import type { Page } from "@playwright/test";

// Native drags can't leave the page under test, so the drag events are sent with the screen point of the release.
export async function dragOut(page: Page, name: string, to = { screenX: -200, screenY: -200 }) {
  const tab = page.getByRole("tab", { name });
  const dataTransfer = await page.evaluateHandle(() => new DataTransfer());
  await tab.dispatchEvent("dragstart", { dataTransfer });
  await tab.dispatchEvent("dragend", { dataTransfer, ...to });
}
