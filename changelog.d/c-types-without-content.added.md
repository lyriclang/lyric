- `type Name;` in an `extern "C"` block declares a C struct of which only the name is known, as a library's handle
  is. It stands behind a pointer — `*Name`, `*mut Name`, `?*mut Name` —, two of them are different types, and a
  value, a size or an element of one is refused.
