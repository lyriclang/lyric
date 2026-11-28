# Collections and iterators

An array `T[]` holds a fixed number of elements. When a program needs to grow, search by key, deduplicate, or stream values lazily without allocating intermediate buffers, it uses `Slice<T>`, the containers of `std.collections` (`List`, `Deque`, `Map`, `Set`, `Heap`), `StringBuilder`, and the `Iterator` / `Coroutine` protocols.

## Arrays (`T[]`) and views (`Slice<T>`)

A plain array `T[]` is reference-counted/GC-managed on the heap with a fixed length. A `Slice<T>` is a lightweight, zero-copy **view** into an array (or a `List<T>`):

- `xs[a..b]` creates a `Slice<T>` covering indices `a` through `b - 1` (use `xs[..]` for the whole array).
- Writes through a slice write directly into the underlying array.
- In-place algorithms (`sort()`, `reverse()`, `swap(i, j)`), binary search (`binarySearch(x)`), `find(x)`, and `reversed()` live on `Slice<T>` and automatically reach `T[]` as well.

```lyric
import std.io { println };

fn main(): void {
    var nums = [40, 10, 30, 20];
    let middle = nums[1..3];
    middle.sort();
    println(f"{nums} | sorted={nums[..].reversed()} | found={middle.find(30) ?? -1}");
}
```

```output
[40, 10, 30, 20] | sorted=[20, 30, 10, 40] | found=1
```

## Choosing a collection in `std.collections`

`List`, `Map`, and `Set` are re-exported in the prelude so you can use them without an import; `Deque` and `Heap` are imported from `std.collections`. All five are **classes** (shared reference semantics) and are **not thread-safe** on their own (wrap shared mutations in a `std.sync.Mutex`):

| Type | Mental model | Key operations | Ordering / Constraints |
|---|---|---|---|
| **`List<T>`** | Growable dynamic array (like a `Vec`) | `push`, `pop`, `insert`, `removeAt`, `asSlice()` | Insertion order; `O(1)` amortized `push`/`pop` |
| **`Deque<T>`** | Double-ended ring buffer | `pushFront`, `pushBack`, `popFront`, `popBack`, `peekFront` | Insertion order; `O(1)` amortized at both ends |
| **`Map<K, V>`** | Swiss-table hash map | `map[k]`, `map[k] = v`, `getOr`, `getOrInsert`, `remove` | Unordered; `K :: Hashable` |
| **`Set<T>`** | Hash set (`Map<T, bool>` keys) | `insert`, `remove`, `contains` (`x in set`), `union`, `intersect`, `difference` | Unordered; `T :: Hashable` |
| **`Heap<T>`** | Binary min-heap | `push`, `pop`, `peek` | Least element first; `T :: TotalOrder` |

> **Warning:** Modifying a `List`, `Deque`, `Map`, or `Set` (inserting, removing, or clearing) while an iterator is walking it triggers a fail-fast panic (`LYR-RT0016`) on the next pull.

### `List<T>` and `Deque<T>`

`List<T>` replaces fixed arrays whenever elements are added or removed. `Deque<T>` supports fast queue/BFS workflows from both ends:

```lyric
import std { io { println }, collections { Deque } };

fn main(): void {
    let xs = List.of([3, 1, 2]);
    xs.push(4);
    xs.asSlice().sort();
    println(f"list={xs} pop={xs.pop() ?? -1}");

    let q = Deque<string>.new();
    q.pushBack("second");
    q.pushFront("first");
    q.pushBack("third");
    println(f"front={q.popFront() ?? "-"} back={q.popBack() ?? "-"} rest={q}");
}
```

```output
list=[1, 2, 3, 4] pop=4
front=first back=third rest=["second"]
```

### `Map<K, V>` and `Set<T>`

Reading `map[key]` returns `?V` because the key may be absent. Assigning `map[key] = null` removes the entry. Both `Map` and `Set` use randomized SipHash (`DefaultHasher`) per process, so iteration order varies between runs — sort keys first whenever deterministic output matters:

```lyric
import std.io { println };

fn main(): void {
    let ages = Map<string, int>.new();
    ages["ada"] = 36;
    ages["bob"] = 25;
    println(f"{ages["ada"] ?? 0} {ages["zoe"] ?? -1} hasBob={"bob" in ages}");
    ages["bob"] = null;
    println(f"after remove: {ages.length()}");

    let a = Set.of(["fig", "pear", "fig"]);
    let b = Set.of(["pear", "plum"]);
    println(f"union={a.union(b).length()} inter={"pear" in a.intersect(b)} diff={a.difference(b).length()}");
}
```

```output
36 -1 hasBob=true
after remove: 1
union=3 inter=true diff=1
```

## `StringBuilder`

Repeatedly concatenating strings in a loop with `+` allocates a new string every iteration. `StringBuilder` (in `std.core` / `std.string`) appends into a growing byte buffer and builds the final `string` once with `toString()`:

```lyric
import std.core { StringBuilder };
import std.io { println };

fn main(): void {
    let sb = StringBuilder.new();
    for (i in 1..=4) {
        if (i > 1) {
            sb.appendStr(", ");
        }
        sb.appendChar('#');
        sb.append(i);
    }
    println(sb.toString());
}
```

```output
#1, #2, #3, #4
```

## `Iterator`, `Iterable`, and lazy pipelines

Iteration in Lyric is built on two core interfaces in `std.core`:

- **`Iterator`** defines `type Item;`, `type Error :: Error = never;`, and `mut fn next(): ?Self.Item throws Self.Error;`. It yields `null` once exhausted.
- **`Iterable`** defines `type Iter :: Iterator;` and `fn iter(): Self.Iter;`, allowing any collection, range, array, or slice to be walked by `for (x in xs)`.

Every iterator is automatically `Iterable` and receives the lazy **adapters** and eager **terminators** from `std.iter` (in the prelude):

- **Lazy adapters** do zero work until pulled: `map`, `filter`, `take`, `skip`, `takeWhile`, `skipWhile`, `enumerate`, `zip`, `chain`, `flatMap`, `flatten`, `dedup`, `scan`, `peekable`, `rev`, `cycle`.
- **Eager terminators** drive the pipeline and produce a result: `collect`, `toList`, `toArray`, `toSet`, `toMap`, `fold`, `reduce`, `sum`, `product`, `count`, `any`, `all`, `none`, `firstWhere`, `min`, `max`, `minBy`, `maxBy`, `join`, `sorted`, `groupBy`, `partition`.

```lyric
import std.io { println };

fn main(): void {
    let words = ["pear", "fig", "apple", "kiwi"];
    let summary = words.iter()
        .filter((w) => w.length() >= 4)
        .map((w) => w.toUpper())
        .enumerate()
        .map((pair) => f"{pair.0}:{pair.1}")
        .join(", ");
    println(summary);

    let keys = ["a", "b", "c"];
    let vals = [10, 20, 30];
    let total = keys.iter()
        .zip(vals)
        .fold(0, (acc, pair) => acc + pair.1);
    let picked = (1..=10).iter().filter((n) => n % 2 == 0).take(3).toList();
    println(f"total={total} picked={picked}");
}
```

```output
0:PEAR, 1:APPLE, 2:KIWI
total=60 picked=[2, 4, 6]
```

## Custom generators with `yield` and `co.close()`

When writing a state-machine `Iterator` struct by hand is awkward, write a **generator function** returning `Coroutine<T>`. Calling a generator does not run its body yet; each `.next()` resumes execution until the next `yield` (or returns `null` when the function ends). Because every `Coroutine<T>` implements `Iterator`, all adapters (`map`, `filter`, `take`, `zip`, `for`) work on it directly.

If a consumer stops pulling early (for example after `.take(2)`), any `defer` or `using let` inside the generator would remain suspended unless you close it. Calling `co.close()` (or binding the generator with `using let co = ...`) unwinds a suspended coroutine — raising `std.task.Cancelled` at the suspended `yield` so its cleanup runs cleanly — and is a safe no-op if the coroutine never started or already finished:

```lyric
import std.io { println };

fn fibonacci(): Coroutine<int> {
    defer println("generator cleaned up");
    var a = 0;
    var b = 1;
    while (true) {
        yield a;
        let next = a + b;
        a = b;
        b = next;
    }
}

fn main(): void {
    {
        using let fibs = fibonacci();
        let firstFive = fibs.take(5).toArray();
        println(f"{firstFive}");
    }
    println("after scope");
}
```

```output
[0, 1, 1, 2, 3]
generator cleaned up
after scope
```

> **Note:** Generator functions can also declare `throws` (`fn lines(): Coroutine<string> throws IoError`). The errors belong to `.next()` pulls (and `.close()` if cleanup throws), not to the initial call that creates the coroutine. See [Tasks and coroutines](tasks-and-coroutines.md) for concurrent tasks and `Channel<T>`.

The final chapter of Part II, [Modules and packages](modules-and-packages.md), shows how to organize code across files, visibility boundaries, capability guards, and external packages.
