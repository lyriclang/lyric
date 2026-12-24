# Changelog

This file starts at v1.0.0. Before it there was no compatibility promise to describe — neither for
the language nor for the `.lyrbc` format — and a changelog written under those conditions records
churn rather than change. The pre-1.0 releases carry their notes in their annotated tags.

Versions follow `vMAJOR.MINOR.PATCH`, as described in [README](README.md#versioning). Each entry
lists what changed **for someone using the toolchain**: the language, the standard library, the
bytecode format, the command line and the embedding API. Compiler internals are in `git log`.

What is not released yet is in [`changelog.d/`](changelog.d/), one file per change.

---

## Unreleased

### Changed

- **A counted loop that calls nothing polls once per block, not at every pass** (release profile): `for (i in a..b)` over an `int` whose body
  only does arithmetic and reads and writes scalars, with no call, no allocation, no closure and no other loop inside, runs in blocks of 1024 passes with one check for a stop
  between them, and the length of an array it indexes is read once before the loop. The C compiler could not keep such a loop in registers or vectorize it while every pass
  might call into the collector: `out[i] = a[i] + b[i] * 0.5` over 4096 floats runs in about a fifth of the time, a short loop inside a long one a little faster, and no benchmark
  slower. Every index check stays, a wrong index panics at the same place, and a stop still waits at most 1024 passes of a loop that calls nothing. `..=`, a counter that is not an
  `int`, a loop that calls, allocates or holds another loop, and the debug profile keep the check at every pass.
- **The generated C names a source line only where the line changes:** the `#line` directive stood before every statement,
  and now the statements of one source line share one line of C, and a line that follows its predecessor needs none.
  The debugger, the profiler and the panic trace show the same lines as before; the C is about a fifth smaller and
  the C compiler reads less of it.
- **A function no other unit names is `static` in the generated C:** the C compiler may drop what it inlined, and the
  binary carries fewer symbols. What the entry, the initializer, an interface table, an export or another C unit
  reaches by name keeps its external linkage. A debugger and a panic's trace name the functions as before.
- **A counted loop checks less:** `for (i in 0..xs.length()) { … xs[i] … }` reads and writes `xs[i]` without the index
  check — `i` cannot leave `xs` — when `xs` is a parameter, a `let`, or a `var` the body neither assigns nor hands out
  as a place, and so does `for (x in xs)`; the step of every `for (i in a..b)` no longer checks for overflow, where
  `i + 1` cannot exceed the last value. Any other bound, a start that is not a literal, `..=`, another array than the
  one measured, or an `xs` the loop replaces keeps every check it had; a wrong index still panics.
- **A module `let` whose value is known is that value where it is read:** `let limit = 10;` and `let twice = limit * 2 + 1;`
  no longer make a variable in the generated C that is set at the start and loaded at every use; the read is the number.
  This holds for a literal and for `+ - * / %` on integers made of literals and of other such bindings, as long as
  the arithmetic fits its type and does not divide by zero (that one still runs, and fails, at the start). Nothing
  you can write tells the difference; the program is smaller and its loops read no memory for the bound.
- **`lyric fmt` keeps a short block on its line** (a change of form): a block of an `if` or `else`, a loop, a
  `match` arm, a `let … else`, a `try` or a `catch` that holds exactly one `return`, `break`, `continue` or `throw`
  stays on one line — `if (x == null) { return; }` — when it was written on one line and fits the width. It was
  always put on three lines. A block written on several lines stays so: the formatter never joins lines, so no
  file that is formatted today changes (no file of the standard library or the examples does). A comment in the
  block, a second statement, or a line that is too wide still give the block on several lines; the body of a
  function or a lambda is always written on several lines. A one-line block in your own code that you want on
  three lines: write it on three. The rule is in the specification, `14-cli.md` §8.
- **A mistyped verb, option or toolchain action is answered with the nearest that exists:** `lyric bild` says
  `unknown verb 'bild'; did you mean 'build'?`, `lyric build --no-lt` `did you mean '--no-lto'?`, and
  `lyric toolchain remov` `did you mean 'remove'?`. Where nothing is near, the message stays as it was.
- **A bare `lyric` says a few lines, not sixty:** the version, the eight verbs a day's work starts with, and where the rest
  is. `lyric help` and `lyric --help` still print every verb and option.

### Fixed

- **Optimized builds no longer assume that memory is read through the type it was written with:** every C unit of
  every profile and target — the program's, the runtime's, a package's own C — is now compiled with
  `-fno-strict-aliasing`. `Ptr.cast` reads and writes the same memory as another type, and so does a byte buffer
  read as words; the generated C holds that, but with C's type-based alias analysis the optimizer (`-O1` and up,
  so `release`) may reorder or drop such an access. A program that wrote four bytes as two `uint16` and read them
  as one `uint32` printed `0` in `release` where `debug` printed the value. The flag costs nothing that could be
  measured on the benchmarks (every program within 6 % of the old time in both directions, the noise of the runs).
- **`lyric dap` says when lldb-dap ends instead of leaving the editor waiting (lyric#838):** an lldb-dap
  that ended after its first moments — on Windows, LLVM's, when it is asked to import the script of the
  toolchain and dies — left the editor waiting 180 s for an answer. Each request still open is now
  answered with why (the exit of lldb-dap) and the session is ended.
- **Two builds in one process no longer share their status and C-build state** (lyric#801, lyric#876): the status lines' writer, times and counters, and `-v`, `-j` and `--no-cache`, belong to the build's own flow of execution instead of static fields. The summary of a build could throw `Collection was modified` (an internal error in the tests) while a worker ended a step; it reads the times under the lock now. A C-unit compile of another test (`u0.c`) said its `Compiled` line into the verbose build of `DriverTests`, and one build's `--no-cache` made a concurrent build compile everything again.
- **`lyric dap` on Windows shows the source where the program stops, and a string as its text:** a PDB names a file of the package as `C:\app\src\main.lyr`, a file that is nowhere; the adapter now writes the package's place into the frames, breakpoints and breakpoint events it passes on, so the editor opens the file. A string showed `""` because a PDB has no `bytes` member of `LyrStr` and no `data` member of `LyrArr` (DWARF has); the display script now reads the text and the elements behind `len`. Linux and macOS are unchanged.

- **A missing member names the module that adds it, also where nothing loads that module:** `xs.asPtr()` without `import std.ffi;`
  said only that `int[]` has no member `asPtr`, and so did a method an `extend` block of the package adds in a file nothing
  imports. `LYR-SEM0012` now looks in the files of the standard library and of the package for a public method of that
  name in a block on the same type, names the module and offers `import std.ffi;`. The files are read only where the
  report is about to be written; a member no module adds keeps the old message.
- **One wrong struct pattern is one error:** `.A { x: _ }` — a `:` where a field of a pattern takes its pattern with `=` —
  gave fourteen errors, the parser's recovery. It now reads the `:` as the `=` it stands for and says so once
  (`LYR-PAR0037`, with the edit), as it does in a struct initializer.
- **`==` on a generic type names the argument that stops it:** `Handle<Tex> != Handle<Tex>` with `struct Handle<T> :: [Equatable]`
  and a `Tex` that is not `Equatable` said that equality comes from `Equatable` and asked for what `Handle` already had.
  `LYR-SEM0059` now says that its equality needs `Tex` to be `Equatable`, with the help `declare 'Tex' with ':: [Equatable]'`.
  A type with no conformance at all keeps the old text.
- **A module-level binding takes its literal from its annotation:** `let xs: float32[] = [0.5];` at the top of a module
  was `LYR-SEM0001` (`cannot assign 'float[]' to 'float32[]'`) while the same line in a function checked. Module-level
  `let` and `var` now type their initializer against the annotation, as a local binding does (`uint8[]`, a nested
  `int16[][]`, a tuple of sized numbers).

- **`lyric expand` refuses `-j` and `--no-cache`**, as `check` does: it makes no C, so they did nothing, and its help no longer lists them.

- **`lyric toolchain remove` of a version that still runs:** on Windows the command ended in an internal error
  (`LYR-ICE0001`) and left the directory half deleted when a process of that version ran — a language server an editor
  had started before `lyric toolchain update`, for one. It now asks first, before anything is touched, which process holds
  a file of the version, and refuses naming it (`lyric 5.1.0 is in use by lyric (pid 4711)`, `LYR-CLI0025`, exit 2).
  `--force` renames the directory and removes the version; what the process still holds is deleted by the next
  `lyric toolchain` command. Linux and macOS delete a running file without complaint and behave as before.
- **A status line no longer lands inside an error line:** a report is written in pieces — its code, then its message — and
  the build's status lines (`Linking app …`) come from another thread, so one could split the other
  (`error[LYR-PKG0002]     Linking app (…)` and the message after it). The driver now passes the standard error on
  line by line: each thread's pieces wait for their newline. A line drawn over with `\r` (the progress of a fetch) still
  appears as it is drawn.

- **The editor's rename follows two more written forms (lyric#787):** the name of an associated type
  in a named type argument (`Seq<Item = int>`), in a dotted path (`S.Item`) and in the binding of a
  conforming type (`type Item = int;`) goes with the rename of `Item`, from any of those places; and a
  documentation link to a method of an `extend` block (`[Box.grow]`) follows the rename of the method.
  A macro is no longer renamed — its calls (`retry!(…)`, `@Logged`) are written before the program is
  expanded, and the rename used to leave every one of them; the editor says so.
- **Extract function says why when the selection holds a macro call** (`retry!(2) { … };`) instead of
  "not whole statements".

### Added

- **`lyric toolchain install lldb` (Windows):** installs the lldb this toolchain debugs with — eight files of the llvm-mingw release, with the Python library its scripts run on (that library is about 32 MB; the installed folder as a whole about 180 MB), named in `tooling/lldb-pin` (182 MB, size and SHA-256 pinned; `LYRIC_LLDB_MIRROR` names another server), unchanged, with the licence texts of LLVM, Python and winpthreads — into `lldb/<version>/` under the Lyric home, shared by every toolchain that pins that version and never fetched twice. `lyric toolchain list` shows it, `lyric toolchain remove lldb <version>` removes it (the one this toolchain pins only with `--force`). Nothing is fetched except by this command; on Linux and macOS it says the system's lldb is used. `lyric dap` takes it before any lldb-dap on the PATH (`LYRIC_LLDB_DAP` before both); where none is installed the editor gets the error with a fixed id (4101) and the command to run, never a download, and `lyric doctor` says so as a note.
- **`std.compress` is checked against a second implementation:** a test builds a megabyte of image-like data (filter bytes, residuals of every rarity, long repetitions; a fixed generator, no one's files), compresses it at levels 0 to 9 and lets .NET's `System.IO.Compression` read every stream, and has `std.compress` read what .NET writes at all its levels. No defect showed (findings 19 and 41 do not reproduce on this data); the test stays as a safeguard — with `limitLengths` broken on purpose it goes red.

- **Quick fixes for syntax the parser names in words** (lyric#791): a statement written for the body of `if`,
  `else`, `while`, `do` or `for` (`LYR-PAR0017`) is offered in braces; `1.` and `.5` (`LYR-LEX0016`) get their `0`;
  `throws A, B` and `catch (e: A, B)` (`LYR-PAR0049`) get the list `[A, B]` / `in [A, B]`; `inline static`
  (`LYR-PAR0032`) is written `static inline`. All are safe, so `lyric fix` and `source.fixAll` apply them. The
  braces are offered only where reading the statement said nothing more.
- **Quick fixes for two lints** (lyric#791): `while (true)` (`LYR-SEM0219`) is offered as `loop` — safe, so `lyric fix`
  and `source.fixAll` apply it; a condition that assigns (`LYR-SEM0202`) is offered both ways out, `==` and the
  double parentheses that say the assignment is meant, each for a reader to choose.
- **Quick fixes for conversions and receivers the checker names in words** (lyric#791): where the message names the
  repair, the editor offers it, for a reader to confirm — `.toString()` for a `StringView` where a `string` stands,
  `.toArray()` for a view or an inline array where an array stands (and before a member only a view has, `LYR-SEM0115`),
  `as T` between numbers, `...` behind an array handed on as the rest, `this.` before a field or method named without
  its receiver (`LYR-SEM0055`, only where there is a `this`). `&` before the parameter of a lambda that is handed a
  place (`LYR-SEM0157`) is safe and applied by `lyric fix`. An expression that is no name, member, call or literal
  is put in parentheses first, so the suffix binds to all of it.
- **`--timings` on `check`, `build` and `test`:** after everything the command says, the time of each phase of the
  front end once — `read`, `parse`, `load` (the imported modules' files read and parsed), `resolve`, `macros`, `check`,
  `comptime`, `lower`, `verify` — and for a build `emit`, `cc` and `link`; the number of modules the checker walked
  (today every module of the program, the standard library's cached ones excepted); and the twenty slowest modules
  with their parse and check times. With `--json` the same is one `timings` event before the summary, with all
  modules, in milliseconds. A phase that did not run is not listed; without the switch nothing changes in what a
  command prints. The language server writes the number of modules checked and the three slowest into its log line
  for each analysis. `bench/incremental/measure.py --timings` tabulates the phases.
- **`--release`:** shorthand for `--profile release`, on every verb that takes a profile (`build`, `run`, `check`, `test`,
  `bench`, `env`, …). Together with `--profile` it is refused. It was `LYR-CLI0003` before.
- **The build's first line names the C compiler and why the toolchain was chosen:** `Toolchain 5.1.1 (x86_64-windows-gnu),
  zig 0.16.0 (installed zig)` — the origin of the compiler is `--cc`, `LYRIC_CC`, `installed zig` or `PATH` —, and where a
  setting handed the command to another toolchain, `, chosen by --toolchain 5.1.0` (or `lyric.toml`, `LYRIC_TOOLCHAIN`,
  `.lyric-toolchain`). Under `-v` the header is a line each: `Toolchain`, `Compiler` (with its path), `Target` (`host` or
  `cross`) and `Profile`. `lyric check` has no C compiler to name.

- **`-j <n>` and `--no-cache` for the verbs that build** (`build`, `run`, `test`, `bench`): `-j 4` (also `-j4`, `--jobs=4`)
  compiles at most four C units at once — one per processor before —, and `--no-cache` compiles the program's C units
  again instead of taking them from the cache, which is how a cold build is measured. The runtime, which nothing in the
  program changes, stays cached. A `-j` of 0 or no number is refused.

- **`lyric doctor`:** looks at what a build needs and says what is wrong — the C compiler found, of the zig version this
  toolchain is tested with, and able to compile a C unit; the home and cache directories writable; the default toolchain
  installed and its `bin` on the PATH; a process of another installed toolchain (a language server an editor started before an update, or the
  compiler of a package that asks for another version) is a `note`, not a problem, and does not change the exit code
  — one line each, `ok`, `note` or `problem` with a `= help:` line, and exit 1 where anything is wrong.
  `lyric check` no longer lists `-j` and `--no-cache`, which it never used, and refuses them.

### Added

- **Rename of an interface method renames its implementations (lyric#846):** from the method in the interface or
  from any implementation, in the type's own declaration or in an `extend` block, the editor renames the whole
  group — the interface method, every implementation, the default bodies' calls and the calls through the
  interface, through a generic bound and through the concrete types. Where a member of the group stands in a package
  that cannot be edited (a library interface such as `Display`), the rename is refused with that reason and nothing
  changes, and so is a rename of a method that an `extend` block for any type (`extend<T :: Display> T :: Shout`) implements, since the rename cannot tell which types that covers. Methods of an `extend` block can be renamed on their own now, too.

- **Extract function in the editor (lyric#792):** select whole statements of a block, or one expression, and the editor
  moves them into a new function `extracted` (`refactor.extract.function`) and writes the call. Names the code reads become
  parameters, a `var` that is written or a `&` parameter is passed as a place, the one name (or several, as a tuple) that is used after
  the selection is returned. Code that uses `this`, a field or a type parameter of its type becomes a method of that type, `mut` where the method
  it came from is; a `throw` or a `try` gives the new function the `throws` of the one around it and the call a `try`. Where moving would change
  what the program means — a `return`, a `break` whose loop is not in the selection, a `defer`, a name a test narrowed, a variable a function value
  changes — the action is offered disabled, with the reason. A selection inside an `unsafe` block is refused for the same reason: the new function would have no such block.

### Fixed

- **The editor's rename reaches three more places (lyric#787):** the name in an aliased import leaf
  (`f` of `import m { f as g }`) now starts a rename of the function instead of answering "nothing to
  rename here"; the links of documentation comments (`[helper]`) follow the rename; and the labels of named
  arguments (`connect(host: "h")`) follow the rename of the parameter, which used to leave every such call
  broken.

---

## v5.1.1 — 2026-12-18

A patch for 5.1.0: on macOS a program gives memory back again that a number on the stack could keep, a type alias
works in a pattern, and a bound an instance breaks is refused wherever the instance is written, where it used to
end in an internal error.

### Fixed

- **A type alias works in a pattern:** `C.Red`, `O.Some(x)`, `S.Rect { w, h }` and `Q { x }` over `type C = Color;` and its
  like were refused with `LYR-SEM0029` (the same names in expressions and types always worked). An alias is the type it
  names in a pattern too — an alias of an alias, a generic alias (`type OI = Opt<int>;`, or `type PO<T> = Opt<T>;`, whose
  parameter the matched type fixes) and an alias from another module, also written `m.C.Red`. An alias of another enum or
  struct, or of another instance (`type OS = Opt<string>;` over an `Opt<int>`), is still refused, and the message names the
  alias written. In the editor the alias in a pattern hovers, jumps and renames as the alias: renaming the enum leaves
  `C.Red` alone, renaming `C` rewrites it.
- **A bound a written instance breaks is refused in a field, a variant's payload and an alias without parameters:**
  `struct H { f: S<X> }` with `struct S<T :: Ordered>` and an `X` that is not `Ordered` was accepted — also inside arrays,
  optionals, tuples and function types, and for `struct W<U> { a: S<U> }` with an unbounded `U` — and ended as
  `LYR-ICE0001` once a method that needs the bound was reached. Each is `LYR-SEM0028` now, once at the place it is written,
  and for an alias without parameters at its declaration instead of at each use. An alias with parameters
  is checked at the use through function types, inline arrays and coroutines as well. **A program that was accepted before can
  now be refused:** give the type parameter the bound (`U :: Ordered`) or write an instance that meets it.
- **An `extend` block whose target writes an argument that breaks the type's bound is refused:** `extend S<X> { … }` and
  `extend S<X> :: [I] { … }` with an `X` that is not `Ordered` were accepted, and the first use of a method that needs the
  bound failed later. It is `LYR-SEM0028` now, once at the argument, with no further errors from the block's body.
  A block that names its own parameters (`extend<T :: Ordered> S<T>`) is unchanged, and so is an argument that meets the
  bound through another `extend`, in the same file or another module. **A program that was accepted before can now be
  refused:** drop the block, or give `X` the conformance.
- **A program on macOS gives dead objects back that a number kept alive:** the collector of 5.1.0 reads a
  stack at every byte, and on macOS the heap began at an address that two small numbers side by side can
  spell. Such a pair kept the heap's first object alive, with all it refers to, for as long as the numbers
  stood there. The heap now asks for an address no count or size is likely to give. No result was wrong and
  no live object was lost; the program held memory longer than it had to.

---

## v5.1.0 — 2026-12-17

The editor release, and the first minor of Lyric 5: completion and signature help answer in tens to hundreds of
milliseconds in large packages — in one of 261 modules a completion went from 8.6 s to 44 ms, in its largest file from
4.2 s to 0.34 s —, with extract and inline variable, more quick fixes, completion ranked by type and a rename that
follows every use. The release profile builds packages with very large modules again and no longer loses live objects to
the collector: whoever ships a program built with `--profile release` should update and rebuild it. No rule of the
language changes.

### Added

- **Quick fixes for repairs the compiler already named in words:** each is offered in the editor and needs a reader, so
  `lyric fix` and "fix all" leave it alone. An assignment to a `let` offers `var` at its declaration; to a field not
  declared `var`, the word before the field (where the root may be written); to `this` in a method that is not `mut`, `mut`
  before its `fn` (not where an interface may fix the signature). An unused local is offered `_`, an unused parameter its
  `_`-prefixed name — the spellings that silence each lint. An unmarked call that throws is offered `try` (where the
  function's own `throws` covers it) and, where the call is the whole expression, `try?`. A struct or variant initializer
  that leaves fields out is offered them written with `panic("not written yet")`.
- **A member a block adds in a module the file does not import gets the import written:** `import M;` goes after `module;`
  or the leading `//!` lines, and `lyric fix` applies it, since the program did not compile without it.
- **Auto-import knows the standard library:** a name that only a library module exports, `fileName` of `std.path`, is offered
  as an import in the quick fix and in completion, and so is the public surface of a dependency's module the package already
  reaches.
- **Completion puts the names that fit the position first:** where the position expects a type — an argument, the right
  side of a typed `let` or an assignment, a `return`, a field of a literal, an array element, a comparison, a condition,
  a parameter's default — values of exactly that type come first, then values accepted for it (`T` for `?T`, a conforming
  type for an interface, an integer that widens), then names whose call gives one, then the rest in the order they had.
  Members after a `.` are ranked the same way. Nothing is hidden, and the editor preselects the one local or parameter
  that fits exactly when there is only one.
- **Extract variable and inline variable in the editor:** select one expression and "Extract variable" writes
  `let name = …;` before its statement and uses the name in its place; a second action replaces the same expression
  everywhere it occurs after that point, when that cannot change the result. With the cursor on a local `let` or one of
  its uses, "Inline variable" puts its value in every use and removes the declaration, with parentheses where the
  precedence needs them. Both say why they do not apply, as a disabled action, wherever evaluation order or count would
  change: the right side of `&&`, `||` and `??`, an `if` or `match` branch, a loop, a function value, `defer`, an
  expression that acts and one that follows it, a variable that is written in between. Neither is part of "fix all".

### Fixed

- **A rename asked in the instant after an edit with a syntax error is answered:** the request could wait
  for an analysis that had already reported, and never get its answer. A pull for diagnostics is about the text that was open
  when it arrived, so an edit that follows it gets the retrigger answer however late the server begins on it.
- **`source.organizeImports` leaves a file's header comment where it is:** a comment from the first line of the file down to
  the first import belongs to the file, and was sorted with that import; it also kept the import from merging with another of
  its module.
- **"Implement missing methods" writes the interface's own signature:** function types, place parameters, constraints and
  `throws` lists come out as the interface wrote them, with the conformance's type arguments filled in. A method of the same
  name and another number of parameters no longer counts as the required one, and a comma or semicolon inside a trailing
  comment is no longer taken for the separator the last member needs (also for the arms "add missing match arms" writes).
- **Unused-code findings fade in the editor:** `LYR-SEM0103`, `0139`, `0180`, `0198`, `0199`, `0200`, `0201` and `0218` carry
  the "unnecessary" tag like the other unused-code findings, and a finding's primary label is sent as related information.
- **The language server advertises `textDocument/semanticTokens/full/delta`,** which it already answered.
- **Rename covers the fields of struct variants and of patterns:** a field of `Rect { w: int }` renames with its
  initializers, its shorthands and the patterns that read it; a field a pattern names, `Point { x }` or `Point { x = 0 }`,
  is renamed there too (`Point { width = x }` keeps the local's name) instead of refusing. The cursor on `w` in
  `Rect { w = a }` renames the field.
- **Rename follows `.Red`, `Color.Red(x)`, `p with { x = 3 }` and the enum's qualifier in patterns,** which used to stop it
  with "no recorded name position" or left `Color.Red` behind, and renames the locals a pattern binds (`let (a, b)`,
  `.Some(v)`, `if (let v = …)`, `Point { x }`, every alternative of an or-pattern).
- **Renaming a struct works when an importer writes a literal through an alias** (`import m { P as Q }; Q { x = 1 }`), and
  renaming the alias, from the clause or from the literal, follows the literals, also for an import inside a block and only
  within that block.
- **Renaming an enum rewrites the enum in `Shape.Rect { … }` too,** also behind a module (`shapes.Shape.Rect`) and in
  unit and tuple variants; a qualifier written through an alias stays and follows the alias. Each name of such an initializer
  or pattern answers for itself: the cursor on `Shape` renames, hovers, jumps to and lists the enum, on `Rect` the variant.
- **A rename that would collide is refused with the declaration it collides with:** a field, variant or function given the
  name of a sibling, a name an importing file already has, and a local given a name that is bound in its block or would
  hide a parameter, a function or a pattern binding used after it (or that a local would capture at a use).
- **`let Q { x } = v` over a struct imported `as Q` no longer asks for an `else`.**
- **Renaming a method that stands in a conformance is refused with the reason:** the interface's method and each
  implementation are separate declarations, and renaming one alone broke every conformance.
- **Completion at the start of a statement offers the scope in a function that returns a struct,** not only that struct's
  fields; the brace after `): Point`, `struct`, `extend` and the like is a body, not a literal. After `p with {` the fields of
  `p` not yet written are offered.
- **An optimized program no longer loses an object whose reference the C compiler kept off a word
  boundary:** at `-O2` the C compiler may keep part of a local value in a frame four or one bytes past
  a word — a value whose first field it reads apart, such as an enum's tag — and the collector read a
  stack at word boundaries only, so it freed what such a reference held. Lyric-Script's release
  build failed `topwords.lyrs` every time on one machine; it no longer does. The collector now reads a
  stack at every byte.
- **A release build of a package with a very large module finishes**: such a module was one C
  unit, compiled on one core, and Lyric-Script's checker (15.6 MB of C) did not get through
  `zig cc -O2 -g` within the build's 10-minute limit. A module whose C outweighs about 80,000
  statements is now compiled in parts of about equal size, side by side; the parts are cut the
  same way on every machine. The temporaries the compiler declares for itself carry no debug
  information any more — a debugger never showed them —, and on large functions that information
  took most of the C compiler's time. On one machine Lyric-Script's release build took 8 min 33 s
  with the limit lifted, and 1 min 36 s now; its largest unit is 4.6 MB instead of 15.6 MB.
- **An optimized program no longer loses an object held in an enum whose variants differ in shape:**
  where one variant keeps a reference and another a narrow field — a tag, an enum without payload,
  a `bool` — in the same word, the C compiler at `-O2` could carry the reference as two halves in two
  places, which no collector finds; a collection between them freed the object, and the program read
  freed memory or crashed. The words of such an enum are now read and written whole. With both fixes
  Lyric-Script's release build passes its 999 conformance cases on that machine, where it passed 938.

### Changed

- **Packages with many modules resolve faster, in the editor and on the command line**: the
  compiler asked the disk for the same names again and again while following imports, once for
  every module that imports an item. A name is now looked up once per compilation. On a package of
  261 modules the loader is asked 1148 times where it was asked 4541; what is reported does not
  change.
- **`lyric fmt` keeps a last lambda with a block in its call's parentheses**: `each((x) => {`, the
  body indented under the call, `});`, as Prettier and rustfmt lay out a last closure. The lambda
  was put on lines of its own, `each(` / `(x) => {` … `}` / `);`. Where what stands before the
  block does not fit on the line, the arguments still go one to a line. Six files of the standard
  library are reformatted; run `lyric fmt` once over a package to follow.
- **The language server says where a completion or signature help spends its time:** `lyric/serverStatus` carries
  `completionPhases` and `signatureHelpPhases`, the p50 and p95 in milliseconds of each phase of the compile behind the
  query (`std`, `read`, `parse`, `load`, `resolve`, `check`) over the window of the existing totals, and
  `lastCompletionModulesLoaded`, how many modules the last completion loaded through the module loader. A query that
  takes longer than a second writes one line to the client's log, `completion in main.lyr: 6858 ms (parse 3 ms, load
  2100 ms, …)`; what completion and signature help answer is unchanged.
- **A completion or signature help in a package module starts from the package's last check:** the modules the buffer
  imports are taken as the whole-package analysis checked them instead of being read, parsed and resolved again for
  every keystroke, so such a query loads none of them. The answers are the same as before, and the seed is not used
  when the manifest or lock changed, for other build options, or after a file of the standard library changed. The
  status and the slow-query line show the seed's own work as a `seed` phase beside `load`.
  Such a query no longer walks the imports of the two hundred modules it attached, nor asks the disk about every
  name they import: in a package of about two hundred modules a completion went from about 1.4 s to about 0.1 s.

---

## v5.0.2 — 2026-12-10

A patch release for the language server. No rule of the language changes.

### Fixed

- **The language server no longer reports errors that are not there in a package with a macro site:** in the editor, a
  module that defines macros was shown with a dozen errors (`LYR-SEM0003`, `LYR-SEM0027`, `LYR-SEM0028`, …) that
  `lyric check` does not report, and hover in the package answered nothing. The round that runs the macros now checks
  against the cached standard library like the final check does.
- **A constant of the standard library reads as its type in the editor:** a `static let` of a std type (`Sha256.size`)
  or a module-level `let` of std (`profile`) was typed as the error type in the language server, so a wrong use of it was
  not reported.

---

## v5.0.1 — 2026-12-10

A patch release for the language server and one compiler crash. No rule of the language changes.

### Fixed

- **Rename keeps `Point { x }` meaning what it meant:** the shorthand initializer names a field and a local with one
  word, and rename wrote the new name over both. It now writes the shorthand out: renaming the field gives
  `Point { width = x }`, renaming the local gives `Point { x = val }`.
- **Rename leaves the name an alias gives:** with `import m { f as g }`, renaming `f` rewrote every `g()` to the new name
  and left `as g` behind. The leaf `f` is renamed; `g` and its uses stay. Every edit now checks that the text it
  replaces is the old name, and a rename that would write over anything else is refused with the file and line.
- **Rename started on an alias renames the alias:** with `import m { f as g }`, renaming from a `g` in a use, or from
  the `g` in the clause, renamed the declaration `f` and left the uses as they were. It now renames `g` in the clause and
  every use of it in that file, and nothing else: `f` and the files that import it stay. Renaming the alias to `f` writes
  the plain `import m { f }`.
- **Rename refuses a field that a pattern reads:** `Point { x }` in a pattern names the field and was left behind. The
  rename is refused with the line instead of leaving a program that does not compile.
- **Rename and prepare-rename say why they cannot answer:** a file that does not parse is "the file does not parse; rename
  needs a file without syntax errors", a file without an analysis is "the file has not been analysed", and "content
  modified" is left for a text that moved on while the request waited.
- **`LYR-SEM0215` (naming) no longer carries a fix that renames only the declaration:** applying it in the editor's quick fix
  broke every use. It was marked as needing review, so `lyric fix` and the editor's fix-all never applied it. The
  suggested name stays in the note, and the editor offers "Rename 'a' to 'b' everywhere", the rename of the declaration
  and all its uses.
- **The editor's quick fixes, organize-imports and rename are computed on the text it holds now:** the findings and the last
  analysis behind a code action or a rename could be of an older text, and the edits landed where a line used to be. A
  code action asked while the newest text is still being analysed waits for that analysis; if none comes, only what the
  syntax alone answers is offered. `source.organizeImports` and the position of a new import are computed on the syntax of
  the buffer itself, so they are right while the rest of the file does not check. Rename and prepare-rename wait the same
  way, and refuse instead of answering from an older analysis when the text has a syntax error.
- **A new import no longer goes above the module's documentation or its header:** with no import in the file it is written
  after `module;`, else after the leading `//!` lines — in the quick fix and in completion's auto-import alike.
- **Edits are versioned for clients that read it:** a client that announces `workspace.workspaceEdit.documentChanges` gets the
  edits of code actions and rename as `documentChanges`, each open document with its version and a file that is not open
  with none, so it can refuse edits that no longer fit; other clients get `changes` as before.
- **`lyric lsp` no longer stalls on git:** a child process that does not redirect its standard input inherits the
  server's, which is the editor's pipe with a read pending, and on Windows git then waited for a byte the client never wrote
  or was killed after a minute. The package with a git dependency counted as missing and every file of it was analysed alone,
  with hundreds of unknown-name findings. git, and the programs `lyric test` streams, now get a standard input of their own.
- **A refusal of the moment is asked again:** the editor remembered a package that could not be loaded until its manifest
  changed, even where git had only run into its time limit or was not on the PATH. It asks again at the next analysis.
- **A package that cannot be loaded is said on its manifest:** one error on `lyric.toml` (or the file the refusal names), at
  its line and column, withdrawn when the package loads. The files of the package then show their syntax errors only, instead
  of findings about names of a dependency that could not be loaded.
- **Nesting no longer takes the compiler down, on any thread:** `LYR-PAR0045` and `LYR-SEM0105` also answer when the
  stack runs out before their 192 levels. That covers what the bound never counted — `!!!!…`, blocks and `if`s inside
  each other, a long `else if` chain, patterns inside patterns, `a.b.c…` —, which ended in `Stack overflow` in every build.
- **The language server answers a pull of diagnostics instead of refusing the first one after every change:** the ask
  waits for the analysis the open or the change has already planned and is answered with its report. It was started as
  a second analysis that the planned one withdrew, so the answer was `-32802` and the client had to ask again. The
  refusal remains for an ask whose text was replaced while it waited.
- **`textDocument/documentSymbol` answers a client without `hierarchicalDocumentSymbolSupport`:** the outline as flat
  `SymbolInformation[]`, each symbol with its parent's name as `containerName`. It answered `null`.
- **`textDocument/codeAction` honours `context.diagnostics`:** where the client names diagnostics, the quick fixes are
  those of the findings with that code at that range, not of every finding on the same lines.
- **`source.fixAll` is offered for a single safe fix**, not only for two or more.
- **`source.removeUnused` no longer deletes an unused `let` whose value is an operator expression** — `a / b`, `x + y`,
  `-x`. Arithmetic can overflow or divide by zero, and an operator can be a conformance with any body; deleting the
  binding deleted that. Literals, names and tuples or arrays of them are still deleted.
- **`lyric/serverStatus` reports the latency of signature help** (`signatureHelpP50Ms`, `signatureHelpP95Ms`) beside
  completion's, and the number of analyses begun (`analysisStarts`).

## v5.0.0 — 2026-11-29

**Lyric 5.0.0** is a major release moving the language to ahead-of-time native compilation through C (`zig cc`, Clang, or GCC), backed by the generational Immix garbage collector, stackful coroutines, checked `throws` error handling, compile-time evaluation and hygienic macros, C FFI/embedding, and the unified **`lyric`** CLI toolchain.

The 4.x bytecode line ended at v4.5.0 and continues independently as [lyriclang/lyric-script](https://github.com/lyriclang/lyric-script).

### Highlights and milestones

- **The website moved to <https://lyriclang.de>.** Every diagnostic's link and the editor's
  "explain" action point there. <https://lyric.oil1i.de> sends every address on to the same path at the
  new name, so the links older toolchains print keep working.
- **The Lyric 5 migration warnings are gone** (`LYR-SEM0107`–`SEM0110`, added for 4.6): the
  design decided a hard cut with no 4.x warning stages toward 5.
- **A runtime in C (M1** — `design/v5/spec/01`, spec chapter 13 §1**):** a program links
  `liblyr.a`, built by the toolchain for every Tier 1 target: objects behind a header with a
  descriptor, a collector (Boehm, conservative, behind the allocation API), strings and arrays,
  roots and weak references; a panic prints its code and a backtrace with the `.lyr` lines, a
  stack overflow is a panic, and a crash is reported, on Linux, Windows and macOS.
- **The first native programs (M2** — spec chapter 14 §1**):** `lyric5 build <file>` and
  `lyric5 run <file> [-- args]` compile through C with `zig cc` into a binary under
  `out/<profile>/<target>/`; `--profile`, `--target` for a cross build, `--emit ir|c`; checked
  integer arithmetic, `#line` into the source; an unchanged program compiles nothing twice.
  Hello is 1.2 MB with its debug information and starts in about 2 ms.
- **The value model and the type system (M3** — `design/v5/spec/02`, `03`, spec chapters 03 and
  09**):** the number tower with `int64`/`uint64`/`float64` as aliases, lossless widening only,
  the wrap operators `+% -% *%`; classes as objects, structs as values whose methods write the
  caller's place; optionals (`?T`, `x!`, narrowing), enums with payloads, patterns where a bare
  name binds and `.Red` takes the expected enum; `T[]`, `Slice<T>` views and inline `T[N]`;
  tuples, ranges, `with`, module-level `let`/`var`; function values and lambdas with captures;
  generics by monomorphization with `_` placeholders and the expected type binding what the
  arguments leave open.
- **Interfaces and abstraction (M4** — `design/v5/spec/04`, spec chapter 05**):** interface
  values as fat pointers with a table per conformance; one method set per type, overloading by
  arity and arguments by name; `Self`, static members through a constraint, associated types;
  `Any`, `is` and type patterns; `sealed`; the operator interfaces of `std.core` (`a + b` is
  `a.add(b)`), `Equatable`/`Ordered`/`Hashable`/`Display`; generic extends with conditional
  conformance and coherence, extends on `T[]`, `?T`, tuples and `Slice<T>`; **conformance
  synthesis** — a conformance written without a body is implemented from the fields, and every
  type that can have one has a `Debug`; `?T == ?T`; `[x] * n` clones objects into every slot.
- **Errors (M5** — `design/v5/spec/05`, spec chapter 06**):** `Error` as the root of everything
  thrown; `throws` sets (`throws [A, B]`, bare `throws` meaning `Error`) declared and checked, the
  `try` mark on every throwing call, each thrown type covered by a clause or the function's set;
  `try?` (an absent value), `try!` (a panic) and `try … catch` as expressions; clauses by type,
  by set (`catch (e in [A, B])`) and for everything, each type once, with precise rethrow;
  `defer` and `using let` (`Closeable`) on every way out, a second error from a cleanup
  suppressed into the first; an error leaving `main` prints its cause chain — in the debug
  profile also where it was thrown — and exits 1; function types carry their set
  (`fn() -> int throws E`); `never` as a return type, with `panic`, `assert`, `unreachable` and
  `todo`; `loop` with `break value` and labels. An error costs one branch per call, no unwinding
  tables.
- **Coroutines, tasks and threads (M6** — `design/v5/spec/06`, spec chapter 10**):** stackful
  coroutines — generators with `yield`, `next()`, `result()`, `close()` and `using`, generator
  lambdas and `sequence { }`, a `yield` in any function a coroutine calls; tasks in `std.task` —
  `spawn` with a `Task<T> throws E` handle, `await()`, `status()`, `cancel()` (cooperative: every
  wait of a cancelled task throws `Cancelled`), `TaskScope`, `withTimeout`, `spawnDetached`,
  `sleep`, `yieldNow`; a task's panic ends the task, not the program; `Channel<T>`,
  `Select.on(c) { … }.timeout(d) { … }.run()` and `Timer.after(d)`; threads — `Thread.spawn`,
  `Pool`, channels and selects across threads, `Mutex`, `RwLock`, `Once`, and `std.sync`'s
  `Atomic<T>`; the system's signals as a channel — `signals(Signal.Interrupt)`. `main` is a task
  wherever a program waits.
- **Modules and packages (M7** — `design/v5/spec/07`, `11` W2/W4, spec chapters 04, 13 §2, 14,
  15**):** a package is `lyric.toml` and `src/`, a module is named by its path (`app.net.http`,
  no header), `src/main.lyr` and every `[[bin]]` are its programs, a package without any a
  library that `build` checks; `private`, `internal` (the default) and `pub` on every
  declaration and member, checked on every way a name is reached, a declaration no more visible
  than the types it names; `import m { f as g }`, `pub import`, and `std.prelude`'s names in every
  module without an import; dependencies by directory or from git — a tag, a branch, a commit,
  through the user's cache, `--offline` —, one package of each name, `[override]`, imports only
  from what a manifest declares; minimal version selection over tags and `lyric.lock` with each
  revision's commit and content hash, `lyric update`; profiles with `inherits` and the fields
  `opt`, `debugInfo`, `lto`, `denyWarnings`, `overflowChecks`, `fastMath`, `LYRIC_PROFILE`; the
  toolchain pin; `out/.lock`; `lyric clean`, `lyric metadata` (JSON), `lyric add`/`remove`;
  `[native]` C sources and libraries with `extern "C"` for scalars; the same bytes wherever a
  package lies and whenever it is built, on every platform — the PDB and the `.dSYM` beside the
  binary.
- **The standard library's core (M8a** — `design/v5/spec/10`, spec chapter 12**):** `lyric test`
  with `@Test`, `std.test` and subtests; the number tower `Num`/`Signed`/`Integer`/`Float` with
  checked, saturating and wrapping arithmetic, `parse` and the shortest float text; the iterator
  protocol (`Iterator`, `Iterable`, a walk's `Error`), the adapters (`map`, `filter`, `take`,
  `zip`, `chain`, …) and terminators, `collect()` into whatever the position expects through
  `FromIterator`; arrays' and views' members, stable `sort` and `sortUnstable`; `Hasher` with
  SipHash-1-3, `Hashable`; `List`, `Map` (a Swiss table), `Set`, `Deque`, `Heap` (the least first),
  each with `withCapacity`; all but the heap compared with `==` and printed by `{xs}` — a set and a
  map in any order —, the heap printed by `{h:?}`; `x in xs`/`x !in xs` through `Contains<T>` on
  ranges, arrays and containers, and on text by the operator alone (its `Contains<char>` comes with
  M8c); `StringView` and `Pattern` (`char`, `string`, a view, a predicate) for search, split and
  replace, `trim` for whitespace, `string.fromUtf8`; `StringBuilder`, f-strings writing into one
  builder, `Display.showTo`;
  the format language (`{x:>8}`, `{n:#x}`, `{f:.2f}`, `{v:?}`), checked where a spec is written.
  Of the review of 2026-10-05 besides: the depth limit, `lyric.lock` with `--locked`,
  `lyric update` raising a tag's line, the IR optimizer in the release profile, `lto` on every
  target.
- **Input, output and the system (M8b** — `design/v5/spec/10`, `11` W3, spec chapters 12 and
  15 §8**):** `std.io` — `Reader`, `Writer` and `Seek` in Go's form, a read or a write that may
  wait throwing `[IoError, Cancelled]`; `BufReader`, `BufWriter`, `TextReader` (lines and chars,
  UTF-8 checked) and `TextWriter`; `IoError` with its kind and path. The console: `print`,
  `println`, `eprint`, `eprintln`, buffered and flushed at every end, the standard error a line at
  a time, a standard output nobody reads ending the program as SIGPIPE would; `stdin()` with
  `readLine()` and `lines()`, `stdout()` and `stderr()` as writers. `std.fs` — `File`, the
  conveniences (`readText`, `writeText`, `lines`, …), directories, `walk`, `copy`, `removeAll`,
  temporary directories and files — and `std.path`, lexically, Windows' volumes included.
  `std.net` — TCP, UDP, `IpAddr`, `SocketAddr`, `resolve` —, a socket's wait parking the task on
  the poller (epoll, kqueue, a completion port on Windows). `std.process` — `Command`, `Child`
  with its pipes, `wait`, `kill` — on POSIX and Windows. `std.os` — the arguments, the
  environment, the working directory, `exit`, the platform, the signals. `std.time` (`Duration`,
  `Instant`, `Monotonic`, a calendar, RFC 3339), `std.encoding` (Base64, hex, UTF-16),
  `std.crypto` (SHA-2, SHA-1, MD5, HMAC, the system's randomness), `std.random` (ChaCha8, a
  seeded stream fixed for 5.x). A package's `build.lyr`, with `std.build`. The locks in
  `std.sync`, `Thread` and `Pool` in `std.thread`. Of the catch-up block besides: tuples compare,
  hash and print, optionals are `Equatable` and `Hashable`, aliases take type parameters,
  `Identity`, `Point { x, y }`, a type set in a pattern, raw, multi-line and byte strings; a
  comparison does not chain.
- **The rest of the standard library (M8c** — `design/v5/spec/10`, `13` M8c, spec chapters 01,
  03, 05, 06, 12 and 14**):** Unicode 18.0 from the UCD's files — `char`'s category and
  predicates, the simple case mappings, `trim` over White_Space, `toUpper`/`toLower` on text,
  `chars()` from both ends, `charIndices()`; lambdas that throw through every adapter,
  terminator and higher function, and the rest of the adapters (`flatMap`, `flatten`, `chunks`,
  `windows`, `scan`, `peekable`, `rev`, `cycle`, `groupBy`, `toMap`, …); set operations,
  `map[k]`, `Map.from`, array literals into collections; `Result` with `Result.of` and
  `try r.get()`, `From`/`Into`; `std.fmt.format`, a built-in's value as an interface value;
  `Iterator<Item = T>` as a value, a generic member as a witness (`'b' in "abc"`); a catch
  binding's `suppressed()` and `backtrace()`; `crc32`, `crc32c`, `adler32`, an integer's bytes;
  `assertContains`, `assertEmpty`, the first difference of two long values, parallel tests;
  `@Bench`, `blackBox` and `lyric5 bench` with `--save` and `--compare`. Diagnostics: `1.` and
  `.5`, a name beyond ASCII, a constraint written for a value — each said once —, and
  `lyric5 test --target`. Of the review of 2026-10-09: `is`, type patterns and type sets on the
  built-in types, exact (`d is int`, `n: int =>`), and `Any` taking their values
  (`let a: Any = 5`); a debug text for an optional (`null` or the value), and `Debug` and
  `Display` for an inline array as for an array; a large inline array field in a struct with a
  synthesized `Equatable` compiles, compared and hashed whole; `never` as a type argument for
  a parameter bounded by `Error`, and as such a parameter's default — `MapIter<I, U>` is the
  adapter of a function that throws nothing; `list[a..b]` through `AsSlice<T>`; a constraint
  inside a written type said once; an empty trailing block.
- **Compile time (M9a** — `design/v5/spec/09`, spec chapter 11**):** `comptime e` evaluates
  through an IR interpreter — any value type as the result, `comptime { … }`, `comptime if`,
  `comptime for`, a budget per site, a panic or a call into the world an error at the site —;
  `embed(path)`; attributes on every declaration, each a value computed while compiling, and
  the compiler's own (`@Deprecated`, `@MustUse`, `@NonExhaustive`, `@Allow`, `@AlwaysInline`,
  `@NoInline`, `@Cold`, `@callerExpr`/`@callerLine`/`@callerFile`); `target` and `profile` as
  constants of the build and `@When(cond)` on declarations and on `module;`; `inline fn`
  and local `fn`, a lambda set in place returning from the function that wrote it, `forEach`
  inline; `std.meta` — `fields`, `variants`, `members`, `conformances`, `attribute`, … — with
  `comptime for` over a type's fields and variants, `e.[f]`, `e is v`, `E.[v]`, `e.[v, p]`,
  initializers over infos, a `comptime if` a round decides; the synthesis of `Equatable`,
  `Hashable`, `Ordered`, `TotalOrder` and `Clone` as std.core's defaults over them (`@Shared`
  copies a field), and `VariantName`/`Variants` (`name()`, `all()`, `fromName(s)`); a static
  interface function with a body is a default. Of the review of 2026-10-12: the elementary
  functions are `std.math`'s free functions (`sqrt(x)`, `sin(x)`, `floor(x)`, `pow(x, e)`,
  `abs(x)`, …; the methods are gone); the adapters are `std.iter`'s, reached everywhere; `std.core`
  ordered by subject; `assert(c) { f"…" }` with a message built on failure alone (the string
  form is refused); a module binding's `comptime` site is evaluated only where the program
  reaches the binding. `std.hash`'s CRC tables are computed while compiling.
- **Macros (M9b** — `design/v5/spec/09` A8, Q9; spec chapter 11 §5, 12 §Syntax, 14 §1.1**):**
  `std.syntax` is the syntax tree as a Lyric library — `Expr`, `Stmt`, `Decl`, `Type`, `Pattern`
  and the structs of the declarations, with `parseExpr`/`parseStmts`/`parseDecls`, `toSource()`,
  `children()`/`walk(f)`, `Ident.fresh`. A `macro name(params): Ret { … }` is a function over
  those trees that the compiler runs at a site — `name!(args)`, `name!(args) { … }`, `name! { … }`
  — and whose result stands in the site's place before the module is checked, per module in
  import order; a macro expands in the modules that import it, never in its own. `quote { … }`
  builds a tree as a value, `#{e}` splices one in, hygienically: the names a quote binds are
  fresh at every site, its free names are the macro module's. A macro whose first parameter is a
  declaration sits on one as an attribute (`@Builder struct P { … }`, `@Retry(3) fn f() { … }`)
  and gives the declaration or several back. An error in expanded code is said at the site, with
  the line of the expansion and the quote it came from; what the caller wrote keeps its place;
  `error(at, msg)` is the macro's own error. `lyric expand [<file>]` prints the entry module with
  its macros expanded. `examples/macros` shows the three forms. Codes `LYR-SEM0186`–`0194`,
  `LYR-CT0007`, `LYR-MAC0001`, `LYR-CG0002`, `LYR-PAR0063`.
- **The standard library after rule D (M10** — `design/v5/spec/10` B10, B11, Q1, Q6, Q7, S12b; 09 D7; spec chapter 12 §Codecs, §JSON, §TOML, §URI, §Regex, §HTTP, §Compression, §Terminal, §Time, §std.math**):**
  `std.codec` is the pair `Encode`/`Decode` (`Codable` both) over a ten-form container model a
  format implements as primitives, with `Value` as the tree of the forms; a struct or an enum
  writes itself through the synthesis (`Codable` without a line; `@Codec { name, skip, tag,
  rename, denyUnknown }`). `std.json` (RFC 8259, strictly; `JsonValue`, `pretty`, `sortKeys`,
  errors with line and column) and `std.toml` (TOML 1.0; `TomlValue`) encode and decode through it.
  `std.uri` is RFC 3986: `Uri.parse`, the five parts, `resolve`, `normalize`, `Query`;
  `Base64Url.encodeUnpadded`/`decodeUnpadded`. `std.regex` is RE2's syntax in linear time (a Pike
  VM with captures: `isMatch`, `find`, `findAll`, `replaceAll`, `split`, named groups, `\b`, the
  flags `i m s`; no backreferences, no lookaround). `std.http` is HTTP/1.1 whole: a `Client` with
  keep-alive, redirects, a timeout spanning the exchange, chunked bodies, gzip decoding, a
  `Transport` hook for TLS; a `Server` with a handler per request and a task per connection,
  `Expect: 100-continue`, `shutdown`. `std.compress` is DEFLATE, zlib and gzip in Lyric (levels 0–9,
  streaming readers and writers, `flush`). `std.term` writes ECMA-48: styles, colors, the cursor
  and the screen, `NO_COLOR`/`FORCE_COLOR`, `isTerminal`, `size`. `std.time` gained the zones —
  `Zone.load` from TZif, POSIX rules for the years beyond, `Zone.local()`, a local time resolved
  across a gap or an overlap — and UTS #35 `format`/`parseWith`. `std.math`'s transcendental
  functions are musl's on every platform, bit for bit, and `comptime exp(1.0)` answers. A child's
  pipes on Windows park on the poller. `examples/jsonserver` and `examples/logfilter`.

- **The runtime's own collector (M11** — `design/v5/spec/01` L1 stages 2 and 3, 13 M11; spec chapters 13 §1.4,
  10 §8, 14, 15 §4**):** the default, replacing Boehm, which stays as the profile field `gc = "boehm"` (and
  `--gc boehm`) to compare against. Non-moving Immix — one reservation of address space, 32 KiB blocks of
  256-byte lines, a bump allocation inline in the program, large objects in pages and chunks of their own —,
  the heap marked precisely by the descriptors' maps and every stack conservatively. Generational over sticky
  mark bits: a young collection marks from the roots and the cards a store dirtied — every reference store
  marks its line's card, a coroutine switch the coroutine's — and leaves what is old; full when the old heap
  doubled, when the heap has no room, and on `lyr_gc_collect`. The world stops at safepoints: every loop polls
  every 1024 passes, every function that calls checks its stack at its entry, and the runtime's blocking calls
  are safe regions — no signals. A stack overflow is found at a function's entry and is a panic like any
  other: it leaves its coroutine, a task that overflows ends alone, and what the output holds comes out before
  the report. Weak references call back for every object that dies; dropped coroutines go with their stacks;
  memory beyond the next cycle's needs goes back to the system after a full collection. A full collection
  over 128 MiB alive marks on several threads. `Atomic<T>` holds a class or an optional of one, compared by
  identity. Measured (bench/gc, against the same programs under Boehm): binarytrees in half the time; cache —
  1.4 GiB alive — with its longest pause at 462 ms (Boehm 661) and 99 % of its pauses under 10 ms; RSS above
  Boehm's where short-lived objects share lines with long-lived ones. A build that switches the collector, or
  goes back to any variant built before, links again.
- **Diagnostics and lints (M12a** — `design/v5/spec/11` W6, W7, C2–C4, 13 M12a; spec chapters 16, 14 §1, §5–§7, 04
  §4, Appendix A**):** every finding is one record — a code, its severity, a primary place with an optional label,
  labelled secondary places, notes that are a place, advice, a suggested change or a category — drawn as rustc
  draws it, with `--color`, `--absolute-paths` and `--max-errors N`, and as one JSON object a line with `--json`
  (`build`, `run`, `test`, `check`, `fix`). A mistake is said once: what follows from an error, or from a
  declaration the parser could not read, is not said again. Every code is in one catalogue, printed by
  **`lyric explain <code|lint>`** with its explanation and a wrong and a right program, and as the spec's
  Appendix A; a code holds one rule, and no message cites a design document or a plan. **Every warning is a
  lint** with a name, a group (`unused`, `correctness`, `resources`, `concurrency`, `deprecation`, `style`,
  `perf`, `docs`; `warnings` for all) and a level (`allow`, `warn`, `deny`), set by `@Allow`/`@Warn`/`@Deny` on a
  declaration, by `[lints]` in `lyric.toml`, and by `-A`/`-W`/`-D` on the command line — the narrowest attribute
  first, then the command line over the manifest over the lint's own level; `--deny-warnings` and a profile's
  `denyWarnings` deny them all; a dependency's and std's warnings are said with `--warn-deps` alone, never as
  errors; an `@Allow` that decides nothing warns. Forty-nine lints, each held by a red and a green case of the
  suite: among the new ones `unused-parameter`, `unused-assignment`, `dead-code`, `self-assignment`,
  `assignment-in-condition`, `comparison-always`, `shadowed-it`, `exit-code-range`, `foreign-conformance`,
  `unused-task`, `global-var-without-sync`, `naming`, `reserved-device-name` (deny), `redundant-clone`,
  `string-concat-in-loop`, `broken-doc-link`, and, allowed until asked for, `float-equality`, `shadowed-local`,
  `needless-return`, `large-value-copy`, `missing-docs`. A failed lookup says what it could not see: a module path
  a typo away, a local hiding a module or a prelude name where it bites, a method of a module not imported.
  The verbs: **`lyric fix`** makes the safe suggested changes in the package's own files (`--dry-run` prints them
  as a diff); **`lyric check`** does what a build does before the C; **`lyric env`** says every setting with where
  it comes from; **`lyric new`** and **`lyric init`** start a package (`--lib`, `--git`, `LYRIC_GIT_ON_NEW`);
  **`lyric completions bash|zsh|fish|pwsh`**; one table of verbs and options behind `lyric help`, `<verb> --help`,
  the completions and the spec's table. A build that finds its C up to date says the warnings again. A build
  script that fails is exit 1.
- **Inference and abstraction (M12b** — `design/v5/spec/03` S5, S15a, S16, T8, T19, N2b, `04` R4a3, R4b, S7, 13 M12b;
  spec chapters 03 §9, 05 §2–§5, §11, §13, 08 §1.2, Appendix A**):** type arguments are written at a method as at
  a function, `it.collect<List<int>>()`, `s.parse<int>()`; a parameter only a fixation names is inferred, `fn
  countOf<I :: [Iterator<Item = T>], T>(it: I)`; a plain value binds `?U` — `mapNotNull((s) => try int.parse(s))`
  —, and an array literal takes the type the other arguments bound, `assertEq(x.toBytesBE(), [2u8, 1u8])`. A
  written instance meets its bounds where it is written, `fn f(s: Set<NoHash>)` is the signature's error. An
  instantiation that does not end — `grow<T>` calling `grow<W<T>>` — is refused at a chain 128 deep with the chain
  in the message, where the compiler ran for hours. A type's body and its inherent blocks overload by count. A
  generic member is delegated to a field, and a field may hold a value of a child of the delegated interface; a
  value of an interface is made from a shape (an array, a tuple, a function, an optional, a view) and from a type a
  blanket block reaches. **A type may conform to several instances of one generic interface**, `struct Label ::
  [From<int>, From<string>]`: members of one name and count answer their instances, and a call chooses by its
  arguments' types, the arguments' own types first. `Pair<int>.of` is a value; `comptime if` is a value in a
  function's body; a static member is not called through its interface (`LYR-SEM0231`); `==` on `void` is
  refused; an import of another module's import is refused. A mismatch at a binding marks the initializer and
  labels the written type; a count only a hidden overload takes names it in a note; `lyric fix` keeps a module
  import whose blocks the file calls.
- **The website and the Book (M12c** — `design/v5/spec/14`**):** <https://lyric.oil1i.de/dev/> is the Lyric 5
  site, rebuilt on every push to `main`: a home page, *The Lyric Book* (Getting started, A first program, What the
  compiler tells you — every snippet built and run by the test suite; one that must fail says so and shows the
  compiler's message), the specification at the pinned commit, a page for every diagnostic code, the releases,
  and full-text search. `lyric explain CODE` ends with the code's page for the toolchain's own version. The
  1.0.0–4.5.0 documentation moved to <https://lyric.oil1i.de/legacy/>; its old addresses redirect there.
- **Three mistakes said as the spelling to change:** a field or an initializer's field ending with `;`
  (`LYR-PAR0064`, fix `,`), `continue`, `break` or `return` where a value stands (`LYR-PAR0065`, fix
  `{ continue; }`), and `for (c in s)` over a `string` (`LYR-SEM0232`, fix `.chars()`), where the compiler said
  "expected ':' after field name", "expected an expression" or let the loop through.
- **The standard library's documentation** says what each element does, its edge cases, when it panics and
  what it throws; std's messages, the runtime's and the catalog's name no design documents.
- **`std.json`'s encode error for a non-finite float** reads "… has no JSON text — JSON has no NaN or
  infinity" (it named a section of RFC 8259).
- **`lyric fmt`** puts a package's Lyric files — `src/`, `tests/`, `build.lyr` — or the files named in
  the one form, with no options to change it; comments and the parentheses a program writes stay, and
  a file that does not parse is left as it is. `--check` writes nothing and fails where a file would
  change; `--diff` shows how. The standard library is in the form.
- **C libraries (M14b** — `design/v5/spec/11` and `07` "Review 2026-10-28"; spec chapters 13 §4, 14, 15 §5,
  §8, 16**):** a package's `[native]` part names `archives` and `dylibs` it brings prebuilt, `defines`, `include`,
  `libs`, macOS `frameworks` and `pkgConfig`, in tables per system and per triple; `[native.vendor]` names C source
  trees from git or from a URL checked by its SHA-256, fetched when a target needs them and kept in the lock
  (`lyric add --vendor`); `bindings` make a module from a C header for each target, and `lyric bindgen` prints one.
  `std.build` is new: `target()`, `cLibrary(name)` with its own definitions and flags, `linkArchive`,
  `linkFramework`, `pkgConfig`, `linkSearch`, `besideBinary`, `vendorDir`, `cEnv` for CMake or configure;
  `compileC` and `cFlags` are gone. Shared libraries lie beside the binary, which finds them there. `lyric build
  --lib` puts the packages' archives into `lib<name>.a` and says the rest of the link (`linkArgs` under `--json`). A
  failed link is said where the fix belongs — `LYR-LNK0001` at the `extern` line, `LNK0002` at the manifest's line,
  `LNK0003` with the packages that define a symbol twice —, and `-v` shows each command of the C compiler and the
  linker. A finding's message keeps its lines. `examples/native-prebuilt` and `examples/raylib` show it.
- **FFI and embedding (M14** — `design/v5/spec/11` X1–X8, H1–H7, 01 K4; spec chapter 13 §2–§6**):**
  `extern "C"` takes C's types: `std.ffi`'s `Ptr<T>`, `?Ptr<T>` and `CStr` — a `string` passes as one without a
  copy —, `@Layout(C)` structs by value and behind a pointer, `@Layout` enums, `char`, C function pointers
  `extern "C" fn(…) -> …`, the block `extern "C" { … }` and C's `...`. Memory through `alloc`/`free` and
  `Ptr.read`/`write`/`offset`/`cast` inside `unsafe { }`. A function or a lambda that captures nothing is C's
  callback; a closure is one through `Callback<…>.new` and its userdata; an error crosses C through
  `stash`/`takeStashed`; a callback C calls on a thread of its own runs on the thread that made it. `GcHandle` holds
  an object for C. `@Export("sym")` makes a function C calls; `lyric build --lib` builds `lib<name>.a`, with
  `--shared` the `.so`/`.dylib`/`.dll`, beside `<name>.h` and `lyric.h`: `lyr_init`, each export a task,
  `lyr_step`/`lyr_run`, `LyrStatus` and `lyr_take_error`, a thread of the host attached at its first call.
  `std.ffi.Library` loads a shared library while the program runs. `examples/ffi` and `examples/embedded-host` go
  each way.
- **The editor and the debugger (M13b** — `design/v5/spec/11` E1–E4, E8; spec chapter 14 §11, §12**):**
  `lyric lsp` is the language server of a package — diagnostics as you type, quick fixes from the compiler's
  suggestions and an `@Allow` for a lint, a finding's link to its page, formatting, hover with a declaration's head as
  written, definition, references and rename across the packages open, completion, test lenses (`lyric/tests`) and
  `lyric.expand`. `lyric dap` debugs over lldb-dap: a launch builds the package, a file or (`test`) the package's
  tests in the debug profile; a panic stops the program (`lyric-panic`); frames, locals and values are shown by
  their Lyric names, strings as text, arrays, optionals and enums by what they hold. `lyric test --no-run` builds
  the tests and prints the binary's path. The grammar for editors is
  [tree-sitter-lyric](https://github.com/lyriclang/tree-sitter-lyric); vscode-lyric and jetbrains-lyric 2.0.0
  speak to Lyric 5.
- **Formatting, documentation and the API (M13a** — `design/v5/spec/11` E5, E7, 07 B3; spec chapter 14 §3, §8–§10**):**
  `lyric fmt` writes the one form there is — comments and written parentheses kept, a file that does not parse left
  as it is; `--check` names a file that would change. `lyric doc` writes a package's reference: a page per module and
  type from its `pub` declarations and their comments — a module's documentation is the `//!` lines that open its
  file —, each member under an anchor that names its kind, `[Type.member]` links resolved as the `broken-doc-link`
  lint resolves them. A ```` ```lyric ```` block in a doc comment is a test of `lyric test`, with the Book's kinds.
  `lyric api` prints the public surface a line per element, `--json` as data, and `--diff <rev>` says what changed
  since a git revision and whether it breaks code written against it (exit 1). The standard library's reference is
  at <https://lyric.oil1i.de/dev/std/>, an example in every module.
- **A build says what it does** (spec chapter 14 §1.1 rule 11): `build`, `run`, `check`, `test` and `bench` say
  each step that does work on the standard error — `Fetching` a source tree, `Running` a build script, `Binding` a
  header, `Compiling` the program, the runtime and `3 of 14 C units of app`, `Linking` —, and `Finished` with the
  profile and the time; on a terminal the C units are counted as they finish. What is up to date says nothing;
  `-q` says none of it, and `--json` none.
- **`unsafe { … }` where a value stands is one error** (`LYR-PAR0067`, spec chapter 13 §3 rule 8): it was read as
  a call of a name `unsafe` and said three things, none of them the cause. A value made in the block goes to a
  variable declared before it.
- **`lyric fmt` breaks a long chain of calls before each dot**, one call to a line, instead of breaking every call's
  arguments; a chain that fits, or that has one call after its receiver, keeps its line.
- **A Windows object names its own file**: the toolchain's C units for Windows were each a different file every
  build (CodeView named a temporary file), so a `--lib` archive and the prebuilt runtime for Windows were never the
  same twice.
- **Toolchains are signed (M15):** every dev build and stable release carries minisign signatures and
  a signed index, and a toolchain carries the keys, one per channel and a reserve. The keys are in
  `tooling/release-keys` and in the book, with what a signature does and does not say.
- **`lyric toolchain` goes on to the next source** where one serves something refused, with a
  warning, for an index and for an archive alike; `LYR-CLI0024` now means that no source served what
  holds. **A channel's index carries a number** (`sequence`), and a machine refuses one lower than it
  has seen. A download that stalls for 60 seconds counts as a source that is gone. The mirror is
  `dl.lyriclang.de`.
- **The mirror is up (M15):** `https://dl.lyriclang.de` serves the toolchains, and `lyric toolchain`
  asks it before GitHub. Each dev build is uploaded on its way out and then installed from each
  source on Linux, Windows and macOS. Dev keeps its last ten versions there.
- **A C struct's pointer field may be null** (spec chapter 13 §3 rules 1 and 4): a `@Layout(C)` struct takes
  `?Ptr<T>` and `?CStr` fields, one word as C's pointer — a `?Ptr` is now its address everywhere, 0 for none.
  `lyric bindgen` writes a struct's pointer fields optional and every field `var`, so `pos.x += 1` writes a bound
  struct in place (spec chapter 15 rule 18). An array's `asPtr` says how to keep the array for a C function that
  keeps the pointer.
- **A C enum's variants take C's integers** (spec chapter 13 §3 rule 5, chapter 11 §4): a `@Layout(C)` enum's
  variant may be given its integer, `Read = 1`; one without is one more than the variant before it, the first 0.
  The enum crosses as that integer both ways, and one that is no variant is `LYR-RT0021`. `std.ffi.CEnum` reads an
  integer C keeps elsewhere: `Mode.from(n)` is the variant or `null`, `m.value()` the integer;
  `VariantInfo.value` gives it to a `comptime` walk.
- **An `unsafe` block that needs no `unsafe` is said** (lint `unused-unsafe`, `LYR-SEM0234`, group `unused`, spec
  chapter 13 §3 rule 8): a block that calls none of `std.ffi`'s memory operations, or one within another `unsafe`
  block, which already allows them.
- **`x[^n]` on a type with its own `index`** (spec chapter 3 §5): `std.core` gains `Length { fn length(): int }`,
  in the prelude, and `List` and `Deque` conform; on a type with its own `Index<int>` and `Length`, `x[^n]` is
  `x.index(x.length() - n)`, written too (`x[^1] = v`, `+=`, `++`), with `x` evaluated once. Without `Length` the
  refusal (`LYR-SEM0114`) names it.
- **Percent-encoding is `Percent.encode`/`Percent.decode`** (`std.uri`; were `percentEncode`/`percentDecode`): a
  module of several formats names each with a struct, as `Base64`, `Hex` and `Gzip` are; a module that is one
  format, `std.json`, has free functions.
- **`find` gives an index wherever it stands**: a slice's `indexOf(x)` and an iterator's `position(p)` are
  `find`, as a text's `find` is; what an iterator's `find(p)` gave, the value, is **`firstWhere(p)`**. A slice's
  `find`, `binarySearch`, `partitionPoint` and `reversed` are `std.collections`', which the prelude passes on, so
  `xs.reversed()` reads as before.
- **An integer's arithmetic is `std.math`'s**: `checkedAdd(a, b)` … `checkedRem`, `saturatingAdd` …,
  `wrappingAdd` … `wrappingRem`, `leadingZeros(x)`, `trailingZeros(x)`, `popCount(x)`, `rotateLeft(x, n)`,
  `rotateRight(x, n)` and `clamp(x, lo, hi)` are free functions there — were members of `Integer` and `Ordered`.
  **One `pow`**: `pow(x, e)` over the interface `Pow`, its exponent the number's own (`uint` for an integer, the
  float for a float) — `pow(2, 10)` and `pow(2.0, 0.5)`; `x.pow(e)` is the same call.
- **Text counted in characters, and more of it**: `substring(start, end)` and `charAt(i)` count characters (a
  slice `s[a..b]` and `s[i]` count bytes), `charIndex(byte)` and `isCharBoundary(byte)` convert; `findFrom(p,
  from)`, `firstOf(chars)`, `splitWhitespace()`, `rsplitOnce(sep)`, `repeat(n)`, `isAscii()`,
  `equalsIgnoreCase`/`compareIgnoreCase`. A forward search is linear in the text and the pattern together:
  `"a"×100 000 + "b"` in a million `a` took 4.6 s for three searches, now 1 ms (Two-Way past a budget).
- **Text operations are `std.string`'s**: what searches in a text, takes it apart or makes a new one of it —
  `find`, `split`, `trim`, `replace`, `startsWith`, `toUpper`, `parse` … — moved from `std.core` to `std.string`, an
  extension the prelude passes on, so `s.split(",")` reads as before; so did `char.toUpper/toLower/toDigit` and
  a slice's `join`. On the type stays what describes it: `length`, `isEmpty`, `chars`, `charIndices`, `charCount`
  and **`bytes()`** (was `toBytes()`). `matches(p)` is **`findAll(p)`**.
- **An extension travels with `pub import`**: a block of methods reaches where its module is imported or passed
  on by a `pub import` — a chain of them; `pub import lib.error { Thing }` now brings `lib.error`'s methods on
  `Thing` with it. Two such modules seen at one call that both add the name are refused (`LYR-SEM0235`);
  before, the first import won and the second was called unused. The compiler's own helpers in `std.core`
  (`fstring…`, `equalArrays`, `cloneArray` …) are no longer public API.
- **A build says more of what it does**: the front end's phases each have a status line (`Parsing`, `Analyzing`,
  `Evaluating`, `Lowering`, `Emitting`), a timed step ends with its time on a terminal and a log gets a `Timings`
  line, `Produced` names what came of the build with its size, and `Summary` the warnings and the C units from the
  cache. `-v` adds each package, `std` among them, and each C unit with its time.
- **`lyric fix --from-4`**: migrates a Lyric 4 package (its `lyric.json`) or a file. The program
  is read with Lyric 4.6's frozen front end — one 4.6 refuses is not changed (`LYR-MIG0001`) —, the rules rewrite
  spans so comments and layout stay, and what a person decides is said as a hint (`LYR-MIG`) and written to
  `fix-from-4.txt`; `--dry-run` shows the diff. The first rules: the module header, `lyric.json` → `lyric.toml`, the
  modules' new names, what the prelude holds, the package's own imports; the syntax — `params xs: int[]` →
  `xs: int...` (an array passed whole is spread, `f(xs...)`), `resume c` → `c.next()!`, an opaque type → a struct
  with one field, a bare variant in a pattern → `.Red`, `\xNN` → `\u{NN}`, .NET format specs → the format language
  (`{x:N2}` → `{x:,.2f}`, a width → an alignment), an array's `.length` → `.length()`, `Iterator<T>` →
  `Iterator<Item = T>` and the conformances to `Iterator`, `Iterable` and `Indexable` with their associated types;
  the interfaces — a written field becomes `var` (with each struct field the write reaches through),
  `Equatable<Point>` → `Equatable`, `Add<Vec2, Vec2>` → `Add` with `type Out` where the result is another type,
  `compare(): int` → `?Ordering` with `TotalOrder` and `a.compare(b) < 0` → `a < b`, `hash(): int` →
  `hash(&h)` with each `combineHash` part written into the hasher; the numbers — `int64`/`uint64`/`float64` →
  `int`/`uint`/`float` with the `as` between them gone, an integer literal 4.6 read as a float written as one
  (`abs(-3)` → `abs(-3.0)`), arithmetic with a constant beyond 32 bits said for `+%`/`*%`, an array as a key
  said; the first library rules, from a table (`from4.toml`) — `absInt` … `signInt`, `sign` → `abs` … `signum`,
  `sum(over(xs))` → `xs.iter().sum()`, a string's `length()` → `charCount()`, `substring(a, n)` →
  `substring(a, a + n).toString()`, `split` and `splitLines` written back to the array of strings they gave,
  `indexOf(n) >= 0` → `contains(n)`, `toChars`, `utf8Encode`, `utf8Decode`; the errors — a call that throws gets one
  `try` for its expression (`try h(g())`, `p(try g())`), none inside a `try` block, `Throwable` → `Error`,
  `Exception { text = "…" }` → `Exception("…")`, a `try` around all of `main` and a `defer` that closes said; the
  throwing twins and silent forms of `file`, `json`, `encoding` and `time` — `file.textOrThrow(p)` →
  `try file.readText(p)`, `file.text(p)` → `(try? file.readText(p))`, `file.remove(p);` → `try file.remove(p);`,
  `json.parseOrErr(s)` → `Result.of(() => try json.parse(s))`; the tasks — `yield Wait.Now` → `try yieldNow()`,
  `yield Wait.Sleep(ms)` → `try sleep(Duration.ofMillis(ms))`, `Coroutine<Wait>` → `void throws Cancelled`, and the
  `spawn`s and `run()` of a block a `TaskScope`, which waits as `run()` did; the text, iterators and collections —
  `fromInt(n)` → `f"{n}"`, `parseInt(s)` → `(try? int.parse(s))`, `isDigit(c)` → `c.isDigit()`, `fold(over(xs), 0, f)` →
  `xs.iter().fold(0, f)`, `range(a, b)` → `(a..b)`, `sortList(xs)` → `xs.asSlice().sort()`, `List<int>.empty()` →
  `.new()`, `xs.get(i)` → `xs[i]`, `m.set(k, v)` → `m.insert(k, v)`; what `std.option` and a `Result`'s methods did is
  said by hand; time, encoding, JSON, random numbers and the system — `nowMillis()` → `Instant.now().epochMillis()`,
  `d.plus(e)` → `(d + e)`, `hexEncode(b)` → `Hex.encode(b)`, `doc.field("n")` → `doc["n"]`, `serialize(v)` →
  `try encode(v)`, `shuffle(r, xs)` → `r.shuffle(xs.asSlice())`. What compiles and behaves otherwise, a seeded generator's
  sequence, is said with `LYR-MIG0602`. Streams, processes and sockets too — `stream.createOrThrow(p)` → `try File.create(p)`, `process.startOrThrow(p, a)` →
  `try Command { … }.spawn()`, `net.connectOrThrow(h, p)` → `try TcpStream.connect(SocketAddr { … })`, `net.Listener` →
  `TcpListener`; a read that now fills a buffer, `sendTo` and `receiveFrom` are said by hand. So do the rest of the library's functions,
  which a test now holds against the table: `padLeft(s, w)` → `s.padStart(w)`, `isNaN(x)` → `x.isNan()`, `formatHex(n)` →
  `f"{n:x}"`, `readLine()` → `(try? stdin().readLine()) ?? null`; `joinPath` and `parentDir` become `join` and `parent`, and what
  they do otherwise is said with `LYR-MIG0602`. `std.time` gained `Instant.ofEpochMillis(n)`, the
  inverse of `epochMillis()`, so a 4.6 call stays as it is. And what the migration of 4.6's own examples found: a module's name stays
  what the program calls it (`import std.io as console;`), `fn main(args: string[])` takes its arguments from `std.os`, a method that
  answers a public interface for a public type becomes `pub`, and a method of a class that writes `this` becomes `mut fn`; a written
  struct parameter, an enum that holds itself, a file without `main` and `extern "dotnet"` are said by hand.
- **`examples/` is Lyric 5**: each program is what `lyric fix --from-4` makes of its 4.6 form, and prints what 4.6 printed.
- **Every instance method is a value**: an interface's own, through its value or a type parameter, a generic type's on an
  instance, and `o?.m`, a `?fn(…)`. They gave `LYR-ICE0002`. A method only a call can bind is refused with `LYR-SEM0052`:
  a generic one, `c.convert`, and a block's with a parameter a call binds, `m.into`; a lambda that calls it is the value.
- **The language server answers a held hover after the diagnostics** it waited for, not before them.
- **`unused-import` no longer tells you to break the program**, and `lyric fix` no longer does it: it keeps the
  module where a method the file calls comes through a `pub import` of it, takes out an import when another one or
  the prelude brings the same blocks, and asks a reader before removing the one import that holds a conformance of
  another module's type and interface. A module import counts as used by the blocks it passes on.
- **`'File' has no member 'writeAll'` names the module to import** where a blanket block, or a block on a built-in
  shape, adds the member in a module of the program this one does not import.

- **`lyric fmt` writes two attributes as one group**, `@[A, B]`, as the design says, on every declaration and at the head of a module; it had kept them stacked. A header without a name is `module;`, no longer `module ;`.
- **Every list may end in a comma**, as the design says: type parameters and their bounds, type arguments, a function
  type's parameters, a variant's payload and an associated type's bound now take one too (`fn f<A, B,>(g: fn(int,) -> int)`).
  **A `;` alone is an empty statement**: it does nothing, and `lyric fmt` drops it. Both had been refused as parse errors.
  The grammar is written down as one EBNF in spec chapter 02, and every program of the suite is checked against it.
- **A jump out of a `defer` body is refused** (`LYR-SEM0236`): a `return` in it, and a `break` or
  `continue` that goes to a loop around the `defer`, were accepted. A loop inside the body keeps
  its own jumps, and a lambda there its `return`.
- **A type parameter's bound must be an interface, written once** (`LYR-SEM0078`):
  `<T :: [int]>`, a struct as a bound, and `<T :: [Display, Display]>` were accepted.
- **A coercion reaches through an optional**: a `?Circle` stands where a `?Shape` is expected,
  a `?int8` where a `?int` is; `null` stays `null`. Both were refused (`LYR-SEM0001`).
- **A selective import written twice is refused** (`LYR-RES0001`), as a qualified or an aliased
  one already was: `import std.io { println };` twice, or `{ println, println }`, was taken as an
  overload of itself.
- **The Book** has thirteen chapters more, after the first program: values and types, functions and
  closures, structs, classes and enums, patterns, errors, interfaces and generics, collections and
  iterators, modules and packages, tasks and coroutines, files, processes and the network, testing
  and tools — and two projects, a command-line tool and a server, which walk through
  `examples/logfilter` and `examples/jsonserver`, comptime and macros, and a chapter for readers
  coming from Lyric 4. Every snippet runs in the test suite, and the two example programs are the
  ones the suite builds and runs. A Book snippet or doc-test that declares a `macro` is a
  declaration, built beside an empty `main`.
- **`run -C <dir>` starts the program in `<dir>`**, as `cd <dir> && lyric run` does: a relative path
  the program opens — a game's assets beside its `src/` — is the directory's. It ran in the directory
  the toolchain was started in.
- **`I.m(this)` in a type's own `m` reaches the interface's default**, so an implementation can add
  to the default instead of repeating it; it called the implementation itself and overflowed the
  stack. Where the interface has no default, the call is `LYR-SEM0237`. **`++` and `--` take an
  integer only**: on a `float` they are `LYR-SEM0003`, with `+= 1.0` as the advice. **`x is A is B`
  is refused** (`LYR-PAR0059`) as `a < b < c` is. **`T.from(x)` through two bounds of one interface**,
  `T :: [From<int>, From<string>]`, is chosen by its argument, as on the type; it took the first
  bound. **`show<Signal>(.Red)`** reads the enum from the written type argument; it was `LYR-SEM0113`.
- **A hover no longer waits forever in a module opened after another of its package.** The
  language server took the editor's spelling of the file's URI (`file:///c%3A/…`) and its own
  (`file:///c:/…`) for two files, dropped the module's analysis as if the file had left the
  package, and every hover there showed "Loading…" until the next edit.
- **Macros work in the toolchain as it is installed.** The native `lyric5` expanded no macro: a
  site stayed where it was ("did not end after 32 rounds", `LYR-CT0007`) or the build stopped with
  an internal error. The expander reaches the syntax tree by reflection, and the trimmer of the
  native build had removed what it reaches; the tests run on .NET and never saw it. The CI now runs
  `examples/macros` with the published binary on every platform.
- **Several interfaces after `::` are joined with `&`** (design 03 TM7, spec 02 §1 rule 6):
  `struct Item :: Codable & Equatable`, `<T :: Ordered & Display>`, `class Dog :: Walker by legs &
  Named`. A list of types in brackets is a set — one of them, as in `throws [A, B]` — so
  `:: [I, J]` and `:: I, J` are `LYR-PAR0066`; one interface in brackets, `:: [I]`, stays. The
  formatter puts a chain too long for the line one to a line, with the `{` on its own.
  `lyric fix --from-4` joins Lyric 4's lists (rule S13).
- **Several thrown types bind a type parameter to their set** (design 03 TM10, spec 03 §9.1
  rule 9, 06 §8 rule 6): a generic call whose argument throws `[A, B]` throws `A` and `B`, not
  `Error`, so a clause for each covers it. `spawn` over such a body gives a
  `Task<int> throws [A, B]`, and that type can be written — `LYR-SEM0238` is retired; a coroutine
  of `throws [A, B]` is an `Iterator` whose `Error` is the set, and so are `map`, `filter` and the
  other adapters over two sources that throw differently. Where such a parameter is a value's
  type — the `Err` of a `Result<int, [A, B]>` — the value is an `Error`.
- **A codable enum's variant with named fields writes them by name**: `Rect { w: int, h: int }` is
  `{"Rect":{"w":2,"h":5}}` in JSON, and `Ring { r: int }` is `{"Ring":{"r":1}}`. It was a sequence,
  or the bare value for one field, as a positional payload still is (`{"Circle":3}`,
  `{"Pair":[4,6]}`). Data written before reads no longer for such a variant.
- **A type test can name a type parameter of the code around it.** `c: Column<T>`,
  `e is Column<T>` and `_ in [Column<T>, Cell<T>]` in a generic function or in a method of
  `class Store<T>` test each instance's own type: `Column<int>` in `pick<int>`. The checker accepted
  them and the build stopped with `LYR-ICE0002: this type argument`.
- **`try` in a macro's body is judged as the caller wrote it.** In `retry!(3) { result = try
  fetch(); }` the macro's own `try { … }` around the body made the caller's mark look doubled
  (`LYR-SEM0139`), though without the macro it is needed; a mark is counted against the program's
  own `try`s only. Where the caller does double a mark in such a body, the help takes the whole
  keyword out — it took the `t` alone (`result = ry fetch();`).
- **`sizeOf<T>()` and `alignOf<T>()` in `std.meta`**, the size and the alignment as C lays a type
  out; **`target.endian`** (`Endian`, in `std.os`) and **`profile.name`**; **`warn` and `note` in
  `std.syntax`**, a macro's warning (`LYR-MAC0002`, the lint `macro-warning`) and hint
  (`LYR-MAC0003`) beside its `error`. **A build reads its own profile after another**: the cached C
  of a program was keyed without the target's and the profile's facts, so a release build after a
  debug one of the same program took the debug build's `comptime` choices, `profile.debug`
  included, and skipped the IR optimizer.
- **`lyric lsp --version`** says the toolchain's version, the one the server's `initialize` answer
  gives, and starts no server: what an editor checks before it starts one. **A run of the C
  compiler, the archiver or the linker may take ten minutes** before it is stopped (`LYR-BLD0001`),
  not five: the standard library's tests took longer on a macOS runner in debug.
- **The language server says what an analysis does and how long it took.** The progress bar names
  the phase: parse, resolve, check, and the `comptime` sites with their count. An analysis after a
  file's first shows a bar too, once it has run for 0.75 s. The client's log gets a line for each
  analysis, `analysed app: N modules in … ms`, followed by each phase's time.
  **The check of every program is faster**: whether a block gives an interface is asked first of
  the block's interfaces, before its target is matched. In the check of `lyric-script` the phase
  went from 1.5 s to 1.1 s.
- **The names of an import's path answer hover and go to definition.** In
  `import stanza.platform.window { Platform }`, each name stands for the module its path names up to
  it: `window` shows `module stanza.platform.window` with the `//!` block that opens its file and
  jumps there. The alias of `import std.io as console` does the same. A package without a module of
  its own, such as `std`, shows `package std` and has nowhere to jump. A module's hover now carries
  its documentation wherever it is named, `io` in `io.println` included. **A doc block's sections
  stand three levels down in a hover**: `# Errors` shows as `#### Errors`, no larger than the
  signature above it. The text and `lyric doc` keep them as written, and a `#` in a code block
  stays.
- **`lyric fix` joins a list of interfaces with `&`** (`LYR-PAR0066`): `:: [Equatable, Debug]`
  becomes `:: Equatable & Debug`, in a constraint as well. Comments and line breaks stay as written,
  and so do `[I]` and a delegate's `by`. The editor offers the same change. Code written for Lyric 5
  before the rule needs one run. **Such a type keeps its conformances until then.** A declaration
  with a parse error that the parser reads as its safe fix writes it (`LYR-PAR0037`, `0064`,
  `0065`, `0066`) counted as unread: nothing was synthesized for it, and its other mistakes were
  kept back. A `struct V :: [Equatable, Debug]` had no `debug`, and every type that printed a `V`
  said so.
- **`--deny-warnings` denies the warnings, not every lint.** `warnings` names the lints that warn
  where it is read, so `-D warnings`, `--deny-warnings` and a profile's `denyWarnings` turn each
  warning into an error. A lint at `allow`, such as `missing-docs` or `int-literal-adapts`, stays
  silent. It named every lint: a package that checked without a warning failed with tens of
  thousands of errors under the switch. A lint raised to `warn` by `[lints]` or an attribute is
  denied with the others.
- **A package can ask for a development build**: `toolchain = "5.0.0-dev.20261119"` in `[package]`
  is met by the development build of that day or a later one, and by every release of 5.0.0 or
  after. An older development build refuses the package (`LYR-PKG0009`) or hands the command to an
  installed toolchain that meets the pin. At a terminal, the newest development build is offered.
  A pin of a version, `"5.0"`, still takes any development build of it.
- **A lambda inside a lambda may name `this`.** It captures the `this` the outer lambda captured: a
  class's reference, a struct's copy. The build stopped with an internal error (`LYR-ICE0001`,
  "lambda captures 'this' outside a method"); a `let self = this;` before the outer lambda was the
  way around it.
- **`embed` says why a file of a package from git is missing**: such a package holds its package
  content alone. Where the path is not part of that content, `LYR-CT0004` says so and names
  `[package] include`. It said only that it found no file, while the repository had it.
- **A finding in a module several programs share is said once.** `check` and `build` compile each
  `[[bin]]` of a package, and a finding in a module they share was said by each: 361 places in a
  package of eight programs were 2,247 findings. The command now says each finding once, counts
  its warning once on the last line, and `--max-errors` counts the command's errors, not each
  program's.
- **`lyric fmt` keeps a comment in a lambda handed to a method.** In `obj.each((x) => { // … })`
  and in `obj.each { x => // … }` the comment was dropped, and the trailing block then fitted on
  one line; with a free function it stayed. A single method call was printed as a chain of calls
  first, which took the comments, then again without them.
- **LSP IntelliSense 3.17, caches & shared libraries (M17–M18):** async LSP dispatcher with
  cancellation, checked stdlib caching across edits, `match`/interface quick-fix stubs, and import
  code actions; `--runtime shared` for building and linking shared runtime artifacts (`liblyric.so`,
  `liblyric.dylib`, `lyric.dll` + `lyric.lib`), `[lib] kind = ["static", "shared"]`, and `@Layout(C)`
  interface vtable exports.
- **Language ergonomics, imports & capability guards:** `?extern "C" fn(...)` struct fields and
  direct coercion of non-capturing Lyric functions/lambdas; `Ptr.of(&x)`, `Ptr.fromAddress`,
  `Ptr.address()`, `Ptr<T> :: Equatable & Hashable`, and `copyBytes`; symmetric numeric literal
  typing across binary/comparison/range operations; `if (let pat = expr) thenExpr else elseExpr`
  expressions; regular `fn` mutation of `this` on classes (`mut fn` stays required on structs);
  modernized `Closeable` defaulting `type Error :: [Error] = never`; grouped import trees
  (`import std { io { println }, path { stem } };`), `self.` package-root prefix, block-scoped
  `import` statements, and module capability guards via `@ForbidImport("...")` (`forbidden-import`,
  `LYR-SEM0239`, overridable with `@Allow("forbidden-import")`).
- **`std.term` raw mode and event decoder:** `TermSession` (`Closeable`) with automatic state
  restoration on exit, unwind, panic, or crash signals, `TermDecoder`, and typed `TermEvent` /
  `KeyEvent` / `MouseEvent` decoding.
- **Diagnostics polish, *The Lyric Book*, binary rename & build performance (M18):** tighter primary
  spans and secondary labels (including `lyric.toml` key spans and `@Allow` on `module;`), five-part
  *The Lyric Book* curriculum with verified runnable snippets and website download page, `lyric5`
  binary renamed to **`lyric`** across CLI/CI/tools (keeping `lyric5` lookup fallback), `--cc <compiler>`
  selection alongside Clang/GCC/`zig >= 0.14` compatibility, `--toolchain <version|local>`, cleaner
  single-`Toolchain` build status with `test`/`bench`/library reporting, memoized C header hashing,
  and deterministic 32-bucket generic instance C emission.

---

## v4.6.0 — never released

> **This version was never published.** The Lyric 4 line ended with **v4.5.0**. The state
> described below continues in [lyriclang/lyric-script](https://github.com/lyriclang/lyric-script),
> without the Lyric 5 migration warnings, which were reverted there and here.

**Patterns test and bind at every depth, expressions reach further, and the standard library
answers with values.** A minor: the bytecode format stays 4.0, and every 4.5 project still
builds — except where it relied on something that was silently wrong, which is the one list to
read before upgrading.

### Refused now, accepted before

Each of these compiled in 4.5 and gave an answer nobody asked for. They are listed first because
they are the only way this release can break a build.

- **`if (c) 1 else 2.5` is `LYR-SEM0016`.** The arms unified to `float` while the integer arm
  stayed an integer, so a release build printed `5e-324` — the bit pattern of `1` read as a
  double — and a debug build died in the verifier. §3.1 lists the contexts an unsuffixed literal
  adapts in and an arm is not one. `let q: float = if (c) 1 else 2.5;` is unchanged: with a
  context the arms check against it.
- **`x++` and `--x` on a `let` are `LYR-SEM0019`.** They write as much as they read, and the rule
  had only ever looked at assignments.
- **An assignment to a captured `let` inside a lambda, and inside the block arm of a `match`
  expression, is `LYR-SEM0019`.** Neither body was walked at all: the first reached the lowering,
  which threw an internal error; the second overwrote the binding at runtime.
- **A narrowing that an assignment ended stays ended.** `if (o != null) { if (c) { o = null; } o + 1 }`
  was accepted and panicked with `LYR-VM0007`; it is a type error now.
- **A destructuring initializer is a call site.** `let (a, b) = mayThrow();` in a function that
  declares nothing is `LYR-SEM0034` instead of reaching `LYR-VM0010` at runtime.
- **A visible extension beats an interface default** (§5.4). Where both offered a name, the
  default used to win; the resolution order the specification states now holds at run time too.
- **A parameter name binds once** (`LYR-RES0001`). `fn f(x: int, x: int)` compiled, the first
  parameter won every lookup, and the argument written for the second went nowhere — `f(1, 2)`
  returning `x` answered `1`. `_` is the deliberate non-name and may still repeat.

### Added — the language

- **Patterns test and bind at every depth.** Nested variant patterns, tuple patterns containing
  variants and literals, field patterns whose sub-pattern can fail (`Point { x = 3, y }`), and
  or-patterns that bind (`A(x) | B(x)`) all lower. The last two were documented implementation
  limits and are retired from §7.6.
- **Array patterns**: `[]`, `[a, b]`, `[first, ..]`, `[.., last]`, `[a, .., z]`, and a NAMED rest
  (`[first, ..rest]`) that binds the elements it covers as an array of their own — a copy, since
  the language has no slices.
- **`if let`, `while let` and `let … else`.** A pattern in a condition binds for the branch or the
  body; a refutable binding takes an `else` block that leaves the scope.
- **Patterns in a `for` head** (`for ((k, v) in pairs)`) and as lambda parameters.
- **Closure shorthand and trailing lambdas**: `x => x * 2`, and `xs.map { it * 2 }`, where a block
  after a call is its last argument and its one parameter is `it`.
- **A block arm of a `match` expression delivers a value through its TAIL** — an expression
  standing last without `;`.
- **`throw` is an expression** of type `never`, so it stands in the absent side of `??`, a branch
  of an `if` and an arm of a `match` without constraining the others.
- **Labels on loops**, with `break L` and `continue L`.
- **f-strings render a `Display` conformance.** `f"{p}"` on a conforming type calls `show()`
  instead of being `LYR-IR0001`.
- **`try` contributes to definite assignment**: a variable assigned in the body and in every
  catch that falls through counts as assigned after it.
- **`comptime e`** evaluates an expression while compiling — through the VM, with no capability
  and an instruction budget — and splices the result in as a constant.
- **`extern "dotnet" fn … = "Type::Method"`** binds a public static .NET method by reflection,
  with width-exact marshalling and a capability check.
- **Exhaustiveness names a WITNESS**: a missing case is reported as the pattern that reaches no
  arm rather than as a list.

### Added — the standard library

- **`std.result`** with `Result<T, E>` and the bridges `parseIntOrErr`, `textOrErr`, `parseOrErr`.
  A value, not a second error mechanism: `throws` stays the one way an error propagates.
- **Fourteen terminators as default methods on `Iterator`** — `count`, `any`, `all`, `none`,
  `find`, `position`, `fold`, `reduce`, `first`, `last`, `nth`, `toArray`, `forEach`, `countWhere`
  — and five adapters (`skipWhile`, `stepBy`, `dedupBy`, `inspect`, `zipWith`), so a chain no
  longer breaks at its end.
- **Containers**: `List.of`/`slice`/`map`/`filter`, `Map.keys`/`entries`/`getOrInsert`/`update`,
  `Set` helpers, `arrayOf`, `arrayFilled`, `groupBy`, `sortArray`, `sortListByKey`, `listRemove`.
- **`std.hash`** with SHA, MD and CRC digests plus `hashCombine` and `hashAll`.
- **Checked and saturating arithmetic**: `checkedAdd`/`Sub`/`Mul`/`Abs`, `saturatingAdd`/`Sub`/`Mul`.
- **Seven test assertions**: `assertNotEq`, `assertNull`, `assertNotNull`, `assertClose`,
  `assertLess`, `assertContains`, `fail`.
- **`std.io.file.modifiedMillis`**, `parseIntRadix`, `hexDecodeOrErr`, `option.orElse`.

### Fixed

- **A `do-while`'s jump target landed inside a handler's block range.** A `break` inside a `try`
  put the code after the loop under a handler that belongs inside it: a `throw` behind the loop
  was caught by the `catch` in its body and the loop ran forever. A `continue` had the same shape,
  and a `defer` body ran twice.
- **A monomorphized instance carried no module path**, so two modules declaring `fn twice<T>`
  shared one instance and one of them ran the other's body.
- **Variant construction lowered its payload raw**, so a struct payload shared its slot array with
  the value it was built from, and a `match` arm binding the whole subject aliased it.
- **A `defer` in an `if` body registered on the enclosing scope** and ran at the end of the
  function instead of the end of its own block.
- **A throwing `defer` body ran the scope's defers twice** on the fall-through path.
- **The methods of a generic enum were never lowered**, so calling one was `LYR-IR0001`.
- **A method could not be generic on top of its type.** `Box<int>.map<string>` takes its `T` from
  the receiver and its `U` from the call, and the lowering bound only the first, so every
  combinator with that shape — `Result<T, E>.map<U>`, `List<T>.map<U>`, `Iterator.toList` — was
  `LYR-IR0001`. It is why the standard library writes several of its combinators as free
  functions; those keep working, and the method form is now available to write. §8.4 states the
  rule, including which parameter wins when the two collide by name.
- **`parseInt` and `powInt` answered a wrapped number** where their `?int` return type promised
  `null`: `parseInt("99999999999999999999")` was `7766279631452241919`, `powInt(2, 64)` was `0`.
- **`trim` and `trimStart`/`trimEnd`/`isBlank` used two different notions of whitespace.**
- **A `Map` grew without bound under set/remove churn**: tombstones triggered a doubling and never
  a compaction.
- **`std.os.args()` answered the VM's arguments**, not the program's.
- **A name imported twice made a call ambiguous with itself.** Two `import m { f };` lines put one
  function into the overload set twice, and two copies of one function separate nothing: the call
  was `LYR-SEM0086`, with two identical notes pointing at one declaration.
- **A failed destructuring left its names undeclared**, so `let (a, b) = 5;` answered the real
  error and then "unknown identifier 'a'" and "unknown identifier 'b'" about its own consequence.
- **`--verbose` phase times were a hundred times too large on Linux.** Stopwatch ticks were read
  as `TimeSpan` ticks, which coincide on Windows and do not elsewhere; the total row underneath
  them was right all along, so the table contradicted itself.
- **`--json` did not cover argument errors.** A compile error came out as a document and an
  unknown option as a bare line, in a stream a caller is parsing.
- **`Random.nextIntRange` and `nextFloat` could fall below their lower bound**, because
  `absInt(int.min)` stays negative.
- **Two extension overloads on one type shared one name in the bytecode.** `extend Box { fn
  tell(n: int) … }` beside `fn tell(s: string)` — in one block or in two — both became
  `main.<extend>.Box.tell`, so a disassembly, a stack trace and a debugger could not tell the two
  apart, and neither could a reader of `lyrc lower`. Free functions and methods had carried an
  overload suffix since 3.0; extensions now do too. Programs without overloaded extensions keep
  the bytes they had.

### Changed

- The grammar (§2) describes the forms above. Seven of them were shipping without being in it.
- `LYR-IR0001` covers two constructs fewer; the appendix says which.
- **Three semantic errors moved out of `LYR-IR0001` into the checker**, where they reach
  `lyrc check`, which never lowers and therefore used to answer *ok* to programs `lyrc build`
  refuses. An initializer that omits a field with no default is `LYR-SEM0106` and names every
  missing field at once; `x == null` on a non-optional is `LYR-SEM0059`, beside the `null` pattern
  rule it mirrors; `x ?? y` and `x ??= y` on one are `LYR-SEM0005`, beside the force-unwrap they
  belong with. §12.1 keeps `IR0001` for valid Lyric, and none of the three is that — the note
  "this compiler version cannot lower it yet" promised a release that will never help. Inside a
  generic body all three stay legal, because only the instantiation can answer the question.
- **`LYR-SEM0052` no longer suggests what cannot be written.** It offered `'X { … }'` for every
  type there is — including `int { … }` for `let i = int;`. A struct or class gets the brace form,
  an enum gets one of its variants, and everything else gets no suggestion.
- **A lowering that gives up on a written type now names the type.** The message was "a
  non-primitive field type" wherever one failed — including at a method's RETURN type, where it
  described a field that was not in the program and sent the reader to the wrong line.
- **`LYRIC_VERIFY_IR=1` turns the IR verifier on in any build**, and `=0` off. It checks the
  compiler's own intermediate form twice per compile — once on what the lowering produced, once
  on what the optimizations left of it — and a finding is a compiler bug, so it aborts naming
  which of the two runs found it. `--verbose` shows the cost as its own `verify` row. It used to
  be a debug build's alone, which meant no automated run of this project verified anything; the
  extension-overload collision above is what it found on being switched on.

---

## v4.5.0 — 2026-09-22

**The project system.** A compile is one of two named profiles and the default is `debug`; a
build script names what it builds; a project builds, runs, packs, checks and tests without
anybody naming a file; and `lyric.json` says what the project is called, what it depends on and
which toolchain it needs.

### Added

- **Profiles.** A compile is one of two named shapes. `debug` runs no IR optimizations and keeps
  the source map and the debug info; `release` runs them and drops the debug info, keeping the
  source map. `lyrc`, `lyrbuild` and `lyrtest` take `--profile <name>`, `--release` and
  `--debug`, and `lyric run`, `lyric build` and `lyric pack` hand them through. Every field of a
  profile stays overridable, and a field flag wins: `--optimize`/`--no-optimize`,
  `--source-map`/`--no-source-map`, `--debug-info`/`--no-debug-info`. `LYRIC_PROFILE` names the
  default for a whole process, the `LYRIC_JIT` shape; a flag beats it.

- **`HostOptions.Profile`** in the embedding API. A host that ships sets `Profile.Release` beside
  `Compile = true`; left unset, a VM compiles the process default.

- **Four diagnostic switches on `lyrc`**, part of no profile: `--no-inline`,
  `--no-scalar-replacement`, `--no-devirtualize` and `--no-fusion`. Each takes one pass or the
  fused instruction forms out of an optimized build, for bisecting a finding down to the pass.

- **`lyrvm run --jit`**, the engine `HostOptions.Compile` opts into, from the command line.
  `lyric run app.lyr --jit` hands it through to the runtime.

- **`lyric.json` learns three keys.** `dependencies` maps a module path segment to the directory
  of another project; that project's own source root is where the segment's modules come from,
  its `nativeRoots` and `dependencies` come along, and the table is flat: one segment, one
  directory, for the whole program — two dependencies disagreeing are refused with both named,
  and your own entry pins the segment for everybody under you. `name` is the project's name, a
  module name. `toolchain` is the oldest toolchain that may build the project; an older one
  refuses with both numbers (`LYR-CLI0018`) instead of compiling against a language the project
  was not written for. All three are optional; a file without them means what it meant.

- **`HostOptions.DependencyRoots`**, the same table for a host compiling a project's scripts.

- **`std.build` names what it builds.** `executable(name, entry)` declares a program that lands
  as `out/<profile>/<name>.lyrbc`; `library(name, root)` checks every module under a root and
  writes nothing; `packed(app)` declares the packed form of an executable, landing as
  `out/<profile>/<name>` with the platform's suffix. An artifact is an ordinary object: its
  fields are the profile's four (`optimize`, `sourceMap`, `debugInfo`, `denyWarnings`), set one
  by one or all at once with `use(Profile.release())`, and `output` names where it lands
  outright. `Profile.selected()`, `Profile.debug()` and `Profile.release()` are the toolchain's
  table, asked rather than copied.

- **A build script takes options.** `option(name, help)` answers `-D name=value` (`null` when
  not given), `flag(name, help)` answers `-D name`; `lyric build --help` in a project lists
  them. A `-D` the script never asked about is refused with the ones it did (`LYR-CLI0003`).
  `--only <name>` builds one artifact; a name nobody declared is refused with the ones that
  were (`LYR-CLI0019`). A `pub fn after()` in the script runs once every artifact was written,
  and not otherwise.

- **The verbs take no file in a project.** `lyric run` builds the default artifact — the first
  executable the script declares — and runs it; `lyric run mktex` runs that one; `lyric pack`
  builds it in the release profile and packs it. An argument that is on disk or carries
  `.lyr`/`.lyrbc` is a file and goes to the compiler as before, and anything else is an
  artifact's name.

- **`lyric check` checks a whole project.** Without a file, or with a directory, the source
  root is read as one compilation and the test root as a second one that imports it — a test
  calling a function that was renamed is a question no per-file check can answer. `lyrc check`
  takes the same directory.

- **`lyric test --filter <text>`** runs the tests whose `module.function` contains the text.
  A filter that matches nothing is an error, because a green run of nothing is worse.

- **A project builds without a script.** `lyric build` in a directory without a `build.lyr`
  compiles `main.lyr` under the source root into `out/<profile>/<name>.lyrbc`, named after the
  project (`lyric.json`'s `name`, or the directory); a source root without a `main.lyr` is a
  library and is checked as a whole. Neither is `LYR-CLI0011`, naming both ways.

### Changed

- **`lyric new` writes a `tests/` directory** with one test in it, and the app template gains a
  module beside `main.lyr` for that test to import: a scaffold whose shape is the shape a
  project keeps. `lyric test` runs it straight away.

- **Build artifacts land under `out/<profile>/`.** `lyric new`'s app builds to
  `out/debug/<name>.lyrbc`, and `lyric build --release` to `out/release/`, so the two shapes
  never overwrite each other. A script that wants the old layout sets `output` on the artifact.

- **`addExecutable(entry, output)` is deprecated** (`LYR-SEM0076`, kept until 5.0). It still
  builds, named after the output's stem; the new spelling is `executable(name, entry)` with
  `output` set when the derivation is not wanted. The old arguments in the new call are refused
  at the call with a message saying which way round they go. Its one setter,
  `app.sourceMap(false)`, is the field now — `app.sourceMap = false` — and a script calling the
  method gets a compile error at the call: a field and a method cannot share the name, and the
  field is the one the other three options have.


- **`lyric build`, `lyric run`, `lyric check`, `lyric test`, the REPL and the embedding API
  compile the debug profile by default.** Before, every compile ran the optimizations and kept
  the names, the shape `--release --debug-info` produces now. `lyric pack` compiles the release
  profile by default. The measurement behind the change, on this interpreter (`tools/Bench`,
  Release configuration, both shapes in one session):

  | shape | release | debug |
  |---|---:|---:|
  | struct built and added per iteration (`construct_call`) | 55 ns | 141 ns |
  | `for-in` over a range | 73 ns | 117 ns |
  | `for-in` over an array | 154 ns | 140 ns |
  | `Set.iter()` loop | 409 ns | 351 ns |
  | one call per iteration | 64 ns | 65 ns |
  | the standard library's test suite | 3.96 s | 3.45 s |

  A backtrace from a default build names every frame, small callees included; the release
  profile still splices them away.

- **Every tool refuses an option it does not know** (`LYR-CLI0003`, exit code 2). `lyrc` and
  `lyrvm` used to overlook one in silence, so `lyric run app.lyr --grant none` sent `--grant` to
  the compiler, which ignored it, and the program ran with every capability.

### Fixed

- **The standard library's own tests are checked for warnings again.** The repository holds
  every Lyric file it tracks to complete diagnostic silence, and the sixteen files under
  `stdlib-tests/` were exempt by accident for as long as the rule has existed — the check that
  routes a standard library module through an importing probe matched them on their path's
  prefix. Three findings fell out of it at once, all cleaned: two unused imports and an unused
  loop variable.

- **`lyric test` could not find `lyrtest`** in a source build: the test runner was the one tool
  the driver's output directory did not get a copy of. The release archive always carried it,
  so the failure was a developer's, which is why nothing caught it.

## v4.4.1 — 2026-09-04

**Round 1 of the sweep after M36.** Two findings, both older than the feature that surfaced them.

### Fixed

- **A pattern may no longer bind the same name twice** (`LYR-SEM0097`). `P { n, n }`,
  `P { n = x, m = x }` and `E.B(x, x)` each name one binding twice, and the second was **dropped
  in silence**: `P { n = 7, m = 9 }` matched against `P { n = x, m = x }` answered `7`. The mirror
  image had always been refused — `LYR-SEM0070` for a duplicate field in an initializer — so one
  brace list answered the same question two ways depending on whether you were constructing or
  destructuring.

  Shadowing a name from an enclosing scope is untouched, and so is an or-pattern, whose
  alternatives are required to repeat the same names.

- **An or-pattern that binds is refused by name.** `E.A(x) | E.B(x)` never lowered: each
  alternative is a branch of its own and would have to bind on its own path, while the binding
  step runs once for the whole pattern. It said nothing about that, so the first *use* of a bound
  name failed as `reference to 'x'` — a message about a name that only looks undeclared. An
  or-pattern that binds nothing, which is what the form is usually for, is unaffected.

## v4.4.0 — 2026-09-04

**Pattern matching becomes complete.** Two forms the grammar always admitted, the checker always
accepted, and the lowering never built. Both are additive: every program that compiled before
compiles unchanged, and the bytecode format is untouched.

### Added

- **A `match` takes a struct or a class apart.**

  ```lyr
  struct Point { x: int, y: int }

  fn sum(p: Point): int {
      return match (p) {
          Point { x, y } => x + y,
      };
  }
  ```

  It tests nothing — the value is already of that type — so one arm covers the whole `match`.
  `Point { x = across }` binds under a name of your own, `_` in a field's place skips the field,
  and a field left out is not read at all. A bound field is a **copy**, exactly as `let x = p.x;`
  is.

  A field pattern only binds: writing a test into one (`Point { x = 3 }`) is refused, and the
  refusal names the field it sits on.

- **A `match` over an optional enum takes both states.**

  ```lyr
  fn area(s: ?Shape): int {
      return match (s) {
          null                => -1,
          Shape.Dot           => 0,
          Shape.Rect { w, h } => w * h,
      };
  }
  ```

  Presence is settled before any variant is examined, because the tag lives inside the optional —
  and that changes nothing about which arm answers: the arms are tried in the order they were
  written, wherever the `null` arm stands among them.

  Before this, both forms failed at compile time with `LYR-IR0001`. Nothing that worked has
  changed.

## v4.3.6 — 2026-09-04

**Round 8 of the sweep.** One finding, and it is a sentence I wrote in 4.3.5 that was not true.

### Fixed

- **Disposing a VM now frees a guest that is only sleeping.** A task can be waiting in three
  ways. A descriptor wait ends because `Dispose` closes the descriptor under it, and an interrupt
  wait because a disposed VM answers it — but a deadline was a plain sleep, which nothing
  interrupts. So "disposing gives the thread back", which guide 14 has promised since 4.3.5, held
  for two waits out of three: measured, a task that asked for 20 000 ms held the host's thread for
  19 845 ms after its VM was gone. It waits on the VM's own signal now — 6 ms in the same
  measurement — and guide 14 names all three waits rather than the two that happened to work.

  A guest sleeping is exactly the hung script a host has no other way to stop, so this was the
  case the contract exists for, missing for the second round running.

## v4.3.5 — 2026-09-04

**Round 7 of the sweep.** Three findings: one is round 6's own, and two are the ownership rule of
4.3.0 meeting tools nobody had checked against it.

### Fixed

- **A task that re-parks on `Wait.Interrupt` ends when the VM is disposed, instead of spinning.**
  4.3.4 taught a disposed VM to answer that wait the way an interrupt does, so shutdown code gets
  to run. A "wait for quit" loop asks again — and was handed that same answer for ever: measured
  at 508 896 turns in five seconds on a saturated core. That is a HOT hang where the bug before it
  was a quiet one. The wake is delivered once now; the next ask panics with the sentence this
  native already uses for a wait nothing can end, which here is true in the strongest form.

- **A handle one test file leaks no longer reaches the next.** `lyrtest` promises a fresh instance
  per test, and it delivers one — but a file, socket or child belongs to the VM, and the runner
  used ONE VM for the whole run. Measured: a test that opened a file and did not close it made a
  test in another file fail to write that file. One VM per test file now, which costs nothing
  measurable because the module is compiled once either way.

  Two tests in one file still share a VM, and guide 20 says so rather than leaving it to be
  discovered. Closing that half needs either a VM per test — about twelve times the compilation —
  or a way to release a VM's handles without ending it.

- **`lyrbuild` disposes the VM its build script ran in**, so a script that leaves a file open no
  longer holds it until the process ends.

## v4.3.4 — 2026-09-04

**Round 6 of the sweep**, aimed at what round 5 built. Two findings in it, both mine, and one
older one found while checking that round 5 had broken nothing.

### Fixed

- **Disposing a VM now frees a guest parked on `Wait.Interrupt`.** It did not, and the reason it
  looked like it did is the point: a guest waiting on a SOCKET is woken because `Dispose` closes
  the socket under its select. A guest parked on the interrupt holds no descriptor, so nothing
  woke it — the host's thread was gone for good while `Dispose` returned in a millisecond and
  reported success. "Disposing frees a parked guest" was true by accident, for the parks that
  happened to hold a handle.

  A disposed VM now answers that wait the way an interrupt does: every parked task wakes, the run
  drains, and the call returns. `Wait.Interrupt` is the language's "you are being asked to stop",
  which makes it the honest answer for a VM that is ending — and it is the documented shutdown
  shape, so it was the case the contract exists for that did not work.

- **A disposed VM no longer leaves Ctrl+C swallowed for the whole process.** The interrupt
  listening count moves on transitions, and the poll that moves it read and updated it outside
  the lock `Dispose` uses to read the same flag. A raise landing between the two adds a listener
  that nothing ever subtracts, and while that count is above zero the Ctrl+C handler cancels the
  signal — on behalf of a VM that no longer exists. The transition is one step now, and a
  disposed VM does not arm at all.

- **The wake that frees a parked guest is no longer discarded.** The poll resets the interrupt
  event just before waiting on it, and re-reads the pending flag afterwards for exactly that
  reason. The disposed flag was checked only once, at the top — so a `Dispose` landing between
  that check and the reset had its wake wiped, and the guest waited on an event nobody would set
  again. It is re-read after the reset now, like the pending flag beside it.

  *`v4.3.3` was tagged and published nothing: the release gate ran the suite on Windows and the
  parked-guest test hung there. This release is that content plus the fix. No download carries
  `4.3.3`.*

- **A variant pattern over an OPTIONAL enum stops calling it a non-enum.**
  `match (e) { null => …, E.A => … }` on a `?E` is refused by the lowering, which is unchanged —
  but it said "a match over a non-enum", sending the reader to look for a mistake in the type
  rather than at the missing lowering. It now names the optional and says what to do:
  `narrow it first, then match the value`. Matching an optional with a binding arm is unaffected.

## v4.3.2 — 2026-09-03

**Round 5 of the sweep**, aimed at 4.3's ownership rebuild and at the specification's own
sentences. Four findings in the toolchain and two in the documents; the heaviest is again in what
the release before it built.

### Fixed

- **Disposing a VM while its guest is still running no longer throws, and strands nothing.**

  A host may do this, and for one case it is the only thing it can do: a guest parked in a
  blocking wait is out of reach of an `ExecutionBudget`, which runs on the guest's own thread.
  4.3.0 moved the descriptor tables to the VM and left them plain dictionaries, so that host got
  two wrong answers instead. Measured over 60 rounds: `Dispose` threw
  `InvalidOperationException` out of its own enumeration 53 times, and 55 rounds left a handle
  stranded past a second `Dispose` — two of them with no exception at all, which is a handle
  published into a table `Dispose` had already emptied.

  The tables take a lock, and acquisition publishes under it: if the VM went while a file or
  socket was being opened, the call closes what it opened and answers its own "could not", the
  same refusal it gives when the VM was already disposed.

- **A disposed VM no longer hands the host a raw `SocketException`.** The descriptors under
  `poll`'s select are closed by `Dispose`, and the select throws when they are. Nothing caught
  it, so a host that disposed a parked VM got a `System.Net.Sockets` failure in the platform's
  own language, across an API whose every other failure is a `ScriptException`. The wait now
  ends with the clock alone: the next turn finds those descriptors gone and the reads give the
  waiter the ordinary failure they always gave.

- **Destructuring a struct in a `match` says so instead of blaming a name.** The form is
  sema-complete — field types bound, irrefutability computed — and the lowering half was never
  built. It did not say that: the bindings were simply not emitted, so the first USE of one
  failed as `reference to 'x' (only parameters, locals and constants)`, a message about a name
  that only looks undeclared. It is now `LYR-IR0001: destructuring a struct or class in a match`.
  Enum destructuring is untouched — it is the form the specification gives meaning to.

- **The debug adapter refuses a second `launch`** instead of overwriting its session and
  stranding the first debuggee's sockets, children and files. No client should send one; that is
  why the adapter must not be the one to leak when it happens.

### Documentation

- **The specification stopped contradicting itself.** `spec/02-grammar.md` §3.5 said an
  interface's parent list "holds at most one entry" — false since 2.16, and said the other way
  round in §5.2 of the same document, in the conformance suite, and in the compiler's own
  comment. Corrected upstream (`lyriclang/lyric-spec#30`) and mirrored here. No rule changed and
  no case moved, so the suite pin stays at 4.0.

- **The README stopped promising the REPL forgets.** It said "declarations persist across
  entries; statements run once". What persists is the declaration, and the session re-runs
  everything it has accumulated on every entry — so a declaration whose initializer has an
  effect repeats that effect once per entry. Measured: four entries, four executions.

## v4.3.1 — 2026-08-27

**Round 4 of the sweep, aimed at what 4.3.0 rebuilt.** Two findings, and both are 4.3.0's own.

### Fixed

- **A disposed VM no longer opens handles it will never release.** `Dispose` returns early the
  second time, so anything a script acquired AFTER the first call was skipped — the fix for a
  leak had a leak in it, reachable by calling into a VM after disposing it.

  A disposed VM now keeps INTERPRETING but opens nothing: a file, a socket or a child process
  answers the ordinary "could not" of that operation, which a script already handles like any
  other I/O failure. Pure code still runs, because it holds nothing and stopping it would be a
  second and stranger failure mode.

  This also replaces the sentence 4.3.0 shipped. It said calling into a disposed VM was "not
  defined"; undefined behaviour is not an answer a sandbox may give, and now it is defined.

- **The toolchain's own registry owners dispose.** 4.3.0 made the registry disposable and wired
  only `LangVm`. Four places create one directly and did not: `lyric run`'s host, its bind-only
  path, the REPL and the debug adapter.

  **The REPL was the one that mattered.** It creates a registry per ENTRY and re-runs its
  accumulated declarations every time, so an entry that opens a file opened it again — and each
  evaluation stranded the previous one's handles for the whole session. The debug adapter is the
  same shape one level up: an editor keeps one adapter across many runs, and a debugged program's
  sockets and files accumulated in it. Attached rather than launched, nothing is released — the
  registry is the host's, exactly as the controller only detaches.

## v4.3.0 — 2026-08-27

**A VM owns what its scripts open.** The heaviest finding of the 4.2 sweep, fixed.

### Added

- **`LangVm` is `IDisposable`, and disposing it closes every socket, child process and file its
  scripts left open.**

  ```csharp
  using var vm = new LangVm(new HostOptions { Capabilities = Capability.FileAccess });
  // leaving the block closes whatever the script still held
  ```

  A script has no obligation to close what it opens: it may be stopped by an `ExecutionBudget`,
  it may panic, or it may simply return with a handle in hand. Until now those handles were held
  per THREAD, so neither dropping the VM nor collecting it released them — a host that stopped an
  untrusted script was left holding its resources, and on Windows a file the script opened stayed
  locked. That was the half of the sandbox a host could not work around.

- **Two VMs never share a descriptor**, on one thread or on several. The tables belong to the VM,
  so which thread opened a handle no longer decides who owns it, and disposing one VM cannot
  touch another's. The two-VMs-on-two-threads case is a deterministic test now rather than a
  timing argument.

### Changed

- **A child process is DISOWNED, not killed, when a VM is disposed** — what `std.process.close`
  already does by hand. Releasing a handle automatically must not mean more than releasing it by
  hand; kill it from the script, or hold the pid in the host.

### Deliberately unchanged

- **There is no finalizer.** A VM that is merely dropped keeps its handles until the process
  ends. A finalizer here would run against `Socket`, `FileStream` and `Process` objects that have
  their own, in an order nobody controls — a half answer that hides the case instead of closing
  it. Guide 14 says so plainly instead.
- **The interrupt SIGNAL stays process-wide** — the handler, the pending signal, the listening
  count and the self-pipe. Only the programmatic `interrupt()` and the listening flag became
  per-VM, which is what they had always meant; they were per-thread standing in for it.

## v4.2.3 — 2026-08-27

**Round 3 of the sweep.** No behaviour changed: two gaps the earlier rounds named are now pinned
by tests, one sentence of the 4.2.1 notes is corrected, and the heaviest finding is recorded
rather than fixed.

### Documentation

- **A correction to the v4.2.1 notes.** They said the zero-`max` pins live in the CLI suite
  "because a panic ends the program the lyrtest runner is running". That is not true: `lyrtest`
  runs each test in a fresh instance, reports a panic as a FAIL with its backtrace — including
  one raised deep under the scheduler — and carries on. The real reason is that `std.test` has no
  expect-a-panic assertion, so a panic can only ever be a red test there.

### Testing

- **Two questions the sweep had answered with prose are answered with pins.** A host granted only
  `fileAccess` cannot run a `std.io.stream` script — the refusal comes by the time it runs, not at
  compile time — and an `ExecutionBudget` does reach inside a task that is waiting on a file,
  stopping the drain with `LYR-CAP0002` rather than letting it wait its way out of the budget.

### Known, not fixed

- **A guest's OS handles outlive the guest.** A file opened through `std.io.stream` and not closed
  stays open for the lifetime of the thread — measured surviving a budget stop, a guest panic, an
  ordinary return, and the VM being garbage collected. `std.io.net`'s sockets and `std.process`'s
  children have the same shape since 4.0; a locked file merely makes it visible. A host that stops
  an untrusted script is therefore left holding handles the guest opened. The fix is per-instance
  resource ownership rather than per-thread, which is a design decision; it is recorded in
  `STATUS.md` under §Still open.

## v4.2.2 — 2026-08-27

**Round 2 of the sweep.** One diagnostic fixed, one limit documented, and two language questions
recorded rather than answered — deciding them is not a sweep's job.

### Fixed

- **A diagnostic no longer tells you to wait for a newer compiler when your program is simply
  wrong.** `x == null`, `x ?? y` and `x ??= y` on a value that is not optional reported
  `LYR-IR0001` with the note *"this compiler version cannot lower it yet"*. No version will lower
  it — there is nothing to lower — so the note sent a reader looking for a release that will never
  help. It now reads *"a value of this type is never null"*.

  **The check itself stays in the lowering, and that is correct**: a generic body may write
  `x == null` or `x ?? y` over a `T` that IS instantiated with an optional, and only
  monomorphization knows. The code stays `LYR-IR0001` — codes are stable identifiers, and
  `LYR-IR0002..0010` stay free by decision. Only the aside changed, and only at the six sites
  where the default category was false.

### Documentation

- **An f-string interpolation holds a scalar, and the guide now says so.** `f"{p}"` on a struct
  is refused even when the type conforms to `Display`, while `println(p)` works through the
  constraint. v4.1.0 made that gap felt rather than created it, by giving `Instant` and `Duration`
  a `Display`; guide 2 and guide 13 now state the limit and show `.show()` as the way through.

### Probed and clean

Round 1's own fix re-checked: the guard's panic is NOT catchable as an `IoError`, and a computed
`max` walking down to exactly one still reads. Beyond that: a `LineReader` walked inside a
coroutine that is itself pulled from a task — a chain in a chain, with the file read at the bottom
yielding past the inner chain to the scheduler; the same walk through `map` and `filter`; one
handle used across two separate `run()` calls; fifty queued writes all landing; and the time types
carried through a coroutine by value.

## v4.2.1 — 2026-08-27

**The sweep after 4.1.0 and 4.2.0.** Ten probe groups against what the two releases added; one
real finding, fixed failing-test-first, and it turned out to be older and wider than the release
that surfaced it.

### Fixed

- **A `readSome` of zero or fewer bytes no longer returns one byte.** The natives clamped `max`
  into `[1, 1MB]`, so asking for nothing handed back a byte nobody asked for. A caller computing
  a remaining-byte count — the length-prefixed frame reader `std.bytes` exists for — silently
  over-consumed its stream at the moment the count reached zero.

  Four entry points, across three modules: `std.io.net.readSome` and `std.io.net.receiveFrom`,
  `std.process.readSomeOut`/`readSomeErr`, and `std.io.stream.readSome`. **Only the last is new
  in 4.2** — the other three have behaved this way since 4.0.

  **The datagram case was the worst.** `receiveFrom` cuts a payload to `max` and drops the
  remainder, so `receiveFrom(s, 0)` kept one byte and threw the packet away.

  A non-positive `max` now panics, which is the convention `string.substring` and
  `std.bytes.slice` already follow for an argument that has no sensible answer. There is no
  value to return instead: an empty array already means EOF, and `null` already means a failure
  with a reason behind it. `max` of one is unchanged and still reads one byte.

### Probed and clean

Worth not re-running: two tasks sharing one handle (300 of 300 bytes, both finish); a 200 000-byte
line and a CRLF pair split across the 64 KB refill boundary (exact); 2 000 open/close rounds with
no descriptor leak; a directory opened as a file, and a write to a read-only handle, both refused
with the twin naming why; `close` while a read is outstanding — the 4.0 sweep's crash class — which
answers `null` rather than taking the process down; reads after EOF staying empty; `create`
truncating; the time conformances at both ends of `int`, including `sortList`, `Set` and `Map`;
the whole stdlib suite under `LYRIC_JIT=1`; and a packed executable.

## v4.2.0 — 2026-08-27

**Open files, read and written in pieces, inside tasks** — and a scheduler bug the feature's own
test exposed. Additive: nothing was deprecated or removed, and no existing program changes
meaning.

### Added

- **`std.io.stream` — a file HANDLE, and it waits without blocking the thread.** `std.io.file`
  reads a file in one call and holds the thread while it does. That is right for a config file
  and wrong for two things: a file too large to hold, and a program with tasks, where one
  blocking read stalls every other task.

  ```lyr
  let f = stream.open(path)!;
  let reader = stream.lineReader(f);
  while (true) {
      let line = reader.next();
      if (line == null) { break; }
      // …
  }
  stream.close(f);
  ```

  `open`, `create`, `openAppend`, `readSome`, `write`, `close`, each with its `OrThrow` twin per
  §9.0. `readSome` speaks the 2.14 three truths — bytes are bytes, an EMPTY array is the end of
  the file, `null` is a failure. The waiting happens INSIDE the module, so no signature says
  "waits", exactly as in `std.io.net` and `std.process`.

  **`write` answers the OUTCOME, not the handover**, which is the difference to `std.process`:
  a queued write cannot report a full disk at the call, and for a file that is the answer that
  matters.

- **`LineReader`, an `Iterator<string>` over an open file.** Terminators removed, CRLF and LF
  alike, a last line without a terminator still a line. The adapters chain onto it, and every
  step yields through the read beneath it — the first place the standard library itself uses
  what 4.0's dynamic yield bought.

  The iterator protocol spends `null` on "the end", so a read failure and the end of the file
  look the same from `next()`. `failed()` tells them apart after the walk.

- **These forms need a running `std.task.run()`.** They yield, and a yield outside a running
  coroutine panics. `open` and `close` work anywhere; outside a scheduler, `std.io.file`'s
  whole-file forms are unchanged and remain the answer.

- **It is its own module because of the capability, and that is the whole reason.** Waiting means
  importing `std.task`, which carries `osAccess`, and a module requires the union of what it
  imports. Putting the handle beside `text` would have made every program that reads a config
  file demand `osAccess` as well — measured at 0x1 before and 0x5 after, on a program that only
  calls `text`. It is the `std.io.path` split of 4.0 in the other direction: a path costs no
  capability and moved out, a handle costs an extra one and stays out.

### Fixed

- **A task yielding `Wait.Now` in a loop no longer starves every other kind of wait.**
  `std.task.run` reached its poll only with an EMPTY run queue, and the poll is the one place a
  descriptor or a deadline is ever looked at. So one spinning task meant a `Wait.Sleep` never
  woke and a `Wait.Readable` never fired — for as long as the spinner ran.

  This is a bug in 4.0's scheduler, not in the new module; it affects `std.io.net` and
  `std.process` exactly as much. Nothing caught it because no test mixed a spinner with a
  waiter for longer than a single round. The fix polls with a zero timeout when a task is
  runnable and blocks only when none is, so a runnable task still runs first and a waiter is
  still looked at every round. Pinned in `task_tests` with a 5ms sleeper beside a bounded
  spinner — the bound is the assertion, because without the fix the loop never ends.

## v4.1.0 — 2026-08-27

**`Instant` and `Duration` join the library's conformances.** Additive: no existing program
changes meaning, and nothing was deprecated or removed.

### Added

- **`Instant` and `Duration` conform to `Equatable`, `Ordered`, `Hashable` and `Display`.**
  Every other value type in the library has carried these; the two time types never did, so
  comparing two instants meant unwrapping both to `epochMillis()`, sorting a `List<Instant>`
  was not possible at all, and neither type could be printed or used as a `Map` key.

  ```lyr
  if (started < finished) {              // Ordered
      println(finished.since(started));  // Display -> "3500ms"
  }
  sortList(stamps);                      // the reason Ordered is on the type
  seen.set(finished, "done");            // Hashable
  ```

  `Instant.show()` is the text `iso()` writes — the one textual form the type has.
  `Duration.show()` is the millisecond count with its unit (`3500ms`, `-500ms`), NOT a scaled
  `3.5s`: the type counts whole milliseconds, and a rendering that divides them promises a
  precision the value does not carry.

  `compare` is three comparisons rather than a subtraction of the two fields. Two instants far
  enough apart overflow that subtraction and it answers with the opposite sign.

  **`+` and `-` did not arrive with them.** `plus`, `minus` and `since` are methods, and an
  operator beside them would be a second way to write one calculation; `Instant - Instant` is a
  `Duration` besides, which the homogeneous operator interfaces do not express.

## v4.0.1 — 2026-08-27

**The sweep after 4.0.0.** Eight probes against what the major added; four real findings, all
fixed failing-test-first. Nothing in the language or the format changed.

### Fixed

- **A read of a CLOSED socket no longer crashes the process.** `netReadReady` answered "no
  bytes" for a descriptor the table does not know without recording a reason, so the previous
  call's would-block stood and `readSome` went back to the scheduler to wait on a descriptor
  nothing could ever ready. `poll` then selected on a list that resolved to nothing, and
  `Socket.Select` threw — an unhandled host exception, printed as a .NET stack trace, which is
  precisely what the panic doctrine exists to prevent. Now: an unresolvable descriptor is a
  recorded failure (so the silent form answers `null` and the twin names it), and `poll` names
  a dead descriptor READY at once — the convention an errored socket already followed, since
  the wake exists so the next read can tell the waiter what happened.
- **An import used through its SECOND overload is no longer reported as unused**
  (`LYR-SEM0072`). Importing a name brings the whole set, but the accounting looked only at
  its first member — so `import std.io.net { bind, localPort, close };` warned about names the
  file demonstrably calls, and under `--deny-warnings` that breaks a build for correct code.
- **One VM's `interrupt()` no longer reaches another VM's tasks.** The pending flag was
  process-wide, while the socket table beside it is per-thread for exactly the opposite
  reason. The SIGNAL stays process-wide — SIGINT means the process — but the programmatic
  raise is now per VM.
- **A second VM no longer clears the first one's interrupt listening.** The flag was assigned
  on every poll, so a VM without a parked task turned Ctrl+C back into a process kill while
  another VM was waiting for it. Listening is counted now, and the count moves on transitions.
- **A sleep beyond ~292 million years no longer waits forever.** The millisecond-to-microsecond
  conversion overflowed into a negative number, which `Select` reads as "no deadline"; the
  clamp now happens before the multiplication.

## v4.0.0 — 2026-08-27

The major (the basket is `lyric#121`, decided 2026-08-25 and delivered whole). One sentence
carries it: **`yield` works from any call depth, and everything the standard library waits
for is built on that.** Coroutines became stackful, `std.task` turned them into cooperative
tasks, and TCP, UDP, child processes and Ctrl+C are all "a task yields a `Wait`" — no async
syntax, no threads, no second mechanism. Every language rule landed spec-first
(`lyric-spec#26`–`#28`); format 3.6 → 4.0; a 4.0 runtime runs every 3.x module unchanged, a
3.x runtime rejects 4.0 modules — which is the correct answer.

### Added

- **Stackful coroutines.** A coroutine is a chain of captured frames, and `yield` works from
  ANY call depth beneath a running `resume` — a helper can wait so its callers do not have to,
  with no marker on any signature. `yield` is legal in every function; its failures are
  PANICS, the dynamic half of the rule: no running resume, a value whose type is not the
  running chain's element type, a native or JIT-compiled frame between yield and resume
  (Lua's C-boundary rule), and `resume` of a coroutine that is already running. Inside a
  coroutine body the static check stays. Format 3.6 → 4.0: three opcodes (`mkcoro`,
  `resume`, `yield`); a 4.0 runtime runs every 3.x module unchanged, a 3.x runtime rejects
  4.0 modules.

- **`std.collections.Deque<T>`** — the double-ended queue: `pushFront`/`pushBack`,
  `popFront`/`popBack`, `peekFront`/`peekBack`, `length`, `isEmpty`, `clear`, all O(1) ends
  over one ring. A pop or peek answers `?T` and `null` means "empty" — the whole truth, so no
  throwing twin. Deliberately without iteration: a queue is drained, not walked. Written in
  Lyric, like the rest of the collections.

- **`std.task`** — cooperative tasks over coroutine chains, the scheduler written in Lyric.
  A task is a `Coroutine<Wait>`; `Wait` says what it waits for (`Now`, `Sleep(ms)`,
  `Readable(fd)`/`Writable(fd)` for `std.io.net`'s descriptors, `Interrupt` for Ctrl+C or the
  programmatic `interrupt()` — while a task is parked there, the signal wakes the scheduler
  instead of killing the process, one interrupt wakes every parked task, and a run left with
  only Interrupt tasks waits for it quietly). `spawn` enqueues, `run()` drives everything to its
  end — round-robin when ready, blocking in the module's ONE native (`poll`, time and
  readiness in one answer) when not. Sleepers wake in deadline order even when one poll
  covers several overdue deadlines; ties wake in spawn order. The waiting composes through
  helpers with no marker on any signature — what stackful coroutines were for. `spawn` takes
  the non-throwing type: a task settles its own errors. Carries `osAccess`.

- **`std.io.net`** — TCP for tasks, and the `networkAccess` bit reserved since 1.x finally
  gates something. `listen`/`accept`, `connect`, `readSome`/`write`, `close`, with opaque
  `Listener`/`Socket` handles; every waiting form yields to the scheduler inside the module,
  so a server is straight-line code in a task. Silent forms answer whether; `OrThrow` twins
  say why (`IoErrorKind` gains `ConnectionRefused` and `AddressInUse`). `readSome`: bytes are
  bytes, an empty array is EOF, `null` is a failure. `std.task.poll`'s descriptor half is
  real now — select over the module's sockets, an errored socket reporting as readable.
  And UDP: `bind` a `UdpSocket`, `sendTo` one datagram (whole or not at all, no delivery
  promise — that is UDP), `receiveFrom` waits and answers a `Packet` — payload plus sender,
  the address a reply's `sendTo` takes. UDP has no EOF, so an empty payload is a real
  packet; `localPort` and `close` are the same names TCP uses, chosen by the handle.

- **`std.process`** — child processes for tasks, behind `processAccess`, the FIFTH capability
  bit and the first new one since 1.0: starting programs is a new power, not an `osAccess`
  refinement, so a host that granted environment questions has not thereby agreed to it.
  `start`/`startOrThrow` (opaque `Child`), `readSomeOut`/`readSomeErr` speaking `readSome`'s
  three truths, queued `write` to stdin with `closeStdin` as the filter's EOF, `wait` for the
  exit code, `kill`, `close`. Every waiting form yields to the scheduler through the child's
  notify descriptor — the host pumps the streams and posts a datagram per event, so a child is
  just another thing `poll` watches.

- **`std.random.secureRandom`** — `count` bytes from the operating system's cryptographic
  source, the ONE non-deterministic draw in an otherwise reproducible module, and marked as
  such. Capability-free: entropy reaches no file, clock or network, so an embedded guest
  that can draw good dice costs a host nothing. `Random` stays seeded-by-the-caller.

- **`std.bytes`** — slicing and searching over `uint8[]`, the tooling wire protocols stand
  on: `slice` with `string.substring`'s exact edge behavior, `indexOf`/`indexOfFrom`
  answering `-1` like their string namesakes. Deliberately absent: `concat` (`a + b` already
  joins arrays — a function would be a second name for the operator) and subsequence search
  (a line ends in one byte; the protocol that needs more can ask). Written in Lyric,
  capability-free.

- **`Instant.fromIso`** — the round-trip half `iso()` never had: `fromIso(x.iso())` is `x`,
  pre-epoch instants included. Strict on purpose — exactly `YYYY-MM-DDTHH:MM:SS.mmmZ`, UTC
  only, and a day that does not exist (February 31st) is refused rather than carried into
  March. `null` answers whether; `fromIsoOrThrow` names the field that broke (`TimeError`,
  §9.0's twin doctrine). Written in Lyric, the exact inverse of `iso()`'s civil-from-days.

### Moved

- **The path helpers left `std.io.file` for `std.io.path`** — `joinPath`, `fileName`,
  `parentDir`, `extension`, `stem`, `withExtension`, `isAbsolute`, unchanged in behavior.
  The move is the point: a path is a string and touches no disk, so it now costs NO
  capability — a sandboxed guest can assemble the path it hands its host without being
  granted `fileAccess`. The old names in `io.file` are gone, not doubled; the 4.0 major
  pays the rename.

### Removed — the clocks came due

- **`listDir` is gone**, as its `until = "4.0"` promised since 3.7: it answered an empty
  array to both "empty" and "unreadable". `entries` says `null`, `entriesOrThrow` says why.
  Modules compiled before 4.0 still bind the native.
- **The inward opaque cast outside the declaring module is an ERROR** (`LYR-SEM0093`), as 3.8
  announced: a handle is issued, not assembled — the declaring module offers a constructor
  function for values rebuilt from stored numbers.

### Fixed

- **A module-qualified call sees the whole overload set.** Since 3.0, `net.localPort(x)`
  through a module alias bound only the FIRST function of the name and refused the call with
  a type mismatch, while the selective import chose correctly — overload resolution depended
  on the import style, against §4.3a. Surfaced by UDP's `localPort`/`close` sharing their
  TCP names; the qualified route now collects the same candidate set.

## v3.9.1 — 2026-08-25

**The sweep after 3.9.0** (spec: `lyric-spec#25`). Twelve probes; two real findings and one
recovery wart, all three fixed failing-test-first.

### Fixed

- **An attribute field no row can hold is refused instead of crashing the compiler**
  (`LYR-SEM0096`). `struct Odd :: [OnFunction] { n: ?int }` with `@Odd { n = 3 }` passed the
  sema — the literal adapts to `?int` — and `lyrc build` died on the writer's "not encodable"
  throw. Reachable since 3.2 with any non-row-shaped field (an optional, an array, a struct);
  found by probing the new forms. The refusal sits at the USE and names the field: the struct
  alone is an ordinary struct.
- **The `WithArg<T>` promise travels the parent chain** (`LYR-SEM0095`). An attribute reaching
  the conformance through an interface parent (`interface Carries :: [WithArg<int>]`) admitted
  `@Retry(3)` while the first-field check ran only on direct list entries — the mismatch then
  surfaced at every use as a plain assignment error. The check runs at the entry that reaches
  the conformance now, so it lands with whoever ships the attribute.
- **`@Retry(3, 4)` reports the parenthesis alone.** Recovery now consumes through the
  parenthesis; before, the leftovers reached the declaration parser, which blamed the
  attribute for missing its declaration (`LYR-PAR0042`) on top of the real message.

## v3.9.0 — 2026-08-25

**Attributes: one value in parentheses, and the group spelling.** The twin of `lyric-spec#24`.
No format change — the row of a positional use is byte-identical to its braces twin, so
nothing about the bytecode, its readers or a host changes.

### Added

- **`@On(Event.Damage)`** — an attribute takes its one value positionally (spec §4.7). The
  parenthesized form carries exactly one value under the existing value rules and fills the
  attribute's FIRST field; every other field ends with its default. The form is a conformance,
  not a courtesy: the attribute struct declares `std.core.WithArg<T>` — new, beside the three
  placement markers — and only then is the form admitted (`LYR-SEM0094`); `T` must be the
  first field's type, checked at the attribute's declaration (`LYR-SEM0095`), so a mismatch
  lands with whoever ships the attribute rather than at every use site.
- **`@[Component, System { order = 10 }, On(Event.Damage)]`** — several attributes as one
  group, behind the new token `@[` (spec §1.1, §2). The group is the same list the stacked
  spelling declares: the parser flattens it, the rows land in written order, and the
  one-per-attribute rule counts across both spellings.

### Changed

- **`lyric fmt` canonicalizes attribute lists**: two or more attributes on one declaration
  take the group shape, a single-entry group unfolds to `@Name`, and a group that outgrows
  the line breaks one entry per line. Module-header attributes keep their stacked lines.

### Documentation

- Guide 15 documents both forms; `docs/Grammar.md` mirrors the amended spec chapter.

## v3.8.2 — 2026-08-25

**The release 3.8.1 could not be.** The `v3.8.1` tag points at a tree whose README still said
3.8.0, and the release gate did its job: the version test failed on both platforms and no
archives were published. This release is that tree with the README telling the truth — nothing
else changed. There is no v3.8.1 download, and the tag stays as the record of why.

## v3.8.1 — 2026-08-25

*Tagged, never released — the gate refused it (see v3.8.2, which carries this content).*

**The sweep after 3.8.0.** One finding, one cause, two faces: a global initializer was checked
as if it stood in no module at all.

### Fixed

- **The inward privilege reaches global initializers** (`LYR-SEM0093`). `let g = 42 as Entity;`
  at module scope compiled without the 3.8.0 warning — a global's initializer is checked before
  the walk that knows the current module, so the privilege check saw the "bare snippet" case
  and stayed quiet. The same cause let a global initializer call **extension methods of modules
  never imported**: `let n = "ab".length();` with no import compiled, while the same call in any
  function body was refused. Both positions now follow the rules the rest of the language
  follows — the cast warns toward its 4.0 refusal, the extension needs its import.

## v3.8.0 — 2026-08-25

**Round 3: the opaque clock.** `opaque type` has promised since 1.15 that "a script cannot
forge one" — and any module that could see the alias could: `42 as Entity` compiled anywhere.
This release starts the clock that closes the hole, on the warn-then-error path `LYR-SEM0074`
took into 2.0. No format change; no correct program changes meaning today.

### Added

- **Making an opaque value is the declaring module's privilege** (`LYR-SEM0093`, spec §3.5,
  `lyric-spec#23`). The INWARD cast — `value as Entity` — warns outside the module that
  declares `Entity`, and **4.0 refuses it**: a handle is issued, not assembled. The OUTWARD
  cast (`e as int`) stays free everywhere — reading the number breaks no promise the alias
  makes, and inside the declaring module nothing changes at all.

  The legitimate cross-module pattern — rebuilding a handle from a stored number, the save-load
  shape — is what the warning's message names: the declaring module offers a constructor
  function (`pub fn entityFromRaw(raw: int): Entity`), and issuing stays an issuer's act. The
  warning now, rather than the error, is what gives running code a line of releases to move.

### Also in this release

- The M35 sweep ran and found nothing; its two probes with pin value land as stdlib tests
  (no stale error classification across two failures; `removeOrThrow` keeps `remove`'s
  success-when-never-existed semantics). Per the pipeline, the loop exits without a patch.

### Documentation

- Guide 12 stops claiming a script "can neither forge one" — it could, until now — and
  documents the privilege, the clock, and the constructor pattern.

## v3.7.0 — 2026-08-25

**M35 — the reason.** The gap `std.io.file` has carried since 2.14 — "a missing file and a
permission denied look the same" — closes, and it closes as a LIBRARY DOCTRINE rather than a
one-module patch (spec §9.0, `lyric-spec#22`): a value answers *whether*, a throw answers *why*.
Everything is additive — no silent form changes, no format change (bytecode stays 3.6) — and
every twin derives from the same implementation as its silent sibling, so the two can never
drift.

### Added

- **`std.io.error`** — `IoError` and `IoErrorKind`, the reason an I/O operation failed: which
  kind (`NotFound`, `PermissionDenied`, `InvalidPath`, `Other` — a matchable enum behind a
  carrier class, so the list can grow without breaking anyone's `match`), on which path, and
  what the platform said. Capability-free: knowing the type costs nothing, producing one takes
  the capability of the module whose operation failed.

- **`std.io.file` — an `OrThrow` twin for every silent form.** `textOrThrow`, `bytesOrThrow`,
  `linesOrThrow`, `sizeOrThrow`, `entriesOrThrow` answer the value or throw the reason; the ten
  operation twins (`writeTextOrThrow` … `removeDirOrThrow`) are `void` where the silent form
  answers `bool`, throwing where it answers `false`. The runtime classifies the last failed
  operation; the twins read the classification immediately — the VM is single-threaded, so
  nothing runs in between. A module that binds the new natives needs a 3.7 runtime (the
  `parseFloat` forward path); one that does not loads everywhere it always did.

- **`entries(path): ?string[]`** completes the 2.14 line `listDir` missed: `null` when the
  directory cannot be read, an empty array when it is empty. `listDir` — which answers an empty
  array to both, with "ask `isDirectory` first" as its documented race — carries
  `@Deprecated { until = "4.0" }`.

- **`std.json.parseOrThrow`** — a `JsonError` naming the line, the column (1-based, code
  points), the offset and what the parser expected there. One parser answers both forms: the
  leaf that refuses records the FIRST place, `parse` ignores the note, `parseOrThrow` reads it.

- **`std.encoding.hexDecodeOrThrow` / `base64DecodeOrThrow`** — an `EncodingError` naming the
  character offset and what a canonical string would have had there.

- **`std.string.utf8DecodeOrThrow`** — a `Utf8Error` naming the byte that broke the sequence.

### Deliberately unchanged

`parseInt` and `parseFloat` stay `?T` alone — the reason of a five-character input is the input.
`std.os` stays silent throughout: an unset variable, an unanswered `hostName` — `null` IS the
whole truth there. `Map.get`, `List` and the option helpers keep absence as a value, and panics
keep programming errors.

### Fixed

- **An import mentioned only in a PATTERN warned as unused** (`LYR-SEM0072`). `match (e.kind)`
  over an imported enum — the exact shape the new convention recommends — left the import
  "unused", which under `--deny-warnings` fails the build. The 3.3.0 type-path fix, one node
  kind further: a pattern's path is strings, and its qualifier is recorded now.

### Documentation

- Guide 10 gains "Whether, or why" — both shapes side by side, `??` for the fallback and
  `match (e.kind)` for the reason. Guide 13 lists `std.io.error`, the twin convention, and the
  `listDir` deprecation.

## v3.6.1 — 2026-08-25

The sweep after 3.6.0, per the pipeline: adversarial probes against what the four changes make
newly reachable. Two findings, both fixed with a failing test first; a second probe wave over
the fixes found nothing.

### Fixed

- **`lyric fmt` no longer strips the type from `catch (_: Boom)`.** The clause printer read a
  null binding name as "the whole binding is `_`" and dropped the annotation — a selective
  catch became the catch-all, and a clause behind it silently unreachable: the formatter
  changed what the program means. The form has PARSED since forever but never stood in any
  corpus, because it crashed the compiler until 3.6.0 fixed #115 — the sweep probed exactly
  what that fix makes reachable.

- **`let f = m.ident;` is the same sentence as `let f = ident;`** (`LYR-SEM0052`). The 3.6.0
  refusal covered the bare name; the qualified path went through the module member lookup and
  handed out the unsubstituted type anyway, ending in an `LYR-IR0001` about a lowering limit
  that is really a language rule. Both doors now say the same thing, and `m.ident(5)` — callee
  position — stays untouched.

### Noted, not changed

Three pre-existing edges the sweep recorded in `STATUS.md` rather than fixing, because each
needs a decision before code: a transparent type alias is refused in a `::` list although §3.5
says aliases serve everywhere; a fully substituted static method as a VALUE
(`let f = List<int>.empty;`) is an `LYR-IR0001` whose message names `<?>`; and a duplicate
CONSTRAINT entry (`<T :: [Ord, Ord]>`) is silently deduplicated — the 3.6.0 list rule
deliberately covers conformance and parent lists only.

## v3.6.0 — 2026-08-25

The toolchain twin of the specification round `lyric-spec#21`: the inference rules are written
down in spec §8.3, and the two places where the compiler silently chose or silently accepted now
say so out loud. No format change — the bytecode stays **3.6** — and no correct, order-independent
program changes meaning.

### Fixed

- **The order of a `::` list no longer decides a call** (`LYR-SEM0092`). Type-argument inference
  through a conformance took the FIRST conformance in declaration order, so with
  `Tag :: [Sink<int>, Sink<string>]` the call `pick(t, 42)` compiled — and with the entries
  swapped it failed, complaining about a `string` nobody wrote. An argument that conforms to the
  wanted interface several times now refuses the inference, names every conformance it found, and
  points at the way out — the written type argument (`pick<int>(t, 42)`), which already wins over
  inference and needs no new machinery. One conformance, a conformance repeated across
  declarations, and a call with written type arguments behave as before.

- **A `::` list that repeats itself is refused** (`LYR-SEM0078` widened, the 2.15 precedent).
  `struct S :: [Equatable<S>, Equatable<S>]` compiled in silence — the list claimed two
  conformances where one exists. The rule reads the ENTRIES of one list: a parent written out
  beside its child (`[Hashable<S>, Equatable<S>]`) stays documenting style, and an `extend`
  restating a conformance the type also declares stays one conformance — the two declarations may
  live in different modules, and an upstream adoption must not break a downstream build. The
  parent list of an interface follows the same rule.

- **`catch (_: Boom)` compiles instead of crashing the compiler** (#115). A typed catch whose
  binding is `_` — the exact form the unused-binding note recommends — died in the lowering with
  an internal error: the parser turns `_` into "no name", the checker bound nothing, and the
  typed lowering path needs the binding for its TYPE. The clause is bound whenever a type is
  written; the name is scoped only when there is one. `catch (_: SomeInterface)` now reaches the
  documented refusal (`LYR-IR0001`) instead of the crash.

- **A generic function used as a value is one sentence, not a cascade** (`LYR-SEM0052`).
  `let f = ident;` bound `f` as `fn(T) -> T` and exploded at the use with "cannot assign 'T' to
  'int'" — a `T` nobody wrote, reported where nobody wrote it. Function values are monomorphic
  (spec §8.1); the refusal now stands at the expression, with the way out: call it, or write a
  lambda that calls it.

### Documentation

- Guide 7 stops claiming that `v.mul(2.0)` is ambiguous (it resolves by the overload rules since
  3.0, exactly where `v * 2.0` does) and that the arithmetic interfaces are "the one place" a
  type may conform twice (multi-conformance is general since 3.0). Both sentences had outlived
  the release that wrote them.
- Guide 8 gains inference through a conformance, the several-conformances refusal and its
  explicit-argument way out, and the rule that a generic function is not a function value.

## v3.5.0 — 2026-08-24

The standard library learns structured data: JSON in and out, and the binary-to-text encodings
beside it. Both modules are written in Lyric; no language change, no format change — with one
exception underneath, where `std.string.parseFloat` had to become native to make the numbers
honest.

### Added

- **`std.json` — reading and writing JSON (RFC 8259).** One value type carries a whole document:

  ```lyr
  import std.json { JsonValue, parse, serialize };
  ```

  `JsonValue` is an enum over the six JSON shapes, with arrays as `List<JsonValue>` and objects
  as `Map<string, JsonValue>` — the existing collections, not a second container API. Accessors
  (`asString`, `asInt`, `asFloat`, `asBool`, `asArray`, `asObject`, `at`, `field`, `isNull`)
  answer `null` off-shape, `serialize` writes compact JSON, `serializePretty(value, indent)` the
  readable form.

  What the contracts pin down, each with a test:

  - `parse` answers `?JsonValue` — the library's absence convention, as `parseInt` and
    `utf8Decode` answer. Strict RFC 8259: no comments, no trailing commas, no `NaN`, no lone
    surrogate escapes, no raw control characters in strings. Trailing content refuses the
    document.
  - **Numbers keep the distinction the text had.** No fraction, no exponent → `Int`, exact over
    the whole `int` range, so 64-bit ids survive a round trip; everything else → `Float`. An
    integer past `int` falls back to `Float` — magnitude over exactness — rather than wrapping
    into a silently wrong value.
  - **An integral `Float` serializes as `3.0`**, so it comes back as the float it was; NaN and
    the infinities have no JSON spelling and serialize as `null`, the answer `JSON.stringify`
    settled on long ago.
  - **Hostile nesting answers `null`.** Containers deeper than 128 levels refuse rather than
    running into the runtime's call-depth panic — input is data, and data that is not JSON
    comes back as `null`, not as a crash.
  - Duplicate object keys take the last value, as in JavaScript. Object member order follows
    the map: unspecified, as `Map` documents.

- **`std.encoding` — hex and base64 over raw bytes** (RFC 4648), on the same `uint8[]` that
  `utf8Encode` and `file.bytes` speak. `hexEncode`/`base64Encode` are total; `hexDecode`/
  `base64Decode` answer `?uint8[]` and are strict — no whitespace, no missing padding, no
  characters outside the alphabet, and base64 refuses padding whose unused bits are not zero,
  so accepted input is exactly what the encoder produces.

### Changed

- **`std.string.parseFloat` is native now — correctly rounded, exponent-capable.** The Lyric
  predecessor summed fractional digits one by one, which drifts by an ulp on long fractions,
  and it knew no exponent notation at all (its own doc said so): `parseFloat("1e-6")` was
  `null`, and `parseFloat(fromFloat(x))` did not reliably answer `x`. Both halves matter the
  moment JSON numbers flow through, and correct rounding is runtime-class work — the worst
  cases need arbitrary-precision arithmetic, the same reason `fromFloat` has always been
  native. The contract is unchanged where it existed (`"3.5"`, `".5"`, `"42"`, junk → `null`;
  no whitespace, no `NaN`/`Infinity` words) and wider where it was missing: exponents parse,
  and a magnitude beyond `float` rounds to the infinities as IEEE 754 prescribes.

  Like every new compiler-bound native, a module compiled against this library binds
  `std.string.parseFloat` by name: an older runtime refuses such a module at binding with that
  name — the designed forward path, as with `co.next()` in 2.2.0 — and a module that never
  calls `parseFloat` loads everywhere it always did.

### Documentation

- Guide 13 gains the two module sections and their rows in the module table, and its
  capabilities line stops naming `std.io.net` — a module that does not exist.

## v3.4.1 — 2026-08-24

A ground-up bug sweep through the pipeline. Every fix carries a failing test written first, and
none changes the behaviour of a correct, documented program — what they change is that malformed
input, whether hand-written source or crafted bytecode, is now refused with a message instead of
crashing, corrupting, or slipping through.

### Fixed

- **A Unicode escape past the last scalar no longer crashes the compiler.** `"\u{80000000}"` —
  eight hex digits with the high bit set — wrapped to a negative number and took the compiler
  down with an unhandled exception instead of reporting `LYR-LEX0007`. A surrogate escape
  (`\u{D800}`) passed the lexer too and was then dropped from the string. Both are refused now.

- **An oversized array is a panic, not a process crash.** `[0] * n` and array concatenation with
  a result too large to fit an array reached the allocator as an overflowed length and aborted
  the whole runtime — the escape a `Capability.None` sandbox exists to prevent. They panic
  (`LYR-VM0006`) now, on the interpreter and the JIT alike.

- **A module that under-declares its capabilities is refused.** Binding trusted the capabilities
  a module declared: one that called `std.io.file` while declaring nothing was handed the native
  and ran it, even under `Capability.None`. A gated native can no longer be bound without its
  capability declared (`LYR-CAP0001`), so a host loading foreign bytes is protected as the
  capability model promises.

- **The bytecode loader closes four gaps in what it rejects.** A function whose code ends without
  a terminator, a `ret` in a valued function or a `retval` in a void one, a `throw` naming a type
  outside the table, an entry point whose signature is neither empty nor a single `string[]`, a
  reference index out of range inside a function-type signature, and an attribute value naming an
  enum's payload variant or an out-of-range `char` — each passed validation before and could
  crash or misexecute; each is refused now. `lyrvm verify` catches them without running a byte.

- **An array type carries no length.** `int[3]` parsed into a type nothing could produce; the
  parser reports `LYR-PAR0043` with the advice to build the array with `[x] * n`.

- **A pattern literal must be a literal.** `-y` and `3..y` parsed with an identifier where the
  grammar has a literal — and the lowering *evaluated* it, a pattern quietly matching a runtime
  value. Both are refused (`LYR-PAR0033`).

- **A selective import names at least one item.** `import a { };` was accepted as an import of
  nothing; it reports now.

- **An f-string format spec runs to its matching brace.** `{x:a{b}c}` stopped at the first `}`,
  leaking the tail into the surrounding text; nested braces, parentheses and brackets are tracked
  as the grammar has always said.

- **A supplementary char crosses the host boundary without truncation.** A Lyric `char` is a full
  Unicode scalar; a .NET `char` is UTF-16. The embedding boundary silently masked an astral code
  point to sixteen bits. It now crosses as its code-point integer — a host asking for `char` gets
  a checked error, one asking for `int` gets the whole code point.

### Docs

- The guide called `int` an alias for `int64`; both are distinct types of the same width, as the
  specification says. A literal adapts to either, a variable crosses with `as`.

### Added

- **A chain can be started from an array, a range, or a table with holes in it.** `std.iter`
  gains four entrances:

  ```lyr
  over(xs).map(f)                 // an array
  range(1, 4)                     // what '1..4' walks in a loop
  rangeInclusive(1, 4)            // what '1..=4' walks
  compact(slots).map(f)           // the non-null values of a '(?T)[]'
  ```

  The adapters have been methods since 2.17, but the three built-in forms could not start a
  pipeline: an array and a string have no declaration to hang an `Iterable` conformance on, and a
  range is not a value at all — `a..b` is a loop head, so `(a..b).iter()` is not something that
  could exist. Naming the machinery by hand was the alternative, and a class literal with two
  fields reads worse than the loop it replaces.

  **`rangeInclusive` is its own function rather than `range(low, high + 1)`**, for the reason the
  two adapters behind it are separate: at the type's maximum that `+ 1` wraps and the chain
  yields nothing.

  **`compact` takes an ARRAY, not an iterator**, and that is the whole design. An `Iterator<?T>`
  cannot exist — `next()` answers `?T` and spends `null` on "the end", so an optional element
  would need `??T`, and `?` does not nest. Reading the slots directly is what makes the
  distinction available. It is lazy like every other adapter.

## v3.3.0 — 2026-08-24

### Fixed

- **A module that only CALLS through an interface no longer fails to load.** A library — an
  interface, a class calling through it, and the implementing left to whoever imports it —
  produced a `.lyrbc` its own loader refused:

  ```
  function 'kit.props.Field.take' at 70: stack depth 5 exceeds the declared maximum of 4
  ```

  The bytecode was correct. The loader reads a `callvirt`'s argument count off an Impls row,
  because every implementation of a slot shares its signature and the Types section carries slot
  names alone; with nothing implementing the interface there is no row, and the missing count was
  answered with "no arguments, no result". A two-argument call then looked as though it left its
  arguments on the stack, which is why the message named a function far from the call and moved
  when unrelated statements were deleted.

  Such a call cannot execute — `mkiface` is already refused without a row for exactly that pair,
  so no value of the interface can exist — and the loader now says so by stopping rather than
  guessing: everything up to the call is checked, and the rest of that block is not claimed to be.
  Where a row exists nothing changes.

- **Iterating an array of optionals is a message, not a crash** (`LYR-SEM0091`).
  `for (h in houses)` over a `(?House)[]` — an ordinary table shape — crashed the compiler in
  debug (`optnone of ?i64 — optionals do not nest`, with a stack trace and no position) and, in
  release, made `check` answer "ok" for a program `build` could not finish.

  The cause is the protocol, not the container: `next()` answers `?T` and uses null to mean "the
  end", so an optional element would need `??T` to be told apart from it, and `?` does not nest.
  The message says that and points at the loop that does work — over the indices. It fires the
  same way for an iterator of optionals handed in directly, because the reason is the same.

- **An operator whose operand already reported stays silent.** `<error>[]` appeared in sentences
  about operators: `IsError` was consulted where the error sat INSIDE an array or a tuple, so the
  type was not itself the error and the check went on to complain about it.

- **A range outside a loop head is a message, not a crash** (`LYR-SEM0090`). `let r = 1..5;` and
  `[1..3]` threw an internal exception out of the lowering, with a stack trace and no source
  position. A range is a loop head and not a value — the grammar has no range expression among its
  primaries and there is no range type — but nothing said so where the type was INFERRED; where it
  was written down, the assignment had refused it all along. The grammar now names the form and
  its one legal position.

- **The compiler reads back every module it writes.** The emit step was taken for mechanical, so
  nothing checked it: a `.lyrbc` its own loader refuses was found by a golden-image test that
  opened a window, two layers from the change. The bytes now go through the loader before a build
  writes them, in release as in debug — the one time it mattered, compiler and runtime were the
  same released build. A module that fails is a compiler bug and is reported as one, with the
  loader's own words.

- **An aliased import used only as a TYPE is no longer reported as unused.** `import kit.eye as
  look;` mentioned once, as `eye: look.Eye`, warned `LYR-SEM0072` — a build error under
  `--deny-warnings`. The qualifier of a type path has no node of its own, so neither reference
  table carried it; the resolver records the step-through now. A plain import used as a type and
  an alias used in an expression were already counted, which is what made the gap read as
  arbitrary.

- **`LYR-IR0001` says one sentence instead of two grown together.** The category was appended as a
  clause, and where a message ended in a subordinate one the result was
  *"initializer omits field 'wood', which has no default is not supported by this compiler version
  yet"*. The message names the construct; the category is a note beneath it.

- **A keyword written where a name belongs says so.** `keep.resume();` reported `expected member
  name after '.', got Resume` — the way a parser talks about a typo, which costs a reader a look at
  the spelling before they suspect the word. The identifier expectations now carry a note:

  ```
  note: 'resume' is a keyword and cannot be used as a name
  ```

  Only those: `got Return` where a `;` was expected is not a naming problem.

### Added

- **`lyric check <file> --emit`** answers the question plain `check` cannot: not "does this
  program compile" but "does the module it produces LOAD". It emits, reads back, and writes
  nothing. For a project that compiles every one of its files as an entry — to read each file's
  attributes — that was the missing invariant.

## v3.2.0 — 2026-08-23

### Added

- **A host can read and write a module's globals**: `LoadedProgram.GlobalCount`, `ReadGlobal(int)`
  and `WriteGlobal(int, LyrValue)`.

  For a TOOL. A program reaches its own globals with an instruction and needs none of this; a
  debugger's Globals scope, or an editor showing a running game what it is holding, had no way in
  at all. The names and types were already there — `GlobalNames` from the debug section, `Globals`
  for the types, `FieldNames` for what is inside an object — so this is the one piece that was
  missing.

  **Nothing checks the type on write.** A slot is a bit pattern and the program reads it as
  whatever its instructions expect, so writing a float where an integer stands produces a number
  nobody can explain rather than an error. `Module.Globals` carries the types; a tool is expected
  to have looked.

## v3.1.0 — 2026-08-23

### Added

- **Packed programs run on macOS** (#54). `lyric pack` produced a working executable on Windows
  and Linux and a dead one on macOS: a Mach-O declares its own extent in its load commands, and
  bytes beyond it make the file fail strict validation — the loader killed it before it started.

  The payload is now folded into the file instead of following it. The stub's signature is
  dropped and its load command removed, the payload takes that space, `__LINKEDIT` — the segment
  that ends every Mach-O — is grown so its extent reaches the new end, and
  `/usr/bin/codesign --force --sign -` signs the result ad-hoc. The signature says the file has
  not changed since packing, which is what the loader asks; distributing to other people's
  machines remains a question of notarisation with your own identity.

  Two consequences worth knowing:

  - **the footer is no longer last on macOS** — the signature follows it. The reader tries the
    end of the file first, as before, and otherwise scans backwards for the magic within a
    bounded window, checking each candidate whole;
  - **packing a macOS program needs macOS.** The signature is the half only that platform can
    make, so packing one elsewhere is refused with that reason rather than writing a file the
    loader would kill. Packing ON macOS FOR another platform works as it always did.

  The pack-and-run gate in both workflows now runs the packed program on macOS too, and verifies
  its signature — the part no test elsewhere can answer.

## v3.0.2 — 2026-08-23

### Fixed

- **The build sometimes produced a `lyric pack` that could not pack** (#101). Intermittent on
  Linux, on an unchanged tree, and the message pointed at the packer — where nothing was wrong.

  The driver copies the tools into its own output directory so that "beside itself" means the same
  during development as after an install. It learned their directories by BUILDING them a second
  time (`<MSBuild Targets="Build">` with its own set of global properties), then listing what came
  out. Two things were wrong with that. A second build under different properties is a second
  project INSTANCE, writing the same output directory as the first. And the listing was not ordered
  against the stub: `lyrpack` publishes its single-file stub from an `AfterTargets`, which in the
  failing run landed **169 ms after the driver had finished building** — into a directory the
  driver had already read.

  The directories are now derived by convention instead of asked for, which removes the second
  instance; the stub publish is invoked explicitly before the listing, which orders it; and the
  target now **fails the build** when the stub did not arrive, rather than leaving it to be
  discovered by a packing test half a minute later.

  That last part earned itself immediately: the first derived path forgot that a publish FOR a
  platform writes to `bin/<config>/<tfm>/<rid>/`, so the release build copied nothing — and said
  so, in the build, instead of shipping an archive whose driver could not pack.

## v3.0.1 — 2026-08-23

**The first sweep after the major**, and the reason the pipeline now has one: four defects, none
of which a test had asked about, all in what the new features do to EACH OTHER.

### Fixed

- **Static methods did not overload.** `Id.of(7)` beside `Id.of("seven")` took the first
  declaration and then failed to type the argument. A static call names the type rather than
  standing on a value of it, and the candidate lookup read the receiver as a value type — finding
  nothing, so no choice was ever made.

- **Two conformances satisfied by two overloads compiled to the wrong call.** A type may conform
  to `Equatable<Tag>` and `Equatable<int>` and satisfy both with two `equals`; the vtable rows are
  built per instance, and both resolved the method by NAME, so both rows pointed at the first one.
  The conformance check had already decided which implementation belongs to which conformance, and
  the lowering now reads that answer instead of asking the name. Caught by the IR verifier as a
  type mismatch, which is not what it looks like — without it, a silent wrong call through an
  interface value.

- **A broken argument in an overloaded call hid its own error.** Choosing an overload means typing
  the arguments before a candidate is known, and that typing is muted so that mismatches against
  the wrong candidate are not reported. An argument that does not type at ALL was muted with them,
  and the reader got "no overload takes (`<error>`)" — a consequence, with the cause swallowed.
  Such an argument is now re-checked out loud and nothing else is reported: the poison rule the
  rest of the checker follows.

- **Two overloaded extension methods were an ambiguity.** `LYR-SEM0044` fired whenever two visible
  extensions shared a member name, which was right before overloading and wrong after it. It now
  fires when two of them share a name AND their parameters, which is the case nothing can tell
  apart.

### Documentation

- Guide 13 no longer says the language has no overloading. The `minInt`/`clampInt` family keeps
  its names — they were chosen when that was true — and the chapter says so rather than pretending
  the reason still holds.
- Guide 19 listed `LYR-SEM0074` among the warnings and promised it would become an error "in a
  future major version". It became one in 2.0.
- Guide 3 gains where overloading works (statics and extensions included), that an import brings
  the whole set, and that `@Deprecated` sits on one overload rather than on the name.

## v3.0.0 — 2026-08-23

**The major.** Everything the 2.x line had deferred, in one release: heterogeneous arithmetic,
throwability that survives being stored, overloading, and a compiler that turns hot functions into
machine code. The `.lyrbc` format is unchanged at **3.6** — a 3.0.0 module loads in a 2.12 runtime
and the other way round, as far as the language allows.

**Migrating from 2.x**, in the order the compiler will tell you:

1. every `Add<T>` / `Sub<T>` / `Mul<T>` / `Div<T>` gains a second type argument, the RESULT:
   `Add<Vec2, Vec2>`. The compiler names the count (`LYR-SEM0026`);
2. a coroutine whose body may throw is a different TYPE now — `Coroutine<int> throws Exception` —
   and a field or optional holding one says so;
3. the eleven forms whose `@Deprecated` promised removal at 3.0 are gone: `readText`, `readBytes`,
   `readLines` and the eight free iterator adapters. Their replacements have been there since
   2.14 and 2.17.

Nothing else in a 2.x program changes meaning.

### Changed — breaking

- **The arithmetic interfaces take two type arguments.** `Add<T>` is now `Add<T, R>`, likewise
  `Sub`, `Mul` and `Div`: what stands on the right of the operator, and what the operation gives
  back. Every existing conformance and constraint gains a second argument, and the compiler names
  the count (`LYR-SEM0026`):

  ```lyr
  struct Vec2 :: [Add<Vec2, Vec2>] { … }        // was: [Add<Vec2>]
  fn total<T :: [Add<T, T>]>(a: T, b: T): T     // was: <T :: [Add<T>]>
  ```

  The result could not be read off the operand, or `Vec2 * 2.0` would have to give a `float`.

- **Every deprecation whose promise named 3.0 is gone.** The `until` field is a commitment, and
  this is the release it comes due in. Eleven forms:

  | gone | use |
  |---|---|
  | `std.io.file.readText` | `text` |
  | `std.io.file.readBytes` | `bytes` |
  | `std.io.file.readLines` | `lines` |
  | `std.iter.map/filter/take/skip/takeWhile/zip/chain/flatMap` (free) | the methods of `Iterator<T>` |

  The free iterator adapters have been the methods' delegates since 2.17; `enumerate` and `chunks`
  stay free, and the comment in `std/iter.lyr` says why (a non-generic method changing the element
  type does not monomorphize).

- **The toolchain calls itself 3.0.0.** The tree carries the version the language it speaks
  belongs to, so the specification suite runs the right cases against it.

### Added

- **Overloading**: several functions may share a name, told apart by their parameters.

  ```lyr
  fn describe(n: int): string { … }
  fn describe(s: string): string { … }
  fn describe(a: int, b: int): string { … }
  ```

  The second answer this language has to "one name, several types" — generics with constraints
  being the first — and admitted deliberately, which is why its rules are written out in the
  specification (§4.3a) rather than left to be discovered.

  **The arguments choose, and only the arguments.** Not the result type: a call has to mean one
  thing before anyone looks at where it goes. Where several fit, the one that needs least wins, in
  this order: an exact type beats a literal that adapts; a concrete parameter beats a type
  parameter; no defaults beats defaults; non-variadic beats variadic; and a type's own method beats
  an extension that fits equally well — the rule that predates overloading, last so it decides
  nothing a parameter could decide. Nothing fitting is `LYR-SEM0087`, a tie is `LYR-SEM0086`, and
  both name every candidate they weighed.

  Functions, methods and extension methods overload. **Interface members do not** (`LYR-SEM0088`):
  a method table holds one function per slot and finds it by name. Two functions with the SAME
  parameters are a redeclaration however their results differ (`LYR-SEM0085`). A lambda argument
  takes no part in choosing, having no type until a parameter gives it one.

  Used as a VALUE rather than called, an overloaded name is picked by the type it is wanted as —
  `twice(describe, 7)` takes the `fn(int) -> string` one — and refused where nothing says which
  (`LYR-SEM0089`).

  In the compiled module the overloads carry their parameters in the name (`main.show(int)` beside
  `main.show(string)`), because function names are unique there. A name declared once is unchanged,
  so a program without overloads compiles to the bytes it always did. A host calling by name
  matches on the argument count and says so when that is not enough.

- **A type may conform to one arithmetic interface several times**, and the operator picks the
  conformance by the type of its **right operand**. This is the one exception to "one conformance
  per interface" in the language:

  ```lyr
  struct Vec2 :: [Mul<Vec2, Vec2>] {
      x: float, y: float,
      fn mul(other: Vec2): Vec2 { … }
  }

  extend Vec2 :: [Mul<float, Vec2>] {
      fn mul(other: float): Vec2 { … }          // scaling, its own conformance
  }

  let scaled = v * 2.0;                          // Mul<float, Vec2>
  let square = v * v;                            // Mul<Vec2, Vec2>
  ```

  Both implementations are called `mul`, so the NAME never decides — which is also the limit of
  it: a written `v.mul(2.0)` stays ambiguous, because a call has only the name to go on. Free
  overloading is a separate feature and comes in v3.1.0.

  What this touches, since a name no longer identifies a method: conformance checking asks whether
  ANY visible method matches the signature the conformance demands; vtable rows are built per
  interface INSTANCE rather than per interface, so `Mul<float, Vec2>` and `Mul<Vec2, Vec2>` get
  their own row and an interface value dispatches to the one it names; and a call under a
  constraint goes through that row, so the constraint decides which conformance a generic body
  means.

- **An untyped integer literal adapts to the conformance's operand type**: with `Mul<float, Vec2>`
  in reach, `v * 2` multiplies by `2.0`, under the same literal rule as everywhere else. An exact
  conformance wins over an adapted one.

- **`LYR-SEM0083`** — two conformances taking the same operand and disagreeing on what to call.
  Reported where the operator is used, not at the declaration: a conformance another module's
  `extend` block adds first meets the others where both are visible.

---

### Fixed

- **A generic interface member called on an instance of a generic class.**
  `ArrayIterator<int>.zip<string>(…)` did not compile: the receiver took the instance path, which
  binds the OWNER's type parameters and not the member's own, so `Iterator<(T, B)>` reported "this
  type argument is not supported" — at the interface's declaration, which is not where the program
  was wrong. Such a call is lifted into the interface now, as the same call on an `Iterator<T>`
  value always was. It surfaced when the free adapters went: `zip` as a method had never been
  reachable in a test.

- **Scripts can run compiled.** `HostOptions.Compile = true` and each function is compiled to IL
  the first time it is called; a loop over `float`s stops being limited by the VM and starts being
  limited by the CPU.

  ```csharp
  var vm = new LangVm(new HostOptions { Capabilities = Capability.None, Compile = true });
  ```

  **Off by default, and opt-in is the whole design.** Compiled code has no instruction boundaries:
  a debugger cannot stop inside it and a budget cannot count it. So the shape is develop on the
  interpreter — breakpoints, stepping and hot reload all work there — and ship with this on.

  It is not a decision per call. A call carrying an `ExecutionBudget`, and any call under a
  debugger, stays interpreted even with the option set, so a host may turn it on for a whole VM and
  still meter the foreign code inside it. Compilation is per function and refusal is normal: what
  the compiler does not understand the interpreter keeps, which costs speed and never correctness.
  `ScriptInstance.CompiledFunctions` and `ScriptInstance.Refusals` say what happened, the second as
  short phrases meant to be tallied rather than read.

  Compiled today: arithmetic, comparisons, branches, locals, globals, arrays, fields, optionals,
  interface values, object construction, string constants and comparison, and calls — to a native,
  or to another function that compiles. Declined: closures, exceptions, enums, recursion, and the
  narrow integer widths.

  **Ahead-of-time publishing and this are alternatives, not a pair**: emitting IL at run time needs
  a runtime that can, and a NativeAOT build cannot. There every function is declined with `no
  runtime code generation` and every script is interpreted — nothing else changes.


- **A coroutine's throwability is part of its TYPE** (#73). `fn gen(): Coroutine<int> throws
  Exception` produces a `Coroutine<int> throws Exception`, and that type keeps its demand through
  a field, an optional, a parameter and a return:

  ```lyr
  class Runner {
      current: ?Coroutine<int> throws Exception = null,
  }
  ```

  The clause was checked at the **call** until 3.0 — the one event that runs no body and therefore
  cannot throw. It looked right while the coroutine stayed a local beside its `try`, and the demand
  vanished the moment it reached a field or an optional; the exception then left the entry point
  and ended the program with `LYR-VM0010`. A coroutine held in a field is the idiom coroutines were
  built for.

  What changed for a program that compiled before:

  - the **call** of a coroutine function demands nothing;
  - every **pull** — `resume` and `next()` alike — of a throwing coroutine is a throw site
    (`LYR-SEM0034`). `next()` is lenient about exhaustion, never about throwing;
  - a throwing coroutine no longer fits a plain `Coroutine<T>` slot. The other direction is fine: a
    coroutine that cannot throw keeps the promise a `throws` slot makes;
  - the type is written with a suffix wherever a type is written — `?Coroutine<int> throws
    Exception` — and `throws` alone means any `Throwable`. On anything but a coroutine it is
    refused (`LYR-SEM0084`): every other value runs at its call, where the callee's own clause
    already says what it throws.

  Purely static — the IR, the bytecode and the runtime are untouched.

---

## v2.17.0 — 2026-08-22

**M33 — iterator chaining.** The last thing this project had written down as a documented No.

```lyr
xs.iter().map<int>((n: int) => n * 2).filter((n: int) => n > 4).take(2)
```

### Added

- **An interface member may have type parameters of its own**, and it is not dispatched: a method
  table holds one function per slot, and such a member is one function per instantiation. It gets
  **no slot** and is monomorphized, like a generic function. Three rules follow, and they are one
  fact seen from three sides (`LYR-SEM0082`):

  - it must have a **body** — an abstract one would promise a dispatch nothing can perform;
  - it may not be **overridden** — without a slot the target is chosen by the receiver's static
    type, so an override would be reached through the concrete type and the default through the
    interface: one name, two functions;
  - it is reachable through a **constraint AND through an interface value** — which is what a
    chain needs, and is sound *because* of the first two.

  The same trade Rust makes for a provided method with type parameters of its own.

- **A default method of a GENERIC interface is lowered at all.** `interface Source<T> { fn twice():
  T { … } }` did not compile: three places lifted a receiver into the interface DEFINITION, which
  has no entry, and reported that `Source` needs a type argument — at the interface's own
  declaration, which is not where the program was wrong. All three take the instance now.

- **`std.iter` adapters are methods**: `map`, `filter`, `take`, `skip`, `takeWhile`, `zip`,
  `chain`, `flatMap`. The free forms delegate to them — one implementation — and carry
  `until = "3.0"`.

### The two that stay free, and why

- `sum`, `sumFloat`, `minValue`, `maxValue` ask something of the ELEMENT type, and an interface
  cannot require that of its own parameter.
- `enumerate` and `chunks` change the element type without being generic. A method like that has a
  slot every instance must fill, so `Iterator<T>` would demand `Iterator<(int, T)>`, and that one
  the next — **the monomorphization does not terminate**. It was tried; the compiler stopped
  answering. `map` and `flatMap` change the element type safely because they are generic: built
  per use rather than per instance.

### Fixed

- **A non-terminating monomorphization is a diagnostic instead of a hang.** The lowering now
  reports it with the advice that fixes it — write the method as a free function — where it
  previously ran until the machine gave up, or produced a module the verifier rejected by naming a
  type nobody wrote.

- **The vtable rows are built to a fixed point.** A row can request a method whose body interns
  further types; one pass left those types without rows of their own.

## v2.16.0 — 2026-08-22

An interface may declare several parents. The rule that said otherwise rested on a claim about the
runtime, and the claim was wrong.

### Added

- **Several parent interfaces**: `interface Item :: [Counted, Scaled]`. Conforming to the child
  implies conforming to every ancestor, as before.

  The old rule read: *a parent's default method needs its own slot indexes to remain valid behind
  a child-typed receiver, so several parents would need thunks.* **They do not.** A vtable is
  keyed by the pair (concrete type, interface), and an implementing type gets a row for every
  interface in the transitive closure — every ancestor keeps its own numbering and nothing is
  remapped. The rule went when the reasoning was measured instead of repeated: lifted
  experimentally, probed, then built.

- **What a second parent actually costs**, and it is the second half of a rule that already
  existed (`LYR-SEM0079`): two parents may not contribute the same member name from DIFFERENT
  declarations. One slot holds one method, and no rule picks correctly between two. Before the
  check they were silently merged, which is worse than either answer.

  A name reached twice through a **diamond** is neither ambiguous nor refused: both paths lead to
  one declaration, so there is nothing to pick, and an implementation supplies it once.

### Changed

- `LYR-SEM0078` no longer includes "more than one parent"; `LYR-SEM0079` gains the clash. Three
  conformance cases replace the one that pinned the old rule — including a default on the SECOND
  parent running behind a child receiver, which is the case the old reasoning said would break.

## v2.15.0 — 2026-08-22

Two small things off the list before v3, both of the same kind: something written in the source
that the compiler looked past.

### Fixed

- **A `::` list takes interfaces only.** `struct S :: [Vec2]` was SKIPPED — the entry resolved to
  something that is not an interface, and the check moved on. The declaration claimed a
  conformance nothing verified and nothing reported, which is the quietest way for a mistake to
  survive a compiler. It is `LYR-SEM0078` now, on struct, class, enum and `extend` alike; the code
  already meant exactly this for an interface's parent list, so the catalogue entry is widened
  rather than a second number spent on the same sentence.

### Added

- **An interface member may carry `@Deprecated`.** It was refused because a conformance question
  had no answer: *do implementations inherit the clock?*

  **They do not.** A use that resolves to the interface's member warns; an implementation does
  not — an implementation is not a use, and a conforming type MUST implement what the interface
  requires, so a warning there could not be acted on without breaking conformance. A call on a
  concrete receiver resolves to the concrete method, which is its own declaration and carries its
  own deprecation or none.

  The member restriction is unchanged: only `@Deprecated`, because the module format has no member
  rows. An attribute on the interface DECLARATION is still refused.

  Two tests that pinned the old refusal now pin the new rule. They were right to exist: that is
  what a pin is for — it made the change a decision instead of a drift.

## v2.14.0 — 2026-08-22

The second link of the patch train. `std.io.file` had three conventions for "it did not work",
and one of them could not be told from success.

### Added

- **A read answers `?T`.** `text`, `bytes` and `lines` replace `readText`, `readBytes` and
  `readLines`:

  | | before | now |
  |---|---|---|
  | the file is empty | `[]` | `[]` |
  | the file is not there | `[]` | **`null`** |

  `readBytes` and `readLines` answered an empty array to both, so no caller could tell them
  apart — and the documentation said to ask `exists` first, which is a race dressed up as advice.
  `readText` was already `?string`; it is renamed only so the module has one word for one idea.

  The three old names still work, warn, and carry `until = "3.0"` — the compiler will stop the
  build on the day they are due, which is the mechanism 2.13 shipped for exactly this.

- **A native may return `?T[]`** (`RegisterOptionalArrayReturning`). Nothing about the VALUE
  needed building — an optional over a reference IS the reference — but the binder now checks
  three levels of type, because only the element below the optional and the array separates
  `?string[]` from `?uint8[]`. Without it a host could hand back bytes where the module expects
  lines, and the mistake would surface somewhere else entirely.

### The rule, written down

Two shapes, and each says what it is for:

- a **read** answers `?T` — `null` is "could not", an empty result is an empty file;
- an **operation** answers `bool` — whether it happened. It carries no value, so nothing is lost.

A predicate (`exists`, `isFile`, `isDirectory`) answers `bool` as well, and there `false` is an
answer rather than a failure.

**What none of them carries is a REASON**: a missing file and a permission denied look the same.
That gap is real and left open deliberately — carrying reasons means an error type and a decision
about `throws`, which is the larger question this release deliberately did not answer.

## v2.13.0 — 2026-08-22

The first link of the train that runs ahead of v3.0.0: everything that does not need a major
ships first, on its own, and deprecates what it replaces. This is the mechanism those
deprecations will be written with.

### Added

- **A deprecation may name the version that removes it.** `@Deprecated` carries a second field:

  ```lyr
  @Deprecated { message = "use renew", until = "3.5" }
  pub fn old(): int { return 1; }
  ```

  Building with a toolchain that has reached that version is an error (`LYR-SEM0081`), as is a
  version the compiler cannot read. A deprecation makes two promises — use something else, and
  this will disappear — and only the first was ever written where anyone could see it; the second
  lived in a release note, which is another way of saying it lived in somebody's memory.

  Three decisions in it, each of which could have gone the other way:

  - **The named version is the one that removes it.** `until = "3.5"` fails AT 3.5, not one
    release later, so the failure lands on whoever is preparing that release.
  - **The check sits at the declaration, not at a use.** A form kept past its date is wrong
    whether or not anything still calls it, and dead code would never trip a use-site warning.
  - **It stops the build rather than warning.** A warning about a removal that should already
    have happened is a warning nobody acts on — the same reasoning as the documentation ratchet
    and the corpus-silence invariant.

  Not a second attribute: an `@Sunset` beside `@Deprecated` would be a second mechanism for "this
  is going away", and the two would eventually disagree about a declaration carrying one and not
  the other. An empty `until` is the ordinary policy — warn now, remove at the next major.

## v2.12.0 — 2026-08-22

Bytecode format **3.6**. The interpreter runs the same programs in a third of the instructions,
and the release is about why that is the number that mattered.

### The measurement it started from

An instruction on this VM costs ~6 ns — and costs it **regardless of what it does**. A `br`, an
`add f64` and an `and i64` lie within twenty percent of each other. That is the normal price of a
switch-dispatch stack machine, not a slow interpreter: the dispatch is the whole bill. So nothing
that makes an instruction cheaper moves a program's time, and the only lever is executing fewer.

The loop test of every `while` in the language was four instructions, of which three existed to
move a value onto the operand stack and off it again.

### Added

- **Fused instructions** (format 3.6). Four opcodes that read local slots and write local slots,
  touching the operand stack not at all:

  | | |
  |---|---|
  | `brcmp`, `brcmpk` | compare two slots, or a slot and a constant, and branch |
  | `binll`, `binlk` | `dest = a op b` and `dest = a op k`, for any binary operation |

  A comparison in the arithmetic form writes a `bool`, exactly as the unfused pair leaves one on
  the stack; the destination may be one of the sources, which is what makes `i = i + 1` a single
  instruction. Instruction selection is in the emitter, not in the IR — a fused instruction is a
  property of the encoding, and the IR is the machine-independent form every pass reads.

  ```
  brcmpk lt i64 l0, 10000000 -> bb2, bb3
  binlk add f64 l1 = l1, 1.5
  binlk add i64 l0 = l0, 1
  br bb1
  ```

- **`std.random` draws in a native round.** Three shifts and three exclusive ors written in Lyric
  were 53 instructions, and on this VM a crossing into the host costs about what one instruction
  costs. The state stays in the script: one integer crosses, the next comes back. **The sequence
  is unchanged**, including the replaced zero seed, and it is pinned by a test now — the one
  beside it compared two generators with each other and would have held for any algorithm at all.

### Measured

Same harness, same machine, same session; the baseline is a build with selection switched off and
the old `nextInt`. Two iteration counts differenced, so nothing that happens once is in the
figure, and the instruction counts are read from an `ExecutionBudget` rather than counted by hand.

| case | instr | ns/iter | instr | ns/iter | |
|---|---:|---:|---:|---:|---:|
| | *2.11* | *2.11* | *2.12* | *2.12* | |
| a counting loop | 9 | 44.3 | **3** | **18.2** | **2.4×** |
| an integer accumulator | 13 | 59.2 | **4** | **27.6** | **2.1×** |
| a float accumulator | 13 | 68.7 | **4** | **24.8** | **2.8×** |
| a masked accumulator | 15 | 88.7 | **9** | **61.2** | 1.4× |
| a native call | 14 | 82.4 | **8** | **56.9** | 1.4× |
| `Random.nextFloat()` | 70 | 395.4 | **42** | **199.2** | **2.0×** |
| an array read | 19 | 91.6 | **13** | **65.8** | 1.4× |

The time fell WITH the count rather than beside it, which is the claim the release rests on. What
rose is the average price per instruction (≈4.9 → ≈6.3 ns), and that is the healthy direction:
the instructions the fusion removed were the cheapest ones, the moves.

The rows that gain least say where the remaining work is: a nested expression keeps its
intermediate on the stack, and neither fused form can reach a value that is not in a slot.

### Format

**3.6 against 3.5**: four new opcodes. A producer may emit the unfused sequences instead, and one
that never emits a fused form writes a module any 3.5 runtime accepts; a module that uses one
needs a 3.6 runtime, named at load time.

The §Versioning rule was corrected in the same round. It read "a minor version may only add
skippable sections", which 3.4 was not — the note beside that version said as much, so the
document had contradicted itself since the day it shipped. It now states the compatibility the
format has actually delivered: per MODULE, not per version.

## v2.11.0 — 2026-08-22

Bytecode format **3.5**. One new section, and the whole release is about a name that used to get
lost.

### Added

- **A module records the `opaque type` a field was declared with** (section 14, format 3.5).
  An opaque alias is a distinct type in the language and its underlying type everywhere below the
  checker — that is what makes `x as Entity` free and lets a handle cross a native boundary
  unchanged. The cost showed up on the other side: a host reading the shape of an attributed
  class saw

  ```
  @Saved class Holder { hero: world.Entity, stage: int }   →   i64, i64
  ```

  and a save writer that WANTS to refuse a handle — the slot it names belongs to something else
  after a restart — had nothing to refuse it by. Now:

  ```csharp
  foreach (var field in module.Attributes.FieldsOf(saved.Target)!)
      if (field.OpaqueName is { } opaque)
          throw new InvalidOperationException($"{field.Name} is a '{opaque}' handle");
  ```

  `FieldsOf` returns `AttributeField` records instead of tuples; `Name` and `Type` are unchanged,
  `OpaqueName` is the addition and is `null` for every ordinary field. The name is the leaf
  through arrays and optionals — a field of type `Entity[]` answers `Entity`, and its type still
  says it is an array. A transparent alias resolves through to what it names, because that one is
  not a type of its own.

  **Nothing about the program changes.** The field is the same `i64` it was, no instruction moved,
  and a runtime that ignores the section is a runtime that knows what it knew before. `lyric
  disasm` shows the names where they exist: `names Holder(hero: Entity, stage)`.

### Format

- **3.5 against 3.4**: one new section, OpaqueFields (id 14), skippable in the plainest way — no
  other section refers to it and none of it affects execution. A 3.4 reader loads a 3.5 module
  unchanged, and the other way round; the only difference is whether a host can tell a handle
  from the number it is made of. Unlike 3.4, this one asks nothing of anybody.

## v2.10.1 — 2026-08-22

One fix, reported the day 2.10.0 landed: the new enum argument was unusable in the shape an SDK
actually writes.

### Fixed

- **An attribute's field default holds in every module that uses the attribute.** A default is
  written where the attribute is DECLARED — `layout: Layout = Layout.Shared` in the SDK — and read
  wherever someone writes `@Saved`. What a name in it MEANS is settled when its own declaration is
  checked, and declarations were checked in discovery order, so a use could be checked before the
  declaration it depends on. The result:

  | in another module | |
  |---|---|
  | `@Saved { layout = save.Layout.Separate }` | compiled |
  | `@Saved` | `LYR-SEM0069` |
  | `@Saved { version = 2 }` | `LYR-SEM0069` |

  The same code in a single file compiled, which is the tell. Declarations are checked in
  dependency order now — every module after the ones it imports — the same order globals have
  taken since 2.8, and for the same reason.

  It applies to both forms a default can name: an enum variant (2.10) and a `let` bound to a
  value (2.4).

## v2.10.0 — 2026-08-22

An attribute argument may name an enum variant. The bytecode format goes **3.3 → 3.4**, and this
is the first change to it that an older reader cannot ignore — see below.

### Added

- **A unit enum variant is an attribute argument.**

  ```lyr
  pub enum Layout { Packed, Separate }

  pub struct Saved :: [OnFunction] { layout: Layout = Layout.Packed }

  @Saved { layout = Layout.Separate }
  pub fn store(): void { }
  ```

  A vocabulary written as an enum is checked by the TYPE SYSTEM at the use site: `Layout.Seperate`
  is a compile error, where the same typo in a string is a row nobody ever matches — the fault
  class attributes closed for entry points, one field deeper. It works as a written argument, as a
  field default, and through a `let` bound to a variant, because one resolution walk answers all
  three.

  A variant **with a payload** is refused, and the message says why rather than repeating "must be
  a literal": a row holds one value per field, and a payload is values of its own.

  A host reads both halves — `Text` is the qualified variant (`Layout.Separate`), `AsInt` its tag.
  The disassembler prints the name too.

### Changed

- **Bytecode format 3.4**: `ConstValue` gains one form, an attribute value of enum type written as
  the variant's tag. The value names no enum — the field's type does, and the enum's entry names
  its variants, so the name is resolved rather than stored twice.

  **The compatibility note that matters**: the Attributes section is skippable as a whole, but a
  reader that does read it meets a tag it has no case for. A module whose attribute rows use an
  enum value therefore does **not** load on a runtime older than this one; a 3.4 module without
  such a value loads unchanged. That is the same forward path `co.next()` took in 2.2.0 — the
  module that uses the new thing is the module that needs the new runtime.

- **`LYR-SEM0066` says what it now allows**: a number, a string, a char, a bool, a unit enum
  variant, or a `let` bound to one.

## v2.9.0 — 2026-08-22

An editor can attach to a program a host is already running. The bytecode format stays **3.3** and
the language gains nothing.

### Added

- **`DapServer` serves a controller you already hold.** A second constructor takes a
  `DebugController` and the directory the scripts were compiled from; the client sends `attach`
  where it would otherwise send `launch`, and everything after that is the protocol as it was.
  Nothing is compiled, nothing is started — the program is running, which is the point. A game has
  no `main` to launch, and the bug worth stopping at is rarely the one at startup.

  One server per controller, which answers what a host with several scripts would otherwise have
  to invent: which program a `setBreakpoints` is about is decided by the connection it arrived on.
  The transport stays the host's business — the constructor takes two streams, so a socket, a pipe
  or anything else works without the adapter knowing about it. `lyrdbg` is unchanged: it launches,
  and an attaching adapter lives in the host's own process.

- **`DebugController.Detach()`** — gives the program back: breakpoints go, a parked thread is
  released, and the event stream ends. It is what a session needs when it ends without the program
  ending, and the attaching server calls it on `disconnect`. Without it a game whose editor
  crashed would stand at its breakpoint for good, and the breakpoints nobody reads any more would
  park it again on the next frame. A detached controller is spent; attaching again means a new
  one.

  A launched session is unaffected: there the process is the session, and ending it is the whole
  answer.

## v2.8.0 — 2026-08-22

Module constants initialize in dependency order, so a file compiles the same way whoever compiles
it. The bytecode format stays **3.3**; more programs compile than before and none fewer.

### Fixed

- **A module-level `let` may read one from a module it imports.** The order of initialization
  followed the order in which the entry file happened to discover the modules, so a THIRD module
  decided whether a SECOND one compiled:

  | the entry imports | `pub let doubled = a.width * 2;` in `b` |
  |---|---|
  | `a`, then `b` | compiled |
  | `b`, then `a` | `LYR-SEM0057` |
  | only `b`, which imports `a` itself | `LYR-SEM0057` |
  | `b` on its own | `LYR-SEM0057` |

  The import is the dependency statement, and the compiler had already followed it to load the
  file. Globals now initialize module by module in dependency order — every module after the ones
  it imports — and in declaration order within a module, which is the rule §4.3 of the
  specification now states.

  **Which file you compile no longer changes the answer.** That is the half that made this a
  defect rather than a wart: a host compiling every file as its own entry — to read its attribute
  rows before deciding what to load — saw errors `lyric check` never showed, and a project could
  look green for months and still refuse to start.

  Unchanged: the rule inside one module, where reading a constant declared further down is still
  `LYR-SEM0057`, and import cycles, which the resolver refuses as `LYR-RES0005` before the
  question arises. The diagnostic's message says what the order is now.

## v2.7.1 — 2026-08-22

One fix, to a request the debug adapter left unanswered.

### Fixed

- **`lyrdbg` answers `setExceptionBreakpoints`.** An editor configures exception breakpoints as
  part of its startup sequence — after the `initialized` event, before `configurationDone` —
  whether or not the adapter offers any filters to set. This one offers none and answered the
  request with an error, and a client that treats a failed configuration request as fatal never
  gets to `configurationDone`: the program stands there launched and never started, with no output
  and nothing to see.

  There is still nothing to set and nothing to report, so the answer carries no body. What changed
  is that it is an answer. Nothing about breakpoints, stepping or a running session behaves
  differently, and a client that never sends the request sees no change at all.

## v2.7.0 — 2026-08-21

One overload, and with it the debugger reaches the shape an embedded script actually has. The
bytecode format stays **3.3** and the language gains nothing.

### Added

- **`LoadedProgram.Invoke(index, debugController, args)`.** Since 2.3 the toolchain has had
  breakpoints, stepping, the call stack, locals and evaluate — offered at exactly one place,
  `RunEntry`, which starts a program at its `main`. A game has no `main`: its entry points are the
  functions a host calls once per frame through `Invoke`, so none of that machinery was reachable
  from a host. The budget got this shape in 2.4; the debugger gets it now.

  The call runs on the caller's thread and a breakpoint parks it, so the commands come from
  another one — the same arrangement `DebugController.Start` makes with the roles swapped. A
  controller survives across calls: its breakpoints hold for every invocation it is passed to, and
  a call into a function nothing breaks on returns without stopping. No `Exited` event arrives,
  because nothing ended — the host simply stopped calling — so the event stream stays open while
  the game runs.

  There is deliberately no overload taking a debugger and a budget together: a session parked at a
  breakpoint would spend a budget on standing still.

  What it does not do is keep a window drawing: the parked thread is the game's own. Drawing
  through a breakpoint needs an interpreter that can return to its host mid-instruction and resume
  later, and this one keeps its frame stack on the CLR stack. Guide 21 says so rather than leaving
  it to be discovered.

## v2.6.0 — 2026-08-21

A compilation error tells an embedding host WHERE it happened, and a panic hands over its
backtrace. Both were already known inside the toolchain and stopped at the boundary. The bytecode
format stays **3.3** and the language gains nothing.

### Added

- **`EmbeddingException.Diagnostics` carries file, line and column.** A compiler diagnostic holds
  a span, which is an index into the compilation's source manager plus offsets — and that manager
  belongs to the compilation, so a host caught a code and a message and nothing else. In a project
  of thirteen `.lyr` files that is the question "in which one?" every time, where the command line
  had been printing `src/held.lyr:129:15: error[LYR-SEM0002]: …` all along.

  The place is resolved at the throw, where the manager is still in hand. `File`, `Line` and
  `Column` stand on the diagnostic and on every note under it; `ToString()` gives the one-line form
  the command line prints. An error one import away carries THAT file's path — naming the entry
  file would be confidently wrong, which is worse than naming nothing.

- **`ScriptPanicException.Backtrace`** — the Lyric call stack, innermost first, each frame naming
  its line while the module carries a source map. The frames existed; reaching them meant naming
  `LyricPanic`, a type of the runtime assembly this API exists so a host need not reference.

### Changed

- **The element type of `EmbeddingException.Diagnostics` is now `ScriptDiagnostic`** rather than
  the compiler's `Diagnostic`. `Code`, `Severity` and `Message` keep their names, so host code
  reading those compiles unchanged; what goes is `Span`, which no host could resolve — the very
  reason for this release.

## v2.5.1 — 2026-08-21

One fix, to a promise the formatter's own chapter makes.

### Fixed

- **`lyric fmt` breaks operator chains at the 100-column limit.** A condition of three
  comparisons ran to 140 characters and stayed there, idempotently: `BinaryDoc` held no line
  opportunity at all, so a chain could not break however long it grew. The limit is documented as
  the tool's contract, and it now holds for expressions too.

  A chain that does not fit breaks before **every** operator of its precedence level, indented
  one step — the operator leads its line, as PEP 8, rustfmt and the .NET style default all
  settled on. The level breaks as a unit: `a && b && c` is one decision, so no staircase of
  nested pairs. A tighter level inside stays flat while the looser one breaks.

  One shape is deliberately left alone: a chain with an operand that breaks by itself — a `match`
  or `if` expression, a lambda with a block — stays as it is, because a group around it could
  never be flat and the chain would break for a reason that has nothing to do with the width.

  **Formatted files can change shape**: a `lyric fmt --check` in CI may report files that were
  clean before. Nothing in this repository's own corpus changed, which is how narrow the
  reformatting turned out to be.

## v2.5.0 — 2026-08-21

One requirement from the embedder, and the documentation gap beside it. The bytecode format stays
**3.3**; nothing on the wire changes, which is the whole finding.

### Fixed

- **A native signature may name a value struct of ANOTHER SDK module.** An SDK of several files
  declares its `Vec2` once; before this only the declaring module could name it, so a second
  module (`engine.camera.toWorld(x, y): world.Vec2`) was `LYR-IR0001` — "non-primitive type in a
  declared signature" — whether the type was imported selectively or written module-qualified.
  Both forms work now, as parameter and as return.

  It is the same shape as the imported-alias fix of 2.2.1, one function away in the same file:
  the lookup was module-local and never asked the resolver. The 2.2.1 note called the restriction
  "documented and deliberate" — that was too generous. Its reason (an alias has nothing to
  flatten) explains why the alias fix did not carry structs along; it does not explain why a
  foreign struct may not be flattened, and there is no such reason. What crosses the wire is a
  LAYOUT, a layout belongs to the program rather than to the file that wrote it down, and the
  host is held to it by the same load-time check as before.

  Unchanged: a struct in a native signature flattens to scalars and strings, so a field that is
  an array or an object is still refused — crossing a module line changes nothing about what the
  host would have to know.

### Documentation

- **The `…Int` family of `std.math` is named in the guide.** `clamp` takes floats and `clampInt`
  takes ints, as `min`/`minInt` and `abs`/`absInt` do, because the language has no overloading and
  the library distinguishes by the type in the name. Reaching for `clamp` with three `int`s and
  getting `cannot assign 'int' to 'float'` is the convention working as designed — but chapter 13
  never said so where someone would look for it.

## v2.4.0 — 2026-08-21

M31: two additive answers to what an embedder found in production. A host can bound how long
foreign code runs, and an attribute argument may name its value instead of repeating it. The
bytecode format stays **3.3**, and a module compiled by 2.3 loads unchanged. Two conformance
cases activate with this release (`//! since: 2.4.0`); the suite stands at 90.

### Added

- **An instruction budget for embedded code.** `new ExecutionBudget(2_000_000)`, handed to
  `Instantiate` or to a call, stops a script that will not stop by itself:

  ```csharp
  try { instance.CallVoid("onUpdate", budget, 0.016); }
  catch (ScriptBudgetException) { mods.Disable(instance); }
  ```

  A capability decides what a script may REACH; `while (true) { }` needs none, and until now
  nothing bounded it. The budget counts **instructions, not milliseconds**, so the same script
  under the same limit stops at the same instruction on every machine — a wall clock cannot
  promise that, and a replay needs it. `Consumed` after a call that fits is how a host arrives
  at a number worth setting; `Reset()` refills; one budget passed to several calls bounds a
  whole frame across several scripts, and a host function calling back in draws from the same
  one.

  `Instantiate` takes one because the constant initializer runs there — a module-level
  `let x = spin();` used to hang the load itself, before the host had called anything.

  The stop is `LYR-CAP0002` and arrives as a **panic**: the script cannot catch it and no
  `defer` runs behind it, which is what makes it worth having against code you do not trust.
  `ScriptBudgetException` derives from `ScriptPanicException`, so a host written before this
  keeps catching what it caught — the separate type is there to tell "this script is broken"
  from "this script was still working". What it does NOT bound is host time: a native of yours
  that blocks for a second is charged one instruction.

- **An attribute argument may name its value.** Beside a literal, an argument may be a `let`
  whose initializer is one — through a chain of them, across modules, imported selectively or
  written module-qualified, and a `static let` on a type the same way:

  ```lyr
  pub let CLEARED = "tetris.cleared";

  @On { event = CLEARED }
  pub fn onCleared(): void { }
  ```

  This is what lets a program publish a vocabulary — event names, kinds, versions — and have
  its consumers checked. Repeating the raw string was the last place where a typo produced a
  handler nobody ever calls, which is the fault class attributes closed for entry points.

  It is **not** constant folding: `let LIMIT = 1 + 2;` stays rejected, because the value has to
  stand in the source and this language folds nothing anywhere. One edge worth knowing: the
  named form is slightly stricter than the written one, since `@A { n = 5 }` adapts the literal
  to a narrow field while `let N = 5;` is already an `int` — a narrow field wants
  `let N: int32 = 5;`.

## v2.3.1 — 2026-08-21

The post-2.3.0 audit's patch wave: four measured bugs, none of them reachable from a program
that was doing anything unusual. The bytecode format stays **3.3**, and the language gains
nothing — three of the four were valid programs the toolchain mishandled. Three conformance
cases activate with this release (`//! since: 2.3.1`); the suite stands at 88.

### Fixed

- **A parent interface's default method works through a child-typed value.** `c.describe()`,
  where `describe` is a default declared on the parent of `c`'s interface, was an internal
  compiler error in Debug and a wrong receiver slot in Release — the optimizer had resolved
  the slot to the parent's function and called it directly with a child-typed value, which the
  language does not convert either. All three routes to such a default are fixed and pinned:
  through an interface-typed value, through a constraint naming the child, and through an
  element of an interface-typed array. The constraint route had a second gap of its own and
  reported "'C' has no 'describe'" from the lowering.
- **An array literal gives its elements the element type.** `let xs: (?int)[] = [null, 5];`
  was accepted by the checker and refused by the lowering ("'null' in a position without an
  expected type"), and `let xs: Shape[] = [Sq { }];` put class references where interface
  values were declared — an internal error in Debug, a wrong dispatch in Release. An element
  is a context position like every other now.
- **A redirected stream carries UTF-8.** On Windows the console's code page encoded redirected
  output too, and `lyrrepl` set that shared code page unconditionally — so a tool running
  beside a REPL could have its output best-fit-mapped, turning an em dash into a hyphen. Every
  tool now writes UTF-8 into a redirected stream and reads UTF-8 from a redirected stdin; the
  code page is set only for a console that really is one. This is what made individual
  process-spawning tests fail sporadically under load since M16.
- **A float renders with a lowercase exponent.** `println(f"{1.0e21}")` wrote `1E+21`, where
  C, Go, Python, JavaScript and Rust all write `1e+21`. `std.string.fromFloat` backs the
  f-string lowering, so its output is program behaviour: the shape is now specified (spec §11)
  and pinned — shortest round-trip, plain decimal while the decimal exponent lies in `-4 .. 16`
  and scientific outside it, `Infinity` / `-Infinity` / `NaN`, `-0` for negative zero. The
  disassembler, the IR printer and the debugger's variables panel render through the same one
  place.

## v2.3.0 — 2026-08-20

M30: the toolchain learns to debug. Breakpoints, stepping, the call stack and the variables
panel, in any editor that speaks the Debug Adapter Protocol — the VS Code extension wires it to
F5. The bytecode format goes **3.2 → 3.3**; the change is one strippable section, so a 3.2
runtime loads a 3.3 module unchanged, and every 2.x module keeps loading here.

### Added

- **`lyrdbg`, the debug adapter — the eleventh binary.** An editor launches it over stdio. It
  compiles the program itself, in the debug shape — source map, debug info, optimizations OFF,
  because an inlined callee has no frame to show — so what you debug is always the file in the
  editor; a prebuilt `.lyrbc` launches as it is. Breakpoints stop before the line runs, slide
  from a blank line to the next mapped one, and hit on every loop pass; stepping is
  line-granular with the standard over/in/out rules; a pause lands before the next instruction.
  The panels show the real frame stack with source lines, the locals of any frame, a Globals
  scope, and structured values expanded — struct and class fields by name, enum variants with
  their payload, arrays by index, interface values as their concrete type. Hover and the debug
  console evaluate dotted name paths (`player.pos.x`); expressions are out by design — half an
  expression compiler answers wrongly. The program's own stdout/stderr arrive as labeled output
  events; a panic ends the session with its message, backtrace and exit code 101.
- **Bytecode format 3.3: the DebugInfo section (id 13).** The names of local and global slots,
  strippable like the source map, written by default; a compiler-created slot carries the empty
  string and is never shown. The Names section (id 12) becomes a floor instead of a ceiling:
  with debug info on it carries field names for ANY named type, so a debugger can expand an
  object. `lyrc build --no-debug-info` strips both back to the 3.2 shape; `lyrvm info` reports
  `source map` and `debug info` presence.
- **`CompilerOptions.DebugInfo` and `CompilerOptions.Optimize`** in the frontend library: the
  debug shape is available to any host that compiles.
- **Guide chapter 21 — Debugging**, including the three stated limits: the global initializer
  runs before the debugger attaches, standard-library lines are not steppable, and optimized
  bytecode shows the optimizer's world.

### Fixed

- **`tools/Bench` compiles again.** The 2.0 deprecation removal took `std.collections.emptySet`
  with it and the harness's `set_iter` case was never migrated; every run died before the first
  number. The case uses `Set<int>.empty()` now, and a case that fails to compile names itself
  and its diagnostics.

## v2.2.1 — 2026-08-20

One fix, found by the embedder the same day: the specification's §3.5 promises that an opaque
alias resolves to its underlying in a native signature — without restricting where the alias
was declared. The toolchain under-delivered.

### Fixed

- **An imported opaque type resolves in a native signature.** An SDK of several modules
  declares its handle type once (`engine.world` owns `TextureId`) and names it in a sibling's
  natives (`engine.assets`: `pub fn load(name: string): TextureId;`) — that was `LYR-IR0001`
  ("non-primitive type in a declared signature") while the same alias resolved fine in the
  declaring module and in every ordinary signature. Both import forms work now, selective and
  module-qualified, in scalar and array positions; transparent aliases resolve the same way.
  Value structs stay module-local in native signatures — that restriction is documented and
  deliberate, an alias has nothing to flatten.

## v2.2.0 — 2026-08-20

The A8 wave: both coroutine edges Erato's register filed after building its cutscene driver,
plus one the fix uncovered. The bytecode format stays **3.2**; a module that never calls
`next()` loads on every 2.x runtime. Four conformance cases activate with this release
(`//! since: 2.2.0`); the suite stands at 85.

### Added

- **`co.next()` — the safe pull.** It advances a coroutine exactly like `resume` and answers
  `?T`: the value, or `null` once the body has run to its end — and `null` stays the answer on
  every further call, where `resume` keeps its promised panic. A `Coroutine<void>` answers
  `bool` (did it advance?), so `while (p.next()) { }` drives it out; a `Coroutine<?T>` refuses
  the form (`LYR-SEM0080`) because `null` would mean two things there — drive it with `resume`
  and a protocol of your own. The name and shape are `Iterator<T>.next()`'s on purpose.

  A query that does NOT pull (`isDone`) was probed and rejected: a pull-based coroutine cannot
  know whether another value comes without running the body, which is why no generator API in
  Python, JavaScript or C# has one. The pull with an end signal is the honest form.

  On the wire, exhaustion is read back through the compiler-bound native
  `std.core.coroutineIsDone`; an older runtime rejects a module that uses `next()` at load time
  with that name in the message — the format's designed forward path.

### Fixed

- **`Coroutine<T>` works as a field type.** A class or struct field, and a type argument
  (`List<Coroutine<T>>`), used to be refused with `LYR-IR0001` ("type 'Coroutine' (not a
  class)") while the same type worked as a parameter and a local. A driver now holds its
  coroutines directly instead of hiding each behind a captured closure.
- **A bare `return;` in the middle of a coroutine body works.** It compiled to a valueless
  return from a value-yielding body — an internal compiler error in Debug, malformed bytecode in
  Release, and the coroutine was never marked exhausted. It is now exactly the run-through exit:
  the next `resume` panics, the next `next()` answers `null`. (`return;` in tail position, the
  common form, was always fine.)

## v2.1.1 — 2026-08-20

One fix, found the day of 2.1.0 by the first embedder to re-pin: a compiler crash on a form
the language always meant to allow.

### Fixed

- **A static call through a module-qualified type works.** `import std.random;` followed by
  `random.Random.seeded(1234)` crashed the compiler with an internal error out of the lowering
  ("type not lowerable") — the qualified type name got an unreported error type instead of a
  diagnostic. The form now compiles and dispatches exactly like `Random.seeded(1234)` after a
  selective import; a qualified type name standing alone in value position reports
  `LYR-SEM0052`, and a qualified generic without type arguments reports `LYR-SEM0063`, both as
  the bare name always has.

## v2.1.0 — 2026-08-20

The ergonomics wave: two additive changes the audit measured the edges of. Four conformance
cases activate with this release (`//! since: 2.1.0`); one 2.0 case pinning the old
non-context rule retires with its sentence.

### Added

- **`@Deprecated` reaches members.** A method, field or `static let` of a struct, class or
  enum — and an extend method — may carry `@Deprecated`; every use warns at the use site,
  exactly like a deprecated free function. Only this one attribute is admitted there: the
  module format has no member rows, and `@Deprecated` is the attribute that needs none.
  Interface members stay attribute-free — deprecating an abstract member would raise
  conformance questions nobody has answered.
- **The adaptation context propagates structurally.** `let xs: int64[] = [1, 2, 3];`,
  `let i: int64 = if (c) 4 else 5;` and the match twin compile now: in a §3.1 context the
  array elements and the arms check against the context type, an unsuffixed literal adapts,
  and a misfit errors at the element or arm. Without a context, elements and arms unify among
  themselves as before. Parameter defaults thread their context too.

## v2.0.1 — 2026-08-20

The first harvest of the deep audit: seven bugs measured against the now-normative
specification, fixed as one wave. Seven new conformance cases activate with this release
(`//! since: 2.0.1`); the suite stands at 78.

### Fixed

- **`a..=hi` reaches the type's maximum.** The inclusive range desugared to `..hi+1`, which
  wraps at the bound — `for (_ in max-2..=max)` ran ZERO times. Inclusive ranges ride their
  own adapter with a done flag now; no arithmetic touches the bound.
- **Ranges over every width and signedness.** A range over `uint8`/`int16`/… produced
  malformed IR that only the Release verifier-skip let run; a `uint` range crossing 2⁶³
  compared SIGNED and ran dry. Bounds now widen into a signed or unsigned carrier, and the
  loop variable converts back at its own width.
- **`defer` belongs to the block.** A defer in a loop body registered once into the function
  scope: it fired once, with the last iteration's values, after the code following the loop.
  Loop bodies are scopes now — the defer runs at every iteration's end, `continue` and
  `break` included, draining exactly the scopes being left.
- **`let x = null;` and `let xs = [];` report instead of crashing.** Both drove an unhandled
  internal exception through the lowering. They are `LYR-SEM0010` now: the initializer fixes
  no type, the binding needs an annotation.
- **An oversized literal no longer reinterprets.** `let x = 9223372036854775808;` compiled
  and held −9223372036854775808 — the magnitude's raw bits. A literal that stays at the
  default `int` must fit `int`; the same magnitude still adapts to annotated `uint`
  positions.
- **An integer literal meets a float exactly.** `let g: float = 9007199254740993;` (2⁵³+1)
  adapted with a silent rounding; "fits" is exact now, for `float` and `float32` alike.
- **A `throws` clause on `main` is refused** (`LYR-SEM0021`). It compiled, and a thrown
  exception left the program as the `LYR-VM0010` panic the specification calls unreachable
  from source.

### Improved

- "cannot assign 'T' to 'T'" names its cause: when the two displays collide, the message says
  the types differ by identity — declared in different scopes, or a generic call
  instantiating itself at a larger type, which monomorphization refuses.
- A contextless generic construction reports `LYR-SEM0026` once, without a follow-up
  "cannot assign" per field.
- A new test pins the §11 contract: every native the shipped stdlib declares is bound by the
  default registry (`std.build` excepted — the build runner is its host, now said in §11).

## v2.0.0 — 2026-08-20

The specification is **normative** from this release on: `lyriclang/lyric-spec` defines the
language, the toolchain implements it, and a divergence is a toolchain bug. The major cuts the
SOURCE surface — everything the 1.x deprecation clocks announced — while the bytecode format
stays **3.2** and bytecode compiled against 1.x keeps loading.

### Removed — the 2.0 cut

Everything `@Deprecated` announced through 1.x is gone from the source surface. The registry
still binds the old NATIVE names, so bytecode compiled against 1.x keeps loading; what the cut
takes is the ability to write the old forms in new code.

- **The free string forms** (`length(s)`, `trim(s)`, `toUpper(s)`, … — 27 declarations): the
  method API (`s.length()`, v1.15) is the one form. `concat` and `repeat` stay free — they
  back `+` and `*` — and the `fromXxx`/`parseXxx` families keep their names.
- **The free constructors** `emptyList`, `emptyMap`, `emptySet`, `newStringBuilder`:
  constructors live on the types (`List<T>.empty()`, `StringBuilder.new()`, v1.12).
- **`std.math.Random` and `newRandom`**: randomness lives in `std.random` (v1.14).
- **`write`/`writeln`**: `print`/`println` take any `Display` value (v1.14).
- **`StringBuilder.length()`**: it counted appended PIECES, an implementation detail; measure
  the built string. (It never carried `@Deprecated` — an attribute cannot sit on a member —
  its doc announced the 2.0 removal instead.)

### Changed

- **`Hashable<T>` declares `Equatable<T>` as its parent.** A hash table cannot exist without
  equality; demanding the hash without the comparison was a lie by omission. A key constraint
  is `K :: [Hashable<K>]` alone — `Map`, `Set` and their helpers dropped the second
  constraint. A type conforming to `Hashable` now implements `hash` AND `equals`.
- **`LYR-SEM0074` is an error.** Calling a static extension method through an instance was a
  warning through 1.x with the message announcing this change; the clock has run out. The one
  1.x→2.0 severity change, recorded as such in the specification (§12.1).
- **`docs/Grammar.md` and `docs/Bytecode.md` are checked mirrors.** The canonical home of both
  is `lyriclang/lyric-spec` (chapters 02 and 13); CI diffs the copies here against the
  specification, so drift fails the build.
- **A library prunes from its `pub` surface.** A compile without an entry point takes the
  `pub` functions of the compiled modules as reachability roots — a library's surface decides
  its contents, and the standard library no longer ships whole inside every library or
  embedded script. Observable at the host boundary: a private function nothing public reaches
  is not in the module (`Defines` says so), which is why this waited for the major.

## v1.16.0 — 2026-08-19

The language has a specification: `lyriclang/lyric-spec` holds twelve chapters and a
conformance suite, non-normative until 2.0 — and from this release on the semantics are
FROZEN. Two toolchain fixes came out of writing it. The bytecode format stays **3.2**.

### Fixed

- **`{{` and `}}` in f-strings produce a literal brace** — promised by the grammar since 1.0,
  honored by the lexer since this release: `f"json: {{\"k\": {n}}}"` renders braces instead
  of a parse error. A lone `}` in the text stays ordinary text. Found by the spec audit.

- **`catch (e: Throwable)` catches now.** It compiled — the exception analysis treats an
  interface catch as handling — and then never caught: the handler carried the interface's
  type id and the runtime compared it against the thrown CLASS, so the exception flew past a
  clause the compiler had accepted. Found by the conformance suite on its first run. The
  explicit `Throwable` catch is the catch-all now, identical to `catch (e)`; a catch naming
  any OTHER interface is refused with a diagnostic until the handler table can express a
  conformance test — the alternative was a clause that silently caught nothing.

## v1.15.0 — 2026-08-19

The freeze prep: the design leftovers settled before the spec freezes semantics. `opaque type`
arrives, the string API becomes methods, iterator chaining gets its documented No — and a
latent function-id collision in the lowering falls. The bytecode format stays **3.2**.

### Fixed

- **A function-id collision in the lowering**, latent since struct-returning natives: the
  global initializer's slot was reserved only for DECLARED globals, but a struct-return buffer
  CREATES one during body lowering — and once a body also requested an extension method (the
  new string methods do), initializer and extension landed on the same id, and calls
  mis-spliced into the wrong function. The initializer draws from the shared id counter now,
  and the function list refuses id holes with a named internal error instead of a silent
  mis-splice.

### Added

- **Strings have methods**: `s.trim()`, `s.split(",")`, `s.contains(x)`, `s.length()` — 26
  methods via `extend string` in `std.string`. The free forms warn as **deprecated** and go
  with 2.0; `concat` and `repeat` stay free (they back `+` and `*`), and the type-directed
  families (`fromXxx`, `parseXxx`) keep their names. The methods come with any import of the
  module; a file needing no free name writes `import std.string as strings;` — and an import
  whose extensions are used no longer counts as unused. `s.length()` stays a call because it
  costs O(n), and every method returns a NEW string.

- **`opaque type`**: an alias with a new IDENTITY over the same layout —
  `pub opaque type Entity = int;`. Nothing converts implicitly in either direction; the explicit
  `as` to exactly the underlying and back is the one crossing; `==`/`!=` compare within one
  alias; arithmetic, ordering, constraint satisfaction and f-string rendering are refused. At
  runtime the value IS its underlying (the cast costs nothing), and a native signature resolves
  the alias to the underlying — an SDK's handle crosses the host boundary as a plain number
  while scripts can neither forge one nor leak it. Neither `opaque` nor `type` is a keyword;
  both stay usable as identifiers.

## v1.14.0 — 2026-08-19

The std polish, born from a line-by-line audit. The string module stops being quadratic, the
print family collapses to one generic concept, the collections learn the operations daily use
kept reaching for, arrays cross the native boundary as parameters for the first time — and two
new modules arrive: `std.random` and `std.time`. The bytecode format stays **3.2**.

### Added

- **`print`, `println`, `eprint` and `eprintln` take any `Display` value**: `println(42)`,
  `println(true)`. The string forms keep working unchanged — a string displays as itself — and
  `write`/`writeln` warn as **deprecated**; they were the same thing under a second name.
  Bytecode compiled before this release keeps running.

- **Collections round out**: `List` gains `insert`, `removeAt`, `first`, `last`, `reverse` and
  `swap`; `Map` gains `getOr`, `clear` and `entries` — key and value in ONE walk, without the
  second probe per key; `Set` gains `clear` and is `Iterable`, so `for (v in set)` walks it
  directly. `clear` on all three keeps the backing for reuse; the values are released all the
  same.

- **`std.iter` gains `flatMap`, `chunks`, `reduce` and `first`.**

- **Arrays cross the native boundary as parameters** — the bytecode format always allowed it
  (§3 type grammar; format stays **3.2**), the registry just never used it. On top of it:
  `std.io.file.writeBytes` and `appendBytes` (the write side readBytes was waiting for),
  `std.string.utf8Encode` and `utf8Decode` — the strict bridge: invalid bytes answer `null`
  instead of the U+FFFD replacement `readText` documents — and `fromChars` became one native
  call instead of one string per character.

- **`std.random`**: the generator moved out of `std.math` — randomness is not arithmetic —
  and gained what it was missing there: `shuffle` (Fisher–Yates over a `List`), `choice` and
  `nextGaussian`. Deterministic, seeded by the caller, no capability. The `std.math.Random`
  twin stays one release as a deprecated migration path.

- **`std.time`**: `Instant` and `Duration` as value structs over epoch milliseconds —
  `b.since(a)`, `a.plus(d)`, and `iso()` rendering UTC ISO 8601 with floor semantics, so an
  instant before 1970 lands in the right day. Gated by `osAccess`, the same bit as `std.os`:
  reading the clock is a question to the environment, and a new bit would be a contract change.
  The subtraction is a named method, not an operator — `Instant - Instant` yields a Duration,
  and the operator interfaces are homogeneous by the v1.13 decision.

### Fixed

- **`std.string` stops being quadratic.** `StringBuilder.build` and `join` folded left and
  copied the whole result once per piece — both are one native join now; `replace` moves
  untouched stretches as whole substrings; the searches, parsers and trims index a character
  array instead of calling O(n) `charAt` per position. Same results, different cost curve.

- Audit rests: `std.fmt` loses its German locals, `std.io.file` a torn doc fragment, and
  `std.io.console` sorts a native above the "written in Lyric" divider it contradicted.

## v1.13.0 — 2026-08-19

The language gaps close. Interface inheritance arrives — one parent, implied through the whole
chain — compound assignment reaches through the operator interfaces, block lambdas infer their
return type, and `std.core` becomes the import-free root of the library. One question got its
documented No: heterogeneous operator arithmetic. The bytecode format stays **3.2**.

### Added

- **Interface inheritance**: an interface may declare one parent — `interface Labeled :: [Named]`.
  Conforming to the child implies conforming to the whole chain: implementing types provide the
  chain's abstract members (a missing one names the implying interface), inherit its default
  methods, satisfy parent constraints, and carry into parent-typed interface values. A value of
  the child's interface type answers the parent's members too. The rules: at most one parent
  (several requirements side by side are constraints: `<T :: [A, B]>`), only interfaces, no
  cycles (`LYR-SEM0078`), and no redeclaring a chain member (`LYR-SEM0079`) — an inherited
  member keeps its declaring interface, so the same call cannot dispatch two ways. What a chain
  does NOT add: a child interface *value* does not convert to the parent's type — conformance is
  implied for the implementing type; take the concrete value through the parent directly.
  `std.core` does not adopt `Hashable :: [Equatable]` yet: changing what every conforming type
  must implement is a breaking cut reserved for 2.0.

- **Compound assignment reaches through the operator interfaces**: `v += w` on a type conforming
  to `Add<T>` now compiles for variable targets (locals, captured variables) instead of
  reporting `LYR-SEM0003`. Field and element targets stay written out — the desugaring would
  evaluate the object or the index twice, and that stays visible in source.

- **Block lambdas infer their return type**: `(x: int) => { return x * 2; }` needs neither an
  annotation nor a context anymore — the type comes from the body's `return` statements,
  unified like match arms (`return null;` widens to the optional). This also closes the
  open-generic case: `apply(5, (n) => { … })` binds `U` from the block. A non-void inferred
  lambda still needs return coverage, and disagreeing returns are one error at the lambda.

### Changed

- **`LYR-PAR0039` retired**: `interface B :: [A]` parses since this release; everything the
  parent list may not be is a semantic message now, not a parse error.

- **`newStringBuilder` warns as deprecated** — the piece v1.12 had to leave out. `std.core`
  imports nothing anymore: its extensions use private duplicates of six string natives
  (`fromInt` through `charAt`; the registry binds both names to the same host function), which
  makes `std.core` the library's root — and `import std.core { Deprecated }` inside
  `std.string` legal. Public API is unchanged; existing bytecode keeps running.

### Fixed

- **`@Deprecated` keeps its promise**: it emits no metadata row and roots nothing. Previously a
  non-generic deprecated function survived dead-code pruning in every importing program — dead
  code carried along exactly because it was marked for removal.

## v1.12.0 — 2026-08-19

The standard library grows up. Every public item is documented, constructors live on the types,
the first real deprecations start their clock, and the library tests itself — in Lyric. Two
compiler fixes came out of the work. The bytecode format stays **3.2**.

### Added

- **Constructors on the types**: `List<T>.empty()`, `Map<K, V>.empty()`, `Set<T>.empty()`,
  `StringBuilder.new()` and `Random.seeded(seed)`. The free functions `emptyList`, `emptyMap`,
  `emptySet` and `newRandom` still work and warn as **deprecated** — the first real uses of
  `@Deprecated`, and their removal lands with the next major. (`newStringBuilder` points at its
  successor in the documentation; its attribute waits on `std.core` visibility inside
  `std.string`, where the import would be a cycle.)

- **`std.io.file.readBytes`**: the whole content as raw bytes, undecoded — the answer
  `readText` cannot give, because its UTF-8 decoding turns invalid bytes into U+FFFD. Writing
  bytes is not there yet: an array has never crossed the native boundary as a parameter, and
  that machinery is a change of its own.

- **The standard library tests itself.** `stdlib-tests/` holds behavioral tests written in
  Lyric and run by `lyric test`; the build runs them, and both repository invariants —
  formatted, and compiling in silence — cover the directory.

- **Every public item of the standard library is documented** — hover and the reference site
  answer everywhere — and a test pins completeness, not a count: new API without documentation
  is a red build.

- **A bare import that shadows a builtin type warns** (`LYR-SEM0077`): `import std.string;`
  binds the name `string`, and the annotation then names the module. The warning says the way
  out; using the shadowed name as a type is now a proper error naming the trap — previously it
  CRASHED the compiler on the local-annotation path.

### Changed

- **`@Deprecated` may sit on generic declarations** — the one exception to the
  no-attributes-on-generics rule, because its consumer is the compiler and no metadata row is
  involved; none is emitted there.

- **A static call on a generic instance substitutes the caller's type parameter**:
  `List<T>.empty()` inside your own generic function works now; previously the lowering met the
  bare `T` and failed with an internal error.

- Two parameters of `std.string.replace`/`replaceFirst` are named `replacement` (signature help
  used to show a German name); every remaining German local and section header in the library
  is English now.

## v1.11.0 — 2026-08-19

Attributes stop being decoration. One is now read by the compiler — `@Deprecated` — and one by
a new tool: `lyric test` runs every function marked `@Test`. The bytecode format stays **3.2**,
and no existing program changes meaning.

### Added

- **`@Deprecated`, the first attribute the compiler reads.** From `std.core`, on a function, a
  type or a module: every use warns (`LYR-SEM0076`) at the use site, the note points at the
  attribute, and `message` says what to use instead. Resolved by IDENTITY — a struct someone
  else names `Deprecated` deprecates nothing. Uses inside anything itself deprecated are exempt,
  so a deprecated function may keep calling its deprecated siblings; a deprecated module warns
  at the imports that pull it in. It changes diagnostics and nothing else — the same module
  compiles either way. Editors strike deprecated uses through.

  With this the compiler-read attribute set becomes part of the language contract: `@Deprecated`
  is in it, everything else stays inert.

- **`lyric test` — tests, the Go shape.** Tests live under `tests/` (or the `testRoot` your
  `lyric.json` names) and only the test runner ever compiles them; production builds never see
  a test file. A test is a top-level function marked `@Test` from the new **`std.test`**, fails
  by panicking, and runs in a **fresh instance** — module state cannot leak between tests.

  ```bash
  lyric test
  ```

  `std.test` ships the marker and the assertions: `assertTrue`, and `assertEq` over
  `[Equatable<T>, Display]`, naming both values when they differ. The report is plain text, one
  line per test; the exit code is `0` when everything passed and `1` otherwise. No `tests/`
  directory means no tests and exits 0; a testRoot named explicitly and missing is an error.
  Guide chapter 20 covers it.

  The runner is `lyrtest`, the tenth binary, and it drives the compiled module through the
  embedding API — the attribute rows for discovery, a call handle per test: the same machinery
  a host uses, now with a consumer that is not a test of it.

- **`HostOptions.SourceRoot`** in the embedding API: a host may compile a file whose imports
  resolve against a directory other than the file's own — the test runner compiling `tests/`
  against `src/` is the case that added it.

### Not in this release

- **Test filters, parallel execution, expectPanic, fixtures and setup/teardown, JSON output,
  editor test integration** — deliberately; each is an idea issue, none blocks running tests.
- **Suppressing a deprecation warning in code**: the mechanism would be another compiler-read
  attribute, and the set grows by decision. `--deny-warnings` still means what it says.

## v1.10.0 — 2026-08-19

The compiler learns to speak below "error". Four severities, warnings that matter, notes that
point at places, and a CI gate. The language, the bytecode format (**3.2**) and the embedding
API are unchanged; every program that compiled still compiles — some now hear about themselves.

### Added

- **Warnings.** A local binding, loop variable, catch binding or pattern binding that is never
  referenced (`LYR-SEM0071` — naming it `_` is the opt-out; parameters and the shorthand field
  pattern `Rect { w, h }` are deliberately exempt). An imported name nobody in the file uses
  (`LYR-SEM0072`). A statement control flow can never reach (`LYR-SEM0073`). And a static
  extension method called through an instance (`LYR-SEM0074`): that form is **deprecated** and
  becomes an error in the next major — the warning is the clock. Warnings stay silent over a
  program with errors, and never fail a build by themselves.

- **`--deny-warnings`** on `check` and `build`, for CI: the warnings keep their severity in the
  output, one closing error (`LYR-CLI0016`) carries the policy into the exit code, and a denied
  build writes no artifact. The `lyric.json` unknown-key warnings are real diagnostics now
  (`LYR-CLI0017`) and count toward the gate.

- **Notes on diagnostics.** A duplicate declaration points back at the first one, a missing
  interface method points at the member it fails (in whatever file it lives), an unknown name
  suggests the single closest candidate in scope, and an unknown member suggests from the same
  list completion offers. Rendered indented under the caret block in text — deliberately not in
  the head-line format a problem matcher reads — as a `notes` array in `--json` (only when
  present, so existing consumers read what they always read), and as related information in
  editors.

- **The first hint.** `LYR-SEM0075`: a `var` through which nothing is ever changed — no
  reassignment, no field or element write, no `mut` call, not handed over by reference — could
  be a `let`. A `var` that documents mutation keeps its `var`.

- **An error that was silent misbehavior**: two files claiming one module name is `LYR-RES0007`
  with a note at the first claim, instead of a shadow registration nothing could explain.

- **Editors draw the difference**: unused and unreachable code fades, the deprecated instance
  form is struck through, and every note is a click away. The severity `info` exists on the
  wire for what later versions will say at it.

- **Guide chapter 19** documents the contract: severities, codes as stable identifiers, the
  gate, and what warns today. The repository holds itself to it — the standard library, the
  examples and the templates check in silence, and a test keeps them there.

### Changed

- **The editor clients live in their own repositories** ([vscode-lyric](https://github.com/lyriclang/vscode-lyric),
  [jetbrains-lyric](https://github.com/lyriclang/jetbrains-lyric)) and release their
  installables there, on their own cadence. Toolchain releases v1.8.0 through v1.9.1 carried
  them beside the archives; from this release on they are found there. The project moved to the
  `lyriclang` organization.

- Two messages stopped promising futures: the duplicate-function hint lost its "in v1"
  (overloading was rejected for good in v1.5.0), and the block-lambda limit `LYR-SEM0046` now
  states the problem in the message and its way out in a note.

## v1.9.1 — 2026-08-19

The formatter reaches the editor. `textDocument/formatting` is served by the language server —
format on save works wherever the editor offers it, in VS Code and the JetBrains IDEs alike,
with no client update needed.

The answer is one whole-document edit off the buffer as it stands, an empty list when the file
already has the shape, and NO edits for a buffer that does not parse: the formatter never
writes a guess over broken text, behind the editor's gesture either. The editor's tab settings
are deliberately ignored — one shape is the tool's contract, in every surface it has.

The toolchain is otherwise unchanged.

## v1.9.0 — 2026-08-19

Two tools. `lyric pack` turns a program into one standalone executable, and `lyric fmt` gives
every Lyric file the one shape there is. The language, the standard library, the bytecode
format and the embedding API are untouched; the format stays **3.2**, and a `.lyrbc` built by
1.8.0 packs and runs unchanged.

### Added

- **`lyric pack app.lyr` — a program becomes one file.**

  ```bash
  lyric pack app.lyr
  ./app arg1 arg2
  ```

  The result is a copy of a prebuilt stub runtime with the compiled module and a 24-byte footer
  appended — a byte copy, no linker, no .NET on the target machine. The packed program owns its
  whole command line (no `--` protocol, no wrapper options), runs with every capability like
  any standalone program, exits with `main`'s return value, and its panics name your lines —
  same runtime, same bytes, same backtraces as `lyric run`.

  Two new binaries carry it: `lyrpack`, which packs a `.lyrbc` and nothing else, and `lyrstub`,
  the runtime half of a packed program. The release archives hold the platform's stub under
  `stubs/<rid>/`; a bare stub started directly explains itself instead of failing obscurely,
  and a truncated pack is reported as damaged rather than executed. The format is specified in
  [`docs/Pack.md`](docs/Pack.md), the guide's chapter 17 says what to know before shipping.
  The release pipeline packs an example and RUNS the result on Windows and Linux before an
  archive exists.

- **`lyric fmt` — the formatter.** In place for files and directories, `--check` for CI (writes
  nothing, exits nonzero when anything would change), `--stdin` for editors. No style options.

  What it keeps: every comment (trailing ones trailing), your blank lines capped at one, your
  literal spellings (`0xFF`, `1_000_000`). What it decides: line breaks against the 100-column
  limit, trailing commas exactly where the grammar allows them and only in broken layout, a
  blank line after the module header and between declarations with bodies. A file that does
  not parse is reported and left byte-for-byte untouched.

  The repository holds itself to it: the standard library, the examples and the templates are
  formatted, and a test fails when they stop being it.

### Changed

- **The standard library, the examples and the project templates are reformatted** with the
  new formatter. No signature, no name and no behaviour changed — the test suite verifies the
  reformatted sources compile to the same programs.

### Not in this release

- **Packed executables that run on macOS.** A Mach-O declares its own extent; appended bytes
  put the file beyond it, and `codesign` refuses the result — found by the release pipeline's
  own gate, recorded in [`docs/Pack.md`](docs/Pack.md). The fix is a real Mach-O segment for
  the payload, deno's route; until then macOS packs for the OTHER platforms via `--stub`.
- **Cross-platform packing sugar**: a pack is for one platform, and a foreign platform packs
  via `--stub` with that platform's stub out of its archive. No `--target` until someone
  needs it.
- **A trimmed stub**: 73.5 MB self-contained today; trimming measures 13.0 MB and survives a
  smoke test, but one smoke is not a gate. Decision material for the next scope check.
- **Capability narrowing at pack time**: a packed program runs with everything, like any
  standalone program. Narrowing is a footer field for a future minor.
- **`textDocument/formatting` in the language server**: the formatter lives in the library the
  server already uses; the wiring is a later slice.
- **Format-on-save configuration, formatter style flags**: deliberately never.

## v1.8.1 — 2026-08-18

A one-line fix for the JetBrains plugin (now 1.2.1): the TextMate bundle provider was registered
under an extension-point namespace that does not exist, so `.lyr` files rendered uncolored while
everything the language server answers worked. The point is declared by the TextMate plugin but
qualified under `com.intellij`; the registration moved there, and highlighting appears. The
toolchain itself is unchanged.

## v1.8.0 — 2026-08-18

The editors catch up with the compiler. No language change and no format change: the language
server compiles the PROJECT instead of the open buffer, answers everything an editor asks, and
two installable clients ship beside the toolchain — the VS Code extension as a `.vsix`, and a
new JetBrains plugin.

### Changed

- **The language server compiles the project, not the buffer.** Under a `lyric.json`, every
  `.lyr` file beneath the source root is one compilation: find-references works in BOTH
  directions (standing on a declaration finds the uses in files that import it), files nobody
  has open get their errors into the Problems panel, a deleted file has its squiggles withdrawn,
  and a change behind the editor — a branch switch, another tool — is picked up through file
  watches. A file outside any project is compiled from itself, as before. Measured: a 14-file
  project checks in the same time as a single file — the standard library dominates either way.

- **Find references and semantic highlighting underline the name, not the expression** — `x`
  instead of `p.x`, `Point` instead of `Point { x = 1 }`.

### Added

- **Rename** (`F2` / `Shift+F6`), project-wide: the declaration, every use, and the `import`
  clauses that carry the name. What cannot be renamed says why — the standard library, a module,
  a built-in. Whether the NEW name collides is left to the compile that follows immediately; its
  diagnostics are the conflict analysis. Applied edits recompile clean, pinned by test.
- **Workspace symbols**: every declaration of the project, searched by name.
- **Semantic highlighting**: every name colored by what the compiler resolved it to — a type in
  an annotation, an initializer and an attribute alike; `let` bindings as readonly. An
  unresolved name stays uncolored, which is the honest signal.
- **Signature help** while typing a call — the declaration as written, the active parameter
  following the commas. **Folding** with the closing line kept visible. **Inlay hints** for the
  inferred type of unannotated bindings and loop variables.
- **The VS Code extension grew up**: a restart command, a status item that shows the server
  state and version, a `lyric: build` task wired to the Problems panel, snippets — and the
  extension ships as `vscode-lyric-<version>.vsix` on every release.
- **A JetBrains plugin** (`jetbrains-lyric-<version>.zip`): the same server in CLion, IntelliJ
  IDEA, Rider and the other commercial IDEs, 2026.1 or newer — diagnostics, completion,
  navigation, rename, semantic highlighting, signature help, folding and inlay hints through
  the platform's own LSP integration. Install from disk; neither client is on a marketplace.

The interpreter stops allocating — and so does the native boundary. No language change and no
format change: the same programs compile to faster, smaller modules, run with far fewer heap
allocations, and a host SDK can now put `Vec2` in a native signature. The numbers below come
from `tools/Bench` (new in this release), Release, per operation, against v1.6.0.

### Changed

- **A function call no longer allocates.** Frames are pooled per function; a call went from
  **176 B to 0 B** and from ~50 ns to ~8 ns. Deep recursion still works, exceptions and panics
  unwind exactly as before.

- **Small functions are inlined.** A direct call to a function of roughly a dozen instructions —
  a `Vec2.add`, an iterator's `next`, a getter — is replaced by its body. Callers and callees
  with `try`/`defer` are left alone, recursion stays a call, and a function that always throws
  keeps its frame.

- **Objects that never leave their function are dissolved into locals.** A `Vec2` built, read
  and assigned inside a loop costs **0 bytes**: construction plus method call went from
  352 B / 271 ns to **0 B / 8 ns**, the operator form (`a + b`) from 352 B / 252 ns to
  **0 B / 6 ns**. This is what makes vector arithmetic through the v1.5.0 operators usable in a
  per-frame game loop.

- **`for-in` no longer allocates its iterator.** A range or array loop runs at **0 B per
  element** (208 B before); a range loop is ~3× faster than in v1.6.0. The `Iterable` route
  through an interface is devirtualized where the concrete iterator is provable — a
  `Set`/`Map` loop now calls its `next` directly instead of dispatching per element.

- **Modules got smaller.** A function whose every call was inlined is removed; the six-function
  `examples/arith.lyr` compiles to two. An attributed function always survives — the row is a
  promise to the host.

- **A panic in an inlined function names the caller's frame with the callee's line.** The line
  is right, the frame above it is gone — the trade every optimizing compiler makes. A
  deliberate `panic(...)` keeps its full backtrace, because a function that never returns is
  not inlined.

### Added

- **The native boundary takes and returns value structs, without allocating.** A native
  signature may use a `struct` declared in the same native module (scalar and string fields
  only). The declaration stays fully typed on the script side; on the wire it is flattened:

  ```lyr
  module engine.geo;

  pub struct Vec2 { x: float, y: float }

  pub fn setPosition(entity: int, at: Vec2);
  pub fn positionOf(entity: int): Vec2;
  ```

  A struct parameter crosses as its fields — the host registers the delegate it would have
  written for scalars. A struct return comes back through a buffer the runtime owns
  (`NativeRegistry.RegisterStructReturning`): the implementation fills one value per field, the
  script sees an ordinary value, and value semantics keeps the shared buffer invisible. Layout
  disagreements between host and SDK are load errors with the import's name in them.

  Measured: a `Vec2` built fresh and passed in, or received back, costs **0 B per call** —
  the answer to the embedding question that produced this milestone (Erato's `positionOf`).

- **A native call no longer allocates its argument array.** The `LyrValue[]` handed to an
  implementation is pooled and reused; a one-argument crossing went from 40 B to 0 B, a
  four-argument one from 88 B to 0 B. The array is therefore a LOAN: read it during the call,
  copy values out, never store it — documented on `NativeRegistry`, and every implementation in
  the standard registry already complied.

- **`tools/Bench`** — the in-process measurement harness behind all numbers above:
  `dotnet run -c Release --project tools/Bench`. Allocated bytes and nanoseconds per operation,
  scalar-loop baseline subtracted, round-robin against JIT tiering, raw-registry boundary
  probes.

### Not in this release

- **Struct returns through the embedding layer's delegates.** `RegisterStructReturning` is a
  `NativeRegistry` surface; a `LangVm.RegisterNative` overload that marshals a C# struct is
  sugar for a later release — the raw form is the one a game host uses anyway.
- **Structs from other modules in native signatures** — the struct must live in the module that
  declares the native, which is where an SDK's value types belong.
- **Escape analysis across surviving calls** — a struct passed to or returned from a *Lyric*
  function that stays a function still allocates.
- **The remaining optional ops in `for-in`**: a range loop still runs ~1.9× a hand-written
  `while`; the gap is `optsome`/`optissome`/`optget` and block hops, peephole material.
- **Value structs as a language feature.** Deliberately: a `struct` already HAS value
  semantics; this release makes the representation keep that promise everywhere it matters,
  with no new mechanism.

## v1.6.0 — 2026-08-18

Attributes. A program can say things about itself that a tool outside it can read — which
functions a host should call, what a script-declared type looks like, what a module is. The
bytecode format goes **3.1 → 3.2**; both new sections are skippable, so a 1.5.0 runtime loads a
1.6.0 module and runs it unchanged.

### Added

- **Attributes, on a function, a type and the module header.** An attribute is a struct type;
  where it may sit is the marker interface it declares — `OnModule`, `OnType` or `OnFunction`, all
  new in `std.core`:

  ```lyr
  import std.core { OnType, OnFunction };

  pub struct Component :: [OnType] { }
  pub struct System :: [OnFunction] { order: int = 0 }

  @Component
  pub struct Health { value: int, max: int }

  @System { order = 10 }
  pub fn damageTick(dt: float): void { }
  ```

  Conformance decides, not the name — no struct becomes an attribute by accident, the same nominal
  rule the operators follow. The arguments are the struct initializer restricted to literals; a
  field the use does not write carries the field's literal default, and a field with neither is an
  error at the use site, not a hole in the metadata.

  **An attribute describes; it does nothing.** No attribute in this release is read by the
  compiler, and a runtime that ignores them runs the program unchanged.

- **Bytecode format 3.2.** Section 11 holds the rows — target, attribute type, one value per field
  in field order, always complete. Section 12 holds field names, ONLY for types a row references:
  everywhere else the rule stands that field names are not in the bytecode, but a host reading
  `@Component struct Health` needs `value` and `max`, or it has learned a shape it cannot name.

  An attributed function survives dead-code elimination: the row is a promise that the index is
  valid, and the host is a caller the reachability analysis cannot see — the same standing as the
  entry point.

- **The embedding API reads the rows.** `ScriptModule.Attributes` answers **before**
  `Instantiate` — for foreign bytes, the module row is how a host decides whether to load at all.
  A hit is a call handle: `instance.CallVoid(use, …)` calls by the index the row carries, so a
  typo in a script is a compile error instead of a function nobody finds. `FieldsOf` yields the
  named, typed shape of an attributed type.

- **The tools show them.** `lyric disasm` prints each row with its field names, `lyrvm info`
  counts them, and hovering `@System` in an editor answers with the struct.

### Fixed

- **A duplicate field in a struct initializer crashed the compiler.** `P { x = 1, x = 2 }` passed
  the type checker and died in the lowering with an internal exception instead of an error
  message. It is a diagnostic now (`LYR-SEM0070`), reported at each repeated field, in struct and
  class initializers and in enum struct-variant initializers alike. Found while building the
  attribute checks, which validate their arguments the same way.

### Changed

- **`@name` at declaration position is no longer "attributes arrive later".** It parses; what the
  name resolves to is the sema's question, so `@test` is now `unknown type 'test'` instead of
  `LYR-PAR0038`. That code stays on parameters, where attributes remain rejected, with a message
  that no longer promises the future. The reserved expression form `@name(args)` leaves the
  grammar; `LYR-SEM0053` now says an attribute is not an expression.

### Not in this release

- **Attributes on parameters, fields and members** — top-level declarations and the module header
  only.
- **Attributes the compiler reads** (`@Deprecated`, `@MustUse`, `@Inline`): the moment one
  attribute changes compilation, the attribute set becomes part of the language contract and the
  stability promise. That is a separate decision, deliberately not smuggled in here.
- **Runtime application**, Python-decorator style: there is no mechanism by which an attribute
  wraps or replaces its target.
- **Qualified attribute names**: names are the bytecode's type names and therefore unqualified.
  An SDK owns its attribute names the way it owns its native names.
- **Completion after `@`.**

## v1.5.0 — 2026-08-18

Operators on your types. Everything resolves through the one mechanism this language has for
polymorphism — the interface a type declares — so there is no operator declaration syntax, no new
opcode, and the `.lyrbc` format stays **3.1**.

### Added

- **`==` and `!=` on every type conforming to `Equatable<T>`.** The operator *is* the method:
  `a == b` calls `a.equals(b)`, and `a != b` negates it.

  ```lyr
  struct Point :: [Equatable<Point>] {
      x: int,
      fn equals(other: Point): bool { return this.x == other.x; }
  }

  let same = a == b;
  ```

  Conformance is required, not the method alone: a type with an `equals` nobody declared as
  `Equatable` stays rejected, so no method becomes an operator by accident of its name.

- **`<`, `<=`, `>` and `>=` on every type conforming to `Ordered<T>`** — one `compare` method,
  negative/zero/positive, and all four operators read its sign. **`string < string` works**, through
  the conformance the standard library has carried since v1.0; its rejection had promised exactly
  this change.

- **`+`, `-`, `*` and `/` on types conforming to `Add<T>`, `Sub<T>`, `Mul<T>` and `Div<T>`** — four
  new `std.core` interfaces, one method each, homogeneous: `T op T` gives `T`. The built-in numerics
  conform, `string` to `Add` alone, so a generic function constrained on `Add<T>` serves an `int`, a
  `string` and your vector type in one program.

- **`as` beyond the numerics converts through `Into<T>`.** `x as T` is `x.into()` where the
  operand's type declares the conformance. Explicit only, one target per type, total conversions
  only — a conversion that can fail belongs in a named function returning an optional. The numeric
  casts keep their opcodes and are not overridable.

- **`s *= 3` and `xs *= 2` work.** The repetition overloads of `*` had no compound form — an
  accident of how compounds were checked, recorded as a limit. The compound check rework below
  delivered them.

### Fixed

- **A compound assignment never checked its operator.** `p += p` on a struct passed the compiler and
  produced an integer addition of two references at runtime — the `s += "x"` class of bug fixed in
  v1.1.0, one type over. `s &= s` and `f <<= f` passed the same way. A compound is now typed as the
  binary it carries: whatever `a = a + b` says, `a += b` says too.

### Not in this release

- **Heterogeneous operands** (`Vec2 * float`): needs a two-parameter interface and a rule for
  multiple conformances to one generic interface.
- **Compound assignment through the operator interfaces** (`v += w` on a `Vec2`): the compound
  lowering evaluates the target's address once and cannot yet route through a call. The diagnostic
  says to write `v = v + w`.
- **`%` on user types**, and unary `-`: no interface exists for either, deliberately.
- **A conversion out of a builtin** (`extend int :: [Into<Cents>]`): the orphan rule stops it, and
  the rule does not look into type arguments. A named function takes its place.
- **Method overloading**, considered and rejected: constraints plus generics are this language's
  overloading, and the standard library says so itself.

## v1.4.0 — 2026-08-17

Completion, and a standard library that says what it does. The language, the command line, the
embedding API and the `.lyrbc` format are untouched; the format stays **3.1**.

### Added

- **Completion.** After a `.` the members of what stands before it; anywhere else the names in
  scope.

  ```lyr
  let p = Point { x = 1 };
  p.          // x, y, and every method, extension and interface default the type has
  ```

  The member list is the one the compiler would accept, not an approximation of it: extension methods
  and interface default methods are in it, which matters because **every string method of this
  standard library is an extension** — a list without them would be empty on a `string`.

  In scope: locals, parameters, type parameters, what the module declares and imports, and the
  builtins. Inner names shadow outer ones, a binding is not offered inside its own initializer, and a
  loop variable is not offered in the loop head.

  Each item carries its kind and, when the declaration has one, the `///` block above it.

  It works while the file does not parse, which is the state it is asked in. The trigger character
  is `.`; everything else is the editor asking on its own.

- **The standard library documents itself where it did not.** `std.io.console`, `std.core` and
  `std.option` held 33 public declarations and no documentation at all, so hovering `println` showed
  a signature and nothing else. All three are written now, interface members included.

### Fixed

- **A struct initializer is a reference to its type.** Asking for the definition of `Point` in
  `let p = Point { x = 1 };` used to answer nothing, and find-references did not list it. Both do
  now, and hovering it reports the type.

  v1.3.0 listed this under *Not in this release* because recording it made the type checker read
  `Pair<int> { a = 6 }.a` as a static member access. The receiver question is answered from the
  expression's type now rather than from that table, so the two no longer collide.

### Not in this release

- **Completion does not offer keywords.** `if`, `return` and the rest are not symbols; an editor gets
  them from the grammar it highlights with.
- **Completion after `import` does not offer module paths.** That is a different source — the file
  system — and not the scope.
- **A field reference still marks the whole member access**: asking for references to `x` marks
  `p.x`. Use sites carry no span for their name alone.
- **References and completion stop at the compilation.** The server compiles the file you are in, so
  another file of your project that imports it is not searched.

## v1.3.1 — 2026-08-17

### Fixed

- **Eight diagnostics pointed at a document that does not exist.** Five named `Sprache.md`, which has
  been [`docs/Grammar.md`](docs/Grammar.md) for some time, and the sections they cited were wrong as
  well — §10 and §11 of a document that has seven. Following either reference led nowhere twice:

  ```
  attributes are not part of v1 (Sprache.md §10); '@test' and 'lyric test' arrive after v1.0
  ```

  ```
  attributes are not part of v1; '@test' and 'lyric test' arrive later
  ```

  Rather than repair the citations, they are gone. **A diagnostic names what is wrong, not where to
  read about it** — a citation ages in two ways at once, and both had already happened here. Where a
  reference carried information (`§11 allows none or one 'string[]'`), the message now says it
  outright.

  The affected codes are `LYR-PAR0038`, `LYR-PAR0039`, `LYR-SEM0053`, the lowering's *main* check,
  the bytecode reader's global check and two entry-point findings of the IR verifier. **No code
  changed and no behaviour changed** — only the wording, so a program that compiled still compiles
  and one that did not still fails, with the same code on the same span.

## v1.3.0 — 2026-08-17

Everything in this release is the language server. The language, the standard library, the command
line and the `.lyrbc` format are untouched; the format stays **3.1**.

### Added

- **Hover shows the documentation you wrote.** A `///` block above a declaration appears under its
  signature, for declarations in the file you are editing and in every module it reads:

  ```
  fn cpuCount() -> int

  How many cores the machine has, for programs that split their work. The VM itself is
  single-threaded.
  ```

  The text goes through unchanged — there is no doc-comment vocabulary in the grammar, so nothing is
  interpreted, and nothing is composed from the signature. A declaration without a block is shown
  exactly as before.

- **An editor can show the outline of a file** (`textDocument/documentSymbol`). Types carry their
  fields, methods, variants and static constants as children; imports, parameters and locals are
  left out, because an outline says what a file offers.

  It reads the syntax and resolves nothing, which is why **a file with type errors still has an
  outline** — the moment you most want one.

  Only the nested form is produced. An editor that does not announce
  `hierarchicalDocumentSymbolSupport` gets no outline rather than the deprecated flat one.

- **Find all references** (`textDocument/references`), with or without the declaration itself. The
  answer covers the program reachable from the file you are in, so a call into the standard library
  is found in the module that declares it.

### Changed

- **Go to definition selects the NAME of a declaration**, not the start of it. Previously the cursor
  landed on the first character of the whole declaration — on `for` for a loop variable, on `catch`
  for a catch binding. An editor that announces `linkSupport` now also receives the full extent of
  the declaration beside the name, so a peek window shows the declaration and puts the cursor on its
  name.

### Fixed

- **Go to definition on a struct initializer no longer jumps somewhere else.** In
  `let p = Point { x = 1 };`, asking about `Point` used to land on `p` — the enclosing binding, which
  is not what the cursor was on. It now answers with nothing. What it *cannot* yet do is answer with
  `Point`; see below.

### Not in this release

- **A struct initializer is not a reference to its type.** `Point { … }` is bound to no symbol, so
  neither find-references nor go-to-definition sees it. An annotation (`let p: Point`) is found.
- **A field reference marks the whole member access**: asking for references to `x` marks `p.x`, not
  the `x` in it. Use sites carry no span for their name alone.
- **References stop at the compilation.** The server compiles the file you are in; another file of
  your project that imports it is not part of that compile, and its uses are therefore not listed.
- **No completion.** It is the first question asked at a position where the text does not parse,
  which is a compiler topic rather than another editor feature.

## v1.2.0 — 2026-08-17

### Changed

- **Only a field needs the `,` that separates members of a struct or class.** A bodiless method used
  to need a semicolon *and* a comma in a row:

  ```lyr
  class Builder {
      fn addExecutable(entry: string, output: string): Artifact;,   // no longer
      fn addTest(entry: string): Artifact;
  }
  ```

  The rule is strictly more permissive, so every file that was valid stays valid — the comma is still
  accepted where it is now optional. Two fields still need one, or `a: int b: int` would read as a
  single field of a type nobody wrote.

### Added

- **`lyric new` writes a project that builds.**

  ```bash
  lyric new myapp          # lyric.json, build.lyr, .gitignore, src/main.lyr
  lyric new mylib --lib    # lyric.json, src/mylib.lyr — nothing to build
  ```

  Two shapes and two flags rather than a template system: with two variants a discovery mechanism is
  more machinery than content. The name becomes a module name, so it has to be one, and an existing
  directory that holds something is refused rather than merged into.

  The templates are embedded in the binary, so nothing can go missing beside it — and they are real
  `.lyr` files in the repository, which the test suite compiles. `__name__` is a valid Lyric
  identifier, so a template is compilable Lyric rather than text with holes in it.

  It is the one command the driver runs itself: it writes files and compiles nothing.

- **A project may be built by a script, `build.lyr`.** `lyric build` without a file argument runs it
  and compiles what it declares:

  ```lyr
  import std.build { addExecutable };

  pub fn build() {
      let app = addExecutable("src/main.lyr", "out/app.lyrbc");
      app.sourceMap(false);

      addExecutable("tools/mktex.lyr", "out/mktex.lyrbc");
  }
  ```

  Every artifact is compiled whole, from its entry file; there is no link step and nothing is shared
  between two of them but the source on disk. `lyric build` **with** a file still means "compile this
  file" and is unchanged.

  Nothing is compiled while the script runs — it collects, and the compiles happen once `build` has
  returned. That is why an option set on the following line still applies, and why a source file the
  script generates is finished before anything reads it.

  It is a Lyric program with the whole standard library and every capability, so it may write files
  and start processes. Relative paths in it resolve against the directory holding `build.lyr`, not
  against the directory the build was started from. **`lyric build` in a repository you did not write
  runs code you did not write**, as `make` and `cmake` do.

  New binary `lyrbuild`, the second after `lyrrepl` that holds both the front end and the runtime: a
  build script has to run, and what it collects has to be compiled afterwards.

- **A project may say where its modules are, in a `lyric.json`.**

  ```json
  {
    // where our own modules live
    "sourceRoot": "src",
    "nativeRoots": { "engine": "sdk" },
  }
  ```

  `sourceRoot` replaces "the directory of the entry file" as the module root, and `nativeRoots` maps
  a module path segment to a directory whose modules may declare functions without a body. The file
  is searched for upwards from the file being compiled, and comments and trailing commas are allowed
  in it.

  **This closes the gap v1.1.0 shipped with**: `lyric check` and `lyric build` now see the native
  roots a host declares, so a script written against an SDK no longer compiles in the host and fails
  on the command line.

  Both keys are optional and **without the file nothing changes** — that is what makes it an addition
  rather than a new requirement. A key nobody knows is a warning rather than an error, so a file
  written for a later version still loads.

  It is read and never executed, which is what lets an editor learn a project's layout without
  running anything from it.

- **The language server follows a program across its files.** Editing a module now refreshes the
  diagnostics of every open file that imports it, and a dependency is read from the editor's buffer
  rather than from its last save. Both halves are needed: an overlay nobody re-reads shows nothing,
  and a cascade over stale text refreshes to the same answer.

  What a file depends on is taken from the compilation itself, not from the imports in its text —
  the resolver already followed them, transitively and through the project's roots, and a second
  answer to that question would be the one that is wrong.

  The cascade goes one level. Two modules may import each other, which is a diagnostic rather than a
  crash, so a transitive one would not terminate.

  `CompilerOptions.SourceOverlay` is the seam, and it is not editor-specific: it says "compile as if
  these files held this text", which a host embedding the compiler can use for the same reason.

- **The language server reads `lyric.json`.** An import of a host SDK no longer shows as an unknown
  module in an editor while the same script runs correctly in the host — the second half of what
  v1.1.0 listed as not in it.

  A broken project file does not stop the analysis. The editor keeps getting diagnostics, resolved
  by the plain rules, and the reason goes to the client's log; publishing nothing would leave an
  earlier state on screen with no hint that anything happened. The message names the project file
  rather than appearing as an error inside the file being edited, and it is said once per change
  rather than once per keystroke.

  **Still not there**: editing a module does not refresh the diagnostics of the file that imports
  it. The server analyses one buffer at a time.

## v1.1.0 — 2026-08-15

Bytecode format **3.1**. A minor of the format may only add skippable sections, so a 1.0 runtime
reads a module built by this release and a 1.1 runtime reads one built by 1.0 — with one caveat
below.

### Added

- **A host may ship its API as `.lyr` files instead of generating it.** `HostOptions.NativeRoots`
  names directories whose modules may declare functions without a body, keyed by the module path
  segment they own, and `LangVm.RegisterNative` supplies the implementations under the same qualified
  names. Until now every host function went through `RegisterFunction`, which derives the declaration
  from the delegate — right for a handful, and for an SDK it means the same signature lives in the
  C# call and in whatever documents the API.

  Whether a module may declare a native follows the ROOT it came from, never its content, so naming
  a file well enough is not a way into the host. A module in such a root may hold ordinary Lyric code
  beside its declarations.

- **A program may consist of several files.** A module path becomes a file path under the directory
  of the entry file: `import shapes.circle` reads `shapes/circle.lyr` beside it. Until now only the
  standard library could be imported, so every program was one file.

  Three rules come with it. A file must agree with the path it was loaded from, or the header is an
  error — previously such a file registered under the name its header claimed and the import that
  pulled it in reported *cannot find module* about a file it had just read. `std` resolves against
  the standard library alone, so nothing beside your program can take its place. And only standard
  library modules declare functions without a body; in your own modules a missing body is a compiler
  error rather than a failure at load time.

  Everything still compiles into one `.lyrbc`. There is no separate compilation step per file.

- **A panic names the line it happened on**, not just the function:

  ```
  panic [LYR-VM0002]: division by zero
      in main.divide (app.lyr:3)
      in main.main (app.lyr:8)
  ```

  The innermost frame points at the instruction that failed, every frame below it at the call it was
  waiting on.

- **The SourceMap section of the bytecode format now has a payload.** It was reserved and named in
  3.0 and never written. It maps a byte offset in a function's code to a file and a line, one row per
  position change.

- **`lyrc build --no-source-map`** leaves the section out. Without it the file is byte for byte what
  the same build produced before the section existed, so stripping costs nothing else. The section is
  written by default: the moment a line number is wanted is the moment nobody planned for it.

  Paths are stored relative to the entry file's directory, and a file outside it — the standard
  library sits beside the toolchain — keeps its bare name. Nothing absolute reaches the file, so a
  module does not carry the directory layout of the machine that built it.

### Fixed

- **`s += "x"` on a string silently produced the empty string.** `+` on a `string` is a call to
  `std.string.concat` and on an array an `arrcat` instruction, but the compound forms emitted a bare
  `add` with the operand type next to it. Nothing rejected that in a release build, and the runtime
  read the two strings as integers, so the variable ended up empty and the program kept running:

  ```lyr
  var line = "";
  line += "0F ";     // line was "" afterwards, not "0F "
  ```

  Affected were a local, a captured variable and a coroutine local. On an **array** the same
  instruction produced a value with no reference, and the next access to it ended the process with a
  host exception instead of a panic. A field (`obj.s += "x"`) and an array element
  (`xs[0] += "x"`) were reported as `LYR-IR0001` rather than miscompiled, and now work as well.

  `s = s + "x"` was correct throughout and is unchanged. **Existing `.lyrbc` files are unaffected**:
  the format and its specification were right, the compiler was not.

  `s *= 3` and `xs *= 2` stay rejected — a separate rule in the type checker demands that the right
  operand be assignable to the left, which does not hold for repetition. `s = s * 3` works.

- **A runtime accepted an arithmetic opcode with a type it cannot compute on.** §5 of the format says
  `add` through `rem` require a numeric type; the reader checked indices only and never the type tag,
  so a module carrying `add string` passed `lyrvm verify` and ran. That is why the bug above could
  reach an output at all — the IR verifier that does catch it runs in debug builds only. Such a
  module is now rejected at load time with `LYR-BC0005`.

- **A reader rejected a section id it did not know**, with `LYR-BC0003`, instead of skipping it. That
  is the mechanism the format's forward compatibility rests on, and it had never run, because nothing
  had ever written an unknown section.

  **This is the caveat above**: a 1.0.1 runtime cannot read a module carrying a SourceMap, even
  though the format says it must. Building with `--no-source-map` produces a module those runtimes
  accept.

### Not in this release

- **The command line does not know native roots.** `HostOptions.NativeRoots` reaches the compiler
  through the embedding API alone, so `lyric check` and the language server report an unknown module
  for an import a host resolves at runtime. Scripts written against an SDK run correctly and look
  wrong in an editor.
- **The language server does not know multi-file programs.** It compiles the buffer it was given, so
  editing `util.lyr` does not refresh the diagnostics of the `app.lyr` that imports it. Reopening or
  editing the importing file does.

Both need a place where a project says what it consists of, and putting that on the command line
would make a third place where the layout is written down.

## v1.0.1 — 2026-08-14

### Fixed

- **A module with both a module-level `let` and a `try`/`catch` compiled to a file that would not
  load.** The compiler wrote the Globals section (id 10) ahead of the Handlers section (id 9), and
  section ids must ascend strictly, so `lyric run` and `lyrvm verify` rejected the compiler's own
  output with `LYR-BC0005`. `lyric check` and `lyric build` reported success beforehand, which is
  what made it look like a runtime problem rather than an emitter one.

  Only a module carrying both sections was affected; either one on its own was written correctly and
  is unchanged. No `.lyrbc` file that used to be valid changes — the format and its specification
  were already right and the writer was not, so the bytecode format stays **3.0**.

## v1.0.0 — 2026-08-14

The first release with a compatibility promise. Everything below describes the state it ships, not
a change against v0.9.0: there is no earlier entry to compare against.

From here on the `.lyrbc` format and the language carry the promise the versioning describes: a
minor may add, a major may break.

### Language

The whole grammar in [`docs/Grammar.md`](docs/Grammar.md) compiles and runs: functions, structs and
classes, enums with `match`, interfaces with default methods and `::` conformance, generics with
constraints, optionals, exceptions with `throws` and `defer`, closures, coroutines, modules, and
`extend` blocks on own and primitive types.

Fixed against v0.9.0, each of them a case that used to be refused or to fail late:

- An **argument position** now carries an expected type, so `f(Opt.Some(5))` names its instance
  instead of requiring `f(Opt<int>.Some(5))`.
- A **generic struct initializer** takes its instance from the surrounding type:
  `let p: P<int> = P { v = 1 }`. Written type arguments still win, and there is still no inference
  from the field values.
- A **`type` alias** works in every position — as a return type and a field type too, not only as a
  parameter type and a local annotation.
- **`static fn`** is allowed in an enum and an `extend` body. An interface member stays non-static:
  it is reached through a vtable slot, which takes a receiver.
- A **cyclic type alias** (`type A = B; type B = A;`) is a diagnostic instead of ending the compiler
  process.

### Toolchain

- `lyric` (driver), `lyrc` (compiler), `lyrvm` (runtime), `lyrrepl` (interactive prompt), and
  `lyrembed.dll` for a C# host.
- **`lyric check` answers the same question as `lyric build`.** It used to stop after type checking
  and report `ok` for programs the backend could not express.
- Releases ship a **self-contained archive per platform** (`win-x64`, `linux-x64`, `osx-arm64`) that
  runs without a .NET install.

### Documentation

- A static documentation site generated by `tools/DocGen`: the guide, both specifications, and a
  standard library reference generated from the `.lyr` signatures. One frozen directory per version.

### Not in this release

- No interface inheritance; require both interfaces side by side.
- No operator overloading, so `==` and `<` on user types stay ordinary methods.
- No attributes (`@test` and the rest).
- The source map section of the bytecode format is reserved but not written, so a panic names the
  function rather than the line.
