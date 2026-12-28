- **Every `--filter` counts:** `lyric test -f a -f b` ran only the tests of the last one, without a
  word about the first; so did `lyric bench`. Both now run what any filter names.
- **A test past its timeout no longer ends the run:** it fails, and the tests after it run all the
  same, each counted once, in the text and the `--json` form. A doc-test that hangs fails too,
  instead of stopping `lyric test` with an internal error.
