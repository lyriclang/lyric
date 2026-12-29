- **`std.math.fma(a, b, c)`** gives `a * b + c` rounded once, for `float` and `float32`, with the
  same bits on every target. Where the processor has no fused multiply-add it is computed in
  software, which is many times slower than `a * b + c`.
