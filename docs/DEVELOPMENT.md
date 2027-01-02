# Developing DashyNMS Core

## Requirements

The .NET 11 SDK.

## Build and test

```bash
git clone https://github.com/DashyNMS/core.git
cd core
dotnet test DashyNMS.Core.slnx
```

CI runs the tests on Windows, macOS and Linux. Mark a test that only holds on one platform with `[WindowsFact]` or `[NotWindowsFact]`.

## Layout

| Folder | What's in it |
| --- | --- |
| `src/` | The library |
| `tests/` | Its tests |
| `tools/` | Programs run by hand, such as the alert condition catalogue |
| `scripts/` | What the workflows run |
| `docs/` | This guide, and the notes for each version in `docs/releases` |

## Interface text and translations

Core's own interface text is in `src/DesktopNMS.Core/Localisation/Strings.resx`, in British English. Each translation is a `Strings.<locale>.resx` beside it, built into a satellite assembly (`<locale>/DesktopNMS.Core.resources.dll`) that the package carries. The build generates the `Strings` class from the English file, so code uses `Strings.Severity_Critical` rather than a key in quotes.

The interface is translated into German (`de`), French (`fr`), Spanish (`es`), Brazilian Portuguese (`pt-BR`) and European Portuguese (`pt-PT`); `InterfaceLanguages.Supported` lists them. Neither Portuguese variant goes in the neutral `pt` slot, so one variant's wording never fills the other's gaps.

- **Adding text:** add the entry to `Strings.resx` with a `<comment>` saying where it's shown and any length limit, and give every translation the same key. Use numbered placeholders (`{0}`), and keep a whole sentence in one entry: other languages order and inflect words differently.
- **Counts:** a counted message is a set of keys sharing a stem: `NewAlerts_one` and `NewAlerts_other`, and `NewAlerts_many` where a language's CLDR rules use it (French, Spanish and Portuguese for exact millions). `Plurals.Format` chooses the form with the count as `{0}`; a missing `_many` falls back to `_other`.
- **Fallback:** a key missing from a translation shows the English. A raw key is never shown.
- **Checks:** `StringsResourceTests` fails for a key missing from a translation, an extra key, a changed placeholder, a missing plural form, an empty value or an English entry without a comment.
- **What stays English:** API values, persisted keys, protocol values, graph series identities (`GraphLegendEntry.Name`), log text such as `AlertNotificationPlan.SuppressionReason`, and CSV export headings, which stay machine-readable. Text from the network, such as device names, rule names and sensor descriptions, is never translated.

Only the interface language follows the user's choice. Apps call `InterfaceLanguages.Apply` before building the interface, which sets `CurrentUICulture`; `CurrentCulture` stays on the OS regional format for numbers, dates and times.

### Drafting translations

[General Translation](https://generaltranslation.com/en-GB) drafts the translations with AI. Its `gt` CLI, pinned in `localisation/package-lock.json`, reads every English `.resx` under `src/` and writes `Strings.<locale>.resx` beside it, as `gt.config.json` sets out. The output is committed, so the apps need no SDK and make no network calls for it. Only English interface text is sent, never device or network data. General Translation's terms say it doesn't train models on customer data or outputs, and the service is hosted in the United States.

- **In CI:** the **Translations** workflow (`translations.yml`) runs when an English `Strings.resx` changes on `main`, or by hand. It drafts the translations, runs `StringsResourceTests` on them and opens or updates a pull request from `translations/draft`. GitHub doesn't run CI for a pull request a workflow opens, so close and reopen it to start the checks. Merge or close that pull request before the next run: each run replaces the branch.
- **Setting it up:** add a General Translation key that can upload, translate and download as the `GT_API_KEY` repository secret, and the project's ID as the `GT_PROJECT_ID` repository variable. Without them the workflow says so and stops. Its pull requests reference `TRANSLATION_ISSUE`, or #170 when that variable isn't set.
- **Locally:** with Node.js and the same key, run `npm ci --prefix localisation`, then `GT_API_KEY=... GT_PROJECT_ID=... localisation/node_modules/.bin/gt translate --save-local --omit-config-ids` from the repository root. `--save-local` sends reviewed edits to the translations back first, so a redraft keeps them. `--dry-run` lists the files without sending anything. The CLI's file matching works on Linux and macOS, not Windows: use WSL there.
- **Reviewing:** every draft is reviewed before merging. `localisation/glossary.csv` records how each language treats common network terms; a row that reads the same in every language, such as LibreNMS, SNMP, PoE, VLAN, Unimus and Graylog, stays in English, and `StringsResourceTests` checks that every translation keeps it. Add new terms to the General Translation project's glossary too.
- **Adding a language:** add it to `InterfaceLanguages.Supported`, to `locales` in `gt.config.json`, as a column in the glossary and to the plural rules in `Plurals.Category` if CLDR gives it different ones. Run the workflow, review the new file and add the language to the release notes.

Desktop and Mobile use the same `gt.config.json` settings and glossary for their own resources, and the same English fallback: a key missing from a translation shows the English.

## Builds and releases

Every DashyNMS repository builds the same way, and numbers its releases by year: `27.1.0` is the first of 2027, `27.2.0` the second, and `27.1.1` a fix to the first.

| Workflow | When | Version |
| --- | --- | --- |
| **CI** (`ci.yml`) | every pull request, and first in each build below | none |
| **Edge build** (`edge-build.yml`) | every commit to `main` | `27.1.0-edge.<build>` |
| **Nightly build** (`nightly-build.yml`) | 00:00 UTC (GitHub may start it late) if `main` changed since the last nightly, or by hand | `27.1.0-nightly.<build>` |
| **Release build** (`release-build.yml`) | a tag `v27.1.0` is pushed | `27.1.0` |
| **CodeQL** and **Dependency submission** | as their names say | none |

The three builds call `package.yml`, which packs `DashyNMS.Core`, attests its provenance and publishes it to GitHub Packages. `<build>` is the workflow's run number. A published version is never pushed over: if an edge or nightly publish fails part way, run the build again by hand. Check a package with `gh attestation verify <file> --repo DashyNMS/core`.

`2.0.0-ci.N` packages came from the development builds this replaced. They rank below every edge package, and stay available to the apps that pin them.

Renaming a workflow file starts its run number again from 1, which would repeat published versions. Don't rename `edge-build.yml` or `nightly-build.yml` without raising `<Version>` at the same time.

**Releasing:** check that `docs/releases/<version>.md` reads well, then tag `main`'s newest commit and push only the tag:

```bash
git tag v27.1.0 origin/main && git push origin v27.1.0
```

The tag has to match `<Version>` in `Directory.Build.props`. Don't create the release on GitHub first, because everyone watching would be told about an empty one: the build creates it at the end, with its [notes](#release-notes). Then raise `<Version>`, so later edge and nightly builds rank above the release.

If it fails there's no release:

- **Nothing on `main` has to change:** run **Release build** by hand with the tag. The package, if it was already pushed from that commit, is kept after its provenance is checked.
- **It needs a fix:** the tag has to be on `main`'s newest commit, so merge the fix, then move the tag: `git push --delete origin v27.1.0`, `git fetch origin`, `git tag -f v27.1.0 origin/main` and `git push origin v27.1.0`. If the package was already pushed, that version is used up: raise `<Version>` first.

### Release notes

Every DashyNMS repository writes its release notes the same way. **`docs/releases/<version>.md` is the one set of notes for the version in `Directory.Build.props`.** It covers everything since the last release and grows as changes merge. Nothing else is written by hand: not a GitHub release's text, and not a file for each nightly.

**In the pull request that makes the change:**

- If a user of this repository would notice it, add or update its line in that file. A `feat`, `fix` or `perf` nearly always needs one. `ci`, `test`, `docs`, `chore`, `refactor` and dependency updates don't, unless someone would notice.
- Put it under `## Breaking`, `## New`, `## Changed` or `## Fixed`, in that order, as a list item: `- **What it's about:** what's different now, in plain words.` Other headings fail CI.
- Write for the developer of an app that uses Core: what their app can do now, or has to do, in one to three short sentences. Name the types and members they need. Leave out issue and PR numbers and how it was built.
- Group related changes into one line. Several PRs that improve the same area share a line, so add to the existing one before starting another.
- Say what's true of the release as a whole. If a later change alters or undoes something that hasn't been released, edit its line rather than adding another. A fix to something that has never been released has no line.
- Breaking changes say what the reader has to do.
- Never edit a released version's file. Never put download tables, filenames or build numbers in it: they differ for each build.

**What the builds do with it:**

| Build | Notes |
| --- | --- |
| CI | fails if the file is missing, empty or has other headings |
| Edge | a tag and prerelease with links to the file and to the changes since the last edge build |
| Nightly | a tag and prerelease with a copy of the file, and a link to the changes since the last build |
| Release | the last step creates the release with the file as its notes |

**Raising `<Version>`:** the same pull request adds `docs/releases/<new version>.md` with its first line, because CI won't pass without it.

## Commits, pull requests and issues

Dependabot uses `build(deps): ...` for every ecosystem. Authenticated Dependabot may use generated capitalisation and exceed 72 characters.

The same standard as every DashyNMS repository: `type(scope): what changes, in plain words`.

- **Types:** `feat`, `fix`, `perf`, `refactor`, `docs`, `test`, `build`, `ci`, `chore`, `revert`.
- **Scopes:** `api`, `alerting`, `rules`, `sensors`, `graphs`, `dashboard`, `maps`, `services`, `pollers`, `sign-in`, `settings`, `json`, `licences`, `intelligence`, `help`, `demo`, `localisation`, `deps`.
- **The description:** lower-case start, no full stop, under about 72 characters.
- **Issues:** issue titles use the same form, worded as the result the fix delivers.
- **PRs:** one issue per PR, squash-merged, with `Closes #NN` for completed work or `Refs #NN` for partial work in the description.
- **Breaking changes:** add `!` after the type or scope, and a line under `## Breaking` in the release notes. Any release can have one except a patch such as `27.1.1`.
- **Release notes:** a change users would notice adds its line to `docs/releases/<version>.md` in the same PR. See [Release notes](#release-notes).

Every PR says what desktop, mobile and MCP need to do about it.

## Repository standards

See [Repository standards](REPOSITORY-STANDARDS.md) for security gates, shared
policy ownership, contribution files and the procedure for updating copied helpers.
