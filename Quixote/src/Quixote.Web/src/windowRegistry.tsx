import { useEffect, useId, useRef, useState, type ComponentType } from "react";
import DOMPurify from "dompurify";
import { CodeBlock } from "./CodeBlock";
import { HtmlWindowRenderer } from "./HtmlWindowRenderer";
import { PlainChatFallback, PrivilegedChatWindow, type PrivilegedChatWindowProps } from "./windows/chat";
import type { ChatWindow } from "./types";

export type UiTheme = "light" | "dark";

export interface WindowRuntimeError {
  message: string;
  stack?: string;
}

export interface WindowFallbackProps {
  windowId?: string;
  title?: string;
  error?: string | null;
  onRetry?: () => void;
}

/**
 * Compiled-only window capability descriptor.
 * Trust and host capabilities come strictly from this registry, never from agent manifests.
 */
export type WindowDescriptor =
  | {
      type: string;
      privileged: true;
      chrome: "none";
      pinned: true;
      fullSize: true;
      hostsWindows: true;
      render: ComponentType<PrivilegedChatWindowProps>;
      fallback: ComponentType<WindowFallbackProps>;
    }
  | {
      type: string;
      privileged: false;
      chrome: "standard";
      pinned: false;
      fullSize: false;
      hostsWindows: false;
      render: ComponentType<WindowRendererProps>;
      fallback: ComponentType<WindowFallbackProps>;
    };

export interface WindowRendererProps<TPayload = Record<string, unknown>> {
  window: ChatWindow & { payload: TPayload };
  theme: UiTheme;
  isFullscreen?: boolean;
  mode?: "inline" | "float" | "docked" | "fullscreen";
  reloadSeq?: number;
  onRuntimeError?: (error: WindowRuntimeError | null) => void;
  onEscape?: () => void;
}

const MERMAID_THEMES: Record<UiTheme, Record<string, string>> = {
  light: {
    primaryColor: "#e4ebe3",
    primaryTextColor: "#2c2824",
    primaryBorderColor: "#9eb29c",
    secondaryColor: "#e5e9ec",
    secondaryBorderColor: "#99a9b5",
    tertiaryColor: "#efe3dc",
    tertiaryBorderColor: "#c5a08d",
    noteBkgColor: "#f1ead8",
    noteBorderColor: "#c4b082",
    lineColor: "#6d7472",
    textColor: "#2c2824",
    mainBkg: "#e4ebe3",
    fontFamily: "Bitter, Georgia, serif",
  },
  dark: {
    primaryColor: "#29332b",
    primaryTextColor: "#eee6dc",
    primaryBorderColor: "#5c7461",
    secondaryColor: "#272e34",
    secondaryBorderColor: "#576a7a",
    tertiaryColor: "#372823",
    tertiaryBorderColor: "#8a5c4b",
    noteBkgColor: "#332d22",
    noteBorderColor: "#7e6b48",
    lineColor: "#959d9b",
    textColor: "#eee6dc",
    mainBkg: "#29332b",
    fontFamily: "Bitter, Georgia, serif",
  },
};

function MermaidRenderer({ window: win, theme }: WindowRendererProps) {
  const source = typeof win.payload?.source === "string" ? win.payload.source : "";
  const [svg, setSvg] = useState("");
  const [renderError, setRenderError] = useState("");
  const [showSource, setShowSource] = useState(false);
  const reactId = useId().replace(/[^a-zA-Z0-9_-]/g, "");
  const seqRef = useRef(0);

  useEffect(() => {
    if (!source.trim()) {
      setSvg("");
      setRenderError("");
      return;
    }

    let cancelled = false;
    const delay = win.status === "streaming" ? 250 : 0;

    const timer = globalThis.setTimeout(() => {
      void (async () => {
        try {
          const { default: mermaid } = await import("mermaid");
          mermaid.initialize({
            startOnLoad: false,
            securityLevel: "strict",
            theme: "base",
            themeVariables: MERMAID_THEMES[theme],
          });
          const renderId = `qx-mmd-${reactId}-${++seqRef.current}`;
          const { svg: rawSvg } = await mermaid.render(renderId, source);
          const cleanSvg = DOMPurify.sanitize(rawSvg, {
            USE_PROFILES: { svg: true, svgFilters: true },
          });
          if (!cancelled) {
            setSvg(cleanSvg);
            setRenderError("");
          }
        } catch (cause) {
          if (cancelled) return;
          // Retain last valid SVG while streaming partial diagram syntax.
          if (win.status !== "streaming") {
            setSvg("");
            setRenderError(cause instanceof Error ? cause.message : String(cause));
          }
        }
      })();
    }, delay);

    return () => {
      cancelled = true;
      globalThis.clearTimeout(timer);
    };
  }, [source, theme, win.status, reactId]);

  if (renderError) {
    return (
      <div className="window-error-body" role="alert">
        <div className="window-error-msg">Diagram render error: {renderError}</div>
        <button
          type="button"
          className="btn"
          aria-expanded={showSource}
          onClick={() => setShowSource((v) => !v)}
        >
          {showSource ? "Hide source" : "View source"}
        </button>
        {showSource && <CodeBlock code={source} language="mermaid" />}
      </div>
    );
  }

  if (!source.trim()) {
    return (
      <div className="window-loading" role="status">
        {win.status === "streaming" ? "Waiting for diagram…" : "No diagram source."}
      </div>
    );
  }

  if (!svg) {
    return (
      <div className="window-loading" role="status">
        Rendering diagram…
      </div>
    );
  }

  return (
    <div
      className="mermaid-stage"
      role="img"
      aria-label={win.title || "Mermaid diagram"}
      dangerouslySetInnerHTML={{ __html: svg }}
    />
  );
}

function CodePreviewRenderer({ window: win }: WindowRendererProps) {
  const code = typeof win.payload?.code === "string" ? win.payload.code : "";
  const language = typeof win.payload?.language === "string" ? win.payload.language : "text";
  const filePath = typeof win.payload?.filePath === "string" ? win.payload.filePath : undefined;
  const startLine =
    typeof win.payload?.startLine === "number" &&
    Number.isInteger(win.payload.startLine) &&
    win.payload.startLine > 0
      ? win.payload.startLine
      : 1;
  const highlightLines = Array.isArray(win.payload?.highlightLines)
    ? win.payload.highlightLines.filter((n): n is number => typeof n === "number")
    : [];

  return (
    <CodeBlock
      code={code}
      language={language}
      filePath={filePath}
      showLineNumbers
      startLine={startLine}
      highlightLines={highlightLines}
    />
  );
}

export function JsonFallbackRenderer({ window: win }: WindowRendererProps) {
  return (
    <div className="window-json-wrap">
      <pre className="code window-json">{JSON.stringify(win.payload ?? {}, null, 2)}</pre>
    </div>
  );
}

function StandardWindowFallback({ title, error }: WindowFallbackProps) {
  return (
    <div className="window-error-body" role="alert">
      <div className="window-error-msg">
        {title ? `${title}: ` : ""}
        {error || "This window encountered an error."}
      </div>
    </div>
  );
}

export const WINDOW_DESCRIPTORS: Record<string, WindowDescriptor> = {
  chat: {
    type: "chat",
    privileged: true,
    chrome: "none",
    pinned: true,
    fullSize: true,
    hostsWindows: true,
    render: PrivilegedChatWindow,
    fallback: PlainChatFallback,
  },
  mermaid: {
    type: "mermaid",
    privileged: false,
    chrome: "standard",
    pinned: false,
    fullSize: false,
    hostsWindows: false,
    render: MermaidRenderer,
    fallback: StandardWindowFallback,
  },
  code_preview: {
    type: "code_preview",
    privileged: false,
    chrome: "standard",
    pinned: false,
    fullSize: false,
    hostsWindows: false,
    render: CodePreviewRenderer,
    fallback: StandardWindowFallback,
  },
  html: {
    type: "html",
    privileged: false,
    chrome: "standard",
    pinned: false,
    fullSize: false,
    hostsWindows: false,
    render: HtmlWindowRenderer,
    fallback: StandardWindowFallback,
  },
};

export function resolveWindowDescriptor(type: string): WindowDescriptor {
  return (
    WINDOW_DESCRIPTORS[type] ?? {
      type,
      privileged: false,
      chrome: "standard",
      pinned: false,
      fullSize: false,
      hostsWindows: false,
      render: JsonFallbackRenderer,
      fallback: StandardWindowFallback,
    }
  );
}

export function resolveWindowRenderer(type: string): ComponentType<WindowRendererProps> {
  const desc = WINDOW_DESCRIPTORS[type];
  return desc && !desc.privileged ? desc.render : JsonFallbackRenderer;
}

export function getWindowSource(win: ChatWindow): { code: string; language: string } | null {
  if (win.type === "html" && typeof win.payload?.html === "string") {
    return { code: win.payload.html, language: "html" };
  }
  return null;
}
