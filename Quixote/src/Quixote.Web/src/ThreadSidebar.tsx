import { useEffect, useMemo, useRef } from "react";
import { Plus, X } from "lucide-react";
import { formatThreadTime, groupThreadsByRecency } from "./sessionState";
import type { ThreadSummary } from "./types";

interface ThreadSidebarProps {
  open: boolean;
  isNarrow: boolean;
  threads: ThreadSummary[];
  activeThreadId: string | null;
  busy: boolean;
  onNewChat: () => void;
  onSelectThread: (threadId: string) => void;
  onClose: () => void;
}

export function ThreadSidebar({
  open,
  isNarrow,
  threads,
  activeThreadId,
  busy,
  onNewChat,
  onSelectThread,
  onClose,
}: ThreadSidebarProps) {
  const sidebarRef = useRef<HTMLElement>(null);
  const newChatBtnRef = useRef<HTMLButtonElement>(null);
  const groups = useMemo(() => groupThreadsByRecency(threads), [threads]);

  useEffect(() => {
    if (!open || !isNarrow) return;
    const rafId = requestAnimationFrame(() => newChatBtnRef.current?.focus());

    const handleKeyDown = (event: KeyboardEvent) => {
      if (event.key === "Escape") {
        if (event.defaultPrevented) return;
        event.preventDefault();
        onClose();
        return;
      }
      if (event.key === "Tab" && sidebarRef.current) {
        const focusables = Array.from(
          sidebarRef.current.querySelectorAll<HTMLElement>(
            'button:not(:disabled), input:not(:disabled), [tabindex]:not([tabindex="-1"])',
          ),
        );
        if (focusables.length === 0) return;
        const first = focusables[0];
        const last = focusables[focusables.length - 1];
        if (event.shiftKey && document.activeElement === first) {
          event.preventDefault();
          last.focus();
        } else if (!event.shiftKey && document.activeElement === last) {
          event.preventDefault();
          first.focus();
        }
      }
    };

    document.addEventListener("keydown", handleKeyDown);
    return () => {
      cancelAnimationFrame(rafId);
      document.removeEventListener("keydown", handleKeyDown);
    };
  }, [open, isNarrow, onClose]);

  return (
    <>
      {isNarrow && open && (
        <div
          className="thread-backdrop"
          data-testid="thread-sidebar-backdrop"
          aria-hidden="true"
          onClick={onClose}
        />
      )}

      <aside
        ref={sidebarRef}
        id="thread-sidebar"
        className={`thread-sidebar ${open ? "open" : "collapsed"} ${isNarrow ? "drawer" : ""}`}
        data-testid="thread-sidebar"
        role={isNarrow && open ? "dialog" : undefined}
        aria-modal={isNarrow && open ? "true" : undefined}
        aria-label="Chat history"
        aria-hidden={!open}
      >
        <div className="thread-sidebar-inner">
          <div className="thread-sidebar-head">
            <button
              ref={newChatBtnRef}
              type="button"
              className="btn primary new-chat-btn"
              data-testid="new-chat-btn"
              disabled={busy}
              tabIndex={open ? 0 : -1}
              onClick={onNewChat}
            >
              <Plus size={14} aria-hidden="true" />
              New chat
            </button>
            {isNarrow && (
              <button
                type="button"
                className="thread-close-btn"
                data-testid="thread-sidebar-close"
                aria-label="Close chat history"
                tabIndex={open ? 0 : -1}
                onClick={onClose}
              >
                <X size={15} aria-hidden="true" />
              </button>
            )}
          </div>

          <div className="thread-list" data-testid="thread-list">
            {groups.length === 0 ? (
              <div className="thread-empty" data-testid="thread-empty">
                No conversations yet
              </div>
            ) : (
              groups.map((group) => (
                <section
                  key={group.label}
                  className="thread-group"
                  aria-label={group.label}
                >
                  <div className="thread-group-label">{group.label}</div>
                  {group.threads.map((thread) => (
                    <ThreadRow
                      key={thread.id}
                      thread={thread}
                      active={thread.id === activeThreadId}
                      disabled={busy}
                      tabIndex={open ? 0 : -1}
                      onSelect={() => onSelectThread(thread.id)}
                    />
                  ))}
                </section>
              ))
            )}
          </div>
        </div>
      </aside>
    </>
  );
}

function ThreadRow({
  thread,
  active,
  disabled,
  tabIndex,
  onSelect,
}: {
  thread: ThreadSummary;
  active: boolean;
  disabled: boolean;
  tabIndex: number;
  onSelect: () => void;
}) {
  const title = thread.title.trim() || "New chat";
  const timeLabel = formatThreadTime(thread.updatedAt);
  const metaParts = [thread.providerId, timeLabel].filter(Boolean);

  return (
    <div className={`thread-row ${active ? "active" : ""}`}>
      <button
        type="button"
        className="thread-row-btn"
        data-testid={`thread-item:${thread.id}`}
        aria-current={active ? "true" : undefined}
        title={title}
        disabled={disabled}
        tabIndex={tabIndex}
        onClick={onSelect}
      >
        <span className="thread-row-title">{title}</span>
        {metaParts.length > 0 && (
          <span className="thread-row-meta">{metaParts.join(" · ")}</span>
        )}
      </button>
    </div>
  );
}
