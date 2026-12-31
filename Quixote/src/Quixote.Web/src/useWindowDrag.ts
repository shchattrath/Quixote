// One way to hold a window, whether it is a card in the chat, floating, docked or a tab.
import { useCallback, useEffect, useRef, useState, type PointerEvent, type RefObject } from "react";
import { findZone, keepInside, type Box, type Pane, type Point, type Zone } from "./windowDrag";

const START = 4; // px before a press becomes a drag
const LEAVE = 60; // px from the chat before "back to chat" is offered
const MARGIN = 20; // a sloppy drag just past the edge is not a request for a new window

export interface HeldWindow {
  card: HTMLElement;
  box: Box;
  /** Read on every move: a pane can close or change size while something is held. */
  panes: () => Pane[];
  fromChat: boolean;
  spot: () => Box | null;
  land: (at: Box, zone: Zone | null) => void;
  leaveApp: (screenX: number, screenY: number) => void;
  cancel: () => void;
}

/** A drag that began inside a page is still that page's pointer, so there may be nothing to capture. */
function hold(el: HTMLElement, pointerId: number) {
  try {
    el.setPointerCapture(pointerId);
  } catch {
    // The page keeps reporting the movement.
  }
}

const isOutsideApp = ({ screenX: x, screenY: y }: globalThis.PointerEvent) =>
  x < window.screenX - MARGIN || y < window.screenY - MARGIN || x > window.screenX + window.outerWidth + MARGIN || y > window.screenY + window.outerHeight + MARGIN;

export function useWindowDrag(options: {
  host: RefObject<HTMLDivElement | null>;
  size: { width: number; height: number };
  pickUp: (id: string, source: HTMLElement, pointer: Point) => HeldWindow | null;
}) {
  const latest = useRef(options);
  latest.current = options;
  const [zone, setZone] = useState<Zone | null>(null);
  const shield = useRef<HTMLDivElement>(null);
  const busy = useRef(false);
  const letGo = useRef<(() => void) | null>(null);
  useEffect(() => () => letGo.current?.(), []);

  const grab = useCallback((id: string, event: PointerEvent<HTMLElement>, onTap?: () => void, from?: HTMLElement) => {
    if (event.button !== 0 || !event.isPrimary || busy.current) return;
    busy.current = true;
    const source = from ?? event.currentTarget;
    const { pointerId } = event;
    const start = { x: event.clientX, y: event.clientY };
    const cover = shield.current;
    const origin = latest.current.host.current!.getBoundingClientRect();
    const local = (e: { clientX: number; clientY: number }): Point => ({ x: e.clientX - origin.left, y: e.clientY - origin.top });
    let held: HeldWindow | null = null;
    let offset: Point = { x: 0, y: 0 };
    let leftChat = false;
    let over: Zone | null = null;
    // A press that began inside a page has no pointer of its own here, and that page can vanish mid-drag.
    const mine = (e: globalThis.PointerEvent) => e.pointerId === pointerId || (!event.isTrusted && e.isTrusted && e.isPrimary);
    // Held from the first moment, so a fast flick over a page inside a window is not lost to that page.
    hold(source, pointerId);

    const move = (e: globalThis.PointerEvent) => {
      if (!mine(e)) return;
      if (e.isTrusted && e.buttons === 0) return abort(); // let go where nobody could tell us, or never pressed at all
      if (held && !held.card.isConnected) return abort(); // closed while it was held
      if (!held) {
        if (Math.hypot(e.clientX - start.x, e.clientY - start.y) < START) return;
        const at = local({ clientX: start.x, clientY: start.y });
        held = latest.current.pickUp(id, source, at);
        if (!held) return abort(); // closed since it was pressed
        offset = { x: at.x - held.box.left, y: at.y - held.box.top };
        leftChat = !held.fromChat;
        shield.current!.style.display = "block"; // covers every page, whose own mouse handling would steal the drag
        hold(shield.current!, pointerId);
      }
      const { size } = latest.current;
      const p = local(e);
      // Read again each time: a page can grow while it is held.
      const box = keepInside({ ...held.box, height: held.card.offsetHeight, left: p.x - offset.x, top: p.y - offset.y }, size.width, size.height);
      held.box = box;
      held.card.style.left = `${box.left}px`;
      held.card.style.top = `${box.top}px`;
      const spot = held.spot();
      leftChat ||= !spot || Math.hypot(box.left - spot.left, box.top - spot.top) > LEAVE;
      const next = isOutsideApp(e) ? null : findZone(box, p, size, held.panes(), leftChat ? spot : null);
      if (JSON.stringify(next) === JSON.stringify(over)) return;
      over = next;
      setZone(next);
      const landing = latest.current.host.current!.querySelector<HTMLElement>(".window-landing")!;
      if (next) for (const key of ["left", "top", "width", "height"] as const) landing.style[key] = `${next.box[key]}px`;
    };
    const finish = () => {
      busy.current = false;
      letGo.current = null;
      window.removeEventListener("blur", left);
      cover?.removeEventListener("lostpointercapture", abort);
      window.removeEventListener("pointermove", move);
      window.removeEventListener("pointerup", up);
      window.removeEventListener("pointercancel", cancel);
      window.removeEventListener("keydown", key, true);
      if (shield.current) shield.current.style.display = "";
      setZone(null);
    };
    const drop = (e: globalThis.PointerEvent) => {
      finish();
      if (!held) return;
      if (isOutsideApp(e)) held.leaveApp(e.screenX, e.screenY);
      else if (!leftChat) held.cancel(); // hardly moved: it stays in the chat
      else held.land(held.box, over);
    };
    const up = (e: globalThis.PointerEvent) => {
      if (!mine(e)) return;
      drop(e);
      if (!held) onTap?.();
    };
    const abort = () => {
      finish();
      held?.cancel();
    };
    const cancel = (e: globalThis.PointerEvent) => {
      if (mine(e)) abort();
    };
    // Focus going to a page inside Quixote is a blur too; only leaving Quixote ends the drag.
    const left = () => {
      if (!document.hasFocus()) abort();
    };
    const key = (e: KeyboardEvent) => {
      if (e.key !== "Escape" || !held) return;
      e.preventDefault();
      e.stopPropagation();
      abort();
    };
    letGo.current = finish;
    window.addEventListener("blur", left);
    cover?.addEventListener("lostpointercapture", abort); // a release comes first, so this is the system taking it
    window.addEventListener("pointermove", move);
    window.addEventListener("pointerup", up);
    window.addEventListener("pointercancel", cancel);
    window.addEventListener("keydown", key, true);
    // Keys go to the page that has focus; Escape has to reach Quixote.
    if (document.activeElement instanceof HTMLIFrameElement) document.activeElement.blur();
  }, []);

  return { grab, zone, shield };
}
