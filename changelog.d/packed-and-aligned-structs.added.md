- `@Packed` lays a struct out without padding, and `@Align(n)` aligns it to `n` bytes, a power of two up to 16, as C
  does with its attributes. A field of a packed struct that C would align is read and written and gives no address.
  A package whose own `Packed` or `Align` attribute was used under one of these names keeps its meaning, as its own
  declaration comes first.
