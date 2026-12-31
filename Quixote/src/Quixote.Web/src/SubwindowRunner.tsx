import { Check, ChevronDown, ChevronRight, Copy, CornerDownLeft, Globe, RotateCw, X } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { api } from "./api";
import { SandboxedHtmlFrame, type SandboxedHtmlFrameProps } from "./SandboxedHtmlFrame";
import { WindowErrorBar } from "./WindowErrorBar";
import { WindowSlot } from "./WindowInstancePool";
import { useShownWindowAgent, useWindowAgentUi, WindowAgentButton, WindowAgentPanel, WindowApproval } from "./WindowAgentPanel";
import type { ChatWindow } from "./types";
import type { WindowPlace } from "./DockWorkspace";
import { inertWhen, isControl, WindowStatus, WindowTitle, type GrabWindow } from "./WindowTitle";
import { resetPageFacts, setWindowError, setWindowFolded, setWindowInternet, useWindowData, useWindowFacts, useWindowOptions } from "./windowOptions";
import type { WorkspaceWindow } from "./workspaceState";

/** The window's own copy of its page, which then also runs its agent. */
function OwnFrame(props: SandboxedHtmlFrameProps & { windowId: string }) {
  const { activity, onSubscribe, openChat } = useWindowAgentUi(props.windowId, props.src);
  useEffect(() => setWindowError(props.windowId, undefined), [props.windowId]); // that error was another copy's
  return <SandboxedHtmlFrame {...props} agentActivity={activity} onAgentSubscribe={onSubscribe} onOpenChat={openChat} />;
}

interface SubwindowRunnerProps {
  window: WorkspaceWindow;
  /** The same window as the host has it now; the tab itself is only a copy from when it was opened. */
  live?: ChatWindow;
  theme?: "light" | "dark";
  /** Behind a tab, the buttons go in the tab strip. */
  toolsSlot?: HTMLElement | null;
  place: WindowPlace;
  /** Sends it back to its place in the chat, when it has one. Only the user's own request also shows that chat. */
  onReturn?: (byUser: boolean) => void;
  onGrab: GrabWindow;
  onClose: (id: string) => void;
  /** Changes each time the user asks to see this tab. */
  showRequest?: number;
}

export function SubwindowRunner({ window: win, live, theme = "light", place, toolsSlot, onReturn, onGrab, onClose, showRequest }: SubwindowRunnerProps) {
  const options = useWindowOptions(live ?? { payload: { html: win.content } });
  const { folded, sketch, internet, error } = useWindowFacts(win.id);
  const data = useWindowData(live ?? { id: win.id, payload: { html: win.content } });
  const bare = place !== "tab"; // no tab strip above it, so it carries its own title
  const isFolded = bare && folded;
  const toggleFold = () => setWindowFolded(win.id, !folded);
  // "Other shapes" is a question asked in the chat, so a window that was pulled out goes back there.
  const asksForShape = options.sketches.length > 0 && !sketch && live?.status !== "closed";
  useEffect(() => {
    if (asksForShape) onReturn?.(false);
  }, [asksForShape]);
  const [reloadKey, setReloadKey] = useState(0);
  // Reloads the user asked for. The live copy already follows content changes by itself.
  const [askedReload, setAskedReload] = useState(0);
  const reload = useCallback(() => {
    setWindowError(win.id, undefined);
    setReloadKey((k) => k + 1);
    setAskedReload((k) => k + 1);
  }, [win.id]);
  const [copied, setCopied] = useState(false);
  const [internetPrompt, setInternetPrompt] = useState<{ reason: string } | null>(null);
  const [internetBusy, setInternetBusy] = useState(false);
  const [internetDecision, setInternetDecision] = useState<{ seq: number; approved: boolean } | null>(null);
  const content = typeof live?.payload?.html === "string" ? live.payload.html : win.content;
  const renderIdentity = live?.contentHash
    ? `${live.contentHash}|${(live.libs ?? []).join(",")}`
    : `${content}|${(live?.libs ?? []).join(",")}`;
  const internetApproved = internet?.page === renderIdentity ? internet.approved : live?.internetApproved ?? false;
  const deniedContentRef = useRef<string | null>(null);
  const prevContentRef = useRef<string>(renderIdentity);
  // The theme is only for the first paint; a later switch is sent as a message, so typed text survives it.
  const themeRef = useRef(theme);
  themeRef.current = theme;
  const frameSrc = useMemo(
    () => (win.frameUrl ? `${win.frameUrl}${win.frameUrl.includes("?") ? "&" : "?"}v=${reloadKey}&theme=${themeRef.current}` : undefined),
    [win.frameUrl, reloadKey],
  );
  const agentUi = useShownWindowAgent(win.id);
  const { agent, open: agentOpen = false, showButton } = agentUi ?? {};

  const sectionRef = useRef<HTMLElement>(null);
  useEffect(() => {
    if (!showRequest) return;
    // Also brings a popped-out window to the front, and shows which pane it is when panes are side by side.
    sectionRef.current?.ownerDocument.defaultView?.focus();
    sectionRef.current?.focus();
  }, [showRequest]);

  useEffect(() => {
    if (prevContentRef.current !== renderIdentity) {
      prevContentRef.current = renderIdentity;
      setReloadKey((k) => k + 1); // a served page only changes when it is fetched again
      deniedContentRef.current = null;
      resetPageFacts(win.id);
      setInternetPrompt(null);
    }
  }, [renderIdentity]);

  const handleRequestInternet = useCallback((reason: string) => {
    if (internetApproved) {
      setInternetDecision((d) => ({ seq: (d?.seq ?? 0) + 1, approved: true }));
      return;
    }
    if (deniedContentRef.current === content) {
      setInternetDecision((d) => ({ seq: (d?.seq ?? 0) + 1, approved: false }));
      return;
    }
    setInternetPrompt({ reason });
  }, [internetApproved, content]);

  const applyInternetApproval = useCallback(async (approved: boolean) => {
    if (!win.frameUrl) {
      setInternetPrompt(null);
      setInternetDecision((d) => ({ seq: (d?.seq ?? 0) + 1, approved: false }));
      return;
    }
    setInternetBusy(true);
    try {
      await api.setWindowInternetApproved(win.id, approved);
      setWindowInternet(win.id, { page: renderIdentity, approved });
      setInternetPrompt(null);
      if (!approved) {
        deniedContentRef.current = content;
      } else {
        deniedContentRef.current = null;
      }
      setReloadKey((k) => k + 1); // the live copy follows the answer by itself
    } finally {
      setInternetBusy(false);
    }
  }, [win.id, win.frameUrl, content, renderIdentity]);

  const handleDenyPrompt = useCallback(() => {
    deniedContentRef.current = content;
    setInternetPrompt(null);
    setInternetDecision((d) => ({ seq: (d?.seq ?? 0) + 1, approved: false }));
  }, [content]);

  const handleCopy = async (event: React.MouseEvent<HTMLElement>) => {
    // A popped-out window has its own clipboard permission.
    const view = event.currentTarget.ownerDocument.defaultView ?? window;
    try {
      await view.navigator.clipboard.writeText(content);
      setCopied(true);
      setTimeout(() => setCopied(false), 1500);
    } catch {
      // Clipboard may be unavailable in restricted contexts
    }
  };

  const tools = (
    <>
      {agent?.hasAgent && <WindowApproval windowId={win.id} agent={agent} />}
      {win.frameUrl && (
        <button
          type="button"
          className={`window-tool${internetApproved ? " is-on" : ""}`}
          data-testid="subwindow-internet-toggle"
          aria-label={internetApproved ? "HTTPS On, revoke internet access" : "Allow HTTPS internet access"}
          title={internetApproved ? "Revoke HTTPS internet access" : "Allow HTTPS internet access"}
          disabled={internetBusy}
          onClick={() => void applyInternetApproval(!internetApproved)}
        >
          <Globe size={13} />
          {internetApproved && <span>HTTPS On</span>}
        </button>
      )}
      <button type="button" className="window-tool" data-testid="subwindow-reload" aria-label="Reload" title="Reload" onClick={reload}>
        <RotateCw size={13} />
      </button>
      <button type="button" className="window-tool" data-testid="subwindow-copy" aria-label={copied ? "Copied" : "Copy source"} title="Copy source" onClick={handleCopy}>
        {copied ? <Check size={13} /> : <Copy size={13} />}
      </button>
      {showButton && agent && <WindowAgentButton agent={agent} open={agentOpen} onToggle={() => agentUi!.setOpen((o) => !o)} />}
      {bare ? (
        <button type="button" className="window-tool" data-testid={`window-fold:${win.id}`} aria-label={folded ? "Expand window" : "Collapse window"} aria-expanded={!folded} title={folded ? "Expand" : "Collapse"} onClick={toggleFold}>
          {folded ? <ChevronRight size={13} /> : <ChevronDown size={13} />}
        </button>
      ) : onReturn && (
        <button type="button" className="window-tool" data-testid={`window-back-to-chat:${win.id}`} aria-label={`Return ${win.title} to chat`} title="Back to chat" onClick={() => onReturn(true)}>
          <CornerDownLeft size={13} />
        </button>
      )}
      {bare && !onReturn && !win.isPinned && (
        <button type="button" className="window-tool" aria-label={`Close ${win.title}`} title="Close" onClick={() => onClose(win.id)}>
          <X size={13} />
        </button>
      )}
    </>
  );

  // Its own copy, for a window outside this browser window or one the host no longer has.
  const frame = (
    <OwnFrame
      title={win.title}
      html={content}
      data={data}
      src={frameSrc}
      windowId={win.id}
      theme={theme}
      className="subwindow-iframe"
      testId={`subwindow-iframe-${win.id}`}
      reloadKey={reloadKey}
      onRequestInternet={handleRequestInternet}
      internetDecision={internetDecision}
    />
  );

  return (
    <section
      ref={sectionRef}
      tabIndex={-1}
      className={`subwindow-runner in-${place} is-${options.layout}`}
      onPointerDown={(event) => {
        if (!bare || isControl(event.target)) return;
        const onTitle = (event.target as HTMLElement).closest(".window-title");
        onGrab(win.id, event, onTitle ? toggleFold : undefined, event.currentTarget);
      }}
      data-testid={`subwindow-runner-${win.id}`}
      aria-label={win.title}
    >
      {toolsSlot && createPortal(tools, toolsSlot)}
      {bare && (
        <WindowTitle id={win.id} title={win.title} draggable tools={<span className="window-tools">{tools}</span>}>
          {onReturn && (
            <button type="button" className="window-back" data-testid={`window-back-to-chat:${win.id}`} aria-label={`Return ${win.title} to chat`} onClick={() => onReturn(true)}>↩ Chat</button>
          )}
          <WindowStatus id={win.id} status={live?.status ?? "open"} />
        </WindowTitle>
      )}

      {(live?.error || error) && <WindowErrorBar id={win.id} message={live?.error || error!.message} stack={live?.error ? undefined : error?.stack} />}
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
              onClick={() => void applyInternetApproval(true)}
            >
              Allow
            </button>
            <button
              type="button"
              className="btn compact-btn"
              data-testid={`internet-deny:${win.id}`}
              disabled={internetBusy}
              onClick={handleDenyPrompt}
            >
              Deny
            </button>
          </span>
        </div>
      )}

      {/* The frame keeps its place in the tree, so opening the panel does not reload the window. */}
      <div className={`window-fold${isFolded ? " is-folded" : ""}`} {...inertWhen(isFolded)} data-testid={`window-fold-region:${win.id}`}>
      <div className="subwindow-body">
        <div className="subwindow-stage">
          {live ? (
            <WindowSlot
              windowId={win.id}
              mode={place === "float" ? "float" : "docked"}
              reloadSeq={askedReload}
              className="subwindow-slot"
              fallback={frame}
            />
          ) : frame}
        </div>
        {agentOpen && agent?.hasAgent && <WindowAgentPanel windowId={win.id} title={win.title} agent={agent} queue={agentUi!.queue} onHide={() => agentUi!.setOpen(false)} />}
      </div>
      </div>
    </section>
  );
}
