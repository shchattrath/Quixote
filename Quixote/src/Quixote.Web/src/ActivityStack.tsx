import { useEffect, useId, useState } from "react";
import { ChevronDown, ChevronRight } from "lucide-react";
import type { SessionMessage } from "./types";

export type ActivityTone = "running" | "error" | "interrupted" | "completed";

const TONE_LABELS: Record<ActivityTone, string> = {
  running: "Running",
  error: "Failed",
  interrupted: "Interrupted",
  completed: "Completed",
};

function shortenPath(text: string): string {
  return text.replace(/(?<![:\w])(?:\/[^\s/]+){2,}\/([^\s/]+)/g, "$1");
}

function firstLine(text: string): string {
  const line = text
    .split(/\r?\n/)
    .map((part) => part.trim())
    .find((part) => part.length > 0);
  return line ?? text.trim();
}

export function formatActivityLabel(message: SessionMessage): { prefix: string; summary: string } {
  const clean = shortenPath(firstLine(message.text));
  if (message.role === "thought") {
    return { prefix: "Thinking", summary: clean || "…" };
  }
  if (message.role === "tool") {
    return { prefix: message.toolKind || "tool", summary: clean || message.toolCallId || "Tool call" };
  }
  return { prefix: "info", summary: clean.replace(/^Info:\s*/i, "") };
}

function isErrorStatus(item: SessionMessage): boolean {
  return item.toolStatus === "error" || item.toolStatus === "failed";
}

function isPendingTool(item: SessionMessage): boolean {
  return item.toolStatus === "running" || item.toolStatus === "pending";
}

export function deriveTone(
  items: SessionMessage[],
  isWorking = false,
  isActiveTurn = isWorking,
): ActivityTone {
  if (items.some(isErrorStatus)) {
    return "error";
  }
  const hasPending = items.some(isPendingTool);
  if (isWorking || (isActiveTurn && hasPending)) {
    return "running";
  }
  if (!isActiveTurn && hasPending) {
    return "interrupted";
  }
  return "completed";
}

export function ThinkingIndicator({ id = "thinking-live" }: { id?: string }) {
  const [elapsedSeconds, setElapsedSeconds] = useState(0);

  useEffect(() => {
    const startedAt = Date.now();
    setElapsedSeconds(0);
    const timer = window.setInterval(() => {
      setElapsedSeconds(Math.floor((Date.now() - startedAt) / 1000));
    }, 1000);
    return () => window.clearInterval(timer);
  }, []);

  return (
    <section
      className="activity-stack tone-running"
      data-testid={`activity-stack:${id}`}
      data-tone="running"
    >
      <div className="activity-stack-static" role="status">
        <span className="activity-stack-dot tone-running" aria-hidden="true" />
        <span className="activity-stack-preview">
          Thinking… <span aria-hidden="true">{elapsedSeconds}s</span>
        </span>
        <span className="pill soft activity-stack-count">working</span>
      </div>
    </section>
  );
}

export function findLatestThought(items: SessionMessage[]): SessionMessage | undefined {
  for (let i = items.length - 1; i >= 0; i -= 1) {
    if (items[i].role === "thought" && items[i].text.trim().length > 0) {
      return items[i];
    }
  }
  return undefined;
}

export function ActivityStack({
  id,
  items,
  isWorking = false,
  isActiveTurn = isWorking,
  highlightLatestThought = false,
}: {
  id: string;
  items: SessionMessage[];
  isWorking?: boolean;
  isActiveTurn?: boolean;
  highlightLatestThought?: boolean;
}) {
  const [open, setOpen] = useState(false);
  const panelId = useId();

  if (items.length === 0) return null;

  const tone = deriveTone(items, isWorking, isActiveTurn);
  const latestThought = highlightLatestThought && !open ? findLatestThought(items) : undefined;
  const failedItem = tone === "error" ? [...items].reverse().find(isErrorStatus) : undefined;
  const topItem = failedItem ?? items[items.length - 1];
  const topLabel = formatActivityLabel(topItem);
  const stepLabel = items.length === 1 ? "1 step" : `${items.length} steps`;
  const showSrTone = !open && tone !== "error";

  return (
    <section
      className={`activity-stack tone-${tone}`}
      data-testid={`activity-stack:${id}`}
      data-tone={tone}
    >
      <button
        type="button"
        className="activity-stack-toggle"
        aria-expanded={open}
        aria-controls={panelId}
        title={topItem.text}
        onClick={() => setOpen((v) => !v)}
      >
        <span className="activity-stack-chevron" aria-hidden="true">
          {open ? <ChevronDown size={13} /> : <ChevronRight size={13} />}
        </span>
        <span className={`activity-stack-dot tone-${tone}`} aria-hidden="true" />
        {showSrTone && <span className="sr-only">{TONE_LABELS[tone]}:</span>}
        <span className="activity-stack-preview">
          {open
            ? `Activity · ${stepLabel}`
            : `${tone === "error" ? "Failed: " : ""}${topLabel.prefix} · ${topLabel.summary}`}
        </span>
        <span className="pill soft activity-stack-count">
          {open ? TONE_LABELS[tone].toLowerCase() : stepLabel}
        </span>
      </button>

      {latestThought && (
        <div
          className="activity-stack-reasoning"
          data-testid="activity-stack-reasoning"
          role="region"
          aria-label="Agent reasoning"
          tabIndex={0}
        >
          {latestThought.text.trim()}
        </div>
      )}

      {open && (
        <ol id={panelId} className="activity-stack-list">
          {items.map((item, idx) => {
            const label = formatActivityLabel(item);
            const fullText =
              item.role === "assistant"
                ? item.text.trim().replace(/^Info:\s*/i, "")
                : item.text.trim();
            const displayStatus =
              !isActiveTurn && isPendingTool(item) ? "interrupted" : item.toolStatus;
            const testId =
              item.role === "tool"
                ? `message:tool:${item.toolCallId ?? item.id}`
                : `message:${item.role}:${item.id}`;
            return (
              <li key={item.id} className="activity-stack-item" data-testid={testId}>
                <span className="activity-stack-item-text">
                  <span className="activity-stack-idx">{idx + 1}.</span>{" "}
                  <strong>{label.prefix}</strong> · {fullText || label.summary}
                </span>
                {displayStatus && <span className="pill soft">{displayStatus}</span>}
              </li>
            );
          })}
        </ol>
      )}
    </section>
  );
}
