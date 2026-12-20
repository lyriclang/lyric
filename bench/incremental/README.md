# bench/incremental — check and build, cold, warm and after a one-line change

    python3 bench/incremental/measure.py [--runs 3] [--lyric <exe>] [--only small|std|large]
        [--large <dir> [--large-bin <name>] --large-leaf <path> --large-root <path>]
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
  `--large-bin <name>` selects one `[[bin]]` (`--bin <name>`).

Every package is copied into the work directory (`--work`, default a fresh directory under the
temp directory, printed at start; removed at the end with `--clean`), leaving out `out/`, `.git/`
and `node_modules`. All commands run inside the copies; the originals are never written.

## Scenarios

Per package and command, in this order, each `--runs` times (default 3):

| Scenario | What happens before the timed command |
|---|---|
| cold | the package's `out/` is removed |
| warm | nothing: the same command again |
| leaf | one line appended to the leaf module |
| root | one line appended to the root module |

The **root** module is the entry module that nothing else imports (the top of the import tree);
the **leaf** module is one that imports no other module of its package and that other modules
import (the bottom of the tree). For the small package there is one module: it is the root and
the leaf row reads "n/a". For std the root is the generated `src/main.lyr` and the leaf is
`std/uri.lyr`; for the large package they are `--large-leaf` and `--large-root`, paths relative to
the package.

The one-line change is a new private function, `fn measureProbe<N>(): int { return <N>; }`, with
an `N` that differs on every edit, so nothing is served from a cache keyed by content. The file is
restored after the scenario (also on failure). An unused private function draws a warning, not an
error.

To edit `std/uri.lyr` without touching the installation, the std package runs on a copy of the
directory that holds the executable and its `stdlib5/` (all four std scenarios use the copy, so
they are comparable). The script checks that the copy really uses its own `stdlib5/` by putting a
syntax error into the copy and expecting the report; if that fails, or with `--no-std-edit`, std
runs on the executable as given and its leaf row reads "n/a". Children run with
`LYRIC_TOOLCHAIN=local`, so the executable measured is the one that runs the command and never
hands it on to another installed toolchain.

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

| Package | Command | Scenario | wall min | wall median | parsing | analyzing | evaluating | lowering | emitting | compiling | linking |
|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
