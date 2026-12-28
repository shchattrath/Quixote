// Messages between a window's frame and its own agent: quixote.onAgent and quixote.openChat.
import { useEffect, useRef, type RefObject } from "react";

export function useFrameAgent(iframeRef: RefObject<HTMLIFrameElement | null>, activity?: object | null, onSubscribe?: () => void, onOpenChat?: () => void) {
  const activityRef = useRef(activity);
  activityRef.current = activity;
  useEffect(() => {
    const onMessage = (event: MessageEvent) => {
      if (!iframeRef.current || event.source !== iframeRef.current.contentWindow) return;
      const type = (event.data as { type?: unknown } | null)?.type;
      if (type === "qx:agent_subscribe") {
        onSubscribe?.();
        // A page that reloaded itself has the same address, so nothing else would resend this.
        if (activityRef.current) iframeRef.current.contentWindow?.postMessage({ type: "qx:agent", agent: activityRef.current }, "*");
      }
      // Only on the user's own click inside this window: a window must not open the chat by itself.
      const owner = iframeRef.current.ownerDocument; // a popped-out window has its own
      if (type === "qx:open_chat" && owner.activeElement === iframeRef.current && owner.defaultView?.navigator.userActivation?.isActive) onOpenChat?.();
    };
    window.addEventListener("message", onMessage);
    return () => window.removeEventListener("message", onMessage);
  }, [iframeRef, onSubscribe, onOpenChat]);
  useEffect(() => {
    if (activity) iframeRef.current?.contentWindow?.postMessage({ type: "qx:agent", agent: activity }, "*");
  }, [iframeRef, activity]);
}
