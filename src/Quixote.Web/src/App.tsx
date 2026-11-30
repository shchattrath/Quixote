import { useEffect, useMemo, useRef, useState, type CSSProperties, type FormEvent } from "react";
import { api } from "./api";
import type { Agent, AppState, DeliveryState, Framing, Message, PendingPrompt } from "./types";

type Tab = "room" | "agents" | "health";

const EMPTY: AppState = {
  engineId: "openbot",
  capabilityNames: [],
  groupChAItBaseUrl: "http://127.0.0.1:5178",
  isAvailable: false,
  error: null,
  lead: { name: "Quixote", role: "Lead", identity: "Owl", framing: { systemPrompt: "", role: "Lead", instructions: "" } },
  agents: [],
  notes: [],
  deliveryStates: [],
  messages: [],
};

export default function App() {
  const [state, setState] = useState(EMPTY);
  const [tab, setTab] = useState<Tab>("room");
  const [selectedId, setSelectedId] = useState("");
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

  const selected = state.agents.find((agent) => agent.id === selectedId) ?? state.agents[0];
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
      setSelectedId((current) =>
        current && next.agents.some((agent) => agent.id === current)
          ? current
          : next.agents[0]?.id ?? "");
      setError("");
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
    }
  }

  useEffect(() => {
    void refresh();
    const timer = window.setInterval(() => void refresh(), 4000);
    return () => window.clearInterval(timer);
  }, []);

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
      setSelectedId(next.agents[0]?.id ?? "");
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
    () => selected ? state.messages.filter((message) => message.agentId === selected.id) : [],
    [selected?.id, state.messages],
  );

  return (
    <div className="shell">
      <nav className="nav">
        <div className="brand"><span className="logo" />Quixote<span className="brand-role">Lead owl</span></div>
        <div className="tabs" role="tablist">
          {(["room", "agents", "health"] as Tab[]).map((item) => (
            <button
              key={item}
              className={`tab ${tab === item && !selectedId ? "active" : ""}`}
              onClick={() => { setTab(item); setSelectedId(""); }}
            >
              {item[0].toUpperCase() + item.slice(1)}
            </button>
          ))}
        </div>
        <div className="direct">
          <div className="rail-title">Direct chats</div>
          {state.agents.map((agent) => (
            <button
              className={`nav-item ${selectedId === agent.id ? "active" : ""}`}
              style={{ "--accent": accent(agent.id) } as CSSProperties}
              key={agent.id}
              onClick={() => { setSelectedId(agent.id); setTab("room"); }}
            >
              <Avatar agent={agent} size={24} />
              <span className="ellipsis grow">@{agent.name}</span>
              {pendingCount(agent) > 0 && <span className="perm-badge">!{pendingCount(agent)}</span>}
              <i className="status-dot idle" />
            </button>
          ))}
        </div>
        <div className="engine-control">
          <label>Engine
            <select value={state.engineId} disabled={busy} onChange={(event) => void switchEngine(event.target.value)}>
              <option value="openbot">OpenBot</option>
              <option value="groupchait">GroupChAIt</option>
            </select>
          </label>
          {state.engineId === "groupchait" && <div className="engine-url">
            <input className="input mono" value={baseUrl} onChange={(event) => { setBaseUrl(event.target.value); baseUrlDirty.current = true; }} />
            <button className="btn small" onClick={() => void switchEngine("groupchait")}>Apply</button>
          </div>}
          <span className={`live ${state.isAvailable ? "on" : ""}`}><i className="dot" />{state.isAvailable ? `${state.engineId} connected` : "Offline"}</span>
          {state.error && <p className="error-text small">{state.error}</p>}
        </div>
      </nav>

      <main className="view-col">
        {error && <div className="global-error" role="alert">{error}<button onClick={() => setError("")}>Dismiss</button></div>}
        <div className="view" key={selectedId || tab}>
          {selectedId && selected
            ? <DirectChat
                agent={selected}
                messages={chatMessages}
                states={states}
                draft={draft}
                setDraft={setDraft}
                busy={busy}
                hasCapability={hasCapability}
                send={() => void sendMessage(selected.id)}
                clear={() => selected && void run(() => api.clear(selected.id))}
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
                    onSelect={setSelectedId}
                    framing={framing}
                    setFraming={setFraming}
                    leadFraming={leadFraming}
                    setLeadFraming={setLeadFraming}
                    leadDirty={leadDirty}
                    busy={busy}
                    hasCapability={hasCapability}
                    run={run}
                  />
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
  useEffect(() => {
    list.current?.scrollTo({ top: list.current.scrollHeight, behavior: "smooth" });
  }, [props.messages.length, props.states.size]);
  return <div className="room">
    <aside className="roster">
      <div className="rail-title">Agents</div>
      {props.state.agents.map((agent) => (
        <div className="roster-item" style={{ "--accent": accent(agent.id) } as CSSProperties} key={agent.id}>
          <Avatar agent={agent} size={36} />
          <div className="roster-main">
            <div className="roster-name"><b>@{agent.name}</b><StatusPill ready={props.state.isAvailable} /></div>
            <div className="small muted">{pendingCount(agent)} pending · {agent.pending.handoffs.length} handoff</div>
          </div>
        </div>
      ))}
      {!props.state.agents.length && <p className="muted small pad">No agents are available from the active engine.</p>}
    </aside>
    <section className="room-main">
      <header className="topbar">
        <div><h1>Room</h1><div className="muted small">{props.state.agents.length} connected through {props.state.engineId}</div></div>
        <button className={`pill action ${props.notesOpen ? "on" : ""}`} onClick={() => props.setNotesOpen(!props.notesOpen)}>📌 Shared Notes <span className="count">{props.state.notes.length}</span></button>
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
      <div className="timeline" ref={list}>
        {!props.messages.length && <div className="empty">Quiet in here. Say hi to your agents below.</div>}
        {props.messages.map((message) => <RoomMessage key={message.id} message={message} agents={props.state.agents} states={props.states} />)}
      </div>
      <footer className="composer">
        <select className="input target" aria-label="Send to" value={props.target} onChange={(event) => props.setTarget(event.target.value)}>
          <option value="everyone">Everyone</option>
          {props.state.agents.map((agent) => <option key={agent.id} value={agent.id}>@{agent.name}</option>)}
        </select>
        <textarea className="input grow" rows={2} value={props.draft} onChange={(event) => props.setDraft(event.target.value)} onKeyDown={(event) => { if (event.key === "Enter" && !event.shiftKey) { event.preventDefault(); props.send(); } }} placeholder="Message the room… Enter to send, Shift+Enter for a new line" />
        <button className="btn primary" disabled={props.busy || !props.draft.trim() || !props.state.agents.length} onClick={props.send}>Send</button>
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
  hasCapability: (name: string) => boolean;
  send: () => void;
  clear: () => void;
  answerPrompt: (agent: Agent, prompt: PendingPrompt) => Promise<void>;
  run: (action: () => Promise<unknown>) => Promise<void>;
}) {
  return <div className="agent-chat" style={{ "--accent": accent(props.agent.id) } as CSSProperties}>
    <header className="topbar chat-head">
      <div className="row chat-id"><Avatar agent={props.agent} size={38} /><div><h1>@{props.agent.name}</h1><span className="state-pill idle"><i className="dot" />Ready</span></div></div>
      {props.hasCapability("ClearContext") && <button className="btn danger" onClick={props.clear}>Clear context</button>}
    </header>
    <div className="chat-thread">
      {!props.messages.length && <div className="empty">Session ready. Say hello below.</div>}
      {props.messages.map((message) => <RoomMessage key={message.id} message={message} agents={[props.agent]} states={props.states} direct />)}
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
      <button className="btn primary" disabled={props.busy || !props.draft.trim()} onClick={props.send}>Send</button>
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
  return <div className="agents">
    <aside className="roster">
      <div className="rail-title">Profiles</div>
      {props.state.agents.map((agent) => <button className={`nav-item ${selected?.id === agent.id ? "active" : ""}`} style={{ "--accent": accent(agent.id) } as CSSProperties} key={agent.id} onClick={() => props.onSelect(agent.id)}><Avatar agent={agent} size={30} /><b>@{agent.name}</b><i className="dot accent" /></button>)}
    </aside>
    <section className="editor enter">
      <header className="editor-head"><Avatar agent={selected} size={48} /><div><h1>{selected ? `@${selected.name}` : "Agents"}</h1><div className="muted small">Quixote-owned framing and engine capabilities</div></div></header>
      {!selected && <div className="empty">No engine agents are available to edit.</div>}
      {selected && <>
        <label className="field"><span className="label">Role</span><input className="input" value={props.framing.role ?? ""} onChange={(event) => props.setFraming({ ...props.framing, role: event.target.value })} /></label>
        <label className="field"><span className="label">System prompt</span><textarea className="input" rows={7} value={props.framing.systemPrompt} onChange={(event) => props.setFraming({ ...props.framing, systemPrompt: event.target.value })} /></label>
        <label className="field"><span className="label">Instructions</span><textarea className="input" rows={5} value={props.framing.instructions ?? ""} onChange={(event) => props.setFraming({ ...props.framing, instructions: event.target.value })} /></label>
        <button className="btn primary" disabled={props.busy || !props.framing.systemPrompt.trim()} onClick={() => void props.run(() => api.framing(selected.id, props.framing))}>Save framing</button>
        {props.hasCapability("ClearContext") && <button className="btn" onClick={() => void props.run(() => api.clear(selected.id))}>Clear context</button>}
      </>}
      <section className="card connection">
        <h2>Quixote lead framing</h2>
        <label className="field"><span className="label">System prompt</span><textarea className="input" rows={6} value={props.leadFraming.systemPrompt} onChange={(event) => { props.setLeadFraming({ ...props.leadFraming, systemPrompt: event.target.value }); props.leadDirty.current = true; }} /></label>
        <label className="field"><span className="label">Instructions</span><textarea className="input" rows={4} value={props.leadFraming.instructions ?? ""} onChange={(event) => { props.setLeadFraming({ ...props.leadFraming, instructions: event.target.value }); props.leadDirty.current = true; }} /></label>
        <button className="btn primary" onClick={() => void props.run(async () => { props.setLeadFraming(await api.leadFraming(props.leadFraming)); props.leadDirty.current = false; })}>Save lead framing</button>
      </section>
    </section>
  </div>;
}

function HealthView({ state }: { state: AppState }) {
  return <div className="health enter">
    <header className="topbar"><div><h1>Health</h1><div className="muted small">Live status of the Quixote local host</div></div></header>
    <div className="cards">
      <Card title="Host" tone={state.isAvailable ? "ok" : "bad"}><div className="value">{state.isAvailable ? "Ready" : "Unavailable"}</div><p className="muted small">{state.error ?? "Listening to the active engine."}</p></Card>
      <Card title="Active engine"><div className="value">{state.engineId}</div><code className="mono small muted breakable">{state.groupChAItBaseUrl}</code></Card>
      <Card title="Connected agents"><div className="value">{state.agents.length}</div></Card>
      <Card title="Pending attention"><div className="value">{state.agents.reduce((sum, agent) => sum + pendingCount(agent), 0)}</div></Card>
      <Card title="Advertised capabilities"><div className="capability-list">{state.capabilityNames.map((name) => <span className="pill soft" key={name}>{name}</span>)}</div></Card>
      <Card title="Quixote-owned state"><div className="muted small">{state.notes.length} shared notes · {state.messages.length} retained messages</div></Card>
    </div>
    <section className="card table-card">
      <div className="label">Agents</div>
      <table><thead><tr><th>Agent</th><th>Pending</th><th>Framing</th><th>Engine</th></tr></thead><tbody>
        {state.agents.map((agent) => <tr key={agent.id}><td><span className="row tight"><Avatar agent={agent} size={24} /><b>@{agent.name}</b></span></td><td>{pendingCount(agent)}</td><td>{agent.framing.role ?? "—"}</td><td>{state.engineId}</td></tr>)}
      </tbody></table>
    </section>
  </div>;
}

function Card({ title, children, tone }: { title: string; children: React.ReactNode; tone?: "ok" | "bad" }) {
  return <section className={`card health-card ${tone ?? ""}`}><div className="label">{title}</div>{children}</section>;
}

function RoomMessage({ message, agents, states, direct = false }: { message: Message; agents: Agent[]; states: Map<string, DeliveryState>; direct?: boolean }) {
  const agent = agents.find((item) => item.id === message.agentId);
  const deliveries = message.deliveries.map((receipt) => states.get(receipt.id) ?? receipt);
  const answers = deliveries.flatMap((delivery) => "answer" in delivery && delivery.answer ? [delivery.answer] : []);
  return <>
    <article className={`bubble user ${direct ? "" : "room-message"}`}><div className="bubble-text">{message.text}</div><div className="muted small bubble-time">{new Date(message.createdAt).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" })} · @{agent?.name ?? message.agentId}</div></article>
    {answers.map((answer, index) => <article className="bubble agent room-message" key={`${message.id}-${index}`} style={{ "--accent": accent(message.agentId) } as CSSProperties}><Avatar agent={agent} size={30} /><div className="bubble-main"><div className="bubble-text">{answer}</div><div className="muted small bubble-time">@{agent?.name ?? message.agentId} · completed</div></div></article>)}
    {deliveries.map((delivery) => "error" in delivery && delivery.error
      ? <div className="banner error" key={delivery.id}>{delivery.error}</div>
      : null)}
  </>;
}

function Avatar({ agent, size }: { agent?: Agent; size: number }) {
  const name = agent?.name ?? "Q";
  return <span className="avatar" style={{ "--accent": accent(agent?.id ?? "quixote"), width: size, height: size } as CSSProperties}>{name.slice(0, 2).toUpperCase()}</span>;
}
function StatusPill({ ready }: { ready: boolean }) {
  return <span className={`pill status ${ready ? "ready" : "offline"}`}><i className="dot" />{ready ? "ready" : "offline"}</span>;
}
function pendingCount(agent: Agent) {
  return agent.pending.prompts.length + agent.pending.approvals.length + agent.pending.handoffs.length;
}
function accent(seed: string) {
  const colors = ["#6366f1", "#10b981", "#ec4899", "#f59e0b", "#06b6d4", "#8b5cf6"];
  return colors[Array.from(seed).reduce((sum, char) => sum + char.charCodeAt(0), 0) % colors.length] ?? colors[0]!;
}
