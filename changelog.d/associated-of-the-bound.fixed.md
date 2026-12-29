- **`T.Out` is the answer of the conformance the bound names,** not of the block written first: with `Mul<Meters>` and
  `Mul<float>` blocks, `fn twice<T :: Mul<float>>(a: T): T.Out` failed to compile in one order of the two. A function
  with two bounds of one interface, `T :: Mul<float> & Mul<T>`, calls each block, and `T.Out` there is now ambiguous
  (`LYR-SEM0128`) unless both bounds fix it alike.
