# Lyric

**Lyric 5.1.1** is a statically typed, garbage-collected systems and application language that compiles to native binaries through C (`zig cc`, Clang, or GCC), with a C runtime (`liblyr`), stackful coroutines, structured concurrency, and direct C FFI/embedding.

- **Website & Docs:** <https://lyriclang.de>
- **Normative Specification:** [lyriclang/lyric-spec](https://github.com/lyriclang/lyric-spec) (`5.0.0`)
- **4.x / Bytecode Line:** [v4.5.0](https://github.com/lyriclang/lyric/releases/tag/v4.5.0) — the 4.x line continues as [lyriclang/lyric-script](https://github.com/lyriclang/lyric-script).

![CI](https://github.com/lyriclang/lyric/actions/workflows/ci.yml/badge.svg)

Source files use `.lyr`.

## Highlights in Lyric 5

- **Native compilation through C:** compiles modules, monomorphized generics, and checked arithmetic to C (`zig`, `clang`, or `gcc`, with cross-compilation via `zig cc`), backed by deterministic content-hashed C caching and 32-bucket instance emission.
- **Generational Immix GC (`liblyr`):** inline bump allocation, card barriers, safepoints without signals, precise heap maps, parallel marking for large heaps, and `--gc boehm` available for comparison.
- **Zero-table checked errors:** typed `throws` sets, mandatory `try` / `try?` / `try!` call marks, `using let` (`Closeable` with `Error = never` default inference), `defer`, and full panic backtraces.
- **Stackful coroutines & concurrency:** symmetric generators (`yield`, `sequence { }`), cooperative tasks (`std.task.spawn`, `TaskScope`, cancellation, channels, `Select`), and multi-threaded `std.thread` pools.
- **Compile-time evaluation & hygienic macros:** `comptime` IR interpreter, `std.meta`, interface conformance synthesis (`Equatable`, `Hashable`, `Ordered`, `Clone`, `Debug`, `Codable`), `embed(path)`, and `std.syntax` procedural/attribute macros.
- **C FFI & library embedding:** `extern "C"`, `@Layout(C)` structs, enums, and vtable interfaces, nullable C function pointers, `unsafe` pointer ops (`Ptr.of`, `copyBytes`), `lyric bindgen`, and `lyric build --lib` (`--shared`, `--runtime shared`) generating `<name>.h` + `lyr_init`.
- **Unified `lyric` CLI & IDE tooling:** `build`, `run`, `check`, `test`, `bench`, `fmt`, `doc`, `api`, `fix --from-4`, `explain`, `toolchain`, built-in `lyric lsp` (LSP 3.17) and `lyric dap` (LLDB).

## Example

```lyric
import std { io { println }, math { pi } };

enum Shape :: Debug {
    Circle(float),
    Rectangle(float, float);

    fn area(): float {
        return match (this) {
            Circle(r) => pi * r * r,
            Rectangle(w, h) => w * h,
        };
    }
}

fn main(): void {
    let shapes: Shape[] = [.Circle(2.5), .Rectangle(3.0, 4.0)];
    for (s in shapes) {
        println(f"{s:?}: area = {s.area():,.2f}");
    }
}
```

Run it directly with:

```bash
lyric run example.lyr
```

Output:

```
Shape.Circle(2.5): area = 19.63
Shape.Rectangle(3.0, 4.0): area = 12.00
```

## Quick start

Requirements:

- **.NET 10 SDK** (to build the toolchain from source)
- **A C compiler:** `zig` (`>= 0.14`, recommended `0.16.0` in [`tooling/zig-version`](tooling/zig-version), or installed via `lyric toolchain install zig`), `clang` (required for `asan`/`tsan`), or `gcc`

Build, test, and inspect the toolchain from source:

```bash
dotnet build -c Release
dotnet test -c Release
dotnet run --project src/Lyric5 -c Release -- --version
```

Create and run a new package:

```bash
lyric new myapp
cd myapp
lyric run
```

## Repository layout

```
lyric/
├── runtime/              Lyric 5 C runtime (liblyr): Immix/Boehm GC, coroutines, panic/unwind, std C shims
├── src/
│   ├── Lyric5/           → lyric         Lyric 5 NativeAOT CLI (`build`, `run`, `test`, `lsp`, `dap`, ...)
│   ├── Lyric5.Toolchain/ C toolchain driver, targets, profiles, content-hashed runtime & C unit cache
│   ├── Lyric5.Compiler/  C emitter (CEmitter) & release-profile IR optimization
│   ├── Lyric5.Build/     Package manager, resolver, lockfile, native/vendor builds, test & bench runners
│   ├── Lyric5.Doc/       API/doc extractor & reference generator
│   ├── Lyric.Core/       Diagnostics catalog (`diagnostics.toml`), source manager, spans
│   ├── Lyric.Frontend/   Lexer, parser, resolver, type checker, IR lowering, comptime interpreter, formatter
│   ├── Lyric4.Frontend/  Frozen Lyric 4.6 front end used by `lyric fix --from-4`
│   └── Lyric.Lsp/        Language Server Protocol 3.17 implementation
├── stdlib5/              Standard library in Lyric (`std.core`, `std.io`, `std.task`, `std.net`, `std.term`, ...)
├── tests/                xUnit test suites (`Lyric.Tests.*`, `Lyric5.Tests`)
├── examples/             Verified sample programs & multi-module/FFI/macro packages
├── docs/book/            The Lyric Book (5-part verified guide)
├── tools/Site/           Static website & search builder (`lyriclang.de`)
├── tooling/              Conformance wrapper, diagnostic catalog generator, TextMate grammar, release keys
└── design/v5/            Design rationale documents (`spec/00`–`14`)
```

## Documentation

| Resource | Contents |
|---|---|
| [`docs/book/`](docs/book/) | *The Lyric Book* — five-part hands-on language & tooling curriculum |
| [lyriclang/lyric-spec](https://github.com/lyriclang/lyric-spec) | Normative grammar, semantics, CLI/ABI specification & conformance suite (pinned in [`spec.pin`](spec.pin)) |
| [`docs/archive/5.0/STATUS.md`](docs/archive/5.0/STATUS.md) | Milestone history (M0–M18) & architectural measurements, archived |
| [Issues](https://github.com/lyriclang/lyric/issues) | Planned and ongoing work, by label |
| [`CHANGELOG.md`](CHANGELOG.md) | Release notes from v1.0.0 through v5.1.1 |
| [`CONTRIBUTING.md`](CONTRIBUTING.md) | Branches, channels, the life of a change, style and checks |

Build and link-check the website locally (against a local `lyric-spec` checkout):

```bash
dotnet run --project tools/Site -c Release -- --out artifacts/site --version 5.1 --spec ../lyric-spec
dotnet run --project tools/Site -c Release -- check --site artifacts/site/5.1
```

## Versioning

From v1.0 the project follows semantic versioning (`vMAJOR.MINOR.PATCH`):

| Component | Increments on |
|---|---|
| MAJOR | incompatible language or standard library change |
| MINOR | backwards-compatible additions |
| PATCH | backwards-compatible fixes |

## Release channels

- **dev** — development builds with no stability guarantees (`5.1.0-dev.<date>+<sha>` after 5.0.0).
- **Stable** — signed archives per Tier 1 target (`linux-x64`, `linux-arm64`, `win-x64`, `osx-arm64`) tagged as `vX.Y.Z`.

Windows and Linux are tested in full by every change. macOS is tested as far as possible: nightly, and for every
release. Its archives follow those of Windows and Linux, usually within a day, and `lyric toolchain install` takes
the newest version that has one for your system.

## License

[MIT](LICENSE)
