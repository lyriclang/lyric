- **`lyric fix` runs the package's build scripts, as `lyric check` does:** once, before its first pass.
  In a fresh checkout a module a script writes into `gen/` was missing, and `fix` stopped with
  `LYR-RES0003`. What a script wrote is not changed.
