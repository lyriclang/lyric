- **`lyric check` checks a package's library beside its programs:** with `src/lib.lyr`, every module
  under `src/` is checked. It was green while a module no program imports did not compile.
- **A `[[bin]]` named like the package that enters at `src/main.lyr`** is that program written out,
  not a second one of its name.
- **A doc link uses the import it names:** an import only `[Name]` in a comment uses is no longer
  reported as never used (`LYR-SEM0072`).
