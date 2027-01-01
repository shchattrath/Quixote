import { useCallback, useEffect, useRef, useState } from "react";
import { api } from "../../api";
import type { ProviderInfo, ProviderSetup } from "../../types";

/** The providers Quixote can download and sign in itself. */
const MANAGED = ["claude", "codex", "antigravity"];
const ORDER = [...MANAGED, "copilot"];
const NAMES: Record<string, string> = { claude: "Claude", codex: "Codex", antigravity: "Gemini", copilot: "GitHub Copilot" };

export const providerName = (provider: ProviderInfo) => NAMES[provider.id] ?? provider.displayName;

/** What the picker offers, in its order. The older Gemini CLI stays usable by its saved chats only. */
export const pickable = (providers: ProviderInfo[]) =>
  providers
    .filter((provider) => provider.id !== "gemini")
    .sort((a, b) => (ORDER.indexOf(a.id) + 1 || 99) - (ORDER.indexOf(b.id) + 1 || 99));

export interface ProviderAccess {
  /** Null while unknown, and for providers Quixote does not set up. Unknown never holds anything back. */
  setup: ProviderSetup | null;
  /** True once this provider was seen not to be ready, so that becoming ready is worth saying. */
  wasBlocked: boolean;
  /** A message was refused for sign-in although the provider looked ready. Offers a way in without holding sends back. */
  refused: boolean;
  error: string;
  install: () => void;
  signIn: () => void;
  submitCode: (code: string) => void;
  cancel: () => void;
}

/** sessionState is that of a session on this provider, or empty. */
export function useProviderSetup(id: string, sessionState: string): ProviderAccess {
  const [known, setKnown] = useState<Record<string, ProviderSetup>>({});
  const [failure, setFailure] = useState({ id: "", text: "" });
  const blocked = useRef(new Set<string>());
  // An answer to an older question must not overwrite a newer one.
  const asked = useRef(0);
  const managed = MANAGED.includes(id);
  const setup = managed ? (known[id] ?? null) : null;
  if (setup && setup.state !== "ready") blocked.current.add(id);
  const refused = sessionState === "AuthRequired" && setup?.state === "ready" && !blocked.current.has(id);
  const wasRefused = useRef(false);
  if (refused) wasRefused.current = true;

  const ask = useCallback((question: () => Promise<ProviderSetup>, report: boolean) => {
    const turn = ++asked.current;
    if (report) setFailure({ id, text: "" });
    return question().then(
      (next) => {
        if (turn === asked.current && typeof next?.state === "string") setKnown((all) => ({ ...all, [id]: next }));
      },
      (cause) => {
        if (report) setFailure({ id, text: cause instanceof Error ? cause.message : String(cause) });
      },
    );
  }, [id]);

  const read = useCallback(() => void ask(() => api.providerSetup(id), false), [ask, id]);

  useEffect(() => {
    if (!managed) return;
    read();
    // Signing in from a terminal is noticed on the way back.
    window.addEventListener("focus", read);
    return () => window.removeEventListener("focus", read);
  }, [managed, read, sessionState === "AuthRequired"]);

  const moving = setup?.state === "installing" || setup?.state === "signingIn";
  useEffect(() => {
    if (!moving) return;
    let timer = 0;
    let over = false;
    // One question at a time, however long the answer takes.
    const tick = () => {
      if (!over) timer = window.setTimeout(() => void ask(() => api.providerSetup(id), false).finally(tick), 1000);
    };
    tick();
    return () => {
      over = true;
      window.clearTimeout(timer);
    };
  }, [moving, ask, id]);

  return {
    // Someone's own install cannot be signed in from here, so the download is offered instead.
    setup: refused ? { ...setup, state: setup.external ? "missing" : "signedOut" } : setup,
    refused,
    wasBlocked: blocked.current.has(id),
    error: failure.id === id ? failure.text : "",
    install: () => void ask(() => api.providerAction(id, "install"), true),
    signIn: () => void ask(() => api.providerAction(id, "signin"), true),
    submitCode: (code) => void ask(() => api.providerAction(id, "code", { code }), true),
    cancel: () => {
      // Cancelling must not read as having signed in.
      if (wasRefused.current) blocked.current.delete(id);
      void ask(() => api.providerAction(id, "cancel"), true);
    },
  };
}
