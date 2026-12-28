// Pieces of a chat, shared by the main chat and each window's chat.
import { ArrowUp, Square } from "lucide-react";
import { ChatWindowCard } from "./ChatWindowCard";
import { MarkdownContent } from "./MarkdownContent";
import { pickAllowOptionId } from "./sessionState";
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

export function MessageItem({
  message,
  windows,
  theme = "light",
  isSystemNote = false,
  onOpenAsTab,
  tabIds,
  onShowTab,
}: {
  message: SessionMessage;
  windows?: Record<string, ChatWindow>;
  theme?: "light" | "dark";
  isSystemNote?: boolean;
  onOpenAsTab?: (win: ChatWindow) => void;
  tabIds?: string[];
  onShowTab?: (id: string) => void;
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
    return <ChatWindowCard window={win} theme={theme} onOpenAsTab={onOpenAsTab} inTab={tabIds?.includes(win.id)} onShowTab={onShowTab} />;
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

// Tool input arrives as JSON. Show the command or file change as text, and keep every other field: the user is consenting to all of it.
function readableDetail(detail: string): string {
  let input: unknown;
  try {
    input = JSON.parse(detail);
  } catch {
    return detail.endsWith("…") ? `${detail}\n\n(Cut off: the rest is not shown.)` : detail;
  }
  if (!input || typeof input !== "object" || Array.isArray(input)) return detail;
  const { command, fileName, diff, ...rest } = input as Record<string, unknown>;
  let main: string;
  const others: Record<string, unknown> = rest;
  if (typeof command === "string") {
    main = command;
    if (fileName !== undefined) others.fileName = fileName;
    if (diff !== undefined) others.diff = diff;
  } else if (typeof fileName === "string" && typeof diff === "string") {
    main = `File: ${fileName}\n\n${diff}`;
    if (command !== undefined) others.command = command;
  } else {
    return JSON.stringify(input, null, 2);
  }
  // Characters that reorder text could make a command read as something else.
  main = main.replace(/[\u202a-\u202e\u2066-\u2069]/g, (c) => `\\u${c.charCodeAt(0).toString(16)}`);
  return Object.keys(others).length ? `${main}\n\nAlso sent:\n${JSON.stringify(others, null, 2)}` : main;
}

export function PermissionCard({
  permission,
  disabled = false,
  onPick,
  onAllowAll,
}: {
  permission: PermissionRequest;
  disabled?: boolean;
  onPick: (optionId: string | null) => void;
  onAllowAll?: () => void;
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
        {onAllowAll && pickAllowOptionId(permission.options) && (
          <button
            type="button"
            className="btn"
            data-testid={`permission-allow-all:${permission.requestId}`}
            title="Approve this and remaining permission prompts for this session"
            disabled={disabled}
            onClick={onAllowAll}
          >
            Allow all (session)
          </button>
        )}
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
