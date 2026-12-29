- **`lyric fix` reads what `lyric check` reads:** in a package with programs and a library, a module no program
  imports was checked but never fixed — `check` reported a finding with a safe change, `fix` ended with exit
  code 0 and said nothing.
