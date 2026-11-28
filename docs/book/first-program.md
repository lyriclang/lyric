# A first program

The best way to get comfortable with a language is to build something complete enough to exercise its core ideas. In this chapter, we will build a small command-line **expression calculator**: it parses lines like `6 * 7`, evaluates them, reports invalid input cleanly using typed errors, prints formatted results, and verifies its own behavior with tests.

Along the way, you will see how Lyric handles bindings (`let` and `var`), functions, `enum` and `struct` types, `match` expressions, explicit error propagation with `throws` and `try`, standard library helpers, and interactive standard input.

## Bindings: `let` and `var`

Start with a minimal calculation. `let` introduces an immutable binding whose value cannot be reassigned, and an **f-string** (`f"..."`) embeds expressions inside `{...}`:

```lyric
import std.io { println };

fn main(): void {
    let answer = 6 * 7;
    println(f"6 * 7 = {answer}");
}
```

```output
6 * 7 = 42
```

Notice we did not have to write `: int` on `answer` — Lyric infers its type from `6 * 7`. Because `answer` is bound with `let`, attempting to reassign it is a compile-time error. When a variable genuinely needs to change over time — such as an accumulator in a loop — declare it with `var`:

```lyric
import std.io { println };

fn main(): void {
    var total = 0;
    for (n in 1..5) {
        total += n;
    }
    println(f"1 + 2 + 3 + 4 = {total}");
}
```

```output
1 + 2 + 3 + 4 = 10
```

Here `1..5` is a half-open range covering `1`, `2`, `3`, and `4`, stopping before `5`.

| Keyword | Reassignable? | Mutating methods / element writes? | When to use |
|---|---|---|---|
| `let` | No | No (on value types such as scalars, structs, and arrays) | Default choice for almost every binding |
| `var` | Yes (`x = ...`) | Yes (e.g. `total += n`, `scores[0] = 5`) | Loop counters, accumulators, and mutable local state |

> **Tip:** Prefer `let` everywhere unless you actually reassign or mutate the variable. If you mark a local `var` and never mutate it, the compiler will politely suggest changing it to `let` (and `lyric fix` can do it for you).

## Functions

A calculator needs reusable operations. A function declares the types of its parameters and its return type after `:`. A function that performs an action without returning a value declares `: void`:

```lyric
import std.io { println };

fn add(a: int, b: int): int {
    return a + b;
}

fn main(): void {
    println(add(2, 3));
}
```

```output
5
```

Every execution path in a function returning a non-`void` type must produce a value via `return` — the compiler checks all branches statically so you can never accidentally fall off the end of a function.

## Modeling operators with `enum` and `match`

Our calculator supports four arithmetic operators: `+`, `-`, `*`, and `/`. Rather than passing raw characters or magic numbers around, we define an **enum** whose variants name the exact four possibilities, and use `match` to handle each variant:

```lyric
import std.io { println };

enum Op { Add, Sub, Mul, Div }

fn apply(op: Op, a: int, b: int): int {
    return match (op) {
        .Add => a + b,
        .Sub => a - b,
        .Mul => a * b,
        .Div => a / b,
    };
}

fn main(): void {
    println(apply(Op.Mul, 6, 7));
    println(apply(.Sub, 6, 7));
}
```

```output
42
-1
```

Two details stand out here:

1. **`match` is exhaustive.** If you omit `.Div`, the compiler refuses to build and tells you which case is missing.
2. **Shorthand variants.** When the compiler already knows the enum type from context — inside `match (op)` or when calling `apply(.Sub, 6, 7)` — you can write `.Sub` instead of `Op.Sub`.

## Grouping an expression with `struct`

A parsed line has three parts: a left integer, an operator, and a right integer. A **struct** bundles those fields into a single value, constructed by naming each field inside `{ ... }`:

```lyric
import std.io { println };

enum Op { Add, Sub, Mul, Div }

struct Expr {
    left: int,
    op: Op,
    right: int,
}

fn main(): void {
    let e = Expr { left = 6, op = .Mul, right = 7 };
    println(f"{e.left} and {e.right}");
}
```

```output
6 and 7
```

## Handling errors explicitly

Real user input is messy: someone might type `2 ^ 8` (an unknown operator), `seven` (not enough tokens or not a number), or `1 / 0` (division by zero). Instead of crashing or returning sentinel values like `-1`, Lyric functions declare the errors they can throw in their signature using `throws`.

An error type is any struct, class, or enum conforming to `Error` using `:: Error`. A type conforming to `Error` implements `fn message(): string`:

```lyric
import std.io { println };

enum Op { Add, Sub, Mul, Div }

struct CalcError :: Error {
    text: string,

    fn message(): string {
        return this.text;
    }
}

fn opOf(word: StringView): Op throws CalcError {
    if (word == "+") { return .Add; }
    if (word == "-") { return .Sub; }
    if (word == "*") { return .Mul; }
    if (word == "/") { return .Div; }
    throw CalcError { text = f"unknown operator '{word}'" };
}

fn main(): void {
    try {
        let _ = opOf("*");
        println("parsed *");
        let _ = opOf("^");
    } catch (err) {
        println(f"error: {err.message()}");
    }
}
```

```output
parsed *
error: unknown operator '^'
```

When you call a throwing function *outside* a `try { ... } catch` block, Lyric requires you to mark the call with `try` so error propagation is always visible at the call site. Forgetting `try` is a compile-time error:

```lyric,compile_fail=LYR-SEM0138
import std.core { ParseError };

fn twice(text: string): int throws ParseError {
    return int.parse(text) * 2;
}

fn main(): void throws ParseError {
    let _ = try twice("21");
}
```

```diagnostic
error[LYR-SEM0138]: the call to 'parse' throws 'ParseError' — mark it 'try', so the propagation is seen where it happens
 --> src/main.lyr:4:12
  |
4 |     return int.parse(text) * 2;
  |            ^^^^^^^^^^^^^^^
```

`main` marks its call to `twice`, but `twice` forgot `try` before `int.parse(text)`. Adding `try` makes the propagation explicit, and the program compiles and runs:

```lyric
import std.core { ParseError };
import std.io { println };

fn twice(text: string): int throws ParseError {
    return try int.parse(text) * 2;
}

fn main(): void throws ParseError {
    println(try twice("21"));
}
```

```output
42
```

> **Note:** Inside a `try { ... } catch (err) { ... }` block, throwing calls do not need individual `try` keywords because the surrounding `try` block catches any error they throw. You can also use `try? expr` to turn an error into `null` (returning `?T`) or `try! expr` when an error should panic. See [Errors](errors.md) for the full picture.

| Form | Meaning |
|---|---|
| `try call()` | Propagate any thrown error to the enclosing `throws` function |
| `try { ... } catch (e) { ... }` | Catch and handle errors locally |
| `try? call()` | Convert a thrown error into `null` (produces `?T`) |
| `try! call()` | Panic at run time if `call()` throws |

## Putting the calculator together

Now we can assemble parsing, evaluation, and error handling into one clean program and test it against four sample lines:

```lyric
import std.core { ParseError };
import std.io { println };

enum Op { Add, Sub, Mul, Div }

struct Expr {
    left: int,
    op: Op,
    right: int,
}

struct CalcError :: Error {
    text: string,

    fn message(): string {
        return this.text;
    }
}

fn opOf(word: StringView): Op throws CalcError {
    if (word == "+") { return .Add; }
    if (word == "-") { return .Sub; }
    if (word == "*") { return .Mul; }
    if (word == "/") { return .Div; }
    throw CalcError { text = f"unknown operator '{word}'" };
}

fn parse(line: string): Expr throws [CalcError, ParseError] {
    let words = line.trim().split(' ').toArray();
    if (words.length() != 3) {
        throw CalcError { text = "write: number operator number" };
    }
    return Expr {
        left = try int.parse(words[0]),
        op = try opOf(words[1]),
        right = try int.parse(words[2]),
    };
}

fn eval(e: Expr): int throws CalcError {
    return match (e.op) {
        .Add => e.left + e.right,
        .Sub => e.left - e.right,
        .Mul => e.left * e.right,
        .Div => if (e.right == 0) {
            throw CalcError { text = "division by zero" };
        } else {
            e.left / e.right
        },
    };
}

fn main(): void {
    for (line in ["6 * 7", "1 / 0", "2 ^ 8", "seven"]) {
        try {
            let e = parse(line);
            println(f"{line} = {eval(e)}");
        } catch (err) {
            println(f"{line}: {err.message()}");
        }
    }
}
```

```output
6 * 7 = 42
1 / 0: division by zero
2 ^ 8: unknown operator '^'
seven: write: number operator number
```

Notice how `parse` declares `throws [CalcError, ParseError]` because it can fail with either `opOf`'s `CalcError` or `int.parse`'s `ParseError`. In `eval`, `throw` acts as an expression of type `never` inside the `.Div` arm's `if` branch.

## Where standard library functions live

You might wonder why `line.trim()` and `line.split(' ')` work without importing `std.string`, while [`println`](../std/io/) needed `import std.io { println };`.

In Lyric, methods describing a value's own representation (`length()`, `isEmpty()`, `chars()`, `bytes()`) live directly on the type. Higher-level operations live in topic modules: text helpers in `std.string`, math functions in `std.math`, and collections in `std.collections`. The prelude automatically brings string and iterator extension methods into scope everywhere, whereas free math functions from `std.math` and I/O functions from [`std.io`](../std/io/) are imported explicitly by name:

```lyric
import std.io { println };
import std.math { clamp, pow };

fn main(): void {
    let line = "  6 * 7  ";
    println(f"{line.trim()} | len={line.length()} | star={line.find("*")!}");
    println(f"{clamp(12, 0, 10)} {pow(2, 10)}");
}
```

```output
6 * 7 | len=9 | star=4
10 1024
```

Here `find` returns `?int` — the byte index of `"*"` or `null` if missing — and `!` unwraps it when we know it is present.

## Testing and formatting

Before moving on, it is good practice to format your code and add unit tests using `@Test` and `std.test`. Put `@Test` functions in `src/main.lyr` or in `tests/` and run `lyric test`:

```lyric
import std.io { println };
import std.test { assertEq };

fn add(a: int, b: int): int {
    return a + b;
}

@Test
fn addsTwoNumbers() {
    assertEq(add(6, 7), 13);
}

fn main(): void {
    println(f"6 + 7 = {add(6, 7)}");
}
```

```output
6 + 7 = 13
```

Run `lyric fmt` to apply canonical formatting and `lyric test` to execute every `@Test` in the package:

```sh
lyric fmt
lyric test
```

## Reading interactive input

To turn the calculator into an interactive program that reads lines typed by the user until EOF, swap the test array for `stdin().lines()` from [`std.io`](../std/io/). Reading from standard input can fail with `IoError`, so the loop marks `try stdin().lines()`:

```lyric,no_run
import std.io { println, stdin, IoError };

fn main(): void throws IoError {
    for (line in try stdin().lines()) {
        println(f"read: {line}");
    }
}
```

Put your `parse` and `eval` calls inside that loop and run `lyric run`:

```text
$ lyric run
6 * 7
6 * 7 = 42
```

Now that you have built and run a real Lyric program, the next chapter, [Values and types](values-and-types.md), dives into Lyric's complete type tower — numbers, text, optionals, arrays, slices, tuples, and conversions.
