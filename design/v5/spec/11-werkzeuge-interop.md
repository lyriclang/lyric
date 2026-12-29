# 11 — Werkzeuge und Interop

Lebendes Dokument des Bereichs 11. Fragen W1–W9, je **entschieden** oder **offen**. Basis:
`../cli.md` (39 Fragen), `../build-pakete.md` (33), `../ffi.md` (34), `../editor-werkzeuge.md`
(34), `../diagnostik.md` (32) — und die Vormerkungen der Bereiche 0–10 (Abschnitt „Schon
entschieden").

## Bestandsaufnahme Lyric 4

- **CLI**: elf Exe-Projekte, neun startbare Werkzeuge (`lyrc lyrvm lyrbuild lyrtest lyrfmt
  lyrpack lyrrepl lyrls lyrdbg`) hinter einem Treiber `lyric` mit neun Verben (`new run build
  pack fmt test check disasm repl`), der Argumente durchreicht, abschneidet oder auf zwei
  Werkzeuge verteilt (`--jit`/`--grant` an die VM, Rest an den Compiler) und dafür eine zweite
  Kopie der Optionsarität führt; `lyric --version` kennt sieben der neun; kein `clean`, `doc`,
  `update`, `toolchain`; zwei Profile (`debug`, `release`); `LYRIC_PROFILE` wählt Profil **und**
  schaltet den Instruktionszähler; `lyrpack` klebt Stub + Modul (nur `win-x64`-Stub geliefert).
- **Projekt**: `lyric.json` (sechs Schlüssel, JSONC), Abhängigkeiten nur lokale Pfade, kein
  Lock, keine Versionen, kein Cache, keine kompilierte Bibliothek — „der ganze Abschluss ist ein
  Compile"; Artefakt byteweise reproduzierbar (gemessen); `build.lyr` als Programm über
  `std.build` (`executable`, `library`, `packed`, `option`, `Profile`, `after()`), das jedes
  Artefaktfeld frei setzen darf; `main.lyr` ist das eine Programm.
- **FFI**: **vier** Grenzen (Stdlib-Native, Native-Root, `RegisterFunction`, `extern "dotnet"`)
  mit vier Typtabellen, vier Fehlerpolitiken, vier Gates; `hostAccess` ist ein **Bypass** der
  Capability-Tabelle (gemessen), `extern` kennt nur Skalare + `string`; ein `extern` kann einen
  String mit halber Surrogate erzeugen, Absturz später mit CLR-Stacktrace und Exit 127; `extern`
  fehlt in Spec §4/§11/§13; keine Export-Richtung, kein C.
- **Editor**: LSP, DAP, Formatter, REPL, DocGen, zwei Clients — Breite wie Swift/C#; Tiefe fehlt:
  kein inkrementeller/abbrechbarer Compile (jeder Tastendruck kompiliert die Welt, 93–106 ms
  je 5-Zeilen-Datei, 0,3–1,9 s je 61-Modul-Projekt), keine Code Actions, Debugger ignoriert
  `condition`/`hitCondition`/`logMessage` still und läuft mit `Capability.All`, Panik beendet
  die Sitzung, REPL wiederholt Seiteneffekte und zeigt keine Warnungen, zwei Deutungen von `///`,
  kein `lyric doc`, Profiler unerreichbar; Debugger/Budget/Profiler sind **Interpreter**-Werkzeuge.
- **Diagnostik**: `(Code, Severity, Span, Message, Notes?)`, vier Severities, Severity gehört dem
  Code (§12.1), Katalog per Wächtertest gegen `appendix-a`, „did you mean", Terminal-Injection
  geschlossen, Panik mit Code + Backtrace (Exit 101); aber `IR0001` als Sammelcode, kein
  Unterdrücker im Quelltext, `--deny-warnings` alles-oder-nichts, keine anwendbaren Fixes, ein
  Span je Diagnose, kein `explain`, JSON-Vertrag ungeschrieben, Migrationsfamilie
  `SEM0107–0110` immer an ohne Schalter.

## Schon entschieden (Bereiche 0–10) — wird hier nicht neu verhandelt

| Dossier | Antwort | Wo |
|---|---|---|
| CLI-16/35/36, F1/F14/F27/F33 (Capabilities, `hostAccess`, `--grant`) | **entfallen**: keine Capabilities in Lyric 5 (Sandbox → Lyric-Script) | 00 Z3 |
| F2 (vier Grenzen) | **eine Grenze**: `extern "C"` ist die ABI selbst; kein `"dotnet"` | 00 Z5, 08 D15 |
| F5/F6 (Host-Fehler, `defer` über die Grenze) | Wurf darf C nicht durchqueren; Callback nicht-werfend oder Wrapper mit Status; `defer` läuft innerhalb der Lyric-Frames | 01 E6/E7 |
| F16 (Callbacks aus fremden Threads) | Queue + Lyric-Handler; Scheduler je Thread, Koroutinen migrieren nicht | 06 G1, Design-Runde 2026-09 |
| CLI-26, BP-08/09 (Cache, kompilierte Bibliothek) | Quelle ist das Format; Build-Cache ohne Versprechen; kein kompiliertes Bibliotheksformat | 01 L7 |
| BP-01/02/05/06/07 (Manifest, Version, Quellen, Lock, Auflösung) | `lyric.toml`, Paketversion, Pfad + Git, `lyric.lock` mit Hashes, MVS, keine Registry in 5.0 | 07 P1–P8 |
| BP-13/18 (Toolchain-Pinnung, Sprachfassung) | Editionen; ein Compile spricht eine Fassung je Paket | 07 V-Editionen |
| BP-25 (Tests im Paket) | `@Test` im Modul oder `tests/`-Root, gleiche Kompilation | 07 V4 |
| BP-33 (std an Toolchain) | ja, ein Ring | 10 U3 |
| D3/D4/D13 (Unterdrückung, `--deny-warnings`, `@Deprecated`) | `@Allow(code)` + `[lints]` im Manifest; `@Deprecated { message, until, replacement }` | 09 A10/A11 |
| D14/D19–D22 (Migrationsfamilie 4.x) | gegenstandslos: harter Cut, keine 4.x-Warnstufen für 5 | 00 Migration |
| D18 (Panik als Diagnose) | Panik = Code + Backtrace, Exit 101; Fehler aus `main` Exit 1 | 05 O4/E8 |
| E11 (Debug = Interpreter), E10 (Profiler) | gdb/lldb/perf ab Tag eins; DAP = Adapter über lldb-dap; kein eigener Debugger | 01 L12 |
| E12/E31 (`///`, Doc-Tests) | `///` Markdown, `lyric doc`; `///`-Codeblöcke laufen als Tests | 09, 10 X5 |
| E2/E28 (Fixes) | `@Deprecated.replacement` speist `lyric fix`; Bereich 12 für Migrationsregeln | 09 A11 |
| Q7 (`lyric expand`), B3 (`lyric api`) | beschlossen als Verben | 08 Q7, 07 B3 |
| Signale im eingebetteten Runtime | keine Handler (`installSignalHandlers = false`) | 10 Q9 |
| Bare-Metal | Laufzeitprofil-Tür, nicht 5.0; skizziert im Abschnitt „Bare-Metal (Tür)“ am Ende | 10 Q9 |

## Fragen

Reihenfolge: W1 (CLI) → W2 (Projekt, Profile, Ziele) → W3 (`build.lyr`) → W4 (FFI) →
W5 (Einbettung, Script-Nesting) → W6 (Diagnostik) → W7 (Lints) → W8 (Editor, Formatter, REPL,
Doku) → W9 (Distribution).

## W1 — CLI: ein Binary, Verben, Optionen, Ausgabe: **entschieden** (2026-09-29)

Grundlage verschoben: keine VM (L7) — der Grund für den 4.x-Werkzeugkasten („`lyrvm` ohne
Compiler") entfällt; der C#-Compiler wird als NativeAOT-Binary ausgeliefert (W9).

| # | Entscheidung | Vorbild / Verworfenes |
|---|---|---|
| C1 | **Ein Binary `lyric` mit Verben** (CLI-1 B); `lyric lsp`/`lyric dap` sind Verben (stdio). Kein Treiber, keine doppelte Optionsarität, keine drei Prozessstarts. **Name** (Maintainer, 2026-09-30): das 5.0-Binary heißt **`lyric`**, nicht `lyric5` — die alte Linie zieht unter einen eigenen Namen um (`lyric-script`, R6), eine Major-Zahl im Befehl wäre bei einem 6 eine Lüge oder ein Bruch (Python-`python3`-Erbe verworfen, Raku-Weg); **`lyric5` ist der Arbeitsname**, solange `main` noch den 4.x-Treiber `lyric` baut (M0–M17) | Cargo, Go, Zig, Deno; verworfen: Werkzeugkasten (4.x), PATH-Erweiterungen (Tür) |
| C2 | **Verben 5.0**: `new`, `init`, `build`, `run`, `test`, `bench`, `check`, `fmt`, `fix`, `doc`, `api`, `expand`, `explain`, `clean`, `add`/`remove`, `update`, `metadata`, `env`, `lsp`, `dap`, `toolchain`, `version`, `help`, `completions`. **Weg**: `pack` (das native Binary ist das Artefakt), `disasm`/`verify` (`lyric build --emit c\|ir`), `repl` (W8). Türen: `publish`, `vendor`, `watch` | CLI-2 C |
| C3 | **Optionsgrammatik**: `--flag value`/`--flag=value`, Kurzflags, `--no-X`, globale Optionen vor oder nach dem Verb (`-q`, `-v`, `--color`, `--json`, `-C dir`), **streng** (unbekannt = Exit 2), `--` trennt Programmargumente; **eine Optionstabelle je Verb** erzeugt `--help`, Completions (`bash zsh fish pwsh`) und die Spec-Tabelle | Cargo, Go `flag` |
| C4 | **Präzedenzleiter** (CLI-21 A): Kommandozeile > `LYRIC_*` > `lyric.toml` > benutzerweite `config.toml` > Vorgabe; Feldflag > Profilflag; `lyric env` zeigt Werte mit Herkunft | Cargo, `go env` |
| C5 | **Exit-Codes** (CLI-32 A): 0 ok · 1 Eingabe abgelehnt (Compilefehler, rote Tests, `deny`-Lint) · 2 Kommandozeile/Umgebung falsch · 101 Panik der Toolchain; `lyric run`/`test` **reichen den Programm-Exit durch** (Panik 101, entkommener Fehler 1, 05 O4); `fn main(): int` wird `& 0xFF` (dokumentiert), Warnung bei konstantem `return` außerhalb `0..255`; **kein `ExitCode`-Typ** | Cargo; verworfen: Rust `ExitCode` (CLI-12 E), Sättigung, sysexits-Stufen |
| C6 | **`--json`** = NDJSON-Ereignisstrom (Diagnosen, Artefakte, Testergebnisse, Fortschritt) mit Schema in der Spec (Diagnoseform W6); `--quiet` unterdrückt nur Fortschritt | Cargo `--message-format=json` |
| C7 | **Terminal**: `--color auto\|always\|never`, `NO_COLOR`, `TERM=dumb`, Fortschritt nur am TTY; Diagnoseausgabe rustc-artig (W6) | rustc |
| C8 | **Datei oder Projekt**: `lyric run` = Standard-Binary des Pakets (sucht `lyric.toml` aufwärts); `lyric run pfad.lyr` = **Einzeldatei als implizites Paket** (Skript-Modus, nur `std`); `--bin name` bei mehreren | Go, Cargo |
| C9 | **Kosten** (CLI-25): Whole-Program-Compile je Lauf über den Cache (L7) — unverändert = kein Compile; Ratchets in Verhältnisform: Hello-World kalt ≤ 400 ms, **warm ≤ 50 ms über dem nackten Programmstart**; NativeAOT-Compiler + `zig cc` im selben Prozessbaum | Zig, Go |
| C10 | **CLI = versionierter Vertrag** (CLI-30): Verben, Optionen, Exit-Codes, JSON-Schema in der Spec; ein Verb/Flag fällt nur in einem Major, vorher `deprecated` in `--help` und beim Aufruf; `lyric --version` nennt Compiler, Edition, `std`, C-Compiler | Go 1 |

## W2 — Projektmodell: Manifest-Schema, Profile, Ziele, `out/`: **entschieden** (2026-09-29)

Neu gegenüber dem Dossier: mit dem C-Backend ist **Cross-Compilation real** (`zig cc`), das
Artefakt ist ein natives Binary je Ziel.

```toml
[package]
name = "app"            # Pflicht; Modulpräfix (07)
version = "0.1.0"       # Pflicht, SemVer
edition = "5"
description = "…"  license = "MIT"  repository = "…"  authors = ["…"]
include = […]  exclude = […]        # Abweichung von der Vorgabe (P8)
toolchain = ">=5.1"                 # P12

[[bin]]                 # optional; Konvention: src/main.lyr = das eine Programm
name = "tool"  entry = "src/tool.lyr"

[dependencies]
geo  = { path = "../geo" }
http = { git = "https://…", tag = "v1.2.0" }
util = "1.2"            # Registry-Form: Tür (07 P8)

[native]                # 07 B5
sources = ["native/*.c"]  include = ["native/include"]  libs = ["z"]
[native.windows]  libs = ["ws2_32"]

[lints]                 # 09 A10
deny = ["unused-result"]  allow = ["dead-code"]

[profile.release]       # eingebaut: debug, release
opt = 2  lto = true  debugInfo = false
[profile.staging]
inherits = "release"  debugInfo = true
```

| # | Entscheidung | Vorbild / Verworfenes |
|---|---|---|
| P1 | **Manifest wird gelesen, nie ausgeführt** — Profile, Binaries, Abhängigkeiten, Lints stehen in `lyric.toml`; `build.lyr` (W3) *definiert* davon nichts | Cargo; gegen Zig (`build.zig` als Wahrheit) |
| P2 | **Programme**: `src/main.lyr` per Konvention, weitere über `[[bin]]` (07 M7d) — nicht über ein Skript, nicht `src/bin/*` (BP-32: kein vierter Weg); ohne beides ist das Paket eine Bibliothek. *Seit 2026-12-24 (SC2, Nachtrag „Bauschalter“ unten) trägt `[[bin]]` das Feld `console = false`; ein Paket mit nur `src/main.lyr` braucht dafür einen `[[bin]]`-Eintrag* | Cargo `[[bin]]` |
| P3 | **Profile** (BP-12 B + BP-24 D): `debug`/`release` eingebaut, benannte mit `inherits`; Felder `opt`, `lto`, `debugInfo`, `denyWarnings`, `overflowChecks` (nur explizit, T2), `fastMath` (L10), *`opt` nimmt seit 2026-12-24 auch `"size"` (SC1), gestrichen sind `panic = "abort"` und `strip`, `hardening` ist eine Tür*; (`fastMath`: seit 2026-12-24 nur noch die Vorgabe `@Float { .reassociate, .fuse, .reciprocal }` für die Funktionen des eigenen Pakets, `std` und fremde Pakete rechnen wie geschrieben, `@Float { .exact }` nimmt eine Funktion aus, 01 GK4); Kommandozeilen-Feldflag > Profil; unbekannter Profilname = Fehler (auch aus `LYRIC_PROFILE`); *M11 S5 (2026-10-16): das Feld `gc` (`"immix"`, Vorgabe, oder `"boehm"` zum Vergleich, 13 M11 P11) mit dem Feldflag `--gc`* | Cargo |
| P4 | **Ziele**: `--target x86_64-linux-gnu` (Zig-Tripel), Vorgabe = Wirt; Cross-Compile über `zig cc`; `[native.<os>]` je Ziel; **`out/<profil>/<ziel>/<name>`** — Zielachse immer im Pfad (BP-15/19); kein Zielverzeichnis im Manifest | Zig, Go |
| P5 | **`out/` liegt beim Manifest** (BP-23 D); Projektsuche endet am nächsten Manifest, sonst `.git`/Wurzel; Bau aus Unterverzeichnis **nennt** das Projekt; `out/cache/` (L7), `out/.lock` (flock, BP-30); `lyric clean` = `out/` löschen | Cargo `target/`, Go |
| P6 | **Reproduzierbarkeit als Zusage + Konformanztest** (BP-29 C): gleiche Quelle, Optionen, Toolchain **und C-Compiler** ⇒ gleiche Bytes; keine Zeitstempel, `-ffile-prefix-map`, deterministische Emission (L10) | Go `-trimpath`, Nix |
| P7 | **Fremder Entry ist ein Fehler** (BP-14 D) mit Hinweis auf Pfadabhängigkeit; **Workspaces Tür** (`[workspace] members`, 07 P9) | Go, Cargo |
| P8 | **Paketinhalt** (BP-28 D): Vorgabe = Manifest, `src/`, `native/`, `build.lyr`, `README*`, `LICENSE*`; nicht `tests/`, `out/`; `include`/`exclude` weichen ab; der Lock-Hash (07 P5) läuft über diese Menge | Cargo |
| P9 | **Offline**: Git-Abhängigkeiten im Benutzer-Cache (`~/.cache/lyric/git`), `--offline`; `lyric vendor` Tür | Cargo |
| P10 | **`lyric metadata --json`** (BP-27): Paketgraph, Binaries, Profile, Ziele, `out/`-Pfade | Cargo `metadata` |
| P11 | **Build-Optionen ins Programm** (BP-17): nur `target.*` und `profile.*` als `comptime`-Konstanten (09 B4); `-D key=value`/Features **Tür** | Zig `-D…` verworfen für 5.0 |
| P12 | **Toolchain-Pin**: `[package] toolchain = ">=5.1"` (Fehler mit Hinweis auf `lyric toolchain install`); Edition wählt die Sprachfassung (07) | Rust `rust-version` |

## W3 — `build.lyr`: Programm, Daten oder Graph: **entschieden** (2026-09-29)

Verschoben gegenüber dem Dossier: das Manifest ist die Wahrheit (P1), und ohne Capabilities
(Z3) gibt es keine Skript-Sandbox — es bleiben Vollzugriff mit Vertrauensregel oder kein Skript.

| # | Entscheidung | Vorbild / Verworfenes |
|---|---|---|
| BS1 | **`build.lyr` bleibt — als gewöhnliches Lyric-Programm mit Vollzugriff, das *vor* dem Compile läuft und nichts definiert** (P1): nur **tun** — Quelltext nach `gen/` erzeugen (09), native Teile bauen, Link-Einstellungen beisteuern. `lyric new` erzeugt keins (BP-32 D) | Cargo `build.rs`; verworfen: Zig (`build.zig` definiert das Projekt), Sandbox (BP-10 B), Go `go generate` |
| BS2 | **`std.build`**: `build.target`, `build.profile`, `build.outDir`, `build.genDir` (= `gen/`), `build.rerunIfChanged(paths)`, `build.linkLib(name)`, `build.cFlags(…)`, `build.compileC(sources, …)`, `build.warn(msg)`; sonst die normale std | Cargo `cargo:rerun-if-changed`, `cargo:rustc-link-lib` |
| BS3 | **Eigener Modulraum** (BP-11 C): `build.lyr` + `build/`, `[build-dependencies]`; sieht `src/` lesend (D), kompiliert sich nie hinein | Cargo |
| BS4 | **Wann**: vor dem Compile, wenn Skript, `[build-dependencies]` oder eine `rerunIfChanged`-Eingabe sich geändert hat, sonst Cache; `lyric check`/`lsp` lassen es einmal laufen, damit `gen/` existiert; `--help`/Completions führen nie etwas aus | rust-analyzer |
| BS5 | **Vertrauensregel** (CLI-17): Wurzelpaket-Skript läuft immer; **Skripte von Abhängigkeiten nur mit `[trust] build-scripts = ["…"]`** im Wurzel-Manifest, sonst Fehler mit Paket und Zeile | **pnpm 10**, Deno; gegen Cargo/npm |
| BS6 | **`gen/` ist sichtbarer Modulraum** (`app.gen.schema`), nicht eingecheckt, in Diagnosen und Debugger eine Datei | 09 |
| BS7 | **Türen**: `[tasks]` (`lyric task name`), Schritt-Graph mit deklarierten Ein-/Ausgaben | Deno `task`, Bazel |

## W4 — FFI: `extern "C"`, Typen an der Grenze, Export, Bindungen: **entschieden** (2026-09-29)

Grundlage aus 00/01: C-ABI ist die Muttersprache (Z5), Structs sind inline C-Structs, der GC
bewegt nicht (L1), Yields dürfen C-Frames durchqueren (L4), `extern "C"` wirft nie (E6/E7).

| # | Entscheidung | Vorbild / Verworfenes |
|---|---|---|
| X1 | **Form** (D15): `extern "C" fn strlen(s: CStr): usize = "strlen";` (bis 2026-12-23 stand `uint`, ZS5) einzeln oder gebündelt `extern "C" { fn …; }`; Symbolname = Funktionsname, `= "sym"` weicht ab; **Linken über `[native] libs`** (P1), kein `@Link`; Variadik: `extern "C" fn printf(fmt: CStr, ...): int` (C-Promotion) | Rust, Zig; verworfen: `@Link` |
| X2 | **Typtabelle (normativ)**: `int8…uint64` ↔ `int8_t…uint64_t`, `int` = `int64_t`, `uint` = `uint64_t`, `usize` = `size_t`/`uintptr_t`, `isize` = `ptrdiff_t`/`intptr_t` (seit 2026-12-23, ZS5; zuvor `uint` ↔ `size_t`), `float32/float64` ↔ `float/double`, `bool` ↔ `bool`, `char` ↔ `uint32_t`; **`*mut T`** ↔ `T*`, **`*T`** ↔ `const T*`, **`?*T`** ↔ nullbarer Zeiger (V5-Niche) — in der Edition `"5"` heißt `*mut T` noch `Ptr<T>` (ZS39); `CStr` ↔ `const char*`, ein roher Zeiger (10 ZS26); **ein gewöhnliches Struct** ↔ C-Struct nach Plattform-ABI (auch als Wert; ob es nach C darf, hängt nur an seinen Feldern, ZS28 — `@Layout(C)` am Struct entfällt mit der Edition `"5.4"`), `@Layout(uint8)` am Enum ↔ C-Enum/Integer; `T[N]` im Struct inline; `union` (ZS30) und `bits` (ZS29); `extern "C" fn(int) -> int` ↔ Funktionszeiger. **Nicht**: Klassen, `string` als Rückgabe, `Slice`, `?T` außer Zeiger, Closures, Tupel, Enums mit Nutzlast, Interface-Werte. **`@Layout`** statt Rusts `@Repr` — der Name sagt, was es tut (Maintainer). *Seit 2026-12-23 liegt jedes Struct in der geschriebenen Reihenfolge mit den Abständen von C (ZS28); die Zeile erlaubte dem Compiler, ohne Attribut Felder umzuordnen und Nischen zu nutzen; `@Layout` bleibt am Enum* | Rust `#[repr(C)]`, Zig `extern struct`, C# `StructLayout`; verworfen: alle Structs C-Layout, Union/Bitfelder (Tür) — *2026-12-23 umgekehrt: alle Structs liegen wie in C, `union` und `bits` werden gebaut (ZS28–ZS30)* |
| X3 | **Strings**: `string` ist im Layout **NUL-terminiert** (ein Byte je String) → koerziert als Argument zu `CStr` **ohne Kopie** (GC unbeweglich); `CStr` aus C ist geliehen: `toString()` kopiert und prüft UTF-8 (`throws Utf8Error`), `length()`; Halten über den Aufruf hinaus nur mit `GcHandle` (X6). *Seit 2026-12-23 (5.4): ein `CStr` ist ein roher Zeiger, Lesen nur in `unsafe` (10 ZS26); ein `string` geht weiter ohne Kopie an `const char *`, eine `StringView` nie still (10 ZS25)* | Zig `[*:0]const u8`; F21 A |
| X4 | **Speicher und `unsafe`**: `Ptr<T>.read()/write(v)/offset(n)/cast<U>()`, `ffi.alloc(n)`/`free(p)` nur in **`unsafe { … }`** (kontextuelles Schlüsselwort); der *Aufruf* eines `extern` ist nicht `unsafe` (Zig-Haltung); `Slice<T>.asPtr()`/`T[].asPtr()` sicher, Nutzung unsafe; **keine Arena** (F11 B war die Sandbox-Antwort) — *Stand 5.0; seit 2026-12-23 gibt es eigenen Speicher mit Arenen in `std.raw` (10 ZS20, ZS21, 5.4), und `unsafe fn` macht die Liste der unsicheren Aufrufe zu einem Merkmal der Deklaration (08 ZS57)* | Rust, Zig; verworfen: Java-FFM-Arena, Handle-Tabelle |
| X5 | **Callbacks**: nur nicht-fangende Funktionen/Lambdas koerzieren zu `extern "C" fn(…)`; Closures über **`ffi.Callback.new(closure)`** → `(fnptr, userdata: Ptr<void>)` mit GC-Pin, `release()`; Callback-Typ **nicht-werfend** (E7); *seit 2026-12-23 benennt der Callback-Typ seinen Kontextparameter (`userdata`, ZS44), statt dass der erste oder letzte `void*` geraten wird (ZS12)*; Fehlerbrücke `ffi.stash(e)` im Callback + `ffi.takeStashed()` nach dem Aufruf (Task-lokal, E7-Form); **Panik im Callback = Abbruch**; Callbacks dürfen parken/yielden (L4) | Rust, Go cgo |
| X6 | **Lebensdauer**: während eines Aufrufs sind Lyric-Zeiger stabil; darüber hinaus **`GcHandle.pin(obj)`** + `release()`, `asPtr()` für `void* userdata`, `GcHandle.from(ptr)`; C-Speicher gehört dem Programm | .NET `GCHandle`, Go `cgo.Handle` |
| X7 | **Fremde Threads**: Callback auf einem Thread ohne Lyric-Scheduler → **Queue des besitzenden Threads** (06), nur `void`-Callbacks; mit Rückgabewert von fremdem Thread = Abbruch mit Meldung; `Callback.new(closure, thread: …)` wählt den Besitzer | Kotlin-Dispatcher-Form |
| X8 | **Export**: `@Export("c_name") pub fn f(a: int): int` → C-Symbol (nur X2-Typen; Reachability-Wurzel, 07 B6); `lyric build --lib` erzeugt `lib<name>.a`/`.so`/`.dll` **und `<name>.h`** mit Exporten plus `lyr_init`/`lyr_shutdown` (W5) | Rust `cbindgen`, Go `//export`, Swift `@_cdecl` |
| X9 | **Bindungen**: 5.0 von Hand, C-Bibliotheken als Pakete (07 B5, `-sys`-Muster); **`lyric bindgen` Tür** (libclang) — *Leitsatz seit 2026-12-23: was `bindgen` übersetzt, übersetzt es ohne Raten und mit richtigem Layout; alles andere lässt es weg und nennt den Grund (ZS53)* | Rust `bindgen`; Zig `@cImport` verworfen |
| X10 | **Optimierer/Vertrag**: `extern`-Aufruf ist opak (Speicher-Clobber); **`@Pure` auf `extern` Tür** (Reinheit ohne Körper ist eine Behauptung, die still miskompiliert — Gewinn klein); Typtabelle, `@Layout`-Regeln je Zieltripel und Callback-Regeln als Normtext (F2/F10/F18) | GCC `__attribute__((const))` |

## W5 — Einbettung und Script-Nesting: **entschieden** (2026-09-29)

### A. Lyric 5 im C-Host

| # | Entscheidung | Vorbild / Verworfenes |
|---|---|---|
| H1 | **Ein Runtime je Prozess**: `lyr_init(const LyrConfig*)` / `lyr_shutdown()`; `LyrConfig { argc, argv, install_signal_handlers (10 Q9), heap_limit, stdout_write/stderr_write (nullbare Callbacks), log }`; zweites `lyr_init` = Fehler; generiert in `<name>.h` (X8) | Python `Py_Initialize`; Lua-Mehrfach-States verworfen (ein Heap, L1/G3) |
| H2 | **Exporte sind die API** (X8): ein Export läuft als Task auf dem Scheduler des rufenden Threads (S6) und **pumpt bis zum Ende** — synchron aus Host-Sicht, parken erlaubt; asynchron über `spawnDetached` + **`lyr_step(): bool`/`lyr_run()`** (S5) | Lyric 4, Erato |
| H3 | **Fehler/Panik über die Grenze** (E7-Form, 05 O5): werfende Exporte bekommen **`LyrStatus name(args…, R* out)`**; `LYR_OK`/`LYR_ERROR`/`LYR_PANIC`; `lyr_take_error(LyrError*)` (Typname, Meldung, Ursachenkette); **Panik im Export = `LYR_PANIC`, Runtime bleibt nutzbar** (Task-Grenze, T4) | Swift `@_cdecl`-Muster; gegen Rust (Panik über FFI = abort) |
| H4 | **Host-Threads**: erster Aufruf attacht lazy einen Scheduler (G1); `lyr_detach_thread()` optional; Objekte dürfen Threads wechseln, Container/Handles nicht gleichzeitig (G3) | Go cgo; JNI `AttachCurrentThread` verworfen |
| H5 | **Host-Objekte in Lyric**: `Ptr<void>` in Ein-Feld-Struct (T15) oder `Closeable`-Klasse — der Host besitzt; keine Handle-Tabelle, keine Lebendprüfung (F22 D verworfen); Lyric-Objekte im Host über `GcHandle` (X6); `lyr_gc_collect()`, `lyr_gc_stats()` | Go cgo, Lua `lightuserdata` |
| H6 | **Reentranz** Host → Lyric → Host → Lyric gewöhnlich; kein Tiefenzähler (S6); Stack-Overflow = Guard-Page-Panik | Lua `LUAI_MAXCCALLS` verworfen |
| H7 | **Dynamisches Laden**: `ffi.Library.open(path): Library throws IoError`, `lib.symbol<extern "C" fn(int) -> int>("name"): ?…`, `Closeable`; **Lyric-Plugins** (Lyric-`.so` in Lyric-Programm) **Tür** — zwei statisch gelinkte Runtimes = zwei GCs; bräuchte `--shared-runtime` | Rust `libloading`, C# `NativeLibrary` |
| H8 | **Kein Compiler im Host** (JIT-Skripting von Lyric 5) in 5.0; Tür = interpretierbares IR (L7) | — |

### B. Lyric-Script in Lyric 5

| # | Entscheidung | Vorbild / Verworfenes |
|---|---|---|
| H9 | **Kein Script-Nesting in 5.0** (Z4). **Wird neu geplant, sobald die native Script-VM steht** (Maintainer, 2026-09-29 — „nur angestoßen"). Bis dahin: Prozessgrenze (`lyric-script` als Kindprozess, Pipes) als Ring-Paket; **CoreCLR-Hosting verworfen** (zieht das Laufzeitgewicht zurück, das Z1 ablegt). Vorgedacht für die spätere Planung: **(a) Modul-Mix im Paket** — `[script] root/toolchain/embed` im Manifest, Grenze **einmal** in Lyric 5 als `@ScriptApi`-Funktionen (→ Natives der VM) und `extern "script"`-Stubs, API-Beschreibung aus dieser Quelle, Bytecode per `embed` ins Binary oder daneben (Hot-Reload/Modding), VM als Bibliothek gelinkt, Marshalling = Native-Tabelle (Bibliotheks-, keine Sprachgrenze), zwei LSPs nach Dateiendung; **(b) Datei-Mix** (HTML-Idee des Maintainers) nur als Makro `script! { … }` (Q5) — braucht einen comptime-aufrufbaren Script-Compiler (Q3), kein Sprachfeature; die echte HTML-Analogie (Objektmodell + Verhalten in einer Datei) wäre ein Erato-Format, nicht Lyrics; **(c) die andere Tür**: Lyric-5-Module im IR-Interpreter (L7) — dasselbe Typsystem, keine Grenze, Hot-Reload/Budget/Sandbox durch den Interpreter, aber ohne Z4s Script-Freiheit | VS Code Extension-Host (Prozess), Rust `inline-python` (Makro) |
| H10 | **Vormerk GUI-Format** (Maintainer, 2026-09-29; Ring, nicht `std`): XAML-artiger **Baum** (Elemente = Lyric-Klassen der UI-Bibliothek, Attribute = Felder, **Bindungen kompiliert** wie `x:Bind`), **Blöcke in Lyric 5** (`onClick = { … }`, Blazor/Compose-Modell — QML ist die Warnung: JS-Blöcke wurden zehn Jahre lang wegkompiliert), erzeugt per `embed` + `comptime`/`gen/` (09, BS6) als Klasse; **Code-Behind = `extend MainWindow { … }`** (methoden-only `extend` ist frei); **Lyric-Script-Blöcke als Sandbox-Variante** (`script = "lyric-script"`) für nutzereditierbare Oberflächen, sobald H9 steht; Layout-Hot-Reload braucht kein Script (Baum ist Daten); LSP-Schema aus `lyric api`/`std.meta`; Rendering-Backends als Ring-Pakete über FFI. Geplant mit dem Ring | XAML/`x:Bind`, Blazor `@code`, Compose; gegen QML |

## W6 — Diagnostik: Katalog, Form, JSON, Fixes: **entschieden** (2026-09-29)

| # | Entscheidung | Vorbild / Verworfenes |
|---|---|---|
| G1 | **Record**: `Diagnostic { code, severity, spans: [LabeledSpan] (ein primärer, sekundäre mit Beschriftung), message, notes: [Note { kind: Place \| Help \| Suggestion \| Category, span?, text, replacement?, applicability? }] }` (D10 B, D26 B). **Severities `Error`, `Warning`, `Hint`** — `Info` gestrichen (D25 B); `Hint` = Editor-Abschwächung | rustc, Clang |
| G2 | **Codes nummeriert** `LYR-<BEREICH><NNNN>`, Bereichssatz **offen** (`LEX PAR RES SEM CT MAC CG LNK RT CLI ICE`; D16 B, D31 D); **Lints tragen zusätzlich einen Namen** (`dead-code`); `@Allow` und `[lints]` nehmen Name oder Nummer | TypeScript/Go, Rust |
| G3 | **Severity gehört dem Code** (§12.1); nur **Lints** haben eine bewegliche Stufe (`allow`/`warn`/`deny`, W7); `deny` = Fehler mit Exit 1 (C5; kein Exit 3, D30 B verworfen); **„Warnungen als Fehler" ist ein Schalter** (W7 L2) | Rust |
| G4 | **Kein Sammelcode**: `IR0001` fällt; jede Ablehnung nennt ihren Grund im eigenen Code; Compilerfehler = `LYR-ICE0001` mit „bitte melden", Dump und Backtrace (D1/D2) | rustc ICE |
| G5 | **Ausgabe rustc-artig**: `error[LYR-SEM0042]: message` · `--> pfad:zeile:spalte` · Snippet mit Rinne, mehrere beschriftete Unterstreichungen · `= note:`/`= help:`; Zeilenkürzung; Farbe nach C7; **Pfade projektrelativ** (`--absolute-paths`); Reihenfolge Datei → Position, deterministisch, kein Vertrag (D24) | rustc |
| G6 | **Folgefehler**: Typfehler vergiftet den Ausdruckstyp (`<error>`), Abgeleitetes schweigt (D6 D); `--max-errors 50` (D8) | rustc/Clang |
| G7 | **Fixes im Record** (D9 B): `Suggestion` mit `replacement` und `applicability: safe \| needsReview`; `lyric fix` wendet `safe` an, LSP zeigt beide; `@Deprecated.replacement` erzeugt eine (09 A11) | rustc `MachineApplicable` |
| G8 | **`--json` = NDJSON** (D15 B): eine Diagnose je Zeile, `version`, Summenzeile; Schema in der Spec; Panik/ICE als Zeilen mit `kind`; SARIF Tür | Rust `--error-format=json` |
| G9 | **`lyric explain CODE`** aus eingebettetem Katalog; LSP `codeDescription.href`. **Katalog-Heimat `diagnostics.toml` im Compiler-Repo**, Spec-Appendix daraus generiert (D16 E, D29) — Regeln spec-first, Katalog nicht | rustc `--explain`, GHC error index |
| G10 | **Wächter** (D16 B+C+D, D27): jeder emittierte Code im Katalog, jeder Katalogcode emittiert oder zurückgezogen, **jede Warnung mit rotem und grünem Konformanzfall**; Meldungsinvarianten als Test; Stilfibel in `CONTRIBUTING` | Rust |
| G11 | **Fremde Diagnosen** (D28 C): Warnungen aus Abhängigkeiten und `std` nicht gezeigt (`--warn-deps`), Fehler immer | Cargo `--cap-lints` |
| G12 | **`comptime`/Makro-Spans** (D31 C+D): Hauptspan an der Aufrufstelle, Notizkette mit Frames; `lyric expand` | rustc |
| G13 | **Laufzeit**: Paniken mit Code (`LYR-RT…`) und Backtrace, Exit 101; entkommener Fehler `error: message` + Ursachenkette, Exit 1 (05 O4/E8) — dieselbe Textform, `explain` kennt beides | Rust |

## W7 — Lints: **entschieden** (2026-09-29)

Maintainer: viele sinnvolle Warnungen (in 4.x erst vergessen, dann dünn) und ein schaltbares
„Warnungen als Fehler".

| # | Entscheidung | Vorbild |
|---|---|---|
| L1 | **Stufen** `allow`/`warn`/`deny` je Lint; gesetzt über `[lints]` (paketweit), `@Allow(name)`/`@Warn`/`@Deny` an Deklaration oder Modul (09 A10), CLI `-A`/`-W`/`-D name`; ein Mechanismus, drei Orte, Präzedenz C4 | Rust |
| L2 | **Warnungen als Fehler**: Gruppe `warnings` — `[lints] warnings = "deny"`, CLI **`--deny-warnings`** (= `-D warnings`), Profilfeld `denyWarnings` (P3); wirkt auf jede Warnung inkl. Deprecations; **neue Lints in einem Minor starten als `warn`** (Toolchain-Pin P12 schützt `deny`-Projekte) | Rust `-D warnings`, C `-Werror` |
| L3 | **Gruppen**: `unused`, `correctness`, `resources`, `concurrency`, `deprecation`, `style`, `perf`, `docs`; `[lints] style = "allow"` schaltet eine Gruppe | Clippy-Gruppen |
| L4 | **Lints laufen in `check` und `build`**, kein `lyric lint`; Teil des Katalogs (G2), jeder mit rotem und grünem Konformanzfall (G10) | Go `vet` (getrennt) verworfen |
| L5 | **Editor**: `unused` als `Hint` mit `Unnecessary`-Tag, sonst `Warning`; Fixes nach G7 | rust-analyzer |

**Die Liste** (Standardstufe):

| Gruppe | Lints |
|---|---|
| **unused** (warn) | `unused-variable`, `unused-parameter` (`_x` schweigt), `unused-import`, `unused-result` (Rückgabe einer werfenden oder `@MustUse`-Funktion verworfen), `unused-assignment`, `unused-var` (`var` nie neu zugewiesen → „`let` genügt"), `unused-label`, `unused-generic`, `dead-code` (nicht-`pub` ohne Nutzung; Attributträger ausgenommen), `unreachable-code`, `unreachable-pattern` (4.x „kein Fehler" → Warnung) |
| **correctness** (warn) | `assignment-in-condition` (Y), `self-assignment` (`x = x`, `x = x++`, D), `comparison-always` (`uint >= 0`), `float-equality` (allow), `prelude-shadowing` (I8), `shadowed-local` (allow), `module-shadowing` (07 K4), `int-literal-adapts` (allow). Fehler bleiben Fehler (Konstantenüberlauf, `!` auf Nicht-Optional, fehlendes `try`) — kein zweiter Fehlerkanal |
| **resources** (warn) | `closeable-never-closed` (R3), `unused-task` (`Task<T>` verworfen — `spawnDetached` sagt es) |
| **concurrency** (warn) | `global-var-without-sync` (Modul-`var` in einem Programm mit Threads, 06) |
| **deprecation** (warn) | `deprecated` (A11; abgelaufenes `until` = Fehler), `deprecated-edition` (Bereich 12; Warnung der Gruppe `deprecated`, kein bloßer „Hinweis“, 2026-12-23, O13) |
| **style** (warn) | `naming` (N1), `reserved-device-name` (07 M8 — deny), `redundant-clone`, `needless-return` (allow), `loop-instead-of-while-true` (allow) |
| **perf** (allow, außer *) | `string-concat-in-loop`* (warn → `StringBuilder`), `large-value-copy` (Struct > 64 B als Wert; 02: 16-B-Richtlinie bleibt Doku), `boxed-interface-in-hot-loop` |
| **docs** (allow) | `missing-docs` (`pub` ohne `///`; Bibliotheken setzen `deny`), `broken-doc-link` (warn) |

## W8 — Editor, Formatter, REPL, Doku: **entschieden** (2026-09-29)

L12 (gdb/lldb, kein eigener Debugger/Profiler) und L7 (Quelle ist das Format) haben die
schweren Fragen des Dossiers schon beantwortet.

| # | Entscheidung | Vorbild / Verworfenes |
|---|---|---|
| E1 | **`lyric lsp`** im selben Binary (C1); **modulgranulare Wiederverwendung** (E1 B): Parse+Sema je Modul, Cache-Schlüssel Modulgraph, Diagnosen ohne Monomorphisierung/Lowering (= `check`), abbrechbar, inkrementeller Sync, Pull-Diagnosen; **kein zweites Frontend** | gopls; verworfen: Salsa/Roslyn, Ganz-Compile je Tastendruck |
| E2 | **Fähigkeiten**: Hover, Completion aus dem Schnappschuss, Signaturhilfe, Definition/Referenzen/Rename paketweit **und in Abhängigkeiten** (alles Quelle, L7; `std`-Quelle bei der Toolchain), Code Actions (G7, Lints), Inlay-Hints, semantische Tokens, Symbole, Folding; Tests: CodeLens „Run/Debug test" + `lyric/tests` + `lyric test --json` (E24); `lyric expand` als Kommando; Formatierung als minimale Edits (E29 B) | gopls, rust-analyzer |
| E3 | **Workspace**: ein Server je Workspace, jedes `lyric.toml` ein Projekt (P5), Dateien außerhalb = Skript-Modus (C8); `build.lyr` = Einheit „Build-Skript" (BS3), `tests/` = Paket (V4) | — |
| E4 | **`lyric dap` = Adapter über lldb-dap** (L12): Namen entmangelt (C4), **Lyric-Typen als lldb-Summaries/synthetische Kinder** in `lyric.lldbinit`; **Panik = Breakpoint auf `lyr_panic`**; bedingte Breakpoints/Attach/`runInTerminal` nativ; Tasks: OS-Thread = DAP-Thread, schwebende Koroutinen als Scope „Tasks" über eine lldb-Erweiterung (E15 A); DWARF, Windows über `windows-gnu` — **Risiko benannt**: lldb auf Windows; `-windows-msvc` + PDB als Tür | `rust-lldb`, delve; verworfen: eigener Debugger |
| E5 | **Formatter `lyric fmt`**: eine Form, keine Optionen (E6 A), `--check`; **Kommentare und redundante Klammern bleiben** (Trivia am AST); Semantik-Erhalt-Test (Korpus → beide Fassungen zu C, verglichen); Formvertrag (E30 A): Formänderung nur für Bedeutungsfehler/dokumentierte Regel, mit CHANGELOG-Satz | gofmt, zig fmt; verworfen: Optionen |
| E6 | **Kein REPL in 5.0** (E5 C): Skript-Modus mit warmem Cache (C9); REPL braucht den IR-Interpreter (L7-Tür); Lyric-Script hat einen | Go; verworfen: Replay-REPL |
| E7 | **`lyric doc`**: statische Seite aus `///` (CommonMark, Intra-Doc-Links `[Type.method]`), Paket + Abhängigkeiten; `///`-Blöcke als Tests (X5); **`lyric api`** Text + JSON, `--diff <version>` (07 B3) | rustdoc, `cargo semver-checks` |
| E8 | **Clients** VS Code und JetBrains first-party, dünn; **eine Tree-sitter-Grammatik** im Org als Hervorhebungsquelle für alle Clients, semantische Tokens vom Server darüber (E13) | Zig, Rust |
| E9 | **Profiling** nativ (`perf`, Instruments, Tracy; L12); `lyric demangle`; `lyric bench` mit GC-Zählern (X4) | Go `pprof` verworfen |

## W9 — Distribution und Toolchain: **entschieden** (2026-09-29)

| # | Entscheidung | Vorbild / Verworfenes |
|---|---|---|
| T1 | **Ein Archiv je Plattform**: `lyric` (NativeAOT, kein .NET nötig), `std/`, Runtime als **C-Quelle + vorgebautes `liblyr.a` für Tier 1**, `lyric.lldbinit`, Header-Vorlagen; **kein C-Compiler im Archiv** (C8), aber **`lyric toolchain install zig`** lädt `zig` hash-geprüft nach `~/.lyric/`; `lyric env`/`lyric doctor` | Go, Zig; verworfen: Bündelung |
| T2 | **Installationsmodell wie Go 1.21**: Toolchains nebeneinander unter `~/.lyric/toolchains/<version>/`; **`lyric` re-exec't in die Version, die `[package] toolchain` verlangt** (P12), und bietet die Installation an; `lyric toolchain install/list/default/remove`; **kein Multiplexer-Binary** | Go `GOTOOLCHAIN`; rustup verworfen |
| T3 | **Cross-Ziele**: Runtime aus der mitgelieferten C-Quelle je Tripel in `out/cache/runtime/<triple>/` (zig cc cross); `[native]`-Teile ebenso | Zig |
| T4 | **Tiers** (Nachtrag 2026-12-28: Windows und Linux voll getestet, macOS „soweit möglich“ — nachts und im Release, Archive folgen; Zeile CI darunter): Tier 1 (CI, Tests, Releases): `x86_64-linux-gnu`, `aarch64-linux-gnu`, `x86_64-windows-gnu`, `aarch64-macos`, `x86_64-macos`; Tier 2 (baut, ungetestet): `x86_64-linux-musl`, `aarch64-windows`; Tür: `wasm32-wasi` | Rust-Tiers |
| T5 | **Zwei Kanäle, Zig-Modell** (Maintainer, 2026-09-29): **`stable`** = getaggte Releases (SemVer, GitHub Release + Website-Mirror, `SHA256SUMS`, **minisign-Signatur**); **`dev`** = fortlaufende Builds vom `dev`-Branch **ohne jedes Versprechen** (Version `<nächste Version>-dev.<datum>+<sha>`, zum Beispiel `5.3.0-dev…`; die Zahl steht als `DevVersion` in `Directory.Build.props` und wird mit jedem Release über `Version` gehoben), dort wird ausprobiert und entwickelt, von dort wandert es in die stabile Release. **Kein `nightly`** (die 4.x-Nightlies wurden binnen Stunden von Stable ersetzt — ein Kanal ohne Inhalt). `lyric toolchain install dev` / `update` installieren daneben, nie in-place | Zig (Master-Builds + Tags); verworfen: Rust-Nightly-Kanal |
| T6 | **Versionskohärenz**: ein Binary — kein Werkzeug-Versatz (CLI-31 entfällt); Clients prüfen `lyric lsp --version` + Protokollversion (E18); `std` in der Toolchain, `LYRIC_STDLIB` nur für Entwicklung | — |
| T7 | **Toolchain-Pin im Manifest ist die Wahrheit** (P12); `~/.lyric/config.toml` hält `default`; Präzedenz C4 | Go |
| T8 | **Vormerk Website** (Maintainer): Neudesign als eigener Bereich; die Seite **spiegelt die Toolchain-Downloads** (T1/T5) und ist Download-Quelle für `lyric toolchain` neben GitHub — dieselben Hashes und Signaturen; trägt Guide, Spec, Katalogseite (G9), Paket-Doku (`lyric doc`). **Ausgeführt in 14** (der Guide wird dort das Book) | — |

## Review 2026-10-05 — Nachträge beim Bauen (M4–M8a)

Entscheidungen des Maintainers aus der Durchsicht der offenen Punkte vor dem Abschluss von M8a.
Die Kennungen sind die des Reviews; „Betrifft“ nennt, was die Zeile ändert oder schärft. Wo eine
ältere Zeile dieses Dokuments dem widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| M7-9 | `--locked` für `build`, `run`, `test` und `check` (07 P5) | W1 C3 |
| M7-8 | `lyric update` hebt auf den neuesten Tag der Linie und schreibt Manifest und Lock (07 P4) | W1 C2 |
| M7-12 | Feldflags der Profile: `--opt <0-3>`, `--[no-]lto`, `--[no-]debug-info`, `--[no-]deny-warnings`, `--[no-]overflow-checks`, `--[no-]fast-math`. `overflowChecks = false` gilt für das ganze Programm samt std; Division, Rest und Shifts bleiben geprüft | W2 P3 |
| M7-12 | Git-Fehler: „Revision fehlt“ und „kein Paket an der Wurzel“ sind Exit 1; „Repository nicht erreichbar“, „git fehlt“ und „offline nicht im Cache“ sind Exit 2 | W1 C5 |
| M7-12 | `build.lyr` (BS1–BS6) kommt nach M8b: ein Build-Skript braucht `std.fs` und `std.process` | W3 |
| M7-3, M7-11 | Noten der Diagnostik: der verborgene Kandidat, der gepasst hätte; der Local, der einen Prelude-Namen verdeckt (07) | W6 |
| M4-5 | Lint (warn, Gruppe `correctness`): eine Konformanz, deren Typ und Interface beide aus anderen Paketen stammen | W7 |
| M5-8 | Das Konformanz-Gate liest die Spec an dem Commit, den `spec.pin` nennt (13) | W9 |
| D4 | Ein CI-Job misst Messpunkt 3 berichtend, mit einer weiten Sperre (3× Go); 1,5× bleibt die Handprüfung je Meilenstein | — |

## Review 2026-10-07 — die offenen Punkte nach M8a

Entscheidungen des Maintainers aus der gemeinsamen Durchsicht der offenen Punkte, die der Lauf
R0–S16 gesammelt hat. Die Kennung ist der Slice, der den Punkt fand; „Betrifft“ nennt, was die
Zeile ändert oder schärft; die Uhr steht in der Zeile. Wo eine ältere Zeile dieses Dokuments dem
widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| CI | **macOS läuft nicht in PR-, `develop`-, `main`- und Handläufen (Nachtrag 2026-12-28, Maintainer: „so umbauen“)**, nur mit der Eingabe `macos` von Hand, nachts (`nightly.yml`, nur bei neuem Commit; roter Lauf = ein Issue, ein offenes wird ergänzt) und im Release. Dev-Kanal: Windows und Linux sofort, das Mac-Archiv folgt nach grünem Nachtlauf (`mac-follow.yml`, neu signierter Index, Probeinstallation davor); Release ebenso, ein roter Mac-Lauf heißt kein Mac-Archiv und einen Satz in den Release-Notes. Der Index behält je Ziel die neueste Version mit Archiv; die Toolchain nimmt auf einem Mac die neueste Version, die eins hat, und sagt, dass eine neuere es noch nicht hat. Der folgende Satz gilt für die übrigen Plattformen | — |
| CI | **Die Plattform-Jobs laufen auf `main` und in einem von Hand gestarteten Lauf**, nicht je PR: die C-Toolchain samt Laufzeittests und die NativeAOT-Binaries auf ARM-Linux, Windows und macOS. Ein PR prüft auf Linux x86-64 — C-Toolchain mit Sanitizern, ein AOT-Binary, das Gate —, Build und Tests auch unter Windows. Vor einem Tag läuft der volle Satz ohnehin auf `main`. Grund: rund fünf Runner zugleich, 13 Jobs je Lauf, Abbruch nach 15 Minuten ohne Runner — etwa ein PR pro Stunde und rote `main`-Läufe ohne roten Test. Ein Plattformfehler fällt so erst nach dem Merge auf. Verworfen: auf `main` nur Gate und Build — der Merge-Commit ist ein neuer Stand, und `main` ist die Stelle der Plattform-Jobs | — |
| CI | **Die Benchmarks laufen auf `main` und von Hand**, nicht je PR; 1,5× Go bleibt die Handmessung je Meilenstein. `strings` hat seit M8a S13 (f-Strings in einen Builder) keinen eigenen Zaun mehr: 3× Go für alle (auf dem Runner 1,80×) | D4 |

## Review 2026-10-09 — die offenen Punkte aus M8c

Entscheidung des Maintainers („alle Empfehlungen“) zu einem offenen Punkt, den M8b S14 fand.

| # | Entscheidung | Betrifft |
|---|---|---|
| CI | **Das Konformanz-Gate läuft je Profil als eigener Job** (`debug`, `release` als Matrix): 1166 Fälle in beiden Profilen brauchten im PR-Lauf 27 Minuten, im Dispatch-Lauf über 40 (die Grenze wurde in M8b S14 auf 60 angehoben); geteilt halbiert sich die Wandzeit. Die Checks heißen dann je Profil. Eine Einstellung, die einen Check beim Namen verlangt, gibt es nicht — `main` hat keine Branch-Regel (geprüft 2026-10-09); nachgezogen werden nur die eigenen Skripte, die das Ergebnis des Gates lesen (Präfix statt Namen). Verworfen: ein Job mit höherer Grenze — die Wandzeit bleibt, und jeder neue Fall verlängert sie. Gebaut in M8c S19, vor S15–S18 ausgeliefert | M5-8 |

## Review 2026-10-19 — vor dem Plan für M12a

Entscheidungen des Maintainers zu Lücken und Widersprüchen, die der Plan für M12a fand (13, Nachtrag 2026-10-19). Wo
eine ältere Zeile dieses Dokuments dem widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| W7 | **`module-shadowing` ist `allow`** — 07 K4 („ein Lint, standardmäßig aus“) ist die genauere Zeile; die Lint-Liste von W7 nannte ihn ohne Markierung | W7, 07 K4 |
| W7 | **Namen für die entschiedenen Warnungen ohne Namen**: `shadowed-it` (08 F4), `irrefutable-pattern` (08 Y6), `void-binding` (03 M6-5), `exit-code-range` (C5), `useless-allow` (09 A10), `foreign-conformance` (03 M4-5), `missing-module-docs` (08, `allow`); die Hülle um einen Handle ohne eigenen Namen (10 S3) gehört zu `closeable-never-closed` | W7 |
| C2 | **`lyric new` und `lyric init`** in Cargos Form: `new <name>` legt das Verzeichnis an, `init` nutzt das aktuelle (nicht, wo schon ein `lyric.toml` liegt); `lyric.toml`, `src/main.lyr` oder mit `--lib` `src/lib.lyr`, `.gitignore`; kein `build.lyr` (BS1). **git** über das Flag `--git`/`--no-git`; ohne Flag entscheidet die Umgebungsvariable `LYRIC_GIT_ON_NEW` (C4: Kommandozeile vor `LYRIC_*`), ohne beides kein git | C2, C4, BS1 |
| M12 | **M12 geschnitten**: M12a die Diagnostik (W6, W7, die Verben), M12b die Sprach-Uhren der Reviews (03, 04) | 13 |

## Review 2026-10-28 — C-Bibliotheken einbinden (M14b)

Entscheidungen des Maintainers („alle Empfehlungen“, Schnitt wie empfohlen) aus einer Analyse am Stand nach M14
S7 (#596). Das Ziel des Maintainers: **eine C-Bibliothek einzubinden soll für den Entwickler so angenehm wie
möglich sein.** Gemessen am Beispiel raylib war es das nicht: `[native]` kannte `sources`, `include` und `libs`,
und `libs` wurde nur `-l<name>` — kein Suchpfad, kein Dateipfad, also kein vorgebautes Archiv aus dem Paket,
unter Windows praktisch keine Bibliothek außer denen, die zig mitbringt; Frameworks waren nicht ausdrückbar;
Defines gab es nur über `build.cFlags`, und die galten nur den `compileC`-Quellen desselben Skripts; die nativen
Quellen sahen weder `lyric.h` noch die Header einer Abhängigkeit; ein statisches `--lib` nannte dem C-Nutzer nicht,
was er dazulinken muss; der Link-Record hielt Pfade und Zeitstempel, nicht Inhalte. Und das Teuerste —
Bindungen — schrieb man von Hand (X9: Tür). Wo eine ältere Zeile dieses Dokuments dem widerspricht — X1 („Linken
über `[native] libs`“), X9, BS2 —, gilt die Zeile hier.

**Gemessen mit zig 0.16** (Linux-Wirt, cross): ein vorgebautes Archiv linkt auf allen fünf Tier-1-Tripeln über
den Pfad wie über `-L`/`-l`; unter Windows findet `-lt` auch `t.lib`, und `opengl32`/`gdi32`/`winmm` linken
cross (zig bringt die mingw-Importbibliotheken mit); `-framework Foundation` nach macOS scheitert (kein SDK),
ebenso `-lGL` nach `aarch64-linux-gnu` (kein Sysroot). `zig cc -Xclang -ast-dump=json -fsyntax-only` schreibt
den vollständigen clang-AST eines Headers je Ziel — und endet danach mit Exit 1 („FileNotFound“, eine Eigenheit
des Treibers), was ein Werkzeug darüber behandeln muss.

Die Form, auf die es hinausläuft — raylib aus dem Quelltext, ohne Wrapper-Repository und ohne eine
handgeschriebene Bindung:

```toml
[native.vendor]
raylib = { git = "https://github.com/raysan5/raylib", tag = "5.5" }

[native]
sources  = ["@raylib/src/r*.c", "@raylib/src/utils.c"]
include  = ["@raylib/src", "@raylib/src/external/glfw/include"]
defines  = ["PLATFORM_DESKTOP", "GRAPHICS_API_OPENGL_33"]
bindings = [{ header = "@raylib/src/raylib.h", module = "rl" }]

[native.windows] sources = ["@raylib/src/rglfw.c"]  libs = ["opengl32", "gdi32", "winmm"]
[native.linux]   sources = ["@raylib/src/rglfw.c"]  libs = ["GL", "X11", "m", "dl", "pthread"]
[native.macos]   frameworks = ["Cocoa", "IOKit", "CoreVideo", "OpenGL"]
# macOS: rglfw.c ist dort Objective-C (N7) — bis dahin ein Archiv je Tripel (E1)
```

| # | Entscheidung | Vorbild / Verworfenes | Betrifft |
|---|---|---|---|
| E1 | **`archives = ["native/lib/libraylib.a"]`**: vorgebaute statische Archive, Dateien des Paketinhalts (P8) oder eines Quellbaums (N1), **über ihren Pfad** gelinkt — nach den Objekten des Programms, vor den Bibliotheken nach Namen | build.zig `addObjectFile`, CMake `IMPORTED_LOCATION`; verworfen: Cargos `rustc-link-search` + `link-lib` (die Suchreihenfolge entscheidet, eine `.so` schlägt die `.a`, eine Systembibliothek gleichen Namens gewinnt still), Pfade in `libs` (ein Schlüssel, zwei Bedeutungen) | P1, X1, 07 B5 |
| E2 | **`[native.<tripel>]`** neben `[native.<os>]` (nur Tier-1- und Tier-2-Tripel, T4), dieselben Schlüssel; geschichtet `[native]` → OS → Tripel. Ein Archiv ist je Tripel ein anderes | Cargo `[target.<triple>]`; verworfen: ein Platzhalter `{target}` in Pfaden (Templating als zweiter Mechanismus), Universal-Archive | P4 |
| E3 | ~~**Nur statisch**~~ — **ersetzt durch E3′a–f** (Nachtrag unten). Was bleibt: ein Archiv oder eine Importbibliothek mit **GNU-ABI** (mingw) ist unter Windows zugesagt, eines von MSVC nicht — die C-Laufzeiten passen nicht | — | 07 B5 |
| E4 | **`frameworks = ["Cocoa"]`** nur unter macOS (`[native.macos]`, macOS-Tripel; anderswo abgelehnt), gelinkt als `-framework X`; dazu `build.linkFramework`. Ein Framework kommt aus dem SDK des Wirts: cross ohne SDK lehnt der Bau ab, mit dem Hinweis, auf einem macOS-Wirt zu bauen | Cargo `link-lib=framework=`, build.zig `linkFramework`; verworfen: `libs = ["framework=Cocoa"]` (Syntax im String) | X1 |
| E5 | **Kein Sysroot/SDK-Mechanismus in 5.0**: was cross geht, sagt die Spec — Windows-Systembibliotheken ja, Linux-Systembibliotheken außer libc und macOS-Frameworks nur auf dem Wirt. Tür: `--sysroot` je Tripel; **Uhr: M15** (Distribution, `lyric toolchain`) | Zig (bringt nur libc), Go (cgo cross braucht `CC` mit Sysroot) | T3, T4 |
| E6 | **`defines = ["RAYLIB_STATIC", "LEVEL=2"]`** für die C-Quellen des Pakets; **keine freien `cFlags` im Manifest** — `-march=native` oder ein absolutes `-I` brechen P6 und die Cross-Builds; freie Flags hat nur das Build-Skript (N4) | CMake `target_compile_definitions`; verworfen: cgo `#cgo CFLAGS` | P1, P6 |
| E7 | **Keine freien Linker-Flags** in 5.0 (raylib braucht keine; `-mwindows` ist eine Wahl, keine Pflicht; *seit 2026-12-24 gibt es dafür `console = false` in `[[bin]]`, SC2, Nachtrag „Bauschalter“ unten*). Tür: `build.linkArg`; **Uhr: Abschluss von M14b** — *entschieden 2026-10-29 (M14b L8)*: **nicht in 5.0**, kein `build.linkArg`. Gemessen: `examples/raylib` baut für Linux, Windows und macOS mit `libs`, `frameworks` und den Flags seiner `cLibrary` allein; was pkg-config an Flags gibt, die keine Bibliothek sind, geht schon an den Link. Ein späterer Bedarf ist eine neue Idee mit eigenem Issue | Cargo `rustc-link-arg` | BS2 |
| E8 | aufgegangen in N4: die Flags gehören einer C-Bibliothek des Skripts, nicht dem Skript | — | BS2 |
| E9 | **Native Quellen sehen `<lyric.h>`**: das Include-Verzeichnis der Laufzeit kommt zu jeder nativen Einheit; zugesagt ist nur `lyric.h`, `lyr/…` bleibt intern | verworfen: ein Verzeichnis nur für `lyric.h` (ändert das Archivlayout T1) | H1 |
| E10 | siehe N8 | — | — |
| E11 | **`--lib`**: vorgebaute Archive der nativen Teile kommen **mit in `lib<name>.a`** — ein C-Programm linkt eine Datei; die übrige Zeile (Bibliotheken nach Namen, Frameworks, die der Laufzeit) nennt der Bau als Note und das Artefakt-Ereignis von `--json` als `linkArgs` — sie hängt vom Ziel ab, darum nicht `lyric metadata`. Eine geteilte Bibliothek linkt alles selbst | Cargo `staticlib` (bündelt), Rust `--print native-static-libs`; verworfen: `<name>.pc` (unter Windows fremd, Präfix-Pfade, ein drittes Artefakt) | X8 |
| E12 | **Linkreihenfolge** nach Abhängigkeit (die Abhängigen vor ihren Abhängigkeiten); Archive und Quellbäume **nach Inhalt** im Link-Record, nicht nach Zeitstempel. P6: ein vorgebautes Archiv kommt, wie es ist — wie zigs `libunwind` | — | P6 |
| E13 | **Keine neue Vertrauensregel**: Archive und Quellbäume führen beim Bau nichts aus, der Lock-Hash hält ihre Bytes; `[trust]` bleibt die Regel der Skripte (BS5). Ein Archiv ist undurchsichtig — die Spec sagt es | Cargo, Go | BS5 |
| E14 | siehe N2 | — | X9 |
| N1 | **`[native.vendor]`**: Quellbäume ohne Lyric-Paket — `name = { git = "…", tag \| branch \| rev = "…" }` oder `name = { url = "https://…", hash = "sha256:<hex>" }` (der Hash der geladenen Datei; `.tar.gz`, ~~`.tar.xz`~~ (nicht in 5.0, 13 L3-5), `.zip`; ein einzelnes oberstes Verzeichnis fällt weg); die Pfade des nativen Teils nennen sie `@name/…`. Git über den Cache und das Lock der Abhängigkeiten (07 P5, P9), mit Commit und Inhalts-Hash; `--offline`, `--locked`, `lyric update` gelten. **Lazy**: geholt wird nur, was eine Tabelle nennt, die für das Ziel gilt. Ohne `hash` lehnt der Bau ab und nennt ihn | Zig `build.zig.zon` (`.url` + `.hash`, lazy); verworfen: Git-Submodule (der Git-Bezug holt sie nicht, kein Hash), „jede C-Bibliothek braucht ein Wrapper-Repository“ als einziger Weg | 07 P5, P9 |
| N2 | **Bindungen aus dem Header** (X9 wieder geöffnet und entschieden): `bindings = [{ header = "…", module = "rl" }]` erzeugt je Ziel das Modul `<paket>.rl` aus dem clang-AST, den zig cc schreibt — **kein libclang** (der Grund für die Tür fällt). Abgebildet nach der Typtabelle (X2): Funktionen (`extern "C"`, Variadik), Structs (`@Layout(C)`), Enums (ihre Konstanten), Typedefs, Funktionszeiger, `#define` mit einer Ganzzahl oder einem String; C-Namen bleiben, wie sie sind. Was nicht abbildbar ist (Unions, Bitfelder, Funktionsmakros, `static inline`, Variablen), fällt weg und wird im Modul aufgelistet. Dazu **`lyric bindgen <header>`**: dasselbe Modul auf die Standardausgabe, zum Einchecken | Rust `bindgen` (libclang), Zig `@cImport` (in der Sprache — verworfen, X9) | X9, BS6 |
| N3 | **`pkgConfig = ["sdl2"]`**: `pkg-config --cflags --libs` auf dem Wirt — `-I`/`-D` an die C-Quellen des Pakets, der Rest an den Link; cross lehnt der Bau ab. P6: eine Systembibliothek gehört der Maschine | cgo `#cgo pkg-config:`, SwiftPM `pkgConfig`, Rusts `pkg-config` | P6 |
| N4 | **`std.build` neu**: `target()` liefert einen **Typ** (`triple`, `os`, `arch`, `isHost`) statt eines Strings; `vendorDir(name)`; **`cLibrary(name)`** als Builder (`sources`, `include`, `define`, `flags`, `compile`) **ersetzt `compileC` und `cFlags`** — eine Bibliothek trägt ihre Flags, sieht die `include` des Pakets und `lyric.h`; `linkLib`, `linkArchive`, `linkFramework`, `pkgConfig` als Gegenstücke des Manifests; `cEnv()` gibt `CC`, `AR` und `CFLAGS` für zig cc mit dem Ziel, für CMake- und Autotools-Bäume über `std.process` | Rusts `cc` und `cmake`; verworfen: lose Direktiven je Skript (heute) | BS2 |
| N5 | **`lyric add <name> --vendor --git … \| --url …`** schreibt den Eintrag in `[native.vendor]`, bei `--url` mit dem Hash der geladenen Datei | `zig fetch --save` | C2 |
| N6 | **Linkerfehler als Diagnosen** (Bereich `LNK`, G2): ein undefiniertes Symbol zeigt auf die `extern`-Deklaration, die es nennt, mit dem Hinweis auf `libs`/`archives`/`frameworks`/`pkgConfig`; eine Bibliothek, die der Linker nicht findet, auf die Zeile, die sie nennt; ein doppeltes Symbol nennt die Pakete; ein fehlender Header bekommt eine Note mit den durchsuchten Verzeichnissen. `lyric build -v` zeigt die Befehle für zig cc | rustc (Linkerausgabe roh) verworfen | G2, G4 |
| N7 | **Objective-C-Quellen** (`.m`, raylib übersetzt `rglfw.c` unter macOS so): ungeprüft mit zig cc; **Uhr: M15** — bis dahin baut raylib unter macOS aus einem vorgebauten Archiv (E1) | — | — |
| N8 | **Header und Bindungen einer Abhängigkeit**: die `include` eines Pakets und seine Bindungsmodule sehen die Pakete, die es direkt nennen — transitiv nicht (07 P6) | CMake `PUBLIC`, Cargo `DEP_<links>_INCLUDE` | 07 P6 |

**Verworfen für 5.0**: ein C-Paketindex (vcpkg, Conan) und ein eingebauter CMake-Lauf — beides ist mit N1 und
`cEnv()` (N4) erreichbar, ohne dass die Toolchain ein Bausystem für C wird. Plan: 13, M14b.

### Nachtrag 2026-10-28 — E3′, die dynamische Bibliothek eines Pakets

E3 („nur statisch“) war ohne den häufigsten Fall entschieden. lyriclang/lyric#585 (lyrgui, SDL3 unter Windows)
zeigte ihn: ein SDK bringt `SDL3.dll` und die Importbibliothek `libSDL3.dll.a`, viele Bibliotheken gibt es nur
als `.so` oder `.dylib`, und ein Archiv selbst zu bauen ist das Gegenteil von angenehm. #585 fand dabei zwei
Eigenheiten von zig, die bleiben: **zig schreibt jedes `-L`, das ihm eine geteilte Bibliothek lieferte, als
`RUNPATH` in ein ELF- oder Mach-O-Binary** (die Verzeichnisse des Bauenden, in jedem Binary), und **zigs
Windows-Link sucht `X.dll`, `X.lib`, `libX.a`, nicht MinGWs `libX.dll.a`**. Der Maintainer hat nach Empfehlung
entschieden; #585 und lyric-spec#365 gehen in M14b auf (L2a), ihr Code `LYR-BLD0004` wird `LYR-BLD0006` (0004
und 0005 hält schon L1).

| # | Entscheidung | Vorbild / Verworfenes | Betrifft |
|---|---|---|---|
| E3′a | **`dylibs`** im nativen Teil, nur in Tabellen je OS oder Tripel (eine geteilte Bibliothek ist je Ziel eine andere): unter Linux und macOS Pfade (`"native/linux/libfoo.so"`), unter Windows `{ dll = "…/SDL3.dll", lib = "…/libSDL3.dll.a" }` — zigs lld linkt nicht gegen eine DLL, nur gegen ihre Importbibliothek (GNU-ABI, E3). Dateien des Paketinhalts oder eines Quellbaums (N1), **über ihren Pfad** gelinkt wie ein Archiv (E1), also auch cross. Eine Mach-O-Bibliothek, deren Name (`LC_ID_DYLIB`) nicht mit `@rpath/` beginnt, lehnt der Bau ab (`LYR-BLD0006`) und sagt, wie man sie umbenennt — sie würde neben dem Binary nicht gefunden; ebenso eine ELF-Bibliothek ohne `soname` (in L2b gemessen: zig trägt sie dann mit dem Pfad ein, über den sie gelinkt wurde, als `NEEDED /…/libfoo.so`) | build.zig `addObjectFile`, CMake `IMPORTED_LOCATION` + `IMPORTED_IMPLIB`; verworfen: „nur statisch“ (E3), ein String mit gesuchter Importbibliothek (Magie über Dateinamen) | 07 B5 |
| E3′b | **Neben das Binary, automatisch**: was `dylibs` des Graphen nennen, kopiert der Bau nach jedem Link unter seinem Namen neben jedes Binary des Programms (`build`, `run`, `test`, `bench`; kein Build-Skript), nur wo die Bytes sich unterscheiden. ELF bekommt den Laufpfad `$ORIGIN`, Mach-O `@executable_path`; Windows sucht selbst zuerst dort. **Kein durchsuchtes Verzeichnis kommt ins Binary** (der zig-Befund oben) — der Bau übergibt eine gefundene Bibliothek über ihren Pfad. Zwei Dateien gleichen Namens lehnt er ab (`LYR-BLD0006`) | Cargo kann es nicht (ein Skript kopiert, `target/` je nach Profil); .NET kopiert native Assets neben die Anwendung | P6 |
| E3′c | **SDKs außerhalb des Pakets über das Skript**: `build.linkSearch(dir)` (vor den Verzeichnissen des Linkers, unter Windows auch `libX.dll.a`/`X.dll.a`) und `build.besideBinary(paths…)` (eine DLL, aber auch Daten) — aus #585. Im Manifest gibt es keine Suchpfade: ein absoluter Pfad bricht P6 und jede andere Maschine | Cargo `rustc-link-search`, aber nur im Skript | BS2 |
| E3′d | **`build.rerunIfEnvChanged(names…)`** — ein Skript, das den Ort eines SDK aus der Umgebung liest (`SDL3_DIR`), läuft wieder, wo der Wert sich ändert; der Zustand hält den Wert als SHA-256, kein Geheimnis landet in `out/` | Cargo `rerun-if-env-changed` | BS4 |
| E3′e | **`--lib`**: die `dylibs` kommen neben `lib<name>.a`/`.so`/`.dll` und stehen in der Link-Zeile (E11, `linkArgs`) | — | X8 |
| E3′f | **Reproduzierbarkeit und Vertrauen**: eine `dylib` des Pakets hält der Lock-Hash wie ein Archiv; was ein Skript über `linkSearch` findet, gehört der Maschine wie `pkgConfig` (N3). Keine neue Vertrauensregel (E13) | — | P6, BS5 |


## Review 2026-11-10 — die offenen Punkte aus M17 S5 und S6

Entscheidungen des Maintainers („alle nach Empfehlung“) zu dem, was die Lesung der Spec gegen
die Bereiche in M17 S5 und S6 fand. Die Kennung ist die der Liste im Plan (13, Nachtrag
2026-11-10); „Betrifft“ nennt die Zeile, die sich ändert; die Uhr steht in der Zeile. Wo eine
ältere Zeile dieses Dokuments widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| A10 | **`config.toml` nennt nur das Default-Toolchain** (C4 setzte es in die Präzedenzleiter): benutzerweite Einstellungen sind eine Tür nach 5.0 | C4, T7 |
| A11 | **`[lints]` nimmt nur Arrays**, keinen Gruppenschlüssel (`warnings = "deny"`, L2/L3; das Beispiel in W2 hat schon Arrays); `@Allow`/`@Warn`/`@Deny` stehen an Deklarationen und am Modulkopf `module;` (07 D6) und dürfen dort gestapelt werden. Gruppenschlüssel sind eine Tür nach 5.0; `--deny-warnings` gibt es | L1–L3 |
| A12 | **Optionen je Verb, und `test` endet mit 0 oder 1** — die Spec folgt dem Gebauten (Spec 14): jede Option, `-C` und `--json` eingeschlossen, steht in der Tabelle der Verben, die sie nehmen (Spec 14 §5); `lyric test` sagt, ob alle Tests grün sind, nicht wie ein einzelner endete. C3 und C5 sind in diesen Teilen überholt | C3, C5 |
| B9 | **`lyric doctor` und `lyric demangle` gibt es in 5.0 nicht** (T1, E9): `lyric env` sagt, was `doctor` sagen sollte; die Namen im C sind lesbar. Tür nach 5.0 | T1, E9 |
| B10 | **`lyric lsp --version`** wird gebaut (T6): die Clients prüfen es. Was `--version` außerdem nennt (`std`) und die Regel zur Deprecation (C10) sind eine Tür nach 5.0. Uhr: M17 S12e | C10, T6 |
| B11 | **`--json` meldet keinen Fortschritt** (C6): Diagnosen, Artefakte, Testergebnisse. Tür nach 5.0 | C6 |
| B12 | **`lyric doc` dokumentiert das Paket, nicht seine Abhängigkeiten** (E7). Tür nach 5.0 | E7 |
| B13 | **`LyrConfig.log`, `lyr_gc_collect()` und `lyr_gc_stats()` stehen nicht im öffentlichen Header** (H1, H5; der Plan nannte die Statistik schon eine Tür). Tür nach 5.0 | H1, H5 |

## Review 2026-11-24 — Lints, die zu gut optimierbarem Code führen

Aus der Messung der C-Emission an `lyric-script` (01, Review 2026-11-24). Ein Teil der Bauzeit liegt
beim Quelltext selbst: `runTask` hat ~2.290 Zeilen und `specExpr` ~3.770. Der Maintainer will, dass die
Werkzeuge gezielt zu Code lenken, den der Compiler gut optimiert, mit einfachen Fixes. Entschieden nach
Empfehlung (2026-11-24); die Gruppe `perf` besteht seit W7 L3, ihre drei Lints sind gebaut (SEM0220–0222).

| # | Entscheidung | Betrifft |
|---|---|---|
| L6 | **`large-function`** in `perf`, Stufe `warn`: eine Funktion über einer Schwelle, gezählt in IR-Anweisungen nach der Senkung, nicht in Quellzeilen. Die Meldung nennt die größten Arme und Blöcke. Ein Fix „Arm in eine Funktion auslagern“ dort, wo es ohne Leser geht: ein Arm, der Lokale nur liest und weder `return` noch `break`/`continue` nach außen hat (`Safe`); einer, der Lokale ändert, mit `NeedsReview`; sonst keiner. Kommt mit C14 (01), weil Lint und automatische Teilung dieselbe Schwelle und dieselbe Analyse lesen. **Tür nach 5.0** | L3, G7 |
| L7 | **Ein Katalog weiterer `perf`-Lints** wird in einer eigenen Runde entschieden, je mit rotem und grünem Fall (L4) und, wo möglich, einem Fix. Kandidaten für die Runde: eine Enum-Variante, die alle anderen groß macht; eine `if`-Kette über denselben Enum (→ `match`, auch als Refaktorierung); Allokation eines Literals in einer Schleife; `push` in einer Schleife mit bekannter Grenze ohne Kapazität; ein `clone` in einer Schleife; eine Closure, die in einer heißen Schleife Lokale fängt. **Uhr: die erste Runde nach 5.0.0** | L3 |

## Review 2026-11-24 — Komfort im Editor: Fixes, Refaktorierungen, Doku im Hover

Heute sind die Code Actions des Servers die Fixes, die eine Diagnose trägt (G7; 17 Stellen im Frontend), und
`@Allow`; dazu Rename (E2). Refaktorierungen waren weder entschieden noch verworfen. Der Maintainer fragte nach
dem Komfort, den C# in Rider oder Visual Studio gibt. Entschieden nach Empfehlung (2026-11-24); die Uhren stehen
in 13, Nachtrag 2026-11-24.

| # | Entscheidung | Betrifft |
|---|---|---|
| IDE1 | **Fixes an Fehlern, die es gibt, vor 5.0**: ein `match` ohne alle Fälle (`SEM0050`) bekommt die fehlenden Arme, je mit dem Rumpf `panic("not written yet")` (`NeedsReview`; ein `todo` gibt es nicht); ein Typ, dem ein Member eines Interfaces fehlt, bekommt dessen Stubs mit der Signatur des Interfaces (`NeedsReview`). Über `lyric fix` und den Editor zugleich (G7) | G7, E2 |
| IDE2 | **Quellaktionen „Imports aufräumen“ und „alles Ungenutzte der Datei entfernen“** über die Fixes der `unused`-Lints, vor 5.0. Aufräumen heißt: Ungenutztes weg, die Reihenfolge, die der Formatter schreibt | E2, L5 |
| IDE3 | **Umwandlungen** auf Wunsch, ohne Diagnose: eine `if`-Kette über denselben Wert → `match`; `if`/`else` umkehren; eine Zuweisung in beiden Zweigen → `if`-Ausdruck; Zählschleife → `for (x in …)`; `loop` mit `break` am Anfang → `while`; Verkettung → f-String. **Uhr: die erste Runde nach 5.0.0** | E2 |
| IDE4 | **Strukturelle Refaktorierungen**: Variable, Konstante, Funktion extrahieren; Variable inlinen; Parameter einführen; Signatur ändern zuletzt. Sie lesen dieselbe Analyse wie der Fix von L6 und die Teilung von C14 (01) und kommen mit ihnen. **Tür nach 5.0** | E2, L6 |
| IDE5 | **Navigation**: Implementierungen, Aufrufhierarchie, Typhierarchie. **Uhr: die erste Runde nach 5.0.0** | E2 |
| IDE6 | **Erzeugen**: ein Doku-Gerüst (`///` mit `# Errors` aus `throws`, `# Panics` aus den Paniken des Rumpfs) mit IDE3. **„Konstruktor erzeugen“ ist verworfen**: Lyric hat keine Konstruktoren, ein Struct-Literal ersetzt sie, und ein erzeugtes `static fn new` legte ein Muster nahe, das die Sprache nicht braucht | E2 |
| IDE7 | **Abschnitte der Doku im Hover**: `# Errors`, `# Panics`, `# Examples` sind Abschnitte (wie bei rustdoc) und bleiben so geschrieben; `lyric doc` setzt sie als Abschnitte. Der Hover rückt jede Überschrift eines Doc-Blocks um drei Ebenen ein (`#` → `####`, höchstens `######`), damit sie im Hover nicht größer steht als die Signatur. Code-Blöcke bleiben unberührt | E2, W8 |

## Review 2026-11-24 — zwei Befunde aus einem Paket des Maintainers

Gefunden in `stanza_wip` (eine Engine in Lyric) beim Wechsel auf einen neuen Dev-Build. Entschieden am
2026-11-24: P13 auf Frage des Maintainers, L8 als Fehler, der W7 L2 und Spec 16 §5 Regel 8 widerspricht.

| # | Entscheidung | Betrifft |
|---|---|---|
| P13 | **Der Toolchain-Pin nimmt einen Dev-Build als Minimum**: `toolchain = "5.0.0-dev.20261119"` verlangt mindestens den Dev-Build dieses Tages. Jeder Dev-Build derselben Version vom selben Tag an genügt, ebenso jede Release ab dieser Version. Ein älterer Dev-Build ist `LYR-PKG0009`, wie eine ältere Version. Der Commit-Hash hinter `+` zählt nicht, denn er ist nicht geordnet. Vorher zählte ein Dev-Build als die Version, deren Dev-Build er ist: `"5.0"` nahm jeden alten Dev-Build, ohne die Fixes, die ein Paket braucht. **Vor M18**, als Slice nach L8 | P12 |
| L8 | **`warnings` wirkt auf das, was warnt**: Die Stufe eines Lints entsteht zuerst ohne `warnings`, aus Attribut, Kommandozeile, Manifest und der eigenen Stufe. Ist sie dann `warn`, entscheidet der engste `warnings`-Selektor. `-D warnings` (`--deny-warnings`, `denyWarnings`) macht so jede Warnung zum Fehler, und was `allow` ist, bleibt still. `-A warnings` schaltet alle Warnungen ab, `-W warnings` ändert nichts. Vorher stand `warnings` für jeden Lint, auch die auf `allow`: `--deny-warnings` meldete an `stanza_wip` 53.534 Fehler, ohne den Schalter keinen. Wie Rusts `-D warnings`. **Sofort**, mit Spec 16 §5 | L1, L2 |

## Review 2026-12-20 — Lyric 5.2: inkrementelles Frontend, Editor, CLI, Schalter

Nach 5.1.1 hat der Maintainer den Umfang von 5.2 entschieden: Editor, Tempo des Compilers, CLI. Der
Build-Cache und das erzeugte C stehen in 01, die Formatter-Regel in 08. Gemessen (lyric#723): In einem
Paket mit 65.000 Zeilen dauert es nach einer Änderung in einem Blattmodul 10,4 s bis zu den Diagnosen,
im obersten Modul 9,0 s. Die Uhr jeder Zeile ist 5.2; verfolgt wird in den Issues des Milestones „5.2“.

### Frontend

| # | Entscheidung | Begründung | Verworfen oder offen | Betrifft |
|---|---|---|---|---|
| W10 | **Phasenzeiten sind sichtbar**: `--timings` an `check`, `build` und `test` nennt die Zeit je Phase und je Modul; der Server schreibt sie in sein Log (lyric#723 Schritt 1) | Grundlage jeder Arbeit am Tempo: ohne die Verteilung auf Prüfen, `comptime`, Senken und C-Ausgabe ist jede Zielzahl geraten | — | E1 |
| W11 | **Das Frontend wird inkrementell über getrennte Tabellen je Modul.** Was die Prüfung eines Moduls ergibt, liegt in einem Behälter des Moduls. Was dem Programm gehört (`extend`-Blöcke, Konformanzen, Instanzen), liegt in einer Registratur, die je Eintrag das Herkunftsmodul trägt und sich nach Modul entfernen lässt. Jedes Modul hat einen **Schnittstellen-Abdruck**: einen Hash über alles, was ein Importeur sehen kann. Für den Bau gibt es einen zweiten Abdruck, der auch generische und `inline`-Rümpfe enthält, weil deren Code beim Aufrufer entsteht | E1 hat modulgranulare Wiederverwendung entschieden; gebaut ist sie für die Standardbibliothek und für die Importe einer Anfrage, nicht für das geänderte Modul und seine Importeure. Getrennte Tabellen bringen den größten Teil des Gewinns mit einem Bruchteil des Umbaus | Verworfen: ein Abfragemodell wie Salsa (rust-analyzer) oder Roslyn. Es gewinnt auch innerhalb großer Dateien, verlangt aber einen neuen Checker; E1 hat es schon verworfen | E1 |
| W12 | **Nach einer Änderung wird neu geprüft: das Modul selbst; seine Importeure nur, wenn sich sein Abdruck ändert; alles, wenn sich die Menge der `extend`- oder Konformanz-Blöcke ändert.** Das gilt im Editor und im Bau (lyric#723 Schritt 3). Im Editor kommen die Diagnosen des geänderten Moduls zuerst, die der Abhängigen danach | Blöcke und Konformanzen wirken ohne Import (04 Regel 10), und `T[n]` erzeugt Blöcke in `std.core`: Sie sind die eine Stelle, an der ein Modul in ein anderes hineinwirkt. Die grobe Regel ist sicher | Nicht in 5.2: ein Abdruck je Block mit einer Liste, welches Modul welchen Block gefragt hat. Das wäre feiner für den, der oft an `extend`-Blöcken arbeitet, und ist ein möglicher zweiter Schritt | E1, 04 |
| W13 | **Gleichheit ist ein Dauertest**: Für eine Folge von Änderungen an einem Korpus gleicht das inkrementelle Ergebnis dem einer frischen Prüfung, geprüft in der CI | Ein inkrementeller Checker, der selten eine alte Antwort gibt, ist schlimmer als ein langsamer, und ohne den Test bemerkt es niemand | — | E1 |

### Editor

| # | Entscheidung | Begründung | Verworfen oder offen | Betrifft |
|---|---|---|---|---|
| W14 | **„Funktion extrahieren“ kommt in 5.2** (lyric#792 Schritt 3), auf der Analyse, die „Variable extrahieren“ seit 5.1 nutzt | IDE4 nannte die strukturellen Refaktorierungen eine Tür nach 5.0; „Variable extrahieren“ und „Variable inlinen“ sind seit 5.1 gebaut (lyric#792 Schritte 1 und 2) | „Parameter einführen“ und „Signatur ändern“ bleiben bei IDE4 | IDE4 |
| W15 | **Rename erfasst die Methode eines Interfaces samt ihren Implementierungen**, im eigenen Paket. Ein Treffer in einem fremden Paket bricht das Umbenennen mit einer Meldung ab | Ohne die Implementierungen hinterlässt Rename ein Paket, das nicht mehr prüft | Verworfen: in Abhängigkeiten umbenennen. Deren Quelle gehört dem Paket nicht | E2 |
| W16 | **Quickfixes zu Reparaturen, die der Compiler bisher nur in Worten nennt** (lyric#791); dazu die Fehler in Rename und in den Quickfixes (lyric#787, lyric#786) | G7: eine Reparatur, die der Compiler kennt, soll er auch ausführen können | — | G7, IDE1 |
| W17 | **Debuggen unter Windows hängt nicht mehr an einer festen Python-Version** (lyric#838) | E4 nannte lldb unter Windows als Risiko; es ist eingetreten: lldb startet dort nur mit genau der Python-Version, gegen die es gebaut wurde, und auch damit laufen die Tests des Adapters nicht durch. Die Abhängigkeit von einer festen Python-Version ist nicht gewollt; der Weg wird mit dem Slice geplant | — | E4 |

### CLI und Toolchain

| # | Entscheidung | Begründung | Verworfen oder offen | Betrifft |
|---|---|---|---|---|
| W18 | **Die CLI hilft bei Tippfehlern und fasst sich kurz**: ein unbekanntes Verb oder ein unbekannter Schalter bekommt einen Vorschlag (`lyric bild` → `build`); bloßes `lyric` zeigt eine kurze Hilfe, `lyric help` die lange; `--release` ist die Kurzform von `--profile release` | Heute nennt beides nur `lyric help`, die Hilfe hat rund 60 Zeilen, und `--release` ist `LYR-CLI0003` | — | C1, C3 |
| W19 | **Die Kopfzeile eines Baus nennt den C-Compiler und den Grund seiner Auswahl**, unter `-v` in getrennten Zeilen (lyric#764); die Fortschrittszeile zerreißt keine Fehlerzeile mehr (lyric#836); `lyric update` stürzt nicht ab, wenn der Tag schon der neueste ist (lyric#766) | Fehler und Lücken der CLI aus dem Gebrauch | — | C7 |
| W20 | **`lyric doctor` wird gebaut**: Es prüft, ob der C-Compiler gefunden wird und in passender Version vorliegt, die Pfade und Schreibrechte der Toolchain und ob Server älterer Versionen laufen | B9 (2026-11-10) schob `doctor` hinter 5.0, weil `lyric env` dasselbe sage. `env` zeigt Werte, es prüft sie nicht | B9 ist in diesem Teil überholt; `lyric demangle` bleibt eine Tür | T1, B9 |
| W21 | **`lyric toolchain remove` lehnt ab, wenn die Version läuft**, und nennt den Prozess; `--force` benennt den Ordner um und räumt beim nächsten Lauf auf (lyric#840). Geprüft wird vor jeder Änderung. Unter Linux und macOS darf eine laufende Datei gelöscht werden; dort bleibt das Verhalten | Heute endet der Befehl unter Windows mit einem internen Fehler und einem halb entfernten Ordner | Verworfen: den haltenden Prozess beenden. Das ist meist der Server eines offenen Editors | T2 |
| W22 | **Schalter zur Diagnose von Cache und Optimierer**: `--timings` (W10); `--explain-rebuild` nennt je neu gebauter Einheit den Grund; `-j <n>` begrenzt die parallelen Aufträge; `--no-cache` baut am Cache vorbei; `--emit expanded\|ir-opt\|asm\|obj` gibt die Zwischenstufen aus; `--opt-passes` und `--opt-limit` wählen und begrenzen die Pässe des Optimierers; `--verify-ir` prüft das IR nach jedem Pass | Ein Cache, der nicht sagt, warum er neu baut, und ein Optimierer, dessen Pässe sich nicht einzeln abschalten lassen, sind nicht zu untersuchen | — | C3, 01 C10 |


## Nachtrag 2026-12-24 — Bauschalter und Fensterprogramme (Lyric 5.3)

Aus der Runde „Bauschalter und Hinweise“ (Maintainer, 2026-12-24; Kennungen SC1, SC2; Hinweise im
Code: 09, Länge der Arrays: 01). **Entschieden, Ziel 5.3, nicht gebaut.** **(E)** = mit der
Empfehlung vorgelegt, vom Maintainer nicht einzeln bestätigt. Ersetzt die Zeile „Schalter“ vom
2026-12-20 (im Design nicht gefunden; die Runde nennt sie so).

```toml
[[bin]]
name = "editor"
entry = "src/editor.lyr"
console = false            # Windows: kein Konsolenfenster

[profile.small]
inherits = "release"
opt = "size"
debugInfo = false
```

| # | Regel | Begründung | Verworfen | Ab |
|---|---|---|---|---|
| SC1 | **Bauschalter in 5.3: `opt = "size"`, `targetCpu` (SM16), `console = false`.** `opt` ist heute eine Zahl von 0 bis 3, dazu kommt `--opt size` als Flag; welches `-O` (`s` oder `z`) gilt, entscheidet die Messung im Slice (die Größe ist nicht gemessen). **Gestrichen: `panic = "abort"`** (eine Panik meldet, druckt den Rückverfolg und endet mit 101, ohne `defer` und ohne Aufrollen, 05; der Schalter hätte nichts abzuschalten; der Name `panic` gehört den Chips, 01 ZS36) **und `strip`**. **`hardening` ist eine Tür.** **(E)** Bei `strip` und `panic` nennt die Fehlermeldung, was man stattdessen nimmt (`debugInfo = false`) | Jeder Schalter, den es gibt, hat eine Wirkung. Gemessen (kleines Programm, release, Linux): 974 KB mit Debug-Infos, 289 KB mit `debugInfo = false`, davon Symboltabellen 21 KB, die `strip` noch nähme; Windows 279 KB (die Debug-Infos liegen in der `.pdb`). Ohne Symbole verliert der Rückverfolg die Funktionsnamen (vermutet, nicht probiert). LTO: 285 KB → 243 KB. Für `hardening` gibt es heute weder Schalter noch Flagge in `CBuild.cs`; was `zig` von sich aus setzt, ist nicht geprüft | `panic = "abort"`, `strip` | 5.3 |
| SC2 | **`console = false` steht am Programm, in `[[bin]]` von `lyric.toml`**, nicht im Profil und nicht als Attribut; es wirkt nur unter Windows. **(E)** `lyric run` zeigt die Ausgaben trotzdem im Terminal (über Pipes); **(E)** hat das Programm keine Konsole und führt stderr nirgends hin, zeigt eine Panik ein kleines Fenster mit der Meldung | Eine Eigenschaft des Programms; ein Paket kann Fenster- und Konsolenprogramme enthalten. Gemessen (Windows, 5.1.1, release, eine `.exe` im PE-Kopf von Konsole auf Fenster gestellt, ohne Umleitung gestartet): `println` ohne Konsole schadet nicht, die Zeilen sind weg; eine Panik beendet mit 101, niemand sieht die Meldung; mit umgeleiteter Ausgabe kommt beides an. Einen Haken für Paniken gibt es nur für den C-Host (`lyr_set_panic_hook`), nicht in Lyric | Ein Profilfeld; ein Attribut; ein freies Linker-Flag (E7: keine in 5.0) | 5.3 |

**Für den Bau.** Das Fenster bei einer Panik: `user32` erst bei Bedarf laden, damit kein Programm
eine neue Abhängigkeit bekommt; nie, wenn ein Host einen Haken gesetzt hat; nie in einer Bibliothek.
Ein Paket mit nur `src/main.lyr` braucht für `console = false` einen `[[bin]]`-Eintrag; zu prüfen,
dass das ohne Umbau geht. Vorgeschlagener Schnitt: O2 `opt = "size"`, `targetCpu`, Meldungen für
`strip` und `panic`; O3 `console = false`, Ausgabe in `lyric run`, Fenster bei Panik. Ein Slice für
Attribute im Code (O1), `hardening` und `strip` entfallen.

**Türen.** `hardening`; `likely`/`unlikely` (09 SC3).

---

**Bereich 11 ist damit vollständig entschieden** (W1–W9, 2026-09-29). Es bleibt 12 (Migration).

## Review 2026-12-20 (2) — SIMD: Basis-Befehlssatz und Profilfeld (Lyric 5.3)

Aus der Runde „SIMD“ (Maintainer, 2026-12-20; Kennungen **SM1–SM19**, V*n* der Runde = SM*n*;
`std.simd` in 10, Typregeln in 03, Laufzeit in 01, Attribute in 09). Hier steht, was Profil und
Werkzeuge angeht.

| # | Entscheidung | Begründung | Verworfen oder offen | Betrifft |
|---|---|---|---|---|
| SM16 | **`targetCpu` ist ein Feld des Profils** (P3), mit dem Feldflag nach der Regel dort (Schreibweise offen). Die Vorgabe ist `x86-64`; sie wird `x86-64-v2`, **erst wenn** eine Messung an den eigenen Benchmarks einen Gewinn zeigt (01 SM16, 10 Befund 3). Jede Änderung der Vorgabe steht im Changelog; **`lyric doctor` (W20) nennt die Stufe** und, ob die CPU des Wirts sie hat. Das Feld steht neben `fastMath`, nicht in den freien `cFlags`: E6 (`defines`, keine freien `cFlags`) verbietet `-march=native`, weil es P6 und die Cross-Builds bricht, und ein benannter Wert des Profils tut das nicht | Kein Absturz auf alten CPUs ohne belegten Nutzen | **Offen**: der Name der Stufen (`zig` kennt `x86_64_v2` mit Unterstrich, nicht `x86-64-v2`); ob `native` erlaubt ist (E6 sagt nein für den Build des Pakets, ein Wert des Profils wäre ein Bruch von P6); AArch64 (`-mcpu`), nach 5.3 | P3, P6, E6, W20; 09 SM11 (die Fassungen: je Fassung eine C-Einheit mit dem Zielmerkmal im Schlüssel, 01 R1, W22) |

## Review 2026-12-23 — abgelöste Komponenten

Aus der Durchsicht der offenen Punkte (Maintainer, 2026-12-23). Eine Regel für alle Komponenten, die
eine neue ablöst.

| # | Regel | Begründung | Vorbild |
|---|---|---|---|
| AK1 | **Eine abgelöste Komponente bleibt wählbar, bis der nächste Major sie entfernt.** Löst eine neue Komponente eine alte als Vorgabe ab (der Fall: Immix statt Boehm, `gc = "boehm"`, 01 L1), bleibt die alte über ihr Profilfeld oder ihren Schalter wählbar. **Zwei Minor-Versionen nach dem Wechsel** meldet der Compiler bei der Wahl der alten eine Warnung (für `gc = "boehm"` ab 5.2, 2026-12-23, O18; der Wechsel war 5.0); **mit dem nächsten Major entfällt die Wahl** | Innerhalb von 5.x bricht nichts, und es gibt einen Zeitpunkt zum Aufräumen | — |


## Review 2026-12-23 — die C-Grenze, das Layout und der Chip (Neuaufriss)

Aus dem Neuaufriss von Speicher, Zeigern, C-Grenze und Bare Metal (Maintainer, 2026-12-23;
Kennungen ZS, siehe 03). Die Typen an der Grenze (rohe Zeiger, Null, opake Typen, `usize`) stehen in
03, die Wörter in 08, die Attribute in 09. Hier steht, was an der Grenze geschieht, wie Structs im
Speicher liegen, und wie ein Chip ins Paketmodell kommt. Die Zeilen X1–X10 oben sind an den
betroffenen Stellen angepasst.

**Leitsatz (ZS53, 5.3):** was `bindgen` übersetzt, übersetzt es ohne Raten und mit dem richtigen
Layout; alles andere lässt es weg und nennt den Grund. Von Hand verfeinern darf man, muss es aber
nie. *Begründung:* ehrlicher als „jeder Header ohne menschliche Entscheidung“.

| # | Regel | Begründung | Verworfen | Ab |
|---|---|---|---|---|
| ZS3 | **`&x` am `extern "C"`-Aufruf** darf stehen, wo die Funktion einen rohen Zeiger erwartet, ohne `unsafe`: `frexp(8.0, &e)`. Übergeben wird die Adresse des Orts, gültig für die Dauer des Aufrufs. Die Bindung bleibt der rohe Zeiger aus dem Header | Der häufigste Fall kommt ohne `unsafe` aus, weil der Aufruf die Lebensdauer begrenzt; der Header bleibt ohne Raten übersetzbar | Wie bisher `Ptr.of(&value)` in `unsafe` (`std.ffi` hat es, `stdlib5/std/ffi.lyr:79`); die Bindung deklariert `&`-Parameter (C# `ref`/`out`); ein allgemeiner Adressoperator | 5.3 |
| ZS9, ZS45 | **Adresse als Wert in `unsafe`:** `&x` ergibt die Adresse, wo ein roher Zeiger erwartet wird (`let q: *mut int = &a;`); ohne erwarteten Zeigertyp bleibt es ein Fehler. Aus einem `var`-Ort wird `*mut T`, aus einem `let`-Ort `*T`. Die Adresse gilt, solange der Ort lebt; geprüft wird das nicht. Es geht auch an gepackten Feldern. Am `extern "C"`-Aufruf braucht es kein `unsafe` (ZS3) | Ein Zeichen, eine Regel: dieselbe Umwandlung wie am Aufruf | Eine Funktion `addressOf(&x)`; die eigene Form `&raw x` (Rust) | 5.3 |
| ZS4 | **Sichten, Arrays und `*void` am Aufruf.** Wo eine `extern "C"`-Funktion einen rohen Zeiger erwartet, darf eine Sicht oder ein Array stehen (Zeiger auf das erste Element, gültig für den Aufruf), und jeder rohe Zeiger passt auf `*void`. Der Rückweg: aus Zeiger und Länge macht eine `unsafe`-Operation eine geliehene Sicht auf C-Speicher, ohne Kopie. Eine freiwillige zweite Schicht, in der die Bindung Zeiger und Länge zu einem Sicht-Parameter zusammenfasst, bekommt ihren Termin, sobald `bindgen` Längenangaben wie `__counted_by` lesen kann. *Die leere Sicht am C-Aufruf (Adresse oder null) wird vor dem Bau von X1 geklärt (Maintainer, 2026-12-24, OP5)* | Drei Umwandlungen je Puffer werden eine; C-Speicher wird ohne Kopie lesbar | Alles wie bisher (`.asPtr()` und `cast` je Puffer); gleich die Zusammenfassung von Zeiger und Länge (Swift `__counted_by`, dort experimentell) | 5.3 (Sicht-Form mit 5.4) |
| ZS11 | **Zugriff und Rechnen über einen rohen Zeiger.** `p[i]` und `p.x` sind Orte: lesbar, zuweisbar (nur über `*mut`), leihbar (`&p.x`) und adressierbar, ohne Kopie des Ganzen. Rechnen mit der Adresse bleibt bei benannten Methoden (`offset`, der Abstand als `isize`); `+` und `-` auf Zeigern gibt es nicht. Alles in `unsafe`; `p[i]` prüft keine Grenze; `read`/`write` bleiben für den ganzen Wert. Flüchtiger und unausgerichteter Zugriff gehören zum freistehenden Profil (10 ZS34) | Ein Feld zu ändern kopiert nicht mehr das ganze Struct; die fehleranfällige Arithmetik bleibt benannt | Nur Methoden wie bisher; die volle Operatorform wie in C (`p + n`, `q - p`) | 5.3 |
| ZS12 | **Callbacks mit Kontext.** Der Callback-Typ benennt, welcher Parameter den Kontext trägt (ZS44), statt dass der erste oder letzte `void*` geraten wird; der C-Typ bleibt der des Headers. `Callback.new(closure)` mit `function`, `userdata` und `release()` bleibt, ebenso die Fehlerbrücke (`stash`/`takeStashed`, X5) und die Regel für fremde Threads (X7). Eine Closure direkt am Aufruf (die Bindung markiert Funktions- und Kontextparameter als Paar) ist eine freiwillige Schicht mit demselben Termin wie die zusammengefassten Längen (ZS4) | Kein Raten, jede Stellung des Kontexts geht; `qsort_s` scheiterte mit drei `void*` (`LYR-SEM0099`, Messung der Runde, 5.1.1) | Wie bisher: die Stellung des Kontexts raten; die Closure direkt am Aufruf gleich | 5.3 |
| ZS44 | **Das Wort im Callback-Typ:** `extern "C" fn(userdata *mut void, *void, *void) -> int32`, das Wort vor dem Typ (08). Mit und ohne Wort ist es derselbe C-Typ, die beiden gehen still ineinander über; `bindgen` setzt es nicht, weil der Header es nicht sagt; fehlt es bei `Callback.new`, ist das ein Fehler, der die infrage kommenden Stellen nennt; es ist genau ein Parameter, ein Zeiger auf `void`. Ein Bruch für Code, der sich auf das heutige Raten verlässt, kommt mit der Edition (07 ZS47) | Dieselbe Stelle wie `&` und `keep`; das Feld heißt schon `userdata` | Ein Attribut `@Userdata`; die Stelle als Zahl am Callback | 5.3 (Fehler bei fehlendem Wort: 5.4) |
| ZS28 | **Layout gewöhnlicher Structs.** Ein Struct liegt im Speicher, wie er geschrieben ist: die Felder in der geschriebenen Reihenfolge mit den Abständen von C; das ist eine Zusage. `@Layout(C)` am Struct entfällt (am Enum bleibt die Angabe des Ganzzahltyps). Klassen, Tupel, `?T` und Enums mit Nutzlast legt der Compiler frei ab. Ob ein Struct nach C darf, hängt nur an seinen Feldern, geprüft an der Übergabe, auch hinter Zeigern; ein Lint mit Korrektur meldet verschwendeten Platz. Kehrt X2 um (der Compiler durfte Felder umordnen) | Eine Art Struct; reibungsloses C; entspricht dem heutigen Verhalten (Messung der Runde, 5.1.1: der Compiler ordnete nicht um; ein Struct mit 32 Byte brauchte gegen dasselbe nach Größe sortiert mit 16 Byte 668–762 gegen 412–551 ms) | Der Compiler ordnet frei um und `@Layout(C)` hält fest (Rust); wie bisher: Freiheit versprochen, aber nicht genutzt | 5.3 (die Zusage); `@Layout(C)` entfällt mit der Edition (5.4) |
| ZS29 | **Gepackte und ausgerichtete Structs, einzelne Bits.** `@Packed` und `@Align(n)` stehen am Struct (09); gepackte Felder und einzelne Bits sind lesbar und schreibbar, nicht ausleihbar. `bindgen` übersetzt gepackte und ausgerichtete C-Structs richtig und lässt keine mehr still als gewöhnliche durch. Benannte Bits einer Ganzzahl an festen, geschriebenen Stellen (`bits`, 08 ZS43) ersetzen die „Bitfelder“ des Plans; `bindgen` rechnet die Lage von C-Bitfeldern je Ziel aus und trägt die Stellen ein | Ein Mechanismus für C, Dateiformate und Register; C legt die Lage von Bitfeldern nicht fest, sie unterscheidet sich je ABI | Bitfelder wie in C (`ready: uint32 : 1`, Lage je Ziel); nur Lese- und Schreibmethoden (rust-bindgen) | 5.3 |
| ZS43 | **Regeln für `bits`.** Eine Überschneidung oder ein Überlauf ist ein Übersetzungsfehler; Bits ohne Namen bleiben beim Schreiben eines Felds unverändert; ein zu großer Wert beim Schreiben ist ein Fehler oder eine Panik; der rohe Zahlenwert ist immer ohne Prüfung erreichbar | Eine Deklaration, die sich wie ein Struct liest | — | 5.3 |
| ZS50 | **Ein Enum-Feld in `bits`, dessen Enum nicht jedes Bitmuster nennt, heißt `?E`**: Lesen gibt dann `null`, geschrieben wird immer ein echter Wert; sonst ist es ein Übersetzungsfehler (`speed: ?Speed at 4..=5` in 08 ZS43). Das ersetzt die Panik beim Lesen | Die Lücke fällt beim Übersetzen auf; `CEnum.from(n)` gibt schon `?E` | Panik beim Lesen eines unbenannten Werts | 5.3 |
| ZS30 | **`union`** als eigene Deklaration mit dem Layout von C; `bindgen` übersetzt C-Unions darauf. Alle Felder sind `Plain` (03 ZS22); Schreiben ist frei, Lesen immer in `unsafe`, eine Regel für alle Feldtypen; die Doku verweist für eigene Daten auf Enums. Tür: ein Enum, dessen Kennung ein C-Feld ist | Größe und Ausrichtung stimmen von selbst; ein Header sagt nicht, welches Feld gilt | Keine Union, nur Bytes und `cast`; ein Enum mit Nutzlast, dessen Kennung dem C-Feld zugeordnet ist (sicher lesbar) — Tür | 5.3 |
| ZS31 | **Nur die Aufrufkonvention `"C"`.** `bindgen` übergeht Angaben, die auf dem Ziel nichts bewirken (`stdcall`, `cdecl` auf 64-Bit-Zielen), und lässt wirklich abweichende Funktionen mit Nennung weg. Eine `extern "C"`-Funktion passt mit ihrem Namen als Zeiger; `bindgen` versteht Callback-Parameter. Ein weiterer Name für Unterbrechungen ist bei Bare Metal zu klären (`@Interrupt`, 09) | Alle Tier-1-Ziele sind 64 Bit; dort sind `stdcall` und `cdecl` wirkungslos | Eine Liste von Namen wie in Rust; `"C"` und `"system"` | 5.3 |
| ZS37 | **Chip und Board sind gewöhnliche Pakete.** Prozessorkern und Speicherbereiche stehen in der `lyric.toml` des Chip-Pakets, Register, Unterbrechungsnamen und Startcode in Lyric; das Linker-Skript erzeugt der Compiler; ein eigenes Linker-Skript ist der Ausweg. Der Compiler kennt Kerne, keine Chips. Ein Board-Paket baut auf dem Chip-Paket auf; `main` ist auf einem Chip `never`; feste Tabellen (`const`) liegen im Flash, was beim Start berechnet wird läuft vor `main` und ist `@NoGc`. Pakete in eigenen Repos; das erste Chip-Paket kommt erst mit einem bestimmten Board | Neue Chips ohne Lyric-Release, eigene Versionen und Repos | Linker-Skript und Startcode schreibt der Anwender; die Werkzeugkette bringt Boards mit (TinyGo) | 5.5 |

## Bare-Metal (Tür) — skizziert 2026-11-18

Mikrocontroller und Code ohne Betriebssystem (lyric#733). *Uhr bis 2026-12-23: nach 5.0, ausgelöst durch ein echtes Board-Projekt des Maintainers. Seit dem Neuaufriss (2026-12-23) steht der Weg: Geräte in Lyric 5.5 (07 ZS48); die Entscheidungen stehen in der Runde oben, die Skizze unten ist auf sie nachgeführt.* Entschieden mit dem Maintainer:

- **Keine eigene Sprache und keine Basissprache des Compilers.** Ein Profil derselben Sprache wie in
  Rust (`core`/`alloc`/`std`, `no_std`), Zig (`freestanding`), Embedded Swift und TinyGo. Lyric-Script
  ist eine eigene Sprache, weil es ein anderes Ausführungsmodell hat (VM, Sandbox, Budget); Bare-Metal
  hätte dasselbe Modell mit weniger Laufzeit. Ein Compiler allokiert ständig und gehört nicht in eine
  Untermenge ohne Heap; den Bootstrap trägt das erzeugte C (lyric#724).
- **Die std wird in Schichten geteilt, nicht die Sprache:** `core` braucht nichts (Zahlen, Structs,
  Enums, Inline-Arrays, `Ptr`, Pattern Matching, Interfaces), `alloc` braucht einen Heap (`string`,
  `List`, `Map`, Klassen, Closures), `std` braucht ein Betriebssystem (Dateien, Netz, Prozesse,
  Threads, Zeit). Ein Profil lehnt beim Übersetzen ab, was seine Schicht nicht hat, mit einer
  Diagnose, die die Schicht nennt.

Der Stand nach dem Neuaufriss (die Regeln stehen in der Runde oben und in den genannten Bereichen):

| Punkt | Stand |
|---|---|
| Profile | Ein Ziel ohne GC verlangt `@NoGc` für alles Erreichte (01 ZS32); es gibt keinen GC-Heap, dafür Werte, `FixedList`, `FixedMap` und Arenen über festen Bereichen (01 ZS38, 10 ZS38). Die frühere Skizze `bare`/`bare+heap` mit einem kleinen Heap als GC ist eine **Tür**: ein kleiner GC zum Einschalten, wenn ein echtes Projekt ihn braucht. Boehm braucht Betriebssystemspeicher und scannt Stacks, er bleibt dem Profil mit Betriebssystem |
| Fehler | Fehler als Wert, ohne Objekt (01 ZS33, ZS55) — die Frage dieser Zeile („eine Form ohne Heap; offen“) ist beantwortet |
| Zeiger, Register | `*T`, `*mut T`, `unsafe`, `bits`, `union`, `@Packed` (03, 11 ZS29); Registertypen und die Bausteine „lies wirklich“ und „schreib wirklich“ (10 ZS34); ein Generator aus den SVD-Dateien der Hersteller neben `lyric bindgen` bleibt Skizze |
| Interrupts | `@Interrupt("TIM2")` an einer Funktion (09) trägt sie in die Vektortabelle ein; geteilter Zustand liegt in `InterruptMutex<T>` (10 ZS35); ein Modul-`var`, das Handler und anderer Code teilen, ist ein Fehler. Der Gedanke, den Interrupt als **Waker** von `std.task` zu führen (wie Embassy; ein stackful Task braucht dann einen eigenen Stack und eine Höchstzahl an Tasks, zu messen), bleibt Skizze |
| Laufzeit und Panik | `liblyr` ohne libc-Teile für Dateien und Threads. Die Prelude-Kette (`core`, `collections`, `hash`, `math`, `iter`, `string`) importiert kein Betriebssystem-Modul (geprüft 2026-11-18); was sie vom System braucht (`lyr_hash_key`, Panik-Ausgabe, Zahlformate), geht durch C-Funktionen der Laufzeit, die eine freistehende Laufzeit selbst stellt. Panik: der Chip bleibt stehen, der Schalter `panic` wählt Neustart, `@Panic` ersetzt beides (01 ZS36) |
| Start und Board | Chip und Board sind gewöhnliche Pakete (ZS37 oben); Werkzeuge: `zig cc` übersetzt schon für `thumbv7em-none-eabi` und `riscv32` freistehend; geflasht wird mit einem fremden Werkzeug (`probe-rs`) |
| `int` | Bleibt 64 Bit (Portabilität). Auf 32-Bit-Kernen schreibt man `int32`/`uint8`; `usize` ist mindestens 16 Bit breit (03 ZS5, ZS6); ein Lint im Profil `bare` ist denkbar. |

**Vor 5.0 nichts zu tun:** Ein späteres `bare` braucht eine eigene Prelude je Profil und lehnt Module
ab, statt sie umzubenennen. Das ist additiv; kein Modulpfad von 5.0 muss dafür brechen.

Reihenfolge, wenn die Uhr läuft: Profil `bare` bis zu einem Blinky auf einem echten Board (RP2040
oder STM32) mit `Ptr`, `volatile`, statischem Speicher und Linker-Skript; dann Interrupts als Waker,
Bitfelder und der SVD-Generator; zuletzt `bare+heap` mit Messung.
