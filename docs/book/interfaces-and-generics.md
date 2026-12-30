# Interfaces and generics

Interfaces let you describe *what* a type can do without naming a concrete struct, class, or enum. Generics let functions and types work over any type that satisfies those interface bounds — compiled to specialized machine code with zero boxing overhead.

## Defining and implementing interfaces

An `interface` lists method signatures, optional default implementations, and optional associated types or `static` requirements. A type declares conformance after `::`, joining multiple interfaces with `&`:

```lyric
import std.io { println };

interface Shape {
    fn area(): float;

    fn describe(): string {
        return f"shape of area {this.area()}";
    }
}

interface Labelled {
    fn label(): string;
}

struct Circle :: Shape & Labelled {
    r: float,

    fn area(): float {
        return 3.0 * this.r * this.r;
    }

    fn label(): string {
        return f"circle(r={this.r})";
    }
}

struct Square :: Shape {
    side: float,

    fn area(): float {
        return this.side * this.side;
    }

    fn describe(): string {
        return Shape.describe(this) + f", square of side {this.side}";
    }
}

fn main(): void {
    let c = Circle { r = 2.0 };
    let s = Square { side = 3.0 };
    println(f"{c.label()}: {c.describe()}");
    println(s.describe());
}
```

```output
circle(r=2.0): shape of area 12.0
shape of area 9.0, square of side 3.0
```

Notice how `Square.describe()` calls `Shape.describe(this)` to reuse and extend the interface's default method instead of duplicating the formula.

> **Warning:** Always join multiple conformances with `&` (`:: Shape & Labelled`), never commas or brackets. In Lyric, `[A, B]` denotes an error union *set* (as in `throws [A, B]`), whereas `&` means *all of these interfaces*.

## Operators on your own types

An operator on a type of your own is a method of an interface of `std.core`: `a + b` is `a.add(b)` through `Add`, `a * b` is `a.mul(b)` through `Mul`, and so on. The compound forms follow from it: `a += b` is `a = a.add(b)` on any `var` place (a variable, a field, an element), and there is nothing more to declare. What leads to the place is evaluated once, so `xs[next()] += b` calls `next` once.

```lyric
import std.io { println };
import std.core { Add };

struct Money :: Add {
    cents: int,
    fn add(rhs: Money): Money {
        return Money { cents = this.cents + rhs.cents };
    }
}

struct Account {
    var balance: Money,
}

fn main(): void {
    var account = Account { balance = Money { cents = 100 } };
    account.balance += Money { cents = 50 };

    let drawers = [Money { cents = 1 }];
    drawers[0] += Money { cents = 2 };

    println(f"{account.balance.cents} {drawers[0].cents}");
}
```

```output
150 3
```

## Automatic conformance synthesis

For core structural interfaces, you do not have to write boilerplate field-by-field implementations by hand. Simply naming `Equatable`, `Hashable`, `Ordered`, `TotalOrder`, `Clone`, `Default`, `Display`, or `Debug` after `::` without defining its method tells the compiler to synthesize the implementation automatically from the type's fields or enum variants:

- **`Equatable`** compares every field in declaration order (or enum variant tag and payload) with `==`.
- **`Hashable`** hashes every field (or tag + payload) into a `Hasher` (implies `Equatable`).
- **`Ordered` / `TotalOrder`** compares lexicographically by fields or variant order.
- **`Clone`** deep-clones fields (fields marked `@Shared` keep their reference).
- **`Default`** constructs a struct or class using `0`, `""`, `[]`, `null`, field defaults, or nested `.default()` calls (available on structs/classes, not enums).
- **`Debug`** is synthesized automatically for *every* struct, class, and enum unless you write your own `debug()`.
- **`Display`** delegates `show()` to `debug()` if omitted (write your own `show()` when you want custom formatting for `f"{x}"`).

```lyric
import std.io { println };

struct Point :: Equatable & Hashable & Default & Clone {
    x: int = 1,
    y: int = 2,
}

fn main(): void {
    let a = Point.default();
    let b = a.clone();
    let seen = Set<Point>.new();
    let _ = seen.insert(a);
    println(f"{a:?} eq={a == b} inSet={seen.contains(b)}");
}
```

```output
Point { x = 1, y = 2 } eq=true inSet=true
```

If you write a custom method (for example, your own `equals` or `show`), your implementation wins while any remaining listed interfaces are still synthesized. For classes that should compare and hash by heap reference address rather than field contents, conform to `Identity` instead of field-wise `Equatable & Hashable`.

> **Note:** Lyric 5 synthesizes these implementations directly from `::` conformance — there is no separate `@Derive(...)` attribute needed.

## Extending types with `extend`

`extend` adds methods or new interface conformances to an existing type, even a type defined in another module or the standard library. There are three forms:

1. **Concrete `extend`**: adds methods or conformances to one type (`extend Point :: Display { ... }`).
2. **Generic `extend`**: conditionally extends a generic type when its type parameters meet bounds (`extend<T :: Display> Box<T> :: Display { ... }`).
3. **Blanket `extend`**: adds methods or conformances to *every* type satisfying a bound (`extend<T :: Display> T { ... }` or `std.core`'s `extend<T, U :: From<T>> T :: Into<U>`).

```lyric
import std.io { println };

struct Meters {
    value: float,
}

extend Meters :: Display {
    fn show(): string {
        return f"{this.value}m";
    }
}

extend<T :: Display> T {
    fn banner(): string {
        return f"[{this}]";
    }
}

fn main(): void {
    let d = Meters { value = 42.5 };
    println(d.banner());
    println(99.banner());
}
```

```output
[42.5m]
[99]
```

### Coherence and orphan rules

Many languages forbid implementing a foreign interface for a foreign type (an "orphan rule") because separate crates could collide. Lyric takes a different approach: **there is no orphan rule**, so you *can* extend a standard-library or dependency type with a foreign interface in your own module.

In exchange, Lyric enforces **whole-program coherence**: across the entire compiled program, there can be at most **one** conformance for any `(Type, Interface)` pair (and no overlapping generic/concrete specializations). If two `extend` blocks or a type's declaration and an `extend` block implement the same interface for overlapping types, the compiler rejects the build with `LYR-SEM0133`.

A second package could write the same block for two foreign names, so the compiler warns about a conformance of another package's type to another package's interface (`foreign-conformance`). It stays quiet where a type of your own stands in the interface's argument, as in `extend float :: Mul<Matrix>`: nobody else can write that one.

Conformance `extend` blocks also cannot carry `pub`, `internal`, or `private` visibility modifiers (`LYR-SEM0150`): a conformance is visible everywhere both the type and the interface are visible, ensuring `Set<Foo>` or `==` behaves identically throughout the entire program.

## Operators on your own types

`+`, `-`, `*`, `/` and `%` on your own types are methods of the `std.core` interfaces `Add`, `Sub`, `Mul`, `Div` and `Rem`. The interface's argument is the type of the right operand, `type Out` the type of the result, and a type may conform once for every right operand it takes. A scalar may stand on the left: `2.0 * v` asks the scalar's conformance, so write that block too. A generic block works on both sides.

```lyric
import std.io { println };
import std.core { Mul };

struct Pair<T> {
    a: T,
    b: T,
}

extend<T :: [Mul<T, Out = T>]> Pair<T> :: Mul<T> {
    type Out = Pair<T>;

    fn mul(rhs: T): Pair<T> {
        return Pair { a = this.a.mul(rhs), b = this.b.mul(rhs) };
    }
}

extend float :: Mul<Pair<float>> {
    type Out = Pair<float>;

    fn mul(rhs: Pair<float>): Pair<float> {
        return rhs * this;
    }
}

fn main(): void {
    let p = Pair { a = 1.5, b = 4.0 };
    let q = 2.0 * (p * 2.0);
    println(f"{q.a} {q.b}");
}
```

```output
6.0 16.0
```

The operands are never swapped: `s * v` does not ask `v`'s conformance. A literal on the left is the scalar of its own type where that one has a fitting block, else it adapts to the one scalar that has; where two have, give it a type (`LYR-SEM0083`). A block on a scalar may also be generic in the operand alone, `extend<T> float :: Mul<Pair<T>>`.

## Generic functions and generic types

Functions, structs, classes, enums, and interfaces can take type parameters in `<...>`, bounded with `::` and `&`. Only operations guaranteed by the bounds are allowed inside the generic body, and the compiler monomorphizes a specialized copy for each concrete type argument:

```lyric
import std.io { println };

struct Pair<A, B> {
    first: A,
    second: B,
}

fn printMax<T :: Ordered & Display>(xs: T[]): void {
    var best = xs[0];
    for (x in xs) {
        if (x > best) {
            best = x;
        }
    }
    println(f"max = {best}");
}

fn main(): void {
    let p = Pair { first = 1, second = "one" };
    println(f"{p.first}: {p.second}");
    printMax([3, 9, 2]);
    printMax(["pear", "plum", "apple"]);
}
```

```output
1: one
max = 9
max = plum
```

Since every set of type arguments gets its own copy, a program has to ask for finitely many of them. A function or a type that uses itself with a type built from its own — `mk<(T, T)>` inside `mk<T>` — is refused (`LYR-SEM0197`), however small the numbers it would run with.

Generic type parameters are **invariant**: `List<Circle>` is not a `List<Shape>` and `Pair<int, string>` is unrelated to `Pair<int8, string>`.

A bound is checked wherever a type with arguments is written: in a parameter, a result or an annotation, and as much in a struct or class field, in the payload of an enum variant, inside arrays, optionals, tuples and function types there, and on the right of an alias without parameters (once, where the alias is declared). `struct W<U> { a: Set<U> }` is refused for the same reason `fn f<U>(a: Set<U>)` is: `U` is not `Hashable` unless `U :: Hashable` says so. An alias with parameters is checked at each use, where its arguments are known. The same holds for an argument an `extend` block writes in its target: `extend Set<NoHash> { … }` is refused, while `extend<T :: Hashable> Set<T> { … }` takes the bound with it.

### Value parameters

A generic parameter written `const N: int` stands for a number instead of a type. The body reads `N` like any value, `int[N]` is an inline array of that length, and each value gets an instance of its own:

```lyric
import std.io { println };

struct Ring<const N: int> {
    items: int[N],

    fn size(): int {
        return N;
    }
}

const width = 3;

fn last<const N: int>(ring: Ring<N>): int {
    return ring.items[N - 1];
}

fn main(): void {
    let small = Ring<width> { items = [1, 2, 3] };
    let inferred = Ring { items = [4, 5] };
    println(f"{small.size()} {last(small)}");
    println(f"{inferred.size()} {last(inferred)}");
}
```

```output
3 3
2 5
```

The argument is a number, a `const`, or a value parameter of the surrounding declaration. Where it is left out it is read off the arguments: from a generic type, from the length of a `T[N]`, or from the elements of an array literal. `Ring<3>` and `Ring<4>` are different types.

A value that becomes the length of an inline array is positive; the compiler refuses `0` where it is written, even if it is handed on through several declarations first. So far a value parameter is an `int`, has no default, and an argument is not an expression like `N + 1`.

## Associated types and `type` aliases

An interface can declare **associated types** (`type Item;`, `type Error :: Error = never;`) when each conforming type determines an output or error type of its own. Standard library interfaces rely on this heavily:

- `Iterator` declares `type Item;` and `type Error :: Error = never;` — every iterator chooses what element it yields and whether `next()` can fail.
- `Closeable` declares `type Error :: Error = never;` — infallible closers omit `Error` and default to `never`.

A conformance list may answer it where it stands, `struct V :: Add<Out = W>`; a `type Out` beside it then has to say the same (`LYR-SEM0042`). Through a bound, `T.Out` is the answer of the conformance that bound names: under `T :: Mul<float>` it is what `Mul<float>` answers. Under two bounds of one interface it is ambiguous unless both fix it alike (`LYR-SEM0128`).

When implementing such an interface, bind the associated type with `type Name = ConcreteType;`. Outside interfaces, `type Alias = ...;` also defines concrete module-level type aliases to give complex or domain types readable names:

```lyric
import std.io { println };

type UserId = int;
type Transform = fn(int) -> int;

interface Container {
    type Item;
    fn first(): ?Self.Item;
}

struct Bag<T> :: Container {
    type Item = T;
    items: T[],

    fn first(): ?T {
        if (this.items.isEmpty()) {
            return null;
        }
        return this.items[0];
    }
}

fn apply(id: UserId, f: Transform): int {
    return f(id);
}

fn main(): void {
    let bag = Bag { items = [10, 20] };
    let head = bag.first() ?? 0;
    println(f"{head} {apply(head, (n) => n + 5)}");
}
```

```output
10 15
```

### Testing a value against a type parameter

`x is T` asks an interface value whether it holds a `T`, and `T` may be a type parameter that an interface bounds. Each instance tests its own type, so the function's head says that it checks types while it runs. `T :: [Any]` is the widest such bound: every struct, class, enum and built-in type satisfies it — not an array, a tuple or an optional.

```lyric
import std.io { println };
import std.core { Any };

fn count<T :: [Any]>(values: Any[]): int {
    var found = 0;
    for (value in values) {
        if (value is T) {
            found += 1;
        }
    }
    return found;
}

fn main(): void {
    let mixed: Any[] = [1, "two", 3, true];
    println(f"{count<int>(mixed)} {count<string>(mixed)} {count<float>(mixed)}");
}
```

```output
2 1 0
```

The same holds for a type pattern, `v: T => …`. A parameter without a bound cannot be tested (`LYR-SEM0131`).

### Asking for a conformance

A function without a bound can still use an interface where a type happens to have it: in the branch `comptime if (hasConformance<T, I>())` guards, `T :: I` holds. The branch is compiled only for the instances that conform.

```lyric
import std.io { println };
import std.meta { hasConformance };

interface Named {
    fn name(): string;
}

struct Cat :: Named {
    fn name(): string { return "cat"; }
}

fn describe<T>(value: T): string {
    comptime if (hasConformance<T, Named>()) {
        return value.name();
    } else {
        return "something";
    }
}

fn main(): void {
    println(describe(Cat {}) + " " + describe(1));
}
```

```output
cat something
```

The condition is the question itself: negated or joined with another, it narrows nothing.

## Static generic bounds vs. dynamic interface values

You can accept any conformer to `Shape` in two ways: as a **generic type parameter** `<T :: Shape>`, or as a **dynamic interface value** of type `Shape`:

| Aspect | Generic bound `<T :: Shape>` | Dynamic interface value `Shape` |
|---|---|---|
| **Dispatch** | Static (monomorphized per concrete type) | Dynamic (virtual dispatch at runtime) |
| **Memory** | Direct value / inline where `T` is a struct | Boxed interface value on heap when holding values |
| **Heterogeneous collections** | No (`T[]` holds one concrete `T`) | Yes (`Shape[]` mixes `Circle`, `Square`, ...) |
| **Self / associated types** | Full access (`Equatable`, `Add`, `Iterator.Item`) | Restricted to object-safe methods without bare `Self` |
| **Runtime type recovery** | Not needed (`T` is statically known) | `is` / `match` (`c: Circle => ...`) |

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

// Statically dispatched, monomorphized for each T:
fn printArea<T :: Shape>(s: T): void {
    println(f"static: {s.area()}");
}

// Dynamically dispatched over a heterogeneous array:
fn totalArea(shapes: Shape[]): float {
    var sum = 0.0;
    for (s in shapes) {
        sum += s.area();
    }
    return sum;
}

fn main(): void {
    let c = Circle { r = 2.0 };
    printArea(c);
    let mixed: Shape[] = [c, Square { side = 3.0 }];
    println(f"total: {totalArea(mixed)}");
}
```

```output
static: 12.0
total: 21.0
```

> **Note:** Prefer generic bounds `<T :: Shape>` in hot loops and libraries where every element has the same concrete type or when you need `Self` / associated types (`Equatable`, `Ordered`, `Iterator`). Reach for interface values `Shape` when you intentionally need heterogeneous collections like `Shape[]` or plugin-style polymorphism at runtime.

The next chapter, [Collections and iterators](collections.md), puts these interfaces and generics to work across Lyric's standard containers.
