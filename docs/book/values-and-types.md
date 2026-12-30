# Values and types

Every value in Lyric has a type known at compile time. Most of the time, the compiler infers a local binding's type from its initializer; you write `: Type` when you want to state your intent explicitly or when an expression—like `null` or `[]`—needs context to pick a concrete type.

This chapter introduces Lyric's fundamental types: bindings and compile-time constants, the complete numeric tower, text and characters, optional values, arrays, inline arrays, slices, tuples, and explicit conversions.

## Bindings and constants

Lyric has three kinds of binding: `let`, `var` and `const`.

| Construct | Mutable? | Evaluated when? | Typical use |
|---|---|---|---|
| `let x = expr;` | No | Run time | Default local and module-level values |
| `var x = expr;` | Yes | Run time | Counters, accumulators, and mutable locals |
| `const x = expr;` | No | While compiling | Limits, sizes, lookup tables, array lengths |

```lyric
import std.io { println };

const tableSize = square(8);

fn square(n: int): int {
    return n * n;
}

fn main(): void {
    let limit = 10;
    var count = 0;
    count += limit;
    println(f"{limit} {count} {tableSize}");
}
```

```output
10 10 64
```

### `const`

The whole initializer of a `const` runs while compiling, without a written `comptime`, under the same rules: no input or output, and a value the program can hold as a literal. A panic or a call that cannot run is an error at the `const`.

A `const` stands at the top of a module, in the body of a type, in an interface, or in a block. At the top of a module and in a type it has no order: it may name a constant declared further down or in another module. In a block it is bound from its statement on, as `let` is. Constants that depend on each other in a circle are an error that names the circle. A `const` reads no `let` and no `static let`, and nothing assigns to it. No variable stands for it in the built program: each read is the value, so writing through an array read from a `const` changes a copy of your own, never the constant.

```lyric
import std.io { println };

const total = part * 2;
const part = 21;

interface Sized {
    const size: int;
}

struct Frame :: [Sized] {
    var id: int,
    const size = 4;
    const cells = Frame.size * Frame.size;
}

fn bytes<T :: [Sized]>(): int {
    const doubled = T.size * 2;
    return doubled;
}

fn describe(n: int): string {
    return match (n) {
        Frame.size => "one frame",
        Frame.cells => "a square",
        _ => "something else",
    };
}

fn main(): void {
    let buffer: int[Frame.size] = [1, 2, 3, 4];
    println(f"{total} {bytes<Frame>()} {buffer.length()} {describe(16)}");
}
```

```output
42 8 4 a square
```

- In a generic function, a `const` whose value names a type parameter is computed once for each instance — also one that stands behind an `if` that returns before it, so it must be computable for every instance the program makes. `sizeOf<T>()` cannot be used there yet: it describes memory, which the evaluation does not have.
- A `match` compares against a qualified name of a constant, such as `Frame.size`. A bare name in a pattern always binds a new variable.
- A `const` of a number, a `bool`, a `char` or a `string` can be a pattern. A `match` that tests only constants still needs `_`.
- A `const` can be the length of an inline array, `T[size]`. The name means what it means in an expression at that place; a nearer name that is no constant is an error. Its value may come from any code the compiler can run. A constant whose value depends on a length that names it is an error, which names the circle.
- Reading an element or a field of a `const`, its `length()` and a `for` over it copy nothing: its arrays are part of the program. Used as a whole value, a `const` gives a new array, as a literal does.
- `const` is not a reserved word: a variable or function of that name keeps working.

> **Note:** Pure literal expressions—such as `64 * 1024`—are folded at compile time without needing `comptime` and adapt smoothly to the numeric type that expects them, as you will see next.

## Numbers

Lyric's default integer type is `int` (a 64-bit signed integer, also known by its alias `int64`), and its default floating-point type is `float` (a 64-bit IEEE 754 float, alias `float64`). Whole-number literals default to `int`, while literals with a decimal point or exponent default to `float`:

```lyric
import std.io { println };

fn main(): void {
    let answer = 42;
    let ratio = 7.0 / 2.0;
    println(f"{answer} {ratio} {0.1 + 0.2}");
    println(f"{int.max}");
}
```

```output
42 3.5 0.30000000000000004
9223372036854775807
```

Like other IEEE 754 languages, `0.1 + 0.2` prints `0.30000000000000004` because Lyric formats floats using the shortest decimal representation that round-trips back to the exact same bits.

Integer division truncates toward zero, and `%` keeps the sign of the left operand. Numeric literals accept `_` digit separators as well as hexadecimal (`0x`), octal (`0o`), and binary (`0b`) prefixes:

```lyric
import std.io { println };

fn main(): void {
    println(f"{7 / 2} {-7 / 2} {7 % 3} {-7 % 3}");
    println(f"{1_000_000} {0xff} {0o755} {0b1010} {1e3}");
}
```

```output
3 -3 1 -1
1000000 255 493 10 1000.0
```

### The numeric tower

Alongside `int` and `float`, Lyric provides fixed-width signed integers, unsigned integers, and 32-bit floats:

| Type | Alias | Width | Range | Literal Suffix |
|---|---|---|---|---|
| `int8` | — | 8-bit signed | `-128` to `127` | `i8` (e.g. `3i8`) |
| `int16` | — | 16-bit signed | `-32768` to `32767` | `i16` |
| `int32` | — | 32-bit signed | `-2147483648` to `2147483647` | `i32` |
| `int` | `int64` | 64-bit signed | `-9223372036854775808` to `9223372036854775807` | `i64` |
| `uint8` | — | 8-bit unsigned | `0` to `255` | `u8` (e.g. `200u8`) |
| `uint16` | — | 16-bit unsigned | `0` to `65535` | `u16` |
| `uint32` | — | 32-bit unsigned | `0` to `4294967295` | `u32` |
| `uint` | `uint64` | 64-bit unsigned | `0` to `18446744073709551615` | `u64` |
| `float32` | — | 32-bit float | IEEE 754 single precision | `f32` (e.g. `1.5f32`) |
| `float` | `float64` | 64-bit float | IEEE 754 double precision | `f64` |

Every numeric type carries static bounds and constants such as `int8.min`, `int8.max`, `uint8.max`, `float.infinity`, and `float.nan`:

```lyric
import std.io { println };

fn main(): void {
    let small: int8 = 100;
    let byte = 200u8;
    let half = 1.5f32;
    println(f"{small} {byte} {half} | {int8.min}..={int8.max}");
}
```

```output
100 200 1.5 | -128..=127
```

### Checked, wrapping, and saturating arithmetic

Silent integer wraparound is a classic source of security bugs and hard-to-spot logic errors. In Lyric, `+`, `-`, `*`, `/`, and `%` stay within the operand's type and **check for overflow and division by zero in every build profile** (`debug` and `release`). If a result does not fit, the program panics rather than silently wrapping:

```lyric,should_panic=LYR-RT0002
import std.io { println };

fn main(): void {
    let big: int8 = 127;
    println(f"{big + 1}");
}
```

```text
panic [LYR-RT0002]: arithmetic overflow in '+'
```

Dividing or taking the remainder by zero also panics cleanly with `LYR-RT0001`:

```lyric,should_panic=LYR-RT0001
import std.io { println };

fn main(): void {
    let zero = 0;
    println(f"{10 / zero}");
}
```

```text
panic [LYR-RT0001]: division by zero
```

When you *want* modular wraparound (for hashes, ring buffers, or bit manipulation), saturating bounds (for audio or pixel clamping), or optional checked results (to handle overflow without panicking), ask for it explicitly:

- **Wrapping operators**: `+%`, `-%`, `*%` (and `wrappingAdd`, `wrappingSub`, `wrappingMul`, `wrappingDiv`, `wrappingRem` in `std.math`).
- **Saturating functions**: `saturatingAdd`, `saturatingSub`, `saturatingMul` in `std.math` clamp at `min` or `max`.
- **Checked optional functions**: `checkedAdd`, `checkedSub`, `checkedMul`, `checkedDiv`, `checkedRem` in `std.math` return `?T` (`null` on overflow or zero divisor).

```lyric
import std.io { println };
import std.math { checkedAdd, saturatingAdd };

fn main(): void {
    let b: uint8 = 250;
    let wrapped = b +% 10;
    let clamped = saturatingAdd(b, 10);
    let maybe = checkedAdd(b, 10);
    println(f"wrap={wrapped} sat={clamped} checked={maybe ?? 0}");
}
```

```output
wrap=4 sat=255 checked=0
```

### `min`, `max` and `fma` on floats

`std.math`'s `min` and `max`, and the iterators' `min()` and `max()`, give the same result for
floats in any order: NaN when either value is NaN, and `-0.0` counts as less than `0.0`. This holds
in every build.

A NaN passes through `min` and `max`, so neither replaces one with a default. Code that needs that
tests for it first, with `isNan`:

```lyric
import std.io { println };
import std.math { max };

fn atLeast(x: float): float {
    return if (x.isNan()) 0.25 else max(0.25, x);
}

fn main(): void {
    println(f"{atLeast(float.nan)} {atLeast(2.5)}");
}
```

```output
0.25 2.5
```

`fma(a, b, c)` is `a * b + c` with a single rounding, the same on every target. Where the processor
the program is built for has no fused multiply-add instruction — the default on x86-64 — it is
computed in software and is many times slower than writing `a * b + c`.

### `@Float`: how float arithmetic may be computed

Float arithmetic is computed as it is written: `a + b + c` is `(a + b) + c`, `a * b + c` rounds
twice, and the same program gives the same bits on every Tier 1 target. A function whose numbers may
be computed otherwise says so:

```lyric
@Float { .reassociate, .fuse }
fn dot(a: float[], b: float[]): float {
    var sum = 0.0;
    for (i in 0..a.length()) {
        sum += a[i] * b[i];
    }
    return sum;
}
```

| Permission | What may happen |
|---|---|
| `.reassociate` | a chain of operations is grouped and ordered anew; a loop that sums can take several elements at a time |
| `.fuse` | a multiplication and the addition of its result become one operation that rounds once |
| `.reciprocal` | a division becomes a multiplication with the divisor's reciprocal |

The permissions cover what is **written in the function**, its lambdas with it, the operators on
`std.simd`'s vectors too. A function it calls computes as that one permits, and what it returns is
not rewritten. So a fast reduction of your own carries `@Float` on your function; calling one of
`std`'s under it changes nothing inside `std`.

No permission assumes there is no NaN and no infinity, and none ignores the sign of a zero, so
`isNan` and `min` answer as they always do. A permission permits and requires nothing: a C compiler
other than the one Lyric brings may compute exactly, and `comptime` always does.

`.fuse` alone does not speed up a sum in a loop, since each step still waits for the one before; the
compiler warns (`fuse-without-reassociate`).

A profile with `fastMath = true` gives every function of your package the three permissions.
`@Float { .exact }` keeps one out, for a function whose result has to be the same everywhere:

```lyric
@Float { .exact }
fn checksum(xs: float[]): float {
    var sum = 0.0;
    for (x in xs) {
        sum += x;
    }
    return sum;
}
```

### Pure constant folding and symmetric literal adaptation

Unsuffixed numeric literals—and pure expressions built solely out of literals—do not lock themselves prematurely to `int` or `float`. Instead, Lyric adapts them to the surrounding type context:

- **Target typing**: `let size: uint64 = 64 * 1024;` folds `64 * 1024` at compile time and checks that `65536` fits into `uint64` (`uint`).
- **Symmetric binary & generic adaptation**: In `max(0.0, x)` where `x` is a `float32`, or `u + 1` where `u` is a `uint8`, the untyped literal `0.0` or `1` adapts to the known operand's type regardless of whether the literal stands on the left or right.

```lyric
import std.io { println };
import std.math { max };

fn main(): void {
    let size: uint64 = 64 * 1024;
    let x: float32 = -2.5;
    let floored = max(0.0, x);
    let u: uint8 = 40;
    println(f"{size} {floored} {1 + u}");
}
```

```output
65536 0.0 41
```

> **Tip:** Because `0.0` and `1` adapt symmetrically to `x` and `u`, you rarely need noisy literal suffixes in arithmetic or generic calls like `clamp(u, 0, 100)`.

## Booleans, characters, and text

### `bool`

A `bool` holds `true` or `false`. The operators `&&`, `||`, and `!` combine truth values, with `&&` and `||` short-circuiting so the right side is only evaluated when needed.

### `char`

A `char` is a single Unicode scalar value written in single quotes (`'a'`, `'é'`, `'\n'`). A `char` is *not* an integer—you cannot add two characters together—but it converts explicitly to and from its 32-bit code point (`uint32`), and `char.fromUint32` validates untrusted code points safely:

```lyric
import std.io { println };

fn main(): void {
    let e = 'é';
    let valid = char.fromUint32(0x1F680u32);
    let surrogate = char.fromUint32(0xD800u32);
    println(f"{e} {e as uint32} {65u32 as char} {valid ?? '?'} {surrogate ?? '?'}");
}
```

```output
é 233 A 🚀 ?
```

### `string` and f-strings

A `string` is immutable UTF-8 text. `length()` returns its size in **bytes** in constant time, whereas `chars()` iterates over decoded Unicode scalar values:

```lyric
import std.io { println };

fn main(): void {
    let word = "héllo";
    println(f"bytes={word.length()} chars={word.chars().count()} upper={word.toUpper()}");
    println(f"{word.contains("ll")} {word.replace("h", "j")}");
}
```

```output
bytes=6 chars=5 upper=HÉLLO
true jéllo
```

When passing substrings or reading text without allocating a copy, Lyric functions often take `StringView` (for example `int.parse(s: StringView)`). Every `string` automatically converts to a `StringView` where one is expected.

An **f-string** (`f"..."`) interpolates expressions inside `{...}` and validates format specifiers at compile time. After a `:`, specify precision (`.2f`), alignment and width (`>5`, `<5`, `^5`, `05`), grouping (`,`), base (`b`, `o`, `x`, `X`), or debug formatting (`?`):

```lyric
import std.io { println };

fn main(): void {
    let pi = 3.14159;
    println(f"[{pi:.2f}] [{42:>5}] [{42:<5}] [{255:#x}] [{12345:,}]");
}
```

```output
[3.14] [   42] [42   ] [0xff] [12,345]
```

## Optional values: `?T`

In many languages, any variable or pointer can silently be null, causing crashes far from the source. In Lyric, a plain type like `int` or `string` can **never** be `null`. A value that might be absent must use an **optional type**, written `?T` (such as `?int` or `?string`).

Lyric gives you four ergonomic ways to work with `?T`:

1. **`??` (null-coalescing)**: supplies a fallback value when the optional is `null`.
2. **`if (x != null)` narrowing**: inside the non-null branch, the compiler narrows `x` to `T` so you can call `T`'s methods directly.
3. **`if (let v = x)`**: binds `v` of type `T` only when `x` is present (covered in depth in [Control flow](control-flow.md)).
4. **`?.` and `!`**: `?.` chains a method call only when present (evaluating to `null` otherwise), while `!` unwraps the value and panics if it is `null`. A call of a method that returns nothing
   works too: `logger?.flush();` calls it when there is a logger.

```lyric
import std.io { println };

fn describe(name: ?string): string {
    if (name != null) {
        return f"{name} ({name.length()} bytes)";
    }
    return "no name";
}

fn main(): void {
    let missing: ?int = null;
    let present: ?int = 4;
    let greeting: ?string = "Ada";
    println(f"{missing ?? 0} {present ?? 0}");
    println(describe(greeting));
    println(describe(null));
    println(f"{greeting?.toUpper() ?? "-"}");
}
```

```output
0 4
Ada (3 bytes)
no name
ADA
```

Only use `!` when an invariant guarantees the optional cannot be `null`; unwrapping `null` panics immediately with `LYR-RT0004`:

```lyric,should_panic=LYR-RT0004
import std.io { println };

fn main(): void {
    let empty: ?int = null;
    println(f"{empty!}");
}
```

```text
panic [LYR-RT0004]: unwrapped a null value
```

## Arrays, inline arrays, slices, and tuples

### Heap arrays: `T[]`

An array `T[]` holds an ordered sequence of values of one type on the heap, indexed from `0`. A `let` array binding keeps its elements immutable; a `var` binding allows element assignment (`scores[0] = 5`). Use `[val] * n` to allocate an array of `n` elements initialized from `val`:

```lyric
import std.io { println };

fn main(): void {
    var scores = [3, 1, 2];
    scores[0] = 5;
    let zeros = [0] * 4;
    println(f"{scores} len={scores.length()} last={scores[^1]}");
    println(f"{zeros}");
}
```

```output
[5, 1, 2] len=3 last=2
[0, 0, 0, 0]
```

Notice `scores[^1]`, which indexes from the end (`scores.length() - 1`). Reading or writing an out-of-bounds index panics cleanly with `LYR-RT0003`:

```lyric,should_panic=LYR-RT0003
import std.io { println };

fn main(): void {
    let xs = [10, 20, 30];
    println(f"{xs[5]}");
}
```

```text
panic [LYR-RT0003]: index 5 out of bounds for length 3
```

Heap arrays have a fixed length once created. When you need a dynamically growable list, use `List<T>` (covered in [Collections and iterators](collections.md)).

### Inline arrays: `T[N]`

When the length is a compile-time constant and you want fixed-size storage laid out inline (on the stack or directly inside a struct without a separate heap allocation), use an **inline array** `T[N]`. Unlike `T[]`, assigning or passing a `T[N]` copies its elements by value:

```lyric
import std.io { println };

fn main(): void {
    var a: int[3] = [1, 2, 3];
    let b = a;
    a[0] = 99;
    println(f"a={a[0]} b={b[0]} len={a.length()}");
}
```

```output
a=99 b=1 len=3
```

A `T[N]` is also filled by `[x] * n` when the count is fixed when the program is compiled: a number, a `const` or arithmetic over them. `let cells: int[depth * 2] = [0] * (depth * 2);` is one value on the stack.

### Slices: `Slice<T>`

A **`Slice<T>`** is a borrowed, non-owning view over a contiguous range of elements inside an array (`T[]`), another slice, or a heap-allocated inline array. Take a slice using range indexing (`xs[a..b]`, `xs[..n]`, `xs[n..]`, or `xs[..]`) without copying elements:

```lyric
import std.io { println };

fn sum(view: Slice<int>): int {
    var total = 0;
    for (x in view) {
        total += x;
    }
    return total;
}

fn main(): void {
    let nums = [10, 20, 30, 40, 50];
    let middle = nums[1..4];
    println(f"{middle} sum={sum(middle)} all={sum(nums[..])}");
}
```

```output
[20, 30, 40] sum=90 all=150
```

### Tuples (positional and named)

A **tuple** groups two or more values of potentially different types without declaring a struct. Access elements positionally with `.0`, `.1`, … or destructure them with `let (a, b) = ...`.

When you want field names for clarity—such as a coordinate pair or a function's multi-value return—you can label tuple elements in the type (`(x: int, y: int)`) and read them by name (`p.x`, `p.y`) as well as by index:

```lyric
import std.io { println };

fn bounds(xs: Slice<int>): (min: int, max: int) {
    var lo = xs[0];
    var hi = xs[0];
    for (x in xs) {
        if (x < lo) { lo = x; }
        if (x > hi) { hi = x; }
    }
    return (lo, hi);
}

fn main(): void {
    let pair = (1, "one");
    let (number, word) = pair;
    println(f"{pair.0} {pair.1} | {number} {word}");

    let b = bounds([8, 3, 14, 5][..]);
    println(f"min={b.min} max={b.max}");
}
```

```output
1 one | 1 one
min=3 max=14
```

## Conversions and parsing

Lyric follows a strict but predictable conversion model:

1. **Lossless widening is implicit** at assignment, argument, and return sites: a narrower integer widens to any integer type whose range contains it (`int8 -> int16 -> int32 -> int`, `uint8 -> uint16 -> uint32 -> uint`, and unsigned into strictly wider signed such as `uint8 -> int16` or `uint32 -> int`), and `float32` widens to `float`.
2. **Everything else requires an explicit conversion.** Integers never silently convert to floats (because large 64-bit integers lose precision in `float`), floats never silently truncate to integers, and narrower/unsigned conversions are never implicit.

Trying to assign an `int` to a `float` without a cast fails with [`LYR-SEM0001`](../diagnostics/LYR-SEM0001/):

```lyric,compile_fail=LYR-SEM0001
fn main(): void {
    let count = 3;
    let half: float = count / 2;
    let _ = half;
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

Use `as` when you want a direct cast (knowing floats truncate toward zero and narrowing integers keep low bits), `T.exact(v)` when you want `null` on out-of-range values, `T.clamping(v)` to clamp to `T.min`..`T.max`, and `try? T.parse(s)` when reading text that might be malformed:

```lyric
import std.io { println };

fn main(): void {
    let count = 3;
    let half = count as float / 2.0;
    let ok = try? int.parse("42");
    let bad = try? int.parse("nope");
    println(f"{half} {3.9 as int} {-3.9 as int} {300 as uint8}");
    println(f"exact={uint8.exact(300) ?? 0} clamp={uint8.clamping(300)}");
    println(f"parse={ok ?? -1} bad={bad ?? -1}");
}
```

```output
1.5 3 -3 44
exact=0 clamp=255
parse=42 bad=-1
```

Next, let's look at how Lyric steers execution and builds values out of branches and loops in [Control flow](control-flow.md).
