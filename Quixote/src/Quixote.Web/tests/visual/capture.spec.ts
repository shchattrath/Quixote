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
      role: "lead",
      runtimeState: "Running",
      provider: null,
      model: null,
      workingDirectory: "C:\\Projects\\Quixote",
      detail: null,
      framing: {
        systemPrompt: "Lead coordinator focused on architecture, PR hygiene, and clear team communication.",
        role: "lead",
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
    delivery.id === "delivery-3"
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
      return route.fulfill({
        json: {
          id: "room-message",
          engineId: "groupchait",
          agentId: "room",
          text: request.text,
          createdAt: "2026-04-12T10:30:00Z",
          deliveries: request.agentIds.map((agentId, position) => ({
            id: `room-message::${agentId}`,
            recipientAgentId: agentId,
            status: "Queued",
            position,
          })),
        },
      });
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

test("captures desktop and compact views with no console errors or horizontal overflow", async ({ page }) => {
  const errors: string[] = [];
  page.on("pageerror", (err) => errors.push(err.message));
  page.on("console", (msg) => {
    if (msg.type() === "error") errors.push(msg.text());
  });

  const mocks = await installApiMocks(page);

  // Desktop viewport matching reference renders (1536x1024)
  await page.setViewportSize({ width: 1536, height: 1024 });
  await page.goto("/");
  await expect(page.getByText("Quixote").first()).toBeVisible();
  await waitForFonts(page);
  await page.waitForTimeout(250);
  expect(await page.locator(".nav").evaluate((element) => element.getBoundingClientRect().width)).toBe(240);
  expect(await page.locator("body").evaluate((element) => getComputedStyle(element).backgroundColor)).toBe("rgb(243, 239, 230)");
  await expect(page.locator(".bubble.user")).toHaveCount(3);
  await expect(page.locator(".bubble.agent")).toHaveCount(3);
  await expect(page.locator(".roster-item .pill.status")).toHaveText(["ready", "working", "offline"]);
  expect(await page.locator(".bubble.user").first().evaluate((element) => getComputedStyle(element).backgroundColor)).toBe("rgb(217, 221, 210)");
  expect(await page.locator(".bubble.agent").first().evaluate((element) => getComputedStyle(element).backgroundColor)).toBe("rgb(248, 245, 238)");
  expect(await page.locator(".bubble.agent").first().evaluate((element) => element.getBoundingClientRect().width)).toBeLessThanOrEqual(820);

  // 03-room.png
  await capture(page, "03-room.png");
  await page.getByRole("button", { name: /Shared Notes/ }).click();
  await expect(page.locator(".notes")).toBeVisible();
  await page.getByRole("button", { name: /Shared Notes/ }).click();
  await expect(page.locator(".global-error")).toHaveCount(0);
  await page.locator(".composer textarea").fill("Send one room broadcast.");
  await page.locator(".composer").getByRole("button", { name: "Send" }).click();
  await expect.poll(() => mocks.roomSendRequests.length).toBe(1);
  expect(mocks.roomSendRequests[0]).toEqual({
    agentIds: ["agent-coder", "agent-reviewer"],
    text: "Send one room broadcast.",
  });

  // 01-conversation.png (Direct chat with Coder)
  await page.locator(".direct .nav-item").first().click();
  await page.waitForTimeout(150);
  await expect(page.locator(".bubble.user")).toHaveCount(1);
  await expect(page.locator(".bubble.agent")).toHaveCount(1);
  await expect(page.locator(".typing-indicator")).toHaveCount(0);
  const viewWidth = await page.locator(".view").evaluate((element) => element.getBoundingClientRect().width);
  const chatWidth = await page.locator(".agent-chat").evaluate((element) => element.getBoundingClientRect().width);
  expect(chatWidth).toBe(viewWidth);
  await capture(page, "01-conversation.png");

  await page.setViewportSize({ width: 900, height: 1200 });
  const compactViewWidth = await page.locator(".view").evaluate((element) => element.getBoundingClientRect().width);
  const compactChatWidth = await page.locator(".agent-chat").evaluate((element) => element.getBoundingClientRect().width);
  expect(compactChatWidth).toBe(compactViewWidth);
  await page.setViewportSize({ width: 1536, height: 1024 });

  // 09-animations-active.png: real in-progress delivery drives the indicator.
  mocks.setState(MOCK_ACTIVE_STATE);
  await page.reload();
  await page.locator(".direct .nav-item").first().click();
  await expect(page.locator(".typing-indicator")).toBeVisible();
  await expect(page.locator(".typing-indicator")).toContainText("Coder is working");
  await page.waitForTimeout(300);
  const motionBox = await page.locator(".typing-indicator").boundingBox();
  await capture(page, "09-animations-active.png");

  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.waitForTimeout(50);
  expect(await page.locator(".typing-dots i").first().evaluate((element) => getComputedStyle(element).animationName)).toBe("none");
  expect(await page.locator(".btn").first().evaluate((element) => getComputedStyle(element).transitionDuration)).toBe("0s");
  const reducedMotionBox = await page.locator(".typing-indicator").boundingBox();
  expect(reducedMotionBox?.width).toBe(motionBox?.width);
  expect(reducedMotionBox?.height).toBe(motionBox?.height);
  await page.emulateMedia({ reducedMotion: "no-preference" });

  mocks.setState(MOCK_STATE);
  await page.reload();

  // 02-agents.png
  await page.getByRole("tab", { name: "Agents" }).click();
  await page.waitForTimeout(150);
  await expect(page.locator(".agents-roster")).toBeVisible();
  await expect(page.locator(".agent-profile-card")).toBeVisible();
  await expect(page.locator(".agent-list-item")).toHaveCount(3);
  await expect(page.getByTestId("lead-framing-editor")).toBeVisible();
  await expect(page.getByTestId("agent-framing-editor")).toHaveCount(0);
  await expect(page.locator(".view-col")).not.toContainText(/\bengine\b/i);
  expect(await page.locator(".agent-list-item.active").count()).toBe(1);
  await capture(page, "02-agents.png");

  // Scrollbar proof in light theme with visible vertical overflow.
  await page.setViewportSize({ width: 1280, height: 720 });
  const lightScroller = page.locator(".agents-workspace");
  await expect(lightScroller).toBeVisible();
  expect(await lightScroller.evaluate((element) => element.scrollHeight > element.clientHeight)).toBe(true);
  expect(await lightScroller.evaluate((element) => getComputedStyle(element).scrollbarWidth)).toBe("thin");
  await lightScroller.evaluate((element) => { element.scrollTop = 160; });
  await capture(page, "13-scrollbar-light.png");
  await page.setViewportSize({ width: 1536, height: 1024 });

  // 04-mcp.png
  await page.getByRole("tab", { name: "MCP Manager" }).click();
  await page.waitForTimeout(200);
  await expect(page.locator(".mcp-card")).toHaveCount(3);
  await expect(page.locator(".mcp-card .pill.status")).toHaveText(["configured", "configured", "disabled"]);
  await expect(page.locator(".mcp-card").getByRole("button", { name: "Test" })).toHaveCount(0);
  await page.getByRole("button", { name: "+ Add server" }).click();
  await expect(page.locator(".mcp-editor")).toBeVisible();
  await page.getByRole("button", { name: "Close form" }).click();
  await capture(page, "04-mcp.png");

  await expect(page.getByRole("tab", { name: "Health" })).toHaveCount(0);
  await expect(page.locator(".engine-control")).toContainText("Connected");
  await expect(page.locator(".view-col")).not.toContainText(/\bengine\b/i);

  // Compact viewport matching the reference render ratio (1024x1536)
  await page.setViewportSize({ width: 1024, height: 1536 });

  await page.getByRole("tab", { name: "Room" }).click();
  await page.waitForTimeout(150);
  await expect(page.locator(".room")).toBeVisible();
  await capture(page, "03-compact-room.png");

  await page.getByRole("tab", { name: "Agents" }).click();
  await page.waitForTimeout(150);
  await expect(page.locator(".agents-roster")).toBeVisible();
  await expect(page.locator(".agent-profile-card")).toBeVisible();
  await capture(page, "06-compact-agents.png");

  await page.getByRole("tab", { name: "MCP Manager" }).click();
  await page.waitForTimeout(150);
  await expect(page.locator(".mcp-card")).toHaveCount(3);
  await capture(page, "07-compact-mcp.png");

  // Narrow desktop sweep for the primary views.
  await page.setViewportSize({ width: 900, height: 1200 });
  for (const name of ["Room", "Agents", "MCP Manager"]) {
    await page.getByRole("tab", { name, exact: true }).click();
    await page.waitForTimeout(100);
    await expectNoHorizontalOverflow(page);
  }

  // Dark brown theme: toggle persistence across reload + desktop screenshots
  await page.setViewportSize({ width: 1536, height: 1024 });
  await page.getByRole("tab", { name: "Room", exact: true }).click();
  await page.getByRole("button", { name: "Switch to dark theme" }).click();
  await page.waitForTimeout(150);
  expect(await page.evaluate(() => document.documentElement.dataset.theme)).toBe("dark");
  expect(await page.locator("body").evaluate((element) => getComputedStyle(element).backgroundColor)).toBe("rgb(28, 23, 20)");
  expect(await page.locator(".bubble.agent").first().evaluate((element) => getComputedStyle(element).backgroundColor)).toBe("rgb(37, 31, 27)");
  await capture(page, "12-dark-room.png");

  // Reload to verify theme persistence from localStorage without reverting to light
  await page.reload();
  await waitForFonts(page);
  await page.waitForTimeout(150);
  expect(await page.evaluate(() => document.documentElement.dataset.theme)).toBe("dark");
  expect(await page.locator("body").evaluate((element) => getComputedStyle(element).backgroundColor)).toBe("rgb(28, 23, 20)");

  await page.locator(".direct .nav-item").first().click();
  await page.waitForTimeout(150);
  await capture(page, "10-dark-conversation.png");

  await page.getByRole("tab", { name: "Agents", exact: true }).click();
  await page.waitForTimeout(150);
  await capture(page, "11-dark-agents.png");

  await page.setViewportSize({ width: 1280, height: 720 });
  const darkScroller = page.locator(".agents-workspace");
  expect(await darkScroller.evaluate((element) => element.scrollHeight > element.clientHeight)).toBe(true);
  await darkScroller.evaluate((element) => { element.scrollTop = 160; });
  await capture(page, "14-scrollbar-dark.png");

  // Verify prefers-color-scheme: dark activates dark theme when no stored preference exists
  await page.evaluate(() => {
    localStorage.removeItem("quixote-theme");
    delete document.documentElement.dataset.theme;
  });
  await page.emulateMedia({ colorScheme: "dark" });
  await page.reload();
  await page.waitForTimeout(150);
  expect(await page.evaluate(() => document.documentElement.dataset.theme)).toBe("dark");
  expect(await page.locator("body").evaluate((element) => getComputedStyle(element).backgroundColor)).toBe("rgb(28, 23, 20)");
  await page.emulateMedia({ colorScheme: "light" });

  expect(errors).toEqual([]);
});

test("exposes the semantic UI contract through roles, test IDs, and keyboard behavior", async ({ page }) => {
  const errors: string[] = [];
  page.on("pageerror", (error) => errors.push(error.message));
  page.on("console", (message) => {
    if (message.type() === "error") errors.push(message.text());
  });

  const mocks = await installApiMocks(page);
  await page.setViewportSize({ width: 1536, height: 1024 });
  await page.goto("/");
  await waitForFonts(page);

  await expect(page.getByRole("navigation", { name: "Primary" })).toBeVisible();
  await expect(page.getByRole("main")).toBeVisible();
  await expect(page.getByRole("button", { name: "Open chat with Coder, Starting" })).toBeVisible();
  await expect(page.getByTestId("agent-row:agent-quixote")).toHaveCount(0);
  await expect(page.getByTestId("agent-status:agent-coder")).toHaveAttribute("aria-label", "Coder: Starting");
  await expect(page.getByTestId("engine-status")).toHaveAttribute("data-state", "available");

  const composer = page.getByTestId("room-composer");
  const input = page.getByRole("textbox", { name: "Room message" });
  await expect(composer).toBeVisible();
  await expect(page.getByRole("combobox", { name: "Send to" })).toHaveCount(0);
  await expect(page.getByTestId("room-send")).toBeVisible();
  const initialHeight = await input.evaluate((element) => element.getBoundingClientRect().height);
  expect(initialHeight).toBe(40);
  const sendHeight = await page.getByTestId("room-send").evaluate((element) => element.getBoundingClientRect().height);
  expect(sendHeight).toBe(initialHeight);

  await input.focus();
  await input.press("k");
  await input.press("Shift+Enter");
  await input.type("keyboard path");
  await expect(input).toHaveValue("k\nkeyboard path");
  await expect.poll(async () =>
    input.evaluate((element) => element.getBoundingClientRect().height),
  ).toBeGreaterThan(initialHeight);
  await input.press("Enter");
  await expect.poll(() => mocks.roomSendRequests.length).toBe(1);
  await expect(input).toHaveValue("");

  await input.fill("Hello @");
  await expect(page.getByRole("listbox", { name: "Agent mentions" })).toBeVisible();
  await expect(page.getByRole("option")).toHaveCount(2);
  await input.press("Enter");
  await expect(input).toHaveValue("Hello @Coder ");
  await expect(page.getByRole("listbox", { name: "Agent mentions" })).toHaveCount(0);
  await input.fill("Review with @re");
  await expect(page.getByRole("option", { name: /Reviewer/ })).toBeVisible();
  await input.press("Escape");
  await expect(page.getByRole("listbox", { name: "Agent mentions" })).toHaveCount(0);

  await page.getByRole("button", { name: "Open chat with Coder, Starting" }).click();
  await expect(page.getByTestId("agent-chat:agent-coder")).toBeVisible();
  await expect(page.getByTestId("typing-indicator:agent-coder")).toHaveCount(0);
  await expect(page.getByTestId("global-error")).toHaveCount(0);
  await expect(page.locator(".view-col")).not.toContainText(/\bengine\b/i);

  const mainSnapshot = await page.getByRole("main").ariaSnapshot();
  fs.writeFileSync(path.join(OUT_DIR, "ui-contract-accessibility.txt"), mainSnapshot);

  mocks.setState(MOCK_ACTIVE_STATE);
  await page.reload();
  await page.getByRole("button", { name: "Open chat with Coder, Starting" }).click();
  await expect(page.getByTestId("typing-indicator:agent-coder")).toBeVisible();
  await expect(page.getByLabel("Coder is working")).toHaveAttribute("aria-live", "polite");

  const theme = page.getByTestId("theme-toggle");
  const wasDark = await theme.getAttribute("aria-pressed") === "true";
  await theme.focus();
  await theme.press("Enter");
  await expect(theme).toHaveAttribute("aria-pressed", wasDark ? "false" : "true");

  expect(errors).toEqual([]);
});

test("selects one agent editor and keeps the selector available at compact widths", async ({ page }) => {
  const mocks = await installApiMocks(page);
  await page.setViewportSize({ width: 1536, height: 1024 });
  await page.goto("/");
  await page.getByRole("tab", { name: "Agents" }).click();

  const lead = page.locator(".agent-list-item").filter({ hasText: "Quixote" });
  const coder = page.locator(".agent-list-item").filter({ hasText: "Coder" });
  await expect(lead).toHaveAttribute("class", /active/);
  await expect(page.getByTestId("lead-framing-editor")).toHaveCount(1);
  await expect(page.getByTestId("agent-framing-editor")).toHaveCount(0);

  await coder.focus();
  await coder.press("Enter");
  await expect(coder).toHaveAttribute("class", /active/);
  await expect(page.getByTestId("lead-framing-editor")).toHaveCount(0);
  await expect(page.getByTestId("agent-framing-editor")).toHaveCount(1);
  await expect(page.locator(".agent-profile-card")).toContainText("Coder");

  await page.getByRole("button", { name: "+ New" }).click();
  await expect(page.getByTestId("lead-framing-editor")).toHaveCount(0);
  await expect(page.getByTestId("agent-framing-editor")).toHaveCount(1);
  await expect(page.locator(".agent-profile-card h2")).toHaveText("Create agent");

  await lead.click();
  await expect(page.getByTestId("lead-framing-editor")).toHaveCount(1);
  await expect(page.getByTestId("agent-framing-editor")).toHaveCount(0);

  mocks.setState({
    ...MOCK_STATE,
    agents: [],
  });
  await page.reload();
  await page.getByRole("tab", { name: "Agents" }).click();
  await expect(lead).toBeVisible();
  await expect(page.locator(".agent-list-empty")).toContainText("No worker agents yet");
  await expect(page.getByTestId("lead-framing-editor")).toHaveCount(1);

  await page.setViewportSize({ width: 700, height: 1100 });
  await expect(page.locator(".agents-roster")).toBeVisible();
  await expect(lead).toBeVisible();
  await expect(page.getByTestId("lead-framing-editor")).toBeVisible();
  await expectNoHorizontalOverflow(page);
});

test("clears failed validation and submits agent creation once", async ({ page }) => {
  let currentState = MOCK_STATE;
  let createRequests = 0;
  let hasCreated = false;
  let staleStateReturned = false;
  await page.route("**/api/state", (route) => {
    if (hasCreated && !staleStateReturned) {
      staleStateReturned = true;
      return route.fulfill({ json: MOCK_STATE });
    }
    return route.fulfill({ json: currentState });
  });
  await page.route("**/api/agents", async (route) => {
    createRequests += 1;
    const request = route.request().postDataJSON() as { name: string };
    if (request.name === "bad/name") {
      await route.fulfill({ status: 400, json: "Use letters, numbers, spaces, hyphens, or underscores." });
      return;
    }
    await new Promise((resolve) => setTimeout(resolve, 100));
    const created = {
      ...MOCK_STATE.agents[1],
      id: "agent-writer",
      name: request.name,
      detail: "New agent",
      workingDirectory: null,
    };
    currentState = {
      ...currentState,
      agents: [...currentState.agents, created],
    };
    hasCreated = true;
    await route.fulfill({
      json: {
        id: created.id,
        name: created.name,
        runtimeState: "Stopped",
        workingDirectory: null,
        provider: null,
        model: null,
        role: "worker",
        detail: created.detail,
      },
    });
  });

  await page.goto("/");
  await page.getByRole("tab", { name: "Agents" }).click();
  await page.getByRole("button", { name: "+ New" }).click();
  const name = page.getByLabel("Name");
  await name.fill("bad/name");
  await page.getByRole("button", { name: "Create agent" }).click();
  await expect(page.locator(".agent-lifecycle-error")).toContainText("Use letters");
  await expect(name).toHaveAttribute("aria-invalid", "true");

  await name.fill("Writer");
  await expect(page.locator(".agent-lifecycle-error")).toHaveCount(0);
  await expect(page.getByTestId("global-error")).toHaveCount(0);
  await page.getByRole("button", { name: "Create agent" }).dblclick();

  await expect.poll(() => createRequests).toBe(2);
  await expect(page.locator(".agent-profile-card h2")).toHaveText("Writer");
  await expect(page.locator(".agent-list-item.active")).toContainText("Writer");
  await expect(page.getByTestId("global-error")).toHaveCount(0);
  await expect(page.locator(".agent-lifecycle-error")).toHaveCount(0);
});

test("reconciles a lost create response without hiding a real conflict", async ({ page }) => {
  let currentState = MOCK_STATE;
  await page.route("**/api/state", (route) => route.fulfill({ json: currentState }));
  await page.route("**/api/agents", async (route) => {
    const request = route.request().postDataJSON() as { name: string };
    if (request.name === "Quixote") {
      await route.fulfill({ status: 409, json: "An agent named Quixote already exists." });
      return;
    }
    const created = {
      ...MOCK_STATE.agents[1],
      id: "agent-recovered",
      name: request.name,
      detail: "Created during a lost response",
      workingDirectory: null,
    };
    currentState = {
      ...currentState,
      agents: [...currentState.agents, created],
    };
    await route.fulfill({ status: 502, json: "Response interrupted after creation." });
  });

  await page.goto("/");
  await page.getByRole("tab", { name: "Agents" }).click();
  await page.getByRole("button", { name: "+ New" }).click();

  await page.getByLabel("Name").fill("Recovered");
  await page.getByRole("button", { name: "Create agent" }).click();
  await expect(page.locator(".agent-profile-card h2")).toHaveText("Recovered");
  await expect(page.locator(".agent-list-item.active")).toContainText("Recovered");
  await expect(page.getByTestId("global-error")).toHaveCount(0);

  await page.getByRole("button", { name: "+ New" }).click();
  await page.getByLabel("Name").fill("Quixote");
  await page.getByRole("button", { name: "Create agent" }).click();
  await expect(page.locator(".agent-lifecycle-error")).toContainText("already exists");
  await expect(page.locator(".agent-profile-card h2")).toHaveText("Create agent");
  await expect(page.locator(".agent-list-item.active")).toHaveCount(0);
});

test("keeps send available for stopped and starting agents while Quixote is connected", async ({ page }) => {
  const mocks = await installApiMocks(page);
  mocks.setState({
    ...MOCK_STATE,
    agents: MOCK_STATE.agents.map((agent) => agent.id === "agent-reviewer"
      ? { ...agent, runtimeState: "Sleeping" }
      : agent),
  });

  await page.goto("/");
  await expect(page.locator('[data-testid="agent-row:agent-quixote"]')).toHaveCount(0);
  await page.locator('[data-testid="agent-row:agent-reviewer"]').click();
  const directInput = page.getByRole("textbox", { name: "Message Reviewer" });
  await directInput.fill("Wake and handle this.");
  await expect(page.locator(".agent-chat .composer").getByRole("button", { name: "Send" })).toBeEnabled();
  await page.locator(".agent-chat .composer").getByRole("button", { name: "Send" }).click();
  await expect.poll(() => mocks.directSendRequests.length).toBe(1);
  expect(mocks.directSendRequests[0]).toEqual({
    agentId: "agent-reviewer",
    text: "Wake and handle this.",
  });

  await page.getByRole("tab", { name: "Room", exact: true }).click();
  await page.getByRole("textbox", { name: "Room message" }).fill("Ping @");
  await expect(page.getByRole("listbox", { name: "Agent mentions" })).toBeVisible();
  await expect(page.getByRole("option", { name: /Quixote/ })).toHaveCount(0);
  await expect(page.getByRole("option", { name: /Coder/ })).toBeVisible();
  await expect(page.getByRole("option", { name: /Reviewer/ })).toBeVisible();
  await page.getByRole("textbox", { name: "Room message" }).press("Escape");
  await page.getByRole("textbox", { name: "Room message" }).fill("Broadcast to every known agent.");
  await expect(page.getByTestId("room-send")).toBeEnabled();
  await page.getByTestId("room-send").click();
  await expect.poll(() => mocks.roomSendRequests.length).toBe(1);
  expect(mocks.roomSendRequests[0].agentIds).toEqual([
    "agent-coder",
    "agent-reviewer",
  ]);

  mocks.setState({
    ...MOCK_STATE,
    isAvailable: false,
    error: "Reconnecting",
  });
  await page.reload();
  await page.getByRole("textbox", { name: "Room message" }).fill("Wait for Quixote.");
  await expect(page.getByTestId("room-send")).toBeDisabled();
  await page.locator('[data-testid="agent-row:agent-reviewer"]').click();
  await page.getByRole("textbox", { name: "Message Reviewer" }).fill("Wait for Quixote.");
  await expect(page.locator(".agent-chat .composer").getByRole("button", { name: "Send" })).toBeDisabled();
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
      lead: {
        ...MOCK_STATE.lead,
        role: responsePhase === "stale" ? "Stale" : responsePhase === "fresh" ? "Fresh" : "Lead",
      },
    };
    if (responsePhase === "stale") await new Promise((resolve) => setTimeout(resolve, 200));
    await route.fulfill({ json: response });
  });
  await page.goto("/");
  await expect.poll(() => requests).toBeGreaterThan(0);
  await expect(page.locator(".brand-sub")).toHaveText("Lead");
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
  await expect(page.locator(".brand-sub")).toHaveText("Fresh");
  await page.waitForTimeout(250);
  await expect(page.locator(".brand-sub")).toHaveText("Fresh");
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
