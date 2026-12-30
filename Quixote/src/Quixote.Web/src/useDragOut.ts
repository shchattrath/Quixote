// Drag a tab and let go outside the app window to open it in its own window there.
import { useRef, type DragEvent } from "react";
import { Actions, Model, Rect, TabNode, TabSetNode } from "flexlayout-react";

const MARGIN = 20; // a sloppy drag just past the edge is not a request for a new window
const MAX_WIDTH = 720; // a full-width window could not sit where it was dropped

function isOutsideApp(x: number, y: number) {
  const { screenX, screenY, outerWidth, outerHeight } = window;
  return x < screenX - MARGIN || y < screenY - MARGIN || x > screenX + outerWidth + MARGIN || y > screenY + outerHeight + MARGIN;
}

export function useDragOut(model: Model) {
  const dragged = useRef<TabNode>(undefined);
  return {
    // A moved tab's button can be gone before its dragend, so forget it when any new drag starts.
    // flexlayout tags its drags as plain text, which the desktop saves as a file when a tab is dropped on it.
    // Its drop handling never reads the data back, so file it under a type nothing else understands.
    onDragStartCapture: (event: DragEvent) => {
      dragged.current = undefined;
      const data = event.dataTransfer;
      const setData = data.setData.bind(data);
      data.setData = (type, value) => setData(type === "text/plain" && value === "--flexlayout--" ? "application/x-quixote-tab" : type, value);
    },
    // flexlayout calls this as any drag starts; it is the public way to learn which node is moving.
    onRenderDragRect: (_: unknown, node?: unknown): undefined => {
      dragged.current = node instanceof TabNode ? node : undefined;
    },
    // Capture phase: flexlayout stops dragend from bubbling.
    onDragEndCapture: (event: DragEvent) => {
      const tab = dragged.current;
      dragged.current = undefined;
      // A tab already in another window (including one just dropped on a pop-out) stays where it is.
      if (!tab || tab.getLayoutId() !== Model.MAIN_LAYOUT_ID || !tab.isAllowedInWindow()) return;
      const { screenX, screenY } = event;
      if (!isOutsideApp(screenX, screenY)) return;
      const { width, height } = (tab.getParent() as TabSetNode).getRect();
      model.doAction(Actions.popoutTab(tab.getId()));
      // Put the new window where the tab was let go, not over the pane it came from.
      const opened = (model.getNodeById(tab.getId()) as TabNode).getLayoutId();
      model.doAction(Actions.moveFloat(opened, new Rect(screenX - 40, screenY - 20, Math.min(width, MAX_WIDTH), height)));
    },
  };
}
