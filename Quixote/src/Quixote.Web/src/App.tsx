import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { ArrowUp, PanelLeft, Square } from "lucide-react";
import { ActivityStack, ThinkingIndicator } from "./ActivityStack";
import { api } from "./api";
import { ChatWindowCard } from "./ChatWindowCard";
import { MarkdownContent } from "./MarkdownContent";
import { SettingsMenu } from "./SettingsMenu";
import { ThreadSidebar } from "./ThreadSidebar";
import {
  applyChunk,
  applyMessageRemoved,
  applyModelChanged,
  applyPermissionRequested,
  applyPermissionResolved,
  applyStateEvent,
  applyToolUpdate,
  applyWindowClosed,
  applyWindowCreated,
  applyWindowPatched,
  canCancelState,
  createEmptySession,
  groupTranscriptItems,
  isErrorLikeState,
  isRunningState,
  needsStartForSend,
  pickAllowOptionId,
  withOptimisticPrompt,
  type OptimisticPrompt,
} from "./sessionState";
import type {
  ChatWindow,
  ConnectionState,
  PermissionRequest,
  ProviderInfo,
  SessionMessage,
  SessionSnapshot,
  StartSessionRequest,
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
    // Ignore storage access errors.
  }
  return window.matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light";
}

function errorMessage(cause: unknown): string {
  return cause instanceof Error ? cause.message : String(cause);
}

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

interface PendingSend {
  token: number;
  phase: "starting" | "prompting";
  text: string;
  optimistic: SessionMessage;
  priorUserTextCount: number;
}

interface DismissedReason {
  reason: string;
  seq: number;
}

export default function App() {
  const [providers, setProviders] = useState<ProviderInfo[]>([]);
  const [sessions, setSessions] = useState<Record<string, SessionSnapshot>>({});
  const [draftsByThread, setDraftsByThread] = useState<Record<string, string>>({});
  const [errorsByThread, setErrorsByThread] = useState<Record<string, string>>({});
  const [pendingByThread, setPendingByThread] = useState<Record<string, PendingSend>>({});
  const [dismissedByThread, setDismissedByThread] = useState<Record<string, DismissedReason>>({});
  const [sessionLoaded, setSessionLoaded] = useState(false);
  const [providerId, setProviderId] = useState("");
  const [cwd, setCwd] = useState("");
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const [modelBusy, setModelBusy] = useState(false);
  const [modelError, setModelError] = useState<string | null>(null);
  const [sseDisconnected, setSseDisconnected] = useState(false);
  const [theme, setTheme] = useState<Theme>(readInitialTheme);
  const [threadsSupported, setThreadsSupported] = useState(false);
  const [threads, setThreads] = useState<ThreadSummary[]>([]);
  const [threadStates, setThreadStates] = useState<Record<string, string>>({});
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
  const hadDisconnectRef = useRef(false);
  const threadReqSeqRef = useRef(0);
  const sendTokenRef = useRef(0);
  const snapshotReqSeqRef = useRef<Record<string, number>>({});
  const sessionRevisionRef = useRef<Record<string, number>>({});

  const sessionsRef = useRef<Record<string, SessionSnapshot>>({});
  const draftsRef = useRef<Record<string, string>>({});
  const errorsRef = useRef<Record<string, string>>({});
  const pendingRef = useRef<Record<string, PendingSend>>({});
  const dismissedRef = useRef<Record<string, DismissedReason>>({});
  const sessionLoadedRef = useRef(false);
  const providerIdRef = useRef("");
  const cwdRef = useRef("");
  const errorRef = useRef("");
  const providersRef = useRef<ProviderInfo[]>([]);
  const threadsRef = useRef<ThreadSummary[]>([]);
  const activeThreadIdRef = useRef<string | null>(null);
  const switchingRef = useRef<string | null>(null);
  const threadsSupportedRef = useRef(false);

  const setSessionsNow = useCallback((next: Record<string, SessionSnapshot>) => {
    sessionsRef.current = next;
    setSessions(next);
  }, []);

  const readSession = useCallback(
    (key: string) => sessionsRef.current[key] ?? createEmptySession(key || null),
    [],
  );

  const updateSession = useCallback(
    (key: string, updater: (current: SessionSnapshot) => SessionSnapshot) => {
      const current = sessionsRef.current[key] ?? createEmptySession(key || null);
      const next = updater(current);
      if (next === current && key in sessionsRef.current) return;
      setSessionsNow({ ...sessionsRef.current, [key]: next });
    },
    [setSessionsNow],
  );

  const setDraftFor = useCallback(
    (key: string, updater: string | ((current: string) => string)) => {
      const current = draftsRef.current[key] ?? "";
      const next = typeof updater === "function" ? updater(current) : updater;
      if (next === current) return;
      const map = { ...draftsRef.current };
      if (next) map[key] = next;
      else delete map[key];
      draftsRef.current = map;
      setDraftsByThread(map);
    },
    [],
  );

  const setThreadError = useCallback((key: string, message: string) => {
    if (message === (errorsRef.current[key] ?? "")) return;
    const map = { ...errorsRef.current };
    if (message) map[key] = message;
    else delete map[key];
    errorsRef.current = map;
    setErrorsByThread(map);
  }, []);

  const setPendingFor = useCallback((key: string, pending: PendingSend | null) => {
    const map = { ...pendingRef.current };
    if (pending) map[key] = pending;
    else delete map[key];
    pendingRef.current = map;
    setPendingByThread(map);
  }, []);

  const clearPending = useCallback(
    (key: string, token: number) => {
      if (pendingRef.current[key]?.token !== token) return false;
      setPendingFor(key, null);
      return true;
    },
    [setPendingFor],
  );

  const setDismissedFor = useCallback((key: string, dismissed: DismissedReason | null) => {
    const map = { ...dismissedRef.current };
    if (dismissed) map[key] = dismissed;
    else delete map[key];
    dismissedRef.current = map;
    setDismissedByThread(map);
  }, []);

  const setActiveThread = useCallback((id: string | null) => {
    activeThreadIdRef.current = id;
    setActiveThreadId(id);
  }, []);

  const setSwitching = useCallback((id: string | null) => {
    switchingRef.current = id;
    setSwitchingThreadId(id);
  }, []);

  const setThreadsNow = useCallback((next: ThreadSummary[]) => {
    threadsRef.current = next;
    setThreads(next);
  }, []);

  const setThreadStatesNow = useCallback((next: Record<string, string>) => {
    setThreadStates(next);
  }, []);

  const setThreadsSupportedNow = useCallback((next: boolean) => {
    threadsSupportedRef.current = next;
    setThreadsSupported(next);
  }, []);

  const setProviderIdNow = useCallback((next: string) => {
    providerIdRef.current = next;
    setProviderId(next);
  }, []);

  const setCwdNow = useCallback((next: string) => {
    cwdRef.current = next;
    setCwd(next);
  }, []);

  const setGlobalError = useCallback((message: string) => {
    errorRef.current = message;
    setError(message);
  }, []);

  const isCurrentToken = useCallback(
    (key: string, token: number) => pendingRef.current[key]?.token === token,
    [],
  );

  const syncHeaderConfig = useCallback(
    (snapshot?: SessionSnapshot | null, thread?: ThreadSummary | null) => {
      const nextProvider = snapshot?.providerId || thread?.providerId;
      const nextCwd = snapshot?.cwd || thread?.cwd;
      if (nextProvider) setProviderIdNow(nextProvider);
      if (nextCwd) setCwdNow(nextCwd);
    },
    [setCwdNow, setProviderIdNow],
  );

  const applyThreadSnapshot = useCallback(
    (threadId: string, snapshot: SessionSnapshot, opts?: { force?: boolean }) => {
      updateSession(threadId, (current) => {
        const incomingSeq = snapshot.eventSeq ?? 0;
        const currentSeq = current.eventSeq ?? 0;
        if (!opts?.force && incomingSeq > 0 && incomingSeq < currentSeq) {
          return current;
        }
        const pending = pendingRef.current[threadId];
        let next: SessionSnapshot = {
          ...snapshot,
          activeThreadId: threadId || snapshot.activeThreadId || null,
          eventSeq: Math.max(incomingSeq, currentSeq),
        };
        if (pending) {
          if (
            pending.phase === "starting" &&
            (next.state === "Offline" || next.state === "Error" || next.state === "AuthRequired")
          ) {
            // A start/create is still in flight for this thread; keep the local
            // Starting state and optimistic bubble instead of regressing to Offline.
            if (incomingSeq > currentSeq) {
              return {
                ...current,
                eventSeq: incomingSeq,
                availableModels: next.availableModels ?? current.availableModels,
              };
            }
            return current;
          }
          next = withOptimisticPrompt(next, pending);
          if (pending.phase === "starting") {
            next = { ...next, state: "Starting" };
          }
        }
        return next;
      });
    },
    [updateSession],
  );

  const bumpSnapshotRequest = useCallback((key: string) => {
    const nextSeq = (snapshotReqSeqRef.current[key] ?? 0) + 1;
    snapshotReqSeqRef.current = { ...snapshotReqSeqRef.current, [key]: nextSeq };
    return nextSeq;
  }, []);

  const refreshThreadSnapshot = useCallback(
    async (key: string | null) => {
      const targetKey = key ?? activeThreadIdRef.current ?? "";
      const revAtStart = sessionRevisionRef.current[targetKey] ?? 0;
      try {
        const snapshot = await api.session(targetKey || null);
        const revNow = sessionRevisionRef.current[targetKey] ?? 0;
        if (revNow !== revAtStart) {
          // Stream events landed while the read was in flight. Only accept the
          // snapshot when its server ordering proves it includes those events.
          const incomingSeq = snapshot.eventSeq ?? 0;
          const currentSeq = sessionsRef.current[targetKey]?.eventSeq ?? 0;
          if (incomingSeq === 0 || incomingSeq < currentSeq) {
            return null;
          }
        }
        applyThreadSnapshot(targetKey, snapshot);
        return snapshot;
      } catch {
        return null;
      }
    },
    [applyThreadSnapshot],
  );

  const resolveEventKey = useCallback((data?: { threadId?: string | null }): string => {
    if (data && typeof data.threadId === "string" && data.threadId.length > 0) {
      return data.threadId;
    }
    return activeThreadIdRef.current ?? "";
  }, []);

  const applyThreadEvent = useCallback(
    <T extends { threadId?: string | null; seq?: number }>(
      data: T,
      reducer: (current: SessionSnapshot, data: T) => SessionSnapshot,
    ): boolean => {
      const key = resolveEventKey(data);
      const current = sessionsRef.current[key] ?? createEmptySession(key || null);
      const seq = typeof data.seq === "number" ? data.seq : undefined;
      const currentSeq = current.eventSeq ?? 0;
      if (seq !== undefined && seq <= currentSeq) return false;
      const reduced = reducer(current, data);
      const next: SessionSnapshot = {
        ...reduced,
        activeThreadId: key || null,
        eventSeq: seq !== undefined ? seq : currentSeq,
      };
      sessionsRef.current = { ...sessionsRef.current, [key]: next };
      setSessions(sessionsRef.current);
      sessionRevisionRef.current = {
        ...sessionRevisionRef.current,
        [key]: (sessionRevisionRef.current[key] ?? 0) + 1,
      };
      return true;
    },
    [resolveEventKey],
  );

  const applyStartSnapshot = useCallback(
    (key: string, snapshot: SessionSnapshot, optimistic: OptimisticPrompt) => {
      updateSession(key, (current) => {
        const incomingSeq = snapshot.eventSeq ?? 0;
        const currentSeq = current.eventSeq ?? 0;
        const base: SessionSnapshot = {
          ...snapshot,
          activeThreadId: key || snapshot.activeThreadId || null,
          eventSeq: Math.max(incomingSeq, currentSeq),
        };
        const withOptimistic = withOptimisticPrompt(base, optimistic);
        return {
          ...withOptimistic,
          state: "Working",
          reason: null,
          pendingPermissions: [],
        };
      });
    },
    [updateSession],
  );

  const purgeThreadState = useCallback(
    (threadId: string) => {
      if (threadId in sessionsRef.current) {
        const nextSessions = { ...sessionsRef.current };
        delete nextSessions[threadId];
        setSessionsNow(nextSessions);
      }
      if (threadId in pendingRef.current) {
        const nextPending = { ...pendingRef.current };
        delete nextPending[threadId];
        pendingRef.current = nextPending;
        setPendingByThread(nextPending);
      }
      if (threadId in draftsRef.current) {
        const nextDrafts = { ...draftsRef.current };
        delete nextDrafts[threadId];
        draftsRef.current = nextDrafts;
        setDraftsByThread(nextDrafts);
      }
      if (threadId in errorsRef.current) {
        const nextErrors = { ...errorsRef.current };
        delete nextErrors[threadId];
        errorsRef.current = nextErrors;
        setErrorsByThread(nextErrors);
      }
      if (threadId in dismissedRef.current) {
        const nextDismissed = { ...dismissedRef.current };
        delete nextDismissed[threadId];
        dismissedRef.current = nextDismissed;
        setDismissedByThread(nextDismissed);
      }
    },
    [setDraftsByThread, setDismissedByThread, setErrorsByThread, setPendingByThread, setSessionsNow],
  );

  const restoreAfterFailure = useCallback(
    (
      key: string,
      token: number,
      text: string,
      optimisticId: string,
      message: string,
      fallbackState: ConnectionState,
    ) => {
      if (!clearPending(key, token)) return;
      setThreadError(key, message);
      setDraftFor(key, (current) => current || text);
      const restoreState = (current: SessionSnapshot): SessionSnapshot => ({
        ...current,
        state:
          current.state === "Starting" || current.state === "Working" || current.state === "Offline"
            ? fallbackState
            : current.state,
        messages: current.messages.filter((item) => item.id !== optimisticId),
      });
      updateSession(key, restoreState);
      const reqSeq = bumpSnapshotRequest(key);
      void api
        .session(key || null)
        .then((snapshot) => {
          if (snapshotReqSeqRef.current[key] !== reqSeq) return;
          if (pendingRef.current[key]) return; // A newer send owns this thread now.
          applyThreadSnapshot(key, snapshot);
        })
        .catch(() => {
          if (snapshotReqSeqRef.current[key] !== reqSeq) return;
          if (pendingRef.current[key]) return;
          updateSession(key, restoreState);
        });
    },
    [applyThreadSnapshot, bumpSnapshotRequest, clearPending, setDraftFor, setThreadError, updateSession],
  );

  const buildStartPayload = useCallback(
    (session: SessionSnapshot, threadId: string): StartSessionRequest => {
      const payload: StartSessionRequest = {
        providerId: providerIdRef.current || session.providerId || providersRef.current[0]?.id || "",
        cwd: cwdRef.current.trim() || session.cwd || ".",
      };
      if (session.currentModelId) payload.model = session.currentModelId;
      if (threadId) payload.threadId = threadId;
      return payload;
    },
    [],
  );

  const adoptNewThreadKey = useCallback(
    (
      oldKey: string,
      newKey: string,
      snapshot: SessionSnapshot,
      optimistic: OptimisticPrompt,
    ) => {
      const wasViewingOld = activeThreadIdRef.current === oldKey || activeThreadIdRef.current === null;
      const nextSessions = { ...sessionsRef.current };
      delete nextSessions[oldKey];
      const base: SessionSnapshot = {
        ...snapshot,
        activeThreadId: newKey,
        eventSeq: snapshot.eventSeq ?? 0,
      };
      nextSessions[newKey] = {
        ...withOptimisticPrompt(base, optimistic),
        state: "Starting",
        reason: null,
        pendingPermissions: [],
      };
      setSessionsNow(nextSessions);

      const moveMap = <T,>(ref: { current: Record<string, T> }, setter: (map: Record<string, T>) => void) => {
        if (!(oldKey in ref.current)) return;
        const map = { ...ref.current };
        const value = map[oldKey];
        delete map[oldKey];
        map[newKey] = value;
        ref.current = map;
        setter(map);
      };
      moveMap(draftsRef, setDraftsByThread);
      moveMap(errorsRef, setErrorsByThread);
      moveMap(pendingRef, setPendingByThread);
      if (wasViewingOld) {
        setActiveThread(newKey);
        syncHeaderConfig(snapshot);
        stickToBottomRef.current = true;
      }
    },
    [setActiveThread, setDraftsByThread, setErrorsByThread, setPendingByThread, setSessionsNow, syncHeaderConfig],
  );

  const applyThreadSwitch = useCallback(
    (snapshot: SessionSnapshot, nextActiveThreadId: string | null, thread?: ThreadSummary) => {
      applyThreadSnapshot(nextActiveThreadId ?? "", snapshot);
      setActiveThread(nextActiveThreadId);
      syncHeaderConfig(snapshot, thread);
      stickToBottomRef.current = true;
      setModelError(null);
    },
    [applyThreadSnapshot, setActiveThread, syncHeaderConfig],
  );

  const loadInitial = useCallback(async () => {
    try {
      let threadError = "";
      const [health, snapshot, threadData] = await Promise.all([
        api.health(),
        api.session(),
        api.threads.list().catch((cause) => {
          threadError = errorMessage(cause);
          return null;
        }),
      ]);
      providersRef.current = health.providers;
      setProviders(health.providers);
      let resolvedActive: string | null = snapshot.activeThreadId ?? null;
      if (threadData) {
        setThreadsSupportedNow(true);
        setThreadsNow(threadData.threads);
        setThreadStatesNow(threadData.threadStates ?? {});
        resolvedActive = threadData.activeThreadId;
      }
      setActiveThread(resolvedActive);
      const key = resolvedActive ?? snapshot.activeThreadId ?? "";
      if (key) {
        // Discard any early event cache under the legacy ephemeral key.
        const nextSessions = { ...sessionsRef.current };
        delete nextSessions[""];
        setSessionsNow(nextSessions);
      }
      applyThreadSnapshot(key, snapshot);
      if (!providerIdRef.current) {
        setProviderIdNow(snapshot.providerId || health.providers[0]?.id || "");
      }
      if (!cwdRef.current) {
        setCwdNow(snapshot.cwd || "");
      }
      setGlobalError(threadError);
    } catch (cause) {
      setGlobalError(errorMessage(cause));
    } finally {
      sessionLoadedRef.current = true;
      setSessionLoaded(true);
    }
  }, [
    applyThreadSnapshot,
    setActiveThread,
    setCwdNow,
    setGlobalError,
    setProviderIdNow,
    setSessionsNow,
    setThreadStatesNow,
    setThreadsNow,
    setThreadsSupportedNow,
  ]);

  useEffect(() => {
    void loadInitial();
  }, [loadInitial]);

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

  useEffect(() => {
    const unsubscribe = api.subscribeEvents({
      onOpen: () => {
        setSseDisconnected(false);
        if (hadDisconnectRef.current) {
          hadDisconnectRef.current = false;
          // Cached states for background threads may be stale after a reconnect;
          // drop them (unless a send is still tracked) and re-read the active thread.
          const activeKey = activeThreadIdRef.current ?? "";
          const kept: Record<string, SessionSnapshot> = {};
          for (const [key, snapshot] of Object.entries(sessionsRef.current)) {
            if (key === activeKey || pendingRef.current[key]) kept[key] = snapshot;
          }
          setSessionsNow(kept);
          void refreshThreadSnapshot(activeKey);
        }
      },
      onError: () => {
        hadDisconnectRef.current = true;
        setSseDisconnected(true);
      },
      onState: (data) => {
        applyThreadEvent(data, (current, event) => applyStateEvent(current, event));
      },
      onTextChunk: (data) => {
        applyThreadEvent(data, (current, event) => applyChunk(current, "assistant", event));
      },
      onThoughtChunk: (data) => {
        applyThreadEvent(data, (current, event) => applyChunk(current, "thought", event));
      },
      onToolUpdate: (data) => {
        applyThreadEvent(data, applyToolUpdate);
      },
      onPermissionRequested: (req) => {
        applyThreadEvent(req, applyPermissionRequested);
      },
      onPermissionResolved: (data) => {
        applyThreadEvent(data, applyPermissionResolved);
      },
      onTurnCompleted: (data) => {
        const key = resolveEventKey(data);
        const accepted = applyThreadEvent(data, (current) => current);
        if (!accepted) return;
        if (data.error) setThreadError(key, data.error);
        void refreshThreadSnapshot(key);
      },
      onWindowCreated: (win) => {
        applyThreadEvent(win, applyWindowCreated);
      },
      onWindowPatched: (win) => {
        applyThreadEvent(win, applyWindowPatched);
      },
      onWindowClosed: (data) => {
        applyThreadEvent(data, applyWindowClosed);
      },
      onModelChanged: (data) => {
        applyThreadEvent(data, applyModelChanged);
      },
      onMessageRemoved: (data) => {
        applyThreadEvent(data, applyMessageRemoved);
      },
      onThreadsChanged: (data) => {
        if (!data || !Array.isArray(data.threads)) return;
        setThreadsSupportedNow(true);
        setThreadsNow(data.threads);
        setThreadStatesNow(data.threadStates ?? {});
        const liveIds = new Set(data.threads.map((thread) => thread.id));
        let sessionsChanged = false;
        const nextSessions = { ...sessionsRef.current };
        for (const key of Object.keys(nextSessions)) {
          if (key && !liveIds.has(key)) {
            delete nextSessions[key];
            sessionsChanged = true;
          }
        }
        if (sessionsChanged) setSessionsNow(nextSessions);
        const stalePending = Object.keys(pendingRef.current).filter((key) => key && !liveIds.has(key));
        if (stalePending.length > 0) {
          const nextPending = { ...pendingRef.current };
          for (const key of stalePending) delete nextPending[key];
          pendingRef.current = nextPending;
          setPendingByThread(nextPending);
        }
        const staleErrors = Object.keys(errorsRef.current).filter((key) => key && !liveIds.has(key));
        if (staleErrors.length > 0) {
          const nextErrors = { ...errorsRef.current };
          for (const key of staleErrors) delete nextErrors[key];
          errorsRef.current = nextErrors;
          setErrorsByThread(nextErrors);
        }
        if (switchingRef.current === null && data.activeThreadId !== activeThreadIdRef.current) {
          setActiveThread(data.activeThreadId);
          const thread = data.threads.find((item) => item.id === data.activeThreadId);
          const snapshot = data.activeThreadId ? sessionsRef.current[data.activeThreadId] : undefined;
          if (snapshot || thread) syncHeaderConfig(snapshot, thread);
        }
      },
      onThreadSnapshot: (data) => {
        const key = data.activeThreadId ?? activeThreadIdRef.current ?? "";
        applyThreadSnapshot(key, data);
        if (
          switchingRef.current === null &&
          data.activeThreadId !== undefined &&
          data.activeThreadId !== activeThreadIdRef.current
        ) {
          setActiveThread(data.activeThreadId);
          const thread = threadsRef.current.find((item) => item.id === data.activeThreadId);
          syncHeaderConfig(data, thread);
          stickToBottomRef.current = true;
        }
      },
    });
    return unsubscribe;
  }, [
    applyThreadEvent,
    applyThreadSnapshot,
    refreshThreadSnapshot,
    resolveEventKey,
    setActiveThread,
    setErrorsByThread,
    setPendingByThread,
    setSessionsNow,
    setThreadError,
    setThreadStatesNow,
    setThreadsNow,
    setThreadsSupportedNow,
    syncHeaderConfig,
  ]);

  const activeKey = activeThreadId ?? "";
  const emptyActive = useMemo(() => createEmptySession(activeThreadId), [activeThreadId]);
  const session = sessions[activeKey] ?? emptyActive;
  const activePending = pendingByThread[activeKey];
  const draft = draftsByThread[activeKey] ?? "";
  const activeThreadError = errorsByThread[activeKey] ?? "";
  const displayState: ConnectionState = activePending
    ? activePending.phase === "starting"
      ? "Starting"
      : session.state === "Offline" || session.state === "Error" || session.state === "AuthRequired"
        ? "Working"
        : session.state
    : session.state;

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
    displayState,
  ]);

  useEffect(() => {
    const el = inputRef.current;
    if (!el) return;
    el.style.height = "40px";
    el.style.height = `${Math.min(el.scrollHeight, 160)}px`;
  }, [draft]);

  const sessionBusy = busy || switchingThreadId !== null;

  const runAction = async (work: () => Promise<void>) => {
    if (switchingRef.current !== null) return;
    setBusy(true);
    setGlobalError("");
    try {
      await work();
    } catch (cause) {
      setGlobalError(errorMessage(cause));
    } finally {
      setBusy(false);
    }
  };

  const sendPromptText = (
    rawText: string,
    opts?: { threadKey?: string; clearDraft?: boolean },
  ) => {
    if (!sessionLoadedRef.current || switchingRef.current !== null) return;
    const key = opts?.threadKey ?? (activeThreadIdRef.current ?? "");
    const clearDraft = opts?.clearDraft ?? true;
    const text = rawText.trim();
    if (!text) return;
    const beforeSession = readSession(key);
    const existingPending = pendingRef.current[key];
    if (existingPending?.phase === "starting") return; // Start is still in flight; ignore duplicate sends.
    if (existingPending?.phase === "prompting" && !isRunningState(beforeSession.state)) return;

    const needsStart = !existingPending && needsStartForSend(beforeSession.state);
    const token = ++sendTokenRef.current;
    const optimistic: SessionMessage = {
      id: `user-${token}-${Date.now()}`,
      role: "user",
      text,
      timestamp: new Date().toISOString(),
    };
    const optimisticPrompt: OptimisticPrompt = {
      optimistic,
      text,
      priorUserTextCount: beforeSession.messages.filter(
        (message) => message.role === "user" && message.text === text,
      ).length,
    };
    const pending: PendingSend = {
      token,
      phase: needsStart ? "starting" : "prompting",
      ...optimisticPrompt,
    };
    setPendingFor(key, pending);
    if (clearDraft) setDraftFor(key, "");
    setThreadError(key, "");
    setDismissedFor(key, null);
    setGlobalError("");
    updateSession(key, (current) => ({
      ...current,
      state: needsStart ? "Starting" : "Working",
      reason: needsStart ? null : current.reason,
      pendingPermissions: needsStart ? [] : current.pendingPermissions,
      messages: [...current.messages, optimistic],
      activeThreadId: key || null,
    }));

    const failDraft = clearDraft ? text : (draftsRef.current[key] ?? "");

    void (async () => {
      let threadKey = key;
      if (needsStart) {
        if (threadsSupportedRef.current && !key) {
          try {
            const created = await api.threads.create({
              providerId: providerIdRef.current || beforeSession.providerId || undefined,
              cwd: cwdRef.current.trim() || beforeSession.cwd || undefined,
            });
            if (!isCurrentToken(key, token)) return;
            const newId = created.activeThreadId;
            adoptNewThreadKey(key, newId, created.snapshot, optimisticPrompt);
            threadKey = newId;
            setThreadsNow([created.thread, ...threadsRef.current.filter((item) => item.id !== created.thread.id)]);
          } catch (cause) {
            if (!isCurrentToken(key, token)) return;
            restoreAfterFailure(key, token, failDraft, optimistic.id, errorMessage(cause), "Offline");
            return;
          }
        }

        const startSession = readSession(threadKey);
        let next: SessionSnapshot;
        try {
          next = await api.start(buildStartPayload(startSession, threadKey));
        } catch (cause) {
          if (!isCurrentToken(threadKey, token)) return;
          restoreAfterFailure(threadKey, token, failDraft, optimistic.id, errorMessage(cause), "Offline");
          return;
        }
        if (!isCurrentToken(threadKey, token)) return;
        applyStartSnapshot(threadKey, next, optimisticPrompt);
        setPendingFor(threadKey, { ...pending, phase: "prompting" });
      }

      try {
        const result = await api.prompt(text, threadKey || null);
        if (!isCurrentToken(threadKey, token)) return;
        if (result.error) {
          restoreAfterFailure(threadKey, token, failDraft, optimistic.id, result.error, "Ready");
          return;
        }
        if (clearPending(threadKey, token)) {
          setThreadError(threadKey, "");
        }
      } catch (cause) {
        if (!isCurrentToken(threadKey, token)) return;
        restoreAfterFailure(threadKey, token, failDraft, optimistic.id, errorMessage(cause), "Ready");
      }
    })();
  };

  const handleSend = () => {
    const key = activeThreadIdRef.current ?? "";
    sendPromptText(draftsRef.current[key] ?? "", { threadKey: key, clearDraft: true });
  };

  const handleAnswerQuestion = async (windowId: string, answer: string | string[]) => {
    const key = activeThreadIdRef.current ?? "";
    const threadId = key || null;
    try {
      const updated = await api.answerWindow(windowId, answer, threadId);
      updateSession(key, (current) => applyWindowPatched(current, updated));
    } catch (cause) {
      setThreadError(key, errorMessage(cause));
      return;
    }
    const answerText = Array.isArray(answer) ? answer.join(", ") : answer;
    sendPromptText(answerText, { threadKey: key, clearDraft: false });
  };

  const handleCancel = () => {
    const key = activeThreadIdRef.current ?? "";
    const threadId = key || null;
    void runAction(async () => {
      await api.cancel(threadId);
      updateSession(key, (current) => ({ ...current, pendingPermissions: [] }));
    });
  };

  const handlePermission = (requestId: string, optionId: string | null) => {
    const key = activeThreadIdRef.current ?? "";
    const threadId = key || null;
    void runAction(async () => {
      await api.respondPermission(requestId, optionId, false, threadId);
      updateSession(key, (current) => ({
        ...current,
        pendingPermissions: current.pendingPermissions.filter((item) => item.requestId !== requestId),
      }));
    });
  };

  const handleAllowAll = (permission: PermissionRequest) => {
    const key = activeThreadIdRef.current ?? "";
    const threadId = key || null;
    void runAction(async () => {
      const allowOptionId = pickAllowOptionId(permission.options);
      if (!allowOptionId) return;
      await api.respondPermission(permission.requestId, allowOptionId, true, threadId);
      updateSession(key, (current) => ({
        ...current,
        pendingPermissions: current.pendingPermissions.filter(
          (item) => item.requestId !== permission.requestId,
        ),
      }));
    });
  };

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

  const focusAfterThreadSwitch = useCallback((drawerClosed = false) => {
    requestAnimationFrame(() => {
      if (!drawerClosed) {
        const sidebarEl = document.getElementById("thread-sidebar");
        const active = document.activeElement;
        const inSidebarEdit =
          Boolean(sidebarEl && active && sidebarEl.contains(active)) &&
          (active?.tagName === "INPUT" || Boolean(active?.closest(".thread-row.confirming")));
        if (inSidebarEdit) return;
      }
      inputRef.current?.focus();
    });
  }, []);

  const handleNewChat = () => {
    const seq = ++threadReqSeqRef.current;
    setSwitching("__new__");
    setGlobalError("");
    setModelError(null);
    void api.threads
      .create({
        providerId: providerIdRef.current || undefined,
        cwd: cwdRef.current.trim() || undefined,
      })
      .then((res) => {
        if (threadReqSeqRef.current !== seq) return;
        setThreadsSupportedNow(true);
        setThreadsNow([res.thread, ...threadsRef.current.filter((item) => item.id !== res.thread.id)]);
        applyThreadSwitch(res.snapshot, res.activeThreadId, res.thread);
        setDraftFor(res.activeThreadId, "");
        setThreadError(res.activeThreadId, "");
        setDismissedFor(res.activeThreadId, null);
        if (isNarrow) setSidebarOpen(false);
        focusAfterThreadSwitch(isNarrow);
      })
      .catch((cause) => {
        if (threadReqSeqRef.current === seq) setGlobalError(errorMessage(cause));
      })
      .finally(() => {
        if (threadReqSeqRef.current === seq) setSwitching(null);
      });
  };

  const handleSelectThread = (threadId: string) => {
    if (threadId === activeThreadIdRef.current && switchingRef.current === null) {
      if (isNarrow) closeNarrowSidebar();
      return;
    }
    const seq = ++threadReqSeqRef.current;
    const thread = threadsRef.current.find((item) => item.id === threadId);
    setSwitching(threadId);
    setGlobalError("");
    setModelError(null);
    void api.threads
      .select(threadId)
      .then((res) => {
        if (threadReqSeqRef.current !== seq) return;
        applyThreadSwitch(res.snapshot, res.activeThreadId, thread);
        if (isNarrow) setSidebarOpen(false);
        focusAfterThreadSwitch(isNarrow);
      })
      .catch((cause) => {
        if (threadReqSeqRef.current === seq) setGlobalError(errorMessage(cause));
      })
      .finally(() => {
        if (threadReqSeqRef.current === seq) setSwitching(null);
      });
  };

  const handleRenameThread = async (threadId: string, title: string) => {
    setGlobalError("");
    try {
      const updated = await api.threads.rename(threadId, title);
      setThreadsNow(threadsRef.current.map((item) => (item.id === threadId ? { ...item, ...updated } : item)));
    } catch (cause) {
      setGlobalError(errorMessage(cause));
      throw cause;
    }
  };

  const handleDeleteThread = async (threadId: string) => {
    const isDeletingActive = threadId === activeThreadIdRef.current;
    const seq = isDeletingActive ? ++threadReqSeqRef.current : threadReqSeqRef.current;
    if (isDeletingActive) {
      setSwitching(threadId);
      setModelError(null);
    }
    setGlobalError("");
    try {
      const res = await api.threads.delete(threadId);
      purgeThreadState(res.deletedId);
      setThreadsNow(threadsRef.current.filter((item) => item.id !== res.deletedId));
      const activeChanged = isDeletingActive || res.activeThreadId !== activeThreadIdRef.current;
      if (threadReqSeqRef.current === seq && isDeletingActive) {
        const nextThread = threadsRef.current.find((item) => item.id === res.activeThreadId);
        applyThreadSwitch(res.snapshot, res.activeThreadId, nextThread);
        focusAfterThreadSwitch(false);
      } else if (res.activeThreadId && res.activeThreadId === activeThreadIdRef.current) {
        // Inactive deletion can still update the active thread's snapshot; merge by seq.
        applyThreadSnapshot(res.activeThreadId, res.snapshot);
      } else if (activeChanged && res.activeThreadId === null && threadReqSeqRef.current === seq) {
        applyThreadSwitch(res.snapshot, null);
      }
    } catch (cause) {
      setGlobalError(errorMessage(cause));
      throw cause;
    } finally {
      if (isDeletingActive && threadReqSeqRef.current === seq) {
        setSwitching(null);
      }
    }
  };

  const handleSelectModel = async (modelId: string) => {
    const key = activeThreadIdRef.current ?? "";
    setModelBusy(true);
    setModelError(null);
    try {
      const res = await api.setModel(modelId, key || null);
      updateSession(key, (current) => ({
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

  const handleDismissBanner = () => {
    const key = activeThreadIdRef.current ?? "";
    const currentSession = readSession(key);
    setThreadError(key, "");
    if (errorRef.current) setGlobalError("");
    if (currentSession.reason && isErrorLikeState(currentSession.state)) {
      setDismissedFor(key, { reason: currentSession.reason, seq: currentSession.eventSeq ?? 0 });
    }
  };

  const isRunning = isRunningState(displayState);
  const canCancel = canCancelState(displayState);
  const dismissed = dismissedByThread[activeKey];
  const suppressReason = Boolean(
    dismissed &&
      dismissed.reason === session.reason &&
      (session.eventSeq ?? 0) <= dismissed.seq,
  );
  const showSessionReason =
    isErrorLikeState(displayState) && Boolean(session.reason) && !suppressReason;
  const waitingPermissionText =
    displayState === "WaitingPermission" && session.pendingPermissions.length > 0
      ? "Permission needed"
      : "";
  const bannerText =
    activeThreadError ||
    error ||
    waitingPermissionText ||
    (showSessionReason ? session.reason ?? "" : "") ||
    (sseDisconnected ? "Live event stream disconnected. Reconnecting…" : "");
  const bannerIsError = Boolean(activeThreadError || error || showSessionReason);
  const showDismiss = Boolean(activeThreadError || error || showSessionReason);

  const transcriptItems = useMemo(() => groupTranscriptItems(session.messages), [session.messages]);
  const lastTranscriptItem = transcriptItems[transcriptItems.length - 1];
  const showStandaloneThinking =
    displayState === "Working" && lastTranscriptItem?.kind !== "activity";

  const showStatusPill = displayState !== "Offline" && displayState !== "Ready";

  const sidebarThreadStates = useMemo(() => {
    const merged: Record<string, string> = { ...threadStates };
    for (const [id, snapshot] of Object.entries(sessions)) {
      if (!id) continue;
      const pending = pendingByThread[id];
      const state = pending?.phase === "starting" ? "Starting" : snapshot.state;
      if (state === "Offline") delete merged[id];
      else merged[id] = state;
    }
    if (activeThreadId) {
      if (displayState === "Offline") delete merged[activeThreadId];
      else merged[activeThreadId] = displayState;
    }
    return merged;
  }, [activeThreadId, displayState, pendingByThread, sessions, threadStates]);

  const textareaDisabled = !sessionLoaded || switchingThreadId !== null;
  const sendDisabled =
    sessionBusy ||
    !sessionLoaded ||
    activePending?.phase === "starting" ||
    (activePending?.phase === "prompting" && !isRunningState(session.state));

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
          {showStatusPill && (
            <span
              className={`pill status-pill tone-${stateTone(displayState)}`}
              data-testid="connection-status"
              data-state={displayState}
              role="status"
              aria-live="polite"
            >
              <i className="dot" aria-hidden="true" />
              {STATE_LABELS[displayState]}
            </span>
          )}
        </div>

        <div className="overlay-controls">
          <select
            className="input compact-input"
            aria-label="Provider"
            data-testid="provider-select"
            title={providers.find((provider) => provider.id === providerId)?.displayName || providerId || "Provider"}
            value={providerId}
            disabled={isRunning || sessionBusy}
            onChange={(event) => setProviderIdNow(event.target.value)}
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
            onChange={(event) => setCwdNow(event.target.value)}
          />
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
            threadStates={sidebarThreadStates}
            onNewChat={handleNewChat}
            onSelectThread={handleSelectThread}
            onRenameThread={handleRenameThread}
            onDeleteThread={handleDeleteThread}
            onClose={closeNarrowSidebar}
          />
        )}

        <div className="overlay-main">
          {bannerText && (
            <div
              className={`banner overlay-banner ${bannerIsError ? "error" : ""}`}
              data-testid="status-banner"
              role={bannerIsError ? "alert" : "status"}
            >
              <span className="overlay-banner-text" title={bannerText}>
                {bannerText}
              </span>
              <div className="row">
                {canCancel && (
                  <button type="button" className="btn" disabled={sessionBusy} onClick={handleCancel}>
                    Cancel turn
                  </button>
                )}
                {showDismiss && (
                  <button type="button" className="btn" onClick={handleDismissBanner}>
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
              <div className="empty">Ask anything to get started.</div>
            )}

            {transcriptItems.map((item, idx) => {
              if (item.kind === "activity") {
                const isTrailing = idx === transcriptItems.length - 1;
                const isTrailingWorking = displayState === "Working" && isTrailing;
                const isTrailingActive =
                  isTrailing &&
                  (displayState === "Working" ||
                    displayState === "WaitingPermission" ||
                    displayState === "Stalled");
                return (
                  <ActivityStack
                    key={`activity:${item.id}`}
                    id={item.id}
                    items={item.items}
                    isWorking={isTrailingWorking}
                    isActiveTurn={isTrailingActive}
                    highlightLatestThought={
                      isTrailing &&
                      displayState === "WaitingPermission" &&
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
                  threadId={activeThreadId}
                  isSystemNote={item.isSystemNote}
                  onAnswerQuestion={handleAnswerQuestion}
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

          <footer className="composer" data-testid="chat-composer">
            <div className="composer-card">
              <textarea
                ref={inputRef}
                className="composer-input chat-composer-input"
                data-testid="chat-input"
                aria-label="Prompt"
                rows={1}
                value={draft}
                disabled={textareaDisabled}
                placeholder={
                  !sessionLoaded
                    ? "Loading…"
                    : switchingThreadId !== null
                      ? "Switching thread…"
                      : "Ask anything…"
                }
                onChange={(event) => setDraftFor(activeThreadIdRef.current ?? "", event.target.value)}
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
                    disabled={canCancel && !draft.trim() ? sessionBusy : sendDisabled || (!canCancel && !draft.trim())}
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
        onToggleTheme={() => setTheme((prev) => (prev === "dark" ? "light" : "dark"))}
        models={session.availableModels}
        currentModelId={session.currentModelId}
        modelDisabled={modelBusy || displayState !== "Ready"}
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
  threadId,
  isSystemNote = false,
  onAnswerQuestion,
}: {
  message: SessionMessage;
  windows?: Record<string, ChatWindow>;
  theme: Theme;
  threadId: string | null;
  isSystemNote?: boolean;
  onAnswerQuestion?: (windowId: string, answer: string | string[]) => Promise<void> | void;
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
    return (
      <ChatWindowCard
        window={win}
        theme={theme}
        threadId={threadId}
        onAnswerQuestion={onAnswerQuestion}
      />
    );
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
