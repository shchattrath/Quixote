// Single live DOM instance pool for windows moving between inline chat and docked panes.
// Each active window renders once via React portal into an imperatively owned host <div>,
// which moves between <WindowSlot> containers using moveBefore, which keeps the iframe alive. Browsers without it reload the iframe on each move.
import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type ReactNode,
} from "react";
import { createPortal } from "react-dom";
import type { ChatWindow } from "./types";
import { isWindowAgentBusy } from "./WindowAgentPanel";

/** `float` is as tall as its content, like `inline`, but its card draws the buttons. */
export type WindowSlotMode = "inline" | "float" | "docked" | "fullscreen";

export interface PoolSlotProps {
  mode: WindowSlotMode;
  onEscape?: () => void;
}

/** What the pool hands to a window's renderer. */
export interface PoolBodyProps extends PoolSlotProps {
  reloadSeq: number;
}

interface PoolEntry {
  id: string;
  host: HTMLDivElement;
  mode: WindowSlotMode;
  reloadSeq: number;
  onEscape?: () => void;
}

interface WindowPoolContextValue {
  claim: (id: string, target: HTMLElement, props: PoolSlotProps) => void;
  release: (id: string, target: HTMLElement) => void;
  updateProps: (id: string, props: PoolSlotProps) => void;
  reload: (id: string) => void;
  evict: (id: string) => void;
}

const MAX_HIDDEN = 12; // pages kept running out of sight; the one hidden longest goes first

const WindowPoolContext = createContext<WindowPoolContextValue | null>(null);

function moveNodeInto(target: HTMLElement, node: HTMLElement) {
  if (node.parentNode === target) return;
  const targetWithMove = target as HTMLElement & { moveBefore?: (n: Node, before: Node | null) => void };
  if (typeof targetWithMove.moveBefore === "function" && node.ownerDocument === target.ownerDocument) {
    try {
      targetWithMove.moveBefore(node, null);
      return;
    } catch {
      // appendChild below still shows the window, but reloads its iframe; useKeptInput then restores typed text.
    }
  }
  target.appendChild(node);
}

export function WindowPoolProvider({
  windows,
  renderWindowBody,
  children,
}: {
  windows: Record<string, ChatWindow>;
  renderWindowBody: (win: ChatWindow, props: PoolBodyProps) => ReactNode;
  children: ReactNode;
}) {
  const parkingRef = useRef<HTMLDivElement>(null);
  const entriesRef = useRef<Map<string, PoolEntry>>(new Map());
  const ownersRef = useRef<Map<string, HTMLElement>>(new Map());
  const [entries, setEntries] = useState<PoolEntry[]>([]);

  const syncEntries = useCallback(() => {
    setEntries(Array.from(entriesRef.current.values()));
  }, []);

  const ensureEntry = useCallback(
    (id: string, props: PoolSlotProps): PoolEntry => {
      const existing = entriesRef.current.get(id);
      if (existing) {
        existing.mode = props.mode;
        existing.onEscape = props.onEscape;
        return existing;
      }
      const host = document.createElement("div");
      host.className = "qx-window-pool-host";
      host.dataset.windowPoolId = id;
      host.dataset.testid = `window-live:${id}`;
      if (parkingRef.current) parkingRef.current.appendChild(host);
      const created: PoolEntry = {
        id,
        host,
        mode: props.mode,
        reloadSeq: 0,
        onEscape: props.onEscape,
      };
      entriesRef.current.set(id, created);
      syncEntries();
      return created;
    },
    [syncEntries],
  );

  const claim = useCallback(
    (id: string, target: HTMLElement, props: PoolSlotProps) => {
      const entry = ensureEntry(id, props);
      ownersRef.current.set(id, target);
      moveNodeInto(target, entry.host);
      syncEntries();
    },
    [ensureEntry, syncEntries],
  );

  const release = useCallback((id: string, target: HTMLElement) => {
    if (ownersRef.current.get(id) !== target) return;
    ownersRef.current.delete(id);
    const entry = entriesRef.current.get(id);
    if (entry && parkingRef.current) {
      moveNodeInto(parkingRef.current, entry.host);
      // Back of the line, so the map lists hidden windows from the longest hidden to the latest.
      entriesRef.current.delete(id);
      entriesRef.current.set(id, entry);
      syncEntries();
    }
  }, [syncEntries]);

  const updateProps = useCallback(
    (id: string, props: PoolSlotProps) => {
      const entry = entriesRef.current.get(id);
      if (!entry) return;
      const changed =
        entry.mode !== props.mode ||
        entry.onEscape !== props.onEscape;
      if (!changed) return;
      entry.mode = props.mode;
      entry.onEscape = props.onEscape;
      syncEntries();
    },
    [syncEntries],
  );

  // Counted here, not in the slots: a slot starts from zero each time the window moves.
  const reload = useCallback(
    (id: string) => {
      const entry = entriesRef.current.get(id);
      if (!entry) return;
      entry.reloadSeq += 1;
      syncEntries();
    },
    [syncEntries],
  );

  const evict = useCallback(
    (id: string) => {
      const entry = entriesRef.current.get(id);
      if (!entry) return;
      entry.host.remove();
      entriesRef.current.delete(id);
      ownersRef.current.delete(id);
      syncEntries();
    },
    [syncEntries],
  );

  // Evict closed windows so historical iframes don't accumulate in memory. A window that is only missing for a
  // moment (the stream reconnects) keeps its place: its slot is still on screen and would stay blank.
  useEffect(() => {
    for (const id of [...entriesRef.current.keys()]) {
      const win = windows[id];
      if (win ? win.status === "closed" : !ownersRef.current.has(id)) evict(id);
    }
  }, [windows, evict]);

  // After a move, not during it: a window changing places is let go for a moment.
  useEffect(() => {
    const hidden = [...entriesRef.current.keys()].filter((id) => !ownersRef.current.has(id) && !isWindowAgentBusy(id));
    hidden.slice(0, Math.max(0, hidden.length - MAX_HIDDEN)).forEach(evict);
  }, [entries, evict]);

  const value = useMemo(() => ({ claim, release, updateProps, reload, evict }), [claim, release, updateProps, reload, evict]);

  return (
    <WindowPoolContext.Provider value={value}>
      {children}
      <div ref={parkingRef} className="qx-window-pool-parking" aria-hidden="true" style={{ display: "none" }} />
      {entries.map((entry) => {
        const win = windows[entry.id];
        if (!win || win.status === "closed") return null;
        return createPortal(
          renderWindowBody(win, {
            mode: entry.mode,
            reloadSeq: entry.reloadSeq,
            onEscape: entry.onEscape,
          }),
          entry.host,
          entry.id,
        );
      })}
    </WindowPoolContext.Provider>
  );
}

export function WindowSlot({
  windowId,
  mode,
  reloadSeq = 0,
  onEscape,
  className,
  fallback,
}: {
  windowId: string;
  mode: WindowSlotMode;
  /** Raise it to load the window again. */
  reloadSeq?: number;
  onEscape?: () => void;
  className?: string;
  /** Rendered directly when outside the pool (e.g. popped-out OS window or standalone test). */
  fallback: ReactNode;
}) {
  const pool = useContext(WindowPoolContext);
  const slotRef = useRef<HTMLDivElement>(null);
  const [isPopoutDoc, setIsPopoutDoc] = useState(false);

  useLayoutEffect(() => {
    const el = slotRef.current;
    if (!pool || !el) return;
    if (el.ownerDocument !== document) {
      setIsPopoutDoc(true);
      pool.evict(windowId); // the pop-out runs its own copy, so do not leave a second one running here
      return;
    }
    setIsPopoutDoc(false);
    pool.claim(windowId, el, { mode, onEscape });
    return () => {
      pool.release(windowId, el);
    };
  }, [pool, windowId]);

  useEffect(() => {
    const el = slotRef.current;
    if (!pool || !el || el.ownerDocument !== document) return;
    pool.updateProps(windowId, { mode, onEscape });
  }, [pool, windowId, mode, onEscape]);

  const seenReload = useRef(reloadSeq);
  useEffect(() => {
    if (seenReload.current === reloadSeq) return;
    seenReload.current = reloadSeq;
    pool?.reload(windowId);
  }, [pool, windowId, reloadSeq]);

  if (!pool || isPopoutDoc) {
    return <div ref={slotRef} className={className}>{fallback}</div>;
  }
  return <div ref={slotRef} className={className} />;
}
