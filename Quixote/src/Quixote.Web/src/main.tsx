import { createRoot } from "react-dom/client";
import "@fontsource/source-serif-4/latin-400.css";
import "@fontsource/source-serif-4/latin-500.css";
import "@fontsource/source-serif-4/latin-600.css";
import "@fontsource/source-serif-4/latin-400-italic.css";
import "@fontsource/inter/latin-400.css";
import "@fontsource/inter/latin-500.css";
import "@fontsource/inter/latin-600.css";
import "@fontsource/jetbrains-mono/latin-400.css";
import "@fontsource/jetbrains-mono/latin-500.css";
import App from "./App";
import { api, pinThread, threadId } from "./api";
import "./styles.css";

// No StrictMode: its dev-only double mount closes a popped-out window as soon as it opens (flexlayout).
const root = createRoot(document.getElementById("root")!);
const render = () => root.render(<App />);
if (threadId) render();
else
  api
    .threads()
    .then((list) => list.defaultThreadId && pinThread(list.defaultThreadId))
    .catch(() => {})
    .finally(render);
