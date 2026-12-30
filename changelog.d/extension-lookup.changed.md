- **A check and a build of a large program take about half the time:** the compiler finds the
  `extend` blocks of a type directly instead of going through all blocks of the program for each
  question. Every type brings blocks of its own, so the time grew with the square of their number;
  it now grows with the program.
