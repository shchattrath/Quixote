import "./chat.css";
import { useCallback, useEffect, useLayoutEffect, useRef, useState, type Ref } from "react";
import { api } from "../../api";
import { keptChat } from "../../keptChat";
import type { ThreadList, ThreadSummary } from "../../types";
import { Peek } from "./Peek";
import { plain } from "./plain";

const OPEN_KEY = "quixote-chat-list";
const STEP = 56; // a row and its gap
const LIST_TOP = 5;
const ANSWER_SHOWN = 2600;

const savedOpen = () => {
  try {
    return window.localStorage.getItem(OPEN_KEY) === "open";
  } catch {
    return false;
  }
};
const said = (chat: ThreadSummary) => chat.tail?.filter((line) => line.role === "assistant").pop()?.id ?? "";
const still = () => window.matchMedia("(prefers-reduced-motion: reduce)").matches;

/**
 * The chat window's frame: the side bar, the name on top, and the preview of another chat.
 * It stays while chats are switched; the open chat draws its conversation into `slotRef`.
 */
export function ChatShell({ chat, onOpen, slotRef, onSettings }: {
  chat: string;
  onOpen: (id: string) => void;
  slotRef: Ref<HTMLDivElement>;
  onSettings: (id: string) => void;
}) {
  const [list, setList] = useState<ThreadList | null>(null);
  const [expanded, setExpanded] = useState(savedOpen);
  const [peek, setPeek] = useState<{ id: string; from: "agent" | "mouse" | "keys" } | null>(null);
  const [menu, setMenu] = useState<{ id: string; top: number } | null>(null);
  const [renaming, setRenaming] = useState("");
  const [created, setCreated] = useState("");
  const [leaving, setLeaving] = useState<string[]>([]);
  const [problem, setProblem] = useState("");

  const root = useRef<HTMLDivElement>(null);
  const scroller = useRef<HTMLUListElement>(null);
  const box = useRef<HTMLDivElement>(null);
  const deleted = useRef(new Set<string>());
  const version = useRef(0);
  const seen = useRef(new Map<string, string>()); // per chat, the last answer that was on screen
  const asked = useRef(new Set<string>()); // requests that opened a preview once
  const later = useRef(new Set<string>()); // requests put off by closing their preview
  const keyOf = (t: ThreadSummary) => `${t.id}:${t.pending!.requestId}`; // request ids repeat across chats
  const wantsInput = useRef(false);
  const timer = useRef(0);
  const creating = useRef(false);
  const navSeq = useRef(0);
  const current = useRef(chat);
  current.current = chat;

  const threads = (list?.threads ?? []).filter((t) => !deleted.current.has(t.id));
  const shown = threads.find((t) => t.id === chat);
  const peeked = peek ? threads.find((t) => t.id === peek.id) : undefined;
  const latest = useRef({ threads, peek });
  latest.current = { threads, peek };

  // What is on screen has been read. While a chat works, its next answer is still to come.
  for (const t of threads) {
    if (t.id === chat || t.id === peek?.id) seen.current.set(t.id, t.status === "idle" ? said(t) : "");
  }

  // ---- The list. The host sends it whole on every change.
  const take = useCallback((next: ThreadList) => {
    if (!next.threads) return;
    if (!version.current++) next.threads.forEach((t) => t.status === "idle" && seen.current.set(t.id, said(t)));
    setList(next);
  }, []);
  const read = useCallback(async () => {
    const before = version.current;
    try {
      const next = await api.threads();
      if (before === version.current) take(next); // else a newer list has already arrived
      setProblem("");
    } catch (error) {
      setProblem(error instanceof Error ? error.message : "Could not load chats");
    }
  }, [take]);
  useEffect(() => {
    const onChats = (event: Event) => take((event as CustomEvent<ThreadList>).detail);
    void read();
    window.addEventListener("quixote:chats", onChats);
    window.addEventListener("quixote:reconnected", read);
    return () => {
      window.removeEventListener("quixote:chats", onChats);
      window.removeEventListener("quixote:reconnected", read);
      window.clearTimeout(timer.current);
    };
  }, [read, take]);

  const restoreFocus = (id: string) => {
    if (box.current?.contains(document.activeElement)) rowButton(id)?.focus({ preventScroll: true });
  };
  const rowButton = (id: string) =>
    root.current?.querySelector<HTMLElement>(`[data-testid="chat-row-${CSS.escape(id)}"] .cw-go`);

  const open = useCallback((id: string) => {
    navSeq.current += 1;
    setPeek(null);
    setMenu(null);
    if (id !== current.current) onOpen(id);
  }, [onOpen]);

  // The open chat was deleted somewhere else. A chat made here may still be missing from the list.
  useEffect(() => {
    if (!list || shown || chat === created) return;
    const next = threads[0]?.id ?? list.defaultThreadId;
    if (next !== chat && !deleted.current.has(next)) open(next);
  }, [list, chat]);

  useEffect(() => {
    if (!wantsInput.current) return;
    wantsInput.current = false;
    root.current?.querySelector<HTMLElement>(".chat-composer-input")?.focus({ preventScroll: true });
  }, [chat]);

  // ---- The preview
  const putOff = () => {
    const { peek, threads } = latest.current;
    const chat = threads.find((t) => t.id === peek?.id);
    if (chat?.pending) later.current.add(keyOf(chat));
  };
  const dismiss = () => {
    if (!latest.current.peek) return;
    putOff();
    restoreFocus(latest.current.peek.id);
    setPeek(null);
  };
  const next = () => {
    const after = latest.current.peek?.id;
    dismiss();
    const waiting = latest.current.threads.find(
      (t) => t.pending && !later.current.has(keyOf(t)) && t.id !== current.current && t.id !== after,
    );
    if (waiting) setPeek({ id: waiting.id, from: "agent" });
  };
  const toggle = (id: string, from: "mouse" | "keys") => {
    setMenu(null);
    const now = latest.current.peek;
    // Asked for by keyboard while it opened on its own: move into it rather than closing it.
    if (now?.id === id) return from === "keys" && now.from !== "keys" ? setPeek({ id, from }) : dismiss();
    putOff();
    setPeek({ id, from });
  };

  // A new request opens its preview once, and never takes the place of one being read.
  useEffect(() => {
    const fresh = threads.filter((t) => t.pending && !asked.current.has(keyOf(t)));
    fresh.forEach((t) => asked.current.add(keyOf(t)));
    const first = fresh.find((t) => t.id !== chat);
    if (first && !peek) setPeek({ id: first.id, from: "agent" });
  }, [list]);

  const answered = (id: string) => {
    window.clearTimeout(timer.current);
    timer.current = window.setTimeout(() => {
      const chatNow = latest.current.threads.find((t) => t.id === id);
      if (latest.current.peek?.id === id && !chatNow?.pending && !keptChat(id).draft) next();
    }, ANSWER_SHOWN);
  };

  // Anything done elsewhere closes the preview.
  const away = useRef((_: Event) => {});
  away.current = (e) => {
    if (!latest.current.peek) return;
    const target = e.target as Element;
    if (target.closest?.(".cw-peek, .cw-tog") || (e.type === "focusin" && target.closest?.(".cw-row"))) return;
    const { metaKey, ctrlKey } = e as PointerEvent;
    if ((metaKey || ctrlKey) && target.closest?.(`[data-testid="chat-row-${CSS.escape(latest.current.peek.id)}"]`)) return;
    putOff();
    setPeek(null);
  };
  useEffect(() => {
    const kinds = ["pointerdown", "wheel", "input", "focusin"];
    const listen = (e: Event) => away.current(e);
    kinds.forEach((kind) => document.addEventListener(kind, listen, { capture: true, passive: true }));
    return () => kinds.forEach((kind) => document.removeEventListener(kind, listen, { capture: true }));
  }, []);

  const place = () => {
    const el = box.current;
    const row = threads.findIndex((t) => t.id === peek?.id);
    if (!el || row < 0) return;
    const { clientWidth: W, clientHeight: H } = root.current!;
    const bar = expanded ? Math.min(264, W / 2) : 58; // where it is going, so both move together
    const mid = scroller.current!.offsetTop + LIST_TOP + STEP * row - scroller.current!.scrollTop + 27;
    el.style.left = `${bar + 10}px`;
    el.style.width = `${Math.min(262, W - bar - 18)}px`;
    const h = el.offsetHeight;
    const top = Math.max(8, Math.min(mid - 40, H - h - 8));
    const y = Math.max(10, Math.min(mid - top - 5, h - 20));
    el.style.top = `${top}px`;
    el.style.transformOrigin = `0 ${y}px`;
    (el.lastElementChild as HTMLElement).style.top = `${y}px`;
  };
  useLayoutEffect(place);
  const replace = useRef(place);
  replace.current = place;
  useEffect(() => {
    const observer = new ResizeObserver(() => replace.current());
    observer.observe(root.current!);
    return () => observer.disconnect();
  }, []);

  // ---- Rows glide to a new order instead of jumping.
  const order = useRef<string[]>([]);
  useLayoutEffect(() => {
    const now = threads.map((t) => t.id);
    const was = order.current;
    order.current = now;
    if (was.length !== now.length || was.every((id, i) => id === now[i]) || still()) return;
    now.forEach((id, i) => {
      const from = was.indexOf(id);
      if (from < 0 || from === i) return;
      rowButton(id)?.parentElement?.animate(
        [{ transform: `translateY(${(from - i) * STEP}px)` }, { transform: "none" }],
        { duration: 300, easing: "cubic-bezier(.6, 0, .2, 1)" },
      );
    });
  });

  // ---- Actions
  const setOpen = (next: boolean) => {
    setExpanded(next);
    setMenu(null);
    try {
      window.localStorage.setItem(OPEN_KEY, next ? "open" : "closed");
    } catch {
      // Ignore storage access errors.
    }
  };
  const fail = (error: unknown) => {
    setProblem(error instanceof Error ? error.message : String(error));
    setOpen(true); // the message is shown in the open bar
    void read();
  };
  const create = () => {
    if (creating.current) return;
    creating.current = true;
    const seq = navSeq.current;
    setProblem("");
    api.newThread().then((made) => {
      setCreated(made.id);
      window.setTimeout(() => setCreated((id) => (id === made.id ? "" : id)), 1000);
      setList((now) => now && { ...now, threads: [made, ...now.threads.filter((t) => t.id !== made.id)] });
      scroller.current!.scrollTop = 0;
      if (navSeq.current === seq) {
        wantsInput.current = true;
        open(made.id);
      }
    }).catch(fail).finally(() => {
      creating.current = false;
    });
  };
  const rename = (id: string, title: string) => {
    setRenaming("");
    if (!title || title === threads.find((t) => t.id === id)?.title) return;
    setProblem("");
    setList((now) => now && { ...now, threads: now.threads.map((t) => (t.id === id ? { ...t, title } : t)) });
    api.renameThread(id, title).catch(fail);
  };
  const startRename = (id: string) => {
    setMenu(null);
    if (!expanded) setOpen(true);
    setRenaming(id);
  };
  const remove = (id: string) => {
    setMenu(null);
    const title = threads.find((t) => t.id === id)?.title ?? "this chat";
    if (!window.confirm(`Delete "${title}"? This stops its agent and removes its history.`)) return;
    setProblem("");
    setLeaving((now) => [...now, id]);
    window.setTimeout(() => {
      const rest = latest.current.threads.filter((t) => t.id !== id);
      deleted.current.add(id);
      setLeaving((now) => now.filter((x) => x !== id));
      if (latest.current.peek?.id === id) setPeek(null);
      if (current.current === id && rest.length) open(rest[0].id);
      rowButton(rest[0]?.id ?? "")?.focus({ preventScroll: true });
      api.deleteThread(id).then((result) => {
        if (current.current === id) open(result.defaultThreadId); // it was the last one
      }).catch((error) => {
        deleted.current.delete(id);
        fail(error);
      });
    }, still() ? 0 : 240);
  };
  const showMenu = (id: string, row: number) => {
    const { offsetTop, scrollTop } = scroller.current!;
    const top = Math.min(offsetTop + LIST_TOP + STEP * row - scrollTop + 40, root.current!.clientHeight - 100);
    setMenu(menu?.id === id ? null : { id, top });
  };
  const closeMenu = () => {
    if (!menu) return;
    root.current?.querySelector<HTMLElement>(`[data-testid="chat-row-${CSS.escape(menu.id)}"] .cw-more`)?.focus();
    setMenu(null);
  };

  // Listened on the element itself: the conversation is portalled in, so React's events would miss it.
  const inside = useRef((_: Event) => {});
  inside.current = (e) => {
    if (e.type === "pointerdown") {
      if (!(e.target as Element).closest(".cw-menu, .cw-more")) setMenu(null);
    } else if ((e as KeyboardEvent).key === "Escape" && !renaming) {
      if (menu) closeMenu();
      else dismiss();
    }
  };
  useEffect(() => {
    const el = root.current!;
    const listen = (e: Event) => inside.current(e);
    el.addEventListener("pointerdown", listen);
    el.addEventListener("keydown", listen);
    return () => {
      el.removeEventListener("pointerdown", listen);
      el.removeEventListener("keydown", listen);
    };
  }, []);

  const at = threads.findIndex((t) => t.id === chat);
  const full = Boolean(list?.maxRunning) && threads.filter((t) => t.status !== "idle").length >= list!.maxRunning!;
  return (
    <div
      ref={root}
      className={`cw${expanded ? " is-open" : ""}`}
      data-testid="chat-window"
    >
      <nav className="cw-nav" aria-label="Chats" data-testid="chat-list">
        <button
          type="button"
          className="cw-tog"
          data-testid="chat-list-toggle"
          aria-label={expanded ? "Hide chats" : "Show chats"}
          title={expanded ? "Hide chats" : "Show chats"}
          aria-expanded={expanded}
          onClick={() => setOpen(!expanded)}
        >
          ☰
        </button>
        <button type="button" className="cw-new" data-testid="new-chat" aria-label="New chat" title="New chat" onClick={create}>
          <b>+</b>
          <span>New chat</span>
        </button>
        {problem && <p className="cw-note is-error" role="alert">{problem}</p>}
        {full && <p className="cw-note" role="status">{list!.maxRunning} chats are busy, the most at once.</p>}
        <ul className="cw-list" ref={scroller} onScroll={place}>
          {at >= 0 && <li className="cw-pill" aria-hidden style={{ transform: `translateY(${LIST_TOP + STEP * at}px)` }} />}
          {threads.map((t, row) => {
            const mark = t.pending || t.status === "waiting" ? "wait"
              : t.status === "working" ? "busy"
              : said(t) && said(t) !== seen.current.get(t.id) ? "fresh" : "";
            const line = mark === "wait" ? "Permission check" : mark === "busy" ? "Working…" : plain(t.tail?.[t.tail.length - 1]?.text || "No messages yet");
            const status = mark === "fresh" ? "New reply" : mark ? line : "";
            const classes = [t.id === chat && "is-on", mark && `is-${mark}`, t.id === created && "is-in", leaving.includes(t.id) && "is-out"];
            return (
              <li
                key={t.id}
                className={["cw-row", ...classes.filter(Boolean)].join(" ")}
                data-testid={`chat-row-${t.id}`}
                onContextMenu={(e) => {
                  if (renaming === t.id) return;
                  e.preventDefault();
                  if (e.ctrlKey) toggle(t.id, "mouse");
                  else showMenu(t.id, row);
                }}
              >
                <button
                  type="button"
                  className="cw-go"
                  aria-label={status ? `${t.title}, ${status}` : t.title}
                  aria-current={t.id === chat ? "page" : undefined}
                  title={t.title}
                  onClick={(e) => (e.metaKey || e.ctrlKey ? toggle(t.id, "mouse") : open(t.id))}
                  onKeyDown={(e) => {
                    if (e.key === "F2") startRename(t.id);
                    if (e.key !== "Enter" || !(e.metaKey || e.ctrlKey)) return;
                    e.preventDefault();
                    toggle(t.id, "keys");
                  }}
                />
                <span className="cw-av" aria-hidden>{[...t.title][0]}</span>
                <span className="cw-t">
                  {renaming === t.id ? (
                    <input
                      autoFocus
                      aria-label="Chat name"
                      defaultValue={t.title}
                      onFocus={(e) => e.currentTarget.select()}
                      onBlur={(e) => rename(t.id, e.currentTarget.value.trim())}
                      onKeyDown={(e) => {
                        if (e.key !== "Enter" && e.key !== "Escape") return;
                        e.preventDefault();
                        if (e.key === "Escape") e.currentTarget.value = t.title;
                        rowButton(t.id)?.focus(); // leaving the box saves it
                      }}
                    />
                  ) : (
                    <span>{t.title}</span>
                  )}
                  <small>{line}</small>
                </span>
                <button
                  type="button"
                  className="cw-more"
                  aria-label={`Options for ${t.title}`}
                  aria-expanded={menu?.id === t.id}
                  onClick={() => showMenu(t.id, row)}
                >
                  ⋯
                </button>
              </li>
            );
          })}
        </ul>
      </nav>

      <div className="cw-main">
        <header data-testid="chat-title">{shown?.title ?? "\u00a0"}</header>
        <div className="cw-slot" ref={slotRef} />
      </div>

      <span className="cw-sr" role="status">{peeked?.pending && peek?.from === "agent" ? `${peeked.title} asks for permission` : ""}</span>
      {peeked && (
        <Peek
          key={peeked.id}
          chat={peeked}
          boxRef={box}
          focus={peek!.from === "keys"}
          onOpen={() => {
            wantsInput.current = peeked.id !== chat;
            open(peeked.id);
          }}
          onDismiss={next}
          onAnswered={() => answered(peeked.id)}
        />
      )}
      {menu && (
        <div
          className="cw-menu"
          role="group"
          aria-label="Chat options"
          style={{ top: menu.top }}
          onBlur={(e) => e.relatedTarget && !e.currentTarget.contains(e.relatedTarget) && setMenu(null)}
        >
          <button type="button" autoFocus onClick={() => { open(menu.id); onSettings(menu.id); }}>Chat Settings…</button>
          <button type="button" onClick={() => { const id = menu.id; setMenu(null); setPeek({ id, from: "keys" }); }}>Preview</button>
          <button type="button" onClick={() => startRename(menu.id)}>Rename</button>
          <button type="button" onClick={() => remove(menu.id)}>Delete</button>
        </div>
      )}
    </div>
  );
}
