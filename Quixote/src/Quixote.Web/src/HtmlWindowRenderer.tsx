import { useCallback, useEffect, useRef, useState } from "react";
import { useWindowBridgeRelay } from "./useWindowBridgeRelay";
import type { UiTheme, WindowRendererProps } from "./windowRegistry";

const MIN_INLINE_HEIGHT = 120;
const MAX_INLINE_HEIGHT = 680;
const DEFAULT_INLINE_HEIGHT = 280;

const JAPANDI_TOKENS: Record<UiTheme, Record<string, string>> = {
  light: {
    "--canvas": "#f3efe6",
    "--surface": "#f8f5ee",
    "--ink": "#2d2a25",
    "--ink-soft": "#4f4a41",
    "--muted": "#797165",
    "--line": "#ddd6c8",
    "--code-bg": "#efefe9",
    "--code-head": "#e5e5df",
    "--code-border": "#d2d1c9",
    "--syn-keyword": "#4d647a",
    "--syn-type": "#4c6b5b",
    "--syn-string": "#9d6350",
    "--syn-function": "#6c5a74",
    "--syn-number": "#8e7040",
    "--syn-comment": "#6f7574",
    "--sans": '"Inter", system-ui, sans-serif',
    "--serif": '"Source Serif 4", Georgia, serif',
    "--mono": '"JetBrains Mono", Consolas, monospace',
  },
  dark: {
    "--canvas": "#1c1714",
    "--surface": "#251f1b",
    "--ink": "#eee6dc",
    "--ink-soft": "#d4c9bc",
    "--muted": "#a99c8d",
    "--line": "#3a312a",
    "--code-bg": "#201d1b",
    "--code-head": "#292523",
    "--code-border": "#3c3632",
    "--syn-keyword": "#8ea8c2",
    "--syn-type": "#8eae99",
    "--syn-string": "#cc907a",
    "--syn-function": "#b29dba",
    "--syn-number": "#cca970",
    "--syn-comment": "#8a908f",
    "--sans": '"Inter", system-ui, sans-serif',
    "--serif": '"Source Serif 4", Georgia, serif',
    "--mono": '"JetBrains Mono", Consolas, monospace',
  },
};

function clampInlineHeight(value: number): number {
  if (!Number.isFinite(value)) return DEFAULT_INLINE_HEIGHT;
  return Math.max(MIN_INLINE_HEIGHT, Math.min(MAX_INLINE_HEIGHT, Math.round(value)));
}

function readRequestedHeight(payload: Record<string, unknown> | undefined): number | null {
  return typeof payload?.height === "number" && Number.isFinite(payload.height)
    ? clampInlineHeight(payload.height)
    : null;
}

export function HtmlWindowRenderer({
  window: win,
  theme,
  isFullscreen = false,
  onRuntimeError,
  onEscape,
}: WindowRendererProps) {
  const html = typeof win.payload?.html === "string" ? win.payload.html : "";
  const data = win.payload?.data;
  const requestedHeight = readRequestedHeight(win.payload);

  const iframeRef = useRef<HTMLIFrameElement>(null);
  useWindowBridgeRelay({ iframeRef, windowId: win.id, frameToken: win.frameToken ?? undefined });
  const initialThemeRef = useRef<UiTheme>(theme);
  const prevHtmlRef = useRef<string>(html);
  const prevRequestedHeightRef = useRef<number | null>(requestedHeight);
  const [codeVersion, setCodeVersion] = useState(1);
  const [height, setHeight] = useState(requestedHeight ?? DEFAULT_INLINE_HEIGHT);

  // Apply explicit payload.height changes without clobbering measured height on data patches.
  useEffect(() => {
    if (requestedHeight !== null && requestedHeight !== prevRequestedHeightRef.current) {
      prevRequestedHeightRef.current = requestedHeight;
      setHeight(requestedHeight);
    } else if (requestedHeight === null) {
      prevRequestedHeightRef.current = null;
    }
  }, [requestedHeight]);

  // Reload iframe only when payload.html changes; data-only patches stay in-place.
  useEffect(() => {
    if (prevHtmlRef.current !== html) {
      prevHtmlRef.current = html;
      setCodeVersion((v) => v + 1);
      onRuntimeError?.(null);
    }
  }, [html, onRuntimeError]);

  const postToFrame = useCallback((message: Record<string, unknown>) => {
    iframeRef.current?.contentWindow?.postMessage(message, "*");
  }, []);

  // Push live theme updates without reloading the iframe.
  useEffect(() => {
    postToFrame({ type: "qx:theme", theme, tokens: JAPANDI_TOKENS[theme] });
  }, [theme, postToFrame]);

  // Push live data updates without reloading the iframe.
  useEffect(() => {
    if (data !== undefined) {
      postToFrame({ type: "qx:data", data });
    }
  }, [data, postToFrame]);

  // Sync theme + initial data once the iframe finishes loading.
  const handleLoad = useCallback(() => {
    postToFrame({ type: "qx:theme", theme, tokens: JAPANDI_TOKENS[theme] });
    if (data !== undefined) {
      postToFrame({ type: "qx:data", data });
    }
  }, [theme, data, postToFrame]);

  useEffect(() => {
    const onMessage = (event: MessageEvent) => {
      if (!iframeRef.current || event.source !== iframeRef.current.contentWindow) return;
      const msg = event.data as Record<string, unknown> | null;
      if (!msg || typeof msg !== "object" || typeof msg.type !== "string") return;

      if (msg.type === "qx:resize" && typeof msg.height === "number") {
        setHeight(clampInlineHeight(msg.height));
      } else if (msg.type === "qx:error" && typeof msg.message === "string") {
        onRuntimeError?.({
          message: msg.message,
          stack: typeof msg.stack === "string" ? msg.stack : undefined,
        });
      } else if (msg.type === "qx:escape") {
        onEscape?.();
      }
    };

    window.addEventListener("message", onMessage);
    return () => window.removeEventListener("message", onMessage);
  }, [onRuntimeError, onEscape]);

  const tokenQuery = win.frameToken ? `&token=${encodeURIComponent(win.frameToken)}` : "";
  const src = `/api/windows/${encodeURIComponent(win.id)}/frame?v=${codeVersion}&theme=${encodeURIComponent(initialThemeRef.current)}${tokenQuery}`;

  return (
    <iframe
      ref={iframeRef}
      className={`html-window-frame${isFullscreen ? " is-fullscreen" : ""}`}
      data-testid={`html-frame:${win.id}`}
      sandbox="allow-scripts"
      title={win.title || "HTML window"}
      src={src}
      style={isFullscreen ? undefined : { height: `${height}px` }}
      onLoad={handleLoad}
    />
  );
}
