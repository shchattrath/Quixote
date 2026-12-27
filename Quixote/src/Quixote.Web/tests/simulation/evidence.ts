import type { Page } from "@playwright/test";
export async function evidence(page: Page, label: string, posts: object[]) {
  console.log(`--- ${label}\nPOSTS ${JSON.stringify(posts)}\n${await page.locator("body").ariaSnapshot()}`);
}
