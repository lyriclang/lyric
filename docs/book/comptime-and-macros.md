# Comptime and macros

Some work belongs at compile time rather than at runtime: precomputing lookup tables, embedding
static assets, specializing code per target OS or build profile, generating serialization from a
struct's fields, or introducing syntax that a regular function cannot express. Lyric performs all of
this in Lyric itself through three progressively more powerful tools:

1. **`comptime`** expressions and blocks (plus `embed` for static files)
2. **Compile-time conditions and structural reflection** (`comptime if`, `@When`, `comptime for`, `std.meta`)
3. **Macros** over `std.syntax` ASTs and `quote { ... }`

## `comptime` values and blocks

`comptime e` evaluates `e` while compiling and embeds the resulting constant directly into the
program. Any ordinary pure function can run at compile time:

```lyric
import std.io { println };

fn squares(n: int): int[] {
    let out = List<int>.new();
    for (i in 0..n) {
        out.push(i * i);
    }
    return out.toArray();
}

fn main(): void {
    let table = comptime squares(8);
    println(table[7]);
}
```

```output
49
```

A value computed once and used by name is better written as a
[`const`](values-and-types.md#const), which needs no `comptime`.

For multi-step setup with temporary locals, use a block: `comptime { ... }`, whose trailing
expression is the result:

```lyric
import std.io { println };

fn main(): void {
    let mask = comptime {
        var m = 0u32;
        for (bit in [0, 2, 5]) {
            m |= 1u32 << bit;
        }
        m
    };
    println(mask);
}
```

```output
37
```

### Purity, value types, and budgets

Compile-time evaluation is strictly deterministic so every build produces the same result on every
machine:

- **No I/O or ambient state (`LYR-CT0003`)**: compile-time code cannot print, read files via
  `std.fs`, check the clock, read environment variables, or spawn tasks.
- **No captured locals or global mutation (`LYR-SEM0100`)**: a `comptime` block cannot read locals
  from the surrounding runtime function or mutate module globals. Nor can it call anything with a
  type parameter of that function, as `sizeOf<T>()`: the block runs once, not once per instance.
- **Value types only (`LYR-SEM0100`)**: the result of a `comptime` expression must be a value type
  — integers, floats, `bool`, `char`, `string`, arrays, tuples, structs, enums (including recursive
  enums via `Box<T>`), or optionals of those. Class instances, slices/views, closures, and
  interface values cannot cross from compile time into the binary.
- **Panics and step budgets (`LYR-CT0001`, `LYR-CT0002`)**: panics (such as division by zero or
  overflow when `overflowChecks` is enabled) become compile errors with a backtrace. Infinite or
  excessive loops stop at the site's step budget (configurable via `comptimeBudget` under
  `[package]` in `lyric.toml`).

The program below is rejected at compile time because it tries to read a file via `std.fs` inside a
`comptime` block:

```lyric,compile_fail=LYR-CT0003
import std.fs { readText };

fn load(): string {
    return try! readText("notes.txt");
}

fn main(): void {
    let _ = comptime load();
}
```

> **Note:** An array of scalars produced by `comptime` (such as `uint32[]` or `int[]`) is emitted
> into C static read-only data and copied into each fresh array, and helper functions called **only**
> from `comptime` sites are omitted from the compiled binary.

## Embedding files with `embed`

To bake a static file (a lookup table, SQL template, or icon bytes) directly into the binary as a
`uint8[]`, use `embed` from `std.core` inside a `comptime` expression. The path is resolved
relative to the module that calls `embed` and must stay inside the package directory:

```lyric,ignore
import std.core { embed };
import std.io { println };

fn main(): void {
    let bytes = comptime embed("../assets/banner.txt");
    println(string.fromUtf8Lossy(bytes[..]));
}
```

Calling `embed` outside `comptime` — or passing a missing file or a path escaping the package — fails
at compile time with `LYR-CT0004`:

```lyric,compile_fail=LYR-CT0004
import std.core { embed };

fn main(): void {
    let _ = embed("banner.txt");
}
```

## Conditional compilation: `comptime if` and `@When`

The prelude provides two compile-time constants describing the target being built (not necessarily
the host running the compiler) and the build profile:

- **`target`**: `os: Platform` (`.Linux`, `.MacOS`, `.Windows`, `.Other`), `arch: Arch` (`.X86_64`,
  `.Aarch64`, `.Other`), `pointerWidth: int`, and `endian: Endian` (`.Little`, `.Big`).
- **`profile`**: `debug: bool` and `name: string`.

`comptime if` selects a branch at compile time. All branches are type-checked, while only the chosen
branch is lowered and compiled:

```lyric
import std.io { println };

fn lineEnd(): string {
    comptime if (target.os == .Windows) {
        return "\r\n";
    } else {
        return "\n";
    }
}

fn main(): void {
    println(f"bits={target.pointerWidth} debug={profile.debug} eol={lineEnd().length() > 0}");
}
```

```output
bits=64 debug=true eol=true
```

For whole top-level declarations — or an entire module via `@When(...) module;` — use `@When(cond)`:

```lyric,no_run
import std.io { println };

@When(target.os == .Windows)
fn winLabel(): string {
    return "win";
}

@When(target.os != .Windows)
fn posixLabel(): string {
    return "posix";
}

fn main(): void {
    comptime if (target.os == .Windows) {
        println(winLabel());
    } else {
        println(posixLabel());
    }
}
```

Only the matching declaration is emitted for any given target, and `@When` suppresses the
unused-branch declaration from being built. Each `@When` declaration keeps its own name within a
module (selected at call sites with `comptime if`), and calling a declaration whose `@When`
condition is false outside an untaken `comptime if` branch is a compile error (`LYR-CT0006`).

## Conditions on parameters: `comptime assert`

A generic body is checked once, for every argument it could get. What holds only for some of them
is written as a condition: `comptime assert(condition, "text");` in a function, in a struct, class
or enum, or at module level. It is asked while compiling, once for each instance the program makes,
and a `false` one stops the build with the text, the values and the place that asked for the
instance.

```lyric
import std.io { println };

struct Ring<const N: int> {
    slots: int[N],
    comptime assert((N & (N - 1)) == 0, "a ring holds a power of two");

    fn wrap(i: int): int {
        return i & (N - 1);
    }
}

fn main(): void {
    let ring = Ring<8> { slots = [0] * 8 };
    println(ring.wrap(11));
}
```

```output
3
```

`Ring<6>` would be refused with `LYR-CT0008`, also where the `6` comes from the length of an array
and passes through other generic functions on the way; the report lists them. A condition that
names no parameter is asked once. An instance the program never asks for is not checked.

## Structural reflection with `std.meta` and `comptime for`

`std.meta` exposes compile-time information about types, fields, enum variants, members,
conformances, and attributes:

| Function | Returns / Purpose |
|---|---|
| `fields<T>()` | `FieldInfo[]` (`name`, `index`, `isVar`, `hasDefault`, `type`, visibility) for visible fields of `T` |
| `variants<E>()` | `VariantInfo[]` (`name`, `index`, `value`, `payload`) for an enum `E` |
| `members<T>()` | `MemberInfo[]` (`name`, `kind`, `isStatic`, `isMut`, `parameters`, `returnType`) |
| `typeName<T>()`, `qualifiedTypeName<T>()` | The type's name, short or with the module of every type it names |
| `typeId<T>()`, `typeIdOf(value)` | The type's identity, a `TypeId` |
| `isStruct<T>()`, `isClass<T>()`, `isEnum<T>()`, `isInterface<T>()` | Kind queries |
| `conformances<T>()`, `hasConformance<T, I>()` | Interfaces `T` conforms to |
| `attribute<A>(f)`, `variantAttribute<A>(v)`, `memberAttribute<A>(m)`, `parameterAttribute<A>(p)`, `typeAttribute<T, A>()` | Inspect custom attributes attached to declarations |
| `sizeOf<T>()`, `alignOf<T>()` | C ABI size and alignment in bytes on the target (constants in C codegen; not callable inside pure `comptime` sites) |

### Names and identities of types

`typeName<T>()` is short, and two types may share it. `qualifiedTypeName<T>()` writes the module in front of every declared type, so two types never have one text. To key something by a type, use `typeId<T>()`: a `TypeId` compares, hashes and prints as the qualified name. It means something in the running program only — to store a type in a file, store a name you choose.

`typeIdOf(value)` gives the identity of a value's type, behind an interface that of what is in it. To act on what a value is, `is` and `match` are the usual way; `typeIdOf` is for finding what was filed under an identity.

```lyric
import std.io { println };
import std.meta { qualifiedTypeName, typeId, typeIdOf, typeName };

interface Shape {
    fn sides(): int;
}

class Square :: Shape {
    pub fn sides(): int {
        return 4;
    }
}

fn main(): void {
    let shape: Shape = Square {};
    println(f"{typeName<Square>()} {qualifiedTypeName<Square>()}");
    println(f"{typeIdOf(shape) == typeId<Square>()}");
}
```

```output
Square main.Square
true
```

`comptime for` unrolls a loop over a compile-time array (such as `fields<T>()` or `variants<E>()`)
into separate, statically typed statements per element. Inside the loop:
- `x.[f]` reads or writes field `f` of `x` with that field's exact static type.
- `x is v` tests whether enum value `x` is variant `v`, `E.[v]` constructs a unit variant, and
  `x.[v, p]` reads payload field `p` of variant `v`.

```lyric
import std { io { println }, meta { fields, typeName, variants } };

struct Config {
    host: string,
    port: int,
    verbose: bool,
}

enum Event {
    Ping,
    Resize { w: int, h: int },
}

fn describeConfig(c: Config): void {
    println(typeName<Config>());
    comptime for (f in fields<Config>()) {
        println(f"  {f.name} = {c.[f]}");
    }
}

fn describeEvent(ev: Event): void {
    comptime for (v in variants<Event>()) {
        if (ev is v) {
            println(f"variant {v.name}:");
            comptime for (p in v.payload) {
                println(f"  {p.name} = {ev.[v, p]}");
            }
        }
    }
}

fn main(): void {
    describeConfig(Config { host = "localhost", port = 8080, verbose = false });
    describeEvent(Event.Resize { w = 1280, h = 720 });
}
```

```output
Config
  host = localhost
  port = 8080
  verbose = false
variant Resize:
  w = 1280
  h = 720
```

> **Note:** `fields<T>()` respects visibility from the asking module: inside a generic or default
> interface method defined in another package, it yields only `T`'s `pub` fields. This is also how
> `std.core` and `std.json` synthesize `Debug`, `Equatable`, `Hashable`, and `Codable` without
> runtime reflection.

## Macros and `std.syntax`

A `macro` is a compile-time function over syntax trees (`std.syntax`). Unlike `comptime` functions
that compute values, a macro runs before type checking and transforms AST nodes (`Expr`, `Stmt`,
`Decl`, `Type`, `Pattern`, `Block`) at the call site.

> **Important:** A macro **cannot** be invoked in the same module that defines it (`LYR-SEM0189`).
> Define macros in a helper module (such as `app.macros`) and import them where they are used.

### Function macros vs attribute macros

Lyric supports two macro invocation styles depending on the macro's signature:

| Kind | Signature shape | Invocation syntax | Typical use |
|---|---|---|---|
| **Function / statement macro** | `macro name(arg: Expr, body: Block): Expr` or `Stmt[]` | `name!(arg)` or `name!(arg) { ... }` | New control-flow forms, DSLs, custom expressions |
| **Attribute macro** | `macro Name(target: StructDecl, ...): Decl` or `Decl[]` (first parameter is a `Decl` struct such as `StructDecl`, `ClassDecl`, `EnumDecl`, or `FnDecl`) | `@Name` or `@Name(arg)` placed on the target declaration | Deriving sibling structs/builders, wrapping function bodies |

Here is a statement macro using `quote { ... }` and `#{...}` splicing:

```lyric,no_run
import std.syntax { Block, Expr, Stmt };

/// `retry!(n) { body }` runs `body` up to `n` times until it does not throw.
pub macro retry(n: Expr, body: Block): Stmt[] {
    return quote {
        var attempts = 0;
        loop {
            attempts += 1;
            try {
                #{body}
                break;
            } catch (e) {
                if (attempts >= #{n}) {
                    throw e;
                }
            }
        }
    };
}
```

And here is an attribute macro that prepends logging to any function it decorates (using `with` on
`FnDecl` from `std.syntax`):

```lyric,no_run
import std { collections { List }, io { println }, syntax { Block, Decl, Expr, FnDecl, Literal, Span, Stmt } };

/// `@Logged fn f() { ... }` prints the function's name on entry.
pub macro Logged(target: FnDecl): Decl {
    let msg = Expr.Literal(Literal.Str("enter " + target.name.name), Span.none());
    let pre: Stmt[] = quote { println(#{msg}); };
    let stmts = List<Stmt>.new();
    stmts.pushAll(pre);
    stmts.pushAll(target.body!.stmts);
    return Decl.Fn(target with { body = Block { stmts = stmts.toArray(), span = target.span } });
}
```

### Hygiene, `std.syntax`, and `Span`

- **Hygiene by default**: identifiers bound inside `quote { ... }` (like `attempts` and `e` in
  `retry!`) are fresh per expansion and resolved in the macro's own module (so `println` in
  `Logged` resolves to `std.io.println` even if the caller did not import `println`). Spliced
  fragments (`#{n}`, `#{body}`) keep the caller's scope. If you construct AST nodes manually without
  `quote`, use `Ident.fresh("tmp")` to avoid variable capture.
- **`std.syntax` toolkit**:
  - `parseExpr(s)`, `parseStmts(s)`, `parseDecls(s)` parse Lyric source strings into AST values.
  - `.toSource()` formats any `Expr`, `Stmt`, `Block`, `Decl`, `Type`, or `Pattern` back to source.
  - `.children()` and `Node.walk(f)` traverse syntax trees in source order.
  - `Span` carries `file`, `line`, `column`, `endLine`, and `endColumn` (`Span.none()` has `""` and
    `0`s for synthesized nodes).
  - `error(at, msg)`, `warn(at, msg)`, and `note(at, msg)` emit compiler diagnostics anchored at a
    `Span` (for example `e.span()`), pointing at the offending argument and the macro invocation's
    `!`.

### Inspecting macro expansions with `lyric expand`

To see the exact Lyric code produced by all function and attribute macros in a module, run:

```sh
lyric expand src/main.lyr
```

`examples/macros` demonstrates statement macros (`retry!`), attribute macros (`@Builder`), and an
expression DSL (`formula!`) together in [`examples/macros/src/main.lyr`](../../examples/macros/src/main.lyr).

## Which to reach for

Reach for the simplest mechanism that solves the problem:

1. **Plain function / generic**: best readability, full IDE support, zero compile-time surprise.
2. **`comptime` / `embed` / `comptime if` / `@When`**: precompute pure tables, embed assets, or
   specialize by `target` and `profile`.
3. **`std.meta` + `comptime for`**: write one generic algorithm or interface default over arbitrary
   structs and enums (`fields<T>()`, `variants<E>()`).
4. **Macros (`std.syntax` + `quote`)**: only when you need new statement shapes, custom compile-time
   string DSLs, or generated declarations that `std.meta` cannot produce.

The next chapter translates Lyric 5's concepts for readers arriving from Lyric 4 and other
languages: [Coming from Lyric 4 (and other languages)](coming-from-lyric-4.md).
