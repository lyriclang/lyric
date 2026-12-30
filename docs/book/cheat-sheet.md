# Cheat sheet

A dense one-page reference for Lyric 5 syntax, types, errors, imports, attributes, and CLI verbs.

## Bindings, places, and cleanup

| Construct | Meaning |
|---|---|
| `let x = 1;`, `let x: int = 1;` | Immutable binding (type inferred or explicit) |
| `var x = 1;` | Reassignable binding (and mutable array elements / struct fields) |
| `let (a, b) = pair;` | Destructure tuple (or struct / enum pattern) |
| `using let f = try open(...);` | Closes `Closeable` resource automatically in LIFO order on block exit |
| `defer cleanup();` | Runs statement/block on any exit from the current block (LIFO) |
| `&x` (parameter `&x: T`, lambda `(&x) => ...` or `{ &x => ... }`) | Mutable place reference (scoped; cannot outlive the call) |

## Types and numeric literals

| Type / Syntax | Notes & Literal Suffixes |
|---|---|
| Signed integers | `int` (alias for `int64`), `int8` (`i8`), `int16` (`i16`), `int32` (`i32`), `int64` (`i64`) |
| Unsigned integers | `uint` (alias for `uint64`), `uint8` (`u8`), `uint16` (`u16`), `uint32` (`u32`), `uint64` (`u64`) |
| Floats | `float` (alias for `float64`, `f64`), `float32` (`f32`) |
| Arithmetic | Checked overflow in all profiles (`LYR-RT0002`); wrapping: `+%`, `-%`, `*%`; explicit cast: `x as T` |
| Separators & bases | `1_000_000`, `0xff_u8`, `0b1010_0101`, `1e-3` |
| Text & bytes | `string` (UTF-8, `.length()` = bytes, `.chars()` = Unicode scalars), `char` (`'é'`), `b"raw"`, `f"{x:.2f}"` |
| Optionals | `?T` (`T` or `null`), `a ?? b`, `a?.m()`, `a!` |
| Containers & functions | `T[]`, `T[N]` (inline array), `Slice<T>` (`xs[1..3]`, `xs[..]`), `(A, B)`, `fn(A) -> R throws E` |
| Special types | `void`, `never` (diverging: `return`, `throw`, `panic`), `Any` |

## Control flow and expressions

- **Conditionals**: `if (cond) { ... } else { ... }`, and expression `let r = if (c) a else b;`
- **`if let` expression & statement**: `let n = if (let v = opt) v * 2 else 0;` and `if (let .Ok(x) = res) { ... }`
- **Loops**: `while (cond) { ... }`, `while (let x = next()) { ... }`, `do { ... } while (cond);`,
  `for (x in iter) { ... }`, `for (i in 0..n)`, `for (i in 0..=n)`, `loop { ... }`, labeled `'outer: for (...) { break 'outer; }`
- **Pattern matching**:

```lyric,no_run
fn label(value: ?int): string {
    return match (value) {
        null => "none",
        n if n < 0 => "negative",
        0 => "zero",
        1..=9 => "digit",
        _ => "large",
    };
}
```

## Structs, classes, enums, and interfaces

- **`struct` (value type)**: fields immutable by default (`var` for mutable fields); methods that
  mutate `this` require `mut fn`; functional update via `pt with { x = 10 }`.
- **`class` (reference type, tracing GC)**: fields immutable unless `var`; methods (`fn`) can
  mutate `this` directly without `mut`.
- **`enum` (tagged union / C enum)**: unit, tuple, or struct payload variants; shorthand `.Variant`
  when target type is known.
- **`interface` & `extend`**: multiple bounds/conformances join with `&` (`:: Equatable & Hashable`);
  `extend T :: I { ... }` adds methods or conformances to existing types.

## Error handling

- **Declare**: `fn load(p: string): Data throws IoError` or `throws [IoError, ParseError]`
- **Call**: `try load(p)` (propagate), `try? load(p)` (`?Data`), `try! load(p)` (panic on error),
  `try load(p) catch (e) fallback`
- **Block**: `try { ... } catch (e: IoError) { ... } catch (e in [A, B]) { ... } catch (e: Error) { ... }`
- **Unrecoverable bug**: `panic("...")` / `assert(cond)` / `unreachable("...")` (exits `101` or fails task)

## Imports and module guards

- **Selective / renamed / qualified / aliased**: `import std.io { println, print as p };`, `import std.fs;`, `import std.math as m;`
- **Grouped import trees**: `import std { fs, io { eprintln, println } };`
- **Package root prefix**: `import self.helpers { compute, self as h };`
- **Block-scoped imports**: `fn f(): int { import std.math { abs }; return abs(-5); }`
- **Re-export**: `pub import self.api { Client };`
- **Module boundary guard**: `@ForbidImport("std.fs")` on `module;` (override locally with `@Allow("forbidden-import")`)

## Key attributes

| Attribute | Target & Effect |
|---|---|
| `@Test`, `@Test { skip = "...", timeout = 10, parallel = true }` | Unit test function |
| `@Bench` | Benchmark function (`&b: Bench`) |
| `@Layout(C)`, `@Layout(uint8)` | C ABI field layout on `struct`/`interface`, integer backing on `enum` |
| `@Export`, `@Export("sym")` | Export `pub fn` for `lyric build --lib` / `--shared` |
| `@When(cond)` | Conditional compilation on top-level decls or `module;` (`target`, `profile`) |
| `@Allow(...)`, `@Warn(...)`, `@Deny(...)` | Set lint level on module or declaration (`"unused"`, `"warnings"`, code) |
| `@ForbidImport("mod")` | Forbid importing `mod` (and submodules) within the `module;` |
| `@MustUse` | Warn if call result or value is discarded |
| `@NonExhaustive` | Require `_` arm when matching an `enum` or `sealed` interface outside its package |
| `@Deprecated("msg")`, `@AlwaysInline`, `@NoInline`, `@Cold` | Deprecation warning and optimizer hints |

## CLI quick reference

| Command | Purpose |
|---|---|
| `lyric new <name>` / `lyric init` | Create a new package (`lyric.toml`, `src/main.lyr`) |
| `lyric build` / `lyric run [-- args]` | Compile (use `--release`, `--lib`, `--shared`, `--target <triple>`) or run; `--watch` builds (and runs) again on each change |
| `lyric check` | Type-check and lint fast without C codegen |
| `lyric test [-f pat]` / `lyric bench` | Run `@Test` + doc tests (`test`) or `@Bench` (`bench`) |
| `lyric fmt [--check]` / `lyric fix [--from-4]` | Format source files or apply safe diagnostic fixes |
| `lyric doc` / `lyric api [--diff rev]` | Generate HTML docs (`out/doc/`) or inspect public API diff |
| `lyric expand [file]` | Print module after function and attribute macro expansion |
| `lyric bindgen <header.h>` | Emit Lyric FFI bindings for a C header |
| `lyric explain <code>` | Explain any `LYR-*` diagnostic code or lint name |
| `lyric add` / `remove` / `update` | Manage package & `--vendor` dependencies and `lyric.lock` |
| `lyric toolchain <install\|list\|default\|remove\|update>` | Manage side-by-side Lyric toolchains and `zig` under `LYRIC_HOME` |
| `lyric clean` / `env` / `metadata` / `lsp` / `dap` | Clean `out/`, inspect config, emit JSON metadata, start IDE servers |

## Complete mini-showcase

```lyric
import std {
    core { Closeable },
    io { println },
};

interface Labelled {
    fn label(): string;
}

struct Point :: Equatable & Labelled {
    x: int,
    y: int,

    fn label(): string {
        return f"({this.x},{this.y})";
    }
}

class Ledger :: Closeable & Labelled {
    var total: int = 0,
    tag: string,

    fn add(n: int): void {
        this.total += n;
    }

    fn label(): string {
        return f"{this.tag}={this.total}";
    }

    fn close(): void {
        println(f"closed:{this.label()}");
    }
}

fn parsePositive(raw: ?string): int throws Error {
    import std.core { ParseError };
    let text = raw ?? "0";
    let n = try int.parse(text);
    if (n < 0) {
        throw ParseError { kind = .Invalid, detail = "negative", offset = 0 };
    }
    return n;
}

fn main(): void throws Error {
    let p1 = Point { x = 1, y = 2 };
    let p2 = p1 with { y = 5 };
    let maybe: ?int = try? parsePositive("21");
    let bonus = if (let v = maybe) v * 2 else 0;

    {
        using let ledger = Ledger { tag = "sum" };
        ledger.add(bonus);
        println(f"{p1.label()}->{p2.label()} {p1 == p2} {ledger.label()}");
    }
}
```

```output
(1,2)->(1,5) false sum=42
closed:sum=42
```
