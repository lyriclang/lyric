- **A coroutine is a value of the interfaces its blocks give:** with `extend<Y, R> Coroutine<Y, R> :: I`, `c.member()`
  worked, and `let n: I = c;` or passing `c` to a parameter of type `I` was refused with `LYR-SEM0001`.
