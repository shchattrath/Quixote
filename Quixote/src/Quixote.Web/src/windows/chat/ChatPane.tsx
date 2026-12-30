import { memo, useEffect, useMemo, useRef, type ReactNode, type RefObject } from "react";
import { MessageItem } from "../../ChatParts";
import { FollowUpQueue } from "../../FollowUpQueue";
import { groupTranscriptItems } from "../../sessionState";
import type { ChatWindow, SessionSnapshot } from "../../types";
import type { useFollowUpQueue } from "../../useFollowUpQueue";
import { Ask, Dots } from "./Ask";
import { Steps } from "./Steps";

// A long chat must not be drawn again for every word that streams in.
const Message = memo(MessageItem);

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
  const programmaticScroll = useRef(false);
  const readingAt = useRef(0);
  const rafRef = useRef(0);
  const { messages, pendingPermissions, state } = session;
  const last = messages[messages.length - 1];

  useEffect(() => {
    const el = listRef.current;
    if (!el || !atBottom.current) return;
    if (window.matchMedia("(prefers-reduced-motion: reduce)").matches) {
      el.scrollTop = el.scrollHeight;
      return;
    }
    const step = () => {
      if (!atBottom.current) return;
      const target = el.scrollHeight - el.clientHeight;
      const diff = target - el.scrollTop;
      programmaticScroll.current = true;
      if (diff <= 1) {
        el.scrollTop = target;
        requestAnimationFrame(() => { programmaticScroll.current = false; });
        return;
      }
      el.scrollTop += diff * 0.28;
      rafRef.current = requestAnimationFrame(step);
    };
    rafRef.current = requestAnimationFrame(step);
    return () => {
      cancelAnimationFrame(rafRef.current);
      programmaticScroll.current = false;
    };
  }, [messages.length, last?.text.length, last?.windowId && windows[last.windowId]?.version, pendingPermissions.length, state]);

  // A new width wraps the text again, and a hidden tab loses its place.
  useEffect(() => {
    const el = listRef.current!;
    let hidden = false;
    const observer = new ResizeObserver(() => {
      if (el.clientHeight && atBottom.current) el.scrollTop = el.scrollHeight;
      else if (hidden && el.clientHeight) el.scrollTop = readingAt.current;
      hidden = !el.clientHeight;
    });
    observer.observe(el);
    return () => observer.disconnect();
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
      <div
        className={`cw-thread${opening.current === messages.length ? " is-enter" : ""}`}
        data-testid="message-list"
        ref={listRef}
        onWheel={(e) => {
          if (e.deltaY < 0) {
            atBottom.current = false;
            cancelAnimationFrame(rafRef.current);
            programmaticScroll.current = false;
          }
        }}
        onScroll={(e) => {
          const el = e.currentTarget;
          if (!el.clientHeight) return; // hidden behind a tab: its numbers mean nothing
          const prev = readingAt.current;
          readingAt.current = el.scrollTop;
          if (!programmaticScroll.current) {
            if (el.scrollTop < prev) {
              atBottom.current = false;
              cancelAnimationFrame(rafRef.current);
            } else if (el.scrollHeight - el.scrollTop - el.clientHeight <= 4) {
              atBottom.current = true;
            }
          }
        }}
      >
        {loaded && messages.length === 0 && !working && state !== "Starting" && setup}
        {items.map((item, index) => {
          if (item.kind !== "activity")
            return (
              <Message
                key={item.message.id}
                message={item.message}
                windows={item.message.windowId ? windows : undefined}
                theme={theme}
                isSystemNote={item.isSystemNote}
                onOpenAsTab={onOpenAsTab}
                tabIds={item.message.windowId ? tabIds : undefined}
                onShowTab={onShowTab}
              />
            );
          const next = items[index + 1];
          return (
            <Steps
              key={`steps:${cards++}`}
              id={item.id}
              items={item.items}
              live={turnActive && index === lastSteps && index > lastUser}
              endedAt={next?.kind === "message" ? next.message.timestamp : undefined}
              waiting={state === "WaitingPermission" && pendingPermissions.length > 0 && index === lastSteps && index > lastUser}
            />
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
