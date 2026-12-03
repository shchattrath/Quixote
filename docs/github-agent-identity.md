# GitHub agent identity

Quixote keeps GitHub PR attribution off by default. Enabling it only changes
Quixote-owned framing and the environment values available to a process that
uses `GitHubIdentityService`; it does not change the user's global Git or `gh`
configuration.

The non-secret settings are stored at
`%LocalAppData%\Quixote\github-identity.json`. Tokens and other credentials are
never written to this file.

## Enable and configure

Read the current settings:

```text
GET http://127.0.0.1:<quixote-port>/api/github-identity
```

Enable the default identity with a JSON request:

```json
{
  "enabled": true,
  "handle": "Quixote-Bot",
  "displayName": "Quixote-Bot",
  "noreplyEmail": "Quixote-Bot@users.noreply.github.com",
  "tokenEnvironmentVariable": "QUIXOTE_GH_TOKEN"
}
```

Send it with `PUT /api/github-identity`. Leave `enabled` as `false` to preserve
the user's existing Git and `gh` identity.

## Authentication

Choose one authentication model:

- **Dedicated bot account + PAT:** Create the `Quixote-Bot` GitHub account and
  store a fine-grained token in the external environment as
  `QUIXOTE_GH_TOKEN`. Keep the default handle and noreply email.
- **GitHub App installation token:** Store the installation token externally,
  for example in `QUIXOTE_GH_TOKEN`, and set `handle`, `displayName`, and
  `noreplyEmail` to the App bot identity. GitHub will author the PR as the
  App, commonly `app-slug[bot]`.

Set the variable before launching Quixote:

```powershell
$env:QUIXOTE_GH_TOKEN = '<token-from-your-credential-store>'
```

Quixote resolves `GH_TOKEN` only when a git/gh process environment is built.
Use the returned identity environment for commands that intentionally create
Quixote-attributed commits or PRs. `gh pr create` authenticates as the account
that owns `GH_TOKEN`; therefore, `@Quixote-Bot` must exist as a bot account
before a PAT can create PRs under that identity.

When enabled, generated framing instructs agents to append the configured
co-author trailer to commits and the configured attribution footer to PR
bodies. Quixote never sends credentials through framing or its local API.
