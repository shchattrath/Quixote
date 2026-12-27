import { isTurnActive, PENDING_SESSION, type QueuedFollowUp } from "./useFollowUpQueue";
import type { ConnectionState } from "./types";

interface Props {
  items: QueuedFollowUp[];
  paused: string | null;
  sessionId: string | null;
  state: ConnectionState;
  canEdit: boolean;
  onSend: (id: string) => void;
  onRemove: (id: string) => void;
  onEdit: (item: QueuedFollowUp) => void;
  onResume: () => void;
}

export function FollowUpQueue({ items, paused, sessionId, state, canEdit, onSend, onRemove, onEdit, onResume }: Props) {
  if (items.length === 0) return null;
  const waiting = state === "WaitingPermission";
  const active = isTurnActive(state);
  const canSend = active || state === "Ready";
  const sendLabel = active ? "Interrupt and send" : "Send now";

  return (
    <section className="follow-up-queue" aria-label="Queued follow-ups">
      <div className="follow-up-head">
        <span role="status">{paused ? `Queue paused: ${paused}` : `${items.length} queued`}</span>
        {paused && items.some((item) => item.sessionId === sessionId) && (
          <button type="button" className="btn" disabled={state !== "Ready"} onClick={onResume}>
            Resume queue
          </button>
        )}
      </div>
      {waiting && <p className="follow-up-note">Answer the permission request first</p>}
      <ol>
        {items.map((item) => {
          const held = item.sessionId !== sessionId && item.sessionId !== PENDING_SESSION;
          const excerpt = item.text.slice(0, 40);
          return (
            <li key={item.id} data-testid="queued-item">
              <div className="follow-up-text">
                {item.text}
                {held && <span className="follow-up-note">From a previous session, won't be sent</span>}
              </div>
              <div className="row">
                {held ? (
                  <button
                    type="button"
                    className="btn"
                    aria-label={`Edit: ${excerpt}`}
                    disabled={!canEdit}
                    onClick={() => onEdit(item)}
                  >
                    Edit
                  </button>
                ) : (
                  <button
                    type="button"
                    className="btn"
                    aria-label={`${sendLabel}: ${excerpt}`}
                    disabled={waiting || !canSend}
                    onClick={() => onSend(item.id)}
                  >
                    {sendLabel}
                  </button>
                )}
                <button type="button" className="btn" aria-label={`Remove: ${excerpt}`} onClick={() => onRemove(item.id)}>
                  Remove
                </button>
              </div>
            </li>
          );
        })}
      </ol>
    </section>
  );
}
