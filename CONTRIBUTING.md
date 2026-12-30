# Contributing to Lyric

This document says how a change travels from an idea to a release, where work is tracked, and
what a change has to bring with it. It binds everyone who works on Lyric, the maintainer included.

The aim of the process is a `main` that can always be released and a `dev` channel where a change
proves itself before anyone depends on it.

---

## Branches and channels

| Branch | Holds | Receives |
|---|---|---|
| `main` | Released code. Every commit is a release or the preparation of one. | Pull requests from `develop` (a release) and from `hotfix/**` |
| `develop` | What is in development. Every push is built, signed and published as the `dev` channel. | Pull requests from `feature/**` and `fix/**` |
| `feature/<name>`, `fix/<name>` | One change, cut from `develop` | Commits |
| `hotfix/<name>` | One urgent repair, cut from `main` | Commits |

- Nothing is pushed to `main` or `develop` directly. Both take pull requests only.
- A work branch is deleted when its pull request is merged or closed. A branch whose work is
  abandoned but worth keeping is tagged `archive/<branch>` first.
- After a hotfix reaches `main`, `main` is merged back into `develop`, so that `develop` never
  lacks a commit of `main`.

Two channels are published (see [Releases](#releases)):

- **stable**: tags `vX.Y.Z` on `main`.
- **dev**: the rolling prerelease built from `develop`. It carries no promise. It exists so that a
  change can be installed and used (`lyric toolchain update` on the `dev` channel) before it is
  released.

---

## The life of a change

Every change, a bug fix as much as a feature, goes through the same four steps.

### 1. Plan

The change has an issue (see [Tracking](#tracking)). Before code is written, the issue says:

- what the problem is, shown on a program or a measurement;
- what will be built, and what will not;
- how it is tested, and what "done" means;
- its release class: patch, minor or major.

For a small bug the report and a sentence on the fix are the plan. For a feature the plan names
the alternatives that were considered and why they lost.

### 2. Build

The change is implemented on a `feature/` or `fix/` branch cut from `develop`, and merged into
`develop` by pull request once CI is green. The merge publishes a `dev` build that contains it.

### 3. Evaluate

The change is used and examined **in the `dev` build**, not on the branch:

- **Regression**: the whole test suite and the conformance suite on `develop`, and the packages
  that depend on Lyric (their builds and tests against the `dev` toolchain).
- **Bugs**: the change is attacked on purpose: edge cases, large inputs, every platform it reaches.
- **Comfort**: is it pleasant to use? Messages, defaults, names, the editor's behaviour.
- **Product**: does Lyric get better by it, or only bigger? What should be different?

The findings are written into the issue as a comment headed `Evaluation N`, with what was run
and what was found. An evaluation without findings says what it covered.

### 4. Decide

After each evaluation the maintainer decides:

- **Revise**: the findings change the plan. The issue goes back to step 1 with a new revision;
  the next evaluation is `Evaluation N+1`.
- **Promote**: the change is ready for `main`. When it goes depends on its class:

| Class | Goes to `main` |
|---|---|
| **Patch** (bug fix, no new surface) | With the next patch release, which is cut as soon as the fix is evaluated |
| **Minor** (new surface, nothing breaks) | In a batch: small features wait on `develop` until together they are worth a minor release |
| **Major** (something breaks, or a new part of the language or runtime) | After **at least three revisions**, each with its own evaluation |

A **critical hotfix** (a released version loses data, miscompiles, or cannot be installed) may
skip the wait: it is cut from `main` as `hotfix/<name>`, reviewed, released as a patch, and
merged back into `develop`. It still gets an issue and a test; the evaluation follows the release
instead of preceding it.

---

## Tracking

Work is tracked in the issues of this repository and nowhere else. There is no status file and no
roadmap document. An issue's labels say what it is and where it stands.

| Group | Labels | Meaning |
|---|---|---|
| Kind | `bug`, `feature`, `idea`, `task`, `docs` | A defect; a decided addition; a proposal not yet decided; housekeeping; documentation |
| Area | `area:language`, `area:compiler`, `area:runtime`, `area:std`, `area:lsp`, `area:diagnostics`, `area:fmt`, `area:build`, `area:toolchain`, `area:ffi`, `area:ci` | The part of the project it lands in |
| Stage | `stage:planned`, `stage:building`, `stage:evaluating`, `stage:revising`, `stage:ready` | The step of the life of a change; no stage label means not yet planned |
| Class | `release:patch`, `release:minor`, `release:major` | When it may go to `main` |
| Priority | `critical` | Qualifies for the hotfix path |

- Every issue has exactly one kind and at least one area. Stage and class come with the plan.
- An `idea` stays an idea until the maintainer decides it: it becomes a `feature` with a plan, or
  it is closed with the reason. An idea may carry a date by which it is decided.
- The **milestone** of an issue is the release it is meant for (`5.0.1`, `5.1.0`). The open issues
  of a milestone are what that release still waits for.
- A pull request names its issue. An issue stays open until the release that contains its change
  is tagged: merged into `develop` it is `stage:evaluating`, promoted it is `stage:ready`.

---

## What a change brings with it

### A bug fix

1. A test that fails because of the bug.
2. The fix that makes it pass.
3. If a user can see the difference, a [changelog entry](#the-changelog).

### A change to the language or the standard library

The specification in [lyriclang/lyric-spec](https://github.com/lyriclang/lyric-spec) is normative,
and CI checks this tree against the commit [`spec.pin`](spec.pin) names. So such a change is two
pull requests that are checked together:

1. the rule and its conformance cases in `lyric-spec`;
2. the implementation here, which moves `spec.pin` to the rule's commit.

It also brings: tests, the explanation of every new diagnostic (`src/Lyric.Core/diagnostics.toml`),
the Book ([`docs/book/`](docs/book/)) wherever it describes what changed, and a
[changelog entry](#the-changelog).

The documents in [`design/v5/`](design/v5/) record why Lyric 5.0 is the way it is. They are not a
list of open work. A change that contradicts one of them says so in its plan, and updates the
document in the same pull request.

### A change to a tool (LSP, formatter, build, toolchain)

Tests for the behaviour, a measurement before and after where the change is about speed, and the
Book where it describes the tool.

### The changelog

An entry lists what changed for someone *using* the toolchain: the language, the standard library,
the command line, the tools. Compiler internals stay in `git log`.

A pull request does not edit [`CHANGELOG.md`](CHANGELOG.md). It adds a file
`changelog.d/<name>.<kind>.md`: the name is the issue's or pull request's number or a few words
with hyphens, the kind `added`, `changed`, `removed`, `fixed` or `documentation`, the content one
or more `- ` bullets as they will stand in `CHANGELOG.md`.
[`changelog.d/README.md`](changelog.d/README.md) has the format and the order of the merge. CI
refuses a file of another name or kind, an empty one, and one that is no list of bullets.

---

## Code style

| Topic | Convention |
|---|---|
| Naming (C# code) | Standard .NET: `PascalCase` types/methods, `_camelCase` private fields, `camelCase` parameters |
| Naming (Lyric code in `.lyr`) | `PascalCase` types, `camelCase` everything else |
| Indentation | 4 spaces, no tabs |
| Line length | Soft 100, hard 120 |
| Trailing commas | Allowed in multi-line lists/blocks |
| `var` (C#) | Prefer when type is obvious from RHS; use explicit type otherwise |
| Comments | English, describing the technique and the logic. No justifications, no project history, no references to issues, decisions or plans. |

For C# code, follow these rules manually. For Lyric code (`.lyr`) the formatter is the rule:
`lyric fmt` writes the one form there is, and the repository's Lyric (`stdlib5`, `tests/std`, the
examples) is kept in it: CI runs `lyric fmt --check` over them and names a file that is not. The
form is a contract: once code is formatted, a change of what the formatter writes is made only to
fix a meaning it broke or to follow a rule written down, and it comes with a sentence in the
changelog, since every package's next `lyric fmt` shows it.

### Diagnostics

A diagnostic is read by someone who wrote the program, not the compiler. Its message:

- says what is wrong in one sentence, lowercase at its start and without a closing period, the
  names in single quotes (`'count'`, `'Option<int>'`), a dash written `—`;
- names the program's own words (the token as written: `got ';'`; the type as the program writes
  it), never the compiler's (`got Semicolon`, a node's class);
- cites no design document, decision or plan, and no chapter of the specification: what a rule
  is, `lyric explain` says;
- is said once: what follows from it (a second report of the same mistake, the recovery's
  wreckage) is not reported.

Advice goes into a note (`help:`), a change the compiler can make into a suggestion with its
applicability: `safe` only where the change is the whole remedy and keeps the meaning. A code
holds one rule; a new rule gets a new code and a catalogue entry in
`src/Lyric.Core/diagnostics.toml` with its explanation and a wrong and a right program, and a
lint its red and green case in the suite. Tests hold the house style: `CatalogTests` (an entry
for every code, its programs), `DiagnosticTextTests` (no citation in a string), and the CI's
catalogue guard against the pinned specification.

---

## Testing

Each subsystem has its own test project:

- `tests/Lyric.Tests.Core/`: `SourceManager`, `DiagnosticEngine`, `Span`
- `tests/Lyric.Tests.Lexing/`: tokenizer
- `tests/Lyric.Tests.Parsing/`: AST construction
- `tests/Lyric.Tests.Resolver/`: name resolution
- `tests/Lyric.Tests.Sema/`: type checking
- `tests/Lyric.Tests.Ir/`: AST to IR lowering
- `tests/Lyric.Tests.Formatting/`: the formatter, over the whole corpus
- `tests/Lyric.Tests.Lsp/`: the language server over the front end
- `tests/Lyric5.Tests/`: the runtime (C, built and run for every Tier 1 target) and the
  toolchain driver

Tests use xUnit. Golden tests compare against snapshot files in `tests/<project>/golden/`; set
`LYRIC_UPDATE_SNAPSHOTS=1` to rewrite them.

`tests/Lyric5.Tests` keeps what it builds natively in `lyric5-test-cache` under the temp directory,
shared by every checkout on the machine. `LYRIC5_TEST_CACHE=<dir>` moves it, and `LYRIC_CACHE=<dir>`
moves the toolchain's own cache: with both set per worktree, test runs in several worktrees run at
the same time and share nothing.

What CI runs:

- **A pull request** runs what its diff reaches (`tooling/affected.toml`) and a fixed regression
  group: the build and the tests on Linux x86-64 and Windows, everything else on Linux x86-64.
- **A push to a work branch** runs nothing. The branch is checked by its pull request, a draft
  included, or by a run started by hand. A pull request with a merge conflict starts no run until
  the conflict is resolved.
- **`develop` and `main` after a merge**, and a run started by hand, run everything on Linux
  (x86-64 and ARM) and Windows. A break the selection missed shows there; the run on `develop` is
  read after every merge, before the next one. A later merge does not cancel that run: it waits,
  and a still later one takes its place, so one run can cover several merges.
- **Build and test on Windows** is two jobs: the classes of `Lyric5.Tests` from A to F, and everything that
  filter does not name. A new class or test project lands in one of them by its name.
- **macOS** is in none of those. `.github/workflows/nightly.yml` checks it every night on the
  newest dev version and the newest release branch, and only where a commit has not been seen yet:
  a red check is one issue, which a later red check extends. A run started by hand takes it with
  `gh workflow run ci.yml --ref <branch> -f macos=true`, which is rarely needed. Before a merge the
  whole run on Windows and Linux counts (`gh workflow run ci.yml --ref <branch>`), for a change to
  the runtime or one whose tests build native programs. The nightly run is split by branch, because
  each channel's signing key is released to one place only: on `main` it takes the stable channel
  and starts the same run on `develop`, which takes the dev channel and the newest release branch.
  `schedule` runs from the default branch only, so until a release carries `nightly.yml` to `main`
  the run on `develop` is started by hand (`gh workflow run nightly.yml --ref develop`, which
  GitHub knows once a push to `develop` changed the file). By hand the maintainer can also check a
  red commit once more (`-f recheck=true`) or deliver a version's Mac archives whatever its check
  said (`-f deliver_anyway=<version>`, the version required): that is the decision for a fault
  that is limited to the Mac. A delivery to the stable channel says so in the release.
  A job that GitHub could not give a Mac (it ends "not acquired by Runner") was not checked: it is no
  red, leaves no issue and no mark. The run then starts one that waits for it to end and reruns its
  failed jobs only (`resume=<run id>`, up to the run's third attempt; what is still missing then waits
  for the next night). A release branch on the commit of develop's newest version is
  checked once, with develop.

A new test is shown to fail without the change and to pass with it.

---

## Commits

Format:

```
<area>: <short imperative description>

[optional body explaining why, not what]
```

Examples:

```
lexer: handle nested block comments
sema: detect non-exhaustive match with missing variants
docs: clarify defer ordering with multiple defers
```

The area is the subsystem the change lands in.

---

## Releases

Tags follow `vMAJOR.MINOR.PATCH`, all three components written out. Every release has an
**annotated tag** whose message is the release note, a GitHub release page, and a section in
[`CHANGELOG.md`](CHANGELOG.md).

The release commit writes that section:

```sh
python3 tooling/changelog/changelog.py release X.Y.Z
```

It folds the files of `changelog.d/` into `## Unreleased`, deletes them, and puts what stands there
under `## vX.Y.Z — <date>` (`--date` names another day than today's). The paragraph that sums up
the release is written by hand under that heading; two headings of one kind, left by entries written
into `CHANGELOG.md` directly, are folded by hand too. CI refuses a pull request into `main` that
still holds a file.

A hotfix brings the files of the fixes it cherry-picks, and its release commit folds them in the
same way. The merge of `main` back into `develop` leaves those files standing on `develop`: delete
them in that pull request. CI names each one whose entry a released section already holds.

- **stable**: a release is a pull request from `develop` (or a `hotfix/` branch) into `main` that
  carries the version number and the changelog section. Once it is merged and `main` is green, the
  annotated tag `vX.Y.Z` is pushed; `.github/workflows/release.yml` packages the Tier 1 targets,
  signs them after the maintainer's approval and publishes them with the channel's signed index.
  A dispatch of that workflow on `main` is its dry run, ending in a draft. A release does not wait
  for the Mac: its archives are added once the nightly run has checked the tag (signed again, so
  the stable key waits for the maintainer a second time). A release whose Mac check is red has no
  Mac archive, and the release notes say why; the maintainer decides what the next version does.
- **dev**: `.github/workflows/dev.yml` builds and signs every push to `develop` and replaces what
  the rolling `dev` prerelease holds, versioned `X.Y.Z-dev.<date>+<sha>`. A dispatch on another
  branch tries the whole pipeline with a throw-away key and publishes nothing. Windows and Linux
  archives appear at once; the Mac's follow after a green nightly check (`mac-follow.yml`: built,
  added to the index, signed, installed on a Mac, then uploaded). The index keeps the newest version
  that has an archive for each system, however many come after it, and the rolling prerelease does
  not delete what the index names.

The keys, and what to do when one is lost or has leaked, are in
[`tooling/release-keys`](tooling/release-keys/README.md); the mirror, how it is set up and what to
do when it fails, in [`tooling/mirror`](tooling/mirror/README.md).

---

## Development environment

Runtime and backend work happens under **WSL2 (Arch Linux)**, with the repository in the WSL file
system, and Windows as an equal CI target:

| Need | Tool |
|---|---|
| Compiler (C#) | .NET SDK 10 (`global.json`) |
| C for release and cross builds | `zig cc` (version in `tooling/zig-version`) |
| C with sanitizers (ASan, UBSan, TSan) | clang (`zig cc` ships no ASan/TSan runtime) |
| Memory checking | valgrind; on Arch set `DEBUGINFOD_URLS=https://debuginfod.archlinux.org` (glibc is stripped) |
| Debugging, profiling | gdb, lldb, perf |
| GitHub | `gh` with the `workflow` scope (`gh auth refresh -s workflow`), or pushes that touch `.github/workflows` are refused |

---

## Questions

Open a GitHub discussion, not an issue. Issues are for work.
