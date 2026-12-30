// Tabs, split, docking and pop-out windows, on top of flexlayout-react.
import { useEffect, useRef, useState, type ReactNode } from "react";
import { Actions, DockLocation, Layout, Model, TabNode, TabSetNode, type IJsonModel } from "flexlayout-react";
import { AppWindow, Globe, MessageSquare } from "lucide-react";
import { TabAgentStatus } from "./WindowAgentPanel";
import { resolveWindowDescriptor } from "./windowRegistry";
import { CHAT_WINDOW_ID, type WorkspaceWindow } from "./workspaceState";
import "flexlayout-react/style/light.css";
import "./dock.css";
import { useDragOut } from "./useDragOut";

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

interface Props {
  windows: WorkspaceWindow[];
  activeWindowId: string;
  onSelectWindow: (id: string) => void;
  onCloseWindow: (id: string) => void;
  chat: ReactNode;
  renderWindow: (window: WorkspaceWindow) => ReactNode;
}

export function DockWorkspace({ windows, activeWindowId, onSelectWindow, onCloseWindow, chat, renderWindow }: Props) {
  const [model] = useState(() => Model.fromJson(JSON_MODEL));
  const [, setRevision] = useState(0);
  const lastActive = useRef("");
  const syncing = useRef(false);

  // Keep the layout's tabs in step with Quixote's list of windows.
  useEffect(() => {
    syncing.current = true;
    const present = new Map(tabs(model).map((tab) => [tab.getId(), tab]));
    for (const win of windows) {
      const tab = present.get(win.id);
      if (!tab) {
        // When split, new windows join the other side, not the chat's (and never a popped-out window).
        const chatGroup = groupOf(model, CHAT_WINDOW_ID);
        const other = tabs(model, Model.MAIN_LAYOUT_ID).find((t) => t.getParent()!.getId() !== chatGroup);
        model.doAction(
          Actions.addTab(
            { type: "tab", id: win.id, name: win.title, component: "window", enableClose: !win.isPinned },
            other?.getParent()!.getId() ?? chatGroup,
            DockLocation.CENTER,
            -1,
            win.id === activeWindowId,
          ),
        );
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
  }, [model, windows, activeWindowId]);

  // Panes keep 320px while they fit; in a smaller window they shrink instead of pushing one off screen.
  const host = useRef<HTMLDivElement>(null);
  const docked = tabs(model, Model.MAIN_LAYOUT_ID);
  const groups = new Set(docked.map((tab) => tab.getParent()!.getId())).size;
  const [width, setWidth] = useState(0);
  useEffect(() => {
    const observer = new ResizeObserver(([entry]) => setWidth(entry.contentRect.width));
    observer.observe(host.current!);
    return () => observer.disconnect();
  }, []);
  useEffect(() => {
    if (!width || !groups) return;
    const min = Math.min(320, Math.floor(width / groups) - 10); // 10: room for a splitter
    model.doAction(Actions.updateModelAttributes({ tabSetMinWidth: min }));
  }, [model, width, groups]);

  const { onRenderDragRect, onDragStartCapture, onDragEndCapture } = useDragOut(model);

  return (
    <div ref={host} className={`dock-host${windows.length === 1 ? " is-single" : ""}`} data-testid="dock-host" onDragStartCapture={onDragStartCapture} onDragEndCapture={onDragEndCapture}>
      <Layout
        model={model}
        popoutURL="popout.html"
        realtimeResize
        onRenderDragRect={onRenderDragRect}
        onPopoutOpen={(_, popout, doc) => connectPopout(popout, doc)}
        factory={(node: TabNode) => {
          // Chat stays mounted while hidden, so half-typed text and the reading position are still there.
          if (node.getId() === CHAT_WINDOW_ID) return <div className="dock-pane workspace-chat-pane">{chat}</div>;
          const win = windows.find((w) => w.id === node.getId());
          return win ? <div className="dock-pane">{renderWindow(win)}</div> : null;
        }}
        onRenderTab={(node, values) => {
          const win = windows.find((w) => w.id === node.getId());
          const kind = win?.kind;
          const descriptor = resolveWindowDescriptor(kind ?? "html");
          values.leading = descriptor.privileged ? <MessageSquare size={13} /> : kind === "app" ? <AppWindow size={13} /> : <Globe size={13} />;
          values.content = (
            <>
              <span data-testid={`workspace-tab-${node.getId()}`} title={node.isAllowedInWindow() ? `${node.getName()} (drag outside Quixote to open in its own window)` : node.getName()}>{node.getName()}</span>
              {!descriptor.privileged && <TabAgentStatus windowId={node.getId()} />}
            </>
          );
        }}
        onAction={(action) => {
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
          const shown = (model.getNodeById(CHAT_WINDOW_ID)!.getParent() as TabSetNode).getSelectedNode() as TabNode;
          lastActive.current = shown.getId();
          onSelectWindow(shown.getId());
        }}
      />
    </div>
  );
}
