export type DeliveryStatus = "Unknown" | "Queued" | "Starting" | "Running" | "Completed" | "Failed" | "Interrupted" | "Cancelled";

export interface Framing {
  systemPrompt: string;
  role: string | null;
  instructions: string | null;
}

export interface PromptOption {
  label: string;
  description: string | null;
}

export interface PromptQuestion {
  id: string;
  header: string | null;
  question: string;
  options: PromptOption[] | null;
}

export interface PendingPrompt {
  requestId: string;
  requiresEngineUi: boolean;
  questions: PromptQuestion[];
}

export interface PendingApproval {
  requestId: string;
  kind: string | null;
  command: string | null;
  workingDirectory: string | null;
  reason: string | null;
  grantRoot: string | null;
  permissionsJson: string | null;
}

export interface PendingHandoff {
  requestId: string;
  kind: string;
}

export interface Agent {
  id: string;
  name: string;
  pending: {
    prompts: PendingPrompt[];
    approvals: PendingApproval[];
    handoffs: PendingHandoff[];
  };
  framing: Framing;
  runtimeState: string | null;
  workingDirectory: string | null;
  provider: string | null;
  model: string | null;
  role: string | null;
  detail: string | null;
}

export interface DeliveryReceipt {
  id: string;
  recipientAgentId: string;
  status: DeliveryStatus;
  position: number | null;
}

export interface Message {
  id: string;
  agentId: string;
  text: string;
  createdAt: string;
  deliveries: DeliveryReceipt[];
}

export interface AppState {
  engineId: string;
  capabilityNames: string[];
  groupChAItBaseUrl: string;
  isAvailable: boolean;
  error: string | null;
  lead: { name: string; role: string; identity: string; framing: Framing };
  agents: Agent[];
  notes: Note[];
  roomControl: RoomControlState | null;
  deliveryStates: DeliveryState[];
  messages: Message[];
}

export interface RoomControlState {
  isPaused: boolean;
  reason: string | null;
}

export interface AgentLifecycleRequest {
  name: string;
  workingDirectory?: string | null;
  provider?: string | null;
  model?: string | null;
  framing: Framing | null;
}

export interface AgentLifecycleInfo {
  id: string;
  name: string;
  runtimeState: string;
  workingDirectory: string | null;
  provider: string | null;
  model: string | null;
  role: string | null;
  detail: string | null;
}

export interface Note {
  key: string;
  content: string;
  authorName: string;
  updatedAt: string;
}

export interface DeliveryState {
  id: string;
  status: DeliveryStatus;
  turnId: string | null;
  error: string | null;
  answer: string | null;
}

export interface AgentSettingsUpdate {
  provider?: string | null;
  model?: string | null;
  reasoningEffort?: string | null;
  providerAccountId?: string | null;
}

export interface MarketplaceListing {
  listingId: string;
  name: string;
  description: string;
  transport: string;
  requiredFields: string[];
  installedServerId: string | null;
}

export interface MarketplaceServer {
  id: string;
  name: string;
  transport: string;
  enabled: boolean;
  agentIds: string[];
  connectionState: string;
  lastTestResult: string | null;
}

export interface McpServerConfig {
  id?: string;
  name: string;
  description: string;
  logoUrl: string | null;
  transport: "http" | "stdio";
  endpoint: string;
  args?: string[];
  enabled: boolean;
  agentIds: string[];
}

export interface McpServer extends McpServerConfig {
  id: string;
  argumentCount: number;
  connectionState: string;
  lastTestResult: string | null;
}
