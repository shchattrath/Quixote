import path from "node:path";
import { expect, test, type Page } from "@playwright/test";

const PROOF_DIR = process.env.QUIXOTE_PROOF_DIR || "";
const at = "2026-12-25T11:47:00.000Z";
const long = `## Finding the cause
The user says the **delete test** fails. See [the hidden link](https://example.com/a).
![a diagram](/hidden-picture.png)
It calls \`window.confirm\` before removing the chat.

- The test never accepts the dialog
- So the chat stays in the list

\`\`\`ts
read().then(() => setProblem(msg))
\`\`\`
The newest line of thought.`;

type Emit = (type: string, data: unknown) => void;
const emit = (page: Page, type: string, data: unknown) =>
  page.evaluate(([t, d]) => (window as unknown as { emit: Emit }).emit(t as string, d), [type, data] as const);

/** A page on a running turn, with a stream the test feeds. Returns the image requests made. */
async function open(page: Page, waiting = false) {
  await page.addInitScript(() => {
    const listeners: Record<string, ((e: { data: string }) => void)[]> = {};
    (window as unknown as { emit: Emit }).emit = (type, data) =>
      listeners[type]?.forEach((fn) => fn({ data: JSON.stringify(data) }));
    window.EventSource = class {
      onopen: (() => void) | null = null;
      constructor() {
        setTimeout(() => this.onopen?.(), 0);
      }
      addEventListener(type: string, fn: (e: { data: string }) => void) {
        (listeners[type] ??= []).push(fn);
      }
      close() {}
    } as unknown as typeof EventSource;
  });
  const images: string[] = [];
  page.on("request", (r) => r.url().includes("hidden-picture") && images.push(r.url()));
  await page.route("**/api/health", (route) =>
    route.fulfill({ json: { status: "ok", providers: [{ id: "copilot", displayName: "Copilot" }] } }),
  );
  await page.route("**/api/session", (route) =>
    route.fulfill({
      json: {
        state: waiting ? "WaitingPermission" : "Working",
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
        pendingPermissions: waiting
          ? [{ requestId: "p1", title: "Run npm test", detail: "npm test", options: [{ optionId: "ok", name: "Allow once", kind: "allow_once" }] }]
          : [],
      },
    }),
  );
  await page.goto("/");
  const card = page.getByTestId("activity-stack:t0");
  const head = card.locator("button.cw-steps-head");
  await expect(head).toBeVisible();
  if ((await head.getAttribute("aria-expanded")) === "false") await head.click();
  const row = page.getByTestId("message:thought:t1");
  return { images, head, row, clip: row.locator(".cw-thought-clip"), more: row.locator(".cw-thought > button") };
}

for (const theme of ["light", "dark"] as const) {
  test(`long reasoning is a quiet four-line preview that opens in full, ${theme}`, async ({ page }) => {
    await page.emulateMedia({ colorScheme: theme });
    const { images, row, clip, more } = await open(page);
    await page.evaluate((t) => (document.documentElement.dataset.theme = t), theme);
    await expect(page.getByTestId("message:thought:t0").locator(".cw-thought > button")).toBeHidden();
    await expect(row.locator("strong")).toHaveText("delete test");
    await expect(row.locator("li").first()).toHaveCSS("display", "list-item");
    await expect(more).toHaveText("Show all");
    const view = (await clip.boundingBox())!;
    expect(view.height).toBeLessThanOrEqual(76);
    const newest = (await row.getByText("The newest line of thought.").boundingBox())!;
    expect(Math.abs(newest.y + newest.height - (view.y + view.height))).toBeLessThanOrEqual(1);

    // Status text is quieter than the reply.
    const colour = (selector: string) => page.locator(selector).first().evaluate((el) => getComputedStyle(el).color);
    const muted = await colour(".cw-steps li code");
    for (const part of ["p", "h2", "strong", "a", ".md-inline-code", ".code-line-content span"]) {
      expect(await colour(`.cw-thought ${part}`), part).toBe(muted);
    }
    expect(await colour(".bubble.agent .bubble-markdown p")).not.toBe(muted);
    // The button's text is readable on its background.
    const contrast = await more.evaluate((el) => {
      const light = (colour: string) =>
        colour.match(/[\d.]+/g)!.slice(0, 3).map((v) => +v / 255).map((v) => (v <= 0.04 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4))
          .reduce((sum, v, i) => sum + v * [0.2126, 0.7152, 0.0722][i], 0);
      const [a, b] = [light(getComputedStyle(el).color), light(getComputedStyle(el.closest(".cw-steps")!).backgroundColor)].sort((x, y) => y - x);
      return (a + 0.05) / (b + 0.05);
    });
    expect(contrast).toBeGreaterThanOrEqual(4.5);

    // What is cut off cannot be reached, and no picture is fetched.
    const link = row.getByText("the hidden link");
    const focusLink = () => link.evaluate((el) => ((el as HTMLElement).focus(), document.activeElement === el));
    expect(await focusLink()).toBe(false);

    const shoot = async (name: string) => {
      if (PROOF_DIR) await page.screenshot({ path: path.join(PROOF_DIR, `${name}-${theme}.png`), animations: "disabled" });
    };
    await shoot("preview");
    await more.click();
    await expect(more).toHaveText("Show less");
    await expect(more).toHaveAttribute("aria-expanded", "true");
    expect(await clip.evaluate((el) => el.getAnimations().length)).toBe(1);
    await expect.poll(async () => (await clip.boundingBox())!.height).toBeGreaterThan(150);
    expect(await focusLink()).toBe(true);
    await shoot("open");
    await row.locator(".cw-thought-clip p").first().click({ position: { x: 3, y: 3 } });
    await expect(more).toHaveText("Show all");
    await expect.poll(async () => (await clip.boundingBox())!.height).toBeLessThanOrEqual(76);

    // Reversing mid-slide goes back. (element.click: Playwright would wait for the slide.)
    const heights = await more.evaluate(async (button: HTMLElement) => {
      const view = button.previousElementSibling as HTMLElement;
      const wait = (ms: number) => new Promise((done) => setTimeout(done, ms));
      button.click();
      await wait(120);
      const middle = view.offsetHeight;
      button.click();
      await wait(200);
      return [middle, view.offsetHeight];
    });
    expect(heights[1]).toBeLessThan(heights[0]);

    await page.setViewportSize({ width: 420, height: 480 });
    await more.click(); // fails if the button is clipped or covered
    await expect(more).toHaveText("Show less");
    expect(await page.locator(".cw-thread").evaluate((el) => el.scrollWidth <= el.clientWidth)).toBe(true);
    expect(images).toEqual([]);
  });
}

test("with reduced motion, Show all does not slide", async ({ page }) => {
  await page.emulateMedia({ reducedMotion: "reduce" });
  const { clip, more } = await open(page);
  await more.click();
  await expect(more).toHaveText("Show less");
  expect(await clip.evaluate((el) => el.getAnimations().length)).toBe(0);
});

test("streamed reasoning stays on its newest line, folded under a waiting request too", async ({ page }) => {
  const { head, row, clip, more } = await open(page, true);
  await expect(page.getByTestId("permission-card:p1")).toBeVisible();
  const atBottom = async (scope: ReturnType<Page["locator"]>, text: string) => {
    const view = (await scope.boundingBox())!;
    const line = (await scope.getByText(text).boundingBox())!;
    expect(view.height).toBeLessThanOrEqual(76);
    expect(Math.abs(line.y + line.height - (view.y + view.height))).toBeLessThanOrEqual(1);
  };
  await emit(page, "thought_chunk", { messageId: "t1", text: "\n\nStreamed while closed." });
  await atBottom(clip, "Streamed while closed.");

  await more.evaluate((button: HTMLElement) => button.click());
  await emit(page, "thought_chunk", { messageId: "t1", text: "\n\nStreamed while opening." });
  await expect(row.getByText("Streamed while opening.")).toBeVisible();
  // The slide ends on the new height, with no snap after it.
  await expect.poll(() => clip.evaluate((el) => el.getAnimations().length)).toBe(0);
  expect(await clip.evaluate((el) => el.scrollHeight <= el.clientHeight)).toBe(true);
  await more.click();

  await head.click();
  const folded = page.getByTestId("activity-stack-reasoning");
  await emit(page, "thought_chunk", { messageId: "t1", text: "\n\nStreamed while folded." });
  await expect(folded).toContainText("Streamed while folded.");
  await expect.poll(async () => (await folded.locator(".cw-thought-clip").boundingBox())!.height).toBeLessThanOrEqual(76);
  await atBottom(folded.locator(".cw-thought-clip"), "Streamed while folded.");
  await page.getByRole("button", { name: "Allow once" }).click({ trial: true });
  await emit(page, "permission_resolved", { requestId: "p1", optionId: "ok" });
  await expect(folded).toHaveCount(0);
});
