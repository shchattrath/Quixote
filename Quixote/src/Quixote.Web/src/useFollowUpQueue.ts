import { useEffect, useRef, useState } from "react";
import type { SessionSnapshot } from "./types";

export interface QueuedFollowUp {
  id: string;
  text: string;
  /** The session it was typed in. It is never sent to any other. */
  sessionId: string | null;
}

interface Options {
  session: SessionSnapshot;
  disconnected: boolean;
  /** Reads the host's current session; state events do not carry the session id. */
  readSession: () => Promise<SessionSnapshot>;
  send: (text: string, onFail: () => void) => void;
}

const TURN_ACTIVE = ["Working", "Stalled", "WaitingPermission"];

/** Holds follow-ups on the client and hands them to the host one finished turn at a time. */
export function useFollowUpQueue({ session, disconnected, readSession, send }: Options) {
  const [items, setItems] = useState<QueuedFollowUp[]>([]);
  const [paused, setPaused] = useState<string | null>(null);
  // Set only by a clean turn end: the host reports Ready before it reports the outcome.
  const [released, setReleased] = useState(false);
  const itemsRef = useRef(items);
  const pausedRef = useRef(paused);
  const sendingRef = useRef(false);
  const expectedCancels = useRef(0);

  const update = (next: QueuedFollowUp[]) => {
    itemsRef.current = next;
    setItems(next);
    if (next.length === 0) updatePaused(null);
  };
  const updatePaused = (reason: string | null) => {
    pausedRef.current = reason;
    setPaused(reason);
  };
  const pause = (reason: string) => {
    if (itemsRef.current.length > 0) updatePaused(reason);
  };
  const remove = (id: string) => update(itemsRef.current.filter((item) => item.id !== id));

  const dispatch = async (id: string, interrupt: boolean) => {
    if (sendingRef.current) return;
    sendingRef.current = true;
    try {
      const current = await readSession();
      const item = itemsRef.current.find((entry) => entry.id === id);
      if (!item || item.sessionId !== current.sessionId) return;
      const active = TURN_ACTIVE.includes(current.state);
      const idle = current.state === "Ready" && current.pendingPermissions.length === 0;
      // An explicit click may interrupt a running turn, but never a permission prompt.
      if (interrupt ? !idle && (!active || current.state === "WaitingPermission") : !idle || pausedRef.current) {
        setReleased(false);
        return;
      }
      if (active) expectedCancels.current += 1;
      setReleased(false);
      remove(id);
      send(item.text, () => {
        update([item, ...itemsRef.current]);
        updatePaused("send failed");
      });
    } catch {
      pause("connection lost");
    } finally {
      sendingRef.current = false;
    }
  };

  const next = items.find((item) => item.sessionId === session.sessionId);

  useEffect(() => {
    if (TURN_ACTIVE.includes(session.state)) setReleased(false);
    else if (session.state !== "Ready") pause("session stopped");
  }, [session.state]);

  useEffect(() => {
    if (disconnected) pause("connection lost");
  }, [disconnected]);

  useEffect(() => {
    if (next && released && !paused && !disconnected && session.state === "Ready") {
      void dispatch(next.id, false);
    }
  }, [next?.id, released, paused, disconnected, session.state]);

  return {
    items,
    paused,
    /** New messages must line up behind these. */
    hasPending: next !== undefined,
    add: (text: string) =>
      update([
        ...itemsRef.current,
        { id: `queued-${Date.now()}-${Math.random()}`, text, sessionId: session.sessionId },
      ]),
    remove,
    pause,
    resume: () => {
      updatePaused(null);
      setReleased(true);
    },
    sendNow: (id: string) => void dispatch(id, true),
    turnCompleted: (stopReason?: string, error?: string | null) => {
      if (stopReason === "cancelled" && expectedCancels.current > 0) {
        expectedCancels.current -= 1;
      } else if (error || stopReason !== "end_turn") {
        pause(stopReason === "cancelled" ? "turn cancelled" : "turn failed");
      } else {
        setReleased(true);
      }
    },
  };
}
