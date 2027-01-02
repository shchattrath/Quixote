import { expect, test, type Page } from "@playwright/test";
import { readFileSync, readdirSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const root = join(dirname(fileURLToPath(import.meta.url)), "../../../Quixote.Host/templates");
const read = (path: string) => readFileSync(join(root, path), "utf8");
const names = readdirSync(root).filter((name) => !name.startsWith("_"));

// Stands in for the host bridge; `fail` makes the next saves reject with that code.
async function open(page: Page, name: string, data: unknown, width: number, fail: string[] = []) {
  await page.setViewportSize({ width, height: 800 });
  const bridge = `<script>
    window.fail = ${JSON.stringify(fail)}; window.saved = null;
    window.quixote = {
      onData: function (cb) { window.push = cb; cb(${JSON.stringify(data).replace(/</g, "\\u003c")}); },
      getState: async function () { return { state: window.saved, revision: 0 }; },
      commitState: async function (state) {
        var code = window.fail.shift();
        if (code) { var e = new Error(code); e.code = code; throw e; }
        window.saved = state; return { revision: 1 };
      }
    };
  </script>`;
  await page.setContent(
    `<style>body{margin:0}html,body{background:var(--canvas)}</style>${bridge}<style>${read("_shared/base.css")}</style><script>${read("_shared/base.js")}</script>${read(`${name}/template.html`)}`,
  );
}

for (const name of names) {
  test(`${name} fits narrow, medium and wide windows`, async ({ page }) => {
    const errors: string[] = [];
    page.on("pageerror", (error) => errors.push(error.message));
    for (const width of [320, 640, 1000]) {
      await open(page, name, JSON.parse(read(`${name}/example.json`)), width);
      await expect(page.locator("main > *").first()).toBeVisible();
      expect(await page.evaluate(() => document.documentElement.scrollWidth - innerWidth)).toBeLessThanOrEqual(0);
    }
    expect(errors).toEqual([]);
  });
}

test("a narrow comparison table keeps every column", async ({ page }) => {
  await open(page, "ledger", { columns: ["Feature", "Small", "Medium", "Large"], rows: [["Price", "$5", "$12", "$40"]] }, 320);
  for (const price of ["$5", "$12", "$40"]) await expect(page.getByText(price, { exact: true })).toBeVisible();
});

const question = { question: "Go?", choices: [{ id: "yes", label: "Yes" }, { id: "no", label: "No" }] };

test("a choice is saved by keyboard, is never resent after a stale save, and clears on new data", async ({ page }) => {
  await open(page, "reply-slip", question, 360, ["STALE_REVISION"]);
  const yes = page.getByRole("button", { name: "Yes" });
  await yes.press("Enter");
  await expect(page.getByRole("status")).toHaveText("This window changed. Please choose again.");
  expect(await page.evaluate(() => (window as any).saved)).toBeNull();
  await yes.press("Enter");
  await expect(yes).toHaveAttribute("aria-pressed", "true");
  await expect(page.getByRole("status")).toHaveText("Saved. Reply in chat to continue.");
  await page.evaluate((next) => { (window as any).saved = null; (window as any).push(next); }, { ...question, question: "Really go?" });
  await expect(yes).toHaveAttribute("aria-pressed", "false");
  // Going back to the earlier question must not bring the old tick back.
  await page.evaluate((same) => { (window as any).saved = null; (window as any).push(same); }, question);
  await expect(yes).toHaveAttribute("aria-pressed", "false");
  await expect(page.getByRole("status")).toHaveText("");
});

test("a failed save says so, and data is never treated as HTML", async ({ page }) => {
  await open(page, "reply-slip", { question: "<img src=x>", choices: question.choices }, 360, ["BOOM"]);
  await page.getByRole("button", { name: "No" }).click();
  await expect(page.getByRole("status")).toHaveText("Could not save. Please try again.");
  await expect(page.locator("img")).toHaveCount(0);
});

test("the window colour fills the whole tab, not only behind the content", async ({ page }) => {
  for (const name of names) {
    await open(page, name, JSON.parse(read(`${name}/example.json`)), 640);
    await page.addStyleTag({ content: ":root{--surface:rgb(1,2,3);--canvas:rgb(9,9,9)}" });
    for (const part of ["html", "body"])
      await expect(page.locator(part), `${name} ${part}`).toHaveCSS("background-color", "rgb(1, 2, 3)");
  }
});

test("checklist ticks are saved, survive a data update, and retry after a stale save", async ({ page }) => {
  const items = [{ id: "a", group: "Bag", label: "Towel" }, { label: "Hat" }, { label: "Hat" }];
  await open(page, "checklist", { items }, 320, ["STALE_REVISION"]);
  await page.getByRole("checkbox", { name: "Towel" }).press("Space");
  await expect(page.getByRole("status")).toHaveText("Saved");
  await page.getByRole("checkbox", { name: "Hat" }).last().check();
  await expect(page.getByRole("status")).toHaveText("Saved");
  expect(await page.evaluate(() => Object.keys((window as any).saved.done).length)).toBe(2);
  // The host restores typed input by name, so an inserted row must not inherit another row's tick.
  await expect(page.getByRole("checkbox", { name: "Towel" })).toHaveAttribute("name", "a");
  await page.evaluate((next) => (window as any).push(next), { items: [...items, { label: "Book" }] });
  await expect(page.getByRole("checkbox", { name: "Towel" })).toBeChecked();
  await expect(page.getByRole("checkbox", { name: "Hat" }).first()).not.toBeChecked();
  await expect(page.getByRole("checkbox", { name: "Hat" }).last()).toBeChecked();
  await expect(page.getByText("2 of 4 done")).toBeVisible();
});

test("a checklist tick that cannot be saved stays and says so", async ({ page }) => {
  await open(page, "checklist", { items: [{ label: "Hat" }] }, 320, ["BOOM"]);
  await page.getByRole("checkbox", { name: "Hat" }).check();
  await expect(page.getByRole("status")).toHaveText("Not saved yet. Tick any item to try again.");
  await expect(page.getByRole("checkbox", { name: "Hat" })).toBeChecked();
});

test("a checklist row spans the whole list and ticks from its far end", async ({ page }) => {
  const items = [{ group: "Bag", label: "Hat" }, { label: "Map" }, { label: "x".repeat(300) }];
  for (const width of [320, 640, 1000]) {
    await open(page, "checklist", { items }, width);
    for (const row of await page.locator("li").all())
      expect((await row.locator("label").boundingBox())!.width).toBe((await row.boundingBox())!.width);
    expect(await page.evaluate(() => document.documentElement.scrollWidth - innerWidth)).toBeLessThanOrEqual(0);

    const row = (await page.getByRole("listitem").filter({ hasText: "Map" }).boundingBox())!;
    const y = row.y + row.height / 2;
    // The page's right padding is outside the list.
    await page.mouse.click(row.x + row.width + 4, y);
    await expect(page.locator("input:checked")).toHaveCount(0);
    expect(await page.evaluate(() => (window as any).saved)).toBeNull();
    await page.mouse.click(row.x + row.width - 4, y);
    await expect(page.getByRole("checkbox", { name: "Map" })).toBeChecked();
    await expect(page.locator("input:checked")).toHaveCount(1);
    await expect(page.getByRole("status")).toHaveText("Saved");
  }
});

test("an empty checklist says there is nothing to tick off", async ({ page }) => {
  await open(page, "checklist", { items: [] }, 320);
  await expect(page.getByText("Nothing to tick off.")).toBeVisible();
});
