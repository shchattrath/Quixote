# Vision

## One sentence

Quixote is the less complicated way to lead a team of AI agents; the heavy machinery lives in a
swappable engine underneath.

## Layers

```
┌───────────────────────────────────────────────┐
│ Quixote app (WinUI 3 shell + React UI)        │  intake, team assembly, approvals, review
├───────────────────────────────────────────────┤
│ Quixote.Engine  (IAgentEngine contract)       │  engine-neutral models + capability flags
├──────────────────────┬────────────────────────┤
│ OpenBot adapter      │ GroupChAIt adapter     │
│ (today)              │ (when it reaches       │
│                      │  parity)               │
├──────────────────────┼────────────────────────┤
│ OpenBot              │ GroupChAIt engine      │  sessions, queues, providers, rooms
└──────────────────────┴────────────────────────┘
```

- **Quixote** owns the human experience: the lead agent (Quixote, the sketched owl), task intake,
  choosing or proposing workers, approval cards, and reviewing results. It reuses GroupChAIt's
  WinUI 3 + WebView2 + React shell.
- **The engine** owns agent sessions, provider auth, message queues, agent-to-agent messaging, and
  workspaces. Quixote never reaches past `IAgentEngine`.

## Phases

1. **Contract + OpenBot adapter (this spike).** Prove Quixote can list agents, send work, track
   delivery, and answer questions and approvals through OpenBot's Local scripts API.
2. **Quixote app on OpenBot.** Move the Quixote-specific features out of GroupChAIt (see
   [migration-from-groupchait.md](migration-from-groupchait.md)) and rebuild them on the contract.
   Use OpenBot to discover which engine features Quixote actually needs.
3. **GroupChAIt engine catch-up.** GroupChAIt becomes engine-only and implements `IAgentEngine`.
   The parity checklist in the migration doc is the backlog.
4. **Switch over.** Run both adapters side by side, compare behavior, then make GroupChAIt the
   default and keep OpenBot as an optional engine (or drop it).

## Principles

- **The contract is the product boundary.** New Quixote features first ask: "is this in
  `IAgentEngine`?" If not, add a capability flag and an optional interface rather than an
  engine-specific shortcut.
- **Feature-detect, don't assume.** Engines differ (OpenBot's Local scripts API has no agent
  creation or channels). Quixote reads `EngineCapabilities` and degrades gracefully.
- **Approvals are Quixote's job to surface.** Engines may run agents with broad permissions;
  Quixote must make pending questions and approvals obvious and never auto-accept.
- **No borrowed code across licenses.** OpenBot is PolyForm Noncommercial; integrate through its API
  only.

## Known risks

- **OpenBot's API gaps:** no routes for creating or editing agents, channels, attachments, or a
  push event stream. Quixote must poll, and agent creation stays in OpenBot's UI until the
  GroupChAIt engine supports it.
- **Permissions model:** OpenBot agents run with full access and no per-action approval after first
  consent. That conflicts with GroupChAIt's manual-approval stance; treat OpenBot as a
  trusted-tasks-only engine.
- **Rate limit:** 30 messages/runs per agent per hour by default (configurable in OpenBot).
- **Commercial use:** OpenBot's license blocks it. Reaching GroupChAIt parity removes that dependency.
