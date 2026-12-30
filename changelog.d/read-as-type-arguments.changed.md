- **`f(a < b[0], c > (d))` is a call with type arguments**, as `f(a < b, c > (d))` already was,
  since `read<int[4]>()` parses: a program that compared an element there no longer builds. Put the
  comparison in parentheses, `f((a < b[0]), c > (d))`; the message says so and offers the edit.
  The parentheses work now: a `)` or `]` that opened before the `<` ends the type arguments
  (spec 02 §7), where `f((a < b), c > (d))` was refused as well.
