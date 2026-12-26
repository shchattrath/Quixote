import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { ArrowUp, PanelLeft, Play, RotateCw, Square } from "lucide-react";
import { ActivityStack, ThinkingIndicator } from "./ActivityStack";
import { api } from "./api";
import { ChatWindowCard } from "./ChatWindowCard";
import { MarkdownContent } from "./MarkdownContent";
import { SettingsMenu } from "./SettingsMenu";
import { ThreadSidebar } from "./ThreadSidebar";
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
  ThreadSummary,
} from "./types";

type Theme = "light" | "dark";

const THEME_STORAGE_KEY = "quixote-theme";
const SIDEBAR_STORAGE_KEY = "quixote-sidebar-open";
const NARROW_QUERY = "(max-width: 719px)";

function readInitialSidebarOpen(): boolean {
  if (typeof window !== "undefined" && window.matchMedia(NARROW_QUERY).matches) {
    return false;
  }
  try {
    const saved = window.localStorage.getItem(SIDEBAR_STORAGE_KEY);
    if (saved === "false") return false;
  } catch {
    // Ignore storage access errors in restricted contexts.
  }
  return true;
}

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
  const [sseDisconnected, setSseDisconnected] = useState(false);
  const [theme, setTheme] = useState<Theme>(readInitialTheme);
  const [threadsSupported, setThreadsSupported] = useState(false);
  const [threads, setThreads] = useState<ThreadSummary[]>([]);
  const [activeThreadId, setActiveThreadId] = useState<string | null>(null);
  const [switchingThreadId, setSwitchingThreadId] = useState<string | null>(null);
  const [focusSearchSeq, setFocusSearchSeq] = useState(0);
  const [isNarrow, setIsNarrow] = useState(() =>
    typeof window !== "undefined" ? window.matchMedia(NARROW_QUERY).matches : false,
  );
  const [sidebarOpen, setSidebarOpen] = useState<boolean>(readInitialSidebarOpen);
  const listRef = useRef<HTMLDivElement>(null);
  const stickToBottomRef = useRef(true);
  const inputRef = useRef<HTMLTextAreaElement>(null);
  const sidebarToggleRef = useRef<HTMLButtonElement>(null);
  const resumeBtnRef = useRef<HTMLButtonElement>(null);
  const hadDisconnectRef = useRef(false);
  const sessionEpochRef = useRef(0);
  const openingStateEpoch = useRef(0);
  const threadReqSeqRef = useRef(0);
  const threadsRef = useRef<ThreadSummary[]>([]);
  const activeThreadIdRef = useRef<string | null>(null);

  useEffect(() => {
    threadsRef.current = threads;
  }, [threads]);

  useEffect(() => {
    activeThreadIdRef.current = activeThreadId;
  }, [activeThreadId]);

  useEffect(() => {
    const media = window.matchMedia(NARROW_QUERY);
    const onChange = (event: MediaQueryListEvent) => {
      setIsNarrow(event.matches);
      if (event.matches) setSidebarOpen(false);
    };
    media.addEventListener("change", onChange);
    return () => media.removeEventListener("change", onChange);
  }, []);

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

  const syncHeaderConfig = useCallback((snapshot: SessionSnapshot, thread?: ThreadSummary) => {
    const nextProvider = snapshot.providerId || thread?.providerId;
    const nextCwd = snapshot.cwd || thread?.cwd;
    if (nextProvider) setProviderId(nextProvider);
    if (nextCwd) setCwd(nextCwd);
  }, []);

  const applyThreadSwitch = useCallback(
    (snapshot: SessionSnapshot, nextActiveThreadId?: string | null, thread?: ThreadSummary) => {
      sessionEpochRef.current += 1;
      openingStateEpoch.current = 0;
      stickToBottomRef.current = true;
      setModelError(null);
      if (nextActiveThreadId !== undefined) {
        setActiveThreadId(nextActiveThreadId);
      }
      setSession(snapshot);
      syncHeaderConfig(snapshot, thread);
    },
    [syncHeaderConfig],
  );

  const loadInitial = useCallback(async () => {
    try {
      let threadError = "";
      const [health, snapshot, threadData] = await Promise.all([
        api.health(),
        refreshSession("connect"),
        api.threads.list().catch((cause) => {
          threadError = cause instanceof Error ? cause.message : String(cause);
          return null;
        }),
      ]);
      setProviders(health.providers);
      setProviderId((current) => current || snapshot.providerId || health.providers[0]?.id || "");
      setCwd((current) => current || snapshot.cwd || "");
      if (threadData) {
        setThreadsSupported(true);
        setThreads(threadData.threads);
        setActiveThreadId(threadData.activeThreadId);
      }
      setError(threadError);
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
      onThreadsChanged: (data) => {
        if (!data || !Array.isArray(data.threads)) return;
        setThreadsSupported(true);
        setThreads(data.threads);
        setActiveThreadId(data.activeThreadId);
      },
      onThreadSnapshot: (data) => {
        const active = threadsRef.current.find((item) => item.id === activeThreadIdRef.current);
        applyThreadSwitch(data, undefined, active);
      },
    });
  }, [refreshSession, applyThreadSwitch]);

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

  const sessionBusy = busy || switchingThreadId !== null;

  const runAction = async (work: () => Promise<void>) => {
    if (switchingThreadId !== null) return;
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
      const next = await api.start({
        providerId: providerId || providers[0]?.id || "",
        cwd: cwd.trim() || ".",
      });
      sessionEpochRef.current += 1;
      openingStateEpoch.current = 0;
      setSession(next);
    });

  const handleStop = () =>
    void runAction(async () => {
      const next = await api.stop();
      sessionEpochRef.current += 1;
      openingStateEpoch.current = 0;
      setSession(next);
    });

  const canCompose =
    session.state === "Ready" ||
    session.state === "Working" ||
    session.state === "Stalled" ||
    session.state === "WaitingPermission";

  const handleSend = () => {
    const text = draft.trim();
    if (!text || sessionBusy || !canCompose) return;
    const reqSeq = threadReqSeqRef.current;
    sessionEpochRef.current += 1;
    openingStateEpoch.current = 0;
    const optimisticId = `user-${Date.now()}`;
    setDraft("");
    setError("");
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

    void api
      .prompt(text)
      .then((result) => {
        if (threadReqSeqRef.current !== reqSeq) return;
        if (result.error) {
          setError(result.error);
          setDraft((current) => current || text);
          void api.session().then((snap) => {
            if (threadReqSeqRef.current === reqSeq) setSession(snap);
          }).catch(() => {
            if (threadReqSeqRef.current === reqSeq) {
              setSession((current) => ({
                ...current,
                state: "Ready",
                messages: current.messages.filter((item) => item.id !== optimisticId),
              }));
            }
          });
        }
      })
      .catch((cause) => {
        if (threadReqSeqRef.current !== reqSeq) return;
        setError(cause instanceof Error ? cause.message : String(cause));
        setDraft((current) => current || text);
        void api.session().then((snap) => {
          if (threadReqSeqRef.current === reqSeq) setSession(snap);
        }).catch(() => {
          if (threadReqSeqRef.current === reqSeq) {
            setSession((current) => ({
              ...current,
              state: current.state === "Working" ? "Ready" : current.state,
              messages: current.messages.filter((item) => item.id !== optimisticId),
            }));
          }
        });
      });
  };

  const handleCancel = () =>
    void runAction(async () => {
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

  const toggleSidebar = useCallback(() => {
    setSidebarOpen((current) => {
      const next = !current;
      if (!next) {
        const sidebarEl = document.getElementById("thread-sidebar");
        if (sidebarEl && sidebarEl.contains(document.activeElement)) {
          requestAnimationFrame(() => sidebarToggleRef.current?.focus());
        }
      }
      if (!isNarrow) {
        try {
          window.localStorage.setItem(SIDEBAR_STORAGE_KEY, String(next));
        } catch {
          // Ignore storage access errors.
        }
      }
      return next;
    });
  }, [isNarrow]);

  const closeNarrowSidebar = useCallback(() => {
    setSidebarOpen(false);
    requestAnimationFrame(() => sidebarToggleRef.current?.focus());
  }, []);

  useEffect(() => {
    if (!threadsSupported) return;
    const handleShortcut = (event: KeyboardEvent) => {
      if (!(event.metaKey || event.ctrlKey) || event.altKey || event.shiftKey) return;
      const key = event.key.toLowerCase();
      if (key === "b") {
        event.preventDefault();
        toggleSidebar();
      } else if (key === "k") {
        event.preventDefault();
        setSidebarOpen(true);
        if (!isNarrow) {
          try {
            window.localStorage.setItem(SIDEBAR_STORAGE_KEY, "true");
          } catch {
            // Ignore storage access errors.
          }
        }
        setFocusSearchSeq((seq) => seq + 1);
      }
    };
    document.addEventListener("keydown", handleShortcut);
    return () => document.removeEventListener("keydown", handleShortcut);
  }, [threadsSupported, isNarrow, toggleSidebar]);

  const focusAfterThreadSwitch = useCallback(
    (snapshot: SessionSnapshot, drawerClosed = false) => {
      requestAnimationFrame(() => {
        if (!drawerClosed) {
          const sidebarEl = document.getElementById("thread-sidebar");
          const active = document.activeElement;
          const inSidebarEdit =
            Boolean(sidebarEl && active && sidebarEl.contains(active)) &&
            (active?.tagName === "INPUT" || Boolean(active?.closest(".thread-row.confirming")));
          if (inSidebarEdit) return;
        }
        if (snapshot.state === "Offline" && snapshot.messages.length > 0) {
          resumeBtnRef.current?.focus();
        } else if (
          snapshot.state === "Ready" ||
          snapshot.state === "Working" ||
          snapshot.state === "Stalled" ||
          snapshot.state === "WaitingPermission"
        ) {
          inputRef.current?.focus();
        } else if (isNarrow) {
          sidebarToggleRef.current?.focus();
        }
      });
    },
    [isNarrow],
  );

  const handleNewChat = () => {
    const seq = ++threadReqSeqRef.current;
    sessionEpochRef.current += 1;
    openingStateEpoch.current = 0;
    setSwitchingThreadId("__new__");
    setError("");
    setModelError(null);
    void api.threads
      .create({
        providerId: providerId || undefined,
        cwd: cwd.trim() || undefined,
      })
      .then((res) => {
        if (threadReqSeqRef.current !== seq) return;
        setThreadsSupported(true);
        setThreads((current) => [res.thread, ...current.filter((item) => item.id !== res.thread.id)]);
        applyThreadSwitch(res.snapshot, res.activeThreadId, res.thread);
        setDraft("");
        if (isNarrow) setSidebarOpen(false);
        focusAfterThreadSwitch(res.snapshot, isNarrow);
      })
      .catch((cause) => {
        if (threadReqSeqRef.current === seq) {
          setError(cause instanceof Error ? cause.message : String(cause));
        }
      })
      .finally(() => {
        if (threadReqSeqRef.current === seq) setSwitchingThreadId(null);
      });
  };

  const handleSelectThread = (threadId: string) => {
    if (threadId === activeThreadIdRef.current && switchingThreadId === null) {
      if (isNarrow) closeNarrowSidebar();
      return;
    }
    const seq = ++threadReqSeqRef.current;
    sessionEpochRef.current += 1;
    openingStateEpoch.current = 0;
    const thread = threadsRef.current.find((item) => item.id === threadId);
    setSwitchingThreadId(threadId);
    setError("");
    setModelError(null);
    void api.threads
      .select(threadId)
      .then((res) => {
        if (threadReqSeqRef.current !== seq) return;
        applyThreadSwitch(res.snapshot, res.activeThreadId, thread);
        setDraft("");
        if (isNarrow) setSidebarOpen(false);
        focusAfterThreadSwitch(res.snapshot, isNarrow);
      })
      .catch((cause) => {
        if (threadReqSeqRef.current === seq) {
          setError(cause instanceof Error ? cause.message : String(cause));
        }
      })
      .finally(() => {
        if (threadReqSeqRef.current === seq) setSwitchingThreadId(null);
      });
  };

  const handleRenameThread = async (threadId: string, title: string) => {
    setError("");
    try {
      const updated = await api.threads.rename(threadId, title);
      setThreads((current) =>
        current.map((item) => (item.id === threadId ? { ...item, ...updated } : item)),
      );
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
      throw cause;
    }
  };

  const handleDeleteThread = async (threadId: string) => {
    const isDeletingActive = threadId === activeThreadIdRef.current;
    const seq = isDeletingActive ? ++threadReqSeqRef.current : threadReqSeqRef.current;
    if (isDeletingActive) {
      sessionEpochRef.current += 1;
      openingStateEpoch.current = 0;
      setSwitchingThreadId(threadId);
    }
    setError("");
    try {
      const res = await api.threads.delete(threadId);
      setThreads((current) => current.filter((item) => item.id !== res.deletedId));
      const activeChanged = isDeletingActive || res.activeThreadId !== activeThreadIdRef.current;
      if (threadReqSeqRef.current === seq && activeChanged) {
        const nextThread = threadsRef.current.find((item) => item.id === res.activeThreadId);
        applyThreadSwitch(res.snapshot, res.activeThreadId, nextThread);
        setDraft("");
        focusAfterThreadSwitch(res.snapshot, false);
      }
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
      throw cause;
    } finally {
      if (isDeletingActive && threadReqSeqRef.current === seq) {
        setSwitchingThreadId(null);
      }
    }
  };

  const isRunning =
    session.state === "Ready" ||
    session.state === "Working" ||
    session.state === "WaitingPermission" ||
    session.state === "Starting" ||
    session.state === "Stalled";
  const canCancel =
    session.state === "Working" ||
    session.state === "Stalled" ||
    session.state === "WaitingPermission";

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

  const showColdResume = session.state === "Offline" && session.messages.length > 0;

  return (
    <div
      className={`overlay-shell ${threadsSupported && sidebarOpen && !isNarrow ? "sidebar-open" : ""}`}
    >
      <header className="topbar overlay-topbar">
        <div className="overlay-brand">
          {threadsSupported && (
            <button
              ref={sidebarToggleRef}
              type="button"
              className="sidebar-toggle-btn"
              data-testid="sidebar-toggle"
              aria-label={sidebarOpen ? "Hide chat history" : "Show chat history"}
              aria-expanded={sidebarOpen}
              aria-controls="thread-sidebar"
              title={sidebarOpen ? "Hide chat history (Cmd/Ctrl+B)" : "Show chat history (Cmd/Ctrl+B)"}
              onClick={toggleSidebar}
            >
              <PanelLeft size={16} aria-hidden="true" />
            </button>
          )}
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
            disabled={isRunning || sessionBusy}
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
            disabled={isRunning || sessionBusy}
            onChange={(event) => setCwd(event.target.value)}
          />

          {isRunning ? (
            <button
              type="button"
              className="btn"
              data-testid="session-stop"
              disabled={sessionBusy}
              onClick={handleStop}
            >
              <Square size={14} /> Stop
            </button>
          ) : (
            <button
              type="button"
              className="btn primary"
              data-testid="session-start"
              disabled={sessionBusy || (!providerId && providers.length === 0)}
              onClick={handleStart}
            >
              {session.state === "Error" ? <RotateCw size={14} /> : <Play size={14} />}
              {session.state === "Error" ? "Retry" : "Start"}
            </button>
          )}
        </div>
      </header>

      <div className="overlay-body">
        {threadsSupported && (
          <ThreadSidebar
            open={sidebarOpen}
            isNarrow={isNarrow}
            threads={threads}
            activeThreadId={activeThreadId}
            switchingThreadId={switchingThreadId}
            busy={busy}
            focusSearchSeq={focusSearchSeq}
            onNewChat={handleNewChat}
            onSelectThread={handleSelectThread}
            onRenameThread={handleRenameThread}
            onDeleteThread={handleDeleteThread}
            onClose={closeNarrowSidebar}
          />
        )}

        <div className="overlay-main">
          {bannerText && (
            <div className="banner error overlay-banner" data-testid="status-banner" role="alert">
              <span className="overlay-banner-text" title={bannerText}>
                {bannerText}
              </span>
              <div className="row">
                {canCancel && (
                  <button type="button" className="btn" disabled={sessionBusy} onClick={handleCancel}>
                    Cancel turn
                  </button>
                )}
                {!isRunning && (
                  <button type="button" className="btn" disabled={sessionBusy} onClick={handleStart}>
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
              : "Start a provider session above to begin."}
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
                  disabled={sessionBusy}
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
                  disabled={sessionBusy}
                  onClick={() => handleAllowAll(permission)}
                >
                  Allow all (session)
                </button>
              )}
              <button
                type="button"
                className="btn"
                data-testid={`permission-deny:${permission.requestId}`}
                disabled={sessionBusy}
                onClick={() => handlePermission(permission.requestId, null)}
              >
                Cancel
              </button>
            </div>
          </section>
        ))}
          </main>

          {showColdResume && (
            <div className="cold-thread-wrap">
              <div className="cold-thread-bar" data-testid="cold-thread-bar">
                <span className="cold-thread-label" role="status">Saved conversation · Offline</span>
                <button
                  ref={resumeBtnRef}
                  type="button"
                  className="btn primary"
                  data-testid="cold-thread-resume"
                  disabled={sessionBusy || (!providerId && providers.length === 0)}
                  onClick={handleStart}
                >
                  <Play size={14} aria-hidden="true" />
                  Resume
                </button>
              </div>
            </div>
          )}

          <footer className="composer" data-testid="chat-composer">
        <div className="composer-card">
          <textarea
            ref={inputRef}
            className="composer-input chat-composer-input"
            data-testid="chat-input"
            aria-label="Prompt"
            rows={1}
            value={draft}
            disabled={!canCompose || switchingThreadId !== null}
            placeholder={
              switchingThreadId !== null
                ? "Switching thread…"
                : canCompose
                  ? "Ask anything…"
                  : `Session is ${STATE_LABELS[session.state].toLowerCase()}…`
            }
            onChange={(event) => setDraft(event.target.value)}
            onKeyDown={(event) => {
              if (event.key === "Enter" && !event.shiftKey) {
                event.preventDefault();
                handleSend();
              }
            }}
          />
          <div className="composer-bar">
            <span className="composer-hint">Enter to send · Shift+Enter for newline</span>
            <div className="composer-actions">
              <ComposerSendButton
                mode={canCancel && !draft.trim() ? "stop" : "send"}
                canCancel={canCancel}
                disabled={sessionBusy || (!canCancel && (!canCompose || !draft.trim()))}
                onSend={handleSend}
                onStop={handleCancel}
              />
            </div>
          </div>
        </div>
          </footer>
        </div>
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
  canCancel,
  disabled,
  onSend,
  onStop,
}: {
  mode: ComposerSendMode;
  canCancel: boolean;
  disabled: boolean;
  onSend: () => void;
  onStop: () => void;
}) {
  const isStop = mode === "stop";
  const label = isStop ? "Cancel turn" : canCancel ? "Cancel and send" : "Send";
  const title = isStop ? "Cancel current turn" : canCancel ? "Cancel current turn and send" : "Send message";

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
}: {
  message: SessionMessage;
  windows?: Record<string, ChatWindow>;
  theme: Theme;
  isSystemNote?: boolean;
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
    return <ChatWindowCard window={win} theme={theme} />;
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
