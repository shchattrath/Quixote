---
name: quixote-document-identity
description: Create self-contained Quixote documents, reports, and visualizations as single-file HTML with inline styles and SVG.
---

# Quixote Document Creation Identity

Use this guide whenever a request asks for a document, report, dashboard, chart, diagram, comparison, or other presentation artifact.

## Output contract

Return one fenced `html` block containing a complete, self-contained document:

```html
<!doctype html>
<html lang="en">
  <head>
    <meta charset="utf-8">
    <meta name="viewport" content="width=device-width, initial-scale=1">
    <title>Document title</title>
    <style>/* Inline CSS only */</style>
  </head>
  <body>
    <!-- Document -->
  </body>
</html>
```

- Keep CSS, icons, diagrams, and chart geometry inline.
- Do not load scripts, fonts, images, stylesheets, or data from the network.
- Do not use remote CDNs, tracking, embeds, maps, or iframes.
- Use inline SVG for charts and decorative data marks.
- Prefer semantic HTML: `header`, `main`, `section`, `article`, `table`, `figure`, and `figcaption`.
- Keep the document responsive at narrow widths.
- Use a real `<title>` and visible `<h1>`; Quixote uses them to label the artifact.

## Visual philosophy

Quixote documents feel editorial, calm, and precise: warm paper rather than a slide deck, crisp borders rather than effects, and hierarchy through type, spacing, and alignment.

### Light identity

- Canvas: `#F3EFE6`
- Paper: `#F8F5EE`
- Raised paper: `#FBF9F4`
- Ink: `#2D2A25`
- Soft ink: `#4F4A41`
- Muted: `#797165`
- Line: `#DDD6C8`
- Sage: `#6B7566`
- Terracotta: `#AA745F`
- Warning: `#A6814F`

### Optional warm dark identity

- Canvas: `#1C1714`
- Paper: `#251F1B`
- Raised paper: `#2E2621`
- Ink: `#EEE6DC`
- Soft ink: `#D4C9BC`
- Muted: `#A99C8D`
- Line: `#3A312A`
- Sage: `#8F9D88`
- Terracotta: `#CF927A`
- Warning: `#D4A86E`

### Typography

- Headings and narrative emphasis: `Source Serif 4`, then `Georgia`, then `serif`.
- Body, labels, controls: `Inter`, then `system-ui`, then `sans-serif`.
- Metrics, dates, ids, and tables: `JetBrains Mono`, then `Consolas`, then `monospace`.

Font packages are installed in Quixote, but generated HTML is self-contained and must not assume them. Use the names in the stack; the browser falls back cleanly.

### Composition

- Use generous whitespace and a single clear reading column.
- Keep borders crisp: 1px, subtle, and low contrast.
- Prefer flat surfaces and restrained shadows.
- Do not use sketches, doodles, margin illustrations, or playful avatars.
- Use color to encode meaning, not decoration.
- Keep charts labeled directly; never rely on color alone.

## Base shell

Copy this shell, then place the relevant blocks inside `<main>`.

```html
<!doctype html>
<html lang="en">
  <head>
    <meta charset="utf-8">
    <meta name="viewport" content="width=device-width, initial-scale=1">
    <title>Quarterly Review</title>
    <style>
      :root {
        --canvas: #f3efe6;
        --paper: #f8f5ee;
        --raised: #fbf9f4;
        --ink: #2d2a25;
        --soft-ink: #4f4a41;
        --muted: #797165;
        --line: #ddd6c8;
        --sage: #6b7566;
        --sage-soft: #e5e8df;
        --terracotta: #aa745f;
        --warning: #a6814f;
        --serif: "Source Serif 4", Georgia, serif;
        --sans: Inter, system-ui, sans-serif;
        --mono: "JetBrains Mono", Consolas, monospace;
      }

      * { box-sizing: border-box; }
      body {
        margin: 0;
        color: var(--ink);
        background: var(--canvas);
        font: 14px/1.55 var(--sans);
      }
      main {
        width: min(1040px, 100%);
        margin: 0 auto;
        padding: 56px clamp(24px, 5vw, 72px) 80px;
      }
      header { padding-bottom: 24px; border-bottom: 1px solid var(--line); }
      section { margin-top: 36px; }
      h1, h2, h3 { margin: 0; font-family: var(--serif); font-weight: 500; }
      h1 { max-width: 760px; font-size: clamp(34px, 6vw, 56px); line-height: 1.02; letter-spacing: -.035em; }
      h2 { font-size: 24px; line-height: 1.15; }
      h3 { font-size: 17px; line-height: 1.25; }
      p { margin: 8px 0 0; }
      .eyebrow {
        margin-bottom: 10px;
        color: var(--sage);
        font: 700 11px/1.2 var(--mono);
        letter-spacing: .12em;
        text-transform: uppercase;
      }
      .lede { max-width: 760px; margin-top: 14px; color: var(--soft-ink); font: 18px/1.5 var(--serif); }
      .meta { margin-top: 20px; color: var(--muted); font: 12px/1.4 var(--mono); }
      .grid { display: grid; gap: 14px; }
      .grid.two { grid-template-columns: repeat(2, minmax(0, 1fr)); }
      .grid.three { grid-template-columns: repeat(3, minmax(0, 1fr)); }
      .card {
        padding: 18px;
        border: 1px solid var(--line);
        border-radius: 10px;
        background: var(--paper);
      }
      .muted { color: var(--muted); }
      figure { margin: 0; }
      figcaption { margin-top: 10px; color: var(--muted); font-size: 12px; }
      @media (max-width: 720px) {
        main { padding: 32px 20px 56px; }
        .grid.two, .grid.three { grid-template-columns: 1fr; }
      }
    </style>
  </head>
  <body>
    <main>
      <header>
        <div class="eyebrow">Quarterly brief · Q3 2026</div>
        <h1>Quarterly Review</h1>
        <p class="lede">A concise summary of performance, risks, and the decisions that matter next.</p>
        <div class="meta">Prepared 18 October 2026 · Internal review</div>
      </header>
      <!-- Sections -->
    </main>
  </body>
</html>
```

## KPI stat cards

```html
<section aria-labelledby="metrics-title">
  <div class="eyebrow">At a glance</div>
  <h2 id="metrics-title">Key metrics</h2>
  <div class="grid three" style="margin-top:14px">
    <article class="card">
      <div class="muted">Revenue</div>
      <div style="margin-top:8px;font:500 34px/1 var(--serif)">$1.24M</div>
      <div style="margin-top:9px;color:var(--sage);font:12px var(--mono)">↑ 12.4% vs prior quarter</div>
    </article>
    <article class="card">
      <div class="muted">Active customers</div>
      <div style="margin-top:8px;font:500 34px/1 var(--serif)">8,420</div>
      <div style="margin-top:9px;color:var(--sage);font:12px var(--mono)">↑ 640 net new</div>
    </article>
    <article class="card">
      <div class="muted">Retention</div>
      <div style="margin-top:8px;font:500 34px/1 var(--serif)">96.8%</div>
      <div style="margin-top:9px;color:var(--terracotta);font:12px var(--mono)">↓ 0.6 points</div>
    </article>
  </div>
</section>
```

## Callout boxes

```html
<aside class="card" style="border-left:3px solid var(--sage)">
  <div class="eyebrow">Decision</div>
  <h3>Prioritize onboarding completion</h3>
  <p>Activation improved most when the first-run checklist stayed below five steps.</p>
</aside>

<aside class="card" style="margin-top:12px;border-color:#d8c59f;background:#f1e7d3">
  <div class="eyebrow" style="color:var(--warning)">Risk</div>
  <h3>Support load is approaching capacity</h3>
  <p>Hire or automate response triage before the next launch window.</p>
</aside>
```

## Styled table

```html
<section>
  <h2>Market comparison</h2>
  <div style="margin-top:14px;overflow-x:auto;border:1px solid var(--line);border-radius:10px">
    <table style="width:100%;border-collapse:collapse;background:var(--paper)">
      <thead>
        <tr style="text-align:left;background:var(--sage-soft)">
          <th style="padding:12px;border-bottom:1px solid var(--line)">Segment</th>
          <th style="padding:12px;border-bottom:1px solid var(--line)">Revenue</th>
          <th style="padding:12px;border-bottom:1px solid var(--line)">Growth</th>
          <th style="padding:12px;border-bottom:1px solid var(--line)">Confidence</th>
        </tr>
      </thead>
      <tbody>
        <tr>
          <td style="padding:12px;border-bottom:1px solid var(--line)">Enterprise</td>
          <td style="padding:12px;border-bottom:1px solid var(--line);font-family:var(--mono)">$620K</td>
          <td style="padding:12px;border-bottom:1px solid var(--line);font-family:var(--mono)">+18%</td>
          <td style="padding:12px;border-bottom:1px solid var(--line)">High</td>
        </tr>
        <tr>
          <td style="padding:12px">Self-serve</td>
          <td style="padding:12px;font-family:var(--mono)">$410K</td>
          <td style="padding:12px;font-family:var(--mono)">+9%</td>
          <td style="padding:12px">Medium</td>
        </tr>
      </tbody>
    </table>
  </div>
</section>
```

## Timeline and comparison blocks

```html
<section class="grid two">
  <article class="card">
    <div class="eyebrow">Timeline</div>
    <h2>Delivery plan</h2>
    <div style="margin-top:18px;border-left:1px solid var(--line);padding-left:18px">
      <div style="position:relative;padding-bottom:22px">
        <span style="position:absolute;left:-23px;top:3px;width:9px;height:9px;border:2px solid var(--canvas);border-radius:50%;background:var(--sage)"></span>
        <div style="font:12px var(--mono);color:var(--muted)">NOV 04</div>
        <h3 style="margin-top:4px">Prototype review</h3>
        <p class="muted">Validate hierarchy and the primary workflow.</p>
      </div>
      <div style="position:relative">
        <span style="position:absolute;left:-23px;top:3px;width:9px;height:9px;border:2px solid var(--canvas);border-radius:50%;background:var(--terracotta)"></span>
        <div style="font:12px var(--mono);color:var(--muted)">NOV 18</div>
        <h3 style="margin-top:4px">Release candidate</h3>
        <p class="muted">Close critical defects and publish release notes.</p>
      </div>
    </div>
  </article>
  <article class="card">
    <div class="eyebrow">Comparison</div>
    <h2>Options</h2>
    <div style="display:grid;grid-template-columns:1fr 1fr;gap:1px;margin-top:18px;background:var(--line);border:1px solid var(--line)">
      <div style="padding:14px;background:var(--paper)">
        <b>Focused release</b>
        <p class="muted">Faster delivery; narrower learning surface.</p>
      </div>
      <div style="padding:14px;background:var(--paper)">
        <b>Broad release</b>
        <p class="muted">Larger upside; more support and launch risk.</p>
      </div>
    </div>
  </article>
</section>
```

## Bar chart SVG

```html
<figure class="card">
  <div class="eyebrow">Distribution</div>
  <h2>Pipeline by stage</h2>
  <svg viewBox="0 0 640 260" role="img" aria-labelledby="bar-title bar-desc" style="display:block;width:100%;margin-top:18px">
    <title id="bar-title">Pipeline by stage</title>
    <desc id="bar-desc">Discovery 82, Qualification 68, Proposal 49, and Closed 31.</desc>
    <g fill="#797165" font-family="Inter, sans-serif" font-size="12">
      <text x="0" y="38">Discovery</text>
      <text x="0" y="88">Qualification</text>
      <text x="0" y="138">Proposal</text>
      <text x="0" y="188">Closed</text>
    </g>
    <g fill="#6b7566">
      <rect x="110" y="18" width="410" height="28" rx="3"/>
      <rect x="110" y="68" width="340" height="28" rx="3"/>
      <rect x="110" y="118" width="245" height="28" rx="3" opacity=".82"/>
      <rect x="110" y="168" width="155" height="28" rx="3" opacity=".68"/>
    </g>
    <g fill="#2d2a25" font-family="JetBrains Mono, monospace" font-size="12" font-weight="700">
      <text x="532" y="38">82</text><text x="462" y="88">68</text>
      <text x="367" y="138">49</text><text x="277" y="188">31</text>
    </g>
  </svg>
  <figcaption>Counts use a shared zero baseline and direct labels.</figcaption>
</figure>
```

## Line chart SVG

```html
<figure class="card">
  <div class="eyebrow">Trend</div>
  <h2>Retention over six months</h2>
  <svg viewBox="0 0 640 280" role="img" aria-labelledby="line-title line-desc" style="display:block;width:100%;margin-top:12px">
    <title id="line-title">Retention over six months</title>
    <desc id="line-desc">Retention rises from 91 to 97 percent, with a small dip in August.</desc>
    <g stroke="#ddd6c8" stroke-width="1">
      <path d="M48 40H612M48 90H612M48 140H612M48 190H612M48 240H612"/>
    </g>
    <path d="M48 215L155 185L262 150L369 166L476 105L612 72" fill="none" stroke="#6b7566" stroke-width="4" stroke-linecap="round" stroke-linejoin="round"/>
    <g fill="#f8f5ee" stroke="#6b7566" stroke-width="3">
      <circle cx="48" cy="215" r="5"/><circle cx="155" cy="185" r="5"/>
      <circle cx="262" cy="150" r="5"/><circle cx="369" cy="166" r="5"/>
      <circle cx="476" cy="105" r="5"/><circle cx="612" cy="72" r="5"/>
    </g>
    <g fill="#797165" font-family="Inter, sans-serif" font-size="11">
      <text x="48" y="264" text-anchor="middle">May</text><text x="155" y="264" text-anchor="middle">Jun</text>
      <text x="262" y="264" text-anchor="middle">Jul</text><text x="369" y="264" text-anchor="middle">Aug</text>
      <text x="476" y="264" text-anchor="middle">Sep</text><text x="612" y="264" text-anchor="middle">Oct</text>
    </g>
  </svg>
  <figcaption>Direct endpoint label: 97% retention in October.</figcaption>
</figure>
```

## Donut chart SVG

```html
<figure class="card">
  <div class="eyebrow">Mix</div>
  <h2>Revenue mix</h2>
  <div style="display:grid;grid-template-columns:minmax(220px,320px) 1fr;align-items:center;gap:24px;margin-top:14px">
    <svg viewBox="0 0 220 220" role="img" aria-labelledby="donut-title donut-desc" style="width:100%">
      <title id="donut-title">Revenue mix</title>
      <desc id="donut-desc">Enterprise 56 percent, self-serve 29 percent, services 15 percent.</desc>
      <circle cx="110" cy="110" r="72" fill="none" stroke="#e0d9cb" stroke-width="30"/>
      <circle cx="110" cy="110" r="72" fill="none" stroke="#6b7566" stroke-width="30" stroke-dasharray="253 452" transform="rotate(-90 110 110)"/>
      <circle cx="110" cy="110" r="72" fill="none" stroke="#aa745f" stroke-width="30" stroke-dasharray="131 452" stroke-dashoffset="-253" transform="rotate(-90 110 110)"/>
      <circle cx="110" cy="110" r="72" fill="none" stroke="#a6814f" stroke-width="30" stroke-dasharray="68 452" stroke-dashoffset="-384" transform="rotate(-90 110 110)"/>
      <text x="110" y="106" text-anchor="middle" fill="#2d2a25" font-family="Source Serif 4, Georgia, serif" font-size="32">100%</text>
      <text x="110" y="128" text-anchor="middle" fill="#797165" font-family="Inter, sans-serif" font-size="11">REVENUE</text>
    </svg>
    <div style="display:grid;gap:10px">
      <div><b style="color:var(--sage)">56%</b> Enterprise</div>
      <div><b style="color:var(--terracotta)">29%</b> Self-serve</div>
      <div><b style="color:var(--warning)">15%</b> Services</div>
    </div>
  </div>
  <figcaption>Segments are labeled in text and use a complete 100% total.</figcaption>
</figure>
```

## Chart checklist

- Label the chart and units.
- Give SVG a `role`, `<title>`, and `<desc>`.
- Use direct labels or a visible legend.
- Start bar charts at zero.
- Say when a time axis, scale, or category order is non-obvious.
- Use monospace for numeric tables and timestamps.
- Keep chart strokes at least 2px and text large enough to read.

## Final check

Before returning the HTML:

1. It is one complete HTML document in one `html` fence.
2. All styling and SVG are inline.
3. It makes no network requests and references no CDN.
4. It has a useful `<title>` and visible `<h1>`.
5. It is readable on both wide and narrow screens.
6. Its colors, typography, borders, and spacing match the Quixote identity.
