# What the compiler tells you

A compiler that rejects a program owes its writer more than "no". Every diagnostic in Lyric carries
a structured code, exact source spans, secondary context pointing to related declarations or calls,
and concrete suggestions. This chapter explains how to read compiler output, navigate diagnostic
categories, use `lyric explain`, `lyric fix`, and `--json`, and resolve the most common compile-time
and runtime failures.

## Anatomy of a diagnostic

Consider a program that divides two integers and assigns the result to a `float`:

```lyric,compile_fail=LYR-SEM0001
fn main(): void {
    let count = 3;
    let half: float = count / 2;
}
```

```diagnostic
error[LYR-SEM0001]: cannot assign 'int' to 'float'
 --> src/main.lyr:3:23
  |
3 |     let half: float = count / 2;
  |               -----   ^^^^^^^^^
  |               |
  |               expected 'float' here
help: cast explicitly with 'as float'
 --> src/main.lyr:3:23
  |
3 |     let half: float = (count / 2) as float;
  |                       ~~~~~~~~~~~~~~~~~~~~
```

Every diagnostic has the same parts:

1. **Severity and code:** `error[LYR-SEM0001]` (stops the build) or `warning[LYR-SEM0071]` (builds
   and runs unless denied).
2. **Primary location (`-->`):** file, line, and column, with `^^^` underlining the offending
   expression.
3. **Secondary spans (`---` and `:::`):** related places on the same or earlier lines (`---`) or in
   another file (`:::`, for instance a `std` signature or another module's definition).
4. **Notes and suggestions (`= note:` / `= help:`):** explanations or a concrete edit. Suggestions
   marked safe can be applied automatically by `lyric fix`.

Lyric suppresses cascading errors from broken values and parser recovery: if `lyric check` reports
three errors, there are three distinct mistakes to fix.

## Diagnostic categories

The prefix between `LYR-` and the four-digit number tells you which stage of the toolchain produced
the finding:

| Prefix | Stage | What goes wrong here | Example codes |
|---|---|---|---|
| `LYR-CLI` | Command line | Unknown verb/option, missing directory or `lyric.toml` | [`LYR-CLI0001`](../diagnostics/LYR-CLI0001/), [`LYR-CLI0003`](../diagnostics/LYR-CLI0003/), [`LYR-CLI0004`](../diagnostics/LYR-CLI0004/) |
| `LYR-PKG` | Manifest & lock | Invalid `lyric.toml` / `lyric.lock`, missing dependency tag, lock mismatch | [`LYR-PKG0001`](../diagnostics/LYR-PKG0001/), [`LYR-PKG0002`](../diagnostics/LYR-PKG0002/), [`LYR-PKG0008`](../diagnostics/LYR-PKG0008/) |
| `LYR-LEX` | Lexer | Non-ASCII identifier, unclosed `/*` block comment, invalid numeric literal | [`LYR-LEX0001`](../diagnostics/LYR-LEX0001/), [`LYR-LEX0002`](../diagnostics/LYR-LEX0002/), [`LYR-LEX0004`](../diagnostics/LYR-LEX0004/) |
| `LYR-PAR` | Parser | Missing `;`, malformed expression, legacy `:: [A, B]` conformance list | [`LYR-PAR0002`](../diagnostics/LYR-PAR0002/), [`LYR-PAR0016`](../diagnostics/LYR-PAR0016/), [`LYR-PAR0066`](../diagnostics/LYR-PAR0066/) |
| `LYR-RES` | Name & module resolution | Duplicate declaration, unknown type, missing module or imported symbol | [`LYR-RES0001`](../diagnostics/LYR-RES0001/), [`LYR-RES0002`](../diagnostics/LYR-RES0002/), [`LYR-RES0003`](../diagnostics/LYR-RES0003/) |
| `LYR-SEM` | Type & semantic checker | Type mismatches, missing `try`, ownership/resource & style lints | [`LYR-SEM0001`](../diagnostics/LYR-SEM0001/), [`LYR-SEM0138`](../diagnostics/LYR-SEM0138/), [`LYR-SEM0239`](../diagnostics/LYR-SEM0239/) |
| `LYR-CT` | Compile-time evaluator | Panic inside `comptime` or macro expansion, `std.syntax` parse failure | [`LYR-CT0001`](../diagnostics/LYR-CT0001/), [`LYR-CT0002`](../diagnostics/LYR-CT0002/) |
| `LYR-BLD` / `CG` / `LNK` | Build & native link | Build script failure, C codegen or native linker error | [`LYR-BLD0001`](../diagnostics/LYR-BLD0001/), [`LYR-LNK0001`](../diagnostics/LYR-LNK0001/) |
| `LYR-RT` | Runtime panic | Division by zero, integer overflow, out-of-bounds, `null!`, `try!` error (exit 101) | [`LYR-RT0001`](../diagnostics/LYR-RT0001/), [`LYR-RT0002`](../diagnostics/LYR-RT0002/), [`LYR-RT0004`](../diagnostics/LYR-RT0004/) |

## Querying, fixing, and streaming diagnostics

### `lyric explain`

Every code and every lint has built-in documentation with a wrong program and a fixed version. Codes
are case-insensitive and the `LYR-` prefix is optional; lints can be queried by name:

```sh
lyric explain LYR-SEM0001
lyric explain sem0138
lyric explain unused-import
lyric explain LYR-RT0004
```

### `lyric fix` and `lyric check`

`lyric fix` applies safe automated edits (removing unused imports, replacing `var` with `let` when
never reassigned, dropping redundant `try` marks, rewriting deprecated symbols, writing braces round the body of an `if` or a loop, the `0` of `1.` and `.5`, the brackets of `throws [A, B]`, `while (true)` as `loop`, the `&` of a lambda parameter that is handed a place) and leaves anything
ambiguous for you to review. The editor also offers, for you to confirm, the conversions a message names
(`.toString()`, `.toArray()`, `as T`, the `...` of a spread, `this.` before a member).

To see and apply them from the command line:

```sh
lyric check
lyric fix --dry-run
lyric fix
```

Like `check`, `fix` first runs the package's `build.lyr`, once, so that what the script writes into `gen/` is
there to import; it changes nothing under `gen/`. `--dry-run` changes no source, and runs the script all the same.

A change that several programs of a package ask for is made once. A file whose changes would not parse
is left as it was, and `fix` says so and ends with exit code 1.

Helpful rendering flags shared by `build`, `run`, `check`, `test`, and `fix`:

- `--color auto|always|never` — control ANSI colors on diagnostics.
- `--max-errors N` — cap the number of printed errors (`0` prints all; default is `50`).
- `--absolute-paths` — emit full file paths instead of package-relative paths.

### Machine-readable `--json` output

Pass `--json` to `build`, `run`, `check`, `test`, or `fix` to stream one JSON object per line
(NDJSON) on stdout: each diagnostic with its code, spans, notes, and suggested replacements,
followed by a closing summary line. Editors, CI reporters, and build scripts can read findings
incrementally without scraping terminal text.

## Lint levels and precedence

Every warning is a named **lint** belonging to one of the groups `unused`, `correctness`,
`resources`, `concurrency`, `deprecation`, `style`, `perf`, or `docs` (with `warnings` selecting all
active warnings). A lint's level is `allow`, `warn`, or `deny`.

When multiple rules apply, the narrowest scope wins:

1. Innermost `@Allow` / `@Warn` / `@Deny` attribute on a declaration or `module;`
2. Command-line flags (`-A`, `-W`, `-D`, `--deny-warnings`)
3. `[lints]` in `lyric.toml`
4. The lint's built-in default (`warn`, `allow` for opt-in lints like `float-equality` or
   `missing-docs`, and `deny` for `reserved-device-name` and `forbidden-import`)

Dependencies and `std` are silenced by default so you only see warnings you can fix; pass
`--warn-deps` to inspect them at warning level.

## Troubleshooting gallery

Each example below is verified against the compiler or runtime so you can see the exact trigger and
fix for common pitfalls.

### Non-ASCII identifier ([`LYR-LEX0001`](../diagnostics/LYR-LEX0001/))

Identifiers must use ASCII letters, digits, and `_`. Non-ASCII text belongs in strings, chars, and
comments:

```lyric,compile_fail=LYR-LEX0001
fn main(): void {
    let größe = 3;
    let _ = größe;
}
```

### Missing expression ([`LYR-PAR0002`](../diagnostics/LYR-PAR0002/))

A semicolon or closing delimiter where an expression is expected stops the parser cleanly at that
token:

```lyric,compile_fail=LYR-PAR0002
fn main(): void {
    let a = ;
}
```

### Unknown type ([`LYR-RES0002`](../diagnostics/LYR-RES0002/))

Types outside the prelude must be declared in the module or imported explicitly:

```lyric,compile_fail=LYR-RES0002
fn area(s: Shape): int {
    return s.side * s.side;
}

fn main(): void {}
```

### Missing `try` on a throwing call ([`LYR-SEM0138`](../diagnostics/LYR-SEM0138/))

Even when the enclosing function already declares `throws`, every call site that can throw must be
marked `try`, `try?`, `try!`, or placed inside a `try { ... }` block:

```lyric,compile_fail=LYR-SEM0138
import std.core { ParseError };

fn twice(text: string): int throws ParseError {
    return int.parse(text) * 2;
}

fn main(): void throws ParseError {
    let _ = try twice("21");
}
```

### Forbidden module import ([`LYR-SEM0239`](../diagnostics/LYR-SEM0239/))

`@ForbidImport` on `module;` rejects direct or submodule imports everywhere in the file except
functions annotated with `@Allow("forbidden-import")`:

```lyric,compile_fail=LYR-SEM0239
@ForbidImport("std.fs")
module;

import std.fs { exists };

fn main(): void {
    let _ = exists(".");
}
```

### Panic during `comptime` evaluation ([`LYR-CT0001`](../diagnostics/LYR-CT0001/))

A `comptime` expression runs with the same runtime checks as compiled code; any panic at compile
time becomes a compile error naming the underlying `LYR-RT` code:

```lyric,compile_fail=LYR-CT0001
fn ratio(a: int, b: int): int {
    return a / b;
}

fn main(): void {
    let r = comptime ratio(1, 0);
    assert(r == 0);
}
```

### Runtime panics (`LYR-RT...`)

Unlike typed `throws` errors, panics indicate bugs or broken preconditions. They unwind the current
task (or exit the process with code `101` and a backtrace on stderr):

```lyric,should_panic=LYR-RT0001
fn ratio(a: int, b: int): int {
    return a / b;
}

fn main(): void {
    let _ = ratio(1, 0);
}
```

```lyric,should_panic=LYR-RT0003
fn at(xs: int[], i: int): int {
    return xs[i];
}

fn main(): void {
    let _ = at([10, 20, 30], 5);
}
```

```lyric,should_panic=LYR-RT0004
fn main(): void {
    let name: ?string = null;
    let _ = name!;
}
```

```lyric,should_panic=LYR-RT0010
fn main(): void {
    let _ = try! int.parse("not-a-number");
}
```

> **Tip:** Replace `x!` with `x ?? default` or `if (let v = x)`, and reserve `try!` for constants
> or invariants where failure genuinely means a bug.

With testing and diagnostics under your belt, you are ready to assemble everything from Parts I–III
into a complete application: [Project: a command-line tool](project-cli-tool.md).
