# C libraries

Lyric compiles through C, and C is the one foreign language it talks to directly. This chapter
covers declaring and calling C functions, sharing structs, enums, interfaces, strings, pointers,
callbacks, and GC handles across the boundary, loading shared libraries dynamically, generating
bindings from headers, and linking native code in `lyric.toml` and `build.lyr`.

Complete working packages live in [`examples/ffi`](../../examples/ffi),
[`examples/native-prebuilt`](../../examples/native-prebuilt), and
[`examples/raylib`](../../examples/raylib).

## Calling C with `extern "C"`

Declare a C function with `extern "C" fn` (or group several inside an `extern "C" { ... }` block).
Because the C standard library is always linked, libc functions like `abs`, `strlen`, or `printf`
can be called right away:

```lyric
import std { ffi { CStr }, io { println } };

extern "C" {
    fn abs(n: int32): int32;
    fn strlen(s: CStr): uint;
}

fn main(): void {
    println(f"{abs(-7)} {strlen("hello")}");
}
```

```output
7 5
```

Match C's exact ABI types in `extern "C"` signatures: C's `int` is `int32` (32 bits), whereas
Lyric's `int` is `int64` (64 bits). You can also rename a symbol with `= "c_name"`, or accept C
variadic arguments with a trailing `, ...` (where `float32` promotes to `float` and smaller integers
and `bool` promote to `int` according to C's default argument promotions).

> **Note:** Calling an `extern "C"` function is **not** `unsafe` by itself; the compiler enforces
> at compile time (`LYR-SEM0099`) that every parameter and return type can cross into C (`int*`,
> `uint*`, `float`, `float32`, `bool`, `char`, `Ptr<T>`, `?Ptr<T>`, `CStr`, `?CStr`,
> `extern "C" fn(...)`, `?extern "C" fn(...)`, `@Layout(C)` structs/enums, and `@Layout(C)`
> interfaces). Managed Lyric types such as `string`, `T[]`, `Slice<T>`, `throws` clauses, and
> regular classes are refused.

## C strings (`CStr`) and function-pointer coercions

`CStr` (`std.ffi.CStr`) represents a borrowed NUL-terminated `const char *`; `?CStr` represents one
that may be `NULL`. Call `cstr.length()` to count bytes before NUL or `try cstr.toString()` to
decode UTF-8 into a Lyric `string` (throwing `Utf8Error` on invalid bytes).

Passing a Lyric `string` where C expects `CStr` or `?CStr` converts without copying for the duration
of the call — and this coercion works identically for **both** `extern "C"` declarations and
`extern "C" fn(...)` function-pointer values (including `null` for `?CStr`):

```lyric
import std { ffi { CStr }, io { println } };

fn measure(s: ?CStr): int {
    if (let text = s) {
        return text.length();
    }
    return -1;
}

fn main(): void {
    let fnPtr: extern "C" fn(?CStr) -> int = measure;
    println(f"{fnPtr("lyric")} {fnPtr(null)}");
}
```

```output
5 -1
```

## `@Layout(C)` structs, enums, and interfaces

### Structs

By default, the compiler is free to reorder or optimize struct fields. Mark a struct `@Layout(C)` to
keep its fields in declaration order using the target's C ABI alignment and padding rules. Use `var`
on fields that C or Lyric mutates in place.

### Without padding, or aligned further

`@Packed` lays a struct out without padding, as the record of a file or a packet often is, and `@Align(n)` aligns it
to `n` bytes, a power of two up to 16:

```lyric
import std.core { sizeOf };
import std.io { println };

@Packed
struct Header { var kind: uint8, var length: int32, var tag: uint8[3] }

@Align(16)
struct Lane { var value: float32 }

fn main(): void {
    var header = Header { kind = 1u8, length = 40i32, tag = [1u8, 2u8, 3u8] };
    header.length += 2i32;
    println(f"{sizeOf<Header>()} {header.length} {sizeOf<Lane>()}");
}
```

```output
8 42 16
```

Both say only how the struct lies; to cross into C it says `@Layout(C)` as well. A field of a packed struct is read
and written like any other, but one that C would align — an `int32` after a byte — gives no address: `&header.length`
and a `&` argument are refused, and a copy in a variable is what a pointer can take. Its fields are numbers, `bool`,
`char`, raw pointers, `@Layout` enums, other packed structs and inline arrays of bytes.

### Unions

`union` declares fields that share one storage, laid out as C's union: its size is the largest field's.

```lyric
import std.core { sizeOf };
import std.io { println };

union Number { i: int64, d: float64, bytes: uint8[8] }

fn main(): void {
    var n = Number { d = 1.5 };
    println(f"{sizeOf<Number>()}");
    unsafe {
        println(f"{n.bytes[7]}");
    }
    n.i = 41;
    unsafe {
        println(f"{n.i}");
    }
}
```

```output
8
63
41
```

A value is written with exactly one field. Writing a field needs no `unsafe`; reading one does, as nothing records
which field was written last. The fields are what C holds — numbers, `bool`, `char`, raw pointers, `@Layout(C)`
structs, other unions and inline arrays of these — so no string or object, and a union crosses into C as it is. It
has no `==` and no interfaces, and is not evaluated at compile time. `{n:?}` shows `Number { .. }`, the name alone.

### Bit fields

`bits` names ranges of the bits of one unsigned integer, the way a register or a flags word is described.

```lyric
import std.io { println };

enum Speed { Slow, Fast, Turbo }

bits Control: uint32 {
    ready: bool at 0,
    mode: uint8 at 1..=3,
    speed: ?Speed at 4..=5,
    offset: int8 at 8..=11,
}

fn main(): void {
    var control = Control { ready = true, mode = 3u8, offset = -2i8 };
    println(f"{control as uint32}");
    control.mode += 1u8;
    control.speed = Speed.Turbo;
    println(f"{control.mode} {control.offset} {control as uint32}");
}
```

```output
3591
4 -2 3625
```

A field is a `bool` of one bit, an integer of as many bits as its range has — a signed one carries its sign — or an
enum whose variants carry nothing. A variant's bits are the integer it has (`= 2`), else its position. Where not
every pattern of the range names a variant, the field is `?E`, and `null` is what the others read as; it is
written an `E`, never `null`. Bit ranges do
not overlap, and the compiler computes the shifts itself, so the layout is the same on every target.

An omitted field is zero bits. Writing a field leaves every other bit, those no field names too. A number that
does not fit is refused where it is written as a literal, and panics where it is computed. `as` gives the integer
and takes one back. A field has no address, a value has no `==`, `{control:?}` shows the fields as a struct's are shown, followed by the integer where a bit no field names is set, and `bits`, `at` stay names elsewhere. A `bits`
value crosses into C as a struct of its one integer.

### Enums and `CEnum`

An enum without payloads marked `@Layout(C)` (C's `int`) or `@Layout(uint8)` (or any fixed-width
integer type) crosses C by value as that integer. Variants count up from `0`, or from any explicit
integer literal after `=`:

```lyric,no_run
import std.ffi { CEnum };

@Layout(C)
enum Mode :: CEnum {
    Read = 1,
    Write = 2,
    Exec = 4,
    After,
}
```

If C returns an integer that matches no variant, Lyric panics immediately with `LYR-RT0021`. Where
a C struct stores an enum as a plain integer field, conform the enum to `CEnum` to get `Mode.from(n)`
(returning `?Mode`) and `mode.value()`.

### `@Layout(C)` interfaces (ABI-stable vtables)

For plugin boundaries between a Lyric host and a Lyric-built shared library (`--lib --shared`), you
can mark a `pub interface` with `@Layout(C)`. The compiler fixes its vtable layout in declaration
order and records a layout hash that `Library.verifyInterface<I>()` checks at load time.

### Nullable C function pointers (`?extern "C" fn(...)`)

A C struct of optional callbacks can use `?extern "C" fn(...)` directly as a field type. It occupies
one C function pointer with `NULL` representing `null`, and narrows cleanly with `if (let cb = ...)`:

```lyric
import std.io { println };

@Layout(C)
struct Hooks {
    onDone: ?extern "C" fn(int) -> int,
}

fn double(x: int): int {
    return x * 2;
}

fn main(): void {
    let empty = Hooks { onDone = null };
    let active = Hooks { onDone = double };
    let r1 = if (let f = empty.onDone) f(21) else -1;
    let r2 = if (let f = active.onDone) f(21) else -1;
    println(f"{r1} {r2}");
}
```

```output
-1 42
```

## Raw pointers: `*T` and `*mut T`

C's pointers are written with a star: `*T` reads, as C's `const T *`, and `*mut T` writes too, as
`T *`. A `?*T` may be null. No import is needed, and the star binds as `?` does: `*uint8[16]` is a
pointer to an array, `(*uint8)[16]` an array of pointers.

An array's `asPtr()`, which `import std.ffi` brings, gives a `*mut T`.

A `*mut T` stands wherever a `*T` is expected, and every pointer where a `*void` is. Nothing goes
the other way by itself.

`p as *mut T` turns a `*T` back into a pointer that writes. Nothing checks that the memory
may be written, so it is written in an `unsafe` block:

```lyric,no_run
fn open(r: *int32): *mut int32 {
    unsafe {
        return r as *mut int32;
    }
}

fn main(): void {
}
```

```lyric
import std.ffi;
import std.io { println };

extern "C" {
    fn abs(n: int32): int32;
    fn strlen(s: *uint8): uint;
}

fn main(): void {
    let bytes: uint8[] = [104u8, 105u8, 0u8];
    let text: *uint8 = bytes.asPtr();
    println(f"{strlen(text)} {abs(-2)}");
}
```

```output
2 2
```

### A type without content

A library often hands out a pointer to a struct whose content is its own business, as C's own `FILE` is.
`type Name;` in the block declares it by name:

```lyric,no_run
import std.ffi { CStr };

extern "C" {
    type File;
    fn fopen(path: CStr, mode: CStr): ?*mut File;
    fn fclose(file: *mut File): int32;
}

fn main(): void {
    if (let file = fopen("notes.txt", "r")) {
        let _ = fclose(file);
    }
}
```

It stands behind a pointer and nowhere else: there is no value of it, no size, no field and no element. Two such
types are two different types, so a handle of one kind is not accepted where another belongs. Like every
pointer it widens to `*void`, and `p.cast<File>()` comes back from there. The name stays the one the C library gives it.

### Elements and fields

In an `unsafe` block `p[i]` is the `i`th value from where `p` points, and `p.x` the field `x` of
the struct there. Both are the memory itself: a field is read or written without the whole struct
being copied, and through a `*T` nothing is written. A negative `i` is before `p`; nothing checks
that any of it is there.

```lyric
import std.ffi;
import std.io { println };

@Layout(C)
struct Point { var x: int32, var y: int32 }

fn main(): void {
    let points: Point[] = [Point { x = 1i32, y = 2i32 }, Point { x = 3i32, y = 4i32 }];
    let p: *mut Point = points.asPtr();
    unsafe {
        p.x = 10i32;
        p[1].y += 1i32;
        println(f"{p.x} {p[1].x} {p[1].y}");
    }
}
```

```output
10 3 5
```

A field is written where it is declared `var`, as anywhere else. A member of the pointer itself —
`read`, `write`, `offset`, `cast`, `address`, or one an `extend` adds — comes before a field of the
same name: that field is `p[0].offset`. A method of the struct is called as `p[0].sum()`.

### Addresses

`&x` handed to a pointer parameter of a C function is the address of `x`, for the call — no
`unsafe` block is needed. In an `unsafe` block `&x` is also a pointer wherever one is expected: a
binding with a type, a field, a return, a Lyric function's parameter. A `var` gives a `*mut T`; a
`let`, a parameter or a field not declared `var` gives a `*T` only.

```lyric
import std.io { println };

extern "C" {
    fn frexp(x: float64, exponent: *mut int32): float64;
}

fn main(): void {
    var exponent: int32 = 0i32;
    let fraction = frexp(8.0, &exponent);
    unsafe {
        let p: *mut int32 = &exponent;
        p[0] += 10i32;
    }
    println(f"{fraction} {exponent}");
}
```

```output
0.5 14
```

The address is good for as long as what it names is: a pointer to a local must not be kept beyond
the function, which nothing checks. A variadic argument of a C function has no parameter type to
say a pointer is meant; `Ptr.of(&x)`, in an `unsafe` block, gives one there.

### Arrays and views

Where a C function takes a pointer, an array, a `Slice<T>` or an inline array `T[N]` of the
pointee's type may stand: C gets the address of the first element, for the call. A `StringView`
stands for a `*uint8`, which only reads. An empty one gives an address too, never null; nothing is
there to read. An inline array handed to a `*mut` has to be a `var`, as C writes it where it lies.

```lyric
import std.io { println };

extern "C" {
    fn memset(to: *mut void, byte: int32, count: uint): *mut void;
    fn memcmp(a: *void, b: *void, count: uint): int32;
}

fn main(): void {
    var buffer: uint8[4] = [1u8, 2u8, 3u8, 4u8];
    let wanted: uint8[] = [7u8, 7u8];
    memset(buffer, 7i32, 2);
    println(f"{memcmp(buffer, wanted, 2)} {buffer[0]} {buffer[2]}");
}
```

```output
0 7 3
```

## `unsafe { ... }` and `Ptr<T>`

`Ptr<T>` (`std.ffi.Ptr`) is the same type as `*mut T`: a non-null pointer to `T` (`?Ptr<T>` may be `null`). Operations that
dereference raw memory, perform pointer arithmetic, or manually manage C heap allocations require an
`unsafe { ... }` statement block, where you take responsibility for pointer validity, alignment, and
lifetimes:

- **`Ptr.of(&place)`**: takes a pointer to a mutable local `var`, a `var` struct field, or an array
  element `&xs[i]` (must not outlive the storage).
- **`p.read()` / `p.write(v)`**, **`p[i]`**: load or store a `T` at `p`. Raw memory holds any value that refers to nothing
  the collector manages: numbers, `bool`, `char`, pointers, and structs, enums with or without a payload, tuples,
  optionals and inline arrays of those, in the layout Lyric gives them — no `@Layout(C)` needed. A class, a `string`,
  an array, a view, an interface value or a closure anywhere in it is refused (`LYR-SEM0099`), since the collector does
  not look there and would free what it refers to; a generic function is checked at each instance.
- **What C reads is another question.** A pointer handed to C — a parameter, a result, a `@Layout(C)` struct's field —
  should point at what C holds. `*mut Plain` of a struct without `@Layout(C)` is warned of there (`LYR-SEM0214`), since
  Lyric lays `Plain` out by its own rules; from edition 5.4 it is an error. Put `@Layout(C)` on the struct where C reads
  its fields, or declare `*void` and hand it `cast<void>()` where C only keeps the address. A pointer at a C type
  without content, or at a struct without a field, is a handle and crosses without a word.
- **`p.offset(n)` / `p.cast<U>()`**: advances by `n` elements of `T`, or reinterprets as `Ptr<U>`.
- **`p.address()` / `Ptr<T>.fromAddress(addr)`**: converts to/from a raw `uint` address (`address()`
  is safe; `fromAddress` is `unsafe`).
- **`alloc<T>(count)` / `free(p)` / `copyBytes(dst, src, count)`**: zero-initialized C heap
  allocation (`calloc`), deallocation (`free`), and overlap-safe byte copying (`memmove`).
- **Safe array/slice pointers**: `xs.asPtr()` and `slice.asPtr()` obtain a `Ptr<T>` without `unsafe`
  (the array must stay alive as long as C uses the pointer; Lyric's collector is non-moving).
- **`keepAlive(x)`**: holds what `x` holds up to this call, with no work at run time and without `unsafe`. A pointer
  in a field or in raw memory (`alloc`) holds nothing, since the collector does not follow it, and an array whose last
  use stands before C's last use of its pointer may be collected in between. Take the pointer, use it, then say
  `keepAlive(xs)`. It takes any value that refers to something: a view, a `string`, an object, a closure, a struct.
- **Equality & hashing**: `Ptr<T>` conforms to `Equatable & Hashable`, so pointers can be compared
  with `==` and used as keys in `Map` or `Set`.

```lyric
import std {
    ffi { Ptr, alloc, copyBytes, free },
    io { println },
};

@Layout(C)
struct Pair {
    var a: int,
    var b: int,
}

fn main(): void {
    var pair = Pair { a = 10, b = 20 };
    let xs = [1, 2, 3];
    let seen = Map<Ptr<int>, string>.new();

    unsafe {
        let pb = Ptr.of(&pair.b);
        pb.write(99);
        let pSame = Ptr<int>.fromAddress(pb.address());
        seen.insert(pb, "pair-b");

        let px = Ptr.of(&xs[1]);
        px.write(77);

        let buf = alloc<uint8>(4);
        buf.write(65u8);
        buf.offset(1).write(66u8);
        copyBytes(buf.offset(2), buf, 2);
        println(f"{pair.b} {xs[1]} {pb == pSame} {seen.get(pSame) ?? "-"} {buf.offset(2).read()} {buf.offset(3).read()}");
        free(buf);
    }
}
```

```output
99 77 true pair-b 65 66
```

Calling `Ptr.of`, `Ptr.read`, `Ptr.write`, `Ptr.offset`, `Ptr.cast`, `Ptr.fromAddress`, `alloc`,
`free`, `copyBytes`, or `GcHandle.from` outside `unsafe { ... }` is rejected with `LYR-SEM0233`:

```lyric,compile_fail=LYR-SEM0233
import std.ffi { Ptr };

fn main(): void {
    var x = 1;
    let _ = Ptr.of(&x);
}
```

> **Warning:** `unsafe { ... }` is a **statement block**, not an expression (`LYR-PAR0067`), so
> assign to an outer `var` instead of writing `let x = unsafe { ... };`. An `unsafe` block that
> contains no memory operation triggers the `unused-unsafe` warning (`LYR-SEM0234`).

## Callbacks, `GcHandle<T>`, and errors across C

- **Stateless function pointers**: a top-level `fn` or non-capturing lambda converts directly to
  `extern "C" fn(...)` (for example, passing a comparator to `qsort`).
- **Capturing closures (`Callback<C>`)**: when a C API takes a function pointer plus `void *userdata`
  (either as the first or last parameter), wrap a capturing closure in
  `Callback<extern "C" fn(Ptr<void>, ...) -> ...>.new((...) => { ... })`, pass `cb.function` and
  `cb.userdata` to C, and call `cb.release()` once C will no longer invoke it.
  - A `void`-returning `Callback` invoked from an external OS thread created by C safely marshals the
    call back to the Lyric thread that created the callback.
  - Calling a non-`void` callback from a non-Lyric thread panics with `LYR-RT0022`.
- **Pinning Lyric class objects (`GcHandle<T>`)**: use `GcHandle.pin(obj)` to obtain a `Ptr<void>`
  via `handle.asPtr()` that keeps `obj` alive across GC cycles while C holds it. Inside a callback,
  recover the object inside `unsafe` via `GcHandle<MyClass>.from(userdata).get()` (`LYR-RT0023` on
  type mismatch), and call `handle.release()` when done.
- **Errors across C (`stash` / `takeStashed`)**: `extern "C"` callbacks cannot `throw` through C
  stack frames. Instead, call `stash(err)` inside the callback and check `if (let e = takeStashed())
  { throw e; }` right after the C call returns.

## Dynamic shared libraries (`Library`)

`std.ffi.Library` loads `.so`, `.dylib`, or `.dll` plugins at runtime (`Library` conforms to
`Closeable`, so `using let lib = ...` closes it on scope exit):

- `Library.open(path)` / `Library.openResident(path)` (pins permanently with `RTLD_NODELETE` /
  `GET_MODULE_HANDLE_EX_FLAG_PIN`).
- `lib.symbol<extern "C" fn(...)>(name)` looks up a symbol and returns `?F`.
- `try lib.verifyAbi()` checks that a Lyric-built shared library matches the host runtime ABI
  version; `try lib.verifyInterface<I>()` additionally verifies that the plugin exports `@Layout(C)`
  interface `I` with an identical vtable layout (throwing `IoError` on mismatch).
- `lib.tryUnload()` runs a cooperative GC pass and unmaps the library only if no live objects,
  vtables, callbacks, or coroutine stacks still reference it, returning `UnloadResult` (`.Unloaded`,
  `.StillReferenced(reason)`, or `.KeptByPlatform`).

```lyric,no_run
import std { ffi { Library }, io { println } };

@Layout(C)
pub interface Greeter {
    fn greet(delta: int): int;
}

fn loadPlugin(path: string): void throws Error {
    using let lib = try Library.open(path);
    try lib.verifyAbi();
    try lib.verifyInterface<Greeter>();
    if (let make = lib.symbol<extern "C" fn(int) -> Greeter>("greeter_make")) {
        let g = make(5);
        println(g.greet(4));
    }
    let _ = lib.tryUnload();
}
```

## C in the package (`[native]` and `[native.vendor]`)

Your own C sources live in the package and are compiled alongside your Lyric code via `lyric.toml`:

```toml
[native]
sources = ["native/*.c"]
include = ["native/include"]
defines = ["RAYLIB_STATIC", "LEVEL=2"]
```

Every C source automatically sees `<lyric.h>` and the `include` directories of direct dependencies.
Per-OS and per-target tables layer on top of `[native]`:

```toml
[native.linux]
libs = ["X11"]
pkgConfig = ["sdl2", "zlib"]

[native.macos]
frameworks = ["Cocoa", "IOKit", "CoreVideo"]

[native.x86_64-linux-gnu]
archives = ["native/lib/x86_64-linux-gnu/libraylib.a"]

[native.windows]
dylibs = [{ dll = "native/windows/greet.dll", lib = "native/windows/libgreet.dll.a" }]
```

External C sources do not need to be copied into your repo: `[native.vendor]` fetches git tags/revs
or SHA-256-pinned `.tar.gz`/`.zip` archives into the user cache, pins them in `lyric.lock`, and
exposes them under `@name/` paths (add them cleanly with `lyric add <name> --vendor ...`):

```toml
[native.vendor]
raylib = { git = "https://github.com/raysan5/raylib", tag = "5.5" }

[native]
sources = ["@raylib/src/rcore.c", "@raylib/src/utils.c"]
include = ["@raylib/src"]
```

A program and its C are compiled for the baseline CPU of the target, so what is built on a new
machine also runs on an older one. C that uses vector or bit-manipulation extensions asks for them
itself — `__attribute__((target("avx2")))` on the function that uses them, after a check at run
time that the processor has them. A package that may assume them builds with [`targetCpu`](getting-started.md#the-cpu-a-build-may-assume), which compiles this C for that CPU too.

## Bindings from headers (`lyric bindgen`)

Rather than transcribing hundreds of `extern "C"` declarations by hand, let the build generate a
target-accurate module from a C header:

```toml
[native]
bindings = [{ header = "@raylib/src/raylib.h", module = "rl" }]
```

Or write the generated module directly to stdout so you can inspect or check it in:

```sh
lyric bindgen native/geo.h --target x86_64-linux-gnu > src/geo.lyr
```

`bindgen` maps `const char *` to `?CStr`, `T *` to `?Ptr<T>`, C structs to `@Layout(C)` structs
with `var` fields, function pointers to `extern "C" fn(...)`, enums to integer constants, and simple
numeric/string `#define`s to constants, while listing unsupported constructs (unions, bitfields,
`static inline` functions, function-like macros) in a comment at the bottom. A struct C lays out
another way than `@Layout(C)` would — packed, or with a raised alignment — is listed there too; the
C compiler is asked for each struct's size, alignment and field offsets. A pointer to it is a
`?Ptr<void>`.

## Custom builds (`build.lyr`) and exporting to C (`--lib`)

- **Build scripts (`build.lyr`)**: place a `build.lyr` at the package root importing `std.build`
  when linking depends on environment variables, SDK paths, or target checks:
  - `build.target()` (`triple`, `os`, `arch`, `isHost`), `build.rerunIfEnvChanged(...)`,
    `build.rerunIfChanged(...)`.
  - `build.cLibrary(name).sources(...).include(...).define(...).flags(...).compile()`.
  - `build.linkSearch(dir)`, `build.linkLib(name)`, `build.linkArchive(path)`,
    `build.linkFramework(name)`, `build.pkgConfig(name)`, `build.besideBinary(paths...)`.
  - `build.cEnv()` (`CC`, `AR`, `CFLAGS`) and `build.vendorDir(name)` for driving CMake/Make via
    `std.process.Command`.
  - A script runs before anything reads the package's modules — `build`, `run`, `check`, `test`, `bench`,
    `doc` and `api` —, in a package with programs and in a library alike.
  - Dependency build scripts run only when opted in via `[trust] build-scripts = ["dep"]` in
    `lyric.toml`.
- **Exporting Lyric to C**: mark `pub fn`s with `@Export` (or `@Export("c_symbol")`) in
  `src/lib.lyr` and run `lyric build --lib` (or `--shared`) to emit `lib<name>.a` / shared library +
  `<name>.h` (see [`examples/embedded-host`](../../examples/embedded-host)).
- **Linker diagnostics**: `LYR-LNK0001` flags missing symbols at their `extern "C"` declaration,
  `LYR-LNK0002` flags missing libraries/frameworks in `lyric.toml`, and `LYR-LNK0003` flags
  duplicate symbols across packages. Build with `-v` to inspect exact `zig cc` invocations.

The next chapter explores compile-time computation and metaprogramming:
[Comptime and macros](comptime-and-macros.md).
