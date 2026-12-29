- **What is evaluated first is the value it was then** (08 §5 rule 1): a struct, an enum, an optional
  of one and an inline array were handed on as their place. Where the rest of the expression wrote
  that place, the program computed with the new value, without a word: `box.v + box.change()`, an
  argument, a part of a literal, one side of `==`, a `return` with a `defer` behind it. Such a value
  is now copied where something evaluated after it can write it.
- **A receiver is evaluated before the arguments** also for a default method of an interface called
  on a class and for a call through a constraint; both evaluated the arguments first.
