import { Check, Copy, RotateCw, X } from "lucide-react";
import { useState } from "react";
import { SandboxedHtmlFrame } from "./SandboxedHtmlFrame";
import type { WorkspaceWindow } from "./workspaceState";

interface SubwindowRunnerProps {
  window: WorkspaceWindow;
  theme?: "light" | "dark";
  onClose?: (id: string) => void;
}

export function SubwindowRunner({ window: win, theme = "light", onClose }: SubwindowRunnerProps) {
  const [reloadKey, setReloadKey] = useState(0);
  const [copied, setCopied] = useState(false);

  const handleCopy = async () => {
    try {
      await navigator.clipboard.writeText(win.content);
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

      <SandboxedHtmlFrame
        title={win.title}
        html={win.content}
        src={win.frameUrl ? `${win.frameUrl}${win.frameUrl.includes("?") ? "&" : "?"}theme=${theme}` : undefined}
        windowId={win.id}
        theme={theme}
        className="subwindow-iframe"
        testId={`subwindow-iframe-${win.id}`}
        reloadKey={reloadKey}
      />
    </section>
  );
}
