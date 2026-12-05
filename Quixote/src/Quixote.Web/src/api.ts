import type { AgentLifecycleInfo, AgentLifecycleRequest, AgentSettingsUpdate, AppState, DeliveryState, Framing, McpServer, McpServerConfig, Message } from "./types";

async function call<T>(method: string, path: string, body?: unknown): Promise<T> {
  const response = await fetch(path, {
    method,
    headers: body === undefined ? undefined : { "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await response.text();
  let value: unknown = text;
  if (text) {
    try {
      value = JSON.parse(text);
    } catch {
      // Keep non-JSON gateway and proxy errors readable.
    }
  } else {
    value = undefined;
  }
  if (!response.ok) {
    let message = "";
    if (typeof value === "string") {
      message = value.trim();
    } else if (value && typeof value === "object") {
      const error = value as { error?: unknown; message?: unknown; detail?: unknown };
      message = [error.error, error.message, error.detail]
        .find((item): item is string => typeof item === "string" && item.trim().length > 0)?.trim() ?? "";
    }
    throw new Error(message || `Request failed (${response.status}${response.statusText ? ` ${response.statusText}` : ""})`);
  }
  return value as T;
}

const enc = encodeURIComponent;

export const api = {
  state: () => call<AppState>("GET", "/api/state"),
  send: (agentId: string, text: string) =>
    call<Message>("POST", "/api/messages", { agentId, text }),
  roomSend: (agentIds: string[], text: string) =>
    call<Message>("POST", "/api/room/messages", { agentIds, text }),
  delivery: (agentId: string, deliveryId: string) =>
    call<DeliveryState>("GET", `/api/deliveries/${enc(agentId)}/${enc(deliveryId)}`),
  framing: (agentId: string, framing: Framing) =>
    call<Framing>("PUT", `/api/framing/${enc(agentId)}`, framing),
  leadFraming: (framing: Framing) =>
    call<Framing>("PUT", "/api/framing/lead", framing),
  updateSettings: (agentId: string, settings: AgentSettingsUpdate) =>
    call<unknown>("PUT", `/api/settings/${enc(agentId)}`, settings),
  setNote: (key: string, content: string) =>
    call("POST", "/api/notes", { key, content }),
  deleteNote: (key: string) =>
    call("DELETE", `/api/notes/${enc(key)}`),
  setRoomPaused: (paused: boolean) =>
    call("PUT", "/api/room-control", { paused }),
  cancelTurn: (agentId: string, deliveryId?: string) =>
    call("POST", `/api/turns/${enc(agentId)}/cancel`, { deliveryId }),
  createAgent: (request: AgentLifecycleRequest) =>
    call<AgentLifecycleInfo>("POST", "/api/agents", request),
  updateAgent: (agentId: string, request: AgentLifecycleRequest) =>
    call<AgentLifecycleInfo>("PUT", `/api/agents/${enc(agentId)}`, request),
  deleteAgent: (agentId: string) =>
    call("DELETE", `/api/agents/${enc(agentId)}`),
  startAgent: (agentId: string, workingDirectory?: string) =>
    call<AgentLifecycleInfo>("POST", `/api/agents/${enc(agentId)}/start`, { workingDirectory }),
  stopAgent: (agentId: string) =>
    call<AgentLifecycleInfo>("POST", `/api/agents/${enc(agentId)}/stop`),
  prompt: (agentId: string, requestId: string, answers: Record<string, string[]>) =>
    call("POST", `/api/prompts/${enc(agentId)}/${enc(requestId)}`, { answers }),
  approval: (agentId: string, requestId: string, accept: boolean) =>
    call("POST", `/api/approvals/${enc(agentId)}/${enc(requestId)}`, { accept }),
  clear: (agentId: string) => call("POST", `/api/context/${enc(agentId)}`),
  mcpServers: () =>
    call<{ items: McpServer[] }>("GET", "/api/mcp/servers"),
  createMcpServer: (config: McpServerConfig) =>
    call<McpServer>("POST", "/api/mcp/servers", config),
  updateMcpServer: (serverId: string, config: McpServerConfig) =>
    call<McpServer>("PUT", `/api/mcp/servers/${enc(serverId)}`, config),
  deleteMcpServer: (serverId: string) =>
    call("DELETE", `/api/mcp/servers/${enc(serverId)}`),
};
