import type { Page } from "@playwright/test";

// A routed SSE response ends at once, which the app rightly treats as a dropped connection.
export const keepStreamOpen = (page: Page) =>
  page.addInitScript(() => {
    class OpenStream extends EventTarget {
      close() {}
    }
    Object.assign(window, { EventSource: OpenStream });
  });
