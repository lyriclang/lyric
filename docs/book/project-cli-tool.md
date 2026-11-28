# Project: a command-line tool

This capstone puts the pieces of Parts I–III together into a single realistic CLI utility:
**`wspeek`**, a workspace manifest inspector. Given a directory, it finds packages with a
`lyric.toml`, decodes each manifest into typed Lyric structs, filters or flags packages missing a
version or description, and prints either a styled terminal summary or machine-readable JSON.

Along the way it brings together:

- **Typed CLI argument parsing** over [`std.os`](../std/os/) (`args()`) with clear usage errors and
  standard exit codes (`0` success, `1` check failed / I/O error, `2` usage error).
- **I/O isolation** using `@ForbidImport("std.fs")` on `module;` so pure parsing, validation, and
  formatting code cannot touch the filesystem, paired with `@Allow("forbidden-import")` and localized
  block `import std.fs` at the explicit I/O boundary.
- **Data & formats** using [`std.toml`](../std/toml/), [`std.json`](../std/json/), and `@Codec` /
  `Codable`.
- **Typed `throws`** and **`using let`** resource lifetimes (`ReadDirIter`, `tempDir` / `removeAll`).
- **Terminal styling** via [`std.term`](../std/term/) (`Style`, `Color`, `colorsEnabled`).
- **Automated unit tests** with `@Test` and [`std.test`](../std/test/).

> **Note:** Another complete CLI utility lives in the repository at
> [`examples/logfilter`](../../examples/logfilter/src/main.lyr) — a regex-based log filter built
> with `std.regex`, `std.fs`, and `std.term`.

## Creating the package

Start a new binary package with `lyric new`:

```sh
lyric new wspeek
cd wspeek
```

`lyric.toml` holds the package metadata and any project-wide lint rules:

```toml
[package]
name = "wspeek"
version = "0.1.0"

[lints]
deny = ["unused-import", "closeable-never-closed"]
```

`lyric run -- <args>` builds the binary and passes everything after `--` directly to `args()`.

## Typed CLI parsing

`std.os.args()` returns the raw command line as `string[]`, starting with the program name at index
`0`. Keeping argument parsing in a pure function `parseArgs(given: string[]): Options throws CliError`
makes it trivial to unit-test without spawning processes:

```lyric
import std.io { println };
import std.test { assertEq, assertThrows };

struct CliError :: Error {
    detail: string,

    fn message(): string {
        return this.detail;
    }
}

struct Options {
    var root: string = ".",
    var jsonOut: bool = false,
    var strict: bool = false,
    var filter: ?string = null,
    var showHelp: bool = false,
}

fn parseArgs(given: string[]): Options throws CliError {
    var opts = Options { };
    var i = 1;
    var sawRoot = false;
    while (i < given.length()) {
        let a = given[i];
        if (a == "--json") {
            opts.jsonOut = true;
        } else if (a == "--strict") {
            opts.strict = true;
        } else if (a == "-h" || a == "--help") {
            opts.showHelp = true;
            return opts;
        } else if (a == "--filter" || a == "-f") {
            if (i + 1 >= given.length()) {
                throw CliError { detail = f"'{a}' requires a pattern" };
            }
            i += 1;
            opts.filter = given[i];
        } else if (a.startsWith("-") && a.length() > 1) {
            throw CliError { detail = f"unknown option '{a}'" };
        } else if (!sawRoot) {
            opts.root = a;
            sawRoot = true;
        } else {
            throw CliError { detail = f"unexpected argument '{a}'" };
        }
        i += 1;
    }
    return opts;
}

fn main(): void throws CliError {
    let opts = try parseArgs(["wspeek", "--json", "-f", "core", "packages"]);
    assertEq(opts.root, "packages");
    assertEq(opts.jsonOut, true);
    assertEq(opts.filter, "core");

    let err = assertThrows<CliError>(() => {
        let _ = try parseArgs(["wspeek", "--bogus"]);
    });
    println(err.message());
}
```

```output
unknown option '--bogus'
```

## Isolating I/O with `@ForbidImport` and block imports

In larger tools, mixing filesystem calls directly into business logic makes code harder to test and
reason about. Lyric lets a module enforce a **capability boundary** at compile time:

1. Mark the module header with `@ForbidImport("std.fs") module;`. Any top-level `import std.fs` or
   block-level import inside a normal function fails to compile with `forbidden-import`
   ([`LYR-SEM0239`](../diagnostics/LYR-SEM0239/)).
2. Annotate only the narrow I/O boundary functions with `@Allow("forbidden-import")`, and bring in
   what they need via a **localized block `import`** right inside those functions.

Every pure function in the file — `parseArgs`, `parseManifest`, `buildSummary`, `renderText` — is
guaranteed by the compiler not to touch the filesystem.

## Decoding `lyric.toml` and encoding JSON

`std.toml` decodes each `lyric.toml` into `Manifest` using `Codable` and `@Codec`, while `std.json`
serializes the aggregated `WorkspaceReport` when `--json` is passed. Using `:: Codable & Equatable`
synthesizes both structural serialization and equality without boilerplate.

## Putting it all together

Below is the complete, self-contained program. When invoked with `--help` or CLI arguments via
`args()`, it inspects the requested directory and exits with `0` (clean), `1` (I/O, TOML, or
`--strict` violation), or `2` (usage error). When run with no arguments here in the Book, it spins
up an isolated temporary workspace with `tempDir()`, runs both the styled text report and `--json`
mode, and cleans up with `removeAll`:

```lyric
@ForbidImport("std.fs")
module;

import std.codec { Codable, Codec, DecodeError };
import std.collections { List };
import std.core { StringBuilder };
import std.io { IoError, eprintln, println };
import std.json { JsonOptions, encode };
import std.os { args };
import std.path { join };
import std.term { Color, Style, colorsEnabled };
import std.toml { TomlError, decode };

struct CliError :: Error {
    detail: string,

    fn message(): string {
        return this.detail;
    }
}

struct Options {
    var root: string = ".",
    var jsonOut: bool = false,
    var strict: bool = false,
    var filter: ?string = null,
    var showHelp: bool = false,
}

@Codec { rename = .SnakeCase }
struct PackageMeta :: Codable & Equatable {
    name: string,
    version: string,
    description: ?string,
}

struct Manifest :: Codable & Equatable {
    package: PackageMeta,
}

struct PackageEntry :: Codable & Equatable {
    name: string,
    version: string,
    description: ?string,
    path: string,
}

struct WorkspaceReport :: Codable & Equatable {
    root: string,
    count: int,
    packages: PackageEntry[],
}

fn parseArgs(given: string[]): Options throws CliError {
    var opts = Options { };
    var i = 1;
    var sawRoot = false;
    while (i < given.length()) {
        let a = given[i];
        if (a == "--json") {
            opts.jsonOut = true;
        } else if (a == "--strict") {
            opts.strict = true;
        } else if (a == "-h" || a == "--help") {
            opts.showHelp = true;
            return opts;
        } else if (a == "--filter" || a == "-f") {
            if (i + 1 >= given.length()) {
                throw CliError { detail = f"'{a}' requires a pattern" };
            }
            i += 1;
            opts.filter = given[i];
        } else if (a.startsWith("-") && a.length() > 1) {
            throw CliError { detail = f"unknown option '{a}'" };
        } else if (!sawRoot) {
            opts.root = a;
            sawRoot = true;
        } else {
            throw CliError { detail = f"unexpected argument '{a}'" };
        }
        i += 1;
    }
    return opts;
}

/// Pure manifest parser and filter: cannot import `std.fs`.
fn parseManifest(path: string, tomlText: string, filter: ?string): ?PackageEntry throws [TomlError, DecodeError] {
    let parsed = try decode<Manifest>(tomlText);
    let pkg = parsed.package;
    if (let needle = filter) {
        if (!pkg.name.contains(needle)) {
            return null;
        }
    }
    return PackageEntry {
        name = pkg.name,
        version = pkg.version,
        description = pkg.description,
        path = path,
    };
}

/// Pure report formatter: chooses either JSON or styled terminal text.
fn formatReport(report: WorkspaceReport, jsonOut: bool, styled: bool): string throws Error {
    if (jsonOut) {
        return try encode(report, JsonOptions { pretty = true });
    }
    let nameStyle = Style { fg = Color.Cyan, bold = true };
    let warnStyle = Style { fg = Color.Yellow };
    let out = StringBuilder.new();
    out.appendStr(f"Workspace ({report.count} packages):");
    for (p in report.packages) {
        let label = if (styled) nameStyle.force(p.name) else p.name;
        let desc = p.description ?? (if (styled) warnStyle.force("(no description)") else "(no description)");
        out.appendStr(f"\n  {label} {p.version} - {desc}");
    }
    return out.toString();
}

/// Explicit I/O boundary: scans subdirectories and reads `lyric.toml` files.
@Allow("forbidden-import")
fn scanWorkspace(root: string, filter: ?string): WorkspaceReport throws [IoError, TomlError, DecodeError] {
    import std.fs { exists, readDir, readText };

    let entries = List<PackageEntry>.new();
    let rootManifest = join(root, "lyric.toml");
    if (exists(rootManifest)) {
        if (let entry = try parseManifest(rootManifest, readText(rootManifest), filter)) {
            entries.push(entry);
        }
    }

    using let dirIter = try readDir(root);
    let subdirs = List<string>.new();
    for (item in try dirIter) {
        if (item.isDir) {
            subdirs.push(item.path);
        }
    }
    let sorted = subdirs.toArray();
    sorted.sort();
    for (sub in sorted) {
        let manifestPath = join(sub, "lyric.toml");
        if (exists(manifestPath)) {
            if (let entry = try parseManifest(manifestPath, readText(manifestPath), filter)) {
                entries.push(entry);
            }
        }
    }
    let list = entries.toArray();
    return WorkspaceReport { root = root, count = list.length(), packages = list };
}

fn hasMissingDescription(report: WorkspaceReport): bool {
    for (p in report.packages) {
        if (p.description == null) {
            return true;
        }
    }
    return false;
}

@Allow("forbidden-import")
fn runSelfDemo(): int throws Error {
    import std.fs { createDirAll, removeAll, tempDir, writeText };

    let ws = try tempDir();
    try {
        createDirAll(join(ws, "alpha"));
        createDirAll(join(ws, "beta"));
        writeText(
            join(ws, "alpha", "lyric.toml"),
            "[package]\nname = \"alpha\"\nversion = \"0.2.0\"\ndescription = \"Core parser\"\n"
        );
        writeText(
            join(ws, "beta", "lyric.toml"),
            "[package]\nname = \"beta\"\nversion = \"0.1.0\"\n"
        );

        let report = scanWorkspace(ws, null);
        println(formatReport(report, false, false));

        let filtered = scanWorkspace(ws, "alpha");
        let cleanReport = WorkspaceReport {
            root = "demo",
            count = filtered.count,
            packages = [PackageEntry {
                name = filtered.packages[0].name,
                version = filtered.packages[0].version,
                description = filtered.packages[0].description,
                path = "alpha/lyric.toml",
            }],
        };
        println(formatReport(cleanReport, true, false));
        removeAll(ws);
        return if (hasMissingDescription(report)) 0 else 1;
    } catch (e: Error) {
        try? removeAll(ws);
        throw e;
    }
}

fn runCli(given: string[]): int {
    var opts: ?Options = null;
    try {
        opts = parseArgs(given);
    } catch (e: CliError) {
        eprintln(f"wspeek: {e.message()}");
        eprintln("usage: wspeek [--json] [--strict] [-f <name>] [<dir>]");
        return 2;
    }
    let o = opts!;
    if (o.showHelp) {
        println("usage: wspeek [--json] [--strict] [-f <name>] [<dir>]");
        return 0;
    }
    try {
        let report = scanWorkspace(o.root, o.filter);
        println(formatReport(report, o.jsonOut, !o.jsonOut && colorsEnabled()));
        if (o.strict && hasMissingDescription(report)) {
            return 1;
        }
        return 0;
    } catch (e: Error) {
        eprintln(f"wspeek: {e.message()}");
        return 1;
    }
}

fn main(): int throws Error {
    let given = args();
    if (given.length() == 1) {
        return try runSelfDemo();
    }
    return runCli(given);
}
```

```output
Workspace (2 packages):
  alpha 0.2.0 - Core parser
  beta 0.1.0 - (no description)
{
  "root": "demo",
  "count": 1,
  "packages": [
    {
      "name": "alpha",
      "version": "0.2.0",
      "description": "Core parser",
      "path": "alpha/lyric.toml"
    }
  ]
}
```

## Testing the CLI tool (`@Test`)

Because `parseArgs`, `parseManifest`, and `formatReport` are isolated from `std.fs`, unit tests
under `tests/` exercise flag parsing, TOML decoding errors, and manifest validation directly in
milliseconds without touching the disk:

```lyric,no_run
import std.codec { Codable, Codec };
import std.test { assertEq, assertNull, assertThrows, assertTrue };
import std.toml { TomlError, decode };

struct CliError :: Error {
    detail: string,

    fn message(): string {
        return this.detail;
    }
}

struct Options {
    var root: string = ".",
    var strict: bool = false,
    var filter: ?string = null,
}

@Codec { rename = .SnakeCase }
struct PackageMeta :: Codable & Equatable {
    name: string,
    version: string,
    description: ?string,
}

struct Manifest :: Codable & Equatable {
    package: PackageMeta,
}

fn parseArgs(given: string[]): Options throws CliError {
    var opts = Options { };
    var i = 1;
    while (i < given.length()) {
        let a = given[i];
        if (a == "--strict") {
            opts.strict = true;
        } else if (a == "--filter" || a == "-f") {
            if (i + 1 >= given.length()) {
                throw CliError { detail = f"'{a}' requires a pattern" };
            }
            i += 1;
            opts.filter = given[i];
        } else {
            opts.root = a;
        }
        i += 1;
    }
    return opts;
}

fn parseManifest(tomlText: string, filter: ?string): ?PackageMeta throws Error {
    let parsed = try decode<Manifest>(tomlText);
    if (let needle = filter) {
        if (!parsed.package.name.contains(needle)) {
            return null;
        }
    }
    return parsed.package;
}

@Test
fn parsesFlagsAndPositionalRoot(): void throws Error {
    let o = try parseArgs(["wspeek", "--strict", "-f", "core", "crates"]);
    assertTrue(o.strict);
    assertEq(o.filter, "core");
    assertEq(o.root, "crates");
}

@Test
fn rejectsMissingFilterValue(): void {
    let e = assertThrows<CliError>(() => {
        let _ = try parseArgs(["wspeek", "-f"]);
    });
    assertTrue(e.message().contains("requires a pattern"));
}

@Test
fn parsesAndFiltersManifestsPurely(): void throws Error {
    let sample = "[package]\nname = \"alpha\"\nversion = \"1.0.0\"\n";
    let matched = try parseManifest(sample, "alp");
    assertEq(matched?.version, "1.0.0");

    let skipped = try parseManifest(sample, "beta");
    assertNull(skipped);

    let err = assertThrows<Error>(() => {
        let _ = try parseManifest("[package\n", null);
    });
    assertTrue(match (err) {
        _: TomlError => true,
        _ => false,
    });
}

fn main(): void {}
```

## What it used

- **Typed CLI flags & exit codes:** `std.os.args()`, `Options` struct with defaults, `CliError`, and
  explicit `0` / `1` / `2` exit codes from `main(): int`.
- **Capability boundaries:** `@ForbidImport("std.fs")` on `module;` combined with
  `@Allow("forbidden-import")` and localized block `import std.fs` inside I/O functions only.
- **Typed errors & cleanup:** explicit `throws [IoError, TomlError, DecodeError]` signatures and
  `using let dirIter = try readDir(root)` to guarantee directory handles close on every exit path.
- **Data formats & terminal output:** `@Codec` / `Codable` for `std.toml` decoding and `std.json`
  pretty output, and `std.term.colorsEnabled()` for TTY-aware text formatting.
- **Tests:** isolated `@Test` unit tests for pure parsing and manifest decoding via `std.test`.

Next, build a networked service with `std.http` and concurrent tasks:
[Project: a server](project-server.md).
