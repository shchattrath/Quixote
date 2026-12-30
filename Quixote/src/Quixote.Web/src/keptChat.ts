// Switching chats reloads the page, so what has not been sent yet is kept per chat.
import { threadId } from "./api";
import { newQueueStore, type QueueStore } from "./useFollowUpQueue";

const key = `quixote.unsent:${threadId ?? ""}`;

export function readUnsent(): { draft: string; queue: QueueStore } {
  const queue = newQueueStore();
  let draft = "";
  try {
    const saved = JSON.parse(window.sessionStorage.getItem(key) ?? "null");
    draft = saved?.draft ?? "";
    queue.items = saved?.items ?? [];
    // Never send by itself after coming back: the chat may have moved on.
    if (queue.items.length > 0) queue.paused = "you left this chat";
  } catch {
    // A broken or blocked store only means nothing comes back.
  }
  return { draft, queue };
}

export function keepUnsent(draft: string, queue: QueueStore) {
  try {
    window.sessionStorage.setItem(key, JSON.stringify({ draft, items: queue.items }));
  } catch {
    // Ignore storage access errors.
  }
}
