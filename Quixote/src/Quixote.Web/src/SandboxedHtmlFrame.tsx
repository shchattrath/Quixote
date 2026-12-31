import { useCallback, useEffect, useMemo, useRef } from "react";
import { extractFrameToken, useWindowBridgeRelay } from "./useWindowBridgeRelay";
import { useKeptInput } from "./useKeptInput";
import { useFrameAgent } from "./useFrameAgent";
import { hearPage } from "./windowOptions";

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
  /** The window's latest data, pushed in without reloading the page. */
  data?: unknown;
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
  const styleTag = `<style data-qx-theme>html,body{color-scheme:${theme};background:${isDark ? "#2e2621" : "#fbf9f4"};color:${isDark ? "#eee6dc" : "#2d2a25"};}</style>`;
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
  data,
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
    const onMessage = (event: MessageEvent) => {
      if (!iframeRef.current || event.source !== iframeRef.current.contentWindow) return;
      const msg = event.data as Record<string, unknown> | null;
      if (!msg || typeof msg !== "object") return;
      if (msg.type !== "qx:request_internet") return void (windowId && hearPage(windowId, msg));
      const reason = typeof msg.reason === "string" ? msg.reason.slice(0, 240) : "";
      onRequestInternet?.(reason);
    };
    window.addEventListener("message", onMessage);
    return () => window.removeEventListener("message", onMessage);
  }, [windowId, onRequestInternet]);

  const restoreInput = useKeptInput(iframeRef, windowId, html);
  useFrameAgent(iframeRef, agentActivity, onAgentSubscribe, onOpenChat);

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

  const sendData = useCallback(() => {
    if (data !== undefined) iframeRef.current?.contentWindow?.postMessage({ type: "qx:data", data }, "*");
  }, [data]);
  useEffect(sendData, [sendData]);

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
      onLoad={() => { sendTheme(); sendData(); restoreInput(); }}
    />
  );
}
