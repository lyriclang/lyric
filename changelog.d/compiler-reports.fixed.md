- A `match` arm written `=> throw`, or one that only panics, no longer counts as a path on which the
  function returns no value.
- An interface inherited by a generic type that only a conditional `extend` block satisfies is
  reported as the missing bound, with a fix, not as a signature that differs from itself.
- A `comptime` expression that asks a type parameter (`comptime T.key()`) is reported as an error
  where it used to crash the compiler.
- A name suggestion is never a keyword.
- An unused binding of `if let` or `while let` suggests the comparison with `null`.
- A help that adds an import says it once, without a visible line break.
- In a release build a stack trace places an inlined function of the standard library at the line
  that calls it, not at a line of the library under the program's function.
- A missing `debug` in an `extend` block that lists `Debug` now says that it is derived at the
  type's declaration alone, and that the type has it without the entry.
