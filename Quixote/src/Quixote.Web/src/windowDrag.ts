// Where a held window may land. Plain geometry, all relative to the dock host.
export interface Box {
  left: number;
  top: number;
  width: number;
  height: number;
}
export interface Point {
  x: number;
  y: number;
}
export interface Pane {
  id: string;
  box: Box;
  isChat: boolean;
  /** It holds only the window being dragged, so it is about to be free. */
  isOwn: boolean;
  tabs: number;
}
export type Side = "left" | "right" | "top" | "bottom";
export type Zone =
  | { kind: "chat"; box: Box }
  | { kind: "root"; side: Side; box: Box }
  | { kind: "split"; pane: string; side: Side; box: Box }
  | { kind: "join"; pane: string; box: Box };

export const EDGE = 12; // clear space around every card
const NEAR = 42; // how close the pointer comes to an edge to count as "dock here"
const SNAP = 44; // how close to its place in the chat counts as "back"
export const DOCK_WIDTH = 0.42;
export const DOCK_HEIGHT = 0.44;
const TITLE = 48;

export const glideEase = (t: number) => 1 - (1 - t) ** 5; // the same curve as cubic-bezier(.22,1,.36,1)
export const GLIDE = { duration: 450, easing: "cubic-bezier(.22,1,.36,1)" };
export const wantsStillness = () => window.matchMedia("(prefers-reduced-motion: reduce)").matches;

export function boxOf(el: Element, host: Element): Box {
  const a = el.getBoundingClientRect();
  const b = host.getBoundingClientRect();
  return { left: a.left - b.left, top: a.top - b.top, width: a.width, height: a.height };
}

export function keepInside(box: Box, width: number, height: number): Box {
  return {
    ...box,
    left: Math.max(EDGE, Math.min(width - box.width - EDGE, box.left)),
    top: Math.max(EDGE, Math.min(height - box.height - EDGE, box.top)),
  };
}

const holds = (b: Box, p: Point) => p.x >= b.left && p.x <= b.left + b.width && p.y >= b.top && p.y <= b.top + b.height;

/** The side the pointer is at. The card's own edges do not count: a big card is always near some side. */
function sideAt(p: Point, area: Box): Side | null {
  if (p.x > area.left + area.width - NEAR) return "right";
  if (p.x < area.left + NEAR) return "left";
  if (p.y < area.top + NEAR) return "top";
  if (p.y > area.top + area.height - NEAR) return "bottom";
  return null;
}

function sideBox(area: Box, side: Side, w: number, h: number): Box {
  const across = side === "left" || side === "right";
  const width = across ? area.width * w : area.width - EDGE * 2;
  const height = across ? area.height - EDGE * 2 : area.height * h;
  return {
    left: side === "right" ? area.left + area.width - width - EDGE : area.left + EDGE,
    top: side === "bottom" ? area.top + area.height - height - EDGE : area.top + EDGE,
    width,
    height,
  };
}

export function findZone(card: Box, pointer: Point, size: { width: number; height: number }, panes: Pane[], spot: Box | null): Zone | null {
  if (spot && Math.abs(card.left - spot.left) < SNAP && Math.abs(card.top - spot.top) < SNAP)
    return { kind: "chat", box: { ...spot, height: 140 } };

  const p = { x: Math.max(1, Math.min(size.width - 1, pointer.x)), y: Math.max(1, Math.min(size.height - 1, pointer.y)) };
  const others = panes.filter((pane) => !pane.isOwn);
  const pane = others.find((candidate) => holds(candidate.box, p));
  if (!pane || others.length === 1) {
    const all = { left: 0, top: 0, ...size };
    if (pane && pane.tabs > 1 && p.y < TITLE) return { kind: "join", pane: pane.id, box: sideBox(all, "left", 1 - (EDGE * 2) / size.width, 1) };
    const side = sideAt(p, all);
    return side && { kind: "root", side, box: sideBox(all, side, DOCK_WIDTH, DOCK_HEIGHT) };
  }

  const { box } = pane;
  const half = (side: Side): Zone => ({ kind: "split", pane: pane.id, side, box: sideBox(box, side, 0.5 - EDGE / box.width, 0.5 - EDGE / box.height) });
  if (p.y < box.top + TITLE && (pane.tabs > 1 || !pane.isChat))
    return { kind: "join", pane: pane.id, box: { left: box.left + EDGE, top: box.top + EDGE, width: box.width - EDGE * 2, height: box.height - EDGE * 2 } };
  if (pane.isChat) {
    const side = sideAt(p, box);
    return side && half(side);
  }
  // Over another window: its nearest edge, unless you are over the middle.
  const x = (p.x - box.left) / box.width;
  const y = (p.y - box.top) / box.height;
  const [distance, side] = ([[x, "left"], [1 - x, "right"], [y, "top"], [1 - y, "bottom"]] as [number, Side][]).sort((a, b) => a[0] - b[0])[0];
  return distance < 0.3 ? half(side) : null;
}
