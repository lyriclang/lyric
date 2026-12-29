- **A scalar or a literal on the left of an operator** asks the scalar's conformance: with
  `extend float32 :: Add<W>`, `s + w` is `s.add(w)`, and so is `2.0 + w` for the literal. A literal takes the one scalar
  that has a fitting conformance; where two have one, it needs a type (`LYR-SEM0083`).
