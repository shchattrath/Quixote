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

      const reply = (rid: string | undefined, ok: boolean, result?: unknown, error?: unknown) => {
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

      const forwardRpc = async (
        rid: string | undefined,
        url: string,
        init?: RequestInit,
        mapResult?: (json: Record<string, unknown>) => unknown,
      ) => {
        const res = await fetch(url, { ...init, headers });
        let json: Record<string, unknown> = {};
        try {
          json = (await res.json()) as Record<string, unknown>;
        } catch {
          // Non-JSON error body; fall back to HTTP status below.
        }
        const ok = res.ok && json.ok !== false;
        if (ok) {
          reply(rid, true, mapResult ? mapResult(json) : json);
          return;
        }
        const errObj = (json.error && typeof json.error === "object"
          ? { ...(json.error as Record<string, unknown>), status: res.status }
          : { code: "HTTP_ERROR", message: res.statusText || `HTTP ${res.status}`, status: res.status });
        reply(rid, false, undefined, errObj);
      };

      try {
        if (msg.type === "qx:rpc") {
          const rid = typeof msg.rid === "string" ? msg.rid : undefined;
          const payload = (msg.payload && typeof msg.payload === "object" ? msg.payload : {}) as Record<string, unknown>;

          if (msg.op === "openLink") {
            // The window cannot navigate itself; the user sees the address and decides.
            const url = URL.canParse(String(payload.url)) ? new URL(String(payload.url)) : null;
            if (!url || (url.protocol !== "https:" && url.protocol !== "http:")) {
              reply(rid, false, undefined, { code: "BAD_URL", message: "Only web links can be opened." });
              return;
            }
            if (window.confirm(`Open this link in your browser?\n\n${url.href}`)) {
              window.open(url.href, "_blank", "noopener,noreferrer");
            }
            reply(rid, true, {});
            return;
          }
          if (msg.op === "askAgent") {
            // Starts work in the main chat, so the user sees the exact message and decides.
            const text = typeof payload.text === "string" ? payload.text.trim() : "";
            if (!text || text.length > 8000) {
              reply(rid, false, undefined, { code: "BAD_TEXT", message: "The message must be 1 to 8000 characters." });
              return;
            }
            const message = `${text}\n(From window ${windowId})`;
            const sent = window.confirm(`Send this to the agent?\n\n${message}`);
            if (sent) window.dispatchEvent(new CustomEvent("quixote:ask-agent", { detail: { text: message } }));
            reply(rid, true, { sent });
            return;
          }
          if (msg.op === "getState") {
            await forwardRpc(rid, `/api/windows/${encId}/state`);
            return;
          }
          if (msg.op === "commitState") {
            await forwardRpc(rid, `/api/windows/${encId}/state`, {
              method: "PUT",
              body: JSON.stringify({
                state: payload.state,
                expectedRevision: payload.expectedRevision,
                stateSchemaVersion: payload.stateSchemaVersion,
              }),
            });
            return;
          }
          if (msg.op === "registerTools") {
            await forwardRpc(
              rid,
              `/api/windows/${encId}/tools`,
              { method: "POST", body: JSON.stringify({ tools: payload.tools ?? [] }) },
              (json) => ({ ...json, generation: json.generation ?? json.registrationGeneration }),
            );
            return;
          }
          if (msg.op === "send") {
            await forwardRpc(rid, `/api/windows/${encId}/send`, {
              method: "POST",
              body: JSON.stringify({
                action: payload.action,
                input: payload.input,
                summary: payload.summary,
              }),
            });
            return;
          }
          reply(rid, false, undefined, { code: "UNKNOWN_OP", message: `Unsupported bridge op '${String(msg.op)}'.` });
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
        reply(typeof msg.rid === "string" ? msg.rid : undefined, false, undefined, {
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
