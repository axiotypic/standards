# Contribute a change

Open an issue before a large change, and wait until a maintainer agrees. Several organisations take
these standards, so a rule that suits one alone belongs in
[its own tier](README.md#add-an-organisations-own-rules). A small fix needs no issue.

## Change a standard

1. Change it under `standards/shared`. Name no organisation there, and link only to public pages. A new
   file goes in `tier.json`, as optional.
2. Copy it back into this repository, which follows its own standards. Its copies come from the checkout,
   not from a release, so they are marked `v0.0.0`.

   ```bash
   pwsh ./eng/update-own-standards.ps1
   ```

3. Give the pull request a title that says what changes for a repository that takes the release. Release
   notes are made from these titles, and people read them to decide what to take.

## Change the tool or the action

The logic is in [`src/Standards`](src/Standards), with a test in
[`src/Standards.Tests`](src/Standards.Tests). The tests in [`tests/`](tests) cover the scripts and
workflows, offline. A change to a command, an input or a file format that breaks a caller needs `!` in the
pull request's title, and a new major version.

## Test it

Install PowerShell 7 and the .NET SDK that [`src/global.json`](src/global.json) names, then run every
test:

```bash
pwsh ./eng/test.ps1
```

The tests make files they cannot read, so some fail when run as root.

## Open a pull request

Fork the repository if you cannot push to it. Open a draft against `main`, with a
[Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/) title. If a tool wrote any of it, say
so in the description, and not in the files. A code owner reviews and merges it.

Your contribution is licensed under the [MIT licence](LICENSE) of this repository, as
[GitHub's terms](https://docs.github.com/en/site-policy/github-terms/github-terms-of-service#6-contributions-under-repository-license)
say. You must have the right to license it that way. If you add something that someone else wrote, give
its source and its licence in the pull request.
