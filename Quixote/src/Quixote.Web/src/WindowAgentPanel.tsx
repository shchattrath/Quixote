// What a window's own agent is doing, and a way to talk to it. Quixote draws this; window code cannot remove it.
import { MessageSquare, TriangleAlert, X } from "lucide-react";
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore } from "react";
import { ActivityStack, ThinkingIndicator } from "./ActivityStack";
import { api } from "./api";
import { FollowUpQueue } from "./FollowUpQueue";
import { newQueueStore, useFollowUpQueue, type QueueStore } from "./useFollowUpQueue";
import { ComposerSendButton, MessageItem, PermissionCard } from "./ChatParts";
import { groupTranscriptItems } from "./sessionState";
import type { SessionSnapshot, WindowAgentView } from "./types";

const NO_AGENT: WindowAgentView = { hasAgent: false, working: false, queued: 0, error: null, messages: [], pendingPermissions: [] };

function useWindowAgent(windowId: string): WindowAgentView | null {
  const [view, setView] = useState<WindowAgentView | null>(null);
  useEffect(() => {
    let live = true;
    let loading = false;
    let stale = false;
    const load = async () => {
      // One request at a time; anything that changes meanwhile is picked up by one more.
      if (loading) {
        stale = true;
        return;
      }
      loading = true;
      do {
        stale = false;
        try {
          const next = await api.windowAgent(windowId);
          if (live) setView(next);
        } catch {
          // The next change tries again.
        }
      } while (stale && live);
      loading = false;
    };
    const onChange = (event: Event) => {
      if ((event as CustomEvent<{ windowId: string }>).detail.windowId === windowId) void load();
    };
    window.addEventListener("quixote:window_agent", onChange);
    // Changes made while the event stream was down are not replayed.
    const reload = () => void load();
    window.addEventListener("quixote:reconnected", reload);
    void load();
    return () => {
      live = false;
      window.removeEventListener("quixote:window_agent", onChange);
      window.removeEventListener("quixote:reconnected", reload);
    };
  }, [windowId]);
  return view;
}

function status(agent: WindowAgentView) {
  if (agent.pendingPermissions.length > 0) return { tone: "needs", label: "Needs your OK" };
  if (agent.working) return { tone: "working", label: "Working" };
  if (agent.error) return { tone: "failed", label: "Agent failed" };
  return { tone: "idle", label: "Chat" };
}

// What the window itself may see: this turn's progress, never the approval requests.
function agentActivity(agent: WindowAgentView) {
  const turn = agent.messages.slice(agent.messages.map((m) => m.role).lastIndexOf("user") + 1);
  const last = (role: string) => [...turn].reverse().find((m) => m.role === role)?.text ?? "";
  const tone = status(agent).tone;
  return {
    status: tone === "needs" ? "needs_approval" : tone,
    thought: last("thought"),
    thoughts: turn.filter((m) => m.role === "thought").slice(-6).map((m) => m.text), // oldest first
    reply: last("assistant"),
    actions: turn.filter((m) => m.role === "tool").slice(-20).map((m) => ({ text: m.text, status: m.toolStatus ?? "running" })),
    queued: agent.queued,
    error: agent.error,
  };
}

// Queued follow-ups outlive the view: a window moves between the chat, a tab and its own pane.
const savedQueues = new Map<string, QueueStore & { ended?: number }>();
/** A new session or a closed window must not hand old follow-ups to a new agent with the same id. */
export function forgetWindowQueues(windowId: string) {
  savedQueues.delete(windowId);
  savedDrafts.delete(windowId);
}
// Half-typed text outlives the view too: switching chats removes an inline window.
const savedDrafts = new Map<string, string>();

// The follow-up queue is the main chat's; to it, a window's agent is a session that is busy or ready.
function asSession(windowId: string, agent: WindowAgentView): SessionSnapshot {
  const state = agent.pendingPermissions.length > 0 ? "WaitingPermission" : agent.working ? "Working" : "Ready";
  return { state, sessionId: windowId, providerId: null, cwd: null, reason: null, messages: [], pendingPermissions: agent.pendingPermissions };
}

function useWindowQueue(windowId: string, agent: WindowAgentView | null) {
  const [problem, setProblem] = useState("");
  let saved = savedQueues.get(windowId);
  if (!saved) savedQueues.set(windowId, (saved = newQueueStore()));
  const send = (text: string, onFail: () => void, interrupt: boolean) => {
    setProblem("");
    api.messageWindowAgent(windowId, text, interrupt).catch((error) => {
      setProblem(error instanceof Error ? error.message : String(error));
      onFail();
    });
  };
  const queue = useFollowUpQueue({
    session: asSession(windowId, agent?.hasAgent ? agent : NO_AGENT),
    disconnected: false,
    starting: false,
    readSession: async () => asSession(windowId, await api.windowAgent(windowId)),
    send,
    saved,
  });
  // The next follow-up goes only after a turn that ended cleanly.
  useEffect(() => {
    if (agent?.endedTurns === undefined) return;
    if (saved.ended !== undefined && agent.endedTurns > saved.ended) queue.turnCompleted(agent.lastStopReason ?? undefined);
    saved.ended = agent.endedTurns;
  }, [agent?.endedTurns]);
  return { ...queue, send, problem, setProblem };
}

export function WindowAgentButton({ agent, open, onToggle }: { agent: WindowAgentView; open: boolean; onToggle: () => void }) {
  const { tone, label } = status(agent);
  const busy = tone === "working" || tone === "failed";
  return (
    <button type="button" className={`btn compact-btn agent-button tone-${busy ? tone : "idle"}${open ? " is-active" : ""}`} data-testid="window-agent-button" aria-expanded={open} title={busy ? label : undefined} onClick={onToggle}>
      {busy ? <span className="agent-dot" aria-hidden="true" /> : <MessageSquare size={13} />}
      <span>Open chat</span>
      {busy && <span className="sr-only" aria-live="polite">{label}</span>}
    </button>
  );
}

const BUBBLE_WIDTH = 320;

/** Shown only while the agent is stuck on a request that allow-all could not answer. */
export function WindowApproval({ windowId, agent }: { windowId: string; agent: WindowAgentView }) {
  const waiting = agent.pendingPermissions.length > 0;
  return (
    <>
      <span className="sr-only" role="status">{waiting ? "Needs approval" : ""}</span>
      {waiting && <ApprovalWarning windowId={windowId} agent={agent} />}
    </>
  );
}

// Mounted only while something waits, so the next request never opens the bubble by itself.
function ApprovalWarning({ windowId, agent }: { windowId: string; agent: WindowAgentView }) {
  // Fixed, from the button's position: an inline window card clips anything that overflows it.
  const [at, setAt] = useState<{ top: number; right: number } | null>(null);
  const [problem, setProblem] = useState("");
  const toggle = useRef<HTMLButtonElement>(null);
  const open = at !== null;
  useEffect(() => {
    if (!open) return;
    // A popped-out window has its own view, with its own size and events.
    const view = toggle.current!.ownerDocument.defaultView!;
    // Only a scroll that moves the button; a chat streaming elsewhere must not close the bubble.
    const onScroll = (event: Event) => {
      if (event.target instanceof view.Node && event.target.contains(toggle.current)) setAt(null);
    };
    const onResize = () => setAt(null);
    view.addEventListener("scroll", onScroll, true);
    view.addEventListener("resize", onResize);
    return () => {
      view.removeEventListener("scroll", onScroll, true);
      view.removeEventListener("resize", onResize);
    };
  }, [open]);
  const show = () => {
    const box = toggle.current!.getBoundingClientRect();
    const viewWidth = toggle.current!.ownerDocument.defaultView!.innerWidth;
    const width = Math.min(BUBBLE_WIDTH, viewWidth - 16);
    setAt({ top: box.bottom + 6, right: Math.max(8, Math.min(viewWidth - box.right, viewWidth - width - 8)) });
  };
  return (
    <span
      className="window-approval"
      onKeyDown={(e) => {
        if (e.key !== "Escape" || !open) return;
        e.stopPropagation();
        setAt(null);
        toggle.current?.focus();
      }}
    >
      <button ref={toggle} type="button" className="btn compact-btn window-approval-toggle" data-testid="window-approval-toggle" aria-label="Needs approval" title="Needs approval" aria-expanded={open} onClick={() => (open ? setAt(null) : show())}>
        <TriangleAlert size={14} />
      </button>
      {at && (
        <div className="window-approval-bubble" style={at} data-testid="window-approval-bubble" role="group" aria-label="Needs approval">
          <b>Needs approval</b>
          {problem && <div className="banner error small" role="alert">{problem}</div>}
          {agent.pendingPermissions.map((request) => (
            <PermissionCard
              key={request.requestId}
              permission={request}
              onPick={(optionId) => {
                setProblem("");
                // The warning goes away with the last request; keep keyboard focus beside it.
                toggle.current?.closest("div")?.querySelector<HTMLElement>('[data-testid="window-agent-button"]')?.focus();
                api.answerWindowAgent(windowId, request.requestId, optionId).catch((error) => setProblem(error instanceof Error ? error.message : String(error)));
              }}
            />
          ))}
        </div>
      )}
    </span>
  );
}

// Only the page itself runs its agent's queue. A title or pane around it reads the same one from here,
// so a follow-up is never sent twice and an open chat stays open while the window moves.
type WindowAgentUi = ReturnType<typeof useWindowAgentUi>;
const running = new Map<string, WindowAgentUi>();
const watchers = new Set<() => void>();
const publish = () => watchers.forEach((fn) => fn());

/** The agent of a window whose page is drawn elsewhere. */
export function useShownWindowAgent(windowId: string): WindowAgentUi | undefined {
  return useSyncExternalStore((fn) => {
    watchers.add(fn);
    return () => watchers.delete(fn);
  }, () => running.get(windowId));
}

/** Its page has to keep running: it is what sends the follow-ups. */
export const isWindowAgentBusy = (windowId: string) => {
  const ui = running.get(windowId);
  return Boolean(ui?.agent?.working || ui?.queue.items.length);
};

/** For the component that draws the page: exactly one at a time per window. */
export function useWindowAgentUi(windowId: string, frameSrc: string | undefined) {
  const agent = useWindowAgent(windowId);
  const queue = useWindowQueue(windowId, agent);
  const [open, setOpen] = useState(false);
  // The page that asked to draw the agent itself; a reloaded or replaced page has to ask again.
  const [inlineFrame, setInlineFrame] = useState<string | null>(null);
  const inline = frameSrc !== undefined && inlineFrame === frameSrc;
  const activity = useMemo(() => (inline ? agentActivity(agent ?? NO_AGENT) : null), [inline, agent]);
  const onSubscribe = useCallback(() => setInlineFrame(frameSrc ?? null), [frameSrc]);
  const openChat = useCallback(() => setOpen(true), []);
  // A window that shows its own agent hides the button, except when the user has to act.
  const showButton = agent?.hasAgent && (!inline || open || agent.pendingPermissions.length > 0 || (!agent.working && !!agent.error));
  // Everything the queue's functions depend on is in this list; without it each redraw would redraw the pane around it.
  const ui = useMemo(
    () => ({ agent, queue, open, setOpen, activity, onSubscribe, openChat, showButton }),
    [agent, queue.items, queue.paused, queue.problem, open, activity, onSubscribe, openChat, showButton],
  );
  useLayoutEffect(() => {
    running.set(windowId, ui);
    publish();
  }, [windowId, ui]);
  const latest = useRef(ui);
  latest.current = ui;
  useLayoutEffect(() => () => {
    if (running.get(windowId) !== latest.current) return; // the next copy has already taken over
    running.delete(windowId);
    publish();
  }, [windowId]);
  return ui;
}

/** Marks a window's tab when its agent needs the user, so it shows from any other tab. */
export function TabAgentStatus({ windowId }: { windowId: string }) {
  const agent = useWindowAgent(windowId);
  if (!agent?.hasAgent) return null;
  const { tone, label } = status(agent);
  return tone === "idle" ? null : <span className={`tab-agent-status tone-${tone}`} role="img" aria-label={label} title={label} />;
}

// Requests made by the window itself arrive as "[Window Action: ...] summary" followed by JSON.
function userText(text: string) {
  const request = /^\[Window Action: [^\]]*?action=([^,\]]+)[^\]]*\][ \t]*(.*)/.exec(text);
  return request ? request[2] || request[1] : text;
}

export function WindowAgentPanel({ windowId, title, agent, queue, onHide }: { windowId: string; title: string; agent: WindowAgentView; queue: ReturnType<typeof useWindowQueue>; onHide: () => void }) {
  const [draft, setDraft] = useState(() => savedDrafts.get(windowId) ?? "");
  useEffect(() => void savedDrafts.set(windowId, draft), [windowId, draft]);
  const { problem, setProblem } = queue;
  const feed = useRef<HTMLDivElement>(null);
  const input = useRef<HTMLTextAreaElement>(null);
  const follow = useRef(true);
  const sent = useRef("");
  const asking = agent.pendingPermissions.length > 0;
  const items = groupTranscriptItems(agent.messages);
  const last = items[items.length - 1];
  const stopping = agent.working && !draft.trim();
  const willQueue = agent.working || queue.hasPending;

  useEffect(() => {
    const opener = document.activeElement as HTMLElement | null;
    input.current?.focus();
    // Hand focus back to whatever opened the panel.
    return () => {
      if (document.activeElement === document.body) opener?.focus();
    };
  }, []);
  useEffect(() => {
    if (follow.current && feed.current) feed.current.scrollTop = feed.current.scrollHeight;
  }, [agent]);
  useEffect(() => {
    const el = input.current;
    if (!el) return;
    el.style.height = "auto";
    el.style.height = `${Math.min(el.scrollHeight, 120)}px`;
  }, [draft]);

  // A turn that fails before it starts never reaches the transcript, so give the text back.
  useEffect(() => {
    const text = sent.current;
    if (agent.error && text && !agent.messages.some((m) => m.role === "user" && m.text === text)) setDraft((current) => current || text);
  }, [agent]);

  const send = () => {
    const text = draft.trim();
    if (!text) return;
    setDraft("");
    follow.current = true;
    if (willQueue) return queue.add(text);
    sent.current = text;
    queue.send(text, () => setDraft((current) => current || text), false);
  };
  const stop = () => {
    queue.pause("turn cancelled");
    api.stopWindowAgent(windowId).catch((error) => setProblem(error instanceof Error ? error.message : String(error)));
  };

  return (
    <aside className="agent-panel" data-testid="window-agent-panel" aria-label={`Chat for ${title}`} onKeyDown={(e) => {
      if (e.key !== "Escape") return;
      e.stopPropagation(); // hide only the chat, not a fullscreen window behind it
      onHide();
    }}>
      <header>
        <span className="agent-window-name">Open chat</span>
        <button type="button" className="btn compact-btn" aria-label="Hide chat" title="Hide chat" onClick={onHide}>
          <X size={14} />
        </button>
      </header>
      <div
        ref={feed}
        className="chat-thread"
        role="log"
        tabIndex={0}
        onScroll={(e) => {
          const list = e.currentTarget;
          follow.current = list.scrollHeight - list.scrollTop - list.clientHeight < 40;
        }}
      >
        {items.length === 0 && !agent.working && <div className="empty">Nothing from this agent yet.</div>}
        {items.map((item, index) => {
          const trailing = index === items.length - 1;
          return item.kind === "activity" ? (
            <ActivityStack
              key={item.id}
              id={`${windowId}-${item.id}`}
              items={item.items}
              isWorking={trailing && agent.working && !asking}
              isActiveTurn={trailing && agent.working}
              highlightLatestThought={trailing && asking}
            />
          ) : (
            <MessageItem
              key={item.message.id}
              isSystemNote={item.isSystemNote}
              message={item.message.role === "user" ? { ...item.message, text: userText(item.message.text) } : item.message}
            />
          );
        })}
        {agent.working && !asking && last?.kind !== "activity" && <ThinkingIndicator id={`thinking-${windowId}`} />}
      </div>
      <footer className="composer">
        {(problem || agent.error) && <div className="banner error small" role="alert">{problem || agent.error}</div>}
        {agent.queued > 0 && <span className="muted small">{agent.queued} waiting to run. Stop discards them.</span>}
        <FollowUpQueue
          items={queue.items}
          paused={queue.paused}
          sessionId={windowId}
          state={asSession(windowId, agent).state}
          canEdit={!draft.trim()}
          onSend={(id) => {
            queue.sendNow(id);
            input.current?.focus();
          }}
          onRemove={(id) => {
            queue.remove(id);
            input.current?.focus();
          }}
          onEdit={(item) => {
            queue.remove(item.id);
            setDraft(item.text);
            input.current?.focus();
          }}
          onResume={() => {
            queue.resume();
            input.current?.focus();
          }}
        />
        <div className="composer-card">
          <textarea
            ref={input}
            className="composer-input"
            rows={1}
            aria-label="Message this agent"
            placeholder="Tell this agent…"
            value={draft}
            onChange={(e) => setDraft(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === "Enter" && !e.shiftKey && !e.nativeEvent.isComposing) {
                e.preventDefault();
                send();
              }
            }}
          />
          <ComposerSendButton
            mode={stopping ? "stop" : "send"}
            sendLabel={willQueue ? "Queue follow-up" : "Send to agent"}
            disabled={!agent.working && !draft.trim()}
            onSend={send}
            onStop={stop}
          />
        </div>
      </footer>
    </aside>
  );
}
