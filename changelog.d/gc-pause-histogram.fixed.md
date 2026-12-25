- **The collector's pause statistics no longer grow with the program:** every pause was kept, 8 bytes
  each, for as long as the process ran — about 7 MB a day at 10 collections a second. The pauses are
  counted in a histogram of a fixed size now. The 50th and the 99th percentile that `lyr_gc_stats()`
  gives are within 1.6 % of the pause at their rank; the counts, the total and the maximum stay exact.
