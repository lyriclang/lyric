- **`lyric fix` of a package with several programs reads them in one compilation,** as `lyric check`
  does, instead of each program through the front end in every pass. It reads them one by one where one
  compilation would not say the same, where a finding offers to write an import, and before it ends on
  errors that keep one compilation from linting. `lyric check` of programs read one by one says once how
  many findings it does not show.
