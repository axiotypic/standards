# Standards

Rules, guides, skills and settings that repositories share, and a check that keeps each copy in step
with its source.

A repository carries its own copy of these, at a release it pins. People and coding agents then read
them where they work, with no access to anything else. The check fails when a copy was edited in place
or is not the release pinned. Any repository on GitHub can use them, public or private.

| Folder | What it holds |
| --- | --- |
| [`standards/shared`](standards/shared) | The standards |
| [`actions/check-agent-standards`](actions/check-agent-standards/action.yml) | The check, as a GitHub action |
| [`actions/check-pins`](actions/check-pins/action.yml) | A check of an organisation's own pins, for [its own action](#add-an-organisations-own-rules) to call |
| [`src/`](src) | The `standards` command-line tool, which copies and checks them, and its tests |
| `eng/`, `tests/` | What this repository's own workflows run |

## What the standards hold

| Part | Where a repository gets it |
| --- | --- |
| Rules for coding agents: GitHub writing, parallel work, workflow pins, commit IDs, pnpm and code owners | A block in `AGENTS.md` |
| Guides to [commits, issues and pull requests](standards/shared/docs/conventions.md) and to [triage labels](standards/shared/docs/triage-labels.md) | `docs/agents/` |
| Skills to review code, and to create an issue, create a pull request and resolve an issue | `.agents/skills/` and `.claude/skills/` |
| Optional: guides to [TypeScript](standards/shared/docs/typescript.md), [Swift](standards/shared/docs/swift.md) and [Kotlin](standards/shared/docs/kotlin.md) repositories | `docs/agents/` |
| Optional: an `.editorconfig` block, spelling files, issue and pull request templates, and settings for PowerShell, Markdown, Python, TypeScript, Swift, Kotlin, .NET and Bicep | The path that [`tier.json`](standards/shared/tier.json) gives |

[`versions.json`](standards/shared/versions.json) lists the oldest version of each tool to use. It is
not copied.

## Use them in a repository

1. Start an `AGENTS.md`, if the repository has none. If its agents read `CLAUDE.md`, make that file the
   one line `@AGENTS.md`.
2. Pin a [release](https://github.com/axiotypic/standards/releases) in a workflow. The check needs no token,
   and installs .NET when the runner has none. This gives the release's commit ID:

   ```bash
   gh api repos/axiotypic/standards/commits/vX.Y.Z --jq .sha
   ```

   ```yaml
   jobs:
     standards:
       runs-on: ubuntu-latest
       permissions:
         contents: read
       steps:
         - uses: actions/checkout@<commit ID> # vX.Y.Z
         - uses: axiotypic/standards/actions/check-agent-standards@<commit ID> # vX.Y.Z
   ```

3. Say what the repository chooses in `eng/data/agent-standards.json`. This takes the `.editorconfig`
   block and the Python settings, and copies the skill `create-pr` as `my-create-pr`:

   ```json
   {
     "skillPrefix": "my-",
     "tiers": {
       "shared": {
         "files": [".editorconfig", "ruff-base.toml"]
       }
     }
   }
   ```

4. Copy the standards in from a checkout of that release. This needs PowerShell 7 and the .NET SDK.

   ```bash
   pwsh ./actions/_shared/Invoke-Standards.ps1 sync --source-root standards/shared --target-root <your checkout> --version vX.Y.Z --insert-block
   ```

To take a later release, run the last step again without `--insert-block`, and move the pin.

`docs/agents/synced.json` records what was copied. Change none of it in place. Add the repository's own
rules outside the block in `AGENTS.md`, and its own steps for a skill in
`docs/agents/skills/<skill>.md`.

## Add an organisation's own rules

A folder of standards is called a tier. An organisation can keep a tier in a repository of its own, laid
out as [`standards/shared`](standards/shared) is, for the rules that it alone follows. A repository then
carries both, each checked against its own pin.

Its `tier.json` lists its parts. `source` names the repository that holds it, and `order` says where its
block goes in `AGENTS.md`: a lower number comes first, and the shared tier is 10. `pin` is `workflows`
when a repository pins the tier in a `uses:` line, or `package` when the tier arrives in a NuGet package
named in `Directory.Packages.props`.

With `workflows`, each repository needs a `uses:` line that pins the organisation's repository. An action
there that does nothing but check those pins gives it one:

```yaml
name: Check pins
description: Fails when a pin of this repository is not a release's commit, labelled with its tag.
runs:
  using: composite
  steps:
    - uses: axiotypic/standards/actions/check-pins@<commit ID> # vX.Y.Z
      with:
        settings: ${{ github.action_path }}/../../standards.json
        action-path: ${{ github.action_path }}
```

It goes in `actions/<name>/action.yml`, with the organisation's [settings](#settings) at the top of the
repository. Each release there needs the record of its releases that `release` writes to
`eng/data/release.json`. Run from anything else, such as a branch, the check says so and checks no pins.

A tier can move to another repository. A sync refuses to overwrite what a tier from another source
copied, so the first sync after the move names the old source with `--replaces <owner>/<name>`. It takes
over the old copies where they are, and deletes those the tier no longer has.

## Take releases to many repositories

This repository only publishes releases. It never writes to another repository, and holds no token for
one. An organisation that wants pull requests opened in its repositories runs these commands in a
workflow of its own:

| Command | What it does |
| --- | --- |
| `targets` | Reads the organisation's list of repositories, for the workflow's matrix |
| `sync` | Copies a tier into a checkout |
| `raise-pins` | Moves the checkout's pins to the release |
| `publish` | Opens a draft pull request, or updates the one still open. It opens none when only the version in the labels would change |

`targets` and `publish` need the organisation's own [settings](#settings), named with
`--settings <file>`. When a sync takes both this repository's standards and a tier of the organisation's
own, `publish` compares each one's pins in its own history: give it a checkout of the organisation's
repository as `--source-repository`, and one of this as
`--other-source axiotypic/standards=<checkout>`.

## Settings

A settings file holds the values that differ between the repositories that run the tool. This
repository's is [`standards.json`](standards.json). Nothing has a default: a command stops and names a
value that is missing, unknown or wrongly formed, so a gap never makes it act on another organisation's
repositories.

| Key | Meaning |
| --- | --- |
| `repository` | The repository whose releases are pinned, checked and made |
| `release.app` | The slug of the GitHub App that alone may create a release there |
| `sync.owners` | The organisations whose repositories a sync may change |
| `sync.branch`, `sync.title` | The branch and title of its pull requests. `{version}` is the release |

A repository that runs no sync leaves out `sync`, as this one does.

## The tool

The `standards` tool builds from this repository's source, with public packages from nuget.org, so
running it needs no feed and no token. The actions run it through
[`Invoke-Standards.ps1`](actions/_shared/Invoke-Standards.ps1), which builds it once a job. The build
reads only this repository's files. Of the job's variables, it sees only those that .NET needs to run
and to reach nuget.org. It needs the .NET SDK in [`src/global.json`](src/global.json) or a later one.

```bash
pwsh ./actions/_shared/Invoke-Standards.ps1 --help
```

It takes commit IDs of 40 characters (SHA-1) and 64 (SHA-256). This repository's are 64. A repository
whose own have 40 can still pin the action.

## Releases

A maintainer runs [`release`](.github/workflows/release.yml) from `main` in the Actions tab. Its
`dry-run` box builds and checks the release without publishing it. The first release is given its
version. After that, the pull request titles merged since the last release decide it, by
[Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/) and
[Semantic Versioning](https://semver.org/). Before 1.0.0, a breaking change raises the minor version, as a
feature does.

A release is one commit on top of a `main` commit. In it, every reference this repository makes to
itself names the release's tag, so a release only runs its own code. Its notes list the pull requests
since the last one, and a `!` in a title marks a breaking change. A tag never moves, so a mistake is put
right by another release.

An administrator sets this up once:

1. **The release App.** A GitHub App, installed on this repository alone, with write access to contents
   and workflows. Its slug is `release.app` in [`standards.json`](#settings).
2. **The `release` environment,** which only `main` may deploy to. It holds the App's client ID as the
   variable `RELEASE_APP_CLIENT_ID` and its private key as the secret `RELEASE_APP_PRIVATE_KEY`.
3. **Two rulesets for tags.** With one, nobody moves or deletes a tag. With the other, only the App
   creates one.

## Take part

[`CONTRIBUTING.md`](CONTRIBUTING.md) says how to change a standard or the tool. Report a security problem
as [`SECURITY.md`](SECURITY.md) says, and not in an issue. The [licence](LICENSE) is MIT, with a
[notice](THIRD-PARTY-NOTICES.md) for what came from elsewhere.
