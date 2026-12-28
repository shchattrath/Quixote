import { useCallback, useEffect, type RefObject } from "react";

/** What the user typed into each window, kept in memory so it follows the window between chat, tab and pop-out. */
const kept = new Map<string, { html: string; fields: object }>();
const MAX_LENGTH = 100_000;

/** Returns the function to call once the frame has loaded. */
export function useKeptInput(iframeRef: RefObject<HTMLIFrameElement | null>, windowId: string | undefined, html: string) {
  useEffect(() => {
    const onMessage = (event: MessageEvent) => {
      if (!windowId || !iframeRef.current || event.source !== iframeRef.current.contentWindow) return;
      const msg = event.data as { type?: unknown; fields?: unknown } | null;
      if (msg?.type !== "qx:form" || !msg.fields || typeof msg.fields !== "object") return;
      if (JSON.stringify(msg.fields).length <= MAX_LENGTH) kept.set(windowId, { html, fields: msg.fields });
    };
    window.addEventListener("message", onMessage);
    return () => window.removeEventListener("message", onMessage);
  }, [iframeRef, windowId, html]);

  return useCallback(() => {
    const saved = windowId ? kept.get(windowId) : undefined;
    // A window the agent has rewritten starts clean.
    if (saved?.html === html) iframeRef.current?.contentWindow?.postMessage({ type: "qx:form_restore", fields: saved.fields }, "*");
  }, [iframeRef, windowId, html]);
}
