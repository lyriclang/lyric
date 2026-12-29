- `lyric.toml` accepts `edition = "5.4"`. Each package is read in its own edition, whatever imports it; a file
  outside every package is read in the newest. Nothing differs between the two yet. `lyric env` names the
  package's edition.
