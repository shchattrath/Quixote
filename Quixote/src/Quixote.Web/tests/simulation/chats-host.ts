import type { Page } from "@playwright/test";
import type { ChatWindow } from "../../src/types";

export interface FakeChat {
  id: string;
  title: string;
  /** [1, text] is the user, [0, text] the assistant: the demo's own notation. [2, id] draws that window here. */
  log: [number, string][];
  status?: "idle" | "working" | "waiting";
  pending?: { requestId: string; title: string; detail: string | null; options: { optionId: string; name: string; kind: string }[] } | null;
}

export const PERMISSION = {
  requestId: "p1",
  title: "Can I run the tests?",
  detail: "npm test",
  options: [
    { optionId: "once", name: "Allow once", kind: "allow_once" },
    { optionId: "all", name: "Allow all", kind: "allow_always" },
    { optionId: "no", name: "Deny", kind: "reject_once" },
  ],
};

/** The chats of the approved demo. */
export const demoChats = (): FakeChat[] => [
  { id: "sales", title: "Sales report", log: [[1, "Summarise this quarter's sales"], [0, "Revenue rose in the north and held steady elsewhere."]] },
  { id: "build", title: "Fix the build", log: [[0, "I found the broken import and fixed it."]] },
  { id: "trip", title: "Trip ideas", log: [[1, "Kraków in spring?"], [0, "Three days fits nicely."]] },
  { id: "meal", title: "Meal plan", log: [[0, "Pierogi on Friday, as requested."]] },
  { id: "budget", title: "Budget", log: [[0, "December is closed."]] },
  { id: "notes", title: "Release notes", log: [[0, "The draft covers five changes."]] },
];

const ROLES = ["assistant", "user", "window"];
const messages = (chat: FakeChat) =>
  chat.log.map(([me, text], i) => ({ id: `${chat.id}-${i}`, role: ROLES[me], text: me === 2 ? "" : text, windowId: me === 2 ? text : undefined, timestamp: "2026-12-30T10:00:00Z" }));

/** A scripted host with several chats: every request is answered from `chats`, and `push` tells the page they changed. */
export async function chatsHost(page: Page, chats = demoChats()) {
  const host = {
    chats,
    windows: [] as ChatWindow[],
    /** What an html window's page contains, and what its own agent is doing, by window id. */
    frames: {} as Record<string, (theme: string) => string>,
    agents: {} as Record<string, object>,
    maxRunning: 4,
    /** The default chat, when it is not the first in the list. */
    defaultId: undefined as string | undefined,
    calls: [] as { method: string; path: string; thread: string | null; body: any }[],
    /** Requests whose path matches wait here until they are let go, so tests need no sleeps. */
    hold: null as RegExp | null,
    held: [] as (() => void)[],
    fail: null as RegExp | null,
    get: (id: string) => host.chats.find((chat) => chat.id === id)!,
    emit: (name: string, data: object) =>
      page.evaluate(([name, data]) => void (window as any).stream.dispatchEvent(new MessageEvent(name, { data })), [name, JSON.stringify(data)] as const),
    push: () => host.emit("chats", list()),
  };
  const summary = (chat: FakeChat) => ({
    id: chat.id, title: chat.title, preview: "", updatedAt: "2026-12-30T10:00:00Z", messageCount: chat.log.length,
    status: chat.pending ? "waiting" : (chat.status ?? "idle"), pending: chat.pending ?? null,
    tail: messages(chat).map(({ id, role, text }) => ({ id, role, text })).slice(-3),
  });
  const list = () => ({ threads: host.chats.map(summary), defaultThreadId: host.defaultId ?? host.chats[0].id, maxRunning: host.maxRunning });
  let made = 0;

  await page.addInitScript(() => {
    class Stream extends EventTarget {
      onopen?: () => void;
      constructor(public url: string) {
        super();
        Object.assign(window, { stream: this });
        setTimeout(() => this.onopen?.());
      }
      close() {}
    }
    Object.assign(window, { EventSource: Stream });
  });
  await page.route("**/api/**", async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    const path = url.pathname;
    const method = request.method();
    const thread = url.searchParams.get("thread");
    if (method !== "GET") host.calls.push({ method, path, thread, body: request.postDataJSON() });
    if (host.hold?.test(`${method} ${path}`)) await new Promise<void>((go) => host.held.push(go));
    if (host.fail?.test(`${method} ${path}`)) return route.fulfill({ status: 500, json: { error: "The host said no." } });
    if (path === "/api/health") return route.fulfill({ json: { providers: [{ id: "claude", displayName: "Claude" }] } });
    if (path === "/api/windows") return route.fulfill({ json: host.windows });
    if (path.startsWith("/api/windows/") && method === "GET") {
      const [, , , id, part] = path.split("/");
      if (part === "frame") return route.fulfill({ contentType: "text/html", body: host.frames[id]?.(url.searchParams.get("theme")!) ?? "" });
      if (part === "agent") return route.fulfill({ json: host.agents[id] ?? { hasAgent: false, working: false, queued: 0, error: null, messages: [], pendingPermissions: [] } });
    }
    if (path === "/api/threads" && method === "POST") {
      host.chats.unshift({ id: `new${++made}`, title: "New chat", log: [] });
      return route.fulfill({ json: summary(host.chats[0]) });
    }
    if (path === "/api/threads") return route.fulfill({ json: list() });
    if (path.startsWith("/api/threads/")) {
      const chat = host.get(path.split("/")[3]);
      if (method === "PATCH") {
        chat.title = request.postDataJSON().title;
        return route.fulfill({ json: summary(chat) });
      }
      host.chats.splice(host.chats.indexOf(chat), 1);
      if (!host.chats.length) host.chats.push({ id: `new${++made}`, title: "New chat", log: [] });
      return route.fulfill({ json: { deletedId: chat.id, defaultThreadId: host.chats[0].id } });
    }
    const chat = host.get(thread ?? host.chats[0].id);
    if (path === "/api/session") {
      if (!chat) return route.fulfill({ status: 404, json: { error: "Chat not found." } });
      const state = chat.pending ? "WaitingPermission" : chat.status === "working" ? "Working" : "Ready";
      return route.fulfill({
        json: { threadId: chat.id, sessionId: `s-${chat.id}`, state, providerId: "claude", cwd: ".", messages: messages(chat), pendingPermissions: chat.pending ? [chat.pending] : [] },
      });
    }
    return route.fulfill({ status: 501, json: { error: `Unmodeled route: ${method} ${url.pathname}` } });
  });
  return host;
}
