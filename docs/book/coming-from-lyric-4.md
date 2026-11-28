# Coming from Lyric 4 (and other languages)

Lyric 5 keeps the surface ergonomics of Lyric 4 while compiling natively through C with a
non-moving tracing collector, stackful cooperative tasks, and first-class C interop. The first half
of this chapter covers what changed from Lyric 4; the second half gives quick mental-model maps for
developers arriving from **Rust**, **Go**, **C / Zig**, and **C# / TypeScript**.

## Coming from Lyric 4

Much remains familiar: `?T`, `x!`, `throws`, `catch (e: T)`, `Coroutine<T>` with `next()`,
`List<T>`, `@Test`, and `assertEq`. Here are the key differences to unlearn:

1. **Interfaces join with `&`**: write `struct Item :: Codable & Equatable` and
   `<T :: Ordered & Display>`. In Lyric 5, square brackets denote a *type set* (as in
   `throws [A, B]`), so `:: A` or `:: A & B` replaces `:: [A, B]`.
2. **Module paths and grouped imports**: `println` lives in `std.io` (not `std.io.console`), and
   you can group imports (`import std { io { println }, fs };`), prefix intra-package imports with
   `self.` (`import self.helpers { compute };`), or place `import` statements inside a block or
   function. Use `@ForbidImport("std.fs")` on `module;` to enforce architectural boundaries.
3. **No `module ...;` header**: file paths under `src/` name modules automatically. A bare `module;`
   appears only when attaching module-level attributes (`@When`, `@Allow`, `@ForbidImport`).
4. **`main` takes no parameters and may throw**: read CLI arguments with `std.os.args()`. An
   uncaught `Error` leaving `main` prints its message and exits with `1`; a panic exits with `101`.
5. **Manifest is `lyric.toml`**: declarative TOML replaces `lyric.json`.
6. **Fields are immutable by default**: only fields declared `var` can be reassigned. `class`
   methods can mutate `this` fields directly, whereas `struct` methods that mutate `this` must be
   marked `mut fn`.
7. **Checked arithmetic**: signed and unsigned overflow panics in every build profile (`LYR-RT0002`);
   wrapping arithmetic is explicit via `+%`, `-%`, `*%`. `int` and `int64` are the same 64-bit type.
8. **Strings, f-strings, and lengths**: `s.length()` returns UTF-8 byte count in $O(1)$ (`s.chars()`
   walks Unicode scalar values), and `length()` is a method on arrays too. F-strings use Python/Rust
   format specs (`{pi:.2f}`, `{n:>5}`) instead of .NET format strings (`{pi:N2}`).
9. **Patterns and `if let` expressions**: enum variants in patterns carry a leading dot (`.Red =>`)
   so typos never become wildcard bindings, and `if (let pat = expr) thenExpr else elseExpr` works
   directly as an expression.
10. **Explicit `try` marks**: every call that can `throw` requires `try`, `try?`, or `try!` (or an
    enclosing `try { ... }` block). The error root is `Error` (replacing `Throwable`).
11. **Tasks replace `Coroutine<Wait>`**: `main` runs inside a task scheduler automatically. Use
    `std.task.spawn` / `TaskScope` for concurrent tasks, `Coroutine<T>` (`next()`) for synchronous
    generators, and `std.thread` + `std.sync` for multi-core OS threads.
12. **Visibility & hashing**: top-level declarations default to **internal** (package-wide) instead
    of file-private; use `private` for module-private and `pub` for cross-package exports. Hashing
    uses `Hasher` (`hash(&h: Hasher)`) with SipHash (`Map` iteration order varies per run).
13. **Tooling & FFI**: one `lyric` CLI replaces `lyrc`/`lyrvm`; `extern "dotnet"` and `--grant` are
    gone, replaced by `extern "C"` (`std.ffi`) and OS-level sandboxing. Run `lyric fix --from-4` to
    automate most syntactic rewrites, then inspect remaining diagnostics with `lyric check`.

Here is a quick Lyric 4 -> Lyric 5 comparison in code:

```text
// Lyric 4:
module app.main;
import std.io.console { println };
struct Pair :: [Equatable, Display] { x: int, y: int }
```

```lyric
import std.io { println };

struct Pair :: Equatable & Display {
    var x: int,
    y: int,

    fn show(): string {
        return f"({this.x}, {this.y})";
    }
}

fn main(): void {
    var p = Pair { x = 1, y = 2 };
    p.x += 1;
    let parsed = try? int.parse("42");
    let doubled = if (let n = parsed) n * 2 else 0;
    println(f"{p} -> {doubled}");
}
```

```output
(2, 2) -> 84
```

---

## Mental-model guides for other languages

### Coming from Rust

| Concept | Rust | Lyric 5 |
|---|---|---|
| **Memory & lifetimes** | Ownership, move semantics, borrow checker (`'a`, `&mut`). | Value-semantic `struct`s (stack/inline) + reference `class`es managed by a non-moving tracing GC. Scoped places (`&x`) cannot escape into closures/fields. |
| **Nullability** | `Option<T>` (`Some`/`None`). | `?T` (`T` or `null`), `??`, `?.`, flow-sensitive narrowing (`if (x != null)`), `if (let v = x) a else b`, `!`. |
| **Errors** | `Result<T, E>` + `?`; `panic!`. | Checked `throws E` / `throws [A, B]` + `try`, `try?`, `try!`, `try { ... } catch`, `using let` (`Closeable`), `panic(...)`. |
| **Polymorphism** | `trait` + `impl Trait for Type` + `dyn Trait`. | `interface` + `:: A & B` + `extend Type :: A`. Generic bounds monomorphize; interface types dispatch dynamically. |
| **Concurrency** | `async`/`await` + Tokio (`Send`/`Sync`) or `std::thread`. | Stackful cooperative tasks (`std.task`, `TaskScope`, `Channel<T>`) with no function-coloring (`async` not needed) + OS threads (`std.thread`, `std.sync`). |
| **C FFI** | `extern "C"`, `#[repr(C)]`, `unsafe`, `*mut T`, `CStr`, `bindgen`. | `extern "C"`, `@Layout(C)`, `unsafe { ... }`, `Ptr<T>`, `CStr` (zero-copy `string` coercion), `Callback<C>`, `GcHandle<T>`, built-in `lyric bindgen`. |

### Coming from Go

| Concept | Go | Lyric 5 |
|---|---|---|
| **Memory** | Garbage-collected structs & pointers. | Value `struct`s (copied on assignment; `mut fn` for `this` mutation) + GC-managed `class` references (direct `this` mutation). |
| **Nullability** | Any pointer/interface/slice/map can be `nil`. | Non-null by default; only `?T` can be `null`, enforced statically. |
| **Errors** | Multiple return `(T, error)` + `if err != nil`. | Typed `throws [A, B]` clauses checked by the compiler; call sites marked `try`, `try?`, or `try expr catch fallback`; `defer` and `using let` run on unwind. |
| **Interfaces** | Structural (implicit satisfaction). | Nominal (`:: Interface` on type or via `extend Type :: Interface`, even for third-party types in your package). |
| **Concurrency** | M:N goroutines + channels + `select` + `sync`. | Cooperative `std.task` tasks + `TaskScope` (structured concurrency) + `Channel<T>` + `Select` + explicit `std.thread` (`Thread`, `Pool`, `parallelMap`) and `std.sync` (`Mutex<T>`, `RwLock<T>`, `Atomic<T>`). |
| **C FFI** | `cgo` (`import "C"`). | Direct C emission: `extern "C"`, `@Layout(C)`, `Ptr<T>`, `[native]` / `[native.vendor]` in `lyric.toml`, `build.lyr`, `lyric bindgen`. |

### Coming from C and Zig

| Concept | C / Zig | Lyric 5 |
|---|---|---|
| **Memory** | Manual `malloc`/`free` or allocators. | Automatic Immix tracing GC for `class`es, arrays, and strings; stack/inline `struct`s; explicit `alloc`/`free` only inside `unsafe` for C interop. |
| **Safety & bounds** | UB on out-of-bounds / signed overflow (C), runtime safety modes (Zig). | Bounds-checked indexing and overflow-checked integer arithmetic (`LYR-RT0002`) in every profile; explicit wrapping via `+%`, `-%`, `*%`; `unsafe { ... }` isolated to `std.ffi` memory ops. |
| **Errors** | Sentinel/errno (C) or `!T` error unions + `try`/`errdefer` (Zig). | Typed `throws [A, B]`, `try` / `try?` / `try!`, `defer`, `using let`. |
| **Metaprogramming** | C preprocessor (`#ifdef`, macros) or Zig `comptime` / `@import`. | Typed `comptime` + `comptime if` + `@When`, `std.meta` (`fields<T>()`, `variants<E>()`), and hygienic AST macros (`quote { ... }`). |
| **C FFI** | Native headers / `@cImport`. | `bindings = [{ header = "...", module = "..." }]` in `lyric.toml` or `lyric bindgen`, `@Layout(C)` structs/enums/vtables, `Ptr.of(&x)`, `copyBytes`. |

### Coming from C# and TypeScript

| Concept | C# / TypeScript | Lyric 5 |
|---|---|---|
| **Runtime & build** | CLR JIT/AOT (C#) or V8/Node/Bun (TS). | Compiles ahead-of-time via C to a native single binary (or `--lib` / `--shared`) with no VM. |
| **Values vs references** | `struct` vs `class` (C#), objects by ref (TS). | `struct` (value, immutable unless `var` / `mut fn`, updated with `with`) vs `class` (GC reference, direct `this` mutation). |
| **Nullability** | Nullable ref types / `T \| null \| undefined`. | Sound `?T` checked everywhere; `??`, `?.`, flow narrowing, `if (let v = x) ... else ...`. |
| **Errors** | Unchecked exceptions (`throw`/`try`/`catch`). | Typed checked `throws E` clauses with explicit `try` at throwing calls (zero hidden control flow). |
| **Concurrency** | `async`/`await` (`Task<T>` / `Promise<T>`). | `std.task.spawn` -> `Task<T> throws E` + `await()`, **without** `async` coloring on intermediate functions; `TaskScope` prevents orphaned tasks. |
| **Interop** | P/Invoke / N-API. | `extern "C"`, `@Layout(C)`, `CStr` zero-copy `string` coercion, `Callback<C>`, `Library.open` + `verifyInterface<I>()`. |

This is the final chapter of the narrative guide. Keep the [Quick-reference cheat sheet](cheat-sheet.md)
bookmarked alongside `lyric doc`, `lyric explain`, and the standard library reference.
