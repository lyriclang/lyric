- A `!` on a value that is never `null` — a name a test proved present, or a type that is not
  optional — is a warning (`LYR-SEM0240`, `useless-unwrap`) with a fix that removes it, where it was
  an error. The expression is the value. `??` and `??=` there stay errors, and so does `!` on a bare
  type parameter.
