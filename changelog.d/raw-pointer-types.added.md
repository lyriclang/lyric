- Raw pointer types: `*T` reads, `*mut T` writes too, and `?*T` may be null. `*mut T` is the same
  type as `Ptr<T>`, and stands where a `*T` is expected; C sees `const T *` and `T *`. No import
  is needed to write them.
- Through a pointer `p[i]` is an element and `p.x` a field of what it points at, in an `unsafe`
  block: the memory itself, read and written without copying the whole struct.
- `&x` is the address of `x`: handed to a pointer parameter of a C function without more, and in
  an `unsafe` block wherever a pointer is expected.
- Where a C function takes a pointer, an array, a view or an inline array may stand; an empty one
  gives an address, never null.
- `std.syntax.Type` has a variant `Pointer(inner, mutable, span)`, so `quote` and macros take
  and give pointer types. `Type` is `@NonExhaustive`: a `match` over it outside `std` already has
  a `_` arm, and a pointer type lands there.
