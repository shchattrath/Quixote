import { useEffect, useMemo, useRef, useState, type CSSProperties, type FormEvent } from "react";
import { MessageSquare, Moon, Plug, Sun, Users } from "lucide-react";
import { api } from "./api";
import type { Agent, AppState, DeliveryState, McpServer, McpServerConfig, Message, PendingPrompt } from "./types";

type Tab = "chat" | "agents" | "mcp";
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
  chat: "Chat",
  agents: "Agents",
  mcp: "MCP Manager",
};

const TAB_ICONS: Record<Tab, typeof MessageSquare> = {
  chat: MessageSquare,
  agents: Users,
  mcp: Plug,
};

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
  const [tab, setTab] = useState<Tab>("chat");
  const [theme, setTheme] = useState<Theme>(readInitialTheme);
  const [hasStoredTheme, setHasStoredTheme] = useState<boolean>(() => {
    try {
      const saved = window.localStorage.getItem(THEME_STORAGE_KEY);
      return saved === "light" || saved === "dark";
    } catch {
      return false;
    }
  });
  const [eventStreamLive, setEventStreamLive] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [drafts, setDrafts] = useState(new Map<string, { text: string }>());
  const sends = useRef(new Set<string>());
  const [sending, setSending] = useState(new Set<string>());
  const approvalLocks = useRef(new Set<string>());
  const [decisions, setDecisions] = useState(new Map<string, string>());
  const [activePrompt, setActivePrompt] = useState<{ agent: Agent; prompt: PendingPrompt } | null>(null);
  const promptTriggerRef = useRef<HTMLElement | null>(null);
  const refreshRequestId = useRef(0);
  const chatAgent = state.agents.find(agent => agent.role === "assistant");
  const chatId = chatAgent?.id ?? "";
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
      setState(next);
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

  const revision = drafts.get(chatId);
  const draft = revision?.text ?? "";
  function setDraft(text: string) {
    setDrafts(current => new Map(current).set(chatId, { text }));
  }

  async function decide(agentId: string, requestId: string, accept: boolean) {
    const key = approvalKey(agentId, requestId);
    if (approvalLocks.current.has(key)) return;
    approvalLocks.current.add(key);
    setDecisions(current => new Map(current).set(key, accept ? "Allowing…" : "Denying…"));
    try {
      await api.approval(agentId, requestId, accept);
      setDecisions(current => new Map(current).set(key, accept ? "Allowed" : "Denied"));
      await refresh();
    } catch (cause) {
      approvalLocks.current.delete(key);
      setDecisions(current => {
        const next = new Map(current);
        next.delete(key);
        return next;
      });
      setError(cause instanceof Error ? cause.message : String(cause));
    }
  }

  useEffect(() => {
    if (!state.isAvailable || !decisions.size) return;
    const pending = new Set(state.agents.flatMap(agent =>
      agent.pending.approvals.map(item => approvalKey(agent.id, item.requestId))));
    const next = new Map(decisions);
    for (const [key, status] of decisions) {
      if (!pending.has(key) && (status === "Allowed" || status === "Denied")) {
        approvalLocks.current.delete(key);
        next.delete(key);
      }
    }
    if (next.size !== decisions.size) setDecisions(next);
  }, [state, decisions]);

  async function sendMessage() {
    const text = draft.trim();
    if (!chatAgent || !text || !state.isAvailable || busy || sends.current.has(chatId)) return;
    sends.current.add(chatId);
    setSending(new Set(sends.current));
    try {
      await api.send(chatAgent.id, text);
      setDrafts(current => {
        if (current.get(chatId) !== revision) return current;
        const next = new Map(current);
        next.delete(chatId);
        return next;
      });
      await refresh();
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
    } finally {
      sends.current.delete(chatId);
      setSending(new Set(sends.current));
    }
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
          {(["chat", "agents", "mcp"] as Tab[]).map((item) => {
            const Icon = TAB_ICONS[item];
            const isActive = tab === item;
            return (
              <button
                key={item}
                role="tab"
                aria-selected={isActive}
                className={`tab ${isActive ? "active" : ""}`}
                onClick={() => setTab(item)}
              >
                <Icon className="tab-icon" size={16} strokeWidth={1.75} aria-hidden="true" />
                <span>{TAB_LABELS[item]}</span>
              </button>
            );
          })}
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
        <div className="view" key={tab}>
          {tab === "chat" && chatAgent
            ? <DirectChat
                agent={chatAgent}
                messages={chatMessages}
                states={states}
                draft={draft}
                setDraft={setDraft}
                busy={busy || sending.has(chatId)}
                available={state.isAvailable}
                hasCapability={hasCapability}
                send={() => void sendMessage()}
                clear={() => void run(() => api.clear(chatAgent.id))}
                answerPrompt={openPromptDialog}
                decisions={decisions}
                decide={decide}
                run={run}
              />
            : tab === "agents"
              ? <p className="room-placeholder">Multi-agent group chats are currently a work in progress.</p>
              : tab === "mcp"
                ? <McpManager state={state} hasCapability={hasCapability} run={run} />
                : <p className="room-placeholder" role="status">{state.error || state.isAvailable || error
                    ? "Quixote is unavailable." : "Connecting to Quixote…"}</p>}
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

function approvalKey(agentId: string, requestId: string) {
  return JSON.stringify([agentId, requestId]);
}

function DirectChat(props: {
  decisions: Map<string, string>;
  decide: (agentId: string, requestId: string, accept: boolean) => void;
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
      <h1>Chat</h1>
      <div className="row">
        {active && props.hasCapability("RoomControl") && <button className="btn" onClick={() => void props.run(() => api.cancelTurn(props.agent.id, active.id))}>Cancel turn</button>}
        {props.hasCapability("ClearContext") && <button className="btn danger" onClick={props.clear}>Clear context</button>}
      </div>
    </header>
    {!props.available && <div className="engine-notice" role="status"><b>Quixote offline.</b> Reconnect to continue this conversation.</div>}
    <div className="chat-thread" data-testid={`agent-chat:${props.agent.id}`}>
      {!props.messages.length && <div className="empty">How can I help?</div>}
      {props.messages.map((message) => <ChatMessage key={message.id} message={message} agents={[props.agent]} states={props.states} />)}
      {isDeliveryActive(active) && <TypingIndicator agent={props.agent} />}
      {props.agent.pending.prompts.map((prompt) => <section className="perm-card" data-testid={`prompt-card:${prompt.requestId}`} key={prompt.requestId}>
        <div className="perm-head"><span className="pill soft">Question</span><b>{prompt.requiresEngineUi ? "Additional action required" : prompt.questions.map((item) => item.question).join(" · ")}</b></div>
        {!prompt.requiresEngineUi && <button type="button" className="btn primary" onClick={(event) => props.answerPrompt(props.agent, prompt, event.currentTarget)}>Answer</button>}
      </section>)}
      {props.agent.pending.approvals.map((approval) => <section className="perm-card" key={approval.requestId}>
        <div className="perm-head"><span className="pill soft">Permission needed</span><b>{approval.kind ?? "Approval"}</b></div>
        <pre className="code perm-detail">{approval.command ?? approval.reason ?? approval.permissionsJson ?? "Review requested"}</pre>
        <div className="row wrap">
          {[true, false].map(accept => <button key={String(accept)}
            className={accept ? "btn primary" : "btn"}
            disabled={props.decisions.has(approvalKey(props.agent.id, approval.requestId))}
            onClick={() => props.decide(props.agent.id, approval.requestId, accept)}>
            {accept ? "Allow" : "Deny"}
          </button>)}
          <span role="status">{props.decisions.get(approvalKey(props.agent.id, approval.requestId))}</span>
        </div>
      </section>)}
    </div>
    <footer className="composer">
      <ChatComposerInput
        ariaLabel={`Message ${props.agent.name}`}
        value={props.draft}
        onChange={props.setDraft}
        onSend={props.send}
        placeholder={`Message ${props.agent.name}…`}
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
      if (event.nativeEvent.isComposing) return;
      if (event.key === "Enter" && !event.shiftKey) {
        event.preventDefault();
        props.onSend();
      }
    }}
    placeholder={props.placeholder}
  />;
}

function McpManager(props: {
  state: AppState;
  hasCapability: (name: string) => boolean;
  run: (action: () => Promise<unknown>) => Promise<string | null>;
}) {
  const assistant = props.state.agents.find(agent => agent.role === "assistant");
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
      <div><h1>MCP Manager</h1><div className="muted small">Manage the tools available to Quixote.</div></div>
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
                <div className="muted small">{server.transport.toUpperCase()}</div>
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
            <div className="mcp-agents muted small">{!assistant ? "Assignment unavailable"
              : server.agentIds.includes(assistant.id) ? "Assigned to Quixote" : "Not assigned to Quixote"}</div>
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
          {assistant && <label className="check">
            <input type="checkbox" checked={editing.agentIds.includes(assistant.id)}
              onChange={event => setEditing({
                ...editing,
                agentIds: event.target.checked
                  ? [...editing.agentIds, assistant.id]
                  : editing.agentIds.filter(id => id !== assistant.id),
              })} /> Assign to Quixote
          </label>}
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
        : server.name.slice(0, 1).toUpperCase() || "MC";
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

function ChatMessage({ message, agents, states }: { message: Message; agents: Agent[]; states: Map<string, DeliveryState> }) {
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
      aria-label={`Message to ${agent?.name ?? message.agentId}`}
    >
      <div className="bubble-text">{message.text}</div>
      <div className="bubble-time">You · {time}</div>
    </article>
    {replies.map((reply, index) => <article
      className="bubble agent chat-message"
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
  return <span className="avatar" style={{ "--accent": accent(agent?.id ?? "quixote"), width: size, height: size } as CSSProperties}>{name.slice(0, 1).toUpperCase()}</span>;
}
function McpStatusPill({ server }: { server: McpServer }) {
  const state = server.connectionState?.toLowerCase() || (server.enabled ? "configured" : "disabled");
  return <span className={`pill status ${state === "disabled" ? "offline" : state === "configured" ? "ready" : "idle"}`}><i className="dot" />{state}</span>;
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
          <h2 id="prompt-dialog-title">Answer {props.agent.name}</h2>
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
