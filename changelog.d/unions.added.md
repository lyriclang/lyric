- `union Name { a: int64, b: float64 }` declares fields that share one storage, laid out as C's union. A value is
  written with one field, `{u:?}` shows its name alone, writing a field is safe and reading one is done in an `unsafe` block. `union` is a word only
  at the start of a declaration and stays a name everywhere else.
