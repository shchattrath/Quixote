// What a window's author may set, and the few live facts about it that Quixote draws itself.
import { useMemo, useSyncExternalStore } from "react";
import type { ChatWindow } from "./types";

export interface WindowSketch {
  label: string;
  /** Bar heights in percent. */
  shape: number[];
}

export interface WindowOptions {
  /** `centered`: a small card as tall as its content. `fill`: the page gets all the room. */
  layout: "centered" | "fill";
  /** Width while it floats. */
  width: number;
  sketches: WindowSketch[];
}

const OPTIONS_BLOCK = /<script\b[^>]*\bdata-quixote-options\b[^>]*>([\s\S]*?)<\/script>/i;
const clamp = (n: number, low: number, high: number) => Math.max(low, Math.min(high, n));

/** Every field is checked and limited here, so a wrong value falls back instead of breaking the window. */
export function readWindowOptions(payload: Record<string, unknown> | undefined): WindowOptions {
  let raw: Record<string, unknown> = {};
  const block = typeof payload?.html === "string" ? OPTIONS_BLOCK.exec(payload.html)?.[1] : undefined;
  if (block) {
    try {
      const parsed = JSON.parse(block);
      if (parsed && typeof parsed === "object") raw = parsed;
    } catch {
      // Not valid JSON: the defaults still give a working window.
    }
  }
  const sketches = (Array.isArray(raw.sketches) ? raw.sketches : [])
    .filter((s): s is WindowSketch => typeof s?.label === "string" && Array.isArray(s.shape))
    .slice(0, 6)
    .map((s) => ({
      label: s.label.slice(0, 24),
      shape: s.shape.filter((n) => Number.isFinite(n)).slice(0, 8).map((n) => clamp(n, 4, 100)),
    }));
  return {
    layout: raw.layout === "centered" ? "centered" : "fill",
    width: typeof raw.width === "number" && Number.isFinite(raw.width) ? clamp(Math.round(raw.width), 220, 720) : raw.layout === "centered" ? 380 : 440,
    sketches: sketches.length > 1 ? sketches : [],
  };
}

export function useWindowOptions(win: Pick<ChatWindow, "payload"> | undefined): WindowOptions {
  const html = win?.payload?.html;
  return useMemo(() => readWindowOptions({ html }), [html]);
}

// Shared by every place that shows the window: its card, its floating copy and its docked pane.
interface LiveFacts {
  status: string;
  sketch: string;
  folded: boolean;
  /** The user folded or opened it, so the page may no longer decide. */
  userFolded: boolean;
  /** The last script error the page reported. */
  error?: { message: string; stack?: string };
  /** The last internet answer, and the page version it was given for. */
  internet?: { page: string; approved: boolean };
}
const NOTHING: LiveFacts = { status: "", sketch: "", folded: false, userFolded: false };
const facts = new Map<string, LiveFacts>();
const listeners = new Set<() => void>();
const sketchKey = (id: string) => `quixote.sketch:${id}`;

function read(id: string): LiveFacts {
  let known = facts.get(id);
  if (!known) {
    let sketch = "";
    try {
      sketch = window.sessionStorage.getItem(sketchKey(id)) ?? "";
    } catch {
      // Without storage the sketches are simply offered again.
    }
    known = sketch ? { ...NOTHING, sketch } : NOTHING;
    facts.set(id, known);
  }
  return known;
}

function change(id: string, next: Partial<LiveFacts>) {
  facts.set(id, { ...read(id), ...next });
  listeners.forEach((fn) => fn());
}

/** Plain text from the page, cut short: it sits beside Quixote's own title. */
export function setWindowStatusText(id: string, text: unknown) {
  if (typeof text !== "string") return;
  const status = text.replace(/\s+/g, " ").trim().slice(0, 40);
  if (status !== read(id).status) change(id, { status });
}

export function setWindowFolded(id: string, folded: boolean, by: "user" | "page" = "user") {
  const now = read(id);
  if (by === "page" && now.userFolded) return;
  change(id, { folded, userFolded: now.userFolded || by === "user" });
}

export function setWindowInternet(id: string, internet: LiveFacts["internet"]) {
  change(id, { internet });
}

function storeSketch(id: string, sketch: string) {
  try {
    if (sketch) window.sessionStorage.setItem(sketchKey(id), sketch);
    else window.sessionStorage.removeItem(sketchKey(id));
  } catch {
    // Kept in memory only.
  }
}

export function pickSketch(id: string, sketch: string) {
  storeSketch(id, sketch);
  change(id, { sketch });
}

export function setWindowError(id: string, error: LiveFacts["error"]) {
  const known = read(id).error;
  if (error?.message !== known?.message || error?.stack !== known?.stack) change(id, { error });
}

/** Its id may be used again, by a window that has nothing to do with this one. */
export function forgetWindowFacts(id: string) {
  storeSketch(id, "");
  facts.delete(id); // told to nobody: a view that is still closing would take the empty sketch for a question
}

/** A new page starts clean; only what the user chose stays. */
export function resetPageFacts(id: string) {
  const { folded, userFolded } = read(id);
  change(id, { status: "", folded: folded && userFolded, internet: undefined, error: undefined });
}

/** What a page may ask for by itself, wherever it runs. */
export function hearPage(id: string, msg: Record<string, unknown>) {
  if (msg.type === "qx:status") setWindowStatusText(id, msg.text);
  else if (msg.type === "qx:sketches") pickSketch(id, "");
  else if (msg.type === "qx:error" && typeof msg.message === "string") setWindowError(id, { message: msg.message, stack: typeof msg.stack === "string" ? msg.stack : undefined });
  else if (msg.type === "qx:fold") setWindowFolded(id, true, "page");
}

/** The window's data, with the shape the user picked. */
export function useWindowData(win: Pick<ChatWindow, "id" | "payload">): unknown {
  const own = win.payload?.data;
  const { sketches } = useWindowOptions(win);
  const { sketch } = useWindowFacts(win.id);
  return useMemo(() => {
    if (!sketch || !sketches.length) return own;
    if (Array.isArray(own)) return Object.assign([...own], { sketch }); // still a list to the page
    return own === undefined || own === null || typeof own === "object" ? { ...own, sketch } : own;
  }, [own, sketch, sketches]);
}

export function useWindowFacts(id: string): LiveFacts {
  return useSyncExternalStore(
    (fn) => {
      listeners.add(fn);
      return () => listeners.delete(fn);
    },
    () => read(id),
  );
}
