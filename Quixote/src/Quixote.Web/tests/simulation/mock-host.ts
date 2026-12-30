import type { Page, Route } from "@playwright/test";

/** A scripted host: the real app talks to it through routed HTTP and a fake event stream. */
export async function mockHost(page: Page, state: string) {
  const world = {
    session: { sessionId: "s", state, providerId: "claude", cwd: ".", messages: [] as object[], pendingPermissions: [] },
    posts: [] as { path: string; body: any }[],
    failNextPrompt: false,
    holdPrompt: false,
  };
  await page.addInitScript(() => {
    class Stream extends EventTarget {
      constructor() {
        super();
        Object.assign(window, { stream: this });
      }
      close() {}
    }
    Object.assign(window, { EventSource: Stream });
  });
  await page.route("**/api/**", (route: Route) => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    if (path === "/api/health") return route.fulfill({ json: { providers: [{ id: "claude", displayName: "Claude" }, { id: "other", displayName: "Other" }] } });
    if (path === "/api/session") return route.fulfill({ json: world.session });
    if (path === "/api/windows") return route.fulfill({ json: Object.values((world.session as { windows?: object }).windows ?? {}) });
    if (request.method() === "POST") world.posts.push({ path, body: request.postDataJSON() });
    if (path === "/api/session/prompt" && world.failNextPrompt) {
      world.failNextPrompt = false;
      return route.fulfill({ status: 500, json: { error: "send failed" } });
    }
    if (path === "/api/session/prompt" && world.holdPrompt) {
      world.holdPrompt = false;
      return; // left unanswered, like a turn that is still running
    }
    return route.fulfill({ json: { stopReason: "end_turn" } });
  });
  await page.goto("/");
  await page.getByTestId("connection-status").and(page.locator(`[data-state="${state}"]`)).waitFor();

  const emit = (name: string, data: object) =>
    page.evaluate(
      ([name, data]) => {
        (window as any).stream.dispatchEvent(new MessageEvent(name, { data }));
      },
      [name, JSON.stringify(data)] as const,
    );
  const setState = async (next: string) => {
    world.session.state = next;
    await emit("state", { state: next });
  };
  return {
    world,
    emit,
    setState,
    prompts: () => world.posts.filter((post) => post.path === "/api/session/prompt").map((post) => post.body.text),
    /** The running turn ends, in the order the real host reports it. */
    async endTurn(error?: string) {
      await setState("Ready");
      await emit("turn_completed", { stopReason: error ? "error" : "end_turn", error: error ?? null });
    },
    openWindow: (id: string) =>
      emit("window.open", { id, title: `Report ${id}`, kind: "app", content: "<h1>Report</h1>" }),
  };
}
