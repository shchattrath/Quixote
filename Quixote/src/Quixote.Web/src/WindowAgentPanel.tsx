// What a window's own agent is doing, and a way to talk to it. Quixote draws this; window code cannot remove it.
import { MessageSquare, X } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { ActivityStack, ThinkingIndicator } from "./ActivityStack";
import { api } from "./api";
import { ComposerSendButton, MessageItem, PermissionCard } from "./ChatParts";
import { groupTranscriptItems } from "./sessionState";
import type { WindowAgentView } from "./types";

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

export function WindowAgentButton({ agent, open, onToggle }: { agent: WindowAgentView; open: boolean; onToggle: () => void }) {
  const { tone, label } = status(agent);
  return (
    <button type="button" className={`btn compact-btn agent-button tone-${tone}${open && tone === "idle" ? " is-active" : ""}`} data-testid="window-agent-button" aria-expanded={open} onClick={onToggle}>
      {tone === "idle" ? <MessageSquare size={13} /> : <span className="agent-dot" aria-hidden="true" />}
      <span aria-live="polite">{label}</span>
    </button>
  );
}

/** What a place that shows a window needs for that window's agent. */
export function useWindowAgentUi(windowId: string, frameSrc: string | undefined) {
  const agent = useWindowAgent(windowId);
  const [open, setOpen] = useState(false);
  // The page that asked to draw the agent itself; a reloaded or replaced page has to ask again.
  const [inlineFrame, setInlineFrame] = useState<string | null>(null);
  const inline = frameSrc !== undefined && inlineFrame === frameSrc;
  const activity = useMemo(() => (inline ? agentActivity(agent ?? NO_AGENT) : null), [inline, agent]);
  const onSubscribe = useCallback(() => setInlineFrame(frameSrc ?? null), [frameSrc]);
  const openChat = useCallback(() => setOpen(true), []);
  // A window that shows its own agent hides the button, except when the user has to act.
  const showButton = agent?.hasAgent && (!inline || open || agent.pendingPermissions.length > 0 || (!agent.working && !!agent.error));
  return { agent, open, setOpen, activity, onSubscribe, openChat, showButton };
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

export function WindowAgentPanel({ windowId, title, agent, onHide }: { windowId: string; title: string; agent: WindowAgentView; onHide: () => void }) {
  const [draft, setDraft] = useState("");
  const [problem, setProblem] = useState("");
  const feed = useRef<HTMLDivElement>(null);
  const input = useRef<HTMLTextAreaElement>(null);
  const follow = useRef(true);
  const sent = useRef("");
  const asking = agent.pendingPermissions.length > 0;
  const items = groupTranscriptItems(agent.messages);
  const last = items[items.length - 1];
  const stopping = agent.working && !draft.trim();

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

  const attempt = async (action: () => Promise<unknown>) => {
    setProblem("");
    try {
      await action();
      return true;
    } catch (error) {
      setProblem(error instanceof Error ? error.message : String(error));
      return false;
    }
  };

  const send = async () => {
    const text = draft.trim();
    if (!text) return;
    setDraft("");
    sent.current = text;
    follow.current = true;
    if (!(await attempt(() => api.messageWindowAgent(windowId, text)))) setDraft((current) => current || text);
  };

  return (
    <aside className="agent-panel" data-testid="window-agent-panel" aria-label={`Chat for ${title}`} onKeyDown={(e) => {
      if (e.key !== "Escape") return;
      e.stopPropagation(); // hide only the chat, not a fullscreen window behind it
      onHide();
    }}>
      <header className="subwindow-toolbar">
        <span className="subwindow-title">Chat</span>
        <span className="muted small agent-window-name">{title}</span>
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
        {agent.pendingPermissions.map((request) => (
          <PermissionCard
            key={request.requestId}
            permission={request}
            onPick={(optionId) => void attempt(() => api.answerWindowAgent(windowId, request.requestId, optionId))}
          />
        ))}
      </div>
      <footer className="composer">
        {(problem || agent.error) && <div className="banner error small" role="alert">{problem || agent.error}</div>}
        {agent.queued > 0 && <span className="muted small">{agent.queued} waiting to run. Stop discards them.</span>}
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
                void send();
              }
            }}
          />
          <ComposerSendButton
            mode={stopping ? "stop" : "send"}
            sendLabel="Send to agent"
            disabled={!agent.working && !draft.trim()}
            onSend={() => void send()}
            onStop={() => void attempt(() => api.stopWindowAgent(windowId))}
          />
        </div>
      </footer>
    </aside>
  );
}
