# 09 — Metaprogrammierung: Attribute, `comptime`, Synthese

Lebendes Dokument des Bereichs 9 — vor Bereich 8 (Syntax) behandelt, weil hier noch
Schlüsselwörter entstehen können. Fragen A1–A12, je **entschieden** oder **offen**. Basis:
`04-abstraktion.md` D7 (Synthese über die Konformanzliste, *vorläufig bis hier*),
`07-module.md` M7c (kein `@Entry`, *vorläufig bis hier*), V4 (keine Bedingungskompilierung für
Tests), `01-laufzeit.md` L7 (IR interpretierbar als Tür — der `comptime`-Runner ist ein Kunde).

**Die 4.x-Prämisse „Attribute beschreiben und tun nichts" ist für 5 nicht übernommen**
(Maintainer, 2026-09-29). Sie wird hier neu entschieden.

## Bestandsaufnahme Lyric 4

Aus `../metaprogrammierung.md` (37 Fragen), Guide 15, `design/macros.md`,
`design/conformance-synthesis.md`:

- **Attribute**: ein Attribut *ist* ein Struct; die Platzierung entscheidet über
  Marker-Konformanzen `OnModule`/`OnType`/`OnFunction` (Elternkette erbt); Positionsform
  `WithArg<T>`; Gruppe `@[A, B(…)]`; Werte: Literale, Unit-Variante, benannter `let`. **Inert**
  — Abschnitt 11 des Formats ist „skippable". Das einzige compilergelesene Attribut ist
  `@Deprecated` (mit `until`, durchgesetzt seit 2.13 — der STATUS-Posten dazu ist eine Leiche);
  `@Test` liest der **Runner**, nach bloßem Namen — ein eigenes `struct Test :: [OnFunction]`
  wird ausgeführt. Attributierte Funktionen überleben DCE. Ziele: Top-Level-Fn, Struct, Class,
  Enum, Modulkopf; **Member nur `@Deprecated`**; nicht auf Interface, Global, Alias, `extend`,
  Parameter, Variante (mit Parser-Rauschen). `OnMethod` ist exportierte, wirkungslose Vokabel;
  `@NonExhaustive` verspricht eine Regel, die niemand prüft und niemand trägt.
  **Attributnamen sind unqualifiziert** — zwei `Tag` aus zwei Modulen kollidieren in der
  Host-API (dokumentiert).
- **`comptime e`**: gebaut, in `main`; wertet zur Compile-Zeit über den VM-Runner aus
  (`fib(30)` → Konstante, `fib` verschwindet). Ergebnis nur Skalar/String (kein Array, Struct,
  Enum — `SEM0100`); kein Zugriff auf Locals; Panik/Budget/Capability → `CT0002` ohne inneren
  Frame; `check` wertet nicht aus, `check --emit` schon. Zwei Begriffe von „Wert zur
  Compile-Zeit" (Attributwert vs `comptime`-Ergebnis), die sich nicht decken.
- **Es gibt nicht**: Konformanz-Synthese (Entwurf liegt), `embed()`, Enum-Reflexion,
  Doc-Tests (Rohmaterial: `///`-Bindung im Parser, Guide-Snippets werden kompiliert),
  Warnungsunterdrückung, `lyrfix`, Attribut-Vervollständigung im LSP, Laufzeitreflexion
  (bewusst), Makrosystem (bewusst), Bedingungskompilierung.

## A1 — Was ein Attribut ist und darf: **entschieden** (2026-09-29) — drei Arten, ein Wort

| Art | Was `@Name` tut | Wer liest es | Beispiele | Vorbild |
|---|---|---|---|---|
| **1 · Daten** | nichts — annotiert mit Werten für Host, Werkzeuge, Makros | Host, `lyric api`, Runner, Makros | `@Route { path = "/x" }`, SDK-Marker | Lyric 4, C#, Java |
| **2 · Compiler-Anweisung** | ändert, was der Compiler tut — **geschlossene Liste** in `std.core`, je mit Vertrag in der Spec (A11) | der Compiler | `@Deprecated{until, replacement}`, `@Test`, `@Inline`, `@MustUse`, `@NonExhaustive`, `@callerExpr` | Rust `#[inline]`, Swift |
| **3 · Makroanwendung** | erweitert die Deklaration um erzeugten Code (A8) | Compile-Zeit-Interpreter | `@Builder`, `@Retry(3)` | Rust Attribut-Makros, Swift attached macros |

| # | Regel |
|---|---|
| T1 | **Ein Name, eine Art** — die Spec nennt bei jedem Attribut seine Art |
| T2 | Art 2 ist geschlossen; Nutzer definieren Art 1 und 3; was eine Compiler-Anweisung bräuchte, ist ein Makro |
| T3 | Deklarationsform unterscheidet 1 und 3 (A2): Daten-Attribut = Struct mit Zielmarker; Makro-Attribut = `macro` mit Deklarationsparameter |
| T4 | **Kein `!` an Attributen**; Sichtbarkeit der Expansion über Editor-Anzeige und `lyric expand` (Rust: `#[derive]` und `#[serde]` sehen gleich aus, die Doku sagt es) |
| T5 | **Ein Attribut ändert nie Code, der es nicht trägt** — Hygiene auf Deklarationsebene (Swift) |
| T6 | Art-2-Attribute sind **identitätsgebunden** (A3): `std.test.Test`, nicht „irgendein `Test`" (der Runner-Befund) |
| T7 | Attribute an **allen** Deklarationen (Top-Level, Member, Parameter, Variante, Interface, Alias, `extend`, Modul); der Zielmarker sagt je Attribut, wo es sitzen darf |

Die 4.x-Sätze „Attribute tun nichts" und „nur `@Deprecated` ist compilergelesen" fallen —
ersetzt durch „jedes Attribut hat eine deklarierte Art".

**`comptime` und Makros — die Trennregel** (Maintainer-Nachfrage): beides existiert, auf
demselben Interpreter. `comptime` für **Werte** (Tabellen, geprüfte Konstanten) und **Rumpfcode,
der von Typinformation abhängt** (`comptime for (f in fields(Self))`, `comptime if`) — lesbar,
weil man normalen Code liest, der entfaltet wird; **Makros** für **Deklarationen** (Builder-Typ,
`extend`-Block), **Umwickeln** (`@Retry`) und **Syntax lesen** (`sql!("…")`). „Alles über
Makros" verworfen: die `ToJson`-Schleife als `quote`-Konstruktion wäre die Unlesbarkeit, die an
`comptime` stört, an jeder Stelle statt an manchen. (Nim: `static:`/`when` + `macro`)

## A2 — Deklarationsform, Ziele, Argumente: **entschieden** (2026-09-29)

| # | Regel | Vorbild |
|---|---|---|
| F1 | **Daten-Attribut** = Struct mit Zielmarker (4.x). Marker vollständig: `OnModule`, `OnType`, `OnFunction`, `OnMethod`, `OnField`, `OnParameter`, `OnVariant`, `OnInterface`, `OnAlias`, `OnExtend` — und eine **Hierarchie** über die Elternkette (Maintainer): **`OnAny`** (alles), `OnDecl` (jede benannte Deklaration), `OnTopLevel`, `OnTypeLike` (Struct, Klasse, Enum, Interface, Alias), `OnMember` (Methode, Feld, `static let`, Variante), `OnCallable` (Funktion, Methode). Ein Attribut nennt den kleinsten passenden Marker; kein `OnAll`-Synonym | Lyric 4 |
| F2 | **Makro-Attribut** = `macro` mit typisiertem Deklarationsparameter (A8); der Parametertyp ist der Zielmarker | Nim, Swift |
| F3 | **Compiler-Anweisung** in `std.core` deklariert wie Art 1, vom Compiler an der Identität erkannt; Nutzer legen keine an | — |
| F4 | **Argumente**: benannte Felder `@Route { path = "/x" }`, Positionsform `@Retry(3)`; Werte sind **`comptime`-Ausdrücke** (Literale, `let`s, Unit-Varianten, berechnete) — ein Begriff von „Wert zur Compile-Zeit" (schließt L5) | — |
| F5 | Gruppe `@[A, B(…), C { … }]` bleibt Normalform des Formatters | Lyric 4 |

## A3 — Identität: **entschieden** (2026-09-29)

Ein Attribut ist über seinen **vollen Pfad** identifiziert (`std.test.Test`) — im Format, in der
Host-API, im Runner; zwei `Tag` aus zwei Modulen sind zwei Attribute (schließt L1/L2). Art-2-
Attribute erkennt der Compiler an der Identität, nicht am Namen: ein eigenes `struct Test` ist
Daten, kein Test.

## A4 — `comptime`: Umfang: **entschieden** (2026-09-29)

| # | Regel | Vorbild |
|---|---|---|
| Q1 | **Ergebnistypen**: jeder Werttyp (Skalare, Strings, Arrays, Structs, Enums, Tupel, `?T`, **`Box<T>` — Nachtrag Bereich 10 M2**, damit rekursive AST-Enums `comptime`-Werte sind); **keine Referenzen** (Klassen, Closures, Koroutinen) — ein Heap-Objekt des Interpreters wird keine Konstante (4.x: nur Skalar/String) | Zig |
| Q2 | **Formen**: `comptime expr`, `comptime { … }` (Block, letzter Ausdruck ist der Wert), `comptime if` (**beide Zweige typgeprüft**, einer emittiert — nicht Zigs Überraschung), `comptime for (x in werte)` (Entfaltung über einen `comptime`-Wert) | Zig `inline for` |
| Q3 | **Reiner Code**: Funktionen rufen (laufen dann zur Compile-Zeit), Werte bauen, `std.meta`; **kein I/O, Netz, Zeit, Zufall** — Übersetzungsfehler an der Stelle | Zig |
| Q4 | **`embed("pfad")`**: Datei relativ zum Modul, innerhalb des Pakets, als `uint8[]`/`string` — die einzige Compile-Zeit-I/O; Build hängt von der Datei ab (Cache) | Zig `@embedFile`, Rust `include_bytes!` |
| Q5 | **Budget mit Zahl** je Auswertung, im Manifest konfigurierbar; Meldung nennt Limit und Stelle | Zig |
| Q6 | Panik im `comptime`-Code = Übersetzungsfehler **mit innerem Backtrace** (4.x: ohne) | Rust const eval |
| Q7 | **Determinismus**: dieselbe Eingabe, dasselbe Ergebnis auf jeder Plattform (Q3, L10); `target.os`/`target.arch` sind `comptime`-Konstanten (A6) | Zig |
| Q8 | **`lyric check` wertet aus** — der Interpreter ist Teil des Compilers, nicht der VM (4.x: `check` grün, `build` rot); im Editor gilt Q5 strenger | rust-analyzer |
| Q9 | Makro-Rümpfe laufen unter denselben Regeln | — |

## A5 — Synthese: **entschieden** (2026-09-29) — die Synthese gehört dem Interface

**Die Konformanzliste ist das `derive`.** Ein Interface schreibt seine Member als
`comptime`-Default-Rümpfe generisch über `Self` (`comptime for (f, i) in fields(Self) { … }`);
`struct Point :: [ToJson] { … }` bekommt sie, eine eigene Implementierung ersetzt sie (D7).
**Kein `@derive(X)`** (Rust braucht es, weil Trait und Synthese dort getrennte Dinge sind) und
**kein `@ToJson`** (ein Makro mit dem Namen des Interfaces kollidierte in K3's einem Namensraum;
Rusts Makro-Namensraum wird nicht übernommen). D7 ist damit begründet, nicht geerbt.

- `Equatable`, `Hashable`, `Ordered`, `Clone`, `Default` wandern als Interfaces mit
  `comptime`-Defaults nach `std.core`; **fest im Compiler** bleibt nur, was keine Bibliothek
  schreiben kann: `Debug` für alles automatisch, `Identity` (Adresse).
- **Attribut-Makros** (Art 3) sind für Codeerzeugung, die **keine Konformanz** ist — `@Builder`,
  `@Retry(3)`, `@Route { … }` (Art 1) — in der normalen `@[…]`-Liste; die Art steht in der
  Deklaration, nicht in der Schreibweise.
- Synthese für ein **fremdes** Interface (Rusts `serde_derive`-Fall): ein Attribut-Makro mit
  eigenem Namen (`@JsonVia`), das `extend P :: [ToJson] { … }` erzeugt — erlaubt, Nebenweg.

## A6 — Bedingungskompilierung: **entschieden** (2026-09-29)

| # | Regel | Vorbild |
|---|---|---|
| B1 | **Im Rumpf**: `comptime if (target.os == .Windows) { … }` — beide Zweige typgeprüft (Q2) | Zig |
| B2 | **Auf Deklarationen**: Art-2-Attribut **`@When(cond)`** — emittiert nur unter der Bedingung; der inaktive Zweig wird typgeprüft, soweit die Plattform es erlaubt (ein `extern "C"` auf eine Windows-API: bis zur Signatur) | Rust `#[cfg]` (prüft inaktiven Code nicht) — die Überraschung „der Linux-Zweig hatte einen Tippfehler" gibt es bei uns nicht |
| B3 | **Kein Dateisuffix-Mechanismus**; ein Modul je Plattform ist `@When` am Modulkopf | Go's `_windows.go` verworfen: unsichtbar im Text |
| B4 | Bedingungen sind `comptime`-Ausdrücke über `target` (`os`, `arch`, `pointerWidth`), Manifest-Features (Tür, V7 P9) und Profil (`profile.debug`) | — |

## A7 — Typinformation zur Compile-Zeit: **entschieden** (2026-09-29)

| # | Regel | Vorbild |
|---|---|---|
| R1 | **`std.meta`** liefert Typinformation als `comptime`-Werte: `fields(T)` (Name, Typ, Sichtbarkeit, Attribute, Index), `variants(E)`, `members(T)`, `conformances(T)`, `typeName(T)`, `isStruct/isClass/isEnum(T)` | Zig `@typeInfo`, Nim |
| R2 | **Feldzugriff über Info** `this.[f]` (Arbeitsnotation) — statisch je Entfaltung gelöst | Zig `@field` |
| R3 | **Nur über bekannte Typen** (`fields(Self)`, `fields(T)` monomorphisiert); keine Reflexion über Objekte — Compile-Zeit, nicht Laufzeit | Zig |
| R4 | **Attribute sind Teil der Info** (`f.attributes` → Art-1-Daten): Nutzer steuern Synthese je Feld ohne Makro (`@Serialize { name = "id" }`) | serde, Swift `CodingKeys` |
| R5 | **Enum-Reflexion zur Laufzeit ist Synthese**: `E.variants()`, `E.fromName(s): ?E`, `e.name()` als `comptime`-generierte Member eines `std.core`-Interfaces, das ein Enum auf Anfrage konformiert. *M9a S11: `VariantName.name()` für jedes Enum, `Variants :: [VariantName]` mit `all()` und `fromName(s)` für Enums aus Einheitsvarianten — `all`, weil `variants` im Default die Frage selbst ist* | Rust `strum`, Swift `CaseIterable` |
| R6 | `typeName<T>()` als gefaltete Konstante *(seit 2026-12-24 daneben `qualifiedTypeName<T>()`, `typeId<T>()` und `typeIdOf(value)`, Nachtrag unten; die Aussage „keine allgemeine Laufzeitreflexion“ bleibt)*; `Debug` (D7); **keine allgemeine Laufzeitreflexion** — Deskriptoren (V4) tragen Identität, keine Feldnamen; Feldnamen zur Laufzeit sind eine zur Compile-Zeit synthetisierte Tabelle | — |
| R7 | **Sichtbarkeit gilt auch für Typinformation**: private Member nur im deklarierenden Paket sichtbar (V2) — ein fremdes `ToJson` sieht nur `pub`, das Interface im selben Paket alles | strenger als Rust |

## A8 — Der Mechanismus: **entschieden** (2026-09-29) — die ganze Leiter, Sprosse 5

„`comptime` *oder* Makros" war falsch gestellt: ein Makrosystem nach Nims Modell ist
**`comptime` plus drei Dinge** (AST-Typen als Werte, `quote`/Einfügung, Aufrufformen) auf
demselben Compile-Zeit-Interpreter (L7). Entschieden: **alle fünf Sprossen für 5.0.**

| Sprosse | Was | Kostet |
|---|---|---|
| 1 | `comptime`-Werte und -Blöcke mit allen Werttypen, `comptime if`/`for` in Rümpfen (A4) | den Interpreter (vorhanden) |
| 2 | **Typinformation zur Compile-Zeit**, `comptime for` über Felder/Varianten (A7) — der Hybrid: Nutzer sieht Konformanz/Attribut, `comptime` steht in der Bibliothek | Typinfo-API |
| 3 | **`@callerExpr`** u. Verwandte (Quelltext des Arguments, Zeile, Datei als Parameterwert) — deckt `assert`/`expect`/Logging ohne Makro | compilergelesenes Attribut (C# `CallerArgumentExpression`, Zig `@src()`) |
| 4 | **`inline`-Funktionen mit nicht-lokalem `return`** — Blöcke, die wie Keywords wirken (`forEach { if (…) return }`) | eine Funktionseigenschaft (Kotlin) |
| **5** | **Makros**: Compile-Zeit-Funktionen über typisierten Syntaxbäumen (`std.syntax`: `Expr`, `Block`, `Ident`, `StructDecl` …), Ausgabe über **`quote { … }` mit `#{…}`-Einfügung, hygienisch**; **drei feste Aufrufformen** — Deklaration (`@derive(ToJson) struct …`, das Attribut *ist* die Anwendung), Ausdruck/Statement (`sql!("…")`, `retry!(3) { … }`), Block (Trailing-Lambda als `Block`-Argument); das Makro sieht Syntax **und auf Anfrage Typen** (`typeOf(expr)`, `fields(T)` — was Rust-proc-macros fehlt); Fehler zeigen auf `quote`-Stelle und Aufrufstelle; `lyric expand` zeigt erzeugten Code | AST als **stabile öffentliche API** (eigenes Spec-Kapitel), Hygiene, Expansionswerkzeug im Editor |

**Grenze: T1, nicht T3.** Ein Makro gibt existierenden Formen neue Bedeutung (Elixir, Julia,
Rust, Nim); es erzeugt Deklarationen, Ausdrücke, Statements — **keine neuen Grammatikformen**
(keine Keywords, keine Statement-Shapes, keine Operatoren). Erweiterbare Grammatik (Racket —
funktioniert nur durch Syntaxlosigkeit; Seed7, Fortress †, Perl-Source-Filter) verlangt, dass
jedes Werkzeug die Erweiterungen ausführt, um eine Datei zu lesen, und Grammatiken komponieren
nicht. C-Makros (Textersetzung: keine Typen, kein Scope, keine Hygiene) verworfen.

**Syntax** (Makrodeklaration, `quote`, Einfügung, `!`/`@`, `inline`) — **Bereich 8**.

## A9 — Doc-Tests: **entschieden** (2026-09-29)

**`///`-Codeblöcke werden von `lyric test` ausgeführt**, als `@Test`s mit generiertem Namen;
Zaunmarken ` ```lyr no_run ` (nur kompilieren) und ` ```lyr ignore `. Ein Beispiel, das nicht
läuft, ist eine Lüge. Korpus ★W4: kein zweiter Mechanismus — es *ist* ein `@Test`, den der
Runner aus dem Kommentar baut. (Rust)

## A10 — Warnungsunterdrückung: **entschieden** (2026-09-29)

**Art-2-Attribut `@Allow(code)`** an Deklaration oder Modul, plus **Paketliste im Manifest**
(`[lints] allow = […]`) — zwei Orte, ein Mechanismus (das Manifest ist „das Attribut am
Paket"). Keine Quelltext-Direktive (Kommentare tun nichts). Ein `@Allow`, das nichts
unterdrückt, warnt selbst (Clippy). Korpus W10 beantwortet.

**Nachtrag 2026-10-22 / 2026-11-27 (Maintainer, 07 D6):** Mit der Wiedereinführung des pfadlosen Modulkopfs `module;` als Ort der Modul-Attribute (07 D6) stehen `@Allow`, `@Warn` und `@Deny` sowohl an einer Deklaration als auch am Modulkopf `module;` (dort mit Dateiumfang inklusive voranstehender `//!`-Kommentare und Importe), sowie im Paket (`[lints]`) und auf der Kommandozeile. Mehrere `@Allow`/`@Warn`/`@Deny`-Attribute lassen sich am Modulkopf wie an einer Deklaration stapeln (`@Allow("a") @Allow("b") module;`). Eine kommentarbasierte Direktive bleibt verworfen.

## A11 — Die compilergelesenen Attribute (Art 2): **entschieden** (2026-09-29)

| Attribut | Vertrag |
|---|---|
| `@Deprecated { message, until, replacement }` | Warnung am Aufruf; `until` als Ratchet (4.x); **`replacement`** speist `lyric fix` (Bereich 11) |
| `@Test`, `@Bench` | Wurzeln unter `lyric test`/`lyric bench` (V4); identitätsgebunden (A3) |
| `@AlwaysInline`, `@NoInline`, `@Cold` | **Hinweise** an den C-Compiler (`always_inline`, `noinline`, `cold`), kein Versprechen; das 4.x-„documented No" fällt — es ist eine Zeile C, kein Interpreter-Budget. **Nicht** das Schlüsselwort `inline` (Semantik: nicht-lokales `return`, keine Closure — Y1) |
| `@MustUse` | Warnung bei verworfenem Rückgabewert (Funktionen; Typen wie `Result`, `Task`) |
| `@NonExhaustive` | Enum/`sealed`-Interface: `match` außerhalb des Pakets braucht `_` — die Regel, die 4.x versprach und nie prüfte |
| `@callerExpr(param)`, `@callerLine`, `@callerFile` | Quelltext/Position des Arguments als Parameterdefault (A8 Sprosse 3) |
| `@When(cond)` | Bedingungskompilierung (A6) |
| `@Multiversion { … }`, `@TargetFeature { … }` | Fassungen je Befehlssatz und eine Funktion für einen Befehlssatz (SM11, SM12; Runde 2026-12-20). `simd.nativeLanes<T>()` beantwortet der Compiler selbst, je Fassung; eine Fassung zählt für `const` wie eine Instanz (10 SM15, 2026-12-23) |
| `@NoGc` | Funktion (und Interface-Member): sie und alles Aufgerufene berühren den GC-Heap nicht; öffentlich ausgeschrieben, im Paket abgeleitet (01 ZS32; seit 2026-12-23, 5.4) |
| `@Interrupt("TIM2")` | Funktion ohne Parameter, ohne Wurf, ohne Warten und `@NoGc`; trägt sie in die Vektortabelle des Chips ein (10 ZS35; 5.5) |
| `@Panic` | genau eine Funktion im Programm, nie in einer Bibliothek: `@NoGc`, wirft nicht, kehrt nie zurück; ersetzt die Vorgabe des Schalters `panic` (01 ZS36; 5.5) |
| `@Packed`, `@Align(n)` | am Struct: ohne Lücken bzw. auf `n` Byte ausgerichtet; ein gepacktes Feld ist lesbar und schreibbar, nicht ausleihbar (11 ZS29; 5.3) |
| `@Parallel` | am **Parameter** eines Funktionstyps (`@Parallel body: fn(…) -> void`): die Lambda, die dort steht, läuft parallel und wird dem Prüfer aus 03 (J2, J3) unterworfen; der Funktionstyp bleibt gewöhnlich. Ruft eine Funktion den Parameter in einem parallelen Rumpf auf, ohne dass er das Attribut trägt, schlägt der Compiler es vor. Die Funktionen in `std.thread` (10) und `parallelMap` tragen es; `Thread.spawn` und `pool.spawn` nicht (Runde 2026-12-24, Lyric 5.3; für `parallelMap` **(E)**: Warnung in 5.3, Fehler ab Edition `"5.4"`) |
| `@Float { .reassociate, .fuse, .reciprocal, .exact }` | **an der Funktion** (nicht an Block oder Rechnung): erlaubt dem Compiler, in dem eigenen Text der Funktion samt ihrer Lambdas umzuordnen, `a * b + c` zu verschmelzen, durch den Kehrwert zu multiplizieren; `.exact` nimmt die Funktion von der Vorgabe des Profils (`fastMath`) aus. Aufgerufene Funktionen rechnen nach ihrem eigenen Attribut. Nie eine Annahme „kein NaN“. Vertrag: 01, Nachtrag „Gleitkomma-Erlaubnisse“ (GK1–GK4, 2026-12-24, 5.3) |
| `@Allow(code)` | Unterdrückung (A10) |
| `@Export("c_name")` | C-ABI-Export (B6, Bereich 11) |
| `@Entry` | **nein** — M7c bestätigt: `main` ist der Name, das Artefakt wählt das Modul |

## A12 — Generierter Code und Werkzeuge: **entschieden** (2026-09-29)

Quellgeneratoren (`lyrbind`, Schema→`.lyr`) bleiben **Werkzeuge im Bau**, schreiben nach
`gen/` — sichtbar, versionierbar, debuggbar; `build.lyr` (Bereich 11) ruft sie. Makros (A8) für
das, was *im* Programm entsteht; Generatoren für das, was aus *fremden* Beschreibungen kommt.

## Review 2026-10-12 — die offenen Punkte aus M9a S1–S9 und S12a

Entscheidungen des Maintainers („alle Empfehlungen“) zu den offenen Punkten, die M9a S1–S9 und
S12a gesammelt haben (D1–D8 des Berichts; D1 steht in 10, D6 in 07). „Betrifft“ und Uhr wie in
den anderen Bereichen; wo eine ältere Zeile dieses Dokuments dem widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| D2 | **Die Familie fragt mit dem Modul des Konformers.** Die Defaults von `Equatable`, `Hashable`, `Ordered`, `TotalOrder` und `Clone` in `std.core` sehen jedes Feld des Konformers, auch interne und private — so, wie das Provisorium es tat. R7 gilt für jedes andere Interface, auch eines in `std`: ein fremdes `ToJson` sieht `pub`. Verworfen: R7 auch für die Familie (ein privates Feld bliebe beim Vergleich still unberücksichtigt — ein falsches `==` ohne Meldung); eine Sichtbarkeits-Erklärung am Typ (`@Visible(...)`, ein zweiter Mechanismus) | A5, A7 R7; Spec 11 §4 Regel 10 |
| D3 | **Der generische Konformer** (bestätigt): `struct Pair<T> :: [Equatable]` ist `extend<T :: [Equatable]> Pair<T> :: [Equatable]` (05 §14 Regel 4); `Synthesis` schreibt auf dem Lyric-5-Pfad nur noch diesen Kopf, der leere Block nimmt das Default. Für jedes andere Interface gelten die Constraints, die `T` geschrieben hat | A5; 05 §14 Regel 4 |
| D4 | **Ein Initialisierer über Infos** — eine Form, Bereich 8: `T { comptime for (f in fields<T>()) [f] = e }` und `[f] = e` setzen das Feld, das die Runde nennt, `e` gegen den Feldtyp geprüft; die gesetzten Felder sind die geschriebenen (die Fehler des geschriebenen Initialisierers). Dazu **`comptime if (c) a else b` als Wert**, und **ein `comptime if`, das eine Runde entscheidet, prüft nur den gewählten Zweig** (gegen A4/S3: der andere nennt, was dieser Feldtyp nicht hat — `clone()` eines `@Shared`-Feldes). Verworfen: Felder ohne `var` über Infos schreibbar machen (ein Loch im Wertmodell); `comptime for` als Ausdruck (keine Anwendung) | A5, A7 R2; Spec 11 §4 Regeln 8–9, 08 §2 Regel 6 |
| D5 | **Variante und Nutzlast per Info** — Formen, Bereich 8: `comptime for (v in variants<E>())` mit `e is v` (ein `bool` des Laufs), `E.[v]` (Einheitsvariante), `E.[v](…)`/`E.[v] { … }` (Nutzlast, über `comptime for (p in v.payload)` auch per Info), `e.[v, p]` (das Nutzlastfeld; eine andere Variante ist eine Panik). Die Enum-Synthese der Familie und S11s Reflexion (R5) schreiben sich damit in `std.core`. Verworfen: `e.[v, p]` nur syntaktisch unter `if (e is v)` erlauben (ein `match`-Arm-Narrowing für Infos — Rust/Swift haben es nur für Muster; die Panik ist die Regel, die `?T`s `!` auch hat) | A5, A7 R5; Spec 11 §4 Regel 7 |
| D7 | **Transzendente libm-Funktionen zur Compile-Zeit**: eine Implementierung (ein musl- oder CORE-MATH-Port) in Laufzeit und C#, bitgleich — dann ist auch die Laufzeit plattformgleich (Q7). **Erledigt M10 S12**: musl 1.2.5 in `runtime/third_party/musl-math/` unter dem Präfix `lyr_` (ohne FMA, ohne Kontraktion, auf jedem Tier-1-Ziel) und als Zeile-für-Zeile-Port `Lyric.Frontend/Ir/Interp/Libm.cs` mit generierten Tabellen; `LibmTests` läuft eine Million Werte je Funktion durch beide, bitgleich; `comptime exp(1.0)` ist die Antwort des Programms | Q7, Q3; 10 Z2 |
| D8 | **Eine Modulbindung wird nur ausgewertet, wo ihr Global erreicht wird** (Streichen vor dem Auswerten); heute wertet jeder Bau jede Stelle in `std` aus (S1 Lesart 2, 30–50 ms je Bau für die zwei CRC-Tabellen, wachsend). **Gebaut: M9a S12b** (die Hebe-Senkung läuft von den Wurzeln des Programms und den Stellen außerhalb von Bindungen zu den berührten Globals, deren Initialisierer der Reihe nach; hello baut ~70 ms schneller). Verworfen: std's Werte zwischen Bauten cachen (ein zweiter Cache neben dem Objekt-Cache) | A4, Q5; Spec 11 §2 |
| S10 | **`Default` bleibt beim Compiler** (Nachtrag beim Bauen): `default()` baut `Self` aus den Defaults der Feldtypen und den geschriebenen Feld-Defaults, und keine Form nennt den Typ eines Feldes oder dessen Default (`f.type` in Typposition ist M9b). *In S10 hieß der Grund „ein statisches Member deklariert nur“; S11 hob das auf (03 Review 2026-10-12), die Form fehlt weiter.* A5s Liste der fünf ist damit `Equatable`, `Hashable`, `Ordered`, `TotalOrder`, `Clone`; fest im Compiler: `Default`, `Display`, `Debug`, `Identity` | A5; Spec 05 §14 Regel 1 |
| S10 | **`std.meta`s Fragen und Structs stehen in `std.core`** (Nachtrag beim Bauen): die Familie fragt `fields<Self>()`, und `std.core` importiert nichts (ein Zyklus ist `RES0005`); `std.meta` re-exportiert sie (`pub import std.core { … }`), die Schreibweise `import std.meta { fields }` bleibt | A7 R1; 10 B2 |

## Review 2026-10-19 — vor dem Plan für M12a

| # | Entscheidung | Betrifft |
|---|---|---|
| A11 | **`@Warn(name)` und `@Deny(name)` neben `@Allow(name)`**: die drei Ebenen eines Lints an einer Deklaration oder am Modulkopf `module;` (07 D6; mehrfach stapelbar ohne `LYR-SEM0068`), ein Mechanismus mit `[lints]` und `-A`/`-W`/`-D` (11 W7 L1, das sie schon nannte); jedes nimmt Name, Gruppe oder Nummer | A10, A11 |


## Review 2026-11-10 — die offenen Punkte aus M17 S5 und S6

Entscheidungen des Maintainers („alle nach Empfehlung“) zu dem, was die Lesung der Spec gegen
die Bereiche in M17 S5 und S6 fand. Die Kennung ist die der Liste im Plan (13, Nachtrag
2026-11-10); „Betrifft“ nennt die Zeile, die sich ändert; die Uhr steht in der Zeile. Wo eine
ältere Zeile dieses Dokuments widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| A9 | **`@MustUse` steht an `spawn`, nicht am Typ `Task`** — die Spec folgt dem Gebauten: ein verworfener `Task` aus `spawn` warnt, dazu der Lint `unused-task`; ein `Task` aus einem Feld oder einer Sammlung zu verwerfen ist kein Fehler des Aufrufers | A11 |
| B1 | **`embed` gibt `uint8[]`** (Q4 nannte auch `string`): `string.fromUtf8(embed(p))` sagt, dass der Text UTF-8 sein muss, und wirft, wo er es nicht ist. Eine zweite Form ist eine Tür nach 5.0 | Q4 |
| B2 | **Attribute werden einzeln gelesen** (R1 und 10 M1 nannten `FieldInfo.attributes` und eine Liste): `attribute<A>(f)`, `variantAttribute`, `memberAttribute`, `parameterAttribute`, `typeAttribute` decken jeden Fall, den std und die Beispiele haben. Eine Liste ist eine Tür nach 5.0 | R1 |
| B5 | **Ein `Type` von std.meta steht nicht an einer Typposition eines `quote`** (10 M1): ein Makro schreibt den Typ als Text (`std.syntax`). Tür nach 5.0 | A7 |
| C1 | **`@SeesConformer` ist entschieden** — der Befund des Maintainers in der Durchsicht nach M10 (Punkt 6, „W10“), gebaut in b67bb3c6 (2026-10-15), hier nachgetragen: die Defaults eines so markierten Interfaces fragen mit dem Modul des Konformers und sehen jedes seiner Felder (Spec 11 §1 Regel 15, §4 Regel 10). Das ersetzt für diese Interfaces die Absage an den Opt-in in D2: std.core's Familie und `Encode`/`Decode` mussten private Felder sehen, und vorher stand dafür eine Liste von Namen im Compiler | D2 |
| C2 | **Die übrigen Punkte der Durchsicht nach M10**, mit dem Maintainer entschieden und gebaut, hier nachgetragen (Spec 11 §4 zitiert sie): **W6** jeder Leser fragt die Variable seiner eigenen Schleife (`attribute`, `variantAttribute`, `memberAttribute`; 99608a6d); **W9** ein `FieldInfo` sagt `kind` und `hasDefault` (7ad1bacf); **X2** die Felder einer Nutzlast-Variante nehmen ihre Defaults wie die eines Structs (ce8c45c9); **X3** ein Member wird über seine Info gerufen, `e.[m](…)` und `T.[m](…)` (913b683f); **X4** `members<T>()` mit `kind` und `parameters`, `parameterAttribute` (0b42ad20); **X5** der Typ eines Felds über seine Info, `T.[f]` (d12f00a7) | R1, A7 |

## Runde 2026-12-20 — `const`: Auswertung, Lint, Instanzen (Lyric 5.3)

Aus der Runde „Konstanten und Wertparameter“ (Maintainer, 2026-12-20; die Bindungsart steht in 03
KW1–KW11, Modulregeln in 07 KW12–KW14, Wort und Grammatik in 08 KW15–KW18). Hier steht, wie der
Initialisierer einer `const` ausgewertet wird. Wo eine ältere Zeile dieses Dokuments widerspricht,
gilt die Zeile hier.

| # | Regel | Begründung | Vorbild |
|---|---|---|---|
| KW19 | **Der ganze Initialisierer einer `const` läuft zur Übersetzungszeit**, ohne geschriebenes `comptime`. Jede Funktion darf vorkommen, die der Interpreter ausführen kann (A4: reiner Code, Q3); es gibt keine Markierung an Funktionen. Das Ergebnis ist ein `comptime`-Wert (Q1: jeder Werttyp, keine Referenz). Was sich nicht auswerten lässt — I/O, ein Heap-Objekt als Ergebnis, ein Aufruf, den der Interpreter nicht kennt, das Budget (Q5) —, ist ein Übersetzungsfehler an der `const`-Zeile; eine Panik ebenso, mit innerem Backtrace (Q6) | Ein Begriff von „Wert zur Compile-Zeit“ (A2 F4). Kein zweiter, engerer Begriff, keine zweite Art von Funktion | Zig; nicht Rusts `const fn` |
| KW20 | **`let x = comptime e` bleibt.** Ein **Lint** (Warnung, mit Quickfix) schlägt `const` vor, wenn der ganze Initialisierer eines unveränderlichen Modul-`let` ein `comptime`-Ausdruck ist | `comptime` bindet als Präfix enger als erwartet: `let a = comptime 10 / (3 - 3);` rechnet nur die `10` vorab und bricht erst beim Programmstart ab (gemessen mit 5.1.1: `LYR-RT0001` vor der ersten Zeile von `main`; `comptime (10 / (3 - 3))` meldet `LYR-CT0001` beim Übersetzen). `const` hat die Falle nicht | — |
| KW21 | **`comptime assert(bedingung, "text")`** (Grammatik 08 KW17) wertet die Bedingung **je Instanz** aus, wie `comptime if` und `comptime for` im generischen Rumpf (A4 Q2, A7 R3). Die Meldung zeigt den Text, die Werte der beteiligten Parameter und die Stelle, die die Instanz verlangt | `comptime if`/`comptime for` laufen im generischen Rumpf schon je Instanz; ein Rumpf wird einmal geprüft (03), die Bedingung braucht die Werte | C++ `static_assert`, Zig `@compileError` |

**Verworfen.**

| Weg | Warum nicht |
|---|---|
| `const x = comptime e` als Pflichtform | sagt dasselbe zweimal und hat die Präfix-Falle (KW20) |
| Markierte Funktionen (`const fn`) | eine zweite Art von Funktion; die halbe Standardbibliothek müsste markiert werden |
| Eine Teilmenge des Interpreters für `const` | ein zweiter, engerer Begriff von „Wert zur Compile-Zeit“ (KW19) |

**Befund zu KW19 (gemessen mit 5.1.1, Teil der offenen Fragen unten).** `comptime int.max` und
`comptime float.fromBits(0x7FF0000000000000)` rechnen (die Konstanten `Float.infinity` und `nan`
der Standardbibliothek sind so geschrieben). `comptime sizeOf<int>()` ist ein Fehler — `sizeOf` ist
nach 10 B3 eine Funktion, die das C beantwortet (der Interpreter kennt das Layout des Ziels nicht,
13 S12d) —, aber in einer generischen Funktion (`comptime sizeOf<T>()`) meldet 5.1.1
`LYR-ICE0002` „type argument 0 is not concrete“, einen Compilerfehler statt einer Meldung an der
Stelle. Eine `const n = sizeOf<T>();` träfe dasselbe; KW19 verlangt dafür einen Übersetzungsfehler
an der `const`-Zeile, nicht einen ICE.

**`const` in einem Block einer generischen Funktion: entschieden (2026-12-23).** Sie gilt **je
Instanz**; nennt der Initialisierer weder Typ- noch Wertparameter, wird sie **einmal** gerechnet. Die
Runde hatte „naheliegend: ja, wie `comptime if`“ notiert; das Design stützte das schon so:

- Ein generischer Rumpf wird **einmal** geprüft (03, Kopf; T19) und je Instanz gesenkt.
- `comptime if` prüft **beide** Zweige einmal im generischen Rumpf (A4 Q2) und **emittiert einen**
  je Instanz (A6 B1); wo es eine Runde über Infos entscheidet, prüft es je Entfaltung nur den
  gewählten Zweig (09 D4, 13 P5: „je Instanz entfaltet und geprüft“).
- `comptime for` über `fields(T)` entfaltet je Instanz (A7 R3); `std.meta` gibt „Typinformation als
  Konstanten je Instanz“ (13, Nachtrag 2026-10-13, Plan für M9b).
- Eine Konstante je Instanz gibt es für den generischen Typ schon (07 M8a-3: „eine Konstante je
  Instanz“, je Instanz gefaltet).
- Gemessen (5.1.1): `let n = comptime typeName<T>();` in `fn probe<T>()` ergibt `int8` für
  `probe<int8>()` und `P` für `probe<P>()` — ein `comptime`-Ausdruck, der `T` nennt, ist je Instanz
  gerechnet; `comptime if (isStruct<T>())` wählt je Instanz den Zweig.

Entschieden ist damit: je Instanz (KW21 setzt es für `comptime assert` schon so); nennt der
Initialisierer **keinen** Typ- oder Wertparameter, ist er je Instanz gleich und wird einmal gerechnet
und geteilt — eine Panik wird dann einmal gemeldet, nicht je Instanz, sonst ist es eine Optimierung
ohne sichtbare Wirkung. **Entschieden 2026-12-23 (O19)** ist die Folge für 03 KW9: nennt der Initialisierer einen
**Wertparameter** (`const n = N * 2;`), rechnet die Normalform ihn mit (`T[n]` gleicht `T[N + N]`);
nennt er eine Funktion (`const n = f(N);`), ist der Wert im generischen Rumpf unbekannt, und `n` ist
ein Baustein, der nur sich selbst gleicht; es gibt keinen Beweiser.

## Runde 2026-12-20 (2) — SIMD: `@Multiversion` und `@TargetFeature` (Lyric 5.3)

Aus der Runde „SIMD“ (Maintainer, 2026-12-20; Kennungen **SM1–SM19**, V*n* der Runde = SM*n*;
`std.simd` in 10, Typregeln in 03, Laufzeit in 01, Profilfelder in 11). Beide Attribute sind Art 2
(A1: vom Compiler an der Identität erkannt, geschlossene Liste in `std.core`, A3) und stehen in der
Liste A11.

| # | Regel | Begründung | Vorbild |
|---|---|---|---|
| SM11 | **Laufzeitauswahl in zwei Schichten.** Normalfall: **`@Multiversion { .avx2, .avx512 }`** an der Funktion — der Compiler erzeugt eine Fassung je genanntem Befehlssatz, die Basis und den Verteiler, der beim Start (01 SM13) wählt. Darunter **`@TargetFeature { … }`** an einer Funktion und die Abfrage `simd.supports(…)`. In eine Fassung kommen generische Funktionen und alles aus `std.simd`; **gewöhnliche Funktionen nur mit eigenem `@Multiversion`** | Eine Quelle, kein Fehler beim Verteilen von Hand | Highway |
| SM12 | **Eine Funktion mit `@TargetFeature` ist nur aufrufbar** aus einer Funktion mit demselben Befehlssatz oder hinter `simd.supports`; sonst Übersetzungsfehler | Kein „ungültiger Befehl“ auf alten CPUs. **Vorversuch** (nur übersetzt, `zig` 0.16.0): der C-Compiler setzt eine `target`-Funktion nicht in einen Aufrufer ein, der den Befehlssatz nicht hat, und lehnt `always_inline` dort ab; die Umkehrung setzt ein | Rust `target_feature` |

**Angepasst im selben Zug.** Die Liste A11 (Art 2) nennt `@Multiversion` und `@TargetFeature` (je
Vertrag: SM11, SM12). **Offen** *(seit 2026-12-24 entschieden: `@Align` an einem Ladevorgang entfällt, SC3 **(E)**, Nachtrag „Hinweise im Code“ unten)*: `@Align` an einem Ladevorgang (10 SM8) ist in
keinem Bereich als Art-2-Attribut vereinbart; `@Float { .reassociate }` (01 SM10) hat seit 2026-12-24 seinen Vertrag (01, Nachtrag „Gleitkomma-Erlaubnisse“; Zeile in A11) (`@Align(n)` am Struct ist seit 2026-12-23 vereinbart, 11 ZS29; **entschieden am 2026-12-24 (OP3): ein Attribut `@Align(n)` für Struct und Puffer**; die Frage nach dem Namen von SM8 ist damit beantwortet) — die Runde nennt sie, ihr Vertrag (Ziele, Wirkung
je Funktion, Ablehnung) steht aus. **Vorversuch** zu `@Float`: ein Block oder eine Funktion kann
`reassociate`, `contract` und `reciprocal` einzeln erlauben (`#pragma clang fp …`), die Erlaubnis
hängt an den Operationen und bleibt nach dem Einsetzen; für „kein NaN“ und „kein Vorzeichen der Null“
gibt es keine einzelne Erlaubnis, nur alles zusammen (`float_control(precise, off)`).


## Review 2026-12-23 — Attribute des Neuaufrisses und der Wegfall von `@Layout(C)` am Struct

Aus dem Neuaufriss von Speicher, Zeigern und Bare Metal (Maintainer, 2026-12-23; Kennungen ZS, siehe
03). Fünf Attribute kommen in die Liste A11 (Art 2, vom Compiler an der Identität erkannt, A3); ihr
Vertrag steht in der Zeile der Liste und in den genannten Bereichen. `@Layout(C)` entfällt am Struct
(11 ZS28); am Enum bleibt die Angabe des Ganzzahltyps (`@Layout(uint8)`). Eine Tür bleibt zu: ein
eigenes Attribut für die Aufrufkonvention gibt es nicht, die Sprache kennt nur `"C"` (11 ZS31).

| # | Regel | Begründung | Verworfen | Ab |
|---|---|---|---|---|
| ZS29 | **`@Packed` und `@Align(n)` stehen am Struct**; gepackte Felder und einzelne Bits sind lesbar und schreibbar, nicht ausleihbar (kein `&h.size`, keine Sicht, kein Zeiger-Argument ohne `unsafe`) | Ein Mechanismus für C, Dateiformate und Register; C legt die Lage der Bits nicht fest | — | 5.3 |
| ZS32 (Attribut) | **`@NoGc`**: der Vertrag steht in 01 ZS32; am Interface gilt er für alle Implementierungen; der Compiler leitet ihn im Paket ab und meldet bei einem Widerspruch die Aufrufkette | Bei Aufrufen über ein Interface kennt der Aufrufer die Implementierung nicht; das Versprechen muss dort stehen, wo der Aufruf geprüft wird | — | 5.4 |


## Nachtrag 2026-12-24 — Reflexion: Typnamen, Typ-ID, Doc-Kommentare (Lyric 5.3)

Entschieden vom Maintainer am 2026-12-24 (Kennungen RF1–RF5; Belege: Versuche mit `lyric` 5.1.1
am selben Tag). **Entschieden, Ziel 5.3, nicht gebaut.** **(E)** = mit der Empfehlung vorgelegt,
vom Maintainer nicht einzeln bestätigt. Es bleibt bei R3 und R6: keine allgemeine Reflexion zur
Laufzeit, Fragen an Typen beantwortet der Compiler; neu ist nur eine Identität und ein Name. Der
Typtest gegen `T` (RF4) steht in 03.

```lyric
class Services {
    var byType: Map<TypeId, Any>,

    pub mut fn add<T :: [Any]>(service: T): void { this.byType[typeId<T>()] = service; }

    pub fn get<T :: [Any]>(): ?T {
        if (let found = this.byType[typeId<T>()]) {
            if (found is T) { return found; }
        }
        return null;
    }
}

comptime for (f in fields<Options>()) {
    if (let d = attribute<Doc>(f)) { println(f"{f.name}: {d.text}"); }
}
```

| # | Regel | Begründung | Ab |
|---|---|---|---|
| RF1 | **`typeName<T>()` bleibt der kurze Name; dazu kommt `qualifiedTypeName<T>()`** (Name vorläufig) mit Modul an jedem genannten Typ, auch in Typargumenten (`std.collections.List<app.physics.Position>`). Ersetzt die frühere Absicht eines modulqualifizierten `typeName` (B10; im Design nicht gefunden, die Runde nennt sie so). In die Doku von `typeName` kommt, dass er nicht eindeutig ist | `std.codec` gibt `typeName` an jedes Format weiter; eine Änderung könnte still alte Daten unlesbar machen. Gemessen (5.1.1): `typeName` gibt `Position`, `Holder<Position>`, `List<Holder<int32>>`, `?Position`, `int[]`, `(int, string)`, `fn(int) -> string`, ein Alias `Meters` gibt `int`; zwei gleichnamige Typen sind nicht zu unterscheiden (lyric#852). Je Paket gibt es genau eine Version im Programm (07 P3), also ist Modul + Name eindeutig | 5.3 |
| RF2 | **Die Typ-ID ist ein eigener, undurchsichtiger Typ `TypeId`**, `typeId<T>()`, gültig nur im laufenden Programm: vergleichbar, als Schlüssel benutzbar, ausgegeben als Name mit Modul; keine Zahl nach außen. Zum Speichern nimmt man einen selbst festgelegten Namen oder `qualifiedTypeName`. **(E)** Ein Alias ist derselbe Typ und hat dieselbe ID; **(E)** jede Instanz eines generischen Typs hat ihre eigene; **(E)** der Vergleich geht auch in `comptime` | Niemand schreibt sie aus Versehen in Dateien; nie zwei Typen mit derselben ID; die Umsetzung bleibt frei | 5.3 |
| RF3 | **`typeIdOf(value)` gibt die Typ-ID eines Werts**: bei einem Interface-Wert die des Inhalts, sonst die des statischen Typs. **(E)** Ein optionaler Wert muss erst ausgepackt sein; **(E)** es bleibt bei der ID, keine Reflexion über Felder oder Methoden zur Laufzeit (R3, R6). Die Doku nennt `is`/`match` als normalen Weg | Ohne sie fände man zu einem Wert den Eintrag seiner Typ-ID nicht; der Wert trägt den Verweis auf seinen Typ schon (jedes Heap-Objekt zeigt auf einen Deskriptor mit `name` und Konformanzen, `runtime/include/lyr/types.h`) | 5.3 |
| RF5 | **Ein Doc-Kommentar ist ein Attribut `Doc { text }`** in `std.core`, gelesen mit den vorhandenen Funktionen (`attribute<Doc>(f)`, `variantAttribute<Doc>(v)`, `memberAttribute`, `parameterAttribute`, `typeAttribute<T, Doc>()`). **(E)** `@Doc("…")` von Hand ist verboten; **(E)** der Text steht ohne `///`, sonst unverändert; **(E)** lesbar, wo man auch die Deklaration nennen darf (R7); **(E)** ins Programm kommt nur gelesener Text; **(E)** eine Änderung am Kommentar prüft auch die lesenden Module neu | Kein zweiter Mechanismus, geht überall, wo Attribute gelesen werden | 5.3 |

**Schon früher entschieden (2026-12-20)**, hier nur genannt: `attribute<A>(f)` und `E.[v]` auch
außerhalb von `Self`, je Instanz (lyric#859); Dateien nur über `embed` (Q4, B1).

**Für den Bau.** Die Gleichheit der ID darf nicht nur an der Adresse des Deskriptors hängen, wenn
zwei getrennt gebaute Bibliotheken in einem Prozess liegen (`types.h`, Kommentar zu
`lyr_iface_find`); zu klären beim Bau. Ein Typ ohne Objekte (Interface, `int[]`, Tupel) braucht für
`typeId<T>()` auch eine Identität. Der Hash einer Typ-ID darf je Lauf verschieden sein. Ob
`qualifiedTypeName` mit Typargumenten, Funktionstypen und Wertparametern (03 KW11) eindeutig ist und
denselben Schlüssel wie die Instanz trägt, ist zu prüfen. Der Abdruck eines Moduls (Strang F) muss
Doc-Kommentare enthalten, sobald ein anderes Modul sie liest. Vorgeschlagener Schnitt: M1
`qualifiedTypeName`, `TypeId`, `typeId`, `typeIdOf` (lyric#852); M2 `attribute<A>(f)` und `E.[v]`
außerhalb von `Self`, `Doc` (lyric#859); M3 Typtest gegen `T` mit Schranke, `T :: [Any]`
(lyric#851).


## Nachtrag 2026-12-24 — Hinweise im Code: keine neuen (Lyric 5.3)

Aus der Runde „Bauschalter und Hinweise“ (Maintainer, 2026-12-24; Kennung SC3; die Schalter stehen
in 11). **Entschieden, Ziel 5.3, nicht gebaut.** **(E)** = mit der Empfehlung vorgelegt, vom
Maintainer nicht einzeln bestätigt.

| # | Regel | Begründung | Verworfen | Ab |
|---|---|---|---|---|
| SC3 | **Keine neuen Hinweise an den Compiler.** Es bleiben `@AlwaysInline`, `@NoInline`, `@Cold` (A11) und, schon entschieden, `@Align(n)` am Struct (11 ZS29), `@Float` (01 GK1–GK4), `@Multiversion`, `@TargetFeature` (SM11, SM12). **(E)** `@Align` an einem Ladevorgang (10 SM8) entfällt mit. Ersetzt die Zeile „Im Code“ vom 2026-12-20. Tür: `likely`/`unlikely` | Einzeln brachten sie in der Messung nichts; ungeprüfte Versprechen rechnen still falsch | `assume`, `@NoAlias`, `@Unroll`, `@Vectorize` | 5.3 |

**Gemessen** (Windows, laute Maschine, `zig cc` -O2, dieselbe Schleife wie in 01, Nachtrag
„Die Länge eines Arrays einmal vor der Schleife laden“; Zeit je Fassung, Bestwert aus 4): wie heute
306 bis 417 ms; nur `@NoAlias` (`restrict`) 371 bis 413 ms; nur `assume(n <= Länge)` 379 bis
461 ms; `@NoAlias` und `assume` zusammen 64 bis 86 ms; Schleife 8-fach aufgerollt (`@Unroll`) 303 bis
353 ms; `@Vectorize` 325 bis 351 ms, `clang` meldet „not vectorized“. Die Länge einmal zu laden
(01 SC4) brachte in C **ohne die GC-Abfrage der Schleife** (`LYR_LOOP_POLL`) dasselbe ohne Hinweis und ohne eine Prüfung zu verlieren; **mit** der Abfrage je Durchlauf brachte es allein nichts. Seit lyric#959 (OP11, Lyric 5.2) läuft eine solche Zählschleife im Release-Profil in Blöcken von 1024 Durchläufen mit der Abfrage je Block und liest die Länge einmal davor (01, „Gebaut“): die Testschleife braucht 0,17 der Zeit, alle Indexprüfungen bleiben. Die Messung dieser Zeilen ließ die Abfrage ebenfalls weg; SC3 bleibt entschieden.

---

**Bereich 9 ist damit vollständig entschieden** (A1–A12, 2026-09-29).
