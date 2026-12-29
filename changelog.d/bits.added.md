- `bits Name: uint32 { ready: bool at 0, mode: uint8 at 1..=3 }` names ranges of one unsigned integer's bits. Fields
  are read and written like a struct's, `as` gives and takes the integer, and a value too large for its bits is
  refused or panics. `{c:?}` shows the name and the integer. `bits` and `at` are words only there.
