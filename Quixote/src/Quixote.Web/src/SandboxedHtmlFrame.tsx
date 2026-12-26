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
  const styleTag = `<style data-qx-theme>html,body{color-scheme:${theme};background:${isDark ? "#1c1714" : "#f3efe6"};color:${isDark ? "#eee6dc" : "#2d2a25"};}</style>`;
  if (/<head[^>]*>/i.test(html)) {
    return html.replace(/<head[^>]*>/i, (m) => `${m}\n${styleTag}`);
  }
  return `${styleTag}\n${html}`;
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
