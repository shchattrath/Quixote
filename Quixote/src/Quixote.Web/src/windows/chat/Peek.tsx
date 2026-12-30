import { useEffect, useLayoutEffect, useRef, useState, type RefObject } from "react";
import { chatApi } from "../../api";
import { keptChat } from "../../keptChat";
import type { ThreadSummary } from "../../types";
import { Ask, Dots } from "./Ask";
import { plain } from "./plain";

interface PeekProps {
  chat: ThreadSummary;
  boxRef: RefObject<HTMLDivElement>;
  /** Opened from the keyboard: start in the reply box. One that opens by itself never takes the focus. */
  focus: boolean;
  onOpen: () => void;
  onDismiss: () => void;
  onAnswered: () => void;
}

/** Another chat's latest messages, answered or replied to without leaving this one. */
export function Peek({ chat, boxRef, focus, onOpen, onDismiss, onAnswered }: PeekProps) {
  const [kept] = useState(() => keptChat(chat.id)); // the same unsent text as in the chat's own box
  const [reply, showReply] = useState(kept.draft);
  const [answering, setAnswering] = useState(false);
  const [sending, setSending] = useState(false);
  const sendingRef = useRef(false);
  const [note, setNote] = useState("");
  const log = useRef<HTMLDivElement>(null);
  const input = useRef<HTMLTextAreaElement>(null);
  const { pending, tail = [], status } = chat;

  const setReply = (text: string) => {
    kept.draft = text;
    kept.show?.(text);
    showReply(text);
  };
  useEffect(() => {
    if (focus) input.current?.focus({ preventScroll: true });
  }, [focus]);
  useEffect(() => setNote(""), [status]);
  useLayoutEffect(() => {
    log.current!.scrollTop = log.current!.scrollHeight;
  }, [tail, status]);

  const answer = (optionId: string | null) => {
    setAnswering(true);
    setNote("");
    chatApi(chat.id)
      .respondPermission(pending!.requestId, optionId)
      .then(() => {
        input.current?.focus({ preventScroll: true }); // the buttons are about to disappear
        onAnswered();
      })
      .catch((error) => setNote(error instanceof Error ? error.message : String(error)))
      .finally(() => setAnswering(false));
  };
  const send = () => {
    const text = reply.trim();
    if (!text || sendingRef.current) return;
    // A message now would cancel what the chat is doing.
    if (pending) return setNote("Answer the request first. Your reply is kept.");
    if (status !== "idle") return setNote("Still working. Your reply is kept.");
    sendingRef.current = true;
    setSending(true);
    setNote("");
    setReply("");
    const failed = (message: string) => {
      setNote(message);
      setReply(kept.draft ? `${text}\n${kept.draft}` : text);
    };
    const options =
      kept.providerId || kept.cwd
        ? { ...(kept.providerId ? { providerId: kept.providerId } : {}), ...(kept.cwd ? { cwd: kept.cwd } : {}) }
        : undefined;
    chatApi(chat.id)
      .prompt(text, options)
      .then((result) => result.error && failed(result.error))
      .catch((error) => failed(error instanceof Error ? error.message : String(error)))
      .finally(() => {
        sendingRef.current = false;
        setSending(false);
      });
  };

  return (
    <div className="cw-peek" ref={boxRef} role="dialog" aria-label={`Preview of ${chat.title}`} data-testid="chat-peek">
      <div className="cw-card">
        <div className="cw-head">
          <b>{chat.title}</b>
          <span>
            <button type="button" onClick={onOpen}>Open ⤢</button>
            <button type="button" className="cw-x" aria-label="Dismiss preview" onClick={onDismiss}>×</button>
          </span>
        </div>
        <div className="cw-log" ref={log}>
          {tail.map((line) => (
            <div key={line.id} className={line.role === "user" ? "is-me" : undefined}>{plain(line.text)}</div>
          ))}
          {status === "working" && <Dots />}
        </div>
        <div>{pending && <Ask permission={pending} disabled={answering} onPick={answer} />}</div>
        {note && <p className="cw-note is-error" role="status">{note}</p>}
        <form
          className="cw-say"
          onSubmit={(e) => {
            e.preventDefault();
            send();
          }}
        >
          <textarea
            ref={input}
            rows={1}
            aria-label={`Reply to ${chat.title}`}
            placeholder="Reply without opening…"
            value={reply}
            onChange={(e) => setReply(e.target.value)}
            onKeyDown={(e) => {
              if (e.key !== "Enter" || e.shiftKey || e.nativeEvent.isComposing) return;
              e.preventDefault();
              send();
            }}
          />
          <button aria-label="Send reply" disabled={sending}>↑</button>
        </form>
      </div>
      <i className="cw-tail" />
    </div>
  );
}
