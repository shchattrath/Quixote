export type ConnectionState =
  | "Offline"
  | "Starting"
  | "AuthRequired"
  | "Ready"
  | "Working"
  | "WaitingPermission"
  | "Stalled"
  | "Error";

export type ChatWindowStatus = "streaming" | "ready" | "error" | "closed";
export type ChatWindowPlacement = "inline" | "dock" | "float";
export type WindowDisplayMode = "inline" | "inline+tab";

export interface ChatWindow {
  id: string;
  type: "mermaid" | "code_preview" | "diff" | "chart" | "html" | (string & {});
  title: string;
  status: ChatWindowStatus;
  payload: Record<string, unknown>;
  version: number;
  updatedAt: string;
  error?: string | null;
  loadError?: string | null;
  /** The user allowed this version to reach the internet. */
  internetApproved?: boolean;
  contentHash?: string | null;
  libs?: string[] | null;
  placement?: ChatWindowPlacement | null;
  displayMode?: WindowDisplayMode | null;
  frameToken?: string | null;
}

export interface ProviderInfo {
  id: string;
  displayName: string;
  supportsConfigOptions: boolean;
}

export interface ProviderSetup {
  state: "missing" | "installing" | "signedOut" | "signingIn" | "ready";
  percent: number;
  error?: string | null;
  url?: string | null;
  /** Ready because of an install Quixote did not make. */
  external?: boolean;
}

export interface HealthResponse {
  status: string;
  providers: ProviderInfo[];
  defaultCwd?: string;
}

export interface SessionMessage {
  id: string;
  role: "user" | "assistant" | "thought" | "tool" | "window" | "system";
  text: string;
  timestamp: string;
  toolCallId?: string | null;
  toolStatus?: string | null;
  toolKind?: string | null;
  windowId?: string | null;
}

export interface PermissionOption {
  optionId: string;
  name: string;
  kind: string;
}

export interface PermissionRequest {
  requestId: string;
  toolCallId?: string | null;
  title: string;
  detail?: string | null;
  options: PermissionOption[];
}

export interface ModelOption {
  id: string;
  name: string;
  description?: string | null;
}

export interface SessionSnapshot {
  allowAll?: boolean;
  state: ConnectionState;
  reason: string | null;
  providerId: string | null;
  cwd: string | null;
  sessionId: string | null;
  messages: SessionMessage[];
  pendingPermissions: PermissionRequest[];
  windows?: Record<string, ChatWindow>;
  availableModels?: ModelOption[];
  currentModelId?: string | null;
}

export interface StartSessionRequest {
  providerId: string;
  cwd: string;
  model?: string;
  reasoningEffort?: string;
}

export interface PromptResponse {
  stopReason: string;
  error?: string | null;
  errorCode?: number | null;
}

export interface StateEvent {
  state: ConnectionState;
  reason?: string | null;
}

export interface ChunkEvent {
  messageId?: string | null;
  text: string;
}

export interface ToolUpdateEvent {
  id: string;
  title?: string | null;
  status?: string | null;
  kind?: string | null;
}

export interface PermissionResolvedEvent {
  requestId: string;
  optionId?: string | null;
}

export interface TurnCompletedEvent {
  stopReason?: string;
  error?: string | null;
  errorCode?: number | null;
}

export interface WindowCreatedEvent {
  window: ChatWindow;
  message?: SessionMessage | null;
}

export interface ModelChangedEvent {
  modelId: string;
}

export interface WindowClosedEvent {
  id: string;
}

export interface WindowAgentView {
  hasAgent: boolean;
  working: boolean;
  queued: number;
  error: string | null;
  messages: SessionMessage[];
  pendingPermissions: PermissionRequest[];
  /** Turns that have finished, and how the last one ended. */
  endedTurns?: number;
  lastStopReason?: string | null;
}

export interface ThreadSummary {
  id: string;
  title: string;
  preview: string;
  updatedAt: string;
  messageCount: number;
  status: "working" | "waiting" | "idle";
  /** The latest messages, shortened by the host. */
  tail?: { id: string; role: string; text: string }[];
  /** What the chat asks to run. */
  pending?: PermissionRequest | null;
}

export interface ThreadList {
  threads: ThreadSummary[];
  defaultThreadId: string;
  maxRunning?: number;
}
