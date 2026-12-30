import { Check, Copy, Globe, RotateCw, X } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { api } from "./api";
import { SandboxedHtmlFrame } from "./SandboxedHtmlFrame";
import { useWindowAgentUi, WindowAgentButton, WindowAgentPanel, WindowApproval } from "./WindowAgentPanel";
import type { ChatWindow } from "./types";
import type { WorkspaceWindow } from "./workspaceState";

interface SubwindowRunnerProps {
  window: WorkspaceWindow;
  /** The same window as the host has it now; the tab itself is only a copy from when it was opened. */
  live?: ChatWindow;
  theme?: "light" | "dark";
  onClose?: (id: string) => void;
  /** Changes each time the user asks to see this tab. */
  showRequest?: number;
}

export function SubwindowRunner({ window: win, live, theme = "light", onClose, showRequest }: SubwindowRunnerProps) {
  const [reloadKey, setReloadKey] = useState(0);
  const [copied, setCopied] = useState(false);
  const [internetApproved, setInternetApproved] = useState(false);
  const [internetPrompt, setInternetPrompt] = useState<{ reason: string } | null>(null);
  const [internetBusy, setInternetBusy] = useState(false);
  const [internetDecision, setInternetDecision] = useState<{ seq: number; approved: boolean } | null>(null);
  const content = typeof live?.payload?.html === "string" ? live.payload.html : win.content;
  const renderIdentity = live?.contentHash
    ? `${live.contentHash}|${(live.libs ?? []).join(",")}`
    : `${content}|${(live?.libs ?? []).join(",")}`;
  const deniedContentRef = useRef<string | null>(null);
  const prevContentRef = useRef<string>(renderIdentity);
  // The theme is only for the first paint; a later switch is sent as a message, so typed text survives it.
  const themeRef = useRef(theme);
  themeRef.current = theme;
  const frameSrc = useMemo(
    () => (win.frameUrl ? `${win.frameUrl}${win.frameUrl.includes("?") ? "&" : "?"}v=${reloadKey}&theme=${themeRef.current}` : undefined),
    [win.frameUrl, reloadKey],
  );
  const { agent, queue, open: agentOpen, setOpen: setAgentOpen, activity, onSubscribe, openChat, showButton } = useWindowAgentUi(win.id, frameSrc);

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
      setInternetApproved(false);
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
      setInternetApproved(approved);
      setInternetPrompt(null);
      if (!approved) {
        deniedContentRef.current = content;
      } else {
        deniedContentRef.current = null;
      }
      setReloadKey((k) => k + 1);
    } finally {
      setInternetBusy(false);
    }
  }, [win.id, win.frameUrl, content]);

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

  return (
    <section
      ref={sectionRef}
      tabIndex={-1}
      className="subwindow-runner"
      data-testid={`subwindow-runner-${win.id}`}
      aria-label={win.title}
    >
      <div className="subwindow-toolbar">
        <div className="subwindow-toolbar-meta">
          <span className="subwindow-kind-badge">{win.kind.toUpperCase()}</span>
          <span className="subwindow-title" title={win.title}>
            {win.title}
          </span>
        </div>
        <div className="subwindow-toolbar-actions">
          {agent?.hasAgent && <WindowApproval windowId={win.id} agent={agent} />}
          {showButton && agent && <WindowAgentButton agent={agent} open={agentOpen} onToggle={() => setAgentOpen((o) => !o)} />}
          {win.frameUrl && (
            <button
              type="button"
              className="btn compact-btn"
              data-testid="subwindow-internet-toggle"
              title={internetApproved ? "Revoke HTTPS internet access" : "Allow HTTPS internet access"}
              disabled={internetBusy}
              onClick={() => void applyInternetApproval(!internetApproved)}
            >
              <Globe size={13} /> {internetApproved ? "HTTPS On" : "Offline"}
            </button>
          )}
          <button
            type="button"
            className="btn compact-btn"
            data-testid="subwindow-reload"
            title="Reload subwindow"
            onClick={() => setReloadKey((k) => k + 1)}
          >
            <RotateCw size={13} /> Reload
          </button>
          <button
            type="button"
            className="btn compact-btn"
            data-testid="subwindow-copy"
            title="Copy source"
            onClick={handleCopy}
          >
            {copied ? <Check size={13} /> : <Copy size={13} />}
            {copied ? "Copied" : "Copy"}
          </button>
          {!win.isPinned && onClose && (
            <button
              type="button"
              className="btn compact-btn"
              data-testid="subwindow-close"
              title="Close subwindow"
              aria-label={`Close ${win.title}`}
              onClick={() => onClose(win.id)}
            >
              <X size={13} />
            </button>
          )}
        </div>
      </div>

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
      <div className="subwindow-body">
        <div className="subwindow-stage">
          <SandboxedHtmlFrame
            title={win.title}
            html={content}
            data={live?.payload?.data}
            src={frameSrc}
            agentActivity={activity}
            onAgentSubscribe={onSubscribe}
            onOpenChat={openChat}
            windowId={win.id}
            theme={theme}
            className="subwindow-iframe"
            testId={`subwindow-iframe-${win.id}`}
            reloadKey={reloadKey}
            onRequestInternet={handleRequestInternet}
            internetDecision={internetDecision}
          />
        </div>
        {agentOpen && agent?.hasAgent && <WindowAgentPanel windowId={win.id} title={win.title} agent={agent} queue={queue} onHide={() => setAgentOpen(false)} />}
      </div>
    </section>
  );
}
