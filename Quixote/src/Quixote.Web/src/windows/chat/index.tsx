import { Component, type ReactNode } from "react";
import type { SessionMessage } from "../../types";

export interface PrivilegedChatWindowProps {
  /** Rendered chat content (unchanged visuals in v1; redesign drops directly into this folder). */
  children: ReactNode;
  /** Current thread id for scoped fallback recovery. */
  threadId?: string | null;
  /** Current unsent draft text preserved across fallback recovery. */
  draft?: string;
  /** Existing thread messages preserved in fallback view. */
  messages?: SessionMessage[];
}

export interface ChatFallbackProps {
  threadId?: string | null;
  draft?: string;
  messages?: SessionMessage[];
  error?: string | null;
  onRetry?: () => void;
}

/**
 * Plain zero-dependency fallback for the privileged chat window.
 * Preserves existing thread visibility, unsent draft, and safe retry without duplicate sends.
 */
export function PlainChatFallback({ draft, messages = [], error, onRetry }: ChatFallbackProps) {
  return (
    <div className="chat-fallback" data-testid="chat-window-fallback" role="alert">
      <div className="chat-fallback-header">
        <strong>Chat view encountered an error</strong>
        {error && <p className="chat-fallback-error">{error}</p>}
        {onRetry && (
          <button type="button" className="btn" onClick={onRetry}>
            Retry chat view
          </button>
        )}
      </div>
      {messages.length > 0 && (
        <div className="chat-fallback-messages">
          {messages.slice(-10).map((m) => (
            <div key={m.id} className="chat-fallback-msg">
              <strong>{m.role}:</strong> {m.text}
            </div>
          ))}
        </div>
      )}
      {draft && (
        <div className="chat-fallback-draft" data-testid="chat-fallback-draft">
          <strong>Unsent draft preserved:</strong> {draft}
        </div>
      )}
    </div>
  );
}

class ChatWindowErrorBoundary extends Component<
  {
    resetKey: string;
    threadId?: string | null;
    draft?: string;
    messages?: SessionMessage[];
    children: ReactNode;
  },
  { hasError: boolean; errorMessage: string | null; lastResetKey: string }
> {
  state = { hasError: false, errorMessage: null as string | null, lastResetKey: this.props.resetKey };

  static getDerivedStateFromError(error: unknown) {
    return {
      hasError: true,
      errorMessage: error instanceof Error ? error.message : String(error),
    };
  }

  static getDerivedStateFromProps(
    props: { resetKey: string },
    state: { hasError: boolean; lastResetKey: string },
  ) {
    if (props.resetKey !== state.lastResetKey) {
      return { hasError: false, errorMessage: null, lastResetKey: props.resetKey };
    }
    return null;
  }

  render() {
    if (this.state.hasError) {
      return (
        <PlainChatFallback
          threadId={this.props.threadId}
          draft={this.props.draft}
          messages={this.props.messages}
          error={this.state.errorMessage}
          onRetry={() => this.setState({ hasError: false, errorMessage: null })}
        />
      );
    }
    return this.props.children;
  }
}

/**
 * Privileged built-in Chat window host boundary.
 * Wraps the chat pane in a scoped ErrorBoundary so a chat render failure never bricks sibling tabs.
 */
export function PrivilegedChatWindow({
  children,
  threadId,
  draft,
  messages,
}: PrivilegedChatWindowProps) {
  return (
    <ChatWindowErrorBoundary
      resetKey={threadId ?? "default"}
      threadId={threadId}
      draft={draft}
      messages={messages}
    >
      {children}
    </ChatWindowErrorBoundary>
  );
}
