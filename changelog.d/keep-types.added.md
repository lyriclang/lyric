- `keep T` and `keep I.Item` are held at the call: a borrowed source whose elements can hold a view does not go
  into `toList`, `toMap`, `toSet` or `List.from`.
