import { useEffect, useRef, useState } from "react";
import { Check, Copy } from "lucide-react";

/** What went wrong in a window, wherever the window sits. */
export function WindowErrorBar({ id, message, stack }: { id: string; message: string; stack?: string }) {
  const [copied, setCopied] = useState(false);
  const timer = useRef<number>();
  useEffect(() => () => window.clearTimeout(timer.current), []);
  const copy = (event: React.MouseEvent<HTMLElement>) => {
    // A popped-out window has its own clipboard permission.
    const view = event.currentTarget.ownerDocument.defaultView ?? window;
    void view.navigator.clipboard?.writeText(stack ? `${message}\n${stack}` : message).then(() => {
      setCopied(true);
      window.clearTimeout(timer.current);
      timer.current = window.setTimeout(() => setCopied(false), 1500);
    }).catch(() => {});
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
