import ReactMarkdown from "react-markdown";
import remarkGfm from "remark-gfm";
import { CodeBlock } from "./CodeBlock";

export function MarkdownContent({ text }: { text: string }) {
  return (
    <div className="bubble-markdown">
      <ReactMarkdown
        remarkPlugins={[remarkGfm]}
        components={{
          a: ({ href, children }) =>
            href ? (
              <a href={href} target="_blank" rel="noopener noreferrer">
                {children}
              </a>
            ) : (
              <span>{children}</span>
            ),
          table: ({ children }) => (
            <div className="md-table-wrap">
              <table>{children}</table>
            </div>
          ),
          code: ({ className, children }) => {
            const match = /language-([\w-]+)/.exec(className || "");
            const raw = String(children);
            const isBlock = Boolean(match) || raw.includes("\n");
            if (!isBlock) {
              return <code className="md-inline-code">{children}</code>;
            }
            return <CodeBlock code={raw} language={match?.[1] || "text"} />;
          },
          pre: ({ children }) => <>{children}</>,
        }}
      >
        {text}
      </ReactMarkdown>
    </div>
  );
}
