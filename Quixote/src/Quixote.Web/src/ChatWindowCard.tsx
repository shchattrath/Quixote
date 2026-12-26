import { Component, useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import { Check, ChevronDown, ChevronRight, Code2, Copy, Maximize2, X } from "lucide-react";
import { CodeBlock } from "./CodeBlock";
import type { ChatWindow } from "./types";
import {
  JsonFallbackRenderer,
  getWindowSource,
  isFramelessWindow,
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

export function ChatWindowCard({
  window: win,
  theme,
  threadId = null,
  onAnswerQuestion,
}: {
  window: ChatWindow;
  theme: UiTheme;
  threadId?: string | null;
  onAnswerQuestion?: (windowId: string, answer: string | string[]) => Promise<void> | void;
}) {
  const Renderer = resolveWindowRenderer(win.type);
  const windowSource = getWindowSource(win);
  const frameless = isFramelessWindow(win.type);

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

  const closeFullscreen = useCallback(() => {
    setIsFullscreen(false);
    window.requestAnimationFrame(() => fullscreenBtnRef.current?.focus());
  }, []);

  useEffect(() => {
    if (!isFullscreen) return;
    closeModalBtnRef.current?.focus();
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === "Escape") {
        closeFullscreen();
      }
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [isFullscreen, closeFullscreen]);

  const handleFrameEscape = useCallback(() => {
    if (isFullscreen) {
      closeFullscreen();
    }
  }, [isFullscreen, closeFullscreen]);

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

  const isClosed = win.status === "closed";
  const activeFullscreen = !frameless && isFullscreen && !isClosed;

  if (frameless) {
    if (isClosed) return null;
    return (
      <section
        className={`chat-window-frameless status-${win.status}`}
        data-testid={`chat-window:${win.id}`}
        data-window-type={win.type}
        data-window-status={win.status}
        aria-label={win.title}
      >
        <WindowErrorBoundary
          resetKey={`${win.type}:${win.version}`}
          fallback={<JsonFallbackRenderer window={win} theme={theme} />}
        >
          <Renderer
            window={win}
            theme={theme}
            threadId={threadId}
            onRuntimeError={setRuntimeError}
            onAnswerQuestion={onAnswerQuestion}
          />
        </WindowErrorBoundary>
        {errorText && (
          <div className="chat-window-error" role="alert">
            {errorText}
          </div>
        )}
      </section>
    );
  }

  return (
    <>
      {activeFullscreen && (
        <div
          className="chat-window-modal-backdrop"
          data-testid={`chat-window-backdrop:${win.id}`}
          onClick={closeFullscreen}
        />
      )}

      <section
        className={`chat-window status-${win.status}${activeFullscreen ? " is-fullscreen" : ""}`}
        data-testid={activeFullscreen ? `chat-window-modal:${win.id}` : `chat-window:${win.id}`}
        data-window-type={win.type}
        data-window-status={win.status}
        role={activeFullscreen ? "dialog" : undefined}
        aria-modal={activeFullscreen ? true : undefined}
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
                {!activeFullscreen && windowSource !== null && (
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
                {!activeFullscreen && (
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
                )}
                {activeFullscreen ? (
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
                ) : (
                  <button
                    ref={fullscreenBtnRef}
                    type="button"
                    className="chat-window-action-btn"
                    aria-label="Open fullscreen"
                    title="Fullscreen"
                    onClick={() => {
                      setCollapsed(false);
                      setIsFullscreen(true);
                    }}
                  >
                    <Maximize2 size={13} />
                  </button>
                )}
              </div>
            )}
          </div>
        </header>

        {errorText && (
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
        )}

        {!isClosed && (!collapsed || activeFullscreen) && (
          <div className={`chat-window-body${activeFullscreen ? " is-fullscreen" : ""}`}>
            {!activeFullscreen && showSource && windowSource !== null && (
              <div className="chat-window-source">
                <CodeBlock code={windowSource.code} language={windowSource.language} showLineNumbers />
              </div>
            )}
            <WindowErrorBoundary
              resetKey={`${win.type}:${win.version}`}
              fallback={<JsonFallbackRenderer window={win} theme={theme} />}
            >
              <Renderer
                window={win}
                theme={theme}
                threadId={threadId}
                isFullscreen={activeFullscreen}
                onRuntimeError={setRuntimeError}
                onEscape={handleFrameEscape}
              />
            </WindowErrorBoundary>
          </div>
        )}
      </section>
    </>
  );
}
