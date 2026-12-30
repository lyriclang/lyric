# Tasks and coroutines

A program often waits: for a file, a socket, a timer, or another part of itself. Lyric lets it wait
without blocking everything else, and separates two tools that are easy to confuse:

- A **coroutine** runs synchronously on its caller's stack and pauses only when it `yield`s a value.
- A **task** runs concurrently beside the code that started it, switching at wait points.
- An **OS thread** (`std.thread`) runs in parallel on its own core with its own task scheduler,
  coordinating through `std.sync` primitives and channels.

## Coroutines

A function whose return type is `Coroutine<T>` may `yield` values. Calling it runs nothing yet; it
returns a coroutine handle, and each `next()` runs the body up to its next `yield` and returns that
value — or `null` once the body has finished:

```lyric
import std.io { println };

fn countdown(from: int): Coroutine<int> {
    var n = from;
    while (n > 0) {
        yield n;
        n -= 1;
    }
}

fn main(): void {
    let c = countdown(3);
    while (let n = c.next()) {
        println(n);
    }
    println("liftoff");
}
```

```output
3
2
1
liftoff
```

The local `n` survives each `yield`: the body resumes right where it paused. A coroutine conforms
to `Iterator` and `Closeable`, so `for` walks it directly, iterator adapters compose over it, and it
may be endless — the caller decides when to stop pulling:

```lyric
import std.io { println };

fn naturals(): Coroutine<int> {
    var n = 0;
    while (true) {
        yield n;
        n += 1;
    }
}

fn main(): void {
    let squares = naturals().map((n) => n * n).take(5).collect<List<int>>();
    println(squares.asSlice().join(", "));
}
```

```output
0, 1, 4, 9, 16
```

A coroutine runs on its caller's thread, in its caller's time: nothing happens inside it between
two `next()` calls. When a `for` loop breaks early (or you call `c.close()`), the coroutine unwinds
with `Cancelled` so `using let` and `defer` clean up any resources it holds.

A coroutine function's `throws` clause belongs to its pulls (`next()` and `close()`), not to the
call that creates the coroutine: `fn read(): Coroutine<Row> throws [IoError, ParseError]` creates a
value of type `Coroutine<Row> throws [IoError, ParseError]`, and each pull is marked `try`.

## Cooperative tasks

`spawn` from `std.task` starts a function as a task on the current thread's scheduler and returns
its `Task<T>` handle immediately. `await()` suspends the caller until the task completes and
returns its result:

```lyric
import std.io { println };
import std.task { spawn };

fn slowSquare(n: int): int {
    return n * n;
}

fn main(): void throws Error {
    let a = spawn(() => slowSquare(6));
    let b = spawn(() => slowSquare(7));
    let first = try a.await();
    let second = try b.await();
    println(first + second);
}
```

```output
85
```

> **Note:** Tasks on a thread are **cooperatively scheduled** and never migrate between threads. A
> task runs until it hits a wait point — `sleep`, `await`, a channel, a lock, or I/O — or calls
> `yieldNow()`. Because `spawn` carries `@MustUse`, dropping its handle without awaiting it warns;
> use `TaskScope` for structured lifetimes or `spawnDetached` for intentional fire-and-forget work.

When you need a larger or smaller task stack (for deep recursion or many tiny tasks),
`spawnWithStack(stackBytes, body)` from `std.task` creates a task with a custom stack size in bytes.

A task's errors come back through `await()`. The handle's type carries the thrown error set — here
the lambda can throw `ParseError`, so `await()` can too:

```lyric
import std.core { ParseError };
import std.io { println };
import std.task { spawn };

fn main(): void {
    let parsing = spawn(() => try int.parse("forty-two"));
    try {
        println(parsing.await());
    } catch (e: ParseError) {
        println(f"the task failed: {e.message()}");
    }
}
```

```output
the task failed: the text is not a value of the type
```

You can also inspect a task without blocking via `isDone()` or `status()`, which returns a
`TaskStatus<T>` (`Running`, `Done(T)`, `Failed(Error)`, `Cancelled`, or `Panicked(PanicInfo)`). If
a task panics, `await()` re-raises that panic in the awaiting task rather than crashing unrelated
tasks; `status()` lets a supervisor inspect `Panicked(info)` without re-panicking.

## Sleeping, cancellation, and timeouts

`sleep` parks the current task for a `Duration` while other tasks on the thread run. `withTimeout`
runs a body in its own task and cancels it if the deadline expires first, throwing `TimedOut`:

```lyric
import std.io { println };
import std.task { sleep, withTimeout, TimedOut };
import std.time { Duration };

fn main(): void throws Error {
    let quick = try withTimeout(Duration.ofSeconds(5), () => {
        try sleep(Duration.ofMillis(10));
        return "in time";
    });
    println(quick);

    try {
        withTimeout(Duration.ofMillis(10), () => {
            try sleep(Duration.ofSeconds(5));
        });
    } catch (_: TimedOut) {
        println("too slow");
    }
}
```

```output
in time
too slow
```

Cancellation is cooperative: calling `task.cancel()` (or timing out in `withTimeout`) marks the
task as cancelled so its current or next wait throws `Cancelled`. The body unwinds cleanly — running
`using let` and `defer` — before `withTimeout` returns or throws `TimedOut`.

## Channels and `Select`

Tasks communicate through `Channel<T>`, which works both within a single thread and across OS
threads. An unbuffered channel (`Channel<T>.new()`) pairs each `send` directly with a `recv`; a
buffered channel (`Channel<T>.new(capacity)`) holds up to `capacity` values before `send` waits.
`recv()` returns `null` once the channel is closed and drained:

```lyric
import std.io { println };
import std.task { spawn, Channel };

fn main(): void throws Error {
    let words = Channel<string>.new();
    let producer = spawn(() => {
        for (w in ["one", "two", "three"]) {
            try words.send(w);
        }
        words.close();
    });
    var count = 0;
    while (let w = try words.recv()) {
        count += w.length();
    }
    try producer.await();
    println(f"{count} letters");
}
```

```output
11 letters
```

To wait on multiple channels at once — or race a channel against a deadline — use `Select` and
`Timer.after(d)`:

```lyric
import std.io { println };
import std.task { spawn, Channel, Select, Timer };
import std.time { Duration };

fn main(): void throws Error {
    let fast = Channel<string>.new();
    let slow = Channel<string>.new();
    let p1 = spawn(() => { try fast.send("ready"); });
    let p2 = spawn(() => {
        try sleepOrCancel(slow);
    });

    try Select.on(fast, (v) => {
        println(f"fast: {v ?? "closed"}");
    }).on(slow, (v) => {
        println(f"slow: {v ?? "closed"}");
    }).timeout(Duration.ofMillis(500), () => {
        println("timed out");
    }).run();

    slow.close();
    try p1.await();
    try p2.await();
}

fn sleepOrCancel(ch: Channel<string>): void throws Error {
    let _ = try Timer.after(Duration.ofMillis(50)).recv();
    try {
        ch.send("late");
    } catch (_: Error) { }
}
```

```output
fast: ready
```

## Structured concurrency with `TaskScope`

A task started with bare `spawn` lives independently; if you forget to await it, errors can go
unobserved and tasks can outlive the work that started them. A `TaskScope` binds child tasks to a
lexical block. Because `TaskScope` conforms to `Closeable`, `using let scope = TaskScope.new();`
automatically waits for every spawned child when the block exits. If any child throws an error
(other than `Cancelled`) or panics, the scope cancels its remaining children, waits for all of them
to finish unwinding, and rethrows the first failure:

```lyric
import std.io { println };
import std.task { sleep, TaskScope };
import std.time { Duration };

fn main(): void throws Error {
    var total = 0;
    {
        using let scope = TaskScope.new();
        for (n in 1..=3) {
            scope.spawn(() => {
                try sleep(Duration.ofMillis(n * 5));
                total += n;
            });
        }
    }
    println(total);
}
```

```output
6
```

Reach for `TaskScope` whenever a piece of work fans out into subtasks — querying multiple services,
processing files concurrently, or running a background listener alongside a client — so no subtask
can silently leak or outlive its parent.

## OS threads and synchronization (`std.thread` and `std.sync`)

Light tasks on one thread share one CPU core. For CPU-bound computation across multiple cores, or
work that calls blocking C code without yielding to Lyric's scheduler, `std.thread` provides real OS
threads, each running its own `std.task` scheduler:

- **`Thread.spawn(body)`** starts a new OS thread and returns a `Task<T> throws E` handle that you
  `await()` from any thread.
- **`Pool.new(n)`** (`Closeable`) maintains a fixed pool of `n` worker threads; `pool.spawn(body)`
  gives a task to the pool, the first thread with nothing else to run takes it, and `close()` waits
  for all of them to finish. Before 5.3, `spawn` handed the tasks to the threads each in turn.
- **`Pool.shared()`** is the program's own pool, a thread for each processor, started at its first
  use. It is there until the program ends and is not closed.
- **`parallelMap(xs, f)`** runs `f` across the program's pool — or the one `on:` names — and returns
  the mapped results in original order. Where a call fails, the pieces behind it that have not
  begun do not begin, and the error of the first failing element comes out.

Because OS threads execute truly in parallel, mutable state shared across threads **must** be
synchronized via `Channel<T>` or `std.sync`:

- **`Atomic<T>`** (`int`, `bool`, or any class / optional class reference) provides sequentially
  consistent atomic operations (`load`, `store`, `exchange`, `compareAndSet`, plus `fetchAndAdd` /
  `addAndFetch` on `Atomic<int>`).
- **`Mutex<T>`** protects a value `T` inside a scoped closure: `try m.lock { &val => ... }`. The
  mutable place `&val` cannot escape the closure, the lock releases automatically on return or
  `throw`, and a waiting task parks cooperatively on its scheduler rather than stalling other tasks
  on that thread.
- **`RwLock<T>`** allows concurrent readers (`rw.read { val => ... }`) and exclusive,
  writer-preferring writers (`rw.write { &val => ... }`).
- **`Once`** runs initialization at most once across any number of threads (`once.run { ... }`), and
  **`Semaphore`** bounds concurrent access with `acquire()`, `tryAcquire()`, and `release()`.

A pool's task stays on the thread that began it. One that never waits holds that thread, and the
tasks given after it begin on the others.

```lyric
import std.io { println };
import std.sync { Atomic, Mutex };
import std.thread { Pool, Thread, parallelMap };

fn main(): void throws Error {
    let hits = Atomic<int>.new(0);
    let total = Mutex<int>.new(0);

    let t1 = Thread.spawn(() => {
        hits.fetchAndAdd(1);
        try total.lock { &n => n += 10; };
    });
    let t2 = Thread.spawn(() => {
        hits.fetchAndAdd(1);
        try total.lock { &n => n += 32; };
    });
    try t1.await();
    try t2.await();

    var pooled = 0;
    {
        using let pool = Pool.new(2);
        let a = pool.spawn(() => 20);
        let b = pool.spawn(() => 22);
        pooled = (try a.await()) + (try b.await());
    }

    let squares = try parallelMap([1, 2, 3, 4], (x) => x * x);
    let sum = try total.lock { &n => n };
    println(f"hits={hits.load()} sum={sum} pooled={pooled} squares={squares.iter().join(",")}");
}
```

```output
hits=2 sum=42 pooled=42 squares=1,4,9,16
```

> **Warning:** Unsynchronized mutation of shared globals or class fields from multiple OS threads is
> a **data race** (`@Allow("global-var-without-sync")` suppresses the compiler check only when you
> guard the global yourself). Also remember lock **poisoning**: if a task panics while holding a
> `Mutex`, `RwLock`, or `Once`, the scheduler automatically unlocks it and marks it poisoned so any
> subsequent acquirer panics instead of observing torn invariants.

## Tasks (`std.task`) vs OS threads (`std.thread` + `std.sync`)

| Dimension | Cooperative tasks (`std.task`) | OS threads (`std.thread` + `std.sync`) |
|---|---|---|
| **Execution model** | Multiplexed on the current thread's scheduler; switches only at wait points (`sleep`, `await`, I/O, channels, locks, `yieldNow()`). | Scheduled preemptively by the OS kernel across multiple CPU cores; each thread runs its own `std.task` scheduler. |
| **Per-unit cost** | Very cheap (a stackful context on the thread); a server can hold thousands of tasks per thread. | OS thread stack & kernel resources; use `Pool.new(n)` or `parallelMap` rather than spawning thousands of threads. |
| **Shared state & safety** | Tasks on one thread never run simultaneously; state shared within one thread cannot race between wait points. | Threads run simultaneously; shared mutable state **must** go through `Channel<T>`, `Atomic<T>`, `Mutex<T>`, or `RwLock<T>`. |
| **Blocking calls** | A CPU loop or blocking C call without a wait point stalls all other tasks on the same thread. | Blocking one thread does not stall tasks on other threads. |
| **Structured lifetime** | `using let scope = TaskScope.new();` cancels siblings on error and awaits every child. | `Thread.spawn` returns a `Task<T>` to `await()`; `using let pool = Pool.new(n);` drains workers on `close()`. |
| **Best suited for** | Network servers, concurrent I/O, timers, pipelines, fan-out requests. | CPU-bound work (`parallelMap`), parallel pipelines, wrapping blocking native C libraries. |

The next chapter puts cooperative tasks to work on files, processes, and sockets:
[Files, processes, the network](files-processes-network.md).
