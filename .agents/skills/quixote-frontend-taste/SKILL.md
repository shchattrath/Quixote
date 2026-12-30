---
name: quixote-frontend-taste
description: The product owner's visual taste and way of working for Quixote frontend work (UI design, mock-ups, chat and window changes, PRs). Use before proposing, mocking up, building or reviewing any Quixote UI change.
---

# Quixote frontend: taste and working style

## Taste
- "Technological brutalism": plain, dense, no decoration, yet it should feel alive.
- Motion must be fluid: no jitter or content jumping.
- Match the existing app's style. No needless labels, buttons, steps or permission checks.
- Everything is built on regular windows; keep it modular and easy to extend.

## Mock-ups and proposals
- Give multiple choices for each design decision, as HTML mock-ups that are actually animated (motion plays in the page, not stills or a description).
- Base them on the real app's look. They pick, then you build.
- While iterating on a mock, change only the mock. Never touch the product until told to implement.

## Building
- Change only what was explicitly asked. A mock shows behaviour; it does not license restyling.
- Keep the user's earlier choices intact.
- Visual claims need proof: tests and before and after screenshots.
- Own worktree and branch, build, Playwright, proof in the PR, reviews as AGENTS.md says. Never auto-merge or merge without approval.
- When asked to open the app, launch it on isolated data; never disturb their own data or running app.

## Communication
- Be fast. Slow progress frustrates them.
- Short, plain words, results first. Show, do not tell. No needless questions; pick a sensible default and say so.
- Short instructions with typos are common: take the likeliest meaning, state the reading in one line.
- When they delegate, send a self-contained spec with their exact words and do not build it in parallel.

## Check before saying done
Compare before and after: is any visible difference not asked for? Is motion smooth? Are light, dark and narrow widths checked? Is the stage named honestly (drafted, pushed, merged)?
