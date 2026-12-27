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
  // Relay window.quixote postMessage RPCs (qx:rpc / qx:tool_result) from the sandboxed iframe to Quixote.Host
  useEffect(() => {
    if (!windowId || !frameToken) return;

    const handleMessage = async (event: MessageEvent) => {
      const iframeWin = iframeRef.current?.contentWindow;
      if (!iframeWin || event.source !== iframeWin) return;
      const msg = event.data;
      if (!msg || typeof msg !== "object") return;

      const replyRpc = (rid: string | undefined, ok: boolean, result?: unknown, error?: unknown) => {
        if (!rid) return;
        iframeWin.postMessage(
          { type: "qx:rpc_res", rid, ok, ...(ok ? { result } : { error }) },
          "*",
        );
      };

      const headers: Record<string, string> = {
        "Content-Type": "application/json",
        "X-Quixote-Frame-Token": frameToken,
      };
      const encId = encodeURIComponent(windowId);

      try {
        if (msg.type === "qx:rpc" && typeof msg.op === "string") {
          const payload = (msg.payload && typeof msg.payload === "object" ? msg.payload : {}) as Record<string, unknown>;
          if (msg.op === "getState") {
            const res = await fetch(`/api/windows/${encId}/state`, { headers });
            const json = await res.json();
            replyRpc(msg.rid, res.ok && json.ok !== false, json, json.error ?? { code: "HTTP_ERROR", message: res.statusText });
            return;
          }
          if (msg.op === "commitState") {
            const res = await fetch(`/api/windows/${encId}/state`, {
              method: "PUT",
              headers,
              body: JSON.stringify({
                state: payload.state,
                expectedRevision: payload.expectedRevision,
                stateSchemaVersion: payload.stateSchemaVersion,
              }),
            });
            const json = await res.json();
            replyRpc(msg.rid, res.ok && json.ok !== false, json, json.error ?? { code: "HTTP_ERROR", message: res.statusText });
            return;
          }
          if (msg.op === "registerTools") {
            const res = await fetch(`/api/windows/${encId}/tools`, {
              method: "POST",
              headers,
              body: JSON.stringify({ tools: payload.tools ?? [] }),
            });
            const json = await res.json();
            replyRpc(msg.rid, res.ok && json.ok !== false, json, json.error ?? { code: "HTTP_ERROR", message: res.statusText });
            return;
          }
          if (msg.op === "send") {
            const res = await fetch(`/api/windows/${encId}/send`, {
              method: "POST",
              headers,
              body: JSON.stringify({
                action: payload.action,
                input: payload.input,
                summary: payload.summary,
              }),
            });
            const json = await res.json();
            replyRpc(msg.rid, res.ok && json.ok !== false, json, json.error ?? { code: "HTTP_ERROR", message: res.statusText });
            return;
          }
          replyRpc(msg.rid, false, undefined, { code: "UNKNOWN_OP", message: `Unknown bridge op '${msg.op}'.` });
          return;
        }

        if (msg.type === "qx:tool_result" && typeof msg.requestId === "string") {
          await fetch(`/api/windows/${encId}/call/${encodeURIComponent(msg.requestId)}/result`, {
            method: "POST",
            headers,
            body: JSON.stringify({
              ok: Boolean(msg.ok),
              registrationGeneration: msg.generation,
              result: msg.result,
              nextState: msg.nextState,
              expectedRevision: msg.expectedRevision,
              error: msg.ok ? undefined : { code: msg.errorCode ?? "TOOL_ERROR", message: msg.errorMessage ?? "Tool error" },
            }),
          });
        }
      } catch (err) {
        replyRpc(msg.rid, false, undefined, {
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
        { type: "qx:tool_call", ...detail },
        "*",
      );
    };

    window.addEventListener("quixote:window_tool_call", handleToolCall);
    return () => window.removeEventListener("quixote:window_tool_call", handleToolCall);
  }, [iframeRef, windowId]);
}
