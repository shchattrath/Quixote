import { Component, type ReactNode } from "react";
import type { ChatWindow } from "./types";
import { JsonFallbackRenderer, resolveWindowRenderer, type UiTheme } from "./windowRegistry";

class WindowErrorBoundary extends Component<
  { fallback: ReactNode; children: ReactNode },
  { hasError: boolean }
> {
  state = { hasError: false };

  static getDerivedStateFromError() {
    return { hasError: true };
  }

  render() {
    return this.state.hasError ? this.props.fallback : this.props.children;
  }
}

export function ChatWindowCard({ window: win, theme }: { window: ChatWindow; theme: UiTheme }) {
  const Renderer = resolveWindowRenderer(win.type);

  return (
    <section
      className={`chat-window status-${win.status}`}
      data-testid={`chat-window:${win.id}`}
      data-window-type={win.type}
      data-window-status={win.status}
      aria-label={win.title}
    >
      <header className="chat-window-head">
        <div className="chat-window-title-group">
          <strong className="chat-window-title">{win.title}</strong>
          <span className="pill soft">{win.type}</span>
        </div>
        <div className="chat-window-meta">
          <span className="pill soft">v{win.version}</span>
          <span className={`pill status-pill window-status-${win.status}`}>{win.status}</span>
        </div>
      </header>

      {win.error && (
        <div className="window-error-msg" role="alert">
          {win.error}
        </div>
      )}

      {win.status !== "closed" && (
        <div className="chat-window-body">
          <WindowErrorBoundary
            key={`${win.type}:${win.version}`}
            fallback={<JsonFallbackRenderer window={win} theme={theme} />}
          >
            <Renderer window={win} theme={theme} />
          </WindowErrorBoundary>
        </div>
      )}
    </section>
  );
}
