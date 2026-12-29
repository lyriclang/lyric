- **A `Slice<T>` as a value of an interface compiles:** `let d: Debug = s;`, a slice passed to an interface parameter,
  and a user's `extend<T> Slice<T> :: I` were accepted and then failed, with a C compiler error about a missing table
  (`LYR-BLD0001`).
