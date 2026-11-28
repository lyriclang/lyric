# Modules and packages

As a program grows beyond a single file, Lyric organizes code into **modules** and **packages**. Every `.lyr` file is one module, directories group modules hierarchically, and a **package** — a directory containing `lyric.toml` — is the unit of compilation, visibility, and dependencies.

## One file, one module (`module;` header)

A module's full path is derived automatically from its file path under `src/`, without `.lyr`, prefixed by the package name from `lyric.toml`. In a package named `shop`:

```text
shop/
  lyric.toml
  src/
    lib.lyr           shop (library root module)
    main.lyr          shop.main (executable entry point)
    utils.lyr         shop.utils
    pricing/
      tax.lyr         shop.pricing.tax
```

Because file paths determine module names, most files do not need a module declaration at all. When you want to attach **module-level attributes** (such as `@ForbidImport(...)` or `@When(...)`), write a bare `module;` header at the top of the file:

```lyric,no_run
@ForbidImport("std.fs")
module;

import std.io { println };

fn main(): void {
    println("sandboxed module");
}
```

## Visibility: `pub`, `internal`, and `private`

Every top-level declaration, struct/class field, and method carries one of three visibility levels:

| Modifier | Who can access it |
|---|---|
| **`pub`** | Any module in this package *and* any external package depending on it |
| **no modifier** or **`internal`** | Any module within the *same* package (package-internal default) |
| **`private`** | Only the file (module) where it is declared |

```lyric
import std.io { println };

pub struct Receipt {
    pub total: int,
    internal taxCents: int,
    private auditId: int,

    pub static fn create(subtotal: int): Receipt {
        let tax = computeTax(subtotal);
        return Receipt { total = subtotal + tax, taxCents = tax, auditId = 42 };
    }
}

internal fn formatCents(cents: int): string {
    return f"{cents}c";
}

private fn computeTax(amount: int): int {
    return amount / 10;
}

fn main(): void {
    let r = Receipt.create(100);
    println(f"total={r.total} tax={formatCents(r.taxCents)}");
}
```

```output
total=110 tax=10c
```

Keeping a `pub struct`'s sensitive fields `private` (or `internal`) forces external callers to go through a `pub static fn` constructor that enforces your invariants.

> **Note:** Remember that the **prelude** (`std.prelude`) is imported automatically in every module: `panic`, `assert`, `Error`, `Result`, `Box`, `List`, `Map`, `Set`, core interfaces, and attributes. Side-effecting modules such as `std.io` or `std.fs` always require explicit `import`s.

## Imports: selective, grouped trees, `self.`, and `as`

Lyric imports are always explicit — there is no wildcard `*` import, and unused imports trigger a compiler warning (`LYR-SEM0072`). You can import items individually, qualify a module, rename bindings with `as`, or combine nested modules into a **grouped import tree**:

```lyric
import std {
    io { println, print as write },
    math as m,
    fs { self, readText },
};

fn main(): void {
    write("sqrt(81) = ");
    println(f"{m.sqrt(81.0)}");
    println(f"cwd exists: {fs.exists(".")}");
    let _ = try? readText("missing.txt");
}
```

```output
sqrt(81) = 9.0
cwd exists: true
```

In a grouped tree, `self` inside braces (`fs { self, readText }`) binds the module itself (`fs`) alongside individual members (`readText`).

### Package-root prefix `self.`

Inside a multi-file package, avoid hardcoding your own package name in imports by starting the path with `self.`. Whether your package is named `shop` or renamed later in `lyric.toml`, `import self.utils { helper };` always resolves from the package's `src/` root:

```text
// Inside src/main.lyr of any package:
import self.utils { helper };
import self.pricing.tax as tax;
```

## Local block-scoped `import` statements

An `import` does not have to sit at the top of the file: you can place an `import` inside any `{ ... }` block (a function body, `if` branch, or inner block). Local imports are **lexically scoped** and **order-sensitive**:

1. Neither imported symbols nor `extend` methods brought in by that module are visible before the `import` statement or after its enclosing `{ ... }` block closes.
2. Sibling blocks stay completely isolated from each other's extensions and names.
3. Visibility modifiers (`pub import`, `internal import`, `private import`) are forbidden on local imports (`LYR-PAR0053`) — only top-level module headers (such as `src/lib.lyr`) may re-export with `pub import`.

```lyric
import std.io { println };

fn compute(): int {
    import std.math { abs };
    return abs(-42);
}

fn main(): void {
    let value = if (true) {
        import std.collections { Deque };
        let q = Deque<int>.new();
        q.pushBack(compute());
        q.popFront() ?? 0
    } else {
        0
    };
    println(f"{value}");
}
```

```output
42
```

> **Note:** Combining local imports with `extend` blocks gives you surgical extension isolation: helper methods from an internal extension module only exist inside the exact block that imported them.

## Capability guards with `@ForbidImport`

Large codebases often want architectural boundaries — for example, keeping domain logic pure by forbidding filesystem or network imports across an entire module, while granting an explicit exception to one boundary function.

Place `@ForbidImport("module.prefix")` on `module;` to ban importing that module or any of its submodules anywhere in the file. Violating it fails the build with `LYR-SEM0239`:

```lyric,compile_fail=LYR-SEM0239
@ForbidImport("std.fs")
module;

import std.fs { exists };

fn main(): void {
    let _ = exists(".");
}
```

When a single function genuinely needs to cross that boundary, keep the module-wide guard in place and opt that one function in with `@Allow("forbidden-import")` plus a local `import`:

```lyric
@ForbidImport("std.fs")
module;

import std.io { println };

@Allow("forbidden-import")
fn checkWorkspace(): bool {
    import std.fs { exists };
    return exists(".");
}

fn main(): void {
    println(f"{checkWorkspace()}");
}
```

```output
true
```

## Re-exports and package dependencies

A library package exposes its public API from `src/lib.lyr` using `pub import` so callers write `import shop { Receipt };` without depending on internal file layout:

```text
// src/lib.lyr
pub import self.cart { Receipt };
pub import self.pricing.tax { computeRate };
```

To depend on other packages, declare them under `[dependencies]` in `lyric.toml` using a local `path` or a `git` repository and `tag` (or run `lyric add`):

```toml
[package]
name = "shop"
version = "0.1.0"

[dependencies]
money = { path = "../money" }
http = { git = "https://github.com/example/http", tag = "v1.2.0" }
```

- On the first build, Lyric fetches remote git dependencies into the user cache and pins exact commits in `lyric.lock` for reproducible builds (`lyric update` refreshes locked versions).
- Dependencies are **not transitive**: your modules can only import from `self`, `std`, and packages explicitly listed in your own `lyric.toml`.

The next chapter puts Part I and Part II together in a complete program: [A command-line tool](project-cli-tool.md).
