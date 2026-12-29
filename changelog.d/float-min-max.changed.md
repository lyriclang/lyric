- **`min` and `max` of floats no longer depend on the order of the arguments:** `std.math.min` and
  `max` over `float` and `float32`, and the iterators' `min()` and `max()`, give NaN when either
  value is NaN, and order `-0.0` below `0.0`. Before, `min(1.0, float.nan)` was `1.0` while
  `min(float.nan, 1.0)` was NaN. A NaN they give is `float.nan`, without the sign or payload of an
  argument. Other `Ordered` types compare as before. A build with `fastMath` does not promise the
  two rules.
  Code that relied on `min` or `max` to swallow a NaN tests for it itself, with `isNan`:
  `if (x.isNan()) 0.0 else max(0.0, x)`.
