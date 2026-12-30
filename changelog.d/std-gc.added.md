- **`std.gc`:** `gc.stats()` gives the collector's numbers since the start of the program (collections, pauses, heap),
  `gc.collect()` collects on demand, and `gc.setHeapLimit(bytes)` limits the collector's heap; past it a program ends
  with `LYR-RT0005`.
