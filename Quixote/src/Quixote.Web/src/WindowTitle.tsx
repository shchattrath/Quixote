// The one title line every window has, wherever it sits: name on the left, status and buttons on the right.
import { useRef, type PointerEvent, type ReactNode } from "react";
import type { ChatWindow } from "./types";
import { useWindowFacts } from "./windowOptions";

/** Starts a drag. A press that never moves calls `onTap` instead. */
export type GrabWindow = (id: string, event: PointerEvent<HTMLElement>, onTap?: () => void, source?: HTMLElement) => void;

const CONTROLS = "button, a, input, select, textarea, label, iframe, .window-approval-bubble, .agent-panel, .chat-window-source, .chat-window-body > :not(.chat-window-slot)";
export const isControl = (target: EventTarget) => (target as HTMLElement).closest(CONTROLS) !== null;

/** Out of reach of keyboard and pointer. React 18 does not know the attribute yet. */
export const inertWhen = (on: boolean) => (on ? ({ inert: "" } as object) : {});

export function WindowStatus({ id, status }: { id: string; status?: ChatWindow["status"] | "generating" | "open" }) {
  const { status: said } = useWindowFacts(id);
  const writing = status === "streaming" || status === "generating";
  // "ready" is news only to someone who saw it being written.
  const seenWriting = useRef(false);
  if (writing) seenWriting.current = true;
  const quiet = !said && !writing && status !== "error" && status !== "closed" && !seenWriting.current;
  return (
    <small className={`window-status is-${status}${quiet ? " is-quiet" : ""}`} data-testid={`window-status:${id}`} aria-live="polite">
      {(status !== "error" && status !== "closed" && said) || (writing ? "writing…" : status === "open" ? "ready" : status)}
    </small>
  );
}

const SHORT = 6; // letters: a name this short sits after "↩ Chat", as in the mock, and never has to give way
export function WindowTitle({ id, title, draggable, tools, children }: { id: string; title: string; draggable: boolean; tools?: ReactNode; children?: ReactNode }) {
  return (
    <header className={`window-title${draggable ? " is-draggable" : ""}${title.length <= SHORT ? " is-short" : ""}`} data-testid={`window-drag-handle:${id}`}>
      <span className="window-name">
        {draggable && <span className="window-grip" aria-hidden="true">⠿</span>}
        <strong className="chat-window-title">{title}</strong>
      </span>
      {tools && <span className="title-tools">{tools}</span>}
      {children}
    </header>
  );
}
