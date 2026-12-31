// Pieces of a chat, shared by the main chat and each window's chat.
import { useEffect, useRef, useState } from "react";
import { ArrowUp, Square } from "lucide-react";
import { ChatWindowCard } from "./ChatWindowCard";
import { MarkdownContent } from "./MarkdownContent";
import type { ChatWindow, PermissionRequest, SessionMessage } from "./types";

type ComposerSendMode = "send" | "stop";

export function ComposerSendButton({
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

function useSmoothedText(text: string, streaming: boolean): string {
  const [shown, setShown] = useState(text.length);
  const shownRef = useRef(text.length);
  const targetRef = useRef(text.length);
  targetRef.current = text.length;

  useEffect(() => {
    if (!streaming || shownRef.current > text.length) {
      shownRef.current = text.length;
      setShown(text.length);
      return;
    }
    if (shownRef.current >= text.length) return;
    let raf = 0;
    const tick = () => {
      const target = targetRef.current;
      const cur = shownRef.current;
      if (cur >= target) return;
      const step = Math.max(2, Math.ceil((target - cur) * 0.14));
      const next = Math.min(target, cur + step);
      shownRef.current = next;
      setShown(next);
      if (next < target) raf = requestAnimationFrame(tick);
    };
    raf = requestAnimationFrame(tick);
    return () => cancelAnimationFrame(raf);
  }, [text.length, streaming]);

  return streaming ? text.slice(0, shown) : text;
}

export function MessageItem({
  message,
  windows,
  theme = "light",
  isSystemNote = false,
  onOpenAsTab,
  tabIds,
  onShowTab,
  streaming = false,
}: {
  message: SessionMessage;
  windows?: Record<string, ChatWindow>;
  theme?: "light" | "dark";
  isSystemNote?: boolean;
  onOpenAsTab?: (win: ChatWindow) => void;
  tabIds?: string[];
  onShowTab?: (id: string) => void;
  streaming?: boolean;
}) {
  const time = new Date(message.timestamp).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
  const cleanText = message.role === "assistant" && !isSystemNote ? message.text.replace(/^(SEEN:|WINDOW CHECK:).*$/gm, "") : "";
  const displayText = useSmoothedText(cleanText, streaming && message.role === "assistant" && !isSystemNote);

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
    if (!win || win.loadError) {
      const errorText = win?.loadError ?? "This window's files are missing or could not be loaded.";
      return (
        <article
          className="window-card window-card-error"
          data-testid={`window-load-error-${win?.id ?? message.windowId ?? message.id}`}
          role="alert"
        >
          <div className="window-error-body">
            <div className="window-error-msg">
              <strong>{win?.title || message.text || message.windowId || "Window"}</strong>: {errorText}
            </div>
          </div>
        </article>
      );
    }
    return <ChatWindowCard window={win} theme={theme} onOpenAsTab={onOpenAsTab} inTab={tabIds?.includes(win.id)} onShowTab={onShowTab} />;
  }

  if (isSystemNote || message.role === "system") {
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
    <article className={`bubble agent${streaming ? " is-streaming" : ""}`} data-testid={`message:assistant:${message.id}`}>
      <div className="bubble-main">
        {/* The window check's proof lines are for Quixote, not the reader. */}
        <MarkdownContent text={displayText} />
        <div className="bubble-time">{time}</div>
      </div>
    </article>
  );
}

// Tool input arrives as JSON. Show the command or file change as text, and keep every other field: the user is consenting to all of it.
function formatDetail(detail: string): string {
  let input: unknown;
  try {
    input = JSON.parse(detail);
  } catch {
    return detail;
  }
  if (!input || typeof input !== "object" || Array.isArray(input)) return detail;
  const { command, ...rest } = input as Record<string, unknown>;
  let main: string;
  let others: Record<string, unknown> = rest;
  if (typeof command === "string") {
    main = command;
  } else if (command === undefined && typeof rest.fileName === "string" && typeof rest.diff === "string") {
    const { fileName, diff, ...left } = rest;
    main = `File: ${fileName}\n\n${diff}`;
    others = left;
  } else {
    return JSON.stringify(input, null, 2);
  }
  return Object.keys(others).length ? `${main}\n\nAlso sent:\n${JSON.stringify(others, null, 2)}` : main;
}

export function readableDetail(detail: string): string {
  return (
    formatDetail(detail)
      // A run of blank lines must not push the rest out of sight.
      .replace(/(\n[ \t]*){4,}\n/g, "\n\n⋯ blank lines ⋯\n\n")
      // Characters that reorder text could make a command read as something else.
      .replace(/[\u061c\u200e\u200f\u202a-\u202e\u2066-\u2069]/g, (c) => `\\u${c.charCodeAt(0).toString(16).padStart(4, "0")}`)
  );
}

// Said outside the scroll box, where it cannot be scrolled past.
export function detailNotice(detail: string): string {
  const lines = readableDetail(detail).split("\n").length;
  const cut = detail.endsWith("…") ? "Cut off: the rest is not shown. " : "";
  return lines > 7 || detail.length > 500 ? `${cut}Long request (${lines} lines). Scroll to read all of it before allowing.` : cut;
}

export function PermissionCard({
  permission,
  disabled = false,
  onPick,
}: {
  permission: PermissionRequest;
  disabled?: boolean;
  onPick: (optionId: string | null) => void;
}) {
  return (
    <section
      className="perm-card"
      data-testid={`permission-card:${permission.requestId}`}
      aria-label={`Permission requested: ${permission.title}`}
      aria-live="polite"
    >
      <div className="perm-head">
        <span className="pill soft">Permission needed</span>
        <b tabIndex={0}>{permission.title}</b>
      </div>
      {permission.detail && (
        <pre className="code perm-detail" tabIndex={0}>
          {readableDetail(permission.detail)}
        </pre>
      )}
      {permission.detail && detailNotice(permission.detail) && <p className="perm-note">{detailNotice(permission.detail)}</p>}
      <div className="row wrap">
        {permission.options.map((option) => (
          <button
            key={option.optionId}
            type="button"
            className={option.kind.toLowerCase().includes("allow") ? "btn primary" : "btn"}
            data-testid={`permission-option:${permission.requestId}:${option.optionId}`}
            disabled={disabled}
            onClick={() => onPick(option.optionId)}
          >
            {option.name}
          </button>
        ))}
        <button
          type="button"
          className="btn"
          data-testid={`permission-deny:${permission.requestId}`}
          disabled={disabled}
          onClick={() => onPick(null)}
        >
          Cancel
        </button>
      </div>
    </section>
  );
}
