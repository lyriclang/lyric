- **`Weak<T>`** in `std.gc`: a reference that does not keep its object. `Weak<T>.new(object)` for an object of a class,
  `get()` gives it or `null` once the collector has freed it.
- **Debug builds say which objects nothing closed:** where the collector frees an object of a `Closeable` class whose
  `close()` was never called, the program writes a warning with the type's name to the error stream.
