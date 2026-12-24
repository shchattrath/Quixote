import { useCallback, useEffect, useRef, useState } from "react";
import { Moon, Play, RotateCw, Square, Sun, Terminal } from "lucide-react";
import { api } from "./api";
import type { ConnectionState, PermissionRequest, ProviderInfo, SessionMessage, SessionSnapshot } from "./types";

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
  const [sseDisconnected, setSseDisconnected] = useState(false);
  const [theme, setTheme] = useState<Theme>(readInitialTheme);
  const listRef = useRef<HTMLDivElement>(null);
  const inputRef = useRef<HTMLTextAreaElement>(null);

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

    source.onopen = () => setSseDisconnected(false);
    source.onerror = () => {
      if (source.readyState === EventSource.CLOSED) setSseDisconnected(true);
    };

    source.addEventListener("state", (event) => {
      const data = JSON.parse((event as MessageEvent).data) as { state: ConnectionState; reason?: string | null };
      setSession((current) => ({ ...current, state: data.state, reason: data.reason ?? null }));
    });

    source.addEventListener("text_chunk", (event) => {
      const data = JSON.parse((event as MessageEvent).data) as { text: string };
      if (!data.text) return;
      setSession((current) => {
        const messages = [...current.messages];
        const last = messages[messages.length - 1];
        if (last && last.role === "assistant") {
          messages[messages.length - 1] = { ...last, text: last.text + data.text };
        } else {
          messages.push({
            id: `assistant-${Date.now()}-${messages.length}`,
            role: "assistant",
            text: data.text,
            timestamp: new Date().toISOString(),
          });
        }
        return { ...current, messages };
      });
    });

    source.addEventListener("thought_chunk", (event) => {
      const data = JSON.parse((event as MessageEvent).data) as { text: string };
      if (!data.text) return;
      setSession((current) => {
        const messages = [...current.messages];
        const last = messages[messages.length - 1];
        if (last && last.role === "thought") {
          messages[messages.length - 1] = { ...last, text: last.text + data.text };
        } else {
          messages.push({
            id: `thought-${Date.now()}-${messages.length}`,
            role: "thought",
            text: data.text,
            timestamp: new Date().toISOString(),
          });
        }
        return { ...current, messages };
      });
    });

    source.addEventListener("tool_update", (event) => {
      const data = JSON.parse((event as MessageEvent).data) as {
        id: string;
        title?: string | null;
        status?: string | null;
        kind?: string | null;
      };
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
      const req = JSON.parse((event as MessageEvent).data) as PermissionRequest;
      setSession((current) => ({
        ...current,
        state: "WaitingPermission",
        pendingPermissions: [
          ...current.pendingPermissions.filter((item) => item.requestId !== req.requestId),
          req,
        ],
      }));
    });

    source.addEventListener("turn_completed", (event) => {
      const data = JSON.parse((event as MessageEvent).data) as {
        stopReason?: string;
        error?: string | null;
      };
      if (data.error) setError(data.error);
      void api.session().then(setSession).catch(() => {});
    });

    return () => source.close();
  }, []);

  useEffect(() => {
    const el = listRef.current;
    if (el) el.scrollTop = el.scrollHeight;
  }, [session.messages.length, session.pendingPermissions.length]);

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
    if (!text || busy || session.state !== "Ready") return;
    setDraft("");
    setSession((current) => ({
      ...current,
      state: "Working",
      messages: [
        ...current.messages,
        { id: `user-${Date.now()}`, role: "user", text, timestamp: new Date().toISOString() },
      ],
    }));
    void runAction(async () => {
      const result = await api.prompt(text);
      if (result.error) setError(result.error);
    });
  };

  const handleCancel = () =>
    void runAction(async () => {
      await api.cancel();
    });

  const handlePermission = (requestId: string, optionId: string | null) =>
    void runAction(async () => {
      await api.respondPermission(requestId, optionId);
      setSession((current) => ({
        ...current,
        pendingPermissions: current.pendingPermissions.filter((item) => item.requestId !== requestId),
      }));
    });

  const isRunning = session.state === "Ready" || session.state === "Working" || session.state === "WaitingPermission" || session.state === "Starting" || session.state === "Stalled";
  const canCancel = session.state === "Working" || session.state === "Stalled";
  const effectiveState: ConnectionState = session.state;

  return (
    <div className="overlay-shell">
      <header className="topbar overlay-topbar">
        <div className="overlay-brand">
          <strong>Quixote</strong>
          <span
            className={`pill status-pill tone-${stateTone(effectiveState)}`}
            data-testid="connection-status"
            data-state={effectiveState}
          >
            <i className="dot" />
            {STATE_LABELS[effectiveState]}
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
            {sseDisconnected
              ? "Event stream disconnected. Waiting to reconnect…"
              : error || session.reason}
          </span>
          {canCancel && (
            <button type="button" className="btn" onClick={handleCancel}>
              Cancel turn
            </button>
          )}
          {!isRunning && (
            <button type="button" className="btn" onClick={handleStart}>
              Retry
            </button>
          )}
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
              : `Session is ${STATE_LABELS[effectiveState].toLowerCase()}…`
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
            disabled={busy || session.state !== "Ready" || !draft.trim()}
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
