import { AppWindow, Columns2, Globe, MessageSquare, X } from "lucide-react";
import type { WorkspaceWindow } from "./workspaceState";

interface WorkspaceTabsProps {
  windows: WorkspaceWindow[];
  activeWindowId: string;
  splitView: boolean;
  onSelectWindow: (id: string) => void;
  onCloseWindow: (id: string) => void;
  onToggleSplitView: () => void;
}

function WindowKindIcon({ kind }: { kind: WorkspaceWindow["kind"] }) {
  if (kind === "chat") return <MessageSquare size={13} />;
  if (kind === "app") return <AppWindow size={13} />;
  return <Globe size={13} />;
}

export function WorkspaceTabs({
  windows,
  activeWindowId,
  splitView,
  onSelectWindow,
  onCloseWindow,
  onToggleSplitView,
}: WorkspaceTabsProps) {
  const hasSubwindows = windows.some((w) => w.kind !== "chat");

  return (
    <nav className="workspace-tabbar" aria-label="Workspace windows" data-testid="workspace-tabbar">
      <div className="workspace-tabs-list">
        {windows.map((win) => {
          const isActive = win.id === activeWindowId;
          return (
            <div
              key={win.id}
              data-testid={`workspace-tab-${win.id}`}
              className={`workspace-tab ${isActive ? "is-active" : ""}`}
            >
              <button
                type="button"
                className="workspace-tab-btn"
                aria-current={isActive ? "page" : undefined}
                onClick={() => onSelectWindow(win.id)}
                title={win.title}
              >
                <WindowKindIcon kind={win.kind} />
                <span className="workspace-tab-label">{win.title}</span>
              </button>
              {!win.isPinned && (
                <button
                  type="button"
                  className="workspace-tab-close"
                  data-testid={`workspace-tab-close-${win.id}`}
                  aria-label={`Close ${win.title}`}
                  onClick={(e) => {
                    e.stopPropagation();
                    onCloseWindow(win.id);
                  }}
                >
                  <X size={12} />
                </button>
              )}
            </div>
          );
        })}
      </div>

      {(hasSubwindows || splitView) && (
        <div className="workspace-tabbar-actions">
          <button
            type="button"
            className={`btn compact-btn ${splitView ? "is-active" : ""}`}
            data-testid="toggle-split-view"
            aria-pressed={splitView}
            onClick={onToggleSplitView}
            title="Toggle Split View"
          >
            <Columns2 size={13} /> Split View
          </button>
        </div>
      )}
    </nav>
  );
}
