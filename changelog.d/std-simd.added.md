- **`std.simd`:** `Vec<T, N>` is a vector of `N` numbers of one integer or floating-point type with `+ - * /` on each of its
  numbers, `-` on a vector of signed numbers, a number on either side of an operator, `min`, `max`, `abs`, `sqrt`, `fma`, `sum`, `product`, `smallest`,
  `largest`, and `load` and `store` at an index of a slice. `N` is written in the type, as in `Vec<float32, 8>`, and is a power of two from 1 to 64; another count is refused.
  A comparison (`eq ne lt le gt ge`) gives a `Mask`, which chooses with `select`, answers `any`, `all`, `none`,
  `count` and `first`, and combines with `& | ^ ~`. `loadPartial` and `storePartial` take the rest of a slice that is
  shorter than the vector.
  Vectors of integers also have `%`, `& | ^ ~`, `<< >>` by one count or by a vector of counts, and `and`, `or`, `xor`
  over their elements; their arithmetic panics and wraps as that of the numbers does.
