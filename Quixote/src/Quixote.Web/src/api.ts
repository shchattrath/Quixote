import type {
  ChatWindow,
  ChunkEvent,
  HealthResponse,
  ModelChangedEvent,
  ModelOption,
  PermissionRequest,
  PermissionResolvedEvent,
  PromptResponse,
  ProviderSetup,
  SessionSnapshot,
  StartSessionRequest,
  StateEvent,
  ThreadList,
  ThreadSummary,
  ToolUpdateEvent,
  TurnCompletedEvent,
  WindowAgentView,
  WindowClosedEvent,
  WindowCreatedEvent,
} from "./types";

/** The chat this page shows. */
export let threadId = new URLSearchParams(window.location.search).get("thread");
/** Ties a page opened without a chat to one, so it never follows the host's default to another. */
export function pinThread(id: string) {
  threadId = id;
  const url = new URL(window.location.href);
  url.searchParams.set("thread", id);
  window.history.replaceState(null, "", url);
}
const inThread = (path: string, thread: string | null) =>
  thread && /^\/api\/(session|events)/.test(path) ? `${path}?thread=${encodeURIComponent(thread)}` : path;

async function request<T>(thread: string | null, method: string, path: string, body?: unknown): Promise<T> {
  const response = await fetch(inThread(path, thread), {
    method,
    headers: body === undefined ? undefined : { "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await response.text();
  let value: unknown = text;
  if (text) {
    try {
      value = JSON.parse(text);
    } catch {
      // Keep non-JSON gateway and proxy errors readable.
    }
  } else {
    value = undefined;
  }
  if (!response.ok) {
    let message = "";
    if (typeof value === "string") {
      message = value.trim();
    } else if (value && typeof value === "object") {
      const error = value as { error?: unknown; message?: unknown; detail?: unknown };
      message = [error.error, error.message, error.detail]
        .find((item): item is string => typeof item === "string" && item.trim().length > 0)?.trim() ?? "";
    }
    throw new Error(message || `Request failed (${response.status}${response.statusText ? ` ${response.statusText}` : ""})`);
  }
  return value as T;
}

function parseEvent<T>(event: Event): T | null {
  try {
    return JSON.parse((event as MessageEvent).data) as T;
  } catch {
    return null;
  }
}

export interface SessionEventHandlers {
  onOpen: () => void;
  onError: () => void;
  onState: (data: StateEvent) => void;
  onTextChunk: (data: ChunkEvent) => void;
  onThoughtChunk: (data: ChunkEvent) => void;
  onToolUpdate: (data: ToolUpdateEvent) => void;
  onPermissionRequested: (data: PermissionRequest) => void;
  onPermissionResolved: (data: PermissionResolvedEvent) => void;
  onTurnCompleted: (data: TurnCompletedEvent) => void;
  onWindowCreated: (data: WindowCreatedEvent) => void;
  onWindowPatched: (data: ChatWindow) => void;
  onWindowBumped: (data: WindowCreatedEvent) => void;
  onWindowClosed: (data: WindowClosedEvent) => void;
  onModelChanged?: (data: ModelChangedEvent) => void;
  onWindowCheck?: () => void;
  onWindowOpen?: (data: import("./workspaceState").WorkspaceWindowPayload) => void;
  onWindowUpdate?: (data: import("./workspaceState").WorkspaceWindowPayload) => void;
}

const enc = encodeURIComponent;

function makeApi(thread: () => string | null) {
const call = <T,>(method: string, path: string, body?: unknown) => request<T>(thread(), method, path, body);
return {
  threads: () => call<ThreadList>("GET", "/api/threads"),
  newThread: () => call<ThreadSummary>("POST", "/api/threads"),
  renameThread: (id: string, title: string) => call<ThreadSummary>("PATCH", `/api/threads/${enc(id)}`, { title }),
  deleteThread: (id: string) => call<{ deletedId: string; defaultThreadId: string }>("DELETE", `/api/threads/${enc(id)}`),
  health: () => call<HealthResponse>("GET", "/api/health"),
  session: () => call<SessionSnapshot>("GET", "/api/session"),
  providerSetup: (id: string) => call<ProviderSetup>("GET", `/api/providers/${enc(id)}`),
  providerAction: (id: string, action: "install" | "signin" | "code" | "cancel", body: object = {}) =>
    call<ProviderSetup>("POST", `/api/providers/${enc(id)}/${action}`, body),
  start: (request: StartSessionRequest) =>
    call<SessionSnapshot>("POST", "/api/session/start", request),
  stop: () => call<SessionSnapshot>("POST", "/api/session/stop"),
  prompt: (text: string, options?: { providerId?: string; cwd?: string }) =>
    call<PromptResponse>("POST", "/api/session/prompt", { text, ...options }),
  cancel: () => call<{ cancelled: boolean }>("POST", "/api/session/cancel"),
  setConfig: (key: string, value: string) =>
    call<{ updated: boolean }>("POST", "/api/session/config", { key, value }),
  setModel: (modelId: string) =>
    call<{ modelId: string; availableModels: ModelOption[] }>("POST", "/api/session/model", { modelId }),
  respondPermission: (requestId: string, optionId: string | null) =>
    call<{ resolved: boolean }>(
      "POST",
      `/api/session/permissions/${enc(requestId)}`,
      { optionId },
    ),
  subscribeEvents: (handlers: SessionEventHandlers): (() => void) => {
    const source = new EventSource(inThread("/api/events", thread()));
    source.onopen = () => {
      window.dispatchEvent(new CustomEvent("quixote:reconnected"));
      handlers.onOpen();
    };
    source.onerror = handlers.onError;

    const listen = <T,>(name: string, fn: (data: T) => void) => {
      source.addEventListener(name, (event) => {
        const data = parseEvent<T>(event);
        if (data) fn(data);
      });
    };

    listen<StateEvent>("state", handlers.onState);
    listen<ChunkEvent>("text_chunk", handlers.onTextChunk);
    listen<ChunkEvent>("thought_chunk", handlers.onThoughtChunk);
    listen<ToolUpdateEvent>("tool_update", handlers.onToolUpdate);
    listen<PermissionRequest>("permission_requested", handlers.onPermissionRequested);
    listen<PermissionResolvedEvent>("permission_resolved", handlers.onPermissionResolved);
    listen<TurnCompletedEvent>("turn_completed", handlers.onTurnCompleted);
    listen<WindowCreatedEvent>("window_created", handlers.onWindowCreated);
    listen<ChatWindow>("window_patched", handlers.onWindowPatched);
    listen<WindowCreatedEvent>("window_bumped", handlers.onWindowBumped);
    listen<WindowClosedEvent>("window_closed", handlers.onWindowClosed);
    if (handlers.onModelChanged) {
      listen<ModelChangedEvent>("model_changed", handlers.onModelChanged);
    }
    if (handlers.onWindowOpen) {
      listen<import("./workspaceState").WorkspaceWindowPayload>("window.open", handlers.onWindowOpen);
    }
    if (handlers.onWindowUpdate) {
      listen<import("./workspaceState").WorkspaceWindowPayload>("window.update", handlers.onWindowUpdate);
    }
    if (handlers.onWindowCheck) {
      listen<unknown>("window_check", handlers.onWindowCheck);
    }
    listen<ThreadList>("chats", (data) => {
      window.dispatchEvent(new CustomEvent("quixote:chats", { detail: data }));
    });
    listen<{ windowId: string }>("window_agent", (data) => {
      window.dispatchEvent(new CustomEvent("quixote:window_agent", { detail: data }));
    });
    listen<Record<string, unknown>>("window_tool_call", (data) => {
      window.dispatchEvent(new CustomEvent("quixote:window_tool_call", { detail: data }));
    });

    return () => source.close();
  },

  windows: () =>
    call<ChatWindow[]>("GET", "/api/windows?includeClosed=true").then((list) => (Array.isArray(list) ? list : [])),
  windowAgent: (windowId: string) => call<WindowAgentView>("GET", `/api/windows/${enc(windowId)}/agent`),
  messageWindowAgent: (windowId: string, text: string, interrupt?: boolean) =>
    call<{ ok: boolean }>("POST", `/api/windows/${enc(windowId)}/agent/message`, interrupt ? { text, interrupt } : { text }),
  stopWindowAgent: (windowId: string) => call<{ ok: boolean }>("POST", `/api/windows/${enc(windowId)}/agent/stop`, {}),
  answerWindowAgent: (windowId: string, requestId: string, optionId: string | null) =>
    call<{ ok: boolean }>("POST", `/api/windows/${enc(windowId)}/agent/permissions/${enc(requestId)}`, { optionId }),

  setWindowInternetApproved(windowId: string, approved: boolean) {
    return call<{ ok: boolean; internetApproved: boolean }>(
      "POST",
      `/api/windows/${encodeURIComponent(windowId)}/internet`,
      { approved },
    );
  },
};
}

/** Follows the chat on screen. */
export const api = makeApi(() => threadId);
/** Bound to one chat, so work still running after a switch never reaches another. */
export const chatApi = (id: string) => makeApi(() => id || null);
