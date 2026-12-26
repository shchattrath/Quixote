import type {
  ChatWindow,
  ChunkEvent,
  CreateThreadResponse,
  DeleteThreadResponse,
  HealthResponse,
  MessageRemovedEvent,
  ModelChangedEvent,
  ModelOption,
  PermissionRequest,
  PermissionResolvedEvent,
  PromptResponse,
  SelectThreadResponse,
  SessionSnapshot,
  StartSessionRequest,
  StateEvent,
  ThreadsResponse,
  ThreadSummary,
  ToolUpdateEvent,
  TurnCompletedEvent,
  WindowClosedEvent,
  WindowCreatedEvent,
} from "./types";

export class ApiError extends Error {
  readonly status: number;

  constructor(status: number, message: string) {
    super(message);
    this.name = "ApiError";
    this.status = status;
  }
}

async function call<T>(method: string, path: string, body?: unknown): Promise<T> {
  const response = await fetch(path, {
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
    throw new ApiError(
      response.status,
      message || `Request failed (${response.status}${response.statusText ? ` ${response.statusText}` : ""})`,
    );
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
  onWindowClosed: (data: WindowClosedEvent) => void;
  onModelChanged?: (data: ModelChangedEvent) => void;
  onThreadsChanged?: (data: ThreadsResponse) => void;
  onThreadSnapshot?: (data: SessionSnapshot) => void;
  onMessageRemoved?: (data: MessageRemovedEvent) => void;
}

const enc = encodeURIComponent;

function threadQuery(threadId?: string | null): string {
  return threadId ? `?threadId=${enc(threadId)}` : "";
}

export const api = {
  health: () => call<HealthResponse>("GET", "/api/health"),
  session: (threadId?: string | null) =>
    call<SessionSnapshot>("GET", `/api/session${threadQuery(threadId)}`),
  start: (request: StartSessionRequest) =>
    call<SessionSnapshot>("POST", "/api/session/start", request),
  stop: (threadId?: string | null) =>
    call<SessionSnapshot>("POST", `/api/session/stop${threadQuery(threadId)}`),
  prompt: (text: string, threadId?: string | null) =>
    call<PromptResponse>("POST", "/api/session/prompt", threadId ? { text, threadId } : { text }),
  cancel: (threadId?: string | null) =>
    call<{ cancelled: boolean }>("POST", `/api/session/cancel${threadQuery(threadId)}`),
  setConfig: (key: string, value: string, threadId?: string | null) =>
    call<{ updated: boolean }>(
      "POST",
      "/api/session/config",
      threadId ? { key, value, threadId } : { key, value },
    ),
  setModel: (modelId: string, threadId?: string | null) =>
    call<{ modelId: string; availableModels: ModelOption[] }>(
      "POST",
      "/api/session/model",
      threadId ? { modelId, threadId } : { modelId },
    ),
  answerWindow: (windowId: string, answer: unknown, threadId?: string | null) =>
    call<ChatWindow>(
      "POST",
      `/api/windows/${enc(windowId)}/answer`,
      threadId ? { answer, threadId } : { answer },
    ),
  respondPermission: (
    requestId: string,
    optionId: string | null,
    allowAllForSession?: boolean,
    threadId?: string | null,
  ) =>
    call<{ resolved: boolean }>("POST", `/api/session/permissions/${enc(requestId)}`, {
      optionId,
      ...(allowAllForSession ? { allowAllForSession: true } : {}),
      ...(threadId ? { threadId } : {}),
    }),
  threads: {
    list: async (): Promise<ThreadsResponse | null> => {
      try {
        const res = await call<unknown>("GET", "/api/threads");
        if (!res || typeof res !== "object" || !Array.isArray((res as ThreadsResponse).threads)) {
          return null;
        }
        return res as ThreadsResponse;
      } catch (err) {
        if (err instanceof ApiError && (err.status === 404 || err.status === 501)) {
          return null;
        }
        throw err;
      }
    },
    create: (body?: { title?: string; providerId?: string; cwd?: string }) =>
      call<CreateThreadResponse>("POST", "/api/threads", body ?? {}),
    select: (id: string) =>
      call<SelectThreadResponse>("POST", `/api/threads/${enc(id)}/select`),
    rename: (id: string, title: string) =>
      call<ThreadSummary>("PATCH", `/api/threads/${enc(id)}`, { title }),
    delete: (id: string) =>
      call<DeleteThreadResponse>("DELETE", `/api/threads/${enc(id)}`),
  },
  subscribeEvents: (handlers: SessionEventHandlers): (() => void) => {
    const source = new EventSource("/api/events");
    source.onopen = handlers.onOpen;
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
    listen<WindowClosedEvent>("window_closed", handlers.onWindowClosed);
    if (handlers.onModelChanged) {
      listen<ModelChangedEvent>("model_changed", handlers.onModelChanged);
    }
    if (handlers.onThreadsChanged) {
      listen<ThreadsResponse>("threads_changed", handlers.onThreadsChanged);
    }
    if (handlers.onThreadSnapshot) {
      listen<SessionSnapshot>("thread_snapshot", handlers.onThreadSnapshot);
    }
    if (handlers.onMessageRemoved) {
      listen<MessageRemovedEvent>("message_removed", handlers.onMessageRemoved);
    }

    return () => source.close();
  },
};
