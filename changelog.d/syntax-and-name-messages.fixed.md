- A spelling of another language, or a near miss of Lyric's own, is one message that names the right
  form, where it was a row of errors that followed from each other: `throws A | B`, `int[size]`,
  `[uint8; 47]`, `x as float < y`, `try! { … }`, `E.M { … }` in a block's last place, `extern fn`
  and `@Foreign` outside the standard library, `f(line = line)`, and `\{` in a string.
- A message names what is meant where it knows it: the import of `arrayOf`, `{value:?}` for a type
  with `Debug`, `totalCompare` where a comparison answers a number, `:: [Identity]` for `==` of two
  objects, `.toArray()` for a view joined to an array, and the imported function a method hides.
- A name suggestion also finds a name of the same words — `removeAll` for `removeDirAll`, `ofSecs`
  for `ofSeconds` — and no longer offers a short name with another first letter (`tan` for `nan`).
- A lambda handed to a function that does not exist is no longer asked for its parameter types.
