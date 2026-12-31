import { useCallback, useEffect, useRef, useState } from "react";
import { AppWindow, Check, ChevronDown, ChevronRight, Code2, Copy, Maximize2, X } from "lucide-react";
import { CodeBlock } from "./CodeBlock";
import { WindowErrorBoundary } from "./WindowErrorBoundary";
import { WindowSlot } from "./WindowInstancePool";
import { WindowSketches } from "./WindowSketches";
import { inertWhen, isControl, WindowStatus, WindowTitle, type GrabWindow } from "./WindowTitle";
import { setWindowFolded, useWindowFacts, useWindowOptions } from "./windowOptions";
import type { ChatWindow } from "./types";
import {
  JsonFallbackRenderer,
  getWindowSource,
  resolveWindowRenderer,
  type UiTheme,
  type WindowRuntimeError,
} from "./windowRegistry";

export function ChatWindowCard({
  window: win,
  theme,
  onOpenAsTab,
  onGrab,
  inTab = false,
  shown = false,
  onShowTab,
}: {
  window: ChatWindow;
  theme: UiTheme;
  onOpenAsTab?: (win: ChatWindow) => void;
  onGrab?: GrabWindow;
  /** The window is open in a tab, so the card points there instead of running a second copy. */
  inTab?: boolean;
  /** That tab is in sight, so the chat needs no pointer to it. */
  shown?: boolean;
  onShowTab?: (id: string) => void;
}) {
  const Renderer = resolveWindowRenderer(win.type);
  const windowSource = getWindowSource(win);

  const options = useWindowOptions(win);
  const { folded: collapsed, sketch } = useWindowFacts(win.id);
  const setCollapsed = useCallback((next: boolean) => setWindowFolded(win.id, next), [win.id]);
  const [showSource, setShowSource] = useState(false);
  const [isFullscreen, setIsFullscreen] = useState(false);
  const [runtimeError, setRuntimeError] = useState<WindowRuntimeError | null>(null);
  const [copiedError, setCopiedError] = useState(false);

  const copyTimerRef = useRef<number | null>(null);
  const fullscreenBtnRef = useRef<HTMLButtonElement>(null);
  const collapseBtnRef = useRef<HTMLButtonElement>(null);
  const bodyWrapRef = useRef<HTMLDivElement>(null);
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
  const elsewhere = inTab && !isClosed;
  const activeFullscreen = isFullscreen && !isClosed && !elsewhere;
  const canDragOut = !isClosed && !elsewhere && !activeFullscreen && Boolean(onGrab);
  // Its place in the chat stays, without height, so the window can travel back to it.
  const out = elsewhere && shown;
  const isFolded = collapsed && !activeFullscreen;

  useEffect(() => {
    if (elsewhere) setIsFullscreen(false);
  }, [elsewhere]);

  // Keep folded body inert so keyboard Tab skips hidden controls, and rescue focus if it was inside.
  useEffect(() => {
    const el = bodyWrapRef.current as (HTMLDivElement & { inert?: boolean }) | null;
    if (!el) return;
    el.inert = isFolded;
    if (isFolded && el.contains(document.activeElement)) {
      collapseBtnRef.current?.focus();
    }
  }, [isFolded]);

  if (options.sketches.length > 0 && !sketch && !isClosed && !elsewhere) return <WindowSketches id={win.id} title={win.title} sketches={options.sketches} />;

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
        className={`chat-window status-${win.status}${activeFullscreen ? " is-fullscreen" : ""}${out ? " is-out" : elsewhere ? " is-elsewhere" : ""} is-${options.layout}`}
        data-testid={activeFullscreen ? `chat-window-modal:${win.id}` : `chat-window:${win.id}`}
        data-window-type={win.type}
        data-window-status={win.status}
        role={activeFullscreen ? "dialog" : undefined}
        aria-modal={activeFullscreen ? true : undefined}
        aria-label={win.title}
        data-window-spot={win.id}
        {...inertWhen(out)}
        onPointerDown={(event) => {
          if (!canDragOut || isControl(event.target)) return;
          const onTitle = (event.target as HTMLElement).closest(".window-title");
          onGrab?.(win.id, event, onTitle ? () => setCollapsed(!collapsed) : undefined);
        }}
      >
        <WindowTitle
          id={win.id}
          title={win.title}
          draggable={canDragOut}
          tools={
            !isClosed && !elsewhere && (
              <div className="chat-window-actions">
                {!activeFullscreen && onOpenAsTab && (
                  <button
                    type="button"
                    className="chat-window-action-btn"
                    data-testid="window-open-as-tab"
                    aria-label={`Open ${win.title} as tab`}
                    title="Open as tab"
                    onClick={() => onOpenAsTab(win)}
                  >
                    <AppWindow size={13} />
                  </button>
                )}
                {!activeFullscreen && windowSource !== null && (
                  <button
                    type="button"
                    className="chat-window-action-btn"
                    aria-label={showSource ? "Hide source" : "View source"}
                    aria-pressed={showSource}
                    title={showSource ? "Hide source" : "View source"}
                    onClick={() => {
                      if (!showSource) setCollapsed(false);
                      setShowSource(!showSource);
                    }}
                  >
                    <Code2 size={13} />
                  </button>
                )}
                {!activeFullscreen && (
                  <button
                    ref={collapseBtnRef}
                    type="button"
                    className="chat-window-action-btn"
                    data-testid={`window-fold:${win.id}`}
                    aria-label={collapsed ? "Expand window" : "Collapse window"}
                    aria-expanded={!collapsed}
                    title={collapsed ? "Expand" : "Collapse"}
                    onClick={() => setCollapsed(!collapsed)}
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
            )
          }
        >
          <WindowStatus id={win.id} status={win.status} />
        </WindowTitle>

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

        {elsewhere && (
          <div className="chat-window-elsewhere">
            <span>This window is open in a tab.</span>
            <button type="button" className="btn compact-btn" onClick={() => onShowTab?.(win.id)}>Show tab</button>
          </div>
        )}

        {!isClosed && !elsewhere && (
          <div
            ref={bodyWrapRef}
            className={`chat-window-fold${isFolded ? " is-folded" : ""}${activeFullscreen ? " is-fullscreen" : ""}`}
            data-testid={`window-fold-region:${win.id}`}
            aria-hidden={isFolded || undefined}
          >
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
                <WindowSlot
                  windowId={win.id}
                  mode={activeFullscreen ? "fullscreen" : "inline"}
                  onRuntimeError={setRuntimeError}
                  onEscape={handleFrameEscape}
                  className="chat-window-slot"
                  fallback={
                    <Renderer
                      window={win}
                      theme={theme}
                      isFullscreen={activeFullscreen}
                      onRuntimeError={setRuntimeError}
                      onEscape={handleFrameEscape}
                    />
                  }
                />
              </WindowErrorBoundary>
            </div>
          </div>
        )}
      </section>
    </>
  );
}
