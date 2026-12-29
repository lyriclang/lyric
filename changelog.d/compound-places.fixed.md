- **`+=` and the other compound forms work on a field and an element for your own types:** `this.pos += v`, `xs[i] += v`
  were refused with `LYR-SEM0003` where the type has the operator through `std.core`, and only a variable
  took them. What leads to the place is evaluated once.
