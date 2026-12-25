import { useEffect, useRef, useState } from "react";
import { Cpu, Moon, Settings, Sun } from "lucide-react";
import type { ModelOption } from "./types";

export interface ModelSelectorProps {
  options: ModelOption[];
  currentId: string | null;
  switching: boolean;
  onSelect: (modelId: string) => void;
}

interface SettingsMenuProps {
  theme: "light" | "dark";
  onToggleTheme: () => void;
  model?: ModelSelectorProps;
}

export function SettingsMenu({ theme, onToggleTheme, model }: SettingsMenuProps) {
  const [open, setOpen] = useState(false);
  const anchorRef = useRef<HTMLDivElement>(null);
  const triggerRef = useRef<HTMLButtonElement>(null);
  const toggleRef = useRef<HTMLButtonElement>(null);

  useEffect(() => {
    if (!open) return;
    toggleRef.current?.focus();

    const handleKeyDown = (event: KeyboardEvent) => {
      if (event.key === "Escape") {
        event.preventDefault();
        setOpen(false);
        triggerRef.current?.focus();
      }
    };

    const handlePointerDown = (event: PointerEvent) => {
      if (anchorRef.current && !anchorRef.current.contains(event.target as Node)) {
        setOpen(false);
      }
    };

    document.addEventListener("keydown", handleKeyDown);
    document.addEventListener("pointerdown", handlePointerDown);
    return () => {
      document.removeEventListener("keydown", handleKeyDown);
      document.removeEventListener("pointerdown", handlePointerDown);
    };
  }, [open]);

  const isDark = theme === "dark";
  const modelOptions = model?.options ?? [];
  const hasModels = modelOptions.length > 0;
  const matchedModelId =
    model?.currentId && modelOptions.some((option) => option.id === model.currentId)
      ? model.currentId
      : "";

  return (
    <div className="settings-anchor" ref={anchorRef}>
      {open && (
        <div
          id="settings-panel"
          className="settings-popover"
          role="dialog"
          aria-label="Settings"
          data-testid="settings-panel"
        >
          <div className="settings-popover-title">Settings</div>
          <div className="settings-row">
            <span className="settings-label">
              {isDark ? <Moon size={14} aria-hidden="true" /> : <Sun size={14} aria-hidden="true" />}
              Night mode
            </span>
            <button
              ref={toggleRef}
              type="button"
              role="switch"
              aria-checked={isDark}
              aria-label="Night mode"
              data-testid="theme-toggle"
              className={`settings-switch ${isDark ? "on" : ""}`}
              onClick={onToggleTheme}
            >
              <span className="settings-switch-thumb" aria-hidden="true" />
            </button>
          </div>

          {hasModels && model && (
            <div className="settings-section" data-testid="model-section">
              <div className="settings-section-head">
                <label className="settings-label" htmlFor="settings-model-select">
                  <Cpu size={14} aria-hidden="true" />
                  Model
                </label>
                <span className="settings-status" aria-live="polite">
                  {model.switching ? "Switching…" : ""}
                </span>
              </div>
              <select
                id="settings-model-select"
                className="input compact-input settings-select"
                data-testid="model-select"
                value={matchedModelId}
                disabled={model.switching}
                aria-busy={model.switching || undefined}
                onChange={(event) => model.onSelect(event.target.value)}
              >
                {!matchedModelId && (
                  <option value="" disabled>
                    Select a model…
                  </option>
                )}
                {modelOptions.map((option) => (
                  <option key={option.id} value={option.id} title={option.description ?? undefined}>
                    {option.name || option.id}
                  </option>
                ))}
              </select>
            </div>
          )}
        </div>
      )}

      <button
        ref={triggerRef}
        type="button"
        className="icon-btn settings-trigger"
        data-testid="settings-button"
        aria-label="Settings"
        aria-expanded={open}
        aria-controls={open ? "settings-panel" : undefined}
        aria-haspopup="dialog"
        title="Settings"
        onClick={() => setOpen((current) => !current)}
      >
        <Settings size={16} aria-hidden="true" />
      </button>
    </div>
  );
}
