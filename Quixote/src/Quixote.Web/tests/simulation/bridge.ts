// Builds a window's page the way the host does, from the host's own source, so tests run the real bridge without dotnet.
import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const host = resolve(dirname(fileURLToPath(import.meta.url)), "../../../Quixote.Host");
const source = readFileSync(resolve(host, "HtmlWindowFrameRenderer.cs"), "utf8");
const block = (tag: string) => source.match(new RegExp(`<${tag}>[\\s\\S]*?</${tag.split(" ")[0]}>`))![0];
const fonts = [400, 500, 600, 700]
  .map((w) => `@font-face{font-family:"Bitter";font-weight:${w};src:url(data:font/woff2;base64,${readFileSync(resolve(host, `fonts/bitter-latin-${w}-normal.woff2`)).toString("base64")})}`)
  .join("");

function isCentered(html: string) {
  try {
    return JSON.parse(html.match(/<script\b[^>]*\bdata-quixote-options\b[^>]*>([\s\S]*?)<\/script>/i)![1]).layout === "centered";
  } catch {
    return false;
  }
}

export function renderWindow(id: string, html: string, theme = "dark") {
  const bridge = block("script data-quixote-bridge")
    .replace("{{{idJson}}}", JSON.stringify(id))
    .replace("{{{themeJson}}}", JSON.stringify(theme))
    .replace("{{{initialDataJson}}}", "{}")
    .replace(/\{\{\{\(internetApproved[^}]*\}\}\}/, "false");
  const centered = isCentered(html) ? block("style data-quixote-centered") : "";
  return `<!doctype html><html data-theme="${theme}"><head><meta charset="utf-8">${block("style data-quixote-tokens")}${centered}<style>:where(body){font-size:14px;line-height:1.5}${fonts}</style>${bridge}</head><body>${html}</body></html>`;
}
