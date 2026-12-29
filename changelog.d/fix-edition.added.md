- `lyric fix --edition` moves a package to edition 5.4: it writes `mut` into the views the
  package writes through, along the calls that hand them on, and sets the edition in `lyric.toml`
  once no error is left. A package that does not build in its own edition is left as it is.
  Edition 5 takes `Slice<mut T>` too.
