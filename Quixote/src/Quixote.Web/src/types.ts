export interface EventThreadMeta {
  threadId?: string | null;
  seq?: number;
}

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

export interface ChatWindow extends EventThreadMeta {
  id: string;
  type: "mermaid" | "code_preview" | "diff" | "chart" | "html" | "question" | "text" | (string & {});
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

export interface PermissionRequest extends EventThreadMeta {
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
  activeThreadId?: string | null;
  eventSeq?: number;
}

export interface StartSessionRequest {
  providerId: string;
  cwd: string;
  model?: string;
  reasoningEffort?: string;
  allowAllActions?: boolean;
  threadId?: string;
}

export interface PromptResponse {
  stopReason: string;
  error?: string | null;
  errorCode?: number | null;
}

export interface StateEvent extends EventThreadMeta {
  state: ConnectionState;
  reason?: string | null;
}

export interface ChunkEvent extends EventThreadMeta {
  messageId?: string | null;
  text: string;
}

export interface ToolUpdateEvent extends EventThreadMeta {
  id: string;
  title?: string | null;
  status?: string | null;
  kind?: string | null;
}

export interface PermissionResolvedEvent extends EventThreadMeta {
  requestId: string;
  optionId?: string | null;
}

export interface TurnCompletedEvent extends EventThreadMeta {
  stopReason?: string;
  error?: string | null;
  errorCode?: number | null;
}

export interface WindowCreatedEvent extends EventThreadMeta {
  window: ChatWindow;
  message?: SessionMessage | null;
}

export interface ModelChangedEvent extends EventThreadMeta {
  modelId: string;
}

export interface WindowClosedEvent extends EventThreadMeta {
  id: string;
}

export interface MessageRemovedEvent extends EventThreadMeta {
  messageId: string;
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
  threadStates?: Record<string, ConnectionState>;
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
