- **A missing member behind `?.` is said once:** `seed?.debug()` on a type without `debug` also reported
  `'?<error>' is not callable` (`LYR-SEM0013`). Only the missing member (`LYR-SEM0012`) is reported now.
