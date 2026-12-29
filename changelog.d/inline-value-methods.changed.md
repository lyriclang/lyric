- **A method of a value is inlined also where one of its arguments was inlined first,** as in `a.plus(twice(1))` or
  `sum + x * y` over a struct's operators: such a call stayed a call before.
