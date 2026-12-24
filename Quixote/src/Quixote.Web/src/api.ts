import type { HealthResponse, PromptResponse, SessionSnapshot, StartSessionRequest } from "./types";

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
  health: () => call<HealthResponse>("GET", "/api/health"),
  session: () => call<SessionSnapshot>("GET", "/api/session"),
  start: (request: StartSessionRequest) =>
    call<SessionSnapshot>("POST", "/api/session/start", request),
  stop: () => call<SessionSnapshot>("POST", "/api/session/stop"),
  prompt: (text: string) =>
    call<PromptResponse>("POST", "/api/session/prompt", { text }),
  cancel: () => call<{ cancelled: boolean }>("POST", "/api/session/cancel"),
  setConfig: (key: string, value: string) =>
    call<{ updated: boolean }>("POST", "/api/session/config", { key, value }),
  respondPermission: (requestId: string, optionId: string | null) =>
    call<{ resolved: boolean }>("POST", `/api/session/permissions/${enc(requestId)}`, { optionId }),
};
