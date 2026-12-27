import { useEffect, type RefObject } from "react";

interface BridgeRelayOptions {
  iframeRef: RefObject<HTMLIFrameElement | null>;
  windowId?: string;
  frameToken?: string;
}

export function extractFrameToken(frameUrl?: string): string | undefined {
  if (!frameUrl) return undefined;
  try {
    const parsed = new URL(frameUrl, window.location.origin);
    return parsed.searchParams.get("token") ?? undefined;
  } catch {
    return undefined;
  }
}

export function useWindowBridgeRelay({ iframeRef, windowId, frameToken }: BridgeRelayOptions): void {
  // Relay window.quixote postMessage calls from the sandboxed iframe to Quixote.Host
  useEffect(() => {
    if (!windowId || !frameToken) return;

    const handleMessage = async (event: MessageEvent) => {
      const iframeWin = iframeRef.current?.contentWindow;
      if (!iframeWin || event.source !== iframeWin) return;
      const msg = event.data;
      if (!msg || typeof msg !== "object") return;

      const reply = (reqId: string | undefined, ok: boolean, payload?: unknown, error?: unknown) => {
        if (!reqId) return;
        iframeWin.postMessage(
          { type: "quixote:bridge_response", reqId, ok, ...(ok ? { data: payload } : { error }) },
          "*",
        );
      };

      const headers: Record<string, string> = {
        "Content-Type": "application/json",
        "X-Quixote-Frame-Token": frameToken,
      };
      const encId = encodeURIComponent(windowId);

      try {
        if (msg.type === "quixote:get_state") {
          const res = await fetch(`/api/windows/${encId}/state`, { headers });
          const json = await res.json();
          reply(msg.reqId, res.ok && json.ok !== false, json, json.error ?? { code: "HTTP_ERROR", message: res.statusText });
          return;
        }
        if (msg.type === "quixote:commit_state") {
          const res = await fetch(`/api/windows/${encId}/state`, {
            method: "PUT",
            headers,
            body: JSON.stringify({
              state: msg.state,
              expectedRevision: msg.expectedRevision,
              stateSchemaVersion: msg.stateSchemaVersion,
            }),
          });
          const json = await res.json();
          reply(msg.reqId, res.ok && json.ok !== false, json, json.error ?? { code: "HTTP_ERROR", message: res.statusText });
          return;
        }
        if (msg.type === "quixote:register_tools") {
          const res = await fetch(`/api/windows/${encId}/tools`, {
            method: "POST",
            headers,
            body: JSON.stringify({ tools: msg.tools ?? [] }),
          });
          const json = await res.json();
          reply(msg.reqId, res.ok && json.ok !== false, json, json.error ?? { code: "HTTP_ERROR", message: res.statusText });
          return;
        }
        if (msg.type === "quixote:send") {
          const res = await fetch(`/api/windows/${encId}/send`, {
            method: "POST",
            headers,
            body: JSON.stringify({
              action: msg.action,
              input: msg.input,
              summary: msg.summary,
            }),
          });
          const json = await res.json();
          reply(msg.reqId, res.ok && json.ok !== false, json, json.error ?? { code: "HTTP_ERROR", message: res.statusText });
          return;
        }
        if (msg.type === "quixote:tool_result" && typeof msg.callId === "string") {
          await fetch(`/api/windows/${encId}/call/${encodeURIComponent(msg.callId)}/result`, {
            method: "POST",
            headers,
            body: JSON.stringify({
              ok: Boolean(msg.ok),
              registrationGeneration: msg.registrationGeneration,
              result: msg.result,
              nextState: msg.nextState,
              expectedRevision: msg.expectedRevision,
              error: msg.error,
            }),
          });
        }
      } catch (err) {
        reply(msg.reqId, false, undefined, {
          code: "BRIDGE_ERROR",
          message: err instanceof Error ? err.message : String(err),
        });
      }
    };

    window.addEventListener("message", handleMessage);
    return () => window.removeEventListener("message", handleMessage);
  }, [iframeRef, windowId, frameToken]);

  // Forward SSE window_tool_call events for this window into the sandboxed iframe
  useEffect(() => {
    if (!windowId) return;

    const handleToolCall = (event: Event) => {
      const detail = (event as CustomEvent<Record<string, unknown>>).detail;
      if (!detail || detail.windowId !== windowId) return;
      iframeRef.current?.contentWindow?.postMessage(
        { type: "quixote:tool_call", ...detail },
        "*",
      );
    };

    window.addEventListener("quixote:window_tool_call", handleToolCall);
    return () => window.removeEventListener("quixote:window_tool_call", handleToolCall);
  }, [iframeRef, windowId]);
}
