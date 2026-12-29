- **`lyric fix` no longer damages a file that several programs of a package load:** each program's
  compilation asked for the same change, and it was made once per program — `s.chars().chars()`, `;;`, an
  import written twice. A change is now made once, whoever asks for it, and a file whose changes would not
  parse is left as it was, with a message and exit code 1. The editor's "apply all safe quick fixes" made the
  same change twice where two findings asked for it, as for two calls of `println` without its import.
