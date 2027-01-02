import { useEffect, useRef, useState, type MouseEvent } from "react";
import { Check, Copy } from "lucide-react";
import { Highlight, type PrismTheme } from "prism-react-renderer";
import { copyText } from "./clipboard";

const JAPANDI_PRISM_THEME: PrismTheme = {
  plain: { color: "var(--ink)", backgroundColor: "transparent" },
  styles: [
    { types: ["comment", "prolog", "doctype", "cdata"], style: { color: "var(--syn-comment)", fontStyle: "italic" } },
    { types: ["keyword", "operator", "boolean", "important"], style: { color: "var(--syn-keyword)" } },
    { types: ["class-name", "builtin", "tag", "selector", "attr-name"], style: { color: "var(--syn-type)" } },
    { types: ["string", "char", "attr-value", "regex", "inserted"], style: { color: "var(--syn-string)" } },
    { types: ["function", "method", "property"], style: { color: "var(--syn-function)" } },
    { types: ["number", "constant", "symbol", "deleted"], style: { color: "var(--syn-number)" } },
    { types: ["punctuation"], style: { color: "var(--muted)" } },
  ],
};

export interface CodeBlockProps {
  code: string;
  language?: string;
  filePath?: string;
  showLineNumbers?: boolean;
  startLine?: number;
  highlightLines?: number[];
}

export function CodeBlock({
  code,
  language = "text",
  filePath,
  showLineNumbers = false,
  startLine = 1,
  highlightLines = [],
}: CodeBlockProps) {
  const [copied, setCopied] = useState(false);
  const copyTimerRef = useRef<number | null>(null);
  const highlighted = new Set(highlightLines);
  const trimmed = code.replace(/\n$/, "");

  useEffect(
    () => () => {
      if (copyTimerRef.current !== null) window.clearTimeout(copyTimerRef.current);
    },
    [],
  );

  const markCopied = () => {
    setCopied(true);
    if (copyTimerRef.current !== null) window.clearTimeout(copyTimerRef.current);
    copyTimerRef.current = window.setTimeout(() => {
      setCopied(false);
      copyTimerRef.current = null;
    }, 1600);
  };

  const handleCopy = (e: MouseEvent<HTMLButtonElement>) => {
    void copyText(trimmed, e.currentTarget.ownerDocument).then((ok) => {
      if (ok) markCopied();
    });
  };

  return (
    <div className="code-block">
      <div className="code-block-head">
        <span className="code-block-label">{filePath || language}</span>
        <button
          type="button"
          className="code-copy-btn"
          aria-label={copied ? "Copied code" : "Copy code"}
          onClick={handleCopy}
        >
          {copied ? <Check size={13} /> : <Copy size={13} />}
          <span aria-live="polite">{copied ? "Copied" : "Copy"}</span>
        </button>
      </div>
      <div className="code-block-scroll">
        <Highlight theme={JAPANDI_PRISM_THEME} code={trimmed} language={language}>
          {({ tokens, getLineProps, getTokenProps }) => (
            <pre className="code-block-pre">
              {tokens.map((line, idx) => {
                const lineNumber = startLine + idx;
                const isHighlighted = highlighted.has(lineNumber);
                const lineProps = getLineProps({ line });
                return (
                  <div
                    key={idx}
                    {...lineProps}
                    className={`code-line${isHighlighted ? " is-highlighted" : ""}`}
                  >
                    {showLineNumbers && (
                      <span className="code-line-no" aria-hidden="true">
                        {lineNumber}
                      </span>
                    )}
                    <span className="code-line-content">
                      {line.map((token, tokenIdx) => (
                        <span key={tokenIdx} {...getTokenProps({ token })} />
                      ))}
                    </span>
                  </div>
                );
              })}
            </pre>
          )}
        </Highlight>
      </div>
    </div>
  );
}
