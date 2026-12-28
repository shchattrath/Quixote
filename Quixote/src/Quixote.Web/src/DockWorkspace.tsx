// Tabs, split, docking and pop-out windows, on top of flexlayout-react.
import { useEffect, useRef, useState, type ReactNode } from "react";
import { Actions, DockLocation, Layout, Model, TabNode, TabSetNode, type IJsonModel } from "flexlayout-react";
import { AppWindow, Columns2, Globe, MessageSquare } from "lucide-react";
import { TabAgentStatus } from "./WindowAgentPanel";
import { CHAT_WINDOW_ID, type WorkspaceWindow } from "./workspaceState";
import "flexlayout-react/style/light.css";
import "./dock.css";

const JSON_MODEL: IJsonModel = {
  global: {
    tabEnableRename: false,
    tabEnablePopout: true,
    tabEnablePopoutIcon: true,
    tabSetMinWidth: 320,
    tabSetMinHeight: 200,
  },
  layout: {
    type: "row",
    children: [
      {
        type: "tabset",
        id: "main",
        children: [{ type: "tab", id: CHAT_WINDOW_ID, name: "Chat", component: "chat", enableClose: false, enablePopout: false, enableDrag: false }],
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

// Mounts the content only while its tab is on screen.
function WhenShown({ node, children }: { node: TabNode; children: ReactNode }) {
  const [shown, setShown] = useState(() => node.isSelected());
  useEffect(() => {
    setShown(node.isSelected());
    node.setEventListener("visibility", ({ visible }: { visible: boolean }) => setShown(visible));
    return () => node.removeEventListener("visibility");
  }, [node]);
  return shown ? children : null;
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
        // In split view new windows join the other side, not the chat's (and never a popped-out window).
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

  const isSplit = groups > 1;

  const toggleSplit = () => {
    const chatGroup = groupOf(model, CHAT_WINDOW_ID);
    const others = docked.filter((tab) => tab.getId() !== CHAT_WINDOW_ID);
    if (isSplit) {
      for (const tab of others) model.doAction(Actions.moveNode(tab.getId(), chatGroup, DockLocation.CENTER, -1, tab.getId() === activeWindowId));
      return;
    }
    const first = others.find((tab) => tab.getId() === activeWindowId) ?? others[others.length - 1];
    if (!first) return;
    model.doAction(Actions.moveNode(first.getId(), chatGroup, DockLocation.RIGHT, -1, true));
    const target = groupOf(model, first.getId());
    for (const tab of others) {
      if (tab.getId() !== first.getId()) model.doAction(Actions.moveNode(tab.getId(), target, DockLocation.CENTER, -1, false));
    }
    model.doAction(Actions.selectTab(CHAT_WINDOW_ID));
  };

  return (
    <div ref={host} className={`dock-host${windows.length === 1 ? " is-single" : ""}`} data-testid="dock-host">
      <Layout
        model={model}
        popoutURL="popout.html"
        realtimeResize
        onPopoutOpen={(_, popout, doc) => connectPopout(popout, doc)}
        factory={(node: TabNode) => {
          // As before, chat is rebuilt when you return to it, so its cards show what was saved in a tab.
          if (node.getId() === CHAT_WINDOW_ID) return <div className="dock-pane workspace-chat-pane"><WhenShown node={node}>{chat}</WhenShown></div>;
          const win = windows.find((w) => w.id === node.getId());
          return win ? <div className="dock-pane">{renderWindow(win)}</div> : null;
        }}
        onRenderTab={(node, values) => {
          const kind = windows.find((w) => w.id === node.getId())?.kind;
          values.leading = kind === "chat" ? <MessageSquare size={13} /> : kind === "app" ? <AppWindow size={13} /> : <Globe size={13} />;
          values.content = (
            <>
              <span data-testid={`workspace-tab-${node.getId()}`} title={node.getName()}>{node.getName()}</span>
              {kind !== "chat" && <TabAgentStatus windowId={node.getId()} />}
            </>
          );
        }}
        onRenderTabSet={(node, values) => {
          if (docked.length > 1 && node.getChildren().some((c) => c.getId() === CHAT_WINDOW_ID)) {
            values.buttons.push(
              <button key="split" type="button" className={`btn compact-btn ${isSplit ? "is-active" : ""}`} aria-pressed={isSplit} data-testid="toggle-split-view" aria-label="Split View" title="Split View" onClick={toggleSplit}>
                <Columns2 size={13} /> {width / Math.max(groups, 1) >= 300 && "Split View"}
              </button>,
            );
          }
        }}
        onAction={(action) => {
          if (action.type === Actions.SELECT_TAB) {
            lastActive.current = action.data.tabNode;
            onSelectWindow(action.data.tabNode);
          }
          if (action.type === Actions.DELETE_TAB) {
            if (windows.find((w) => w.id === action.data.node)?.isPinned) return undefined;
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
          // Unsplitting, dragging or closing a pop-out can hide the active window; tell Quixote what shows now.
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
