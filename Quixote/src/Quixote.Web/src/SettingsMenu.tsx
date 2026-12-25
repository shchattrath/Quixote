import { useEffect, useRef, useState } from "react";
import { Cpu, Moon, Settings, Sun } from "lucide-react";
import type { ModelOption } from "./types";

interface SettingsMenuProps {
  theme: "light" | "dark";
  onToggleTheme: () => void;
  models?: ModelOption[];
  currentModelId?: string | null;
  modelDisabled?: boolean;
  modelError?: string | null;
  onSelectModel?: (modelId: string) => void;
}

export function SettingsMenu({
  theme,
  onToggleTheme,
  models = [],
  currentModelId = null,
  modelDisabled = false,
  modelError = null,
  onSelectModel,
}: SettingsMenuProps) {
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
          {models.length > 0 && onSelectModel && (
            <div className="settings-field">
              <label className="settings-label" htmlFor="settings-model-select">
                <Cpu size={14} aria-hidden="true" />
                Model
              </label>
              <select
                id="settings-model-select"
                className="settings-select"
                data-testid="model-select"
                aria-label="Model"
                value={currentModelId ?? models[0].id}
                disabled={modelDisabled}
                onChange={(event) => onSelectModel(event.target.value)}
              >
                {models.map((model) => (
                  <option key={model.id} value={model.id} title={model.description ?? undefined}>
                    {model.name}
                  </option>
                ))}
              </select>
              {modelError && (
                <div className="settings-error" role="alert" data-testid="model-error">
                  {modelError}
                </div>
              )}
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
