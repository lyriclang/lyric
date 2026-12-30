- **`std.ffi`'s `keepAlive(x)`** holds what `x` holds up to the call: an array behind a pointer from `asPtr()`, a
  `string`, an object, a closure or a struct with references is not collected before it. It needs no `unsafe` and
  does no work at run time.
