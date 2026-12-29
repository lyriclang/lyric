- `lyric fix --edition` moves a package to edition 5.4: it sets the edition in `lyric.toml` and
  writes `mut` into the views the package writes through, along the calls that hand them on.
