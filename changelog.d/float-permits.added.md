- **`@Float` says how a function's float arithmetic may be computed:** `.reassociate`, `.fuse` and
  `.reciprocal` permit the operations written in the function to be regrouped, fused and divided by
  the reciprocal; `.exact` takes a function out of the profile's `fastMath`. A permission ends at
  the function: what it calls computes as that permits, so a fast reduction of your own carries
  `@Float` on your function, not on the call into `std`. New: the warning
  `fuse-without-reassociate` (`LYR-SEM0247`).
