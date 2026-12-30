- `std.syntax` has forms for `const` (`Stmt.Const`, `Decl.Const`, the `consts` of an enum, interface or
  extend declaration) and for inline-array lengths written as a name (`Type.ArrayOf`), so macros can
  read, build and give back code that uses them.
