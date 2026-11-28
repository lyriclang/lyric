# Functions and closures

Functions are the building blocks of every Lyric program. A function's signature is a strict contract: callers are checked against the declared parameter and return types, and the body is checked once against those same declarations.

In this chapter, we move from plain functions—parameters, return types, defaults, overloading, and `&` mutable place parameters—to functions as first-class values: function types, lambdas, trailing blocks, closures, and local helper functions.

## Parameters and return types

A function declares each parameter's name and type, followed by `:` and its return type. Functions that perform an action without producing a value return `void`:

```lyric
import std.io { println };

fn area(width: int, height: int): int {
    return width * height;
}

fn printArea(width: int, height: int): void {
    println(f"{width}x{height} = {area(width, height)}");
}

fn main(): void {
    printArea(3, 4);
}
```

```output
3x4 = 12
```

Every execution path in a non-`void` function must end in a `return` (or diverge via `throw` or `panic`); falling off the end of a value-returning function is caught at compile time.

## Default arguments and named calls

Parameters at the end of a parameter list may specify default values with `=`. Callers can omit defaulted parameters or pass any parameter by name (`name: value`). Positional arguments always come first, while named arguments can follow in any order:

```lyric
import std.io { println };

fn greet(name: string, greeting: string = "Hello", punctuation: string = "!"): string {
    return f"{greeting}, {name}{punctuation}";
}

fn main(): void {
    println(greet("Ada"));
    println(greet("Ada", greeting: "Hi"));
    println(greet(punctuation: ".", greeting: "Hey", name: "Bo"));
}
```

```output
Hello, Ada!
Hi, Ada!
Hey, Bo.
```

Named arguments make call sites self-documenting whenever several parameters share the same type (such as `copy(from: src, to: dst)`).

## Parameter passing: value, `&` place parameters, and classes

Value types in Lyric—integers, floats, `bool`, `char`, `struct`, `enum`, and inline arrays `T[N]`—are passed **by value**: modifying a normal parameter inside a function would not affect the caller's variable (in fact, normal parameters are immutable).

When you *want* a function to mutate a caller's variable in place, mark the parameter with **`&`** before its name (`&x: T`) and pass **`&`** at the call site (`&x`). Requiring `&` at *both* the definition and the call site ensures a reader can see at a glance when a function call may modify a variable.

| Passing form | Declaration | Call site | Who sees mutations? |
|---|---|---|---|
| Value (`x: T`) | `fn f(x: int)` | `f(n)` | Parameter is immutable; caller's variable is untouched |
| Place (`&x: T`) | `fn f(&x: int)` | `f(&n)` | Caller's variable (`var`) is mutated directly in place |
| Reference (`c: Class`) | `fn f(c: Buffer)` | `f(buf)` | `buf` and `c` refer to the same heap object |

```lyric
import std.io { println };

fn swap(&a: int, &b: int): void {
    let tmp = a;
    a = b;
    b = tmp;
}

fn main(): void {
    var left = 10;
    var right = 25;
    swap(&left, &right);
    println(f"left={left} right={right}");
}
```

```output
left=25 right=10
```

Passing a `let` binding to a `&` place parameter, or forgetting `&` at the call site, is a compile-time error:

```lyric,compile_fail=LYR-SEM0157
fn bump(&x: int): void {
    x += 1;
}

fn main(): void {
    var count = 0;
    bump(count);
}
```

```diagnostic
error[LYR-SEM0157]: parameter 'x' takes a place: hand it one with '&', so the call shows what it may write
 --> src/main.lyr:7:10
  |
7 |     bump(count);
  |          ^^^^^
```

## Overloading by arity

Two functions in the same scope may share a name **only if they take different numbers of arguments**. Call sites pick the overload strictly by argument count:

```lyric
import std.io { println };

fn area(side: int): int {
    return side * side;
}

fn area(width: int, height: int): int {
    return width * height;
}

fn main(): void {
    println(f"{area(3)} {area(3, 4)}");
}
```

```output
9 12
```

> **Note:** Lyric **never** overloads functions by parameter types. Each `(name, arity)` pair refers to at most one function, so overload resolution never depends on argument type inference. If you reference an overloaded function *without* calling it, supply an expected function type (such as `let f: fn(int, int) -> int = area;`); otherwise the compiler rejects the ambiguity (`LYR-SEM0089`).

## Functions as values and lambdas

Function types are written `fn(ParamTypes) -> ReturnType` (or `fn(ParamTypes) -> ReturnType throws ErrorType` for throwing callbacks). Named functions and anonymous **lambdas**—written `(params) => expr` or `(params) => { ... }`—are both values of function type.

When a lambda is passed where its target function type is already known, you can omit the parameter types:

```lyric
import std.io { println };

fn apply(f: fn(int) -> int, x: int): int {
    return f(x);
}

fn double(x: int): int {
    return x * 2;
}

fn main(): void {
    let addOne = (x: int) => x + 1;
    println(f"{apply(double, 21)} {apply(addOne, 1)} {apply((x) => x * x, 5)}");
}
```

```output
42 2 25
```

A lambda body can also be a value block `{ stmts; tailExpr }` or use explicit `return`:

```lyric
import std.io { println };

fn main(): void {
    let clampNonNeg = (x: int): int => {
        if (x < 0) {
            return 0;
        }
        return x;
    };
    println(f"{clampNonNeg(-5)} {clampNonNeg(5)}");
}
```

```output
0 5
```

## Trailing lambdas (blocks after a call)

When a function's last parameter is a function type, you can pass the lambda as a trailing block right after the call's parentheses—or omit the parentheses altogether if the lambda is the only argument. This makes control abstractions, tests, benchmarks, and `assert(cond) { message }` read naturally:

```lyric
import std.io { println };

fn twice(body: fn() -> void): void {
    body();
    body();
}

fn repeat(times: int, body: fn(int) -> void): void {
    for (i in 0..times) {
        body(i);
    }
}

fn main(): void {
    twice {
        println("again");
    }

    repeat(2) { round =>
        println(f"round {round}");
    }
}
```

```output
again
again
round 0
round 1
```

## Closures and capture semantics

A lambda (or local function) is a **closure**: it can reference variables from its enclosing scope. Lyric captures variables according to how they were declared:

- A **`let` binding** is captured **by value**, keeping a snapshot of that value.
- A **`var` binding** is captured **by reference** (in a shared heap cell), so mutations inside the closure and in the enclosing scope observe each other—and the variable stays alive even after the creating function returns:

```lyric
import std.io { println };

fn makeCounter(start: int): fn() -> int {
    var n = start;
    return () => {
        n += 1;
        return n;
    };
}

fn main(): void {
    let counterA = makeCounter(0);
    let counterB = makeCounter(10);
    println(f"{counterA()} {counterA()} {counterB()} {counterA()}");
}
```

```output
1 2 11 3
```

Each call to `makeCounter` allocates a fresh `n`, so `counterA` and `counterB` advance independently.

## Local helper functions and recursion

Functions can call themselves recursively, and you can also declare a **local `fn`** inside another function. A local `fn` behaves like a named closure: it can capture surrounding `let` and `var` bindings *and* call itself recursively by name, making recursive helpers clean without polluting the module's top-level namespace:

```lyric
import std.io { println };

fn sumDigits(n: int): int {
    var steps = 0;

    fn loopDigits(rest: int): int {
        if (rest == 0) {
            return 0;
        }
        steps += 1;
        return (rest % 10) + loopDigits(rest / 10);
    }

    let sum = loopDigits(n);
    println(f"steps={steps}");
    return sum;
}

fn main(): void {
    println(f"sum={sumDigits(4729)}");
}
```

```output
steps=4
sum=22
```

> **Note:** Local functions are single closures, so they cannot declare generic type parameters, default values, or variadic parameters (`LYR-PAR0060`).

## Lambdas over collections

In everyday Lyric code, most lambdas are short predicates or transforms handed to lazy iterator adapters: `iter()` walks a collection, `filter` keeps matching elements, `map` transforms each item, and `collect` materializes the result:

```lyric
import std.io { println };

fn main(): void {
    let numbers = [1, 2, 3, 4, 5, 6];
    let tens = numbers.iter()
        .filter((x) => x % 2 == 0)
        .map((x) => x * 10)
        .collect<List<int>>();
    println(f"{tens}");
}
```

```output
[20, 40, 60]
```

Nothing allocates an intermediate list during `filter` and `map`—each element flows one by one through the pipeline until `collect` builds the final `List<int>`.

Next, in [Structs, classes and enums](structs-classes-enums.md), we give values their own structure and attach methods directly to types.
