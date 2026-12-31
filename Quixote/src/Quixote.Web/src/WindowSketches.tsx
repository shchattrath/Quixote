// Rough shapes to choose from before a window fills in.
import { pickSketch, type WindowSketch } from "./windowOptions";

export function WindowSketches({ id, title, sketches }: { id: string; title: string; sketches: WindowSketch[] }) {
  return (
    <section className="window-picks" role="group" aria-label={`${title}: pick a shape`} data-testid={`window-sketches:${id}`} data-window-spot={id}>
      {sketches.map(({ label, shape }) => (
        <button key={label} type="button" className="window-sketch" onClick={() => pickSketch(id, label)}>
          <span className="window-sketch-shape" aria-hidden="true">
            {shape.map((height, i) => <i key={i} style={{ height: `${height}%` }} />)}
          </span>
          {label}
        </button>
      ))}
    </section>
  );
}
