import type { Page } from "@playwright/test";
import { keepStreamOpen } from "./open-stream";

type Setup = { state: string; percent: number; error?: string | null; url?: string | null; external?: boolean };

const LINKS: Record<string, string> = {
  claude: "https://claude.ai/oauth/authorize?demo",
  codex: "https://auth.openai.com/oauth/authorize?demo",
  antigravity: "https://accounts.google.com/o/oauth2/auth?demo",
};

/** A scripted host with nothing downloaded: downloads and sign-ins move on only when the test says so. */
export async function providerHost(page: Page) {
  const host = {
    setup: Object.fromEntries(Object.keys(LINKS).map((id) => [id, { state: "missing", percent: 0 } as Setup])),
    calls: [] as string[],
    codes: [] as string[],
    prompts: [] as { text: string; providerId: string }[],
    links: () => LINKS,
  };
  await keepStreamOpen(page);
  await page.addInitScript(() => {
    const opened: string[] = [];
    Object.assign(window, { opened, open: (url: string) => void opened.push(url) });
  });
  await page.route("**/api/**", async (route) => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    const provider = path.match(/^\/api\/providers\/([^/]+)(?:\/(\w+))?$/);
    if (provider) {
      const [, id, action] = provider;
      if (action) host.calls.push(`${id} ${action}`);
      if (action === "install") host.setup[id] = { state: "installing", percent: 40 };
      if (action === "signin") host.setup[id] = { state: "signingIn", percent: 0, url: LINKS[id] };
      if (action === "cancel") host.setup[id] = { state: "signedOut", percent: 0 };
      if (action === "code") host.codes.push(request.postDataJSON().code);
      return route.fulfill({ json: host.setup[id] ?? { state: "ready", percent: 0 } });
    }
    if (path === "/api/health") {
      const names = { copilot: "GitHub Copilot", gemini: "Gemini CLI", antigravity: "Gemini", claude: "Claude Code", codex: "Codex" };
      return route.fulfill({ json: { status: "ok", defaultCwd: "/home/sam/notes", providers: Object.entries(names).map(([id, displayName]) => ({ id, displayName, supportsConfigOptions: true })) } });
    }
    if (path === "/api/session/prompt") {
      host.prompts.push(request.postDataJSON());
      return route.fulfill({ json: {} });
    }
    if (path === "/api/session") return route.fulfill({ json: { sessionId: null, state: "Offline", providerId: null, messages: [], pendingPermissions: [] } });
    if (path === "/api/threads") return route.fulfill({ json: { threads: [{ id: "a", title: "New chat", preview: "", updatedAt: "2026-12-30T10:00:00Z", messageCount: 0, status: "idle", pending: null, tail: [] }], defaultThreadId: "a", maxRunning: 4 } });
    return route.fulfill({ json: [] });
  });
  return host;
}
