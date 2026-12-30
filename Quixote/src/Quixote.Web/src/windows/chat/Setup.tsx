import { useEffect, useRef, type ReactNode } from "react";
import type { ProviderInfo } from "../../types";

export interface SetupProps {
  providers: ProviderInfo[];
  providerId: string;
  cwd: string;
  defaultCwd: string;
  /** A running session keeps what it started with. */
  disabled: boolean;
  onProvider: (id: string) => void;
  onFolder: (path: string) => void;
}

declare global {
  interface Window {
    /** Set by the desktop app's preload script. */
    quixoteDesktop?: { chooseFolder: (current: string) => Promise<string | null> };
  }
}

// A browser cannot hand a page a folder's path, so outside the desktop app it is typed.
const chooseFolder = async (current: string) =>
  window.quixoteDesktop ? window.quixoteDesktop.chooseFolder(current) : window.prompt("Starting directory", current);

/** The provider and starting directory of one chat, under the given heading. */
export function Setup({ head, providers, providerId, cwd, defaultCwd, disabled, onProvider, onFolder }: SetupProps & { head: ReactNode }) {
  return (
    <section className="cw-setup">
      <header>{head}</header>
      <div>
        <small>Provider</small>
        <div className="cw-seg" role="group" aria-label="Provider" data-testid="provider-select">
          {providers.map((provider) => (
            <button key={provider.id} type="button" value={provider.id} aria-pressed={provider.id === providerId} disabled={disabled} onClick={() => onProvider(provider.id)}>
              {provider.displayName}
            </button>
          ))}
        </div>
      </div>
      <div>
        <small>Starting directory</small>
        <div className="cw-folder">
          <code data-testid="cwd-input" title={cwd && cwd !== "." ? cwd : `Working directory: ${defaultCwd || "."}`}>
            {cwd && cwd !== "." ? cwd : (defaultCwd.split(/[\\/]/).filter(Boolean).pop() ?? "No folder chosen")}
          </code>
          <button type="button" disabled={disabled} onClick={() => void chooseFolder(cwd).then((path) => path?.trim() && onFolder(path.trim()))}>
            Choose folder…
          </button>
        </div>
      </div>
    </section>
  );
}

export function ChatSettings({ onClose, ...setup }: SetupProps & { onClose: () => void }) {
  const dialog = useRef<HTMLDialogElement>(null);
  useEffect(() => {
    if (!dialog.current!.open) dialog.current!.showModal();
  }, []);
  return (
    <dialog ref={dialog} className="cw-sheet" aria-label="Chat Settings" onClose={onClose}>
      <Setup
        {...setup}
        head={
          <>
            Chat Settings
            <button type="button" aria-label="Close" onClick={() => dialog.current!.close()}>×</button>
          </>
        }
      />
    </dialog>
  );
}
