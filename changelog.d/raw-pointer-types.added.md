- Raw pointer types: `*T` reads, `*mut T` writes too, and `?*T` may be null. `*mut T` is the same
  type as `Ptr<T>`, and stands where a `*T` is expected; C sees `const T *` and `T *`. No import
  is needed to write them.
- Through a pointer `p[i]` is an element and `p.x` a field of what it points at, in an `unsafe`
  block: the memory itself, read and written without copying the whole struct.
