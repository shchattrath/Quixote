import { useEffect, useMemo, useRef, useState } from "react";
import { api } from "./api";
import type { Agent, AgentSettingsUpdate, AppState, DeliveryState, Framing, PendingPrompt } from "./types";

const emptyState: AppState = {
  engineId: "openbot",
  capabilityNames: [],
  groupChAItBaseUrl: "http://127.0.0.1:5178",
  isAvailable: false,
  error: null,
  lead: {
    name: "Quixote",
    role: "Lead",
    identity: "Owl",
    framing: { systemPrompt: "", role: "Lead", instructions: "" },
  },
  agents: [],
  messages: [],
};

export default function App() {
  const [state, setState] = useState(emptyState);
  const [selectedId, setSelectedId] = useState("");
  const [draft, setDraft] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [deliveries, setDeliveries] = useState<Record<string, DeliveryState>>({});
  const [framing, setFraming] = useState<Framing>(emptyState.lead.framing);
  const [leadFraming, setLeadFraming] = useState<Framing>(emptyState.lead.framing);
  const [baseUrl, setBaseUrl] = useState(emptyState.groupChAItBaseUrl);
  const [modelSettings, setModelSettings] = useState<AgentSettingsUpdate>({});
  const leadDirty = useRef(false);
  const baseUrlDirty = useRef(false);

  const selected = state.agents.find((agent) => agent.id === selectedId) ?? state.agents[0];
  const hasCapability = (name: string) => state.capabilityNames.includes(name);

  async function refresh() {
    try {
      const next = await api.state();
      setState(next);
      if (!leadDirty.current) setLeadFraming(next.lead.framing);
      if (!baseUrlDirty.current) setBaseUrl(next.groupChAItBaseUrl);
      setError("");
      setSelectedId((current) =>
        current && next.agents.some((agent) => agent.id === current)
          ? current
          : next.agents[0]?.id ?? "");
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
    }
  }

  useEffect(() => {
    void refresh();
    const timer = window.setInterval(refresh, 4000);
    return () => window.clearInterval(timer);
  }, []);

  useEffect(() => {
    if (selected) setFraming(selected.framing);
    setModelSettings({});
  }, [selected?.id]);

  async function send() {
    if (!selected || !draft.trim()) return;
    setBusy(true);
    try {
      await api.send(selected.id, draft.trim());
      setDraft("");
      await refresh();
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
    } finally {
      setBusy(false);
    }
  }

  async function saveFraming() {
    if (!selected) return;
    setBusy(true);
    try {
      setFraming(await api.framing(selected.id, framing));
      await refresh();
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
    } finally {
      setBusy(false);
    }
  }

  async function saveLeadFraming() {
    await run(async () => {
      setLeadFraming(await api.leadFraming(leadFraming));
      leadDirty.current = false;
    });
  }

  async function switchEngine(engineId: string) {
    await run(async () => {
      const next = await api.engine(engineId, baseUrl);
      setState(next);
      setSelectedId(next.agents[0]?.id ?? "");
      setDeliveries({});
      setBaseUrl(next.groupChAItBaseUrl);
      baseUrlDirty.current = false;
    });
  }

  async function saveSettings() {
    if (!selected) return;
    const update = Object.fromEntries(
      Object.entries(modelSettings).filter(([, value]) => value !== undefined && value !== null && value !== ""),
    );
    if (!Object.keys(update).length) {
      setError("Enter at least one model setting.");
      return;
    }
    await run(() => api.updateSettings(selected.id, update));
  }

  async function answerPrompt(agent: Agent, prompt: PendingPrompt) {
    const answers = Object.fromEntries(prompt.questions.map((question) => {
      const value = question.options?.[0]?.label ?? window.prompt(question.question) ?? "";
      return [question.id, [value]];
    }));
    await run(() => api.prompt(agent.id, prompt.requestId, answers));
  }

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

  const messages = useMemo(
    () => selected ? state.messages.filter((message) => message.agentId === selected.id) : [],
    [selected?.id, state.messages],
  );

  async function updateDelivery(agentId: string, deliveryId: string) {
    try {
      const next = await api.delivery(agentId, deliveryId);
      setDeliveries((current) => ({ ...current, [deliveryId]: next }));
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
    }
  }

  return (
    <main className="shell">
      <aside className="rail">
        <div className="brand"><span className="owl">◉</span><div><b>Quixote</b><small>Lead owl</small></div></div>
        <label className="engine-select">Engine
          <select value={state.engineId} onChange={(event) => void switchEngine(event.target.value)} disabled={busy}>
            <option value="openbot">OpenBot</option>
            <option value="groupchait">GroupChAIt</option>
          </select>
        </label>
        {state.engineId === "groupchait" && <label className="engine-url">Loopback URL
          <input value={baseUrl} onChange={(event) => { setBaseUrl(event.target.value); baseUrlDirty.current = true; }} />
          <button disabled={busy} onClick={() => void switchEngine("groupchait")}>Apply</button>
        </label>}
        <div className={`connection ${state.isAvailable ? "online" : ""}`}>
          <span />{state.isAvailable ? `${state.engineId} connected` : state.error ?? "Engine unavailable"}
        </div>
        <div className="capabilities" aria-label="Engine capabilities">
          {state.capabilityNames.map((name) => <span key={name}>{name}</span>)}
        </div>
        <h2>Agents</h2>
        <div className="roster">
          {state.agents.map((agent) => (
            <button
              className={agent.id === selected?.id ? "agent active" : "agent"}
              key={agent.id}
              onClick={() => setSelectedId(agent.id)}
            >
              <span className="avatar">{agent.name.slice(0, 2).toUpperCase()}</span>
              <span><b>{agent.name}</b><small>{pendingCount(agent)} pending</small></span>
            </button>
          ))}
          {!state.agents.length && <p className="muted">No engine agents are available.</p>}
        </div>
      </aside>

      <section className="chat">
        <header><div><span className="eyebrow">Quixote owns framing</span><h1>{selected?.name ?? "Choose an agent"}</h1></div>{hasCapability("ClearContext") && <button onClick={() => selected && run(() => api.clear(selected.id))}>Clear context</button>}</header>
        {error && <div className="alert">{error}</div>}
        <div className="messages">
          {!messages.length && <div className="empty"><div className="owl large">◉</div><h2>Ready to delegate</h2><p>Quixote sends worker framing with every request.</p></div>}
          {messages.map((message) => (
            <article className="message" key={message.id}>
              <div className="bubble">{message.text}</div>
              <div className="delivery-row">
                {message.deliveries.map((delivery) => {
                  const live = deliveries[delivery.id];
                  return <button className={`status ${live?.status ?? delivery.status}`} key={delivery.id} onClick={() => void updateDelivery(message.agentId, delivery.id)}>{live?.status ?? delivery.status}</button>;
                })}
                <time>{new Date(message.createdAt).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" })}</time>
              </div>
              {Object.values(deliveries).filter((delivery) => message.deliveries.some((item) => item.id === delivery.id)).map((delivery) => delivery.answer && <div className="answer" key={delivery.id}>{delivery.answer}</div>)}
            </article>
          ))}
        </div>
        <div className="composer">
          <textarea aria-label="Message" value={draft} onChange={(event) => setDraft(event.target.value)} placeholder="Tell the worker what outcome you need…" onKeyDown={(event) => { if (event.key === "Enter" && !event.shiftKey) { event.preventDefault(); void send(); } }} />
          <button className="primary" disabled={busy || !selected || !draft.trim()} onClick={() => void send()}>Send</button>
        </div>
      </section>

      <aside className="inspector">
        <section>
          <h2>Needs attention <span>{selected ? pendingCount(selected) : 0}</span></h2>
          {selected?.pending.prompts.map((prompt) => (
            <article className="pending" key={prompt.requestId}>
              <b>Question</b>
              {prompt.requiresEngineUi ? <p>Complete this prompt in the engine UI.</p> : <>
                {prompt.questions.map((question) => <p key={question.id}>{question.question}</p>)}
                <button onClick={() => void answerPrompt(selected, prompt)}>Answer</button>
              </>}
            </article>
          ))}
          {selected?.pending.approvals.map((approval) => (
            <article className="pending" key={approval.requestId}>
              <b>{approval.kind ?? "Approval"}</b>
              <code>{approval.command ?? approval.reason ?? "Review requested"}</code>
              <div className="actions"><button onClick={() => void run(() => api.approval(selected.id, approval.requestId, true))}>Approve</button><button className="danger" onClick={() => void run(() => api.approval(selected.id, approval.requestId, false))}>Decline</button></div>
            </article>
          ))}
          {selected?.pending.handoffs.map((handoff) => <article className="pending" key={handoff.requestId}><b>Handoff</b><p>{handoff.kind} requires the engine UI.</p></article>)}
          {selected && pendingCount(selected) === 0 && <p className="muted">Nothing is waiting.</p>}
        </section>
        <section className="framing">
          <h2>Agent framing</h2>
          <label>Role<input value={framing.role ?? ""} onChange={(event) => setFraming({ ...framing, role: event.target.value })} /></label>
          <label>System prompt<textarea value={framing.systemPrompt} onChange={(event) => setFraming({ ...framing, systemPrompt: event.target.value })} /></label>
          <label>Instructions<textarea value={framing.instructions ?? ""} onChange={(event) => setFraming({ ...framing, instructions: event.target.value })} /></label>
          <button className="primary" disabled={busy || !selected || !framing.systemPrompt.trim()} onClick={() => void saveFraming()}>Save framing</button>
        </section>
        {hasCapability("ModelSettings") && <section className="framing model-settings">
          <h2>Model settings</h2>
          <label>Provider<input value={modelSettings.provider ?? ""} onChange={(event) => setModelSettings({ ...modelSettings, provider: event.target.value })} /></label>
          <label>Model<input value={modelSettings.model ?? ""} onChange={(event) => setModelSettings({ ...modelSettings, model: event.target.value })} /></label>
          <label>Reasoning effort<input value={modelSettings.reasoningEffort ?? ""} onChange={(event) => setModelSettings({ ...modelSettings, reasoningEffort: event.target.value })} /></label>
          <label>Provider account<input value={modelSettings.providerAccountId ?? ""} onChange={(event) => setModelSettings({ ...modelSettings, providerAccountId: event.target.value })} /></label>
          <button className="primary" disabled={busy || !selected} onClick={() => void saveSettings()}>Save settings</button>
        </section>}
        <section className="framing lead-framing">
          <h2>Quixote lead framing</h2>
          <label>System prompt<textarea value={leadFraming.systemPrompt} onChange={(event) => { setLeadFraming({ ...leadFraming, systemPrompt: event.target.value }); leadDirty.current = true; }} /></label>
          <label>Instructions<textarea value={leadFraming.instructions ?? ""} onChange={(event) => { setLeadFraming({ ...leadFraming, instructions: event.target.value }); leadDirty.current = true; }} /></label>
          <button className="primary" disabled={busy || !leadFraming.systemPrompt.trim()} onClick={() => void saveLeadFraming()}>Save lead framing</button>
        </section>
      </aside>
    </main>
  );
}

function pendingCount(agent: Agent) {
  return agent.pending.prompts.length + agent.pending.approvals.length + agent.pending.handoffs.length;
}
