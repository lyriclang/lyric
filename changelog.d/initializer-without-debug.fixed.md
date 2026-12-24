- **A module's initializer no longer reaches a `Debug` the type does not have:** `let held = Work { }.debug();`,
  with a function among `Work`'s fields, stopped with `LYR-ICE0002`, a `static let` alike, and
  `let held: Debug = Work { };` with `LYR-ICE0001`. The compiler now gives the message the same line gets
  inside a function.
