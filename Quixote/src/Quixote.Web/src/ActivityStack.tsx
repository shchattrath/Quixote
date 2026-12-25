import { useId, useState } from "react";
import { ChevronDown, ChevronRight } from "lucide-react";
import type { SessionMessage } from "./types";

type ActivityTone = "running" | "error" | "completed";

const TONE_LABELS: Record<ActivityTone, string> = {
  running: "Running",
  error: "Failed",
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

function deriveTone(items: SessionMessage[]): ActivityTone {
  if (items.some(isErrorStatus)) {
    return "error";
  }
  if (items.some((item) => item.toolStatus === "running" || item.toolStatus === "pending")) {
    return "running";
  }
  return "completed";
}

export function ActivityStack({ id, items }: { id: string; items: SessionMessage[] }) {
  const [open, setOpen] = useState(false);
  const panelId = useId();

  if (items.length === 0) return null;

  const tone = deriveTone(items);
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

      {open && (
        <ol id={panelId} className="activity-stack-list">
          {items.map((item, idx) => {
            const label = formatActivityLabel(item);
            const testId =
              item.role === "tool"
                ? `message:tool:${item.toolCallId ?? item.id}`
                : `message:${item.role}:${item.id}`;
            return (
              <li key={item.id} className="activity-stack-item" data-testid={testId} title={item.text}>
                <span className="activity-stack-item-text">
                  <span className="activity-stack-idx">{idx + 1}.</span>{" "}
                  <strong>{label.prefix}</strong> · {label.summary}
                </span>
                {item.toolStatus && <span className="pill soft">{item.toolStatus}</span>}
              </li>
            );
          })}
        </ol>
      )}
    </section>
  );
}
