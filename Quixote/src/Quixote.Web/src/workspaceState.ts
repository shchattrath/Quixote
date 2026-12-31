export type WorkspaceWindowKind = "chat" | "html" | "app";

/** Where a window floats over the page. The highest `z` is in front. */
export interface WindowFloat {
  left: number;
  top: number;
  width: number;
  z: number;
}

export interface WorkspaceWindow {
  id: string;
  title: string;
  kind: WorkspaceWindowKind;
  content: string;
  frameUrl?: string;
  isPinned: boolean;
  updatedAt: string;
  float?: WindowFloat;
}

export interface WorkspaceWindowPayload {
  id: string;
  title: string;
  kind: WorkspaceWindowKind;
  content: string;
  frameUrl?: string;
  displayMode?: "inline" | "inline+tab";
  isPinned?: boolean;
  updatedAt?: string;
  float?: WindowFloat;
}

export interface WorkspaceState {
  windows: WorkspaceWindow[];
  activeWindowId: string;
}

export const CHAT_WINDOW_ID = "chat";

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
    float: payload.float,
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

  return {
    ...state,
    windows: nextWindows,
    activeWindowId: nextActive,
  };
}
