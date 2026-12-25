import { Component, useEffect, useRef, useState, type ReactNode } from "react";
import { Check, ChevronDown, ChevronRight, Code2, Copy, Maximize2, X } from "lucide-react";
import { CodeBlock } from "./CodeBlock";
import type { ChatWindow } from "./types";
import {
  JsonFallbackRenderer,
  getWindowSource,
  resolveWindowRenderer,
  type UiTheme,
  type WindowRuntimeError,
} from "./windowRegistry";

class WindowErrorBoundary extends Component<
  { resetKey: string; fallback: ReactNode; children: ReactNode },
  { hasError: boolean; lastResetKey: string }
> {
  state = { hasError: false, lastResetKey: this.props.resetKey };

  static getDerivedStateFromError() {
    return { hasError: true };
  }

  static getDerivedStateFromProps(
    props: { resetKey: string },
    state: { hasError: boolean; lastResetKey: string },
  ) {
    if (props.resetKey !== state.lastResetKey) {
      return { hasError: false, lastResetKey: props.resetKey };
    }
    return null;
  }

  render() {
    return this.state.hasError ? this.props.fallback : this.props.children;
  }
}

export function ChatWindowCard({ window: win, theme }: { window: ChatWindow; theme: UiTheme }) {
  const Renderer = resolveWindowRenderer(win.type);
  const windowSource = getWindowSource(win);

  const [collapsed, setCollapsed] = useState(false);
  const [showSource, setShowSource] = useState(false);
  const [isFullscreen, setIsFullscreen] = useState(false);
  const [runtimeError, setRuntimeError] = useState<WindowRuntimeError | null>(null);
  const [copiedError, setCopiedError] = useState(false);

  const copyTimerRef = useRef<number | null>(null);
  const fullscreenBtnRef = useRef<HTMLButtonElement>(null);
  const closeModalBtnRef = useRef<HTMLButtonElement>(null);

  useEffect(() => {
    setRuntimeError(null);
  }, [win.id, win.type]);

  useEffect(
    () => () => {
      if (copyTimerRef.current !== null) window.clearTimeout(copyTimerRef.current);
    },
    [],
  );

  useEffect(() => {
    if (!isFullscreen) return;
    closeModalBtnRef.current?.focus();
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === "Escape") {
        setIsFullscreen(false);
        fullscreenBtnRef.current?.focus();
      }
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [isFullscreen]);

  const errorText = win.error || runtimeError?.message || "";
  const errorCopyPayload = runtimeError?.stack
    ? `${runtimeError.message}\n${runtimeError.stack}`
    : errorText;

  const handleCopyError = () => {
    if (!errorCopyPayload) return;
    void navigator.clipboard
      ?.writeText(errorCopyPayload)
      .then(() => {
        setCopiedError(true);
        if (copyTimerRef.current !== null) window.clearTimeout(copyTimerRef.current);
        copyTimerRef.current = window.setTimeout(() => {
          setCopiedError(false);
          copyTimerRef.current = null;
        }, 1500);
      })
      .catch(() => {});
  };

  const closeFullscreen = () => {
    setIsFullscreen(false);
    fullscreenBtnRef.current?.focus();
  };

  const isClosed = win.status === "closed";

  const renderBody = (fullscreen: boolean) => (
    <WindowErrorBoundary
      resetKey={`${win.type}:${win.version}`}
      fallback={<JsonFallbackRenderer window={win} theme={theme} />}
    >
      <Renderer
        window={win}
        theme={theme}
        isFullscreen={fullscreen}
        onRuntimeError={setRuntimeError}
      />
    </WindowErrorBoundary>
  );

  const errorBanner = errorText ? (
    <div className="chat-window-error-bar" role="alert" data-testid={`window-error:${win.id}`}>
      <span className="window-error-msg">{errorText}</span>
      <button
        type="button"
        className="code-copy-btn"
        aria-label={copiedError ? "Copied error" : "Copy error"}
        onClick={handleCopyError}
      >
        {copiedError ? <Check size={12} /> : <Copy size={12} />}
        <span>{copiedError ? "Copied" : "Copy error"}</span>
      </button>
    </div>
  ) : null;

  return (
    <>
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
            {!isClosed && (
              <div className="chat-window-actions">
                {windowSource !== null && (
                  <button
                    type="button"
                    className="chat-window-action-btn"
                    aria-label={showSource ? "Hide source" : "View source"}
                    aria-pressed={showSource}
                    title={showSource ? "Hide source" : "View source"}
                    onClick={() => {
                      setShowSource((v) => {
                        const next = !v;
                        if (next) setCollapsed(false);
                        return next;
                      });
                    }}
                  >
                    <Code2 size={13} />
                  </button>
                )}
                <button
                  type="button"
                  className="chat-window-action-btn"
                  aria-label={collapsed ? "Expand window" : "Collapse window"}
                  aria-expanded={!collapsed}
                  title={collapsed ? "Expand" : "Collapse"}
                  onClick={() => setCollapsed((v) => !v)}
                >
                  {collapsed ? <ChevronRight size={13} /> : <ChevronDown size={13} />}
                </button>
                <button
                  ref={fullscreenBtnRef}
                  type="button"
                  className="chat-window-action-btn"
                  aria-label="Open fullscreen"
                  title="Fullscreen"
                  onClick={() => setIsFullscreen(true)}
                >
                  <Maximize2 size={13} />
                </button>
              </div>
            )}
          </div>
        </header>

        {!isFullscreen && errorBanner}

        {!isClosed && !collapsed && (
          <div className="chat-window-body">
            {showSource && windowSource !== null && (
              <div className="chat-window-source">
                <CodeBlock code={windowSource.code} language={windowSource.language} showLineNumbers />
              </div>
            )}
            {!isFullscreen && renderBody(false)}
          </div>
        )}
      </section>

      {isFullscreen && !isClosed && (
        <div
          className="chat-window-modal-backdrop"
          role="dialog"
          aria-modal="true"
          aria-label={win.title}
          data-testid={`chat-window-modal:${win.id}`}
          onClick={(event) => {
            if (event.target === event.currentTarget) closeFullscreen();
          }}
        >
          <div className="chat-window-modal">
            <header className="chat-window-head">
              <div className="chat-window-title-group">
                <strong className="chat-window-title">{win.title}</strong>
                <span className="pill soft">{win.type}</span>
              </div>
              <div className="chat-window-meta">
                <span className="pill soft">v{win.version}</span>
                <button
                  ref={closeModalBtnRef}
                  type="button"
                  className="chat-window-action-btn"
                  aria-label="Close fullscreen"
                  title="Close fullscreen"
                  onClick={closeFullscreen}
                >
                  <X size={14} />
                </button>
              </div>
            </header>
            {errorBanner}
            <div className="chat-window-modal-body">{renderBody(true)}</div>
          </div>
        </div>
      )}
    </>
  );
}
