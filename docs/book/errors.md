# Errors

Lyric separates **recoverable errors** from **unrecoverable bugs**. Recoverable errors — a missing file, malformed input, a timed-out request — are declared in function signatures with `throws` and checked by the compiler. Bugs — out-of-bounds indexing, integer overflow, failed assertions — trigger panics that abort the task or process.

## Why checked `throws`?

Different languages handle failures in different ways. Lyric's `throws` system gives you the static guarantees of `Result` types without obscuring the happy path:

| Approach | Compiler checks handling? | Happy-path clutter | Control flow & propagation |
|---|---|---|---|
| **Lyric `throws` + `try`** | Yes (exact error set in signature) | Minimal (`try` marks call sites) | Typed `throws [A, B]` + `try` / `catch` + `defer` |
| **`Result<T, E>` values** | Yes (must unwrap) | Verbose chaining or `?` wrapping | Value returned explicitly; Lyric also provides `Result<T, E>` |
| **Unchecked exceptions** (Python, C#) | No | None, but failure sites are invisible | Invisible unwinding; easy to forget handlers |
| **Go `(T, err)` tuples** | Partial (easy to ignore `err`) | Repeated `if err != nil` boilerplate | Manual returns |

Every call that can throw must be marked with `try` (or sit inside a `try { ... }` block), so anyone reading a function sees immediately where control flow can exit early.

## Defining errors and `throws` sets

Any `struct`, `class`, or `enum` that conforms to `Error` can be thrown. `Error` requires `fn message(): string` and has a default `fn cause(): ?Error { return null; }` for chaining underlying causes:

```lyric
import std.io { println };

struct NotFound :: Error {
    name: string,

    fn message(): string {
        return f"no user '{this.name}'";
    }
}

enum AuthError :: Error {
    Locked,
    Expired(int);

    fn message(): string {
        return match (this) {
            .Locked => "account is locked",
            .Expired(days) => f"expired {days} days ago",
        };
    }
}

fn findUser(name: string): int throws [NotFound, AuthError] {
    if (name == "root") {
        throw AuthError.Locked;
    }
    if (name != "ada") {
        throw NotFound { name = name };
    }
    return 7;
}

fn main(): void {
    for (name in ["ada", "bob", "root"]) {
        try {
            println(f"{name}: {findUser(name)}");
        } catch (e: NotFound) {
            println(f"missing: {e.message()} ({e.name})");
        } catch (e: AuthError) {
            println(f"auth: {e.message()}");
        }
    }
}
```

```output
ada: 7
missing: no user 'bob' (bob)
auth: account is locked
```

Notice that a function throwing one error writes `throws NotFound`, while a function throwing multiple distinct errors lists them as a set: `throws [NotFound, AuthError]`.

If a function marks a throwing call with `try` but neither catches the error nor declares it in its `throws` clause, the compiler rejects the code with `LYR-SEM0034` (and forgetting `try` itself triggers `LYR-SEM0138`):

```lyric,compile_fail=LYR-SEM0034
struct BadInput :: Error {
    fn message(): string { return "bad input"; }
}

fn validate(n: int): int throws BadInput {
    if (n < 0) {
        throw BadInput {};
    }
    return n;
}

fn main(): void {
    let _ = try validate(-1);
}
```

## Handling and converting errors: `try`, `try?`, `try!`, and `catch`

Lyric provides four ways to respond at a throwing call site:

- **`try expr`** propagates the error to the enclosing `throws` signature (or `try { ... }` block).
- **`try? expr`** converts a throwing expression of type `T` into an optional `?T` — returning `null` if an error was thrown.
- **`try! expr`** asserts the call cannot fail here and converts any thrown error into a **panic**, stopping the program (or task).
- **`try expr catch (e) fallback`** or **`try { ... } catch ...`** handles errors inline.

```lyric
import std.core { ParseError };
import std.io { println };

fn main(): void {
    let maybePort = try? int.parse("not-a-number");
    let port = try! int.parse("8080");
    let safe = try int.parse("bad") catch (_: ParseError) -1;
    println(f"{maybePort ?? 0} {port} {safe}");
}
```

```output
0 8080 -1
```

Inside a `catch`, you can match a specific error type (`catch (e: NotFound)`), several types at once (`catch (e in [NotFound, AuthError])`), or every error (`catch (e: Error)` or `catch (e)`).

When `main` itself declares `throws Error` (or a specific error) and an error escapes `main`, Lyric prints `error: <message>` (plus any cause/suppressed chain and a debug backtrace) and exits with code `1`.

## Errors as values: `Result<T, E>`

When you want to store outcomes in a collection or pass them between tasks before deciding what to do, use the prelude's `Result<T, E>` enum (`Ok(T)` or `Err(E)`). `Result.of` captures a throwing lambda into a `Result`, and `.get()` re-throws it:

```lyric
import std.io { println };

struct Odd :: Error {
    n: int,

    fn message(): string {
        return f"{this.n} is odd";
    }
}

fn half(n: int): int throws Odd {
    if (n % 2 != 0) {
        throw Odd { n = n };
    }
    return n / 2;
}

fn main(): void {
    for (n in [4, 7]) {
        let outcome = Result.of(() => try half(n));
        match (outcome) {
            .Ok(v) => println(f"{n}: {v}"),
            .Err(e) => println(f"{n}: {e.message()}"),
        }
    }
}
```

```output
4: 2
7: 7 is odd
```

## Error causes, backtraces, and suppression chains

Errors often happen in layers or during cleanup. Lyric preserves the full story without losing secondary failures:

- **Cause chains (`cause()`):** Wrap an underlying error when translating to a higher-level error (for instance with the prelude's `Exception.new("...", cause: e)` or a custom `fn cause(): ?Error`).
- **Suppressed errors (`e.suppressed()`):** If the body of a scope is already unwinding with an error and a `defer` or `using let` cleanup throws a *second* error, the original error wins and the cleanup error is attached to `e.suppressed()`.
- **Backtraces (`e.backtrace()`):** In `debug` builds, a caught error binding carries the call stack where it was thrown (`null` in `release` builds).

```lyric
import std.io { println };

class Step :: Closeable {
    type Error = Exception;
    name: string,

    fn close(): void throws Exception {
        throw Exception.new(f"close {this.name} failed");
    }
}

fn work(): void throws Exception {
    using let a = Step { name = "first" };
    using let b = Step { name = "second" };
    throw Exception.new("work failed", cause: Exception.new("bad packet"));
}

fn main(): void {
    try {
        work();
    } catch (e) {
        println(f"error: {e.message()}");
        if (let inner = e.cause()) {
            println(f"caused by: {inner.message()}");
        }
        for (s in e.suppressed()) {
            println(f"suppressed: {s.message()}");
        }
    }
}
```

```output
error: work failed
caused by: bad packet
suppressed: close second failed
suppressed: close first failed
```

Notice the LIFO cleanup order: `second` was closed before `first`.

## Cleanup with `defer` and `using let` (`Closeable`)

Functions with multiple `return` paths or `try` calls must still release resources cleanly:

- **`defer stmt;`** schedules a statement or block to run when the enclosing scope exits — normally, via `return`, or via a thrown error.
- **`using let x = expr;`** binds a `Closeable` resource and automatically calls `x.close()` when the enclosing scope exits.

`defer` and `using let` share a single LIFO stack per scope (last declared runs first).

### Infallible vs. fallible `Closeable`

The `Closeable` interface in `std.core` declares an associated error type that defaults to `never`:

```lyric,ignore
pub interface Closeable {
    type Error :: Error = never;
    mut fn close(): void throws Self.Error;
}
```

Because `Self.Error` defaults to `never`:

- **Infallible resources** (locks, memory buffers, timers) write `fn close(): void { ... }` with no `throws`. A `using let` on them **never forces the enclosing function to declare `throws`**!
- **Fallible resources** (like `std.fs.File` or `std.io.BufWriter`, where flushing to disk can fail with `IoError`) declare `fn close(): void throws IoError` (or `type Error = IoError;`), so `using let` propagates or handles `IoError` just like an explicit `try f.close()`.

```lyric
import std.io { println };

class Guard :: Closeable {
    label: string,

    // Infallible: Self.Error defaults to `never`, so callers need no `throws`.
    fn close(): void {
        println(f"closed {this.label}");
    }
}

fn run(): void {
    defer println("deferred");
    using let g = Guard { label = "guard" };
    println(f"inside {g.label}");
}

fn main(): void {
    run();
}
```

```output
inside guard
closed guard
deferred
```

> **Note:** When you need `close()` to mutate a `struct` resource, implement `mut fn close(): void` (or `mut fn close(): void throws ...`). For a `class`, `fn close()` can mutate `this` fields directly or be marked `mut fn`.

## Panics and unrecoverable bugs

Unlike checked errors, a **panic** means a broken invariant or bug in the program. Panics cannot be caught with `catch`; they immediately unwind the current task (or exit the process with code `101`, printing the panic code, message, and backtrace).

Lyric provides four prelude functions that return `never`:

- `panic(message)` — unconditionally aborts with `LYR-RT0008`.
- `assert(condition)` / `assert(condition) { "detail" }` — aborts with `LYR-RT0011` if `condition` is false (the message closure is only evaluated on failure).
- `unreachable(message)` — marks a code path proved impossible (`LYR-RT0012`).
- `todo(message)` — placeholder for unfinished code (`LYR-RT0013`).

```lyric,should_panic=LYR-RT0011
fn main(): void {
    let items = 0;
    assert(items > 0) { "expected at least one item" };
}
```

```text
panic [LYR-RT0011]: assertion failed: items > 0: expected at least one item
```

The next chapter, [Interfaces and generics](interfaces-and-generics.md), explains how Lyric writes code that works across many types at once.
