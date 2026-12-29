- In edition 5.4 a view a function is handed is borrowed unless its parameter says `keep`: keeping it in a class
  field, an array element, a module variable or a `keep` parameter is an error. A struct,
  tuple, enum, optional or closure is as borrowed as what it holds, and `keep this` asks for a receiver that may be
  kept. A value of a
  type parameter may be a view, and a lambda's parameters are borrowed like a function's.
