- A message names what is meant where it knows it: the import of `arrayOf`, `{value:?}` for a type
  with `Debug`, `totalCompare` where a comparison answers a number, `:: [Identity]` for `==` of two
  objects, `.toArray()` for a view joined to an array, the imported function a method hides, and
  `name:` where an argument written `name = value` assigns nothing.
- A name suggestion also finds a name of the same words — `removeAll` for `removeDirAll`, `ofMicros`
  for `ofMicroseconds` — and no longer offers a short name with another first letter (`tan` for `nan`).
- A lambda handed to a function that does not exist is no longer asked for its parameter types.
- A variant of one field written `E.M { x = 1 }` as a block's last expression is one message with
  the parentheses, where it was four that followed from reading the braces as a block.
