import { Fragment, memo, useEffect, useMemo, useRef, useState, type ReactNode, type RefObject } from "react";
import { MessageItem } from "../../ChatParts";
import { FollowUpQueue } from "../../FollowUpQueue";
import { groupTranscriptItems } from "../../sessionState";
import type { ChatWindow, SessionSnapshot } from "../../types";
import type { useFollowUpQueue } from "../../useFollowUpQueue";
import { Ask, Dots } from "./Ask";
import { Steps } from "./Steps";

// A long chat must not be drawn again for every word that streams in.
const Message = memo(MessageItem);

// Per-conversation count of messages last seen on screen, so switching back to a chat with unread messages shows the New divider.
const lastReadCount = new Map<string, number>();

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
  onOpenAsTab: (window: ChatWindow) => void;
  onShowTab: (id: string) => void;
  /** Shown in place of the conversation while there is none. */
  setup: ReactNode;
}

/** One chat's conversation and message box. */
export function ChatPane({
  session, loaded, queue, draft, setDraft, inputRef, busy, canCompose, canSend, canCancel, willQueue,
  onSend, onStop, onPermission, windows, theme, tabIds, onOpenAsTab, onShowTab, setup,
}: ChatPaneProps) {
  const listRef = useRef<HTMLDivElement>(null);
  const atBottom = useRef(true);
  const lastScrollTop = useRef(0);
  const [scrolledUp, setScrolledUp] = useState(false);
  const [newFromIndex, setNewFromIndex] = useState<number | null>(null);
  const { messages, pendingPermissions, state, sessionId } = session;
  const last = messages[messages.length - 1];

  // When switching into a conversation that received messages while away, place the New divider at the first unread message.
  useEffect(() => {
    if (!loaded || !sessionId) return;
    atBottom.current = true;
    setScrolledUp(false);
    const prev = lastReadCount.get(sessionId);
    if (prev !== undefined && messages.length > prev) {
      setNewFromIndex(prev);
    } else {
      setNewFromIndex(null);
    }
    lastReadCount.set(sessionId, messages.length);
  }, [sessionId, loaded]);

  useEffect(() => {
    const el = listRef.current;
    if (el && atBottom.current) {
      el.scrollTop = el.scrollHeight;
      lastScrollTop.current = el.scrollTop;
      if (loaded && sessionId) lastReadCount.set(sessionId, messages.length);
    } else if (!atBottom.current && newFromIndex === null && messages.length > 0) {
      setNewFromIndex(messages.length - 1);
    }
  }, [messages.length, last?.text.length, last?.windowId && windows[last.windowId]?.version, pendingPermissions.length, state]);

  useEffect(() => {
    const el = listRef.current;
    if (!el) return;
    const pin = () => {
      if (atBottom.current) {
        el.scrollTop = el.scrollHeight;
        lastScrollTop.current = el.scrollTop;
      }
    };
    const obs = new MutationObserver(pin);
    obs.observe(el, { childList: true, subtree: true, characterData: true });
    const ro = new ResizeObserver(pin);
    ro.observe(el);
    return () => {
      obs.disconnect();
      ro.disconnect();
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
            if (e.deltaY < 0 && el.scrollHeight > el.clientHeight + 1) {
              atBottom.current = false;
              setScrolledUp(true);
            }
          }}
          onScroll={(e) => {
            const el = e.currentTarget;
            if (!el.clientHeight) return;
            const dist = el.scrollHeight - el.scrollTop - el.clientHeight;
            const movedUp = el.scrollTop < lastScrollTop.current - 1;
            lastScrollTop.current = el.scrollTop;
            if (movedUp) {
              atBottom.current = false;
              setScrolledUp(true);
            } else if (dist <= 4) {
              atBottom.current = true;
              setScrolledUp(false);
              if (loaded && sessionId) lastReadCount.set(sessionId, messages.length);
            }
          }}
        >
        {loaded && messages.length === 0 && !working && state !== "Starting" && setup}
        {items.map((item, index) => {
          const unreadId = newFromIndex !== null ? messages[newFromIndex]?.id : undefined;
          const showNew = unreadId !== undefined && (
            item.kind !== "activity"
              ? item.message.id === unreadId
              : item.items.some((m) => m.id === unreadId)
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
                tabIds={item.message.windowId ? tabIds : undefined}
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
              atBottom.current = true;
              setScrolledUp(false);
              setNewFromIndex(null);
              listRef.current?.scrollTo({ top: listRef.current.scrollHeight, behavior: "smooth" });
            }}
          >
            {newFromIndex !== null ? "↓ New messages" : "↓ Scroll to bottom"}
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
          setNewFromIndex(null);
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
            setNewFromIndex(null);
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
