# 04 — Abstraktion und Dispatch

Lebendes Dokument des Bereichs 4. Fragen D1–D15, je **entschieden** oder **offen**. Basis:
`03-typsystem.md` (`Self`, statische Member, assoziierte Typen, Objektsicherheit, Typ-Patterns,
Koerzion statt Subtyping, generische Extends, Kohärenz ohne Orphan-Regel) und `02-wertmodell.md`
(`==` nur über `Equatable`, Identitäts-Marker, `mut fn` erzwungen).

## Bestandsaufnahme Lyric 4

Aus `../interfaces.md` (48 Fragen), `../overloading.md` (41), Guide, Spec §4.3a/§5:

- **Interfaces**: `::` deklariert Konformanz; auf einem Interface Eltern (Implikation, keine
  Wertkonvertierung); mehrere Eltern, Diamant erlaubt, kein Overriding von Chain-Membern.
  Default-Methoden: eigener Member gewinnt. §5.4 sagt „eigener Member, Extension, Default" —
  gemessen: vtable-Zeile hält den Default, konkreter Pfad die Extension, monomorphisierter Pfad
  sieht keine Extension (**drei Pfade, drei Antworten**). Zwei Defaults gleichen Namens aus zwei
  Interfaces werden angenommen; `let a: I1 = C{}` → `i1`, `let b: I2 = C{}` → `i2`.
  Mehrfachkonformanz seit 3.0; Orphan-Regel `SEM0041`; Objektsicherheit teils unbenannt
  (slotloses Interface darf kein Wert sein). `catch` auf Interfaces seit 4.6. Fehlt: Felder im
  Interface, Upcast auf Eltern-Interface, `==` auf Interface-Werten, `sealed`, Super-Aufruf,
  privat gehaltene Konformanz, `extend` auf Interface (angenommen, dann `IR0001`). Struct →
  Interface-Wert: Kopie, dann geteilt (im Lowering begründet, in der Spec unbenannt).
- **Klassen**: Referenz ohne Vererbung; Felder, Methoden, `static let`/`fn`; **keine
  Konstruktoren**, nur Initializer; keine Member-Sichtbarkeit; `mut` nicht erzwungen (Uhr).
- **Überladung**: frei seit 3.0, §4.3a präziser als der Compiler. Gemessen: exakter Treffer
  gewinnt; nur Rückgabetyp → abgelehnt; kein Konversionsrang; Constraints in der Auswahl nicht
  gefragt; Typargumente am Aufruf ignoriert; Lambdas stimmen nie ab; Auswahl **vor**
  Monomorphisierung (`k(x)` mit `x: T` findet nichts); auf Primitiven keine Menge; Sichtbarkeit
  je Importstil anders; exponentiell in der Tiefe (49,7 s bei 24); Mangling positionsabhängig.
  **Sechs Auswahlalgorithmen** (Aufruf, Member, Extension, Operator, Interface-Default,
  `as`/`Into`), messbar verschieden.
- **Operatoren**: `Add<T, R>` u. a. mit zwei Typargumenten, Multi-Konformanz nach rechtem
  Operanden; `Equatable<T>`, `Ordered<T>`, `Into<T>`; `++`/`--` außerhalb der Interfaces;
  fehlend `Neg`, `Rem`, Bit-Ops, `Contains`.
- **Synthese**: Entwurf, nichts gebaut.

## D1 — Vererbung: **entschieden** (2026-09-28) — keine; Delegation `by`

**Keine Klassenvererbung.** Interface-Verfeinerung mit Defaults bleibt (Eltern als
Implikation; ob ein Kind-Wert zum Eltern-Wert koerziert: D10), dazu **`sealed`** (D8) und
**Delegation als Sprachfeature** (Kotlin `by`).

| Modell | Warum nicht |
|---|---|
| Einfache Klassenvererbung (C#, Kotlin, Swift, Java) | unter V3 billig (VTable im Deskriptor, Upcast = Reinterpretation), aber Sprachkosten: `open`/`final`, `override`, `abstract`, `protected`, `super`, Konstruktorverkettung (D11 dreimal schwerer), ein vierter Auflösungspfad (D2), ein zweiter Dispatch-Mechanismus neben Interface-Tabellen, Struct/Klasse asymmetrisch, fragile Basisklasse — Kotlin und Swift bremsen das Feature mit `final` per Default. Die drei Nutzen (Hooks, Zustand mitnehmen, offene Hierarchie) decken Defaults, Delegation und Interface-Werte. **Nachrüstbar** unter V3, falls je nötig |
| Go-Embedding (befördert alle Member) | Schatten- und Mehrdeutigkeitsregeln; `by` ist Konformanz, nicht Einbettung |

**Delegation `by`**: `class Dog :: [Walker by legs, Named by tag] { legs: Legs, … }` —
jedes `Walker`-Member, das `Dog` nicht selbst schreibt, wird an das Feld `legs` weitergeleitet
(synthetisiert: `fn walk(d) { this.legs.walk(d); }`). `by` spart genau diese
Weiterleitungsmethoden und sonst nichts:

| Regel | |
|---|---|
| das Feld muss zum Interface konformieren (Fehler an der `by`-Stelle) | |
| eigene Member gewinnen; Interface-Defaults laufen auf dem **äußeren** Typ (`Dog` ist der Konformer; `let w: Walker = dog` zeigt auf den Dog) | |
| **kein `this`-Durchgriff**: `Legs.walk` läuft mit `this = legs`; ruft es `this.speed()`, ist das `Legs.speed()`, nie die Dog-Fassung — der Unterschied zur Vererbung und der Grund, warum es keine Fragilität gibt | |
| nur Interface-Member werden weitergeleitet, keine anderen Methoden oder Felder von `Legs` | |
| `let`- oder `var`-Feld; bei `var` austauschbar zur Laufzeit (Strategiemuster) | |
| mehrere Delegationen erlaubt; zwei Interfaces mit demselben Member an verschiedene Felder: Fehler an der Deklaration | |
| `mut fn`-Member auf einem Struct-Feld brauchen `var legs` (M4) | |
| für Structs erlaubt; `by` auf ein Interface-Feld (`legs: Walker`) erlaubt (dynamische Wahl) | |

## D2 — Dispatch: **entschieden** (2026-09-28) — eine Methodenmenge je Typ

„Drei Pfade, drei Antworten" entstand, weil ein Name aus zwei Mengen kommen konnte
(Typ-Methoden vs. Konformanzen). Keine Reihenfolge repariert das — nur eine Menge.

| # | Regel | Vorbild |
|---|---|---|
| R1 | Methodenmenge = eigene Member + inhärente Extension-Member + Konformanz-Implementierungen (eigene oder Default); **ein Name genau einmal**. Ein eigener Member `m` *ist* die Implementierung von `I.m` für jedes konformierte `I` (Signaturen müssen passen) | Lyric 4 |
| R2 | **Kollision = Fehler an der Deklaration**: inhärente Extension `extend T { fn m() }` neben einer Konformanz, die `m` per Default nimmt → „mach sie zur Konformanz-Implementierung oder benenne um". Whole-program prüfbar (X3) | Rust (inhärent gewinnt still) und Kotlin (Member gewinnt still) verworfen — dokumentierte Fallen |
| R3 | **Jeder Pfad liest dieselbe Menge**: statischer Aufruf, VTable-Zeile, Constraint-Aufruf; die VTable hält, was R1 ergibt | — |
| R4 | Im generischen Rumpf sieht `x: T` die Constraint-Member (O2) **plus generische Extends, deren Constraint `T` erfüllt** (`extend<T :: [Walker]> T { … }`, D15) | Rust blanket impl |
| R5 | Interface-Member **qualifiziert aufrufbar**: `Walker.describe(x)` (UFCS) | Rust, Kotlin `super<I>` |

## D3 — Default-Konflikte: **entschieden** (2026-09-28)

| Fall | Regel | Vorbild |
|---|---|---|
| `C :: [I1, I2]`, beide `greet` mit Default, `C` schreibt keins | **Fehler an der Konformanz**: `C` muss `greet` implementieren — eine Funktion für beide | Java, Kotlin; 4.x's stille Annahme mit je statischem Typ anderer Antwort fällt |
| `C` implementiert `greet` | implementiert beide; Signaturen müssen übereinstimmen | Java |
| zwei **verschiedene** `greet` je Interface | nur über getrennte Konformanzblöcke `extend C :: [I1] { fn greet() }` / `extend C :: [I2] { … }`; der Name ist **auf den Block beschränkt**: `c.greet()` ist ein Fehler („qualifiziere `I1.greet(c)`"), `let a: I1 = c; a.greet()` eindeutig | Rust (trait-scoped) |
| eigene Implementierung ruft den Default | `I1.greet(this)` (R5) — Swift's Protocol-Extension-Lücke geschlossen | Java `I1.super.greet()` |
| Diamant (ein Member über zwei Elternpfade) | ein Member, kein Konflikt | — |
| zwei Elternteile mit gleichem Namen aus verschiedenen Deklarationen | Fehler am Interface (bleibt) | — |

**Ein Name, eine Funktion je Typ — außer der Programmierer trennt ausdrücklich nach
Konformanzblock, und dann ist der unqualifizierte Aufruf verboten.**

## D4 — Überladung: **entschieden** (2026-09-28) — nur Arität

**Ein Name darf mehrere Signaturen haben, wenn sie sich in der Anzahl der Parameter
unterscheiden — nie nur im Typ.** Auswahl = Anzahl zählen, ein Kandidat. Keine Rangordnung,
kein Weitungsrang, keine Ambiguität am Aufruf, keine Wechselwirkung mit Inferenz (T8),
Generics, `inout`, `throws`, Operatoren. Mangling: Name + Anzahl, stabil.

- Default-Argumente (D5) und Arität sind derselbe Mechanismus: `f(a, b = 0)` ist `f(a)` und
  `f(a, b)`. Passen für irgendeine Argumentzahl zwei Signaturen, ist das ein **Fehler an der
  Deklaration**, nie am Aufruf.
- Typsuffixe (`absInt`, `maxInt`, …) gehen über **Generics + Interfaces** (T5: `Self`,
  statische Member; D6), nicht über Überladung — der Weg von Rust und Go.
- Operatoren (D6): eine Auflösung, die Konformanz zum rechten Operandentyp.

Gemessen als Grundlage: echte Überladungsmengen (gleicher Scope, gleicher Receiver, anderer
Typ) gibt es in der stdlib praktisch nicht, und die Typsuffix-Familien stehen nach anderthalb
Majors mit freier Überladung unverändert da — das Feature wurde eingeführt und nicht benutzt.

| Verworfen | Warum |
|---|---|
| freie Überladung, repariert (C#, Java, Swift, Kotlin) | der 41-Fragen-Katalog ist keine Implementierungsschwäche, sondern die Form, die freie Überladung in jeder Sprache annimmt (sechs Auflösungsalgorithmen, Rangordnung, exponentielle Auswahl, Signatur-Mangling); ihr einziger genannter Nutzen (Typsuffixe) ist generisch lösbar. Nimmt 3.0 zurück, mit 3.0's eigener Begründung („the shape Oil died of") |
| keine Überladung (Rust, Go, Zig) | verliert Fabriken (`of(hex)`, `of(r, g, b)`) und Bequemlichkeits-APIs, die Arität ohne jede Regelkomplexität deckt |

## D5 — Default-Argumente und benannte Argumente: **entschieden** (2026-09-28)

| # | Regel | Vorbild |
|---|---|---|
| F1 | **Der Default gehört zur Deklaration, einmal**: ein Interface-Member deklariert ihn, eine Implementierung darf keinen eigenen angeben (auch nicht denselben) — sie erbt ihn; jeder Aufrufpfad (statisch, virtuell, Constraint) liest denselben Ort. Schließt den gemessenen Drei-Leser-Befund | Kotlin |
| F2 | **Je Aufruf ausgewertet, im Scope der Funktion**, nach den Pflichtargumenten; darf frühere Parameter referenzieren (`fn sub(s: StringView, from: int = 0, to: int = s.length)`), kein `this` | Kotlin; Python (einmal bei Definition) und C# (nur Konstanten) verworfen |
| F3 | Defaults an jeder Position; ein mittlerer Default ist nur benannt überspringbar | Kotlin |
| F4 | zwei Signaturen, die für eine Argumentzahl beide passen: Fehler an der Deklaration (D4) | — |
| F5 | **Jeder Parameter ist benennbar** (`connect(host: "h", port: 80)`); **Parameternamen sind öffentliche API** (Umbenennung = Bruch für benannte Aufrufer) | Kotlin, C#, Python; Swift's externe Labels (zweite Namensmenge) verworfen |
| F6 | positionell vor benannt; benannte in beliebiger Reihenfolge; kein Name doppelt, keiner für einen positionell gesetzten Parameter | Python, Kotlin |
| F7 | Namen stimmen bei der Auswahl nicht mit (Arität wählt, D4); unbekannter Name → Fehler mit Kandidatenliste | — |
| F8 | `params` bleibt letzter Parameter, nicht benennbar; Trailing-Lambda bleibt (Bereich 8) | — |
| F9 | **Schreibweise `name: value`** — Zuweisung ist ein Ausdruck, `f(a = 3)` wäre eine Zuweisung als Argument; in Aufrufklammern kommen keine Typen vor. Struct-Initializer und Attribute behalten `=` (andere Klammern, W16 gelöst). Bereich 8 bestätigt | C#, Swift |

Guide: benannte Argumente für Konfiguration, positionelle für Daten.

## D6 — Operator-Interfaces: **entschieden** (2026-09-28)

Mit `Self`, assoziierten Typen und Default-Typargumenten: `interface Add<Rhs = Self> { type Out
= Self; fn add(rhs: Rhs): Out; }` — der homogene Fall ist `struct Vec2 :: [Add]` ohne
Zeremonie; heterogen `Mul<float>`, `Mul<Vec2>` mit `type Out = float`. **Defaults für
assoziierte Typen** (`type Out = Self;`) sind erlaubt.

| Operator | Interface / Regel |
|---|---|
| `+ - * / %` | `Add`, `Sub`, `Mul`, `Div`, `Rem` je `<Rhs = Self>`, `type Out = Self`. **Eine Auflösung**: `a * b` ist exakt `a.mul(b)`, Konformanz nach dem statischen Typ von `b`, Literale adaptieren (T8); zwei Konformanzen, die ein Literal beide nehmen → Mehrdeutigkeit, annotieren. §5.1's Versprechen gilt per Konstruktion. *Runde 2026-12-20 (SIMD): `Vec` und die Sicht `lanes` rechnen elementweise über diese Interfaces, ein Skalar verteilt sich (03 SM3, SM4); Arrays verketten und wiederholen (SM3)* |
| `-x` | `Neg { type Out = Self }` |
| `& \| ^ ~ << >>` | `BitAnd`, `BitOr`, `BitXor`, `BitNot`, `Shl<Rhs = int>`, `Shr` |
| `!x` | nur `bool`, kein Interface |
| `+=` u. a. | abgeleitet: `a = a.add(b)`, wenn `Out == Self` und `a` ein `var`-Ort; kein `AddAssign` (Tür) |
| **`++`/`--`** | **Ausdrücke** (Maintainer: C#-Form): Postfix liefert den alten, Präfix den neuen Wert, Schreibung sofort; Ziel jeder `var`-Ganzzahl-Ort (Local, Feld, Array-Element, `inout`) — schließt SPEC-RUNDE 1; Auswertung links nach rechts überall, Ziel vor Wert (C# §12.4.1); beide Formen auch als Statement; `x = x++;`/`x = ++x;` → Warnung; **nur Ganzzahlen**, eigene Typen schreiben `+= 1`; Überlauf Panik (T2). Verworfen: Go-Statement-Form, Swift's Streichung |
| `== !=` | `Equatable { fn equals(o: Self): bool }` (M10) |
| `< <= > >=` | `Ordered :: [Equatable] { fn compare(o: Self): ?Ordering }` — `?`, weil `float` partiell ist (Rust `PartialOrd`) |
| Sortieren, Schlüssel | `TotalOrder :: [Ordered] { fn totalCompare(o: Self): Ordering }` (Rust `Ord`). **`float`: `Equatable`, `Ordered`, aber weder `TotalOrder` noch `Hashable`** — `Map<float, X>` Übersetzungsfehler, `sort` auf `float[]` per `sortBy(float.totalCompare)` (IEEE-totalOrder). Beantwortet Korpus ★W5: `NaN != NaN` bräche jede Map-Suche |
| `x in xs` | `Contains<T> { fn contains(x: T): bool }` — Ranges, Arrays, `Slice`, `Set`, `Map` (Schlüssel), `string`/`str`; `!in` Bereich 8 |
| `x[k]` | `Index<K>`, `IndexSet<K>` (T14) |
| `as` | **nur numerisch** (T1d); Typkonversion als Methode `T.from(v)`/`v.into()` über `From<T>`/`Into<T>`, Auswahl über den erwarteten Typ (T8) — der `as`/`Into`-Mehrdeutigkeitsbefund verschwindet |
| `{x}` im f-String | `Display { fn show(): string }`; Debug-Form D7; **Nachtrag (Bereich 10 S6)**: zweites Mitglied `fn showTo(&out: StringBuilder): void` mit Default über `show()`, von f-Strings und Containern gerufen; `Debug` analog `debugTo` |

## D7 — Konformanz-Synthese: **entschieden** (2026-09-28)

**Form: die Konformanz ohne Körper** — `struct P :: [Equatable, Hashable] { … }` synthetisiert
(Swift). Kein `derive`-Wort. *Vorläufig bis Bereich 9* (Maintainer, 2026-09-29): die Begründung
„ein Attribut, das *tut*, gibt es bei uns nicht" ist die 4.x-Prämisse und für 5 **nicht**
übernommen; Bereich 9 entscheidet, was Attribute dürfen. Die Form über die Konformanzliste
kann auch dann die bessere sein — sie ist dann begründet, nicht geerbt.

| Interface | Synthese | Bedingung |
|---|---|---|
| `Equatable`, `Hashable` | feldweise, Deklarationsreihenfolge, konsistent | alle Felder konform |
| `Ordered`, `TotalOrder` | lexikographisch nach Deklarationsreihenfolge — nur auf Anfrage | alle Felder konform |
| **`Debug`** | **für jeden Typ automatisch, bei Bedarf** (`P { x = 1, y = 2 }`, Variantenname, Klassen mit Feldern); kein Opt-out | — |
| `Display` | **nie automatisch**; auf Anfrage = Debug-Form (löst Korpus W9: zwei Interfaces) | — |
| `Default` | feldweise aus `Default` der Felder oder aus Feld-Defaults (M14) | — |
| `Clone` | **folgt der Konformanz** (revidiert 2026-09-29, Bereich 10 B4): Wertfelder kopiert; ein Referenzfeld wird `clone()`d, wenn sein Typ `Clone` konformiert, sonst **Fehler an der Synthese** — es sei denn, das Feld trägt `@Shared` (Referenz kopiert: Parent-Zeiger, Dienste, Zyklen). Container bedingt (`extend<T :: [Clone]> List<T> :: [Clone]`). Rust; die flache Kotlin-`copy`-Form verworfen (Java/C#-Überraschung); kein zweites `DeepClone` | alle Referenzfelder `Clone` oder `@Shared` |
| `Identity` (M10) | Identitäts-`Equatable` + Adress-`Hashable`, nur Klassen | — |
| Enums | wie Structs; statische `variants()`/`fromName()` Bereich 9 | — |
| Tupel | automatisch bedingt (T16) | — |

Regeln: generische Typen **bedingt** synthetisiert (`struct Pair<T> :: [Equatable]` ⇒
`extend<T :: [Equatable]> Pair<T> :: [Equatable]`, Rusts `derive`-Bound); ein selbst
geschriebener Member ersetzt die Synthese für diesen Member (Swift); fehlende Feldkonformanz
nennt das Feld. **Liste in 5.0 fest im Compiler**; nutzererweiterbare Synthese (`ToJson`) ist
die Bereich-9-Frage (`comptime`-Kandidat, kein Makrosystem).

## D8 — `sealed`: **entschieden** (2026-09-28)

`sealed interface Shape { … }`: alle Konformer **im selben Modul** (Paketgrenze, sobald Bereich
7 sie definiert); `match` über Typ-Patterns dann **erschöpfend ohne `_`**; Konformer sind Structs
oder Klassen. Kein Doppel mit `enum`: Enum = geschlossene Varianten mit Nutzlast, versiegeltes
Interface = geschlossene Typen mit eigenen Methoden. (Kotlin, Java 17)

## D9 — Objektsicherheit: **entschieden** (2026-09-28)

**Wertfähig** (Fat Pointer) ist ein Interface, wenn: kein `Self` außerhalb der
Receiver-Position; keine statischen Member; **keine generischen Member** (als Constraint
erlaubt, als Wert unbenutzbar); assoziierte Typen im Werttyp **fixiert** (`Iterator<Item =
int>`). Sonst nur als Constraint; Diagnose an der Verwendungsstelle mit Grund. Die 4.x-Regel
„slotloses Interface darf kein Wert sein" **fällt** (`Any`). Default-Rümpfe mit `Self` sind
harmlos (je Konformer monomorphisiert). (Rust dyn-compatibility, Swift)

## D10 — Kind-Interface-Wert → Eltern-Wert: **entschieden** (2026-09-28)

**Ja, als Koerzion** (T3). Zero-Cost über **VTable-Präfix** (die Zeile des Kindes beginnt mit
den Slots des ersten Elternteils — 4.x-Layout); weitere Elternteile über die Konformanzliste im
Deskriptor. Nie implizit in Containern. (Go implizit, Rust seit 1.86)

## D11 — Klassenkonstruktion: **entschieden** (2026-09-28)

**Keine Konstruktoren.** Initializer `C { f = v }` bleibt die Primitive und der einzige Ort
für `let`-Felder; **Fabriken** `static fn new(…): C` tragen Validierung; mit
Member-Sichtbarkeit (Bereich 7) sind private Felder von außen nicht initialisierbar →
Fabrikpflicht, Invarianten sicher. Struct und Klasse symmetrisch. **Vorgemerkt Bereich 8**:
Aufrufsyntax `Point(1, 2)` als Zucker für `Point.new(1, 2)`. (Rust, Go; Kotlin/Swift-`init`
verworfen: zweite Deklarationsform, Verkettung, ohne D1 nicht nötig)

## D12 — Struct als Interface-Wert: **entschieden** (2026-09-28)

Der Übergang **kopiert** (V7 boxt), danach geteilt; unabhängige Kopie per Downcast (T11) oder
`Clone`. Die 4.x-Lowering-Regel wird Spec-Satz.

## D13 — `Clone`: **entschieden** (2026-09-28)

`interface Clone { fn clone(): Self }`, synthetisiert flach (D7); **`Self`-liefernd, also nur
Constraint** — durch einen Interface-Wert klont man per Downcast. `with` auf Klassen bleibt
nein (M6); `c.clone() with …` ist der Weg. (Rust)

## D14 — Interface-Member-Sichtbarkeit: **entschieden** (2026-09-28)

Interface-Member sind **immer öffentlich** (`pub` am Member ist ein Fehler); eine Konformanz
ist sichtbar, wo Typ und Interface sichtbar sind; **keine private Konformanz**; Sichtbarkeit des
Interfaces: Bereich 7. (Rust, Swift, Kotlin)

## D15 — Extensions: **entschieden** (2026-09-28)

Drei Formen: inhärent `extend T { … }`, Konformanz `extend T :: [I] { … }`, **generisch/
Blanket** `extend<T :: [I]> T :: [J] { … }` (X1/R4); ein Blanket-Extend schließt spezifische
`extend Foo :: [J]` aus (X4, Rusts Grenze). **`extend Walker { … }` auf ein Interface ist ein
Fehler mit Hinweis auf die generische Form** (Swift's Protocol Extension als zweite Schreibweise
verworfen). Statische Member ja, Felder nein (X5); Sichtbarkeit X6.

## Review 2026-10-05 — Nachträge beim Bauen (M4–M8a)

Entscheidungen des Maintainers aus der Durchsicht der offenen Punkte vor dem Abschluss von M8a.
Die Kennungen sind die des Reviews; „Betrifft“ nennt, was die Zeile ändert oder schärft. Wo eine
ältere Zeile dieses Dokuments dem widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| A5 | **Ein eigenes Member gewinnt gegen ein Blanket-Member** (`extend<I :: [Iterator]> I { fn count() … }`) am konkreten Typ; generischer Code nimmt das Blanket-Member. Das eigene Member bekommt eine **Warnung**. R2 bleibt für die inhärente Extension neben der eigenen Konformanz eines Typs. Grund: sonst bricht jede neue Methode eines Blanket-Blocks der std fremden Code | D2 R2 |
| A8 | **D9 gilt ganz**: ein generisches Member — auch mit Rumpf — macht das Interface als Wert unbenutzbar und ist je Konformer überschreibbar. Die 4.x-Regel (ein generisches Member mit Rumpf ist nicht überschreibbar) gilt nur noch im 4.x-Pfad, bis er `main` verlässt (M16) | D9 |
| M8a-7 | Mit A8 sind `exact<T>` und `clamping<T>` statische Member von `Integer` (10 Z4). `parse` mit Radix bleibt eine eigene Überladung je Ganzzahltyp: ein Interface überlädt nicht, und `Parse.parse(s)` gibt es schon | D9, D4 |
| M8a-5 | **Blanket-Block gegen Formblock**: ein Blanket-Block schließt einen Formblock nur aus, wo er die Form **erreicht** — die Form erfüllt seine Constraints über einen Block, der sie nennt. `T[] :: [Iterable]` steht damit neben „jeder Iterator ist Iterable“. Zwei Blanket-Blöcke gegeneinander bleiben ein Konflikt (kein Negativ-Schluss) | D15, 03 X4 |
| M8a-11 | **Eine Fixierung in der Elternliste eines Interfaces ist ein Constraint auf `Self`** (`interface Num :: [Add<Out = Self>]`); ein Konformer, dessen Antwort abweicht, erfüllt das Interface nicht | 03 T6 |
| M4-3 | `Default` für ein Enum schreibt man von Hand; es gibt keine Synthese | D7 |
| M4-4 | `Ordered` für ein Enum mit Nutzlast vergleicht die Variantenposition zuerst, dann die Nutzlast von links | D7 |
| M7-12 | **Ein Typ mit einem Feld, das ein Modul nicht nennen darf, ist dort nicht baubar** — weder per Initializer noch per `with`, auch wenn das Feld einen Default hat (Fabrikpflicht) | D11 |
| M7-12 | **Interface-Helfer** (`private fn` mit Rumpf, 07 S4): aufrufbar nur aus den Defaults desselben Interfaces, dort auch auf anderen Werten des Interfaces; ein Kind-Interface ruft ihn nicht | D14 |
| M8a-10 | `static let` steht auch im Rumpf eines Enums. Konstanten generischer Typen: 07 V5, M8a-3; ab 5.3 als `const` im Typ (03 KW4) | — |

## Review 2026-10-07 — die offenen Punkte nach M8a

Entscheidungen des Maintainers aus der gemeinsamen Durchsicht der offenen Punkte, die der Lauf
R0–S16 gesammelt hat. Die Kennung ist der Slice, der den Punkt fand; „Betrifft“ nennt, was die
Zeile ändert oder schärft; die Uhr steht in der Zeile. Wo eine ältere Zeile dieses Dokuments dem
widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| R4a3 | **Arität über Rumpf und Blöcke, wie die Spec sagt** (08 §1.2 Regel 1: die Member eines Typs sind ein Scope samt seinen Blöcken): zwei Funktionen eines Namens mit verschiedener Anzahl dürfen im Rumpf, in einem inhärenten Block eines deklarierten Typs, über Rumpf und Block und über zwei Blöcke stehen. Heute nimmt der Compiler nur Rumpf, Konformanzblock und den Block auf einem Builtin und lehnt die übrigen ab (`LYR-SEM0121`, dazu zwei Folgefehler an den Aufrufen). Spec 05 §3 Regel 1 heißt dann „eine Funktion je Name und Anzahl“. Uhr: M12 | D2, D4 |
| R4b | **Delegation gilt auch für generische Member**: ein an ein Feld delegiertes abstraktes generisches Member (`Outer :: [Tagger by inner]`, `fn tag<U>(u: U)`) bekommt einen synthetisierten generischen Weiterleiter, eine Funktion je Instanz. Heute `LYR-SEM0020` mit dem Rat, das Member am Typ zu schreiben (Prüfung 2026-10-07). Verworfen: generische Member von der Delegation ausnehmen — eine Ausnahme in Spec 05 §5 für eine Lücke der Senkung. Uhr: M12 | D1 |

## Review 2026-10-09 — die offenen Punkte aus M8c

Entscheidungen des Maintainers („alle Empfehlungen“) zu den offenen Punkten aus M8c S1–S13;
Kennung (der M8c-Slice), „Betrifft“ und Uhr wie im Abschnitt davor.

| # | Entscheidung | Betrifft |
|---|---|---|
| S3b | **Die Synthese vergleicht und hasht ein `T[N]`-Feld als Ganzes**: seit S3b ist `T[N]` selbst `Equatable` und `Hashable`, also schreibt die Synthese `a.f == b.f` und `this.f.hash(h)` wie für jedes Feld. Heute rollt sie das Feld aus — ein Struct mit `uint8[4096]` bekommt einen Ausdruck mit 4096 `&&`. Die Synthese wird in M9a eine `comptime`-Definition (A5); die Regel gilt dort weiter. Uhr: M8c S17 | D7 |
| S7 | **Ein Typ ist `From` einer Quelle — vertagt**: `struct Label :: [From<int>, From<string>]` hat zwei `static fn from` gleicher Arität (`LYR-SEM0085`/`SEM0086`, D4). Ob Member einer Konformanz an der Instanz unterschieden werden (Rusts mehrere `From` für einen Fehlertyp), entscheidet M12 zusammen mit den übrigen Fragen mehrerer Konformanzen einer generischen Schnittstelle; bis dahin bleibt D4, und ein Fehlertyp mit mehreren Quellen nimmt ein Enum als Ziel. Uhr: M12. **Entschieden 2026-10-22 (Maintainer), gebaut in M12b S8:** Konformanzen einer generischen Schnittstelle mit verschiedenen Argumenten stehen nebeneinander, ihre Member gleicher Arität werden an der Instanz unterschieden (D4 gilt je Konformanz); der Aufruf wählt über die Typen der Argumente, bei mehreren der Kandidat mit den eigenen Typen der Argumente (`3` ist `int`); über eine Schranke wählt die Instanz der Schranke. Keine qualifizierte Form `From<int>.from(…)`: ein statisches Member wird nicht über sein Interface gerufen (05 §4 Regel 2), eindeutig macht `as` | D4 |
| S9b | **Ein `string` nimmt den Zeugen seiner Konformanz vom View** (bestätigt): `extend string :: [Contains<char>] { }` wird vom `contains<P>` des `StringView` beantwortet, wo `string`s eigene Blöcke den Namen frei lassen — dieselbe Reichweite, die ein Aufruf hat. Ein eigenes `contains(x: char)` hätte das `contains` jedes Textes verdeckt | D15 |
| S13 | **`LYR-SEM0126` am geschriebenen Typ** (bestätigt; nachziehen): ein für einen Wert geschriebener reiner Constraint-Typ meldet sich dort einmal — Bindung, Parameter, Rückgabe, auch als Optional — und läuft als Fehlertyp weiter; Aufrufe und Gebräuche schweigen. Felder, Elemente von Arrays und Tupeln und Typargumente (`List<Equatable>`) melden es noch am Übergang. Uhr: M8c S18 | D9 |
| S18 | **`AsSlice<T>` sagt, wer einen View von sich gibt** (bestätigt nach S15–S19): `interface AsSlice<T> { fn asSlice(): Slice<T>; }` in `std.core`, nach dem Member, das `List` schon hatte; `List` ist eins. Nicht im Prelude (B2 nennt es nicht) — ein eigener Typ, der den Bereich will, importiert es | D4, D6 |


## Review 2026-11-10 — die offenen Punkte aus M17 S5 und S6

Entscheidungen des Maintainers („alle nach Empfehlung“) zu dem, was die Lesung der Spec gegen
die Bereiche in M17 S5 und S6 fand. Die Kennung ist die der Liste im Plan (13, Nachtrag
2026-11-10); „Betrifft“ nennt die Zeile, die sich ändert; die Uhr steht in der Zeile. Wo eine
ältere Zeile dieses Dokuments widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| A1 | **`I.m(this)` in der eigenen Implementierung von `m` erreicht den Default** (D3, wie entschieden): heute ruft es die Implementierung selbst und rekursiert, bis der Stack endet (`LYR-RT0006`) — es gab keinen Weg zum Default. Spec 05 §4 Regel 1 bekommt die Ausnahme: im Rumpf der Implementierung von `I.m`, mit `this` als Empfänger, ist `I.m(this, …)` der Default des Interfaces; ein Interface ohne Default für `m` lehnt den Aufruf dort ab. Überall sonst bleibt `I.m(x)` die Implementierung des Typs von `x`. Java schreibt dafür `I.super.m()`; eine eigene Form wäre ein zweiter Weg für einen Fall. Uhr: M17 S12b | D3 |
| A2 | **Eine Implementierung darf den Default eines Parameters wiederholen** — F1 fällt in diesem Teil, die Spec folgt dem Gebauten: der Compiler nahm es immer an, und ein Fall der Suite nutzt es. Eine Implementierung ohne Default erbt den des Interfaces | D5 F1 |
| A3 | **`++`/`--` nur auf Ganzzahlen**, wie D6 sagt: heute auch auf `float` — ein Inkrement um 1.0 ist kein Schritt zum Nachbarn, und `x += 1.0` sagt, was gemeint ist. Spec 08 §6.1 („a number“) wird „an integer“, der Fall `increment-gives-the-old-or-the-new-value` verliert seinen `float`-Teil. Uhr: M17 S12b | D6 |


## Review 2026-12-23 — Interfaces und die neuen Merkmale (Neuaufriss)

Aus dem Neuaufriss von Speicher, Zeigern und Bare Metal (Maintainer, 2026-12-23; Kennungen ZS, siehe
03). Was Interfaces berührt, steht hier; die Bedeutung steht an der genannten Stelle.

| # | Regel | Begründung | Verworfen | Ab |
|---|---|---|---|---|
| ZS22 (Konformanz) | **`Plain` ist ein Merkmal wie ein Interface ohne Member**: ein Typ erklärt es in der Konformanzliste (`struct P :: [Plain] { … }`), der Compiler prüft es an der Deklaration; ein fremder Typ bekommt es per `extend Fremd :: [Plain] { }` (D12). Als Constraint ist es gültig (`<T :: [Plain]>`); eingebaute Typen haben es von selbst (03 ZS22, ZS58) | Dieselbe Schreibweise für alles, was ein Typ „ist“; der Fehler steht am Typ | Vom Compiler abgeleitet, ohne Erklärung | 5.3 |
| ZS40 (Interface) | **`keep` im Interface** gilt für alle Implementierungen; eine Implementierung darf nicht mehr behalten, als ihr Interface sagt | Der Aufrufer kennt nur das Interface | — | 5.4 |
| ZS32 (Interface) | **`@NoGc` am Interface-Member** gilt für alle Implementierungen; eine Implementierung, die den GC-Heap berührt, ist ein Fehler an ihrer Konformanz (01 ZS32) | Bei einem Aufruf über ein Interface steht das Versprechen dort, wo der Aufruf geprüft wird | — | 5.4 |

---

**Bereich 4 ist damit vollständig entschieden** (D1–D15, 2026-09-28).
