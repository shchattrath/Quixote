import { useCallback, useEffect, useMemo, useRef } from "react";
import { extractFrameToken, useWindowBridgeRelay } from "./useWindowBridgeRelay";

export const WINDOW_SANDBOX = "allow-scripts allow-forms allow-downloads allow-modals";

const BLOB_FALLBACK_CSP =
  "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
  "img-src data: blob:; font-src data:; connect-src 'none'; object-src 'none'; " +
  "base-uri 'none'; form-action 'none'";

export interface SandboxedHtmlFrameProps {
  title: string;
  html: string;
  src?: string;
  windowId?: string;
  frameToken?: string;
  theme?: "light" | "dark";
  className?: string;
  testId?: string;
  reloadKey?: number;
  onRequestInternet?: (reason: string) => void;
  internetDecision?: { seq: number; approved: boolean } | null;
  /** Sent to the window once it has asked for it with quixote.onAgent. */
  agentActivity?: object | null;
  onAgentSubscribe?: () => void;
  onOpenChat?: () => void;
}

function withThemeBase(html: string, theme: "light" | "dark"): string {
  const isDark = theme === "dark";
  const metaCsp = `<meta http-equiv="Content-Security-Policy" content="${BLOB_FALLBACK_CSP}">`;
  const styleTag = `<style data-qx-theme>html,body{color-scheme:${theme};background:${isDark ? "#1c1714" : "#f3efe6"};color:${isDark ? "#eee6dc" : "#2d2a25"};}</style>`;
  const inject = `${metaCsp}\n${styleTag}`;
  if (/<head[^>]*>/i.test(html)) {
    return html.replace(/<head[^>]*>/i, (m) => `${m}\n${inject}`);
  }
  return `${inject}\n${html}`;
}

export function SandboxedHtmlFrame({
  title,
  html,
  src,
  windowId,
  frameToken,
  theme = "light",
  className = "subwindow-iframe",
  testId,
  reloadKey = 0,
  onRequestInternet,
  internetDecision,
  agentActivity,
  onAgentSubscribe,
  onOpenChat,
}: SandboxedHtmlFrameProps) {
  const iframeRef = useRef<HTMLIFrameElement>(null);
  const resolvedToken = frameToken ?? extractFrameToken(src);

  useWindowBridgeRelay({ iframeRef, windowId, frameToken: resolvedToken });

  useEffect(() => {
    if (!onRequestInternet) return;
    const onMessage = (event: MessageEvent) => {
      if (!iframeRef.current || event.source !== iframeRef.current.contentWindow) return;
      const msg = event.data as Record<string, unknown> | null;
      if (!msg || typeof msg !== "object" || msg.type !== "qx:request_internet") return;
      const reason = typeof msg.reason === "string" ? msg.reason.slice(0, 240) : "";
      onRequestInternet(reason);
    };
    window.addEventListener("message", onMessage);
    return () => window.removeEventListener("message", onMessage);
  }, [onRequestInternet]);

  useEffect(() => {
    const onMessage = (event: MessageEvent) => {
      if (!iframeRef.current || event.source !== iframeRef.current.contentWindow) return;
      const type = (event.data as { type?: unknown } | null)?.type;
      if (type === "qx:agent_subscribe") {
        onAgentSubscribe?.();
        // A page that reloaded itself has the same address, so nothing else would resend this.
        if (activityRef.current) iframeRef.current.contentWindow?.postMessage({ type: "qx:agent", agent: activityRef.current }, "*");
      }
      // Only on the user's own click inside this window: a window must not open the chat by itself.
      const owner = iframeRef.current.ownerDocument; // a popped-out window has its own
      if (type === "qx:open_chat" && owner.activeElement === iframeRef.current && owner.defaultView?.navigator.userActivation?.isActive) onOpenChat?.();
    };
    window.addEventListener("message", onMessage);
    return () => window.removeEventListener("message", onMessage);
  }, [onAgentSubscribe, onOpenChat]);

  const activityRef = useRef(agentActivity);
  activityRef.current = agentActivity;
  useEffect(() => {
    if (agentActivity) iframeRef.current?.contentWindow?.postMessage({ type: "qx:agent", agent: agentActivity }, "*");
  }, [agentActivity]);

  useEffect(() => {
    if (!internetDecision) return;
    iframeRef.current?.contentWindow?.postMessage(
      { type: "qx:internet_result", approved: internetDecision.approved },
      "*",
    );
  }, [internetDecision]);

  const sendTheme = useCallback(() => {
    iframeRef.current?.contentWindow?.postMessage({ type: "qx:theme", theme }, "*");
  }, [theme]);

  useEffect(() => {
    sendTheme();
  }, [sendTheme]);

  const blobUrl = useMemo(() => {
    if (src) return "";
    const blob = new Blob([withThemeBase(html, theme)], { type: "text/html" });
    return URL.createObjectURL(blob);
  }, [html, src, theme]);

  useEffect(() => {
    if (!blobUrl) return;
    return () => {
      URL.revokeObjectURL(blobUrl);
    };
  }, [blobUrl]);

  return (
    <iframe
      ref={iframeRef}
      key={reloadKey}
      className={className}
      data-testid={testId}
      title={title}
      sandbox={WINDOW_SANDBOX}
      src={src || blobUrl}
      onLoad={sendTheme}
    />
  );
}
