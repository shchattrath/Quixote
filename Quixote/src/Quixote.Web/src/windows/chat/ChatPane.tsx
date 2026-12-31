import { Fragment, memo, useEffect, useMemo, useRef, useState, type ReactNode, type RefObject } from "react";
import { MessageItem } from "../../ChatParts";
import type { GrabWindow } from "../../WindowTitle";
import { FollowUpQueue } from "../../FollowUpQueue";
import { groupTranscriptItems } from "../../sessionState";
import type { ChatWindow, SessionSnapshot } from "../../types";
import type { useFollowUpQueue } from "../../useFollowUpQueue";
import { Ask, Dots } from "./Ask";
import { Steps } from "./Steps";

// A long chat must not be drawn again for every word that streams in.
const Message = memo(MessageItem);

// Per-conversation last read message ID and saved scroll position (when scrolled up),
// so switching chats or returning from a hidden tab restores reading position and New divider accurately.
const lastReadMessageId = new Map<string, string>();
const savedScrollTop = new Map<string, number>();

const prefersReducedMotion = () =>
  typeof window !== "undefined" && window.matchMedia("(prefers-reduced-motion: reduce)").matches;

/** Returns true if an ancestor between target and container can itself scroll upward. */
function isNestedUpwardScroll(target: EventTarget | null, container: HTMLElement): boolean {
  let node = target instanceof HTMLElement ? target : null;
  while (node && node !== container) {
    if (node.scrollHeight > node.clientHeight + 1 && node.scrollTop > 0) {
      const oy = getComputedStyle(node).overflowY;
      if (oy === "auto" || oy === "scroll") return true;
    }
    node = node.parentElement;
  }
  return false;
}

/** What the app hands the conversation. Only the built-in chat receives it. */
export interface ChatPaneProps {
  session: SessionSnapshot;
  /** False until the chat has been read, so a full chat never opens on the empty greeting. */
  loaded: boolean;
  queue: ReturnType<typeof useFollowUpQueue>;
  draft: string;
  setDraft: (next: string) => void;
  inputRef: RefObject<HTMLTextAreaElement>;
  busy: boolean;
  canCompose: boolean;
  canSend: boolean;
  canCancel: boolean;
  willQueue: boolean;
  onSend: () => void;
  onStop: () => void;
  onPermission: (requestId: string, optionId: string | null) => void;
  windows: Record<string, ChatWindow>;
  theme: "light" | "dark";
  tabIds: string[];
  shownIds: string[];
  onOpenAsTab: (window: ChatWindow) => void;
  onGrab?: GrabWindow;
  onShowTab: (id: string) => void;
  /** Shown in place of the conversation while there is none. */
  setup: ReactNode;
}

/** One chat's conversation and message box. */
export function ChatPane({
  session, loaded, queue, draft, setDraft, inputRef, busy, canCompose, canSend, canCancel, willQueue,
  onSend, onStop, onPermission, windows, theme, tabIds, shownIds, onOpenAsTab, onGrab, onShowTab, setup,
}: ChatPaneProps) {
  const listRef = useRef<HTMLDivElement>(null);
  const atBottom = useRef(true);
  const readingAt = useRef(0);
  const lastScrollTop = useRef(0);
  const scrollRaf = useRef<number | null>(null);
  const [scrolledUp, setScrolledUp] = useState(false);
  const [unreadMessageId, setUnreadMessageId] = useState<string | null>(null);
  const { messages, pendingPermissions, state, sessionId } = session;
  const last = messages[messages.length - 1];
  const prevLastIdRef = useRef<string | undefined>(last?.id);

  const cancelSmoothScroll = () => {
    if (scrollRaf.current !== null) {
      cancelAnimationFrame(scrollRaf.current);
      scrollRaf.current = null;
    }
  };

  // Single cancellable stick-to-bottom scroll controller.
  // Instant when opening/reduced-motion; smoothly eases toward bottom during live streaming/growth.
  const scrollToBottom = (instant = false) => {
    const el = listRef.current;
    if (!el || !el.clientHeight) return;
    // A list that shrank and grew again has moved up a little by itself; more than that was the reader.
    if (lastScrollTop.current - el.scrollTop <= 4) lastScrollTop.current = el.scrollTop;
    const target = Math.max(0, el.scrollHeight - el.clientHeight);
    if (instant || prefersReducedMotion() || Math.abs(target - el.scrollTop) <= 1) {
      cancelSmoothScroll();
      el.scrollTop = target;
      lastScrollTop.current = el.scrollTop;
      return;
    }
    if (scrollRaf.current !== null) return; // loop already easing toward live scrollHeight
    const step = () => {
      scrollRaf.current = null;
      const node = listRef.current;
      if (!node || !atBottom.current || !node.clientHeight) return;
      const goal = Math.max(0, node.scrollHeight - node.clientHeight);
      const diff = goal - node.scrollTop;
      if (diff <= 0.5 || prefersReducedMotion()) {
        node.scrollTop = goal;
        lastScrollTop.current = node.scrollTop;
        return;
      }
      node.scrollTop += Math.max(1, diff * 0.25);
      lastScrollTop.current = node.scrollTop;
      scrollRaf.current = requestAnimationFrame(step);
    };
    scrollRaf.current = requestAnimationFrame(step);
  };

  const markRead = () => {
    const el = listRef.current;
    atBottom.current = true;
    setScrolledUp(false);
    setUnreadMessageId(null);
    if (loaded && sessionId && el && el.clientHeight > 0 && last) {
      lastReadMessageId.set(sessionId, last.id);
      savedScrollTop.delete(sessionId);
    }
  };

  const detachFromBottom = () => {
    cancelSmoothScroll();
    atBottom.current = false;
    setScrolledUp(true);
    const el = listRef.current;
    if (el && el.clientHeight > 0) {
      readingAt.current = el.scrollTop;
      if (sessionId) savedScrollTop.set(sessionId, el.scrollTop);
    }
  };

  // When switching into a conversation, restore saved reading position or place the New divider at the first unread message.
  useEffect(() => {
    cancelSmoothScroll();
    prevLastIdRef.current = last?.id;
    if (!loaded || !sessionId) return;
    const el = listRef.current;
    const prevReadId = lastReadMessageId.get(sessionId);
    const savedTop = savedScrollTop.get(sessionId);
    if (savedTop !== undefined && el && el.clientHeight > 0) {
      atBottom.current = false;
      readingAt.current = savedTop;
      el.scrollTop = savedTop;
      lastScrollTop.current = el.scrollTop;
      setScrolledUp(true);
    } else {
      atBottom.current = true;
      setScrolledUp(false);
      scrollToBottom(true);
    }
    if (prevReadId !== undefined) {
      const idx = messages.findIndex((m) => m.id === prevReadId);
      if (idx >= 0 && idx + 1 < messages.length) {
        setUnreadMessageId(messages[idx + 1].id);
      } else {
        setUnreadMessageId(null);
      }
    } else {
      setUnreadMessageId(null);
    }
    if (el && el.clientHeight > 0 && atBottom.current && last) {
      lastReadMessageId.set(sessionId, last.id);
    }
    return cancelSmoothScroll;
  }, [sessionId, loaded]);

  // Follow new content smoothly when pinned, or mark the first newly arrived message ID as unread when scrolled up.
  useEffect(() => {
    const el = listRef.current;
    const lastId = last?.id;
    const isNewMessage = lastId !== undefined && lastId !== prevLastIdRef.current;
    prevLastIdRef.current = lastId;

    if (el && el.clientHeight > 0 && atBottom.current) {
      scrollToBottom(false);
      if (loaded && sessionId && lastId) lastReadMessageId.set(sessionId, lastId);
    } else if (!atBottom.current && isNewMessage && unreadMessageId === null && lastId) {
      setUnreadMessageId(lastId);
    }
  }, [messages.length, last?.id, last?.text.length, last?.windowId && windows[last.windowId]?.version, pendingPermissions.length, state]);

  // Single observer for content growth and hidden-tab geometry recovery.
  useEffect(() => {
    const el = listRef.current;
    if (!el) return;
    let hidden = !el.clientHeight;
    const onMutate = () => {
      if (atBottom.current && el.clientHeight > 0) scrollToBottom(false);
    };
    const obs = new MutationObserver(onMutate);
    obs.observe(el, { childList: true, subtree: true, characterData: true });
    const ro = new ResizeObserver(() => {
      if (!el.clientHeight) {
        hidden = true;
        cancelSmoothScroll();
        return;
      }
      if (hidden) {
        hidden = false;
        if (atBottom.current) {
          scrollToBottom(true);
        } else {
          el.scrollTop = readingAt.current;
          lastScrollTop.current = el.scrollTop;
        }
      } else if (atBottom.current) {
        scrollToBottom(false);
      }
    });
    ro.observe(el);
    // A window at the end can grow without any change to the list itself.
    const rows = new MutationObserver((changes) => {
      for (const { removedNodes, addedNodes } of changes) {
        removedNodes.forEach((row) => row instanceof Element && ro.unobserve(row));
        addedNodes.forEach((row) => row instanceof Element && row.parentNode === el && ro.observe(row));
      }
    });
    rows.observe(el, { childList: true });
    for (const row of el.children) ro.observe(row);
    return () => {
      obs.disconnect();
      rows.disconnect();
      ro.disconnect();
      cancelSmoothScroll();
    };
  }, []);

  useEffect(() => {
    const el = inputRef.current;
    if (!el) return;
    el.style.height = "24px";
    if (el.scrollHeight) el.style.height = `${Math.min(el.scrollHeight, 160)}px`;
  }, [draft]);

  // The messages found on opening rise together; later ones rise one by one.
  const opening = useRef<number | null>(null);
  if (loaded) opening.current ??= messages.length;

  const items = useMemo(() => groupTranscriptItems(messages), [messages]);
  const working = state === "Working" || (state === "Starting" && messages.length > 0);
  const thinking = working && items[items.length - 1]?.kind !== "activity" && !(last?.role === "assistant" && last.text.length > 0);
  const stop = canCancel && !draft.trim();
  const unable = stop ? busy : willQueue ? !canCompose : busy || !canSend;
  const turnActive = state === "Working" || state === "WaitingPermission" || state === "Stalled";
  const lastSteps = items.map((item) => item.kind).lastIndexOf("activity");
  const lastUser = items.map((item) => item.kind === "message" && item.message.role === "user").lastIndexOf(true);
  let cards = 0; // ids change when a finished turn is read back; a card's place does not, so it can fold

  return (
    <>
      <div className="cw-thread-wrap">
        <div
          className={`cw-thread${opening.current === messages.length ? " is-enter" : ""}`}
          data-testid="message-list"
          ref={listRef}
          onWheel={(e) => {
            const el = e.currentTarget;
            if (
              e.deltaY < 0 &&
              el.scrollHeight > el.clientHeight + 1 &&
              !isNestedUpwardScroll(e.target, el)
            ) {
              detachFromBottom();
            }
          }}
          onScroll={(e) => {
            const el = e.currentTarget;
            if (!el.clientHeight) return;
            const dist = el.scrollHeight - el.scrollTop - el.clientHeight;
            const movedUp = el.scrollTop < lastScrollTop.current - 1;
            lastScrollTop.current = el.scrollTop;
            // Content that shrinks also moves the list up, but leaves it at the end; that is not the reader leaving.
            if (movedUp && dist > 1) {
              detachFromBottom();
            } else if (dist <= 4) {
              markRead();
            } else if (!atBottom.current) {
              readingAt.current = el.scrollTop;
              if (sessionId) savedScrollTop.set(sessionId, el.scrollTop);
            }
          }}
        >
        {loaded && messages.length === 0 && !working && state !== "Starting" && setup}
        {items.map((item, index) => {
          const showNew = unreadMessageId !== null && (
            item.kind !== "activity"
              ? item.message.id === unreadMessageId
              : item.items.some((m) => m.id === unreadMessageId)
          );
          if (item.kind !== "activity")
            return (
              <Fragment key={item.message.id}>
                {showNew && <div className="cw-new-divider">New</div>}
                <Message
                  message={item.message}
                  windows={item.message.windowId ? windows : undefined}
                theme={theme}
                isSystemNote={item.isSystemNote}
                onOpenAsTab={onOpenAsTab}
                onGrab={onGrab}
                tabIds={item.message.windowId ? tabIds : undefined}
                shownIds={item.message.windowId ? shownIds : undefined}
                onShowTab={onShowTab}
                streaming={working && index === items.length - 1 && item.message.role === "assistant"}
              />
              </Fragment>
            );
          const next = items[index + 1];
          return (
            <Fragment key={`steps:${cards++}`}>
              {showNew && <div className="cw-new-divider">New</div>}
              <Steps
                id={item.id}
                items={item.items}
                live={turnActive && index === lastSteps && index > lastUser}
                endedAt={next?.kind === "message" ? next.message.timestamp : undefined}
                waiting={state === "WaitingPermission" && pendingPermissions.length > 0 && index === lastSteps && index > lastUser}
              />
            </Fragment>
          );
        })}
        {pendingPermissions.map((permission) => (
          <Ask key={permission.requestId} permission={permission} disabled={busy} onPick={(optionId) => {
            inputRef.current?.focus({ preventScroll: true }); // the buttons are about to disappear
            onPermission(permission.requestId, optionId);
          }} />
        ))}
        {state === "Starting" ? (
          <div className="cw-starting">
            <Dots />
            <span>{session.reason || "Starting…"}</span>
          </div>
        ) : (
          thinking && <Dots />
        )}
        </div>
        {scrolledUp && (
          <button
            type="button"
            className="cw-jump-bottom"
            onClick={() => {
              markRead();
              cancelSmoothScroll();
              listRef.current?.scrollTo({
                top: listRef.current.scrollHeight,
                behavior: prefersReducedMotion() ? "auto" : "smooth",
              });
            }}
          >
            {unreadMessageId !== null ? "↓ New messages" : "↓ Scroll to bottom"}
          </button>
        )}
      </div>

      <FollowUpQueue
        items={queue.items}
        paused={queue.paused}
        sessionId={session.sessionId}
        state={state}
        canEdit={canCompose && !draft.trim()}
        onSend={(id) => {
          queue.sendNow(id);
          inputRef.current?.focus();
        }}
        onRemove={(id) => {
          queue.remove(id);
          inputRef.current?.focus();
        }}
        onEdit={(item) => {
          queue.remove(item.id);
          setDraft(item.text);
          inputRef.current?.focus();
        }}
        onResume={() => {
          queue.resume();
          inputRef.current?.focus();
        }}
      />
      <form
        className="cw-say"
        data-testid="chat-composer"
        onSubmit={(e) => {
          e.preventDefault();
          onSend();
        }}
      >
        <textarea
          ref={inputRef}
          className="chat-composer-input"
          data-testid="chat-input"
          aria-label="Message"
          rows={1}
          value={draft}
          placeholder={canSend || !loaded ? "Ask anything…" : "Draft now, send once connected"}
          onChange={(e) => setDraft(e.target.value)}
          onKeyDown={(e) => {
            if (e.key !== "Enter" || e.shiftKey || e.nativeEvent.isComposing) return;
            e.preventDefault();
            onSend();
          }}
        />
        {turnActive && !stop && (
          <button
            type="button"
            data-testid="chat-cancel"
            aria-label="Cancel turn"
            title="Cancel current turn"
            onClick={onStop}
          >
            <i />
          </button>
        )}
        <button
          type={stop ? "button" : "submit"}
          data-testid="chat-send"
          data-mode={stop ? "stop" : "send"}
          className={unable && loaded ? "is-off" : undefined}
          aria-label={stop ? "Cancel turn" : !willQueue ? "Send" : queue.paused ? "Add to queue" : "Queue follow-up"}
          title={stop ? "Cancel current turn" : willQueue ? "Queue follow-up" : "Send"}
          disabled={unable || (!stop && !draft.trim())}
          onClick={stop ? onStop : undefined}
        >
          {stop ? <i /> : "↑"}
        </button>
      </form>
    </>
  );
}
