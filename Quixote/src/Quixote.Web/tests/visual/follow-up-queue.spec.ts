import path from "node:path";
import { expect, test, type Page, type Route } from "@playwright/test";
import { mockHost } from "../simulation/mock-host";

const PROOF_DIR = process.env.QUIXOTE_PROOF_DIR || "";
if (PROOF_DIR) test.use({ video: "on" });

const options = [{ optionId: "once", name: "Allow once", kind: "allow_once" }];

/** Real UI, fake host: the test decides event order and what the session snapshot says. */
async function openChat(page: Page) {
  const host = {
    sessionId: "s1",
    state: "Working",
    sent: [] as string[],
    calls: [] as string[],
    failNext: false,
  };
  await page.addInitScript(() => {
    class SessionEvents extends EventTarget {
      constructor() {
        super();
        Object.assign(window, { sessionEvents: this });
        queueMicrotask(() => this.dispatchEvent(new Event("open")));
      }
      set onopen(handler: EventListener) {
        this.addEventListener("open", handler);
      }
      set onerror(handler: EventListener) {
        this.addEventListener("error", handler);
      }
      close() {}
    }
    Object.assign(window, { EventSource: SessionEvents });
  });
  await page.route("**/api/health", (route) => route.fulfill({ json: { providers: [] } }));
  await page.route("**/api/session", (route) =>
    route.fulfill({
      json: {
        sessionId: host.sessionId,
        state: host.state,
        messages: [{ id: "u1", role: "user", text: "First task", timestamp: new Date().toISOString() }],
        pendingPermissions: [],
      },
    }),
  );
  await page.route("**/api/session/prompt", (route) => {
    host.sent.push(route.request().postDataJSON().text);
    const error = host.failNext ? "Provider unavailable" : undefined;
    host.failNext = false;
    return route.fulfill({ json: { stopReason: error ? "error" : "end_turn", error } });
  });
  await page.route(/\/api\/session\/(cancel|permissions\/.*)$/, (route) => {
    host.calls.push(new URL(route.request().url()).pathname);
    return route.fulfill({ json: { cancelled: true, resolved: true } });
  });
  await page.goto("/");
  await expect(page.getByTestId("connection-status")).toHaveAttribute("data-state", host.state);

  const emit = (type: string, data: object) =>
    page.evaluate(
      ({ type, data }) => {
        const { sessionEvents } = window as unknown as { sessionEvents: EventTarget };
        sessionEvents.dispatchEvent(new MessageEvent(type, { data: JSON.stringify(data) }));
      },
      { type, data },
    );
  const setState = async (state: string) => {
    host.state = state;
    await emit("state", { state });
  };
  const finishTurn = async (stopReason = "end_turn") => {
    await setState("Ready");
    await emit("turn_completed", { stopReason });
  };
  const type = async (text: string) => {
    await page.getByTestId("chat-input").fill(text);
    await page.getByTestId("chat-input").press("Enter");
  };
  return { host, emit, setState, finishTurn, type };
}

const queued = (page: Page) => page.getByTestId("queued-item");

async function proof(page: Page, name: string) {
  if (!PROOF_DIR) return;
  for (const [size, width] of [["desktop", 900], ["narrow", 420]] as const) {
    await page.setViewportSize({ width, height: 720 });
    for (const theme of ["light", "dark"]) {
      await page.evaluate((t) => (document.documentElement.dataset.theme = t), theme);
      await page.screenshot({ path: path.join(PROOF_DIR, `${name}-${size}-${theme}.png`), animations: "disabled" });
    }
  }
}

test("Enter while working queues follow-ups and sends them in order after each clean finish", async ({ page }) => {
  const chat = await openChat(page);
  await chat.type("Second");
  await chat.type("Remove me");
  await chat.type("Third");
  await expect(queued(page)).toHaveCount(3);
  expect(chat.host.sent).toEqual([]);
  await queued(page).filter({ hasText: "Remove me" }).getByRole("button", { name: /^Remove/ }).click();
  await expect(queued(page)).toHaveCount(2);
  await proof(page, "queued");

  await chat.setState("Ready"); // Ready alone does not say how the turn ended.
  await expect(queued(page)).toHaveCount(2);
  expect(chat.host.sent).toEqual([]);
  await chat.emit("turn_completed", { stopReason: "end_turn" });
  await expect.poll(() => chat.host.sent).toEqual(["Second"]);
  await chat.setState("Working");
  await expect(queued(page)).toHaveCount(1);
  await chat.finishTurn();
  await expect.poll(() => chat.host.sent).toEqual(["Second", "Third"]);
  await expect(queued(page)).toHaveCount(0);
  expect(chat.host.calls).toEqual([]);
});

test("a permission prompt is never answered or cancelled by the queue; Cancel turn pauses it", async ({ page }) => {
  const chat = await openChat(page);
  await chat.setState("WaitingPermission");
  await chat.emit("permission_requested", { requestId: "edit", title: "Edit plan.txt", options });
  await chat.type("After permission");
  await expect(page.getByRole("button", { name: /^Interrupt and send/ })).toBeDisabled();
  await expect(page.getByText("Answer the permission request first")).toBeVisible();
  await proof(page, "permission");
  expect(chat.host.calls).toEqual([]);
  expect(chat.host.sent).toEqual([]);

  await page.getByRole("button", { name: "Cancel turn" }).first().click();
  await chat.finishTurn("cancelled");
  await expect(page.getByText("Queue paused: turn cancelled")).toBeVisible();
  expect(chat.host.sent).toEqual([]);
  await proof(page, "paused");
  await page.getByRole("button", { name: "Resume queue" }).click();
  await expect.poll(() => chat.host.sent).toEqual(["After permission"]);
});

test("Interrupt and send posts once without a separate cancel and keeps the rest queued", async ({ page }) => {
  const chat = await openChat(page);
  await chat.type("Later");
  await chat.type("Now please");
  await page.getByRole("button", { name: "Interrupt and send: Now please" }).click();
  await expect.poll(() => chat.host.sent).toEqual(["Now please"]);
  await chat.emit("turn_completed", { stopReason: "cancelled" });
  await chat.setState("Working");
  await expect(queued(page)).toHaveCount(1);
  await expect(page.getByText("Queue paused")).toHaveCount(0);
  await chat.finishTurn();
  await expect.poll(() => chat.host.sent).toEqual(["Now please", "Later"]);
  expect(chat.host.calls).toEqual([]);
});

test("queued text is never sent to another session", async ({ page }) => {
  const chat = await openChat(page);
  await chat.type("Only for session one");
  chat.host.sessionId = "s2"; // replaced elsewhere; events carry no session id
  await chat.finishTurn();
  await expect(page.getByText("From a previous session, won't be sent")).toBeVisible();
  expect(chat.host.sent).toEqual([]);
  await proof(page, "held");
  await page.getByRole("button", { name: /^Edit/ }).click();
  await expect(page.getByTestId("chat-input")).toHaveValue("Only for session one");
  await expect(queued(page)).toHaveCount(0);
  expect(chat.host.sent).toEqual([]);
});

test("a failed queued send returns to the front and waits", async ({ page }) => {
  const chat = await openChat(page);
  await chat.type("Flaky");
  await chat.type("Next");
  chat.host.failNext = true;
  await chat.finishTurn();
  await expect(page.getByText("Queue paused: send failed")).toBeVisible();
  await expect(queued(page)).toHaveText([/Flaky/, /Next/]);
  await expect(page.getByTestId("chat-input")).toHaveValue("");
  expect(chat.host.sent).toEqual(["Flaky"]);
});

test("a message queued while the connection is lost shows a paused queue with a way out", async ({ page }) => {
  const chat = await openChat(page);
  await chat.emit("error", {});
  await chat.type("Typed offline");
  await expect(page.getByText("Queue paused: connection lost")).toBeVisible();
  await chat.emit("open", {});
  await chat.setState("Ready"); // the turn result was missed during the outage
  await page.getByRole("button", { name: "Resume queue" }).click();
  await expect.poll(() => chat.host.sent).toEqual(["Typed offline"]);
});

test("Cancel turn wins over an Interrupt and send that is still checking the session", async ({ page }) => {
  const chat = await openChat(page);
  await chat.type("Do not send");
  const held = Promise.withResolvers<Route>();
  await page.route("**/api/session", (route) => held.resolve(route), { times: 1 });
  await page.getByRole("button", { name: /^Interrupt and send/ }).click();
  const read = await held.promise;
  await chat.emit("state", { state: "Stalled" });
  await page.getByRole("button", { name: "Cancel turn" }).first().click();
  await read.fulfill({ json: { sessionId: "s1", state: "Working", messages: [], pendingPermissions: [] } });
  await (await read.request().response())!.finished();
  await expect(queued(page)).toHaveCount(1);
  expect(chat.host.sent).toEqual([]);
});

test("after the session changes, the send button never says it queues when it sends", async ({ page }) => {
  const chat = await openChat(page);
  await chat.type("Old session text");
  await chat.finishTurn("cancelled");
  chat.host.sessionId = "s2";
  await chat.emit("turn_completed", { stopReason: "cancelled" }); // refreshes the snapshot
  await expect(page.getByText("From a previous session, won't be sent")).toBeVisible();
  await expect(page.getByRole("button", { name: "Resume queue" })).toHaveCount(0);
  await page.getByTestId("chat-input").fill("Fresh");
  await expect(page.getByTestId("chat-send")).toHaveAttribute("aria-label", "Send");
});

test("a follow-up typed while a send is starting the session is sent in that session", async ({ page }) => {
  const host = await mockHost(page, "Offline");
  const input = page.getByTestId("chat-input");
  Object.assign(host.world.session, { sessionId: null });
  host.world.holdPrompt = true;
  await input.fill("first");
  await input.press("Enter");
  await expect.poll(host.prompts).toEqual(["first"]);
  await input.fill("second");
  await input.press("Enter");
  Object.assign(host.world.session, { sessionId: "new" });
  await host.setState("Starting");
  await host.setState("Ready");
  await host.setState("Working");
  await expect(page.getByTestId("queued-item")).not.toContainText("previous session");
  await host.endTurn();
  await expect.poll(host.prompts).toEqual(["first", "second"]);
});

test("after an error, a new message restarts the session even with one queued", async ({ page }) => {
  const host = await mockHost(page, "Working");
  const input = page.getByTestId("chat-input");
  await input.fill("waiting");
  await input.press("Enter");
  await host.setState("Error");
  await expect(page.getByTestId("connection-status")).toHaveAttribute("data-state", "Error");
  await input.fill("restart");
  await input.press("Enter");
  await expect.poll(host.prompts).toEqual(["restart"]);
  await expect(page.getByTestId("queued-item")).toContainText("waiting");
});

test("a message a window asked to send queues while working and sends when idle", async ({ page }) => {
  const chat = await openChat(page);
  const ask = (text: string) => page.evaluate((t) => window.dispatchEvent(new CustomEvent("quixote:ask-agent", { detail: { text: t } })), text);
  await ask("From a window");
  await expect(queued(page)).toHaveCount(1);
  expect(chat.host.sent).toEqual([]);
  await chat.finishTurn();
  await expect.poll(() => chat.host.sent).toEqual(["From a window"]);
  await chat.setState("Ready");
  await ask("While idle");
  await expect.poll(() => chat.host.sent).toEqual(["From a window", "While idle"]);
});
