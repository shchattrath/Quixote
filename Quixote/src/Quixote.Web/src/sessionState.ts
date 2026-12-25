import type {
  ChatWindow,
  ChunkEvent,
  PermissionRequest,
  PermissionResolvedEvent,
  SessionMessage,
  SessionSnapshot,
  StateEvent,
  ToolUpdateEvent,
  WindowClosedEvent,
  WindowCreatedEvent,
} from "./types";

export function applyStateEvent(current: SessionSnapshot, data: StateEvent): SessionSnapshot {
  return {
    ...current,
    state: data.state,
    reason: data.reason ?? null,
    pendingPermissions:
      data.state === "Ready" || data.state === "Offline" || data.state === "Error"
        ? []
        : current.pendingPermissions,
  };
}

export function applyChunk(
  current: SessionSnapshot,
  role: "assistant" | "thought",
  chunk: ChunkEvent,
): SessionSnapshot {
  if (!chunk.text) return current;
  const next = [...current.messages];
  const targetId = chunk.messageId || null;
  const idx = targetId
    ? next.findIndex((item) => item.id === targetId)
    : next.length > 0 && next[next.length - 1].role === role
      ? next.length - 1
      : -1;

  if (idx >= 0) {
    next[idx] = { ...next[idx], text: next[idx].text + chunk.text };
  } else {
    next.push({
      id: targetId ?? `${role}-${Date.now()}-${next.length}`,
      role,
      text: chunk.text,
      timestamp: new Date().toISOString(),
    });
  }
  return { ...current, messages: next };
}

export function applyToolUpdate(current: SessionSnapshot, data: ToolUpdateEvent): SessionSnapshot {
  const messages = [...current.messages];
  const idx = messages.findIndex((item) => item.role === "tool" && item.toolCallId === data.id);
  const nextTool: SessionMessage = {
    id: idx >= 0 ? messages[idx].id : `tool-${data.id}`,
    role: "tool",
    text: data.title || (idx >= 0 ? messages[idx].text : data.id),
    timestamp: idx >= 0 ? messages[idx].timestamp : new Date().toISOString(),
    toolCallId: data.id,
    toolStatus: data.status ?? (idx >= 0 ? messages[idx].toolStatus : "running"),
    toolKind: data.kind ?? (idx >= 0 ? messages[idx].toolKind : null),
  };
  if (idx >= 0) messages[idx] = nextTool;
  else messages.push(nextTool);
  return { ...current, messages };
}

export function applyPermissionRequested(
  current: SessionSnapshot,
  req: PermissionRequest,
): SessionSnapshot {
  return {
    ...current,
    state: "WaitingPermission",
    pendingPermissions: [
      ...current.pendingPermissions.filter((item) => item.requestId !== req.requestId),
      req,
    ],
  };
}

export function applyPermissionResolved(
  current: SessionSnapshot,
  data: PermissionResolvedEvent,
): SessionSnapshot {
  return {
    ...current,
    pendingPermissions: current.pendingPermissions.filter(
      (item) => item.requestId !== data.requestId,
    ),
  };
}

export function applyWindowCreated(
  current: SessionSnapshot,
  payload: WindowCreatedEvent | ChatWindow,
): SessionSnapshot {
  const win = "window" in payload ? payload.window : payload;
  const anchor = "window" in payload ? payload.message : null;
  const prev = current.windows?.[win.id];
  if (prev && win.version < prev.version) return current;
  const windows = { ...(current.windows ?? {}), [win.id]: win };
  const hasAnchor = current.messages.some(
    (item) => item.role === "window" && item.windowId === win.id,
  );
  const messages = hasAnchor
    ? current.messages
    : [
        ...current.messages,
        anchor ?? {
          id: `window-${win.id}`,
          role: "window" as const,
          text: win.title,
          timestamp: win.updatedAt || new Date().toISOString(),
          windowId: win.id,
        },
      ];
  return { ...current, windows, messages };
}

export function applyWindowPatched(current: SessionSnapshot, win: ChatWindow): SessionSnapshot {
  return applyWindowCreated(current, win);
}

export function applyWindowClosed(
  current: SessionSnapshot,
  data: WindowClosedEvent,
): SessionSnapshot {
  const existing = current.windows?.[data.id];
  if (!existing) return current;
  return {
    ...current,
    windows: {
      ...(current.windows ?? {}),
      [data.id]: { ...existing, status: "closed", updatedAt: new Date().toISOString() },
    },
  };
}

export type TranscriptItem =
  | { kind: "message"; message: SessionMessage }
  | { kind: "activity"; id: string; items: SessionMessage[] };

export function isActivityMessage(
  message: SessionMessage,
  nextMessage?: SessionMessage,
): boolean {
  if (message.role === "thought" || message.role === "tool") return true;
  if (
    message.role === "assistant" &&
    /^Info:\s/i.test(message.text.trim()) &&
    nextMessage !== undefined &&
    (nextMessage.role === "tool" || nextMessage.role === "thought" || nextMessage.role === "window")
  ) {
    return true;
  }
  return false;
}

export function groupTranscriptItems(messages: SessionMessage[]): TranscriptItem[] {
  const result: TranscriptItem[] = [];
  let currentActivity: SessionMessage[] = [];

  const flush = () => {
    if (currentActivity.length > 0) {
      result.push({
        kind: "activity",
        id: `activity:${currentActivity[0].id}`,
        items: currentActivity,
      });
      currentActivity = [];
    }
  };

  for (let i = 0; i < messages.length; i += 1) {
    const message = messages[i];
    if (isActivityMessage(message, messages[i + 1])) {
      currentActivity.push(message);
    } else {
      flush();
      result.push({ kind: "message", message });
    }
  }

  flush();
  return result;
}
