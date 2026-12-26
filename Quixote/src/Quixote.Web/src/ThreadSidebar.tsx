import { useEffect, useMemo, useRef, useState } from "react";
import { Pencil, Plus, Search, Trash2, X } from "lucide-react";
import { filterThreads, formatThreadTime, groupThreadsByRecency, isRunningState } from "./sessionState";
import type { ConnectionState } from "./types";
import type { ThreadSummary } from "./types";

type RowAction = { id: string; mode: "rename" | "delete" } | null;

interface ThreadSidebarProps {
  open: boolean;
  isNarrow: boolean;
  threads: ThreadSummary[];
  activeThreadId: string | null;
  switchingThreadId: string | null;
  busy: boolean;
  focusSearchSeq: number;
  threadStates?: Record<string, string>;
  onNewChat: () => void;
  onSelectThread: (threadId: string) => void;
  onRenameThread: (threadId: string, title: string) => Promise<void>;
  onDeleteThread: (threadId: string) => Promise<void>;
  onClose: () => void;
}

export function ThreadSidebar({
  open,
  isNarrow,
  threads,
  activeThreadId,
  switchingThreadId,
  busy,
  focusSearchSeq,
  threadStates,
  onNewChat,
  onSelectThread,
  onRenameThread,
  onDeleteThread,
  onClose,
}: ThreadSidebarProps) {
  const sidebarRef = useRef<HTMLElement>(null);
  const newChatBtnRef = useRef<HTMLButtonElement>(null);
  const searchInputRef = useRef<HTMLInputElement>(null);
  const [searchQuery, setSearchQuery] = useState("");
  const [rowAction, setRowAction] = useState<RowAction>(null);
  const [submittingId, setSubmittingId] = useState<string | null>(null);

  const filteredThreads = useMemo(
    () => filterThreads(threads, searchQuery),
    [threads, searchQuery],
  );
  const groups = useMemo(() => groupThreadsByRecency(filteredThreads), [filteredThreads]);

  useEffect(() => {
    if (!open) {
      setRowAction(null);
    }
  }, [open]);

  useEffect(() => {
    if (rowAction && !threads.some((item) => item.id === rowAction.id)) {
      setRowAction(null);
    }
  }, [threads, rowAction]);

  useEffect(() => {
    if (focusSearchSeq === 0 || !open) return;
    const rafId = requestAnimationFrame(() => {
      searchInputRef.current?.focus();
      searchInputRef.current?.select();
    });
    return () => cancelAnimationFrame(rafId);
  }, [focusSearchSeq, open]);

  useEffect(() => {
    if (!open || !isNarrow) return;
    const rafId = requestAnimationFrame(() => {
      if (sidebarRef.current && sidebarRef.current.contains(document.activeElement)) return;
      newChatBtnRef.current?.focus();
    });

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

  const handleClearSearch = () => {
    setSearchQuery("");
    requestAnimationFrame(() => searchInputRef.current?.focus());
  };

  const runRowSubmit = async (threadId: string, work: () => Promise<void>) => {
    if (submittingId === threadId) return;
    setSubmittingId(threadId);
    try {
      await work();
      setRowAction((current) => (current?.id === threadId ? null : current));
    } finally {
      setSubmittingId((current) => (current === threadId ? null : current));
    }
  };

  const handleConfirmDelete = async (threadId: string) => {
    await runRowSubmit(threadId, () => onDeleteThread(threadId));
    requestAnimationFrame(() => {
      if (!document.activeElement || document.activeElement === document.body) {
        newChatBtnRef.current?.focus();
      }
    });
  };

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
              onClick={() => {
                setRowAction(null);
                onNewChat();
              }}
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

          <div className="thread-search-wrap">
            <Search size={13} className="thread-search-icon" aria-hidden="true" />
            <input
              ref={searchInputRef}
              type="search"
              className="thread-search-input"
              data-testid="thread-search-input"
              aria-label="Search conversations"
              placeholder="Search threads…"
              value={searchQuery}
              tabIndex={open ? 0 : -1}
              onChange={(event) => setSearchQuery(event.target.value)}
              onKeyDown={(event) => {
                if (event.key === "Escape" && searchQuery) {
                  event.preventDefault();
                  event.stopPropagation();
                  setSearchQuery("");
                }
              }}
            />
            {searchQuery && (
              <button
                type="button"
                className="thread-search-clear"
                data-testid="thread-search-clear"
                aria-label="Clear search"
                tabIndex={open ? 0 : -1}
                onClick={handleClearSearch}
              >
                <X size={12} aria-hidden="true" />
              </button>
            )}
          </div>

          <div className="thread-list" data-testid="thread-list">
            {threads.length === 0 ? (
              <div className="thread-empty" data-testid="thread-empty">
                No conversations yet
              </div>
            ) : groups.length === 0 ? (
              <div className="thread-empty" data-testid="thread-search-empty" role="status">
                <div>No matching threads</div>
                <button
                  type="button"
                  className="btn small thread-search-reset"
                  tabIndex={open ? 0 : -1}
                  onClick={handleClearSearch}
                >
                  Clear search
                </button>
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
                      switching={thread.id === switchingThreadId}
                      runningState={threadStates?.[thread.id]}
                      mode={rowAction?.id === thread.id ? rowAction.mode : null}
                      submitting={submittingId === thread.id}
                      disabled={busy}
                      tabIndex={open ? 0 : -1}
                      onSelect={() => {
                        setRowAction(null);
                        onSelectThread(thread.id);
                      }}
                      onStartRename={() => setRowAction({ id: thread.id, mode: "rename" })}
                      onStartDelete={() => setRowAction({ id: thread.id, mode: "delete" })}
                      onCancelAction={() =>
                        setRowAction((current) => (current?.id === thread.id ? null : current))
                      }
                      onCommitRename={(title) =>
                        runRowSubmit(thread.id, () => onRenameThread(thread.id, title))
                      }
                      onConfirmDelete={() => handleConfirmDelete(thread.id)}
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

const RUNNING_STATE_LABELS: Partial<Record<ConnectionState, string>> = {
  Starting: "Starting…",
  Ready: "Session running",
  Working: "Working…",
  WaitingPermission: "Permission needed",
  Stalled: "Stalled",
};

function ThreadRow({
  thread,
  active,
  switching,
  runningState,
  mode,
  submitting,
  disabled,
  tabIndex,
  onSelect,
  onStartRename,
  onStartDelete,
  onCancelAction,
  onCommitRename,
  onConfirmDelete,
}: {
  thread: ThreadSummary;
  active: boolean;
  switching: boolean;
  runningState?: string;
  mode: "rename" | "delete" | null;
  submitting: boolean;
  disabled: boolean;
  tabIndex: number;
  onSelect: () => void;
  onStartRename: () => void;
  onStartDelete: () => void;
  onCancelAction: () => void;
  onCommitRename: (title: string) => Promise<void>;
  onConfirmDelete: () => Promise<void>;
}) {
  const title = thread.title.trim() || "New chat";
  const timeLabel = formatThreadTime(thread.updatedAt);
  const metaParts = [thread.providerId, timeLabel].filter(Boolean);
  const runningStateValue = runningState as ConnectionState | undefined;
  const runningLabel =
    runningStateValue && isRunningState(runningStateValue)
      ? RUNNING_STATE_LABELS[runningStateValue]
      : undefined;
  const runningTone = runningStateValue === "Ready" ? "ok" : "warn";

  const renameInputRef = useRef<HTMLInputElement>(null);
  const renameBtnRef = useRef<HTMLButtonElement>(null);
  const deleteBtnRef = useRef<HTMLButtonElement>(null);
  const cancelDeleteBtnRef = useRef<HTMLButtonElement>(null);

  const [renameDraft, setRenameDraft] = useState(title);
  const [renameHint, setRenameHint] = useState("");
  const prevModeRef = useRef<typeof mode>(null);
  const cancellingRef = useRef(false);
  const submittedRef = useRef(false);

  useEffect(() => {
    const prevMode = prevModeRef.current;
    prevModeRef.current = mode;
    if (mode === "rename" && prevMode !== "rename") {
      cancellingRef.current = false;
      submittedRef.current = false;
      setRenameDraft(title);
      setRenameHint("");
      const rafId = requestAnimationFrame(() => {
        renameInputRef.current?.focus();
        renameInputRef.current?.select();
      });
      return () => cancelAnimationFrame(rafId);
    }
    if (mode === "delete" && prevMode !== "delete") {
      const rafId = requestAnimationFrame(() => cancelDeleteBtnRef.current?.focus());
      return () => cancelAnimationFrame(rafId);
    }
  }, [mode, title]);

  if (mode === "rename") {
    const hintId = renameHint ? `thread-rename-hint-${thread.id}` : undefined;
    const submitRename = async (restoreFocus = false) => {
      const trimmed = renameDraft.trim();
      if (!trimmed) {
        setRenameHint("Title cannot be empty");
        renameInputRef.current?.focus();
        return;
      }
      if (trimmed === title) {
        submittedRef.current = true;
        onCancelAction();
        if (restoreFocus) requestAnimationFrame(() => renameBtnRef.current?.focus());
        return;
      }
      submittedRef.current = true;
      try {
        await onCommitRename(trimmed);
        if (restoreFocus) requestAnimationFrame(() => renameBtnRef.current?.focus());
      } catch {
        submittedRef.current = false;
        requestAnimationFrame(() => renameInputRef.current?.focus());
      }
    };

    return (
      <div className={`thread-row editing ${active ? "active" : ""}`}>
        <div className="thread-rename-wrap">
          <input
            ref={renameInputRef}
            type="text"
            className="thread-rename-input"
            data-testid={`thread-rename-input:${thread.id}`}
            aria-label={`Rename ${title}`}
            aria-invalid={renameHint ? "true" : undefined}
            aria-describedby={hintId}
            value={renameDraft}
            disabled={submitting}
            tabIndex={tabIndex}
            onChange={(event) => {
              setRenameDraft(event.target.value);
              if (renameHint) setRenameHint("");
            }}
            onKeyDown={(event) => {
              if (event.nativeEvent.isComposing) return;
              if (event.key === "Enter") {
                event.preventDefault();
                event.stopPropagation();
                void submitRename(true);
              } else if (event.key === "Escape") {
                event.preventDefault();
                event.stopPropagation();
                cancellingRef.current = true;
                onCancelAction();
                requestAnimationFrame(() => renameBtnRef.current?.focus());
              }
            }}
            onBlur={() => {
              if (cancellingRef.current || submittedRef.current || submitting) return;
              const trimmed = renameDraft.trim();
              if (!trimmed || trimmed === title) {
                onCancelAction();
                return;
              }
              void submitRename(false);
            }}
          />
          {renameHint && (
            <div id={hintId} className="thread-rename-hint" role="status">
              {renameHint}
            </div>
          )}
        </div>
      </div>
    );
  }

  if (mode === "delete") {
    return (
      <div
        className={`thread-row confirming ${active ? "active" : ""}`}
        data-testid={`thread-delete-confirm-row:${thread.id}`}
        role="group"
        aria-label={`Confirm delete ${title}`}
        onKeyDown={(event) => {
          if (event.key === "Escape") {
            event.preventDefault();
            event.stopPropagation();
            onCancelAction();
            requestAnimationFrame(() => deleteBtnRef.current?.focus());
          }
        }}
      >
        <div className="thread-confirm-title" title={title}>
          Delete “{title}”?
        </div>
        <div className="thread-confirm-actions">
          <button
            ref={cancelDeleteBtnRef}
            type="button"
            className="btn small"
            data-testid={`thread-delete-cancel:${thread.id}`}
            disabled={submitting}
            tabIndex={tabIndex}
            onClick={(event) => {
              event.stopPropagation();
              onCancelAction();
              requestAnimationFrame(() => deleteBtnRef.current?.focus());
            }}
          >
            Cancel
          </button>
          <button
            type="button"
            className="btn small danger"
            data-testid={`thread-delete-confirm:${thread.id}`}
            disabled={submitting}
            tabIndex={tabIndex}
            onClick={(event) => {
              event.stopPropagation();
              void onConfirmDelete();
            }}
          >
            Delete
          </button>
        </div>
      </div>
    );
  }

  return (
    <div className={`thread-row ${active ? "active" : ""} ${switching ? "switching" : ""}`}>
      <button
        type="button"
        className="thread-row-btn"
        data-testid={`thread-item:${thread.id}`}
        aria-current={active ? "true" : undefined}
        aria-busy={switching ? "true" : undefined}
        title={title}
        disabled={disabled}
        tabIndex={tabIndex}
        onClick={onSelect}
        onDoubleClick={active ? onStartRename : undefined}
      >
        <span className="thread-row-head">
          {runningLabel && (
            <span
              className={`thread-running-dot tone-${runningTone}`}
              data-testid={`thread-running:${thread.id}`}
              data-state={runningStateValue}
              title={runningLabel}
              aria-label={runningLabel}
              role="status"
            />
          )}
          <span className="thread-row-title">{title}</span>
        </span>
        {metaParts.length > 0 && (
          <span className="thread-row-meta">{metaParts.join(" · ")}</span>
        )}
      </button>

      {switching ? (
        <span
          className="thread-switching-dot"
          data-testid={`thread-switching:${thread.id}`}
          aria-hidden="true"
        />
      ) : (
        <div className="thread-row-actions">
          <button
            ref={renameBtnRef}
            type="button"
            className="thread-action-btn"
            data-testid={`thread-rename-btn:${thread.id}`}
            aria-label={`Rename ${title}`}
            title="Rename"
            disabled={disabled}
            tabIndex={tabIndex}
            onClick={(event) => {
              event.stopPropagation();
              onStartRename();
            }}
          >
            <Pencil size={12} aria-hidden="true" />
          </button>
          <button
            ref={deleteBtnRef}
            type="button"
            className="thread-action-btn danger"
            data-testid={`thread-delete-btn:${thread.id}`}
            aria-label={`Delete ${title}`}
            title="Delete"
            disabled={disabled}
            tabIndex={tabIndex}
            onClick={(event) => {
              event.stopPropagation();
              onStartDelete();
            }}
          >
            <Trash2 size={12} aria-hidden="true" />
          </button>
        </div>
      )}
    </div>
  );
}
