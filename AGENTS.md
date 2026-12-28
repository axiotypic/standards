# Agent instructions

<!-- BEGIN axiotypic/standards agents:shared v0.0.0 -->
## Shared conventions

Edit this synced block at its [source](https://github.com/axiotypic/standards/tree/main/standards/shared).
`check-agent-standards` rejects local edits. More specific repository instructions take precedence.

- **GitHub writing.** Before writing a commit message, issue, PR or comment, read
  [docs/agents/conventions.md](docs/agents/conventions.md). Before triaging, read
  [docs/agents/triage-labels.md](docs/agents/triage-labels.md).
- **Parallel work.** In a linked Git worktree or alongside other agents, use your own browser
  session and stop only processes you started. Change shared tools only when asked. Keep secrets
  and local settings in their original checkout.
- **Workflow pins.** Pin external `uses:` references to a full commit ID, of 40 or 64 characters,
  with the release in a comment, for example `owner/repo@<commit ID> # v1.2.3`.
  `check-agent-standards` reads the release of these standards from that comment.
- **Commit IDs.** They have 40 characters in some repositories and 64 in others. A script, check or
  record that reads one accepts both. Git cannot fetch or merge between the two formats, so compare
  files by their content.
- **pnpm.** Install pnpm itself, at the version `packageManager` names, and run `pnpm`. Do not use
  Corepack, which Node 26 does not include.
- **Code owners.** Name a person or a team that exists in `CODEOWNERS`. GitHub asks nobody to review
  for a name it does not know.
<!-- END axiotypic/standards agents:shared -->

Read [README.md](README.md) and [CONTRIBUTING.md](CONTRIBUTING.md) first.

## This repository is public

- Never add a private repository's name, a link to one, an internal identifier, a person's details or a
  secret. A test refuses a link to a GitHub repository that is not on its list of public ones.
- Do not put a link to an AI session in a commit message, pull request or issue. Disclose AI authorship in
  pull requests and issues, never in files.
- Restore packages from nuget.org alone. The tool must build with no feed, token or setting of a caller's.

## The tool, the action and the workflows

- Put logic in the tool under `src/Standards`, with a test in `src/Standards.Tests`. Keep inline scripts to
  short glue. Cover wiring and PowerShell with an offline test in `tests/`.
- The tool's code names no organisation. A value that differs between them goes in the
  [settings](README.md#settings), with no default.
- In an action or a reusable workflow, refer to this repository as `axiotypic/standards/<path>@main`, never
  as `./`. A release rewrites these to its tag.
- Pass values to a script through `env:`, never by interpolating `${{ }}` into it.
- Accept a commit ID through `CommitId`, and test with both lengths.

Run `pwsh ./eng/test.ps1` before you push.

## Standards

Change a rule under `standards/shared`, never in its copy, then
[copy it back](CONTRIBUTING.md#change-a-standard). Write prose in British English and code in American
English.

A pull request merges as one commit, whose message is its title and description.
