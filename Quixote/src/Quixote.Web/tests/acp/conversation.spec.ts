import { expect, test } from "@playwright/test";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { access, mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { delimiter, join, resolve } from "node:path";
import { createInterface } from "node:readline";

test("Quixote remembers a file across an allowed read and a denied edit", async ({ page }) => {
  const exe = process.platform === "win32" ? ".exe" : "";
  const output = (project: string) => resolve(project, "bin/Release/net10.0");
  const agent = output("../../tests/ConversationAgent");
  const bridge = output("../../../AgentEngine/src/GroupChAIt.McpBridge");
  await access(join(agent, "copilot" + exe));
  const data = await mkdtemp(join(tmpdir(), "quixote-"));
  const runner = spawn("dotnet", [
    join(output("../Quixote.Runner"), "Quixote.Runner.dll"),
    "--wwwroot", resolve("dist"),
    "--quixote-data-dir", join(data, "app"),
    "--agent-engine-data-dir", join(data, "engine"),
    "--mcp-bridge", join(bridge, "GroupChAIt.McpBridge" + exe),
    "--pipe-name", "conversation-" + process.pid,
    "--no-external-integrations",
  ], {
    env: { ...process.env, PATH: agent + delimiter + process.env.PATH },
    stdio: ["pipe", "pipe", "inherit"],
  });
  const exited = once(runner, "close");
  try {
    const lines = createInterface({ input: runner.stdout });
    const [ready] = await Promise.race([
      once(lines, "line"),
      exited.then(([code]) => { throw new Error("Runner exited before startup " + code); }),
    ]);
    await page.goto(JSON.parse(ready).url);
    const composer = page.getByLabel("Message Quixote");
    async function turn(message: string, reply: string, decision?: "Allow" | "Deny") {
      await test.step(message, async () => {
        await composer.fill(message);
        await composer.press("Enter");
        const sent = page.getByRole("article", { name: "Message to Quixote" }).filter({ hasText: message });
        await expect(sent).toBeVisible();
        if (decision) {
          await expect(page.getByText("Permission needed")).toBeVisible();
          const action = decision === "Allow" ? "Read plan.txt" : "Edit plan.txt";
          await expect(page.getByText(action, { exact: true })).toBeVisible();
          await page.getByRole("button", { name: decision, exact: true }).click();
          await expect(page.getByText("Permission needed")).toHaveCount(0);
        }
        const id = await sent.getAttribute("data-message-id");
        const answer = page.getByRole("article", { name: "Reply from Quixote" }).filter({ hasText: reply });
        await expect(answer).toHaveAttribute("data-message-id", id!);
        await expect(sent).toHaveAttribute("data-delivery-state", "Completed");
      });
    }

    await turn("Remember plan.txt", "I'll remember plan.txt.");
    await turn("Read it", "The deadline is Friday.", "Allow");
    await turn("Change it to Monday", "Edit denied. Nothing changed.", "Deny");
    await turn("What did we leave unchanged?", "plan.txt still says Friday.");
    await expect(page.getByRole("article", { name: "Reply from Quixote" })).toHaveCount(4);
  } finally {
    runner.stdin.end("shutdown\n");
    const timeout = setTimeout(() => runner.kill(), 5000);
    await exited;
    clearTimeout(timeout);
    await rm(data, { recursive: true, force: true });
  }
});
