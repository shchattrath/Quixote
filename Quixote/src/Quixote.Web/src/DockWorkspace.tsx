// Tabs, split, docking and pop-out windows, on top of flexlayout-react.
import {
  forwardRef,
  useCallback,
  useEffect,
  useImperativeHandle,
  useLayoutEffect,
  useRef,
  useState,
  type DragEvent,
  type ReactNode,
} from "react";
import { flushSync } from "react-dom";
import { Actions, DockLocation, Layout, Model, Rect, RowNode, TabNode, TabSetNode, type IJsonModel } from "flexlayout-react";
import { AppWindow, Globe, MessageSquare } from "lucide-react";
import { TabAgentStatus } from "./WindowAgentPanel";
import { resolveWindowDescriptor } from "./windowRegistry";
import { CHAT_WINDOW_ID, type WindowFloat, type WorkspaceWindow } from "./workspaceState";
import "flexlayout-react/style/light.css";
import "./dock.css";
import { useWindowDrag } from "./useWindowDrag";
import { boxOf, DOCK_HEIGHT, DOCK_WIDTH, EDGE, GLIDE, glideEase, keepInside, wantsStillness, type Box, type Pane, type Zone } from "./windowDrag";
import type { GrabWindow } from "./WindowTitle";

const JSON_MODEL: IJsonModel = {
  global: {
    tabEnableRename: false,
    tabEnablePopout: true,
    tabEnablePopoutIcon: false,
    tabSetMinWidth: 320,
    tabSetMinHeight: 200,
  },
  layout: {
    type: "row",
    children: [
      {
        type: "tabset",
        id: "main",
        children: [{ type: "tab", id: CHAT_WINDOW_ID, name: "Chat", component: "chat", enableClose: false, enablePopout: false }],
      },
    ],
  },
};

function tabs(model: Model, layoutId?: string) {
  const found: TabNode[] = [];
  model.visitNodes((node) => {
    if (node instanceof TabNode && (!layoutId || node.getLayoutId() === layoutId)) found.push(node);
  });
  return found;
}

const groupOf = (model: Model, id: string) => model.getNodeById(id)!.getParent()!.getId();

// A popped-out window frame talks to its own browser window, but Quixote's code listens on the main one.
// Re-dispatching keeps `source`, so each listener still only accepts its own frame.
function connectPopout(popout: Window, doc: Document) {
  popout.addEventListener("message", (event) => {
    window.dispatchEvent(new MessageEvent("message", { data: event.data, origin: event.origin, source: event.source }));
  });
  const main = document.documentElement;
  doc.title = "Quixote";
  const copyTheme = () => doc.documentElement.setAttribute("data-theme", main.getAttribute("data-theme") ?? "light");
  copyTheme();
  const observer = new MutationObserver(copyTheme);
  observer.observe(main, { attributes: true, attributeFilter: ["data-theme"] });
  popout.addEventListener("pagehide", () => observer.disconnect());
}

const mainGroups = (model: Model) => {
  const found: TabSetNode[] = [];
  model.visitNodes((node) => {
    if (node instanceof TabSetNode && node.getLayoutId() === Model.MAIN_LAYOUT_ID) found.push(node);
  });
  return found;
};

const CARD_WIDTH = 440; // the widest small card in the chat, as in dock.css

const SIDE = { left: DockLocation.LEFT, right: DockLocation.RIGHT, top: DockLocation.TOP, bottom: DockLocation.BOTTOM };

export interface DockWorkspaceHandle {
  /** Picks a window up from its card in the chat, its title or its tab. */
  grab: GrabWindow;
}

/** How a window sits: floating over the page, alone in a pane (it draws its own title), or behind a tab. */
export type WindowPlace = "float" | "pane" | "tab";

interface Props {
  windows: WorkspaceWindow[];
  activeWindowId: string;
  onSelectWindow: (id: string) => void;
  onCloseWindow: (id: string) => void;
  onReturnToChat: (id: string, byUser: boolean) => void;
  /** Sets where a window floats; without a place it is docked. */
  onFloat: (id: string, float: WindowFloat | undefined) => void;
  /** Which windows are in sight outside the chat. */
  onShown: (ids: string[]) => void;
  /** Windows with a place in the chat to go back to. */
  returnableWindowIds: string[];
  floatWidth: (id: string) => number;
  chat: ReactNode;
  renderWindow: (window: WorkspaceWindow, view: { place: WindowPlace; toolsSlot: HTMLElement | null; onReturn?: (byUser: boolean) => void }) => ReactNode;
}

function ToolsSlot({ id, onSlot }: { id: string; onSlot: (id: string, el: HTMLElement | null) => void }) {
  const ref = useRef<HTMLSpanElement>(null);
  useLayoutEffect(() => {
    onSlot(id, ref.current);
    return () => onSlot(id, null);
  }, [id, onSlot]);
  return <span ref={ref} className="window-tools" />;
}

export const DockWorkspace = forwardRef<DockWorkspaceHandle, Props>(function DockWorkspace(
  { windows, activeWindowId, onSelectWindow, onCloseWindow, onReturnToChat, onFloat, onShown, returnableWindowIds, floatWidth, chat, renderWindow },
  ref,
) {
  const [model] = useState(() => Model.fromJson(JSON_MODEL));
  const [, setRevision] = useState(0);
  const [collapsed, setCollapsed] = useState<Set<string>>(() => new Set());
  const savedWeights = useRef<Map<string, number>>(new Map());
  const lastActive = useRef("");
  const syncing = useRef(false);
  const host = useRef<HTMLDivElement>(null);
  const popouts = useRef(new Map<string, Window>());
  const [slots, setSlots] = useState<Record<string, HTMLElement | null>>({});
  const onSlot = useCallback((id: string, el: HTMLElement | null) => setSlots((s) => (s[id] === el ? s : { ...s, [id]: el })), []);
  // A held window keeps its empty pane until it lands, so nothing moves under it and Escape can put it back.
  const [heldId, setHeldId] = useState<string | null>(null);

  // A drag outlives the render it began in, so what it does at the end reads the list from here.
  const current = useRef(windows);
  current.current = windows;
  const tabJson = useCallback((id: string) => {
    const win = current.current.find((w) => w.id === id)!;
    return { type: "tab", id, name: win.title, component: "window", enableClose: !win.isPinned };
  }, []);

  // Keep the layout's tabs in step with Quixote's list of windows.
  useEffect(() => {
    syncing.current = true;
    const present = new Map(tabs(model).map((tab) => [tab.getId(), tab]));
    for (const win of windows) {
      const tab = present.get(win.id);
      if (win.float) {
        if (tab && win.id !== heldId) model.doAction(Actions.deleteTab(win.id));
      } else if (!tab) {
        // When split, new windows join the other side, not the chat's (and never a popped-out window).
        const chatGroup = groupOf(model, CHAT_WINDOW_ID);
        const other = tabs(model, Model.MAIN_LAYOUT_ID).find((t) => t.getParent()!.getId() !== chatGroup);
        model.doAction(Actions.addTab(tabJson(win.id), other?.getParent()!.getId() ?? chatGroup, DockLocation.CENTER, -1, win.id === activeWindowId));
      } else if (win.id !== CHAT_WINDOW_ID) {
        if (tab.getName() !== win.title) model.doAction(Actions.renameTab(win.id, win.title));
        if (tab.isEnableClose() === Boolean(win.isPinned)) model.doAction(Actions.updateNodeAttributes(win.id, { enableClose: !win.isPinned }));
      }
    }
    for (const id of present.keys()) {
      if (!windows.some((win) => win.id === id)) model.doAction(Actions.deleteTab(id));
    }
    if (lastActive.current !== activeWindowId) {
      lastActive.current = activeWindowId;
      if (model.getNodeById(activeWindowId)) model.doAction(Actions.selectTab(activeWindowId));
    }
    syncing.current = false;
  }, [model, windows, activeWindowId, heldId, tabJson]);

  // Panes keep 320x200 while they fit; in smaller windows they shrink instead of pushing controls off screen.
  const docked = tabs(model, Model.MAIN_LAYOUT_ID);
  const groups = new Set(docked.map((tab) => tab.getParent()!.getId())).size;
  const [size, setSize] = useState({ width: 0, height: 0 });
  useEffect(() => {
    const observer = new ResizeObserver(([entry]) =>
      setSize({ width: entry.contentRect.width, height: entry.contentRect.height }),
    );
    observer.observe(host.current!);
    return () => observer.disconnect();
  }, []);
  useEffect(() => {
    if (groups === 1 && collapsed.size > 0) {
      for (const id of collapsed) {
        const weight = savedWeights.current.get(id) ?? 50;
        if (model.getNodeById(id)) model.doAction(Actions.updateNodeAttributes(id, { weight }));
      }
      setCollapsed(new Set());
      return;
    }
    if (!size.width || !size.height || !groups) return;
    // All panes could share one row or one column. The height limit is without the tab strip, so take that off too.
    const minW = collapsed.size > 0 ? 38 : Math.max(0, Math.min(320, Math.floor(size.width / groups) - 10));
    const minH = collapsed.size > 0 ? 38 : Math.max(0, Math.min(200, Math.floor(size.height / groups) - 48));
    model.doAction(Actions.updateModelAttributes({ tabSetMinWidth: minW, tabSetMinHeight: minH }));
  }, [model, size.width, size.height, groups, collapsed]);

  const toggleCollapse = (tabSetId: string) => {
    const node = model.getNodeById(tabSetId);
    if (!(node instanceof TabSetNode) || node.getLayoutId() !== Model.MAIN_LAYOUT_ID) return;
    setCollapsed((prev) => {
      const next = new Set(prev);
      if (next.has(tabSetId)) {
        next.delete(tabSetId);
        const weight = savedWeights.current.get(tabSetId) ?? 50;
        model.doAction(Actions.updateNodeAttributes(tabSetId, { weight }));
      } else {
        savedWeights.current.set(tabSetId, node.getWeight());
        next.add(tabSetId);
        model.doAction(Actions.updateNodeAttributes(tabSetId, { weight: 0.001 }));
      }
      return next;
    });
  };

  const shown = [
    ...windows.filter((win) => win.float).map((win) => win.id),
    ...docked.filter((tab) => tab.isSelected()).map((tab) => tab.getId()),
  ].sort().join("\n");
  useEffect(() => onShown(shown.split("\n")), [shown, onShown]);

  /** The window's card; the floating one first, because its old pane can still be there for a moment. */
  const cardOf = (id: string) => {
    const card = `[data-glide="${CSS.escape(id)}"]`;
    return host.current?.querySelector<HTMLElement>(`.window-float${card}`) ?? host.current?.querySelector<HTMLElement>(card) ?? null;
  };
  /** The window's place in the chat, when that part of the chat is on screen. */
  const spotOf = (id: string) => {
    const el = host.current?.querySelector<HTMLElement>(`[data-window-spot="${CSS.escape(id)}"]`);
    return el && el.offsetWidth > 0 && returnableWindowIds.includes(id) ? el : null;
  };
  const topZ = () => Math.max(0, ...current.current.map((win) => win.float?.z ?? 0));

  /** Runs a layout change, then lets each pane travel from where it was to where it now is. */
  const withGlide = (change: () => void) => {
    const root = host.current!;
    const cards = () => [...root.querySelectorAll<HTMLElement>("[data-glide]")].filter((el) => el.offsetWidth > 0);
    const before = new Map(cards().map((el) => [el.dataset.glide!, el.getBoundingClientRect()]));
    flushSync(change);
    if (wantsStillness()) return;
    const moves: Animation[] = [];
    for (const el of cards()) {
      const from = before.get(el.dataset.glide!);
      if (!from || el.classList.contains("window-float")) continue;
      const to = el.getBoundingClientRect();
      if (["left", "top", "right", "bottom"].every((k) => Math.abs(from[k as "left"] - to[k as "left"]) < 1)) continue;
      const pane = el.offsetParent!.getBoundingClientRect();
      const inset = (r: DOMRect) => ({ top: `${r.top - pane.top}px`, right: `${pane.right - r.right}px`, bottom: `${pane.bottom - r.bottom}px`, left: `${r.left - pane.left}px` });
      el.closest(".flexlayout__tab")?.classList.toggle("is-landing", el.dataset.glide !== CHAT_WINDOW_ID);
      moves.push(el.animate([inset(from), inset(to)], GLIDE));
    }
    root.classList.add("is-gliding");
    void Promise.allSettled(moves.map((move) => move.finished)).then(() => {
      if (root.getAnimations({ subtree: true }).some((a) => moves.includes(a))) return;
      root.classList.remove("is-gliding");
      root.querySelectorAll(".is-landing").forEach((el) => el.classList.remove("is-landing"));
    });
  };

  const dock = (id: string, zone: Exclude<Zone, { kind: "chat" }>) => {
    withGlide(() => {
      const target = zone.kind === "root" ? model.getRootRow()!.getId() : zone.pane;
      const where = zone.kind === "join" ? DockLocation.CENTER : SIDE[zone.side];
      model.doAction(
        model.getNodeById(id) ? Actions.moveNode(id, target, where, -1, true) : Actions.addTab(tabJson(id), target, where, -1, true),
      );
      if (zone.kind === "root") {
        // The new pane takes the share the preview showed; the others keep their proportions.
        const pane = model.getNodeById(id)!.getParent()!;
        const row = pane.getParent() as RowNode;
        const across = zone.side === "left" || zone.side === "right";
        const share = across ? DOCK_WIDTH + (EDGE * 2) / size.width : DOCK_HEIGHT + (EDGE * 2) / size.height;
        const others = row.getChildren().filter((node) => node !== pane) as TabSetNode[];
        const total = others.reduce((sum, node) => sum + node.getWeight(), 0);
        if (others.length) {
          model.doAction(Actions.adjustWeights(row.getId(), row.getChildren().map((node) =>
            node === pane ? share * 100 : ((node as TabSetNode).getWeight() / total) * (1 - share) * 100)));
        }
      }
      setHeldId(null);
      if (id === CHAT_WINDOW_ID) return;
      onFloat(id, undefined);
      lastActive.current = id;
      onSelectWindow(id);
    });
  };

  const popOut = (id: string, x: number, y: number) => {
    const joined = [...popouts.current].find(([, w]) => !w.closed && x >= w.screenX && x <= w.screenX + w.outerWidth && y >= w.screenY && y <= w.screenY + w.outerHeight);
    flushSync(() => {
      if (!model.getNodeById(id)) model.doAction(Actions.addTab(tabJson(id), groupOf(model, CHAT_WINDOW_ID), DockLocation.CENTER, -1, false));
      setHeldId(null);
      onFloat(id, undefined);
    });
    const inside = joined && tabs(model, joined[0])[0];
    if (inside) return void model.doAction(Actions.moveNode(id, inside.getParent()!.getId(), DockLocation.CENTER, -1, true));
    const { width, height } = (model.getNodeById(id)!.getParent() as TabSetNode).getRect();
    model.doAction(Actions.popoutTab(id));
    // Put the new window where it was let go, not over the pane it came from.
    const opened = (model.getNodeById(id) as TabNode).getLayoutId();
    model.doAction(Actions.moveFloat(opened, new Rect(x - 40, y - 20, Math.min(width, 720), height)));
  };

  /** Lifts a window out of its pane so it can travel. */
  const lift = (id: string, box: Box) => onFloat(id, { ...box, z: topZ() + 1 });

  // Ways back that are still being travelled. Picking the window up again ends its journey.
  const returning = useRef(new Map<string, () => void>());
  const returnToChat = (id: string, byUser = true) => {
    if (returning.current.has(id)) return;
    const from = cardOf(id);
    const spot = spotOf(id);
    if (!from || !spot || !from.offsetWidth || wantsStillness()) {
      setHeldId(null);
      return onReturnToChat(id, byUser);
    }
    const start = boxOf(from, host.current!);
    if (!current.current.find((win) => win.id === id)?.float) withGlide(() => lift(id, start));
    else flushSync(() => setHeldId(null));
    const el = cardOf(id)!;
    el.classList.add("is-returning");
    const height = el.offsetHeight;
    spot.scrollIntoView({ block: "nearest" });
    const opening = spot.animate([{ height: "0px", marginTop: "-8px" }, { height: `${height}px`, marginTop: "0px" }], { ...GLIDE, fill: "forwards" });
    const began = performance.now();
    let frame = 0;
    const stop = () => {
      cancelAnimationFrame(frame);
      returning.current.delete(id);
      el.classList.remove("is-returning");
      opening.cancel();
    };
    returning.current.set(id, stop);
    const step = (now: number) => {
      if (!el.isConnected || !spot.isConnected) return stop(); // closed, or another chat was opened meanwhile
      const t = Math.max(0, Math.min(1, (now - began) / GLIDE.duration));
      const k = glideEase(t);
      const to = boxOf(spot, host.current!);
      const at = (key: keyof Box) => `${start[key] + (to[key] - start[key]) * k}px`;
      Object.assign(el.style, { left: at("left"), top: at("top"), width: at("width") });
      if (t < 1) return void (frame = requestAnimationFrame(step));
      flushSync(() => onReturnToChat(id, byUser));
      stop();
    };
    frame = requestAnimationFrame(step);
  };

  const { grab, zone, shield } = useWindowDrag({
    host,
    size,
    pickUp: (id, source, pointer) => {
      returning.current.get(id)?.();
      const maximized = model.getMaximizedTabset();
      if (maximized) flushSync(() => void model.doAction(Actions.maximizeToggle(maximized.getId())));
      const win = windows.find((w) => w.id === id);
      const inChat = source.closest<HTMLElement>("[data-window-spot]");
      const from = inChat ?? cardOf(id);
      const isChat = id === CHAT_WINDOW_ID;
      const wide = isChat ? 140 : floatWidth(id);
      let box: Box = { left: pointer.x - 40, top: pointer.y - 20, width: wide, height: 40 };
      if (from?.offsetWidth && !isChat) box = boxOf(from, host.current!);
      const full = box.height;
      // It shrinks to its floating size around the pointer; a small card from the chat does so when it lands.
      if (box.width > (inChat ? Math.max(wide, CARD_WIDTH) : wide)) box = { ...box, width: wide, left: Math.max(box.left, pointer.x - wide + 40) };
      flushSync(() => {
        setHeldId(id);
        if (!isChat) lift(id, box);
      });
      const card = isChat ? host.current!.querySelector<HTMLElement>(".window-ghost") : cardOf(id);
      if (!card) {
        setHeldId(null);
        return null;
      }
      if (inChat && !wantsStillness()) inChat.animate([{ height: `${full}px`, marginTop: "0px" }, { height: "0px", marginTop: "-8px" }], GLIDE);
      if (!inChat && !win?.float && !isChat && !wantsStillness())
        card.animate([{ height: `${full}px` }, { height: `${card.offsetHeight}px` }], { ...GLIDE, duration: 300 });
      const panes = (): Pane[] => mainGroups(model).map((group) => {
        const held = group.getChildren();
        const { x, y, width, height } = group.getRect();
        return {
          id: group.getId(),
          box: { left: x, top: y, width, height },
          isChat: (group.getSelectedNode() as TabNode | undefined)?.getId() === CHAT_WINDOW_ID,
          isOwn: held.length === 1 && (held[0] as TabNode).getId() === id,
          tabs: held.filter((node) => (node as TabNode).getId() !== id).length,
        };
      });
      const wasDocked = Boolean(model.getNodeById(id));
      const ifStillOpen = (act: () => void) => (isChat || current.current.some((w) => w.id === id) ? act() : setHeldId(null));
      return {
        card,
        box: { ...box, height: card.offsetHeight },
        panes,
        fromChat: Boolean(inChat),
        spot: () => {
          const el = isChat ? null : spotOf(id);
          return el && boxOf(el, host.current!);
        },
        land: (at, where) => ifStillOpen(() => {
          if (where?.kind === "chat") return returnToChat(id);
          // A pane that closed after the last movement is no longer a place to land.
          if (where && (where.kind === "root" || model.getNodeById(where.pane))) return dock(id, where);
          if (isChat) return setHeldId(null);
          const width = Math.min(at.width, wide);
          withGlide(() => {
            setHeldId(null);
            onFloat(id, { ...keepInside({ ...at, width }, size.width, size.height), z: topZ() + 1 });
          });
        }),
        leaveApp: (x, y) => ifStillOpen(() => (isChat ? setHeldId(null) : popOut(id, x, y))),
        cancel: () => ifStillOpen(() => {
          if (inChat) return returnToChat(id);
          if (win?.float || isChat || !wasDocked) {
            setHeldId(null);
            if (!win?.float) return;
            // The drag moved the card by hand, so React would think it never left.
            Object.assign(card.style, { left: `${win.float.left}px`, top: `${win.float.top}px` });
            onFloat(id, { ...win.float });
            return;
          }
          withGlide(() => {
            setHeldId(null);
            onFloat(id, undefined);
          });
        }),
      };
    },
  });
  useImperativeHandle(ref, () => ({ grab }), [grab]);

  const view = (win: WorkspaceWindow, place: WindowPlace) =>
    renderWindow(win, {
      place,
      toolsSlot: place === "tab" ? slots[win.id] ?? null : null,
      onReturn: returnableWindowIds.includes(win.id) ? (byUser) => returnToChat(win.id, byUser) : undefined,
    });

  return (
    <div
      ref={host}
      className={`dock-host${groups > 3 ? " is-dense" : ""}`}
      data-testid="dock-host"
      onPointerDownCapture={(event) => {
        const target = event.target as HTMLElement;
        if (target.ownerDocument !== document) return;
        const tab = target.closest<HTMLElement>(".flexlayout__tab_button");
        const id = tab?.querySelector<HTMLElement>("[data-tab-id]")?.dataset.tabId;
        if (tab && id && !target.closest(".flexlayout__tab_button_trailing")) grab(id, event, undefined, tab);
      }}
      onDragStartCapture={(event: DragEvent) => {
        const target = event.target as HTMLElement;
        // In this window Quixote moves tabs itself: a browser drag is lost as soon as it crosses a page inside a window.
        if (target.ownerDocument === document) {
          if (target.closest?.(".flexlayout__tab_button, .flexlayout__tabset_tabbar_outer")) {
            event.preventDefault();
            event.stopPropagation(); // or the library starts a drag of its own
          }
          return;
        }
        // From a popped-out window only a browser drag can cross over. The library tags it as plain text, which the
        // desktop would save as a file, so give it a type nothing else understands.
        const data = event.dataTransfer;
        const setData = data.setData.bind(data);
        data.setData = (type, value) => setData(type === "text/plain" && value === "--flexlayout--" ? "application/x-quixote-tab" : type, value);
      }}
    >
      <Layout
        model={model}
        popoutURL="popout.html"
        realtimeResize
        onPopoutOpen={(layout, popout, doc) => {
          popouts.current.set(layout.getLayoutId(), popout);
          connectPopout(popout, doc);
        }}
        factory={(node: TabNode) => {
          // Chat stays mounted while hidden, so half-typed text and the reading position are still there.
          if (node.getId() === CHAT_WINDOW_ID) return <div className="dock-pane workspace-chat-pane" data-glide={CHAT_WINDOW_ID}>{chat}</div>;
          const win = windows.find((w) => w.id === node.getId());
          if (!win || win.float) return null;
          const alone = node.getLayoutId() === Model.MAIN_LAYOUT_ID && node.getParent()!.getChildren().length === 1;
          return (
            <div className={`dock-pane${alone ? " window-card" : ""}`} data-glide={win.id}>
              {view(win, alone ? "pane" : "tab")}
            </div>
          );
        }}
        onRenderTab={(node, values) => {
          const win = windows.find((w) => w.id === node.getId());
          const kind = win?.kind;
          const descriptor = resolveWindowDescriptor(kind ?? "html");
          const tabSet = node.getParent();
          const tabSetId = tabSet?.getId() ?? "";
          const isCollapsed = collapsed.has(tabSetId);
          const isHorizontalSplit = tabSet?.getParent()?.getType() === "row";
          values.leading = descriptor.privileged ? <MessageSquare size={13} /> : kind === "app" ? <AppWindow size={13} /> : <Globe size={13} />;
          values.content = (
            <span
              className={`dock-tab-label${isCollapsed ? " is-collapsed" : ""}${isCollapsed && isHorizontalSplit ? " is-vertical-text" : ""}`}
              data-tabset-id={tabSetId}
              onClick={(e) => {
                if ((e.target as HTMLElement).closest(".flexlayout__tab_button_trailing")) return;
                if (node.isSelected() || isCollapsed) {
                  e.stopPropagation();
                  toggleCollapse(tabSetId);
                }
              }}
            >
              <span data-testid={`workspace-tab-${node.getId()}`} data-tab-id={node.getId()} title={node.isAllowedInWindow() ? `${node.getName()} (drag outside Quixote to open in its own window)` : node.getName()}>{node.getName()}</span>
              {!descriptor.privileged && !isCollapsed && <TabAgentStatus windowId={node.getId()} />}
            </span>
          );
        }}
        onRenderTabSet={(node, values) => {
          const selected = node instanceof TabSetNode ? node.getSelectedNode() : undefined;
          if (selected && selected.getId() !== CHAT_WINDOW_ID && !(node instanceof TabSetNode && collapsed.has(node.getId()))) {
            values.buttons.unshift(<ToolsSlot key={selected.getId()} id={selected.getId()} onSlot={onSlot} />);
          }
        }}
        onAction={(action) => {
          if (action.type === Actions.MOVE_NODE) {
            const toNode = model.getNodeById(action.data.toNode);
            const fromNode = model.getNodeById(action.data.fromNode);
            if (
              toNode instanceof TabSetNode &&
              toNode.getLayoutId() === Model.MAIN_LAYOUT_ID &&
              action.data.location === DockLocation.CENTER.getName() &&
              typeof action.data.index === "number" &&
              action.data.index >= 0 &&
              fromNode instanceof TabNode &&
              fromNode.getParent()?.getId() !== toNode.getId()
            ) {
              const rect = toNode.getRect();
              const splitLocation = rect.height > rect.width ? DockLocation.BOTTOM : DockLocation.RIGHT;
              return Actions.moveNode(action.data.fromNode, action.data.toNode, splitLocation, -1);
            }
          }
          if (action.type === Actions.SELECT_TAB) {
            lastActive.current = action.data.tabNode;
            onSelectWindow(action.data.tabNode);
          }
          if (action.type === Actions.DELETE_TAB) {
            const target = windows.find((w) => w.id === action.data.node);
            if (target?.isPinned || resolveWindowDescriptor(target?.kind ?? "html").pinned) return undefined;
            onCloseWindow(action.data.node);
          }
          // Closing a popped-out window puts its tabs back beside the chat, not into a floating panel.
          if (action.type === Actions.CLOSE_POPOUT) {
            popouts.current.delete(action.data.layoutId);
            const chatGroup = groupOf(model, CHAT_WINDOW_ID);
            for (const tab of tabs(model, action.data.layoutId)) {
              model.doAction(Actions.moveNode(tab.getId(), chatGroup, DockLocation.CENTER, -1, true));
            }
          }
          // A tab dragged out of a pop-out arrives with clicks still switched off by the drag: the library only
          // switches them back on in windows that still exist.
          if (action.type === Actions.MOVE_NODE || action.type === Actions.CLOSE_POPOUT) {
            setTimeout(() => host.current?.querySelectorAll("iframe").forEach((frame) => (frame.style.pointerEvents = "")));
          }
          return action;
        }}
        onModelChange={() => {
          setRevision((r) => r + 1);
          // Dragging or closing a pop-out can hide the active window; tell Quixote what shows now.
          const active = model.getNodeById(lastActive.current) as TabNode | undefined;
          if (syncing.current || !active || active.isSelected()) return;
          const next = (model.getNodeById(CHAT_WINDOW_ID)!.getParent() as TabSetNode).getSelectedNode() as TabNode;
          lastActive.current = next.getId();
          onSelectWindow(next.getId());
        }}
      />
      <div className={`window-landing${zone ? " is-on" : ""}`} data-testid="window-landing" data-zone={zone?.kind} data-side={zone && "side" in zone ? zone.side : undefined} aria-hidden="true" />
      {windows.map((win) => win.float && (
        <FloatingWindow key={win.id} id={win.id} float={win.float} layer={windows.filter((w) => w.float && w.float.z < win.float!.z).length} held={win.id === heldId} size={size} onFloat={onFloat} onRaise={() => win.float!.z < topZ() && onFloat(win.id, { ...win.float!, z: topZ() + 1 })}>
          {view(win, "float")}
        </FloatingWindow>
      ))}
      {heldId === CHAT_WINDOW_ID && <div className="window-ghost window-card">Chat</div>}
      <div ref={shield} className="window-shield" />
    </div>
  );
});

function FloatingWindow({ id, float, layer, held, size, onFloat, onRaise, children }: {
  id: string;
  float: WindowFloat;
  /** How many floating windows lie under it. */
  layer: number;
  held: boolean;
  size: { width: number; height: number };
  onFloat: (id: string, float: WindowFloat) => void;
  onRaise: () => void;
  children: ReactNode;
}) {
  const ref = useRef<HTMLDivElement>(null);
  // It never ends up out of reach: not when the app shrinks, nor when its page grows.
  useEffect(() => {
    const el = ref.current!;
    if (held || !size.width) return;
    const check = () => {
      if (el.classList.contains("is-returning")) return;
      const kept = keepInside({ ...float, height: el.offsetHeight }, size.width, size.height);
      if (Math.abs(kept.left - float.left) > 1 || Math.abs(kept.top - float.top) > 1) onFloat(id, { ...float, left: kept.left, top: kept.top });
    };
    const observer = new ResizeObserver(check);
    observer.observe(el);
    return () => observer.disconnect();
  }, [id, float, held, size, onFloat]);
  return (
    <div
      ref={ref}
      className={`window-float window-card${held ? " is-held" : ""}`}
      data-glide={id}
      data-testid={`window-float:${id}`}
      style={{ left: float.left, top: float.top, width: float.width, maxHeight: size.height ? size.height - EDGE * 2 : undefined, zIndex: 10 + layer }}
      onPointerDownCapture={onRaise}
    >
      {children}
    </div>
  );
}
