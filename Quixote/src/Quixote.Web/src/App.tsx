import { ChatList } from "./ChatList";
import { keptChat, leaveChat } from "./keptChat";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { Square } from "lucide-react";
import { ActivityStack, ThinkingIndicator } from "./ActivityStack";
import { forgetWindowQueues } from "./WindowAgentPanel";
import { createPortal } from "react-dom";
import { api as pageApi, chatApi, pinThread, threadId } from "./api";
import { FollowUpQueue } from "./FollowUpQueue";
import { isTurnActive, useFollowUpQueue } from "./useFollowUpQueue";
import { ComposerSendButton, MessageItem, PermissionCard } from "./ChatParts";
import { SettingsMenu } from "./SettingsMenu";
import { SubwindowRunner } from "./SubwindowRunner";
import { DockWorkspace } from "./DockWorkspace";
import { PrivilegedChatWindow } from "./windows/chat";
import {
  closeWorkspaceWindow,
  createInitialWorkspaceState,
  openOrUpdateWorkspaceWindow,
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
  groupTranscriptItems,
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

interface ChatSessionProps {
  chat: string;
  /** The place inside the Chat tab where this chat's conversation is drawn. */
  slot: HTMLElement;
  windows: Record<string, ChatWindow>;
  onWindows: (windows: ChatWindow[]) => void;
  onWindowGone: (id: string) => void;
  onWindowTab: (window: WorkspaceWindowPayload) => void;
  onOpenAsTab: (window: ChatWindow) => void;
  tabIds: string[];
  onShowTab: (id: string) => void;
  theme: Theme;
  onToggleTheme: () => void;
}

// Everything that belongs to one chat. Switching replaces it; tabs and windows outside it stay.
function ChatSession({ chat, slot, windows, onWindows, onWindowGone, onWindowTab, onOpenAsTab, tabIds, onShowTab, theme, onToggleTheme }: ChatSessionProps) {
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
    queuedForSession.current = {
      sessionId: session.sessionId,
      windowIds: session.messages.flatMap((m) => (m.windowId ? [m.windowId] : [])),
    };
  }, [session.sessionId, session.messages]);
  const [providerId, setProviderId] = useState("");
  const [cwd, setCwd] = useState("");
  const [defaultCwd, setDefaultCwd] = useState("");
  const [kept] = useState(() => keptChat(chat));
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
  const listRef = useRef<HTMLDivElement>(null);
  const stickToBottomRef = useRef(true);
  const scrollTopRef = useRef(0);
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

  const lastMessage = session.messages[session.messages.length - 1];
  const lastMessageLength = lastMessage?.text.length ?? 0;
  const lastWindowVersion =
    lastMessage?.role === "window" && lastMessage.windowId
      ? (shownWindows[lastMessage.windowId]?.version ?? 0)
      : 0;

  const handleThreadScroll = () => {
    const el = listRef.current;
    if (!el || !el.clientHeight) return; // hidden behind a tab: its numbers mean nothing
    scrollTopRef.current = el.scrollTop;
    stickToBottomRef.current = el.scrollHeight - el.scrollTop - el.clientHeight < 80;
  };

  useEffect(() => {
    const el = listRef.current;
    if (!el) return;
    if (stickToBottomRef.current) el.scrollTop = el.scrollHeight;
  }, [
    session.messages.length,
    lastMessageLength,
    lastWindowVersion,
    session.pendingPermissions.length,
    session.state,
  ]);

  useEffect(() => {
    const el = inputRef.current;
    if (!el) return;
    el.style.height = "40px";
    if (el.scrollHeight) el.style.height = `${Math.min(el.scrollHeight, 160)}px`;
  }, [draft]);

  // Coming back from a tab: newest messages if you were at the bottom, else where you were reading.
  useEffect(() => {
    const el = listRef.current;
    if (!el) return;
    let hidden = false;
    const observer = new ResizeObserver(() => {
      if (hidden && el.clientHeight) el.scrollTop = stickToBottomRef.current ? el.scrollHeight : scrollTopRef.current;
      hidden = !el.clientHeight;
    });
    observer.observe(el);
    return () => observer.disconnect();
  }, []);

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

  const bannerText =
    error ||
    (session.state === "WaitingPermission" && session.pendingPermissions.length > 0
      ? "Permission needed"
      : session.reason) ||
    (sseDisconnected ? "Live event stream disconnected. Reconnecting…" : "");

  const transcriptItems = useMemo(() => groupTranscriptItems(session.messages), [session.messages]);
  const lastTranscriptItem = transcriptItems[transcriptItems.length - 1];
  const showStandaloneThinking =
    session.state === "Working" && lastTranscriptItem?.kind !== "activity";

  const chatPane = (
    <>
            <main
              className="chat-thread"
              data-testid="message-list"
              ref={listRef}
              onScroll={handleThreadScroll}
            >
        {session.messages.length === 0 && !showStandaloneThinking && (
          <div className="empty">
            {session.state === "Ready"
              ? "Session ready. Send a prompt below."
              : "Send a prompt below to begin."}
          </div>
        )}

        {transcriptItems.map((item, idx) => {
          if (item.kind === "activity") {
            const isTrailing = idx === transcriptItems.length - 1;
            const isTrailingWorking = session.state === "Working" && isTrailing;
            const isTrailingActive =
              isTrailing &&
              (session.state === "Working" ||
                session.state === "WaitingPermission" ||
                session.state === "Stalled");
            return (
              <ActivityStack
                key={`activity:${item.id}`}
                id={item.id}
                items={item.items}
                isWorking={isTrailingWorking}
                isActiveTurn={isTrailingActive}
                highlightLatestThought={
                  isTrailing &&
                  session.state === "WaitingPermission" &&
                  session.pendingPermissions.length > 0
                }
              />
            );
          }
          return (
            <MessageItem
              key={item.message.id}
              message={item.message}
              windows={shownWindows}
              theme={theme}
              isSystemNote={item.isSystemNote}
              onOpenAsTab={onOpenAsTab}
              tabIds={tabIds}
              onShowTab={onShowTab}
            />
          );
        })}

        {showStandaloneThinking && <ThinkingIndicator />}

        {session.pendingPermissions.map((permission) => (
          <PermissionCard
            key={permission.requestId}
            permission={permission}
            disabled={busy}
            onPick={(optionId) => handlePermission(permission.requestId, optionId)}
          />
        ))}
      </main>

      <footer className="composer" data-testid="chat-composer">
        <FollowUpQueue
          items={queue.items}
          paused={queue.paused}
          sessionId={session.sessionId}
          state={session.state}
          canEdit={canCompose && !draft.trim()}
          onSend={(id) => {
            queue.sendNow(id);
            inputRef.current?.focus();
          }}
          onRemove={(id) => {
            queue.remove(id);
            inputRef.current?.focus();
          }}
          onEdit={(item) => {
            queue.remove(item.id);
            setDraft(item.text);
            inputRef.current?.focus();
          }}
          onResume={() => {
            queue.resume();
            inputRef.current?.focus();
          }}
        />
        <div className="composer-card">
          <textarea
            ref={inputRef}
            className="composer-input chat-composer-input"
            data-testid="chat-input"
            aria-label="Prompt"
            rows={1}
            value={draft}
            placeholder={canSend ? "Ask anything…" : "Draft now, send once connected"}
            onChange={(event) => setDraft(event.target.value)}
            onKeyDown={(event) => {
              if (event.key === "Enter" && !event.shiftKey && !event.nativeEvent.isComposing) {
                event.preventDefault();
                handleSend();
              }
            }}
          />
          <div className="composer-bar">
            <span className="composer-hint">
              {willQueue ? "Enter to queue" : "Enter to send"} · Shift+Enter for newline
            </span>
            <div className="composer-actions">
              <ComposerSendButton
                mode={canCancel && !draft.trim() ? "stop" : "send"}
                sendLabel={!willQueue ? "Send" : queue.paused ? "Add to queue" : "Queue follow-up"}
                disabled={
                  canCancel && !draft.trim()
                    ? busy
                    : !draft.trim() || (willQueue ? !canCompose : busy || !canSend)
                }
                onSend={handleSend}
                onStop={handleCancel}
              />
            </div>
          </div>
        </div>
      </footer>
    </>
  );

  return (
    <>
      <header className="topbar overlay-topbar">
        <div className="overlay-brand">
          <strong>Quixote</strong>
          <span
            className={`pill status-pill tone-${stateTone(session.state)}`}
            data-testid="connection-status"
            data-state={session.state}
            role="status"
            aria-live="polite"
          >
            <i className="dot" aria-hidden="true" />
            {STATE_LABELS[session.state]}
          </span>
        </div>

        <div className="overlay-controls">
          <select
            className="input compact-input"
            aria-label="Provider"
            data-testid="provider-select"
            title={providers.find((provider) => provider.id === providerId)?.displayName || providerId || "Provider"}
            value={(isRunning && session.providerId) || providerId}
            disabled={isRunning || busy}
            onChange={(event) => setProviderId(event.target.value)}
          >
            {providers.map((provider) => (
              <option key={provider.id} value={provider.id}>
                {provider.displayName}
              </option>
            ))}
          </select>

          <input
            className="input compact-input cwd-input"
            aria-label="Working directory"
            data-testid="cwd-input"
            title={cwd && cwd !== "." ? cwd : `Working directory: ${defaultCwd || "."}`}
            placeholder={defaultCwd.split(/[\\/]/).filter(Boolean).pop() ?? "Working directory (.)"}
            value={cwd}
            disabled={isRunning || busy}
            onChange={(event) => setCwd(event.target.value)}
          />

          {/* No Start button: sending a message starts the session. */}
          {isRunning && (
            <button
              type="button"
              className="btn"
              data-testid="session-stop"
              disabled={busy}
              onClick={() => {
                inputRef.current?.focus(); // this button disappears; keep keyboard focus
                void handleStop();
              }}
            >
              <Square size={14} /> Stop
            </button>
          )}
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

      {createPortal(chatPane, slot)}

      <SettingsMenu
        theme={theme}
        onToggleTheme={onToggleTheme}
        models={session.availableModels}
        currentModelId={session.currentModelId}
        modelDisabled={modelBusy || session.state !== "Ready"}
        modelError={modelError}
        onSelectModel={handleSelectModel}
      />
    </>
  );
}

export default function App() {
  const [chat, setChat] = useState(threadId ?? "");
  const [slot, setSlot] = useState<HTMLDivElement | null>(null);
  const [theme, setTheme] = useState<Theme>(readInitialTheme);
  const [workspace, setWorkspace] = useState(createInitialWorkspaceState);
  const [showRequest, setShowRequest] = useState({ id: "", n: 0 });
  const [windows, setWindows] = useState<Record<string, ChatWindow>>({});
  const [tabsRestored, setTabsRestored] = useState(false);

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
        for (const id of (saved?.ids ?? []) as string[]) {
          const win = list.find((w) => w.id === id);
          if (win && win.status !== "closed") handleOpenChatWindowAsTab(win, false);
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
    const ids = workspace.windows.filter((w) => !w.isPinned).map((w) => w.id);
    try {
      window.sessionStorage.setItem(TABS_STORAGE_KEY, JSON.stringify({ ids, active: workspace.activeWindowId }));
    } catch {
      // Ignore storage access errors.
    }
  }, [tabsRestored, workspace]);

  // Closing a tab removes the focused button, so hand focus to what took its place.
  const windowCount = useRef(workspace.windows.length);
  useEffect(() => {
    const closed = workspace.windows.length < windowCount.current;
    windowCount.current = workspace.windows.length;
    if (!closed) return;
    // Wait for the layout to remove the tab and show what took its place.
    // Two frames: the chat is mounted again only after the layout reports it visible.
    requestAnimationFrame(() => requestAnimationFrame(() => {
      if (workspace.windows.length === 1) return document.querySelector<HTMLElement>(".chat-composer-input")?.focus();
      document
        .querySelector(`[data-testid="workspace-tab-${CSS.escape(workspace.activeWindowId)}"]`)
        ?.closest<HTMLElement>('[role="tab"]')
        ?.focus();
    }));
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

  function handleOpenChatWindowAsTab(win: ChatWindow, activate = true) {
    const htmlContent =
      typeof win.payload?.html === "string"
        ? win.payload.html
        : typeof win.payload?.code === "string"
          ? `<pre style="padding:16px;font-family:monospace;white-space:pre-wrap;">${win.payload.code.replace(/</g, "&lt;")}</pre>`
          : `<pre style="padding:16px;font-family:monospace;white-space:pre-wrap;">${JSON.stringify(win.payload, null, 2).replace(/</g, "&lt;")}</pre>`;
    setWorkspace((current) =>
      openOrUpdateWorkspaceWindow(
        current,
        {
          id: win.id,
          title: win.title,
          kind: win.type === "html" ? "html" : "app",
          content: htmlContent,
          frameUrl:
            win.type === "html"
              ? `/api/windows/${encodeURIComponent(win.id)}/frame${win.frameToken ? `?token=${encodeURIComponent(win.frameToken)}` : ""}`
              : undefined,
          updatedAt: win.updatedAt,
        },
        { activate },
      ),
    );
  }

  return (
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
            onWindowTab={openWindowTab}
            onOpenAsTab={handleOpenChatWindowAsTab}
            tabIds={workspace.windows.map((w) => w.id)}
            onShowTab={handleShowTab}
            theme={theme}
            onToggleTheme={toggleTheme}
          />
        </PrivilegedChatWindow>
      )}

      <div className="workspace-body" data-testid="workspace-body">
        <DockWorkspace
          windows={workspace.windows}
          activeWindowId={workspace.activeWindowId}
          onSelectWindow={handleSelectWorkspaceWindow}
          onCloseWindow={handleCloseWorkspaceWindow}
          chat={
            <PrivilegedChatWindow threadId={chat}>
              <ChatList onOpen={openChat} />
              <div className="chat-main" ref={setSlot} />
            </PrivilegedChatWindow>
          }
          renderWindow={(win) => <SubwindowRunner window={win} live={windows[win.id]} theme={theme} onClose={handleCloseWorkspaceWindow} showRequest={showRequest.id === win.id ? showRequest.n : 0} />}
        />
      </div>
    </div>
  );
}
