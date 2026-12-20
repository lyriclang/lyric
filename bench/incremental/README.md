# bench/incremental — check and build, cold, warm and after a one-line change

    python3 bench/incremental/measure.py [--runs 3] [--lyric <exe>] [--only small|std|large]
        [--std-top <file>] [--std-base <file>]
        [--large <dir> [--large-bin <name>] --large-site <label>=<relative path> ...]
        [--no-build] [--no-std-edit] [--work <dir>] [--clean] [--json <file>] [--timeout 1800]

Measures a given `lyric` executable (default: `lyric` on PATH) on up to three packages, with
`lyric check` and `lyric build` (debug profile; `--no-build` skips `build`), and prints one
Markdown table. Python 3, standard library only.

## Packages

- **small** — `examples/jsonserver` of this repository: one module, 106 lines.
- **std** — the standard library. The script generates a package `stdall` whose `src/main.lyr`
  imports every module under the compiler's `stdlib5/std/` (`import std.<file>;`) and has an empty
  `main`. Unused-import warnings are expected.
- **large** — a package kept outside the repository, passed with `--large <dir>`; skipped when
  absent. It is run with `--offline` (git dependencies and `lyric.lock` come from the cache);
  `--large-bin <name>` selects one `[[bin]]` (`--bin <name>`). Its edit sites are given with
  `--large-site <label>=<relative path>`, repeatable.

Every package is copied into the work directory (`--work`, default a fresh directory under the
temp directory, printed at start; removed at the end with `--clean`), leaving out `out/`, `.git/`
and `node_modules`. All commands run inside the copies; the originals are never written.

## Scenarios

Per package and command, each `--runs` times (default 3): **cold** (the package's `out/` removed
first), **warm** (the same command again), and for every edit site two edits:

- **body**: a private function is appended to the site's module (`fn measureProbe<N>(): int ...`);
  nothing an importer can see changes.
- **signature**: a public function is appended (`pub fn measureProbe<N>(): int ...`); the module's
  visible surface changes.

`N` differs on every edit, so nothing is served from a cache keyed by content. The file is restored
afterwards, also on failure.

What has to be told apart is how many modules depend on the edited one, so every package has at
least two sites with opposite effect: a module that nothing imports ("top") and a module that
imports nothing of its package and that nearly everything imports ("base"). Defaults: small has one
module, `src/main.lyr`, as its only site; std has the generated `src/main.lyr` ("main"), the std
module no other std module imports ("top": chosen from the import graph, the largest of several,
printed at start; `--std-top`) and `std/core.lyr` ("base"; `--std-base`). The table's **imported by**
column counts the modules of the package's own corpus that import the site directly, **depends on it**
those that reach it through any chain of imports, out of the corpus total (found by scanning
`import` lines). For std the corpus is the std modules plus the generated main, which imports all
of them, so the "top" module shows one importer. For the large package only its own `src/` modules
are counted, not its dependencies or the standard library.

The std sites "top" and "base" edit the toolchain's own `stdlib5/`, so std runs on a copy of the
directory that holds the executable (all std scenarios use the copy, so they are comparable). The
script checks that the copy really uses its own `stdlib5/` by putting a syntax error into the copy and
expecting the report; if that fails, or with `--no-std-edit`, std runs on the executable as given and
those two sites read "n/a". Children run with `LYRIC_TOOLCHAIN=local`, so the executable measured is
the one that runs the command and never hands it on to another installed toolchain.

## What is timed

Wall time of the whole process (`time.perf_counter` around the subprocess), reported as minimum and
median over the runs, plus the phases of the `Timings` line the tool prints at the end (parsing,
analyzing, evaluating, lowering, emitting, compiling, linking), those of the minimum run; blank
where the command prints none (`check` has no emitting, compiling or linking).

"Cold" removes only the package's `out/`. The toolchain's user-level cache (the compiled runtime
and anything else it keeps outside the package) is left as it is, so cold is a clean package on a
warm machine, not a clean installation.

A command that exits non-zero shows as "failed (exit N)" (a timeout as "timeout"); its last 15
lines go to stderr, the script continues with the next scenario and exits 1 at the end.
`--json <file>` writes every raw number with the version string, date, OS and CPU count.

## Results

Paste measured tables here with their date and machine.

| Package | Command | Scenario | imported by | depends on it (transitive) | wall min | wall median | parsing | analyzing | evaluating | lowering | emitting | compiling | linking |
|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
