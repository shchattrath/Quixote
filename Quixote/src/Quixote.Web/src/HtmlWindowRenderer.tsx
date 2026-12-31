import { useCallback, useEffect, useRef, useState } from "react";
import { api } from "./api";
import { WINDOW_SANDBOX } from "./SandboxedHtmlFrame";
import { useWindowBridgeRelay } from "./useWindowBridgeRelay";
import { useKeptInput } from "./useKeptInput";
import { useFrameAgent } from "./useFrameAgent";
import { useWindowAgentUi, WindowAgentButton, WindowAgentPanel, WindowApproval } from "./WindowAgentPanel";
import { hearPage, resetPageFacts, setWindowError, setWindowFolded, setWindowInternet, useWindowData, useWindowFacts, useWindowOptions } from "./windowOptions";
import type { UiTheme, WindowRendererProps } from "./windowRegistry";

const MIN_INLINE_HEIGHT = 120;
const MIN_CENTERED_HEIGHT = 8;
const MAX_INLINE_HEIGHT = 680;
const DEFAULT_INLINE_HEIGHT = 280;

const JAPANDI_TOKENS: Record<UiTheme, Record<string, string>> = {
  light: {
    "--canvas": "#fbf9f4",
    "--surface": "#fbf9f4",
    "--button": "#ece6da",
    "--ink": "#2d2a25",
    "--ink-soft": "#4f4a41",
    "--muted": "#797165",
    "--line": "#ddd6c8",
    "--accent": "#87523d",
    "--code-bg": "#efefe9",
    "--code-head": "#e5e5df",
    "--code-border": "#d2d1c9",
    "--syn-keyword": "#4d647a",
    "--syn-type": "#4c6b5b",
    "--syn-string": "#9d6350",
    "--syn-function": "#6c5a74",
    "--syn-number": "#8e7040",
    "--syn-comment": "#6f7574",
    "--sans": '"Bitter", Georgia, serif',
    "--serif": '"Bitter", Georgia, serif',
    "--mono": '"JetBrains Mono", Consolas, monospace',
  },
  dark: {
    "--canvas": "#2e2621",
    "--surface": "#2e2621",
    "--button": "#3a312b",
    "--ink": "#eee6dc",
    "--ink-soft": "#d4c9bc",
    "--muted": "#a99c8d",
    "--line": "#4a3f37",
    "--accent": "#aa745f",
    "--code-bg": "#201d1b",
    "--code-head": "#292523",
    "--code-border": "#3c3632",
    "--syn-keyword": "#8ea8c2",
    "--syn-type": "#8eae99",
    "--syn-string": "#cc907a",
    "--syn-function": "#b29dba",
    "--syn-number": "#cca970",
    "--syn-comment": "#8a908f",
    "--sans": '"Bitter", Georgia, serif',
    "--serif": '"Bitter", Georgia, serif',
    "--mono": '"JetBrains Mono", Consolas, monospace',
  },
};

function clampInlineHeight(value: number, least = MIN_INLINE_HEIGHT): number {
  if (!Number.isFinite(value)) return DEFAULT_INLINE_HEIGHT;
  return Math.max(least, Math.min(MAX_INLINE_HEIGHT, Math.round(value)));
}

function readRequestedHeight(payload: Record<string, unknown> | undefined): number | null {
  return typeof payload?.height === "number" && Number.isFinite(payload.height)
    ? clampInlineHeight(payload.height)
    : null;
}

// Each drag a page reports gets a number of its own, below any real pointer's, so a page can only move what it picked up.
let lastPress = -1;

export function HtmlWindowRenderer({
  window: win,
  theme,
  isFullscreen = false,
  mode = "inline",
  reloadSeq = 0,
  onEscape,
}: WindowRendererProps) {
  const isDocked = mode === "docked";
  const inPane = isDocked || mode === "float";
  const { layout } = useWindowOptions(win);
  const centered = layout === "centered";
  const fillHeight = isFullscreen || (isDocked && !centered);
  const least = centered ? MIN_CENTERED_HEIGHT : MIN_INLINE_HEIGHT;
  const html = typeof win.payload?.html === "string" ? win.payload.html : "";
  const renderIdentity = win.contentHash
    ? `${win.contentHash}|${(win.libs ?? []).join(",")}`
    : `${html}|${(win.libs ?? []).join(",")}`;
  const data = useWindowData(win);
  const requestedHeight = readRequestedHeight(win.payload);

  const iframeRef = useRef<HTMLIFrameElement>(null);
  useWindowBridgeRelay({ iframeRef, windowId: win.id, frameToken: win.frameToken ?? undefined });
  const initialThemeRef = useRef<UiTheme>(theme);
  const prevRenderIdentityRef = useRef<string>(renderIdentity);
  const prevReloadSeqRef = useRef<number>(reloadSeq);
  const prevRequestedHeightRef = useRef<number | null>(requestedHeight);
  const [codeVersion, setCodeVersion] = useState(1);
  const [height, setHeight] = useState(requestedHeight ?? DEFAULT_INLINE_HEIGHT);
  const filling = useRef(fillHeight);
  filling.current = fillHeight;
  const [internetPrompt, setInternetPrompt] = useState<{ reason: string } | null>(null);
  const [internetBusy, setInternetBusy] = useState(false);
  const deniedVersionRef = useRef<number | null>(null);

  // Apply explicit payload.height changes without clobbering measured height on data patches.
  useEffect(() => {
    if (requestedHeight !== null && requestedHeight !== prevRequestedHeightRef.current) {
      prevRequestedHeightRef.current = requestedHeight;
      setHeight(requestedHeight);
    } else if (requestedHeight === null) {
      prevRequestedHeightRef.current = null;
    }
  }, [requestedHeight]);

  // Reload iframe whenever HTML, bundle hash, or resolved libs change; data-only patches stay in-place.
  useEffect(() => {
    if (prevRenderIdentityRef.current !== renderIdentity) {
      prevRenderIdentityRef.current = renderIdentity;
      deniedVersionRef.current = null;
      setInternetPrompt(null);
      resetPageFacts(win.id);
      setCodeVersion((v) => v + 1);
    }
  }, [win.id, renderIdentity]);

  useEffect(() => {
    if (reloadSeq !== prevReloadSeqRef.current) {
      prevReloadSeqRef.current = reloadSeq;
      setCodeVersion((v) => v + 1);
    }
  }, [reloadSeq]);

  useEffect(() => setWindowError(win.id, undefined), [win.id]); // an error from an earlier copy of the page is not this one's

  // The page itself follows the internet answer: whoever asked for it may be gone by the time the host has saved it.
  const { internet, folded } = useWindowFacts(win.id);
  const seenInternet = useRef(internet);
  useEffect(() => {
    if (seenInternet.current === internet) return;
    seenInternet.current = internet;
    if (internet) setCodeVersion((v) => v + 1);
  }, [internet]);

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

  const restoreInput = useKeptInput(iframeRef, win.id, html);

  // Sync theme + initial data once the iframe finishes loading.
  const handleLoad = useCallback(() => {
    postToFrame({ type: "qx:theme", theme, tokens: JAPANDI_TOKENS[theme] });
    if (data !== undefined) {
      postToFrame({ type: "qx:data", data });
    }
    restoreInput();
  }, [theme, data, postToFrame, restoreInput]);

  // The page reports a drag that began on it. Replaying it on the card means there is only one way to move a window.
  const dragShift = useRef({ x: 0, y: 0 });
  const press = useRef(0);
  const replayDrag = useCallback((msg: Record<string, unknown>) => {
    const frame = iframeRef.current!;
    const [x, y, screenX, screenY] = [msg.x, msg.y, msg.screenX, msg.screenY].map(Number);
    if (![x, y, screenX, screenY].every(Number.isFinite)) return;
    const down = msg.phase === "down";
    if (down) {
      // Only a real press on the page can start one: it gives the page focus and marks it as active.
      if (!frame.matches(":hover") || document.activeElement !== frame || !navigator.userActivation.isActive) return;
      const box = frame.getBoundingClientRect();
      dragShift.current = { x: box.left + x - screenX, y: box.top + y - screenY };
      press.current = --lastPress;
    }
    const pointerId = press.current;
    if (!pointerId) return;
    if (!down && msg.phase !== "move") press.current = 0;
    const type = down ? "pointerdown" : msg.phase === "move" ? "pointermove" : msg.phase === "up" ? "pointerup" : "pointercancel";
    const target = down ? frame.closest(".qx-window-pool-host")?.parentElement : window;
    target?.dispatchEvent(new PointerEvent(type, {
      bubbles: true, isPrimary: true, button: 0, pointerId, screenX, screenY,
      clientX: screenX + dragShift.current.x, clientY: screenY + dragShift.current.y,
    }));
  }, []);

  useEffect(() => {
    const onMessage = (event: MessageEvent) => {
      if (!iframeRef.current || event.source !== iframeRef.current.contentWindow) return;
      const msg = event.data as Record<string, unknown> | null;
      if (!msg || typeof msg !== "object" || typeof msg.type !== "string") return;

      if (msg.type === "qx:resize" && typeof msg.height === "number") {
        // In a pane a page as tall as its frame reports the pane's height, not its own.
        if (!filling.current) setHeight(clampInlineHeight(msg.height, least));
      } else if (msg.type === "qx:drag") {
        replayDrag(msg);
      } else if (msg.type === "qx:escape") {
        onEscape?.();
      } else if (msg.type === "qx:request_internet") {
        if (deniedVersionRef.current === codeVersion) {
          postToFrame({ type: "qx:internet_result", approved: false });
          return;
        }
        const reason = typeof msg.reason === "string" ? msg.reason.slice(0, 240) : "";
        setInternetPrompt({ reason });
      } else {
        hearPage(win.id, msg);
      }
    };

    window.addEventListener("message", onMessage);
    return () => window.removeEventListener("message", onMessage);
  }, [win.id, least, onEscape, codeVersion, postToFrame, replayDrag]);

  const handleInternetDecision = useCallback(async (approved: boolean) => {
    setInternetBusy(true);
    try {
      if (approved) {
        await api.setWindowInternetApproved(win.id, true);
        setWindowInternet(win.id, { page: renderIdentity, approved: true });
        setInternetPrompt(null);
      } else {
        deniedVersionRef.current = codeVersion;
        setInternetPrompt(null);
        postToFrame({ type: "qx:internet_result", approved: false });
      }
    } finally {
      setInternetBusy(false);
    }
  }, [win.id, renderIdentity, codeVersion, postToFrame]);

  const tokenQuery = win.frameToken ? `&token=${encodeURIComponent(win.frameToken)}` : "";
  const src = `/api/windows/${encodeURIComponent(win.id)}/frame?v=${codeVersion}&theme=${encodeURIComponent(initialThemeRef.current)}${tokenQuery}`;

  const { agent, queue, open, setOpen, activity, onSubscribe, openChat, showButton } = useWindowAgentUi(win.id, src);
  useFrameAgent(iframeRef, activity, onSubscribe, openChat);
  // A page may not fold away what the user has to answer. In a pane the approval button sits outside the fold.
  const hidesApproval = folded && (internetPrompt !== null || (!inPane && Boolean(agent?.pendingPermissions?.length)));
  useEffect(() => {
    if (hidesApproval) setWindowFolded(win.id, false, "page");
  }, [win.id, hidesApproval]);

  return (
    <div
      className={`html-window-shell${isDocked ? " is-docked" : ""}${centered ? " is-centered" : ""}`}
      style={fillHeight ? { height: "100%", display: "flex", flexDirection: "column" } : undefined}
    >
      {internetPrompt && (
        <div
          className="window-internet-banner"
          role="region"
          aria-label="Internet access request"
          data-testid={`internet-banner:${win.id}`}
          style={{
            display: "flex",
            alignItems: "center",
            justifyContent: "space-between",
            gap: "8px",
            padding: "8px 12px",
            fontSize: "12px",
            borderBottom: "1px solid var(--line, #ddd6c8)",
            background: "var(--surface, #f8f5ee)",
          }}
        >
          <span>
            Allow HTTPS internet access for this window?{internetPrompt.reason ? ` (${internetPrompt.reason})` : ""} Approving reloads the window.
          </span>
          <span style={{ display: "flex", gap: "6px", flexShrink: 0 }}>
            <button
              type="button"
              className="btn compact-btn"
              data-testid={`internet-allow:${win.id}`}
              disabled={internetBusy}
              onClick={() => void handleInternetDecision(true)}
            >
              Allow
            </button>
            <button
              type="button"
              className="btn compact-btn"
              data-testid={`internet-deny:${win.id}`}
              disabled={internetBusy}
              onClick={() => void handleInternetDecision(false)}
            >
              Deny
            </button>
          </span>
        </div>
      )}
      {!inPane && showButton && agent && (
        <div className="html-window-agent-bar">
          {agent.hasAgent && <WindowApproval windowId={win.id} agent={agent} />}
          <WindowAgentButton agent={agent} open={open} onToggle={() => setOpen((o) => !o)} />
        </div>
      )}
      <iframe
        ref={iframeRef}
        className={`html-window-frame${isFullscreen ? " is-fullscreen" : ""}${inPane ? " subwindow-iframe" : ""}`}
        data-testid={inPane ? `subwindow-iframe-${win.id}` : `html-frame:${win.id}`}
        sandbox={WINDOW_SANDBOX}
        title={win.title || "HTML window"}
        src={src}
        style={fillHeight ? { flex: 1, height: "100%" } : { height: `${height}px` }}
        onLoad={handleLoad}
      />
      {!inPane && open && agent?.hasAgent && <WindowAgentPanel windowId={win.id} title={win.title} agent={agent} queue={queue} onHide={() => setOpen(false)} />}
    </div>
  );
}
