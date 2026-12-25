# 07 — Module, Sichtbarkeit, Pakete

Lebendes Dokument des Bereichs 7. Fragen V1–V10, je **entschieden** oder **offen**. Basis:
`01-laufzeit.md` L7 (Quelle ist das Format, Cache ohne Versprechen, whole-program), L8 (eine
C-Einheit je Modul), `03-typsystem.md` X3 (Kohärenz whole-program, keine Orphan-Regel), X6,
`04-abstraktion.md` D14 (Interface-Member immer öffentlich), D11 (Fabriken statt Konstruktoren,
private Felder → Fabrikpflicht).

## Bestandsaufnahme Lyric 4

Aus `../module.md` (45 Fragen), `../build-pakete.md` (33), Spec §4, Guide 12/16/17:

- **Eine Datei ist ein Modul**; Header optional; drei Importformen (selektiv, qualifiziert,
  `as`); Extension kommt mit dem Modul; Zyklus ist ein Fehler; ein Segment gehört genau einem
  Root (Projekt, std, native, Dependency); zwei Sichtbarkeitsstufen (Modul, `pub`).
- **`pub` wird auf dem qualifizierten Weg nicht geprüft** — der zentrale Befund: `lib.hidden()`,
  `lib.secretGlobal`, `lib.Secret { … }`, `lib.Mode.Fast`, `extend lib.Secret`, Generics-Schranke
  `<T :: [lib.Hidden]>`, `extern` — alles kompiliert; nur der selektive Import prüft. Drei
  Implementierungen einer Regel; die halbe Prüfung bei Überladungen ist schlimmer als keine.
  **Es ist die einzige Art, Whitebox zu testen** (Test-Root importiert den Source-Root
  qualifiziert).
- **Modulname**: drei Aufrufer, drei Ableitungen (Header, Pfad, `main`); eine Bibliothek ohne
  Header heißt `main`; ein Entry `app.lyr` wird bei `import app` **zweimal geladen**; `module
  std.core;` in der Entry-Datei verdrängt die stdlib.
- **`pub` steht an drei Stellen ohne Wirkung** (Methode, `static let`, `extend`, Interface-
  Member); **Felder nehmen syntaktisch kein `pub`**; alle Member eines `pub`-Typs sind öffentlich,
  Felder von außen schreibbar.
- Kein Re-Export, kein Rename im selektiven Import, kein `pub import`, kein `internal`/
  `pub(package)`; `panic` und die f-String-Helfer sind ohne Import gebunden (implizite Menge),
  ein Benutzer-`panic` verdeckt still; Modulpfad-Tippfehler ohne Vorschlag; bare Import warnt
  nie bei Nichtnutzung; ein Typ gleichen Namens wie ein Untermodul kollidiert im Mangling
  (`a.b.c`); modulprivate Typen gleichen Namens kollidieren in generischen Instanzen.
- **Pakete**: `lyric.json` (`name`, `sourceRoot`, `testRoot`, `nativeRoots`, `dependencies`,
  `toolchain`), Abhängigkeiten **nur lokale Pfade**; flacher Abschluss, Wurzel pinnt Segmente;
  keine Versionen, kein Lockfile, keine Registry, kein Cache, keine kompilierte Bibliothek —
  „der ganze Abschluss ist ein Compile"; Artefakt byteweise reproduzierbar; fünf stdlib-Module
  werden bei jedem Bau geparst (~90 ms); ein weggepinntes Projekt wird trotzdem gelesen.
- Bibliothek wurzelt in ihren `pub` **Funktionen** — Member nicht erfasst, Privates bleibt drin.

## V1 — Modulbegriff, Modulname, Einstiegspunkt: **entschieden** (2026-09-29)

**Datei = Modul bleibt; der Name kommt aus genau einer Quelle — dem Pfad.**

| # | Regel | Vorbild |
|---|---|---|
| M1 | **Modulpfad = Dateipfad relativ zum Source-Root, mit dem Paketnamen als erstem Segment** — `src/net/http.lyr` in `mypkg` ist `mypkg.net.http`, **überall so geschrieben**, auch im Paket selbst (eine Schreibweise, kein `crate::`-Zwilling). *Review 2026-10-05 (M7-1): die eine Ausnahme ist `src/lib.lyr`, das Modul `<paket>`* | Go |
| M2 | **Der `module`-Header entfällt** (redundant oder falsch: `RES0006`, `std.core`-Hijack) | Go, Python, Zig |
| M3 | Paketname im Manifest (V7) ist ein Root; `std` reserviert; kein Paket beansprucht einen fremden Root | Lyric 4 |
| M4 | **Loader dedupliziert nach Datei**, nicht nach Name (die Doppelladung von `app.lyr`) | — |
| M5 | Verzeichnis = Namensraum, kein Modul; `net.lyr` neben `net/` ist Modul `net` | Rust |
| M6 | Modulpfade **case-sensitiv, müssen dem echten Dateinamen entsprechen, auf jeder Plattform** | Go |
| M7 | **Einstiegspunkt** (aufgerollt): |  |
| M7a | **Ein Modul darf Bibliothek und Programm sein.** `main` in einem importierten Modul ist eine normale `internal`-Funktion; nur das Entry-Modul des Artefakts macht sie zur Wurzel (L11), jedes andere `main` ist toter Code. `lyric run src/tools/gen.lyr` führt dessen `main` aus. Das 4.x-Verbot (`SEM0021`) war eine VM-Regel (ein `.lyrbc`, ein Entry) und fällt ersatzlos | Python-Kultur, Rust `lib.rs`+`main.rs` |
| M7b | **Signaturfamilie**: `fn main(): void` (Exit 0), `fn main(): int` (Exit-Code), beide optional `throws` (O4); **kein `args`-Parameter** — `std.env.args()` | Rust, Go |
| M7c | Name bleibt `main`; **kein `@Entry`-Attribut in dieser Fassung** — *vorläufig bis Bereich 9*, der entscheidet, was Attribute dürfen (die 4.x-Prämisse „Attribute tun nichts" ist für 5 **nicht** übernommen) | — |
| M7d | **Auswahl gehört dem Artefakt**: Manifest/`build.lyr` nennt das Entry-Modul (`executable("name", entry: …)`), Konvention `main.lyr`; mehrere Executables je Paket. Ob und wie `build.lyr` bleibt: **Bereich 11**; hier nur *ein Artefakt = ein Entry-Modul* | Rust, Zig |
| M7e | **Keine Top-Level-Statements** (C# 9) — Skript-Ergonomie ist Lyric-Script (Z3) | — |
| M7f | Exit-Codes: `int` = Code, `void` = 0, entkommener Fehler = 1, Panik = 101; `os.exit(n)` jederzeit ohne `defer`/`using` | Rust, Go |
| M8 | Reservierte Gerätenamen als Modulname: Lint (Bereich 11) | — |

## V2 — Sichtbarkeit: **entschieden** (2026-09-29)

**Drei Stufen** (Arbeitsnamen): **`private`** — dieses Modul; **`internal`** — dieses Paket,
**der Default**; **`pub`** — exportiert. Der Default ist die häufigste Bedeutung: in einer App
teilen Dateien ohne Wort, eine Bibliothek schreibt Wörter nur, wo sie eine Absicht hat
(exportieren, verstecken). Swift (`internal` Default), Go (paketweit); Rust's `private`-Default
verworfen (`pub`/`pub(crate)`-Rauschen in jeder App).

| # | Regel | Vorbild |
|---|---|---|
| S0 | **Member folgen der Typregel**: ohne Wort `internal`, `pub` exportiert, `private` modulintern. `struct Point { x: int, y: int }` ist in einer App vollständig; an der Exportgrenze `pub x`. Enum-Varianten wie das Enum; Extension-Methoden wie Member | Swift |
| S0a | **Felder: keine Lese-/Schreibtrennung** (Bereich 8, Y1 — `pub(read)` verworfen): `pub var` ist außen les- und schreibbar, `pub` (unveränderlich, M2) nur lesbar; „innen schreibbar, außen lesbar" ist ein Getter (Rust, Go); Property-Zucker als Y9-Tür | Rust, Go |
| S1 | Sichtbarkeit wird **bei jeder Namensauflösung** geprüft — qualifiziert, selektiv, Pattern, Konformanzliste, Constraint, `extend`-Ziel, `extern`; **eine** Implementierung im Symbolmodell (schließt den zentralen 4.x-Befund) | — |
| S2 | **Privater Typ in exportierter Fläche ist ein Fehler** (`pub fn make(): Secret`). *Review 2026-10-05 (M7-4): allgemein — keine Deklaration ist sichtbarer als die Typen ihrer Signatur* | Rust E0446, Swift |
| S3 | `pub` auf einem Member eines nicht exportierten Typs ist erlaubt (exportiert, sobald der Typ es wird) — **mit Warnung** „Member `x` ist sichtbarer als sein Typ `Y`" | Rust (ohne Warnung) |
| S4 | **Interface-Anforderungen** (Methoden, statische Member, assoziierte Typen) sind so sichtbar wie das Interface — ein Modifikator dort ist ein Fehler (ein Interface *ist* seine Memberliste; eine Pflicht ohne Aufrufer wäre sinnlos). **Private Helfer mit Rumpf** im Interface sind erlaubt, aufrufbar nur aus Default-Methoden desselben Interfaces; kein Konformer implementiert sie | Rust, Swift; Java 9 (private interface methods) |
| S5 | **`extend`-Blöcke**: inhärent `extend Foo { … }` — jede Methode mit eigener Stufe; ein Modifikator am Block ist der **Default für die Methoden darin** (`private extend Foo { … }`). Konformanz `extend Foo :: [Bar]` — die Konformanz ist **global**, sichtbar wo `Foo` und `Bar` sichtbar sind, nicht einschränkbar; Modifikator am Block ist ein Fehler. Grund: Kohärenz (X3) — zwei paketprivate `Hashable`-Konformanzen wären zwei Hash-Funktionen für einen `Set<Foo>` | Swift `private extension`; Rust/Swift (Konformanzen global) |
| S6 | Die Bibliotheks-Wurzelregel (Reachability, L11) folgt der Sichtbarkeit: exportiert = erreichbar, inklusive Member | — |

## V3 — Importformen, Re-Export, Prelude: **entschieden** (2026-09-29)

| # | Regel | Vorbild |
|---|---|---|
| I1 | drei Formen bleiben: selektiv `import a.b { f, g }`, qualifiziert `import a.b;`, Alias `import a.b as x` | Rust, Python |
| I2 | **Rename** im selektiven Import: `{ f as g }` | Rust, Python |
| I3 | **kein Glob**; Rusts Hauptfall (`use Color::*`) deckt das implizite Member `.Red` (T9) | Go, Rust (entmutigt) |
| I4 | **Re-Export `pub import a.b { Client }`** — ein Paket kuratiert seine Fläche im Wurzelmodul; ein Import ohne `pub` ist nie außerhalb sichtbar | Rust `pub use` |
| I5 | Nichtnutzungswarnung **einheitlich** für alle Formen | — |
| I6 | mehrere Formen für ein Modul koexistieren ohne Namenskollision; identischer Doppelimport Fehler | Lyric 4 |
| I7 | Importe sind Top-Level-Deklarationen an jeder Stelle; der Formatter zieht sie nach oben und sortiert | Go |
| I8 | **Prelude = Modul `std.prelude`**, in jedem Modul gebunden (Liste Bereich 10: mind. `panic`, `assert`, `unreachable`, `Error`, `Result`, `Box`, `Slice`, `StringView`, Range-Typen, Kern-Interfaces). Ein Name auf Modulebene oder ein Import, der einen Prelude-Namen verdeckt → **Warnung** (heute still); Locals und Parameter verdecken still (*Review 2026-10-05, M7-11*). Fest verdrahtete Helfer (`std.string.concat` für `+`) verschwinden — Operatoren über Interfaces (D6) | Rust, Swift/Kotlin |

## V4 — Kapselungseinheit und Tests: **entschieden** (2026-09-29)

**Das Paket ist die Einheit** (`internal` paketweit, `private` modulweit, V2). Tests:

| Wo | Sieht | Vorbild |
|---|---|---|
| **`@Test` im selben Modul** neben dem Code | alles, auch `private` | Rust `#[cfg(test)] mod tests`, Zig |
| **`tests/`-Root als Teil des Pakets** — dieselbe Kompilation, keine Fremdkompilation, die den Source-Root importiert (halbiert den gemessenen Doppel-Compile in CI) | `internal` und `pub` | Go (`_test.go` im Paket) |
| Blackbox | ein eigenes Paket im Workspace, das das geprüfte importiert — ein Muster, kein Mechanismus | Rust `tests/`, Go `foo_test` |

Testcode wird nicht ausgeliefert: Wurzeln der Reachability (L11) sind `main`/`pub`; `@Test`-
Funktionen sind nur unter `lyric test` Wurzeln — sonst toter Code. **Keine Bedingungs-
kompilierung** dafür (Rust `#[cfg(test)]` überflüssig); Plattformbedingungen: Bereich 9.

## V5 — Initialisierung und Globale: **entschieden** (2026-09-29)

| # | Regel | Vorbild |
|---|---|---|
| G1 | Ein Modul hat **keinen Rumpf** — nur Deklarationen; ein Import führt nichts aus | Go, Rust |
| G2 | Modul-`let`/`var` **eager beim Programmstart**, in Abhängigkeitsreihenfolge (Importe zuerst), innerhalb eines Moduls in Deklarationsreihenfolge; Zyklen Fehler; nur erreichbare Module (L11). *Runde 2026-12-20: eine `const` ist davon ausgenommen — sie hat keine Reihenfolge und wird nie beim Start gesetzt (KW12)* | Go |
| G3 | Ein Initializer darf nicht werfen: `try!` oder Panik | Rust `static`, Go |
| G4 | **`Lazy<T>` als Bibliothek** (über `Once`, N10) — kein Sprachfeature | Rust `LazyLock`, Kotlin |
| G5 | **Top-Level-`var` erlaubt** (`internal` per Default); unter Threads ohne `Atomic`/`Mutex` → Warnung (N10) | Go, Kotlin, Swift |
| G6 | Kein `init()`-Hook (versteckter Kontrollfluss) | Go's `init` verworfen |

## V6 — Namensräume und Kollisionen: **entschieden** (2026-09-29)

| # | Regel | Vorbild |
|---|---|---|
| K1 | **Modul- und Typnamensraum überlappen nicht**: kein Top-Level-Name, der ein Untermodul benennt — Fehler am Modul; `a.b.c` eindeutig | Rust |
| K2 | **Mangling aus dem vollen Pfad** mit unterscheidbaren Trennern (C4); generische Instanzen tragen den **vollen Typpfad** (`lib.ident<app.Secret>`) | — |
| K3 | Top-Level-Name, Import und Untermodul teilen **einen** Namensraum je Modul — Kollision = Fehler mit Note | Rust |
| K4 | Ein Local darf einen Modulnamen verdecken — **legal und still**; aber wo es beißt (Memberzugriff auf das Local, dessen Name kein Member des Locals, wohl aber ein exportierter Name des verdeckten Moduls ist), trägt der Fehler eine **Note** „`path` ist hier das Local vom Typ `string` (Zeile 12) und verdeckt das Modul `std.path`"; dazu ein **Lint, standardmäßig aus**, für jede Verdeckung. „Immer warnen" verworfen: `path`, `time`, `json`, `log` sind als Local- wie Modulnamen häufig — Rauschen erzieht zum Ignorieren | Go `vet -shadow` |
| K5 | **Builtin-Typnamen** nicht deklarierbar — Fehler | — |
| K6 | Prelude-Funktionen verdecken → Warnung (I8) | — |
| K7 | Modulpfad-Tippfehler bekommt einen Vorschlag | Bereich 11 |

## V7 — Pakete: **entschieden** (2026-09-29)

**`lyric.toml`** als deklaratives Manifest (von Werkzeugen ohne Ausführung lesbar), `build.lyr`
für Logik (ob und wie: Bereich 11) — die Cargo-Trennung, von Zig (`build.zig.zon`) nachvollzogen.
Verworfen: JSON/JSONC (Korpus W18: kein Standard), Manifest in der Sprache (nicht ohne
Ausführung lesbar).

| # | Regel | Vorbild |
|---|---|---|
| P1 | `name` (Root-Segment, M3), `version` (Semver), `edition` (Sprachfassung, V9) | Cargo, Go |
| P2 | `[dependencies]` mit Versionsanforderung (`"1.2"` = `^1.2`), Pfad, Git; Registry-Quelle später als dieselbe Eintragsform | Cargo |
| P3 | **Genau eine Version je Paket im Programm** — whole-program, Monomorphisierung, Kohärenz (X3) vertragen keine zwei `foo`; ein nebeneinander lebender Major ist ein anderer Paketname (`foo2`) | Go (semantische Import-Versionierung); Rust (Duplikate) verworfen |
| P4 | **Minimal Version Selection**: das kleinste, das alle Anforderungen erfüllt; deterministisch ohne Solver; Upgrade nur per `lyric update`, das auf den neuesten Tag der Linie hebt (*Review 2026-10-05, M7-8*) | Go MVS; Cargos Solver verworfen |
| P5 | **`lyric.lock`** mit aufgelöster Menge und **Inhalts-Hashes**, eingecheckt (MVS macht die Auswahl, das Lock den Inhalt reproduzierbar) | Go `go.sum` |
| P6 | **Nur deklarierte Abhängigkeiten importierbar** (heute: flacher Abschluss gibt jedem alles) | Cargo, Go |
| P7 | **`[override]`** ersetzt ein Paket durch einen Pfad; das ersetzte wird **nicht gelesen** | Cargo `[patch]`, Go `replace` |
| P8 | **Keine Registry in 5.0** (Pfad + Git; LUECKEN C-06); Manifest registry-fähig, statischer HTTP-Index als Tür | Cargo sparse index, Go proxy — Bereich 11 |
| P9 | Features, Workspaces, Vendoring: Türen in Bereich 11 | Cargo |
| P10 | Ein Paket ist ein Quellbaum (L7); der Cache liegt beim Nutzer | Go |

## V8 — Bibliotheksform und öffentliche Fläche: **entschieden** (2026-09-29)

| # | Regel | Vorbild |
|---|---|---|
| B1 | Ein Paket ist ein Quellbaum (L7); alle Module per Pfad importierbar; die **Fläche** = `pub`-Deklarationen samt exportierten Membern (S6); ein Modul ohne `pub` exportiert nichts | Go, Rust |
| B2 | Kuratierte Fläche über `pub import` im Wurzelmodul (I4) | Rust `lib.rs` |
| B3 | **`lyric api`** zeigt die Fläche; `--diff <version>` als Semver-Tür | `cargo semver-checks`, `apidiff` — Bereich 11 |
| B4 | `///`-Doku an `pub`-Deklarationen; `lyric doc` | Bereich 11 |
| B5 | **C-Bibliotheken als Pakete**: nativer Teil (`extern "C"`-Deklarationsmodule + C-Quellen oder `lib.a` je Ziel) im Manifest (`[native]`), statisch gelinkt (C7); FFI-Details Bereich 11 | Rust `-sys`, Zig |
| B6 | Reachability-Wurzeln (L11): Executable → `main` des Entry-Moduls; C-ABI-Artefakt (`lib.a`) → `pub extern`-Exporte (Bereich 11); ein Bibliotheks-Bau für Lyric-Nutzer ist Prüfung plus Cache | — |

## V9 — Toolchain- und Sprachversion im Paket: **entschieden** (2026-09-29)

**Beides**: `toolchain = "5.3"` (Minimum, Cargo `rust-version`, Lyric 4) **und** **Edition**
`edition = "5"` — „in der Sprache dieser Edition geschrieben"; der Compiler beherrscht alle
Editionen, ein Programm mischt Pakete verschiedener Editionen; eine Edition ändert nur
**Oberfläche und Defaults** (Syntax, Warnstufen, Prelude), nie ABI oder Typidentität (Rust
Editions, Go's `go`-Zeile) — *seit 2026-12-23 darf sie auch Typregeln ändern (lesende Sichten, `keep`, Leihe), solange jeder alte Typ an der Paketgrenze auf einen neuen abgebildet ist und die Typidentität gewahrt bleibt (ZS47); vom Maintainer am 2026-12-24 bestätigt (OP1)*. Der Sinn: Sprache verändern, **ohne dafür einen Major zu brauchen**,
solange keiner ansteht — 5.0 ist auf absehbare Zeit der letzte Major, nicht für immer (00). 5.0
hat eine Edition; das Feld existiert ab Tag eins. `lyric fix --edition` migriert. `lyric
toolchain`-Verb: Bereich 11.

**Runde 2026-12-23 — die Edition `"5.4"`.** Aus dem Neuaufriss von Speicher, Zeigern und C-Grenze
(Maintainer, 2026-12-23; Kennungen ZS, siehe 03). Das Brechende des Neuaufrisses kommt als neue
Edition innerhalb von 5.x; die Regeln stehen hier, die Inhalte in 01, 02, 03, 10 und 11.

| # | Regel | Begründung | Verworfen | Ab |
|---|---|---|---|---|
| ZS47 | **Die brechenden Regeln kommen als neue Edition.** Pakete beider Editionen mischen sich in einem Programm; `lyric fix --edition` schreibt um. An der Paketgrenze gilt: ein altes `Slice<T>` ist derselbe Typ wie `Slice<mut T>`, ein altes `Ptr<T>` derselbe wie `*mut T`; alte Sichten sind immer verwaltet und passen daher an jeden `keep`-Parameter. Der erste Bauschritt beweist die Grenze zwischen zwei Editionen (Sichten und Zeiger über die Grenze, ein Programm mit beiden). **Nur mit der Edition:** `Ptr<T>` → `*mut T`/`*T`; `Slice<T>` heißt „nur lesen“ (03 ZS13); `keep` (03 ZS16, ZS40); das Wort für den Kontext im Callback-Typ (11 ZS44); `CStr` lesen nur in `unsafe` (10 ZS26); C-Größen als `usize` (03 ZS5); `@Layout(C)` entfällt am Struct (11 ZS28). **Für alle, ohne neuen Quelltext:** Fehler als Wert (01 ZS33), Struct-Reihenfolge wie geschrieben (11 ZS28), Leihsperre (10 ZS19), große Werte als Zeiger (02 ZS14), C-Halde als Vorgabe (10 ZS21). **Rein zusätzlich, in jeder Edition:** `&` an Bindungen, `bits`, `union`, `@NoGc`, Register, feste Behälter | Kein Paket bricht durch ein Update | Ein Major 6.0 mit allem auf einmal; kein Schnitt, Altes und Neues dauerhaft nebeneinander | 5.4 |
| ZS48 | **Die Reihenfolge der Versionen.** **5.3 Zahlen und C:** `const`, Wertparameter, SIMD, Gleitkomma-Modi, Jobs mit dem Prüfer `Plain`, Makros, Reflexion, Schalter, dazu das Zusätzliche der C-Grenze (`*T`, `&x` am C-Aufruf, `usize`, opake Typen, `union`, `bits`, `bindgen`). **5.4 Speicher, neue Edition:** lesende Sichten, Leihregeln, `keep`, `&` an Bindungen, Leihsperre, eigener Speicher mit Arenen und beiden Allokator-Wegen, `@NoGc`, Fehler als Wert. **5.5 Geräte:** Ziele ohne GC, Register, `InterruptMutex`, das erste Chip-Paket. Der rohe Speicher (`std.raw`) wandert damit von 5.3 nach 5.4 | Jede Version hat ein Thema; das Brechende kommt erst mit der Edition | Alles in 5.3; Speicher zuerst, SIMD danach | 5.3–5.5 |
| ZS49 | **Name und Lebensdauer.** Die neue Edition heißt `"5.4"`, nach der Version, die sie einführt (Go); die alte `"5"` lebt bis zum nächsten Major. Ohne Angabe bleibt es `"5"`, künftig mit einer Warnung (`deprecated-edition`, Gruppe `deprecated`, 11 W7); `lyric new` schreibt die neueste; Zusätzliches gibt es in jeder Edition, Fehlerkorrekturen auch; höchstens eine neue Edition je Minor-Version und nur, wenn sich etwas anders nicht lösen lässt | Innerhalb von 5.x bricht nichts, und es gibt einen Zeitpunkt zum Aufräumen | Das Jahr als Name (`"2027"`, Rust); ein Zähler (`"6"`); eine feste Zahl von Versionen oder für immer (Rust) für die alte | 5.4 |
| ZS56 | **Eine einzelne Datei ohne Paket nimmt die neueste Edition.** Scheitert sie an einer neuen Regel, nennt die Meldung `lyric fix --edition` und `--edition 5` | Neues lernt man an kleinen Beispielen | Die alte Edition als Vorgabe für Einzeldateien | 5.4 |

*Die Zielversionen dieser Zeile (Layout-Zusage, `bits`, `userdata` in 5.3; Wegfall von `@Layout(C)` und Fehler bei fehlendem `userdata` mit Edition 5.4; `FixedList` in 5.5) hat der Maintainer am 2026-12-24 bestätigt (OP2).*

**Vor dem Bau zu beweisen:** zwei Editionen in einem Programm, mit Sichten und Zeigern über die Grenze (ZS47).

## V10 — `std` als Paket: **entschieden** (2026-09-29)

| # | Regel | Vorbild |
|---|---|---|
| D1 | **`std` wird mit der Toolchain ausgeliefert und mit ihr versioniert**; Root `std` reserviert | Go, Rust |
| D2 | `std` ist Quelle (L7), in den Cache des Nutzers kompiliert; C-Schicht `liblyr.a` (L9); „fünf Module je Bau parsen" trifft den Cache | — |
| D3 | `std.prelude` (I8) ist ein gewöhnliches Modul | Rust |
| D4 | `std` darf **Compiler-Intrinsics** nutzen, die Nutzerpakete nicht sehen — gebunden an den Paketnamen | Rust `core`/`#[lang]` |
| D5 | Umfang und Ringe (Bibliotheks-Umkehr): Bereich 10 | — |

## Review 2026-10-05 — Nachträge beim Bauen (M4–M8a)

Entscheidungen des Maintainers aus der Durchsicht der offenen Punkte vor dem Abschluss von M8a.
Die Kennungen sind die des Reviews; „Betrifft“ nennt, was die Zeile ändert oder schärft. Wo eine
ältere Zeile dieses Dokuments dem widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| M7-1 | **Wurzelmodul**: `src/lib.lyr` ist das Modul `<paket>` — die eine Ausnahme von M1; ein Modul `<paket>.lib` gibt es nicht. `import geo { Circle }`. `lib.lyr` und `main.lyr` dürfen nebeneinander stehen | V1 M1, V8 B2, V3 I4 |
| M7-2 | **Witness-Sichtbarkeit**: eine Methode im Typrumpf, die eine Interface-Anforderung erfüllt, muss mindestens so sichtbar **geschrieben** sein wie die Konformanz (das Engere von Typ und Interface), sonst ein Fehler mit Hinweis. Im Konformanz-Block bleibt ein Wort verboten (S5) | V2 S4, S5 |
| M7-3 | Verborgenes nimmt an der Auflösung nicht teil. Scheitert sie und hätte ein verborgener Kandidat gepasst, nennt eine **Note** Name, Sichtbarkeit und Modul — für Überladungen, Extension-Methoden und eigene Member gleich (M12) | V2 S1 |
| M7-4 | **S2 in allgemeiner Form**: keine Deklaration ist sichtbarer als die Typen ihrer Signatur, auf jeder Stufe (`internal fn take(t: PrivateType)` ist ein Fehler) | V2 S2 |
| M6-30 | **Feld gegen Funktion**: in einer Methode meint ein Aufruf `name(…)` ein gleichnamiges Feld nur, wenn es aufrufbar ist; sonst sucht die Auflösung nach außen weiter. Ohne Aufruf meint der Name das Feld. Locals und Parameter verdecken weiter ganz | V6 |
| M7-11 | I8 präzisiert: die Warnung beim Verdecken eines Prelude-Namens gilt Deklarationen auf Modulebene und Importen. Locals und Parameter verdecken still; wo es beißt, erklärt eine Note den Fehler (wie K4) | V3 I8, V6 K6 |
| M8a-11 | Module, aus denen das Prelude Namen nimmt (`std.core`, `std.collections`), sind in jedem Modul sichtbar, samt ihren Blöcken | V3 I8 |
| M8a-3 | **Konstanten generischer Typen**: `static let` in einem generischen Typ oder Block darf die Typparameter nennen; es gibt eine Konstante je Instanz. Der Initialisierer ist ein **konstanter Ausdruck** — Literale, `null`, leere Literale, andere Konstanten (auch `T.zero` unter einem Constraint), Struct-Initializer aus solchen — und wird je Instanz gefaltet. Es gibt keine Laufzeit-Initialisierung und damit keine Reihenfolge; ein Aufruf im Initialisierer ist ein Fehler. Reichere Ausdrücke kommen mit `comptime` (09). *Runde 2026-12-20: die Konstante je Instanz schreibt sich `const` (03 KW4), ihr Initialisierer ist jeder Ausdruck, den der Interpreter ausführt (09 KW19), und der Aufruf ist dort kein Fehler mehr; die Sonderregel für ein `static let` im generischen Typ (konstanter Ausdruck, kein Aufruf) entfällt, Entscheidung 2026-12-23 unter „`static let` im generischen Typ“ unten* | V5 G2 |
| M7-6 | **Paketzyklen sind ein Fehler**, gemeldet mit dem Weg (`app -> geo -> app`) | V7 |
| M7-7 | **Ein Repository, ein Paket**: ein Paket aus Git liegt an der Wurzel seines Repositorys und nennt keine Pfad-Abhängigkeit. Mehrere Pakete je Repository kommen mit Workspaces (P9) wieder | V7 P8, P9 |
| M7-8 | **`lyric update` hebt auf den neuesten Tag der Linie** (nie über die Major), schreibt Manifest und Lock; `lyric update <paket>` hebt eines. Branches holt es neu, ein `rev` bleibt | V7 P4 |
| M7-9 | **`--locked`**: der Bau nimmt genau das Lock und scheitert, wenn Manifest und Lock nicht zusammenpassen. Ohne das Flag schreibt er das Lock fort | V7 P5 |
| M7-10 | **Git-URLs werden normalisiert**: `.git` und ein Schrägstrich am Ende fallen weg, Schema und Hostname werden klein. Verglichen, gecacht und ins Lock geschrieben wird diese Form. `https` und `ssh` für dasselbe Repository bleiben zwei Quellen | V7 P2 |
| M7-12 | Paketnamen folgen `^[a-z][a-z0-9_]*$`. `pub import` re-exportiert nur `pub`. MVS zählt die Anforderungen jeder gelesenen Version (kein Pruning). `include` und `exclude` zusammen ergeben „include ohne exclude“, die Muster sind an der Paketwurzel verankert. Ein Tag, dessen Version nicht die des Manifests ist, wird verweigert | V1 M3, V3 I4, V7 P4, 11 P8 |

## Review 2026-10-12 — die offenen Punkte aus M9a

| # | Entscheidung | Betrifft |
|---|---|---|
| D6 | **Der pfadlose Kopf `module;` ist der Ort der Modul-Attribute** (bestätigt, M9a S7): M2 strich den Kopf mit Pfad, 09 B3/T7 wollen `@When` am Modulkopf; `@When(cond) module;` steht vor der ersten Deklaration und nennt keinen Namen, `module a.b;` bleibt `RES0008`. Spec 04 §2 Regel 2 und 01 Regel 4 | M2; 09 A6 |

## Review 2026-10-28 — C-Bibliotheken einbinden (M14b)

Entscheidungen des Maintainers („alle Empfehlungen“) aus der Analyse, wie ein Paket eine C-Bibliothek
einbindet. Die volle Fassung mit Vergleich und Verworfenem steht in 11, „Review 2026-10-28“; hier nur, was
B5 schärft.

| # | Entscheidung | Betrifft |
|---|---|---|
| E1 | **Vorgebaute Archive** sind die Form, die B5 „`lib.a` je Ziel“ nennt: `[native] archives = ["native/lib/libz.a"]`, Dateien des Paketinhalts, gelinkt über ihren Pfad — nicht über eine Suche (`-L` + `-l`) | V8 B5 |
| E2 | **„Je Ziel“ heißt je Tripel**: `[native.<tripel>]` neben `[native.<os>]`, geschichtet `[native]` → OS → Tripel | V8 B5; 11 P4 |
| E3 | ~~**Nur statisch**~~ — **ersetzt durch E3′** (unten, am selben Tag): ein Paket bringt auch dynamische Bibliotheken mit | V8 B5 |
| N1 | **Fremder C-Quelltext ohne Lyric-Paket**: `[native.vendor]` holt einen Quellbaum aus Git oder von einer URL mit Hash, gehalten im Lock wie eine Abhängigkeit (P5), aber **kein Paket** — er hat keine Module und kein Manifest; die Pfade des nativen Teils nennen ihn `@name/…`. Das `-sys`-Muster (ein Paket je C-Bibliothek) bleibt der Weg, sie zu teilen; P3 gilt ihm: zwei Pakete, die denselben Baum übersetzen, definieren seine Symbole zweimal | V7 P5, V8 B5 |
| N2 | **Bindungen aus dem Header** sind ein Modulraum des Pakets wie `gen/` (11 BS6): `bindings = [{ header = "…", module = "rl" }]` ist das Modul `<paket>.rl`; ein Modul gleichen Pfads unter `src/` ist ein Fehler (K3) | V1 M1, V6 K3 |
| N8 | **Die Header eines Pakets** (`include`) und seine Bindungsmodule sehen die Pakete, die es direkt als Abhängigkeit nennen — transitiv nicht (P6) | V7 P6 |

### Nachtrag 2026-10-28 — E3′, die dynamische Bibliothek eines Pakets

E3 war ohne den häufigsten Fall entschieden: ein SDK (SDL3 unter Windows) bringt eine DLL mit Importbibliothek,
viele Bibliotheken gibt es nur als `.so`/`.dylib` (gefunden über lyriclang/lyric#585). Der Maintainer hat E3′
nach Empfehlung entschieden; die volle Fassung steht in 11, „Nachtrag 2026-10-28 — E3′“.

| # | Entscheidung | Betrifft |
|---|---|---|
| E3′ | **Ein Paket bringt dynamische Bibliotheken mit**: `[native.<os/tripel>] dylibs = […]`, Dateien des Paketinhalts oder eines Quellbaums, über ihren Pfad gelinkt und vom Bau neben jedes Binary des Programms gelegt. B5 „`lib.a` je Ziel“ bleibt die erste Wahl, ist aber nicht mehr die einzige | V8 B5 |

## Nachtrag 2026-11-03 — Erweiterungen reisen mit `pub import`

Aus 10 P2/P3 (die Operationen eines Werts stehen als Erweiterungen im Fachmodul, das Prelude reicht `std.string`
weiter):

| # | Entscheidung | Betrifft |
|---|---|---|
| S5′ | Eine **inhärente** Erweiterung aus einem anderen Modul als dem ihres Typs ist sichtbar, wo **ihr Modul importiert** ist (so schon gebaut) **oder wo ein `pub import` es weiterreicht** — wie ein Name: wer `pub import a.b { x }` schreibt, reicht auch `a.b`s Erweiterungen weiter. Das Prelude reicht so `std.string` weiter. Zwei gleichnamige Erweiterungen aus verschiedenen sichtbaren Modulen an einer Stelle sind ein Fehler, der beide nennt. Konformanzen bleiben global (S5) | S5, I1 |

## Runde 2026-12-20 — Konstanten: Sichtbarkeit, Reihenfolge, Selbstimport (Lyric 5.3)

Aus der Runde „Konstanten und Wertparameter“ (Maintainer, 2026-12-20; die Bindungsart steht in
03 KW1–KW11). Hier steht, was ein Modul angeht. Wo eine ältere Zeile dieses Dokuments
widerspricht, gilt die Zeile hier; V5 G2 und M8a-3 sind im selben Zug angepasst.

| # | Regel | Begründung | Vorbild |
|---|---|---|---|
| KW12 | **Eine `const` hat die Sichtbarkeit jedes Mitglieds** (`pub const`, `internal` als Default, `private`; V2 S0, S4 für Interfaces). **Es gibt keine Reihenfolge der Initialisierung**: eine `const` darf eine später deklarierte nennen, auch aus einem anderen Modul. Ein Kreis ist ein Übersetzungsfehler, der den Kreis nennt. Eine `const` liest kein `let` und kein `static let` (03 KW2) | Nichts geschieht zur Laufzeit, anders als bei Modul-`let` und `var` (V5 G2). Die Regel hängt an der Deklaration | — |
| KW13 | **Der Wert einer `pub const` gehört zum Fingerabdruck ihres Moduls**: zum Schnittstellen-Abdruck, den ein Importeur sieht, und zum Abdruck des Baus (11 W11, 01 R1). Eine geänderte Zahl macht die Importeure neu prüfbar | Der Wert kann in einem fremden Modul in einem Typ stehen (`T[maxSides]`): die Instanz ändert sich mit ihm. Vorgabe an das inkrementelle Frontend und den Build-Cache aus 5.2 | — |
| KW14 | **Ein Modul darf sich selbst importieren**, mit denselben Regeln wie jeder Import (V3): qualifiziert (`import q.geo.shapes;`) und mit Alias (`import q.geo.shapes as me;`). Eigene Namen sind damit qualifiziert nennbar, auch eine `const` im Muster (08 KW18). Der **selektive** Selbstimport ist **mit Umbenennung erlaubt** (`import q.geo.shapes { limit as lim };`: ein eigener Name unter einem zweiten Namen, I2); **ohne** `as` stößt er mit den eigenen Namen zusammen (K3, `LYR-RES0001`) und bleibt ein Fehler (Entscheidung 2026-12-23). Die Warnung für unbenutzte Importe (I5) gilt wie sonst. Heute ist jeder Selbstimport `LYR-RES0005` (Importkreis); die Regel nimmt ihn aus dem Kreis aus | Kein neues Wort; dieselbe Schreibweise wie von außen (M1); löst auch die Verdeckung durch lokale Namen (K4) | Haskell (immer qualifizierbar), Rust `self::`; nicht Go |

**Verworfen**: ein eigenes Wort für das eigene Modul (`self`, `this`) und der volle Pfad als immer
sichtbarer Name — beides ein zweiter Weg neben M1.

**Angepasst im selben Zug.**

- **V5 G2** nimmt `const` aus: „Modul-`let`/`var` eager beim Programmstart …“ gilt für Bindungen der
  Laufzeit; eine `const` hat keine Reihenfolge (KW12).
- **M8a-3** (Konstanten generischer Typen): die Konstante je Instanz ist seit dieser Runde eine
  `const` im Typ (03 KW4), ihr Initialisierer ein beliebiger Ausdruck des Interpreters (09 KW19)
  und nicht mehr auf Literale und Struct-Initializer beschränkt; die Fehlermeldung, die auf eine
  `static fn` verweist (`LYR-SEM0169`), gilt für `const` nicht. Was M8a-3 für ein **`static let`**
  im generischen Typ sagt, entfällt (Entscheidung 2026-12-23 unten).

**Befund zum selektiven Selbstimport** (verlangt vorab; gemessen mit `lyric` 5.1.1 an einem Paket
`q` mit `src/geo/shapes.lyr`, das `import q.geo.shapes …;` und `pub let limit: int = 12;` enthält):

| Schreibweise im Modul `q.geo.shapes` | 5.1.1 | Welche Regel |
|---|---|---|
| `import q.geo.shapes;` | `LYR-RES0005` Importkreis `q.geo.shapes -> q.geo.shapes` | Die Kreiserkennung läuft auf den Importen eines Moduls und kennt keine Ausnahme für das Modul selbst (`Resolver.DetectImportCycles`) |
| `import q.geo.shapes as me;` | dieselbe | dieselbe |
| `import q.geo.shapes { limit };` | `LYR-RES0005` **und** `LYR-RES0001` „'limit' is already declared in this module“ | Der zweite Fehler ist K3: Top-Level-Name und Import teilen einen Namensraum, die Kollision ist ein Fehler. Er bleibt, wenn der Kreis fällt |
| `import q.geo.shapes { limit as lim };` | nur `LYR-RES0005` | **Keine** vorhandene Regel lehnt es ab: I2 erlaubt das Rename, `lim` kollidiert mit nichts (K3). Fällt `LYR-RES0005` für Selbstimporte, wäre diese Form gültig |

**Entschieden (2026-12-23): der selektive Selbstimport mit Umbenennung gilt.** `import q.geo.shapes
{ limit as lim };` im Modul `q.geo.shapes` ist ein gültiger Import eines eigenen Namens unter einem
zweiten Namen (I2, K3); ein ungenutzter Alias wird nach I5 gemeldet. **Ohne** `as` bleibt der
Namenskonflikt nach K3 (`LYR-RES0001`). KW14 ist entsprechend gefasst. Damit stimmt K18 der Runde für
beide Formen: die Form ohne Rename ist ein Fehler, die mit Rename ist gültig, sobald der Selbstimport
aus dem Kreis (`LYR-RES0005`) ausgenommen ist.

**`static let` im generischen Typ (M8a-3): entschieden (2026-12-23).** Die Sonderregel von M8a-3
für ein `static let` in einem generischen Typ — ein konstanter Ausdruck und kein Aufruf
(`LYR-SEM0169`, gemessen: `struct Box<T> { static let k: int = f(); }`; im nicht generischen
`struct Plain { static let k: int = f(); }` nimmt 5.1.1 den Aufruf an und setzt beim Start) —
**entfällt**. Ein `static let` im generischen Typ unterliegt denselben Regeln wie sonst (03 KW4:
beim Start gesetzt, darf Referenzen halten); die Meldung `LYR-SEM0169` entfällt für diesen Fall. Die
Konstante je Instanz ist die `const` (03 KW4).

---

**Bereich 7 ist damit vollständig entschieden** (V1–V10, 2026-09-29).
