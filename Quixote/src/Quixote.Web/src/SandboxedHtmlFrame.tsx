import { useCallback, useEffect, useMemo, useRef } from "react";
import { extractFrameToken, useWindowBridgeRelay } from "./useWindowBridgeRelay";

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
}

function withThemeBase(html: string, theme: "light" | "dark"): string {
  const isDark = theme === "dark";
  const styleTag = `<style data-qx-theme>html,body{color-scheme:${theme};background:${isDark ? "#1c1714" : "#f3efe6"};color:${isDark ? "#eee6dc" : "#2d2a25"};}</style>`;
  if (/<head[^>]*>/i.test(html)) {
    return html.replace(/<head[^>]*>/i, (m) => `${m}\n${styleTag}`);
  }
  return `${styleTag}\n${html}`;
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
}: SandboxedHtmlFrameProps) {
  const iframeRef = useRef<HTMLIFrameElement>(null);
  const resolvedToken = frameToken ?? extractFrameToken(src);

  useWindowBridgeRelay({ iframeRef, windowId, frameToken: resolvedToken });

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
      sandbox="allow-scripts"
      src={src || blobUrl}
      onLoad={sendTheme}
    />
  );
}
