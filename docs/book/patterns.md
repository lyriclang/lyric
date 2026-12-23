# Patterns

A **pattern** describes the shape of a value and lets you simultaneously test that shape and bind its inner pieces to names. Lyric checks patterns at compile time so you do not forget a variant, miss `null`, or bind conflicting types across branches.

## `match` expressions and exhaustiveness

`match` tests a value against each arm in order, from top to bottom, and evaluates the first arm whose pattern matches. When used as an expression, every arm must produce a value of the same type (or diverge with `return`, `throw`, `break`, or `continue`):

```lyric
import std.io { println };

fn classify(n: int): string {
    return match (n) {
        0 => "zero",
        1 | 2 | 3 => "small",
        4..=9 => "single digit",
        10..20 => "teens",
        k if k < 0 => f"negative ({k})",
        _ => "large",
    };
}

fn main(): void {
    for (n in [0, 2, 7, 15, -4, 42]) {
        println(f"{n}: {classify(n)}");
    }
}
```

```output
0: zero
2: small
7: single digit
15: teens
-4: negative (-4)
42: large
```

This single example shows four core pattern building blocks:

- **Literals** (`0`) match exact values.
- **Or-patterns** (`1 | 2 | 3`) match if any alternative matches. When alternatives bind variables, every alternative must bind the exact same names with the exact same types.
- **Range patterns** match inclusive (`4..=9`, `'a'..='z'`) or half-open (`10..20`) ranges on numbers and `char`.
- **Bindings and guards** (`k if k < 0`) bind the matched value to `k`, then run the `if` guard condition; if the guard is false, matching continues with the next arm.
- **Wildcard** (`_`) matches anything without binding a name.

### Exhaustiveness and `@NonExhaustive`

A `match` must cover every possible value of the scrutinee's type. For open types like `int` or `string`, you need a trailing `_` or catch-all binding. For `bool` (`true` / `false`), `?T` (`null` plus a non-null arm), tuples, and enums, the compiler proves coverage statically.

Forgetting a variant — or leaving a variant covered only by a guarded arm, since a guard can fail at run time — fails to compile with `LYR-SEM0050`:

```lyric,compile_fail=LYR-SEM0050
enum Light { Red, Yellow, Green }

fn action(light: Light): string {
    return match (light) {
        .Red => "stop",
        .Green => "go",
    };
}

fn main(): void {
    let _ = action(.Red);
}
```

> **Note:** Library authors can annotate a `pub enum` or `sealed interface` with `@NonExhaustive` (for example, `std.io.IoErrorKind`). Inside its own package, matching all existing variants is still exhaustive; outside its package, any `match` on that type must include a `_` arm so adding new variants in a future release never breaks callers.

## Destructuring structs, tuples, enums, and slices

Patterns can reach inside composite values and nest to arbitrary depth:

### Structs and tuples

A struct pattern names the type and lists the fields you care about. Writing `field = subpattern` tests the field against a nested pattern; writing `field` alone binds a local variable of that name; omitting fields ignores them:

```lyric
import std.io { println };

struct Point {
    x: int,
    y: int,
}

fn describePoint(p: Point): string {
    return match (p) {
        Point { x = 0, y = 0 } => "origin",
        Point { x = 0, y } => f"on y-axis at {y}",
        Point { x, y = 0 } => f"on x-axis at {x}",
        Point { x, y } if x == y => f"diagonal at {x}",
        _ => "elsewhere",
    };
}

fn main(): void {
    println(describePoint(Point { x = 0, y = 0 }));
    println(describePoint(Point { x = 0, y = 5 }));
    println(describePoint(Point { x = 4, y = 4 }));
    let pair = (3, "three");
    let label = match (pair) {
        (0, _) => "zero",
        (n, word) => f"{n} is {word}",
    };
    println(label);
}
```

```output
origin
on y-axis at 5
diagonal at 4
3 is three
```

A type alias is the type it names, so a pattern may be written through one: after `type Q = Point;`, `Q { x, y }` is `Point { x, y }`, and after `type C = Color;`, `C.Red` is `Color.Red`. An alias of an instance, `type OI = Opt<int>;`, names that instance only, and a pattern through it over an `Opt<string>` is refused.

### Enums and nested patterns

Enum patterns use `.Variant(a, b)` for tuple variants, `.Variant { field }` for struct variants, and `.Variant` for unit variants. You can combine or-patterns with bindings as long as every branch binds the same variables:

```lyric
import std.io { println };

enum Expr {
    Lit(int),
    Pair { left: int, right: int },
    Empty,
}

fn score(e: Expr): int {
    return match (e) {
        .Lit(n) | .Pair { left = n, right = 0 } => n,
        .Pair { left, right } => left + right,
        .Empty => 0,
    };
}

fn main(): void {
    println(f"{score(.Lit(5))} {score(.Pair { left = 9, right = 0 })} {score(.Pair { left = 2, right = 3 })} {score(.Empty)}");
}
```

```output
5 9 5 0
```

### Arrays and slices

An array or `Slice<T>` pattern matches elements by position. `..` skips any number of middle elements, and `..rest` binds the middle elements as a zero-copy `Slice<T>`:

```lyric
import std.io { println };

fn summarize(xs: Slice<int>): string {
    return match (xs) {
        [] => "empty",
        [only] => f"single {only}",
        [first, ..middle, last] => f"{first} ..({middle.length()} more).. {last}",
    };
}

fn main(): void {
    let nums = [10, 20, 30, 40];
    println(summarize(nums[..0]));
    println(summarize(nums[..1]));
    println(summarize(nums[..]));
}
```

```output
empty
single 10
10 ..(2 more).. 40
```

### Type patterns on interfaces and `Any`

When a value has an interface type (or `Any`), `name: ConcreteType` tests its runtime type and binds it narrowed to that concrete type; `_: ConcreteType` checks the type without binding:

```lyric
import std.io { println };

interface Shape {
    fn area(): float;
}

struct Circle :: Shape {
    r: float,
    fn area(): float { return 3.0 * this.r * this.r; }
}

struct Square :: Shape {
    side: float,
    fn area(): float { return this.side * this.side; }
}

fn describeShape(s: Shape): string {
    return match (s) {
        c: Circle => f"circle r={c.r}",
        _: Square => "square",
        _ => "other",
    };
}

fn main(): void {
    println(describeShape(Circle { r = 2.0 }));
    println(describeShape(Square { side = 3.0 }));
}
```

```output
circle r=2.0
square
```

## Working with optionals (`?T`)

Because `null` is only allowed in an optional type `?T`, patterns and dedicated optional operators keep absent values explicit and safe:

| Construct | Meaning |
|---|---|
| `match (opt) { null => ..., v => ... }` | Exhaustive split; `v` is narrowed to `T` |
| `opt?.member()` | Calls `member()` if non-null, otherwise evaluates to `null`; a method that returns nothing is simply called or not |
| `opt ?? fallback` | Evaluates to inner `T` if non-null, otherwise `fallback` |
| `opt!` | Unwraps `T` or **panics** (`LYR-RT0005`) if `null` |

```lyric
import std.io { println };

struct User {
    name: string,
}

fn describe(maybe: ?User): string {
    let upper = maybe?.name?.toUpper() ?? "GUEST";
    let exact = match (maybe) {
        null => "none",
        u => u.name,
    };
    return f"{upper} ({exact})";
}

fn main(): void {
    println(describe(User { name = "Ada" }));
    println(describe(null));
}
```

```output
ADA (Ada)
GUEST (none)
```

> **Warning:** Reserve `!` for invariants you have already guaranteed (for instance, immediately after checking `x != null` or inserting into a `Map`). Unwrapping `null` with `!` aborts the program (or task) with a runtime panic.

## `if (let ...)`, `while (let ...)`, and `let ... else`

When you only care about a single pattern, a full `match` is unnecessary boilerplate. Lyric provides three concise forms built around `let` patterns.

### `if (let pat = expr)` statements and expressions

`if (let pat = expr)` attempts to match `expr` against `pat` and binds its variables inside the `then` branch. Against an optional `?T`, `if (let v = opt)` binds the unwrapped `T` directly.

You can use `if (let ...)` either as a statement or as an expression with an `else` branch:

```lyric
import std.io { println };

enum Token {
    Num(int),
    Op(char),
    End,
}

fn main(): void {
    let tokens = [Token.Op('+'), Token.Num(7), Token.End];
    for (t in tokens) {
        if (let .Num(n) = t) {
            println(f"found number: {n}");
        }
    }

    let parsed: ?int = try? int.parse("21");
    let doubled = if (let n = parsed) n * 2 else 0;
    println(f"doubled = {doubled}");
}
```

```output
found number: 7
doubled = 42
```

### `while (let pat = expr)`

`while (let ...)` repeats its loop body as long as the pattern keeps matching. It is the natural way to drain a `List` with `pop()`, pull from a `Coroutine`, or read from a `Channel`:

```lyric
import std.io { println };

fn main(): void {
    let stack = List.of([1, 2, 3]);
    while (let top = stack.pop()) {
        println(f"pop {top}");
    }
}
```

```output
pop 3
pop 2
pop 1
```

### `let pat = expr else { ... }` and irrefutable `let`

`let pat = expr else { ... }` binds the pattern's variables in the *enclosing* scope when it matches, and runs the `else` block when it does not. The `else` block **must diverge** (`return`, `break`, `continue`, or `throw`), which keeps the happy path unindented:

```lyric
import std.io { println };

enum Token {
    Num(int),
    End,
}

fn tens(t: Token): int {
    let .Num(n) = t else {
        return 0;
    };
    return n * 10;
}

fn main(): void {
    let (a, b) = (4, 5);
    println(f"{tens(Token.Num(a))} {tens(.End)} {a + b}");
}
```

```output
40 0 9
```

A plain `let` statement also accepts any **irrefutable** pattern — one guaranteed to match every value of the type, such as `(a, b)` on a tuple or `Point { x, y }` on a struct. Refutable patterns in a plain `let` require `else`.

The next chapter turns to the other way a function can exit: [Errors](errors.md).
