# bench/incremental — check and build, cold, warm and after a one-line change

    python3 bench/incremental/measure.py [--runs 3] [--lyric <exe>] [--only small|std|large]
        [--std-top <file>] [--std-base <file>]
        [--large <dir> [--large-bin <name>] --large-site <label>=<relative path> ...]
        [--no-build] [--no-std-edit] [--timings] [--work <dir>] [--clean] [--json <file>] [--timeout 1800]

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

Both edits are dead code: nothing calls the new function. The front end does all its work again,
but the C of a debug build stays the same, so `build` after an edit compiles and links nothing. A
measurement of the C compiler after a change needs an edit that reaches the program.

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

`--timings` runs every command with `lyric ... --timings` and prints a second table: the phases the tool
lists (read, parse, load, resolve, macros, check, comptime, lower, verify, emit, cc, link) and the number of
modules checked, those of the minimum run of each scenario. It needs a `lyric` that has the switch (5.2).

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

### 2026-12-20, lyric 5.1.1

Windows 11 x86-64, 8 cores, `x86_64-windows-gnu`, the released toolchain, 3 runs. Seconds.

- small: `examples/jsonserver`, 1 module, 106 lines.
- std: 34 modules and the generated main, 39,161 lines; top site `std/toml.lyr`, base site
  `std/core.lyr`.
- large: a package kept outside the repository, 160 modules under `src/`, 77,090 lines, with a build
  script, native C sources and one git dependency; top site its entry module, base site a module
  that 24 others import.

| Package | Command | Scenario | imported by | depends on it (transitive) | wall min | wall median | parsing | analyzing | evaluating | lowering | emitting | compiling | linking |
|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| small | check | cold |  |  | 0.75 | 0.78 | 0.12 | 0.33 | 0.11 | 0.12 |  |  |  |
| small | check | warm |  |  | 0.75 | 0.78 | 0.12 | 0.31 | 0.12 | 0.13 |  |  |  |
| small | check | edit top body | 0 | 0 of 1 | 0.79 | 1.01 | 0.13 | 0.32 | 0.11 | 0.13 |  |  |  |
| small | check | edit top signature | 0 | 0 of 1 | 0.75 | 0.77 | 0.12 | 0.32 | 0.11 | 0.12 |  |  |  |
| small | build | cold |  |  | 2.25 | 2.28 | 0.15 | 0.36 | 0.13 | 0.16 | 0.15 | 0.62 | 0.24 |
| small | build | warm |  |  | 0.05 | 0.06 |  |  |  |  |  |  |  |
| small | build | edit top body | 0 | 0 of 1 | 0.99 | 1.02 | 0.12 | 0.37 | 0.12 | 0.14 | 0.07 |  |  |
| small | build | edit top signature | 0 | 0 of 1 | 0.98 | 1.05 | 0.12 | 0.36 | 0.12 | 0.15 | 0.07 |  |  |
| std | check | cold |  |  | 1.14 | 1.23 | 0.19 | 0.48 | 0.22 | 0.19 |  |  |  |
| std | check | warm |  |  | 1.14 | 1.17 | 0.19 | 0.48 | 0.22 | 0.19 |  |  |  |
| std | check | edit main body | 0 | 0 of 35 | 1.16 | 1.17 | 0.18 | 0.50 | 0.21 | 0.19 |  |  |  |
| std | check | edit main signature | 0 | 0 of 35 | 1.16 | 1.18 | 0.18 | 0.46 | 0.21 | 0.23 |  |  |  |
| std | check | edit top body | 1 | 1 of 35 | 1.17 | 1.19 | 0.21 | 0.50 | 0.20 | 0.20 |  |  |  |
| std | check | edit top signature | 1 | 1 of 35 | 1.17 | 1.20 | 0.21 | 0.49 | 0.19 | 0.20 |  |  |  |
| std | check | edit base body | 29 | 32 of 35 | 1.15 | 1.16 | 0.20 | 0.49 | 0.20 | 0.21 |  |  |  |
| std | check | edit base signature | 29 | 32 of 35 | 1.17 | 1.17 | 0.20 | 0.48 | 0.19 | 0.22 |  |  |  |
| std | build | cold |  |  | 1.55 | 1.70 | 0.18 | 0.48 | 0.19 | 0.22 | 0.02 | 0.15 | 0.19 |
| std | build | warm |  |  | 0.05 | 0.05 |  |  |  |  |  |  |  |
| std | build | edit main body | 0 | 0 of 35 | 1.14 | 1.16 | 0.18 | 0.48 | 0.21 | 0.18 | 0.00 |  |  |
| std | build | edit main signature | 0 | 0 of 35 | 1.12 | 1.16 | 0.17 | 0.48 | 0.19 | 0.20 | 0.00 |  |  |
| std | build | edit top body | 1 | 1 of 35 | 1.15 | 1.20 | 0.18 | 0.48 | 0.21 | 0.18 | 0.00 |  |  |
| std | build | edit top signature | 1 | 1 of 35 | 1.15 | 1.18 | 0.17 | 0.49 | 0.20 | 0.20 | 0.00 |  |  |
| std | build | edit base body | 29 | 32 of 35 | 1.16 | 1.16 | 0.18 | 0.50 | 0.21 | 0.18 | 0.00 |  |  |
| std | build | edit base signature | 29 | 32 of 35 | 1.15 | 1.16 | 0.17 | 0.48 | 0.22 | 0.18 | 0.00 |  |  |
| large | check | cold |  |  | 9.81 | 10.28 | 1.32 | 3.44 | 1.88 | 1.68 | 0.07 | 0.52 | 0.20 |
| large | check | warm |  |  | 7.97 | 8.02 | 1.02 | 3.09 | 1.80 | 1.62 |  |  |  |
| large | check | edit top body | 0 | 0 of 160 | 7.90 | 8.02 | 0.96 | 3.10 | 1.81 | 1.60 |  |  |  |
| large | check | edit top signature | 0 | 0 of 160 | 7.96 | 7.97 | 0.99 | 3.13 | 1.79 | 1.60 |  |  |  |
| large | check | edit base body | 24 | 49 of 160 | 7.93 | 7.94 | 1.00 | 3.10 | 1.80 | 1.61 |  |  |  |
| large | check | edit base signature | 24 | 49 of 160 | 7.96 | 7.98 | 0.99 | 3.13 | 1.79 | 1.62 |  |  |  |
| large | build | cold |  |  | 16.25 | 16.81 | 1.25 | 3.88 | 2.18 | 1.88 | 2.15 | 3.07 | 0.55 |
| large | build | warm |  |  | 0.20 | 0.20 |  |  |  |  |  |  |  |
| large | build | edit top body | 0 | 0 of 160 | 9.68 | 9.69 | 1.03 | 3.16 | 1.82 | 1.62 | 1.46 |  |  |
| large | build | edit top signature | 0 | 0 of 160 | 9.69 | 9.83 | 1.01 | 3.19 | 1.82 | 1.63 | 1.48 |  |  |
| large | build | edit base body | 24 | 49 of 160 | 9.67 | 9.69 | 0.99 | 3.20 | 1.82 | 1.64 | 1.45 |  |  |
| large | build | edit base signature | 24 | 49 of 160 | 9.68 | 9.78 | 1.02 | 3.16 | 1.82 | 1.64 | 1.46 |  |  |

What the numbers say:

- After a one-line change the front end does everything again, whatever was edited: on the large
  package `check` takes 7.9 s after a change in a module nothing depends on and 7.9 s after one in a
  module 49 others depend on, as much as with no change at all (8.0 s). Body or signature makes no
  difference.
- `check` of the large package spends 1.0 s parsing, 3.1 s analyzing, 1.8 s evaluating compile-time
  sites and 1.6 s lowering.
- `build` with nothing changed is 0.2 s. After a one-line change it is 9.7 s: the front end again and
  1.5 s of emitting C; the C compiler and the linker have nothing to do, the change being dead code.
- The cold `check` of the large package shows emitting, compiling and linking because its build
  script is built first.
