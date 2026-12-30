import { useCallback, useEffect, useRef, useState } from "react";
import { PanelLeftClose, PanelLeftOpen, SquarePen, X } from "lucide-react";
import { api, threadId } from "./api";
import type { ThreadList } from "./types";

const OPEN_KEY = "quixote-chat-list";
const NARROW = 560;

const savedOpen = () => {
  try {
    return window.localStorage.getItem(OPEN_KEY) !== "closed";
  } catch {
    return true;
  }
};

/** Every saved chat, beside the conversation. Click to switch, double-click to rename. */
export function ChatList({ onOpen }: { onOpen: (id: string) => void }) {
  const [list, setList] = useState<ThreadList | null>(null);
  const [problem, setProblem] = useState("");
  const [renaming, setRenaming] = useState<string | null>(null);
  // In a narrow Chat tab the list lies over the conversation, so it starts shut.
  const [narrow, setNarrow] = useState(false);
  const [wideOpen, setWideOpen] = useState(savedOpen);
  const [overlayOpen, setOverlayOpen] = useState(false);
  const nav = useRef<HTMLElement>(null);
  const toggle = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    const pane = nav.current!.parentElement!;
    const observer = new ResizeObserver(() => {
      if (!pane.clientWidth) return; // hidden behind a tab
      setNarrow(pane.clientWidth < NARROW);
      if (pane.clientWidth >= NARROW) setOverlayOpen(false);
    });
    observer.observe(pane);
    return () => observer.disconnect();
  }, []);
  const expanded = narrow ? overlayOpen : wideOpen;
  const setExpanded = (next: boolean) => {
    if (narrow) return setOverlayOpen(next);
    setWideOpen(next);
    try {
      window.localStorage.setItem(OPEN_KEY, next ? "open" : "closed");
    } catch {
      // Ignore storage access errors.
    }
  };
  const open = useCallback((id: string) => {
    // The overlaid list is about to close under the keyboard.
    if (nav.current?.classList.contains("is-overlay") && nav.current.contains(document.activeElement)) toggle.current?.focus();
    setOverlayOpen(false);
    onOpen(id);
  }, [onOpen]);
  // Polled: the host announces changes only on the default chat's event stream.
  const read = useCallback(async () => {
    try {
      const asked = threadId;
      const next = await api.threads();
      // A reply asked for before a switch knows nothing about the new chat.
      if (!next.threads || asked !== threadId) return;
      // This page's chat was deleted elsewhere.
      if (!threadId || next.threads.some((t) => t.id === threadId)) setList(next);
      else open(next.defaultThreadId);
    } catch {
      // The connection banner already says the host is away.
    }
  }, [open]);
  useEffect(() => {
    void read();
    const timer = window.setInterval(() => void read(), 3000);
    return () => window.clearInterval(timer);
  }, [read]);

  const act = (work: Promise<unknown>) => {
    setProblem("");
    work.then(read).catch((error) => setProblem(error instanceof Error ? error.message : String(error)));
  };
  const current = threadId ?? list?.defaultThreadId;
  return (
    <nav
      ref={nav}
      className={`chat-list${expanded ? "" : " is-collapsed"}${narrow ? " is-overlay" : ""}`}
      aria-label="Chats"
      data-testid="chat-list"
      onKeyDown={(e) => {
        if (e.key !== "Escape" || !narrow || !overlayOpen || renaming) return;
        setOverlayOpen(false);
        toggle.current?.focus();
      }}
      // Moving on to the conversation puts an overlaid list away.
      onBlur={(e) => narrow && e.relatedTarget && !e.currentTarget.contains(e.relatedTarget) && setOverlayOpen(false)}
    >
      <button
        ref={toggle}
        type="button"
        className="icon-btn chat-list-toggle"
        data-testid="chat-list-toggle"
        aria-label={expanded ? "Hide chats" : "Show chats"}
        title={expanded ? "Hide chats" : "Show chats"}
        aria-expanded={expanded}
        onClick={() => setExpanded(!expanded)}
      >
        {expanded ? <PanelLeftClose size={15} /> : <PanelLeftOpen size={15} />}
      </button>
      {expanded && (
      <>
      <button type="button" className="btn small compact-btn chat-list-new" data-testid="new-chat" onClick={() => act(api.newThread().then((t) => open(t.id)))}>
        <SquarePen size={14} aria-hidden />
        New chat
      </button>
      {problem && <div className="banner error small" role="alert">{problem}</div>}
      {list?.maxRunning && list.threads.filter((t) => t.status !== "idle").length >= list.maxRunning && (
        <p className="chat-list-limit" role="status">{list.maxRunning} chats are busy, the most at once.</p>
      )}
      <ul>
        {list?.threads.map((chat) => (
          <li key={chat.id} data-testid={`chat-row-${chat.id}`} className={chat.id === current ? "is-current" : undefined}>
            {renaming === chat.id ? (
              <input
                autoFocus
                aria-label="Chat name"
                defaultValue={chat.title}
                onBlur={() => setRenaming(null)}
                onKeyDown={(e) => {
                  if (e.key === "Escape") setRenaming(null);
                  if (e.key !== "Enter") return;
                  const title = e.currentTarget.value.trim();
                  setRenaming(null);
                  if (title) act(api.renameThread(chat.id, title));
                }}
              />
            ) : (
              <button
                type="button"
                className="chat-list-open"
                aria-current={chat.id === current ? "page" : undefined}
                title={`${chat.title} (double-click or F2 to rename)`}
                onClick={() => chat.id !== current && open(chat.id)}
                onDoubleClick={() => setRenaming(chat.id)}
                onKeyDown={(e) => e.key === "F2" && setRenaming(chat.id)}
              >
                <span>{chat.title}</span>
                {chat.status !== "idle" && <small>{chat.status}</small>}
              </button>
            )}
            <button type="button" className="icon-btn chat-list-delete" aria-label={`Delete ${chat.title}`} title="Delete" onClick={() => window.confirm(`Delete "${chat.title}"?`) && act(api.deleteThread(chat.id).then((r) => chat.id === current && open(r.defaultThreadId)))}>
              <X size={14} aria-hidden />
            </button>
          </li>
        ))}
      </ul>
      </>
      )}
    </nav>
  );
}
