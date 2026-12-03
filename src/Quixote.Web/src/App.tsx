import { useEffect, useMemo, useRef, useState, type CSSProperties, type FormEvent } from "react";
import { Activity, MessageSquare, Moon, Plug, Sun, Users } from "lucide-react";
import { api } from "./api";
import { HtmlMessageContent } from "./HtmlDocumentPreview";
import type { Agent, AppState, DeliveryState, Framing, MarketplaceListing, MarketplaceServer, McpServer, McpServerConfig, Message, PendingPrompt } from "./types";

type Tab = "room" | "agents" | "mcp" | "health";
type Theme = "light" | "dark";

const THEME_STORAGE_KEY = "quixote-theme";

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
  health: "Health",
};

const TAB_ICONS: Record<Tab, typeof MessageSquare> = {
  room: MessageSquare,
  agents: Users,
  mcp: Plug,
  health: Activity,
};

function statusDotClass(status: string | undefined): string {
  const s = (status || "").toLowerCase();
  if (s === "ready" || s === "online" || s === "connected" || s === "active" || s === "running") return "ok";
  if (s === "working" || s === "busy" || s === "queued" || s === "thinking" || s === "starting") return "warn";
  if (s === "error" || s === "failed" || s === "disconnected" || s === "offline" || s === "stopped") return "danger";
  return "idle";
}

const EMPTY: AppState = {
  engineId: "openbot",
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
  const [baseUrl, setBaseUrl] = useState(EMPTY.groupChAItBaseUrl);
  const [roomTarget, setRoomTarget] = useState("everyone");
  const [draft, setDraft] = useState("");
  const [notesOpen, setNotesOpen] = useState(false);
  const [noteKey, setNoteKey] = useState("");
  const [noteText, setNoteText] = useState("");
  const [framing, setFraming] = useState<Framing>(EMPTY.lead.framing);
  const [leadFraming, setLeadFraming] = useState<Framing>(EMPTY.lead.framing);
  const leadDirty = useRef(false);
  const baseUrlDirty = useRef(false);

  const selected = state.agents.find((agent) => agent.id === profileId) ?? state.agents[0];
  const chatAgent = state.agents.find((agent) => agent.id === chatId);
  const hasCapability = (name: string) => state.capabilityNames.includes(name);
  const states = useMemo(
    () => new Map(state.deliveryStates.map((delivery) => [delivery.id, delivery])),
    [state.deliveryStates],
  );

  async function refresh() {
    try {
      const next = await api.state();
      setState(next);
      if (!leadDirty.current) setLeadFraming(next.lead.framing);
      if (!baseUrlDirty.current) setBaseUrl(next.groupChAItBaseUrl);
      setChatId((current) =>
        current && next.agents.some((agent) => agent.id === current) ? current : "");
      setProfileId((current) =>
        current && next.agents.some((agent) => agent.id === current)
          ? current
          : next.agents[0]?.id ?? "");
      setError("");
    } catch (cause) {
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
    source.onopen = () => setEventStreamLive(true);
    source.onmessage = () => void refresh();
    source.onerror = () => setEventStreamLive(false);
    return () => source.close();
  }, [hasLiveEvents, state.isAvailable, state.engineId]);

  useEffect(() => {
    if (eventStreamLive) return;
    const timer = window.setInterval(() => void refresh(), 4000);
    return () => window.clearInterval(timer);
  }, [eventStreamLive]);

  useEffect(() => {
    if (selected) setFraming(selected.framing);
  }, [selected?.id]);

  async function run(action: () => Promise<unknown>) {
    setBusy(true);
    try {
      await action();
      await refresh();
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
    } finally {
      setBusy(false);
    }
  }

  async function switchEngine(engineId: string) {
    await run(async () => {
      const next = await api.engine(engineId, baseUrl);
      setState(next);
      setChatId("");
      setProfileId(next.agents[0]?.id ?? "");
      setBaseUrl(next.groupChAItBaseUrl);
      baseUrlDirty.current = false;
    });
  }

  async function sendMessage(agentId?: string) {
    const text = draft.trim();
    if (!text) return;
    const targets = agentId
      ? [agentId]
      : roomTarget === "everyone"
        ? state.agents.map((agent) => agent.id)
        : roomTarget
          ? [roomTarget]
          : [];
    if (!targets.length) return;
    setBusy(true);
    try {
      for (const target of targets) await api.send(target, text);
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

  async function answerPrompt(agent: Agent, prompt: PendingPrompt) {
    const answers = Object.fromEntries(prompt.questions.map((question) => {
      const option = question.options?.[0]?.label;
      return [question.id, [option ?? window.prompt(question.question) ?? ""]];
    }));
    await run(() => api.prompt(agent.id, prompt.requestId, answers));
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
          {(["room", "agents", "mcp", "health"] as Tab[]).map((item) => {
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
          {state.agents.length === 0
            ? <div className="rail-empty">No agents connected</div>
            : state.agents.map((agent) => (
              <button
                className={`nav-item ${chatId === agent.id ? "active" : ""}`}
                style={{ "--accent": accent(agent.id) } as CSSProperties}
                key={agent.id}
                onClick={() => { setChatId(agent.id); setProfileId(agent.id); setTab("room"); }}
              >
                <Avatar agent={agent} size={22} />
                <span className="ellipsis grow">{agent.name}</span>
                {pendingCount(agent) > 0 && <span className="perm-badge">!{pendingCount(agent)}</span>}
                <i className={`status-dot ${statusDotClass(agent.runtimeState ?? undefined)}`} title={agent.runtimeState || "Idle"} />
              </button>
            ))}
        </div>
        <div className="engine-control">
          <label className="engine-label">
            <span className="field-micro">Engine</span>
            <select className="engine-select" value={state.engineId} disabled={busy} onChange={(event) => void switchEngine(event.target.value)}>
              <option value="openbot">OpenBot</option>
              <option value="groupchait">GroupChAIt</option>
            </select>
          </label>
          {state.engineId === "groupchait" && <div className="engine-url">
            <input className="input mono" aria-label="GroupChAIt base URL" value={baseUrl} onChange={(event) => { setBaseUrl(event.target.value); baseUrlDirty.current = true; }} />
            <button className="btn small" onClick={() => void switchEngine("groupchait")}>Apply</button>
          </div>}
          <span className={`live ${state.isAvailable ? "on" : ""}`}>
            <i className="dot" />
            <span>{state.isAvailable ? `${state.engineId === "openbot" ? "OpenBot" : "GroupChAIt"} · Connected` : "Offline"}</span>
          </span>
          {state.error && <p className="error-text small">{state.error}</p>}
        </div>
      </nav>

      <main className="view-col">
        {error && <div className="global-error" role="alert">{error}<button onClick={() => setError("")}>Dismiss</button></div>}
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
                answerPrompt={answerPrompt}
                run={run}
              />
            : tab === "room"
              ? <RoomView
                  state={state}
                  messages={roomMessages}
                  states={states}
                  target={roomTarget}
                  setTarget={setRoomTarget}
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
                    selectedId={selected?.id ?? ""}
                    onSelect={setProfileId}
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
                  : <HealthView state={state} />}
        </div>
      </main>
    </div>
  );
}

function RoomView(props: {
  state: AppState;
  messages: Message[];
  states: Map<string, DeliveryState>;
  target: string;
  setTarget: (value: string) => void;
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
  run: (action: () => Promise<unknown>) => Promise<void>;
}) {
  const list = useRef<HTMLDivElement>(null);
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
        return <div className="roster-item" style={{ "--accent": accent(agent.id) } as CSSProperties} key={agent.id}>
          <Avatar agent={agent} size={36} />
          <div className="roster-main">
            <div className="roster-name"><b>@{agent.name}</b><StatusPill agent={agent} available={props.state.isAvailable} hasLifecycle={props.hasCapability("AgentLifecycle")} /></div>
            <div className="small muted">{agent.runtimeState ?? "ready"} · {pendingCount(agent)} pending</div>
            {active && props.hasCapability("RoomControl") && <button className="btn small danger" onClick={() => void props.run(() => api.cancelTurn(agent.id, active.id))}>Cancel turn</button>}
          </div>
        </div>;
      })}
      {!props.state.agents.length && <p className="muted small pad">No agents are available from the active engine.</p>}
    </aside>
    <section className="room-main">
      <header className="topbar">
        <div><h1>Room</h1><div className="muted small">{props.state.agents.filter((agent) => agentStatus(agent, props.state.isAvailable, props.hasCapability("AgentLifecycle")) !== "offline").length} agents available through {props.state.engineId}</div></div>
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
      {!props.state.isAvailable && <div className="engine-notice" role="status"><b>Room offline.</b> Reconnect the active engine to send or receive messages.</div>}
      <div className="timeline" ref={list}>
        {!props.messages.length && <div className="empty">Quiet in here. Say hi to your agents below.</div>}
        {props.messages.map((message) => <RoomMessage key={message.id} message={message} agents={props.state.agents} states={props.states} />)}
        {activeAgents.map((agent) => <TypingIndicator key={agent.id} agent={agent} />)}
      </div>
      <footer className="composer">
        <select className="input target" aria-label="Send to" value={props.target} onChange={(event) => props.setTarget(event.target.value)}>
          <option value="everyone">Everyone</option>
          {props.state.agents.map((agent) => <option key={agent.id} value={agent.id}>@{agent.name}</option>)}
        </select>
        <textarea className="input grow" rows={2} value={props.draft} onChange={(event) => props.setDraft(event.target.value)} onKeyDown={(event) => { if (event.key === "Enter" && !event.shiftKey) { event.preventDefault(); props.send(); } }} placeholder="Message the room… Enter to send, Shift+Enter for a new line" />
        <button className="btn primary" disabled={props.busy || !props.draft.trim() || !props.state.agents.length || !props.state.isAvailable} onClick={props.send}>Send</button>
      </footer>
    </section>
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
  answerPrompt: (agent: Agent, prompt: PendingPrompt) => Promise<void>;
  run: (action: () => Promise<unknown>) => Promise<void>;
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
    {!props.available && <div className="engine-notice" role="status"><b>Agent offline.</b> Reconnect the active engine to continue this conversation.</div>}
    <div className="chat-thread">
      {!props.messages.length && <div className="empty">Session ready. Say hello below.</div>}
      {props.messages.map((message) => <RoomMessage key={message.id} message={message} agents={[props.agent]} states={props.states} />)}
      {isDeliveryActive(active) && <TypingIndicator agent={props.agent} />}
      {props.agent.pending.prompts.map((prompt) => <section className="perm-card" key={prompt.requestId}>
        <div className="perm-head"><span className="pill soft">Question</span><b>{prompt.requiresEngineUi ? "Engine UI required" : prompt.questions.map((item) => item.question).join(" · ")}</b></div>
        {!prompt.requiresEngineUi && <button className="btn primary" onClick={() => void props.answerPrompt(props.agent, prompt)}>Answer</button>}
      </section>)}
      {props.agent.pending.approvals.map((approval) => <section className="perm-card" key={approval.requestId}>
        <div className="perm-head"><span className="pill soft">Permission needed</span><b>{approval.kind ?? "Approval"}</b></div>
        <pre className="code perm-detail">{approval.command ?? approval.reason ?? approval.permissionsJson ?? "Review requested"}</pre>
        <div className="row wrap"><button className="btn primary" onClick={() => void props.run(() => api.approval(props.agent.id, approval.requestId, true))}>Allow</button><button className="btn" onClick={() => void props.run(() => api.approval(props.agent.id, approval.requestId, false))}>Deny</button></div>
      </section>)}
    </div>
    <footer className="composer">
      <textarea className="input grow" rows={2} value={props.draft} onChange={(event) => props.setDraft(event.target.value)} onKeyDown={(event) => { if (event.key === "Enter" && !event.shiftKey) { event.preventDefault(); props.send(); } }} placeholder={`Message @${props.agent.name}…`} />
      <button className="btn primary" disabled={props.busy || !props.draft.trim() || !props.available} onClick={props.send}>Send</button>
    </footer>
  </div>;
}

function AgentsView(props: {
  state: AppState;
  selectedId: string;
  onSelect: (id: string) => void;
  framing: Framing;
  setFraming: (value: Framing) => void;
  leadFraming: Framing;
  setLeadFraming: (value: Framing) => void;
  leadDirty: React.MutableRefObject<boolean>;
  busy: boolean;
  hasCapability: (name: string) => boolean;
  run: (action: () => Promise<unknown>) => Promise<void>;
}) {
  const selected = props.state.agents.find((agent) => agent.id === props.selectedId) ?? props.state.agents[0];
  const lifecycle = props.hasCapability("AgentLifecycle");
  const modelSettings = props.hasCapability("ModelSettings");
  const [creating, setCreating] = useState(false);
  const [name, setName] = useState("");
  const [workingDirectory, setWorkingDirectory] = useState("");
  const [provider, setProvider] = useState("");
  const [model, setModel] = useState("");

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
    await props.run(async () => {
      const info = creating
        ? await api.createAgent(request())
        : selected
          ? await api.updateAgent(selected.id, request())
          : null;
      if (info) {
        props.onSelect(info.id);
        setCreating(false);
      }
    });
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
        <div><span className="label">Profiles</span><h2>{props.state.agents.length} agents</h2></div>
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
        {props.state.agents.map((agent) => <button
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
        {!props.state.agents.length && <div className="agent-list-empty">No agents are available from the active engine.</div>}
      </div>
      <div className="agent-engine-note">
        <span className={`live ${props.state.isAvailable ? "on" : ""}`}><i className="dot" />{props.state.isAvailable ? "Engine connected" : "Engine offline"}</span>
        <span>Runtime lifecycle is owned by {props.state.engineId}.</span>
      </div>
    </aside>
    <section className="agents-workspace">
      <header className="agents-heading">
        <div><h1>Agents</h1><p>Profiles, runtime, and Quixote-owned prompt framing.</p></div>
        {!creating && selected && <StatusPill agent={selected} available={props.state.isAvailable} hasLifecycle={lifecycle} />}
      </header>
      {!creating && !selected && <div className="card agent-empty">No engine agents are available to edit.</div>}
      {(creating || selected) && <article className="card agent-profile-card">
        <header className="agent-profile-head">
          <Avatar agent={creating ? undefined : selected} size={52} />
          <div className="grow">
            <span className="label">{creating ? "New profile" : "Selected profile"}</span>
            <h2>{creating ? "Create agent" : selected?.name}</h2>
            <p>{creating ? "Quixote will own this agent's framing after creation." : selected?.detail || "No profile description reported by the engine."}</p>
          </div>
        </header>
        {!creating && selected && <div className="agent-metadata">
          <div><span>Role</span><b>{selected.role || "Not reported"}</b></div>
          <div><span>Runtime</span><b>{selected.runtimeState || "Unknown"}</b></div>
          <div><span>Provider / model</span><b>{[selected.provider, selected.model].filter(Boolean).join(" · ") || "Managed by active engine"}</b></div>
          <div><span>Working directory</span><b className="mono breakable">{selected.workingDirectory || "Not reported"}</b></div>
        </div>}
        <div className="agent-form-section">
          <div className="section-heading"><div><h3>{creating ? "Agent profile" : "Profile & runtime"}</h3><p>Runtime fields are sent through the engine lifecycle contract.</p></div></div>
          {lifecycle && <div className="lifecycle-grid">
            <label className="field"><span className="label">Name</span><input className="input" value={name} onChange={(event) => setName(event.target.value)} /></label>
            <label className="field"><span className="label">Working directory</span><input className="input mono" placeholder="Not required" value={workingDirectory} onChange={(event) => setWorkingDirectory(event.target.value)} /></label>
            {modelSettings && <>
              <label className="field"><span className="label">Provider</span><input className="input" placeholder="Engine managed" value={provider} onChange={(event) => setProvider(event.target.value)} /></label>
              <label className="field"><span className="label">Model</span><input className="input" placeholder="Engine default" value={model} onChange={(event) => setModel(event.target.value)} /></label>
            </>}
          </div>}
          <div className="framing-divider"><span>Quixote prompt framing</span></div>
          <label className="field"><span className="label">Role</span><input className="input" placeholder="worker" value={props.framing.role ?? ""} onChange={(event) => props.setFraming({ ...props.framing, role: event.target.value })} /></label>
          <label className="field"><span className="label">System prompt</span><textarea className="input framing-system" rows={7} value={props.framing.systemPrompt} onChange={(event) => props.setFraming({ ...props.framing, systemPrompt: event.target.value })} /></label>
          <label className="field"><span className="label">Instructions</span><textarea className="input" rows={5} value={props.framing.instructions ?? ""} onChange={(event) => props.setFraming({ ...props.framing, instructions: event.target.value })} /></label>
          <div className="agent-actions">
            <div className="row wrap">
              {lifecycle
                ? <button className="btn primary" disabled={props.busy || !name.trim() || !props.framing.systemPrompt.trim()} onClick={() => void saveLifecycle()}>{creating ? "Create agent" : "Save agent"}</button>
                : selected && <button className="btn primary" disabled={props.busy || !props.framing.systemPrompt.trim()} onClick={() => void props.run(() => api.framing(selected.id, props.framing))}>Save framing</button>}
              {!creating && selected && lifecycle && <><button className="btn" disabled={props.busy} onClick={start}>Start</button><button className="btn" disabled={props.busy} onClick={stop}>Stop</button></>}
              {!creating && selected && props.hasCapability("ClearContext") && <button className="btn" onClick={() => void props.run(() => api.clear(selected.id))}>Clear context</button>}
            </div>
            {!creating && selected && lifecycle && <button className="btn danger" disabled={props.busy} onClick={remove}>Delete</button>}
          </div>
        </div>
      </article>}
      <section className="card lead-framing-card">
        <div className="section-heading"><div><span className="label">Quixote</span><h2>Lead framing</h2></div><span className="pill soft">Local UI ownership</span></div>
        <label className="field"><span className="label">System prompt</span><textarea className="input framing-system" rows={6} value={props.leadFraming.systemPrompt} onChange={(event) => { props.setLeadFraming({ ...props.leadFraming, systemPrompt: event.target.value }); props.leadDirty.current = true; }} /></label>
        <label className="field"><span className="label">Instructions</span><textarea className="input" rows={4} value={props.leadFraming.instructions ?? ""} onChange={(event) => { props.setLeadFraming({ ...props.leadFraming, instructions: event.target.value }); props.leadDirty.current = true; }} /></label>
        <button className="btn primary" onClick={() => void props.run(async () => { props.setLeadFraming(await api.leadFraming(props.leadFraming)); props.leadDirty.current = false; })}>Save lead framing</button>
      </section>
    </section>
  </div>;
}

function MarketplaceTab(props: {
  state: AppState;
  hasCapability: (name: string) => boolean;
  run: (action: () => Promise<unknown>) => Promise<void>;
  query: string;
}) {
  const supported = props.hasCapability("Marketplace")
    || props.hasCapability("McpMarketplace");
  const [catalog, setCatalog] = useState<MarketplaceListing[]>([]);
  const [servers, setServers] = useState<MarketplaceServer[]>([]);
  const [loading, setLoading] = useState(false);
  const [selectedAgentIds, setSelectedAgentIds] = useState<string[]>([]);

  useEffect(() => {
    if (!supported) return;
    let current = true;
    setLoading(true);
    Promise.all([api.marketplaceCatalog(props.query), api.marketplaceServers()])
      .then(([catalogResult, serversResult]) => {
        if (!current) return;
        setCatalog(catalogResult.items);
        setServers(serversResult.items);
      })
      .catch(() => {
        if (current) {
          setCatalog([]);
          setServers([]);
        }
      })
      .finally(() => current && setLoading(false));
    return () => { current = false; };
  }, [supported, props.query, props.state.engineId]);

  const toggleAgent = (id: string) => setSelectedAgentIds((current) =>
    current.includes(id) ? current.filter((value) => value !== id) : [...current, id]);

  if (!supported) {
    return <div className="marketplace-unavailable">
      <div className="marketplace-symbol">◇</div>
      <h2>Marketplace is not available for {props.state.engineId} yet</h2>
      <p>Quixote will show catalog and installed-server controls only after the active engine advertises a marketplace capability and a secret-safe bridge contract.</p>
      <div className="capability-list">
        <span className="pill soft">Catalog</span>
        <span className="pill soft">Installed servers</span>
        <span className="pill soft">Agent assignment</span>
        <span className="pill soft">Connection test</span>
        <span className="pill soft">OAuth stays in engine UI</span>
      </div>
    </div>;
  }

  return <>
    <section className="marketplace-agents">
      <span className="label">Assign to agents</span>
      <div className="row wrap">
        {props.state.agents.map((agent) => <button
          className={`pill action ${selectedAgentIds.includes(agent.id) ? "on" : ""}`}
          key={agent.id}
          onClick={() => toggleAgent(agent.id)}
        >@{agent.name}</button>)}
      </div>
    </section>
    <div className="marketplace-grid">
      <section className="marketplace-section">
        <div className="section-heading"><h2>Discover</h2><span className="muted small">{loading ? "Loading…" : `${catalog.length} integrations`}</span></div>
        <div className="listing-grid">
          {catalog.map((listing) => <article className="listing-card" key={listing.listingId}>
            <div className="listing-icon">{listing.name.slice(0, 1).toUpperCase()}</div>
            <div><h2>{listing.name}</h2><p className="muted small">{listing.description}</p></div>
            <div className="listing-meta"><span className="pill soft">{listing.transport}</span>{listing.requiredFields.map((field) => <span className="pill soft" key={field}>{field}</span>)}</div>
            <button className="btn primary" disabled={Boolean(listing.installedServerId)} onClick={() => void props.run(() => api.installMarketplaceItem(listing.listingId, selectedAgentIds))}>{listing.installedServerId ? "Installed" : "Install"}</button>
          </article>)}
          {!loading && catalog.length === 0 && <div className="empty compact">No integrations match this search.</div>}
        </div>
      </section>
      <section className="marketplace-section installed">
        <div className="section-heading"><h2>Installed</h2><span className="muted small">{servers.length} servers</span></div>
        {servers.map((server) => <article className="server-card" key={server.id}>
          <div className="row between">
            <div><b>{server.name}</b><div className="muted small">{server.transport} · {server.connectionState}</div></div>
            <ConnectionPill enabled={server.enabled} />
          </div>
          {server.lastTestResult && <p className="muted small">{server.lastTestResult}</p>}
          <div className="row wrap">
            <button className="btn small" onClick={() => void props.run(() => api.testMarketplaceServer(server.id))}>Test</button>
            <button className="btn small" onClick={() => void props.run(() => api.updateMarketplaceAssignment(server.id, !server.enabled, selectedAgentIds))}>{server.enabled ? "Update assignment" : "Enable"}</button>
            <button className="btn small danger" onClick={() => void props.run(() => api.disableMarketplaceServer(server.id))}>Disable</button>
          </div>
        </article>)}
        {!loading && servers.length === 0 && <div className="empty compact">No MCP servers installed.</div>}
      </section>
    </div>
  </>;
}

function McpManager(props: {
  state: AppState;
  hasCapability: (name: string) => boolean;
  run: (action: () => Promise<unknown>) => Promise<void>;
}) {
  const supported = props.hasCapability("McpManagement")
    || props.hasCapability("McpManager");
  const marketplaceSupported = props.hasCapability("Marketplace")
    || props.hasCapability("McpMarketplace");
  const [subTab, setSubTab] = useState<"servers" | "marketplace">("servers");
  const [servers, setServers] = useState<McpServer[]>([]);
  const [loading, setLoading] = useState(false);
  const [editing, setEditing] = useState<McpServerConfig | null>(null);
  const [query, setQuery] = useState("");

  useEffect(() => {
    if (!marketplaceSupported && subTab === "marketplace") setSubTab("servers");
  }, [marketplaceSupported, subTab]);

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
          placeholder={subTab === "marketplace" ? "Search marketplace…" : "Search MCP servers…"}
          value={query}
          onChange={(event) => setQuery(event.target.value)}
          disabled={subTab === "marketplace" ? !marketplaceSupported : !supported}
        />
        {subTab === "servers" && <button className="btn primary" aria-expanded={Boolean(editing)} disabled={!supported} onClick={() => editing ? setEditing(null) : startNew()}>
          {editing ? "Close form" : "+ Add server"}
        </button>}
      </div>
    </header>
    <div className="mcp-subtabs" role="tablist" aria-label="MCP Manager views">
      <button role="tab" aria-selected={subTab === "servers"} className={`subtab ${subTab === "servers" ? "active" : ""}`} onClick={() => setSubTab("servers")}>MCP Servers</button>
      {marketplaceSupported && <button role="tab" aria-selected={subTab === "marketplace"} className={`subtab ${subTab === "marketplace" ? "active" : ""}`} onClick={() => setSubTab("marketplace")}>Marketplace</button>}
      {!marketplaceSupported && <span className="subtab-note">Marketplace requires the OpenBot engine.</span>}
    </div>
    {subTab === "marketplace" ? (
      <MarketplaceTab state={props.state} hasCapability={props.hasCapability} run={props.run} query={query} />
    ) : !supported ? (
      <div className="marketplace-unavailable">
        <div className="marketplace-symbol">M</div>
        <h2>MCP management is not advertised by {props.state.engineId} yet</h2>
        <p>The UI is ready for cataloging MCP servers, descriptions, logos, assignments, enable/disable, and connection tests. The active engine must expose `McpManagement` next.</p>
      </div>
    ) : <div className={`mcp-layout ${editing ? "editing" : ""}`}>
      <section className="mcp-list">
        {loading && <p className="muted">Loading MCP servers…</p>}
        {!loading && filtered.length === 0 && <div className="empty compact">No MCP servers match.</div>}
        <div className="mcp-list-heading"><span>{filtered.length} configured server{filtered.length === 1 ? "" : "s"}</span><span className="muted">Status reflects saved engine configuration.</span></div>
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
              {props.hasCapability("McpTest") && <button className="btn small" onClick={() => {
                void props.run(async () => { await api.testMcpServer(server.id); await reload(); });
              }}>Test</button>}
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
          <p className="muted small">Do not enter tokens, keys, passwords, headers, or environment secrets here. Credential setup stays in {props.state.engineId}&apos;s secure MCP setup flow.</p>
          <div className="row wrap"><button className="btn primary" disabled={!editing.name.trim() || !editing.endpoint.trim()} onClick={save}>{editing.id ? "Save" : "Add server"}</button><button className="btn" onClick={() => setEditing(null)}>Cancel</button></div>
      </aside>}
    </div>}
  </div>;
}

function McpLogo({ server, size }: { server: McpServer; size: number }) {
  const [failed, setFailed] = useState(false);
  if (server.logoUrl && !failed) {
    return <img className="mcp-logo" width={size} height={size} src={server.logoUrl} alt={`${server.name} logo`} onError={() => setFailed(true)} />;
  }
  const mark = server.name.toLowerCase().includes("github")
      ? "GH"
      : server.name.toLowerCase().includes("postgres")
        ? "PG"
        : server.name.slice(0, 2).toUpperCase() || "MC";
  return <span className={`mcp-logo fallback ${mark.toLowerCase()}`} style={{ width: size, height: size }}>{mark}</span>;
}



function HealthView({ state }: { state: AppState }) {
  const [serverCount, setServerCount] = useState<number | null>(null);
  const [serverError, setServerError] = useState("");
  const mcpSupported = state.capabilityNames.includes("McpManagement") || state.capabilityNames.includes("McpManager");
  const marketplaceSupported = state.capabilityNames.includes("Marketplace") || state.capabilityNames.includes("McpMarketplace");
  const hasLifecycle = state.capabilityNames.includes("AgentLifecycle");
  const canCountServers = mcpSupported || marketplaceSupported;
  useEffect(() => {
    if (!canCountServers || !state.isAvailable) {
      setServerCount(null);
      setServerError("");
      return;
    }
    let current = true;
    setServerCount(null);
    setServerError("");
    const request = mcpSupported ? api.mcpServers() : api.marketplaceServers();
    request
      .then((result) => current && setServerCount(result.items.length))
      .catch((cause) => {
        if (!current) return;
        setServerCount(null);
        setServerError(cause instanceof Error ? cause.message : String(cause));
      });
    return () => { current = false; };
  }, [canCountServers, mcpSupported, state.isAvailable, state.engineId]);
  const availableAgents = state.agents.filter((agent) => agentStatus(agent, state.isAvailable, hasLifecycle) !== "offline").length;
  const diagnostics = [
    state.error ? { tone: "danger", title: "Engine error", detail: state.error } : null,
    serverError ? { tone: "danger", title: "MCP diagnostics", detail: serverError } : null,
    ...state.deliveryStates.slice().reverse().slice(0, 8).map((delivery) => ({
      tone: delivery.error ? "danger" : delivery.status === "Completed" ? "ready" : "working",
      title: delivery.error ? "Delivery failed" : `Delivery ${delivery.status.toLowerCase()}`,
      detail: delivery.error || delivery.turnId || delivery.id,
    })),
  ].filter((item): item is { tone: string; title: string; detail: string } => Boolean(item));
  return <div className="health enter">
    <header className="topbar"><div><h1>Health</h1><div className="muted small">Local host, engine capabilities, and current diagnostics.</div></div><span className={`pill status ${state.isAvailable ? "ready" : "offline"}`}><i className="dot" />{state.isAvailable ? "available" : "offline"}</span></header>
    <main className="health-content">
      <section className="card health-summary">
        <div className="health-engine">
          <span className="label">Active engine</span>
          <h2>{state.engineId === "openbot" ? "OpenBot" : "GroupChAIt"}</h2>
          <code className="mono breakable">{state.engineId === "groupchait" ? state.groupChAItBaseUrl : "Local bridge discovery"}</code>
        </div>
        <div className="health-stat-grid">
          <div><span>Agents</span><b>{availableAgents}<small> / {state.agents.length}</small></b></div>
          <div><span>MCP servers</span><b>{canCountServers ? (serverError ? "—" : serverCount ?? "…") : "—"}</b></div>
          <div><span>Pending</span><b>{state.agents.reduce((sum, agent) => sum + pendingCount(agent), 0)}</b></div>
          <div><span>Retained messages</span><b>{state.messages.length}</b></div>
        </div>
        <div className="health-capabilities">
          <span className="label">Capabilities</span>
          <div className="capability-list">{state.capabilityNames.length ? state.capabilityNames.map((name) => <span className="pill soft" key={name}>{name}</span>) : <span className="muted small">None reported</span>}</div>
        </div>
      </section>
      <section className="card diagnostics-card">
        <div className="section-heading"><div><span className="label">Live events</span><h2>Diagnostics feed</h2></div><span className="muted small">{diagnostics.length} recent</span></div>
        <div className="diagnostics-feed">
          {diagnostics.map((item, index) => <article className="diagnostic-item" key={`${item.title}-${index}`}>
            <i className={`diagnostic-dot ${item.tone}`} />
            <div><b>{item.title}</b><span className="mono breakable">{item.detail}</span></div>
          </article>)}
          {!diagnostics.length && <div className="diagnostics-empty"><i className="diagnostic-dot ready" /><div><b>No diagnostics to report</b><span>The local host and active engine have not reported an error or delivery event.</span></div></div>}
        </div>
      </section>
      <section className="card agent-health-card">
        <div className="section-heading"><div><span className="label">Roster</span><h2>Agent lifecycle</h2></div><span className="muted small">{availableAgents} available</span></div>
        <div className="agent-health-list">
          {state.agents.map((agent) => <div className="agent-health-row" key={agent.id}>
            <Avatar agent={agent} size={30} /><div className="grow"><b>{agent.name}</b><span>{agent.role || "No role reported"}</span></div><StatusPill agent={agent} available={state.isAvailable} hasLifecycle={hasLifecycle} />
          </div>)}
          {!state.agents.length && <div className="empty compact">No agents are available from the active engine.</div>}
        </div>
      </section>
    </main>
  </div>;
}

function RoomMessage({ message, agents, states }: { message: Message; agents: Agent[]; states: Map<string, DeliveryState> }) {
  const agent = agents.find((item) => item.id === message.agentId);
  const deliveries = message.deliveries.map((receipt) => states.get(receipt.id) ?? receipt);
  const answers = deliveries.flatMap((delivery) => "answer" in delivery && delivery.answer ? [delivery.answer] : []);
  const time = new Date(message.createdAt).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
  return <>
    <article className="bubble user" aria-label={`Message to ${agent?.name ?? message.agentId}`}>
      <div className="bubble-text">{message.text}</div>
      <div className="bubble-time">You · {time}</div>
    </article>
    {answers.map((answer, index) => <article className="bubble agent room-message" key={`${message.id}-${index}`} style={{ "--accent": accent(message.agentId) } as CSSProperties} aria-label={`Reply from ${agent?.name ?? message.agentId}`}>
      <Avatar agent={agent} size={32} />
      <div className="bubble-main">
        <div className="message-author">{agent?.name ?? message.agentId}<span>Completed</span></div>
        <div className="bubble-text"><HtmlMessageContent text={answer} /></div>
        <div className="bubble-time">{time}</div>
      </div>
    </article>)}
    {deliveries.map((delivery) => "error" in delivery && delivery.error
      ? <div className="banner error" key={delivery.id}>{delivery.error}</div>
      : null)}
  </>;
}

function Avatar({ agent, size }: { agent?: Agent; size: number }) {
  const name = agent?.name ?? "Q";
  return <span className="avatar" style={{ "--accent": accent(agent?.id ?? "quixote"), width: size, height: size } as CSSProperties}>{name.slice(0, 2).toUpperCase()}</span>;
}
function StatusPill({ agent, available, hasLifecycle = true }: { agent: Agent; available: boolean; hasLifecycle?: boolean }) {
  const status = agentStatus(agent, available, hasLifecycle);
  return <span className={`pill status ${status}`}><i className="dot" />{status}</span>;
}
function ConnectionPill({ enabled }: { enabled: boolean }) {
  return <span className={`pill status ${enabled ? "ready" : "offline"}`}><i className="dot" />{enabled ? "enabled" : "disabled"}</span>;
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
  for (const message of [...messages].reverse().filter((item) => item.agentId === agentId)) {
    for (const receipt of message.deliveries) {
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
  return <div className="typing-indicator" aria-live="polite" aria-label={`${agent.name} is working`}>
    <Avatar agent={agent} size={28} />
    <span>{agent.name} is working</span>
    <span className="typing-dots" aria-hidden="true"><i /><i /><i /></span>
  </div>;
}
function accent(seed: string) {
  const colors = ["#6b7566", "#8d7865", "#9b624c", "#777f75", "#9a8c7b", "#6f7a7a"];
  return colors[Array.from(seed).reduce((sum, char) => sum + char.charCodeAt(0), 0) % colors.length] ?? colors[0]!;
}
