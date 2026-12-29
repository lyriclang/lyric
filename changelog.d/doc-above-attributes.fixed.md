- `lyric fmt` put a blank line between a doc comment and an `@[ … ]` group on its second run, so
  the comment no longer documented the declaration; `lyric doc`, hover and the `missing-docs` lint
  never saw a comment above a group, nor above the attributes of a field, a method or a variant.
  A declaration with attributes now begins at its first `@`. A comment between the attributes and
  the declaration, or inside a group, is moved above them; before, the formatter could move it
  behind the declaration.
