// What a window's own agent is doing, and a way to talk to it. Quixote draws this; window code cannot remove it.
import { ArrowUp, ChevronDown, ChevronRight, Square, X } from "lucide-react";
import { useEffect, useRef, useState } from "react";
import { api } from "./api";
import type { SessionMessage, WindowAgentView } from "./types";

export function useWindowAgent(windowId: string): WindowAgentView | null {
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
    void load();
    return () => {
      live = false;
      window.removeEventListener("quixote:window_agent", onChange);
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
export function agentActivity(agent: WindowAgentView) {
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
    <button type="button" className={`btn compact-btn agent-button tone-${tone}`} data-testid="window-agent-button" aria-expanded={open} onClick={onToggle}>
      <span className="agent-dot" aria-hidden="true" />
      <span aria-live="polite">{label}</span>
      {open ? <ChevronDown size={13} /> : <ChevronRight size={13} />}
    </button>
  );
}

// Requests made by the window itself arrive as "[Window Action: ...] summary" followed by JSON.
function userText(text: string) {
  const request = /^\[Window Action: [^\]]*?action=([^,\]]+)[^\]]*\][ \t]*(.*)/.exec(text);
  return request ? request[2] || request[1] : text;
}

function Entry({ message }: { message: SessionMessage }) {
  if (message.role === "tool") {
    return (
      <li className="agent-tool">
        <span>{message.text}</span>
        <span className="pill soft">{message.toolStatus ?? "running"}</span>
      </li>
    );
  }
  return <li className={`agent-${message.role}`}>{message.role === "user" ? userText(message.text) : message.text}</li>;
}

export function WindowAgentPanel({ windowId, title, agent, onHide }: { windowId: string; title: string; agent: WindowAgentView; onHide: () => void }) {
  const [draft, setDraft] = useState("");
  const [problem, setProblem] = useState("");
  const feed = useRef<HTMLOListElement>(null);
  const follow = useRef(true);

  useEffect(() => {
    if (follow.current && feed.current) feed.current.scrollTop = feed.current.scrollHeight;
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

  const send = async (event: React.FormEvent) => {
    event.preventDefault();
    const text = draft.trim();
    if (!text) return;
    setDraft("");
    follow.current = true;
    if (!(await attempt(() => api.messageWindowAgent(windowId, text)))) setDraft((current) => current || text);
  };

  return (
    <aside className="agent-panel" data-testid="window-agent-panel" aria-label={`Chat for ${title}`}>
      <header>
        <strong>Chat</strong>
        <span className="agent-window-name">{title}</span>
        {agent.working && (
          <button type="button" className="btn compact-btn" onClick={() => void attempt(() => api.stopWindowAgent(windowId))}>
            <Square size={11} /> Stop
          </button>
        )}
        <button type="button" className="btn compact-btn" aria-label="Hide chat" title="Hide chat" onClick={onHide}>
          <X size={13} />
        </button>
      </header>
      <ol
        ref={feed}
        className="agent-feed"
        onScroll={(e) => {
          const list = e.currentTarget;
          follow.current = list.scrollHeight - list.scrollTop - list.clientHeight < 40;
        }}
      >
        {agent.messages.map((message) => <Entry key={message.id} message={message} />)}
      </ol>
      {agent.pendingPermissions.map((request) => (
        <div key={request.requestId} className="agent-permission">
          <strong>{request.title}</strong>
          {request.detail && <pre>{request.detail}</pre>}
          {request.options.map((option) => (
            <button key={option.optionId} type="button" className="btn compact-btn" onClick={() => void attempt(() => api.answerWindowAgent(windowId, request.requestId, option.optionId))}>
              {option.name}
            </button>
          ))}
        </div>
      ))}
      {(problem || agent.error) && <p className="agent-error" role="alert">{problem || agent.error}</p>}
      {agent.queued > 0 && <p className="agent-queued">{agent.queued} waiting to run</p>}
      <form onSubmit={send}>
        <input aria-label="Message this agent" placeholder="Tell this agent…" value={draft} onChange={(e) => setDraft(e.target.value)} />
        <button type="submit" className="btn compact-btn" aria-label="Send to agent" disabled={!draft.trim()}>
          <ArrowUp size={13} />
        </button>
      </form>
    </aside>
  );
}
