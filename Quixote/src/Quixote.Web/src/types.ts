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

export interface ChatWindow {
  id: string;
  type: "mermaid" | "code_preview" | "diff" | "chart" | "html" | (string & {});
  title: string;
  status: ChatWindowStatus;
  payload: Record<string, unknown>;
  version: number;
  updatedAt: string;
  error?: string | null;
  placement?: ChatWindowPlacement | null;
  frameToken?: string | null;
}

export interface ProviderInfo {
  id: string;
  displayName: string;
  supportsConfigOptions: boolean;
}

export interface HealthResponse {
  status: string;
  providers: ProviderInfo[];
}

export interface SessionMessage {
  id: string;
  role: "user" | "assistant" | "thought" | "tool" | "window";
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
  allowAllActions?: boolean;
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

export interface ThreadSummary {
  id: string;
  title: string;
  providerId: string | null;
  modelId?: string | null;
  cwd: string | null;
  acpSessionId?: string | null;
  createdAt: string;
  updatedAt: string;
  preview?: string | null;
  messageCount: number;
}

export interface ThreadsResponse {
  activeThreadId: string | null;
  threads: ThreadSummary[];
}

export interface CreateThreadResponse {
  activeThreadId: string;
  thread: ThreadSummary;
  snapshot: SessionSnapshot;
}

export interface SelectThreadResponse {
  activeThreadId: string;
  snapshot: SessionSnapshot;
}

export interface DeleteThreadResponse {
  deletedId: string;
  activeThreadId: string | null;
  snapshot: SessionSnapshot;
}
