# 03 — Typsystem-Kern

Lebendes Dokument des Bereichs 3. Fragen T1–T19, je **entschieden** oder **offen**. Basis:
`01-laufzeit.md` (Typidentität über Deskriptoren, `??T` darstellbar, Innenzeiger, Enums inline,
Monomorphisierung mit Instanz-Cache) und `02-wertmodell.md`.

## Bestandsaufnahme Lyric 4

Aus `docs/Grammar.md`, Spec §3/§8, Korpus (`../generics.md`, `../skalare.md`,
`../optionals.md`):

- **Skalare**: `int`/`uint`/`float` 64-bit-Defaults, *distinkt* neben `int64`/`uint64`/`float64`;
  `int8…64`, `uint8…64`, `float32/64`, `bool`, `char` (Code-Punkt), `string`. Keine implizite
  Konversion, `as` einzige Brücke; Literale adaptieren an den Kontext (§3.1), Variablen nie.
  Überlauf definiert, nicht prüfbar (§3.2 verspricht `checked`, nie gebaut).
- **Nominal, strikt invariant, kein Subtyping** (§3.7): `?Circle` wird nicht `?Shape`, auch
  nicht lesend (gemessen). Polymorphie nur über Interface-Werte.
- **Optionals**: `?T`, kein Nesting (`??T` — die VM hatte keinen Platz), `!`, `??`, `?.`,
  Narrowing. Gemessen: im generischen Rumpf beantworten `== null`/`??` (kompilieren) und
  `!`/`match null` (abgelehnt) dieselbe Frage verschieden. Iterator-Ende ist `null` → kein
  `Iterator<?T>`.
- **Generics**: Monomorphisierung bedarfsgetrieben; `::`-Constraints, **an der Deklaration
  geprüft** (Rust/Swift/C#); ~90 B und ~0.5 ms je Instanz, linear, Verifier teuerste Achse;
  Inferenz vorwärts, erste Bindung gewinnt, kein LUB, keine Kontext-Inferenz. Funktioniert:
  generische Methoden auf generischen Typen (4.6), F-Bounds, Mehrfachkonformanz,
  deklarationsseitige bedingte Konformanz (`struct Pair<T :: [Equatable<T>]> ::
  [Equatable<Pair<T>>]`).
- **Fehlt** (gemessen): `Self`; statische Interface-Member; assoziierte Typen; generische
  Extends und die `extend`-Form bedingter Konformanz; Varianz; höhere Kinds; Wertparameter;
  parametrisierte Aliase; Default-Typargumente; partielle Typargumentlisten; instanziierte
  Funktion als Wert; `throws E` mit substituiertem Typparameter (Generics × Fehler rot);
  Typargumente im Pattern-Pfad.
- **Still oder falsch**: `<T :: [int]>` filtert nicht; Phantom-Typparameter ohne Warnung;
  `f<Box<int>>(x)` Parserfehler (`>>`), Formatter zerstört den Workaround; divergente
  Monomorphisierung stürzt in einer Form ab; `a<b>(c)` mit drei `int`s ist ein Aufruf.
- Tupel ab Arität 2; Funktionstypen; `type` transparent, `opaque type` neue Identität; `T[]`
  fester Länge, Länge im Wert; Ranges nur im Schleifenkopf; `extend` auf Arrays/Opaque stiller
  No-Op.

## T1 — Skalare, Literale, Konversion: **entschieden** (2026-09-28)

| # | Entscheidung | Verworfen |
|---|---|---|
| T1a | **`int` = `int64`, `uint` = `uint64`, `float` = `float64` — Aliase**, ein Typ mit zwei Namen (C#-Form). Alle Ziele sind 64-bit; die Distinktheit (Go, Swift, Lyric 4) kaufte 32-bit-Portabilität, die wir nicht brauchen, und kostete zwei Instanzen je Generik, zwei FFI-Zuordnungen und `as` zwischen gleich breiten Typen | distinkt |
| T1b | Literale adaptieren an den Kontext, Default `int`/`float`; **Bereichsprüfung** (`let x: uint8 = 300` Fehler); Suffixe, Unterstriche, Hex/Bin/Okt bleiben | — |
| T1c | **Verlustfreie Ganzzahl-Weitung implizit** (Zig, Java): in jeden Ganzzahltyp, dessen Bereich den Quellbereich enthält (`int8→int16→int32→int64`, `uint8→…`, `uint8→int16`, `uint32→int64`); `float32→float64`; **nie** Verengung, **nie** `int`→`float` (auch nicht verlustfreie Fälle — „Ganzzahl bleibt Ganzzahl"). **Nur an Koerzionsstellen** (Zuweisung, Argument, Rückgabe), nie in der Inferenz; Überladung braucht einen Weitungsrang (Bereich 4) | keine implizite Konversion (Rust, Swift, Go, Kotlin, Lyric 4 — `as` bei jedem FFI-Puffer); `int`→`float` implizit (C#'s Präzisionsfalle über 2⁵³) |
| T1d | **`as`** bleibt der eine, immer gelingende, bit-nahe Operator: Ganzzahl-Verengung **wrappend**, `float`→`int` **sättigend**, NaN → 0 (Rust); `char`↔`uint32` explizit, `uint32`→`char` prüft den Skalarwert; `bool`↔Zahl **nie**. **Geprüfte Verengung als Methode** (`n.toInt8(): ?int8` o. ä., Form Bereich 5) | zweiter Operator |
| T1e | `char` ist Unicode-Skalarwert, **keine Zahl** (keine Arithmetik, kein Vergleich mit Ganzzahlen); `bool` keine Zahl | Go `rune`, C |
| T1f | `int128`/`uint128`: Tür (clang/`zig cc` liefern `__int128`); `float16`/`bfloat16`: Tür; **`usize`/`isize` als eigene Typen** (C `size_t` ↔ `usize`; seit 2026-12-23, ZS5; zuvor stand hier „kein `usize`“, `size_t` ↔ `uint`); `decimal` Bibliothek | — |

## T2 — Überlauf: **entschieden** (2026-09-28) — Swift's Modell

**Überlauf ist eine Panik, in jedem Profil** (`+ - * / << >>`, unsigned Unterlauf; Division
durch 0 und `MIN / -1`; Shift um ≥ Breite — kein stilles Maskieren). Wrap, Sättigung und
Prüfung sind **explizit**: `a.wrappingAdd(b)`, `a.saturatingAdd(b)`, `a.checkedAdd(b): ?int`,
dazu Wrap-Operatoren (`&+` Swift / `+%` Zig — Schreibweise Bereich 8). Ein Profil-Schalter, der
die Prüfung entfernt, nur **ausdrücklich, nie stillschweigend** (wie Fast-Math, L10). `as`
bleibt wrappend (T1d); Float kennt keinen Überlauf (IEEE ∞). Emission über
`__builtin_add_overflow` + `unlikely`-Branch (signed overflow ist in C undefiniert — ohnehin
eine Wahl). **Kein `checked {}`-Block** (zweiter Mechanismus).

Verworfen: immer wrap (Go, Java, C# — stille falsche Zahl); Debug-Panik/Release-wrap (Rust —
dasselbe Programm rechnet je Profil anders, gegen L10); Block/Profil als Hauptform.

## T3 — Subtyping und Varianz: **entschieden** (2026-09-28) — Koerzion statt Subtyping

**Lyric 5 hat keine Subtyp-Beziehung zwischen deklarierten Typen; es hat eine feste Liste von
Koerzionen, die an Stellen mit Zieltyp gelten (Zuweisung, Argument, Rückgabe, Initializer-Feld)
und durch `?` hindurchreichen.** Keine deklarationsseitige Varianz (`out T`), keine Wildcards.

Warum die Darstellung es vorgibt: Varianz heißt Reinterpretieren ohne Umbau. `Circle[]` ist
ein Block aus Inline-Structs oder 8-Byte-Zeigern, `Shape[]` ein Block aus 16-Byte-Fat-Pointern
(V7, V10) — nie dasselbe. Rust und Go leben damit; Java/C# können Container-Varianz nur, weil
die VTable im Objekt-Header liegt, und C# nennt seine kovarianten Arrays einen Fehler.

| Koerzion | Status |
|---|---|
| `T → ?T` | behalten (§3.1) |
| `Typ → Interface` (Fat Pointer bauen, Struct boxen) | behalten |
| verlustfreie Ganzzahl-Weitung, `float32 → float64` | T1c |
| **`?Circle → ?Shape`, `Circle → ?Shape`** — Koerzion durch das Optional hindurch, neues Optional aus dem umgewandelten Wert (Optionals sind Werte, V5) | **neu**; der gemessene 4.x-Ablehnungsfall; Swift |
| Union-Einlegen (`int → int \| string`) | falls T9 — als Koerzion, nie als Subtyp-Gitter |
| Funktionstyp-Varianz | **nein** (bräuchte Thunks je Konversion — Swift zahlt sie, Rust hat sie nicht); eine Lambda ist der Weg |
| Vererbung `Sub → Super` | Bereich 4; ohne Vererbung keine |

Folgen: die **Inferenz bleibt Unifikation ohne Gitter** — kein LUB (`if (c) circle else
square` braucht die Annotation `Shape`), keine Varianzannotationen; T8 (bidirektional) bleibt
bezahlbar (Swift's Checker ist wegen Subtyping × Überladung × Literale berüchtigt). Die
Monomorphisierung bleibt eindeutig. **T9 muss diesem Grundsatz gehorchen.**

## T4 — Optionals: **entschieden** (2026-09-28)

| # | Entscheidung | Verworfen |
|---|---|---|
| O1 | **`??T` ist erlaubt** (Rust `Option<Option<T>>`, Swift). Darstellung V5 hat den Platz; die konsistente Antwort auf Monomorphisierung: ein generisches `?T` ist ein Optional um das, was `T` ist — `first<T>(xs: T[]): ?T` mit `T = ?int` ist `??int`, `Map<K, ?V>.get(k): ??V` unterscheidet „fehlt" von „null", `Iterator<?T>` wird möglich. Ebenen werden über **Narrowing** erreicht, keine neue Syntax (kein `Some`) | Abflachung (Kotlin `String??` = `String?`), Verbot (C#, Lyric 4 — die vier gemessenen Löcher im generischen Rumpf sind die Kosten des Verbots) |
| O2 | **Ein bloßes `T` ist opak**: keine Null-Operation (`== null`, `??`, `!`, `match null`) auf einem Ausdruck vom Typ `T`; nur auf `?…`. Folgt aus „Constraints an der Deklaration geprüft"; schließt die vier Löcher mit einem Satz. *Die Null-Operationen bleiben verboten; der **Typtest** gegen ein `T` mit Interface-Schranke ist seit 2026-12-24 erlaubt (RF4, Nachtrag unten; Ziel 5.3, nicht gebaut)* | Rust, Swift |
| O3 | Narrowing narrowt die **Bindung** um eine Ebene (`!= null` in `if`/`while`/`&&`/frühem `return`); ein danach zugewiesenes `var` verliert die Verengung; `if let`/`while let` bleiben | Kotlin, TypeScript, Lyric 4 |
| O4 | `?.`-Ketten **flachen ab** (`a?.b?.c` ist `?R`, Swift — das Ergebnis kann nur einmal fehlen); `??` rechtsassoziativ, lazy, schält eine Ebene; `!` Panik mit Position, schält eine Ebene; **keine Zuweisung durch `?.`** (Tür) | — |
| O5 | **Optional-Member über `extend<T> ?T { map, flatMap, orElse, filter, … }`** in der stdlib — `?T` ist ein Typkonstruktor, den generische Extends (T7) erreichen, wie `T[]` | Rust `impl<T> Option<T>` |
| O6 | `?T == ?T` über **bedingte Konformanz** (`Equatable` wenn `T` es ist; `null == null` true; `x == 5` mit `x: ?int` über Koerzion, T3); `Hashable` ebenso; **keine Ordnung auf `?T`** (Swift; Rust's `None < Some` überrascht mehr als es nützt) | — |

## T5 — `Self` und statische Interface-Member: **entschieden** (2026-09-28)

- **`Self`** ist der konformierende Typ innerhalb eines Interfaces (Rust, Swift). Unter
  Monomorphisierung ist ein Constraint-Aufruf ein direkter Aufruf; `Self` kostet nichts.
- **Objektsicherheitsregel**: ein Interface mit `Self` außerhalb der Receiver-Position oder mit
  statischen Membern ist **nur als Constraint** nutzbar, nicht als Wert; der Compiler sagt es an
  der Verwendungsstelle („benutze es als Constraint"). Rust „dyn-compatible", Swift.
- **Statische Member: ja** — `static fn parse(s: string): ?Self`, `static fn default(): Self`,
  `static let ZERO: Self` (assoziierte Konstante; seit der Runde 2026-12-20 schreibt sich eine Konstante zur Übersetzungszeit `const ZERO: Self`, KW4); nur durch einen Constraint aufrufbar
  (`T.parse(s)`). C# 11 „static abstract members" für generische Mathematik.
- **Bibliotheksaufteilung**: `Equatable`, `Hashable`, `Ordered`, `Display`, `Default`, `Parse`,
  `Clone` über `Self` (homogen); `Add<Rhs>`, `Mul<…>`, `Index<K>`, `Into<T>` mit Typparametern
  (heterogen by design), mit Default-Typargumenten (T18) als `Add<Rhs = Self>`. Die
  Mehrfachkonformanz `Equatable<Tag>, Equatable<int>` entfällt; heterogene Gleichheit wäre ein
  eigenes `EquatableWith<T>`.
- Verworfen: Parameter-Form `Equatable<T>` (C#, Java, Kotlin, Lyric 4 — jeder Typ nennt sich
  zweimal, und die Objektsicherheit war der einzige Grund dagegen).

## T6 — Assoziierte Typen: **entschieden** (2026-09-28)

**Assoziierte Typen kommen als neue Interface-Member-Art hinzu (`type Item;`), neben
Typparametern — nichts wird ersetzt, der Entwickler wählt je Interface, auch gemischt.**

| | Typparameter `Interface<T>` | Assoziierter Typ `type Item` |
|---|---|---|
| Wer wählt | Aufrufer / Konformanz-Deklaration (**Eingabe**) | der konformierende Typ, einmal (**Ausgabe**) |
| Mehrfachkonformanz | ja, sinnvoll (`Vec2 :: [Add<Vec2>, Add<float>]`) | nein — genau eine je Typ, Aufrufe eindeutig |
| Generischer Code | `T` muss von außen kommen oder aus Konformanzen gesucht werden | **`I.Item` wird vom Typ abgelesen** — `collect<I :: [Iterator]>(it: I): I.Item[]`; Iterator-Ketten inferieren ohne Annotation (Rust), was M33 in Lyric 4 per Konvention nachbauen musste |
| Fixierung | — | `Iterator<Item = int>` als Interface-Wert (Fat Pointer muss `next()` typisieren; Rust `dyn Iterator<Item = i32>`) und als Constraint mit Bedingung |
| Beide zusammen | `interface Index<K> { type Output; fn get(k: K): Output }` — Schlüssel Eingabe, Ergebnis je Schlüsseltyp Ausgabe | |

**Richtlinie für die Standardbibliothek** (kein Compilerzwang): Eingaben als Parameter (`Add<Rhs>`,
`Index<K>`, `Into<T>`, `From<T>`), Ausgaben assoziiert (`Iterator.Item`, `Iterable.Iter`,
`Index<K>.Output`, `Add<Rhs>.Out`). Wer `Iterator<T>` als Parameter schreibt, darf das und
verliert die Ketteninferenz — der Compiler sagt es an der Aufrufstelle. Preis: `type Item;`,
Typpfade `I.Item`, die `Item =`-Schreibweise. C#/Java haben nur Parameter und leben mit
`IEnumerable<T>`-Mehrdeutigkeit.


## T7 — Generische Extends, bedingte Konformanz, Kohärenz: **entschieden** (2026-09-28)

| # | Regel | Vorbild |
|---|---|---|
| X1 | **`extend<T> List<T> { … }`**, mit Constraints: `extend<T :: [Display]> List<T> :: [Display] { … }` — die `extend`-Form bedingter Konformanz (die deklarationsseitige existiert seit 4.x) | Rust `impl<T: Display> Display for Vec<T>`, Swift `extension … where` |
| X2 | **Extends auf eingebauten Konstruktoren**: `extend<T> T[]`, `extend<T> ?T`, `extend<T> Range<T>`, Tupel fester Arität — der Mechanismus, der Arrays, Optionals, Ranges ihre Member gibt (T13, O5) | Rust `impl<T> [T]`, `impl<T> Option<T>` |
| X3 | **Kohärenz whole-program**: je (Typinstanz, Interface) genau eine Konformanz; Duplikat = Fehler an beiden Stellen. **Keine Orphan-Regel** — Rust braucht sie wegen getrennter Kompilierung, wir kompilieren whole-program (L7); ein Extend darf in jedem Modul stehen | — |
| X4 | **Keine Spezialisierung**: überlappende generische Extends sind ein Fehler | Rust (Spezialisierung seit Jahren instabil) |
| X5 | Extends fügen Methoden und Konformanzen hinzu, **keine Felder** (Layout fix) | alle |
| X6 | Sichtbarkeit von Extend-Membern wie Modulmember (Bereich 7); sichtbar, wo das Modul importiert ist | Rust, Swift, Kotlin |

## T8 — Inferenz: **entschieden** (2026-09-28) — bidirektional je Statement

Die Klasse von C#, Kotlin, Swift: der **erwartete Typ fließt von außen nach innen**, Typen von
innen nach außen, Unifikation innerhalb eines Statements. **Keine Whole-Function-Inferenz**
(Rust, OCaml): sie kauft nur `let v = List.new(); v.add(1)` und zahlt mit nichtlokalen Fehlern
und einer Interaktion mit Überladung, die keine Sprache mit beidem gut gelöst hat. Schnell,
weil ohne Subtyping (T3) — Swift's Langsamkeit kommt aus Subtyping × Überladung × Literale.

| Position | Regel |
|---|---|
| Zuweisung, Argument, Rückgabe, Initializer-/`with`-Feld | Typparameter aus dem erwarteten Typ: `let xs: int[] = zero();` |
| Literale | adaptieren (T1b); ohne Kontext `int`/`float` |
| `null`, `[]`, `.Member` | Typ aus dem Kontext; ohne Kontext Fehler mit Vorschlag |
| Lambda | Parameter aus dem erwarteten Funktionstyp, Rückgabe aus dem Rumpf; ohne erwarteten Typ Parameter annotieren |
| `if`/`match`-Arme | jeder Arm koerziert zum erwarteten Typ; ohne erwarteten Typ bestimmt der erste Arm, kein LUB |
| Generische Argumente | **Unifikation innerhalb des Aufrufs** statt „erste Bindung gewinnt": `same(1, s)` → `T = string`, Fehler am Literal |
| Koerzion | nach der Unifikation, nie darin (T1c, T3) |
| nicht inferiert | ein Typparameter ohne Vorkommen in Argumenten oder erwartetem Typ; eine Variable aus späterer Verwendung |

Kleinigkeiten: `_` als Platzhalter in Typargumenten (`collect<_, List<int>>(it)`, Rust);
partielle Listen nur über `_`; explizite Typargumente bleiben; **Rückgabetypen immer
annotiert** (Signatur ist der Vertrag, auch für Fehlermeldungen und den Cache); `var x: int;`
mit Definite Assignment bleibt, **`var x;` ohne Typ nein**.

## T9 — Vereinigungstypen gegen Enum ohne Zeremonie: **entschieden** (2026-09-28)

> **Teilweise überholt 2026-11-18** durch TM1–TM6 ([Runde Typ und Typmenge](#runde-2026-11-18--typ-und-typmenge)):
> `[A, B]` ist eine Typmenge, die anonyme Form des `sealed interface`. `?T` bleibt eigen.

**Keine Vereinigungstypen `A | B` in 5.0.** Enum-Ergonomie stattdessen; die Union bleibt eine
**Tür, die rein additiv ist**: sie käme nach T3 nur als Koerzion (kein Subtyp-Gitter, kein LUB),
also verbaut nichts, was 5.0 entscheidet.

Was sie wäre: ein anonymes Enum (Tag + Union inline, V6), Eintritt nur an Stellen mit Zieltyp,
Austritt per Typtest — kommutativ, assoziativ, abflachend. Was sie kauft: Summen ohne
Deklaration an Signaturen, Rückgabe-Alternativen ohne Wrapper (`int | ParseError`), `?T` als
`T | null`.

| Warum nicht | |
|---|---|
| zweiter Summenmechanismus neben `enum` | jede Folgefrage (Synthese, Formatierung, Exhaustiveness, Serialisierung) zweimal |
| Abflachung in Generics | `f<T>(x: T \| string)` mit `T = string` — die Union verschwindet an der Instanz, in monomorphisiertem Code |
| `?T` als `T \| null` macht `??T` prinzipiell unmöglich | das Iterator-Ende könnte nicht `null` sein; TypeScript's `find`-Problem, Rust kann `Option<Option<T>>` |
| Überladung wächst um eine Dimension | `f(int)`, `f(string)`, Aufruf mit `int \| string` |
| rekursive Unionen brauchen parametrisierte rekursive Aliase (T15) | sonst ist `Json` nicht schreibbar |
| keine Sprache hat Unionen ohne Subtyping darunter | TypeScript, Scala 3, Crystal, Python alle mit Gitter; C#, Go, Rust, Swift, Kotlin, Java bewusst ohne Unionen |

**Enum-Ergonomie, zugesagt an Bereich 4/8**: Swift's **implizites Member bei bekanntem
Zieltyp** (`find(.Name("x"))`, `return .Missing;`, `match (id) { .Int(n) => … }`); Synthese von
`Equatable`/`Hashable`/`Display` (M10); Typ-Patterns auf Interface-Werten (T11) für offene
Typmengen; einzeilige Deklaration bleibt. Der `Json`-Fall ist ein rekursives Enum (Rust, Swift);
der `Result`-Fall gehört zu Bereich 5. `?T` bleibt ein eigener Typkonstruktor — T4 entscheidet
`??T` frei.

## T10 — `Any`: **entschieden** (2026-09-28)

**`Any` ist das leere Interface in `std.core`** — kein Feature, ein Name. `let a: Any = 5` ist
dieselbe Koerzion wie zu jedem Interface (Wert geboxt, V7); heraus über `is`/Typ-Pattern (T11);
`Any[]` ist das heterogene Array. Nichts konvertiert unaufgefordert dorthin — die Koerzion
greift nur, wo der Zieltyp `Any` ist. Guide: „meist willst du ein Enum oder ein Interface".

## T11 — Downcast und Typ-Patterns: **entschieden** (2026-09-28)

Billig durch V4/V7 (Typtest = Deskriptorvergleich; Downcast liefert bei Klassen die Referenz,
bei geboxten Structs eine Kopie).

| Form | Regel | Vorbild |
|---|---|---|
| Typ-Pattern im `match` | `match (shape) { c: Circle => …, r: Rect => …, _ => … }` | C#, Swift, Kotlin |
| `is` mit Narrowing | `if (shape is Circle) { shape.r }` — Bindung wird im Zweig zum konkreten Typ (Smart Cast), Regel wie O3 | Kotlin, C#, TypeScript |
| `as?` | **nein** — `as` ist die bit-nahe Konversion (T1d); `is` + Narrowing deckt den Fall | — |
| Interface → Interface | `x is Display` über die Konformanzliste im Deskriptor, lineare Suche | Go |
| Erschöpfung | Typ-Pattern-`match` braucht `_` (offene Menge) — außer bei **versiegelten** Interfaces (`sealed`, alle Konformer im Modul): **Bereich-4-Posten**, vorgemerkt | Kotlin, Java 17 |
| Bloßes `T` | **kein Typtest** (O2); dynamische Typisierung nimmt `Any` als Parametertyp. *Überholt für ein `T` mit Interface-Schranke: ab 5.3 erlaubt (Runde 2026-12-24, RF4, Nachtrag unten; noch nicht gebaut); ohne Schranke bleibt das Verbot* | Rust |

## T12 — `inout`-Parameter: **entschieden** (2026-09-28); Schreibweise in Bereich 8, **geändert 2026-09-30**

**Ein Parameter-Übergabemodus, kein Referenztyp** (Swift `inout`, Pascal `var`-Parameter):
der Parameter kommt per Ort (ein Zeiger, S1) und darf geschrieben werden. `mut fn` ist der
Sonderfall für den Receiver (gedacht als `fn f(&this: Self)`); der Modus ist dasselbe für jeden
Parameter — freie Funktionen (`swap`), Skalare (`increment(&n: int)`), eine Nicht-`mut`-
Methode, die einen *anderen* Ort schreibt (`multiplyInto(other: Matrix, &target: Matrix)`). „`inout`"
bleibt der Name des Konzepts in diesen Dokumenten; ein Wort der Sprache ist es nicht.

| Regel | |
|---|---|
| Argument | ein **`var`-Ort** nach M3 (Local, `var`-Feld unter `var`-Wurzel, Array-Element); kein Temporary, kein `let` |
| Aufrufstelle | **markiert**: `&x`, damit die Mutation sichtbar ist (Swift, C#) — dasselbe Zeichen wie in der Signatur |
| Optional | `&x: ?T` ist der Ort eines Optionals (der Aufgerufene darf `null` hineinschreiben); einen „optionalen Ort" gibt es nicht, und die Schreibweise hat keine Form dafür |
| Funktionstyp | das Zeichen am Anfang des Parameters: `fn(&int, string) -> void` (T17) |
| Entkommen | keine Closure fängt es (C3); nicht speicherbar (kein Referenztyp als Wert); Yield währenddessen harmlos (Aufrufer wartet auf demselben Stack) |
| Aliasing (`swap(&a, &a)`) | erlaubt, Wirkung undefiniert, dokumentiert — keine Exklusivitätsprüfung (Linie von M5) |
| Klassen-Parameter | `inout` biegt die *Variable* des Aufrufers um; erlaubt, selten |
| `mut fn` | darf `this` als `inout` weiterreichen (`normalize(&this)`); ein gewöhnliches `fn` nicht |
| C# `out`, `in` | **nein** (Rückgabe/Tupel); große Werte gehen als Zeiger, wenn niemand sie schreibt (02 ZS14, seit 2026-12-23), ohne Zeichen in der Signatur |
| `ref`-Rückgabe (Ort im Backing-Speicher, statement-gebunden) | **Tür**, nicht 5.0; Get/Set-Rückschreibung (M4) deckt `list[0].x = 1` — *seit 2026-12-23 gilt `&` auch an Bindungen und Rückgaben (`fn at(i: int): &T`, ZS18), und die Rückschreibung entfällt* |

**Schreibweise — Bereich 8 (Y1)**: **kein Wort, ein Zeichen, und das Zeichen steht am
Parameter, nicht am Typ** — Deklaration `fn swap<T>(&a: T, &b: T)`, Aufruf `swap(&a, &b)`
(Präfix-`&` war frei). `inout` (Swift) und `ref` (C#) verworfen; `mut`/`var` als Parameterwort
schieden ohnehin aus (Rust `mut x` = veränderliche lokale *Kopie*).

**Geändert am 2026-09-30 (Maintainer): `&x: T` statt `x: &T`.** Die erste Fassung schrieb den
Modus an die Typposition, gegen den ersten Satz dieses Abschnitts. Gründe:

| | `x: &T` (verworfen) | `&x: T` |
|---|---|---|
| Modus oder Typ | `&T` liest sich als Referenztyp (Rust, C++) und macht alles schreibbar, was oben verboten ist — `let r: &int`, ein Feld `f: &int`, eine Rückgabe `&int`, `List<&int>`, `(&int)[]` —, jedes mit eigener Diagnose | das Zeichen kommt in keinem Typ vor; die Grammatik kennt die verbotenen Formen nicht |
| Optional | drei Schreibweisen, eine sinnvoll: `&?T` (Ort eines Optionals), `?&T` und `?&?T` (optionaler Ort — gibt es nicht) | genau eine: `&x: ?T` |
| „Adresse" | `&` am Typ legt einen Zeigertyp nahe; Lyric hat keine nativen Zeiger | die Lesart „Zeigertyp" entfällt. Am Aufruf bleibt `&x` als „Ort von x" lesbar — das trifft zu: der Aufgerufene bekommt den Ort. Einen Adress-Operator als Wert gibt es nicht (`&x` nur in Argumentposition, Y4); *seit 2026-12-23 hat Lyric rohe Zeiger (ZS39), und `&x` gibt in `unsafe` und am `extern`-Aufruf die Adresse (11 ZS45, ZS3); der Ort an Bindungen und Rückgaben steht in ZS18* |
| Deklaration gegen Aufruf | verschieden (`a: &T` / `&a`) | gleich (`&a: T` / `&a`), wie C# `ref` |

Preis: die C++/Rust-Gewohnheit `&T` (gewollt aufgegeben — wer sie mitbringt, erwartet einen Typ
erster Klasse und bekäme keinen), und der Funktionstyp, der keine Parameternamen hat, braucht
die Regel „Zeichen am Parameteranfang" ausdrücklich (T17). Grammatik: ein Parameter ist
`'&'? Name ':' Typ`, ein Parameter im Funktionstyp `'&'? Typ`.

## T13 — Arrays, Views, Ranges, `T[N]`: **entschieden** (2026-09-28)

| # | Entscheidung | Verworfen |
|---|---|---|
| A1 | **`T[]`** bleibt Heap-Objekt, feste Länge, Referenz (V10); Member aus der stdlib über `extend<T> T[]` (X2) — nur `length` und Index sind Primitive | Compiler-Sonderfälle je Methode |
| A2 | **View-Typ `Slice<T>`** (Arbeitsname) in `std.core`: Struct {Innenzeiger, Länge}, 16 B, kopierbar, **teilt die Elemente** (schreibt durch); `arr[a..b]`, `arr[..b]`, `arr[a..]`, `arr[..]` erzeugen ihn ohne Kopie; die stdlib schreibt Member einmal auf `Slice<T>`, `T[]` gibt einen View von sich. Lebensdauer: für eine Sicht auf GC-Speicher hält der GC den Block (L1); eine geliehene Sicht (Parameter, lokale Variable, Rückgabe) folgt den Fluchtregeln ZS15–ZS17 (2026-12-23). Seit der Edition `"5.4"` liest `Slice<T>` und `Slice<mut T>` schreibt (ZS13); die Zeile beschreibt die Edition `"5"`. **`StringView`** (Name Bereich 10 B2; Arbeitsname war `str`) als unveränderlicher View auf UTF-8 (seit 2026-12-23 ausdrücklich eine lesende Byte-Sicht, ZS13); `s[a..b]` mit **Byte-Indizes und Panik an Nicht-Zeichengrenzen** (Rust); kein `s[i]` für Zeichen, `s.chars()` ist der Iterator. Das Array-Pattern `[first, ..rest]` bindet `rest` als View (Bereich 8) | Go-Slices als Primitiv (Aliasing ohne Marker, `append`), Swift `ArraySlice` (CoW, Original-Indizes), C# `Span` als eigener Typ neben `Slice` (Escape-Regeln am Typ; seit 2026-12-23 gelten Fluchtregeln für die eine Sicht, ZS15), Kopien (Java) |
| A3 | **Ranges als Typ je Form**: `Range` (`a..b`), `RangeInclusive` (`a..=b`), `RangeFrom` (`a..`), `RangeTo` (`..b`), `RangeFull` (`..`) — Structs in `std.core`; `Range`/`RangeInclusive` sind `Iterator`; `for (i in ..5)` ist ein Übersetzungsfehler; `for (i in a..b)` mit Range-Literal wird zur **Zählschleife** ohne Objekt (Rust). Die 4.x-Regel „Ranges sind keine Werte" fällt | ein Typ mit `inclusive`-Flag (Überlauf bei `0..=MAX` als halboffen, Laufzeitprüfung statt Typfehler) |
| A4 | **`T[N]` inline**: Werttyp mit `N` Elementen inline — `struct Mat4 { m: float[16] }` ohne Heap-Objekt, direkt ein C-Array an der FFI; `N` war in 5.0 **nur Literal**; seit der Runde 2026-12-20 (5.3) steht dort ein Literal, ein `const`-Name, ein Wertparameter oder Rechnen daraus (KW5–KW11), und `<const N: int>` ist keine Tür mehr; mehrdimensional inline `float[4][4]`, `T[][]` bleibt gezackt. `+` und `*` verketten und wiederholen auch `T[N]` (SM3); **View auf `T[N]` nur heap-resident** (Feld eines Objekts, Element eines `T[]`) — ein View auf ein Stack-Local dürfte den Frame nicht überleben; Stack-`T[N]` wird `inout` weitergereicht oder kopiert; *seit 2026-12-23 (5.4) ist eine geliehene Sicht auf ein Stack-`T[N]` erlaubt, solange sie den Frame nicht verlässt (ZS15)* | Rust `[T; N]`, Go, Zig, Swift `InlineArray` |

## T14 — Index-Familie: **entschieden** (2026-09-28)

| # | Regel | Vorbild |
|---|---|---|
| N1 | `interface Index<K> { type Output; fn get(k: K): Output }`, `interface IndexSet<K> { fn set(k: K, v: …) }`; `x[k]` = `get`, `x[k] = v` = `set`; `x[k].f = v`/`x[k].bump()` über einen Ort (`get` gibt `&Output`, ZS18; die Get/Set-Rückschreibung aus M4 entfällt seit 2026-12-23), ohne Ort ein Fehler | Rust, Swift, C# |
| N2 | `T[]`, `Slice<T>`: `Index<int>` → `T`, `Index<Range…>` → `Slice<T>`, `IndexSet<int>`; `string`/`str`: `Index<Range…>` → `str` | — |
| N3 | `Map<K, V>`: `Index<K>` mit `Output = ?V` (`m[k]` liefert `?V`, wirft nicht); `IndexSet<K>` | Kotlin |
| N4 | **Index-Typ `int`**; kleinere Ganzzahltypen weiten (T1c), `uint64` braucht `as`; negativ = Panik | Swift, C#, Kotlin |
| N5 | **Bereichsprüfung immer**, Panik, in 5.0 nicht abschaltbar (Go); `unchecked`-Profil als Tür | — |
| N6 | **Vom-Ende-Index als Klammer-Zucker**: `^n` **nur innerhalb von `[…]`**, statisch ersetzt durch `<Ausdruck>.length - n` — `xs[^1]`, `line[..^1]`, `buf[^4..]`; verlangt `length: int` am indizierten Ausdruck; `^0` als Bereichsende gültig, als Einzelindex Panik; **kein `Index`-Typ**, keine Konformanz, keine Laufzeitdarstellung. Bereich 8 bestätigt das Präfix-`^` neben XOR | C# (`Index`-Struct, verworfen als zu schwer); Python negative Indizes (verstecken Bugs, verworfen) |

## T15 — Aliase, `opaque type`, Newtype: **entschieden** (2026-09-28)

- `type Name = …` bleibt transparent, **parametrisiert erlaubt** (`type Pair<T> = (T, T)`,
  `type Handler = fn(Event) -> void throws IoError`) — Rust, Swift.
- **`opaque type` entfällt** (auch für C-Handles; der C-Typ ohne Inhalt heißt `type Sqlite;` im `extern "C"`-Block, ZS42). Ein Ein-Feld-Struct `struct Meters { v: float }` hat unter V2
  exakt das Layout von `float` (C garantiert es, auch an der FFI); Synthese gibt
  `Equatable`/`Ordered`/`Display` per `:: […]`; `with` und Feldzugriff ersetzen das
  Doppel-`as`. Rusts Newtype-Muster; Handles an der Host-Grenze werden Ein-Feld-Structs.

## T16 — Tupel: **entschieden** (2026-09-28)

Benannte Elemente `(x: int, y: int)` mit Zugriff `.x` **und** `.0`; **Namen sind
Übersetzungszeit-Etiketten**, `(x: int, y: int)` und `(int, int)` sind derselbe Typ (C#; Swift
macht Labels zum Typ und zahlt mit Konversionsregeln). Keine Arität 1, kein leeres Tupel (`void`
bleibt). Patterns/Destructuring bleiben. Gleichheit/Hash/Display bedingt synthetisiert.

## T17 — Funktionstypen: **entschieden** (2026-09-28)

`fn(A, B) -> R` bleibt, Closures und freie Funktionen einheitlich (V8). **`throws` im
Funktionstyp** (`fn(int) -> int throws ParseError`; ohne `throws` wirft er nichts) — Fehlerform
Bereich 5. Instanziierte generische Funktion als Wert **ja** (`map(ident<int>)`, ein
Funktionszeiger nach Monomorphisierung); die uninstanziierte bleibt verboten (Rust). Methode als
Wert (`obj.method`) ergibt eine Closure, die `obj` fängt (C2). Keine Varianz (T3), keine
benannten Parameter im Typ. Ein `inout`-Parameter (T12) trägt sein Zeichen am Anfang des
Parameters: `fn(&int, string) -> void`. Das `&` gehört dort zur Parameterliste und ist kein
Typkonstruktor — `fn(?&int)`, `(&int)[]` und `List<&int>` sind nicht schreibbar. Dasselbe gilt für `keep` (ZS40, seit 2026-12-23): es steht im Funktionstyp vor dem Typ, `fn(keep Slice<int>) -> void`, und ist kein Typkonstruktor.

## T18 — Typparameter-Hygiene: **entschieden** (2026-09-28)

| | Entscheidung |
|---|---|
| Phantom-Parameter | **erlaubt, ohne Warnung** — typisierte Handles (`Id<User>`); Rust verbietet es nur wegen Varianzinferenz |
| `<T :: [int]>`, `<T :: [Meters]>` (ein Struct) | **Fehler**: ein Constraint nennt ein Interface. *(Das Beispiel hieß bis 2026-12-23 `<T :: [Plain]>`; `Plain` ist seit ZS22 ein Merkmal und gültig als Constraint.)* |
| doppelter Constraint | Fehler |
| **Default-Typargumente** | ja — `interface Add<Rhs = Self>`, `class Map<K, V, H = DefaultHasher>` (Rust, C++) |
| partielle Listen | über `_` (T8) |
| Wertparameter | 5.0 nur Literale in `T[N]` (T13); ab 5.3 `<const N: int>` mit Ableitung, Vorgabewert und Normalform (KW5–KW11) |
| höhere Kinds | nein; `FromIterator`-artige Interfaces decken den Fall |

## T19 — Grenzen der Monomorphisierung: **entschieden** (2026-09-28)

Divergenz: **immer Diagnose, nie Absturz** — Tiefenlimit je Instanziierungskette (Rust 128),
Meldung nennt die Kette; Instanzlimit mit klarer Meldung; Instanzen whole-program einmal (C3),
Sharing über Referenztypen als Optimierer-Tür (Bereich 11); der Cache (L7) hält Instanzen über
Builds; der 4.x-Verifier-Anteil (Hälfte der ~0.5 ms je Instanz) entfällt unter C-Emission.

## Review 2026-10-05 — Nachträge beim Bauen (M4–M8a)

Entscheidungen des Maintainers aus der Durchsicht der offenen Punkte vor dem Abschluss von M8a.
Die Kennungen sind die des Reviews; „Betrifft“ nennt, was die Zeile ändert oder schärft. Wo eine
ältere Zeile dieses Dokuments dem widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| M8a-2 | **Ein Initializer leitet Typargumente aus seinen Feldwerten ab** wie ein Aufruf aus seinen Argumenten (`Cell { v = 3 }` ist `Cell<int>`); der erwartete Typ hat Vorrang. Dasselbe gilt für **statische Member generischer Typen** (`Atomic.new(1)`): die Parameter des Typs unifizieren über die Argumente und den erwarteten Typ. Ein Parameter, den nichts nennt, bleibt ein Fehler mit Vorschlag | T8 |
| M6-24 | **Lambdas haben Ortsparameter**: `{ &n => n += 1; }` und `(&n) => …`, ihr Typ ist `fn(&T) -> R`. Eine Closure im Rumpf fängt den Ort nicht | T12, T17 |
| M4-2 | **Member von `T[N]`**: ein heap-residentes `T[N]` (Feld eines Objekts, Element eines `T[]`) reicht eine View herein und hat damit alle Slice-Member; auf einem lokalen `T[N]` sind sie ein Fehler mit dem Ausweg (`toArray()` kopiert). `length()`, `isEmpty()` und `toArray()` hat jedes `T[N]`. Ein `extend`-Block mit einem `T[N]`-Ziel ist ein Fehler | T13 A4 |
| A9f | **Schiebezähler**: jeder Ganzzahltyp, unabhängig vom linken Operanden (`uint >> int`). Ein Zähler, der negativ ist oder die Breite erreicht, ist eine Panik | T2 |
| M6-5 | **Geschriebenes `void`** ist erlaubt — ein Typ mit einem Wert (`?void`, `void[]`, `T = void`). Einen `void`-Wert an einen Namen zu binden oder einen Parameter vom Typ `void` zu schreiben warnt; generisch entsteht keine Warnung | — |
| M6-16 | **`Task<T> throws E`** trägt seine Fehlermenge wie ein Funktionstyp und eine Koroutine: am Typ, nur statisch, ohne zweiten Typparameter | T17 |
| M5-7, M6-6 | **`throws` hinter einem Rückgabetyp, der selbst eine Menge tragen kann** (Funktionstyp, `Task`, `Coroutine`), ist ohne Klammern ein Fehler: `(fn() -> int) throws E` oder `(fn() -> int throws E)`. Ausnahme: das `throws` einer Generatorfunktion gehört ihrem Generator | T17 |
| M4-1 | Die **Wertform eines Interfaces mit fixiertem assoziiertem Typ** (`Iterator<Item = int>` als Wert) kommt mit M8c | T6 |
| M4-5 | X3 bleibt, es gibt keine Orphan-Regel. Ein **Lint** (M12) warnt bei einer Konformanz, deren Typ und Interface beide aus anderen Paketen stammen. Er schweigt, sobald in einem Argument des Interfaces, auch verschachtelt, ein Typ des eigenen Pakets steht (`Mul<Matrix<float32>>`); ein Typparameter des Blocks zählt nicht, ein benanntes Argument (`Out = Vec3`) allein auch nicht (Maintainer 2026-12-29) | T7 X3 |

## Review 2026-10-07 — die offenen Punkte nach M8a

Entscheidungen des Maintainers aus der gemeinsamen Durchsicht der offenen Punkte, die der Lauf
R0–S16 gesammelt hat. Die Kennung ist der Slice, der den Punkt fand; „Betrifft“ nennt, was die
Zeile ändert oder schärft; die Uhr steht in der Zeile. Wo eine ältere Zeile dieses Dokuments dem
widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| S15a | **Explizite Typargumente am Methodenaufruf**: `it.collect<List<int>>()`, wie an einer Funktion (`empty<int>()`, Spec 03 §9.2 Regel 4) und ohne Rusts `::<>` — wie C# und Kotlin. Heute liest der Parser das `<` als Vergleich (`LYR-PAR0002`), und `collect()` geht nur über den erwarteten Typ. Uhr: M12 | T8 |
| S15a | **Eine Funktion bindet einen Typparameter über die Fixierung eines anderen**, wie ein Block (Spec 05 §13 Regel 2): `fn f<I :: [Iterator<Item = T>], T>(it: I)` leitet `T` aus `I` ab, obwohl `T` in keinem Parametertyp steht. Heute `LYR-SEM0060` an jedem Aufruf (03 §9.2 Regel 1 — spec-konform, aber eine Ungleichheit zwischen Funktion und Block). Uhr: M12 | T8, T6 |
| S15b | **`char`-Bereiche**: `'a'..'z'` und `'a'..='z'` sind Bereiche über `char` wie in Kotlin — für `c in 'a'..='z'` und überall, wo ein Bereich steht. Heute nur über Zahlen (`LYR-SEM0003`). Ob ein `char`-Bereich iteriert, entscheidet M8c mit. Uhr: M8c, mit den `char`-Prädikaten | A3, T13 |

## Review 2026-10-08 — die offenen Punkte aus M8b

Entscheidungen des Maintainers („alle Empfehlungen“) zu den offenen Punkten, die M8b S2–S9
gesammelt hat; Kennung, „Betrifft“ und Uhr wie im Abschnitt davor.

| # | Entscheidung | Betrifft |
|---|---|---|
| N2b | **Geschriebene Typen prüfen ihre Schranken** (Spec 03 §9.1 Regel 3: „written or inferred alike“): ein Durchgang über Signaturen, Felder und Annotationen prüft jede geschriebene Instanz gegen die Schranken ihrer Deklaration, wie Rusts WF-Prüfung. Heute kompiliert `fn f(s: Set<NoHash>)`, und erst ein Aufruf, der eine Instanz baut (`Set.new()`), meldet `LYR-SEM0028`; generische Aliase prüfen ihre Argumente schon am Gebrauch. Uhr: M12, mit den Diagnosen | T8 |
| S3 | **Ein Literal an einer View-Stelle bekommt den Elementtyp des Views**: `take([1, 2])` mit `take(s: Slice<uint8>)` prüft die Elemente gegen `uint8` wie `let a: uint8[] = [1, 2]` (Spec 03 §5.2 Regel 4, §5.1 Regel 2). Heute `LYR-SEM0001 cannot assign 'int[]' to 'Slice<uint8>'`; das leere `take([])` geht seit dem Fix nach S3. Uhr: M8c | T13 |

## Review 2026-10-09 — die offenen Punkte aus M8c

Entscheidungen des Maintainers („alle Empfehlungen“, `v` nach eigener Rückfrage) zu den offenen
Punkten, die M8c S1–S13 gesammelt hat. Die Kennung ist der M8c-Slice, der den Punkt fand;
„Betrifft“ und Uhr wie im Abschnitt davor; wo eine ältere Zeile dieses Dokuments dem
widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| S8b | **`is` und Typ-Pattern auf eingebauten Typen; `Any` nimmt sie** (T10 wörtlich: `let a: Any = 5`): `bool`, `char`, die zehn Zahltypen, `string` und `StringView` liegen hinter einem Interface-Wert in einer eigenen Box (S8b), deren Deskriptor den Typ nennt. `d is int`, `n: int => …` und `x in [int8, int16]` testen ihn **exakt** — ein `int8` ist kein `int`, nichts wird erweitert; ein Alias ist der Typ, den er nennt; ein `string` ist kein `StringView`. Die Ablehnung (`LYR-SEM0131`) war ein Rest aus M4, in S8b nur neu begründet. C#, Kotlin und Swift testen auf eingebaute Typen wie auf eigene. Verworfen: so lassen, bis ein Fall danach fragt — dynamische Werte (eine Konfiguration, ein `Any[]` aus einem Parser) fragen genau danach. Gebaut in M8c S15 | T10, T11 |
| S6 | **Ein Bereichsindex auf einem Typ, der einen View von sich gibt, ist der Bereich des Views** (Option a): `list[a..b]` ist `list.asSlice()[a..b]`, wie der Auto-View eines Strings; eine kleine Schnittstelle in `std.core` sagt, wer einen View gibt. Zwei Konformanzen von `Index` an einem Typ (T14 für `T[]`/`Slice<T>`) wären zwei `index` gleicher Arität, die D4 verbietet. Verworfen: auf eine Lösung für mehrere Konformanzen einer generischen Schnittstelle warten (04, Zeile M8c S7). Uhr: M8c S18 | T14 |
| S5 | **Ein Lambda, das `T` liefert, bindet kein `?U`** (`mapNotNull((s) => try int.parse(s))` → `LYR-SEM0060`): die Inferenz soll die Erweiterung `T` → `?T` als Bindung von `U` nehmen, wie Kotlin. Uhr: M12, mit den übrigen Inferenz-Punkten | T8 |
| S7 | **Ein offener Blanket schließt eine eigene Konformanz nur an seinen Instanzen aus** (bestätigt): `struct Meters :: [Into<int>]` steht, bis ein Modul `extend int :: [From<Meters>]` schreibt — dann `LYR-SEM0133` an der Konformanz des Typs, wie Rust; die Kohärenz fragt das ganze Programm | T7 |
| S3 | **`char`-Bereiche über ein internes `Step`** (bestätigt): `interface Step :: [TotalOrder]` in `std.core`, nicht `pub`, je ein Block für die acht Ganzzahltypen und `char`, wie Rusts `Step` — ein eigener Block für `Range<char>` neben dem für `Integer` wäre dieselbe Konformanz zweimal | T13 |
| S16 | **Ein Literal an einem generischen Parameter, den ein früheres Argument auf `T[N]` bindet, nimmt `T[N]` als Ziel** (Rückfrage nach S15–S19): `assertEq(x.toBytesBE(), [2u8, 1u8])` ist heute `LYR-SEM0001` „cannot assign 'uint8[]' to 'uint8[2]'“ — die Inferenz bindet `T` aus dem ersten Argument und prüft das Literal nicht gegen `T` als Ziel; `let want: uint8[2] = …` geht. Uhr: M12, mit den übrigen Inferenz-Punkten | T8 |

## Review 2026-10-12 — Nachtrag beim Bauen (M9a S11)

| # | Entscheidung | Betrifft |
|---|---|---|
| S11 | **Ein statisches Interface-Member mit Rumpf ist ein Default.** T5 ließ Statics nur deklarieren (`LYR-SEM0127`): ein Rumpf „liefe für keinen Typ“. Seit M9a S9 wird ein Default je Konformer an Ort und Stelle gesetzt — ein statischer genauso, `Self` der Konformer, `E.m(…)` und `T.m(…)` seine Instanz, ein eigenes Static des Konformers ersetzt ihn. Damit schreibt `std.core` R5s Enum-Reflexion (`Variants.all()`, `fromName`) als Default statt im Compiler, und ein Nutzer-Interface bekommt Fabriken mit Rumpf (`static fn two(): Self[] { … }`). `static let` deklariert weiter nur. Verworfen: die Statics als Quelltext synthetisieren (der zweite Mechanismus, den S10 gerade gelöscht hat) | T5; Spec 05 §2 Regel 2, 11 §4 Regel 5 |


## Review 2026-11-10 — die offenen Punkte aus M17 S5 und S6

Entscheidungen des Maintainers („alle nach Empfehlung“) zu dem, was die Lesung der Spec gegen
die Bereiche in M17 S5 und S6 fand. Die Kennung ist die der Liste im Plan (13, Nachtrag
2026-11-10); „Betrifft“ nennt die Zeile, die sich ändert; die Uhr steht in der Zeile. Wo eine
ältere Zeile dieses Dokuments widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| A4 | **`x[k].f = v` bleibt abgelehnt** (Spec 05 §12 Regel 9): das Zurückschreiben über `IndexSet`, das N1 für ein Feld eines indizierten Elements beschreibt, ist eine Tür nach 5.0. Bis dahin `var e = x[k]; e.f = v; x[k] = e;` | N1, T14 |
| D1 | **`T.from(…)` zwischen zwei Schranken desselben Interfaces wählt über die Argumente**, wie der Aufruf auf einem Typ (04 S7, entschieden 2026-10-22: über eine Schranke wählt die Instanz der Schranke): `<T :: [From<int>, From<string>]>` mit `T.from("abc")` nimmt `From<string>`. Heute findet die Suche die Überladung nicht. *Die Liste empfahl einen Fehler mit dem Rat, `From<int>.from(…)` zu schreiben; diese Form gibt es nach 04 S7 nicht, also folgt die Zeile 04 S7.* Uhr: M17 S12b | T18 |
| D2 | **Ein implizites Member an einem Parameter, dessen Typ ein Typargument festlegt** (`f<Signal>(.Red)` für `fn f<T>(x: T)`): die Position erwartet `Signal`, also gilt `.Red` dort wie an jeder Position mit einem Enum-Typ (`LYR-SEM0113` nur, wo keiner erwartet wird). Uhr: M17 S12b — prüfen, gebaut, wo es fehlt | T8 |
| D3 | **Wo die Unifikation eines Aufrufs scheitert, meldet sie** (T8, `same(1, "s")`): heute bindet das erste Argument `T`, die Meldung steht am zweiten. Beide Formen lehnen dasselbe Programm ab; der Ort der Meldung ist eine Tür nach 5.0 | T8 |

## Runde 2026-11-18 — Typ und Typmenge

Anlass: Wurfmengen (`throws [A, B]`) gab es an Funktionen, Coroutinen und `catch`, jeweils mit
eigener Regel und nur für Fehler; ein Typparameter konnte keine binden (`E` von `spawn`,
`Iterator.Error`). Grundsatz des Maintainers: **was die Sprache einführt, ist nicht exklusiv für
eine Sache.** Entschieden „alle nach Empfehlung“. Wo eine ältere Zeile widerspricht, gilt die
Zeile hier; **T9 ist damit teilweise überholt** (unten).

**Bestand, als Mengen gelesen.** Lyric hatte Typmengen schon, unter anderen Namen: das
Interface (offen, über Verhalten), das `sealed interface` (geschlossen, benannt, Spec 05 §10),
`Any` (alle), `never` (keine), die Catch-Bindung `catch (e in [A, B])` (geschlossen, anonym —
die einzige anonyme, und nur für Fehler, Spec 06 §4 Regel 6). Die Analogie: **`[A, B]` verhält
sich zu `sealed interface` wie das Tupel zum `struct`** — dasselbe, ohne Namen.

| # | Entscheidung | Betrifft |
|---|---|---|
| TM1 | **Ein Typ** sind Werte, Darstellung, Verhalten. Jeder Wert hat zur Laufzeit genau einen **konkreten Typ** (Skalar, `string`, Struct, Klasse, Enum, Tupel, Array, Funktion, `?T`). Eine Menge ist nie der Typ eines Werts, nur der statische Typ einer Stelle | T1, T10 |
| TM2 | **Eine Typmenge** ist eine Menge konkreter Typen, geschrieben als `interface` (offen, über Verhalten), `sealed interface` (geschlossen, benannt), `[A, B]` (geschlossen, aufgezählt, anonym), `Any` (alle), `[]` = `never` (keine). Ein konkreter Typ ist die Menge mit einem Glied: `[A]` ist `A` | T9, T10 |
| TM3 | **Ein Wert einer Menge kann, was jedes Glied kann**: jedes Interface, dem alle Glieder genügen — `[IoError, ParseError]` ist ein `Error`, `e.message()` geht (die Catch-Regel, verallgemeinert). Den Typ erfragen `is` und `match` (T11); über einer geschlossenen Menge ist `match` ohne `_` erschöpfend. Darstellung: die Box des Interface-Werts (V7) | T11 |
| TM4 | **Glieder**: jeder Typ außer `void` und `never`, ein Interface eingeschlossen. Mengen flachen ab (`[[A, B], C]` ist `[A, B, C]`); ein geschriebenes Doppel ist ein Fehler (`LYR-SEM0137`). **`?T` bleibt ein eigener, schachtelnder Konstruktor** (T4, `??T` ≠ `?T`) und ist als Glied ein Typ wie jeder: `[int, ?string]` | T4 |
| TM5 | **Wohin es passt**: `A` in `[A, B]`; `[A, B]` in `[A, B, C]` und in jedes Interface, dem alle Glieder genügen — als **Koerzion** an den Stellen von T3, nie als Subtyp, nie in einem Behälter (`A[]` ist kein `[A, B][]`, Spec 05 §11) | T3 |
| TM6 | **Überall, wo ein Typ steht**: Anmerkung, Parameter, Feld, Rückgabe, Typargument (`List<[int, string]>`), `throws`, `catch`; ein Typparameter bindet eine Menge | T18, Bereich 5 |

**Bewusst nicht.** `int8` ist kein Glied von `int`: zwei konkrete Typen, die Weitung (T1c) ist
eine Umwandlung, keine Mitgliedschaft. „Ganzzahl“ wäre eine eigene Menge (ein
`sealed interface` in std oder `[int8, …, int]`) — Thema der Schranken-Runde. `int64` bleibt
`int` (Alias). `string` und `StringView` bleiben zwei Typen.

**T9, gegen diese Zeilen gelesen.** T9 lehnte `A | B` ab; die Gründe, Stück für Stück:

| T9-Grund | mit TM1–TM6 |
|---|---|
| zweiter Summenmechanismus neben `enum` | `[A, B]` ist die anonyme Form des `sealed interface`, kein neuer Mechanismus; `enum` bleibt die Summe mit eigenem Namen und eigenen Varianten |
| `?T` als `T \| null` macht `??T` unmöglich | gilt nicht: `?T` bleibt eigen (TM4) |
| kein Gitter, kein LUB | gilt weiter: Koerzion (TM5), Inferenz ohne LUB (T3, T8) |
| Abflachung in Generics (`[T, string]` mit `T = string`) | **offen**, siehe unten |
| Überladung wächst um eine Dimension | ein Aufruf mit `[int, string]` passt auf `f(int)` und `f(string)` nicht; nur ein Parameter, der die Menge abdeckt, nimmt sie |
| rekursive Unionen brauchen rekursive Aliase | gilt weiter; `Json` bleibt ein rekursives Enum |

**`∩` und `∪` (entschieden 2026-11-18, nach Empfehlung).** `throws`/`catch` lasen `[A, B]` als
„eines davon“, jede `::`-Liste als „alle davon“ — mit TM2 kann `[…]` nur eines heißen.

| # | Entscheidung | Betrifft |
|---|---|---|
| TM7 | **`[A, B]` ist immer die Vereinigung, `A & B` der Schnitt.** `::` nimmt einen Typ (eine Menge), mehrere Anforderungen verbindet `&`: `struct S :: Display & Hash`, `fn f<T :: Display & Hash>`. `:: [Codable]` bleibt gültig, weil `[A]` `A` ist (TM2); eine `::`-Liste mit mehreren Gliedern wird abgelehnt, mit dem Hinweis auf `&` | 08 D5/D6 (Listenregel), Spec 02 §1 Regel 5, 05, 08 |
| TM8 | **`A & B` ist ein Typ wie jeder (TM6)**: ein Wert davon genügt beiden — ein Parameter `x: Display & Hash`, ein Interface-Wert, der beide Tabellen trägt. Operanden sind Mengen (Interfaces, `[…]`, `Any`); ein konkreter Typ als Operand ist er selbst, wenn er genügt, sonst `never` — als Fehler gemeldet. `&` bindet stärker als die Liste: `[A & B, C]` | 05 §2, T3 |

Kosten: die `::`-Listen mit mehreren Gliedern (Stand 2026-11-18 rund 160 in std, Book, Beispielen,
Konformanz) stellen mechanisch um; der Formatter kann es. Zu prüfen in der Spec-Runde: `&` in
Typargumenten eines Ausdrucks (`f<Display & Hash>(x)`) gegen die `<`-Auflösung (Spec 02 §6.3).
Die Attributliste `@[A, B]` ist keine Typliste und bleibt, wie sie ist.

**Offen, als Nächstes.**

1. ~~`∩` oder `∪` in Listen~~ — TM7.
2. ~~Doppel durch Einsetzen~~ — TM9.
3. ~~Zeitpunkt~~ — TM10.

**Doppel und Zeitpunkt (entschieden 2026-11-18, nach Empfehlung).**

| # | Entscheidung | Betrifft |
|---|---|---|
| TM9 | **Doppel durch Einsetzen verschmelzen still**: `[T, string]` mit `T = string` ist `[string]`, also `string` — es ist eine Menge. Nur ein **geschriebenes** Doppel bleibt ein Fehler (`LYR-SEM0137`) | TM4, T19 |
| TM10 | **Vor 5.0 nur, was 5.0 braucht**: (a) `&` statt Listen hinter `::` (TM7), damit die Schreibweise mit dem Release feststeht; (b) Mengen als Typargumente (TM6) — `E` von `spawn` bindet `[A, B]`, `Task<T> throws [A, B]` wird schreibbar (`LYR-SEM0238` fällt), `Iterator.Error` einer Coroutine mit Menge antwortet die Menge statt der Wurzel. **Nach 5.0, als Tür**: Mengen als Werttypen (TM3, TM5) und `A & B` außerhalb von `::` (TM8) | Plan 13, Spec 02/05/06/08/10 |

**Slices (spec-first).** TS1 — `&` hinter `::`: Grammatik, Ablehnung der Liste mit Hinweis,
Umstellung von std/Book/Beispielen/Konformanz, Formatter. TS2 — Mengen als Typargumente:
Bindung von `E`, Task-Menge, `Iterator.Error`; `LYR-SEM0238` retiriert mit seinem Pin.

**Was TS2 an der Grenze zu den Werttypen festlegt (2026-11-22).** Ein Typparameter, der eine
Menge bindet, steht auch an Wertstellen (`Result<T, E>` hält `Err(E)`). Bis Mengen Werttypen sind
(TM10, Tür), gilt: **eine Menge an einer Wertstelle ist ihre Wurzel `Error`**, und sie erfüllt
einen Constraint, wie die Wurzel ihn erfüllt — nicht, wie jedes Glied (TM3 kommt mit den
Werttypen). Sonst hielte der Checker `Result<int, [A, B]>` für `Debug`, weil A und B es sind, und
die Darstellung (die Box der Wurzel) könnte es nicht halten. Als Typargument und in `throws` bleibt
die Menge eine Menge und macht die Instanz. `Join<A, B>` reduziert verschiedene Teile auf die
Menge. Ein **geschriebenes** Typargument `<[A, B]>` bleibt Tür (mit den Werttypen): die Menge
kommt durch Inferenz und durch `throws` in einen Typ.

## Runde 2026-12-20 — Konstanten und Wertparameter (Lyric 5.3)

Anlass: `T[N]` nimmt als Länge nur ein Literal (T13 A4); ein Name darf in keinem Typ stehen, ein
Interface kann keine Länge je Implementierer nennen (10 S4b: `Digest.finish(): uint8[]`), und
`join(a: T[N], b: T[M]): T[N + M]` ist nicht schreibbar. Dazu fehlte der Sprache ein Wort für
„Wert zur Übersetzungszeit“: `static let` und Modul-`let` setzt die Laufzeit beim Start, und ob ein
Name in einem Typ stehen dürfte, hinge an einer Analyse des Initialisierers. Entschieden vom
Maintainer am 2026-12-20, Zielversion 5.3. Die Bindungsart steht hier, die Sichtbarkeit und der
Selbstimport in 07 (KW12–KW14), das Wort, die Grammatik und das Muster in 08 (KW15–KW18), die
Auswertung in 09 (KW19–KW21). Wo eine ältere Zeile dieses Dokuments widerspricht, gilt die Zeile
hier; T5, T13 A4 und T18 sind im selben Zug angepasst.

**Bindungsart.**

| # | Regel | Begründung | Vorbild |
|---|---|---|---|
| KW1 | **`const` ist eine dritte Bindungsart** neben `let` und `var`: ein Wert zur Übersetzungszeit. Sie steht auf Modulebene, im Rumpf eines Typs, in einem Interface und in einem Block. Im erzeugten C gibt es dafür nie eine Variable | Die Sprache braucht Namen, die in Typen stehen dürfen. Das Wort war abgelehnt, als eine dritte Bindungsart nicht lohnte (08 Y1) | Rust `const`, Zig |
| KW2 | **Nur ein `const`-Name darf dort stehen, wo die Sprache einen Wert zur Übersetzungszeit verlangt**: als Länge in `T[…]`, als Wertargument, im Initialisierer einer anderen `const`. Eine `const` liest kein `let` und kein `static let`, auch wenn dessen Wert ein Literal ist. *Entschieden 2026-12-23 (O12): ein fremdes `static let`, das ein `const`-Mitglied eines Interfaces erfüllt, gilt nur beim Lesen zur Laufzeit; als Länge (`uint8[D.size]`) ist es ein Fehler mit dem Vorschlag `const`* | Ob ein Name in einem Typ stehen darf, hängt an der Deklaration und nicht am Initialisierer; kein stilles Ausrechnen eines Laufzeitwerts | — |
| KW3 | **Der Compiler faltet daneben ein gewöhnliches, unveränderliches Modul-`let` mit konstantem Initialisierer**, als reine Optimierung ohne Zusage (5.2, 01 R5) | Tempo ohne neue Regel für den Nutzer | — |
| KW4 | **`const` in Typen und Interfaces**: `const size: int = 32;` im Rumpf eines Typs, `const size: int;` als Anforderung eines Interfaces. **`static let` bleibt** die unveränderliche Bindung im Namensraum eines Typs, die beim Programmstart gesetzt wird und Referenzen halten darf. Die Konstante je Instanz eines generischen Typs (07 M8a-3) ist damit eine `const` | Dieselbe Trennung wie auf Modulebene: `const` zur Übersetzungszeit, `let` zur Laufzeit | — |

**Wertparameter und Längen.**

| # | Regel | Begründung | Vorbild |
|---|---|---|---|
| KW5 | **Wertparameter schreiben sich `<const N: int>`.** Erlaubte Typen: alle Ganzzahltypen, `bool`, `char`, Enums ohne Nutzlast. Gleitkomma, Strings, Structs und Arrays sind eine Tür | Dasselbe Wort wie die Bindungsart. Gleichheit und Instanzschlüssel bleiben einfach (kein NaN, kein Vorzeichen der Null) | Rust stabil: Ganzzahlen, `bool`, `char` |
| KW6 | **Als Wertargument und als Länge in `T[…]` steht**: ein Literal, ein `const`-Name, ein Wertparameter oder Rechnen daraus mit `+ - * /` und Klammern. Keine Aufrufe, Vergleiche oder Shifts; mehr geht über einen `const`-Zwischennamen | `>` und `>>` stoßen sich mit dem Schließen der Typargumente (T8, Spec 02 §6.3); die Form passt zur Normalform (KW9) | — |
| KW7 | **Ableitung** aus Argumenttypen (`T[N]`, jeder generische Typ mit Wertparameter) und aus Array-Literalen an einer solchen Stelle; ausdrücklich der Reihe nach (`zeros<float32, 8>()`) oder benannt (`zeros<N = 8>()`). **Rückwärts durch Rechnen** nur für die lineare Form mit einer Unbekannten: `N + k`, `N - k`, `k * N` (Letzteres nur, wenn die Division aufgeht). Zwei Unbekannte in einem Ausdruck sind nicht ableitbar; die Meldung nennt den Ausweg | `tail` und `split` als Gegenstücke zur Verkettung sollen ohne ausgeschriebene Länge aufrufbar sein. Eine lineare Gleichung mit einer Unbekannten ist Arithmetik und kein Beweiser. Fällt die Rückwärts-Ableitung aus dem Zeitrahmen, wird sie ohne Bruch nachgereicht | — |
| KW8 | **Vorgabewerte**: `<const N: int = 64>`, nach KW6; ein Vorgabewert darf frühere Parameter nennen | Wie bei Typparametern (T18) | — |
| KW9 | **Normalform für Längen**: eine Summe von Produkten mit ganzzahligen Faktoren, sortiert, Gleiches zusammengezählt. `N + M` gleicht `M + N`, `N * 2` gleicht `N + N`. **Division** wird nur ausgerechnet, wenn beide Seiten bekannt sind; sonst ist `N / 2` ein unteilbarer Baustein, der nur sich selbst gleicht. Zwei Längen mit verschiedener Normalform gelten als verschieden; die Meldung zeigt beide. *Entschieden 2026-12-23 (O19): `const n = f(N);` im generischen Rumpf gleicht nur sich selbst; `const n = N * 2;` rechnet in der Normalform mit (`T[n]` gleicht `T[N + N]`)* | Ein generischer Rumpf wird einmal geprüft (Kopf dieses Dokuments), also muss der Checker Längen vergleichen. Kein Beweiser: die Regel lehnt Richtiges ab, nimmt aber nie Falsches an. Ganzzahl-Division rundet | Rust hat diesen Teil nicht stabil; Swift 6.2 erlaubt kein Rechnen |
| KW10 | **Eine Länge ist nie negativ und passt in `int`.** Verletzt eine Instanz das, ist es ein Übersetzungsfehler an der Stelle, die die Instanz verlangt | Erst die Instanz kennt den Wert | — |
| KW11 | **Der Instanzschlüssel trägt den ausgerechneten Wert** in fester Schreibweise, auf den Typ des Parameters gebracht; Enum-Werte mit vollem Pfad. `4`, `width` und `2 + 2` sind dieselbe Instanz. `typeName` und Meldungen zeigen diesen Text; eine Notiz darf sagen, woher ein Wert kommt. Im generischen Rumpf steht die Normalform im Schlüssel. Der Bau bekommt einen eigenen Test auf Eindeutigkeit des Schlüssels | Ein Typ hat einen Namen; der Schlüssel (T19, 01 L7) muss eindeutig sein | — |

**Bau**, in vier Stufen: N1 `const`; N2 Wertparameter mit Ableitung; N3 Normalform und
Rückwärts-Ableitung; N4 `+` und `*` auf `T[N]` (Verketten und Wiederholen, wie auf `T[]`, 10 C7);
dazu der Selbstimport (07 KW14) und der Lint (09 KW20). Gemessen vor dem Bau: comptime-Stellen
werden mit ihrer Zahl überproportional teurer (rund 100 µs je Stelle bei 1.000, rund 240 µs bei
10.000; die Ursache ist nicht einzeln gemessen). Das ist zu beheben, bevor `const` viele Stellen
erzeugt.

**Verworfen.**

| Weg | Warum nicht |
|---|---|
| Kein neues Wort, nur Falten | Ob ein Name in einem Typ stehen darf, hinge an einer Analyse (KW2) |
| `static let` als die Konstante in Typen | `static let` nimmt heute Aufrufe und Referenzen an und wird dann beim Start gesetzt (5.1.1 gemessen); die Regel hinge wieder am Initialisierer |
| Jeder comptime-Werttyp als Wertparameter | Gleichheit bei Gleitkomma und Structs ungeklärt (KW5) |
| Beliebige Ausdrücke als Wertargument | stößt sich mit `>`; im generischen Rumpf nicht vergleichbar (KW6) |
| Ein allgemeiner Gleichungslöser für Längen und für die Ableitung | ein Beweiser; KW7 und KW9 sind bewusst Arithmetik |
| Bereiche in der Signatur (`const N: int in 1..=64`) | deckt keine Zweierpotenz; Bedingungen stehen in `comptime assert` (08 KW16) |

**Entschieden 2026-12-23** (Durchsicht der offenen Punkte; die Befunde stehen in 10, „Nachtrag 2026-12-20“, 07 und 09):

- Die Zahlenkonstanten in den Interfaces der Standardbibliothek werden `const`; ein `static let` in
  einer fremden Konformanz zählt weiter mit einer Warnung (Gruppe `deprecated`, wie `deprecated-edition`) und ist ab der Edition `"5.4"` ein Fehler (10).
- Die Sonderregel von 07 M8a-3 für ein `static let` im generischen Typ entfällt (07).
- Eine `const` in einem Block einer generischen Funktion gilt je Instanz, ohne Typ- und
  Wertparameter im Initialisierer einmal (09). Was die Normalform mit einem Initialisierer tut, der
  eine Funktion nennt, ist dort noch zu bestätigen.

## Runde 2026-12-20 (2) — SIMD: die Typregeln (Lyric 5.3)

Aus der Runde „SIMD“ (Maintainer, 2026-12-20; Zielversion 5.3; Maßstab C++26 `std::simd` und
Highway). Die Kennungen heißen **SM1–SM19**; die Zuordnung zu den Regeln V1–V19 der Runde ist
V*n* = SM*n*. Hier stehen die Typregeln; `std.simd` selbst steht in 10 (SM1, SM2, SM6, SM8, SM9, SM15,
SM17–SM19), die Übersetzung und die Laufzeit in 01 (SM10, SM13, SM14, SM16, SM17), die Attribute in
09 (SM11, SM12), die Profilfelder in 11 (SM16). Aufbauend auf der Runde „Konstanten und Wertparameter“ (KW1–KW11): `Vec<T, const
N: int>` ist ein Wertparameter nach KW5, die Bedingung an `N` ein `comptime assert` (08 KW17). Zahlen,
die als **Vorversuch** gekennzeichnet sind, stammen aus einem Bericht mit `zig` 0.16.0 auf einem
Rechner (x86-64 mit AVX2, ohne AVX-512, Windows) und sind nicht unabhängig nachgestellt; nur die
Verhältnisse gelten, die Prozessläufe streuten bis rund 1,5-fach.

| # | Regel | Begründung | Vorbild |
|---|---|---|---|
| SM3 | **`+ - * / %` rechnen elementweise nur auf `Vec` und auf der Sicht `lanes`** über `T[]` und `Slice` (10 SM6). **Arrays, auch `T[N]`, verketten mit `+` und wiederholen mit `*`** (10 C7; Bau-Stufe N4 der Runde „Konstanten und Wertparameter“) — keine neuen Zeichen. Wie `==` auf einem `T[N]` (10, Review 2026-11-10, S4b) liefert der Compiler diese Operatoren, denn `extend` auf `T[N]` ist verboten (M4-2). `Vec` und die Sicht nehmen die Operatoren über `Add`, `Sub`, `Mul`, `Div`, `Rem` (04 D6) | Ein eigener Typ für Rechnen statt einer Schreibweise, die man vergessen kann: `a + b` heißt für jeden Typ eine Sache | C++26, Rust |
| SM4 | **Ein Skalar neben einem Vektor wird auf alle Elemente verteilt**, wenn er ein Literal ist oder genau den Elementtyp hat, links oder rechts. Keine Zahlumwandlung: ein `int` neben `Vec<float32, 8>` ist ein Fehler, auch wenn T1c weiten ließe | Formeln bleiben lesbar (`v * 2.0 + c`); die Auflösung nach 04 D6 (Konformanz nach dem Typ des rechten Operanden, Literale adaptieren, T8) bleibt eine; keine stille Umwandlung von Zahlen (T1c: nie `int` → `float`) | C++26; nicht Highway |
| SM5 | **Ganzzahl-Elemente: `+` prüft, `+%` läuft um** (T2). Die Prüfung rechnet als Vektor und prüft **einmal nach der Operation**; die Meldung nennt Operation und Zeile, nicht das Element. Division und Rest durch null prüfen vorher. Auch `+% -% *%` stehen auf `Vec` mit Ganzzahl-Elementen und auf der Sicht (08 Y4 ist angepasst) | Je Element zu prüfen und sofort abzubrechen verhindert die Vektorisierung. **Vorversuch** (L-Lauf, AVX2, 16.384 Elemente im Cache): Prüfung je Element rund 3,4-fach langsamer als umlaufend, als Vektor gesammelt 4–11 %; bei einer Million Elementen (speichergebunden) liegen alle innerhalb 10–25 %. Die Prüfung bleibt im Normalfall an | — |
| SM7 | **Die Umdeutung zwischen `T[N]` und `Vec<T, N>` ist ausdrücklich** (`Vec.from(a)`, `v.toArray()`) und kostenlos (gleiches Layout, SM1 in 10). Ein Array-Literal darf direkt an einer `Vec`-Stelle stehen (der Weg dafür ist `FromArrayLiteral`, 10 K4, T3) | Sonst wäre `a + b` je nach Zieltyp Verkettung (SM3) oder Addition | — |

**Stand zu SM7 (2026-12-29).** Die Umdeutung über `Vec.from(a)` und `v.toArray()` ist gebaut. Ein
Array-Literal direkt an einer `Vec`-Stelle (`FromArrayLiteral`) **fehlt noch**.

**Verworfen.**

| Weg | Warum nicht |
|---|---|
| Punkt-Operatoren (`.+`, `.*`) | ein vergessener Punkt wäre typgleich und still falsch |
| Prüfung je Element bei Ganzzahlen | Faktor 3,4 im Vorversuch; die Prüfung wäre faktisch tot |
| Stille Umdeutung zwischen `T[N]` und `Vec` | `a + b` hinge am Zieltyp (SM7) |
| Ausdrücke auf der Sicht, die erst bei der Zuweisung rechnen | ein eigener Mechanismus; Tür (10 SM6) |

**Entschieden (2026-12-23): die native Breite ist eine Funktion, keine generische `const`.**
`simd.nativeLanes<T>()` ist eine gewöhnliche Funktion (10 SM15). Wer die Breite als Wertargument
braucht, bindet sie in der Funktion an eine `const` (08 KW15) und nennt diese:

```
fn run(xs: float32[]) {
    const lanes = simd.nativeLanes<float32>();
    clampScale<lanes>(xs);
}
```

KW1 (`const` nur ohne Parameter) und KW6 (Wertargument: Literal, `const`-Name, Wertparameter,
Rechnen daraus) bleiben, wie sie sind; das `>>` am Ende des Beispiels der Runde entfällt. Die `const`
rechnet nach 09 KW19 zur Übersetzungszeit; ihr Wert hängt von der Fassung ab (09 SM11) und gehört
als ausgerechneter Wert in den Instanzschlüssel jeder Instanz, die sie nennt (KW11).

## Runde 2026-12-23 — Zeiger, Sichten und Orte (Lyric 5.3–5.4)

Aus dem Neuaufriss von Speicher, Zeigern, C-Grenze und Bare Metal (Maintainer, 2026-12-21 bis
2026-12-23). Die Kennungen heißen **ZS0–ZS58** und gelten über die Bereichsdokumente hinweg: die
Typen und Zeiger stehen hier, Werte und Orte in 02, Fehler und Laufzeit in 01, Behälter, Text und
Geräte in 10, die C-Grenze und das Layout in 11, die Wörter in 08, die Attribute in 09, die Edition
in 07. Jede Regel nennt ihre Version: **5.3** Zahlen und C (rein zusätzlich), **5.4** Speicher mit
der neuen Edition `"5.4"` (07 V9), **5.5** Geräte. Brechendes kommt nur mit der Edition; Laufzeitregeln
ohne neuen Quelltext gelten für jede Edition (07 ZS47). Der Beispielcode zeigt die entschiedene
Form und übersetzt mit 5.1.1 nicht.

**Leitsatz der C-Grenze (ZS53, 11):** was `bindgen` übersetzt, übersetzt es ohne Raten und mit dem
richtigen Layout; alles andere lässt es weg und nennt den Grund.

### Das Modell

| # | Regel | Begründung | Verworfen | Ab |
|---|---|---|---|---|
| ZS0 | **Drei Schichten.** *Daten* sind Werte, deren Größe der Compiler kennt (Zahlen, Structs, `T[N]`). *Zeiger* zeigen auf Daten; auch `Slice<T>` und `StringView` sind Zeigerarten. *Behälter* besitzen Speicher und geben Zeiger heraus (`T[]`, `List`, `string`, Arenen, 10 ZS19–ZS21) | Jeder Typ hat eine Aufgabe; das passt unmittelbar auf C und auf Geräte | Paare aus Behälter und Sicht je Typ (C#); ein Folgentyp für alles (Go) | 5.4 |
| ZS1 | **Ein Zeiger hat eine von drei Rollen.** *Geliehen*: zeigt auf alles (GC-, Frame- und Rohspeicher), liegt nur in Parametern, lokalen Variablen und Rückgaben, Zugriff sicher; der Normalfall für Parameter. *Verwaltet*: zeigt nur in GC-Speicher, darf überall liegen, Zugriff sicher. *Roh*: zeigt auf alles, darf überall liegen, Zugriff in `unsafe` | Nur „geliehen“ nimmt jeden Speicher ohne Kopie und ohne `unsafe` an und braucht keinen GC — dieselbe Bibliothek läuft freistehend | Eine Familie wie in C (nichts davon sicher); zwei Familien, verwaltet und roh (Nim, Go): jede Bibliotheksfunktion bräuchte Kopie oder `unsafe` für Frame- und C-Speicher | 5.4 |
| ZS2 | **`&` leiht den Ort eines Werts** für die Dauer des Aufrufs: Werttypen, generischer Zustand, der ein Struct sein darf (`&h: H`), den Receiver einer `mut fn`. Eine Klasse ist schon ein Verweis; `&` vor einem Klassentyp bekommt einen Hinweis, wenn die Funktion den Parameter nie neu zuweist. Bestehender Code bleibt gültig | Ohne GC ist `&` das einzige Mittel, den Wert des Aufrufers zu ändern; vor Klassen steht es in Anwendungscode meist wirkungslos | `&` streichen; `&T` als vollen Typ | 5.4 |

### Zeiger und Zahlen an der Grenze

| # | Regel | Begründung | Verworfen | Ab |
|---|---|---|---|---|
| ZS39 | **Roher Zeiger: `*T` liest, `*mut T` schreibt, `?*T` darf null sein.** `mut` steht immer direkt vor dem, was geschrieben werden darf (`*mut T`, `Slice<mut T>`). `*` bindet wie `?`: `*uint8[16]` ist ein Zeiger auf ein Array, `(*uint8)[16]` ein Array aus Zeigern. Der Name `Ptr<T>` gilt in der Edition `"5"` weiter und ist dort derselbe Typ wie `*mut T` (07 ZS47) | Kurz auch bei Zeigern auf Zeiger; im Parser frei, `mut` ist schon reserviert | `Ptr<T>`/`Ptr<mut T>` (lang bei Schachtelung); eigene Namen `MutPtr<T>` (Swift) | 5.3 |
| ZS8 | **Schreibend geht still in lesend über**, die Gegenrichtung ist eine ausdrückliche Umwandlung in `unsafe`. `let`, Literale und String-Bytes gehen nur an lesende Parameter. Das `const` der Runde „Konstanten“ bleibt bei seiner einen Bedeutung (Übersetzungszeit, KW1) | Jeder C-Typ hat einen Lyric-Typ (`const T *` ↔ `*T`, `T *` ↔ `*mut T`); `mut` heißt wie in `mut fn` „darf schreiben“ | Ein Zeigertyp, `const` fällt weg (`bindgen` verlöre die Angabe); `*const T` (zweite Bedeutung für `const`) | 5.3 |
| ZS7 | **Null.** Es bleibt bei zwei rohen Zeigertypen, „nie null“ (`*T`) und nullbar (`?*T`), gleich groß; null ist die Adresse 0. `bindgen` liest die Angaben des Headers (`_Nonnull`, `_Nullable`, `nonnull`): „nie null“ wird nicht nullbar, ohne Angabe bleibt der Zeiger nullbar. Das Debug-Profil prüft am Aufruf, dass aus C keine Adresse 0 kommt, wo die Bindung „nie null“ sagt. `&x` und Sichten aus Lyric sind nie null | Eine mechanische Regel ohne Raten; der Compiler erinnert an die Prüfung, wo null möglich ist, und nur dort | Ein nullbarer Zeiger wie in C (Zugriff auf null erst als Panik); ein still auspackender dritter Typ | 5.3 |
| ZS10 | **Opake C-Typen.** Ein C-Struct ohne Definition wird ein erklärter Typ ohne Größe (ZS42): es gibt ihn nur hinter einem Zeiger; Lesen, Schreiben, Anlegen, `sizeOf` und ein Wert davon sind Übersetzungsfehler. Zeiger auf verschiedene opake Typen sind verschiedene Typen; `bindgen` schreibt je unvollständigem Struct eine Erklärung. Jeder rohe Zeiger geht still nach `*void`, zurück nur mit ausdrücklicher Umwandlung in `unsafe`; `typedef` auf eine Zahl bleibt ein transparenter Alias | Die Bindung verliert nichts, was der Header weiß; Verwechslungen zweier Handles fängt der Compiler | `*void` für jedes Handle (zwei Handles austauschbar); ein erzeugtes Hüll-Struct je Handle | 5.3 |
| ZS42 | **Schreibweise:** `type Sqlite;` im `extern "C"`-Block, neben den Funktionen | `extern "C"` sagt schon, wer den Inhalt kennt; `opaque type` ist für Lyric 5 abgeschafft (T15) | `opaque type Sqlite;`; `struct Sqlite;` | 5.3 |
| ZS5 | **`usize` und `isize`** sind eigene Typen, so breit wie ein Zeiger. Sie stehen an der C-Grenze (`size_t`, `uintptr_t`, `ptrdiff_t`, `intptr_t`), bei Adressen und im rohen Speicher (`sizeOf`, `alignOf`, Byte-Anzahlen, Zeigerabstand, `offset`). Längen, Indizes und Bereiche der Sprache bleiben `int`; Hashwerte, Dateigrößen und Zeit bleiben feste 64 Bit. Das hebt „kein `usize`“ in T1f auf | Roher Code und C rechnen in derselben Zahl, auch auf Zielen mit 32 Bit; der Alltag behält vorzeichenbehaftete Längen | `int`/`uint` selbst zeigerbreit (Go, Swift; hebt T1a auf); nur an der C-Grenze (der rohe Speicher bräuchte `as`); auch Längen und Indizes (Rust, Zig) | 5.3 |
| ZS6, ZS54 | **Weitung nach T1c, bestimmt über den auf allen Zielen garantierten Bereich; `usize` ist mindestens 16 Bit breit.** Still weiten `uint8`, `uint16` → `usize` → `uint64` und `int8`, `int16` → `isize` → `int`; `uint32` → `usize` braucht `as`, ebenso alles andere. `int` bleibt 64 Bit (11, Bare-Metal) | Was auf dem PC übersetzt, übersetzt auf jedem Ziel; kein neuer Mechanismus; 16-Bit-Ziele bleiben möglich | Alias von `uint` auf 64-Bit-Zielen (dieselbe Quelle übersetzte auf kleinen Zielen nicht); Mindestbreite 32 Bit (schließt 16-Bit-Ziele aus) | 5.3 |

### Sichten, Leihe und Orte

| # | Regel | Begründung | Verworfen | Ab |
|---|---|---|---|---|
| ZS13 | **Zwei Sichten.** `Slice<T>` liest, `Slice<mut T>` schreibt; schreibend geht still in lesend über, nie umgekehrt. `StringView` ist eine lesende Byte-Sicht, deren Bytes gültiges UTF-8 sind. Damit sind die Bytes eines `string` als lesende Sicht ohne Kopie erreichbar (10 S12d); an der C-Grenze geht die lesende Sicht an `const T *`, die schreibende an `T *`. In der Edition `"5"` ist `Slice<T>` derselbe Typ wie `Slice<mut T>` (07 ZS47) | Unveränderliches lässt sich ohne Kopie herausgeben; eine Signatur sagt, ob sie schreibt; dasselbe Wort wie bei rohen Zeigern | Eine immer schreibbare Sicht (A2 bisher); das Schreibrecht an der Bindung statt am Typ (Swift-Arrays, D) | 5.4 (Edition) |
| ZS15 | **Geliehenes darf zurückgegeben werden.** Eine geliehene Sicht darf Parameter und lokale Variable sein und zurückgegeben werden; sie darf nicht in einem Feld, einer globalen Variable oder einer Closure stehen. Feste Regel ohne Annotationen: das Ergebnis lebt so lange wie das kürzeste geliehene Argument; aus eigenen lokalen Variablen darf nichts zurückgegeben werden. Verwaltete Sichten bleiben so frei wie bisher. `LYR-SEM0115` fällt, wo eine geliehene Sicht genügt. Der Bau kann ohne die Rückgabe beginnen | Lokale Puffer und C-Speicher werden ohne Kopie lesbar; Text (`trim`, `split`) braucht die Rückgabe | Sichten nur auf GC-Speicher (A2 bisher); Geliehenes nur nach unten; benannte Lebensdauern (Rust `'a`); Flucht legt den Speicher auf die Halde (Go) | 5.4 |
| ZS16 | **Eine Sicht als Parameter ist geliehen.** Wer sie aufhebt (Feld, globale Variable, Closure), schreibt `keep` vor den Namen; nur verwaltete Sichten passen dort. Der Compiler erkennt den Fall im Rumpf und schlägt die Markierung vor. Felder sind immer verwaltet. Sind alle Argumente verwaltet, ist das Ergebnis es auch (`c.name = line.trim()` bleibt gültig) | Der häufige Fall braucht nichts; der Fehler fällt beim Autor auf statt beim Aufrufer | Unmarkiert = verwaltet, die Leihe markiert (D `scope`); der Compiler leitet es still ab; zwei Typen (C# `Span`/`Memory`) | 5.4 (Edition) |
| ZS40 | **`keep` steht vor dem Parameternamen** (`keep x: T`), an derselben Stelle wie `&`. Es ist nur in Parameterlisten ein Wort und bleibt als Name erlaubt. Es gehört zur Signatur: ein nachträgliches `keep` bricht Aufrufer; im Interface gilt es für alle Implementierungen, eine Implementierung darf nicht mehr behalten, als ihr Interface sagt; im Funktionstyp steht es vor dem Typ (`fn(keep Slice<int>) -> void`); am Aufruf schreibt man nichts | Liest sich als Satz; sagt wie `&`, wie der Parameter übergeben wird | Das Attribut `@Keep` (Swift `@escaping`); das Wort am Typ, `x: keep Slice<T>` | 5.4 |
| ZS17 | **Ein Struct ist so geliehen wie sein Inhalt**, ohne Markierung am Typ. (1) Ein geliehener Struct geht nicht in ein Klassenfeld, ein Element eines Halden-Arrays, eine globale Variable, eine Closure oder einen Interface-Wert. (2) `keep` gilt für jeden Parametertyp, auch `T` (`push(keep x: T)`). (3) In einen Ort von außen (`this`, `&x`) darf nur Geliehenes, das aus diesem Ort stammt. (4) Das Ergebnis einer Methode hängt am Inhalt von `this`, nicht an seinem Platz; eine Methode gibt keine Sicht auf eigenen Speicher zurück, der im Wert selbst liegt | Iteratoren und Adapter (Structs, die eine Sicht tragen) dienen beiden Rollen unverändert; ein Struct ist ein Wert und lebt nicht länger als seine Variable | Iteratoren über Geliehenes als Sonderfälle; markierte Struct-Typen, immer geliehen (C# `ref struct`); benannte Lebensdauern | 5.4 |
| ZS18 | **`&` steht an jeder Bindung:** Parameter, lokale Variable, Schleifenvariable, Muster und Rückgabe — nicht als Typ in Feldern oder Typargumenten. Die Fluchtregeln ZS15 und ZS17 Regel 4 gelten. Behälter der Standardbibliothek bieten Orte an, damit gehen `list[0].a = 7` und `for (&x in list) { x.a = 5; }` ohne Kopie. Die Get/Set-Rückschreibung als allgemeine Form (02 M4) entfällt; ein Behälter ohne Ort meldet den Fehler von M4. `x[k] op= v` (10 M8a-1) bleibt | Lesen und Schreiben ohne Kopie, als Erweiterung von `&` statt eines neuen Zeigertyps; die Begründung der Schreibweise am Parameter (T12) bleibt | Rückschreibung durch den Compiler (get, ändern, set); ein Ort nur innerhalb der Anweisung; `&T` als voller Typ | 5.4 |
| ZS41 | **Schreibweise von `&` an Bindungen.** `var &p = a[0]` schreibt in den Ort, `let &q = a[1]` liest ihn ohne Kopie; `for (&x in xs)`; `Shape.Circle(&r)`; Rückgabe `fn at(i: int): &T` mit `return &this.items[i];`. Rechts steht ein Ort; der Name bleibt an seinem Ort (`x = 3` schreibt in den Ort, umbinden geht nicht); `var &p` braucht einen schreibbaren Ort; in Schleife und Muster ist `&` schreibbar wie am Parameter; wer einen schreibbaren Ort aus `this` herausgibt, ist eine `mut fn` | `let` und `var` behalten ihre Bedeutung; alle Formen sind im Parser frei | `let &x` immer schreibbar und kein `var &x`; `&` auf beiden Seiten, `var &x = &list[0]` (C#) | 5.4 |

```lyric
fn sum(xs: Slice<int>): int { … }                         // schaut hin
fn fill(target: Slice<mut int>, value: int): void { … }   // schreibt
pub mut fn push(keep x: T): void { … }                    // hebt auf
pub mut fn at(i: int): &T { return &this.items[i]; }      // gibt einen Ort her
```

### Reine Daten

| # | Regel | Begründung | Verworfen | Ab |
|---|---|---|---|---|
| ZS22 | **`Plain` ist ein erklärtes Merkmal** (`struct P :: [Plain] { … }`), vom Compiler an der Deklaration geprüft. Eigener Speicher (10 ZS19–ZS21) nimmt nur `Plain`; Verweise auf Objekte gehen dort nur über `GcHandle`. Eingebaute Typen haben es von selbst; für fremde Typen ist es per `extend` nachreichbar. Geliehene Sichten sind nie `Plain` *(Nachtrag 2026-12-30, unten.)* | Ein neues Feld bricht an der Deklaration statt weit entfernt; es schließt das Loch in `LYR-SEM0099` bei generischen Funktionen | Vom Compiler abgeleitet (C# `unmanaged`); alles erlaubt, der GC durchsucht eigenen Speicher (D `GC.addRange`); alles in `unsafe` | 5.3 (der Prüfer), 5.4 (Behälter) |
| ZS58 | **Was `Plain` ist:** Ganzzahlen, Gleitkomma, `bool`, `char`, rohe Zeiger, `Vec`, `Mask`, `GcHandle`; `T[N]`, Tupel und `?T` aus `Plain`; Structs und Enums, die es erklären und nur `Plain`-Felder bzw. `Plain`-Nutzlast haben (Enums mit Nutzlast eingeschlossen). **Nicht:** `string`, `T[]`, `Slice`, `Map`, `List`, Klassen, Interfaces als Wert, Closures, `Error`. Das Layout ist das des Compilers (11 ZS28); ungültige Bitmuster (Enum, `bool`, `char`) sind der Bruch des Nutzers, die Debug-Hilfen prüfen beim Lesen *(Nachtrag 2026-12-30: `GcHandle` ist in 5.3 nicht `Plain`.)* | Ohne Enums mit Nutzlast taugte eigener Speicher nicht für Zustände und Nachrichten | Enums nur ohne Nutzlast | 5.3 |

**Vor dem Bau zu beweisen** (Plan 5.4): ob `std.iter` mit ZS17 auskommt, sonst gilt der markierte Typ als Rückfall; ab welcher Größe die Übergabe als Zeiger lohnt (02 ZS14); die Kosten der Leihsperre (10 ZS19) in `List`.

**Türen.** Ein Besitzer als nicht kopierbarer Struct mit automatischer Freigabe (10 ZS20); Zeiger und Länge als ein Sicht-Parameter, sobald `bindgen` Längenangaben lesen kann (11 ZS4); die Angabe der Lebensdauer an C-Funktionen (Swift `__lifetimebound`, 10 ZS26); ein nie änderbarer Array-Typ, ausgelöst durch das Teilen zwischen Threads (02 ZS23).


## Nachtrag 2026-12-24 — Die Prüfung paralleler Rümpfe beim Übersetzen (Lyric 5.3)

Aus der Runde „Jobs“ (Maintainer, 2026-12-24; Kennungen J, Gesamtbild in 06). **(E)** = mit der
Empfehlung vorgelegt, nicht einzeln bestätigt. Hier stehen die Regeln des Prüfers; die Funktionen
heißen in 10, das Attribut steht in 09, die Prüfung im Debug-Bau in 01.

| # | Regel | Begründung | Ab |
|---|---|---|---|
| J2 (Prüfer) | **Der Compiler leitet je Funktion ab**, welche Modul-`var` sie schreibt und durch welche Parameter sie schreibt. Ein Rumpf, der parallel läuft (der Parameter trägt `@Parallel`, 09 A11), darf nur `Plain`-Daten (ZS22, ZS58) in seinem eigenen Abschnitt schreiben; `Atomic`, `Mutex` und `Channel` sind immer erlaubt; Objekte aus einer Liste von Klassen darf er nicht ändern, weil dasselbe Objekt zweimal darin stehen kann. Die Ableitung folgt allen Aufrufen, ohne dass an den aufgerufenen Funktionen ein Attribut steht. Ein Verstoß im **eigenen Paket** ist ein Fehler mit der Aufrufkette, im **fremden Paket** eine Warnung. Aufrufe über ein Interface oder einen Funktionswert sieht der Prüfer nicht; dort meldet er nichts | Findet auch die ausgegliederte Zeile; ein Paket bricht seine Abnehmer nicht durch eine innere Änderung | 5.3 |
| J3 (Prüfer) | **`@Parallel` am Parameter**: geprüft wird die Lambda an der Aufrufstelle. Ruft eine Funktion ihren Parameter in einem parallelen Rumpf auf, ohne dass er das Attribut trägt, schlägt der Compiler es vor. Ein Rumpf aus einem Feld oder einer Funktion bleibt ungeprüft. **(E)** `parallelMap` trägt es auch: Warnung in 5.3, Fehler ab Edition `"5.4"` (07 ZS47); `Thread.spawn` und `pool.spawn` nicht | Kein neues Stück Typsystem (09 T7) | 5.3 |

**Vor dem Bau zu messen.** Die Ableitung je Funktion muss in die 5 % Prüfzeit passen; sonst prüft der
Compiler zuerst nur den Text des Rumpfs und die Ableitung kommt später. Der Prüfer braucht `Plain`
(ZS22, ZS58): ohne ihn gibt es für J2 nichts zu prüfen.


## Nachtrag 2026-12-24 — Typtest gegen einen Typparameter und `T :: [Any]` (Lyric 5.3)

Aus der Runde „Reflexion“ (Maintainer, 2026-12-24; Kennung RF4, Beleg lyric#851; das Gesamtbild
steht in 09). **Entschieden, Ziel 5.3, nicht gebaut.** **(E)** = mit der Empfehlung vorgelegt, vom
Maintainer nicht einzeln bestätigt.

| # | Regel | Begründung | Verworfen | Ab |
|---|---|---|---|---|
| RF4 | **Ein Typtest gegen einen Typparameter ist erlaubt, wenn `T` eine Interface-Schranke hat** (`T :: [Any]` oder enger): `x is T`, `v: T => …` im `match`, je Instanz gesenkt (ein generischer Rumpf wird weiter einmal geprüft). **(E)** Ist `T` selbst ein Interface, fragt der Test nach der Konformanz wie `x is Display`. Ohne Schranke bleibt das Verbot (T11, O2); die Meldung schlägt die Schranke vor. Dazu wird **`T :: [Any]` repariert**: jedes Struct, jede Klasse, jedes Enum und jeder eingebaute Typ erfüllt es, und ein `T` mit dieser Schranke wird zu `Any`; `int[]` und `?int` erfüllen es nicht, das ist ein Fehler am Aufruf | Am Kopf steht, dass die Funktion Typen zur Laufzeit prüft; sinnlose Aufrufe fallen beim Übersetzen auf | Ein Typtest ohne Schranke (bliebe beim Verbot) | 5.3 |

**Gemessen (5.1.1, 2026-12-24), warum die Reparatur dazugehört.** Hinter `Any` unterscheidet ein
Typtest `int`, `string`, `List<int>`, `List<string>`, Struct und Klasse richtig, hinter einem
Interface ebenso. Ein Array (`int[]`), ein `?int` und ein anderer Interface-Wert (`Shape`) werden
nicht zu `Any` (`LYR-SEM0001`). Ein Wert vom Typparameter wird nicht zu `Any`
(`fn keep<T>(value: T): Any { return value; }` ist `LYR-SEM0001`); mit `T :: [Any]` prüft der Rumpf,
aber der Aufruf mit einem Struct scheitert mit „type 'P' does not satisfy constraint 'Any'“
(`LYR-SEM0028`). Das widerspricht der Doku von `Any` („which every struct, class and enum value
conforms to“) und TM2 („`Any` (alle)“).

**Für den Bau.** 03 T11 (Zeile „Bloßes `T`“), O2 und die Doku von `Any` anpassen; der Test gegen `T`
wird je Instanz gesenkt. Gehört zu Strang N2 (Generics).

---

**Bereich 3 ist damit vollständig entschieden** (T1–T19, 2026-09-28).

## Nachtrag 2026-12-30 — `Plain`, wie in 5.3 gebaut

- **`GcHandle` ist nicht `Plain`** (anders als ZS58, und ZS22 „Verweise auf Objekte gehen dort nur über
  `GcHandle`“): es ist gebaut als Klasse, also selbst ein verwalteter Verweis. In eigenem Speicher steht
  `asPtr()`, und `GcHandle.from` macht daraus wieder den Griff. Ob `GcHandle` ein Struct wird, klärt
  sich mit den Behältern (5.4).
- **Von selbst** haben es auch `extern "C" fn`-Zeiger, `union` und `bits`.
- **Die schlichten Werttypen aus std erklären es selbst** (Zeit, Netz, Terminal, Bereiche unter der
  Schranke `T :: [Plain]`, die Aufzählungen ohne verwaltete Nutzlast). Grund: zwei Pakete, die beide
  `extend Duration :: [Plain]` schrieben, bauten nicht zusammen (eine Konformanz je Typ und Interface).
