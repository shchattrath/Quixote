import path from "node:path";
import { expect, test } from "@playwright/test";

const PROOF_DIR = process.env.QUIXOTE_PROOF_DIR || "";
const long = `## Finding the cause
The user says the **delete test** fails.
It calls \`window.confirm\` before removing the chat.

- The test never accepts the dialog
- So the chat stays in the list

\`\`\`ts
read().then(() => setProblem(msg))
\`\`\`
The newest line of thought.`;

test("long reasoning is a formatted four-line preview that opens in full", async ({ page }) => {
  const at = "2026-12-25T11:47:00.000Z";
  // A stream that stays open, so no reconnect banner.
  await page.addInitScript(() => {
    window.EventSource = class {
      onopen: (() => void) | null = null;
      constructor() {
        setTimeout(() => this.onopen?.(), 0);
      }
      addEventListener() {}
      close() {}
    } as unknown as typeof EventSource;
  });
  await page.route("**/api/health", (route) =>
    route.fulfill({ json: { status: "ok", providers: [{ id: "copilot", displayName: "Copilot" }] } }),
  );
  await page.route("**/api/session", (route) =>
    route.fulfill({
      json: {
        state: "WaitingPermission",
        providerId: "copilot",
        cwd: ".",
        sessionId: "sess-thinking",
        messages: [
          { id: "u1", role: "user", text: "Fix the tests", timestamp: at },
          { id: "t0", role: "thought", text: "A short thought.", timestamp: at },
          { id: "tool1", role: "tool", text: "npm test", timestamp: at, toolCallId: "tc-1", toolKind: "execute", toolStatus: "completed" },
          { id: "t1", role: "thought", text: long, timestamp: at },
          { id: "a1", role: "assistant", text: "This is the reply itself.", timestamp: at },
        ],
        pendingPermissions: [],
      },
    }),
  );
  await page.goto("/");
  const card = page.getByTestId("activity-stack:t0");
  const head = card.locator("button.cw-steps-head");
  if ((await head.getAttribute("aria-expanded")) === "false") await head.click();

  const short = page.getByTestId("message:thought:t0");
  await expect(short.getByRole("button")).toHaveCount(0);

  const row = page.getByTestId("message:thought:t1");
  const clip = row.locator(".cw-thought-clip");
  await expect(row.locator("strong")).toHaveText("delete test");
  await expect(row.locator("li")).toHaveCount(2);
  // A list inside the reasoning is a list, not another step row.
  await expect(row.locator("li").first()).toHaveCSS("display", "list-item");
  await expect(row.getByRole("button", { name: "Show all" })).toBeVisible();
  const view = (await clip.boundingBox())!;
  expect(view.height).toBeLessThanOrEqual(76);
  const newest = (await row.getByText("The newest line of thought.").boundingBox())!;
  expect(Math.abs(newest.y + newest.height - (view.y + view.height))).toBeLessThanOrEqual(1);

  // Status text is quieter than the reply.
  const colour = (selector: string) => page.locator(selector).first().evaluate((el) => getComputedStyle(el).color);
  const muted = await colour(".cw-steps li code");
  for (const part of ["p", "h2", "strong", ".md-inline-code", ".code-line-content span"]) {
    expect(await colour(`.cw-thought ${part}`), part).toBe(muted);
  }
  expect(await colour(".cw-steps li > span")).toBe(muted);
  expect(await colour(".bubble.agent .bubble-markdown p")).not.toBe(muted);

  const shoot = async (name: string) => {
    if (!PROOF_DIR) return;
    for (const theme of ["light", "dark"]) {
      await page.evaluate((t) => (document.documentElement.dataset.theme = t), theme);
      await page.screenshot({ path: path.join(PROOF_DIR, `${name}-${theme}.png`), animations: "disabled" });
    }
  };
  await shoot("preview");

  await row.getByRole("button", { name: "Show all" }).click();
  await expect(row.getByRole("button", { name: "Show less" })).toHaveAttribute("aria-expanded", "true");
  expect(await clip.evaluate((el) => el.getAnimations().length)).toBe(1);
  await clip.evaluate((el) => Promise.all(el.getAnimations().map((a) => a.finished)));
  expect((await clip.boundingBox())!.height).toBeGreaterThan(150);
  await shoot("open");
  await row.locator(".cw-thought-clip p").first().click();
  await expect(row.getByRole("button", { name: "Show all" })).toBeVisible();
  await expect.poll(async () => (await clip.boundingBox())!.height).toBeLessThanOrEqual(76);

  // Reversing mid-slide goes back, it does not freeze where it was. (element.click: Playwright would wait for the slide.)
  const heights = await row.evaluate(async (li) => {
    const button = li.querySelector<HTMLButtonElement>(".cw-thought > button")!;
    const view = li.querySelector<HTMLElement>(".cw-thought-clip")!;
    const wait = (ms: number) => new Promise((done) => setTimeout(done, ms));
    button.click();
    await wait(120);
    const middle = view.offsetHeight;
    button.click();
    await wait(200);
    return [middle, view.offsetHeight];
  });
  expect(heights[1]).toBeLessThan(heights[0]);

  await page.setViewportSize({ width: 420, height: 600 });
  expect(await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth)).toBe(false);
});
