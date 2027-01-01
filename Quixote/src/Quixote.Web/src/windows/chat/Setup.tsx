import { useEffect, useRef, useState, type CSSProperties, type FormEvent, type ReactNode } from "react";
import type { ProviderInfo } from "../../types";
import { pickable, providerName, type ProviderAccess } from "./providerSetup";

export interface SetupProps {
  providers: ProviderInfo[];
  providerId: string;
  cwd: string;
  defaultCwd: string;
  /** A running session keeps what it started with. */
  disabled: boolean;
  access: ProviderAccess | null;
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

const SIGN_IN: Record<string, string> = { claude: "Sign in with Claude", codex: "Sign in with ChatGPT", antigravity: "Sign in with Google" };

/** The provider and starting directory of one chat, under the given heading. */
export function Setup({ head, close, providers, providerId, cwd, defaultCwd, disabled, access, onProvider, onFolder }: SetupProps & { head: ReactNode; close?: ReactNode }) {
  const shown = pickable(providers);
  const picked = shown.findIndex((provider) => provider.id === providerId);
  const name = shown[picked] ? providerName(shown[picked]) : "";
  const signInButton = useRef<HTMLButtonElement>(null);
  const [backed, setBacked] = useState(false);
  const signingIn = access?.setup?.state === "signingIn";

  // Back returns the keyboard to where the sign-in began.
  useEffect(() => {
    if (backed && !signingIn) {
      signInButton.current?.focus();
      setBacked(false);
    }
  }, [backed, signingIn]);

  if (access && signingIn && name) {
    return (
      <section className="cw-setup">
        <header>
          <span className="cw-signin-title">
            <button type="button" className="cw-back" autoFocus onClick={() => { setBacked(true); access.cancel(); }}>← Back</button>
            Sign in to {name}
          </span>
          {close}
        </header>
        <SignIn key={providerId} providerId={providerId} name={name} access={access} />
      </section>
    );
  }

  return (
    <section className="cw-setup">
      <header>{head}{close}</header>
      <div>
        <small>Provider</small>
        <div
          className="cw-seg"
          role="group"
          aria-label="Provider"
          data-testid="provider-select"
          style={{ "--count": shown.length, "--picked": picked } as CSSProperties}
        >
          {picked >= 0 && <i aria-hidden="true" />}
          {shown.map((provider) => (
            <button key={provider.id} type="button" value={provider.id} aria-pressed={provider.id === providerId} disabled={disabled} onClick={() => onProvider(provider.id)}>
              {providerName(provider)}
            </button>
          ))}
        </div>
        {access && name && <Readiness providerId={providerId} access={access} signInButton={signInButton} />}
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

/** What still has to happen before the picked provider can chat: download it, then sign in. */
function Readiness({ providerId, access, signInButton }: { providerId: string; access: ProviderAccess; signInButton: React.RefObject<HTMLButtonElement> }) {
  const { setup, wasBlocked } = access;
  if (!setup || (setup.state === "ready" && !wasBlocked)) return null;
  const problem = access.error || setup.error;
  return (
    <div className="cw-ready" data-testid="provider-setup" data-state={setup.state} role="status">
      {setup.state === "missing" && (
        <p>
          <svg width="17" height="16" viewBox="0 0 17 16" role="img" aria-label="Warning">
            <path className="cw-warn" d="M7.2 1.2a1.5 1.5 0 0 1 2.6 0l6.4 11.6A1.5 1.5 0 0 1 14.9 15H2.1a1.5 1.5 0 0 1-1.3-2.2z" />
            <path fill="#fff" d="M7.6 5h1.8l-.25 5h-1.3zM7.6 11.2h1.8V13H7.6z" />
          </svg>
          <span>To use this provider, please install the SDK first</span>
          <button type="button" className="cw-act" onClick={access.install}>{problem ? "Retry" : "Download"}</button>
        </p>
      )}
      {setup.state === "installing" && (
        <>
          <p>
            <span>Downloading SDK</span>
            <code>{setup.percent}%</code>
          </p>
          <progress max={100} value={setup.percent} aria-label="Downloading SDK" />
        </>
      )}
      {setup.state === "signedOut" && (
        <p>
          <span>✓ SDK installed</span>
          <button type="button" className="cw-act" ref={signInButton} onClick={access.signIn}>{SIGN_IN[providerId]}</button>
        </p>
      )}
      {setup.state === "ready" && <p><span>✓ Signed in. Ready to chat.</span></p>}
      {problem && setup.state !== "ready" && <em>{problem}</em>}
    </div>
  );
}

/** Shown while the provider's own sign-in waits for the user. */
function SignIn({ providerId, name, access }: { providerId: string; name: string; access: ProviderAccess }) {
  const [code, setCode] = useState("");
  const [sent, setSent] = useState(false);
  const [asking, setAsking] = useState(false);
  const url = access.setup?.url;
  const google = providerId === "antigravity";
  const submit = (event: FormEvent) => {
    event.preventDefault();
    if (!code.trim()) return;
    access.submitCode(code.trim());
    setSent(true);
  };
  const link = (
    <button type="button" className="cw-act" disabled={!url} onClick={() => url && window.open(url, "_blank", "noopener,noreferrer")}>
      {url ? `Open ${google ? "Google" : name} sign-in ↗` : "Preparing link…"}
    </button>
  );
  const box = (
    <form className="cw-code" onSubmit={submit}>
      <input value={code} onChange={(event) => { setCode(event.target.value); setSent(false); }} aria-label="Sign-in code" placeholder="Paste your code" autoFocus={!google} autoComplete="off" spellCheck={false} />
      <button type="submit" className="cw-act" disabled={!url || !code.trim() || sent}>Continue</button>
    </form>
  );
  return (
    <div className={google ? "cw-signin steps" : "cw-signin"} data-testid="provider-signin">
      {google ? (
        <ol>
          <li>Open the link and sign in with your Google account.<div>{link}</div></li>
          <li>Copy the code Google shows you.</li>
          <li>Come back to Quixote and paste it here.<div>{box}</div></li>
        </ol>
      ) : (
        <>
          <p>Follow this link and the instructions there. Once you're signed in, come back to Quixote.</p>
          {link}
          <small>It may already be open in your browser.</small>
          {providerId === "claude" && (asking ? box : <button type="button" className="cw-text" onClick={() => setAsking(true)}>Were you given a code? Paste it here</button>)}
        </>
      )}
      <p className="cw-wait" role="status">{sent ? "Checking your code" : "Waiting for you to sign in"}</p>
      {access.error && <em role="alert">{access.error}</em>}
    </div>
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
        head="Chat Settings"
        close={<button type="button" aria-label="Close" onClick={() => dialog.current!.close()}>×</button>}
      />
    </dialog>
  );
}
