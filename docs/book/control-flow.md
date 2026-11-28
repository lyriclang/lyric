# Control flow

Programs make decisions and repeat work. In Lyric, control-flow constructs fall into two families depending on whether they can always produce a value:

- **Branching constructs** (`if`/`else`, `if (let ...)`, `match`) and infinite **`loop`s** can be used as **expressions** that yield a value, because every path through them either produces a result or diverges (`break`, `return`, `throw`).
- **Conditional and bounded loops** (`while`, `do ... while`, `for ... in`) are **statements**, because their condition might be false on entry or a collection might be empty—leaving no value to return.

| Construct | Role | Yields a value? | Notes |
|---|---|---|---|
| `if (cond) ... else ...` | Conditional branch | Yes (with `else`) | Symmetric literal adaptation across branches |
| `if (let pat = expr) ... else ...` | Pattern-matching branch | Yes (with `else`) | Unwraps `?T` or matches enum/tuple patterns |
| `{ stmts; tailExpr }` | Value block | Yes (in value position) | Tail expression omits `;`; stands in branches, arms, lambdas |
| `match (expr) { ... }` | Exhaustive pattern dispatch | Yes (or statement) | Compiler verifies every case is covered |
| `loop { ... }` | Infinite loop | Yes (via `break val;`) | Every `break` must agree on giving a value or not |
| `while (cond) { ... }` | Pre-test loop | No (statement) | Supports `while (let pat = expr)` and condition narrowing |
| `do { ... } while (cond);` | Post-test loop | No (statement) | Body runs at least once |
| `for (x in iter) { ... }` | Range / collection loop | No (statement) | Supports `0..n`, `0..=n`, iterables, tuple destructuring |

## `if` and `else`

In statement position, `if` runs a block when a `bool` condition holds, optionally followed by `else if` and `else`. Braces are always required around statement bodies—even for a single line—so dangling-else bugs cannot happen:

```lyric
import std.io { println };

fn classify(n: int): string {
    if (n < 0) {
        return "negative";
    } else if (n == 0) {
        return "zero";
    } else {
        return "positive";
    }
}

fn main(): void {
    println(f"{classify(-3)} {classify(0)} {classify(9)}");
}
```

```output
negative zero positive
```

When `if` stands in an expression position—such as the right-hand side of `let` or a `return`—it **must** have an `else` branch so the expression always evaluates to a value:

```lyric
import std.io { println };

fn main(): void {
    let flag = true;
    let label = if (flag) "on" else "off";

    let u: uint32 = 42;
    let a = if (flag) u else 0;
    let b = if (!flag) 0 else u;
    println(f"{label} {a} {b}");
}
```

```output
on 42 42
```

> **Tip:** Notice `if (flag) u else 0` and `if (!flag) 0 else u`. Just like binary operators, `if`/`else` and `match` arms perform **symmetric numeric literal adaptation**: an untyped literal `0` adapts to `uint32` whether it appears in the `then` or `else` arm.

In expression position, an `if` always requires an `else` branch (`LYR-PAR0036`), and both branches must produce compatible types:

```lyric,compile_fail=LYR-SEM0016
fn main(): void {
    let c = true;
    let x = if (c) 1 else "one";
    let _ = x;
}
```

```diagnostic
error[LYR-SEM0016]: incompatible branch types: 'int' vs 'string'
 --> src/main.lyr:3:27
  |
3 |     let x = if (c) 1 else "one";
  |                    -      ^^^^^ found 'string' here
  |                    |
  |                    first branch has type 'int' here
```

## Value blocks

When a branch of an `if` expression, an arm of a `match`, a `try`/`catch` expression, a `??` fallback, a `comptime` block, or a lambda body needs intermediate statements before producing its result, write a **value block**: `{ stmts; tailExpr }`.

Inside a value block, the final expression **without a trailing semicolon** becomes the value of the entire block:

```lyric
import std.io { println };

fn main(): void {
    let raw = 15;
    let clamped = if (raw > 10) {
        let excess = raw - 10;
        println(f"trimmed {excess}");
        10
    } else {
        raw
    };
    println(f"clamped={clamped}");
}
```

```output
trimmed 5
clamped=10
```

> **Note:** Putting a `;` after `10` turns the last line into an expression statement, making the block evaluate to `void` instead of `int`. Also note that value blocks live inside value-producing constructs (`if`/`else`, `match`, `try`/`catch`, `??`, lambdas, `comptime`)—a bare `{ ... }` on its own line is always a statement block.

## `if (let pat = expr)` expressions and statements

Testing whether an optional holds a value (`x != null`) or matching a single enum variant comes up constantly. `if (let pat = expr)` matches `expr` against `pat` and binds any extracted variables in the `then` branch—and unlike a `match`, lets you handle all other cases in a single `else` branch.

Even better, `if (let pat = expr) thenExpr else elseExpr` works directly in **expression position**, including with value blocks and chained `else if (let ...)`:

```lyric
import std.io { println };

enum ParseResult {
    Ok(int),
    Fallback(int),
    Invalid,
}

fn main(): void {
    let maybePort: ?int = 8080;
    let port = if (let p = maybePort) p else 80;

    let pair: ?(int, int) = (3, 7);
    let area = if (let (w, h) = pair) {
        let prod = w * h;
        prod
    } else {
        0
    };

    let primary = ParseResult.Invalid;
    let secondary = ParseResult.Fallback(42);
    let chosen = if (let .Ok(n) = primary) n
        else if (let .Fallback(n) = secondary) n
        else -1;

    println(f"port={port} area={area} chosen={chosen}");
}
```

```output
port=8080 area=21 chosen=42
```

In statement position, the `else` branch is optional:

```lyric
import std.io { println };

fn main(): void {
    let score: ?int = 95;
    if (let s = score) {
        println(f"recorded {s}");
    }
}
```

```output
recorded 95
```

## Loops: `loop`, `while`, `do ... while`, and `for`

### `loop` and breaking with a value

`loop { ... }` repeats its body forever until a `break` (or `return`/`throw`) exits it. Because the compiler knows the loop cannot finish without hitting a `break`, `loop` is an expression whose value comes from `break value;`:

```lyric
import std.io { println };

fn main(): void {
    var n = 1;
    let firstOverHundred = loop {
        n *= 3;
        if (n > 100) {
            break n;
        }
    };
    println(f"firstOverHundred={firstOverHundred}");
}
```

```output
firstOverHundred=243
```

All `break` statements targeting the same `loop` must be consistent: either every `break` gives a value (all compatible with a common type), or every `break` is plain `break;` (making the `loop` evaluate to `void`). Mixing `break;` and `break value;` is rejected (`LYR-SEM0149`), and `break value;` inside a `while` or `for` loop is rejected (`LYR-SEM0148`) because those loops can exit normally without hitting a `break`.

### `while`, `while (let ...)`, and `do ... while`

`while (cond) { ... }` checks `cond` before every iteration. Just like `if`, `while` supports `while (let pat = expr)`—ideal for draining an iterator or optional queue until it yields `null`:

```lyric
import std.io { println };

fn main(): void {
    var iter = "a,b,c".split(',');
    while (let part = iter.next()) {
        println(part);
    }
}
```

```output
a
b
c
```

When a loop body must execute at least once before testing its condition, use `do { ... } while (cond);`:

```lyric
import std.io { println };

fn main(): void {
    var countdown = 3;
    do {
        println(f"t={countdown}");
        countdown -= 1;
    } while (countdown > 0);
}
```

```output
t=3
t=2
t=1
```

### Counted and collection `for` loops

`for (x in source)` walks ranges, arrays, slices, strings' iterators, and any type implementing `Iterable`:

- `a..b` iterates from `a` up to (excluding) `b`.
- `a..=b` iterates from `a` through (including) `b`.
- `for ((a, b) in ...)` destructures tuple items directly in the loop header.

```lyric
import std.io { println };

fn main(): void {
    var halfOpen = 0;
    for (i in 0..5) {
        halfOpen += i;
    }

    var inclusive = 0;
    for (i in 0..=5) {
        inclusive += i;
    }

    for ((idx, ch) in "hi!".charIndices()) {
        println(f"{idx}:{ch}");
    }
    println(f"halfOpen={halfOpen} inclusive={inclusive}");
}
```

```output
0:h
1:i
2:!
halfOpen=10 inclusive=15
```

### `continue`, `break`, and labeled loops

Inside any loop, `continue;` skips the rest of the current iteration and moves to the next check or item, while `break;` exits the innermost loop immediately.

When working with nested loops, attach a label with `name:` before `loop`, `while`, `do`, or `for`, and pass that label to `break name;` (or `break name value;` for a `loop`) or `continue name;`:

```lyric
import std.io { println };

fn main(): void {
    let found = outer: loop {
        for (row in 1..=4) {
            for (col in 1..=4) {
                if (row * col == 6) {
                    break outer (row, col);
                }
            }
        }
        break (0, 0);
    };
    println(f"found={found}");

    var pairs = 0;
    rows: for (r in 0..3) {
        for (c in 0..3) {
            if (r == c) {
                continue rows;
            }
            pairs += 1;
        }
    }
    println(f"pairs={pairs}");
}
```

```output
found=(2, 3)
pairs=3
```

> **Note:** Loop labels in Lyric are plain identifiers followed by `:` (`outer: loop { ... }`), with no leading quote mark.

## `match` expressions and statements

`match` compares a value against a sequence of arms in order, executing the first arm whose pattern (and optional `if` guard) matches. Every `match` must be **exhaustive**—the compiler verifies that no possible value can slip through unhandled.

Arms can match literals, inclusive ranges (`1..=5`), enum variants, wildcards (`_`), and destructured values, and an arm's body can be either a single expression or a `{ ... }` value block:

```lyric
import std.io { println };

fn describeCode(code: int): string {
    return match (code) {
        200 => "OK",
        201..=299 => "Success",
        404 => "Not Found",
        n if n >= 500 && n < 600 => {
            let bucket = n / 100;
            f"Server Error ({bucket}xx)"
        },
        _ => "Other",
    };
}

fn main(): void {
    println(describeCode(200));
    println(describeCode(204));
    println(describeCode(503));
    println(describeCode(418));
}
```

```output
OK
Success
Server Error (5xx)
Other
```

Leaving out a case (such as `_` when matching an `int`) fails compilation so unhandled cases are caught immediately:

```lyric,compile_fail=LYR-SEM0050
fn label(n: int): string {
    return match (n) {
        0 => "zero",
        1 => "one",
    };
}

fn main(): void {
    let _ = label(0);
}
```

```diagnostic
error[LYR-SEM0050]: match on 'int' is not exhaustive — add a '_' or binding arm to cover the remaining values
 --> src/main.lyr:2:19
  |
2 |     return match (n) {
  |                   ^
```

`match` also works as a standalone statement when the arms perform actions returning `void`. We cover the full range of structural, or-(`|`), and type patterns in [Patterns](patterns.md).

Next, [Functions and closures](functions-and-closures.md) explores how Lyric structures reusable behavior—from `&` place parameters and arity overloading to lambdas, trailing blocks, and closures.
