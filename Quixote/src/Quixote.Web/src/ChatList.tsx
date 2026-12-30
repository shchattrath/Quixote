import { useCallback, useEffect, useState } from "react";
import { api, threadId } from "./api";
import type { ThreadList } from "./types";

const chatUrl = (id: string) => `/?thread=${encodeURIComponent(id)}`;

/** Every saved chat. Click to switch, double-click to rename, arrow for its own window. */
export function ChatList() {
  const [list, setList] = useState<ThreadList | null>(null);
  const [problem, setProblem] = useState("");
  const [renaming, setRenaming] = useState<string | null>(null);
  // The default chat lives at "/", so what was left unsent there is found again.
  const open = useCallback((id: string, defaultId?: string) => window.location.assign(id === defaultId ? "/" : chatUrl(id)), []);
  // Polled: the host announces changes only on the default chat's event stream.
  const read = useCallback(async () => {
    try {
      const next = await api.threads();
      if (!next.threads) return;
      // This page's chat was deleted elsewhere.
      if (threadId && !next.threads.some((t) => t.id === threadId)) open(next.defaultThreadId, next.defaultThreadId);
      else setList(next);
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
    <nav className="chat-list" aria-label="Chats" data-testid="chat-list">
      <button type="button" className="chat-list-new" data-testid="new-chat" onClick={() => act(api.newThread().then((t) => open(t.id)))}>
        + New chat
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
                onClick={() => chat.id !== current && open(chat.id, list.defaultThreadId)}
                onDoubleClick={() => setRenaming(chat.id)}
                onKeyDown={(e) => e.key === "F2" && setRenaming(chat.id)}
              >
                {chat.title}
                {chat.status !== "idle" && <small>{chat.status}</small>}
              </button>
            )}
            <button type="button" aria-label={`Open ${chat.title} in its own window`} title="Open in its own window" onClick={() => window.open(`${chatUrl(chat.id)}&solo=1`, `chat-${chat.id}`, "width=720,height=800")}>
              ↗
            </button>
            <button type="button" aria-label={`Delete ${chat.title}`} title="Delete" onClick={() => window.confirm(`Delete "${chat.title}"?`) && act(api.deleteThread(chat.id).then((r) => chat.id === current && open(r.defaultThreadId, r.defaultThreadId)))}>
              ×
            </button>
          </li>
        ))}
      </ul>
    </nav>
  );
}
