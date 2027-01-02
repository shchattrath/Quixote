import { useEffect, useRef, useState } from "react";
import { Check, Copy } from "lucide-react";
import { copyText } from "./clipboard";

/** What went wrong in a window, wherever the window sits. */
export function WindowErrorBar({ id, message, stack }: { id: string; message: string; stack?: string }) {
  const [copied, setCopied] = useState(false);
  const timer = useRef<number>();
  useEffect(() => () => window.clearTimeout(timer.current), []);
  const copy = (event: React.MouseEvent<HTMLElement>) => {
    void copyText(stack ? `${message}\n${stack}` : message, event.currentTarget.ownerDocument).then((ok) => {
      if (!ok) return;
      setCopied(true);
      window.clearTimeout(timer.current);
      timer.current = window.setTimeout(() => setCopied(false), 1500);
    });
  };
  return (
    <div className="chat-window-error-bar" role="alert" data-testid={`window-error:${id}`}>
      <span className="window-error-msg">{message}</span>
      <button type="button" className="code-copy-btn" aria-label={copied ? "Copied error" : "Copy error"} onClick={copy}>
        {copied ? <Check size={12} /> : <Copy size={12} />}
        <span>{copied ? "Copied" : "Copy error"}</span>
      </button>
    </div>
  );
}
