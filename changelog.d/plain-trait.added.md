- **`Plain`**, a trait without members for a type that refers to nothing the collector manages:
  `struct P :: [Plain]`, checked where it is declared (`LYR-SEM0248`), given to a type of another package by
  `extend`, and a bound, `T :: [Plain]`, under which a generic body reads and writes `T` through `*T` and `Ptr<T>`.
  `Vec`, `Mask` and `CStr` have it. A program's own type of the name comes first.
