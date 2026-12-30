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

    let lastErrorSent = 0;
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
        // So the agent can see a crash. At most one a second: a timer can throw forever.
        if (msg.type === "qx:error" && typeof msg.message === "string" && Date.now() - lastErrorSent >= 1000) {
          lastErrorSent = Date.now();
          await fetch(`/api/windows/${encId}/error`, { method: "POST", headers, body: JSON.stringify({ message: msg.message.slice(0, 500) }) });
          return;
        }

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
            // Agents run everything without asking, so a window may only message one right after a click or key press.
            // The window itself must be in focus, in whichever document holds it (a popped-out window has its own).
            const frame = iframeRef.current;
            if (!frame || frame.ownerDocument.activeElement !== frame ||
                frame.ownerDocument.defaultView?.navigator.userActivation?.isActive === false) {
              reply(rid, false, undefined, { code: "NEEDS_CLICK", message: "A window can only send right after the user clicks or presses a key in it." });
              return;
            }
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
          const res = await fetch(`/api/windows/${encId}/call/${encodeURIComponent(msg.requestId)}/result`, {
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
          // The window made this change itself, so its next save may build on it.
          if (res.ok && msg.ok && msg.nextState !== undefined) {
            const { revision } = await res.json();
            iframeRef.current?.contentWindow?.postMessage({ type: "qx:revision", revision }, "*");
          }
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
