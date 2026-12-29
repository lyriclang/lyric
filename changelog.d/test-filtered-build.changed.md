- **`lyric test -f` compiles what the chosen tests reach:** it compiled the whole package to find
  the tests and then compiled the tests. It now finds them in the source and compiles once. A module
  no chosen test imports is not checked, and the run says how many there are (`-v` names them,
  `--json` lists them in an `unchecked` event). Without `-f` every module is checked as before, in
  one pass where the tests reach them all.
