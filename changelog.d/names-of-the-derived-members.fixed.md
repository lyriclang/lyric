- **A name of the module no longer reaches into what the compiler writes:** a module with a function
  `same`, `hashIdentityInto`, `debugArray`, `debugOptional` or `debugSlice`, or a class `StringBuilder`, had it
  called in place of `std.core`'s: `a == a` of an `Identity` class could be `false`, and a derived `debug()`
  rendered the module's text. A `let`, an import or a type of such a name, `Hasher` and `Debug` among them,
  took a type its `Debug` without a word or failed in synthesized code. These names mean `std.core`'s now.
