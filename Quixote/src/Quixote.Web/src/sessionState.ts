import type {
  ChatWindow,
  ChunkEvent,
  ModelChangedEvent,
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

// Every chat hears about a patched window, so this must not add it to one that does not show it.
export function applyWindowPatched(current: SessionSnapshot, win: ChatWindow): SessionSnapshot {
  const prev = current.windows?.[win.id];
  if (prev && win.version < prev.version) return current;
  return { ...current, windows: { ...(current.windows ?? {}), [win.id]: win } };
}

/** Window records from any chat; an older version never replaces a newer one. */
export function mergeWindows(current: Record<string, ChatWindow>, incoming: ChatWindow[]): Record<string, ChatWindow> {
  let next = current;
  for (const win of incoming) {
    const prev = next[win.id];
    if (prev === win || (prev && win.version < prev.version)) continue;
    next = { ...next, [win.id]: win };
  }
  return next;
}

// The version moves on so that a record read before the close cannot reopen it.
export function closeWindowRecord(current: Record<string, ChatWindow>, id: string): Record<string, ChatWindow> {
  const win = current[id];
  if (!win || win.status === "closed") return current;
  return { ...current, [id]: { ...win, status: "closed", version: win.version + 1 } };
}

// The agent brought the window forward: its anchor moves to the end of this chat.
export function applyWindowBumped(current: SessionSnapshot, data: WindowCreatedEvent): SessionSnapshot {
  const others = current.messages.filter((item) => item.windowId !== data.window.id);
  return applyWindowCreated({ ...current, messages: others }, data);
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

export function applyModelChanged(
  current: SessionSnapshot,
  data: ModelChangedEvent,
): SessionSnapshot {
  return { ...current, currentModelId: data.modelId };
}

export type TranscriptItem =
  | { kind: "message"; message: SessionMessage; isSystemNote?: boolean }
  | { kind: "activity"; id: string; items: SessionMessage[] };

const KNOWN_SLASH_COMMAND_RE =
  /^\/(allow-all|autoapprove|clear|compact|help|model|mode|reset|status|stop|theme)(?:\s|$)/i;

export function isSlashCommand(text: string): boolean {
  return KNOWN_SLASH_COMMAND_RE.test(text.trim());
}

function isShortStatusAcknowledgement(text: string): boolean {
  const trimmed = text.trim();
  if (!trimmed || trimmed.length > 240) return false;
  if (trimmed.includes("```") || trimmed.includes("\n")) return false;
  if (/^(?:#{1,6}\s|[-*]\s|\d+\.\s)/.test(trimmed)) return false;
  return true;
}

function isSlashCommandReply(
  message: SessionMessage,
  index: number,
  messages: SessionMessage[],
): boolean {
  if (message.role !== "assistant" || index <= 0) return false;
  const prev = messages[index - 1];
  return prev.role === "user" && isSlashCommand(prev.text) && isShortStatusAcknowledgement(message.text);
}

function isActivityMessage(
  message: SessionMessage,
  index: number,
  messages: SessionMessage[],
): boolean {
  if (message.role === "thought" || message.role === "tool") return true;
  if (
    message.role === "assistant" &&
    !isSlashCommandReply(message, index, messages) &&
    /^Info:\s*/i.test(message.text.trim())
  ) {
    const next = messages[index + 1];
    return Boolean(next && next.role !== "user");
  }
  return false;
}

export function groupTranscriptItems(messages: SessionMessage[]): TranscriptItem[] {
  const out: TranscriptItem[] = [];
  for (let i = 0; i < messages.length; i += 1) {
    const message = messages[i];
    if (isActivityMessage(message, i, messages)) {
      const prev = out[out.length - 1];
      if (prev && prev.kind === "activity") {
        prev.items.push(message);
      } else {
        out.push({ kind: "activity", id: message.id, items: [message] });
      }
    } else {
      out.push({
        kind: "message",
        message,
        isSystemNote: isSlashCommandReply(message, i, messages) || undefined,
      });
    }
  }
  return out;
}
