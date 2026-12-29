- **A module `let` whose value is known is that value where it is read:** `let limit = 10;` and `let twice = limit * 2 + 1;`
  no longer make a variable in the generated C that is set at the start and loaded at every use; the read is the number.
  This holds for a literal and for `+ - * / %` on integers made of literals and of other such bindings, as long as
  the arithmetic fits its type and does not divide by zero (that one still runs, and fails, at the start). The
  program is smaller and its loops read no memory for the bound. **One result changes:** a function that runs while the
  module's bindings are being set, and reads such a `let` before the `let`'s own turn — `let seen = read();` above
  `let limit = 10;` — got `0` and now gets the value.
