import { Check, Copy, Globe, RotateCw, X } from "lucide-react";
import { useCallback, useEffect, useRef, useState, useMemo } from "react";
import { api } from "./api";
import { SandboxedHtmlFrame } from "./SandboxedHtmlFrame";
import { agentActivity, NO_AGENT, useWindowAgent, WindowAgentButton, WindowAgentPanel } from "./WindowAgentPanel";
import type { WorkspaceWindow } from "./workspaceState";

interface SubwindowRunnerProps {
  window: WorkspaceWindow;
  theme?: "light" | "dark";
  onClose?: (id: string) => void;
}

export function SubwindowRunner({ window: win, theme = "light", onClose }: SubwindowRunnerProps) {
  const [reloadKey, setReloadKey] = useState(0);
  const [copied, setCopied] = useState(false);
  const [internetApproved, setInternetApproved] = useState(false);
  const [internetPrompt, setInternetPrompt] = useState<{ reason: string } | null>(null);
  const [internetBusy, setInternetBusy] = useState(false);
  const [internetDecision, setInternetDecision] = useState<{ seq: number; approved: boolean } | null>(null);
  const deniedContentRef = useRef<string | null>(null);
  const prevContentRef = useRef<string>(win.content);
  const agent = useWindowAgent(win.id);
  const [agentOpen, setAgentOpen] = useState(false);
  // The theme is only for the first paint; a later switch is sent as a message, so typed text survives it.
  const themeRef = useRef(theme);
  themeRef.current = theme;
  const frameSrc = useMemo(
    () => (win.frameUrl ? `${win.frameUrl}${win.frameUrl.includes("?") ? "&" : "?"}v=${reloadKey}&theme=${themeRef.current}` : undefined),
    [win.frameUrl, reloadKey],
  );
  // The page that asked to draw the agent itself; a reloaded or replaced page has to ask again.
  const [inlineFrame, setInlineFrame] = useState<string | null>(null);
  const inline = frameSrc !== undefined && inlineFrame === frameSrc;
  const activity = useMemo(
    () => (inline ? agentActivity(agent ?? NO_AGENT) : null),
    [inline, agent],
  );
  const onAgentSubscribe = useCallback(() => setInlineFrame(frameSrc ?? null), [frameSrc]);
  const openChat = useCallback(() => setAgentOpen(true), []);
  // A window that shows its own agent hides the button, except when the user has to act.
  const showAgentButton =
    agent?.hasAgent && (!inline || agentOpen || agent.pendingPermissions.length > 0 || (!agent.working && !!agent.error));

  useEffect(() => {
    if (prevContentRef.current !== win.content) {
      prevContentRef.current = win.content;
      deniedContentRef.current = null;
      setInternetApproved(false);
      setInternetPrompt(null);
    }
  }, [win.content]);

  const handleRequestInternet = useCallback((reason: string) => {
    if (internetApproved) {
      setInternetDecision((d) => ({ seq: (d?.seq ?? 0) + 1, approved: true }));
      return;
    }
    if (deniedContentRef.current === win.content) {
      setInternetDecision((d) => ({ seq: (d?.seq ?? 0) + 1, approved: false }));
      return;
    }
    setInternetPrompt({ reason });
  }, [internetApproved, win.content]);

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
        deniedContentRef.current = win.content;
      } else {
        deniedContentRef.current = null;
      }
      setReloadKey((k) => k + 1);
    } finally {
      setInternetBusy(false);
    }
  }, [win.id, win.frameUrl, win.content]);

  const handleDenyPrompt = useCallback(() => {
    deniedContentRef.current = win.content;
    setInternetPrompt(null);
    setInternetDecision((d) => ({ seq: (d?.seq ?? 0) + 1, approved: false }));
  }, [win.content]);

  const handleCopy = async (event: React.MouseEvent<HTMLElement>) => {
    // A popped-out window has its own clipboard permission.
    const view = event.currentTarget.ownerDocument.defaultView ?? window;
    try {
      await view.navigator.clipboard.writeText(win.content);
      setCopied(true);
      setTimeout(() => setCopied(false), 1500);
    } catch {
      // Clipboard may be unavailable in restricted contexts
    }
  };

  return (
    <section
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
          {showAgentButton && agent && <WindowAgentButton agent={agent} open={agentOpen} onToggle={() => setAgentOpen((o) => !o)} />}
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
            html={win.content}
            src={frameSrc}
            agentActivity={activity}
            onAgentSubscribe={onAgentSubscribe}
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
        {agentOpen && agent?.hasAgent && <WindowAgentPanel windowId={win.id} title={win.title} agent={agent} onHide={() => setAgentOpen(false)} />}
      </div>
    </section>
  );
}
