- **`==` on a nested optional**: `??int == ??int` was refused with "'?int' carries no
  'Equatable'", as was `==` on an optional tuple or array. An optional compares wherever its value
  does.
- **`??T` as a type argument**: `take<??int>(x)`, `List<??int>.new()` and a lambda returning
  `??int` did not parse. An inline array's length in a call's type arguments, `read<int[4]>()`,
  did not either.
