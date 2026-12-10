import { useEffect, useMemo, useRef, useState, type CSSProperties, type FormEvent } from "react";
import { MessageSquare, Moon, Plug, Sun, Users } from "lucide-react";
import { api } from "./api";
import type { Agent, AgentLifecycleInfo, AppState, DeliveryState, Framing, McpServer, McpServerConfig, Message, PendingPrompt } from "./types";

type Tab = "room" | "agents" | "mcp";
type Theme = "light" | "dark";

const THEME_STORAGE_KEY = "quixote-theme";
const LEAD_PROFILE_ID = "quixote-lead";

const PROVIDER_MODELS: Record<string, readonly { value: string; label: string }[]> = {
  copilot: [
    { value: "", label: "Default model" },
    { value: "claude-sonnet-4.5", label: "Claude Sonnet 4.5" },
    { value: "claude-opus-4.5", label: "Claude Opus 4.5" },
    { value: "gpt-5.2-codex", label: "GPT-5.2 Codex" },
    { value: "gpt-5.1-codex-mini", label: "GPT-5.1 Codex Mini" },
    { value: "gemini-2.5-pro", label: "Gemini 2.5 Pro" },
  ],
  antigravity: [
    { value: "", label: "Default model" },
    { value: "gemini-2.5-pro", label: "Gemini 2.5 Pro" },
    { value: "gemini-2.5-flash", label: "Gemini 2.5 Flash" },
    { value: "gemini-3-pro-preview", label: "Gemini 3 Pro (Preview)" },
    { value: "gemini-3-flash-preview", label: "Gemini 3 Flash (Preview)" },
  ],
};

function modelOptionsFor(provider: string, currentModel: string) {
  const list = PROVIDER_MODELS[(provider || "copilot").toLowerCase()] ?? PROVIDER_MODELS.copilot;
  if (currentModel && !list.some((item) => item.value === currentModel)) {
    return [...list, { value: currentModel, label: currentModel }];
  }
  return list;
}

function readInitialTheme(): Theme {
  if (typeof window === "undefined") return "light";
  try {
    const saved = window.localStorage.getItem(THEME_STORAGE_KEY);
    if (saved === "light" || saved === "dark") return saved;
  } catch {
    // Ignore storage access errors in restricted contexts.
  }
  if (document.documentElement.dataset.theme === "dark") return "dark";
  return window.matchMedia?.("(prefers-color-scheme: dark)").matches ? "dark" : "light";
}

const TAB_LABELS: Record<Tab, string> = {
  room: "Room",
  agents: "Agents",
  mcp: "MCP Manager",
};

const TAB_ICONS: Record<Tab, typeof MessageSquare> = {
  room: MessageSquare,
  agents: Users,
  mcp: Plug,
};

function statusDotClass(status: string | undefined): string {
  const s = (status || "").toLowerCase();
  if (s === "ready" || s === "online" || s === "connected" || s === "active" || s === "running") return "ok";
  if (s === "working" || s === "busy" || s === "queued" || s === "thinking" || s === "starting") return "warn";
  if (s === "error" || s === "failed" || s === "disconnected" || s === "offline" || s === "stopped") return "danger";
  return "idle";
}

const EMPTY: AppState = {
  engineId: "groupchait",
  capabilityNames: [],
  groupChAItBaseUrl: "http://127.0.0.1:5178",
  isAvailable: false,
  error: null,
  lead: { name: "Quixote", role: "Lead", identity: "Owl", framing: { systemPrompt: "", role: "Lead", instructions: "" } },
  agents: [],
  notes: [],
  roomControl: null,
  deliveryStates: [],
  messages: [],
};

export default function App() {
  const [state, setState] = useState(EMPTY);
  const [tab, setTab] = useState<Tab>("room");
  const [theme, setTheme] = useState<Theme>(readInitialTheme);
  const [hasStoredTheme, setHasStoredTheme] = useState<boolean>(() => {
    try {
      const saved = window.localStorage.getItem(THEME_STORAGE_KEY);
      return saved === "light" || saved === "dark";
    } catch {
      return false;
    }
  });
  const [chatId, setChatId] = useState("");
  const [profileId, setProfileId] = useState("");
  const [eventStreamLive, setEventStreamLive] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [draft, setDraft] = useState("");
  const [notesOpen, setNotesOpen] = useState(false);
  const [noteKey, setNoteKey] = useState("");
  const [noteText, setNoteText] = useState("");
  const [framing, setFraming] = useState<Framing>(EMPTY.lead.framing);
  const [leadFraming, setLeadFraming] = useState<Framing>(EMPTY.lead.framing);
  const [activePrompt, setActivePrompt] = useState<{ agent: Agent; prompt: PendingPrompt } | null>(null);
  const promptTriggerRef = useRef<HTMLElement | null>(null);
  const leadDirty = useRef(false);
  const refreshRequestId = useRef(0);
  const optimisticAgents = useRef(new Map<string, Agent>());

  const selected = state.agents.find((agent) => agent.id === profileId) ?? state.agents[0];
  const messageTargets = state.agents.filter(isMessageTarget);
  const chatAgent = messageTargets.find((agent) => agent.id === chatId);
  const hasCapability = (name: string) => state.capabilityNames.includes(name);
  const states = useMemo(
    () => new Map(state.deliveryStates.map((delivery) => [delivery.id, delivery])),
    [state.deliveryStates],
  );

  async function refresh() {
    const requestId = ++refreshRequestId.current;
    try {
      const next = await api.state();
      if (requestId !== refreshRequestId.current) return;
      const roster = [...next.agents];
      for (const [id, agent] of optimisticAgents.current) {
        if (roster.some((item) => item.id === id)) {
          optimisticAgents.current.delete(id);
        } else {
          roster.push(agent);
        }
      }
      setState({ ...next, agents: roster });
      if (!leadDirty.current) setLeadFraming(next.lead.framing);
      setChatId((current) =>
        current && next.agents.some((agent) => agent.id === current) ? current : "");
      setProfileId((current) =>
        current === LEAD_PROFILE_ID
          ? current
          : current && roster.some((agent) => agent.id === current)
          ? current
          : LEAD_PROFILE_ID);
      setError("");
    } catch (cause) {
      if (requestId !== refreshRequestId.current) return;
      setError(cause instanceof Error ? cause.message : String(cause));
    }
  }

  useEffect(() => {
    document.documentElement.dataset.theme = theme;
  }, [theme]);

  useEffect(() => {
    if (hasStoredTheme || !window.matchMedia) return;
    const media = window.matchMedia("(prefers-color-scheme: dark)");
    const onChange = (event: MediaQueryListEvent) => setTheme(event.matches ? "dark" : "light");
    media.addEventListener("change", onChange);
    return () => media.removeEventListener("change", onChange);
  }, [hasStoredTheme]);

  function toggleTheme() {
    const next: Theme = theme === "dark" ? "light" : "dark";
    setTheme(next);
    setHasStoredTheme(true);
    try {
      window.localStorage.setItem(THEME_STORAGE_KEY, next);
    } catch {
      // Ignore storage access errors in restricted contexts.
    }
  }

  useEffect(() => {
    void refresh();
  }, []);

  const hasLiveEvents = state.capabilityNames.includes("LiveEvents");

  useEffect(() => {
    if (!hasLiveEvents || !state.isAvailable) {
      setEventStreamLive(false);
      return;
    }
    const source = new EventSource("/api/events");
    let refreshTimer: number | undefined;
    source.onopen = () => setEventStreamLive(true);
    source.onmessage = () => {
      window.clearTimeout(refreshTimer);
      refreshTimer = window.setTimeout(() => void refresh(), 50);
    };
    source.onerror = () => setEventStreamLive(false);
    return () => {
      window.clearTimeout(refreshTimer);
      source.close();
    };
  }, [hasLiveEvents, state.isAvailable, state.engineId]);

  useEffect(() => {
    if (eventStreamLive) return;
    const timer = window.setInterval(() => void refresh(), 4000);
    return () => window.clearInterval(timer);
  }, [eventStreamLive]);

  useEffect(() => {
    if (selected) setFraming(selected.framing);
  }, [selected?.id]);

  async function run(action: () => Promise<unknown>): Promise<string | null> {
    setError("");
    setBusy(true);
    try {
      await action();
      await refresh();
      return null;
    } catch (cause) {
      const message = cause instanceof Error ? cause.message : String(cause);
      setError(message);
      return message;
    } finally {
      setBusy(false);
    }
  }

  function revealCreatedAgent(info: AgentLifecycleInfo, framing: Framing) {
    const agent: Agent = {
      id: info.id,
      name: info.name,
      pending: { prompts: [], approvals: [], handoffs: [] },
      framing,
      runtimeState: info.runtimeState,
      workingDirectory: info.workingDirectory,
      provider: info.provider,
      model: info.model,
      role: info.role,
      detail: info.detail,
    };
    optimisticAgents.current.set(agent.id, agent);
    setState((current) => ({
      ...current,
      agents: current.agents.some((item) => item.id === agent.id)
        ? current.agents
        : [...current.agents, agent],
    }));
    setProfileId(agent.id);
  }

  async function sendMessage(agentId?: string) {
    const text = draft.trim();
    if (!text || !state.isAvailable) return;
    setBusy(true);
    try {
      if (agentId) {
        if (!messageTargets.some((agent) => agent.id === agentId)) return;
        await api.send(agentId, text);
      } else {
        const recipients = messageTargets.map((agent) => agent.id);
        if (!recipients.length) return;
        await api.roomSend(recipients, text);
      }
      setDraft("");
      await refresh();
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
    } finally {
      setBusy(false);
    }
  }

  async function saveNote(event: FormEvent) {
    event.preventDefault();
    await run(() => api.setNote(noteKey.trim(), noteText.trim()));
    setNoteKey("");
    setNoteText("");
  }

  function openPromptDialog(agent: Agent, prompt: PendingPrompt, trigger: HTMLElement | null) {
    promptTriggerRef.current = trigger;
    setActivePrompt({ agent, prompt });
  }

  function closePromptDialog() {
    const trigger = promptTriggerRef.current;
    promptTriggerRef.current = null;
    setActivePrompt(null);
    window.requestAnimationFrame(() => {
      if (trigger?.isConnected) {
        trigger.focus();
      }
    });
  }

  async function submitPromptAnswers(
    agent: Agent,
    prompt: PendingPrompt,
    answers: Record<string, string[]>,
  ) {
    const failed = await run(() => api.prompt(agent.id, prompt.requestId, answers));
    if (!failed) {
      closePromptDialog();
    }
  }

  const roomMessages = state.messages.slice(-200);
  const chatMessages = useMemo(
    () => chatAgent ? state.messages.filter((message) => message.agentId === chatAgent.id) : [],
    [chatAgent?.id, state.messages],
  );

  return (
    <div className="shell">
      <nav className="nav" aria-label="Primary">
        <div className="brand">
          <div>
            <div className="brand-title">Quixote</div>
            <div className="brand-sub">{state.lead.role || "Lead"}</div>
          </div>
          <button
            type="button"
            className="theme-toggle"
            data-testid="theme-toggle"
            aria-pressed={theme === "dark"}
            aria-label={theme === "dark" ? "Switch to light theme" : "Switch to dark theme"}
            title={theme === "dark" ? "Switch to light theme" : "Switch to dark theme"}
            onClick={toggleTheme}
          >
            {theme === "dark"
              ? <Sun size={15} strokeWidth={1.75} aria-hidden="true" />
              : <Moon size={15} strokeWidth={1.75} aria-hidden="true" />}
          </button>
        </div>
        <div className="tabs" role="tablist" aria-label="Workspace views">
          {(["room", "agents", "mcp"] as Tab[]).map((item) => {
            const Icon = TAB_ICONS[item];
            const isActive = tab === item && !chatId;
            return (
              <button
                key={item}
                role="tab"
                aria-selected={isActive}
                className={`tab ${isActive ? "active" : ""}`}
                onClick={() => { setTab(item); setChatId(""); }}
              >
                <Icon className="tab-icon" size={16} strokeWidth={1.75} aria-hidden="true" />
                <span>{TAB_LABELS[item]}</span>
              </button>
            );
          })}
        </div>
        <div className="direct">
          <div className="rail-title">Direct chats</div>
          {messageTargets.length === 0
            ? <div className="rail-empty">No agents connected</div>
            : messageTargets.map((agent) => (
              <button
                className={`nav-item ${chatId === agent.id ? "active" : ""}`}
                data-testid={`agent-row:${agent.id}`}
                style={{ "--accent": accent(agent.id) } as CSSProperties}
                key={agent.id}
                aria-label={`Open chat with ${agent.name}, ${agent.runtimeState || "Idle"}`}
                onClick={() => { setChatId(agent.id); setProfileId(agent.id); setTab("room"); }}
              >
                <Avatar agent={agent} size={22} />
                <span className="ellipsis grow">{agent.name}</span>
                {pendingCount(agent) > 0 && <span className="perm-badge">!{pendingCount(agent)}</span>}
                <i
                  className={`status-dot ${statusDotClass(agent.runtimeState ?? undefined)}`}
                  data-testid={`agent-status:${agent.id}`}
                  title={agent.runtimeState || "Idle"}
                  aria-label={`${agent.name}: ${agent.runtimeState || "Idle"}`}
                />
              </button>
            ))}
        </div>
        <div className="engine-control">
          <span className="field-micro">Connection</span>
          <span className={`live ${state.isAvailable ? "on" : ""}`} data-testid="engine-status" data-state={state.isAvailable ? "available" : "unavailable"}>
            <i className="dot" />
            <span>{state.isAvailable ? "Connected" : state.error ? "Unavailable" : "Starting"}</span>
          </span>
          {state.error && <p className="error-text small">{state.error}</p>}
        </div>
      </nav>

      <main className="view-col">
        {error && <div className="global-error" data-testid="global-error" role="alert">{error}<button onClick={() => setError("")}>Dismiss</button></div>}
        <div className="view" key={chatId || tab}>
          {chatId && chatAgent
            ? <DirectChat
                agent={chatAgent}
                messages={chatMessages}
                states={states}
                draft={draft}
                setDraft={setDraft}
                busy={busy}
                available={state.isAvailable}
                hasCapability={hasCapability}
                send={() => void sendMessage(chatAgent.id)}
                clear={() => void run(() => api.clear(chatAgent.id))}
                answerPrompt={openPromptDialog}
                run={run}
              />
            : tab === "room"
              ? <RoomView
                  state={state}
                  messages={roomMessages}
                  states={states}
                  draft={draft}
                  setDraft={setDraft}
                  busy={busy}
                  hasCapability={hasCapability}
                  notesOpen={notesOpen}
                  setNotesOpen={setNotesOpen}
                  noteKey={noteKey}
                  setNoteKey={setNoteKey}
                  noteText={noteText}
                  setNoteText={setNoteText}
                  saveNote={saveNote}
                  deleteNote={(key) => void run(() => api.deleteNote(key))}
                  send={() => void sendMessage()}
                  run={run}
                />
              : tab === "agents"
                ? <AgentsView
                    state={state}
                    selectedId={profileId || LEAD_PROFILE_ID}
                    onSelect={setProfileId}
                    onCreated={revealCreatedAgent}
                    framing={framing}
                    setFraming={setFraming}
                    leadFraming={leadFraming}
                    setLeadFraming={setLeadFraming}
                    leadDirty={leadDirty}
                    busy={busy}
                    hasCapability={hasCapability}
                    run={run}
                  />
                : tab === "mcp"
                  ? <McpManager state={state} hasCapability={hasCapability} run={run} />
                  : null}
        </div>
      </main>
      {activePrompt && (
        <PromptDialog
          agent={activePrompt.agent}
          prompt={activePrompt.prompt}
          busy={busy}
          onCancel={closePromptDialog}
          onSubmit={(answers) => void submitPromptAnswers(activePrompt.agent, activePrompt.prompt, answers)}
        />
      )}
    </div>
  );
}

function RoomView(props: {
  state: AppState;
  messages: Message[];
  states: Map<string, DeliveryState>;
  draft: string;
  setDraft: (value: string) => void;
  busy: boolean;
  hasCapability: (name: string) => boolean;
  notesOpen: boolean;
  setNotesOpen: (value: boolean) => void;
  noteKey: string;
  setNoteKey: (value: string) => void;
  noteText: string;
  setNoteText: (value: string) => void;
  saveNote: (event: FormEvent) => void;
  deleteNote: (key: string) => void;
  send: () => void;
  run: (action: () => Promise<unknown>) => Promise<string | null>;
}) {
  const list = useRef<HTMLDivElement>(null);
  const messageTargets = props.state.agents.filter(isMessageTarget);
  const activeAgents = props.state.agents.filter((agent) =>
    isDeliveryActive(activeDeliveryFor(agent.id, props.messages, props.states)));
  useEffect(() => {
    list.current?.scrollTo({ top: list.current.scrollHeight, behavior: "smooth" });
  }, [props.messages.length, props.states.size]);
  return <div className="room">
    <aside className="roster">
      <div className="rail-title">Agents</div>
      {props.state.agents.map((agent) => {
        const active = activeDeliveryFor(agent.id, props.messages, props.states);
        return <div className="roster-item" data-testid={`room-agent-row:${agent.id}`} style={{ "--accent": accent(agent.id) } as CSSProperties} key={agent.id}>
          <Avatar agent={agent} size={36} />
          <div className="roster-main">
            <div className="roster-name"><b>@{agent.name}</b><StatusPill agent={agent} available={props.state.isAvailable} hasLifecycle={props.hasCapability("AgentLifecycle")} /></div>
            <div className="small muted">{agent.runtimeState ?? "ready"} · {pendingCount(agent)} pending</div>
            {active && props.hasCapability("RoomControl") && <button className="btn small danger" onClick={() => void props.run(() => api.cancelTurn(agent.id, active.id))}>Cancel turn</button>}
          </div>
        </div>;
      })}
      {!props.state.agents.length && <p className="muted small pad">No agents are available yet.</p>}
    </aside>
    <section className="room-main">
      <header className="topbar">
        <div><h1>Room</h1><div className="muted small">{props.state.agents.filter((agent) => agentStatus(agent, props.state.isAvailable, props.hasCapability("AgentLifecycle")) !== "offline").length} agents available</div></div>
        <div className="row">
          {props.hasCapability("RoomControl") && props.state.roomControl && <button className={`pill action ${props.state.roomControl.isPaused ? "warn" : ""}`} onClick={() => void props.run(() => api.setRoomPaused(!props.state.roomControl!.isPaused))}>{props.state.roomControl.isPaused ? "▶ Resume Room" : "⏸ Pause Room"}</button>}
          <button className={`pill action ${props.notesOpen ? "on" : ""}`} onClick={() => props.setNotesOpen(!props.notesOpen)}>📌 Shared Notes <span className="count">{props.state.notes.length}</span></button>
        </div>
      </header>
      {props.notesOpen && <section className="notes">
        {props.state.notes.map((note) => <div className="note" key={note.key}>
          <button className="note-key" onClick={() => { props.setNoteKey(note.key); props.setNoteText(note.content); }}>{note.key}</button>
          <span className="note-text">{note.content}</span>
          <span className="muted small">{note.authorName}</span>
          <button className="icon-btn" onClick={() => props.deleteNote(note.key)}>✕</button>
        </div>)}
        {!props.state.notes.length && <p className="muted small">No pinned notes yet.</p>}
        <form className="note-form" onSubmit={props.saveNote}>
          <input className="input mono" placeholder="key" value={props.noteKey} onChange={(event) => props.setNoteKey(event.target.value)} maxLength={64} />
          <input className="input grow" placeholder="Note for everyone in the room" value={props.noteText} onChange={(event) => props.setNoteText(event.target.value)} maxLength={2048} />
          <button className="btn primary" disabled={!props.noteKey.trim() || !props.noteText.trim()}>Save</button>
        </form>
      </section>}
      {!props.state.isAvailable && <div className="engine-notice" role="status"><b>Room offline.</b> Wait for Quixote to reconnect before sending messages.</div>}
      <div className="timeline" data-testid="message-list" ref={list}>
        {!props.messages.length && <div className="empty">Quiet in here. Say hi to your agents below.</div>}
        {props.messages.map((message) => <RoomMessage key={message.id} message={message} agents={props.state.agents} states={props.states} />)}
        {activeAgents.map((agent) => <TypingIndicator key={agent.id} agent={agent} />)}
      </div>
      <footer className="composer" data-testid="room-composer">
        <RoomMentionInput
          agents={messageTargets}
          draft={props.draft}
          setDraft={props.setDraft}
          send={props.send}
        />
        <button
          className="btn primary"
          data-testid="room-send"
          disabled={props.busy || !props.draft.trim() || !props.state.isAvailable || messageTargets.length === 0}
          onClick={props.send}
        >
          Send
        </button>
      </footer>
    </section>
  </div>;
}

function RoomMentionInput(props: {
  agents: Agent[];
  draft: string;
  setDraft: (value: string) => void;
  send: () => void;
}) {
  const input = useRef<HTMLTextAreaElement>(null);
  const [mention, setMention] = useState<{ start: number; end: number; query: string } | null>(null);
  const [active, setActive] = useState(0);
  const suggestions = mention
    ? props.agents.filter((agent) =>
      agent.name.toLowerCase().includes(mention.query.toLowerCase()))
    : [];

  useEffect(() => {
    if (!input.current) return;
    input.current.style.height = "40px";
    input.current.style.height = `${Math.min(input.current.scrollHeight, 160)}px`;
  }, [props.draft]);

  const syncMention = (value: string, caret: number) => {
    const match = value.slice(0, caret).match(/(?:^|\s)@([A-Za-z0-9_-]*)$/);
    if (!match) {
      setMention(null);
      return;
    }
    const query = match[1];
    setMention({ start: caret - query.length - 1, end: caret, query });
    setActive(0);
  };

  const choose = (agent: Agent) => {
    if (!mention) return;
    const inserted = `@${agent.name} `;
    const next = props.draft.slice(0, mention.start) + inserted + props.draft.slice(mention.end);
    props.setDraft(next);
    setMention(null);
    window.requestAnimationFrame(() => {
      const caret = mention.start + inserted.length;
      input.current?.focus();
      input.current?.setSelectionRange(caret, caret);
    });
  };

  return <div className="mention-input">
    <textarea
      ref={input}
      className="input grow chat-composer-input"
      data-testid="room-message-input"
      aria-label="Room message"
      aria-autocomplete="list"
      aria-controls={mention ? "room-mention-list" : undefined}
      aria-activedescendant={mention && suggestions[active]
        ? `room-mention-${suggestions[active].id}`
        : undefined}
      rows={1}
      value={props.draft}
      onChange={(event) => {
        props.setDraft(event.target.value);
        syncMention(event.target.value, event.target.selectionStart ?? event.target.value.length);
      }}
      onClick={(event) => syncMention(event.currentTarget.value, event.currentTarget.selectionStart)}
      onKeyDown={(event) => {
        if (mention && suggestions.length > 0) {
          if (event.key === "ArrowDown") {
            event.preventDefault();
            setActive((current) => (current + 1) % suggestions.length);
            return;
          }
          if (event.key === "ArrowUp") {
            event.preventDefault();
            setActive((current) => (current - 1 + suggestions.length) % suggestions.length);
            return;
          }
          if (event.key === "Enter") {
            event.preventDefault();
            choose(suggestions[active]);
            return;
          }
          if (event.key === "Escape") {
            event.preventDefault();
            setMention(null);
            return;
          }
        }
        if (event.key === "Enter" && !event.shiftKey) {
          event.preventDefault();
          props.send();
        }
      }}
      placeholder="Message the room or @mention an agent…"
    />
    {mention && suggestions.length > 0 && <div
      className="mention-suggestions"
      id="room-mention-list"
      role="listbox"
      aria-label="Agent mentions"
    >
      {suggestions.map((agent, index) => <button
        className={index === active ? "active" : ""}
        id={`room-mention-${agent.id}`}
        role="option"
        aria-selected={index === active}
        key={agent.id}
        onMouseDown={(event) => {
          event.preventDefault();
          choose(agent);
        }}
      >
        <Avatar agent={agent} size={22} />
        <span>@{agent.name}</span>
      </button>)}
    </div>}
  </div>;
}

function DirectChat(props: {
  agent: Agent;
  messages: Message[];
  states: Map<string, DeliveryState>;
  draft: string;
  setDraft: (value: string) => void;
  busy: boolean;
  available: boolean;
  hasCapability: (name: string) => boolean;
  send: () => void;
  clear: () => void;
  answerPrompt: (agent: Agent, prompt: PendingPrompt, trigger: HTMLElement | null) => void;
  run: (action: () => Promise<unknown>) => Promise<string | null>;
}) {
  const active = activeDeliveryFor(props.agent.id, props.messages, props.states);
  return <div className="agent-chat" style={{ "--accent": accent(props.agent.id) } as CSSProperties}>
    <header className="topbar chat-head">
      <div className="row chat-id"><Avatar agent={props.agent} size={38} /><div><h1>@{props.agent.name}</h1><StatusPill agent={props.agent} available={props.available} hasLifecycle={props.hasCapability("AgentLifecycle")} /></div></div>
      <div className="row">
        {active && props.hasCapability("RoomControl") && <button className="btn" onClick={() => void props.run(() => api.cancelTurn(props.agent.id, active.id))}>Cancel turn</button>}
        {props.hasCapability("ClearContext") && <button className="btn danger" onClick={props.clear}>Clear context</button>}
      </div>
    </header>
    {!props.available && <div className="engine-notice" role="status"><b>Quixote offline.</b> Reconnect to continue this conversation.</div>}
    <div className="chat-thread" data-testid={`agent-chat:${props.agent.id}`}>
      {!props.messages.length && <div className="empty">Session ready. Say hello below.</div>}
      {props.messages.map((message) => <RoomMessage key={message.id} message={message} agents={[props.agent]} states={props.states} />)}
      {isDeliveryActive(active) && <TypingIndicator agent={props.agent} />}
      {props.agent.pending.prompts.map((prompt) => <section className="perm-card" data-testid={`prompt-card:${prompt.requestId}`} key={prompt.requestId}>
        <div className="perm-head"><span className="pill soft">Question</span><b>{prompt.requiresEngineUi ? "Additional action required" : prompt.questions.map((item) => item.question).join(" · ")}</b></div>
        {!prompt.requiresEngineUi && <button type="button" className="btn primary" onClick={(event) => props.answerPrompt(props.agent, prompt, event.currentTarget)}>Answer</button>}
      </section>)}
      {props.agent.pending.approvals.map((approval) => <section className="perm-card" key={approval.requestId}>
        <div className="perm-head"><span className="pill soft">Permission needed</span><b>{approval.kind ?? "Approval"}</b></div>
        <pre className="code perm-detail">{approval.command ?? approval.reason ?? approval.permissionsJson ?? "Review requested"}</pre>
        <div className="row wrap"><button className="btn primary" onClick={() => void props.run(() => api.approval(props.agent.id, approval.requestId, true))}>Allow</button><button className="btn" onClick={() => void props.run(() => api.approval(props.agent.id, approval.requestId, false))}>Deny</button></div>
      </section>)}
    </div>
    <footer className="composer">
      <ChatComposerInput
        ariaLabel={`Message ${props.agent.name}`}
        value={props.draft}
        onChange={props.setDraft}
        onSend={props.send}
        placeholder={`Message @${props.agent.name}…`}
      />
      <button className="btn primary" disabled={props.busy || !props.draft.trim() || !props.available} onClick={props.send}>Send</button>
    </footer>
  </div>;
}

function ChatComposerInput(props: {
  ariaLabel: string;
  dataTestId?: string;
  value: string;
  onChange: (value: string) => void;
  onSend: () => void;
  placeholder: string;
}) {
  const input = useRef<HTMLTextAreaElement>(null);
  const resize = () => {
    if (!input.current) return;
    input.current.style.height = "40px";
    input.current.style.height = `${Math.min(input.current.scrollHeight, 160)}px`;
  };

  useEffect(resize, [props.value]);

  return <textarea
    ref={input}
    className="input grow chat-composer-input"
    data-testid={props.dataTestId}
    aria-label={props.ariaLabel}
    rows={1}
    value={props.value}
    onChange={(event) => props.onChange(event.target.value)}
    onKeyDown={(event) => {
      if (event.key === "Enter" && !event.shiftKey) {
        event.preventDefault();
        props.onSend();
      }
    }}
    placeholder={props.placeholder}
  />;
}

function AgentsView(props: {
  state: AppState;
  selectedId: string;
  onSelect: (id: string) => void;
  onCreated: (info: AgentLifecycleInfo, framing: Framing) => void;
  framing: Framing;
  setFraming: (value: Framing) => void;
  leadFraming: Framing;
  setLeadFraming: (value: Framing) => void;
  leadDirty: React.MutableRefObject<boolean>;
  busy: boolean;
  hasCapability: (name: string) => boolean;
  run: (action: () => Promise<unknown>) => Promise<string | null>;
}) {
  const ordinaryAgents = props.state.agents.filter(
    (agent) => agent.role?.toLowerCase() !== "lead",
  );
  const leadAgent = props.state.agents.find((agent) => agent.role?.toLowerCase() === "lead");
  const selectedLead = props.selectedId === LEAD_PROFILE_ID;
  const selected = selectedLead
    ? undefined
    : ordinaryAgents.find((agent) => agent.id === props.selectedId) ?? ordinaryAgents[0];
  const lifecycle = props.hasCapability("AgentLifecycle");
  const modelSettings = props.hasCapability("ModelSettings");
  const [creating, setCreating] = useState(false);
  const [name, setName] = useState("");
  const [workingDirectory, setWorkingDirectory] = useState("");
  const [provider, setProvider] = useState("");
  const [model, setModel] = useState("");
  const [leadProvider, setLeadProvider] = useState("");
  const [leadModel, setLeadModel] = useState("");
  const [lifecycleError, setLifecycleError] = useState("");
  const [submitting, setSubmitting] = useState(false);
  const submissionInFlight = useRef(false);

  useEffect(() => {
    setLeadProvider(leadAgent?.provider ?? "copilot");
    setLeadModel(leadAgent?.model ?? "");
  }, [leadAgent?.id, leadAgent?.provider, leadAgent?.model]);

  useEffect(() => {
    if (creating) return;
    setName(selected?.name ?? "");
    setWorkingDirectory(selected?.workingDirectory ?? "");
    setProvider(selected?.provider ?? "");
    setModel(selected?.model ?? "");
  }, [selected?.id, creating]);

  const request = () => ({
    name: name.trim(),
    workingDirectory: workingDirectory.trim() || null,
    provider: modelSettings ? provider.trim() || null : null,
    model: modelSettings ? model.trim() || null : null,
    framing: props.framing,
  });

  const saveLifecycle = async () => {
    if (submissionInFlight.current) return;
    submissionInFlight.current = true;
    setSubmitting(true);
    setLifecycleError("");
    const knownAgentIds = new Set(props.state.agents.map((agent) => agent.id));
    const requestedName = name.trim();
    try {
      const error = await props.run(async () => {
        let info: AgentLifecycleInfo | null = null;
        if (creating) {
          try {
            info = await api.createAgent(request());
          } catch (cause) {
            const refreshed = await api.state();
            const reconciled = refreshed.agents.find((agent) =>
              agent.name.localeCompare(requestedName, undefined, { sensitivity: "base" }) === 0 &&
              !knownAgentIds.has(agent.id));
            if (!reconciled) throw cause;
            info = {
              id: reconciled.id,
              name: reconciled.name,
              runtimeState: reconciled.runtimeState ?? "Stopped",
              workingDirectory: reconciled.workingDirectory,
              provider: reconciled.provider,
              model: reconciled.model,
              role: reconciled.role,
              detail: reconciled.detail,
            };
          }
        } else if (selected) {
          info = await api.updateAgent(selected.id, request());
        }
      if (info) {
        props.onCreated(info, props.framing);
        setCreating(false);
      }
      });
      if (error) setLifecycleError(error);
    } finally {
      submissionInFlight.current = false;
      setSubmitting(false);
    }
  };

  const start = () => selected && void props.run(() =>
    api.startAgent(selected.id, workingDirectory.trim() || undefined));
  const stop = () => selected && void props.run(() => api.stopAgent(selected.id));
  const remove = () => {
    if (selected && window.confirm(`Delete @${selected.name}?`)) {
      void props.run(() => api.deleteAgent(selected.id));
    }
  };

  return <div className="agents">
    <aside className="agents-roster">
      <div className="agents-roster-head">
        <div><span className="label">Profiles</span><h2>{ordinaryAgents.length + 1} agents</h2></div>
        {lifecycle && <button className="btn small" onClick={() => {
          setCreating(true);
          setName("");
          setWorkingDirectory("");
          setProvider("");
          setModel("");
          props.setFraming({
            systemPrompt: "You are a focused worker agent coordinated by Quixote, the lead.",
            role: "worker",
            instructions: "Deliver concrete work, surface risks, and ask only when needed.",
          });
        }}>+ New</button>}
      </div>
      <div className="agent-list">
        <button
          className={`agent-list-item ${!creating && selectedLead ? "active" : ""}`}
          onClick={() => { setCreating(false); props.onSelect(LEAD_PROFILE_ID); }}
        >
          <Avatar size={38} />
          <span className="agent-list-copy">
            <b>{props.state.lead.name || "Quixote"}</b>
            <span className="agent-role-pill">Lead</span>
          </span>
          <span className={`pill ${props.state.isAvailable ? "soft" : "status offline"}`}>
            {props.state.isAvailable ? "Connected" : "Offline"}
          </span>
        </button>
        {ordinaryAgents.map((agent) => <button
          className={`agent-list-item ${!creating && selected?.id === agent.id ? "active" : ""}`}
          style={{ "--accent": accent(agent.id) } as CSSProperties}
          key={agent.id}
          onClick={() => { setCreating(false); props.onSelect(agent.id); }}
        >
          <Avatar agent={agent} size={38} />
          <span className="agent-list-copy">
            <b>{agent.name}</b>
            <span className="agent-role-pill">{agent.role || props.state.lead.role}</span>
          </span>
          <StatusPill agent={agent} available={props.state.isAvailable} hasLifecycle={lifecycle} />
        </button>)}
        {!ordinaryAgents.length && <div className="agent-list-empty">No worker agents yet. Create one when you need it.</div>}
      </div>
      <div className="agent-engine-note">
        <span className={`live ${props.state.isAvailable ? "on" : ""}`}><i className="dot" />{props.state.isAvailable ? "Quixote connected" : "Quixote offline"}</span>
        <span>Agent availability is shown here as soon as it changes.</span>
      </div>
    </aside>
    <section className="agents-workspace">
      <header className="agents-heading">
        <div>
          <h1>{selectedLead && !creating ? "Lead agent" : "Agents"}</h1>
          <p>{selectedLead && !creating ? "Quixote-owned coordination and prompt framing." : "Profiles, runtime, and Quixote-owned prompt framing."}</p>
        </div>
        {!creating && selected && <StatusPill agent={selected} available={props.state.isAvailable} hasLifecycle={lifecycle} />}
      </header>
      {selectedLead && !creating && <section className="card agent-profile-card lead-framing-card" data-testid="lead-framing-editor">
        <header className="agent-profile-head">
          <Avatar size={52} />
          <div className="grow">
            <span className="label">Selected profile</span>
            <h2>{props.state.lead.name || "Quixote"}</h2>
            <p>Lead agent · Coordinates the team and owns Quixote prompt framing.</p>
          </div>
        </header>
        <div className="agent-form-section">
          {modelSettings && leadAgent && <div className="form-grid">
            <label className="field">
              <span className="label">Provider</span>
              <select className="input" value={leadProvider || "copilot"} onChange={(event) => { setLeadProvider(event.target.value); setLeadModel(""); }}>
                <option value="copilot">Copilot CLI</option>
                <option value="antigravity">Google Antigravity</option>
              </select>
            </label>
            <label className="field">
              <span className="label">Model</span>
              <select className="input" value={leadModel} onChange={(event) => setLeadModel(event.target.value)}>
                {modelOptionsFor(leadProvider, leadModel).map((option) => (
                  <option key={option.value || "__default__"} value={option.value}>{option.label}</option>
                ))}
              </select>
            </label>
          </div>}
          <div className="section-heading"><div><h3>Lead framing</h3><p>These instructions apply when Quixote coordinates the team.</p></div></div>
          <label className="field"><span className="label">System prompt</span><textarea className="input framing-system" rows={6} value={props.leadFraming.systemPrompt} onChange={(event) => { props.setLeadFraming({ ...props.leadFraming, systemPrompt: event.target.value }); props.leadDirty.current = true; }} /></label>
          <label className="field"><span className="label">Instructions</span><textarea className="input" rows={4} value={props.leadFraming.instructions ?? ""} onChange={(event) => { props.setLeadFraming({ ...props.leadFraming, instructions: event.target.value }); props.leadDirty.current = true; }} /></label>
          <button className="btn primary" disabled={props.busy || !props.leadFraming.systemPrompt.trim()} onClick={() => void props.run(async () => {
            if (modelSettings && leadAgent) {
              await api.updateSettings(leadAgent.id, { provider: leadProvider || "copilot", model: leadModel.trim() || null });
            }
            props.setLeadFraming(await api.leadFraming(props.leadFraming));
            props.leadDirty.current = false;
          })}>Save lead settings</button>
        </div>
      </section>}
      {!creating && !selectedLead && !selected && <div className="card agent-empty">Select an agent or create a new one.</div>}
      {(creating || (!selectedLead && selected)) && <article className="card agent-profile-card" data-testid="agent-framing-editor">
        <header className="agent-profile-head">
          <Avatar agent={creating ? undefined : selected} size={52} />
          <div className="grow">
            <span className="label">{creating ? "New profile" : "Selected profile"}</span>
            <h2>{creating ? "Create agent" : selected?.name}</h2>
            <p>{creating ? "Add this agent to your team. You can refine its instructions anytime." : selected?.detail || "No description yet."}</p>
          </div>
        </header>
        {!creating && selected && <div className="agent-metadata">
          <div><span>Role</span><b>{selected.role || "Not set"}</b></div>
          <div><span>Runtime</span><b>{selected.runtimeState || "Unknown"}</b></div>
          <div><span>Provider / model</span><b>{[selected.provider, selected.model].filter(Boolean).join(" · ") || "Managed by Quixote"}</b></div>
          <div><span>Working directory</span><b className="mono breakable">{selected.workingDirectory || "Not set"}</b></div>
        </div>}
        <div className="agent-form-section">
          <div className="section-heading"><div><h3>{creating ? "Agent profile" : "Profile & runtime"}</h3><p>Changes apply to future agent runs.</p></div></div>
          {lifecycle && <div className="lifecycle-grid">
            <label className="field">
              <span className="label">Name</span>
              <input
                className="input"
                value={name}
                aria-invalid={Boolean(lifecycleError)}
                aria-describedby={lifecycleError ? "agent-lifecycle-error" : undefined}
                onChange={(event) => { setName(event.target.value); setLifecycleError(""); }}
              />
            </label>
            <label className="field"><span className="label">Working directory</span><input className="input mono" placeholder="Not required" value={workingDirectory} onChange={(event) => setWorkingDirectory(event.target.value)} /></label>
            {modelSettings && <>
              <label className="field">
                <span className="label">Provider</span>
                <select className="input" value={provider || "copilot"} onChange={(event) => { setProvider(event.target.value); setModel(""); }}>
                  <option value="copilot">Copilot CLI</option>
                  <option value="antigravity">Google Antigravity</option>
                </select>
              </label>
              <label className="field">
                <span className="label">Model</span>
                <select className="input" value={model} onChange={(event) => setModel(event.target.value)}>
                  {modelOptionsFor(provider, model).map((option) => (
                    <option key={option.value || "__default__"} value={option.value}>{option.label}</option>
                  ))}
                </select>
              </label>
            </>}
          </div>}
          {lifecycleError && <div className="banner error agent-lifecycle-error" id="agent-lifecycle-error" role="alert">{lifecycleError}</div>}
          <div className="framing-divider"><span>Quixote prompt framing</span></div>
          <label className="field"><span className="label">Role</span><input className="input" placeholder="worker" value={props.framing.role ?? ""} onChange={(event) => props.setFraming({ ...props.framing, role: event.target.value })} /></label>
          <label className="field"><span className="label">System prompt</span><textarea className="input framing-system" rows={7} value={props.framing.systemPrompt} onChange={(event) => props.setFraming({ ...props.framing, systemPrompt: event.target.value })} /></label>
          <label className="field"><span className="label">Instructions</span><textarea className="input" rows={5} value={props.framing.instructions ?? ""} onChange={(event) => props.setFraming({ ...props.framing, instructions: event.target.value })} /></label>
          <div className="agent-actions">
            <div className="row wrap">
              {lifecycle
                ? <button className="btn primary" disabled={props.busy || submitting || !name.trim() || !props.framing.systemPrompt.trim()} onClick={() => void saveLifecycle()}>{submitting ? (creating ? "Creating…" : "Saving…") : (creating ? "Create agent" : "Save agent")}</button>
                : selected && <button className="btn primary" disabled={props.busy || !props.framing.systemPrompt.trim()} onClick={() => void props.run(() => api.framing(selected.id, props.framing))}>Save framing</button>}
              {!creating && selected && lifecycle && <><button className="btn" disabled={props.busy} onClick={start}>Start</button><button className="btn" disabled={props.busy} onClick={stop}>Stop</button></>}
              {!creating && selected && props.hasCapability("ClearContext") && <button className="btn" onClick={() => void props.run(() => api.clear(selected.id))}>Clear context</button>}
            </div>
            {!creating && selected && lifecycle && <button className="btn danger" disabled={props.busy} onClick={remove}>Delete</button>}
          </div>
        </div>
      </article>}
    </section>
  </div>;
}

function McpManager(props: {
  state: AppState;
  hasCapability: (name: string) => boolean;
  run: (action: () => Promise<unknown>) => Promise<string | null>;
}) {
  const supported = props.hasCapability("McpManagement");
  const [servers, setServers] = useState<McpServer[]>([]);
  const [loading, setLoading] = useState(false);
  const [editing, setEditing] = useState<McpServerConfig | null>(null);
  const [query, setQuery] = useState("");

  async function reload() {
    if (!supported) return;
    setLoading(true);
    try {
      setServers((await api.mcpServers()).items);
    } finally {
      setLoading(false);
    }
  }

  useEffect(() => {
    void reload();
  }, [supported, props.state.engineId]);

  const save = () => {
    if (!editing?.name.trim()) return;
    const payload: McpServerConfig = {
      ...editing,
      args: editing.transport === "stdio"
        ? editing.args?.map((line) => line.trim()).filter(Boolean)
        : undefined,
    };
    void props.run(async () => {
      if (editing.id) await api.updateMcpServer(editing.id, payload);
      else await api.createMcpServer(payload);
      setEditing(null);
      await reload();
    });
  };

  const remove = (server: McpServer) => {
    if (!window.confirm(`Remove ${server.name}?`)) return;
    void props.run(async () => {
      await api.deleteMcpServer(server.id);
      await reload();
    });
  };

  const startNew = () => setEditing({
    name: "",
    description: "",
    logoUrl: null,
    transport: "http",
    endpoint: "",
    args: [],
    enabled: true,
    agentIds: [],
  });

  const filtered = servers.filter((server) =>
    `${server.name} ${server.description} ${server.transport}`
      .toLowerCase()
      .includes(query.toLowerCase()));

  return <div className="marketplace enter">
    <header className="topbar mcp-topbar">
      <div><h1>MCP Manager</h1><div className="muted small">Configure local tools and agent assignments without exposing credentials.</div></div>
      <div className="mcp-toolbar">
        <input
          className="input marketplace-search"
          placeholder="Search MCP servers…"
          value={query}
          onChange={(event) => setQuery(event.target.value)}
          disabled={!supported}
        />
        <button className="btn primary" aria-expanded={Boolean(editing)} disabled={!supported} onClick={() => editing ? setEditing(null) : startNew()}>
          {editing ? "Close form" : "+ Add server"}
        </button>
      </div>
    </header>
    {!supported ? (
      <div className="marketplace-unavailable">
        <div className="marketplace-symbol">M</div>
        <h2>MCP management is unavailable</h2>
        <p>MCP management is not available in this Quixote setup.</p>
      </div>
    ) : <div className={`mcp-layout ${editing ? "editing" : ""}`}>
      <section className="mcp-list">
        {loading && <p className="muted">Loading MCP servers…</p>}
        {!loading && filtered.length === 0 && <div className="empty compact">No MCP servers match.</div>}
        <div className="mcp-list-heading"><span>{filtered.length} configured server{filtered.length === 1 ? "" : "s"}</span><span className="muted">Status reflects your saved configuration.</span></div>
        <div className="mcp-card-grid">
          {filtered.map((server) => <article className="mcp-card" key={server.id}>
            <div className="mcp-card-head">
              <McpLogo server={server} size={52} />
              <div className="grow">
                <h2>{server.name}</h2>
                <div className="muted small">{server.transport.toUpperCase()} · {server.agentIds.length} assigned</div>
              </div>
              <McpStatusPill server={server} />
            </div>
            <p className="mcp-description">{server.description || "No description."}</p>
            <div className="mcp-endpoint mono small" title={server.endpoint}>
              {server.endpoint}{server.transport === "stdio" && server.argumentCount > 0 ? ` (${server.argumentCount} arg${server.argumentCount === 1 ? "" : "s"})` : ""}
            </div>
            <div className="row wrap">
              <button className="btn small" onClick={() => setEditing(server)}>Edit</button>
              <button className="btn small" onClick={() => {
                void props.run(async () => {
                  await api.updateMcpServer(server.id, { ...server, enabled: !server.enabled });
                  await reload();
                });
              }}>{server.enabled ? "Disable" : "Enable"}</button>
              <button className="btn small danger" onClick={() => remove(server)}>Remove</button>
            </div>
            <div className="mcp-agents muted small">{server.agentIds.length ? `Agents: ${server.agentIds.map((id) => props.state.agents.find((agent) => agent.id === id)?.name ?? id).join(", ")}` : "Not assigned"}</div>
            {server.lastTestResult && <p className="muted small">{server.lastTestResult}</p>}
          </article>)}
        </div>
      </section>
      {editing && <aside className="mcp-editor card">
        <h2>{editing?.id ? "Edit MCP server" : "Add MCP server"}</h2>
          <div className="mcp-editor-logo"><McpLogo server={{ ...editing, id: editing.id ?? "new", argumentCount: 0, connectionState: "", lastTestResult: null }} size={64} /></div>
          <label className="field"><span className="label">Name</span><input className="input" value={editing.name} onChange={(event) => setEditing({ ...editing, name: event.target.value })} /></label>
          <label className="field"><span className="label">Description</span><textarea className="input" rows={3} value={editing.description} onChange={(event) => setEditing({ ...editing, description: event.target.value })} /></label>
          <label className="field"><span className="label">Logo URL</span><input className="input" placeholder="https://…" value={editing.logoUrl ?? ""} onChange={(event) => setEditing({ ...editing, logoUrl: event.target.value || null })} /></label>
          <div className="lifecycle-grid">
            <label className="field"><span className="label">Transport</span><select className="input" value={editing.transport} onChange={(event) => setEditing({ ...editing, transport: event.target.value as "http" | "stdio" })}><option value="http">HTTP / SSE</option><option value="stdio">Command (stdio)</option></select></label>
            <label className="field"><span className="label">Endpoint / command</span><input className="input mono" value={editing.endpoint} onChange={(event) => setEditing({ ...editing, endpoint: event.target.value })} /></label>
          </div>
          {editing.transport === "stdio" && (
            <label className="field">
              <span className="label">Arguments (one per line)</span>
              <textarea
                className="input mono"
                rows={3}
                placeholder={editing.id ? "Leave blank to keep existing arguments" : "-y\n@modelcontextprotocol/server-filesystem"}
                value={(editing.args ?? []).join("\n")}
                onChange={(event) => {
                  const raw = event.target.value;
                  setEditing({
                    ...editing,
                    args: editing.id && raw.trim() === "" ? undefined : raw.split(/\r?\n/),
                  });
                }}
              />
            </label>
          )}
          <label className="check"><input type="checkbox" checked={editing.enabled} onChange={(event) => setEditing({ ...editing, enabled: event.target.checked })} /> Enabled</label>
          <span className="label">Assign agents</span>
          <div className="row wrap mcp-assignments">
            {props.state.agents.map((agent) => <button
              className={`pill action ${editing.agentIds.includes(agent.id) ? "on" : ""}`}
              key={agent.id}
              onClick={() => setEditing({
                ...editing,
                agentIds: editing.agentIds.includes(agent.id)
                  ? editing.agentIds.filter((id) => id !== agent.id)
                  : [...editing.agentIds, agent.id],
              })}
            >@{agent.name}</button>)}
          </div>
          <p className="muted small">Do not enter tokens, keys, passwords, headers, or environment secrets here. Use the provider&apos;s secure setup flow for credentials.</p>
          <div className="row wrap"><button className="btn primary" disabled={!editing.name.trim() || !editing.endpoint.trim()} onClick={save}>{editing.id ? "Save" : "Add server"}</button><button className="btn" onClick={() => setEditing(null)}>Cancel</button></div>
      </aside>}
    </div>}
  </div>;
}

function McpLogo({ server, size }: { server: McpServer; size: number }) {
  const [failed, setFailed] = useState(false);
  const logoUrl = safeExternalLogoUrl(server.logoUrl);
  useEffect(() => setFailed(false), [logoUrl]);
  if (logoUrl && !failed) {
    return <img className="mcp-logo" width={size} height={size} src={logoUrl} alt={`${server.name} logo`} onError={() => setFailed(true)} />;
  }
  const mark = server.name.toLowerCase().includes("github")
      ? "GH"
      : server.name.toLowerCase().includes("postgres")
        ? "PG"
        : server.name.slice(0, 2).toUpperCase() || "MC";
  return <span className={`mcp-logo fallback ${mark.toLowerCase()}`} style={{ width: size, height: size }}>{mark}</span>;
}

function safeExternalLogoUrl(value: string | null): string | null {
  if (!value?.trim()) return null;
  try {
    const url = new URL(value);
    return url.protocol === "http:" || url.protocol === "https:" ? url.href : null;
  } catch {
    return null;
  }
}

function RoomMessage({ message, agents, states }: { message: Message; agents: Agent[]; states: Map<string, DeliveryState> }) {
  const agent = agents.find((item) => item.id === message.agentId);
  const deliveries = message.deliveries.map((receipt) => states.get(receipt.id) ?? receipt);
  const time = new Date(message.createdAt).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
  const replies = message.deliveries.flatMap((receipt) => {
    const delivery = states.get(receipt.id);
    return delivery?.answer
      ? [{ agent: agents.find((item) => item.id === receipt.recipientAgentId), answer: delivery.answer }]
      : [];
  });
  return <>
    <article
      className="bubble user"
      data-testid={`message:user:${message.id}`}
      data-message-id={message.id}
      data-message-kind="user"
      data-delivery-state={message.deliveries.map((receipt) => states.get(receipt.id)?.status ?? receipt.status).join(",")}
      aria-label={`Message to ${message.agentId === "room" ? "the room" : agent?.name ?? message.agentId}`}
    >
      <div className="bubble-text">{message.text}</div>
      <div className="bubble-time">You{message.agentId === "room" ? " · Everyone" : ""} · {time}</div>
    </article>
    {replies.map((reply, index) => <article
      className="bubble agent room-message"
      key={`${message.id}-${index}`}
      data-testid={`message:agent:${message.id}:${reply.agent?.id ?? index}`}
      data-message-id={message.id}
      data-message-kind="agent"
      data-agent-id={reply.agent?.id ?? ""}
      data-delivery-state="Completed"
      style={{ "--accent": accent(reply.agent?.id ?? message.agentId) } as CSSProperties}
      aria-label={`Reply from ${reply.agent?.name ?? "agent"}`}
    >
      <Avatar agent={reply.agent} size={32} />
      <div className="bubble-main">
        <div className="message-author">{reply.agent?.name ?? "Agent"}<span>Completed</span></div>
        <div className="bubble-text">{reply.answer}</div>
        <div className="bubble-time">{time}</div>
      </div>
    </article>)}
    {deliveries.map((delivery) => "error" in delivery && delivery.error
      ? <div className="banner error" data-testid={`delivery-error:${delivery.id}`} role="alert" key={delivery.id}>{delivery.error}</div>
      : null)}
  </>;
}

function Avatar({ agent, size }: { agent?: Agent; size: number }) {
  const name = agent?.name ?? "Q";
  return <span className="avatar" style={{ "--accent": accent(agent?.id ?? "quixote"), width: size, height: size } as CSSProperties}>{name.slice(0, 2).toUpperCase()}</span>;
}
function isMessageTarget(agent: Agent): boolean {
  return agent.role?.toLowerCase() !== "lead";
}
function StatusPill({ agent, available, hasLifecycle = true }: { agent: Agent; available: boolean; hasLifecycle?: boolean }) {
  const status = agentStatus(agent, available, hasLifecycle);
  return <span className={`pill status ${status}`} data-testid={`agent-status-pill:${agent.id}`}><i className="dot" />{status}</span>;
}
function McpStatusPill({ server }: { server: McpServer }) {
  const state = server.connectionState?.toLowerCase() || (server.enabled ? "configured" : "disabled");
  return <span className={`pill status ${state === "disabled" ? "offline" : state === "configured" ? "ready" : "idle"}`}><i className="dot" />{state}</span>;
}
function agentStatus(agent: Agent, available = true, hasLifecycle = true): "ready" | "working" | "idle" | "offline" {
  if (!available) return "offline";
  if (!agent.runtimeState) return hasLifecycle ? "offline" : "ready";
  const state = agent.runtimeState.toLowerCase();
  if (["ready", "online", "connected", "active", "running"].includes(state)) return "ready";
  if (["working", "busy", "queued", "thinking", "starting"].includes(state)) return "working";
  if (["failed", "error", "disconnected", "offline", "stopped", "unknown"].includes(state)) return "offline";
  return "idle";
}
function pendingCount(agent: Agent) {
  return agent.pending.prompts.length + agent.pending.approvals.length + agent.pending.handoffs.length;
}
function activeDeliveryFor(agentId: string, messages: Message[], states: Map<string, DeliveryState>) {
  for (const message of [...messages].reverse().filter((item) =>
    item.agentId === agentId ||
    item.deliveries.some((receipt) => receipt.recipientAgentId === agentId))) {
    for (const receipt of message.deliveries.filter((item) => item.recipientAgentId === agentId)) {
      const state = states.get(receipt.id);
      if (state && !isTerminal(state.status)) return state;
    }
  }
  return null;
}
function isDeliveryActive(delivery: DeliveryState | null): delivery is DeliveryState {
  return delivery !== null && ["Queued", "Starting", "Running"].includes(delivery.status);
}
function isTerminal(status: string) {
  return ["Completed", "Failed", "Interrupted", "Cancelled"].includes(status);
}
function TypingIndicator({ agent }: { agent: Agent }) {
  return <div className="typing-indicator" data-testid={`typing-indicator:${agent.id}`} data-agent-id={agent.id} data-delivery-state="active" aria-live="polite" aria-label={`${agent.name} is working`}>
    <Avatar agent={agent} size={28} />
    <span>{agent.name} is working</span>
    <span className="typing-dots" aria-hidden="true"><i /><i /><i /></span>
  </div>;
}
function accent(seed: string) {
  const colors = ["#6b7566", "#8d7865", "#9b624c", "#777f75", "#9a8c7b", "#6f7a7a"];
  return colors[Array.from(seed).reduce((sum, char) => sum + char.charCodeAt(0), 0) % colors.length] ?? colors[0]!;
}

function PromptDialog(props: {
  agent: Agent;
  prompt: PendingPrompt;
  busy: boolean;
  onCancel: () => void;
  onSubmit: (answers: Record<string, string[]>) => void;
}) {
  const [values, setValues] = useState<Record<string, string>>(() =>
    Object.fromEntries(props.prompt.questions.map((question) => [question.id, ""])),
  );
  const firstControlRef = useRef<HTMLInputElement | null>(null);

  useEffect(() => {
    setValues(Object.fromEntries(props.prompt.questions.map((question) => [question.id, ""])));
  }, [props.prompt.requestId]);

  useEffect(() => {
    firstControlRef.current?.focus();
  }, [props.prompt.requestId]);

  useEffect(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === "Escape") {
        event.preventDefault();
        props.onCancel();
      }
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [props.onCancel]);

  const canSubmit = props.prompt.questions.every((question) => {
    const value = values[question.id] ?? "";
    return question.options?.length ? value.length > 0 : value.trim().length > 0;
  });

  function handleSubmit(event: FormEvent) {
    event.preventDefault();
    if (!canSubmit || props.busy) return;
    const answers = Object.fromEntries(
      props.prompt.questions.map((question) => [question.id, [values[question.id] ?? ""]]),
    );
    props.onSubmit(answers);
  }

  return (
    <div
      className="prompt-backdrop"
      onMouseDown={(event) => {
        if (event.target === event.currentTarget) props.onCancel();
      }}
    >
      <div
        className="prompt-dialog"
        role="dialog"
        aria-modal="true"
        aria-labelledby="prompt-dialog-title"
        data-testid="prompt-dialog"
      >
        <div className="prompt-dialog-head">
          <span className="pill soft">Question</span>
          <h2 id="prompt-dialog-title">Answer @{props.agent.name}</h2>
        </div>
        <form className="prompt-dialog-form" onSubmit={handleSubmit}>
          {props.prompt.questions.map((question, index) => {
            const inputId = `prompt-question-${question.id}`;
            const options = question.options ?? [];
            return options.length > 0 ? (
              <fieldset className="prompt-fieldset" key={question.id}>
                <legend className="label">
                  {question.header ? `${question.header}: ` : ""}{question.question}
                </legend>
                <div className="prompt-options">
                  {options.map((option, optIndex) => (
                    <label className="prompt-option" key={option.label}>
                      <input
                        ref={index === 0 && optIndex === 0 ? firstControlRef : undefined}
                        type="radio"
                        name={inputId}
                        value={option.label}
                        checked={values[question.id] === option.label}
                        onChange={() => setValues((current) => ({ ...current, [question.id]: option.label }))}
                      />
                      <span>
                        <strong>{option.label}</strong>
                        {option.description && <span className="prompt-option-desc">{option.description}</span>}
                      </span>
                    </label>
                  ))}
                </div>
              </fieldset>
            ) : (
              <label className="field" htmlFor={inputId} key={question.id}>
                <span className="label">
                  {question.header ? `${question.header}: ` : ""}{question.question}
                </span>
                <input
                  ref={index === 0 ? firstControlRef : undefined}
                  id={inputId}
                  className="input"
                  type="text"
                  value={values[question.id] ?? ""}
                  onChange={(event) => setValues((current) => ({ ...current, [question.id]: event.target.value }))}
                  placeholder="Type your answer…"
                />
              </label>
            );
          })}
          <div className="row prompt-dialog-actions">
            <button type="button" className="btn" onClick={props.onCancel}>Cancel</button>
            <button type="submit" className="btn primary" disabled={props.busy || !canSubmit}>Submit answer</button>
          </div>
        </form>
      </div>
    </div>
  );
}
