import type {
  ChunkEvent,
  PermissionRequest,
  PermissionResolvedEvent,
  SessionMessage,
  SessionSnapshot,
  StateEvent,
  ToolUpdateEvent,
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
