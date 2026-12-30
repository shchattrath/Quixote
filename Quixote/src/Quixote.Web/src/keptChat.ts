// What has not been sent yet stays with its chat, across switching and page reloads.
import { newQueueStore, type QueueStore } from "./useFollowUpQueue";

interface Kept {
  draft: string;
  /** Picked for this chat and not yet used by a session. */
  state?: import("./types").ConnectionState; providerId?: string;
  cwd?: string;
  queue: QueueStore;
  /** Redraws the composer showing this chat now, which may not be the one that started a send. */
  show?: (draft: string) => void;
}

const chats = new Map<string, Kept>();
const key = (id: string) => `quixote.unsent:${id}`;

export function keptChat(id: string): Kept {
  let kept = chats.get(id);
  if (kept) return kept;
  kept = { draft: "", queue: newQueueStore() };
  chats.set(id, kept);
  try {
    const saved = JSON.parse(window.sessionStorage.getItem(key(id)) ?? "null");
    // Once restored, the copy goes, so it cannot be sent twice.
    window.sessionStorage.removeItem(key(id));
    kept.draft = saved?.draft ?? "";
    kept.providerId = saved?.providerId;
    kept.cwd = saved?.cwd;
    kept.queue.items = saved?.items ?? [];
    leaveChat(kept);
  } catch {
    // A broken or blocked store only means nothing comes back.
  }
  return kept;
}

/** Never send by itself after coming back: the chat may have moved on. */
export function leaveChat({ queue }: Kept) {
  queue.pauseCount += 1; // stops a send that is still checking the session
  if (queue.items.length > 0) queue.paused = "you left this chat";
}

window.addEventListener("pagehide", () => {
  for (const [id, { draft, providerId, cwd, queue }] of chats) {
    try {
      if (draft || queue.items.length || providerId || cwd) {
        window.sessionStorage.setItem(key(id), JSON.stringify({ draft, providerId, cwd, items: queue.items }));
      }
    } catch {
      // Ignore storage access errors.
    }
  }
});
