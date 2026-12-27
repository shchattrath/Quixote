import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { Activity, ArrowUp, MessageSquare, Play, RotateCw, Square } from "lucide-react";
import { ActivityStack, ThinkingIndicator } from "./ActivityStack";
import { api } from "./api";
import { FollowUpQueue } from "./FollowUpQueue";
import { isTurnActive, useFollowUpQueue } from "./useFollowUpQueue";
import { ChatWindowCard } from "./ChatWindowCard";
import { MarkdownContent } from "./MarkdownContent";
import { SettingsMenu } from "./SettingsMenu";
import { SidebarSection } from "./SidebarSection";
import { SubwindowRunner } from "./SubwindowRunner";
import { WorkspaceTabs } from "./WorkspaceTabs";
import {
  clampSplitRatio,
  closeWorkspaceWindow,
  createInitialWorkspaceState,
  openOrUpdateWorkspaceWindow,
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
  applyWindowPatched,
  groupTranscriptItems,
  pickAllowOptionId,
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

export default function App() {
  const [providers, setProviders] = useState<ProviderInfo[]>([]);
  const [session, setSession] = useState<SessionSnapshot>(EMPTY_SESSION);
  const [providerId, setProviderId] = useState("");
  const [cwd, setCwd] = useState("");
  const [draft, setDraft] = useState("");
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const [modelBusy, setModelBusy] = useState(false);
  const [modelError, setModelError] = useState<string | null>(null);
  const [workspace, setWorkspace] = useState(createInitialWorkspaceState);
  const workspaceBodyRef = useRef<HTMLDivElement>(null);
  const [sseDisconnected, setSseDisconnected] = useState(false);
  const [theme, setTheme] = useState<Theme>(readInitialTheme);
  const listRef = useRef<HTMLDivElement>(null);
  const stickToBottomRef = useRef(true);
  const inputRef = useRef<HTMLTextAreaElement>(null);
  const hadDisconnectRef = useRef(false);
  const sessionEpochRef = useRef(0);
  const openingStateEpoch = useRef(0);
  const turnCompletedRef = useRef<(stopReason?: string, error?: string | null) => void>(() => {});
  const adoptSessionRef = useRef<() => void>(() => {});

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

  useEffect(() => {
    const bump = () => {
      sessionEpochRef.current += 1;
    };
    let awaitingState = true;
    return api.subscribeEvents({
      onOpen: () => {
        awaitingState = true;
        setSseDisconnected(false);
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
      onWindowCreated: (win) => {
        bump();
        setSession((current) => applyWindowCreated(current, win));
      },
      onWindowPatched: (win) => {
        bump();
        setSession((current) => applyWindowPatched(current, win));
      },
      onWindowClosed: (data) => {
        bump();
        setSession((current) => applyWindowClosed(current, data));
      },
      onModelChanged: (data) => {
        bump();
        setSession((current) => applyModelChanged(current, data));
      },
      onWindowOpen: (data) => {
        bump();
        if (data.displayMode === "inline") return;
        setWorkspace((current) =>
          openOrUpdateWorkspaceWindow(current, data, {
            activate: data.displayMode !== "inline+tab",
          }),
        );
      },
      onWindowUpdate: (data) => {
        bump();
        if (data.displayMode === "inline") return;
        setWorkspace((current) =>
          openOrUpdateWorkspaceWindow(current, data, {
            activate: data.displayMode !== "inline+tab",
          }),
        );
      },
    });
  }, [refreshSession]);

  const lastMessage = session.messages[session.messages.length - 1];
  const lastMessageLength = lastMessage?.text.length ?? 0;
  const lastWindowVersion =
    lastMessage?.role === "window" && lastMessage.windowId
      ? (session.windows?.[lastMessage.windowId]?.version ?? 0)
      : 0;

  const handleThreadScroll = () => {
    const el = listRef.current;
    if (!el) return;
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
    el.style.height = `${Math.min(el.scrollHeight, 160)}px`;
  }, [draft]);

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
  const queue = useFollowUpQueue({ session, disconnected: sseDisconnected, starting, readSession, send: sendPrompt });
  turnCompletedRef.current = queue.turnCompleted;

  const canCancel = isTurnActive(session.state);
  // Outside Ready a send must go straight through, so that it can restart a stopped session.
  const willQueue = canCancel || (queue.hasPending && session.state === "Ready");

  const handleSend = () => {
    const text = draft.trim();
    if (!text || !canCompose) return;
    if (willQueue) {
      queue.add(text);
      setDraft("");
      return;
    }
    if (busy) return;
    setDraft("");
    sendPrompt(text, () => setDraft((current) => current || text));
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

  const handleAllowAll = (permission: PermissionRequest) =>
    void runAction(async () => {
      const allowOptionId = pickAllowOptionId(permission.options);
      if (!allowOptionId) return;
      await api.respondPermission(permission.requestId, allowOptionId, true);
      setSession((current) => ({
        ...current,
        pendingPermissions: current.pendingPermissions.filter(
          (item) => item.requestId !== permission.requestId,
        ),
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

  const activeWorkspaceWindow =
    workspace.windows.find((w) => w.id === workspace.activeWindowId) ?? workspace.windows[0];
  const splitSubwindow =
    activeWorkspaceWindow.kind !== "chat"
      ? activeWorkspaceWindow
      : workspace.windows.find((w) => w.kind !== "chat") ?? null;

  const handleSelectWorkspaceWindow = (id: string) => {
    setWorkspace((current) => ({ ...current, activeWindowId: id }));
  };

  const handleCloseWorkspaceWindow = (id: string) => {
    setWorkspace((current) => closeWorkspaceWindow(current, id));
  };

  const handleToggleSplitView = () => {
    setWorkspace((current) => ({ ...current, splitView: !current.splitView }));
  };

  const handleOpenChatWindowAsTab = (win: ChatWindow) => {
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
        { activate: true },
      ),
    );
  };

  const handleSplitDividerPointerDown = (event: React.PointerEvent<HTMLDivElement>) => {
    event.preventDefault();
    const container = workspaceBodyRef.current;
    if (!container) return;

    const onPointerMove = (moveEvent: PointerEvent) => {
      const rect = container.getBoundingClientRect();
      if (rect.width <= 0) return;
      const ratio = clampSplitRatio((moveEvent.clientX - rect.left) / rect.width);
      setWorkspace((current) => ({ ...current, splitRatio: ratio }));
    };

    const onPointerUp = () => {
      window.removeEventListener("pointermove", onPointerMove);
      window.removeEventListener("pointerup", onPointerUp);
    };

    window.addEventListener("pointermove", onPointerMove);
    window.addEventListener("pointerup", onPointerUp);
  };

  return (
    <div className="overlay-shell">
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
            value={providerId}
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
            title={cwd || "Working directory (.)"}
            placeholder="Working directory (.)"
            value={cwd}
            disabled={isRunning || busy}
            onChange={(event) => setCwd(event.target.value)}
          />

          {isRunning ? (
            <button
              type="button"
              className="btn"
              data-testid="session-stop"
              disabled={busy}
              onClick={handleStop}
            >
              <Square size={14} /> Stop
            </button>
          ) : (
            <button
              type="button"
              className="btn primary"
              data-testid="session-start"
              disabled={busy || (!providerId && providers.length === 0)}
              onClick={handleStart}
            >
              {session.state === "Error" ? <RotateCw size={14} /> : <Play size={14} />}
              {session.state === "Error" ? "Retry" : "Start"}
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
              <button type="button" className="btn" disabled={busy} onClick={handleStart}>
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

      <WorkspaceTabs
        windows={workspace.windows}
        activeWindowId={workspace.activeWindowId}
        splitView={workspace.splitView}
        onSelectWindow={handleSelectWorkspaceWindow}
        onCloseWindow={handleCloseWorkspaceWindow}
        onToggleSplitView={handleToggleSplitView}
      />

      <div
        ref={workspaceBodyRef}
        className={`workspace-body ${workspace.splitView && splitSubwindow ? "is-split" : ""}`}
        data-testid="workspace-body"
      >
        {(workspace.splitView || activeWorkspaceWindow.kind === "chat") && (
          <aside className="workspace-sidebar" data-testid="workspace-sidebar" aria-label="Workspace sidebar">
          <SidebarSection
            id="conversations"
            title="Conversations"
            icon={<MessageSquare size={13} />}
            badge={workspace.windows.filter((w) => w.kind === "chat").length}
            defaultOpen
          >
            <div className="sidebar-list">
              {workspace.windows
                .filter((w) => w.kind === "chat")
                .map((win) => (
                  <button
                    key={win.id}
                    type="button"
                    className={`sidebar-item ${win.id === workspace.activeWindowId ? "is-active" : ""}`}
                    onClick={() => handleSelectWorkspaceWindow(win.id)}
                  >
                    <span className="sidebar-item-label">{win.title}</span>
                    <span className="sidebar-item-meta">{win.kind}</span>
                  </button>
                ))}
            </div>
          </SidebarSection>

          <SidebarSection
            id="status"
            title="Status Tracker"
            icon={<Activity size={13} />}
            badge={STATE_LABELS[session.state]}
            defaultOpen
          >
            <div className="sidebar-status-grid">
              <div className="sidebar-status-row">
                <span className="sidebar-status-key">State</span>
                <span className="sidebar-status-val">{STATE_LABELS[session.state]}</span>
              </div>
              <div className="sidebar-status-row">
                <span className="sidebar-status-key">Provider</span>
                <span className="sidebar-status-val">
                  {providers.find((p) => p.id === (session.providerId || providerId))?.displayName ||
                    session.providerId ||
                    providerId ||
                    "None"}
                </span>
              </div>
              <div className="sidebar-status-row">
                <span className="sidebar-status-key">Subwindows</span>
                <span className="sidebar-status-val">
                  {workspace.windows.filter((w) => w.kind !== "chat").length}
                </span>
              </div>
            </div>
          </SidebarSection>
        </aside>
        )}
        {(workspace.splitView || activeWorkspaceWindow.kind === "chat") && (
          <div
            className="workspace-chat-pane"
            style={
              workspace.splitView && splitSubwindow
                ? { width: `calc(${workspace.splitRatio * 100}% - 3px)` }
                : undefined
            }
          >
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
              windows={session.windows}
              theme={theme}
              isSystemNote={item.isSystemNote}
              onOpenAsTab={handleOpenChatWindowAsTab}
            />
          );
        })}

        {showStandaloneThinking && <ThinkingIndicator />}

        {session.pendingPermissions.map((permission) => (
          <section
            className="perm-card"
            data-testid={`permission-card:${permission.requestId}`}
            aria-label={`Permission requested: ${permission.title}`}
            aria-live="polite"
            key={permission.requestId}
          >
            <div className="perm-head">
              <span className="pill soft">Permission needed</span>
              <b tabIndex={0}>{permission.title}</b>
            </div>
            {permission.detail && (
              <pre className="code perm-detail" tabIndex={0}>
                {permission.detail}
              </pre>
            )}
            <div className="row wrap">
              {permission.options.map((option) => (
                <button
                  key={option.optionId}
                  type="button"
                  className={option.kind.toLowerCase().includes("allow") ? "btn primary" : "btn"}
                  data-testid={`permission-option:${permission.requestId}:${option.optionId}`}
                  disabled={busy}
                  onClick={() => handlePermission(permission.requestId, option.optionId)}
                >
                  {option.name}
                </button>
              ))}
              {pickAllowOptionId(permission.options) && (
                <button
                  type="button"
                  className="btn"
                  data-testid={`permission-allow-all:${permission.requestId}`}
                  title="Approve this and remaining permission prompts for this session"
                  disabled={busy}
                  onClick={() => handleAllowAll(permission)}
                >
                  Allow all (session)
                </button>
              )}
              <button
                type="button"
                className="btn"
                data-testid={`permission-deny:${permission.requestId}`}
                disabled={busy}
                onClick={() => handlePermission(permission.requestId, null)}
              >
                Cancel
              </button>
            </div>
          </section>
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
            disabled={!canCompose}
            placeholder={
              canCompose
                ? "Ask anything…"
                : `Session is ${STATE_LABELS[session.state].toLowerCase()}…`
            }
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
                    : !canCompose || !draft.trim() || (busy && !willQueue)
                }
                onSend={handleSend}
                onStop={handleCancel}
              />
            </div>
          </div>
        </div>
      </footer>
          </div>
        )}

        {workspace.splitView && splitSubwindow && (
          <div
            className="workspace-split-divider"
            data-testid="workspace-split-divider"
            role="separator"
            aria-orientation="vertical"
            aria-label="Resize split view"
            onPointerDown={handleSplitDividerPointerDown}
          />
        )}

        {((workspace.splitView && splitSubwindow) ||
          (!workspace.splitView && activeWorkspaceWindow.kind !== "chat")) && (
          <div className="workspace-subwindow-pane">
            <SubwindowRunner
              window={workspace.splitView && splitSubwindow ? splitSubwindow : activeWorkspaceWindow}
              theme={theme}
              onClose={handleCloseWorkspaceWindow}
            />
          </div>
        )}
      </div>

      <SettingsMenu
        theme={theme}
        onToggleTheme={toggleTheme}
        models={session.availableModels}
        currentModelId={session.currentModelId}
        modelDisabled={modelBusy || session.state !== "Ready"}
        modelError={modelError}
        onSelectModel={handleSelectModel}
      />
    </div>
  );
}

type ComposerSendMode = "send" | "stop";

function ComposerSendButton({
  mode,
  sendLabel,
  disabled,
  onSend,
  onStop,
}: {
  mode: ComposerSendMode;
  sendLabel: string;
  disabled: boolean;
  onSend: () => void;
  onStop: () => void;
}) {
  const isStop = mode === "stop";
  const label = isStop ? "Cancel turn" : sendLabel;
  const title = isStop ? "Cancel current turn" : sendLabel;

  return (
    <button
      type="button"
      className="btn primary composer-send-btn"
      data-testid="chat-send"
      data-mode={mode}
      aria-label={label}
      title={title}
      disabled={disabled}
      onClick={isStop ? onStop : onSend}
    >
      <span className="composer-send-icon composer-send-icon-arrow" aria-hidden="true">
        <ArrowUp size={16} strokeWidth={2.2} />
      </span>
      <span className="composer-send-icon composer-send-icon-stop" aria-hidden="true">
        <Square size={12} strokeWidth={1.8} fill="currentColor" />
      </span>
    </button>
  );
}

function MessageItem({
  message,
  windows,
  theme,
  isSystemNote = false,
  onOpenAsTab,
}: {
  message: SessionMessage;
  windows?: Record<string, ChatWindow>;
  theme: Theme;
  isSystemNote?: boolean;
  onOpenAsTab?: (win: ChatWindow) => void;
}) {
  const time = new Date(message.timestamp).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });

  if (message.role === "user") {
    return (
      <article className="bubble user" data-testid={`message:user:${message.id}`}>
        <div className="bubble-time">You · {time}</div>
        <div className="bubble-text">{message.text}</div>
      </article>
    );
  }

  if (message.role === "window") {
    const win = message.windowId ? windows?.[message.windowId] : undefined;
    if (!win) return null;
    return <ChatWindowCard window={win} theme={theme} onOpenAsTab={onOpenAsTab} />;
  }

  if (isSystemNote) {
    return (
      <div
        className="system-note"
        data-testid={`message:assistant:${message.id}`}
        data-system-note="true"
        role="status"
      >
        <span className="system-note-dot" aria-hidden="true" />
        <span className="system-note-text">{message.text}</span>
        <span className="system-note-time">{time}</span>
      </div>
    );
  }

  return (
    <article className="bubble agent" data-testid={`message:assistant:${message.id}`}>
      <div className="bubble-main">
        <MarkdownContent text={message.text} />
        <div className="bubble-time">{time}</div>
      </div>
    </article>
  );
}
