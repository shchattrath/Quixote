/** Copy text to the clipboard using the owning document's API with an execCommand fallback. */
export async function copyText(text: string, doc: Document = document): Promise<boolean> {
  const view = doc.defaultView ?? window;
  if (view.navigator?.clipboard?.writeText) {
    try {
      await view.navigator.clipboard.writeText(text);
      return true;
    } catch {
      // Fall through to execCommand when Clipboard API is blocked or denied.
    }
  }

  const ta = doc.createElement("textarea");
  ta.value = text;
  ta.setAttribute("readonly", "");
  ta.style.position = "fixed";
  ta.style.opacity = "0";
  doc.body.appendChild(ta);
  ta.select();
  try {
    return doc.execCommand("copy");
  } finally {
    doc.body.removeChild(ta);
  }
}
