# Getting started

This chapter walks through installing the Lyric toolchain, creating a package, and running, checking, formatting, and testing your code. Lyric compiles programs through C into a single native binary, so alongside the Lyric toolchain you will have a C compiler ready to produce executables for your machine.

## Installing the toolchain

Lyric 5 is released as stable versions (tagged `vX.Y.Z`) and built continuously as the `dev` channel, from every change on `develop`. Both are published on the [Download](../download/) page and on [GitHub](https://github.com/lyriclang/lyric/releases): the archives are named `lyric-<version>-linux-x64.tar.gz`, `-linux-arm64.tar.gz`, `-osx-arm64.tar.gz`, `-osx-x64.tar.gz` and `-win-x64.zip`. Windows and Linux are tested in full by every change; macOS is tested as far as possible, nightly and for every release, so its archive can follow the others' by a day. Until it does, `lyric toolchain install` on a Mac installs the newest version that has one for it and says that a newer one is not there yet.

Download the archive for your platform and unpack it into a directory of its own on your `PATH`, for example `~/.local/lyric`. The archive holds the toolchain at its top level, with no folder around it:

```sh
mkdir -p ~/.local/lyric
tar -xzf lyric-*-linux-x64.tar.gz -C ~/.local/lyric   # the archive of your platform
export PATH="$HOME/.local/lyric:$PATH"
```

On Windows, `Expand-Archive -Path lyric-*-win-x64.zip -DestinationPath "$env:LOCALAPPDATA\lyric"` unpacks it, and the directory goes on your `PATH` (in Windows Settings, "Edit environment variables for your account", the `Path` of your user).

The archive contains the compiler CLI (`lyric`), the standard library (`std`), and the C runtime source. To turn emitted C into native machine code, Lyric uses `zig` (`0.16.0`) by default. Install the pinned `zig` toolchain directly with:

```sh
lyric toolchain install zig
```

Lyric stores managed compilers under `~/.lyric`, checking there before your `PATH`. An existing `zig`, `clang`, or `gcc` on your `PATH` also works, and setting `LYRIC_CC` overrides both. Verify your setup with `--version`:

```text
$ lyric --version
lyric 5.0.0
  edition     5
  c compiler  zig 0.16.0 (/usr/bin/zig)
```

The runtime is shipped prebuilt for tier-1 targets. The first time you build with a different C compiler, target triple, or sanitizer profile, Lyric compiles the runtime from C once and caches it for subsequent builds.

## When something does not work

`lyric doctor` checks what a build needs — a C compiler of the version this toolchain is tested with that can compile, writable `LYRIC_HOME` and cache directories, the default toolchain on your `PATH` — and says what is wrong and what to do about it. It exits 1 when it finds a problem. A process of another installed toolchain (a package that asks for a different version starts that version's compiler and language server) is only a `note`: it does not change the exit code, and `lyric toolchain remove` of that version is refused until the process ends.

## Managing multiple toolchains

`lyric toolchain` keeps multiple compiler versions side by side under `~/.lyric` (override with `LYRIC_HOME`) and verifies cryptographic signatures and hashes before activating any download. Put `~/.lyric/bin` on your `PATH` to run your chosen default:

```sh
lyric toolchain install stable     # or dev, or an explicit version such as 5.0.0
lyric toolchain list               # installed toolchains (--available lists remote channels)
lyric toolchain default 5.0.0
lyric toolchain update             # fetch the newest build on the active channel
lyric toolchain remove 5.0.0       # delete a version (not the default)
```

`remove` first checks that no process uses the version. On Windows a running program — an editor's language server, say —
keeps its files, so the command refuses and names the process; close it and run `remove` again, or add `--force` to remove
the version at once and have the next `lyric toolchain` command delete what the process still held. Linux and macOS delete a
running file without complaint.

A package can also declare the minimum toolchain version it requires inside `lyric.toml`:

```toml
[package]
name = "hello"
version = "0.1.0"
toolchain = "5.1"
```

Inside that package, `lyric` automatically selects an installed toolchain matching `5.1` or newer (or prompts to install one in an interactive terminal). You can override that selection at any time with `LYRIC_TOOLCHAIN=local` or `LYRIC_TOOLCHAIN=5.1.0`. Where a package needs a fix from a specific development snapshot, pin the date tag such as `toolchain = "5.0.0-dev.20261119"`.

`lyric toolchain` queries the primary mirror first and falls back to GitHub if needed, validating signatures against embedded channel keys. (`LYRIC_MIRROR` and `LYRIC_MIRROR_KEY` configure a custom mirror.) To verify an initial download manually before you have `lyric` installed, use [minisign](https://jedisct1.github.io/minisign/) with the channel public key:

```text
dev      RWQM0eXpRYf8iCHBHUgYJPQOdE1oXy+fpGIov6Kz1PlP7Wp2llW+CCOv
stable   RWRzuPHBZrHnLIGQOgkuBJqmlH9C0P5rHYKFHlPd/8S1dreWrbTox657
reserve  RWShnZuifvfSSrKoQURRq3baivxxQTHuAXLJxOgsLU0Sz/R1JJ1P8RTH
```

To inspect every active setting — the chosen C compiler, target, profile, and lint levels together with where each setting came from — run `lyric env`.

## Creating your first package

Every Lyric program lives in a **package**: a directory containing a `lyric.toml` manifest and source files under `src/`. Create a new binary package with `lyric new`:

```sh
lyric new hello
```

```text
created program package 'hello' in /home/you/hello
```

> **Tip:** Use `lyric init` to turn an existing directory into a package, or add `--lib` to create a library package instead of an executable program.

Inside `hello/`, you will find two files and a `.gitignore`:

1. **`lyric.toml`** — the package manifest, declaring the package name, version, dependencies, profiles, and lint settings:

```toml
[package]
name = "hello"
version = "0.1.0"
```

2. **`src/main.lyr`** — the entry point of your program:

```lyric
import std.io { println };

fn main(): void {
    println("Hello, world!");
}
```

```output
Hello, world!
```

Every program begins at `fn main(): void`. Statements end with `;`, and `import std.io { println };` brings the [`println`](../std/io/) function from the standard library's I/O module into scope.

## Running, building, and checking

Move into the package directory and run `lyric run` to compile and execute the program:

```text
$ cd hello
$ lyric run
   Compiling hello v0.1.0 (src/main.lyr)
     Parsing 13 modules 0.21s
   Analyzing 13 modules 0.70s
  Evaluating compile-time sites 0.24s
    Lowering 10 functions 0.07s
    Emitting 3 C units 0.04s
   Compiling 3 of 3 C units of hello 0.31s
     Linking hello (out/debug/x86_64-linux-gnu/hello) 0.05s
    Finished debug [opt 0, debug info] in 1.72s
    Produced out/debug/x86_64-linux-gnu/hello (558.4 KB)
     Running out/debug/x86_64-linux-gnu/hello
Hello, world!
```

The build pipeline prints its progress to standard error and caches compiled C units aggressively — run `lyric run` again without editing any files and cached units are reused immediately. Pass `-v` to inspect each C unit and command line, or `-q` to suppress progress lines and show only diagnostics and program output.

What a build keeps lies in `out/cache`, and a successful build that made something new, or the first one of a day, prunes it: files no build has used for 14 days go, and past 4 GB the ones used longest ago go first — never one used in the last two days. What the build itself used stays. Deleting `out/` is always safe; the next build makes it again.

To build again each time you save, add `--watch`: `lyric build --watch` builds the package and waits for a change in its sources, and `lyric run --watch` runs the program after each build that goes through. The program that runs is not touched until the new build has gone through; then it is ended, with whatever it started, and the new one starts in its place. A build that fails says what it found, the old program goes on, and the watch waits for the next change. A program that ends by itself stays ended until the next change. Press Ctrl+C to end the program and the watch (a second Ctrl+C ends it at once). The watching build keeps its check of the program between builds and goes on from it where it can, so a change to the body of a function costs less than the first build; where it cannot — a source file added or taken away, a change to `lyric.toml`, to `build.lyr` or to a file the program embeds, another profile — it builds the whole program again, in the same process. The program that runs is linked beside the last one under the name `app.a` or `app.b` (a running program cannot be written over on Windows); both are removed when you stop.

When you want to compile without executing, use `lyric build`. By default, `lyric build` uses the `debug` profile and writes the binary under `out/debug/<target>/hello`. For an optimized executable, pass `--profile release` — or `--release` for short:

```text
$ lyric build --profile release
$ ./out/release/x86_64-linux-gnu/hello
Hello, world!
```

| Profile | Optimization | Debug Info | Overflow Checks | Typical Use |
|---|---|---|---|---|
| `debug` (default) | None (`opt 0`), std optimized | Included (DWARF / PDB) | Enabled | Everyday development, fast rebuilds, debugging |
| `release` | Optimized | Stripped or minimal | Enabled | Production binaries and performance measurements |

A large program's C is cut into many units, compiled side by side. One run of the C compiler, and the link, may each take 10 minutes; a package whose builds need longer says so in seconds:

```toml
[package]
name = "hello"
ccTimeout = 1800      # one run of the C compiler
linkTimeout = 1800    # the link
```

> **Note:** Integer overflow checks stay enabled in both `debug` and `release` profiles so arithmetic bugs fail loudly instead of silently wrapping. When you intentionally want modular wraparound, Lyric provides dedicated wrapping operators and math functions covered in [Values and types](values-and-types.md).

A profile's fields are changed in `lyric.toml`, under `[profile.debug]`, `[profile.release]` or a profile of your own. One of them is deprecated: `gc = "boehm"` (and `--gc boehm`) chooses the collector Lyric began with. Since 5.2 it warns (`LYR-PKG0013`), and Lyric 6 has the built-in collector alone — leave `gc` out.

### The standard library in a debug build

A `debug` build compiles your code without optimization, so a debugger shows every variable as you wrote it, and compiles the standard library with `-O2`: maps, JSON, sorting and text run several times as fast. That covers std's generic code at your types — a `List<Point>` is std's code — but not your own generic functions and lambdas, and not the packages you depend on. The checks for overflow, indexes and `assert` stay on either way.

To step through std with every value visible, or to compile it like your own code, name its level with `stdOpt`, 0 to 3 or `"size"`:

```toml
[profile.debug]
stdOpt = 0
```

A profile that comes from `debug` gives std at least 2, whatever `opt` it has: `opt = 3` and `opt = "size"` apply to std too, and only `stdOpt` goes below 2. In other profiles std follows `opt` unless `stdOpt` says otherwise. A profile that `inherits` takes `stdOpt` along.

### The CPU a build may assume

A build is for the baseline CPU of its target: the binary runs on every machine of that architecture. `targetCpu` in a profile, or `--target-cpu` for one build, lets the compiler use more:

```toml
[profile.release]
targetCpu = "x86-64-v3"
```

| `targetCpu` | What it assumes | Where the program runs |
|---|---|---|
| `baseline` (default) | x86-64 with SSE2; on AArch64 the baseline of the architecture | every machine of the target |
| `x86-64-v2` | SSE4.2 and POPCNT | most x86 processors since about 2009 |
| `x86-64-v3` | AVX2, BMI2, FMA | Intel since Haswell (2013), AMD since Excavator (2015), except some low-end models |
| `x86-64-v4` | AVX-512 (F, BW, CD, DQ, VL) | many server processors and AMD since Zen 4; many desktop processors lack it |
| `native` (command line only) | whatever the machine that builds has | that machine — not something to ship |

Your code, the C of your packages and the runtime are compiled for it. A program built for more than the baseline asks the CPU before its own code and the constructors of your C run: on one that lacks the level it ends with exit status 101 and says what it was built for, instead of dying with "illegal instruction" somewhere later. A shared library (`--lib --shared`) asks when it is loaded, and ends the process that loads it the same way. A static library (`--lib` without `--shared`) does not ask — the program that links it has to. For `native` the question covers the level of x86-64 alone.

`native` is a value of `--target-cpu` only, not of a profile: a `lyric.toml` is built on other machines too, and each would build a different program from it.

A level is an error for a target that is not x86-64, and `native` for any target but the machine's own, so a cross build of a package whose profile names one passes `--target-cpu baseline`. Arithmetic gives the same results at every level: a higher one fuses no multiply and add on its own. `lyric doctor` says which level your machine reaches.

### A small binary

`opt = "size"` — or `--opt size` — has the C compiler optimize for size instead of speed, the runtime's code included. Together with `debugInfo = false` it gives the smallest program:

```toml
[profile.small]
inherits = "release"
opt = "size"
debugInfo = false
```

```sh
lyric build --profile small
```

A program that prints one line goes from about 270 KB to 90 KB on Windows. On macOS the file of a program that small stays about as large, near 150 KB: its code shrinks by a tenth, and the symbol and unwind tables grow by as much as that saves. What it costs depends on the program: in the toolchain's own benchmarks some run as fast as with `release`, and those that spend their time in maps or parsing JSON about a quarter slower. There is no `strip` — `debugInfo = false` is the switch — and no `panic = "abort"`: a panic ends the program at once, nothing is unwound.

### A program without a console window

A window program on Windows says so in the manifest, and then no console window opens with it:

```toml
[[bin]]
name = "editor"
entry = "src/editor.lyr"
console = false
```

The key is the program's, not a profile's, so a package can have window programs and console programs. A package whose only program is `src/main.lyr` writes it out to set it: `name` the package's and `entry = "src/main.lyr"`. On Linux and macOS the key changes nothing.

Such a program has the standard streams it was started with. Redirected into a file or a pipe, what it writes arrives as usual; started by a double click or from a terminal, it has none, and `println` goes nowhere without an error. `lyric run` passes your terminal through, so there you see everything as before.

A panic report goes to standard error as always. Where that leads nowhere, the report is lost and the program ends with its exit code — nothing waits for a click, so a program that runs as a service ends and can be started again. To keep the report, let a C file of the package set the runtime's panic hook and write it down:

```c
#include <lyr/panic.h>
#include <stdio.h>

static void write_report(const LyrPanicInfo *info, void *context) {
    (void)context;
    FILE *log = fopen("panic.log", "a");
    if (log == NULL) return;
    fprintf(log, "panic [%s]: %s\n%s", info->code, info->message, info->backtrace);
    fclose(log);
}

void keep_panic_reports(void) { lyr_set_panic_hook(write_report, NULL); }
```

With `sources = ["native/*.c"]` under `[native]` ([C in the package](c-libraries.md)), the program declares the function and calls it first:

```lyric,ignore
extern "C" {
    fn keep_panic_reports(): void;
}

fn main(): void {
    keep_panic_reports();
}
```

The hook sees every panic, a stack overflow among them, but not a memory access fault. One thing to expect: a console program that a window program starts gets a console window of its own from Windows.

During editing, `lyric check` runs parsing, name resolution, type checking, lints, and compile-time evaluation without emitting C or linking a binary — making it the fastest way to verify a change:

```sh
lyric check
```

In a package, `lyric check` takes every program and the library (`src/lib.lyr`) at once, each module checked one time however many programs import it; an error is said once. It checks program by program instead where one compilation would not say the same. That is so where an `extend` block with an interface that stands beside neither its type nor its interface is imported by only some programs — a conformance holds for a whole program —, where a method of a conformance beside its interface is called without its module, and, after an error, where putting the programs together could have made it (two declarations of a name, or of an `@Export` symbol, that no program holds both of). `-v` says which.

To see where a check or a build spends its time, add `--timings` (it works on `lyric check`, `lyric build` and `lyric test`): after the usual output you get the time of each phase — parsing, loading the imports, name resolution, type checking, compile-time evaluation, lowering, and for a build the C compiler and the linker —, how many modules were checked, and the slowest modules with their parse and check times. With `--json` the same arrives as one `timings` event.

If the compiler rejects something, [What the compiler tells you](diagnostics.md) explains how to read diagnostics, and `lyric explain <CODE>` prints detailed help for any diagnostic code right in your terminal.

## Testing and formatting

Lyric ships with a built-in test runner and canonical code formatter so every project follows the same conventions out of the box:

- **`lyric test`** compiles all `@Test` functions (in `src/` and `tests/`) as well as runnable documentation examples (`/// ```lyric`) and runs each test in isolation. Filter tests by name with `lyric test -f <pattern>`.
- **`lyric fmt`** formats every `.lyr` file in the package in place. Use `lyric fmt --check` (or `lyric fmt --check --diff`) in CI to verify formatting without modifying files.
- **`lyric fix`** automatically applies safe compiler suggestions (such as removing unused imports or changing unmutated `var` bindings to `let`).

See [Testing and tools](testing-and-tools.md) for a complete tour of writing tests, benchmarks, and doc tests.

## Toolchain command reference

| Command | Purpose |
|---|---|
| `lyric new <name>` | Create a new package directory (`--lib` for a library) |
| `lyric init` | Initialize a package inside the current directory |
| `lyric run` | Build and run the current package |
| `lyric build` | Build an executable or library (`--release`) |
| `lyric check` | Type-check and run `comptime` checks without linking |
| `lyric test` | Run `@Test` unit tests and doc-comment examples |
| `lyric fmt` | Format Lyric source files (`--check`, `--diff`) |
| `lyric fix` | Apply safe automated fixes (`--from-4` for Lyric 4 migration) |
| `lyric explain <code>` | Explain a compiler error or lint code |
| `lyric toolchain` | Install, list, update, and select compiler toolchains |
| `lyric env` | Display resolved toolchain, C compiler, profile, and lint settings |
| `lyric lsp` / `lyric dap` | Start the Language Server or Debug Adapter for editors |

## Debugging and migrating from Lyric 4

Debug builds preserve source names in emitted C (`p.x` rather than mangled temporaries) and include full debug symbols. `lyric dap` launches LLVM's `lldb-dap` debugger (`LYRIC_LLDB_DAP` sets a custom path), stopping right where a panic occurs. In plain `lldb`, load `lldb/lyric.lldbinit` from the toolchain directory to pretty-print Lyric strings, arrays, and enums. On Windows, debug builds generate a PDB (Visual Studio's debugger reads it), and `lyric dap` runs behind the lldb that `lyric toolchain install lldb` installs: LLVM's own `lldb-dap.exe` does not start without a Python it does not bring. See [Editor and debugger](testing-and-tools.md#editor-and-debugger-lyric-lsp-lyric-dap).

If you have existing Lyric 4 code, `lyric fix --from-4` upgrades your package in place — rewriting module headers, updating imports to Lyric 5 modules, converting `lyric.json` to `lyric.toml`, updating `resume c` to `c.next()!`, and adjusting format strings — while writing remaining manual items to `fix-from-4.txt`. Preview changes first with `--dry-run`, or read [Coming from Lyric 4](coming-from-lyric-4.md).

Next, let's put this toolchain to work by building [A first program](first-program.md).
