import { ChatPane } from "./windows/chat/ChatPane";
import { ChatShell } from "./windows/chat/ChatShell";
import { ChatSettings, Setup } from "./windows/chat/Setup";
import { keptChat, leaveChat } from "./keptChat";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { Square } from "lucide-react";
import { forgetWindowQueues } from "./WindowAgentPanel";
import { createPortal } from "react-dom";
import { api as pageApi, chatApi, pinThread, threadId } from "./api";
import { isTurnActive, useFollowUpQueue } from "./useFollowUpQueue";
import { SettingsMenu } from "./SettingsMenu";
import { SubwindowRunner } from "./SubwindowRunner";
import { DockWorkspace, type DockWorkspaceHandle } from "./DockWorkspace";
import type { GrabWindow } from "./WindowTitle";
import { forgetWindowFacts, readWindowOptions } from "./windowOptions";
import { WindowPoolProvider, type PoolBodyProps } from "./WindowInstancePool";
import { WindowErrorBoundary } from "./WindowErrorBoundary";
import { JsonFallbackRenderer, resolveWindowRenderer } from "./windowRegistry";
import { PrivilegedChatWindow } from "./windows/chat";
import {
  CHAT_WINDOW_ID,
  closeWorkspaceWindow,
  createInitialWorkspaceState,
  openOrUpdateWorkspaceWindow,
  type WindowFloat,
  type WorkspaceWindowPayload,
} from "./workspaceState";
import {
  applyChunk,
  applyModelChanged,
  applyPermissionRequested,
  applyPermissionResolved,
  applyStateEvent,
  applyToolUpdate,
  applyWindowClosed,
  applyWindowCreated,
  applyWindowBumped,
  applyWindowPatched,
  closeWindowRecord,
  mergeWindows,
} from "./sessionState";
import type {
  ChatWindow,
  ConnectionState,
  PermissionRequest,
  ProviderInfo,
  SessionMessage,
  SessionSnapshot,
} from "./types";

type Theme = "light" | "dark";

const THEME_STORAGE_KEY = "quixote-theme";
const TABS_STORAGE_KEY = "quixote-tabs";

function readInitialTheme(): Theme {
  try {
    const saved = window.localStorage.getItem(THEME_STORAGE_KEY);
    if (saved === "light" || saved === "dark") return saved;
  } catch {
    // Ignore storage access errors in restricted contexts.
  }
  return window.matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light";
}

const EMPTY_SESSION: SessionSnapshot = {
  state: "Offline",
  reason: null,
  providerId: null,
  cwd: null,
  sessionId: null,
  messages: [],
  pendingPermissions: [],
};

const STATE_LABELS: Record<ConnectionState, string> = {
  Offline: "Offline",
  Starting: "Starting…",
  AuthRequired: "Auth required",
  Ready: "Ready",
  Working: "Working…",
  WaitingPermission: "Permission needed",
  Stalled: "Stalled",
  Error: "Error",
};

function stateTone(state: ConnectionState): "ok" | "warn" | "danger" | "idle" {
  if (state === "Ready") return "ok";
  if (state === "Starting" || state === "Working" || state === "WaitingPermission") return "warn";
  if (state === "Error" || state === "Stalled" || state === "AuthRequired") return "danger";
  return "idle";
}

// The header of a chat still being read shows what was last known, so switching chats does not flash "Offline".

interface ChatSessionProps {
  chat: string;
  /** The place inside the Chat tab where this chat's conversation is drawn. */
  slot: HTMLElement;
  windows: Record<string, ChatWindow>;
  onWindows: (windows: ChatWindow[]) => void;
  onWindowGone: (id: string) => void;
  /** Which windows have their place in this chat. */
  onOwned: (chat: string, windowIds: string[]) => void;
  onWindowTab: (window: WorkspaceWindowPayload) => void;
  onOpenAsTab: (window: ChatWindow) => void;
  onGrab: GrabWindow;
  tabIds: string[];
  shownIds: string[];
  onShowTab: (id: string) => void;
  theme: Theme;
  onToggleTheme: () => void;
  settingsOpen: boolean;
  onCloseSettings: () => void;
}

// Everything that belongs to one chat. Switching replaces it; tabs and windows outside it stay.
function ChatSession({ chat, slot, windows, onWindows, onWindowGone, onOwned, onWindowTab, onOpenAsTab, onGrab, tabIds, shownIds, onShowTab, theme, onToggleTheme, settingsOpen, onCloseSettings }: ChatSessionProps) {
  const [api] = useState(() => chatApi(chat));
  const [providers, setProviders] = useState<ProviderInfo[]>([]);
  const [session, setSession] = useState<SessionSnapshot>(EMPTY_SESSION);
  // Follow-ups queued for a window's agent end with the session that owned it.
  // Only this chat's windows: other chats' queues wait while they are not shown.
  const queuedForSession = useRef<{ sessionId: string; windowIds: string[] } | null>(null);
  useEffect(() => {
    if (!session.sessionId) return;
    const before = queuedForSession.current;
    if (before && before.sessionId !== session.sessionId) before.windowIds.forEach(forgetWindowQueues);
    const windowIds = session.messages.flatMap((m) => (m.windowId ? [m.windowId] : []));
    queuedForSession.current = { sessionId: session.sessionId, windowIds };
    onOwned(chat, windowIds);
  }, [session.sessionId, session.messages]);
  const [loaded, setLoaded] = useState(false);
  const [kept] = useState(() => keptChat(chat));
  const [providerId, setProviderId] = useState(kept.providerId ?? "");
  const [cwd, setCwd] = useState(kept.cwd ?? "");
  const [defaultCwd, setDefaultCwd] = useState("");
  const [draft, showDraft] = useState(kept.draft);
  const setDraft = useCallback((next: string | ((current: string) => string)) => {
    kept.draft = typeof next === "function" ? next(kept.draft) : next;
    kept.show?.(kept.draft);
  }, [kept]);
  useEffect(() => {
    kept.show = showDraft;
    showDraft(kept.draft);
    return () => leaveChat(kept);
  }, [kept]);
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const [modelBusy, setModelBusy] = useState(false);
  const [modelError, setModelError] = useState<string | null>(null);
  const [sseDisconnected, setSseDisconnected] = useState(false);
  const inputRef = useRef<HTMLTextAreaElement>(null);
  const hadDisconnectRef = useRef(false);
  const sessionEpochRef = useRef(0);
  const messagesRef = useRef<SessionMessage[]>([]);
  messagesRef.current = session.messages;
  const openingStateEpoch = useRef(0);
  const turnCompletedRef = useRef<(stopReason?: string, error?: string | null) => void>(() => {});
  const adoptSessionRef = useRef<() => void>(() => {});

  const handleSelectModel = async (modelId: string) => {
    setModelBusy(true);
    setModelError(null);
    try {
      const res = await api.setModel(modelId);
      setSession((current) => ({
        ...current,
        currentModelId: res.modelId,
        availableModels: res.availableModels ?? current.availableModels,
      }));
    } catch (err) {
      setModelError(err instanceof Error ? err.message : "Failed to switch model.");
    } finally {
      setModelBusy(false);
    }
  };

  const refreshSession = useCallback(async (reason: "connect" | "turn") => {
    let epoch = sessionEpochRef.current;
    let snapshot = await api.session();
    // Only retry a read overtaken by the stream's opening state. Ordinary
    // updates and new prompts must never trigger a replacement snapshot.
    if (reason === "connect" && epoch < openingStateEpoch.current) {
      epoch = sessionEpochRef.current;
      snapshot = await api.session();
    }
    if (sessionEpochRef.current === epoch) setSession(snapshot);
    setLoaded(true);
    return snapshot;
  }, []);

  const loadInitial = useCallback(async () => {
    try {
      const [health, snapshot] = await Promise.all([api.health(), refreshSession("connect")]);
      setProviders(health.providers);
      setDefaultCwd(health.defaultCwd ?? "");
      setProviderId((current) => current || snapshot.providerId || health.providers[0]?.id || "");
      setCwd((current) => current || snapshot.cwd || "");
      setError("");
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
      setLoaded(true);
    }
  }, [refreshSession]);

  useEffect(() => {
    void loadInitial();
  }, [loadInitial]);

  useEffect(() => onWindows(Object.values(session.windows ?? {})), [session.windows]);
  const shownWindows = useMemo(() => mergeWindows(windows, Object.values(session.windows ?? {})), [windows, session.windows]);

  useEffect(() => {
    const bump = () => {
      sessionEpochRef.current += 1;
    };
    let awaitingState = true;
    // Every chat hears about every window; only its own may outdate what it is reading.
    const mine = (id: string) => messagesRef.current.some((m) => m.windowId === id);
    return api.subscribeEvents({
      onOpen: () => {
        awaitingState = true;
        setSseDisconnected(false);
        // Window changes made while no stream was open are not replayed.
        void api.windows().then(onWindows).catch(() => {});
        if (hadDisconnectRef.current) {
          hadDisconnectRef.current = false;
          void refreshSession("connect").catch(() => {});
        }
      },
      onError: () => {
        hadDisconnectRef.current = true;
        setSseDisconnected(true);
      },
      onState: (data) => {
        bump();
        if (awaitingState) {
          openingStateEpoch.current = sessionEpochRef.current;
          awaitingState = false;
        }
        setSession((current) => applyStateEvent(current, data));
        // The host reports Working only after the new session exists.
        if (data.state === "Working") adoptSessionRef.current();
      },
      onTextChunk: (data) => {
        bump();
        setSession((current) => applyChunk(current, "assistant", data));
      },
      onThoughtChunk: (data) => {
        bump();
        setSession((current) => applyChunk(current, "thought", data));
      },
      onToolUpdate: (data) => {
        bump();
        setSession((current) => applyToolUpdate(current, data));
      },
      onPermissionRequested: (req) => {
        bump();
        setSession((current) => applyPermissionRequested(current, req));
      },
      onPermissionResolved: (data) => {
        bump();
        setSession((current) => applyPermissionResolved(current, data));
      },
      onTurnCompleted: (data) => {
        if (data.error) setError(data.error);
        turnCompletedRef.current(data.stopReason, data.error);
        adoptSessionRef.current();
        void refreshSession("turn").catch(() => {});
      },
      // The check adds a note to the chat after its turn has already completed.
      onWindowCheck: () => void refreshSession("turn").catch(() => {}),
      onWindowCreated: (win) => {
        bump();
        setSession((current) => applyWindowCreated(current, win));
      },
      onWindowPatched: (win) => {
        if (mine(win.id)) bump();
        onWindows([win]);
        setSession((current) => applyWindowPatched(current, win));
      },
      onWindowBumped: (data) => {
        bump();
        setSession((current) => applyWindowBumped(current, data));
      },
      onWindowClosed: (data) => {
        forgetWindowQueues(data.id);
        forgetWindowFacts(data.id);
        if (mine(data.id)) bump();
        onWindowGone(data.id);
        setSession((current) => applyWindowClosed(current, data));
      },
      onModelChanged: (data) => {
        bump();
        setSession((current) => applyModelChanged(current, data));
      },
      onWindowOpen: (data) => {
        bump();
        onWindowTab(data);
      },
      onWindowUpdate: (data) => {
        bump();
        onWindowTab(data);
      },
    });
  }, [refreshSession]);

  const runAction = async (work: () => Promise<void>) => {
    setBusy(true);
    setError("");
    try {
      await work();
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
    } finally {
      setBusy(false);
    }
  };

  const handleStart = () =>
    void runAction(async () => {
      queue.pause("session restarted");
      const next = await api.start({
        providerId: providerId || providers[0]?.id || "",
        cwd: cwd.trim() || ".",
      });
      setSession(next);
    });

  const handleStop = () =>
    void runAction(async () => {
      queue.pause("session stopped");
      const next = await api.stop();
      setSession(next);
    });

  const hasProvider = Boolean(providerId || providers[0]?.id);
  const canCompose =
    session.state === "Ready" ||
    session.state === "Working" ||
    session.state === "Stalled" ||
    session.state === "WaitingPermission" ||
    ((session.state === "Offline" || session.state === "Error") && hasProvider);
  const canSend = canCompose && !sseDisconnected;

  // A send from Offline or Error creates a session, and state events do not carry its id.
  const startingRef = useRef(false);
  const [starting, setStarting] = useState(false);
  const markStarting = (next: boolean) => {
    startingRef.current = next;
    setStarting(next);
  };
  const adoptStartedSession = () => {
    void api
      .session()
      .then(({ sessionId, providerId }) => {
        setSession((current) => ({ ...current, sessionId, providerId }));
        markStarting(false);
      })
      .catch(() => {});
  };
  adoptSessionRef.current = () => {
    if (startingRef.current) adoptStartedSession();
  };

  const sendPrompt = (text: string, onFail: () => void) => {
    sessionEpochRef.current += 1;
    openingStateEpoch.current = 0;
    const optimisticId = `user-${Date.now()}`;
    setError("");
    if (session.state === "Offline" || session.state === "Error") markStarting(true);
    setSession((current) => ({
      ...current,
      state: "Working",
      reason: null,
      pendingPermissions: [],
      // A send from Offline or Error starts a session with the picked provider.
      providerId:
        current.state === "Offline" || current.state === "Error"
          ? providerId || providers[0]?.id || null
          : current.providerId,
      messages: [
        ...current.messages,
        { id: optimisticId, role: "user", text, timestamp: new Date().toISOString() },
      ],
    }));

    const fail = (message: string) => {
      setError(message);
      onFail();
      markStarting(false);
      void refreshSession("turn").catch(() => {
        setSession((current) => ({
          ...current,
          state: current.state === "Working" ? "Ready" : current.state,
          messages: current.messages.filter((item) => item.id !== optimisticId),
        }));
      });
    };
    void api
      .prompt(text, {
        providerId: providerId || providers[0]?.id || undefined,
        cwd: cwd.trim() || ".",
      })
      .then((result) => {
        if (result.error) fail(result.error);
      })
      .catch((cause) => fail(cause instanceof Error ? cause.message : String(cause)));
  };

  const readSession = useCallback(() => refreshSession("turn"), [refreshSession]);
  const queue = useFollowUpQueue({ session, disconnected: sseDisconnected, starting, readSession, send: sendPrompt, saved: kept.queue });
  turnCompletedRef.current = queue.turnCompleted;

  const canCancel = isTurnActive(session.state);
  // Outside Ready a send must go straight through, so that it can restart a stopped session.
  const willQueue = canCancel || (queue.hasPending && session.state === "Ready");

  const handleSend = () => {
    const text = draft.trim();
    if (!text || !canCompose) return;
    if (willQueue) {
      // Until the chat is read back its session is unknown, and the text stays in the box.
      if (!session.sessionId && !starting) return;
      queue.add(text);
      setDraft("");
      return;
    }
    if (busy || !canSend) return;
    setDraft("");
    sendPrompt(text, () => setDraft((current) => (current ? `${text}\n${current}` : text)));
  };

  const handleCancel = () =>
    void runAction(async () => {
      queue.pause("turn cancelled");
      await api.cancel();
      setSession((current) => ({ ...current, pendingPermissions: [] }));
    });

  const handlePermission = (requestId: string, optionId: string | null) =>
    void runAction(async () => {
      await api.respondPermission(requestId, optionId);
      setSession((current) => ({
        ...current,
        pendingPermissions: current.pendingPermissions.filter((item) => item.requestId !== requestId),
      }));
    });

  const isRunning =
    session.state === "Ready" ||
    session.state === "Working" ||
    session.state === "WaitingPermission" ||
    session.state === "Starting" ||
    session.state === "Stalled";

  const known = loaded || session.state !== EMPTY_SESSION.state; // events can arrive before the first read
  if (known) kept.state = session.state;
  const shownState = known ? session.state : (kept.state ?? "Offline");

  const setup = {
    providers,
    providerId: (isRunning && session.providerId) || providerId,
    cwd: (isRunning && session.cwd) || cwd,
    defaultCwd,
    disabled: isRunning || busy,
    onProvider: (id: string) => setProviderId((kept.providerId = id)),
    onFolder: (path: string) => setCwd((kept.cwd = path)),
  };

  const bannerText =
    error ||
    // Starting, and a request waiting for you, are shown in the conversation itself.
    (session.state === "Starting" || (session.state === "WaitingPermission" && session.pendingPermissions.length > 0) ? "" : session.reason) ||
    (sseDisconnected ? "Live event stream disconnected. Reconnecting…" : "");

  return (
    <>
      <header className="topbar overlay-topbar">
        <div className="overlay-brand">
          <strong>Quixote</strong>
          <span
            className={`pill status-pill tone-${stateTone(shownState)}`}
            data-testid="connection-status"
            data-state={shownState}
            role="status"
            aria-live="polite"
          >
            <i className="dot" aria-hidden="true" />
            {STATE_LABELS[shownState]}
          </span>
        </div>

        <div className="overlay-controls">
          {/* No Start button: sending a message starts the session. */}
          {shownState !== "Offline" && shownState !== "Error" && shownState !== "AuthRequired" && (
            <button
              type="button"
              className="btn"
              data-testid="session-stop"
              disabled={busy || !known}
              onClick={() => {
                inputRef.current?.focus(); // this button disappears; keep keyboard focus
                void handleStop();
              }}
            >
              <Square size={14} /> Stop
            </button>
          )}
          <SettingsMenu
            theme={theme}
            onToggleTheme={onToggleTheme}
            models={session.availableModels}
            currentModelId={session.currentModelId}
            modelDisabled={modelBusy || session.state !== "Ready"}
            modelError={modelError}
            onSelectModel={handleSelectModel}
          />
        </div>
      </header>

      {bannerText && (
        <div className="banner error overlay-banner" data-testid="status-banner" role="alert">
          <span className="overlay-banner-text" title={bannerText}>
            {bannerText}
          </span>
          <div className="row">
            {canCancel && (
              <button type="button" className="btn" disabled={busy} onClick={handleCancel}>
                Cancel turn
              </button>
            )}
            {!isRunning && (
              <button type="button" className="btn" disabled={busy} onClick={() => {
                inputRef.current?.focus(); // Retry disappears once running; keep keyboard focus
                handleStart();
              }}>
                Retry
              </button>
            )}
            {error && (
              <button type="button" className="btn" onClick={() => setError("")}>
                Dismiss
              </button>
            )}
          </div>
        </div>
      )}

      {createPortal(
        <>
        <ChatPane
          session={session}
          loaded={loaded}
          queue={queue}
          draft={draft}
          setDraft={setDraft}
          inputRef={inputRef}
          busy={busy}
          canCompose={canCompose}
          canSend={canSend}
          canCancel={canCancel}
          willQueue={willQueue}
          onSend={handleSend}
          onStop={handleCancel}
          onPermission={handlePermission}
          windows={shownWindows}
          theme={theme}
          tabIds={tabIds}
          shownIds={shownIds}
          onOpenAsTab={onOpenAsTab}
          onGrab={onGrab}
          onShowTab={onShowTab}
          setup={<Setup {...setup} head="Select a provider and starting directory" />}
        />
        {settingsOpen && (
          <ChatSettings
            {...setup}
            onClose={() => {
              onCloseSettings();
              inputRef.current?.focus();
            }}
          />
        )}
        </>,
        slot,
      )}
    </>
  );
}

function tabPayload(win: ChatWindow): WorkspaceWindowPayload {
  const escaped = (text: string) => `<pre style="padding:16px;font-family:monospace;white-space:pre-wrap;">${text.replace(/</g, "&lt;")}</pre>`;
  return {
    id: win.id,
    title: win.title,
    kind: win.type === "html" ? "html" : "app",
    content:
      typeof win.payload?.html === "string"
        ? win.payload.html
        : escaped(typeof win.payload?.code === "string" ? win.payload.code : JSON.stringify(win.payload, null, 2)),
    frameUrl:
      win.type === "html"
        ? `/api/windows/${encodeURIComponent(win.id)}/frame${win.frameToken ? `?token=${encodeURIComponent(win.frameToken)}` : ""}`
        : undefined,
    updatedAt: win.updatedAt,
  };
}

export default function App() {
  const [chat, setChat] = useState(threadId ?? "");
  const [slot, setSlot] = useState<HTMLDivElement | null>(null);
  const dockRef = useRef<DockWorkspaceHandle>(null);
  const [theme, setTheme] = useState<Theme>(readInitialTheme);
  const [workspace, setWorkspace] = useState(createInitialWorkspaceState);
  const [showRequest, setShowRequest] = useState({ id: "", n: 0 });
  const [windows, setWindows] = useState<Record<string, ChatWindow>>({});
  const [shownIds, setShownIds] = useState<string[]>([]);
  const [tabsRestored, setTabsRestored] = useState(false);
  const [settingsFor, setSettingsFor] = useState<string | null>(null);
  const [splashPhase, setSplashPhase] = useState<"shown" | "entering" | "done">("shown");
  const workspaceRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (workspaceRef.current) workspaceRef.current.inert = splashPhase !== "done";
    if (splashPhase === "shown") {
      const t = window.setTimeout(() => setSplashPhase("entering"), 3000);
      return () => window.clearTimeout(t);
    }
    if (splashPhase === "entering") {
      const t = window.setTimeout(() => setSplashPhase("done"), 550);
      return () => window.clearTimeout(t);
    }
    if (splashPhase === "done") {
      workspaceRef.current?.querySelector<HTMLElement>('[data-testid="chat-input"]')?.focus();
    }
  }, [splashPhase]); // "" is the first chat's id

  useEffect(() => {
    document.documentElement.dataset.theme = theme;
  }, [theme]);

  const toggleTheme = () => {
    const next: Theme = theme === "dark" ? "light" : "dark";
    setTheme(next);
    try {
      window.localStorage.setItem(THEME_STORAGE_KEY, next);
    } catch {
      // Ignore storage access errors.
    }
  };

  const openChat = useCallback((id: string) => {
    pinThread(id);
    setChat(id);
  }, []);
  const addWindows = useCallback((incoming: ChatWindow[]) => setWindows((current) => mergeWindows(current, incoming)), []);
  const windowGone = useCallback((id: string) => setWindows((current) => closeWindowRecord(current, id)), []);
  // Going back to the chat means the chat the window came from, which may not be the one on screen.
  const owners = useRef<Record<string, string>>({});
  const shownChat = useRef(chat);
  shownChat.current = chat;
  const noteOwned = useCallback((owner: string, ids: string[]) => ids.forEach((id) => (owners.current[id] = owner)), []);
  const openWindowTab = useCallback((data: WorkspaceWindowPayload) => {
    if (data.displayMode === "inline") return;
    setWorkspace((current) =>
      openOrUpdateWorkspaceWindow(current, data, { activate: data.displayMode !== "inline+tab" }),
    );
  }, []);

  // Which tabs are open survives a page reload. Only ids are kept: the content comes from the host again.
  useEffect(() => {
    let retry = 0;
    const restore = async () => {
      try {
        const list = await pageApi.windows();
        addWindows(list);
        const saved = JSON.parse(window.sessionStorage.getItem(TABS_STORAGE_KEY) ?? "null");
        owners.current = { ...saved?.owners, ...owners.current };
        for (const id of (saved?.ids ?? []) as string[]) {
          const win = list.find((w) => w.id === id);
          if (win && win.status !== "closed") handleOpenChatWindowAsTab(win, false, saved.floats?.[id]);
        }
        // Chat is where a page starts anyway; choosing it again would cover a window opened meanwhile.
        if (saved?.ids.includes(saved.active))
          setWorkspace((current) =>
            current.windows.some((w) => w.id === saved.active) ? { ...current, activeWindowId: saved.active } : current,
          );
        setTabsRestored(true);
      } catch {
        // Saving now would wipe the tabs still to be restored.
        retry = window.setTimeout(() => void restore(), 2000);
      }
    };
    void restore();
    return () => window.clearTimeout(retry);
  }, []);

  useEffect(() => {
    if (!tabsRestored) return;
    const open = workspace.windows.filter((w) => !w.isPinned);
    const ids = open.map((w) => w.id);
    const owned = Object.fromEntries(ids.flatMap((id) => (id in owners.current ? [[id, owners.current[id]]] : [])));
    const floats = Object.fromEntries(open.flatMap((w) => (w.float ? [[w.id, w.float]] : [])));
    try {
      window.sessionStorage.setItem(TABS_STORAGE_KEY, JSON.stringify({ ids, active: workspace.activeWindowId, floats, owners: owned }));
    } catch {
      // Ignore storage access errors.
    }
  }, [tabsRestored, workspace]);

  // Closing a tab removes the focused button, so hand focus to what took its place.
  const windowCount = useRef(workspace.windows.length);
  const returningId = useRef<string | null>(null);
  useEffect(() => {
    const closed = workspace.windows.length < windowCount.current;
    windowCount.current = workspace.windows.length;
    if (!closed) return;
    const returned = returningId.current;
    returningId.current = null;
    // Wait for the layout to remove the tab and show what took its place.
    // Two frames: the chat is mounted again only after the layout reports it visible.
    // A chat that was not on screen has to be read first, so wait up to two seconds for the window's place in it.
    const giveUp = performance.now() + (returned && owners.current[returned] !== undefined ? 2000 : 0);
    const before = document.activeElement;
    const settle = () => {
      const now = document.activeElement;
      const movedOn = now !== before && now !== document.body; // the user is already doing something else
      const card = returned && document.querySelector<HTMLElement>(`[data-testid="chat-window:${CSS.escape(returned)}"]`);
      if (card) {
        const still = window.matchMedia("(prefers-reduced-motion: reduce)").matches;
        card.scrollIntoView({ block: "nearest", behavior: still ? "auto" : "smooth" });
        if (movedOn) return;
        return card.querySelector<HTMLElement>(`[data-testid="window-fold:${CSS.escape(returned)}"]`)?.focus({ preventScroll: true });
      }
      if (performance.now() < giveUp) return void requestAnimationFrame(settle);
      if (movedOn) return;
      if (workspace.windows.length === 1) return document.querySelector<HTMLElement>(".chat-composer-input")?.focus();
      document
        .querySelector(`[data-testid="workspace-tab-${CSS.escape(workspace.activeWindowId)}"]`)
        ?.closest<HTMLElement>('[role="tab"]')
        ?.focus();
    };
    requestAnimationFrame(() => requestAnimationFrame(settle));
  }, [workspace.windows.length]);

  // Open tabs follow the agent: a renamed window is renamed, a closed one leaves.
  useEffect(() => {
    setWorkspace((current) =>
      current.windows.reduce((next, tab) => {
        const live = windows?.[tab.id];
        if (live?.status === "closed") return closeWorkspaceWindow(next, tab.id);
        if (!live || live.title === tab.title) return next;
        return { ...next, windows: next.windows.map((w) => (w.id === tab.id ? { ...w, title: live.title } : w)) };
      }, current),
    );
  }, [windows]);

  const handleSelectWorkspaceWindow = (id: string) => {
    setWorkspace((current) => ({ ...current, activeWindowId: id }));
  };

  const handleShowTab = (id: string) => {
    handleSelectWorkspaceWindow(id);
    setShowRequest((current) => ({ id, n: current.n + 1 }));
  };

  const handleCloseWorkspaceWindow = (id: string) => {
    setWorkspace((current) => closeWorkspaceWindow(current, id));
  };

  const handleReturnWindowToChat = useCallback(async (id: string, byUser: boolean) => {
    if (!byUser) return setWorkspace((current) => closeWorkspaceWindow(current, id));
    let owner: string | undefined = owners.current[id];
    if (owner !== undefined && owner !== shownChat.current) {
      // The host moves the windows of a deleted chat to the default one.
      const known = await pageApi.threads().catch(() => null);
      if (known && !known.threads.some((t) => t.id === owner)) owners.current[id] = owner = known.defaultThreadId;
    }
    returningId.current = id;
    if (owner !== undefined && owner !== shownChat.current) openChat(owner);
    setWorkspace((current) => ({ ...closeWorkspaceWindow(current, id), activeWindowId: CHAT_WINDOW_ID })); // another tab may cover the chat
  }, []);

  const latestWindows = useRef(windows);
  latestWindows.current = windows;
  const handleFloat = useCallback((id: string, float: WindowFloat | undefined) => {
    const win = latestWindows.current[id];
    setWorkspace((current) => {
      if (current.windows.some((w) => w.id === id))
        return { ...current, windows: current.windows.map((w) => (w.id === id ? { ...w, float } : w)) };
      return win && win.status !== "closed" ? openOrUpdateWorkspaceWindow(current, { ...tabPayload(win), float }, { activate: false }) : current;
    });
  }, []);
  const handleGrab = useCallback<GrabWindow>((...args) => dockRef.current?.grab(...args), []);

  const renderPooledWindowBody = useCallback(
    (win: ChatWindow, props: PoolBodyProps) => {
      const Renderer = resolveWindowRenderer(win.type);
      return (
        <WindowErrorBoundary resetKey={`${win.type}:${win.version}`} fallback={<JsonFallbackRenderer window={win} theme={theme} />}>
        <Renderer
          window={win}
          theme={theme}
          mode={props.mode}
          isFullscreen={props.mode === "fullscreen"}
          reloadSeq={props.reloadSeq}
          onEscape={props.onEscape}
        />
        </WindowErrorBoundary>
      );
    },
    [theme],
  );

  function handleOpenChatWindowAsTab(win: ChatWindow, activate = true, float?: WindowFloat) {
    setWorkspace((current) => openOrUpdateWorkspaceWindow(current, { ...tabPayload(win), float }, { activate }));
  }

  return (
    <WindowPoolProvider windows={windows} renderWindowBody={renderPooledWindowBody}>
      <div className="overlay-shell">
        {slot && (
          <PrivilegedChatWindow threadId={chat}>
            <ChatSession
              key={chat}
              chat={chat}
              slot={slot}
              windows={windows}
              onWindows={addWindows}
              onWindowGone={windowGone}
              onOwned={noteOwned}
              onWindowTab={openWindowTab}
              onOpenAsTab={handleOpenChatWindowAsTab}
              onGrab={handleGrab}
              tabIds={workspace.windows.map((w) => w.id)}
              shownIds={shownIds}
              onShowTab={handleShowTab}
              theme={theme}
              onToggleTheme={toggleTheme}
              settingsOpen={settingsFor === chat}
              onCloseSettings={() => setSettingsFor(null)}
            />
          </PrivilegedChatWindow>
        )}

        <div
          ref={workspaceRef}
          className={`workspace-body${splashPhase === "shown" ? " splash-pending" : splashPhase === "entering" ? " splash-entering" : ""}`}
          data-testid="workspace-body"
        >
          <DockWorkspace
            ref={dockRef}
            windows={workspace.windows}
            activeWindowId={workspace.activeWindowId}
            onSelectWindow={handleSelectWorkspaceWindow}
            onCloseWindow={handleCloseWorkspaceWindow}
            onReturnToChat={handleReturnWindowToChat}
            onFloat={handleFloat}
            onShown={setShownIds}
            floatWidth={(id) => readWindowOptions(windows[id]?.payload).width}
            returnableWindowIds={Object.keys(windows)}
            chat={
              <PrivilegedChatWindow threadId={chat}>
                <ChatShell chat={chat} onOpen={openChat} slotRef={setSlot} onSettings={setSettingsFor} />
              </PrivilegedChatWindow>
            }
            renderWindow={(win, view) => (
              <SubwindowRunner
                window={win}
                live={windows[win.id]}
                theme={theme}
                {...view}
                onGrab={handleGrab}
                onClose={handleCloseWorkspaceWindow}
                showRequest={showRequest.id === win.id ? showRequest.n : 0}
              />
            )}
          />
        </div>
        {splashPhase !== "done" && (
          <div
            className={`splash-screen${splashPhase === "entering" ? " entering" : ""}`}
            data-testid="splash-screen"
          >
            <button
              type="button"
              className="splash-wordmark"
              onClick={() => setSplashPhase((p) => (p === "shown" ? "entering" : p))}
            >
              quixote
            </button>
          </div>
        )}
      </div>
    </WindowPoolProvider>
  );
}
