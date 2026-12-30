# Quixote
WIP

A personal project of mine, more details once ready!

## Build the Mac app

Needs an Apple silicon Mac, Node 22 and the .NET 10 SDK.

```sh
cd Quixote/src/Quixote.Desktop && npm ci && npm run package
```

The app is `Quixote/src/Quixote.Desktop/out/Quixote-darwin-arm64/Quixote.app`; copy it to `~/Applications`.

- Agents start in `~/Quixote Workspace`, which the app creates. To use a project, type its full path in the working directory box.
- Agent CLIs are found in Homebrew, `~/.local/bin`, `~/.npm-global`, Volta and asdf. CLIs installed only under nvm or fnm are not found.
- It is not signed or notarized, so it is for the machine that built it.
