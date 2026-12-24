import { useCallback, useEffect, useRef, useState } from "react";
import { Moon, Play, RotateCw, Square, Sun, Terminal } from "lucide-react";
import { api } from "./api";
import type {
  ChunkEvent,
  ConnectionState,
  PermissionRequest,
  PermissionResolvedEvent,
  ProviderInfo,
  SessionMessage,
  SessionSnapshot,
  StateEvent,
  ToolUpdateEvent,
  TurnCompletedEvent,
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

function parseEvent<T>(event: Event): T | null {
  try {
    return JSON.parse((event as MessageEvent).data) as T;
  } catch {
    return null;
  }
}

function applyChunk(
  messages: SessionMessage[],
  role: "assistant" | "thought",
  chunk: ChunkEvent,
): SessionMessage[] {
  if (!chunk.text) return messages;
  const next = [...messages];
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
  return next;
}

export default function App() {
  const [providers, setProviders] = useState<ProviderInfo[]>([]);
  const [session, setSession] = useState<SessionSnapshot>(EMPTY_SESSION);
  const [providerId, setProviderId] = useState("");
  const [cwd, setCwd] = useState("");
  const [draft, setDraft] = useState("");
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const [sending, setSending] = useState(false);
  const [sseDisconnected, setSseDisconnected] = useState(false);
  const [theme, setTheme] = useState<Theme>(readInitialTheme);
  const listRef = useRef<HTMLDivElement>(null);
  const inputRef = useRef<HTMLTextAreaElement>(null);
  const hadDisconnectRef = useRef(false);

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

  const loadInitial = useCallback(async () => {
    try {
      const [health, snapshot] = await Promise.all([api.health(), api.session()]);
      setProviders(health.providers);
      setSession(snapshot);
      setProviderId((current) => current || snapshot.providerId || health.providers[0]?.id || "");
      setCwd((current) => current || snapshot.cwd || "");
      setError("");
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
    }
  }, []);

  useEffect(() => {
    void loadInitial();
  }, [loadInitial]);

  useEffect(() => {
    const source = new EventSource("/api/events");

    source.onopen = () => {
      setSseDisconnected(false);
      if (hadDisconnectRef.current) {
        hadDisconnectRef.current = false;
        void api.session().then(setSession).catch(() => {});
      }
    };

    source.onerror = () => {
      hadDisconnectRef.current = true;
      setSseDisconnected(true);
    };

    source.addEventListener("state", (event) => {
      const data = parseEvent<StateEvent>(event);
      if (!data) return;
      setSession((current) => ({
        ...current,
        state: data.state,
        reason: data.reason ?? null,
        pendingPermissions:
          data.state === "Ready" || data.state === "Offline" || data.state === "Error"
            ? []
            : current.pendingPermissions,
      }));
    });

    const onChunk = (role: "assistant" | "thought") => (event: Event) => {
      const data = parseEvent<ChunkEvent>(event);
      if (!data) return;
      setSession((current) => ({
        ...current,
        messages: applyChunk(current.messages, role, data),
      }));
    };

    source.addEventListener("text_chunk", onChunk("assistant"));
    source.addEventListener("thought_chunk", onChunk("thought"));

    source.addEventListener("tool_update", (event) => {
      const data = parseEvent<ToolUpdateEvent>(event);
      if (!data) return;
      setSession((current) => {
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
      });
    });

    source.addEventListener("permission_requested", (event) => {
      const req = parseEvent<PermissionRequest>(event);
      if (!req) return;
      setSession((current) => ({
        ...current,
        state: "WaitingPermission",
        pendingPermissions: [
          ...current.pendingPermissions.filter((item) => item.requestId !== req.requestId),
          req,
        ],
      }));
    });

    source.addEventListener("permission_resolved", (event) => {
      const data = parseEvent<PermissionResolvedEvent>(event);
      if (!data) return;
      setSession((current) => ({
        ...current,
        pendingPermissions: current.pendingPermissions.filter(
          (item) => item.requestId !== data.requestId,
        ),
      }));
    });

    source.addEventListener("turn_completed", (event) => {
      const data = parseEvent<TurnCompletedEvent>(event);
      if (data?.error) setError(data.error);
      void api.session().then(setSession).catch(() => {});
    });

    return () => source.close();
  }, []);

  const lastMessageLength = session.messages[session.messages.length - 1]?.text.length ?? 0;

  useEffect(() => {
    const el = listRef.current;
    if (!el) return;
    const nearBottom = el.scrollHeight - el.scrollTop - el.clientHeight < 80;
    if (nearBottom) el.scrollTop = el.scrollHeight;
  }, [session.messages.length, lastMessageLength, session.pendingPermissions.length]);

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
      const next = await api.start({
        providerId: providerId || providers[0]?.id || "",
        cwd: cwd.trim() || ".",
      });
      setSession(next);
    });

  const handleStop = () =>
    void runAction(async () => {
      const next = await api.stop();
      setSession(next);
    });

  const handleSend = () => {
    const text = draft.trim();
    if (!text || sending || busy || session.state !== "Ready") return;
    const optimisticId = `user-${Date.now()}`;
    setDraft("");
    setError("");
    setSending(true);
    setSession((current) => ({
      ...current,
      state: "Working",
      messages: [
        ...current.messages,
        { id: optimisticId, role: "user", text, timestamp: new Date().toISOString() },
      ],
    }));

    void api
      .prompt(text)
      .then((result) => {
        if (result.error) {
          setError(result.error);
          setDraft((current) => current || text);
          void api.session().then(setSession).catch(() => {
            setSession((current) => ({
              ...current,
              state: "Ready",
              messages: current.messages.filter((item) => item.id !== optimisticId),
            }));
          });
        }
      })
      .catch((cause) => {
        setError(cause instanceof Error ? cause.message : String(cause));
        setDraft((current) => current || text);
        setSession((current) => ({
          ...current,
          state: current.state === "Working" ? "Ready" : current.state,
          messages: current.messages.filter((item) => item.id !== optimisticId),
        }));
      })
      .finally(() => setSending(false));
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

          <button
            type="button"
            className="icon-btn"
            aria-label={`Switch to ${theme === "dark" ? "light" : "dark"} mode`}
            onClick={toggleTheme}
          >
            {theme === "dark" ? <Sun size={16} /> : <Moon size={16} />}
          </button>
        </div>
      </header>

      {(error || session.reason || sseDisconnected) && (
        <div className="banner error overlay-banner" data-testid="status-banner" role="alert">
          <span>
            {error || session.reason || "Live event stream disconnected. Reconnecting…"}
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

      <main className="chat-thread" data-testid="message-list" ref={listRef}>
        {session.messages.length === 0 && (
          <div className="empty">
            {session.state === "Ready"
              ? "Session ready. Send a prompt below."
              : "Start a provider session above to begin."}
          </div>
        )}

        {session.messages.map((message) => (
          <MessageItem key={message.id} message={message} />
        ))}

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
              <b>{permission.title}</b>
            </div>
            {permission.detail && <pre className="code perm-detail">{permission.detail}</pre>}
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
        <textarea
          ref={inputRef}
          className="input grow chat-composer-input"
          data-testid="chat-input"
          aria-label="Prompt"
          rows={1}
          value={draft}
          disabled={session.state !== "Ready"}
          placeholder={
            session.state === "Ready"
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
        {canCancel ? (
          <button
            type="button"
            className="btn danger"
            data-testid="chat-cancel"
            disabled={busy}
            onClick={handleCancel}
          >
            Cancel
          </button>
        ) : (
          <button
            type="button"
            className="btn primary"
            data-testid="chat-send"
            disabled={busy || sending || session.state !== "Ready" || !draft.trim()}
            onClick={handleSend}
          >
            Send
          </button>
        )}
      </footer>
    </div>
  );
}

function MessageItem({ message }: { message: SessionMessage }) {
  const time = new Date(message.timestamp).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });

  if (message.role === "user") {
    return (
      <article className="bubble user" data-testid={`message:user:${message.id}`}>
        <div className="bubble-text">{message.text}</div>
        <div className="bubble-time">You · {time}</div>
      </article>
    );
  }

  if (message.role === "thought") {
    return (
      <details className="thought-card" data-testid={`message:thought:${message.id}`}>
        <summary>Thinking</summary>
        <div className="bubble-text">{message.text}</div>
      </details>
    );
  }

  if (message.role === "tool") {
    return (
      <div className="tool-card" data-testid={`message:tool:${message.toolCallId ?? message.id}`}>
        <Terminal size={14} />
        <span className="tool-title">{message.text}</span>
        {message.toolKind && <span className="pill soft">{message.toolKind}</span>}
        {message.toolStatus && <span className="pill soft">{message.toolStatus}</span>}
      </div>
    );
  }

  return (
    <article className="bubble agent" data-testid={`message:assistant:${message.id}`}>
      <div className="bubble-main">
        <div className="bubble-text">{message.text}</div>
        <div className="bubble-time">{time}</div>
      </div>
    </article>
  );
}
