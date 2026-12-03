import { useEffect, useRef, useState } from "react";

type MessagePart =
  | { type: "text"; value: string }
  | { type: "html"; value: string };

const HTML_FENCE = /```html[^\S\r\n]*\r?\n([\s\S]*?)```/giu;
const DOCUMENT_CSP = [
  "default-src 'none'",
  "img-src data: blob:",
  "style-src 'unsafe-inline'",
  "connect-src 'none'",
  "font-src 'none'",
  "media-src 'none'",
  "object-src 'none'",
  "frame-src 'none'",
  "base-uri 'none'",
  "form-action 'none'",
].join("; ");

export function HtmlMessageContent({ text }: { text: string }) {
  const parts = splitMessage(text);
  return <div className="message-content">
    {parts.map((part, index) => part.type === "html"
      ? <HtmlArtifactCard key={`${index}-${part.value.length}`} source={part.value} />
      : <span className="message-prose" key={index}>{part.value}</span>)}
  </div>;
}

function splitMessage(text: string): MessagePart[] {
  const parts: MessagePart[] = [];
  let cursor = 0;
  for (const match of text.matchAll(HTML_FENCE)) {
    const index = match.index ?? 0;
    if (index > cursor) parts.push({ type: "text", value: text.slice(cursor, index) });
    parts.push({ type: "html", value: match[1]?.trim() ?? "" });
    cursor = index + match[0].length;
  }
  if (cursor < text.length) parts.push({ type: "text", value: text.slice(cursor) });
  return parts.length ? parts : [{ type: "text", value: text }];
}

function HtmlArtifactCard({ source }: { source: string }) {
  const [open, setOpen] = useState(false);
  const [showSource, setShowSource] = useState(false);
  const [copyState, setCopyState] = useState<"idle" | "copied" | "failed">("idle");
  const closeButton = useRef<HTMLButtonElement>(null);
  const title = documentTitle(source);

  useEffect(() => {
    if (!open) return;
    const previousFocus = document.activeElement as HTMLElement | null;
    const previousOverflow = document.body.style.overflow;
    document.body.style.overflow = "hidden";
    closeButton.current?.focus();
    const closeOnEscape = (event: KeyboardEvent) => {
      if (event.key === "Escape") setOpen(false);
    };
    window.addEventListener("keydown", closeOnEscape);
    return () => {
      window.removeEventListener("keydown", closeOnEscape);
      document.body.style.overflow = previousOverflow;
      previousFocus?.focus();
    };
  }, [open]);

  const copySource = async () => {
    try {
      await navigator.clipboard.writeText(source);
      setCopyState("copied");
      window.setTimeout(() => setCopyState("idle"), 1500);
    } catch {
      setCopyState("failed");
    }
  };

  return <>
    <section className="html-artifact" aria-label="HTML document">
      <div className="html-artifact-mark" aria-hidden="true">&lt;/&gt;</div>
      <div className="html-artifact-copy">
        <span className="label">HTML Document</span>
        <strong>{title}</strong>
      </div>
      <button className="btn small" type="button" onClick={() => setOpen(true)}>Open preview</button>
    </section>
    {open && <div
      className="html-preview-backdrop"
      role="presentation"
      onMouseDown={(event) => {
        if (event.target === event.currentTarget) setOpen(false);
      }}
    >
      <section className="html-preview-window" role="dialog" aria-modal="true" aria-labelledby="html-preview-title">
        <header className="html-preview-head">
          <div>
            <span className="label">HTML Document</span>
            <h2 id="html-preview-title">{title}</h2>
          </div>
          <div className="row tight">
            <button className="btn small" type="button" aria-pressed={showSource} onClick={() => setShowSource((value) => !value)}>
              {showSource ? "Preview" : "Source"}
            </button>
            {showSource && <button className="btn small" type="button" onClick={() => void copySource()}>
              {copyState === "copied" ? "Copied" : copyState === "failed" ? "Copy failed" : "Copy"}
            </button>}
            <button ref={closeButton} className="html-preview-close" type="button" aria-label="Close HTML preview" onClick={() => setOpen(false)}>
              Close
            </button>
          </div>
        </header>
        <div className="html-preview-body">
          {showSource
            ? <pre className="html-preview-source"><code>{source}</code></pre>
            : <iframe
                className="html-preview-frame"
                title={`${title} preview`}
                sandbox=""
                srcDoc={documentWithPolicy(source)}
              />}
        </div>
      </section>
    </div>}
  </>;
}

function documentTitle(source: string): string {
  const document = new DOMParser().parseFromString(source, "text/html");
  const title = document.querySelector("title")?.textContent?.trim()
    || document.querySelector("h1")?.textContent?.trim();
  return title || "Untitled document";
}

function documentWithPolicy(source: string): string {
  const policy = `<meta http-equiv="Content-Security-Policy" content="${DOCUMENT_CSP}">`;
  if (/<head(?:\s[^>]*)?>/iu.test(source)) return source.replace(/<head(?:\s[^>]*)?>/iu, `$&${policy}`);
  if (/<html(?:\s[^>]*)?>/iu.test(source)) return source.replace(/<html(?:\s[^>]*)?>/iu, `$&<head>${policy}</head>`);
  return `<!doctype html><html><head>${policy}<meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"></head><body>${source}</body></html>`;
}
