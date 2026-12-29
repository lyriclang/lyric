- **Loops over a slice parameter are faster on Windows:** an optimized build copies a slice parameter that a loop reads
  into a local at the function's start, so the slice's pointer and length are no longer loaded again at every pass. A
  loop writing into one slice from another took a fifth less time.
