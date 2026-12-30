- **A library's `build.lyr` runs where its modules are checked:** `lyric check` and `lyric build` of a package
  with no program ran none — a broken script passed with exit code 0, and what a script writes into `gen/` was
  `LYR-RES0003`. `lyric doc` and `lyric api` ran none for any package and did not see `gen/`. All of them run the
  scripts now, with the same trust rule for a dependency's; a library's check also takes `--target` and the
  profile's facts.
