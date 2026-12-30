import { useEffect, useState } from "react";
import type { ConnectionState, SessionSnapshot } from "./types";

export interface QueuedFollowUp {
  id: string;
  text: string;
  /** The session it was typed in. It is never sent to any other. */
  sessionId: string | null;
}

/** Marks a message typed while a send is still starting its session, whose id is not known yet. */
export const PENDING_SESSION = "pending";

/** The queue itself. Held outside the view when it has to survive the view being closed and reopened. */
export interface QueueStore {
  items: QueuedFollowUp[];
  paused: string | null;
  sending: boolean;
  expectedCancels: number;
  pauseCount: number;
  /** Redraws the view showing it now, which may not be the one that started a send. */
  render?: () => void;
}
export const newQueueStore = (): QueueStore => ({ items: [], paused: null, sending: false, expectedCancels: 0, pauseCount: 0 });

interface Options {
  session: SessionSnapshot;
  disconnected: boolean;
  /** A send is starting a new session and its id has not been read back. */
  starting: boolean;
  /** Reads the host's current session; state events do not carry the session id. */
  readSession: () => Promise<SessionSnapshot>;
  send: (text: string, onFail: () => void, interrupt: boolean) => void;
  /** Where the queue survives its view being closed and reopened. */
  saved?: QueueStore;
}

export const isTurnActive = (state: ConnectionState) =>
  state === "Working" || state === "Stalled" || state === "WaitingPermission";

/** Holds follow-ups on the client and hands them to the host one finished turn at a time. */
export function useFollowUpQueue({ session, disconnected, starting, readSession, send, saved }: Options) {
  const [own] = useState(newQueueStore);
  const store = saved ?? own;
  const [, setVersion] = useState(0);
  const { items, paused } = store;
  // Set only by a clean turn end: the host reports Ready before it reports the outcome.
  const [released, setReleased] = useState(false);
  const redraw = () => setVersion((version) => version + 1);
  useEffect(() => {
    store.render = redraw;
    redraw(); // anything that changed between drawing and subscribing
  }, [store]);

  const update = (next: QueuedFollowUp[]) => {
    store.items = next;
    if (next.length === 0) store.paused = null;
    store.render?.();
  };
  const updatePaused = (reason: string | null) => {
    store.paused = reason;
    store.render?.();
  };
  const pause = (reason: string) => {
    store.pauseCount += 1;
    if (store.items.length > 0) updatePaused(reason);
  };
  const remove = (id: string) => update(store.items.filter((item) => item.id !== id));

  const dispatch = async (id: string, interrupt: boolean) => {
    if (store.sending) return;
    store.sending = true;
    const pausesBefore = store.pauseCount;
    try {
      const current = await readSession();
      const item = store.items.find((entry) => entry.id === id);
      // A cancel or stop made while we were reading wins.
      if (!item || item.sessionId !== current.sessionId || pausesBefore !== store.pauseCount) return;
      const active = isTurnActive(current.state);
      const idle = current.state === "Ready" && current.pendingPermissions.length === 0;
      // An explicit click may interrupt a running turn, but never a permission prompt.
      if (interrupt ? !idle && (!active || current.state === "WaitingPermission") : !idle || store.paused) {
        setReleased(false);
        return;
      }
      if (active) store.expectedCancels += 1;
      setReleased(false);
      remove(id);
      send(
        item.text,
        () => {
          update([item, ...store.items]);
          updatePaused("send failed, check it did not already arrive");
        },
        interrupt && active,
      );
    } catch {
      pause("connection lost");
    } finally {
      store.sending = false;
    }
  };

  const next = items.find((item) => item.sessionId === session.sessionId || item.sessionId === PENDING_SESSION);

  useEffect(() => {
    if (starting || !session.sessionId || !store.items.some((item) => item.sessionId === PENDING_SESSION)) return;
    update(
      store.items.map((item) =>
        item.sessionId === PENDING_SESSION ? { ...item, sessionId: session.sessionId } : item,
      ),
    );
  }, [starting, session.sessionId, items]);

  useEffect(() => {
    if (isTurnActive(session.state)) setReleased(false);
    else if (session.state !== "Ready" && !(starting && session.state === "Starting") && !store.paused) pause("session stopped");
  }, [session.state]);

  useEffect(() => {
    if (disconnected) pause("connection lost");
  }, [disconnected]);

  useEffect(() => {
    if (next && next.sessionId !== PENDING_SESSION && released && !paused && !disconnected && session.state === "Ready") {
      void dispatch(next.id, false);
    }
  }, [next?.id, next?.sessionId, released, paused, disconnected, session.state]);

  return {
    items,
    paused,
    /** New messages must line up behind these. */
    hasPending: next !== undefined,
    add: (text: string) => {
      // A pause left over from an earlier session does not apply to a fresh queue.
      if (!next) updatePaused(null);
      update([
        ...store.items,
        { id: `queued-${Date.now()}-${Math.random()}`, text, sessionId: starting ? PENDING_SESSION : session.sessionId },
      ]);
      // The turn result can be lost while disconnected, so never wait silently for it.
      if (disconnected) pause("connection lost");
    },
    remove,
    pause,
    resume: () => {
      updatePaused(null);
      setReleased(true);
    },
    sendNow: (id: string) => void dispatch(id, true),
    turnCompleted: (stopReason?: string, error?: string | null) => {
      if (stopReason === "cancelled" && store.expectedCancels > 0) {
        store.expectedCancels -= 1;
      } else if (error || stopReason !== "end_turn") {
        pause(stopReason === "cancelled" ? "turn cancelled" : "turn failed");
      } else {
        store.expectedCancels = 0;
        setReleased(true);
      }
    },
  };
}
