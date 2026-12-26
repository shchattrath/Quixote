export type WorkspaceWindowKind = "chat" | "html" | "app";

export interface WorkspaceWindow {
  id: string;
  title: string;
  kind: WorkspaceWindowKind;
  content: string;
  frameUrl?: string;
  frameToken?: string;
  isPinned: boolean;
  updatedAt: string;
}

export interface WorkspaceWindowPayload {
  id: string;
  title: string;
  kind: WorkspaceWindowKind;
  content: string;
  frameUrl?: string;
  frameToken?: string;
  displayMode?: "inline" | "inline+tab";
  isPinned?: boolean;
  updatedAt?: string;
}

export interface WorkspaceState {
  windows: WorkspaceWindow[];
  activeWindowId: string;
  splitView: boolean;
  splitRatio: number;
}

export const CHAT_WINDOW_ID = "chat";

export function buildWindowFrameUrl(
  id: string,
  kind: WorkspaceWindowKind | string | undefined,
  frameToken?: string | null,
): string | undefined {
  if (kind !== "html") return undefined;
  const tokenQuery = frameToken ? `?token=${encodeURIComponent(frameToken)}` : "";
  return `/api/windows/${encodeURIComponent(id)}/frame${tokenQuery}`;
}

export function createInitialWorkspaceState(): WorkspaceState {
  return {
    windows: [
      {
        id: CHAT_WINDOW_ID,
        title: "Chat",
        kind: "chat",
        content: "",
        isPinned: true,
        updatedAt: new Date().toISOString(),
      },
    ],
    activeWindowId: CHAT_WINDOW_ID,
    splitView: false,
    splitRatio: 0.48,
  };
}

export function openOrUpdateWorkspaceWindow(
  state: WorkspaceState,
  payload: WorkspaceWindowPayload,
  options?: { activate?: boolean },
): WorkspaceState {
  const activate = options?.activate ?? true;
  const updatedAt = payload.updatedAt || new Date().toISOString();
  const existingIdx = state.windows.findIndex((w) => w.id === payload.id);

  if (existingIdx >= 0) {
    const nextWindows = [...state.windows];
    const prev = nextWindows[existingIdx];
    nextWindows[existingIdx] = {
      ...prev,
      title: payload.title || prev.title,
      kind: payload.kind || prev.kind,
      content: payload.content,
      frameUrl: payload.frameUrl ?? prev.frameUrl,
      isPinned: prev.isPinned || Boolean(payload.isPinned),
      updatedAt,
    };
    return {
      ...state,
      windows: nextWindows,
      activeWindowId: activate ? payload.id : state.activeWindowId,
    };
  }

  const nextWindow: WorkspaceWindow = {
    id: payload.id,
    title: payload.title || "Subwindow",
    kind: payload.kind || "html",
    content: payload.content,
    frameUrl: payload.frameUrl,
    isPinned: Boolean(payload.isPinned),
    updatedAt,
  };

  return {
    ...state,
    windows: [...state.windows, nextWindow],
    activeWindowId: activate ? nextWindow.id : state.activeWindowId,
  };
}

export function closeWorkspaceWindow(state: WorkspaceState, id: string): WorkspaceState {
  const target = state.windows.find((w) => w.id === id);
  if (!target || target.isPinned) return state;

  const nextWindows = state.windows.filter((w) => w.id !== id);
  const nextActive =
    state.activeWindowId === id
      ? nextWindows[nextWindows.length - 1]?.id ?? CHAT_WINDOW_ID
      : state.activeWindowId;
  const hasSubwindows = nextWindows.some((w) => w.id !== CHAT_WINDOW_ID);

  return {
    ...state,
    windows: nextWindows,
    activeWindowId: nextActive,
    splitView: hasSubwindows ? state.splitView : false,
  };
}

export function clampSplitRatio(ratio: number): number {
  return Math.min(0.75, Math.max(0.25, ratio));
}
