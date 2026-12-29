- From edition 5.4 a view that only reads no longer passes for one that writes through a type that
  carries it: a function type, an interface method, or another type's arguments (LYR-SEM0247).
  `Slice<mut T>` can be written among an expression's type arguments, `List<Slice<mut int>>.new()`.
