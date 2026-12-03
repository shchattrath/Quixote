import type { AgentLifecycleInfo, AgentLifecycleRequest, AgentSettingsUpdate, AppState, DeliveryState, Framing, MarketplaceListing, MarketplaceServer, McpServer, McpServerConfig, Message } from "./types";

async function call<T>(method: string, path: string, body?: unknown): Promise<T> {
  const response = await fetch(path, {
    method,
    headers: body === undefined ? undefined : { "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const value = await response.json();
  if (!response.ok) {
    throw new Error(value ?? `Request failed (${response.status})`);
  }
  return value as T;
}

const enc = encodeURIComponent;

export const api = {
  state: () => call<AppState>("GET", "/api/state"),
  engine: (engineId: string, groupChAItBaseUrl?: string) =>
    call<AppState>("POST", "/api/engine", { engineId, groupChAItBaseUrl }),
  send: (agentId: string, text: string) =>
    call<Message>("POST", "/api/messages", { agentId, text }),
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
  marketplaceCatalog: (query = "") =>
    call<{ items: MarketplaceListing[]; nextCursor: string | null }>(
      "GET",
      `/api/marketplace/catalog?query=${enc(query)}`),
  marketplaceServers: () =>
    call<{ items: MarketplaceServer[] }>("GET", "/api/marketplace/servers"),
  installMarketplaceItem: (listingId: string, agentIds: string[]) =>
    call("POST", `/api/marketplace/catalog/${enc(listingId)}/install`, {
      clientOperationId: crypto.randomUUID(),
      agentIds,
    }),
  updateMarketplaceAssignment: (serverId: string, enabled: boolean, agentIds: string[]) =>
    call("PUT", `/api/marketplace/servers/${enc(serverId)}/assignment`, { enabled, agentIds }),
  testMarketplaceServer: (serverId: string) =>
    call("POST", `/api/marketplace/servers/${enc(serverId)}/test`, {
      clientOperationId: crypto.randomUUID(),
    }),
  disableMarketplaceServer: (serverId: string) =>
    call("POST", `/api/marketplace/servers/${enc(serverId)}/disable`),
  mcpServers: () =>
    call<{ items: McpServer[] }>("GET", "/api/mcp/servers"),
  createMcpServer: (config: McpServerConfig) =>
    call<McpServer>("POST", "/api/mcp/servers", config),
  updateMcpServer: (serverId: string, config: McpServerConfig) =>
    call<McpServer>("PUT", `/api/mcp/servers/${enc(serverId)}`, config),
  deleteMcpServer: (serverId: string) =>
    call("DELETE", `/api/mcp/servers/${enc(serverId)}`),
  testMcpServer: (serverId: string) =>
    call("POST", `/api/mcp/servers/${enc(serverId)}/test`),
};
