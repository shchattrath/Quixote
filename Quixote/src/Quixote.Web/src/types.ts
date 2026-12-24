export type ConnectionState =
  | "Offline"
  | "Starting"
  | "AuthRequired"
  | "Ready"
  | "Working"
  | "WaitingPermission"
  | "Stalled"
  | "Error";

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
  role: "user" | "assistant" | "thought" | "tool";
  text: string;
  timestamp: string;
  toolCallId?: string | null;
  toolStatus?: string | null;
  toolKind?: string | null;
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

export interface SessionSnapshot {
  state: ConnectionState;
  reason: string | null;
  providerId: string | null;
  cwd: string | null;
  sessionId: string | null;
  messages: SessionMessage[];
  pendingPermissions: PermissionRequest[];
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
