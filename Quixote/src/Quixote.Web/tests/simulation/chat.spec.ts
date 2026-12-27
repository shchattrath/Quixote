import { execFileSync } from "node:child_process";
import { resolve } from "node:path";
import { expect, test } from "@playwright/test";

for (const scenario of ["click", "enter", "retry"]) {
  test(scenario, async ({ page }) => {
    const dir = process.env.QX_CASES ?? "tests/simulation/examples";
    const output = execFileSync("dotnet", [
      "run", "--file", "tests/simulation/render.cs", "--", resolve(dir, scenario + ".html"),
    ], { encoding: "utf8" });
    const { body, policy } = JSON.parse(output.trim().split("\n").pop()!);
    const attempts: unknown[] = [];
    await page.route("**/*", route => {
      const url = new URL(route.request().url());
      return url.origin === new URL(test.info().project.use.baseURL!).origin ? route.continue() : route.abort();
    });
    await page.route("**/api/windows/chat-test/send", async route => {
      const req = route.request();
      expect(req.method()).toBe("POST");
      expect(req.headers()["x-quixote-frame-token"]).toBe("test-token");
      attempts.push(req.postDataJSON());
      if (scenario === "retry" && attempts.length === 1) {
        await route.fulfill({ status: 409, json: { ok: false, error: { message: "Busy" } } });
      } else {
        await route.fulfill({ json: { ok: true } });
      }
    });
    await page.route("**/test-frame", route => route.fulfill({
      body, contentType: "text/html", headers: { "Content-Security-Policy": policy },
    }));
    await page.goto("/tests/simulation/frame.html");
    const frame = page.frameLocator("iframe");
    await expect(page.locator("iframe")).toHaveAttribute("sandbox", "allow-scripts allow-forms allow-downloads allow-modals");
    const input = frame.getByRole("textbox");
    const send = frame.getByRole("button", { name: "Send" });
    const status = frame.getByRole("status");
    const text = scenario === "enter" ? "Café ☕\n" : "Hello";
    await input.fill(text.trim());
    if (scenario === "enter") {
      await input.press("Shift+Enter");
      await expect(input).toHaveValue(text);
      await input.press("Enter");
    } else {
      await send.click();
    }
    const expected = { action: "chat", input: { text } };
    await expect.poll(() => attempts).toEqual([expected]);
    if (scenario === "retry") {
      await expect(status).toHaveText("Retry");
      await expect(input).toHaveValue(text);
      await send.click();
    }
    await expect(status).toHaveText("Sent");
    expect(attempts).toEqual(scenario === "retry" ? [expected, expected] : [expected]);
  });
}
