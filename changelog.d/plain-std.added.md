- The value types of std that hold nothing managed are `Plain`: `Duration`, `Instant`, `Date`, `Time`, the address
  types of `std.net`, the events and styles of `std.term` that carry no text, the ranges of a `Plain` type, and the
  like.
- `Plain` is now a name of the prelude: a program that has a type of its own called so keeps building, its own name
  comes first, and the declaration gets the warning `prelude-shadowing`.
