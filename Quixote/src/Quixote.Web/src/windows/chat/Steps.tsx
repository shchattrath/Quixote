import { useEffect, useId, useLayoutEffect, useRef, useState } from "react";
import { deriveTone, findLatestThought, formatActivityLabel } from "../../ActivityStack";
import { MarkdownContent } from "../../MarkdownContent";
import type { SessionMessage } from "../../types";

const KINDS: Record<string, string> = { read: "read", search: "search", execute: "run", edit: "edit", delete: "delete", move: "move", fetch: "fetch", think: "think" };
const seconds = (from: number, to: number) => (Number.isFinite(to - from) ? `${Math.max(0, Math.round((to - from) / 1000))}s` : "");

// A step that arrives while the agent works slides in the way a new chat does in the side bar, and its square pops.
const arrive = (row: HTMLLIElement) => {
  if (window.matchMedia("(prefers-reduced-motion: reduce)").matches) return;
  // No end frame: the row slides to whatever height it has, "Show all" included once it appears.
  row.animate([{ height: "0px", paddingBlock: "0px", opacity: 0, transform: "translateX(-26px)", offset: 0 }],
    { duration: 400, easing: "cubic-bezier(.22, 1, .36, 1)" });
  row.querySelector("i")!.animate({ transform: ["scale(2.6)", "none"], opacity: [0, 1] }, { duration: 300, delay: 150, fill: "backwards" });
};

/** Reasoning as formatted text: the latest four lines, or all of it once asked. */
function Thought({ text }: { text: string }) {
  const [open, setOpen] = useState(false);
  const [long, setLong] = useState(false);
  const body = useRef<HTMLDivElement>(null);
  const clip = useRef<HTMLDivElement>(null);
  const from = useRef<number | undefined>(undefined);
  const toggle = () => {
    from.current = clip.current!.offsetHeight;
    setOpen(!open);
  };
  // Slide from the height it had to the height it now has.
  useLayoutEffect(() => {
    const el = clip.current!;
    el.getAnimations().forEach((running) => running.cancel()); // a second click mid-slide would measure the slide
    if (from.current === undefined || window.matchMedia("(prefers-reduced-motion: reduce)").matches) return;
    el.animate({ height: [`${from.current}px`, `${el.offsetHeight}px`], maxHeight: ["none", "none"] }, { duration: 350, easing: "ease" });
  }, [open]);
  useEffect(() => {
    const el = body.current!;
    const sizes = new ResizeObserver(() => setLong(el.offsetHeight > 77)); // four 19px lines
    sizes.observe(el);
    return () => sizes.disconnect();
  }, []);
  return (
    <div
      className={`cw-thought${long ? " is-long" : ""}${open ? " is-open" : ""}`}
      onClick={(event) => {
        // A link, a button or a selection is not a request to open the text.
        if (long && !(event.target as Element).closest("a, button") && !String(window.getSelection())) toggle();
      }}
    >
      <div className="cw-thought-clip" ref={clip}>
        <div ref={body}>
          <MarkdownContent text={text} />
        </div>
      </div>
      {long && (
        <button type="button" aria-expanded={open} onClick={toggle}>
          {open ? "Show less" : "Show all"}
        </button>
      )}
    </div>
  );
}

/** What the agent did for one reply: open while its turn runs, then folded to one line that reopens. */
export function Steps({ id, items, live, endedAt, waiting }: {
  id: string;
  items: SessionMessage[];
  /** This card's turn is still going. */
  live: boolean;
  /** When what followed the steps began, if anything has. */
  endedAt?: string;
  /** A permission request is up: a folded card still shows the latest reasoning. */
  waiting: boolean;
}) {
  const [picked, setPicked] = useState<boolean | null>(null);
  const [now, setNow] = useState(() => Date.now());
  const [stopped, setStopped] = useState<number>();
  const wasLive = useRef(live);
  const panel = useId();
  const open = picked ?? live;
  const fresh = useRef(false);
  const mounted = useRef(false);
  fresh.current = live && (mounted.current || items.length === 1); // a card reopened mid-turn shows its steps as they were
  useEffect(() => { mounted.current = true; }, []);
  const [enter] = useState(() => (row: HTMLLIElement | null) => { if (row && fresh.current) arrive(row); });
  const running = live && !endedAt;

  useEffect(() => {
    if (wasLive.current && !live) {
      setStopped(Date.now());
      setPicked(null);
    }
    wasLive.current = live;
  }, [live]);

  useEffect(() => {
    if (!running) return;
    setNow(Date.now());
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, [running]);

  const tone = deriveTone(items, live, live);
  const end = endedAt ? Date.parse(endedAt) : running ? now : (stopped ?? NaN);
  const count = items.length === 1 ? "1 step" : `${items.length} steps`;
  const took = seconds(Date.parse(items[0].timestamp), end);
  const outcome = tone === "error" ? "failed" : tone === "interrupted" ? "interrupted" : took && `done in ${took}`;
  const thought = waiting && !open ? findLatestThought(items) : undefined;

  return (
    <section className={`cw-steps${open ? "" : " is-shut"}${live ? " is-live" : ""}`} data-testid={`activity-stack:${id}`} data-tone={tone}>
      <button type="button" className="cw-steps-head" aria-expanded={open} aria-controls={panel} onClick={() => setPicked(!open)}>
        <b>{live ? "Working" : count}</b>
        <span>{live ? count : outcome}</span>
      </button>
      {thought && (
        <div className="activity-stack-reasoning" data-testid="activity-stack-reasoning" role="region" aria-label="Agent reasoning">
          <Thought key={thought.id} text={thought.text.trim()} />
        </div>
      )}
      <div className="cw-steps-body">
        <ol id={panel}>
          {items.map((item, index) => {
            const tool = item.role === "tool";
            const pending = item.toolStatus === "running" || item.toolStatus === "pending";
            const failed = item.toolStatus === "error" || item.toolStatus === "failed";
            const current = running && index === items.length - 1;
            const note = failed ? "failed" : pending && !live ? "interrupted" : "";
            const next = items[index + 1];
            return (
              <li
                key={index} // ids can change when read back; a row must not arrive twice
                ref={enter}
                className={[current && "is-now", failed && "is-failed", item.role === "thought" && "is-thought"].filter(Boolean).join(" ")}
                data-testid={tool ? `message:tool:${item.toolCallId ?? item.id}` : `message:${item.role}:${item.id}`}
              >
                <i aria-hidden />
                <code>{tool ? (KINDS[item.toolKind ?? ""] ?? "tool") : item.role === "thought" ? "think" : "info"}</code>
                {item.role === "thought" ? <Thought text={item.text.trim()} /> : (() => {
                  const full = item.text.trim();
                  const summary = tool ? formatActivityLabel(item).summary : full.replace(/^Info:\s*/i, "");
                  return full.includes("\n") || full !== summary ? (
                    <details className="cw-step-detail">
                      <summary title={full}>{summary}</summary>
                      <pre>{full}</pre>
                    </details>
                  ) : (
                    <span title={full}>{summary}</span>
                  );
                })()}
                <time>{note || seconds(Date.parse(item.timestamp), next ? Date.parse(next.timestamp) : end)}</time>
              </li>
            );
          })}
        </ol>
      </div>
    </section>
  );
}
