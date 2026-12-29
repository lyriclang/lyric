- **Operators of a generic type** bind the block's type parameters: with `extend<T> W<T> :: Add<T>`, adding to a
  `W<float32>` gives a `W<float32>`, not a `W<T>`.
- **`Add<W<T>>` beside `Add<T>`** on one generic type are two conformances, no longer a duplicate (`LYR-SEM0133`):
  `T` can never be `W<T>`. Arguments that can become one type, `Add<T>` and `Add<int>`, are still refused.
- **Two conformances of one operator in a struct's own list** are chosen by the right operand; the first method was
  taken whatever the operand.
- **Operators on a type parameter** call the method of the bound's operand, also where a program adds an `add` of its
  own to a scalar (before: an internal compiler error), and `Add<float, Out = V>` as a bound no longer crashes the
  compiler.
