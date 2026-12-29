- **`std.simd`:** `Vec<T, N>` is a vector of `N` numbers of one floating-point type with `+ - * /` and `-` on each of
  its numbers, a number on either side of an operator, `min`, `max`, `abs`, `sqrt`, `fma`, `sum`, `product`, `smallest`,
  `largest`, and `load` and `store` at an index of a slice. `N` is written out, as in `Vec<float32, 8>`.
  A comparison (`eq ne lt le gt ge`) gives a `Mask`, which chooses with `select`, answers `any`, `all`, `none`,
  `count` and `first`, and combines with `& | ^`. `loadPartial` and `storePartial` take the rest of a slice that is
  shorter than the vector.
