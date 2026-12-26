import { useEffect, useId, useRef, useState, type ComponentType } from "react";
import DOMPurify from "dompurify";
import { CodeBlock } from "./CodeBlock";
import { HtmlWindowRenderer } from "./HtmlWindowRenderer";
import { MarkdownContent } from "./MarkdownContent";
import type { ChatWindow } from "./types";

export type UiTheme = "light" | "dark";

export interface WindowRuntimeError {
  message: string;
  stack?: string;
}

export interface WindowRendererProps<TPayload = Record<string, unknown>> {
  window: ChatWindow & { payload: TPayload };
  theme: UiTheme;
  threadId?: string | null;
  isFullscreen?: boolean;
  onRuntimeError?: (error: WindowRuntimeError | null) => void;
  onEscape?: () => void;
  onAnswerQuestion?: (windowId: string, answer: string | string[]) => Promise<void> | void;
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
    fontFamily: "Inter, system-ui, sans-serif",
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
    fontFamily: "Inter, system-ui, sans-serif",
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

interface NormalizedQuestionOption {
  id: string;
  label: string;
  description?: string;
}

function normalizeQuestionOptions(raw: unknown): NormalizedQuestionOption[] {
  if (!Array.isArray(raw)) return [];
  const result: NormalizedQuestionOption[] = [];
  for (let i = 0; i < raw.length; i += 1) {
    const item = raw[i];
    if (typeof item === "string" && item.trim()) {
      result.push({ id: item.trim(), label: item.trim() });
    } else if (item && typeof item === "object") {
      const obj = item as { id?: unknown; label?: unknown; description?: unknown };
      const label = typeof obj.label === "string" ? obj.label.trim() : "";
      if (!label) continue;
      const id = typeof obj.id === "string" && obj.id.trim() ? obj.id.trim() : label;
      const description =
        typeof obj.description === "string" && obj.description.trim()
          ? obj.description.trim()
          : undefined;
      result.push({ id, label, description });
    }
  }
  return result;
}

function TextWindowRenderer({ window: win }: WindowRendererProps) {
  const text =
    typeof win.payload?.text === "string"
      ? win.payload.text
      : typeof win.payload?.markdown === "string"
        ? win.payload.markdown
        : "";
  if (!text.trim()) return null;
  return (
    <div className="text-window-body">
      <MarkdownContent text={text} />
    </div>
  );
}

function QuestionWindowRenderer({ window: win, onAnswerQuestion }: WindowRendererProps) {
  const prompt =
    typeof win.payload?.prompt === "string" && win.payload.prompt.trim()
      ? win.payload.prompt.trim()
      : win.title;
  const options = normalizeQuestionOptions(win.payload?.options);
  const multiSelect = Boolean(win.payload?.multiSelect);
  const allowOther = win.payload?.allowOther !== false;

  const existingAnswer = win.payload?.answer;
  const answeredValues: string[] = Array.isArray(existingAnswer)
    ? existingAnswer.filter((v): v is string => typeof v === "string" && v.trim().length > 0)
    : typeof existingAnswer === "string" && existingAnswer.trim().length > 0
      ? [existingAnswer.trim()]
      : [];
  const isAnswered = answeredValues.length > 0;

  const [selected, setSelected] = useState<string[]>([]);
  const [otherText, setOtherText] = useState("");
  const [submitting, setSubmitting] = useState(false);

  const submitAnswer = (value: string | string[]) => {
    if (isAnswered || submitting || !onAnswerQuestion) return;
    setSubmitting(true);
    void Promise.resolve(onAnswerQuestion(win.id, value)).finally(() => {
      setSubmitting(false);
    });
  };

  const handleOptionClick = (opt: NormalizedQuestionOption) => {
    if (isAnswered || submitting) return;
    if (multiSelect) {
      setSelected((prev) =>
        prev.includes(opt.label) ? prev.filter((item) => item !== opt.label) : [...prev, opt.label],
      );
      return;
    }
    submitAnswer(opt.label);
  };

  const handleOtherSubmit = () => {
    const trimmed = otherText.trim();
    if (!trimmed) return;
    if (multiSelect) {
      const combined = Array.from(new Set([...selected, trimmed]));
      submitAnswer(combined);
      return;
    }
    submitAnswer(trimmed);
  };

  const handleMultiSubmit = () => {
    const trimmedOther = otherText.trim();
    const combined = trimmedOther ? Array.from(new Set([...selected, trimmedOther])) : selected;
    if (combined.length === 0) return;
    submitAnswer(combined);
  };

  const knownValues = new Set(options.flatMap((o) => [o.label, o.id]));
  const customAnswers = answeredValues.filter((v) => !knownValues.has(v));

  return (
    <div className="question-window" data-answered={isAnswered ? "true" : "false"}>
      {prompt && <div className="question-window-prompt">{prompt}</div>}

      {options.length > 0 && (
        <div className="question-window-options" role="group" aria-label={prompt}>
          {options.map((opt) => {
            const active = isAnswered
              ? answeredValues.includes(opt.label) || answeredValues.includes(opt.id)
              : selected.includes(opt.label);
            return (
              <button
                key={opt.id}
                type="button"
                className={`question-option${active ? " is-selected" : ""}${multiSelect ? " is-multi" : ""}`}
                disabled={isAnswered || submitting}
                aria-pressed={active}
                data-testid={`question-option:${win.id}:${opt.id}`}
                onClick={() => handleOptionClick(opt)}
              >
                <span className="question-option-label">
                  {multiSelect && (
                    <span className="question-option-check" aria-hidden="true">
                      {active ? "☑" : "☐"}
                    </span>
                  )}
                  {opt.label}
                </span>
                {opt.description && <span className="question-option-desc">{opt.description}</span>}
              </button>
            );
          })}
        </div>
      )}

      {isAnswered && customAnswers.length > 0 && (
        <div className="question-custom-answer" data-testid={`question-custom-answer:${win.id}`}>
          {customAnswers.join(", ")}
        </div>
      )}

      {!isAnswered && allowOther && (
        <div className="question-other-row">
          <input
            type="text"
            className="question-other-input"
            placeholder="Other…"
            aria-label="Other answer"
            value={otherText}
            disabled={submitting}
            onChange={(e) => setOtherText(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === "Enter") {
                e.preventDefault();
                handleOtherSubmit();
              }
            }}
          />
          {!multiSelect && otherText.trim() && (
            <button
              type="button"
              className="btn"
              disabled={submitting}
              onClick={handleOtherSubmit}
            >
              Send
            </button>
          )}
        </div>
      )}

      {!isAnswered && multiSelect && (
        <div className="question-submit-row">
          <button
            type="button"
            className="btn primary"
            disabled={submitting || (selected.length === 0 && !otherText.trim())}
            onClick={handleMultiSubmit}
          >
            Continue
          </button>
        </div>
      )}
    </div>
  );
}

export const WINDOW_RENDERERS: Record<string, ComponentType<WindowRendererProps>> = {
  mermaid: MermaidRenderer,
  code_preview: CodePreviewRenderer,
  html: HtmlWindowRenderer,
  question: QuestionWindowRenderer,
  text: TextWindowRenderer,
};

export function isFramelessWindow(type: string): boolean {
  return type === "question" || type === "text";
}

export function resolveWindowRenderer(type: string): ComponentType<WindowRendererProps> {
  return WINDOW_RENDERERS[type] ?? JsonFallbackRenderer;
}

export function getWindowSource(win: ChatWindow): { code: string; language: string } | null {
  if (win.type === "html" && typeof win.payload?.html === "string") {
    return { code: win.payload.html, language: "html" };
  }
  return null;
}
