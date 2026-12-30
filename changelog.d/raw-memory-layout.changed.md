- **Raw memory holds every value that refers to nothing the collector manages:** a struct without `@Layout(C)`,
  an enum with a payload, a tuple or an optional of those can be read, written, indexed and allocated through
  `*T`, `*mut T` and `Ptr<T>`. A reference anywhere in it is still refused, and the message names the field.
- **A pointer that crosses into C and points at what C does not hold is warned of** (`LYR-SEM0214`,
  `deprecated-edition`): a `Ptr<S>`, `*S` or `*mut S` of a struct without `@Layout(C)` as a parameter, a result or a
  field of C's. It builds as before; an edition after 5 refuses it. `@Layout(C)` on the struct, or `*void` and
  `cast<void>()`, is the way out.
