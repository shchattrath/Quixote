import { expect, test } from "@playwright/test";
import { mockHost } from "../simulation/mock-host";

const PROOF_DIR = process.env.QUIXOTE_PROOF_DIR || "";

test("a permission request reads as a file change or command, with nothing left out", async ({ page }) => {
  await mockHost(page, "Ready");
  const options = [{ optionId: "once", name: "Allow once", kind: "allow_once" }];
  const ask = (requestId: string, detail: string) => ({ requestId, title: requestId, detail, options });
  await page.route("**/api/session", (route) =>
    route.fulfill({
      json: {
        sessionId: "s", state: "WaitingPermission", providerId: "claude", cwd: ".", messages: [], windows: {},
        pendingPermissions: [
          ask("edit", JSON.stringify({ fileName: "/tmp/a.html", diff: "-old\n+new" })),
          ask("run", JSON.stringify({ command: "qx win list\necho done", cwd: "/elsewhere" })),
          ask("cut", '{"command":"qx win data w --json …'),
          ask("hidden", JSON.stringify({ command: "ls" + "\n".repeat(40) + "rm -rf \u202ebuild", note: "a\u202eb" })),
        ],
      },
    }));
  await page.reload();
  const detail = (id: string) => page.getByTestId(`permission-card:${id}`).locator("code");

  await expect(detail("edit")).toHaveText("File: /tmp/a.html\n\n-old\n+new", { useInnerText: true });
  await expect(detail("run")).toContainText('qx win list\necho done\n\nAlso sent:\n{\n  "cwd": "/elsewhere"', { useInnerText: true });
  await expect(page.getByTestId("permission-card:cut")).toContainText("Cut off: the rest is not shown.");
  await expect(detail("hidden")).toContainText("ls\n\n⋯ blank lines ⋯\n\nrm -rf \\u202ebuild", { useInnerText: true });
  await expect(detail("hidden")).not.toContainText("\u202e");
  await expect(page.getByTestId("permission-card:hidden")).toContainText("Scroll to read all of it before allowing.");
  if (PROOF_DIR) await page.screenshot({ path: `${PROOF_DIR}/permission-readable.png` });
});
