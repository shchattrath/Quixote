import { expect, test, type Page } from "@playwright/test";
import fs from "node:fs";
import path from "node:path";

const OUT_DIR = path.resolve(process.cwd(), "test-results", "visual");

const MOCK_STATE = {
  engineId: "groupchait",
  capabilityNames: ["PromptOverrides", "McpManagement", "LiveEvents", "RoomControl", "AgentLifecycle"],
  groupChAItBaseUrl: "http://127.0.0.1:5178",
  isAvailable: true,
  error: null,
  lead: {
    name: "Quixote",
    role: "Lead",
    identity: "Lead",
    framing: {
      systemPrompt: "Coordinate the team calmly. Keep edits minimal, verify every claim, and report progress clearly.",
      role: "Lead",
      instructions: "Delegate only when another specialist is needed. Keep shared notes concise.",
    },
  },
  agents: [
    {
      id: "agent-quixote",
      name: "Quixote",
      role: "assistant",
      runtimeState: "Running",
      provider: null,
      model: null,
      workingDirectory: "C:\\Projects\\Quixote",
      detail: null,
      framing: {
        systemPrompt: "Lead coordinator focused on architecture, PR hygiene, and clear team communication.",
        role: "assistant",
        instructions: "Keep scope tight and verify builds before handoff.",
      },
      pending: { prompts: [], approvals: [], handoffs: [] },
    },
    {
      id: "agent-coder",
      name: "Coder",
      role: "worker",
      runtimeState: "Starting",
      provider: null,
      model: null,
      workingDirectory: "C:\\Projects\\Quixote\\src\\Quixote.Web",
      detail: "Frontend and desktop host",
      framing: {
        systemPrompt: "Build clean, accessible React and WinUI interfaces using the warm paper design system.",
        role: "worker",
        instructions: "Prefer semantic HTML, CSS custom properties, and minimal dependencies.",
      },
      pending: { prompts: [], approvals: [], handoffs: [] },
    },
    {
      id: "agent-reviewer",
      name: "Reviewer",
      role: "worker",
      runtimeState: "Stopped",
      provider: null,
      model: null,
      workingDirectory: "C:\\Projects\\Quixote\\tests",
      detail: "Quality assurance and review",
      framing: {
        systemPrompt: "Review diffs for correctness, regressions, edge cases, and visual fidelity.",
        role: "worker",
        instructions: "Flag real defects only. Verify every reproduction.",
      },
      pending: { prompts: [], approvals: [], handoffs: [] },
    },
  ],
  notes: [
    { key: "design-tokens", content: "Warm ivory canvas #F3EFE6, sage primary #6B7566, serif headings + sans UI.", authorName: "Quixote", updatedAt: "2026-04-12T10:15:00Z" },
    { key: "release-gate", content: "Run npm run build, Release dotnet build, and Quixote.Tests before opening PRs.", authorName: "Quixote", updatedAt: "2026-04-12T10:22:00Z" },
  ],
  roomControl: {
    isPaused: false,
    reason: null,
  },
  deliveryStates: [
    {
      id: "delivery-1",
      status: "Completed",
      turnId: "turn-1",
      error: null,
      answer: "I’ll keep the shell centered and quiet. The warm ivory canvas, paper cards, and sage hierarchy are now the shared visual language; future decorative and avatar work stays outside this pass.",
    },
    {
      id: "delivery-2",
      status: "Completed",
      turnId: "turn-2",
      error: null,
      answer: "The font pairing is locked: Source Serif 4 for editorial headings and responses, Inter for controls and metadata, with JetBrains Mono reserved for technical values.",
    },
    {
      id: "delivery-3",
      status: "Completed",
      turnId: "turn-3",
      error: null,
      answer: "Ready for the next visual pass. I’ll verify the message alignment, reading width, composer, and every status state in the deterministic capture suite.",
    },
  ],
  messages: [
    {
      id: "msg-1",
      agentId: "agent-quixote",
      text: "Let's finalize the warm paper layout tokens and make sure the sidebar stays calm and legible.",
      createdAt: "2026-04-12T10:02:00Z",
      deliveries: [{ id: "delivery-1", recipientAgentId: "agent-quixote", status: "Completed", position: null }],
    },
    {
      id: "msg-2",
      agentId: "agent-quixote",
      text: "I've locked the ivory canvas (#F3EFE6), sidebar tint (#EBE6DB), and Source Serif 4 + Inter typography. Next I'll verify the room, agents, and MCP views against the reference renders.",
      createdAt: "2026-04-12T10:03:00Z",
      deliveries: [{ id: "delivery-2", recipientAgentId: "agent-quixote", status: "Completed", position: null }],
    },
    {
      id: "msg-3",
      agentId: "agent-coder",
      text: "Self-hosted font packages are bundled cleanly and zero external CDN calls are made. Ready for visual inspection.",
      createdAt: "2026-04-12T10:05:00Z",
      deliveries: [{ id: "delivery-3", recipientAgentId: "agent-coder", status: "Completed", position: null }],
    },
  ],
};

const MOCK_ACTIVE_STATE = {
  ...MOCK_STATE,
  deliveryStates: MOCK_STATE.deliveryStates.map((delivery) =>
    delivery.id === "delivery-2"
      ? { ...delivery, status: "Running", answer: null }
      : delivery),
};

const MOCK_MCP_SERVERS = [
  {
    id: "filesystem",
    name: "Filesystem",
    description: "Read and write files inside approved local workspace directories.",
    logoUrl: null,
    transport: "stdio",
    endpoint: "npx",
    args: ["-y", "@modelcontextprotocol/server-filesystem", "C:\\Projects\\Quixote"],
    argumentCount: 3,
    enabled: true,
    agentIds: ["agent-quixote", "agent-coder"],
    connectionState: "configured",
    lastTestResult: null,
  },
  {
    id: "github",
    name: "GitHub",
    description: "Inspect pull requests, issues, and repository files across authorized repos.",
    logoUrl: null,
    transport: "http",
    endpoint: "https://api.githubcopilot.com/mcp/",
    args: [],
    argumentCount: 0,
    enabled: true,
    agentIds: ["agent-quixote", "agent-reviewer"],
    connectionState: "configured",
    lastTestResult: null,
  },
  {
    id: "playwright",
    name: "Playwright",
    description: "Drive headless browser snapshots and layout assertions for UI verification.",
    logoUrl: null,
    transport: "stdio",
    endpoint: "npx",
    args: ["-y", "@playwright/mcp@latest"],
    argumentCount: 2,
    enabled: false,
    agentIds: ["agent-coder"],
    connectionState: "disabled",
    lastTestResult: null,
  },
];

async function installApiMocks(page: Page) {
  let currentState: typeof MOCK_STATE = MOCK_STATE;
  const roomSendRequests: Array<{ agentIds: string[]; text: string }> = [];
  const directSendRequests: Array<{ agentId: string; text: string }> = [];
  await page.route("**/api/**", async (route) => {
    const url = new URL(route.request().url());
    const pathname = url.pathname;
    if (pathname === "/api/state") {
      return route.fulfill({ json: currentState });
    }
    if (pathname === "/api/room/messages") {
      const request = route.request().postDataJSON() as { agentIds: string[]; text: string };
      roomSendRequests.push(request);
      return route.fulfill({ status: 404 });
    }
    if (pathname === "/api/messages") {
      const request = route.request().postDataJSON() as { agentId: string; text: string };
      directSendRequests.push(request);
      return route.fulfill({
        json: {
          id: `direct-message-${directSendRequests.length}`,
          engineId: "groupchait",
          agentId: request.agentId,
          text: request.text,
          createdAt: "2026-04-12T10:30:00Z",
          deliveries: [{
            id: `direct-message-${directSendRequests.length}::${request.agentId}`,
            recipientAgentId: request.agentId,
            status: "Queued",
            position: 0,
          }],
        },
      });
    }
    if (pathname === "/api/mcp/servers") {
      return route.fulfill({ json: { items: MOCK_MCP_SERVERS } });
    }
    if (pathname === "/api/events") {
      return route.fulfill({
        status: 200,
        headers: { "Content-Type": "text/event-stream", "Cache-Control": "no-cache" },
        body: ": connected\n\n",
      });
    }
    return route.fulfill({ json: { ok: true } });
  });
  return {
    roomSendRequests,
    directSendRequests,
    setState(state: typeof MOCK_STATE) {
      currentState = state;
    },
  };
}

async function waitForFonts(page: Page) {
  await page.evaluate(() => document.fonts.ready);
}

async function capture(page: Page, filename: string) {
  await page.screenshot({ path: path.join(OUT_DIR, filename) });
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
}

async function expectNoHorizontalOverflow(page: Page) {
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
}

test.beforeAll(() => {
  fs.mkdirSync(OUT_DIR, { recursive: true });
});

test("Chat opens to Quixote and Agents shows only a centered notice", async ({ page }) => {
  const errors: string[] = [];
  page.on("pageerror", error => errors.push(error.message));
  const mocks = await installApiMocks(page);
  await page.goto("/");
  await expect(page.getByRole("tab", { name: "Chat" })).toHaveAttribute("aria-selected", "true");
  await expect(page.getByLabel("Message Quixote")).toBeVisible();
  await expect(page.locator("body")).not.toContainText(/Lead|Coder|Reviewer|Direct Chat/);
  await expect(page.getByRole("tab", { name: "Room" })).toHaveCount(0);
  await expect(page.locator(".bubble.user")).toHaveCount(2);
  await expect(page.locator(".bubble.agent")).toHaveCount(2);
  await waitForFonts(page);
  for (const width of [1440, 900]) {
    await page.setViewportSize({ width, height: 900 });
    await page.getByRole("tab", { name: "Chat" }).click();
    await page.waitForTimeout(300);
    await capture(page, `chat-${width}.png`);
    await page.getByRole("tab", { name: "Agents" }).click();
    await expect(page.getByRole("main")).toHaveText("Multi-agent group chats are currently a work in progress.");
    await expect(page.getByRole("main").locator("button,input,textarea")).toHaveCount(0);
    await page.waitForTimeout(300);
    const offset = await page.locator(".room-placeholder").evaluate(element => {
      const text = element.getBoundingClientRect();
      const pane = element.parentElement!.getBoundingClientRect();
      return Math.hypot(text.left + text.width / 2 - pane.left - pane.width / 2,
        text.top + text.height / 2 - pane.top - pane.height / 2);
    });
    expect(offset).toBeLessThan(1);
    await capture(page, `agents-${width}.png`);
  }
  await page.getByRole("tab", { name: "MCP Manager" }).click();
  await expect(page.locator(".mcp-card")).toHaveCount(3);
  await expect(page.getByRole("main")).not.toContainText(/agent-coder|Reviewer|Coder/);
  await page.getByTestId("theme-toggle").click();
  await page.reload();
  await expect(page.locator("html")).toHaveAttribute("data-theme", "dark");
  await expect(page.getByLabel("Message Quixote")).toBeVisible();
  await page.waitForTimeout(300);
  await capture(page, "chat-dark.png");
  mocks.setState(MOCK_ACTIVE_STATE);
  await page.reload();
  await expect(page.getByLabel("Quixote is working")).toHaveAttribute("aria-live", "polite");
  expect(errors).toEqual([]);
});

test("keyboard and pointer send only to the assistant even with workers present", async ({ page }) => {
  const mocks = await installApiMocks(page);
  mocks.setState({ ...MOCK_STATE, agents: [...MOCK_STATE.agents].reverse() });
  await page.goto("/");
  const input = page.getByLabel("Message Quixote");
  await input.fill("first");
  const height = await input.evaluate(el => el.clientHeight);
  await input.press("Shift+Enter");
  await input.pressSequentially("second");
  await expect.poll(() => input.evaluate(el => el.clientHeight)).toBeGreaterThan(height);
  await input.press("Enter");
  await expect(input).toHaveValue("");
  await input.fill("next");
  await page.getByRole("button", { name: "Send", exact: true }).click();
  await expect(input).toHaveValue("");
  expect(mocks.directSendRequests).toEqual([
    { agentId: "agent-quixote", text: "first\nsecond" },
    { agentId: "agent-quixote", text: "next" },
  ]);
  expect(mocks.roomSendRequests).toHaveLength(0);
});

test("never falls back to an existing worker called Quixote", async ({ page }) => {
  const mocks = await installApiMocks(page);
  mocks.setState({ ...MOCK_STATE, agents: [{ ...MOCK_STATE.agents[1], name: "Quixote" }] });
  await page.goto("/");
  await expect(page.getByText("Quixote is unavailable.")).toBeVisible();
  await expect(page.getByRole("textbox")).toHaveCount(0);
  expect(mocks.directSendRequests).toHaveLength(0);
});

test("MCP edits preserve hidden assignments and show only Quixote", async ({ page }) => {
  await installApiMocks(page);
  await page.goto("/");
  await page.getByRole("tab", { name: "MCP Manager" }).click();
  await page.getByRole("button", { name: "Edit", exact: true }).first().click();
  const assigned = page.getByRole("checkbox", { name: "Assign to Quixote" });
  await expect(assigned).toBeChecked();
  await assigned.uncheck();
  const update = page.waitForRequest(request => request.method() === "PUT");
  await page.getByRole("button", { name: "Save", exact: true }).click();
  expect((await update).postDataJSON().agentIds).toEqual(["agent-coder"]);
});

test("restricts MCP logo schemes and retries after a URL change", async ({ page }) => {
  await installApiMocks(page);
  await page.route("https://logos.example/**", async (route) => {
    if (route.request().url().endsWith("/broken.svg")) {
      await route.abort("failed");
      return;
    }
    await route.fulfill({
      contentType: "image/svg+xml",
      body: "<svg xmlns=\"http://www.w3.org/2000/svg\"><path d=\"M0 0h1v1H0z\"/></svg>",
    });
  });

  await page.goto("/");
  await page.getByRole("tab", { name: "MCP Manager" }).click();
  await page.getByRole("button", { name: "+ Add server" }).click();
  const logoInput = page.getByLabel("Logo URL");

  await logoInput.fill("javascript:alert(1)");
  await expect(page.locator(".mcp-editor-logo img")).toHaveCount(0);

  await logoInput.fill("https://logos.example/broken.svg");
  await expect(page.locator(".mcp-editor-logo img")).toHaveCount(0);

  await logoInput.fill("https://logos.example/good.svg");
  await expect(page.locator(".mcp-editor-logo img")).toHaveAttribute(
    "src",
    "https://logos.example/good.svg",
  );
});

test("enables MCP Manager from McpManagement alone without a Test control", async ({ page }) => {
  const mocks = await installApiMocks(page);
  mocks.setState({
    ...MOCK_STATE,
    capabilityNames: ["McpManagement"],
  });
  await page.goto("/");

  await page.getByRole("tab", { name: "MCP Manager" }).click();
  await expect(page.locator(".mcp-card")).toHaveCount(3);
  await expect(page.getByRole("button", { name: "+ Add server" })).toBeEnabled();
  await expect(page.locator(".mcp-card").getByRole("button", { name: "Test" })).toHaveCount(0);
});

test("coalesces live events and ignores stale state responses", async ({ page }) => {
  await page.addInitScript(() => {
    class FakeEventSource {
      onopen: (() => void) | null = null;
      onmessage: ((event: MessageEvent) => void) | null = null;
      onerror: (() => void) | null = null;

      constructor(public readonly url: string) {
        (window as unknown as { quixoteEventSource: FakeEventSource }).quixoteEventSource = this;
        window.setTimeout(() => this.onopen?.(), 0);
      }

      close() {}
    }
    window.EventSource = FakeEventSource as unknown as typeof EventSource;
  });

  let requests = 0;
  let phase: "normal" | "stale" | "fresh" = "normal";
  await page.route("**/api/state", async (route) => {
    requests += 1;
    const responsePhase = phase;
    const response = {
      ...MOCK_STATE,
      messages: MOCK_STATE.messages.map(message => ({
        ...message, text: responsePhase === "stale" ? "Stale" : responsePhase === "fresh" ? "Fresh" : "Initial",
      })),
    };
    if (responsePhase === "stale") await new Promise((resolve) => setTimeout(resolve, 200));
    await route.fulfill({ json: response });
  });
  await page.goto("/");
  await expect.poll(() => requests).toBeGreaterThan(0);
  await expect(page.locator(".bubble.user .bubble-text").first()).toHaveText("Initial");
  await expect.poll(() => page.evaluate(() =>
    Boolean((window as unknown as { quixoteEventSource?: unknown }).quixoteEventSource),
  )).toBe(true);
  const initialRequests = requests;

  const emit = () => page.evaluate(() => {
    const source = (window as unknown as {
      quixoteEventSource: { onmessage: ((event: MessageEvent) => void) | null };
    }).quixoteEventSource;
    source.onmessage?.(new MessageEvent("message"));
  });

  await emit();
  await emit();
  await emit();
  await expect.poll(() => requests).toBe(initialRequests + 1);

  phase = "stale";
  await emit();
  await expect.poll(() => requests).toBe(initialRequests + 2);
  phase = "fresh";
  await emit();
  await expect.poll(() => requests).toBe(initialRequests + 3);
  await expect(page.locator(".bubble.user .bubble-text").first()).toHaveText("Fresh");
  await page.waitForTimeout(250);
  await expect(page.locator(".bubble.user .bubble-text").first()).toHaveText("Fresh");
});

test("shows readable API failures for non-JSON and empty responses", async ({ page }) => {
  let empty = false;
  await page.route("**/api/state", (route) => route.fulfill({
    status: 502,
    headers: { "Content-Type": empty ? "application/json" : "text/plain" },
    body: empty ? "" : "AgentEngine proxy timed out.",
  }));

  await page.goto("/");
  await expect(page.getByTestId("global-error")).toHaveText(/AgentEngine proxy timed out/);

  empty = true;
  await page.reload();
  await expect(page.getByTestId("global-error")).toHaveText(/Request failed \(502/);
});
