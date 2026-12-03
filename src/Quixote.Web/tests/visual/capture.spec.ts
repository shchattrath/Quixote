import { expect, test, type Locator, type Page } from "@playwright/test";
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
      detail: "Architecture and coordination",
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
    delivery.id === "delivery-2"
      ? { ...delivery, status: "Running", answer: null }
      : delivery),
};

const MOCK_OPENBOT_STATE = {
  ...MOCK_STATE,
  engineId: "openbot",
  capabilityNames: ["PromptOverrides", "Marketplace", "LiveEvents"],
  groupChAItBaseUrl: MOCK_STATE.groupChAItBaseUrl,
  agents: MOCK_STATE.agents.map((agent) => ({ ...agent, runtimeState: undefined })),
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

const MOCK_MARKETPLACE_CATALOG = {
  items: [
    {
      listingId: "mp-postgres",
      name: "PostgreSQL",
      description: "Read-only schema inspection and parameterized SQL queries.",
      transport: "stdio",
      requiredFields: [],
      installedServerId: null,
    },
    {
      listingId: "mp-linear",
      name: "Linear",
      description: "Track project issues, cycles, and triage queues.",
      transport: "http",
      requiredFields: ["url"],
      installedServerId: null,
    },
  ],
  nextCursor: null,
};

const MOCK_MARKETPLACE_SERVERS = {
  items: [
    {
      id: "ob-github",
      name: "GitHub",
      enabled: true,
      transport: "http",
      endpoint: "https://api.githubcopilot.com/mcp/",
    },
  ],
};

async function installApiMocks(page: Page) {
  let currentState: typeof MOCK_STATE = MOCK_STATE;
  await page.route("**/api/**", async (route) => {
    const url = new URL(route.request().url());
    const pathname = url.pathname;
    if (pathname === "/api/state") {
      return route.fulfill({ json: currentState });
    }
    if (pathname === "/api/engine") {
      currentState = route.request().postDataJSON()?.engineId === "openbot"
        ? MOCK_OPENBOT_STATE
        : MOCK_STATE;
      return route.fulfill({ json: currentState });
    }
    if (pathname === "/api/mcp/servers") {
      return route.fulfill({ json: { items: MOCK_MCP_SERVERS } });
    }
    if (pathname === "/api/marketplace/catalog") {
      return route.fulfill({ json: MOCK_MARKETPLACE_CATALOG });
    }
    if (pathname === "/api/marketplace/servers") {
      return route.fulfill({ json: MOCK_MARKETPLACE_SERVERS });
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

  // 01-conversation.png (Direct chat with Quixote)
  await page.locator(".direct .nav-item").first().click();
  await page.waitForTimeout(150);
  await expect(page.locator(".bubble.user")).toHaveCount(2);
  await expect(page.locator(".bubble.agent")).toHaveCount(2);
  await expect(page.locator(".typing-indicator")).toHaveCount(0);
  await capture(page, "01-conversation.png");

  // 09-animations-active.png: real in-progress delivery drives the indicator.
  mocks.setState(MOCK_ACTIVE_STATE);
  await page.reload();
  await page.locator(".direct .nav-item").first().click();
  await expect(page.locator(".typing-indicator")).toBeVisible();
  await expect(page.locator(".typing-indicator")).toContainText("Quixote is working");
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
  await expect(page.locator(".agent-list-item .pill.status")).toHaveText(["ready", "working", "offline"]);
  await expect(page.locator(".agent-metadata")).toContainText("Managed by active engine");
  expect(await page.locator(".agent-list-item.active").count()).toBe(1);
  await capture(page, "02-agents.png");

  // 04-mcp.png
  await page.getByRole("tab", { name: "MCP Manager" }).click();
  await page.waitForTimeout(200);
  await expect(page.locator(".mcp-card")).toHaveCount(3);
  await expect(page.locator(".mcp-card .pill.status")).toHaveText(["configured", "configured", "disabled"]);
  await expect(page.locator(".mcp-card").getByRole("button", { name: "Test" })).toHaveCount(0);
  await expect(page.getByRole("tab", { name: "Marketplace" })).toHaveCount(0);
  await page.getByRole("button", { name: "+ Add server" }).click();
  await expect(page.locator(".mcp-editor")).toBeVisible();
  await page.getByRole("button", { name: "Close form" }).click();
  await capture(page, "04-mcp.png");

  // 05-health.png
  await page.getByRole("tab", { name: "Health" }).click();
  await page.waitForTimeout(200);
  await expect(page.locator(".health-summary")).toBeVisible();
  await expect(page.locator(".diagnostics-feed")).toBeVisible();
  await expect(page.locator(".agent-health-row")).toHaveCount(3);
  await expect(page.locator(".health-summary")).toContainText("2 / 3");
  await capture(page, "05-health.png");

  // OpenBot capability gate + truthful OpenBot health counts
  await page.getByLabel("Engine").selectOption("openbot");
  await expect(page.getByText("OpenBot · Connected")).toBeVisible();
  await page.getByRole("tab", { name: "Health" }).click();
  await expect(page.locator(".health-summary")).toContainText("3 / 3");
  await expect(page.locator(".health-stat-grid")).toContainText("MCP servers1");
  await page.getByRole("tab", { name: "MCP Manager" }).click();
  await expect(page.getByRole("tab", { name: "Marketplace" })).toBeVisible();
  await page.getByRole("tab", { name: "Marketplace" }).click();
  await expect(page.getByText("PostgreSQL")).toBeVisible();

  // Compact viewport matching the reference render ratio (1024x1536)
  await page.setViewportSize({ width: 1024, height: 1536 });
  await page.getByLabel("Engine").selectOption("groupchait");
  await expect(page.getByText("GroupChAIt · Connected")).toBeVisible();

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
  await expect(page.getByRole("tab", { name: "Marketplace" })).toHaveCount(0);
  await capture(page, "07-compact-mcp.png");

  await page.getByRole("tab", { name: "Health" }).click();
  await page.waitForTimeout(150);
  await expect(page.locator(".health-summary")).toBeVisible();
  await expect(page.locator(".diagnostics-feed")).toBeVisible();
  await capture(page, "08-compact-health.png");

  // Narrow desktop sweep for the same four views.
  await page.setViewportSize({ width: 900, height: 1200 });
  for (const name of ["Room", "Agents", "MCP Manager", "Health"]) {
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

test("opens fenced HTML as a sandboxed Quixote document preview", async ({ page }) => {
  const documentState = structuredClone(MOCK_STATE);
  documentState.deliveryStates[0].answer = [
    "Here is the review document.",
    "",
    "```html",
    "<!doctype html><html><head><meta charset=\"utf-8\"><title>Quarterly Review</title>",
    "<style>body{margin:0;padding:42px;color:#2d2a25;background:#f3efe6;font-family:Georgia,serif}",
    "h1{margin:0 0 18px;font-size:40px}.stat{font:36px Inter,sans-serif}</style></head>",
    "<body><h1>Quarterly Review</h1><p>Revenue</p><strong class=\"stat\">42%</strong></body></html>",
    "```",
  ].join("\n");
  const mocks = await installApiMocks(page);
  mocks.setState(documentState);

  await page.setViewportSize({ width: 1280, height: 900 });
  await page.goto("/");
  await expect(page.getByText("HTML Document", { exact: true })).toBeVisible();
  await expect(page.getByText("Quarterly Review", { exact: true })).toBeVisible();

  await page.getByRole("button", { name: "Open preview" }).click();
  const dialog = page.getByRole("dialog");
  await expect(dialog).toBeVisible();
  const frame = page.locator(".html-preview-frame");
  await expect(frame).toHaveAttribute("sandbox", "");
  await expect(frameLocatorText(frame, "h1", "Quarterly Review")).toBeVisible();
  await expect(frameLocatorText(frame, ".stat", "42%")).toBeVisible();

  await dialog.getByRole("button", { name: "Source" }).click();
  await expect(dialog.locator(".html-preview-source")).toContainText("<h1>Quarterly Review</h1>");
  await dialog.getByRole("button", { name: "Preview", exact: true }).click();
  await dialog.getByRole("button", { name: "Close HTML preview" }).click();

  await page.getByRole("button", { name: "Switch to dark theme" }).click();
  await page.getByRole("button", { name: "Open preview" }).click();
  await expect(dialog).toBeVisible();
  expect(await dialog.evaluate((element) => getComputedStyle(element).backgroundColor)).toBe("rgb(37, 31, 27)");
  await page.screenshot({ path: path.join(OUT_DIR, "13-html-document-preview.png") });
});

function frameLocatorText(frame: Locator, selector: string, text: string) {
  return frame.contentFrame().locator(selector, { hasText: text });
}
