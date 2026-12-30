import { expect, test } from "@playwright/test";
import { applyWindowPatched } from "../../src/sessionState";
import type { ChatWindow, SessionSnapshot } from "../../src/types";

test("a patched window from another chat does not join this one", () => {
  const empty = { messages: [], windows: {} } as unknown as SessionSnapshot;
  const win = { id: "map", version: 2, title: "Map" } as ChatWindow;
  const next = applyWindowPatched(empty, win);
  expect(next.messages).toHaveLength(0);
  expect(next.windows?.map).toEqual(win);
});
