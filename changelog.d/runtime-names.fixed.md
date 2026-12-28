- **A module or a package may be called like a part of the runtime:** `fn main` in `run.lyr` did
  not build, and neither did `cmp` in `str.lyr`, `set_transfer` in `coro.lyr` or `task` in the main
  module of a package `run` — in C they were `lyr_run_main`, `lyr_str_cmp`, …, names the runtime
  has. A Lyric function is `lyr__…` in C now, a prefix no name of the runtime's has. A panic's
  trace names it as before.
- **A dot and an underscore stay two in C:** `c` in a module `a_b` and `b_c` in a module `a` were
  one C function, and two types of such names stopped the compiler with an internal error.
