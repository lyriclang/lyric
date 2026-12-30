- **A literal behind `comptime` or at the end of a value block takes the expected type**:
  `let x: float32 = comptime { 1.0 };`, `comptime 1` as an `int8`, and the branches of
  `if (c) { 1.0 } else { 0.5 }` under a written `float32` were refused as `float` or `int`.
