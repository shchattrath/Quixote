import { useEffect, useRef, useState } from "react";
import type { ConnectionState, SessionSnapshot } from "./types";

export interface QueuedFollowUp {
  id: string;
  text: string;
  /** The session it was typed in. It is never sent to any other. */
  sessionId: string | null;
}

/** Marks a message typed while a send is still starting its session, whose id is not known yet. */
export const PENDING_SESSION = "pending";

interface Options {
  session: SessionSnapshot;
  disconnected: boolean;
  /** A send is starting a new session and its id has not been read back. */
  starting: boolean;
  /** Reads the host's current session; state events do not carry the session id. */
  readSession: () => Promise<SessionSnapshot>;
  send: (text: string, onFail: () => void, interrupt: boolean) => void;
  /** Where the queue survives its view being closed and reopened. */
  saved?: { items: QueuedFollowUp[]; paused: string | null };
}

export const isTurnActive = (state: ConnectionState) =>
  state === "Working" || state === "Stalled" || state === "WaitingPermission";

/** Holds follow-ups on the client and hands them to the host one finished turn at a time. */
export function useFollowUpQueue({ session, disconnected, starting, readSession, send, saved }: Options) {
  const [items, setItems] = useState<QueuedFollowUp[]>(saved?.items ?? []);
  const [paused, setPaused] = useState<string | null>(saved?.paused ?? null);
  // Set only by a clean turn end: the host reports Ready before it reports the outcome.
  const [released, setReleased] = useState(false);
  const itemsRef = useRef(items);
  const pausedRef = useRef(paused);
  const sendingRef = useRef(false);
  const expectedCancels = useRef(0);
  const pauseCount = useRef(0);

  const update = (next: QueuedFollowUp[]) => {
    itemsRef.current = next;
    if (saved) saved.items = next;
    setItems(next);
    if (next.length === 0) updatePaused(null);
  };
  const updatePaused = (reason: string | null) => {
    pausedRef.current = reason;
    if (saved) saved.paused = reason;
    setPaused(reason);
  };
  const pause = (reason: string) => {
    pauseCount.current += 1;
    if (itemsRef.current.length > 0) updatePaused(reason);
  };
  const remove = (id: string) => update(itemsRef.current.filter((item) => item.id !== id));

  const dispatch = async (id: string, interrupt: boolean) => {
    if (sendingRef.current) return;
    sendingRef.current = true;
    const pausesBefore = pauseCount.current;
    try {
      const current = await readSession();
      const item = itemsRef.current.find((entry) => entry.id === id);
      // A cancel or stop made while we were reading wins.
      if (!item || item.sessionId !== current.sessionId || pausesBefore !== pauseCount.current) return;
      const active = isTurnActive(current.state);
      const idle = current.state === "Ready" && current.pendingPermissions.length === 0;
      // An explicit click may interrupt a running turn, but never a permission prompt.
      if (interrupt ? !idle && (!active || current.state === "WaitingPermission") : !idle || pausedRef.current) {
        setReleased(false);
        return;
      }
      if (active) expectedCancels.current += 1;
      setReleased(false);
      remove(id);
      send(
        item.text,
        () => {
          update([item, ...itemsRef.current]);
          updatePaused("send failed, check it did not already arrive");
        },
        interrupt && active,
      );
    } catch {
      pause("connection lost");
    } finally {
      sendingRef.current = false;
    }
  };

  const next = items.find((item) => item.sessionId === session.sessionId || item.sessionId === PENDING_SESSION);

  useEffect(() => {
    if (starting || !itemsRef.current.some((item) => item.sessionId === PENDING_SESSION)) return;
    update(
      itemsRef.current.map((item) =>
        item.sessionId === PENDING_SESSION ? { ...item, sessionId: session.sessionId } : item,
      ),
    );
  }, [starting, session.sessionId, items]);

  useEffect(() => {
    if (isTurnActive(session.state)) setReleased(false);
    else if (session.state !== "Ready" && !(starting && session.state === "Starting")) pause("session stopped");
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
        ...itemsRef.current,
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
      if (stopReason === "cancelled" && expectedCancels.current > 0) {
        expectedCancels.current -= 1;
      } else if (error || stopReason !== "end_turn") {
        pause(stopReason === "cancelled" ? "turn cancelled" : "turn failed");
      } else {
        expectedCancels.current = 0;
        setReleased(true);
      }
    },
  };
}
