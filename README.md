# [WORK IN PROGRESS]

# Motivation

How people will interact with computers in the future is hard to predict, but I find it fascinating to think about.

I recently rewatched Dune: Part Two ahead of Dune 3's release. The near-total absence of computer interfaces on Arrakis got me wondering how we'll interact with technology decades from now. While this repo isn't an attempt to answer that long-term question. It's a byproduct of the motivation _Dune_ gave me to explore and redesign how I interact with computers today.

One day, while hopping between CLI sessions, I realized it'd be nice to have my own Claude Code–style UX that I could use and extend myself. I work with dozens of agents day to day, and staring at all their messages gets exhausting. At some point I started wondering: if I have 90% faith in what my agents generate, do I even need to read every thought?

That led me to realize chat isn't always the best interface. Say you're spinning up your project on a Kubernetes cluster. Do you really need to see the agent's entire inner monologue about the standup? Or would a progress bar like this work better?

(_note: these are very rough renders of an early stage version of this app)_

![A Cluster window starting a preview: a progress bar and the status of each service](docs/readme/cluster-window.png)

Another example: I'm confident enough in my agents' skills and instructions that I'm often completely hands-off for the whole development cycle of the work items I assign. I write a high-level spec and let the agent do its job.

If I'm doing this across several lead agents at once, do I really need to jump between separate chat windows? Or would a factory-style dashboard work better?

![Six agent windows side by side, each tracking its own work item](docs/readme/agent-dashboard.png)

These are just two common cases where chatting with your agent isn't always necessary. There are dozens more depending on your use case, and they span disciplines. A 3D or UX designer, for example, might prefer to prompt visually.

Quixote is meant to become my dynamic personal operations center: one place to do everything development-related, in a way that's easy to track. I hope that, as I continue to use it & develop on it, it will become a solution that is more ergonomic to my needs than any off-the-shelf alternative could ever get.

Its main interface is, well, chat. But the more you use it, the more you can create new agent interfaces and start relying on them, saving them, templating them, and building them into how you work. The concept is simple. I call them "windows": programmable UXs with their own custom harness logic, specced by the user and the agent, and displayed in a way the user curates themselves.

Concepts like this usually fall flat and start to feel "sloppy." I think the main reason is a lack of stylistic consistency. That's why Quixote prioritizes aesthetics. The goal is a smooth experience that still feels like a real application, not a bunch of vibe-coded boxes glued together.
