# TypeScript repositories

Use this guide to start a TypeScript repository, or to change how one builds, checks or publishes. The repository's own
`package.json` names its commands.

## Settings to share

| File | How a repository uses it |
| --- | --- |
| `tsconfig-base.json` | `tsconfig.json` extends it |
| `.oxlintrc-base.json` | `.oxlintrc.json` extends it, and sets `"options": { "typeAware": true }` |
| `.prettierrc.yaml` | As it is. `.prettierignore` names what to leave out |

List the ones to copy in `eng/data/agent-standards.json`. The base settings are strict. If code breaks a rule, change the
code. If the rule is wrong for one line, turn it off on that line and say why.

## Packages

pnpm cannot share a workspace file, so put this in each `pnpm-workspace.yaml`:

```yaml
packages:
  - packages/*

# One version of each dependency for the whole workspace. A package writes "catalog:" as its version.
catalog: {}
catalogMode: strict

# A bad release is usually withdrawn within a day.
minimumReleaseAge: 1440

# Install scripts run only for the packages named here.
allowBuilds: {}
```

- Name pnpm's exact version in `packageManager`, and the major version of Node.js in `engines.node`.
- Commit `pnpm-lock.yaml`.
- TypeScript 7 has the compiler, `tsc`, and not the API that some tools call. Where a tool needs that API, install both:
  `@typescript/native` as `npm:typescript@^7`, which gives `tsc`, and `typescript` as `npm:@typescript/typescript6@^6`.

## Compiler settings to add

| Project | Settings |
| --- | --- |
| A library | `"module": "NodeNext"`, `"composite": true`, `"isolatedDeclarations": true`, `"rewriteRelativeImportExtensions": true`, `"types": []` |
| An app that a bundler builds | `"module": "ESNext"`, `"moduleResolution": "bundler"`, `"noEmit": true`, and `DOM` in `lib` |
| Scripts and tests | `"module": "NodeNext"`, `"noEmit": true`, `"allowImportingTsExtensions": true`, `"types": ["node"]` |

Import a file by its real name, such as `./parse.ts`. Node.js runs such a file without a build, so a script needs no other
tool.

## Libraries

- Publish ES modules alone. Give `exports` with `types` first, `"sideEffects": false` if it is true, and a list of `files`.
- Check the packed archive, not the source folder, with [publint](https://publint.dev) and
  [Are the types wrong?](https://arethetypeswrong.github.io).
- Keep a record of the public API in the repository, so that a pull request shows a change to it.
  [API Extractor](https://api-extractor.com) writes one.
- Test in each browser engine that callers use, as well as in Node.js.

## Workflows

- Set up pnpm, then Node.js with `node-version-file: package.json`, then run `pnpm install --frozen-lockfile`.
- End with one job that needs all the others and fails unless each one passed. Require only that job in the ruleset.
- To publish, pack in a job that has no token. In the job that has it, install no dependencies and pass `--ignore-scripts`
  to `npm publish`. Use no cache in either, because another run could have written it.
- Give a pre-release a tag of its own, such as `--tag preview`. Without one, npm makes it the version that people get by
  default.
