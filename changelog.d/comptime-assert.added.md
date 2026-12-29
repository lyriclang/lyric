- **`comptime assert(condition, "text")`:** a condition asked while compiling, in a function, in a struct, class or
  enum, and at module level. Where it names a type or value parameter it is asked for each instance, and a `false` one
  (`LYR-CT0008`) shows the text, the values, the place that asks for the instance and the instances in between.
  `comptime assert(…)` was a call of the function `assert` at compile time before; it now means this, and needs both
  arguments, the text written as a string literal.
