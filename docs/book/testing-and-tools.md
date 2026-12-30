# Testing and tools

A program that works today should still work after the next refactor. This chapter covers writing
and organizing tests with `@Test` and [`std.test`](../std/test/), benchmarking with `@Bench`,
formatting, static checks and automated fixes, lint control with attributes and `lyric.toml`,
documentation and public API diffing, and editor/debugger support.

## Writing tests (`@Test` and `std.test`)

A test is a non-private function marked `@Test` with no parameters and a `void` return type (it may
declare `throws`). Assertions live in [`std.test`](../std/test/), and any failed assertion or
unhandled error fails the test:

```lyric,no_run
import std.test { assertEq, assertTrue };

fn discounted(cents: int, percent: int): int {
    return cents - cents * percent / 100;
}

@Test
fn aFifthOffAHundred(): void {
    assertEq(discounted(10000, 20), 8000);
}

@Test
fn nothingOffIsTheSame(): void {
    let price = 999;
    assertEq(discounted(price, 0), price);
    assertTrue(discounted(price, 100) == 0);
}

fn main(): void {}
```

### Assertions and subtests

[`std.test`](../std/test/) provides expressive assertions whose failure messages include the actual
expression text (via `@callerExpr`), the actual and expected `Debug` values, and — for long strings
or multi-line output — the exact line or character where they first diverge:

| Assertion | What it checks |
|---|---|
| `assertEq(actual, expected)` / `assertNotEq` | Equality / inequality (`Equatable & Debug`) |
| `assertTrue(cond)` / `assertFalse(cond)` | Boolean condition |
| `assertNull(opt)` / `assertNotNull(opt)` | Optional presence (`assertNotNull` unwraps and returns `T`) |
| `assertClose(actual, expected, tol)` | Floating-point comparison within `tol` |
| `assertLess(a, b)` / `assertGreater(a, b)` | Ordering (`Ordered & Debug`) |
| `assertContains(container, item)` | Membership via `Contains` |
| `assertEmpty(iterable)` | Empty collection or iterator |
| `assertThrows<E>(fn)` | Runs `fn`, fails if `E` is not thrown, returns the caught `E` |
| `assertPanics(fn)` | Runs `fn` in an isolated task, fails unless it panics, returns `PanicInfo` |
| `fail(message)` | Unconditional failure (`never`) |
| `subtest(name, fn)` | Runs a named sub-case inside a sequential test (`parent/name`) |

In addition, `assert(cond)` is in the prelude for general invariants (panicking with `LYR-RT0011`).

Here `assertThrows` and `assertPanics` verify failure paths directly:

```lyric
import std.core { ParseError };
import std.io { println };
import std.test { assertEq, assertPanics, assertThrows, assertTrue };

fn main(): void {
    let err = assertThrows<ParseError>(() => {
        let _ = try int.parse("seven");
    });
    assertTrue(err.message().length() > 0);

    let p = assertPanics(() => {
        let xs = [10, 20];
        let _ = xs[5];
    });
    assertEq(p.code, "LYR-RT0003");
    println(f"caught expected {p.code}");
}
```

```output
caught expected LYR-RT0003
```

`@Test` also accepts optional fields:

- `@Test { skip = "needs network" }` — records the test as skipped with the given reason.
- `@Test { timeout = 10 }` — how long the test may run, in seconds; `0` for no limit. A test
  without it gets the run's: `--timeout`, else 60.
- `@Test { parallel = true }` — runs alongside other `parallel` tests on a thread pool after
  sequential tests finish. Keep shared state (working directory, environment variables, global `var`)
  out of `parallel` tests, and note that `subtest(...)` is only allowed in sequential tests.

### Organizing `src/` and `tests/`

Unit tests can live right beside the code they test in `src/`, where they can see `private` helpers
in the same module. Integration tests live under `tests/`, which are part of the same package and
import its modules by package name (`import prices.discount { discounted };`):

```text
prices/
├── lyric.toml
├── src/
│   ├── discount.lyr      pub fn discounted(...)
│   └── main.lyr
└── tests/
    └── discount.lyr      import prices.discount { discounted };
```

### Running `lyric test` and doc-tests

`lyric test` compiles every `@Test` in `src/` and `tests/`, plus every runnable ` ```lyric ` code
fence inside `///` and `//!` documentation comments, into one test binary and runs each test in its
own task:

```sh
lyric test
lyric test -f discount
lyric test -f discount -f basket --timeout 5
lyric test --no-run
lyric test --json
```

- `-f <text>` / `--filter <text>` runs only tests whose full name contains `<text>`; given more
  than once, those that contain one of them. `lyric bench` takes it the same way. A filter that no
  test's name contains is refused with exit code 2 (`LYR-CLI0003`), so a typo never gives a run that
  checked nothing and passed; of several filters, those that choose nothing are named in a warning
  and the run goes on with the tests the others choose.
  With `-f` only what the chosen tests reach is compiled: a module none of them imports is not
  checked, and the run says how many there are (`-v` names them, `--json` lists them in an
  `unchecked` event). Without `-f` every module of the package is checked.
- `--timeout <seconds>` is the limit of every test that names none of its own, and of each
  doc-test; `0` for no limit. A test past its limit fails and the others still run. A test cannot
  be stopped from outside, so the test program ends and starts again for the tests that are left:
  what a test left in the program's memory is gone then. A test program run by hand (`--no-run`)
  ends the run there instead.
- A test that ends the process itself, with `exit` or by a crash, fails too, with its exit code
  (`the process ended with exit code 0 during the test`), and the tests after it run. A test
  program that ends where no test is running, before its count, fails the run with exit code 1.
- `--no-run` compiles the test binary and prints its path without executing it (useful under a
  debugger).
- `--json` emits one JSON object per test (`{"type":"test",...}`) and a closing summary line.

Any ` ```lyric ` block inside a doc comment is compiled and run by `lyric test`, with its stdout
checked against the ` ```output ` block right below it:

```lyric,no_run
/// Returns the discounted price in cents.
///
/// ```lyric
/// import std.io { println };
///
/// fn main(): void {
///     println(discounted(1000, 15));
/// }
/// ```
///
/// ```output
/// 850
/// ```
pub fn discounted(cents: int, percent: int): int {
    return cents - cents * percent / 100;
}

fn main(): void {}
```

## Benchmarks (`@Bench`)

A function marked `@Bench` takes `&b: Bench`, runs its timed body inside `b.iter { ... }`, and
optionally records bytes processed per iteration with `b.bytes(n)` so `lyric bench` reports
throughput in MB/s. Use `blackBox(x)` from `std.core` so the optimizer does not discard unused work:

```lyric,no_run
import std.core { blackBox };

@Bench
fn sumAThousand(&b: Bench): void {
    b.iter {
        var total = 0;
        for (i in 0..1000) {
            total += i;
        }
        let _ = blackBox(total);
    }
}

fn main(): void {}
```

```sh
lyric bench
lyric bench --save base.txt
lyric bench --compare base.txt
```

`lyric bench` builds with the `release` profile by default and reports nanoseconds, allocations, and
bytes allocated per iteration.

## Formatting (`lyric fmt`)

`lyric fmt` formats all Lyric source files in `src/`, `tests/`, and `build.lyr` (or specific paths
passed as arguments) into a single canonical layout with zero configuration options:

```sh
lyric fmt
lyric fmt --check
lyric fmt --check --diff
```

In CI, run `lyric fmt --check` (and optionally `--diff`) to reject unformatted code with exit code 1
without modifying any files.

A call whose last argument is a lambda with a block keeps the lambda in its parentheses: the
line reads `fold(10, (acc, x) => {`, the block's body is indented under the call, and `});`
closes it. Where what stands before the block does not fit on the line, the arguments go one to a
line.

A block that holds a single `return`, `break`, `continue` or `throw` stays on one line if you wrote
it on one line and it fits: `if (x == null) { return; }`. The formatter leaves your choice alone — a
block written on three lines stays on three, and it never joins lines. Function and lambda bodies
are always written on several lines.

## Static checking and automatic fixes (`lyric check`, `lyric fix`)

`lyric check` runs the full front end — parsing, resolution, type checking, lints, and `comptime` /
macro evaluation — without generating C or linking a binary, making it fast enough to run on every
save.

Many diagnostics carry machine-applicable `help:` suggestions. `lyric fix` applies safe fixes in
place across your package's own files (removing unused imports, turning unmodified `var` bindings into
`let`, removing redundant `try` marks, updating deprecated names) and prints any remaining findings
that need human judgment:

```sh
lyric check
lyric fix --dry-run
lyric fix
```

## Controlling lints (`@Allow`, `@Warn`, `@Deny`, `module;`)

Lints are configured in three places, from broadest to narrowest:

1. **Command line:** `-A <lint>`, `-W <lint>`, `-D <lint>`, or `--deny-warnings` (same as
   `-D warnings`).
2. **Package manifest (`lyric.toml`):**
   ```toml
   [lints]
   deny = ["unused-import", "closeable-never-closed"]
   warn = ["missing-docs"]
   allow = ["shadowed-local"]
   ```
3. **In source code:** `@Allow("...")`, `@Warn("...")`, and `@Deny("...")` on any declaration — or on
   the module header `module;` to apply to an entire file.

Attributes can be **stacked** cleanly on both declarations and `module;`:

```lyric,no_run
@Allow("naming")
@Allow("unused-variable")
module;

@Warn("needless-return")
@Deny("string-concat-in-loop")
fn buildBanner(): void {
    let raw_count = 1;
}

fn main(): void {
    buildBanner();
}
```

Two rules keep lint suppression honest:

- An `@Allow` that suppresses nothing inside its scope triggers the `useless-allow` warning
  ([`LYR-SEM0180`](../diagnostics/LYR-SEM0180/)) so stale suppressions are cleaned up.
- Capability boundaries pair `@ForbidImport("...")` on `module;` with `@Allow("forbidden-import")`
  on the narrow boundary functions permitted to perform that import (see
  [Project: a command-line tool](project-cli-tool.md)).

## Documentation and public API surface (`lyric doc`, `lyric api`)

`lyric doc` generates the package's HTML reference site under `out/doc/` from its `pub` modules,
types, functions, and `///` / `//!` doc comments:

```sh
lyric doc
lyric doc --out site/api
lyric doc --std
```

`lyric api` prints the public surface of your package (one line per exported type, field, function,
variant, or conformance), and `--diff <rev>` compares the current surface against any git revision
or tag, categorizing additions, removals, and signature changes and exiting with code 1 when any
breaking change is found:

```sh
lyric api
lyric api --diff v1.0.0
lyric api --diff main --json
```

> **Tip:** Adding a `pub` function or an enum variant? `lyric api --diff` catches breaking changes
> automatically — for example, adding a required struct field without a default value, removing a
> `pub` member, or adding a new variant to an exhaustive `enum`.

## Editor and debugger (`lyric lsp`, `lyric dap`)

- `lyric lsp` runs the Language Server Protocol server over stdio (`--stdio`), providing live
  diagnostics, hover types and docs, go-to-definition, completion, rename, and code actions. In the
  editor:
  - **Completion** lists the names that fit the expected type first, and offers names that still
    need an `import`, writing it for you.
  - **Rename** follows a name through every module, pattern, shorthand, import clause, named argument, named type argument (`Seq<Item = int>`) and documentation link (also `[Box.grow]` for a method of an `extend` block), renames an interface method together with its implementations, refuses a macro (its calls are written before the program is expanded), and refuses, naming the
    declaration, when the new name would collide.
  - **Quick fixes** write the repair a diagnostic names. `lyric fix` applies the safe ones from the
    command line; the others wait for your choice in the editor. *Implement missing members* writes the methods an interface requires and its `static let` constants
    (with `panic("not written yet")` as the value); a `const`, an associated type and a generic type's constants
    are left to you.
  - **Extract function** (with whole statements or one expression selected) moves them into a new function
    and calls it; what they read becomes parameters, what they write is passed as a place, what is used after
    them is returned.
  - **Extract variable** (with one expression selected) and **Inline variable** (with the cursor on a
    local `let`) keep what the program does, and say why when they do not apply.
- `lyric dap` runs the Debug Adapter Protocol server backed by `lldb-dap`, supporting source-level
  breakpoints, stepping, and variable inspection. The program is built in the debug profile first, a
  panic stops the program where it happens, and frames and values are shown as Lyric writes them.
  - **Which `lldb-dap`:** the one `LYRIC_LLDB_DAP` names; else, on Windows, the lldb below; else the one on your `PATH` (Xcode's on macOS).
  - **On Windows** the debugger is installed once, on your say-so, and shared by every Lyric version that uses it. Nothing downloads it for you: `lyric dap` has no console to ask on, so without it your editor shows the message below.

    ```sh
    lyric toolchain install lldb
    ```

    It fetches one archive (182 MB, checked against a size and a SHA-256 the toolchain carries) from the release page of llvm-mingw (github.com/mstorsjo/llvm-mingw) — it is that project's build, not a Lyric one —
    keeps the files `lldb-dap` needs and the Python library of its display scripts (about 180 MB installed), with the licence texts of LLVM,
    Python and winpthreads, in `lldb/<version>/` under `~/.lyric`. `lyric toolchain list` shows it, `lyric toolchain remove lldb <version>`
    removes it, and `lyric doctor` says whether it is there. `LYRIC_LLDB_MIRROR` names another server for the archive.
  - **No debugger found:** the editor is told `no lldb is installed: 'lyric toolchain install lldb' installs…` as an error with the id 4101, so an editor that knows the id can offer to run it.

Next, learn how to read compiler diagnostics, query any error code, and troubleshoot common failures:
[What the compiler tells you](diagnostics.md).
