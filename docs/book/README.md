# The Lyric Book

Welcome to **The Lyric Book**, the guide to writing native software in Lyric 5.

Lyric is a statically typed, compiled language for applications, command-line tools, and servers. It compiles through C to a single native executable, runs concurrent work on stackful coroutines with no `async` function coloring, checks integer arithmetic against overflow, and makes every recoverable error part of a function's signature.

This book teaches Lyric from the ground up. Read it in order if you are new to the language, or jump straight to the topic you need using the map below.

> **Tip:** Keep the [Cheat sheet](cheat-sheet.md) nearby while coding, and explore the [Standard library](../std/) and [Diagnostic catalog](../diagnostics/) whenever you want the exact API or explanation for a compiler message.

## Book map

The book is organized into five parts, moving from core syntax and tooling to systems programming and metaprogramming:

| Part | Focus | Chapters |
|---|---|---|
| **Part I: Getting started and foundations** | Toolchain, first program, types, control flow, and functions | [Getting started](getting-started.md), [A first program](first-program.md), [Values and types](values-and-types.md), [Control flow](control-flow.md), [Functions and closures](functions-and-closures.md) |
| **Part II: Data, behavior and modularity** | Custom types, pattern matching, error handling, generics, collections, and package layout | [Structs, classes and enums](structs-classes-enums.md), [Patterns](patterns.md), [Errors](errors.md), [Interfaces and generics](interfaces-and-generics.md), [Collections and iterators](collections.md), [Modules and packages](modules-and-packages.md) |
| **Part III: Standard library, tools and projects** | Files, networking, data formats, testing, diagnostics, and a CLI project | [Files, processes, the network, and the terminal](files-processes-network.md), [Data, formats, and time](data-and-formats.md), [Testing and tools](testing-and-tools.md), [What the compiler tells you](diagnostics.md), [Project: a command-line tool](project-cli-tool.md) |
| **Part IV: Concurrency, metaprogramming and C interop** | Tasks, coroutines, server project, comptime/macros, and C libraries | [Tasks and coroutines](tasks-and-coroutines.md), [Project: a server](project-server.md), [Comptime and macros](comptime-and-macros.md), [C libraries](c-libraries.md) |
| **Part V: Transition and quick reference** | Migrating from Lyric 4, quick syntax lookup, and API references | [Coming from Lyric 4 (and other languages)](coming-from-lyric-4.md), [Cheat sheet](cheat-sheet.md), [Standard library](../std/), [Diagnostics](../diagnostics/) |

## Where to begin

- **New to Lyric?** Start with [Getting started](getting-started.md) to install the toolchain (or visit [Download](../download/)) and run your first package, then build a multi-function calculator in [A first program](first-program.md).
- **Coming from another typed language?** Skim [Values and types](values-and-types.md), [Control flow](control-flow.md), and [Functions and closures](functions-and-closures.md) to pick up Lyric's numeric rules, `if (let ...)` expressions, and `&` place parameters.
- **Upgrading from Lyric 4?** Read [Coming from Lyric 4](coming-from-lyric-4.md) and try `lyric fix --from-4` to migrate existing code.
- **Looking up an error or API?** Every compiler diagnostic is documented in the [Diagnostic catalog](../diagnostics/) (and via `lyric explain <CODE>`), and every `std.*` module is indexed in the [Standard library reference](../std/).

> **Note:** Every runnable code block in this book is compiled and executed as part of Lyric's test suite (`BookTests`), so the code and printed outputs stay accurate as the language evolves.
