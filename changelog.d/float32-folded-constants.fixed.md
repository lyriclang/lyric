- A `float32` constant written as arithmetic on literals had a silently wrong value where rounding at
  each step differs from rounding once: `16777216.0 + 1.0 + 1.0` was `16777218.0`, and the same sum
  computed at run time is `16777216.0`. It is rounded at each step now. A value such as `1.0 / 60.0`
  also no longer ends a build in `LYR-ICE0001` when the IR is verified. **Results can change:**
  `let k: float32 = 0.94 * 0.45;` was `0.42300000786781311` and is `0.42299997806549072`, what the same product gives
  at run time, so a picture, a checksum or an expected value kept from 5.1 may differ.
