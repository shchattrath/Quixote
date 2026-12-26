import { useEffect, useMemo } from "react";

export interface SandboxedHtmlFrameProps {
  title: string;
  html: string;
  theme?: "light" | "dark";
  className?: string;
  testId?: string;
  reloadKey?: number;
}

function withThemeBase(html: string, theme: "light" | "dark"): string {
  const isDark = theme === "dark";
  const cspMeta = `<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: blob:; font-src data:; connect-src 'none';">`;
  const styleTag = `<style data-qx-theme>html,body{color-scheme:${theme};background:${isDark ? "#1c1714" : "#f3efe6"};color:${isDark ? "#eee6dc" : "#2d2a25"};}</style>`;
  const headInject = `${cspMeta}\n${styleTag}`;
  if (/<head\b[^>]*>/i.test(html)) {
    return html.replace(/<head\b[^>]*>/i, (m) => `${m}\n${headInject}`);
  }
  return `${headInject}\n${html}`;
}

export function SandboxedHtmlFrame({
  title,
  html,
  theme = "light",
  className = "subwindow-iframe",
  testId,
  reloadKey = 0,
}: SandboxedHtmlFrameProps) {
  const blobUrl = useMemo(() => {
    const blob = new Blob([withThemeBase(html, theme)], { type: "text/html" });
    return URL.createObjectURL(blob);
  }, [html, theme]);

  useEffect(() => {
    return () => {
      URL.revokeObjectURL(blobUrl);
    };
  }, [blobUrl]);

  return (
    <iframe
      key={reloadKey}
      className={className}
      data-testid={testId}
      title={title}
      sandbox="allow-scripts"
      src={blobUrl}
    />
  );
}
