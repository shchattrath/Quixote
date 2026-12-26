import type {
  ChatWindow,
  ChunkEvent,
  ConnectionState,
  MessageRemovedEvent,
  ModelChangedEvent,
  PermissionOption,
  PermissionRequest,
  PermissionResolvedEvent,
  SessionMessage,
  SessionSnapshot,
  StateEvent,
  ThreadSummary,
  ToolUpdateEvent,
  WindowClosedEvent,
  WindowCreatedEvent,
} from "./types";

export interface OptimisticPrompt {
  optimistic: SessionMessage;
  text: string;
  priorUserTextCount: number;
}

export function createEmptySession(threadId?: string | null): SessionSnapshot {
  return {
    state: "Offline",
    reason: null,
    providerId: null,
    cwd: null,
    sessionId: null,
    messages: [],
    pendingPermissions: [],
    activeThreadId: threadId ?? null,
    eventSeq: 0,
  };
}

/** States where sending should start or resume the thread's runtime first. */
export function needsStartForSend(state: ConnectionState): boolean {
  return state === "Offline" || state === "Error" || state === "AuthRequired";
}

/** States where the thread has a live runtime session (running, idle-ready or in progress). */
export function isRunningState(state: ConnectionState): boolean {
  return (
    state === "Starting" ||
    state === "Ready" ||
    state === "Working" ||
    state === "WaitingPermission" ||
    state === "Stalled"
  );
}

export function canCancelState(state: ConnectionState): boolean {
  return state === "Working" || state === "Stalled" || state === "WaitingPermission";
}

/** Runtime error-like states whose reason belongs in the error banner. */
export function isErrorLikeState(state: ConnectionState): boolean {
  return state === "Error" || state === "AuthRequired" || state === "Stalled";
}

export function withOptimisticPrompt(
  snapshot: SessionSnapshot,
  optimistic: OptimisticPrompt | null,
): SessionSnapshot {
  if (!optimistic) return snapshot;
  if (snapshot.messages.some((message) => message.id === optimistic.optimistic.id)) {
    return snapshot;
  }
  const serverCount = snapshot.messages.filter(
    (message) => message.role === "user" && message.text === optimistic.text,
  ).length;
  if (serverCount > optimistic.priorUserTextCount) {
    // The server transcript already contains this prompt (snapshot caught up to the send).
    return snapshot;
  }
  return { ...snapshot, messages: [...snapshot.messages, optimistic.optimistic] };
}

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

export function applyModelChanged(
  current: SessionSnapshot,
  data: ModelChangedEvent,
): SessionSnapshot {
  return { ...current, currentModelId: data.modelId };
}

export function applyMessageRemoved(
  current: SessionSnapshot,
  data: MessageRemovedEvent,
): SessionSnapshot {
  if (!current.messages.some((message) => message.id === data.messageId)) return current;
  return {
    ...current,
    messages: current.messages.filter((message) => message.id !== data.messageId),
  };
}

export type ThreadRecencyBucket = "Today" | "Yesterday" | "Previous 7 days" | "Older";

export interface ThreadGroup {
  label: ThreadRecencyBucket;
  threads: ThreadSummary[];
}

const BUCKET_ORDER: ThreadRecencyBucket[] = [
  "Today",
  "Yesterday",
  "Previous 7 days",
  "Older",
];

export function groupThreadsByRecency(
  threads: ThreadSummary[],
  now: number | Date = Date.now(),
): ThreadGroup[] {
  const ref = now instanceof Date ? now : new Date(now);
  const y = ref.getFullYear();
  const m = ref.getMonth();
  const d = ref.getDate();
  const todayStart = new Date(y, m, d).getTime();
  const yesterdayStart = new Date(y, m, d - 1).getTime();
  const weekStart = new Date(y, m, d - 6).getTime();

  const buckets: Record<ThreadRecencyBucket, ThreadSummary[]> = {
    Today: [],
    Yesterday: [],
    "Previous 7 days": [],
    Older: [],
  };

  const sorted = [...threads].sort((a, b) => {
    const ca = Date.parse(a.createdAt);
    const cb = Date.parse(b.createdAt);
    const aTime = Number.isNaN(ca) ? Date.parse(a.updatedAt) : ca;
    const bTime = Number.isNaN(cb) ? Date.parse(b.updatedAt) : cb;
    const diff = (Number.isNaN(bTime) ? 0 : bTime) - (Number.isNaN(aTime) ? 0 : aTime);
    if (diff !== 0) return diff;
    const ua = Date.parse(a.updatedAt);
    const ub = Date.parse(b.updatedAt);
    return (Number.isNaN(ub) ? 0 : ub) - (Number.isNaN(ua) ? 0 : ua);
  });

  for (const thread of sorted) {
    const ts = Date.parse(thread.updatedAt);
    let label: ThreadRecencyBucket = "Older";
    if (!Number.isNaN(ts)) {
      if (ts >= todayStart) label = "Today";
      else if (ts >= yesterdayStart) label = "Yesterday";
      else if (ts >= weekStart) label = "Previous 7 days";
    }
    buckets[label].push(thread);
  }

  return BUCKET_ORDER.map((label) => ({ label, threads: buckets[label] })).filter(
    (group) => group.threads.length > 0,
  );
}

export function formatThreadTime(iso: string, now: number | Date = Date.now()): string {
  const ts = Date.parse(iso);
  if (Number.isNaN(ts)) return "";
  const date = new Date(ts);
  const ref = now instanceof Date ? now : new Date(now);
  const todayStart = new Date(ref.getFullYear(), ref.getMonth(), ref.getDate()).getTime();
  if (ts >= todayStart) {
    return date.toLocaleTimeString([], { hour: "numeric", minute: "2-digit" });
  }
  return date.toLocaleDateString([], { month: "short", day: "numeric" });
}

export function filterThreads(threads: ThreadSummary[], query: string): ThreadSummary[] {
  const q = query.trim().toLowerCase();
  if (!q) return threads;
  return threads.filter((thread) => {
    const title = (thread.title || "").toLowerCase();
    const preview = (thread.preview || "").toLowerCase();
    const cwd = (thread.cwd || "").toLowerCase();
    return title.includes(q) || preview.includes(q) || cwd.includes(q);
  });
}

export type TranscriptItem =
  | { kind: "message"; message: SessionMessage; isSystemNote?: boolean }
  | { kind: "activity"; id: string; items: SessionMessage[] };

const KNOWN_SLASH_COMMAND_RE =
  /^\/(allow-all|autoapprove|clear|compact|help|model|mode|reset|status|stop|theme)(?:\s|$)/i;

export function isSlashCommand(text: string): boolean {
  return KNOWN_SLASH_COMMAND_RE.test(text.trim());
}

export function pickAllowOptionId(options: PermissionOption[]): string | null {
  return options.find((opt) => opt.kind.toLowerCase() === "allow_once")?.optionId ?? null;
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
