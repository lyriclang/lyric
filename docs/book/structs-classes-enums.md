# Structs, classes and enums

A program's own types give its values a shape and its methods a home. Lyric offers three user-defined type kinds: a **struct** models a plain value copied when passed around, a **class** models an object on the heap with a shared identity, and an **enum** models a choice among a fixed set of variants. Each can carry fields (or variant payloads) and methods.

## Choosing between struct, class and enum

Start from *how the data should behave* when you assign it to a new variable or pass it to a function:

| Feature | `struct` | `class` | `enum` |
|---|---|---|---|
| **Semantics** | Value (copied on assign / call) | Reference (GC heap identity) | Value (tagged union) |
| **Storage** | Stack / inline friendly | Heap-allocated object | Inline tag + payload |
| **Sharing** | Independent copies | Shared across every binding | Independent copies |
| **Mutating `this` in a method** | Requires `mut fn` + `var` receiver | Allowed directly inside `fn` on `var` fields | Requires `mut fn` + `var` receiver |
| **Immutable `let` binding** | Freezes the value and all its fields | Fixes which object it points to; `var` fields can still change | Freezes the value |
| **Copy-update syntax** | `p with { y = 7 }` | Not applicable (mutate or construct) | Not applicable |
| **Best for** | Coordinates, dates, config records, small values | Accounts, sockets, caches, graphs, mutable state | Tokens, AST nodes, states, errors, `Result` |

> **Note:** When in doubt, reach for a `struct` or an `enum`. Value types are cheap to copy, easy to reason about, and cannot be mutated behind your back through an alias. Use a `class` when sharing one mutable identity across multiple places is the point.

## Structs

A `struct` groups named fields. You construct one by writing the type's name and its fields in braces; any field with a default value can be omitted:

```lyric
import std.io { println };

struct Point {
    x: int,
    y: int = 0,
}

fn main(): void {
    let p = Point { x = 3, y = 4 };
    let q = Point { x = 5 };
    println(f"{p.x} {p.y} {q.y}");
}
```

```output
3 4 0
```

Fields are read-only by default. Only fields declared with `var` can be mutated, and only through a mutable (`var`) binding. When you want a slightly modified copy of an immutable struct, `with` builds a new value with the listed fields replaced and leaves the original untouched:

```lyric
import std.io { println };

struct Point {
    x: int,
    y: int,
}

fn main(): void {
    let p = Point { x = 1, y = 2 };
    let q = p with { y = 7 };
    println(f"{p.y} {q.y}");
}
```

```output
2 7
```

### Methods, `mut fn`, and constructors

Functions declared inside a type are its **methods**. Inside an instance method, `this` refers to the value it was called on:

- A plain `fn` reads `this` without modifying it and can be called on `let` or `var` bindings.
- A `mut fn` is allowed to mutate `var` fields on `this` (or replace `this` as a whole) and can only be called on a mutable place, such as a `var` variable.
- A `static fn` belongs to the type itself rather than an instance and has no `this` — the idiomatic place for constructors and factory functions.

```lyric
import std.io { println };

struct Counter {
    var count: int,

    static fn starting(at: int): Counter {
        return Counter { count = at };
    }

    fn doubled(): int {
        return this.count * 2;
    }

    mut fn add(n: int): void {
        this.count += n;
    }
}

fn main(): void {
    var c = Counter.starting(at: 1);
    c.add(4);
    println(f"{c.count} {c.doubled()}");
}
```

```output
5 10
```

### Value semantics in practice

Assigning a struct to another variable or passing it to a function copies its fields. Mutating one copy never affects the other:

```lyric
import std.io { println };

struct Point {
    var x: int,

    mut fn moveBy(dx: int): void {
        this.x += dx;
    }
}

fn main(): void {
    let a = Point { x = 1 };
    var b = a;
    b.moveBy(10);
    println(f"{a.x} {b.x}");
}
```

```output
1 11
```

Because `a` is a `let`, calling `a.moveBy(10)` would be rejected by the compiler: a `let` struct is frozen down to its fields.

## Classes

A `class` looks like a struct in its declaration, but a value of a class is a **reference** to an object allocated on the garbage-collected heap. Copying a class variable copies the reference, not the object, so two bindings pointing to the same instance observe each other's changes.

Because `this` in a class method is already a reference to that heap object, a plain `fn` on a class can mutate the object's `var` fields directly without needing `mut fn` — and callers can invoke that method even through a `let` binding:

```lyric
import std.io { println };

class Account {
    pub owner: string,
    var balance: int,

    static fn open(owner: string, initial: int = 0): Account {
        return Account { owner = owner, balance = initial };
    }

    fn deposit(amount: int): void {
        this.balance += amount;
    }

    fn summary(): string {
        return f"{this.owner}: {this.balance}";
    }
}

fn main(): void {
    let mine = Account.open("Ada", initial: 10);
    let shared = mine;
    shared.deposit(5);
    println(mine.summary());
}
```

```output
Ada: 15
```

A `let` holding a class prevents rebinding the variable `mine` to a *different* `Account`, while the object behind `mine` remains mutable through its `var` fields. Fields without `var` (like `owner` above) stay immutable for the lifetime of the object.

> **Note:** When you need to check whether two class variables refer to the exact same object on the heap (reference identity), conform the class to `Identity` or compare with `same(a, b)`.

## Enums

An `enum` defines a type whose value is always exactly one of its listed **variants**. Simple enums carry no extra data:

```lyric
import std.io { println };

enum Color { Red, Green, Blue }

fn name(c: Color): string {
    return match (c) {
        .Red => "red",
        .Green => "green",
        .Blue => "blue",
    };
}

fn main(): void {
    println(name(Color.Green));
    println(name(.Blue));
}
```

```output
green
blue
```

Where the compiler already knows the expected enum type — such as an argument to `name` or a `let c: Color = .Red;` binding — you can omit the enum name and write `.Blue`. Every `match` on a standard enum must cover all of its variants or the build fails.

### Unit, tuple, and struct variants

Variants can carry data in two forms alongside plain unit variants:

- **Tuple variants** carry positional values in parentheses: `Circle(float)`.
- **Struct variants** carry named fields in braces: `Rect { width: float, height: float }`.
- **Unit variants** carry no payload: `Empty`.

When an enum also declares methods or `static fn` factories, a semicolon `;` separates the variant list from the members:

```lyric
import std.io { println };

enum Shape {
    Circle(float),
    Rect { width: float, height: float },
    Empty;

    static fn unitSquare(): Shape {
        return .Rect { width = 1.0, height = 1.0 };
    }

    fn area(): float {
        return match (this) {
            .Circle(r) => 3.0 * r * r,
            .Rect { width, height } => width * height,
            .Empty => 0.0,
        };
    }
}

fn main(): void {
    let shapes = [
        Shape.Circle(1.0),
        Shape.Rect { width = 2.0, height = 3.0 },
        Shape.unitSquare(),
        Shape.Empty,
    ];
    for (s in shapes) {
        println(f"{s.area()}");
    }
}
```

```output
3.0
6.0
1.0
0.0
```

> **Warning:** In a `match` pattern, a variant always needs a leading dot (`.Empty`) or its enum prefix (`Shape.Empty`). A bare identifier like `Empty => ...` is a variable binding that matches *anything* — and the compiler rejects it (`LYR-SEM0111`) whenever a variant of that name exists on the enum.

### Recursive enums with `Box<T>`

Because an enum is a value type stored inline, a variant cannot directly contain another value of the same enum — its size in memory would be infinite. To build recursive data structures like expression trees or linked lists, wrap the recursive child in `Box<T>` (a prelude class that holds a single `value: T` field behind a heap reference):

```lyric
import std.io { println };

enum Expr {
    Num(int),
    Add(Box<Expr>, Box<Expr>),
    Neg(Box<Expr>);

    fn eval(): int {
        return match (this) {
            .Num(n) => n,
            .Add(left, right) => left.value.eval() + right.value.eval(),
            .Neg(inner) => -inner.value.eval(),
        };
    }
}

fn boxExpr(e: Expr): Box<Expr> {
    return Box { value = e };
}

fn main(): void {
    // -(2 + 5)
    let expr = Expr.Neg(boxExpr(.Add(boxExpr(.Num(2)), boxExpr(.Num(5)))));
    println(f"{expr.eval()}");
}
```

```output
-7
```

An enum is Lyric's primary tool for modeling alternatives — parser tokens, AST nodes, state machines, and structured errors. The next chapter, [Patterns](patterns.md), explores everything you can do when taking values apart.

## The collector

An object of a class lives as long as something refers to it, and the garbage collector frees it afterwards. A program does not have to do anything for that. Where it wants to see or bound what the collector does, `std.gc` says how:

```lyric
import std.io { println };
import std.gc;

fn main(): void {
    gc.setHeapLimit(256 * 1024 * 1024);
    let before = gc.stats();
    var lines = [""] * 100;
    for (i in 0..10_000) {
        lines[i % 100] = f"line {i}";
    }
    gc.collect();
    let after = gc.stats();
    println(f"{lines.length()} {after.fullCollections > before.fullCollections}");
}
```

```output
100 true
```

- `gc.stats()` gives every number at once, counted from the start: the collections (young and full), the pauses (total, longest, median and 99th percentile, the last two approximate) and the bytes of the heap. It starts no collection. The difference of two measures the stretch between them.
- `gc.collect()` collects the whole heap now. A program rarely needs it.
- `gc.setHeapLimit(bytes)` limits the collector's heap; `0` takes the limit away. The limit counts from the call on and the call does not fail: the next memory asked of the heap is given after a full collection, or the program ends with the panic `LYR-RT0005`. Stacks of tasks, memory a program manages itself and memory of C code do not count.

With the collector `boehm` (`--gc boehm`) there are no young collections, the free room it already holds is used even above a limit set later, and `liveBytes` is what is not free rather than what the last collections found alive.

### Weak references

A cache or a list of those to be told should not be the reason an object lives on. `Weak<T>` refers to an object of a class without keeping it:

```lyric
import std.io { println };
import std.gc { Weak };

class Image {
    name: string,
}

fn main(): void {
    let image = Image { name = "logo" };
    let weak = Weak<Image>.new(image);
    if (let alive = weak.get()) {
        println(alive.name);
    }
    println(image.name);
}
```

```output
logo
logo
```

`get()` gives the object, or `null` once the collector has freed it. Nothing is called at that moment; a map of weak references tidies itself with `retain`. When an object is freed is the collector's choice: it may stay a while, also over `gc.collect()`, because a word of a stack can look like a reference to it. Each collection looks at the weak references made since the last one and a full collection at all of them.

### What nothing closed

A file, a socket or a buffered writer is released by `close()`, best with `using let`. The compiler warns where it can see that nothing closes a value; where it cannot — the value was stored somewhere and forgotten —, a **debug build** says so when the collector frees the object:

```text
warning: an object of std.net.TcpStream was collected without close()
```

The warning comes at some collection after the object died, or not at all if the program ends first. A release build says nothing, and in neither does the collector close what was forgotten.
