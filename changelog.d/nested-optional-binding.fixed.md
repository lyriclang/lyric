- **A name takes one level off an optional, whatever stands below it**: where a type parameter
  was bound to an optional — `Map<string, ?int>` — `if (let v = x)`, `while (let v = x)`,
  `let v = x else` and a binding arm of `match` gave `v` the wrong level, and the C compiler refused
  the program. `map[k] = v` on such a map now compiles; the bare `map[k] = null` takes `k` out, a
  value of type `?int` is stored, `null` in it or not.
- **Patterns over a written `??T`**: a name binds a `?T`, where the checker gave it the type `T`
  and the build then failed. A literal, range, variant, tuple, field or array pattern goes down to
  the value under every level, and `null` with a name makes the `match` exhaustive.
- **`a?.b` on a generic type compiles**: a field, or a labelled tuple element, read through `?.`
  stopped the compiler with `LYR-ICE0002` or `LYR-ICE0001`; and a member of type `T` behind `?.` at
  `T = ?int` is a `??int`, as the checker has it.
