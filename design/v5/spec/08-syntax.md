# 08 — Syntax und Ergonomie

Lebendes Dokument des Bereichs 8 — der **Sammelpunkt**: jede Schreibweise, die die Bereiche
1–7 und 9 als „Arbeitsnotation, Syntax Bereich 8" markiert haben, fällt hier. Fragen Y1–Y12, je
**entschieden** oder **offen**. Basis: `docs/Grammar.md` (4.x) und alle Spec-Dokumente 00–07, 09.

## Bestandsaufnahme Lyric 4

Aus `docs/Grammar.md`, `../operatoren.md` (46 Fragen), `../funktionen.md` (49),
`../enums-patterns.md` (45), `../strings.md` (48):

- **Vokabular**: 28 reservierte Wörter (`module import as pub static struct class enum
  interface extend fn mut let var params if else while do for in match break continue return
  yield resume defer try catch throw true false null this`), kontextuell `type`, `opaque`,
  `extern`, `throws`, `comptime` (dazu seit 2026-12-23 `unsafe`, `keep`, `bits`, `union`, `at`, `userdata`, ZS57); Builtin-Typnamen sind Bezeichner.
- **Deklarationen**: `fn name<T :: [I]>(p: T = d): R throws E { }`; `struct`/`class`/`enum`/
  `interface` mit `:: [Konformanzen]`; Felder ohne Modifikator, Member mit `,` getrennt;
  Enum-Varianten, Methoden nach `;`; `extend T :: [I] { }`; `type`/`opaque type`; `extern`.
- **Ausdrücke**: 16 Präzedenzstufen; `as` auf Stufe 3 (über `*`); `..`/`..=` als Operator-
  stufe, obwohl kein Wert; `??` rechtsassoziativ; **Zuweisung ist ein Ausdruck** (Wert = neuer
  Wert des Ziels, `a = b = 3`, `if (f = true)` kompiliert kommentarlos); `++`/`--` als Ausdruck,
  `++x;` als Statement abgelehnt; `if (c) a else b` nur mit `Expr`-Seiten (`if (c) { 1 } else
  { 2 }` als Wert: fünf Diagnosen); `match` als Ausdruck mit Value-Block-Armen; `throw` als
  Ausdruck; kein allgemeiner Block-Ausdruck; `comptime e` Präfix; Lambdas: Paren
  `(n: int) => …`, bare `x => …`, Trailing `run { it * 2 }` mit implizitem `it` — die letzten
  zwei stehen in keinem Guide-Kapitel; Trailing-Block mit `;` hat keinen Tail; kein `throws`,
  kein Default, kein `params`, keine Rekursion, keine lokale `fn`; `this`/`break`/Feldzugriff
  im Lambda sind ICEs, `yield` eine Laufzeitpanik; Methodenwert `obj.method` in vier
  Schreibweisen vier Fehler; `a < b < c` ist ein Typfehler ohne Hinweis.
- **Statements**: `;`-terminiert; `if (…) { }` mit Pflichtklammern und Pflichtblöcken; `while`,
  `do … while`, `for (x in xs)`, `for (i in a..b)`; `if let`/`while let`/`let … else`; Labels
  `L: while`; `break`/`continue` ohne Wert; `defer` Block oder Ausdruck; `try { } catch (e: T) { }`.
- **Patterns**: Literale (negative im Parser, nicht in der Grammatik), Ranges, Or, Bindung,
  `_`, Varianten `Sig.Red`/`Red(x)`, Feld-Patterns mit Test, Tupel, Arrays mit Rest; **ein
  bloßer Name ist Variante, wenn der Scrutinee-Typ eine hat, sonst Bindung** — ungeschrieben,
  typgerichtet, und **ein vertippter Variantenname wird still ein Catch-all** (`Yelow =>`);
  Typargumente im Pattern-Pfad versprochen, nicht geparst; unerreichbarer Arm normiert „kein
  Fehler".
- **Literale**: Ganzzahl mit `_`, Hex/Bin/Okt, Suffixe; Float mit Exponent; `char` — ein
  astrales Zeichen ist nur als Escape schreibbar (Lexer zählt UTF-16); `\xNN` ist ein
  Code-Punkt, kein Byte; Strings mit `+`/`*`; **f-Strings mit zwei Formatsprachen** (Zahlen:
  .NET-Spec oder Breite; `char`/`bool`/`string`: nur Breite — `{s:>8}` paniert); keine Raw-,
  keine Mehrzeilen-, keine Byte-Strings; `///`-Doku gebunden.
- **Format**: `lyric fmt` schreibt die eine Form; 4 Spaces; `@[…]` Normalform.

## Y1 — Vokabular: **entschieden** (2026-09-29)

**Prinzip**: reserviert nur, wo sonst ein Bezeichner stehen könnte; kontextuell, wo keiner
stehen kann. `quote {` und `comptime {` sähen aus wie ein Trailing-Lambda-Aufruf → reserviert.

| | Wörter |
|---|---|
| **Reserviert** (31) | `import as pub internal private static struct class enum interface extend fn mut let var if else while do for in is match loop break continue return yield defer using try catch throw quote comptime true false null this` |
| **Entfällt** | `module` (M2), `resume` (N2: `co.next()`), `params` (→ `...`), `opaque` (T15) |
| **Kontextuell** | `type`, `throws`, `extern`, `sealed` (vor `interface`), `by` (Konformanzliste), `with` (nach Ausdruck), `inline` (vor `fn`), `macro` (vor Namen), `const` (vor einem Namen in einer Deklaration und in einer Parameterliste; Runde 2026-12-20, KW15), `unsafe` (vor einem Block und vor `fn`; es stand hier unter „Bewusst nicht“, 11 X4 hat es eingeführt, ZS57), `keep` (nur in einer Parameterliste, ZS40), `bits` und `union` (nur am Anfang einer Deklaration, ZS43, ZS30), `at` (nur in einer `bits`-Deklaration), `userdata` (nur vor einem Parametertyp eines `extern "C"`-Funktionstyps, ZS44) |
| **Builtin-Typnamen** (Bezeichner, nicht deklarierbar, K5) | `int uint float int8…int64 uint8…uint64 float32 float64 bool char string void never Self` |
| **Bibliothek, keine Wörter** | `wait`, `await`, `spawn`, `select`, `panic`, `assert`, `new`, `main`, `it` |
| **Bewusst nicht** | `async`/`await`, `where`, `override`/`abstract`/`super`/`virtual`, `impl`, `switch`/`case`/`goto`/`finally`, `ref`, `inout`, `params` |

*Prüfung 2026-10-07 (N2e):* die Zählung „31“ war falsch — die Liste nennt 39. **`loop`** und
**`using`** hat die Spec kontextuell entschieden (07 §1 Regel 1: ein Wort nur vor seinem `{`;
06 §7: nur vor `let`/`var`; je mit Fall) — sie stehen weiter in der Liste, gelten aber als
kontextuell. **`quote`** und **`comptime`** werden mit M9a reserviert, wenn ihre Formen kommen
(`comptime e` ist bis dahin ein kontextuelles Präfix). **`module`** und **`params`** sind in Lyric 5
Namen; an ihrer alten Stelle liest der Parser sie noch, um sie abzulehnen (`LYR-RES0008`,
`LYR-SEM0024`).

**Zeichen statt Wörter** (Maintainer): **`&x: T` + Aufruf `&x`** statt `inout` — das Zeichen am
Parameter, nicht am Typ (geändert 2026-09-30, vorher `x: &T`; Begründung in 03 T12; Präfix-`&`
war frei) · **`nums: int...`** statt `params` (Java/Go) · **`throws [A, B]`** — die Liste in
eckigen Klammern, **wie jede andere Mehrfachliste** (`:: [I, J]`, `@[A, B]`, `<T :: [I]>`); **`::`
bleibt** (keine `:`-Form für Konformanzen/Constraints). Verworfen: `f()?` für `try` (Zeichen an
`?.` vergeben), `!` für `never`, Zig-`E!T`, Nim-`*` für Export.

**`inline fn`** (Semantik: Lambda-Argumente eingesetzt, keine Closure, nicht-lokales `return`;
Kotlin) ist **nicht** der Optimierungshinweis — der heißt **`@AlwaysInline`/`@NoInline`/`@Cold`**
(A11 korrigiert).

**Kein `pub(read)`**: `pub var` ist außen les- und schreibbar, `pub` (unveränderlich) lesbar;
„innen schreibbar, außen lesbar" ist ein Getter (Rust, Go). Property-Zucker: Y9-Tür.

## Y3 — Mutabilitätswörter: **entschieden** (2026-09-29)

`let`/`var` an Bindungen und Feldern (M2); **`mut fn`** bleibt der Methodenmarker (Swift
`mutating` verworfen: länger, nichts gewonnen); **`&x: T`-Parameter** mit **`&x`** an der
Aufrufstelle (Y1, T12) — `&` steht nie in einem Typ; *seit 2026-12-23 gibt es `&` auch an lokalen Bindungen, Schleifenvariablen, Mustern und in der Rückgabe (`var &p = a[0]`, `for (&x in xs)`, `fn at(i: int): &T`, ZS18, ZS41); es bleibt kein Typ für Felder und Typargumente.* Vorher: keine `ref`-Locals, keine `ref`-Rückgabe (T12 Tür).

## Y2 — Deklarationssyntax: **entschieden** (2026-09-29)

| # | Regel |
|---|---|
| D1 | **Feldtrenner `,`** bleibt (Felder und Member in einer Liste; ein selbstschließender Member darf es weglassen) |
| D2 | **Enum-Methoden nach `;`** bleiben (`enum E { A, B; fn f() { } }`); `extend E` ebenso möglich |
| D3 | Sichtbarkeitswort vor der Deklaration: `pub fn`, `internal struct`, `private let`; Reihenfolge `pub static fn`, `pub mut fn` |
| D4 | `var`-Feld: `pub var count: int,`; ohne `var` unveränderlich (M2) |
| D5/D6 | `struct S :: [I, J]`, `<T :: [I, Iterator<Item = int>]>` bleiben (Y1). **Listenregel (Maintainer, 2026-09-29), durchgehend**: **ein** Element → Klammern optional (`struct S :: I`, `<T :: Display>`, `throws IoError`, `catch (e in A)`, `@Test`); **mehrere** → Klammern Pflicht (`:: [I, J]`, `throws [A, B]`, `catch (e in [A, B])`, `@[A, B]`); `:: I, J` ohne Klammern ist ein Fehler |
| D7 | `class Dog :: [Walker by legs]` — `by` im Listeneintrag |
| D8 | **`sealed interface Shape { }`** — geschlossene Konformermenge im Paket: `match` über Typ-Patterns erschöpfend ohne `_`, ein neuer Konformer macht jedes `match` ohne ihn zum Fehler, fremde Pakete konformieren nicht, der Compiler darf `switch` über Deskriptoren emittieren. Gegen Enum: eigenständige Typen mit eigenen Membern (Kotlin, Java 17) |
| D9 | `fn f(): int throws [IoError, ParseError]`; ein Typ auch ohne Klammern (Listenregel D5/D6); bar = `Error` |
| D10 | Interface: `type Item;` / `type Out = Self;`, `static fn parse(s: string): ?Self;`, `static let ZERO: Self;`, `const SIZE: int;`, Default-Rümpfe, `private fn` Helfer |
| D11 | **Koroutine nur über den Rückgabetyp** `Coroutine<int>` + `yield` — keine Signaturmarkierung (keine Färbung). *Review 2026-10-05 (M6-3): Generator ist, was selbst yieldet oder keinen Wert zurückgibt* |
| D12 | `extend T { }`, `extend T :: [I] { }`, `extend<T :: [I]> T[] { }`, `private extend T { }` |
| D13 | `macro Name(target: StructDecl, n: Expr): Decl { … }` (Y12) |
| D14 | `type Pair<T> = (T, T);`; kein `opaque` |
| D15 | `extern "C" fn strlen(s: CStr): usize = "strlen";` (ab 2026-12-23 `usize` statt `uint`, ZS5); kein `"dotnet"`; `@Export("name")` (Bereich 11); im `extern "C"`-Block auch `type Sqlite;` (ZS42) |
| D16 | `@[…]` vor der Deklaration; gestapelte `@A` → Gruppe (Formatter) |
| D17 | `struct Pair<T :: [Equatable]> :: [Equatable] { … }`, `<Rhs = Self>`, `_` |
| D18 | `fn main(): void \| int [throws …]` |

Gesamtform an einem Beispiel (Guide-Kapitel 1 übernimmt es):

```
@[Route { path = "/x" }]
pub sealed interface Shape :: [Display] {
    type Unit = float;
    static fn origin(): Self;
    fn area(): Unit;
    fn describe(): string { return f"area {this.area()}"; }
    private fn fmt(v: float): string { … }
}

pub struct Circle :: [Shape, Equatable, Hashable] {
    r: float,
    pub var tag: string,
    static let UNIT: Circle = Circle { r = 1.0, tag = "u" };
    static fn origin(): Circle { return Circle.UNIT; }
    fn area(): float { return 3.14159 * this.r * this.r; }
    mut fn scale(f: float): void { this.tag = f"{this.tag}*{f}"; }
}

class Dog :: [Walker by legs] { legs: Legs, name: string, }

enum Json { Null, Bool(bool), Num(float), Arr(Json[]), Obj(Map<string, Json>);
    fn isNull(): bool { return match (this) { .Null => true, _ => false }; }
}

pub fn parse<T :: [Parse]>(s: StringView): T throws ParseError { return try T.parse(s); }
fn swap<T>(&a: T, &b: T): void { let t = a; a = b; b = t; }
fn sum(nums: int...): int { … }
inline fn each<T>(xs: T[], f: fn(T) -> void): void { for (x in xs) { f(x); } }
macro Builder(target: StructDecl): Decl { return quote { … }; }
type Handler = fn(Event) -> void throws IoError;
extend<T :: [Display]> T[] :: [Display] { fn show(): string { … } }
```

## Y4 — Ausdrucksformen und Präzedenz: **entschieden** (2026-09-29)

| # | Operatoren | Assoz. | Bemerkung |
|---|---|---|---|
| 1 | Postfix `.` `?.` `[ ]` `( )` `!` `++` `--` `with { }` | links | `with` auf Postfix-Stufe (M6); Makro-`!` gehört zum Namen |
| 2 | Präfix `!` `-` `~` `++` `--` `&` `comptime` `try` `try?` `try!` `throw` | rechts | `&x` nur in Argumentposition, an einer Bindung, in einer Rückgabe (`return &this.items[i];`, ZS41) und in `unsafe`, wo ein roher Zeiger erwartet wird (ZS45) — dazu als Zeichen am Parameteranfang, T12, dort kein Operator; `try` deckt den ganzen Ausdruck rechts (`try a + b` = `try (a + b)`) |
| 3 | `as` | links | über `*` |
| 4 | `*` `/` `%` `*%` | links | **Wrap-Operatoren in Zig-Schreibweise `+%` `-%` `*%`** (Swift-`&+` kollidiert mit Präfix-`&`); **nur auf Ganzzahltypen** (seit der Runde 2026-12-20 „SIMD“ auch auf `Vec` mit Ganzzahl-Elementen und auf der Sicht `lanes`, 03 SM5), kein Interface, kein Default (ein Default `addWrap = add` wäre eine Lüge — Wickeln folgt nicht aus Addieren; `WrappingAdd :: [Add]` als additive Tür, Rust-`num-traits`-Form) |
| 5 | `+` `-` `+%` `-%` | links | |
| 6 | `<<` `>>` | links | |
| 7 | `..` `..=` | nicht-assoz. | Werte (T13); `0..n+1` = `0..(n+1)` |
| 8–10 | `&` `^` `\|` | links | |
| 11 | `<` `<=` `>` `>=` **`is`** **`in`** **`!in`** | **nicht-assoz.** | `a < b < c` ist ein **Parsefehler mit Hinweis** („meinst du `a < b && b < c`?") statt des heutigen Typfehlers; `is`/`in` auf Vergleichsstufe (Kotlin) |
| 12 | `==` `!=` | **nicht-assoz.** | dito |
| 13–14 | `&&` `\|\|` | links | |
| 15 | `??` | rechts | |
| 16 | `=` und Compound | rechts | Ausdruck (S8) |

| Form | Regel |
|---|---|
| `if (c) a else b` / `if (c) { … } else { … }` | beide als Wert (S1); `else` Pflicht; `else if` kettet |
| `match (e) { p => v, p => { … v } }` | bleibt; Kontexttyp in die Arme (T8) |
| `loop { … break v; }` | Wert = `break`-Wert; ohne `break value` Typ `never` |
| `try f()`, `try? f()`, `try! f()` | Präfix (E4) |
| **`try expr catch (e: E) expr \| { … }`** | als Ausdruck, Klauseln kettbar; ein `catch` bindet an das nächste `try` links — eigene Form |
| Value-Block `{ …; v }` | nur als Arm-, Lambda-, `if`-Ausdrucks- und `??`-Rechtsseite; **kein allgemeiner Block-Ausdruck** (`{` hätte eine dritte Bedeutung neben Initializer und Trailing-Lambda) |
| `throw e`, `comptime e`/`{ }`, `p with { }`, `f(host: "h")`, Trailing-Lambda, `P { x = 1 }` (nie an Statement-Anfang), `(a, b)`, `[a, b]`, `[x] * n`, `a..b`, `x!` (`x!!` = zwei Postfixe) | wie entschieden |

## Y5 — Statement-Formen, Klammern, Semikolons: **entschieden** (2026-09-29)

**Klammern um Kontrollköpfe bleiben** (`if (c) { … }`; C#, Kotlin, Zig, Lyric 4): sie
begrenzen den Kopf, ohne die Rust-Sonderregel „kein Struct-Literal im Kopf"; Lyric-Script
bleibt ebenso. **`;` bleibt Pflicht**: es trägt Semantik (`x` Tail gegen `x;` Statement — Rusts
Grund), und Zeilenumbruch-Regeln wären Grammatikkomplexität für jedes Werkzeug inkl.
Makro-`quote`; JS-ASI verworfen.

| # | Regel | Vorbild |
|---|---|---|
| S1 | **Statement-Rümpfe immer geklammert** — kein `if (c) x;`. Der **`if`-Ausdruck** dagegen erlaubt beide Seitenformen: `if (c) a else b` (ohne Klammern, `else` Pflicht) und `if (c) { … a } else { … b }` mit Value-Blöcken (heute fünf Diagnosen) — kein `?:` | Go, Rust; Y4 |
| S2 | `if (…) { } else if … else { }`; `if (let p = e) { }`; **`let p = e else { … };`** — widerlegbare Bindung: `else` läuft, wenn das Pattern nicht passt, und muss den Scope verlassen (Compiler prüft). **Für Optionals ist `??` das Idiom** (`let n = parse(s) ?? throw …;`, `?? { return 0; }` über `never`); `let … else` bleibt für Gestalt (`let Circle(r) = shape else { … };`) | Swift `guard`, Rust `let-else` |
| S3 | `while (c) { }`, `do { } while (c);`, **`loop { }`**, `for (x in xs)`, `for (i in a..b)`, `for ((k, v) in map)`; kein `for (;;)`, kein `switch` | — |
| S3a | **Nachtrag (Bereich 10 I5)**: `for (line in try reader.lines())` — `try` im Schleifenkopf ist Pflicht, wenn `Iter.Error ≠ never`, und deckt Quellausdruck *und* jedes `next()`; ohne Wurf gewöhnliches `for` | Swift `for try await` |
| S4 | Labels `outer: loop { … break outer; }` (4.x-Form, kein `'outer`); `break value` nur aus `loop`; `break outer value` erlaubt | Rust (Wert) |
| S5 | **`using let f = open(p);`** — Wort vor `let`; `using var` ist ein Fehler | C# `using var` |
| S6 | `defer expr;` / `defer { … }`; `return`/`break` im `defer`-Rumpf ist ein Übersetzungsfehler (heute Compiler-Stack-Overflow) | Go |
| S7 | `try { } catch (e: T) { }` bleibt; mehrere Typen als `catch (e in [A, B])` (Y6) | — |
| S8 | **Zuweisung bleibt Ausdruck** (Maintainer): Wert = neuer Wert des Ziels, Typ = Typ des Ziels, rechtsassoziativ, für `=` und Compound (`o ??= 3` liefert `?T`) — die gemessene Wirklichkeit als Spec-Zeile; **Zuweisung direkt als Bedingung → Warnung** „`==` gemeint?", Doppelklammer schaltet sie ab; Präzedenz niedrigste, unter `??` | C#; Clang `-Wparentheses` |
| S9 | `match (e) { … }`; Ausdrucksarm endet mit `,`, Blockarm darf es weglassen (beide erlaubt; Formatter schreibt bei Blöcken keins) | Rust |
| S10 | Leeres `;` erlaubt, Formatter entfernt es | — |

## Y6 — Patterns: **entschieden** (2026-09-29)

**Bloße Namen** (der Catch-all-Befund): **ein bloßer Name ist immer eine Bindung** (ein qualifizierter
Name kann eine `const` sein, 08 KW18); Varianten schreibt man `.Red` (implizites Member, T9) oder `Signal.Red`. **Eine Bindung, die wie eine
Variante des Scrutinee-Typs heißt, ist ein Fehler** („meinst du `.Red`?" — fängt Migration und
Tippfehler; Rust `bindings_with_variant_name`); **ein unerreichbarer Arm ist eine Warnung**
(Spec-Satz „not an error" bleibt; Rust `unreachable_patterns`). `Yelow =>` bekommt damit zwei
Meldungen und keinen stillen Weg.

| Form | Beispiel | Regel |
|---|---|---|
| Literal | `0`, `-5`, `'a'`, `"put"`, `1.5`, `true`, `null` | negative Literale in die Grammatik; `NaN` matcht nie |
| Range | `0..5`, `5..=9`, `'a'..='z'`, `-5..=-1` | bleibt |
| Bindung | `n`, `_` | `let`/`var` vor dem Pattern entscheidet die Mutabilität aller Bindungen; Bindungen kopieren (M3) |
| Variante | `.Red`, `.Num(v)`, `.Rect { w = 0, h }` | Feld-Pattern mit **`=`** als Test (Initializer-Form; Rust `:` verworfen); weggelassene Felder erlaubt |
| **Typ-Pattern** | `c: Circle =>`, `_: Circle =>` | T11; Form wie `catch (e: T)` |
| **Typmengen-Pattern** | **`catch (e in [IoError, ParseError])`**, **`s in [Circle, Rect] =>`** im `match` | Maintainer: `in` + eckige Liste wie jede Mehrfachliste; in Klammern stehen **Typen** (Pattern-Kontext, nicht der `Contains`-Operator — `if (x in [1, 2])` bleibt der Operator auf Werten); die Bindung trägt die Menge (K7); korrigiert E9 C5 |
| Tupel, Struct, Array | `(a, _)`, `P { x, y }`, `[first, ..rest]`, `[a, b, ..]` | bleiben; `..rest` bindet einen View (T13) |
| Or, Guard | `.Red \| .Yellow`, `A(x) \| B(x)`, `.Num(n) if n > 0` | bleiben; Guard zählt nicht zur Erschöpfung |
| Typargumente im Pattern-Pfad | `Opt<int>.Some(x)` | **entfällt** — mit `.Some(x)` und Inferenz nie nötig |

**Erschöpfung**: über Enum-Varianten, `bool`, `?T`, `sealed`-Interfaces, Tupel/Structs durch
alle Spalten, **Array-Längenklassen** (die Implementierung war der Spec voraus, jetzt Regel);
offene Typen brauchen `_`; `@NonExhaustive` verlangt `_` außerhalb des Pakets; irrefutables
`if let` warnt.

## Y7 — Literale und Formatsprache: **entschieden** (2026-09-29)

| # | Regel | Vorbild |
|---|---|---|
| L1 | Ganzzahlen `1_000_000`, `0xFF`, `0b1010`, `0o755`, Suffixe; Floats mit Exponent, `f32` (T1b) | Rust |
| L2 | Führendes `-` **direkt** vor dem Literal gehört dazu; **nicht durch Klammern** (`-(9223372036854775808)` ist Überlauf) | — |
| L3 | **`'😀'` ist ein gültiges `char`-Literal** (Lexer zählt Skalarwerte — 4.x-Bug) | — |
| L4 | Escapes `\n \r \t \\ \' \" \0 \u{…}`; **`\xNN` nur in Byte-Strings** (in `string`/`char` entfällt es) | Rust (strenger) |
| L5 | **Raw** `r"…"`, `r#"…"#` (Regex, Pfade, SQL) | Rust |
| L6 | **Mehrzeilig** `"""…"""` mit Abzug der gemeinsamen Einrückung (Basis: Einrückung des schließenden `"""`); `r"""…"""` roh | Swift, Kotlin, Java |
| L7 | **Byte-Strings** `b"…"` → `uint8[]`; nur ASCII und `\xNN` | Rust |
| L8 | f-Strings `f"…"`, Präfixe kombinierbar (`fr"…"`, `f"""…"""`); `+`/`*` auf Strings bleiben (D6) | Python |

**Eine Formatsprache** (heute zwei; `{s:>8}` paniert, `{3.7:C}` gibt `¤3.70`), fest in der
Spec, locale-frei, **zur Compile-Zeit geprüft**:

```
{ ausdruck [ : [[füll]ausrichtung] [vorzeichen] [#] [0] [breite] [gruppierung] [.präzision] [typ] ] }
```

Ausrichtung `< > ^` mit Füllzeichen; Vorzeichen `+`/`-`; `#` alternative Form (`{255:#x}` →
`0xff`); `0`-Auffüllung; Breite, Präzision; Gruppierung `,`/`_` (`{1234567:,}` → `1,234,567`);
Typ `b o x X e E f %` auf Zahlen, **`?` = Debug** auf allem (D7). Zahlen und `char`/`string`
verstehen alles Passende; ein **`Display`-Typ** bekommt nur Breite/Ausrichtung/Füllung auf sein
`show()`; ein Typ mit eigenen Specs konformiert **`Format { fn format(spec: StringView, &out: StringBuilder) }`** (10 S7).
Kein `C`/`N2`/`P1`, keine Kultur. `std.fmt.format("{} {0:>4}", …)` zur Laufzeit mit derselben
Sprache. (Python-Grammatik, Rust `{:?}`)

**Comprehensions** (Maintainer-Nachfrage): keine Syntax — Iterator-Ketten mit `it`-Trailing-
Lambdas (`xs.filter { it > 0 }.map { it * 2 }.toList()`, lazy bis zum Terminator) und
**`sequence { … yield … }`** (ein yieldendes Lambda ist ein Generator, Y11) für Verschachtelung
mit Statements. C#'s LINQ-Query-Syntax als Gegenbeispiel einer zweiten Schreibweise, die
niemand nutzt.

## Y8 — Kommentare und Dokumentation: **entschieden** (2026-09-29)

`//`, `/* … */` (geschachtelt) bleiben; `///` dokumentiert die folgende Deklaration (Markdown,
Code-Zäune als Doc-Tests, A9), auch an Feldern, Varianten, Parametern; **`//!` am Dateianfang
ist die Moduldoku** — **optional** wie `///`: der LSP zeigt sie beim Hover über den Modulpfad
(Import, qualifizierter Name), `lyric doc` macht die Modulseite, `lyric api` den Kopf; ein Lint
„exportiertes Modul ohne Doku" ist einschaltbar (A10), zwingend nichts. Nötig, weil der
`module`-Header weg ist (M2). (Rust)

## Y9 — Zucker: **entschieden** (2026-09-29)

| Form | Regel | Aus |
|---|---|---|
| `.Red`, `.Num(v)` | implizites Member überall mit erwartetem Typ (Argument, Rückgabe, Zuweisung, `x == .Red`, Default, Pattern) | T9 |
| `S { v, w }` | Feldkurzform | M14 |
| **`Point(1, 2)`** | Typname in Aufrufposition ≡ `Point.new(1, 2)` — **`new` ist eine gewöhnliche statische Funktion** (Namenskonvention wie Rust `new`/Go `NewX`), Arität wählt (D4); ohne `new` Fehler mit Hinweis auf den Initializer; **keine Konstruktoren** (kein halbfertiges `this`, keine Verkettung; eine Fabrik darf `?T` liefern, werfen, ein bestehendes Objekt zurückgeben); anders benannte Fabriken ruft man beim Namen | D11 |
| `xs[^1]`, `xs[1..^1]` | nur in Klammern, über `length` | T14 |
| `x !in xs` | `!(x in xs)` | D6 |
| `?.` `??` `!` `??=` `&&=` `\|\|=` | bleiben | — |
| Ranges `a..b`, `a..=b`, `a..`, `..b`, `..` | Werte | T13 |
| `f(host: "h")` | benannte Argumente | D5 |
| **nachlaufende Kommata** | überall erlaubt | Rust, Go |
| Property-Zucker | Tür | Y1 |

## Y10 — Formatierung und Stil: **entschieden** (2026-09-29)

**Eine Form**, `lyric fmt` ohne Optionen (Go, Zig); 4 Spaces; K&R-Klammern (`fn f() {`,
`} else {`); weiche Zeilenlänge 100; Importe oben, sortiert (I7); `@[…]`-Gruppe (F5);
nachlaufende Kommata in mehrzeiligen Listen (Y9). **Der Formatter ist Teil des
Toolchain-Vertrags**: idempotent, eine Formatänderung ist ein Minor mit Changelog-Eintrag
(Korpus E29/E30). Kein `// fmt: off` — Kommentare tun nichts.

## Y11 — Lambdas: **entschieden** (2026-09-29)

| # | Regel | Vorbild |
|---|---|---|
| F1 | **Drei Formen**: Paren `(n: int): int throws E => …`, bare `x => x * 3`, Trailing `xs.map { it * 2 }` / `f(a) { … }` — alle drei in Guide-Kapitel 3 | Kotlin |
| F2 | **Mehrere Parameter im Trailing-Block**: `xs.fold(0) { acc, x => acc + x }`, Destructuring `{ (k, v) => v }`; ohne Parameterliste ist `it` der Parameter (heute: zwölf Diagnosen) | Kotlin |
| F3 | **Rumpf = Ausdruck oder Value-Block** (Statements + Tail) in jeder Form — die 4.x-Unterscheidung „Trailing-Block ohne Tail" fällt | — |
| F4 | `it` implizit; inneres `it` verdeckt äußeres **mit Warnung** | Kotlin (still) |
| F5 | **Rahmengebundene Konstrukte** (die vier ICEs): `return` verlässt das Lambda; `break`/`continue` nur für Schleifen *im* Lambda, sonst Fehler; `this` und impliziter Feldzugriff **erlaubt** (gefangen nach M8 C2); **`yield` im Lambda macht es zum Generator-Lambda** vom Typ `fn(…) -> Coroutine<Y>` — D11 auf Lambdas; `sequence { … yield … }` ist eine gewöhnliche Funktion darüber | Kotlin `sequence`, C# Iterator-Blöcke |
| F6 | **`inline fn`**: Funktionsparameter eingesetzt, Lambda keine Closure; `return` darin **nicht-lokal**, `break`/`continue` treffen umschließende Schleifen; das Lambda darf im Callee nicht gespeichert/zurückgegeben werden (Fehler); `noinline`-Marker: Tür | Kotlin |
| F7 | `throws` inferiert (K3), in der Paren-Form annotierbar | Swift |
| F8 | **Lokale `fn`** in Rümpfen, mit Capture — benannte Closures, Rekursion | Kotlin |
| F9 | keine Defaults, kein `...` in Lambdas (lokale `fn`) | — |
| F10 | `obj.method` gebundene Closure, `Type.staticFn` Funktionswert (T17) | Kotlin |
| F11 | Parametertypen aus dem Kontext (T8), sonst annotieren | — |

## Y12 — Makro- und `comptime`-Syntax: **entschieden** (2026-09-29)

| # | Form | Regel |
|---|---|---|
| Q1 | `macro Builder(target: StructDecl): Decl { … }`, `macro retry(n: Expr, body: Block): Expr { … }` | wie `fn`, kontextuelles `macro`; Parametertypen aus `std.syntax` (`Expr`, `Stmt`, `Block`, `Decl`, `StructDecl`, `FnDecl`, `Ident`, `Type`, `Literal`, `Pattern` — Bereich 10); Rückgabe AST-Typ oder `Decl[]`/`Stmt[]` |
| Q2 | **`quote { … }`** | Ausdruck vom AST-Typ seines Inhalts (erwarteter Typ entscheidet bei Mehrdeutigkeit); **hygienisch**: im `quote` entstandene Namen sind eigene, Namen aus `#{…}` gehören dem Aufrufer |
| Q3 | **`#{expr}`** | AST-Wert, `Ident`, Literal eingesetzt; ein Array von Knoten wird **gespleißt**; in Bezeichnerposition baut es Namen (`fn #{name}()`) |
| Q4 | `@Builder struct P { … }`, `@Retry(3) fn f() { … }` | Art 3, keine Sonderschreibweise (T4) |
| Q5 | **`name!(args)`**, **`name!(args) { … }`**, `name! { … }` | `!` = Expansion; Argumente sind gewöhnliche Lyric-Syntax, kein Token-Strom (T1); DSL-Strings sind String-Literale, die das Makro deutet |
| Q6 | Makros rufen `comptime`-Funktionen und `std.meta`; Fehler per `error(node, "…")` mit Span | Rust `compile_error!` |
| Q7 | **`lyric expand datei.lyr`**; Editor „expandieren" | `cargo expand` |
| Q8 | `comptime expr`, `comptime { …; v }`, `comptime if (c) { } else { }`, `comptime for (x in xs) { }`; `let TABLE = comptime { … };` | Zig |
| Q9 | `embed("pfad")` eingebaute `comptime`-Funktion, kein Makro | Zig |
| Q10 | `@callerExpr(cond) text: string = ""` am Parameter, Default Pflicht | C# |

```
macro retry(n: Expr, body: Block): Expr {
    return quote {
        loop {
            var left = #{n};
            try { break #{body}; } catch (e) { left -= 1; if (left == 0) { throw e; } }
        }
    };
}
let data = retry!(3) { try fetch(url) };
```

## Review 2026-10-05 — Nachträge beim Bauen (M4–M8a)

Entscheidungen des Maintainers aus der Durchsicht der offenen Punkte vor dem Abschluss von M8a.
Die Kennungen sind die des Reviews; „Betrifft“ nennt, was die Zeile ändert oder schärft. Wo eine
ältere Zeile dieses Dokuments dem widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| M5-1 | **Tail-Regel**: `if`, `match` und `loop` als Letztes ohne `;` in einem Wertblock sind dessen Wert; mitten im Block sind sie Anweisungen. Ein `if`-Ausdruck nimmt Wertblöcke (`if (c) { 1 } else { 2 }`); ein Arm darf mit `break` oder `continue` enden | Y4, Y5 |
| M6-2 | **Trailing-Block gegen Initializer**: nach `Name { feld = ausdruck` entscheidet das Trennzeichen — `;` macht ein Lambda, `,` oder `}` einen Initializer | Y4 |
| M5-9 | **`try` deckt von seiner Stelle nach rechts** und darf rechts eines Operators stehen; ein werfender Aufruf links davon ist ein Fehler (05 E4) | Y4 |
| M5-7, M6-6 | Klammerpflicht für `throws` hinter einem Rückgabetyp, der selbst eine Menge tragen kann (03 T17) | Y2 |
| A2 | **Variadik, Aufrufseite**: `f(xs)` übergibt ein Array als **ein** Element; **`f(xs...)` breitet es aus**. Ein Array an einen variadischen Parameter seines Elementtyps ohne `...` ist ein Typfehler mit dem Hinweis | Y2, 12 S01 |
| M6-24 | Lambda-Ortsparameter: `{ &n => … }`, `(&n) => …` (03 T12) | Y11 |
| M6-3 | D11 erweitert (06) | Y2 D11 |
| M8a-1 | `x[k] op= v` und `x[k]++` auf Containern (02 M4) | Y4 |
| A9f | Der Schiebezähler ist jeder Ganzzahltyp (03 T2) | Y4 |
| M8a-10 | `static let` steht im Enum-Rumpf. `+%`, `-%`, `*%` bleiben auf den eingebauten Ganzzahlen (generisch `wrappingAdd` …); die Runde „SIMD“ nimmt `Vec` mit Ganzzahl-Elementen dazu (03 SM5). Im Schleifenkopf steht nur das schlichte `try` | Y2, Y4, Y5 |
| A3 | `Format { fn format(spec: StringView, &out: StringBuilder) }` — es gilt die Form aus 10 S7 | Y7 |
| A4 | **Nullauffüllung gruppiert mit** (`{1234:010,}` ist `00,001,234`); die Breite zählt die Trenner und ist ein Minimum | Y7 |
| M8a-8 | **Rundung unter einer Präzision: eine exakte Hälfte geht von null weg**, wie `round()` (`{0.125:.2f}` ist `0.13`, `{2.5:.0f}` ist `3`). Der Text entsteht aus der exakten Dezimalentwicklung, gleich auf jeder Plattform | Y7 |
| M6-30 | Ein Aufruf `name(…)` in einer Methode meint ein Feld nur, wenn es aufrufbar ist (07 V6) | Y4 |

## Review 2026-10-09 — die offenen Punkte aus M8c

Entscheidung des Maintainers („alle Empfehlungen“) zu einem offenen Punkt aus M8c; die Kennung ist
der M8c-Slice, der ihn fand.

| # | Entscheidung | Betrifft |
|---|---|---|
| S12a | **Eine leere nachgestellte Lambda wird untersucht**: `subtest("row") { }` ist `LYR-PAR0002` „expected an expression, got RBrace“, mit einer Anweisung im Rumpf geht es. Y11 sagt nicht ausdrücklich, ob `run { }` steht; vermutlich liest der Parser den Block als Wertblock. Ist es ein Parser-Fehler, wird er behoben; zeigt sich eine Frage der Grammatik, kommt sie als Entscheidung zurück. Uhr: M8c S18 | Y11 |


## Review 2026-11-10 — die offenen Punkte aus M17 S5 und S6

Entscheidungen des Maintainers („alle nach Empfehlung“) zu dem, was die Lesung der Spec gegen
die Bereiche in M17 S5 und S6 fand. Die Kennung ist die der Liste im Plan (13, Nachtrag
2026-11-10); „Betrifft“ nennt die Zeile, die sich ändert; die Uhr steht in der Zeile. Wo eine
ältere Zeile dieses Dokuments widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| D4 | **`is` kettet nicht**, wie Y4 es für die Vergleichsstufe sagt (nicht-assoziativ; Spec 02 schreibt es so): `x is A is B` ist ein Parsefehler wie `a < b < c`. Heute nimmt der Parser die Kette. Uhr: M17 S12b | Y4 |

## Review 2026-12-20 — Lyric 5.2: kurze Einzeiler im Formatter

Entscheidung des Maintainers zum Umfang von 5.2. Der Formatter schreibt heute jeden Block mehrzeilig,
auch `if (x == null) { return; }`.

| # | Entscheidung | Begründung | Verworfen oder offen | Betrifft |
|---|---|---|---|---|
| FM1 | **Ein kurzer Einzeiler bleibt einzeilig**: Ein Block, der genau eine Anweisung `return`, `break`, `continue` oder `throw` enthält und mit seinem Kopf in die Zeilenbreite passt, bleibt auf einer Zeile, wenn er auf einer Zeile geschrieben wurde. Die Regel steht in der Spezifikation, und die Änderung steht im Changelog als Formänderung | Frühe Ausstiege sind die häufigste Form, die der Formatter auf drei Zeilen zieht. Eine Formänderung ist ein Minor und braucht eine geschriebene Regel (Y10, 11 E5) | Verworfen: nach Breite zusammenziehen, wie rustfmt es tut. Jede Änderung einer solchen Regel schreibt bestehende Dateien um. **Offen** bis zum Bau: ob der Formatter mehrzeilig Geschriebenes zusammenzieht. Empfohlen ist nein (gofmt lässt die Entscheidung des Schreibers stehen); sonst änderte 5.2 jede bestehende Datei | Y10, 11 E5 |

## Runde 2026-12-20 — `const`, Wertparameter, `comptime assert` (Lyric 5.3)

Aus der Runde „Konstanten und Wertparameter“ (Maintainer, 2026-12-20; Bindungsart und Längen in 03
KW1–KW11, Modulregeln in 07 KW12–KW14, Auswertung in 09 KW19–KW21). Hier stehen das Wort, die
Grammatik und das Muster. Wo eine ältere Zeile dieses Dokuments widerspricht, gilt die Zeile hier;
die Liste „Bewusst nicht“ in Y1 und die Zeile D10 sind im selben Zug angepasst.

| # | Regel | Begründung | Vorbild |
|---|---|---|---|
| KW15 | **`const` ist kein reserviertes Wort.** Es wirkt nur am Anfang einer Deklaration und in einer Parameterliste; ein vorhandener Name `const` bleibt gültig (`let const = 1;`, ein Feld, eine Funktion — gemessen mit 5.1.1, dort ein gewöhnlicher Name). Lesart des Parsers: eine Deklaration erkennt er daran, dass dem Wort ein Name folgt, was ein Ausdruck an dieser Stelle nicht hätte | Bricht keinen Code und braucht keine Edition (V9) | Y1: kontextuell, wo kein Bezeichner stehen kann |
| KW16 | **Grammatik.** Deklaration: `Sichtbarkeit? 'const' Name (':' Typ)? '=' Ausdruck ';'` auf Modulebene, im Rumpf eines Typs (als Mitglied, getrennt wie die anderen Member, D1) und im Block; Anforderung im Interface: `'const' Name ':' Typ ';'` (kein Modifikator, 07 S4). Wertparameter in der Parameterliste von `fn`, `struct`, `class`, `enum`, `interface`, `type`: `'const' Name ':' Typ ('=' Wertargument)?`, neben den Typparametern in der Reihenfolge der Schreibweise (`<T, const N: int = 64>`). Wertargument: ein Literal, ein Name, `+ - * /` und Klammern (03 KW6), der Reihe nach oder benannt (`zeros<N = 8>()`); ein Argument, das mehr ist, steht als `const`-Zwischenname davor | Eine Form für die Bindungsart überall; die Parameterform wiederholt das Wort | Rust `const N: usize` |
| KW17 | **`comptime assert(bedingung, "text")`** steht im Rumpf eines Typs, einer Funktion und auf Modulebene; es ist ein Statement beziehungsweise ein Mitglied, kein Ausdruck, und braucht beide Argumente. Es wird je Instanz ausgewertet (09 KW21). Keine Bedingungen in der Signatur: `where` bleibt kein Wort (Y1) | `comptime` ist schon reserviert (Y1) und `assert` die Funktion der Bibliothek; kein neues Wort | C++ `static_assert`, Zig `@compileError` |
| KW18 | **Im Muster ist nur ein qualifizierter Name eine Konstante** (`Key.escape`, `shapes.limit`, mit dem Alias des eigenen Moduls `me.limit`, 07 KW14); ein **bloßer** Name bindet weiter neu (Y6). Ein Punkt im Namen kann keine Bindung sein | Konstanten und Bindungen heißen beide in camelCase; ein bloßer Name als Konstante änderte beim Tippfehler oder bei einer später hinzugefügten `const` still, was der Arm tut | nicht Rust (dort trennt nur die Großschreibung) |

**Verworfen.**

| Weg | Warum nicht |
|---|---|
| `comptime let` als Name der Bindungsart | sagt dasselbe umständlicher; ein eigenes Wort ist gerechtfertigt, seit es die dritte Bindungsart gibt |
| `const x = comptime e` als Pflichtform | sagt dasselbe zweimal und hat die Präfix-Falle (09 KW20) |
| Ein bloßer `const`-Name im Muster | Ein Tippfehler oder ein später hinzugefügtes `const` ändert still, was der Arm tut (KW18) |
| Ein reserviertes Wort `const` | bräche jeden Namen `const` und verlangte eine Edition (KW15) |

**Angepasst im selben Zug.**

- **Y1, Zeile „Bewusst nicht“**: `const` verlässt die Liste. Dazu der Satz im Anschluss an die
  Prüfung 2026-10-07: `const` ist kontextuell (KW15).
- **D10** (Interface-Member) nennt neben `static let ZERO: Self;` die Anforderung `const SIZE: int;`.
- **Y6**: „ein bloßer Name ist immer eine Bindung“ gilt weiter; der qualifizierte Name als Konstante
  steht daneben (KW18).


## Runde 2026-12-23 — Wörter und Grammatik des Neuaufrisses (Lyric 5.3–5.5)

Aus dem Neuaufriss von Speicher, Zeigern und C-Grenze (Maintainer, 2026-12-23; Kennungen ZS, siehe
03). Hier stehen nur Wort und Grammatik; die Bedeutung steht an der in Klammern genannten Stelle.
Ein Wort bleibt als Name erlaubt, wo es kein Wort ist.

| # | Regel | Begründung | Verworfen | Ab |
|---|---|---|---|---|
| ZS57 | **`unsafe fn`**: ein Merkmal an der Deklaration; der Aufruf braucht einen `unsafe`-Block. Die feste Liste im Checker entfällt, `std.ffi` trägt das Merkmal selbst. Im Rumpf einer `unsafe fn` gilt kein stilles `unsafe`; der Block bleibt nötig. `unsafe` bleibt ein kontextuelles Wort (steht nicht mehr unter „Bewusst nicht“ in Y1). Die Warnung `unused-unsafe` zählt auch Aufrufe einer `unsafe fn`; ein Lint verlangt `# Safety` an jeder öffentlichen `unsafe fn` (14) | Ein Mechanismus für alle Bibliotheken; der gefährliche Aufruf bleibt am Aufrufort sichtbar | Die feste Liste im Checker um neue Module erweitern; die `Unchecked`-Funktionen frei aufrufbar, nur ihr Inneres `unsafe` | 5.3 |
| ZS39 (Grammatik) | **Typen:** `*T`, `*mut T`, `?*T`; `*` bindet wie `?` (`*uint8[16]`, `(*uint8)[16]`); `Slice<mut T>` (Bedeutung 03) | Im Parser frei; `mut` ist reserviert | — | 5.3 |
| ZS41 (Grammatik) | **Bindungen:** `var &p = a[0]`, `let &q = a[1]`, `for (&x in xs)`, `Shape.Circle(&r)`; **Rückgabe:** `fn at(i: int): &T` mit `return &this.items[i];` (Bedeutung 03 ZS18) | Alle Formen waren Parserfehler und sind frei; `let` und `var` behalten ihre Bedeutung | — | 5.4 |
| ZS40 (Grammatik) | **Parameter:** `keep x: T` vor dem Namen, an der Stelle von `&`; im Funktionstyp vor dem Typ: `fn(keep Slice<int>) -> void` | Dieselbe Stelle wie `&` | — | 5.4 |
| ZS43 (Grammatik) | **`bits Control: uint32 { ready: bool at 0, mode: uint8 at 1..=3, speed: ?Speed at 4..=5, }`** — Typ wie im Struct, die Stelle nach `at`, Bereiche in der Schreibweise der Sprache (`1..=3` schließt das Ende ein) (Bedeutung 11 ZS29) | Liest sich wie ein Struct; Felder können `bool` oder Enum sein | `mode: 1..=3` nach dem Doppelpunkt (der Bereich `1..3` hieße in Lyric Bits 1 und 2); Attribute an einem Struct | 5.3 |
| ZS30 (Grammatik) | **`union Number { i: int64, f: float64, bytes: uint8[8], }`** (Bedeutung 11 ZS30); `union` ist nur am Anfang einer Deklaration ein Wort | Größe und Ausrichtung stimmen von selbst | — | 5.3 |
| ZS42 (Grammatik) | **`type Sqlite;`** im `extern "C"`-Block (Bedeutung 03 ZS10) | siehe 03 | siehe 03 | 5.3 |
| ZS44 (Grammatik) | **Kontext im Callback-Typ:** `extern "C" fn(userdata *mut void, *void, *void) -> int32` — das Wort vor dem Typ des einen Parameters, der den Kontext trägt (Bedeutung 11 ZS44) | Dieselbe Stelle wie `&` und `keep` im Funktionstyp; das Feld heißt in `std.ffi` schon `userdata` | Ein Attribut `@Userdata` (Swift `@closureContext`); die Stelle als Zahl am Callback (`Callback<F, 1>`) | 5.3 |
| ZS29 (Grammatik) | **`@Packed struct …`** und **`@Align(16) struct …`** als Attribute am Struct (Bedeutung 11 ZS29, Vertrag 09) | Attribute sind die Form für Compiler-Anweisungen (09 A1) | — | 5.3 |

---

**Bereich 8 ist damit vollständig entschieden** (Y1–Y12, 2026-09-29) — und mit ihm die Sprache.
Es bleiben 10 (Standardbibliothek), 11 (Werkzeuge und Interop), 12 (Migration).
