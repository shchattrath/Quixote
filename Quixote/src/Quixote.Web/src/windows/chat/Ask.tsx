import { detailNotice, readableDetail } from "../../ChatParts";
import type { PermissionRequest } from "../../types";

/** Baseline fade dots: this chat is working. */
export const Dots = () => <div className="cw-dots" role="status" aria-label="Working"><i /><i /><i /></div>;

/** What an agent wants to run, and the answers its provider accepts. */
export function Ask({ permission, disabled, onPick }: { permission: PermissionRequest; disabled: boolean; onPick: (optionId: string | null) => void }) {
  const { requestId, title, detail, options } = permission;
  const notice = detail ? detailNotice(detail) : "";
  const main = options.find((o) => o.kind === "allow_once") ?? options[0];
  return (
    <section className="cw-ask" data-testid={`permission-card:${requestId}`} aria-label={`Permission requested: ${title}`} aria-live="polite">
      <span>{title}</span>
      {detail && <code tabIndex={0}>{readableDetail(detail)}</code>}
      {notice && <p>{notice}</p>}
      <div className="cw-acts">
        {options.map((option) => (
          <button
            key={option.optionId}
            type="button"
            className={option === main ? "is-main" : undefined}
            data-testid={`permission-option:${requestId}:${option.optionId}`}
            disabled={disabled}
            onClick={() => onPick(option.optionId)}
          >
            {option.name}
          </button>
        ))}
        {!options.some((o) => o.kind.startsWith("reject")) && (
          <button type="button" data-testid={`permission-deny:${requestId}`} disabled={disabled} onClick={() => onPick(null)}>
            Deny
          </button>
        )}
      </div>
    </section>
  );
}
