import { expect, test } from "@playwright/test";

const BASE_STATE = {
  engineId: "groupchait",
  capabilityNames: ["PromptOverrides", "LiveEvents", "RoomControl", "AgentLifecycle"],
  groupChAItBaseUrl: "http://127.0.0.1:5178",
  isAvailable: true,
  error: null,
  lead: {
    name: "Quixote",
    role: "Lead",
    identity: "Lead",
    framing: { systemPrompt: "", role: "Lead", instructions: "" },
  },
  agents: [
    {
      id: "agent-coder",
      name: "Coder",
      role: "worker",
      runtimeState: "Running",
      provider: null,
      model: null,
      workingDirectory: "/tmp/quixote",
      detail: null,
      framing: { systemPrompt: "", role: "worker", instructions: "" },
      pending: {
        prompts: [
          {
            requestId: "req-free-1",
            requiresEngineUi: false,
            questions: [
              { id: "q-branch", header: "Git", question: "Target branch name?", options: null },
            ],
          },
          {
            requestId: "req-multi-2",
            requiresEngineUi: false,
            questions: [
              {
                id: "q-env",
                header: "Target",
                question: "Which environment?",
                options: [
                  { label: "Staging", description: "Safe preview deploy" },
                  { label: "Production", description: "Live users" },
                ],
              },
              { id: "q-note", header: null, question: "Release note?", options: null },
            ],
          },
        ],
        approvals: [],
        handoffs: [],
      },
    },
  ],
  notes: [],
  roomControl: { isPaused: false, reason: null },
  deliveryStates: [],
  messages: [],
};

test("prompt dialog supports keyboard submit, cancel without submitting, focus return, and multiple questions", async ({ page }) => {
  const submitted: Array<{ url: string; body: unknown }> = [];
  let state = structuredClone(BASE_STATE);

  await page.route("**/api/state", async (route) => {
    await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(state) });
  });
  await page.route("**/api/events", async (route) => {
    await route.fulfill({ status: 200, contentType: "text/event-stream", body: "retry: 30000\n\n" });
  });
  await page.route("**/api/prompts/**", async (route) => {
    const body = route.request().postDataJSON();
    submitted.push({ url: route.request().url(), body });
    const reqId = route.request().url().split("/").pop();
    state = {
      ...state,
      agents: state.agents.map((agent) => ({
        ...agent,
        pending: {
          ...agent.pending,
          prompts: agent.pending.prompts.filter((p) => p.requestId !== reqId),
        },
      })),
    };
    await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify({ ok: true }) });
  });

  await page.goto("/");
  await page.getByTestId("agent-row:agent-coder").click();

  const firstAnswerBtn = page.getByTestId("prompt-card:req-free-1").getByRole("button", { name: "Answer" });
  await firstAnswerBtn.click();

  const dialog = page.getByRole("dialog", { name: "Answer @Coder" });
  await expect(dialog).toBeVisible();
  const branchInput = dialog.getByLabel("Git: Target branch name?");
  await expect(branchInput).toBeFocused();

  // Cancel with Escape must not submit and must return focus to the triggering Answer button.
  await page.keyboard.press("Escape");
  await expect(dialog).toBeHidden();
  expect(submitted).toHaveLength(0);
  await expect(firstAnswerBtn).toBeFocused();

  // Submit free-text answer with keyboard Enter.
  await firstAnswerBtn.click();
  await expect(branchInput).toBeFocused();
  await branchInput.fill("feat/macos-electron");
  await page.keyboard.press("Enter");

  await expect(dialog).toBeHidden();
  expect(submitted).toHaveLength(1);
  expect(submitted[0].url).toContain("/api/prompts/agent-coder/req-free-1");
  expect(submitted[0].body).toEqual({ answers: { "q-branch": ["feat/macos-electron"] } });

  // Open second prompt with multiple questions (radio options must NOT be auto-selected).
  const secondAnswerBtn = page.getByTestId("prompt-card:req-multi-2").getByRole("button", { name: "Answer" });
  await secondAnswerBtn.click();
  await expect(dialog).toBeVisible();
  await expect(dialog.getByRole("radio", { name: /Staging/ })).not.toBeChecked();
  await expect(dialog.getByRole("radio", { name: /Production/ })).not.toBeChecked();
  const submitBtn = dialog.getByRole("button", { name: "Submit answer" });
  await expect(submitBtn).toBeDisabled();

  await dialog.getByRole("radio", { name: /Production/ }).check();
  await dialog.getByLabel("Release note?").fill("Ready for rollout");
  await expect(submitBtn).toBeEnabled();
  await submitBtn.click();

  await expect(dialog).toBeHidden();
  expect(submitted).toHaveLength(2);
  expect(submitted[1].url).toContain("/api/prompts/agent-coder/req-multi-2");
  expect(submitted[1].body).toEqual({
    answers: { "q-env": ["Production"], "q-note": ["Ready for rollout"] },
  });
});
