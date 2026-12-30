- **Raw memory holds every value that refers to nothing the collector manages:** a struct without `@Layout(C)`,
  an enum with a payload, a tuple or an optional of those can be read, written, indexed and allocated through
  `*T`, `*mut T` and `Ptr<T>`. A reference anywhere in it is still refused, and the message names the field.
- **A pointer crosses into C only where C may read what it points at:** a `*mut S` of a struct without
  `@Layout(C)` is refused as a parameter, a result or a field of C's (`LYR-SEM0099`), where it was taken before.
