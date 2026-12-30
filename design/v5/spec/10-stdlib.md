# 10 — Standardbibliothek

Lebendes Dokument des Bereichs 10. Fragen B1–B13, je **entschieden** oder **offen**. Basis:
`../stdlib.md` (35 Fragen, Fassung 2), `../collections.md` (41 Fragen), `../../stdlib-2.md`
(Zielbild 4.5/5.0), `stdlib/std/*.lyr` (4.6), Spec §11 — und die Entscheidungen der Bereiche
0–9, die einen großen Teil des Dossiers bereits beantwortet haben (Abschnitt „Schon
entschieden").

## Bestandsaufnahme Lyric 4

Aus `../stdlib.md` §1 (gelesen und gemessen auf 4.6):

- **Umfang**: 25 Module, 8 403 Zeilen Lyric, 723 Funktionen, davon 151 rumpflos (nativ), 138
  Registrierungen in 2 842 Zeilen `NativeRegistry.cs`; 17 Interfaces, **kein** I/O-Interface;
  37 `OrThrow`-Zwillinge, 5 `OrErr`-Formen; 7 `Display`-Konformanzen (nicht `List`, `Map`,
  `Set`, `JsonValue`, `Result`, die Fehlertypen).
- **Module**: `core, result, option, string, fmt, math, collections, iter, hash, random, time,
  test, task, json, encoding, bytes, io.path, io.file, io.console, io.error, io.stream, io.net,
  os, process, build`.
- **Befunde** (a–p): `println([1,2,3])` stirbt **in der Bibliothek** (IR0001 in `console.lyr`);
  `abs(-3)` ist still `float`; 13 Zahlentypen, 10 davon ohne jede Konformanz, `uint` ohne
  `Display`; `std.build` von jedem Programm importierbar und stirbt erst zur Laufzeit;
  Duration-Rechnung kostet `osAccess`; Methoden Unicode, freie Prädikate ASCII, `ß` bleibt `ß`;
  vier Module tragen je ihr eigenes `lastErrorKind`-Ritual; `combineHash`/`hashCombine`,
  `std.os.now*` neben `std.time`, drei `slice`; drei Aufrufstile nebeneinander (frei, Methode,
  freie Zwillinge) — der genannte Grund („Methode kann keinen eigenen Typparameter haben") ist
  seit 4.6 falsch; Container weder vergleichbar noch anzeigbar; `Map` nicht `Iterable`;
  Deprecation-Uhren laufen nicht (kein Unterdrücker); Abhängigkeiten sind lokale Pfade;
  Native-Namensvertrag ungeschrieben.
- **Grenzkosten gemessen**: 14 ns/Byte an der Native-Grenze, 187 ns/Element in der Lyric-
  Schleife, 16 Byte pro `uint8` im Heap.
- **Die Grundsatzfrage** (Bibliotheks-Umkehr: Regex, HTTP, TLS, Zeitzonen, Kompression, Krypto)
  ist in 4.x unentschieden; `stdlib-2.md` sagt „draußen", `lyric-v5-features.md` „drinnen".

## Schon entschieden (Bereiche 0–9) — wird hier nicht neu verhandelt

| Dossier | Antwort | Wo |
|---|---|---|
| SL-02 Paketmanager | Pfad + Git, MVS, `lyric.lock`, keine Registry in 5.0 | 07 P2–P8 |
| SL-04 drei Namen pro Operation | **eine werfende Funktion**; `try?` → `?T`, `try!` → Panik, `Result` als Wert mit Brücken | 05 E1/E4 |
| SL-05 `lastErrorKind` | entfällt: Fehler-ABI über versteckten Slot, keine Natives mit Seitenkanal | 01 E1–E8 |
| SL-08 `Display` für Container | generische Extends mit Constraint (`extend<T :: [Display]> T[] :: [Display]`) | 03 X1 |
| SL-11/13/30 Capabilities, Natives, comptime-I/O | Sandbox geht an Lyric-Script; „nativ" = dünne C-Schicht; `embed("pfad")` | 00 Z3, 01 L9, 09 Q9 |
| SL-17 Unterdrücker | `@Allow(code)` an Deklaration/Modul + `[lints]` im Manifest | 09 A10 |
| SL-20 Handles | `opaque type` entfällt; Handle = Ein-Feld-Struct, konformiert frei | 03 T15 |
| SL-21 Orphan-Regel | keine (Kohärenz whole-program) | 03 T-Kohärenz |
| SL-22 (Wurzel) | `interface Error { message, cause }` Wurzel aller werfbaren Typen | 05 O1 |
| SL-24 Async und `Reader` | Warten = park/unpark, Datei-I/O über Pool + notify, keine blockierenden Natives | 06 S3/S4 |
| SL-25 `uint8[]`-Kosten | Arrays inline (1 Byte je `uint8`), `Slice<T>`-Views ohne Kopie | 01 V-Reihe, 03 A2 |
| SL-26 `float` und `Hashable` | `float`: `Equatable`, `Ordered`, weder `TotalOrder` noch `Hashable` | 04 D6 |
| SL-27/34 Native-Namensvertrag, Versionsprüfung | gegenstandslos: kein Bytecode, Quelle ist das Format | 01 L7 |
| SL-28 `lyrfix` | Bereich 12; `@Deprecated.replacement` speist `lyric fix` | 09 A11, 11/12 |
| SL-29 `std.build` erkennen | Bereich 11 (`build.lyr` ja/wie) | — |
| SL-31 Nesting-Regel | `Debug` automatisch für jeden Typ, `Display` nie; `{x:?}` | 04 D7, 08 Y7 |
| SL-32 `assertThrows` | Lambdas tragen inferiertes `throws` → Lambda-Form ist baubar | 05 K3 |
| SL-06 Typsuffixe → Überladung | **Überladung nur nach Arität** (04 D4) — `abs(int)`/`abs(float)` gibt es nicht; die Antwort muss generisch sein (B5) | 04 D4 |
| COL-* Slices, Ranges, Index, Iterator-Ende | `Slice<T>`/`StringView` als Views, Range-Typen als Structs, `Index<K>{type Output}`, `next(): ?Item`, `??T` erlaubt | 02 M-, 03 A/N/O |
| Operator-Interfaces, Synthese | `Add<Rhs=Self>{type Out}`, `Equatable`/`Hashable`/`Ordered`/`TotalOrder`/`Display`/`Debug`, Konformanz ohne Körper | 04 D6/D7 |
| Prelude | Modul `std.prelude`, Liste hier (B2) | 07 I8 |
| Tests | im Paket (`@Test` neben dem Code oder `tests/`-Root) | 07 V4 |

## Fragen

Reihenfolge: **B1 zuerst** (sie entscheidet, was es überhaupt gibt), dann Schnitt/Namen (B2–B3),
dann die Kernverträge (B4–B6), dann die Fachmodule (B7–B12), zuletzt `std.meta`/`std.syntax` (B13).

## B1 — Umfang und Ringe (Bibliotheks-Umkehr): **entschieden** (2026-09-29)

SL-01, SL-16, SL-18. **Regel D mit Trägerklausel, ein Ring in 5.0, der zweite als Tür.**

| # | Entscheidung | Vorbild |
|---|---|---|
| U1 | **Inhaltsregel D**: in `std` kommt, was eine **externe Norm** vorgibt (RFC, IANA, Unicode, ECMA-48, TOML-Spec); draußen bleibt, was **API-Geschmack** ist (Arg-Parser-Form, Logging-API, ORM, Template) | Go implizit; gegen Python (drei Arg-Parser, PEP 594) |
| U2 | **Trägerklausel**: rein kommt nur, was `std` selbst in Lyric plus dünner C-Schicht (L9) trägt — **keine Systembibliothek als Abhängigkeit** von `std`. Folge: TLS, Zonendaten, Ciphers sind Pakete | Rust `hyper`/`rustls`-Trennung; gegen Zig (eigenes TLS, nur Client) |
| U3 | **Ein Ring** in 5.0: `std` liegt bei der Toolchain, ist mit ihr versioniert (Quelle ist das Format, L7); Reachability (L11) macht Größe laufzeitkostenfrei — der Preis von D ist Pflege, nicht Binary | Rust, Go |
| U4 | **Zweiter Ring = Tür**: Pakete im Org mit eigener Version über Pfad/Git (07 P2) — kein Mechanismus, bis er existiert | Swift `swift-*`, Kotlin `kotlinx-*`, Deno `@std` |
| U5 | **Prelude ohne I/O**: `print`/`println`/`eprint`/`eprintln` liegen in `std.io` (`import std.io { println }`); das Prelude trägt, was Signaturen brauchen, nicht Wirkungen | Go `fmt`, C# `Console`, Zig; gegen Rust/Python/Swift |

**`std` in 5.0 — 35 Module** (Namen vorläufig, Schnitt B2):

| Gruppe | Module |
|---|---|
| Kern | `prelude`, `core` (Kern-Interfaces, `Num`-Familie, `Error`, `Result`, `Box`, `Slice`, `StringView`, Ranges, Member von `T[]`/`Slice`/`?T`, Art-2-Attribute — `result`/`option` gehen auf), `iter`, `collections`, `string`, `fmt`, `math` |
| Daten/Kodierung | `codec` (Encode/Decode-Paar, B10), `json` (RFC 8259), **`toml`** (Manifest), `encoding` (Base64/Hex/UTF-16/LE-BE; `bytes` geht auf), **`compress`** (RFC 1950–1952), **`regex`** (RE2-Syntax, lineare Zeit), `hash` (`Hasher`, SipHash, FNV, CRC32), `crypto` (SHA-2/SHA-1/MD5, HMAC, `secureRandom`; Ed25519/ChaCha20-Poly1305 Tür), `random` (PCG), `time` (RFC 3339, TZif-Parser RFC 8536 über die System-Zonendatenbank) |
| I/O und System | `io` (`Reader`/`Writer`/`Seek`, Puffer-/Text-Hüllen, `IoError`, `copy`, Speicherströme, `stdin/stdout/stderr`, `print`-Familie, `readLine`, `isInteractive` — `io.stream`/`io.error`/`io.console` gehen auf), `fs`, `path`, `net`, **`uri`** (RFC 3986), **`http`** (HTTP/1.1 Client **und** Server über `Reader`+`Writer`; kein TLS, HTTP/2 Tür), `os` (ohne Zeit), `process`, **`term`** (ECMA-48, TTY-Erkennung; Raw-Mode Tür) |
| Nebenläufigkeit (06) | `task`, `sync`, `thread` |
| Werkzeug-Seite | `test`, `meta`, `syntax`, `build` (Bereich 11), `ffi` (Bereich 11) |

**Ring** (Pakete im Org): `cli`, `log`, `tls` (Systembibliothek per FFI), `tzdata`, `unicode`
(Normalisierung, Grapheme, Konsolenbreite), `crypto.cipher` (AES, RSA), `proptest`/`snapshot`,
HTTP/2, **`ui`** (XAML-artiges GUI-Format mit Lyric-5-Blöcken — Vormerk 11 H10). **Bewusst nein**: BigInt (Tür), GUI in `std`, ORM/Template, XML/CSV (per D zulässig, ohne
Bedarf — Tür). **Fällt gegenüber 4.x**: `result`/`option`/`bytes`/`io.*`-Untermodule als
eigene Module, Zeit in `os`, `OrThrow`/`OrErr`-Zwillinge, `lastError*`, Typsuffixe, freie
Terminatoren, `LineReader`, `std.build` als Programmimport.

Verworfen: A (Rust-klein — ohne Registry zu karg), B ohne Regel (Go/Python — Halde), zweiter
Ring jetzt (doppelte Release-Mechanik für einen Maintainer), `extern`-Hüllen als Batterien
(Sandbox-Frage entfällt, Trägerklausel bleibt).

## B2 — Modulschnitt, Prelude, Namenskonventionen: **entschieden** (2026-09-29)

**Modulschnitt: flach.** `std.fs`, `std.path`, `std.net`, `std.io` statt `std.io.*` — die
4.x-Verschachtelung bildete die Capability-Tabelle ab, die es nicht mehr gibt. Höchstens zwei
Ebenen, nur für echte Unterräume (`std.crypto.cipher` als Ring-Tür). Rust/Go; gegen Python
(`os.path` → `pathlib`).

**Der String-View heißt `StringView`** (A2-Arbeitsname `str` verworfen: verstößt gegen N1 und
ist Pythons Name für den String selbst; `Substring` liest sich als Parametertyp falsch, `Str`
bleibt ein Ratespiel neben `string`). `string` koerziert zu `StringView` an Koerzionsstellen
(T3), wie `T[]` zu `Slice<T>`; gewöhnliche Funktionen nehmen `string` (ein Wort), der View
erscheint, wo geschnitten wird (Tokenizer, Parser, `split`/`lines`) — C++ `string_view`.

**Prelude** (`std.prelude`, alles `pub import` aus `std.core`; Verdecken = Warnung, I8):

| Gruppe | Namen |
|---|---|
| Funktionen | `panic`, `assert`, `unreachable`, `todo`, `same`, `sequence` |
| Typen | `Error`, `Exception`, `Result`, `Box`, `Slice`, `StringView`, `Range`/`RangeInclusive`/`RangeFrom`/`RangeTo`/`RangeFull`, `Ordering`, `List`, `Map`, `Set` (Sammlungsvokabular der Sprache; Rust hat `Vec`, nicht `HashMap` — wir alle drei) |
| Interfaces | `Equatable`, `Hashable`, `Identity` (N2b: es steht in Konformanzlisten wie die beiden), `Ordered`, `TotalOrder`, `Display`, `Debug`, `Default`, `Clone`, `Iterator`, `Iterable`, `FromIterator`, `Into`, `From`, `Index`, `IndexSet`, `Closeable`, `Num`, `Integer`, `Float` |
| Attribute | die geschlossene Art-2-Liste (09 A11): `@Test`, `@Deprecated`, `@Allow`, `@Inline`-Familie, `@MustUse`, … |
| **nicht** | `print`-Familie (U5), Operator-Interfaces `Add`…`Not` (Rust `std::ops`), `spawn`/`Task`, `min`/`max` |

**Namensgesetz** (normativ in Spec §11; Grundlage `stdlib-2.md` §2):

| # | Regel | Beispiel |
|---|---|---|
| N1 | Typen PascalCase (Builtins `int`, `string`, … ausgenommen); Funktionen, Methoden, Felder camelCase; Module klein und kurz; Konstanten sind statische Member — kein `intMax`; seit der Runde 2026-12-20 ist eine Konstante zur Übersetzungszeit ein `const`-Member (03 KW4), ob die der Zahlentypen es werden, ist offen (unten) | `int.max`, `float.epsilon` |
| N2 | Funktionen Verben oder Verb-Objekt; Prädikate `is`/`has`/`contains`/`can`; **Felder Substantive, Methoden Verben** (löst SL-35 bei einem Namensraum) | `int.parse`, `isBlank`, `containsKey` |
| N3 | Konstruktoren auf dem Typ: `new` (Zucker `Point(1, 2)`), `empty()`, `withCapacity(n)`, `of(Elemente)`, `from(andere Darstellung)`, `ofEinheit(x)` | `List.of([1, 2])`, `Map.from(pairs)`, `Duration.ofSeconds(5)` (`ofSecs` veraltet seit 5.3) |
| N4 | `toX()` materialisiert/kopiert, `asX()` reinterpretiert in O(1), `into` nur Operator-Anker | `toList()`, `asBytes()` |
| N5 | Plural für Sammlungen, Singular für Elemente | `keys()`, `first()` |
| N6 | **Keine Antwortform im Namen**: kein `OrThrow`/`OrNull`/`tryX`/`OrErr`; die einzige benannte Form ist die werfende, die Form wählt der Aufrufer (`try?`, `try!`, `Result.of`); stille Reste regelt B3 | `try? fs.text(p)` |
| N7 | **Keine Typsuffixe**: generisch über `Num` (B5) | `abs(x)`, `sum()` |
| N8 | Kein `get`-Präfix fürs Lesen; `get(k)` nur fürs Nachschlagen; **`length()` überall mit Klammern**, auch auf `T[]`/`Slice`/`StringView` (Intrinsic, Rust `len()`) | `xs.length()`, `m.get(k)` |
| N9 | Mutation heißt, was sie tut (`mut fn`), gibt `void` oder das Entfernte; Kopie trägt Partizip/`to` | `sort()`/`sorted()`, `reverse()`/`toReversed()` |
| N10 | Boolesche Parameter: Enum oder zwei Funktionen bevorzugt; mit benanntem Argument (F5) toleriert, nie positional | `trimStart()`, nicht `trim(true)` |
| N11 | Ein Suffix beschreibt die **Ausgabe**, nie die Eingabe | `sha256Hex(bytes)`; Text über `s.asBytes()` |
| N12 | Fehlertypen enden auf `Error`, Gründe als `XErrorKind` im selben Modul; Options-Structs mit Defaults statt Builder | `IoError { kind, path, detail }`, `Command { program, args, cwd = "" }` |
| N13 | Assertions `(actual, expected)` | `assertEq(got, 4)` |

**Ein Aufrufstil**: **Methode, wenn es einen Empfänger gibt** — die Operation gehört dem Typ
ihres ersten Arguments; frei nur bei gleichrangigen Operanden (`copy(r, w)`, `min(a, b)`) oder
ohne Empfänger (`repeat(x)`, `once(x)`). Terminatoren mit Constraint sind Methoden über
bedingte Extends (`extend<T :: [Num]> Iterator<Item = T> { fn sum(): T }`, X1) — der
4.x-Grund für freie Zwillinge ist weg; keine `listX`/`mapList`-Namen. Kotlin/Swift; gegen Go
(`slices.Sort(xs)`).

## B3 — Antwortformen und Panik-Regel: **entschieden** (2026-09-29)

Nach 05 E1 gibt es je Operation **eine** werfende Funktion (N6). Die Formen:

| Form | Frage | bleibt für | Vorbild |
|---|---|---|---|
| `throws E` | „Warum nicht?" | **jede Operation mit einem Grund**: Datei, Netz, Prozess, JSON, Encoding, **Parse** | Swift |
| `?T` | „Gibt es einen Wert?" | **nur Nachschlagen und Absenz ohne Grund**: `m.get(k)`, `xs.first()`, `xs.find(p)`, `indexOf`, `os.env(name)`, Iterator-Ende, `Deque.pop()` | Kotlin, Swift |
| `bool` | „Ist es so?" | Zustandsprädikate (`exists`, `isEmpty`, `contains`) und Informationsantworten (`Set.add` = „war neu") — **nie** „hat es geklappt" | Go-`ok` nur beim Lookup |
| `Result<T, E>` | „Grund als Wert" | **nie Rückgabetyp der std**; der Aufrufer baut ihn (`Result.of { … }`); Ausnahme: Sammlungen von Ergebnissen aus Batch-Operationen | Swift `Result(catching:)` |
| Panik | „Wer hat sich geirrt?" | Vorbedingung aus dem **Programmtext** | Rust |

**`parse` wirft** — `int.parse(s)`, `float.parse`, `bool.parse`, `Instant.parse`, `Url.parse`
werfen `ParseError { kind: Invalid | Overflow | Empty }`: eine Parse-Antwort hat einen Grund,
den die Fehlermeldung braucht; die stille Form kostet ein Zeichen (`try? int.parse(s) ?? 0`).
Rust (`Result`); gegen Swift (`Int("42")` → Optional) und 4.x (`parseInt` → `?int`).

**Panik-Regel (normativ):** *Ein Argument, das aus Daten stammen kann, panikt nie — es
antwortet `?T`, `bool` oder wirft. Ein Argument, das der Programmierer schreibt (Index,
Trenner, Format-Spec, Bereichsgrenze), darf paniken.* Da Paniken unfangbar sind außer an der
Task-Grenze (E-Reihe): **kein Parser, Decoder oder I/O-Pfad der std panikt auf Eingabe.**

| Fall | Antwort |
|---|---|
| `xs[i]` außerhalb | Panik; `xs.get(i)` → `?T` (COL-23) |
| `s[a..b]` außerhalb oder nicht an Zeichengrenze | Panik (A2, Rust) |
| `s.split("")` | Panik (Python `ValueError`) |
| Ganzzahl-Überlauf, Division durch null | Panik (T-Reihe); `checkedDiv` für Daten |
| `x!` auf `null` | Panik |
| `List.remove(i)` außerhalb | Panik; `Map.remove(k)` fehlend → `?V` |
| `Duration.ofSeconds(-5)` | erlaubt (negativ ist ein Wert) |
| `fmt.format("{:zz}", x)` mit kaputtem Spec zur Laufzeit | Panik (im f-String prüft es der Compiler) |
| ungültiges UTF-8, kaputtes JSON, fehlende Datei | wirft |

Werfende Iteratoren (`lines()`, `fs.walk`): Protokollfrage → B6.

## B4 — Kern-Interfaces und Verträge in `std.core`: **entschieden** (2026-09-29)

| Gruppe | Interfaces |
|---|---|
| Gleichheit/Ordnung | `Equatable`, `Hashable`, `Ordered`, `TotalOrder`, `Identity` (Marker), Enum `Ordering { Less, Equal, Greater }` |
| Text | `Display`, `Debug`, `Format`, `Parse { static fn parse(s: StringView): Self throws ParseError }` |
| Erzeugung/Konversion | `Default { static fn default(): Self }`, `Clone { fn clone(): Self }`, `From<T> { static fn from(v: T): Self }`, `Into<T>` als Blanket über generischen Extend (`extend<T, U :: [From<T>]> T :: [Into<U>]`, X1) |
| Operatoren | `Add`…`Rem`, `Neg`, `BitAnd/Or/Xor/Not`, `Shl/Shr`, `Contains<T>`, `Index<K>`, `IndexSet<K>` (D6) |
| Iteration | `Iterator`, `Iterable`, `FromIterator` (B6) |
| Zahlen | `Num`, `Integer`, `Float` (B5) |
| Sonstige | `Error`, `Any`, `Closeable`, `FromArrayLiteral<T>` |

| # | Entscheidung | Vorbild |
|---|---|---|
| K1 | **`Closeable { fn close(): void throws Error }`** ist der Name des Ressourcen-Interfaces (05 R1) — nennt die geforderte Methode; `Resource` (Kategorie-Substantiv), `Disposable` (C#), `Drop` (Rust, RAII) verworfen | Java, Kotlin, Go `io.Closer` |
| K2 | **`Hashable { fn hash(&h: Hasher) }`** — streaming: der Typ füttert seine Felder, der Hasher mischt; `Hasher` ist ein Struct in `std.hash`; Synthese schreibt `h.write(feld)` je Feld; `Map<K, V, H = DefaultHasher>`. **Default-Hasher SipHash-1-3 mit zufälligem Prozess-Schlüssel** (Z3 „Server": HashDoS); Reproduzierbarkeit über `Map.withHasher(FixedHasher)`. `fn hash(): int` (C#, Java, 4.x: `combineHash` von Hand, schwache Mischung) verworfen | Rust `Hash`/`Hasher`, Swift `hash(into:)` |
| K3 | **Verträge (normativ)**: *Hash* — `a == b ⇒` derselbe Strom; Hashwerte **nicht stabil** über Prozesse/Versionen, nie persistieren; `float` ohne Hash (D6). *Ordnung* — `compare` konsistent mit `equals`; `TotalOrder` total und antisymmetrisch; **`sort()` stabil**, `sortUnstable()` daneben; `sortBy(cmp)`, `sortByKey(f)` (COL-39). *Clone* — siehe K5 | Rust, Go, Python (Hash-Instabilität ausgesprochen) |
| K4 | **`FromArrayLiteral<T> { static fn fromLiteral(items: T[]): Self }`**: ein Array-Literal koerziert an den erwarteten Typ (T3) — `let s: Set<int> = [1, 2, 3];`, `let m: Map<string, int> = [("a", 1)];` (kein Map-Literal); eine Kopie, die `Set.of` auch hätte | Swift `ExpressibleByArrayLiteral`; Rust nur `vec!` |
| K5 | **`Clone` folgt der Konformanz** (D7 revidiert): Zuweisung und `with` kopieren einen Struct ohnehin eine Ebene (Wertmodell) — `clone()` ist die ausdrückliche Kopie „so tief, wie der Typ besitzt", und Besitz steht in der Konformanzliste: Wertfelder kopiert, Referenzfelder `clone()`d, wenn ihr Typ `Clone` ist, sonst Fehler an der Synthese; **`@Shared`** am Feld kopiert die Referenz (Parent-Zeiger, Dienste, Zyklen); Container bedingt `Clone`. Kein `DeepClone` (zwei Mechanismen; C#s `ICloneable`-Unklarheit) | Rust; gegen Kotlin `copy`/Java `clone` (flach) |

## B5 — Zahlen: **entschieden** (2026-09-29)

Nach T1a sind es **10 Zahlentypen** (`int8…int64=int`, `uint8…uint64=uint`, `float32`,
`float64=float`); nach D4 keine Typüberladung, nach N7 keine Suffixe — die Oberfläche läuft
**generisch über Interfaces** mit statischen Membern (T5). Jeder Typ konformiert in
`std.core`; Interface-Defaults liefern das meiste einmal (`checked*` über
`__builtin_*_overflow`, `pow` per Quadrieren).

```
interface Num :: [Equatable, Ordered, Add, Sub, Mul, Div, Rem, Display, Debug, Parse, Default] {
    static let zero: Self;  static let one: Self;  fn isZero(): bool;
}
interface Signed :: [Num, Neg] { fn abs(): Self; fn signum(): Self; }
interface Integer :: [Num, TotalOrder, Hashable, BitAnd, BitOr, BitXor, BitNot, Shl, Shr] {
    static let min: Self;  static let max: Self;  static let bitWidth: int;  static let isSigned: bool;
    fn checkedAdd(o: Self): ?Self; …   fn saturatingAdd(o: Self): Self; …   fn wrappingAdd(o: Self): Self; …
    fn pow(n: uint): Self;  fn leadingZeros(): int;  fn trailingZeros(): int;  fn popCount(): int;
    fn rotateLeft(n: int): Self;  fn toBytesLE(): uint8[N]; …
    static fn parse(s: StringView, radix: int = 10): Self throws ParseError;
    static fn exact<T :: [Integer]>(v: T): ?Self;   static fn clamping<T :: [Integer]>(v: T): Self;
}
interface Float :: [Signed] {
    static let epsilon: Self;  static let infinity: Self;  static let nan: Self;
    static let min: Self;  static let max: Self;  static let leastPositive: Self;
    fn isNan/isInfinite/isFinite(): bool;
    fn floor/ceil/round/trunc/sqrt/cbrt/exp/ln/log2/log10/sin/cos/tan/…/atan2(y)/hypot(o): Self;
    fn pow(e: Self): Self;  fn totalCompare(o: Self): Ordering;   // IEEE totalOrder, für sortBy
    fn toBits(): uint64;  static fn fromBits(b: uint64): Self;
    static fn parse(s: StringView): Self throws ParseError;
}
```

| # | Entscheidung | Vorbild / Verworfenes |
|---|---|---|
| Z1 | Turm `Num` / `Signed` / `Integer` / `Float`; `abs`/`signum` nur auf `Signed` (`uint.abs()` gibt es nicht) | Swift `Numeric`/`SignedNumeric`/`BinaryInteger`/`FloatingPoint`, .NET `INumber<T>`; verworfen: `abs` für alle (Rust `num`-Crate) |
| Z2 | **Elementarfunktionen sind Methoden** (`x.sqrt()`, `x.sin()`). **Konstanten nach Herkunft**: was den **Typ** beschreibt, ist statisches Member (`float.epsilon`, `float.infinity`, `float.nan`, `float.min`/`max`/`leastPositive`, `int.min`/`max`/`bitWidth`); was die **Welt** beschreibt, liegt in `std.math` (`math.pi`, `math.e`, `math.tau`, typisiert `float`; `math.pi as float32` für die schmale Breite). `std.math` behält daneben Zweistelliges: `min(a, b)`, `max`, `gcd`, `lcm`, `lerp`; `x.clamp(lo, hi)` ist Methode auf `Ordered` | Rust `f64::sin`; Python `math.pi`, C# `Math.PI`, Go `math.Pi`; verworfen: Swift `Double.pi` (generisches π selten), freies `sqrt(x)` (Go, Python, C) |
| Z3 | Generische Algorithmen einmal: `sum<T :: [Num]>()`, `product()`, `average()` (nur `Float`), `min()/max()` über `Ordered` (`?T`), `minBy/maxBy` | Rust `Sum`/`Product` |
| Z4 | Geprüfte Verengung **statisch am Zieltyp**: `int8.exact(n): ?int8`, `int8.clamping(n)`; Weitung implizit (T1c); `as` wrappt (T1d). Verworfen: `n.toInt8()` (64 Methoden), `TryFrom` (zweites Konversionsinterface) | Swift `Int8(exactly:)`/`(clamping:)` |
| Z5 | **Zahl → Text**: Ganzzahlen dezimal; Floats **kürzeste Darstellung, die zurückliest** (Ryu), ganze Werte mit `.0` (`1.0`), `nan`/`inf`/`-inf`; Radix/Breite/Präzision nur über die Formatsprache (`{x:x}`, `{x:.2f}`) — kein `toString(radix)`. *Review 2026-10-05 (M8a-9): ein `float32` schreibt seine eigene kürzeste Darstellung (`0.1`), nicht die des `float`, zu dem es weitet.* | Python `repr`, Swift, JS; verworfen: Go `%v` → `1`, C#-Kultur |
| Z6 | `Parse`: `int.parse(s, radix: 10)`, `float.parse(s)` — ASCII-Ziffern, Vorzeichen, `_` erlaubt, kein Whitespace; wirft `ParseError { kind: Invalid \| Overflow \| Empty }` (B3) | Rust `str::parse`, Go `strconv` |
| Z7 | **Kein BigInt, kein `decimal` in 5.0** — Türen (`int128` T1f, `decimal` als Paket; IEEE 754 decimal128 wäre per D zulässig, ohne Bedarf) | Python `int` verworfen |
| Z8 | `char` und `bool` außerhalb des Turms (T1e); `char.fromUint32(n): ?char` antwortet; `c as uint32` und das panikende `n as char` bleiben (T1d). *Review 2026-10-05 (A9e): `toUint32()` entfällt, es war dasselbe wie `as uint32`* | — |

## B6 — Iterator-Protokoll, Adapter, Generatoren: **entschieden** (2026-09-29)

```
interface Iterator {
    type Item;
    type Error :: [Error] = never;              // I5
    fn next(): ?Item throws Error;
    fn sizeHint(): (int, ?int) { return (0, null); }
}
interface Iterable { type Iter :: [Iterator]; fn iter(): Iter; }
interface DoubleEnded :: [Iterator] { fn nextBack(): ?Item; }   // Arrays, Slices, List, Ranges → rev()
```

| # | Entscheidung | Vorbild / Verworfenes |
|---|---|---|
| I1 | **`next(): ?Item`, `null` = Ende** (COL-10 A; `??T` erlaubt, also `Iterator<Item = ?T>` möglich). `sizeHint` als Default für Vorallokation in `collect` | Swift; verworfen: `hasNext/next` (Kotlin), Push-Iteration (Go 1.23) |
| I2 | **`for` nimmt nur `Iterable`**; `Iterator :: [Iterable]` mit `iter(): this` (COL-11 B); Warnung bei zweifachem Iterator-Local im Schleifenkopf (COL-11 C) | Rust `IntoIterator` |
| I3 | **Adapter sind generische Extends auf `Iterator`** (COL-12 B, X1) und liefern **konkrete Adapter-Structs** (`MapIter<I, U>`, `FilterIter<I>`, … — jeder Iterator-Typ endet auf `Iter`, *Review 2026-10-05, A9g*) — monomorphisiert, allokationsfrei; `Iterator<Item = T>` als Interface-Wert nur bei gewollter Typlöschung (Box) | Rust, Swift `LazyMapSequence`; verworfen: Default-Methoden mit Slots (4.x, 15 KB je Modul) |
| I4 | **Adapter**: `map`, `filter`, `mapNotNull`, `take`, `skip`, `takeWhile`, `skipWhile`, `stepBy`, `zip`, `chain`, `flatMap`, `flatten`, `enumerate` (→ `(int, Item)`), `chunks(n)`/`windows(n)` (→ `List<Item>`), `inspect`, `dedup`/`dedupBy`, `scan`, `peekable()` → `Peekable<I>` mit `peek(): ?Item`, `rev()` (nur `DoubleEnded`), `cycle()` (Iterator `Clone`). **Terminatoren**: `count`, `fold`, `reduce`, `first`, `last`, `nth`, `any`, `all`, `none`, `find`, `position`, `forEach`, `collect<C :: [FromIterator<Item>]>()` (Zieltyp inferiert), Kurzformen `toList`/`toArray`/`toSet`/`toMap`; bedingt: `sum`, `product`, `average`, `min`/`max` (`?Item`), `minBy`/`maxBy`, `sorted()`/`sortedBy()` → `List` (materialisiert, im Namen), `join(sep)` für `Item :: [Display]`, `partition(p)` → `(List, List)`, `groupBy(f)` → `Map` (eager) | Rust, Kotlin, Python |
| I5 | **Werfende Iteratoren über `type Error`**: Default `never` (E12) — gewöhnliches `for`. Ist `Error ≠ never` (`reader.lines()`, `fs.walk`), ist der Schleifenkopf markiert: **`for (line in try reader.lines())`** — das `try` deckt Quellausdruck *und* jedes `next()`; fangen/propagieren wie jeder Wurf. **Join-Regel** für Adapter: gleicher Typ → dieser; einer `never` → der andere; verschieden → Wurzel `Error` (K2, T11). Lambdas in Adaptern dürfen werfen (K3): `map { try parse(it) }` hat `Error = ParseError`. `Item = Result<…>` nur, wo B3 es erlaubt (Batch) | **Swift 6 `AsyncIteratorProtocol<Failure>`** + `for try await`; verworfen: `Item = Result` (Rust — gegen B3), lazy Adapter ohne Wurf (Swift-`lazy`, Kotlin-Falle beim Terminator) |
| I6 | **Freigabe bei `break`/`return`/Wurf**: `for` ruft `close()`, wenn der Iterator `Closeable` ist — statisch bei bekanntem Typ, sonst `is Closeable` (T11). Kein `close` am `Iterator` selbst (zweiter Mechanismus neben `Closeable`) | C# `IEnumerator : IDisposable`; Python `gen.close()` |
| I7 | **Generatoren sind Iteratoren**: `Coroutine<T> :: [Iterator<Item = T>]` eingebaut (COL-26 B); `sequence { yield … }` (Y11) ist die kürzeste Iterator-Definition; `enumerate`/`chunks` dürfen intern Generatoren sein. **`Coroutine<T> :: [Closeable]`**: `close()` auf einer schwebenden Koroutine wickelt ihren Stack ab, `defer`/`using` laufen (01 K7a) | C# `yield return`, Python, Kotlin `sequence` |
| I8 | **`Map<K, V> :: [Iterable<Item = (K, V)>]`** (SL-19), dazu `keys()`, `values()`, `entries()`; **Reihenfolge unspezifiziert** (COL-28 A) — mit SipHash-Prozessschlüssel (K2) je Lauf anders, wie Rust/Go; `LinkedMap`/`LinkedSet` als Tür | Go, Rust; verworfen: Einfügereihenfolge (Python 3.7 — Verkettung pro Container) |
| I9 | **Mutation während Iteration = Panik** („modified during iteration") über Modifikationszähler in `List`/`Map`/`Set`/`Deque` (COL-16 C; ein Vergleich je `next`) | C#, Java (fail-fast); verworfen: „undefiniert" (4.x), Gos Teilzusagen |
| I10 | `Range`/`RangeInclusive` sind `Iterator` **und** `DoubleEnded`; `T[]`/`Slice`/`List` liefern über `iter()` einen `SliceIter<T>` (Struct, bounds-check-frei); `for (x in arr)` lowert auf die Indexschleife (COL-09 B) | Rust |

Sprachnachträge eingetragen: 05 K7 (Join-Regel), 05 R7 (`for` schließt `Closeable`), 08 S3a
(`try` im Schleifenkopf), 01 K7a (`close` auf schwebender Koroutine).

## B7 — Container: **entschieden** (2026-09-29)

| # | Entscheidung | Vorbild / Verworfenes |
|---|---|---|
| C1 | **`std.collections`: `List<T>`, `Map<K, V, H = DefaultHasher>`, `Set<T, H>`, `Deque<T>`, `Heap<T :: [TotalOrder]>`** (Binärheap: `push`/`pop`/`peek`, **das kleinste zuerst** — *Review 2026-10-05, A1*). **Türen**: `SortedMap`/`SortedSet` (B-Tree), `LinkedMap` (I8), `BitSet` | Rust `BinaryHeap`, C# `PriorityQueue`; Go/Python/Swift ohne SortedMap |
| C2 | **Member von `T[]`, `Slice<T>`, `T[N]` liegen in `std.core`** (Sprachprimitive, ohne Import sichtbar): `length()`, `isEmpty()`, `get(i): ?T`, `first`/`last`, `iter()`, `contains`, `indexOf`, `fill`, `copyInto(dst)`, `reversed()`, `reverse()`, `sort`-Familie, `binarySearch(v): ?int`, `partitionPoint(p)`, `join(sep)`; `arr[a..b]` → `Slice<T>` (A2). *Korrigiert B1: nicht `collections`* | Rust `core::slice` |
| C3 | **`List<T>`** (Klasse, Verdopplung, `shrinkToFit()`): `new()`/`withCapacity(n)`/`of(arr)`/`from(iterable)`; `[i]` (Panik), `get(i): ?T`, `[a..b]` → `Slice<T>` (View auf den Puffer; Wachstum löst den View — zeigt auf den alten Puffer, speichersicher, dokumentiert wie Go); `push`, `pop(): ?T`, `insert(i, v)`, **`removeAt(i): T`, `remove(v): bool`** (Arität trennt `remove(int)`/`remove(T)` nicht — Kotlins Paar), `removeWhere(p)`, `pushAll(iterable)`, `clear`, `truncate(n)`, `swap`, `dedup`, `toArray()`, `asSlice()`; C2 per `asSlice()` | Kotlin `MutableList`, Rust `Vec` |
| C4 | **`Map`**: `[k]` → `?V`, `[k] = v` (N3), `get`, `getOr(k, d)`, `getOrInsert(k, make)`, `insert(k, v): ?V` (alter Wert), `remove(k): ?V`, `containsKey`, `update(k, f)`, `retain(p)`, `keys/values/entries`, `from(pairs)`; **kein `entry`-Typ**. **Implementierung: Swiss-Table** (offene Adressierung, Gruppen-Metadaten, Last 7/8, Tombstone-Rehash), SipHash-1-3 (K2); `Set` über dieselbe Tabelle. *Review 2026-10-06 (01 B14): die Kontrollwörter in einem Array für sich, Schlüssel und Wert nebeneinander in einem Slot-Array* | Rust hashbrown, Abseil; verworfen: `entry`-API, Robin-Hood |
| C5 | **`Set`**: Mengenoperationen als **Methoden** `union`, `intersect`, `difference`, `symmetricDifference`, `isSubset/isSuperset/isDisjoint` (B2; 4.x frei); keine Mengen-Operatoren (Tür) | Kotlin, Swift |
| C6 | **`Deque`** (Ringpuffer): `pushFront/pushBack/popFront/popBack/peekFront/peekBack`, `[i]`, **`Iterable`** vorn→hinten — „a queue is drained, not walked" (4.x) fällt | Rust `VecDeque`, C# `Queue` |
| C7 | **Concat und Wiederholung als Operatoren** (Maintainer): `+` auf `string`, `T[]` (`Add<Out = T[]>`), `Slice<T>` (`Out = T[]`) → neuer Wert; **`xs * n`** (seit der Runde „SIMD“ auch auf `T[N]`, 03 SM3) auf `string` und **`extend<T :: [Clone]> T[] :: [Mul<Rhs = int, Out = T[]>]`** — **jeder Slot ein `clone()`** (K5): `[List.new()] * 3` sind drei Listen, ein nicht-`Clone`-Element ist ein Übersetzungsfehler mit Hinweis auf `arrayOf`. Kein `n * xs`. **`arrayOf<T>(n, f: fn(int) -> T): T[]`** bleibt (frische, indexabhängige Elemente); `arrayFilled` fällt (= `[v] * n`). **Inline**: `let buf: uint8[64] = [0] * 64;` — konstantes `n` mit erwartetem `T[N]` baut zur Übersetzungszeit (T13); `T[N] :: [Default]` bedingt (D7-Synthese für Structs mit Array-Feld); `T[]` hat kein `Default` (`[T.default()] * n`) | Rust `vec![x; n]` (verlangt `Clone`), Python `+`/`*`; verworfen: Verbot der Wiederholung (Vorfassung C7, Pythons Alias-Falle — gelöst durch Clone je Slot) |
| C8 | **Hash-Fähigkeit**: `string`, Tupel, `T[N]` (Inline-Wert), Structs strukturell; **`T[]`, `Slice`, `List`, `Map`, `Set` nicht `Hashable`** (Referenz mit schreibbaren Slots; COL-30 A); `Map<int[], V>` ist ein Übersetzungsfehler an der Aufrufstelle | C#, Java; Rust nur für `[T; N]` — gilt für unser `T[N]` |
| C9 | **Gleichheit/Anzeige**: `List`, `T[]`, `Slice`, `Set`, `Map`, `Deque` bedingt `Equatable` (elementweise; `Set`/`Map` ordnungsunabhängig); `Debug` automatisch (`[1, 2, 3]`, `{a: 1}`, Strings zitiert); **`Display` explizit konformiert = Debug-Form** (D7 „auf Anfrage"), damit `println("{xs}")` druckt — mit Anführungszeichen um Strings, weil `[a, b]` die Grenzen verlöre | Python/Kotlin (drucken Container); Rust (kein `Display` für `Vec`) verworfen |
| C10 | **Ordnung**: `sort()` stabil (K3), `sortUnstable()`, `sortBy(cmp: fn(T, T) -> Ordering)`, `sortByKey(f)`; `binarySearch` verlangt `TotalOrder` (`NaN` bräche sie, COL-39 D) | Rust |
| C11 | **Nicht thread-sicher**; Data Races sind Programmfehler (G3); `Mutex<List<T>>` aus `std.sync`; `ConcurrentMap` Tür | Rust, Go |
| C12 | `x in xs` über `Contains<T>` (D6) auf `List`, `Set`, `Map` (Schlüssel), `T[]`, `Slice`, Ranges, `string` | Kotlin, Python |

## B8 — I/O: Ströme, Dateien, Netz, Prozesse, Konsole: **entschieden** (2026-09-29)

```
interface Reader { fn read(into: Slice<uint8>): int throws IoError; }        // 0 = EOF
interface Writer { fn write(from: Slice<uint8>): int throws IoError; fn flush(): void throws IoError {} }
interface Seek   { fn seek(pos: SeekFrom): int throws IoError; }            // enum SeekFrom { Start(int), Current(int), End(int) }
```

(Ein einzelner Fehlertyp steht ohne Klammern — D9; die Liste `[A, B]` nur bei mehreren.)

| # | Entscheidung | Vorbild / Verworfenes |
|---|---|---|
| O1 | **Go-Form** mit `Slice<uint8>` (Aufrufer stellt den Puffer); `read` liefert 0 **nur** am Ende, leerer Slice → 0 sofort; `write` darf partiell sein. Defaults per generischem Extend: `readExact(into)` (wirft `UnexpectedEof`), `readToEnd(): uint8[]`, `readToString(): string`, `writeAll(from)`, `writeString(s)`; frei `io.copy(r, w): int` (B2). `EINTR` verschwindet in der C-Schicht | Go `io.Reader/Writer`, Rust `Read/Write`; verworfen: `BufRead` als drittes Lese-Interface, `Stream`-Basisklasse (C#) |
| O2 | **Puffer-Hüllen als Structs mit eigenem Puffer** (8 KiB, Inline-Bytes): `BufReader<R>`, `BufWriter<W>` (flush bei `close()`; ungeschlossen → R3-Warnung), **`TextReader<R>`** = `BufReader` + UTF-8-Decoder: `readLine(): ?string`, `lines(): Iterator<Item = string, Error = IoError>`, `readToEnd(): string`, `chars()`; gesplitteter Codepoint bleibt im Decoder, ungültiges UTF-8 → `IoError { kind: InvalidData, cause: Utf8Error }` (nie `""` wie 4.x), BOM nur mit `skipBom: true`. **`TextWriter<W>`**: `write(s: StringView)`, `writeLine(s)`. Speicherströme **`ByteReader`** (über `Slice<uint8>`, `Seek`) und **`ByteBuffer`** (wachsend, `Reader`+`Writer`, `toArray()`) — deklarieren `throws IoError`, werfen nie. *Umsetzung M8b S3 (2026-10-08): die Hüllen sind **Klassen** über 8 KiB auf dem Heap — jeder `read` reicht dem inneren Reader einen View des Puffers, und ein Inline-Array im Frame hat keinen (03 §5.3); ein Struct über einem Heap-Puffer teilte ihn zwischen Kopien mit je eigener Position. `BufWriter.close()` flusht und lässt den inneren Writer offen (er gehört dem Aufrufer); `Writer.flush()` aus B8 kam mit S3* | Zig 0.15, C# `StreamReader`, Go `bytes.Buffer`; verworfen: `lines()` als Default auf `Reader` (heimliches Puffern) |
| O3 | **Ein Fehlertyp**: `struct IoError :: [Error] { kind: IoErrorKind, path: ?string, detail: string, cause: ?Error }`; `@NonExhaustive enum IoErrorKind { NotFound, PermissionDenied, AlreadyExists, IsDirectory, NotDirectory, InvalidInput, InvalidData, UnexpectedEof, TimedOut, ConnectionRefused, ConnectionReset, AddrInUse, BrokenPipe, Closed, Unsupported, Other(code: int) }` — Datei, Netz, Prozess, Speicher, Ring (SL-22 A); Fat-Pointer-Interfaces tragen keinen typabhängigen Fehler | Rust `io::Error`/`ErrorKind`, Go `errors.Is` |
| O4 | **Handles sind Klassen**: `class File :: [Reader, Writer, Seek, Closeable]`, `TcpStream :: [Reader, Writer, Closeable]`, `TcpListener`, `UdpSocket`, `Child` — Identität, `closed`-Zustand (M12), `using let f = File.open(p)`. Kein `opaque` (T15) | Go `*os.File`, Swift `FileHandle`; verworfen: Struct-Adapter um nackte fds |
| O5 | **`std.fs`**: `File.open(path)`, `File.create(path)`, `File.openWith(path, OpenOptions { read, write, append, create, truncate })`; Komfort `fs.readText`, `fs.readBytes`, `fs.lines(path)` (Iterator, `Error = IoError`), `fs.writeText`, `fs.writeBytes`, `fs.appendText`, `fs.exists`, `fs.metadata(path): Metadata { size, modified: Instant, isFile, isDir, isSymlink, readonly }`, `fs.remove`, `fs.removeDir`, `fs.removeAll`, `fs.createDir`, `fs.createDirAll`, `fs.copy`, **`fs.rename`** (4.x `move`), `fs.readDir(path): Iterator<Item = DirEntry>`, `fs.walk(path)`, `fs.canonicalize`, `fs.tempDir()`, `fs.tempFile()`; Türen: Symlinks, `watch`, Rechte-Bits | Rust `std::fs`, Kotlin `File.readText` |
| O6 | **Pfade sind Strings, kein `Path`-Typ**: `path.join(a, b, …)`, `fileName`, `parent`, `extension`, `stem`, `withExtension`, `isAbsolute`, `normalize` (lexikalisch), `relative(base, target)`, `components(p)`, `separator`; `fs.absolute(p)` (braucht cwd). `Path`-Typ Tür | Go `filepath`; verworfen: Rust `Path`/`PathBuf`, Python `pathlib` |
| O7 | **`std.net`**: `IpAddr` (Enum V4/V6, `Parse`), `SocketAddr { ip, port }` (`Parse`), `net.resolve(host): List<IpAddr>` (DNS auf dem Pool, S4); `TcpListener.bind(addr)`, `accept(): TcpStream`, `TcpStream.connect(addr)`, `shutdown(how)`, `setNoDelay`, `peerAddr`/`localAddr`; `UdpSocket.bind(addr)`, `sendTo(from, addr)`, `recvFrom(into): (int, SocketAddr)`. **Keine Socket-Timeouts** — `timeout(d) { … }` aus `std.task` ist der eine Mechanismus. Unix-Sockets Tür | Rust `std::net`, Go `net` |
| O8 | **`std.process`**: Options-Struct **`Command { program, args = [], cwd = null, env = [], stdin/stdout/stderr = Stdio.Inherit \| Piped \| Null }`** (N12); `cmd.spawn(): Child` mit `stdin: ?Writer`, `stdout: ?Reader`, `stderr: ?Reader`, `wait(): ExitStatus`, `kill()`; Komfort `cmd.output(): Output { status, stdout: uint8[], stderr: uint8[] }`, `cmd.status()` | Rust `Command`, Python `subprocess.run` |
| O9 | **Konsole in `std.io`**: `stdin()` (Reader; `lines()`, `readLine(): ?string` = null bei EOF), `stdout()`/`stderr()` (Writer; zeilengepuffert am Terminal, blockgepuffert sonst, Flush bei Programmende), `print<T :: [Display]>(v)`, `println`, `eprint`, `eprintln` (ein Argument, der f-String formatiert), `flush()`. Terminal-Erkennung und Escapes in `std.term` | Rust, C |
| O10 | **Alles yieldet**: `read`/`write`/`accept`/`connect`/`wait` auf Handles parken den laufenden Task (S3/S4); Speicherströme parken nie; `main` ist ein Task (T6) — kein „nur in `run()`"-Vorbehalt | Go |
| O11 | **`std.uri`, Typ `Uri`, streng RFC 3986** (`Parse`; `scheme`, `authority`, `host`, `port`, `path`, `query`, `fragment`, `resolve(relative)`, Percent-Encoding; RFC 3987 IRI Tür). Name `Uri`, weil es der Name der Norm ist, die HTTP (RFC 9110) referenziert; WHATWG-URL-Lenienz ist Browser-Verhalten, kein Bibliotheksvertrag | C# `System.Uri`, Java `URI`, Go `net/url`; verworfen: WHATWG-Parser (Rust `url`) |

`std.http`/`std.term`/`std.compress` als Formen in B11 (Bibliotheksarbeit, keine Designfragen).

## B9 — Strings und Unicode: **entschieden** (2026-09-29)

| # | Entscheidung | Vorbild / Verworfenes |
|---|---|---|
| S1 | **`string` = unveränderliches UTF-8, `length()` in Bytes, O(1)**; `s[a..b]` → `StringView` mit Byte-Indizes, Panik an Nicht-Zeichengrenzen (A2); **`s[i]` → `char`** — das Zeichen, das an Byte `i` beginnt (`Index<int> { type Output = char }`, derselbe Index-Raum wie `s[a..b]`, dieselbe Grenzregel, O(1); gültige Indizes liefern `find`, `charIndices()`, Slice-Grenzen; `for (i in 0..s.length()) s[i]` ist bei Nicht-ASCII **laut** falsch — Guide: Zeichen über `chars()`); kein `IndexSet`; `chars(): Iterator<Item = char>` (`DoubleEnded`), `charCount()` (O(n), im Namen), `charIndices()`, `asBytes(): Slice<uint8>` (O(1)); `==`/`Ordered`/`TotalOrder`/`Hashable` byteweise (= Codepoint-Ordnung). **Member stehen einmal auf `StringView`; `string` erreicht sie über den Auto-View** (wie `T[]` → `Slice<T>`, A2). 4.x zählte Codepoints in O(n) | Rust `str`, Go; verworfen: Swift-Graphem-`count`, Python-Codepoint-Index (zwei Index-Räume, O(n) still), `s[i]` als `uint8` (Go — `asBytes()[i]`), `s[i]` als 1-Zeichen-View (falscher Typ für ein Zeichen) |
| S2 | **`Pattern`-Interface für Suchargumente**, konformiert von `StringView`, `char`, `fn(char) -> bool`, `Regex` — eine Signatur je Operation (D4: keine Typüberladung): `contains(p)`, `startsWith(p)`, `endsWith(p)`, `find(p): ?int`, `rfind(p)`, `split(p): Iterator`, `splitN(p, n)`, `splitOnce(p): ?(StringView, StringView)`, `trim(p = whitespace)`/`trimStart`/`trimEnd`, **`stripPrefix(p): ?StringView`**/`stripSuffix` (Absenz ist Information, B3), `replace(p, with)`, `replaceN`, `matches(p): Iterator` | Rust `Pattern` |
| S3 | Weitere Member: `isEmpty`, `isBlank`, `lines()` (`\n`, `\r\n`), `toUpper`/`toLower` (S4), `padStart/padEnd(width, fill = ' ')` (Breite in Zeichen), `repeat` = `*` (C7), `parse<T :: [Parse]>()` als Zucker für `T.parse(s)`, `count(p)`; Konstruktion `string.fromChars(iter)`, **`string.fromUtf8(bytes): string throws Utf8Error { offset }`**, `string.fromUtf8Lossy(bytes)` (U+FFFD), UTF-16 in `std.encoding`. **`StringBuilder`** (Klasse): `append<T :: [Display]>(v)`, `appendChar`, `appendStr`, `length()`, `clear()`, `toString()`; Ziel der f-String-Lowerung | Rust, Kotlin |
| S4 | **Unicode-Tiefe**: Tabellen (Kategorie, Simple Case Mapping, `White_Space`) generiert in der C-Schicht, **Unicode-Version gepinnt**, lesbar als `std.string.unicodeVersion`; **Simple Case Mapping, invariant** (`ß` bleibt `ß`, kein Locale — dokumentiert); `==` ist Codepoint-Gleichheit; **keine** Normalisierung, Grapheme, Breite im Kern (Ring `unicode`, B1) | Go `unicode`; verworfen: Full Case Mapping (Rust — `char` → Iterator), Locale-Parameter |
| S5 | **`char`**: **`isX` = Unicode, `isAsciiX` = ASCII** — konsequent: `isAlpha` (L*), `isDigit` (**Nd**; 4.x ASCII), `isAlphanumeric`, `isWhitespace` (White_Space), `isUpper/isLower`, `isControl`, `category(): UnicodeCategory`; `isAsciiDigit`, `isAsciiAlpha`, `isAsciiHexDigit`, `isAsciiWhitespace`; `toUpper/toLower(): char` (simple), `toDigit(radix): ?int`, `char.fromDigit(n, radix): ?char`, `toUint32()`/`char.fromUint32(n): ?char` (Z8); `parse` bleibt ASCII (Z6) | Rust `is_alphabetic`/`is_ascii_alphabetic` |
| S6 | **`Display` bekommt ein zweites Mitglied mit Default**: `fn showTo(&out: StringBuilder): void { out.appendStr(show()); }` — f-Strings und Container-`Display` rufen `showTo`; Kerntypen überschreiben es (keine Zwischenstrings, kein O(n²) in Ketten). `Debug` ebenso (`debugTo`). Ein Interface, derselbe Mechanismus mit Ziel — kein `Formatter`-Typ | Rust `fmt(&mut Formatter)` als Ergänzung; verworfen: nur `show(): string` |
| S7 | **Formatsprache** (Y7): `std.fmt.format(template, args...)` zur Laufzeit mit der f-String-Grammatik; `Format { fn format(spec: StringView, &out: StringBuilder) }` für Typen mit eigenen Specs; Breite/Ausrichtung/Füllung generisch für jeden `Display`-Typ, gezählt in Zeichen | Python |
| S8 | **`std.regex`**: `Regex.new(pattern): Regex throws RegexError` (`r"…"`; `comptime Regex.new(…)` prüft zur Übersetzungszeit), `isMatch`, `find(s): ?Match { start, end, group(i), named(n) }`, `findAll`, `captures`, `replace`, `split`; RE2-Syntax (Klassen, Gruppen, benannte Gruppen, Unicode-Klassen; **keine** Backreferences, kein Lookaround), **lineare Zeit** (Pike-VM + lazy DFA); `Regex :: [Pattern]` | Go `regexp`, Rust `regex`; verworfen: Backtracking (PCRE, .NET — ReDoS) |

## B10 — Serialisierung: **entschieden** (2026-09-29)

```
interface Encode { fn encode(&e: Encoder): void throws EncodeError; }
interface Decode { static fn decode(&d: Decoder): Self throws DecodeError; }
interface Codable :: [Encode, Decode] {}
```

`Encoder`/`Decoder` sind Interfaces, die ein Format implementiert; Datenmodell mit zehn Formen:
`null`, `bool`, `int`, `uint`, `float`, `string`, `bytes`, `seq`, `map`, `struct(name, fields)`,
`variant(enum, name, payload)`.

| # | Entscheidung | Vorbild / Verworfenes |
|---|---|---|
| E1 | **Modul `std.codec`** (Paar, `Encoder`/`Decoder`, Fehler, Attribut; B1-Arbeitsname `encode` ersetzt); Formate sind eigene Module (`std.json`, `std.toml`) mit je einem `Encoder`/`Decoder`. **Kein Format ohne das Paar** (SL-14) | Swift `Codable`, Rust `serde`; verworfen: `ToJson`/`FromJson` je Format (4.x), Go-Reflexion |
| E2 | **Container-Modell**, kein Visitor: `Encoder` bietet `encodeInt(v)`, …, `encodeSeq(len): SeqEncoder`, `encodeMap(len): MapEncoder`, `encodeStruct(name, n): StructEncoder { field(name, v: Encode) }`, `encodeVariant(enum, name, index, payload)`; `Decoder` spiegelt pull-basiert (`decodeStruct(name, fields: string[]): StructDecoder { field<T :: [Decode]>(name): T }`, `SeqDecoder.next<T>(): ?T`); nicht selbstbeschreibende Formate dekodieren Structs in Feldreihenfolge | Swift `KeyedDecodingContainer`; verworfen: serdes Visitor-Doppeldispatch |
| E3 | **Synthese über die Konformanzliste** (A5): `struct User :: [Codable] { id: int, name: string, mail: ?string }` feldweise per `comptime for (f in fields(Self))`, Deklarationsreihenfolge; Enums: Unit-Varianten als String, Nutzlast-Varianten **extern getaggt** (`{ "Circle": { "r": 1 } }`); eigene `encode`/`decode` ersetzt die Synthese | serde |
| E4 | **Steuerung per Art-1-Attribut `@Codec`** (R4): am Feld `@Codec { name = "user_id", skip = true, default = true }`, am Enum `@Codec { tag = "kind" }` (intern getaggt), am Typ `@Codec { rename = .camelCase \| .snakeCase, denyUnknown = true }` | serde-Attribute; Swift `CodingKeys` verworfen |
| E5 | **Fehler**: `DecodeError { kind: Missing \| TypeMismatch \| Invalid \| UnknownField \| UnknownVariant, path: string ("users[0].mail"), detail }`, `EncodeError { path, detail }`; Formatfehler eigene Typen (`JsonError { line, column }`, `TomlError`) — `json.decode<T>(text): T throws [JsonError, DecodeError]` | Swift `DecodingError.codingPath` |
| E6 | **Regeln**: `?T` ↔ `null` **oder fehlend**; fehlendes Pflichtfeld → `Missing` (außer `default`); unbekanntes Feld ignoriert (`denyUnknown` dreht es); `uint8[]` formatabhängig (JSON Base64, TOML Array); `Instant` ↔ RFC 3339; `Map<K, V>` bedingt für `K` = `string` oder `Integer` (Zahlen als Schlüsselstrings), sonst Übersetzungsfehler; Ganzzahl-Überlauf beim Dekodieren → `Invalid`; `Map`-Schlüsselreihenfolge unspezifiziert, `sortKeys`-Option | serde; verworfen: Swifts Map-als-Paarliste |
| E7 | **`std.json`**: `json.encode<T :: [Encode]>(v, opts = JsonOptions { pretty = false, indent = 2, sortKeys = false }): string`, `json.encodeTo(v, w: Writer)`, `json.decode<T :: [Decode]>(text): T`, `json.decodeFrom<T>(r: Reader)`; **`JsonValue`** als dynamischer Baum (`enum { Null, Bool, Int, Float, String, Array(List), Object(Map) }`), selbst `Codable` (`json.decode<JsonValue>` = altes `parse`); `[]` über `Index<string>`/`Index<int>` → `?JsonValue`, `path("a.b[0]")`, `Display` kompakt, `Debug`, `Equatable`. Strikt RFC 8259 (JSON5 Tür) | Rust `serde_json::Value`, Go |
| E8 | **`std.toml`**: `toml.decode<T>`, `toml.encode`, `TomlValue` (mit `Datetime`); TOML 1.0; Manifest-Leser (Bereich 11) nutzt es | Rust `toml` |
| E9 | **Türen**: CBOR (RFC 8949, per D zulässig), MessagePack, CSV, JSON5/JSONC, streamender `SeqDecoder` | — |

## B11 — Zeit, Zufall, Hash, Krypto, Encoding, HTTP, Terminal, Kompression, OS: **entschieden** (2026-09-29)

| # | Modul / Entscheidung | Vorbild / Verworfenes |
|---|---|---|
| Q1 | **`std.time`** — `Duration` (Struct, `int` Nanosekunden; `ofSeconds/ofMillis/ofMicros/ofNanos/ofMinutes/ofHours` (`ofSecs` veraltet seit 5.3), `secs()`/`millis()`/`asSecsFloat()`, `Add/Sub/Mul<int>/Div<int>`, `Ordered`/`TotalOrder`/`Hashable`/`Default`, `Display` `1.5s`, **`Parse` `"1h30m"`**); **`Instant`** = Wanduhr-Zeitpunkt UTC (`now()`, `ofEpochMillis(n)`, `epochSecs/Millis`, `+ Duration`, `since(o)`, `Parse`/`Display` RFC 3339, `Codable`); **`Monotonic`** (`now()`, `elapsed()`); Kalender `Date`, `Time`, `DateTime { date, time, offset }`, `Zone.utc`/`Zone.fixed(offset)`/**`Zone.load("Europe/Berlin")`** (TZif RFC 8536 aus der System-Datenbank; fehlt sie → `TimeError`, Ring `tzdata`)/`Zone.local()`, `instant.toDateTime(zone)`, `plusDays`, `dayOfWeek`, `isLeapYear`; **Formatmuster nach UTS #35** (`"yyyy-MM-dd HH:mm"`); `sleep`/`Timer` in `std.task` (K3) | Go `time`, Java `java.time`; verworfen: Gos Referenz-Layout, Rust `Instant`=monoton (Kollision mit 4.x), Zeitzonen ganz im Ring |
| Q2 | **`std.random`** — `Random` (Klasse, **ChaCha8**, Strom **stabil innerhalb eines Majors** — zugesagt), `Random.seeded(seed: uint64)`, `Random.fresh()` (aus `crypto.randomBytes`); `nextInt()` = **volle 64 Bit, `int.min..=int.max`** gleichverteilt (Rust; Gos nicht-negatives `Int64` verworfen — `% 10` überrascht), `nextUint64()`, `nextInRange(r: Range<int>)` (Rejection Sampling — die Form für alles Praktische), `nextFloat()` [0,1), `nextBool()`, `nextBytes(into)`, **`nextNormal(mean = 0.0, stdDev = 1.0)`** (Standardnormalverteilung; Javas Name `nextGaussian` verworfen), `shuffle(s: Slice<T>)`, `choice(s): ?T`, `sample(s, k)`; freie Kurzformen über eine thread-lokale Instanz: `random.int(0..10)`, `random.float()`, `random.shuffle(xs)`; weitere Verteilungen Tür | Go 1.22 `math/rand/v2`, Rust `rand`; verworfen: PCG, Mersenne Twister |
| Q3 | **`std.hash`** — `interface Hasher { fn write(bytes: Slice<uint8>); fn writeInt(v: int); …; fn finish(): uint64 }`; `DefaultHasher` (SipHash-1-3, Prozessschlüssel), `FixedHasher` (Nullschlüssel, reproduzierbar), `Fnv1a64`; **`Hashable { fn hash<H :: [Hasher]>(&h: H): void }`** (K2 präzisiert: generisch, kein Vtable); `crc32`, `crc32c`, `adler32`; xxHash Tür | Rust `Hash`/`Hasher`, Swift `Hasher` |
| Q4 | **`std.crypto`** — `interface Digest { static let size: int; mut fn update(bytes); fn finish(): uint8[N] }` → `Sha256`, `Sha512`, `Sha1`, `Md5` (Doku-Warnung), Einzeiler `sha256(bytes): uint8[32]`; `Hmac<D :: [Digest]>`; `randomBytes(n)`, `randomUint64()`; `constantTimeEq(a, b)`; **Türen** (U2): Ed25519, X25519, ChaCha20-Poly1305, Argon2 | Go `crypto/*`, Rust `digest` |
| Q5 | **`std.encoding`** — Namensräume als Structs mit statischen Membern: `Base64.encode(bytes): string`/`decode(s): uint8[] throws EncodingError { offset }`, `Base64Url`, `Hex`, `Utf16.encode(s): uint16[]`/`decode(units)`; `extend Slice<uint8> { getUint32LE(at), getInt64BE(at), … }`, `int.fromBytesLE(s)` (Z1-Gegenstück); `ByteBuffer` (O2) zum Bauen — **`std.bytes` geht auf** | Go `encoding/*`, Kotlin `object` |
| Q6 | **`std.http`** — HTTP/1.1 Client **und** Server über `Reader`+`Writer`: `Request { method, uri: Uri, headers: Headers, body: ?Reader }`, `Response { status, headers, body: Reader }` mit `text()`, `bytes()`, `json<T>()`; `Client.get(uri)`, `Client.send(req)`, Options `{ followRedirects = false, timeout }`; **`Server.bind(addr).serve(handler: fn(Request): Response throws Error)`** — ein Task je Verbindung; Keep-Alive, Chunked; **TLS über einen `Transport`-Haken** (`fn(SocketAddr) -> Stream`), den das Ring-Paket `tls` besetzt; `Headers` case-insensitiv; kein Cookie-Jar, HTTP/2 Tür | Go `net/http`, Rust `hyper`+`rustls` |
| Q7 | **`std.term`** — `isTerminal(stream)`, `size(): ?(int, int)`, `Style { fg, bg, bold, … }.apply(s)`, `Color` (16/256/RGB), `cursor`/`clear` (ECMA-48), respektiert `NO_COLOR`/`TERM`; Raw-Mode Tür | Rust `crossterm` (Teilmenge) |
| Q8 | **`std.compress`** — `GzipReader<R>`/`GzipWriter<W>`, `Deflate*`, `Zlib*` als Strom-Adapter; `gzip.compress(bytes, level)`/`decompress(bytes)` | Go `compress/gzip`, Rust `flate2` |
| Q9 | **`std.os`** — `args()`, `env(name): ?string`, `envs(): Map`, `setEnv`, `cwd()`, `setCwd`, `exit(code): never`, `platform`/`arch`, `homeDir`, `tempDir`, `hostname`, `cpuCount`, `pid`. **Signale**: `enum Signal { Interrupt, Terminate, Hangup, Quit, User1, User2, WindowChange, Other(n) }` — abstrakte Namen; Windows kennt nur `Interrupt` (Ctrl+C/Break) und `Terminate` (Konsole schließt); `os.signals(Signal.Interrupt, Signal.Terminate): Channel<Signal>` (mehrere je Aufruf, Kanal schließen = abbestellen; **ohne Abonnement OS-Default**); Zustellung Self-Pipe → Poller (S2) → Kanal, nie Lyric-Code im Handler; **intern**: `SIGCHLD` (Prozess-Modul), `SIGPIPE` ignoriert → `BrokenPipe`, `SIGALRM` (Timer); **nicht**: `KILL`/`STOP` (der Kernel liefert sie nicht), Fehler-Signale (`SEGV`/`BUS`/`FPE`/`ILL`/`ABRT` = Absturz mit Backtrace, kein Kanal; Guard-Pages der Koroutinen-Stacks intern); `child.signal(Signal.Terminate)` (O8); `os.kill(pid, s)` Tür. **Vormerk Bereich 11**: ein eingebettetes Runtime installiert **keine** Handler (`Runtime.init(installSignalHandlers = false)`, `os.signals` → `Unsupported`) — sie gehören dem Host. **Bare-Metal/Kernel/Firmware**: kein Ring, sondern ein „freestanding"-Laufzeitprofil ohne GC/libc — **Tür**, nicht 5.0 (Rust `no_std`, Zig `freestanding`; Go kann es nicht) | Go `signal.Notify`, Rust `signal-hook` |
| Q10 | **Nebenläufigkeit, Modulschnitt** (Inhalt 06): **`std.task`** — `spawn`, `Task<T>`, `TaskScope`, `spawnDetached`, `sleep`, `Timer`, `Channel<T>`, `Select`, `timeout`, `Cancelled`, `ChannelClosed`; **`std.sync`** — `Mutex<T>`, `RwLock<T>`, `Once`, `Atomic<T>`, `Semaphore`; **`std.thread`** — `Thread.spawn` (gibt einen Task-Handle, „join“ ist `await()` — *Review 2026-10-05, M6-20*), `Pool`, `parallelMap`, `Isolate` (Muster G7); *seit 2026-12-24 dazu `parallelForEach`, `parallelChunks`, `parallelFold` und `Pool.shared()` (Nachtrag „`std.thread`“ unten)* | Kotlin, Rust `std::sync` |

## B12 — Test und Bench: **entschieden** (2026-09-29)

| # | Entscheidung | Vorbild / Verworfenes |
|---|---|---|
| X1 | **Assertions in `std.test`** (`assert(cond)` ist Prelude und panikt): `assertEq(actual, expected, msg = "")`, `assertNotEq`, `assertTrue/False`, `assertNull/NotNull`, `assertClose(a, e, tolerance)`, `assertLess/Greater`, `assertContains(c: Contains<T>, x)`, `assertEmpty`, `fail(msg): never`; **`assertThrows<E :: [Error]>(f: fn() -> void throws E): E`** (Lambda-Form, `E` inferiert, **gibt den Fehler zurück**), `assertPanics(f)` (eigener Task, prüft `Panicked`, T4). Reihenfolge `(actual, expected)` (N13). **Meldungen über `Debug`** (D7) und **`@callerExpr`** (09 Q10): `assertEq(xs.length(), 3)` meldet `xs.length() = 2, expected 3`; Strings: erste abweichende Position, mehrzeilig als Zeilen-Diff | JUnit/Kotlin, Rust `assert_eq!`, power-assert |
| X2 | **Test = Funktion** `@Test fn` ohne Parameter, im Paket (V4); **Subtests** `subtest("name") { … }` für tabellengetriebene Tests (einzeln berichtet, Lauf geht nach Fehlschlag weiter); `@Test { skip = "grund" }`; Filter über CLI (`lyric test -f name`). **Kein Setup/Teardown** — Fixtures sind Aufrufe plus `using` (SL-15) | Go `t.Run`; verworfen: JUnit `@Before`, Klassen-Fixtures |
| X3 | **Isolation**: jeder Test in einem eigenen Task (Panik → Test rot, Lauf geht weiter), Timeout je Test (Default 60 s, `@Test { timeout = … }`); **sequenziell je Paket, `@Test { parallel = true }` opt-in** (ohne `Send`/`Sync` ist Parallel-Default eine Falle: cwd, env, globale `var`); Pakete parallel zueinander | Go; verworfen: Rusts Parallel-Default |
| X4 | **`@Bench fn name(&b: Bench)`** mit `b.iter { … }` (Warmup, Iterationen bis stabil), `b.bytes(n)`, `blackBox(x)` gegen DCE; Bericht ns/op, Allokationen/op (GC-Zähler), MB/s; `lyric bench --save/--compare` (Bereich 11) | Go `testing.B`, Rust `criterion` (Teilmenge) |
| X5 | **`///`-Codeblöcke laufen als Tests** (09) | Rust doctests |
| X6 | **Ring**: Property-Tests, Snapshots, Mocking; Coverage-Werkzeug Bereich 11 | — |

## B13 — `std.meta` und `std.syntax`: **entschieden** (2026-09-29)

| # | Entscheidung | Vorbild |
|---|---|---|
| M1 | **`std.meta`** (nur `comptime`, R1–R6): `fields<T>(): FieldInfo[]` (`name`, `type: Type`, `index`, `visibility`, `isVar`, `attributes`), `variants<E>(): VariantInfo[]` (`name`, `index`, `payload`), `members<T>()`, `conformances<T>()`, `hasConformance<T, I>()`, `typeName<T>()`, `isStruct/isClass/isEnum/isInterface<T>()`, `attributes<T>()`, `sizeOf<T>()`, `alignOf<T>()`; Feldzugriff `this.[f]` (R2); `target { os, arch, pointerWidth, endian }`, `profile { name, debug }` (A6); `Type` ist ein `comptime`-Wert, einsetzbar in Typposition eines `quote` | Zig `@typeInfo`, Nim |
| M2 | **`std.syntax`**: AST als **Enums/Structs mit `Box`-Nutzlast** (`Box` zählt als Wert — 09 Q1 präzisiert): `Expr`, `Stmt`, `Block { stmts }`, `Decl` (`FnDecl`, `StructDecl`, `ClassDecl`, `EnumDecl`, `InterfaceDecl`, `ExtendDecl`, `LetDecl`, …), `Type`, `Pattern`, `Ident { name, span }`, `Literal`, `Param`, `Attribute`, `Span { file, line, column }`; jeder Knoten `span`, `Debug`, `toSource(): string`; Bauen über `quote`/`#{}`, `Ident.fresh("hint")` (Hygiene), `parseExpr(s: string): Expr` für DSL-Strings (Q5); Gehen über `children()`/`walk(f)`/`map(f)`; Diagnosen `error(node, msg): never`, `warn(node, msg)`, `note` | Nim `macros`, Rust `syn` (ohne Token-Strom) |
| M3 | **Stabilität**: AST-Enums `@NonExhaustive` (neue Knotenarten je Minor; Makro-`match` braucht `_`); `std.syntax` mit dem Compiler versioniert, kein Ring | — |
| M4 | **Nicht**: Laufzeitreflexion, `typeof` zur Laufzeit, dynamischer Aufruf (R6) — Feldnamen zur Laufzeit nur als `comptime`-synthetisierte Tabelle (`Debug`, `Codec`) | Zig |

## Review 2026-10-05 — Nachträge beim Bauen (M4–M8a)

Entscheidungen des Maintainers aus der Durchsicht der offenen Punkte vor dem Abschluss von M8a.
Die Kennungen sind die des Reviews; „Betrifft“ nennt, was die Zeile ändert oder schärft. Wo eine
ältere Zeile dieses Dokuments dem widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| C1 | **Zuschnitt**: M8a schließt mit `StringView`, `Pattern`, `fromUtf8`, `showTo`/`debugTo`, der Container-Anzeige (C9), `collect`/`FromIterator` und `x in xs`. Der Rest ist **M8c**, nach M8b: Unicode-Tabellen und `char`-Prädikate, die übrigen Adapter und Terminatoren, Set-Operationen, `map[k]`, `Result`, `From`/`Into`, `std.fmt.format`, `@Bench` (13) | B1 |
| C2 | Die **Unicode-Tabellen** entstehen aus eingecheckten UCD-Dateien (`UnicodeData.txt`, `PropList.txt`) über einen Generator; `unicodeVersion` kommt aus der Datei | B9 |
| M5-2 | `Exception` (05 E6) ist im Prelude (12 K05) | B2 |
| M6-7 | `sequence` ist im Prelude | B2 |
| M6-8 | Die Konstruktoren von `Duration` heißen `ofSeconds`, `ofMillis`, … (Q1; `ofSecs` veraltet seit 5.3) | B2 N3, B11 Q1 |
| A9g | **Jeder Iterator-Typ endet auf `Iter`**: `MapIter`, `FilterIter`, `TakeIter`, `SkipIter`, `TakeWhileIter`, `SkipWhileIter`, `StepByIter`, `EnumerateIter`, `InspectIter`, `ZipIter`, `ChainIter`, `CharsIter`, `SplitIter`, `LinesIter`, `MapEntriesIter`, `MapKeysIter`, `MapValuesIter`. `Map<K, V>` bleibt so allein die Sammlung | B2 N-Reihe, B6 I3 |
| M8a-10 | `Ordering :: [Equatable, Hashable, Debug]` | B4 |
| A9a | `Parse`: `Invalid` hat Vorrang vor `Overflow` (`"99999999999999999999x"` ist `Invalid`) | B5 Z6 |
| A9b | `x.atan2(y)` ist der Winkel des Punkts (x, y) — umgekehrt zu Rusts `y.atan2(x)` | B5 |
| A9c | `leastPositive` ist der kleinste Subnormale (5e-324) | B5 Z2 |
| A9d | `round` rundet eine Hälfte von null weg | B5 |
| A9e | `char.toUint32()` entfällt (`as uint32`) | B5 Z8 |
| M8a-7 | `parse` mit Radix gibt es am konkreten Typ (`int.parse("ff", 16)`), generisch nur `T.parse(s)`. `exact` und `clamping` sind statische Member von `Integer` | B5 Z4, Z6 |
| M8a-9 | **Ein `float32` druckt als die kürzeste Darstellung, die als `float32` zurückliest** (`0.1`, nicht `0.10000000149011612`) | B5 Z5 |
| M8a-11 | `ParseError` ist ein Struct mit `kind: ParseErrorKind`. Float-Parse: `inf` und `nan` nur klein, `.5` und `5.` gelten, jenseits des Bereichs ∞ oder 0, nie `Overflow`. Das „…“ in B5 sind `asin acos atan sinh cosh tanh`. Float-Text schlicht für Exponenten von −4 bis unter 16, sonst `1e+16`. `gcd(int.min, 0)` paniert, `clamp` paniert bei `lo > hi` und gibt NaN unverändert zurück, `lerp` ist an beiden Enden exakt | B5 |
| M8a-6 | Unter `I :: [Iterator]` ohne Fixierung ist der Fehlertyp **offen**: die Schleife trägt `try`, die Funktion `throws I.Error`. Wer nur nicht werfende Iteratoren will, fixiert `Error = never` | B6 I5 |
| M8a-4 | I6 ganz: auch eine generische Schleife schließt, was die Instanz `Closeable` macht (05 R7). Adapter reichen `close()` an ihren inneren Iterator durch | B6 I6 |
| M8a-11 | Die Warnung „Iterator-Local zweimal im Schleifenkopf“ gilt nur Referenz-Iteratoren (ein Struct-Iterator wird je Schleife kopiert). `RangeInclusive` hat kein Erschöpft-Flag; seine Felder ändern sich nach dem Ende beobachtbar | B6 I2, I10 |
| C4 | „Changed while it was walked“ ist der eigene Panik-Code `LYR-RT0016` | B6 I9 |
| A1 | **`Heap` gibt das kleinste Element zuerst** | B7 C1 |
| B16 | `copyInto(dst)`: das Ziel ist mindestens so lang, sonst Panik; ein längeres Ziel behält seinen Rest; überlappende Views kopieren richtig | B7 C2 |
| A3 | `Format` nimmt `spec: StringView`, sobald `StringView` gebaut ist | B9 S7 |
| A4, M8a-8 | Formatsprache: Nullauffüllung gruppiert mit; unter einer Präzision geht eine exakte Hälfte von null weg (08 Y7) | B9 S7 |
| M8a-11 | **`lyric test`**: `@Test`-Funktionen sind nicht `private`; Testmodule heißen `<paket>.tests.<pfad>`; die Ausgabe ist `ok`/`FAIL`/`skip` je Test und eine Zählzeile; ein Timeout beendet den Lauf | B12 |
| M6-20, M6-31 | `Thread.spawn` gibt einen Task-Handle; von den Weckern gehört nur `Semaphore` zu 5.0 (06) | B11 Q10 |

## Review 2026-10-07 — die offenen Punkte nach M8a

Entscheidungen des Maintainers aus der gemeinsamen Durchsicht der offenen Punkte, die der Lauf
R0–S16 gesammelt hat. Die Kennung ist der Slice, der den Punkt fand; „Betrifft“ nennt, was die
Zeile ändert oder schärft; die Uhr steht in der Zeile. Wo eine ältere Zeile dieses Dokuments dem
widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| S14 | **`Debug` eines Textes maskiert wie Rust** (`escape_debug`): `\"` und `\\` im Text, `\'` im `char`, `\n`, `\r`, `\t`, `\0`, andere nicht druckbare Zeichen als `\u{…}`. `["a\"b", "c"]` druckt so, wie es geschrieben ist — die Grenzen, die C9 mit den Anführungszeichen zieht, bleiben auch bei einem `"` im Text. Heute maskiert er nichts. Verworfen: Pythons Wechsel des Anführungszeichens (zwei Formen für einen Wert). Uhr: M8c, mit den Unicode-Tabellen (was druckbar ist) | C9 |
| S13 | **`&` fällt aus den Builder-Signaturen**: `showTo(out: StringBuilder)`, `debugTo(out: StringBuilder)`, `format(spec: StringView, out: StringBuilder)`. Der Builder ist eine Klasse und schreibt schon über die Referenz; `&` gab dem Gerufenen nur das Recht, die Referenz als Ganzes zu ersetzen, und kostete jeden Aufrufer ein `var` — in einer Methode des Builders selbst ist `&this` kein Ort, `append` ging über `var me = this`. Uhr: M8c, mit `std.fmt.format` | S6, S7, 04 D6, 08 A3 |
| S12c | **Trimmen mit Muster unter eigenem Namen**: `trimMatches(p)`, `trimStartMatches(p)`, `trimEndMatches(p)` (Rust); `trim()`, `trimStart()`, `trimEnd()` bleiben ohne Muster und nehmen Leerraum. Ersetzt `trim(p = whitespace)` — einen Vorgabewert für einen generischen Parameter (`P :: [Pattern]`) gibt es in der Sprache nicht, und er käme nur hierfür. Uhr: M8c | S2 |
| S12d | **`toBytes(): uint8[]` statt `asBytes(): Slice<uint8>`**: eine Kopie. Ein `Slice<uint8>` schreibt durch, ein `string` ist unveränderlich — als View herausgegeben wäre es ein Loch. Verworfen: ein eigener, nur lesender Byte-View — ein Typ mehr für einen Fall, den die Kopie deckt. Uhr: M8c. *Seit 2026-12-23 (03 ZS13, ab Edition `"5.4"`) liest `Slice<uint8>`: die Bytes eines `string` sind ohne Kopie als lesende Sicht erreichbar, und die Verwerfung des nur lesenden Byte-Views oben gilt für die Edition `"5"`; `toBytes()` bleibt die Kopie* | S1 |
| R9c | **SipHash-1-3 bleibt der Vorgabe-Hasher**: fest gegen Hash-Flooding, wie in Rusts std. Er kostet 21 % von `maps` (Gos AES-Hash 3–4 %); Messpunkt 3 hält nach M8a trotzdem (1,36× Go, auf dem CI-Runner 0,99×). Verworfen für jetzt: ein schneller Hash mit Prozessschlüssel als Vorgabe (Gos Weg — schützt nur ungefähr) und zwei Vorgaben (`Map` schnell, eine zweite fest — zwei Namen für eine Sache). Uhr: neu entscheiden, wenn M10 (HTTP, fremde Schlüssel) den Bedarf zeigt, spätestens mit Messpunkt 3 in M11 | K2 |

## Review 2026-10-08 — die offenen Punkte aus M8b

Entscheidungen des Maintainers („alle Empfehlungen“) zu den offenen Punkten, die M8b S2–S9
gesammelt hat. Kennung, „Betrifft“ und Uhr wie im Abschnitt davor; wo eine ältere Zeile dieses
Dokuments dem widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| S10 | **`Reader` und `Writer` werfen `[IoError, Cancelled]`**: ein Read auf einem Socket oder einer Pipe wartet unbegrenzt, und ein Abbruch — `timeout(d) { … }` (O7: der eine Mechanismus), das Ende eines `TaskScope` — muss ihn beenden, mit dem Fehler, den jedes Warten der Sprache gibt (06). Was nie abbricht — die Speicherströme, `File` (die S6b-Zeile unten) — deklariert nur `IoError`, denn eine Implementierung wirft höchstens, was das Member erlaubt (Spec 06 §2 Regel 4); die Defaults, `io.copy` und die Puffer-Hüllen über einem beliebigen Strom deklarieren beides. Die Konsole und `std.fs` behalten ihre Oberfläche bei `IoError` (`fs.readText` & Co., `FileLinesIter`, `stdin()` mit einem eigenen `StdinLinesIter`): über einer Datei oder der Konsole kann `Cancelled` nicht kommen, ein interner Helfer `uncancelled` sagt es. Die Zeilen eines `TextReader` über einem beliebigen Strom haben `Error = Join<IoError, Cancelled>`, also `Error` (I5). Die Doc-Comments von `Reader` und `Writer` sagen, warum. Gebaut: M8b S10a. Verworfen: eine `IoErrorKind` für den Abbruch (O3s Liste, Javas `InterruptedIOException`) — ein `catch (e: IoError)` nähme den Abbruch für einen Fehler des Stroms, und eine Schleife, die danach neu liest, endete nie und ein Read, der beim Abbruch den Socket schließt und `Closed` wirft (eine Nebenwirkung, die niemand bestellt hat). Uhr: M8b S10, vor dem Netz | O1, B8 (die Interfaces), O10 |
| S8a | **Die Standardfehlerausgabe ist immer zeilengepuffert**, auch in eine Pipe oder Datei: eine Diagnose in einem Log oder einem CI-Lauf kommt, wenn sie geschrieben wird, nicht 8 KiB später. Die Ausgabe bleibt zeilenweise am Terminal, blockweise sonst. Wie Python 3.9+; C, Rust und Go puffern stderr gar nicht (jeder Aufruf ein Systemaufruf). Gebaut: M8b S8c | O9 |
| S8b | **`print` in eine Pipe, die niemand liest, beendet das Programm still**, wie SIGPIPE es beendet hätte — unter POSIX am Signal, die Shell zeigt 141: ein `BrokenPipe` beim Flush von `print`, `println`, `flush()` oder beim Flush, wenn `main` zurückkehrt; die Standardfehlerausgabe wird vorher geschrieben. `prog \| head -1` hört auf, wenn `head` aufhört. Die `Writer` von `stdout()` werfen `BrokenPipe` weiter (Q9 bleibt: SIGPIPE ignoriert), ein Fehler auf stderr wird weiter verworfen; `panic`, ein Fehler aus `main` und `os.exit` behalten ihren Code. Nur, wo die Laufzeit die Signale des Prozesses hat — ein Host entscheidet selbst. Windows hat das Signal nicht und läuft weiter, wie Go dort. Wie Go auf POSIX; Rust panikt in `println!`. Gebaut: M8b S8c | O9, Q9 |
| S6b | **Ein Aufruf an eine reguläre Datei ist kein Abbruchpunkt** (bestätigt): er parkt den Task, endet in begrenzter Zeit, und ein Abbruch zeigt sich beim nächsten echten Warten. Früher aufzuhören gäbe dem Aufrufer einen Puffer zurück, in den der Pool noch schreibt — P4 (13) verbietet die Kopie, die das löste. Wie Go mit Datei-I/O | O10 |
| S3 | **Die Puffer-Hüllen sind Klassen** (bestätigt, die Umsetzungsnotiz in O2): die Inline-Form wartet auf Views über Frame-Arrays, die 03 §5.3 bewusst nicht hat. `BufWriter.close()` lässt den inneren Writer offen; dass `BufWriter.new(File.create(p))` die Datei ohne Warnung leckt, schließt die R3-Warnung, wenn sie einen Handle ohne eigenen Namen sieht. Uhr: M12 | O2 |
| S4c | **`random.nextInRange(0..10)`, `random.nextFloat()`, `random.shuffle(xs)`** statt der Kurzformen `random.int(…)` und `random.float()`: `int` und `float` sind eingebaute Typnamen, die keine Deklaration trägt (07 K5) — die Namen der Methoden von `Random`, ein Name je Konzept. Verworfen: K5 für modulqualifizierte Funktionen lockern (größer, und `int(…)` läse sich als Konversion) | Q2 |
| S4b | **`Digest.finish(): uint8[]`** statt `uint8[N]`: ein Interface nennt keine Länge je Implementierer, solange es keine generische Konstante gibt (03 T13). *Runde 2026-12-20: Wertparameter und `const` in Interfaces gibt es ab 5.3 (03 KW4, KW5); ob `Digest` seine Länge damit nennt, ist offen (unten)* Der Einzeiler `sha256` behält `uint8[32]`; `blockSize` und `new()` im Interface braucht `Hmac<D>` | Q4 |
| S4b | **Ein nacktes `T[N]` ist `Equatable` und `Hashable`**, wie C8 es sagt: der Compiler erzeugt `equals` und `hash` je Instanztyp in der Senkung, denn `extend` auf `T[N]` ist verboten (03 M4-2). Ein Struct mit einem `T[N]`-Feld vergleicht schon elementweise; heute fehlt `d == digest()` für `uint8[4]` (`LYR-SEM0059`), nichts in M8b hängt daran (`constantTimeEq`, `toArray()`). Uhr: M8c. *Gebaut M8c S3b, anders als hier gedacht: nicht in der Senkung, sondern als Quelltext im Resolver — je Länge, die das Programm schreibt, ein Block `Equatable` und einer `Hashable` auf `T[N]` in std.core, wie die Synthese von 04 D7. Ein Block über eine geschriebene Länge ist schreibbar, nur einer über eine generische nicht; so bleibt es eine Grammatik, ein Checker, eine Senkung.* | C8 |
| S4a | **Base64 ohne Padding** (JOSE, RFC 7515) kommt, wo es gebraucht wird — als eigene Funktionen oder als Options-Struct (N12), entschieden dort. Bis dahin sind beide Alphabete gepaddet und streng dekodiert (RFC 4648 §3.2). Uhr: M10, mit `http` und `uri`. **Entschieden M10 S5 (2026-10-14):** `Base64Url.encodeUnpadded`/`decodeUnpadded`, eigene Funktionen, so streng wie die gepaddeten | Q5 |

## Review 2026-10-08 (2) — die offenen Punkte aus M8b S10–S12

Entscheidungen des Maintainers („alle Empfehlungen“) zu den offenen Punkten, die M8b S10–S12
nach der ersten Durchsicht gesammelt hat. Kennung, „Betrifft“ und Uhr wie im Abschnitt davor; wo
eine ältere Zeile dieses Dokuments dem widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| S10b | **`IpAddr` trägt Bytes und Gruppen als Felder** (bestätigt): `V4(uint8, uint8, uint8, uint8)`, `V6(` acht `uint16)` — `IpAddr.V4(127, 0, 0, 1)`; die acht Felder sind die Gruppen, die RFC 5952 schreibt. Rust kapselt eigene Typen (`IpAddr::V4(Ipv4Addr)`), Go nimmt ein Byte-Slice. Verworfen: `V4(uint8[4])`/`V6(uint8[16])`, sobald ein nacktes `T[N]` gleich und hashbar ist (die S4b-Zeile oben) | O7 |
| S10c | **`resolve` ist kein Abbruchpunkt** (bestätigt): er läuft auf dem I/O-Pool wie ein Datei-Aufruf (die S6b-Zeile oben), endet in begrenzter Zeit — beim Resolver Sekunden, nicht Millisekunden —, und ein Abbruch zeigt sich beim nächsten echten Warten. Go bricht `LookupHost` über einen Context ab, Rust gar nicht. Eigene Fristen, wenn `http` sie braucht. Uhr: M10 | O7, O10 |
| S12a | **Prozesse über `fork` und `exec`**, nicht `posix_spawn` (bestätigt; 13 S12): ein Arbeitsverzeichnis bräuchte dort `posix_spawn_file_actions_addchdir_np` (glibc 2.29), und zig baut ohne Versionsangabe gegen eine ältere glibc. Ein Weg für alles, wie Rusts Rückfallweg; den PATH sucht der Elternprozess, das Kind tut nur, was nach einem `fork` sicher ist. Verworfen: die glibc-Version im Ziel auf 2.29 festlegen — die Programme liefen auf älteren Systemen nicht mehr | O8 |
| S12a | **`env` legt die Paare über die geerbte Umgebung** (bestätigt), wie Rusts `Command`. Eine leere Umgebung (Rusts `env_clear`) ist eine Tür | O8 |
| S12a | **`Child.stdin: ?PipeWriter`, `stdout`/`stderr: ?PipeReader`** statt `?Writer`/`?Reader` (bestätigt): die konkreten Klassen sind `Writer` bzw. `Reader` und `Closeable` — ein Feld vom Interface-Typ hätte kein `close()`, und `wait()` schließt stdin | O8 |
| S12b | **Die Pipes eines Kindes parken unter Windows wie Sockets**: überlappte Named Pipes über den Completion-Port des Pollers (seit M8b S11), wie Go und Rusts `read2`. **Gebaut M10 S12** (13 P11): je Ende ein Request in Flug, sein Abschluss über den Port weckt den Task; der Request besitzt seine Bytes — ein Abbruch lässt ihn laufen, ein Close währenddessen endet mit seinem Abschluss —; gelesen und geschrieben wird auf dem Thread des ersten Aufrufs (offener Punkt) | O8, O10 |

## Review 2026-10-09 — die offenen Punkte aus M8c

Entscheidungen des Maintainers („alle Empfehlungen“) zu den offenen Punkten aus M8c S1–S13. Die
Kennung ist der M8c-Slice, der den Punkt fand; „Betrifft“ und Uhr wie im Abschnitt davor; wo eine
ältere Zeile dieses Dokuments dem widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| S1 | **`?T` ist `Debug`, wo `T` es ist**: `extend<T :: [Debug]> ?T :: [Debug]` zeigt `null` oder den Wert — `assertEq('7'.toDigit(10), 7)` kompiliert dann. N2a gab `?T` schon `Equatable` und `Hashable`. Uhr: M8c S16 | B4 |
| S11 | **`T[N]` ist `Display` und `Debug` wie `T[]`** (Option b): `assertEq` auf `toBytesLE()` und ein f-String zeigen es. S4b gab `T[N]` `Equatable` und `Hashable`. Verworfen: so lassen — ein Inline-Array hat im Frame keinen View (03 §5.3), der Umweg über `toArray()` ist an jeder Stelle zu schreiben. Uhr: M8c S16 | B4, S4b |
| S12a | **Ein paralleler Test hat keine Subtests** (Option a): `subtest(name) { … }` hat kein Test-Objekt, sein Bericht hängt am laufenden Test — laufen mehrere zugleich, ist der nicht eindeutig; `subtest` lässt einen parallelen Test mit einer Meldung scheitern. Verworfen: ein Test-Objekt als Parameter paralleler Tests (Go's `t.Run`; die Form der Tests änderte sich) und Task-lokaler Zustand in `std.task` (neu) | B12 X2, X3 |
| S1 | **`isUpper`/`isLower` über die Kategorie** (bestätigt): `Lu`/`Ll` wie Go, passend zu `isAlpha` = L\* und `isDigit` = Nd; nur `isWhitespace` ist eine Eigenschaft. **`isAlphanumeric` ist L\* oder Nd** (bestätigt), nicht Rusts Alphabetic oder Numeric — `'½'` ist es nicht | B9 C1 |
| S5 | **Die Adapter** (bestätigt): `scan` gibt den Startwert zuerst; `peekable()` gibt `PeekableIter`; `average()` ist `?float`; `minBy`/`maxBy` über einen Schlüssel, je das erste von gleichen; `rev()` ist kein `DoubleEnded` und wirft nichts; `cycle()` nur über `Clone`-Iteratoren; `chunks` und `windows` geben `List`s, `windows` je eine Kopie | B6 I4 |
| S6 | **`map[k] = null` entfernt den Schlüssel** (bestätigt), wie Swifts Dictionary: `[k]` gibt `?V`, also nimmt das Setzen ein `?V` | B7 C4 |
| S8c | **Ein unpassender Spec panikt zur Laufzeit** (bestätigt): `fmt.format` liest die Vorlage erst dann, und `{x:.2f}` für ein `int` ist dort eine Panik; im f-String lehnt der Compiler denselben Fall ab (`LYR-SEM0164`) | B3, S7 |
| S11 | **Die Prüfsummen nehmen einen laufenden Wert** (bestätigt): `crc32(bytes, running = 0)`, `crc32c(…, running = 0)`, `adler32(…, running = 1)`, wie zlib, Python und Go — kein Hasher-Typ | B11 Q3 |
| S12a | **`assertEmpty` über `Iterable`** (bestätigt): leer ist, was sein Iterator nicht liefert; es wirft, was der Iterator wirft. **Der erste Unterschied über `Debug`** (bestätigt): ein Text in Anführungszeichen mit `\n` gibt seine erste abweichende Zeile, sonst ab 40 Zeichen das erste abweichende Zeichen mit Fenster und Marke | B12 X1 |
| S12b | **Benchmarks** (bestätigt): `Bench` ist Attribut und Maß zugleich und steht im Prelude, `blackBox` nicht; Aufwärmen, Runden wachsen bis 0,1 s, dann der Median aus fünf; Allokationen aus zwei thread-lokalen Zählern; `lyric bench` baut im Release-Profil; `--save`/`--compare` schreiben Tab-getrennte Zeilen | B12 X4 |

## Review 2026-10-12 — die offenen Punkte aus M9a

Entscheidungen des Maintainers („alle Empfehlungen“) zu den offenen Punkten aus M9a S1–S9 und
S12a, soweit sie diesen Bereich betreffen (D2–D5, D7, D8 in 09, D6 in 07). Wo eine ältere Zeile
dieses Dokuments dem widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| Z2 | **Die Elementarfunktionen sind freie Funktionen in `std.math`** (Maintainer, 2026-10-12; ersetzt Z2s „Methoden“): `sqrt`, `cbrt`, `exp`, `ln`, `log2`, `log10`, `pow(x, e)`, die Winkel- und Hyperbelfunktionen, `atan2(y, x)`, `hypot`, `floor`, `ceil`, `round`, `trunc`, generisch über `Float`; `abs` und `signum` über `Signed`. **Am Typ bleibt, was den Typ oder den Wert beschreibt**: `epsilon`, `infinity`, `nan`, `min`/`max`/`leastPositive`, `bitWidth`, `isNan`/`isInfinite`/`isFinite`, `toBits`/`fromBits`, `totalCompare`, `parse`, `exact`/`clamping`, `wrapping*`/`checked*`/`saturating*`, das Zählen und Rotieren der Bits; `clamp` bleibt Methode auf `Ordered`, ein Integer-`pow(n)` Methode (Arithmetik im Typ; ein freies `pow` gleicher Stelligkeit kollidierte, 08 §1.2). Begründung: eine Winkelfunktion beschreibt keinen Gleitkommawert, und jeder Entwickler sucht `sqrt(x)` in `std.math` (Go, Python, C); Rusts `f64::sin` war übernommen, ohne dass das Wording stimmte. libm's Externs ziehen nach `std.math` | Z1, Z2; Spec 12 „Numbers“, „std.math“ |
| D1 | **`assert`s Meldung ist eine Lambda** (Kotlins Form): `assert(c) { f"x = {x}" }` — `inline` allein macht nichts faul (08 F6: ein `string`-Argument wird vorher ausgewertet), und ein by-name-Parameter wäre ein zweiter Mechanismus. `assert(c, "…")` ist damit abgelehnt (zwei `assert` gleicher Stelligkeit verbietet 08 §1.2); die zwei Spec-Fälle, die es schreiben, werden umgeschrieben. **Gebaut: M9a S12b** (`assert` ist `inline fn` in `std.core`, das Native `assertFailed` panikt; die Meldung ist ein `fn() -> string` mit leerem Default) | X1, 09 A8 Sprosse 3; 08 F6 |

## Review 2026-10-13 — das Audit von `std.core` (M9a S11c)

Der Maintainer wollte `std.core` (6363 Zeilen vor dem Math-Slice, das größte Modul, von jedem Programm
geladen) sortiert, verdichtet und um Fremdes erleichtert sehen (2026-10-12). Befund und Entscheidungen:

| # | Entscheidung | Betrifft |
|---|---|---|
| A1 | **Die Adapter stehen in `std.iter`** (neu), das Prelude nennt das Modul (`import std.iter;` ohne Namen): nach 04 §4 Regel 5 stehen die Blöcke eines Moduls, aus dem das Prelude importiert, in jedem Modul — `xs.iter().map(f)` braucht keinen Import, `MapIter<I, U>` als geschriebener Typ einen (`import std.iter { MapIter }`). In `std.iter`: die 26 Adapter-Structs, ihre `Closeable`-Blöcke, die Blöcke auf `Iterator` (`map` … `cycle`, `sum`, `product`, `average`, `min`/`max`/`minBy`/`maxBy`, `join`, `toArray`, `collect`). In `std.core` bleiben das Protokoll (`Iterator`, `Iterable`, `DoubleEnded`, `Step`, `FromIterator`, `FromArrayLiteral`), die Ranges, die Iteratoren der eigenen Typen (`SliceIter`, `CharsIter`, `SplitIter` …) und `T[] :: [FromIterator]`. Rusts `core::iter` mit Prelude; verworfen: die Adapter-Typen ins Prelude nehmen (26 Namen, kein Vokabular) | B2, I3, I4 |
| A2 | **`std.core` ist nach Sachgebieten geordnet**, mit Inhaltsverzeichnis am Kopf (14 Abschnitte, Kopfzeile des Moduls): die Strings mit `StringView`, Bytes→Text und f-Strings beieinander; Iteration mit `collect` und Mitgliedschaft; Arrays mit Sortieren, Gleichheit und Anzeige; Optionals und Tupel; Bau; meta. Reine Umstellung, kein Verhalten | — |
| A3 | **Was bleibt, mit Grund.** Die Formatsprache (460 Zeilen): die Skalare konformieren `Format` in `std.core`, und `std.fmt` importiert `std.core` — ein Zyklus. Die Tupelblöcke (440: `Debug`/`Display`/`Equatable` … je Größe 2–8): keine Form schreibt sie einmal (eine `comptime for` über Tupelelemente ist eine M9b-Tür). Die Skalarblöcke (je Typ eigene Natives). `UnicodeCategory`/`categoryOf` (75; `char.category()` müsste mit — Tür `std.unicode`). `Bench`/`blackBox` (Marker, die der Compiler liest). Das Parsen der Zahlen (`Parse` ist Member der Typen) | Z2, S7, T16 |
| A4 | **Die Kosten** sind die des Baus, nicht des Programms: die Senkung nimmt nur Erreichtes (hello: 841 Zeilen C vor wie nach). Gemessen `build --emit c` von hello (7 Läufe): vorher 1554 ms, nachher 1555 ms; `std.core` 6363 → 6200 (Math) → 5275 Zeilen, `std.iter` 942 | 11 P11 |

## Review 2026-10-15 — die offenen Punkte aus M10

Der M10-Abschlussbericht (lyric#480): die Lesarten der Slices S1–S12, mit dem Maintainer entschieden („alle nach
Empfehlung"), dazu drei Freigaben. Die Nummern sind die der Sammelliste des Berichts.

| # | Entscheidung | Betrifft |
|---|---|---|
| M1 | **Das Format wird per Referenz übergeben** (`&e`, wie ein Hasher), **die Schicht liegt am Format** (`field`, `element`, `entry`, `next`, `nextKey`, `value`), nicht an Unter-Encodern: ein `SeqEncoder`-Struct müsste das Format halten, per Kopie bei einem Struct-Format [152] | E2 |
| M2 | **`Bytes { value }` ist die Byteform**, `uint8[]` eine Sequenz: ein generisches Extend kann nicht fragen, was `T` ist (11 §4 Regel 6) [151] | E6 |
| M3 | **`@Codec { default = true }` bleibt Tür**: der Rückfall braucht `f.type` in Constraint-Position (M9b-Tür); `default` liest wie `skip` ohne Wert [157] | E4 |
| M4 | **Ein `JsonValue`-Objekt ist eine `Map`**, Reihenfolge unbestimmt, `sortKeys` ordnet; eine geordnete Liste (schneller bei kleinen Objekten, Messpunkt 4) ist Tür [164] | E7 |
| M5 | **`v["key"]` und `v.at(i)`** statt zweier `Index`-Konformanzen (SEM0122) [167] | E7 |
| M6 | **`Query.show` schreibt `%20`** (RFC 3986), `parse` liest `+` als Leerzeichen; Go schreibt `+` [172] | B4 |
| M7 | **IPvFuture-Literale abgelehnt**; `resolve` mit relativer Basis gibt ein relatives Ergebnis (Go ebenso) [173, 174] | B4 |
| M8 | **`find` trägt die Gruppen**, kein `captures`; **`Regex :: [Pattern]` nicht gebaut** (`matchBefore` bräuchte ein Rückwärtsprogramm) — `re.split`, `re.isMatch` [175, 176] | B1, S8 |
| M9 | **`Response.withText`/`withJson`** (ein statisches und ein Instanz-Member teilen keinen Namen); der Server ohne Lese-/Schreibfristen und ohne Peer-Adresse im Handler, `shutdown` wartet nicht auf die Verbindungs-Tasks — Fristen und Peer-Adresse sind Türen [178, 179] | Q6 |
| M10 | **Ein leeres `NO_COLOR`/`FORCE_COLOR` zählt als nicht gesetzt** (`std.os` kann nicht unsetzen) [181] | Q7 |
| M11 | **`Zone.offset()` ist der Offset jetzt**; die Lückenregel schiebt vorwärts durch den Offset vor dem Wechsel (Java, Go); `TZ` als Regelstring heißt die Zone so [182] | Q1 |
| M12 | **Eine Kind-Pipe unter Windows wird auf dem Thread ihres ersten Aufrufs gelesen und geschrieben**; ein offener Write beim Close hält den Handle, bis das Kind liest [185] | S12b |
| M13 | **`std.codec` neben `std.encoding` bleibt**, kein Rename: je ein Satz im Modulkopf zeigt auf das andere [169] | B10, Q5 |
| M14 | **`ParseError` bekommt `detail` und `offset`** (freigegeben): eine URI-Ablehnung sagt, wo und warum; `Instant`, `IpAddr`, `Uri` füllen sie — Sweep nach M10 [171] | B3 |
| M15 | **`Duration`, `Date`, `Time`, `DateTime` werden `Codable` über ihren Text** (RFC 3339 / ISO 8601, freigegeben) — Sweep nach M10 [155] | E6, Q1 |
| M16 | **JSONTestSuite als Fixtures** unter `tests/std/fixtures/json/` (Download freigegeben, wie die UCD) — Sweep nach M10 [168] | E7 |
| M17 | **Tiefe in jedem Task** (Befund der Suite, entschieden): JSON 512 Ebenen ab der äußersten, in beiden Profilen (Debug-Task-Stack 2 MB, 01 K1); **TOML 128** ab der Wurzeltabelle — Kopf- und Schlüsselsegmente, Arrays, Inline-Tabellen zählen; gemessen hielt Release (256 KB) den TOML-Vergleich bis 256 Ebenen — Sweep nach M10, W5 | E7, E8 |

Türen geprüft (S13): lazy DFA zu (2,96× Go nach den Allokationsgewinnen), JSON5, CBOR, HTTP/2, Raw-Mode,
Lokalisierung zu. Neu notiert: streamender JSON-Decoder [165], Int128/Dezimal im Baum [166], Server-Fristen [179],
tabellengetriebener Inflater [180], Windows-Registry-Zonen [182].

## Nachtrag 2026-11-03 — wo eine Funktion steht

Anlass: M16 S4 (`clampInt` → ?) zeigte, dass `clamp` eine Methode an `Ordered` ist, `min`/`max` aber frei in
`std.math` stehen. Eine Inventur der std (1220 öffentliche Funktionen, 220 frei, 1000 Member) fand dieselbe
Uneinheitlichkeit an vielen Stellen; mit dem Maintainer entschieden („alles nach Empfehlung“, die Aufrufform als
Variante 2 mit Prelude). **Ersetzt** Z2s Satz „am Typ bleibt … `totalCompare`, `wrapping*`/`checked*`/`saturating*`,
das Zählen und Rotieren der Bits; `clamp` bleibt Methode auf `Ordered`, ein Integer-`pow(n)` Methode“.

| # | Entscheidung | Vergleich / Verworfen |
|---|---|---|
| P1 | **Die Regel**: am Typ steht, was den Typ oder den Wert **beschreibt** — Konstanten und Größen (`float.epsilon`, `int.max`, `int.bitWidth`), die Bestandteile eines Werts (`s.length()`, `s.bytes()`, `s.chars()`), seine Klassifikation (`x.isNan()`, `c.isDigit()`). Was mit einem Wert **rechnet, in ihm sucht oder ihn umformt**, steht im **Fachmodul**: Mathematik in `std.math`, Text in `std.string`, Sammlungen in `std.collections`, HTTP in `std.http` | Go (`strings.Split`, `math.Max`); verworfen: alles am Typ (Rust, Swift — der Typ wird zur Werkzeugkiste, Z2 hatte es halb so) |
| P2 | **Die Form: Empfänger-Funktionen im Fachmodul** — eine Operation auf einem Wert steht als `extend`-Block **im Fachmodul** (`extend StringView { pub fn split(…) }` in `std/string.lyr`), Quelle und Doku stehen dort; der Aufruf bleibt `s.split(",")`, Ketten bleiben. Was keinen Empfänger hat, steht frei (`sqrt(x)`, `min(a, b)`, `clamp(x, lo, hi)`) | C# Extension Methods, Kotlin Extension Functions; verworfen: freie Funktionen mit Import (`split(trim(s), ",")` liest innen nach außen; `import std.string;` hieße wie der Typ `string`), echtes UFCS (D, Nim — jede Funktion würde Methode, `5.println()`) |
| P3 | **Sichtbarkeit**: eine Erweiterung aus einem anderen Modul als dem ihres Typs ist nur sichtbar, wo ihr Modul importiert ist — **gilt schon** (gemessen 2026-11-03, `LYR-SEM0012` mit „which this module does not import“). **Neu**: ein `pub import` eines Moduls reicht dessen Erweiterungen weiter, wie es seine Namen weiterreicht; **das Prelude reicht `std.string` weiter** — `s.split(",")` braucht keinen Import | Kotlin (`kotlin.text` automatisch), C# (`using System.Linq`) |
| P4 | **Methoden bleiben**: die Anforderungen eines Interfaces (`compare`, `equals`, `hash`, `next`, `show`, `add` …); die Iterator-Adapter und -Terminale (`map`, `filter`, `sum`, `min` … — die Ketten aus 08 Y7); was den Zustand eines Containers ändert (`push`, `insert`, `remove`, auch `sort`, `reverse`, `fill`, `swap`, `copyInto` an Ort und Stelle); statische Konstruktoren (`List.new`, `string.fromUtf8`, `Duration.ofSeconds`, `char.fromDigit`) | — |
| P5 | **String am Typ**: `length`, `isEmpty`, `chars`, `charIndices`, `charCount`, **`bytes`** (heißt heute `toBytes`), die Konstruktoren. **Nach `std.string`**: `contains`, `startsWith`, `endsWith`, `find`, `rfind`, `count`, `split`, `splitN`, `splitOnce`, `findAll` (heute `matches`), `lines`, die sechs `trim…`, `isBlank`, `toUpper`, `toLower`, `stripPrefix`, `stripSuffix`, `replace`, `replaceN`, `padStart`, `padEnd`, `parse`, `join` (heute an `Slice`); von `char` `toUpper`, `toLower`, `toDigit` | — |
| P6 | **`find` heißt überall „Index“**: `s.find(p): ?int`, `find(slice, x)` (heute `slice.indexOf`), `iter.find(pred): ?int` (heute `position`); die Suche nach einem **Element** heißt `iter.firstWhere(pred)` (heute `iter.find`). **Alle Vorkommen**: `s.findAll(p)` — ein Iterator; die Auswahl ist das `Pattern` (Text, `char` oder `fn(char) -> bool`). **`count(p)` bleibt**: dieselbe Suche ohne Liste — `findAll(p).toArray().length()` legt alle Treffer an | Regex hat `findAll` schon |
| P7 | **Fehlende Funktionen, vor 5.0** (in `std.string`): `substring(start, end)` und `charAt(i)` **in Zeichen**, O(n) — `s[a..b]` bleibt der Byte-Schnitt in O(1); `findFrom(p, from)`; `firstOf(chars)`; `splitWhitespace`; `rsplitOnce`; `repeat(n)`; `isAscii`; `equalsIgnoreCase`, `compareIgnoreCase`; `charIndex(byte)`, `isCharBoundary(byte)`. **Türen**: `rsplit`, `rsplitN`, `splitAt`, `reverse`, `capitalize`, `padCenter`, `truncate` | Rust, Kotlin, Python; 4.6 zählte in Zeichen |
| P8 | **Mathematik frei in `std.math`**: `clamp(x, lo, hi)`; **ein** `pow` über ein Interface **`Pow { type Exponent; fn pow(e: Self.Exponent): Self }`** (Maintainer 2026-11-03, nachdem „über `Num`“ an den zwei Exponenten scheiterte — ganzzahlig `uint` durch Quadrieren, reell der Float selbst über libm; verworfen: `pow` + `powi`, `pow` nur ganzzahlig; der Exponent ein assoziierter Typ statt `Pow<E>`, damit `pow(2, 10)` das Literal an `uint` anpasst; je Zahltyp ein Block, da zwei Pauschalblöcke über `Integer` und `Float` `LYR-SEM0133` sind); `checked…`, `saturating…`, `wrapping…` (13) und `leadingZeros`, `trailingZeros`, `popCount`, `rotateLeft`, `rotateRight`. Am Typ bleiben die Konstanten, `exact`/`clamping` (Konstruktoren, P4), `isNan`/`isInfinite`/`isFinite`, `toBits`/`fromBits`, `totalCompare` (Interface, P4). Die Operatoren `+%` `-%` `*%` bleiben Syntax | — |
| P9 | **Slice → `std.collections`** (Maintainer): `binarySearch`, `partitionPoint`, `reversed`, `find` (heute `indexOf`) als Erweiterungen dort; an Ort und Stelle ändernde bleiben (P4). `chunks`, `windows`, `sorted`, `toList`, `toMap`, `toSet` bauen Sammlungen und bleiben in `std.collections` (beim Bauen, P-S5: `chunks`/`windows` sollten nach `std.iter`, das hinge dann von `std.collections` ab) | — |
| P10 | **Interna sind `internal`**: die rund 45 Hilfen, die nur der Compiler ruft (`fstring…`, `debugArray`, `equalArrays`, `cloneArray`, `hashOptionalInto`, `charAtByte`, `repeatText` …), stehen nicht mehr in `lyric doc` und der Vervollständigung | — |
| P11 | **Teilstring-Suche in O(n+m)** (Two-Way, wie `memmem` in glibc und Rusts `str::find`) statt `memchr`+`memcmp` (O(n·m) im schlechtesten Fall) — `find`, `count`, `split`, `findAll` laufen darüber | glibc, Rust |
| P12 | **Beim Bauen entschieden** (P-S6, 2026-11-04), nach P1 und P6 („ein Begriff, ein Name, ein Ort“): **die Kodier-Namensräume** — ein Modul, das **ein** Format ist, hat freie Funktionen (`json.encode`, `toml.decode`); ein Modul mit **mehreren** Formaten nennt jedes mit einem leeren Struct und statischen Funktionen (`Base64.encode`, `Hex.decode`, `Utf16`, `Gzip.compress`) — darum **`percentEncode`/`percentDecode` → `Percent.encode`/`Percent.decode`** in `std.uri`. **Bleiben**: `reasonOf(code)` (ein Nachschlagen in der Tabelle, im Fachmodul; was den Status beschreibt, `status.reason` und `isSuccess()`, steht an ihm); `int.toBytesLE`/`fromBytesLE` (schon P2: Empfänger-Funktionen in `std.encoding`); **`plusDays(n)`** — an `Date` hält der Parameter `int` angebrochene Tage fern, die ein `Date + Duration` erst zur Laufzeit ablehnen könnte; an `DateTime` ist ein Kalendertag in der Zone 23 bis 25 Stunden lang (dieselbe Ortszeit am nächsten Tag), also eine andere Rechnung als vergangene Zeit, die `Instant + Duration` ist; **`toString` neben `show`** — `show` ist `Display`, der Text für einen Leser; `toString` die Umwandlung in einen eigenen `string` derselben Bytes (`StringBuilder`, `StringView`, `CStr`, das an UTF-8 scheitern kann), bei `StringView` fallen beide zusammen | verworfen: `Date :: [Add<Duration>]` mit Panik bei angebrochenen Tagen; ein Kodiermodul je Format (`std.base64` …) |


## Review 2026-11-10 — die offenen Punkte aus M17 S5 und S6

Entscheidungen des Maintainers („alle nach Empfehlung“) zu dem, was die Lesung der Spec gegen
die Bereiche in M17 S5 und S6 fand. Die Kennung ist die der Liste im Plan (13, Nachtrag
2026-11-10); „Betrifft“ nennt die Zeile, die sich ändert; die Uhr steht in der Zeile. Wo eine
ältere Zeile dieses Dokuments widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| A5 | **Ein Map-Schlüssel, der kein Text und keine Ganzzahl ist, ist ein `EncodeError` zur Laufzeit** (E6 sagte Übersetzungsfehler) — die Spec folgt dem Gebauten: der Codec ist generisch über `Encoder`, und welche Schlüssel ein Format hält, weiß erst das Format (TOML keine, ein künftiges vielleicht). Ein Fehler zur Übersetzungszeit je Format ist eine Tür nach 5.0 | E6 |
| A6 | **Eine Nutzlast-Variante mit Namen schreibt ihre Felder benannt** (E3, wie entschieden, serdes Form): `{ "Circle": { "r": 1 } }`. Heute schreibt der Codec ein einzelnes Feld bar und mehrere positionell. Positionell bleibt nur, wo die Nutzlast keine Namen hat (ein Tupel). Das Datenformat ist ein Vertrag nach außen, also vor 5.0. Uhr: M17 S12c | E3 |
| A7 | **Der Transport von `std.http` ist `fn(host: string, port: int)`** (Q6 sagte `fn(SocketAddr) -> Stream`) — die Spec folgt dem Gebauten: TLS braucht den Hostnamen für SNI und die Prüfung des Zertifikats, eine Adresse hat ihn nicht mehr | Q6 |
| A8 | **`Hasher` steht in `std.core`** (K2 sagte `std.hash`) — die Spec folgt dem Gebauten: `Hashable` ist ein Interface des Prelude, und sein Member nennt den Typ | K2 |
| B3 | **`sizeOf<T>()` und `alignOf<T>()` werden öffentlich** (M1): `std.ffi` hat sie privat, und wer ein C-Layout von Hand prüft oder einen Puffer bemisst, braucht sie. In `std.meta`, als `comptime`-Konstanten. Uhr: M17 S12d. *Ihr Ergebnis ist seit 2026-12-23 `usize` (03 ZS5)* | M1 |
| B4 | **`target.endian` und `profile.name`** (M1) werden gebaut — eine Konstante des Ziels und der Name des Profils, neben dem, was `target` und `profile` schon sagen. Uhr: M17 S12d | M1 |
| B6 | **`warn` und `note` in `std.syntax`** (M2) werden gebaut: ein Makro, das nur ablehnen kann, zwingt den Nutzer zum Raten. `map` über einen Baum ist eine Tür nach 5.0 — ein Makro schreibt seinen Lauf selbst. Uhr: M17 S12d | M2 |
| B7 | **`comptime Regex.new(…)` prüft zur Übersetzungszeit** — Tür nach 5.0, wie die Spec es schon sagt (S8) | S8 |
| B8 | **`list[a..b]` gibt keinen `Slice<T>`** (C3): `list.asSlice()[a..b]` sagt, dass der View am Puffer der Liste hängt. Tür nach 5.0 | C3 |

## Nachtrag 2026-12-20 — Zahlenkonstanten in Interfaces: entschieden 2026-12-23

Die Runde „Konstanten und Wertparameter“ (03 KW1–KW11) hat entschieden, dass die Zahlenkonstanten
in Interfaces (`Integer.min`, `Float.epsilon`, `Digest.size`) `const` werden. Offen war, was das
einer fremden Konformanz tut und welche Übergangsregel es braucht; die Entscheidung vom 2026-12-23
steht unter „Wege“. Die Zählung steht auf `stdlib5/` des Stands 5.1.1.

**Welche `static let` in Interfaces es gibt.**

| Interface (Datei) | Mitglieder | Typ | Konformer in `std` |
|---|---|---|---|
| `Num` (`std/core.lyr`) | `zero`, `one` | `Self` | `int`, `int8/16/32`, `uint`, `uint8/16/32`, `float`, `float32` |
| `Integer` (`std/core.lyr`) | `min`, `max`, `bitWidth`, `isSigned` | `Self`, `Self`, `int`, `bool` | die acht Ganzzahlblöcke |
| `Float` (`std/core.lyr`) | `epsilon`, `infinity`, `nan`, `min`, `max`, `leastPositive` | `Self` | `float`, `float32` |
| `Digest` (`std/crypto.lyr`) | `size`, `blockSize` | `int` | `Sha256`, `Sha512`, `Sha1`, `Md5` |

Das sind 14 Anforderungen in 4 Interfaces und 72 `static let` in den Konformern (64 in `std.core`,
8 in `std.crypto`). Die Werte sind Literale bis auf `Float.infinity` und `nan`, die über
`float.fromBits(…)` entstehen; der Interpreter rechnet das (`comptime float.fromBits(0x7FF0…)`,
gemessen), 09 KW19 lässt es zu. Kein `static let` in einem Interface hält eine Referenz. Außerhalb
von Interfaces bleibt `static let` für `Zone.utc` (`std/time.lyr`: ein `Zone`-Wert, in dem ein Feld `null` ist; es wird beim Start
gesetzt) — das ist die Art Wert, für die 03 KW4 `static let` behält.

**Was bricht und was nicht.**

- **Lesen bricht nicht.** `T.min`, `T.zero`, `D.size` und `D.blockSize` schreiben sich als `const`
  gleich. Die Leser in `std` (`core` 3118–3172, `iter` 1035/1051, `math` 79–110, `Hmac` in `crypto`
  631–657) bleiben, wie sie sind.
- **Eine fremde Konformanz bricht**, sobald sie `static let` schreibt, wo das Interface `const`
  verlangt. Gemessen mit 5.1.1 (kein `const` dort): ein Typ außerhalb von `std` mit
  `struct Sum8 :: Digest { …; static let size: int = 1; static let blockSize: int = 64; … }` und
  `fn width<D :: Digest>(): int { return D.size; }` übersetzt und läuft heute (Ausgabe `1`). Die
  nächstliegende vorhandene Meldung für „das Interface verlangt eine andere Art Mitglied“ ist
  `LYR-SEM0020` („does not implement abstract method“), gemessen mit `interface Sized { static fn
  size(): int; }` und `struct S :: Sized { static let size: int = 1; }`; wie die Meldung für
  `const` gegen `static let` lautet, ist offen. In diesem Repository gibt es keine solche
  Konformanz außerhalb von `std` (`tests/std` nutzt `Digest`, `Num`, `Integer`, `Float` nur als
  Schranke); wie viele es draußen gibt, ist unbekannt.
- **Ein Konformer, dessen Initialisierer der Interpreter nicht rechnet** (er liest Zustand, ruft
  etwas mit I/O), wird ein Fehler an der `const`-Zeile statt eines Wertes beim Start (09 KW19).
- **`Digest.finish(): uint8[]`** (S4b) nennt weiter keine Länge, wenn nur `const size: int;` im
  Interface steht: `uint8[Self.size]` ist keine der Formen aus 03 KW6 (Literal, `const`-Name,
  Wertparameter, Rechnen daraus). Ob ein Interface-Mitglied wie `D.size` als Länge steht, ist eine
  eigene Frage an KW6.

**Einordnung nach CONTRIBUTING.** Ein Bruch einer fremden Konformanz ist ein **Major** (mindestens
drei Revisionen, jede mit Evaluation), auch wenn `const` selbst Surface ohne Bruch ist.

**Wege** (Stand vor der Entscheidung; sie steht unter der Tabelle):

| Weg | Wirkung | Preis |
|---|---|---|
| A. Streng in 5.3: ein `const`-Mitglied erfüllt nur ein `const` | Eine Regel (03 KW2); die Meldung hat einen Quickfix `static let` → `const` | Ein Bruch für jede fremde Konformanz; Major-Klasse |
| B. Übergang: ein `static let` mit einem Initialisierer, den der Interpreter rechnet, erfüllt das `const`-Mitglied mit einer Warnung, bis zur nächsten Major | Kein Bruch in 5.3 | Der Compiler muss einen `static let` zur Übersetzungszeit lesen — gegen 03 KW2 („hängt an der Deklaration, nicht am Initialisierer“) — und zwei Regeln bleiben nebeneinander |
| C. Nur wo die Länge gebraucht wird: `Digest.size`/`blockSize` und `Integer.bitWidth` werden `const`, `min`/`max`/`epsilon`/`zero`/`one` bleiben `static let` | Kleinster Bruch (ein Interface für die Hälfte der Fälle) | Zwei Arten Konstante im selben Typ; `T[int8.max]` bleibt unschreibbar |
| D. Die Interfaces bleiben bei `static let`; `const` gibt es in Typen und auf Modulebene, nicht in Interface-Anforderungen | Kein Bruch | Wertparameter ohne Interface-Anbindung: `uint8[D.size]` bleibt unmöglich; K5 der Runde (`const size: int;` im Interface) fällt |

**Entschieden (2026-12-23).** Die Zahlenkonstanten in den Interfaces der Standardbibliothek (`Num`,
`Integer`, `Float`, `Digest`) werden **`const`**. In einer **fremden Konformanz zählt ein `static
let` weiter** als Erfüllung, mit einer **Warnung** an der Stelle (Gruppe `deprecated`, wie `deprecated-edition`; Quickfix `static let` → `const`; „Hinweis“ ist keine Stufe der Diagnosen);
**ab der Edition `"5.4"` ist es ein Fehler** (07 V9; die Edition selbst kommt mit dem Neuaufriss ins
Design und steht hier nur als Verweis). Das ist der Weg B, mit der Edition statt der nächsten Major
als Ende. In 5.3 bricht damit keine fremde Konformanz; die Klasse Major trifft erst den Fehler, und
der kommt mit einer Edition, in der Pakete beider Editionen sich mischen.

## Nachtrag 2026-12-20 (2) — `std.simd` (Lyric 5.3)

Aus der Runde „SIMD“ (Maintainer, 2026-12-20; Zielversion 5.3; Maßstab C++26 `std::simd` und
Highway). Kennungen **SM1–SM19**, V*n* der Runde = SM*n*; die Typregeln stehen in 03 (SM3–SM5,
SM7), Übersetzung und Laufzeit in 01 (SM10, SM13, SM14, SM16, SM17), die Attribute in 09 (SM11, SM12),
die Profilfelder in 11 (SM16). Gebaut wird x86-64; jedes andere Ziel rechnet über den skalaren
Rückfall richtig, nur nicht schneller. Die Wertparameter und `const` sind die der Runde „Konstanten
und Wertparameter“ (03 KW1–KW11, 08 KW16–KW17).

| # | Regel | Begründung | Vorbild |
|---|---|---|---|
| SM1 | **`Vec<T, const N: int>`** in `std.simd`, ein eigener Typ mit dem Layout und der Ausrichtung von `T[N]`. `T` ist `int8`–`int64`, `uint8`–`uint64`, `float32` oder `float64`; kein `bool`, kein `char`, keine Zeiger. `N` ist eine Zweierpotenz von 1 bis 64 (`comptime assert`, 08 KW17) | Passt auf Register; später ohne Bruch auf jedes `N` erweiterbar, umgekehrt nicht | C++26 (dort 1–64 beliebig) |
| SM2 | **`Mask<T, N>`**, an den Elementtyp gebunden. Die Ablage ist nicht Teil der Zusage. Umwandeln zwischen Masken gleicher Länge ist eine Methode | AVX2 will die Maske als Vektor in Elementbreite, AVX-512 als Bitfeld | C++26, Rust |
| SM6 | **Die Sicht `lanes`** über `T[]` und `Slice` (der Name des Typs der Sicht ist offen): jede Operation liefert sofort ein **neues Array**; dazu die Formen `+= -= *= /=` in-place. Ungleiche Längen brechen zur Laufzeit ab. Die Prüfung aus 03 SM5 gilt je Operation; das Zielarray kann bei einem Überlauf schon beschrieben sein. Der Ausdruck `xs.lanes * 2.0 + zs.lanes` legt also ein Zwischenarray an | Einfach; wer es vermeiden will, schreibt die Schleife über `Vec` | NumPy |
| SM8 | **Laden und Speichern sind immer unausgerichtet**; strengere Ausrichtung über `@Align` (09, offen *— seit 2026-12-24 entfällt `@Align` am Ladevorgang, 09 SC3 **(E)**; Ausrichtung gibt es dann nur am Struct, 11 ZS29*). `load`, `store`, `gather`, `scatter` prüfen die Grenzen; die Formen mit `Unchecked` stehen in `unsafe` (11 X4). `loadPartial` liefert Vektor und Maske für den Rest am Ende | Folgt aus SM1 (kostenlose Umdeutung, 03 SM7); Linie wie das geplante `std.raw`. Der erste Slice misst, ob die unausgerichtete Form etwas kostet | — |
| SM9 | **Maskenvergleiche sind Methoden** (`eq ne lt le gt ge`); `==` bleibt `bool` | `==` kommt aus `Equatable` und liefert `bool` (04 D6). Uhr: nach dem ersten SIMD-Slice wird an echtem Code geprüft, ob Vergleichsoperatoren lohnen | — |
| SM15 | **Native Breite über eine Funktion und einen gewöhnlichen Wertparameter**: `simd.nativeLanes<T>()` ist eine Funktion, die je Fassung (09 SM11) den Wert ihres Befehlssatzes gibt, außerhalb einer Fassung den der Basis. Aufgerufen wird sie in einer `const` der Funktion (`const lanes = simd.nativeLanes<float32>();`), die als Wertargument dient (03, Entscheidung 2026-12-23). Kein zweiter Vektortyp, keine generische `const`. *Entschieden 2026-12-23 (O15): den Wert beantwortet der Compiler selbst, je Fassung, denn der Interpreter kennt den Befehlssatz nicht; eine Fassung zählt für `const` wie eine Instanz (09 KW21)* | Kein Mechanismus neben Wertparametern und Fassungen; `const` mit Typparameter sieht 03 KW1 nicht vor | nicht Highways Tags |
| SM18 | **Roher Zugriff in `std.simd.x86`**, erzeugt aus einer eingecheckten Befehlsliste, mit den Namen von Intel (`mm256_sad_epu8`); der Namens-Lint (N1) überspringt das Modul. Dieselben `Vec` und `Mask` wie die portable API. Nicht `unsafe`, solange kein Zeiger im Spiel ist; der Aufruf verlangt den Befehlssatz (09 SM12). Umfang: bis AVX2 vollständig, AVX-512 mit dem AVX-512-Slice. Später `std.simd.arm` | Handbuch, Anleitungen und C-Code passen ohne Nachschlagen | Rust `core::arch` |
| SM19 | **Namen der portablen API**: Maske `any all none count first`, verknüpft mit `& \| ^ !`; Auswahl `mask.select(a, b)`; Anlegen `splat from load iota`; Reduktionen `sum product min max`, bei Ganzzahlen `and or xor` (Reihenfolge der Gleitkomma-Reduktionen: 01 SM10); Umordnen `shuffle reverse rotate interleave split concat`; Umwandeln `cast<U>()` (Werte) und `bitCast<U>()` (Bits) | Der erste Slice soll nicht raten | — |

**Nachtrag zu SM19 (2026-12-29, aus dem Bau von S1).** Die Reduktionen für das kleinste und größte
Element heißen **`smallest` und `largest`**, nicht `min` und `max`: diese Namen haben die
elementweisen Formen `a.min(b)`/`a.max(b)`, und zwei Methoden eines Namens mit verschiedener Antwort
lesen sich an der Aufrufstelle gleich. Masken werden mit **`~`** verneint, nicht mit `!`: `!` bleibt
`bool` vorbehalten, und die Maske hat `& | ^ ~` wie ein Ganzzahlvektor. `iota reverse rotate shuffle
split concat cast bitCast` sind noch nicht gebaut.

**Verworfen.**

| Weg | Warum nicht |
|---|---|
| Jede Länge von 1 bis 64 | aufgefüllte Register; Reduktionen und Vergleiche müssten maskieren |
| `Mask<N>` ohne Elementtyp | Umwandeln vor jedem Gebrauch auf AVX2 |
| `Vec` auf Registerbreite ausgerichtet | bräche die kostenlose Umdeutung (03 SM7) |
| Ein eigener Vektortyp ohne Länge für die native Breite | ein Mechanismus neben Wertparametern (SM15) |
| `nativeLanes<T>` als `const` mit Typparameter | 03 KW1 kennt `const` nur ohne Parameter; das `>>` am Ende stößt sich mit dem Schließen der Typargumente (03 KW6) |
| Eigene Namen für Plattformbefehle | Handbuch und C-Code passten nicht mehr (SM18) |

**Türen, mit Uhr.**

| Tür | Uhr |
|---|---|
| NEON (`std.simd.arm`) | nach 5.3, ohne Änderung der API |
| SVE und RVV: die Breite steht erst zur Laufzeit fest. Festgehalten ist nur der Weg — derselbe Kern mit einer garantierten festen Breite, größere über die Laufzeitauswahl | entschieden, wenn ARM an der Reihe ist |
| Vergleichsoperatoren statt Methoden (SM9) | nach dem ersten SIMD-Slice |
| Ausdrücke auf der Sicht, die erst bei der Zuweisung rechnen (SM6) | keine |

**Bau** (Plan 5.3): S1 portabel (SM1–SM10, SM17, SM19) · S2 Sicht und Umdeutung (SM6, SM7) · S3 x86-64
bis AVX2 · S4 Laufzeitauswahl (SM11–SM14) · S5 AVX-512 · S6 roher Zugriff (SM18) · S7 native Breite
(SM15). Gestrichen wird notfalls von hinten.

**Befund (1): `min` und `max` bei NaN, heute** (gemessen mit `lyric` 5.1.1). Die skalaren sind freie
Funktionen in `std.math` (`stdlib5/std/math.lyr`, Zeilen 57–66) und nicht an `Float` oder `Ordered`
gebunden:

```
pub fn min<T :: [Ordered]>(a: T, b: T): T { return if (b < a) b else a; }
pub fn max<T :: [Ordered]>(a: T, b: T): T { return if (b > a) b else a; }
```

Ihre Doku sagt: „Returns `a` when the two are equal, and when they are unordered (a NaN).“ Die Folge
ist **asymmetrisch**, mit `nan = float.nan`: `min(nan, 1.0)` ist `nan`, `min(1.0, nan)` ist `1.0`;
ebenso `max`. Bei gleichen Werten gewinnt `a`, auch bei den Nullen mit Vorzeichen: `min(-0.0, 0.0)`
ist `-0.0`, `min(0.0, -0.0)` ist `0.0`. Das ist weder C's `fmin` (die Zahl gewinnt gegen NaN) noch
IEEE `minimum` (NaN gewinnt immer). SM10 sagt, `Vec.min`/`Vec.max` verhielten sich bei NaN „wie die
skalaren“; das heißt: das Ergebnis hängt von der Reihenfolge der Operanden ab, und die Reduktion
`min` über ein Array von `float` liefert je nach Lage des NaN eine Zahl oder NaN. Die
x86-Befehle `minps`/`maxps` geben bei NaN den zweiten Operanden zurück (`minps(x, y)` ist `x < y ? x : y`),
`min(a, b)` ist hier `b < a ? b : a`, also `minps(b, a)`: die Übereinstimmung geht mit vertauschten
Operanden, auch bei den Nullen. Das ist hergeleitet, nicht gemessen; es gehört in den Bitgleichheits-Test
von SM17. **Entschieden (2026-12-23): `min` und `max` geben NaN, sobald ein Argument NaN ist, unabhängig von
der Reihenfolge** — skalar, als `min()`/`max()` an Iteratoren und auf `Vec` (die Methoden und die
Reduktionen, 01 SM10). Rechenfehler bleiben sichtbar (Go). Die Regel „wie die skalaren“ in 01 SM10
bleibt damit gültig; es ändert sich die skalare: `min(1.0, nan)` ist künftig `nan`, wie schon
`min(nan, 1.0)`. Die Doku der skalaren („when they are unordered“) wird angepasst; die Testfälle
aus diesem Befund prüfen die neue Regel (Befund 3). **Nullen mit Vorzeichen (2026-12-23, O16):** `min(-0.0, 0.0)` ist `-0.0`, `max(-0.0, 0.0)` ist `0.0`, in jeder Reihenfolge (IEEE 754-2019 `minimum`/`maximum`, Go). Auch mit `fastMath` im Profil gelten diese Regel und die NaN-Regel (GK4, 2026-12-24; `fastMath` ist nur noch die Vorgabe `@Float { .reassociate, .fuse, .reciprocal }` für den eigenen Code, 01). Andere `Ordered`-Typen bleiben wie heute. Das ist eine Verhaltensänderung und steht im Changelog.

**Befund (2): wie `sqrt`, `abs`, `fma`, `floor`, `ceil`, `round`, `trunc` heute gesenkt werden.**

| Funktion | Heute in `stdlib5/std/math.lyr` | Im erzeugten C | Zur Übersetzungszeit |
|---|---|---|---|
| `sqrt`, `floor`, `ceil`, `round`, `trunc` | `asTypeOf(libmSqrt(asTypeOf(x, 0.0)), x)` über `extern "C" fn libmSqrt(x: float): float = "sqrt";` (Zeilen 116–139, 256–260); ein `float32` rechnet in `float` und rundet einmal | `CEmitter.AppendForeignImports` (`src/Lyric5.Compiler/CEmitter.cs:978–990`) schreibt `extern double lyr_c_sqrt(double) __asm__(LYR_C_SYMBOL("sqrt"));` und ruft `lyr_c_sqrt(…)`: ein Aufruf eines Symbols mit Namensetikett, kein `sqrt` aus `math.h` und kein `__builtin_sqrt` | `Natives.cs:363–388`: `Math.Floor`, `Math.Ceiling`, `Math.Truncate`, `Math.Sqrt`, ein eigenes `C:round` |
| `abs` | Lyric: `if (x < T.zero) { return -x; } return if (x == T.zero) T.zero else x;` für jedes `Signed` (Zeile 229); `abs(-0.0)` ist `0.0`, `abs(nan)` ist `nan` | gewöhnlicher Vergleich und Negation, kein `fabs` | — |
| `fma` | **gibt es nicht** in `std` (kein Treffer in `stdlib5/`; **`std.math.fma` kommt in 5.3**, Entscheidung 2026-12-23; sie rundet immer nur einmal, auch ohne Hardware-Befehl (dann langsam, die Doku nennt es), mit einer eigenen Fassung für `float32`, O17); `-ffp-contract=off` ist Vorgabe (`CBuild.cs:96`); *heute* gilt `-ffp-contract=fast` mit `fastMath` im Profil für alle Einheiten (`BuildProfile.cs:96`), **entschieden am 2026-12-24 (GK4) und kommt mit 5.3 (noch nicht gebaut): jede Datei wird genau übersetzt, und die Erlaubnis `.fuse` hängt an den einzelnen Rechnungen (01); bis dahin gilt der Stand davor** | — | — |
| `min`, `max` | siehe Befund (1) | `if` auf zwei Vergleichen | — |

Vorversuch (nur Verhältnisse, siehe oben): in dieser Form erreicht `-fno-math-errno` den Gewinn
nicht; `sqrt` über `lyr_c_sqrt` blieb bei rund 36 ms je 16.384 × 1000 Elemente, der Aufruf von
`math.h`-`sqrt` fiel mit dem Flag auf rund 18 ms, `__builtin_sqrt` ebenso. Ob das auf Linux, macOS
und AArch64 gleich ist, wurde nicht gemessen. SM17 (01) senkt die neun Funktionen als eingebaute
Operationen; sein Bitgleichheits-Test hat damit zwei Seiten: die heutige Senkung und `-O2`, und die
Fälle aus Befund (1).

**Befund (3): die fünf offenen Messungen und der Slice, der sie liefert.** Die Runde nennt die Fragen;
die Zuordnung zu den Slices der Bau-Liste ist die dieses Textes und kein Beschluss.

| # | Frage | Slice | Wie |
|---|---|---|---|
| 1 | Kostet die unausgerichtete Form auf den Zielen etwas (SM8)? | S1 (die Zielmessung für x86-64 bei S3) | Schleife über `load`/`store` an ausgerichteten und versetzten Adressen, 3 Ziele, mit Kontrolllauf |
| 2 | Bringt `x86-64-v2` an den eigenen Benchmarks etwas (SM16)? | S3, vor dem Wechsel der Vorgabe | `bench/` mit `targetCpu` gegen Basis; das Ergebnis entscheidet, ob die Vorgabe wechselt. **Vorversuch:** `popcount` rund 1,6-fach, Zeichen zählen rund 1,6-fach, `sqrt` nichts |
| 3 | Wie verhalten sich die skalaren `min`/`max` bei NaN (SM10)? | beantwortet (Befund 1) und entschieden (2026-12-23); offen bleibt der Test | Testfälle aus Befund 1 nach der neuen Regel in S1 |
| 4 | Bleiben die neun Funktionen aus SM17 bitgleich zur heutigen Senkung? | S1 | Ein Test je Funktion: Eingaben aus Randfällen (NaN, ±0, ±∞, Subnormale, Halbwerte bei `round`) gegen die heutige Senkung, skalar und je Lane; für `fma` ohne heutige Senkung gegen die exakte Rechnung |
| 5 | Die Zahlen aus den Vorversuchen (3,4-fach; 4–11 %) stammen aus einem Bericht und sind nicht unabhängig nachgestellt | S1 für die Prüfkosten (SM5); S4 für den ABI-Bruch (SM14) | eigener Lauf auf Linux, macOS und Windows, mit den drei Fassungen aus dem Bericht und je einem Kontrolllauf |

**Weitere Lücken im Text der Runde** (Befund, nicht entschieden): `@Align` (SM8) ist in keinem Bereich des Designs definiert (*seit 2026-12-24 entfällt es, 09 SC3 **(E)***; `@Float { .reassociate }` aus 01 SM10 hat seit 2026-12-24 seinen Vertrag, 01 und 09 A11); `std.raw`, auf das SM8 sich
beruft, ist seit dem Nachtrag 2026-12-23 (Eigener Speicher, 5.4) entschieden — die Arenen und rohen Behälter stehen dort; 08 Y1 führt `unsafe` unter „Bewusst nicht“, obwohl 11 X4
es als kontextuelles Wort eingeführt hat.


## Nachtrag 2026-12-23 — Behälter, Text und Geräte (Neuaufriss, Lyric 5.4–5.5)

Aus dem Neuaufriss von Speicher, Zeigern, C-Grenze und Bare Metal (Maintainer, 2026-12-23;
Kennungen ZS, siehe 03). Die Zeiger, Sichten und Orte stehen in 03, die C-Grenze in 11. Hier steht,
was die Bibliothek tut: **eigener Speicher** in `std.raw` (der Name, den SM8 schon nennt; **die Module `std.raw` und `std.device` hat der Maintainer am 2026-12-24 bestätigt, OP4**; `std.raw` wandert
mit dem Neuaufriss von 5.3 nach 5.4), **Text**, und die **Geräte** in `std.device` und
`std.collections`. Die Namen der Bibliothek (ZS46): `usize`, `isize`; `Register<T>`,
`ReadOnlyRegister<T>`, `WriteOnlyRegister<T>`; `InterruptMutex<T>`; `FixedList<T, N>`,
`FixedMap<K, V, N>`; `finish()`; `StringView.fromUtf8`; `view.toCStr(buffer)`; `@NoGc`, `@Interrupt`,
`@Panic`. Register und `InterruptMutex` stehen in `std.device`, die festen Behälter in
`std.collections`.

### Eigener Speicher

| # | Regel | Begründung | Verworfen | Ab |
|---|---|---|---|---|
| ZS19 | **Leihsperre.** Ein Behälter zählt offene Leihen; Wachsen, Leeren oder Freigeben mit offener Leihe ist eine Panik an der Stelle, die es verursacht — bei eigenem Speicher auch im Release-Bau und nicht abschaltbar. Dazu ein Übersetzungsfehler, wenn Leihe und Änderung in derselben Funktion am selben Namen stehen; einzelne Zugriffe (`list[0].a = 7`) brauchen keine Sperre. Die Schleifenprüfung (`LYR-RT0016`) geht darin auf. Grenze: eine gespeicherte verwaltete Sicht hat kein Ende; dort bleibt es bei `List` wie bisher (ein verlorener Schreibvorgang, kein Speicherfehler). Gilt für jede Edition | Geliehenes ist als sicher festgelegt (03 ZS1); der Fehler steht dort, wo er entsteht | Nur Iteratoren prüfen (bisher); eine Prüfung bei jedem Zugriff über eine Version (C#); statische Exklusivität (Rust) — geht bei `List` nicht, weil sie eine Klasse mit beliebig vielen Namen ist | 5.4 |
| ZS20 | **Besitz.** Der Besitzer von eigenem Speicher ist eine Klasse mit `Closeable` und `using let`, wie eine Datei; die Arena ist ein Typ davon. Zugriff nach dem Schließen ist immer eine Panik, geprüft beim Ausleihen, nicht je Element. Der Compiler warnt auch, wenn ein `using`-Wert zurückgegeben wird und wenn ein Objekt mit Besitzer im Feld selbst nie geschlossen wird; Vergessenes gibt das Netz des GC (01 L1, Rückruf nach dem Tod) frei und meldet es im Debug-Bau *(Stand 2026-12-24, OP10: einen Rückruf nach dem Tod gibt es für Lyric-Code nicht, 01 GC4; der GC schließt vergessene Dateien und Verbindungen nicht, er warnt nur im Debug-Bau, GC5; **eigenen Speicher gibt die Laufzeit selbst frei, ohne Lyric-Code** — das gilt für den Speicher dieser Zeile, nicht für Dateien)* | Der Mechanismus ist gebaut; mit der Leihsperre kann eine Freigabe keine Leihe ins Leere zeigen lassen | Nur der GC gibt frei; Region oder Arena als einzige Form; nicht kopierbare Structs mit automatischer Freigabe (Rust, Swift `~Copyable`) — Tür | 5.4 |
| ZS21 | **Woher der Speicher kommt.** Ohne Angabe schöpft ein Behälter mit eigenem Speicher aus der C-Halde; auf Bare Metal gibt es keine Vorgabe, die fehlende Angabe ist dort ein Übersetzungsfehler. Kein stiller Kontext. **Beide Bauweisen werden gebaut und verglichen** (Typparameter mit `AnyAllocator`; Allokator als Wert) nach Tempo, Programmgröße, Signaturen beim Weiterreichen, Fehlermeldungen und Bare Metal; die unterlegene geht vor dem Release wieder heraus. Ein Behälter aus einer Arena zählt für sie als offene Leihe (ZS19), die Arena lässt sich also nicht vor ihm schließen | Der einfache Fall bleibt kurz, der besondere ist sichtbar | Den Allokator immer angeben (Zig); ein stiller Kontext je Aufruf (Odin, Jai) | 5.4 |
| ZS22 (Behälter) | **Eigener Speicher nimmt nur `Plain`**: ein Behälter mit eigenem Speicher verlangt `T :: [Plain]` (03 ZS22, ZS58); Verweise auf Objekte gehen nur über `GcHandle` | Der Fehler steht am Typ, nicht im fremden Code | Alles erlaubt, der GC durchsucht eigenen Speicher | 5.4 |
| ZS38 (Behälter) | **Feste Behälter:** `FixedList<T, N>` (`push` paniert bei voll, `tryPush` meldet es) und `FixedMap<K, V, N>` in `std.collections`, mit der Kapazität im Typ (`N` ist ein Wertparameter, 03 KW5); sie gibt es auch am PC. Dazu Arenen über festen Bereichen | Auf einem Chip gibt es keinen GC-Heap (01 ZS38) | Ein kleiner GC zum Einschalten — Tür | 5.5 |

### Text

| # | Regel | Begründung | Verworfen | Ab |
|---|---|---|---|---|
| ZS24 | **Zwei Textarten.** `string` hebt auf, `StringView` schaut hin (lesende Byte-Sicht mit UTF-8-Zusage, 03 ZS13), wie `T[]` und `Slice<T>`. `string` geht still in `StringView` über, zurück nur ausgeschrieben (`.toString()`). Wer Text nur liest, nimmt `StringView`: der Lint aus 02 ZS23 gilt auch für Text, die `string`-Parameter der Standardbibliothek werden durchgesehen. Eine Sicht aufheben braucht `keep` (03 ZS16) | Jede Kopie ist sichtbar; Nullbyte und eigener Speicher bleiben möglich. Eine Kopie kostet rund 15 ns (Messung der Runde, 5.1.1, Release, Text von 10–13 Byte) | Ein Typ, das Teilstück ist ein `string` (Go); die Sicht geht still und mit Kopie nach `string` | 5.4 |
| ZS52 | **Nachschlagen mit einer Sicht.** `Map`, `Set` und `contains` schlagen `string`-Schlüssel mit einer `StringView` nach, ohne Kopie; das Einfügen eines neuen Schlüssels kopiert sichtbar. Geschrieben in der Standardbibliothek; eine allgemeine Form für andere Schlüsseltypen ist eine Tür | Keine Zusage über gleiche Hashwerte von fremden Autoren nötig (Sicht und `string` hashen in `std.core` gleich) | Eine allgemeine Form für jeden Schlüsseltyp gleich | 5.4 |
| ZS25 | **Text nach C.** Ein ganzer `string` geht still und ohne Kopie an `const char *`; eine `StringView` nie still. Für Teilstücke zwei sichtbare Kopien: `.toString()` (GC) oder `view.toCStr(buffer)` in einen eigenen Puffer (Frame, Arena), auch ohne GC; ein zu kleiner Puffer ist eine Panik. Keine weitere Sicht mit Nullbyte-Zusage. Wer Nullbytes übergeben will, nimmt Zeiger und Länge | Jede Kopie ist sichtbar, ihr Ort wählbar | Nur `string` (sonst `.toString()` von Hand); eine stille Kopie am Aufruf; eine weitere Sicht mit Nullbyte-Zusage (C++ `cstring_view`, Zig `[:0]`) | 5.4 |
| ZS51 | **Ein Nullbyte mitten im Text** ist beim Literal ein Übersetzungsfehler, sonst eine Panik am C-Aufruf; `std.fs` meldet einen gewöhnlichen Fehler | C schneidet sonst still ab | — | 5.4 |
| ZS26 | **Text aus C.** `CStr` ist ein roher Zeiger wie die anderen (03 ZS7, ZS8, 11 ZS11): Lesen nur in `unsafe`, als Kopie (`string`) oder als geliehene Sicht (`StringView`) ohne Kopie. Standardbibliothek und Pakete geben fertigen Text heraus, `unsafe` bleibt in der Hülle; „Text bis zum Nullbyte“ aus einem Puffer mit bekannter Länge gibt es ohne `unsafe` und ohne Kopie; bei ungültigem UTF-8 gibt es drei Lesarten (Fehler, ersetzen, Bytes); Text, den man selbst freigeben muss, gehört in einen Besitzer (ZS20). Die Angabe der Lebensdauer an der C-Deklaration (Swift `__lifetimebound`) ist eine Tür | Eine Regel für alle rohen Zeiger; gemessen (Runde, 5.1.1): ein `CStr` aus `strdup` nach `free` ließ sich ohne `unsafe` lesen und gab 0 statt der Länge | `CStr` ohne `unsafe` lesbar, nur als Kopie (bisher); die Deklaration nennt, woran das Ergebnis hängt; die Rückgabe wird still zum `string` (C# `LibraryImport`) | 5.4 (Edition) |
| ZS27 | **Von Bytes zu Text.** (1) `StringView.fromUtf8(bytes)` prüft und gibt eine geliehene Sicht auf die Bytes, ohne Kopie, auch in eigenem Speicher; ändern sich die Bytes danach, dürfen falsche Zeichen herauskommen, nie ein Zugriff außerhalb. (2) `StringBuilder` und die Dateileser schreiben gleich in den Speicher des späteren `string` und geben ihn mit `finish()` her (der Builder ist danach leer); `toString()` bleibt eine Kopie. Ein beliebiges `uint8[]` wird nicht umgewidmet. `readText` legt nach der Dateigröße genau an; der Bau misst gegen `cat` (heute 4- bis 6-mal so lang bei vier Kopien, Messung der Runde, 128 MiB) | Gewinn ohne Besitzverfolgung und ohne `unsafe` | Immer kopieren (bisher); jedes `uint8[]` zum `string` umwidmen (Rust `String::from_utf8`) — braucht Besitzverfolgung | 5.4 |

### Geräte

| # | Regel | Begründung | Verworfen | Ab |
|---|---|---|---|---|
| ZS34 | **Register als Typen.** `Register<T>`, `ReadOnlyRegister<T>` und `WriteOnlyRegister<T>` in `std.device` stehen als Felder des Structs, das ein Gerät beschreibt, mit `read`, `write` und `modify`; die Bibliothek ist auf zwei Bausteinen geschrieben, „lies wirklich“ und „schreib wirklich“ am rohen Zeiger. `unsafe` ist nur das Nennen der Adresse, der Zugriff danach nicht. Ein Gerät ist nicht kopierbar und nicht `Plain`; Registerzugriffe bleiben untereinander geordnet, gegen gewöhnlichen Speicher (DMA) braucht es eine Schranke; `modify` ist nicht unterbrechungsfest (ZS35) | Beobachtet in der Runde (x86-64-Maschinencode gelesen): zwei Schreibzugriffe über einen gewöhnlichen Zeiger auf dieselbe Adresse wurden zu einem; ein Registertyp macht das Vergessen unmöglich | `readVolatile`/`writeVolatile` am rohen Zeiger allein (Rust); `volatile` als Eigenschaft des Zeigers (C, Zig) | 5.5 |
| ZS35 | **Geteilte Daten mit Unterbrechungen.** Daten, die ein Handler mit anderem Code teilt, liegen in einem `InterruptMutex<T>` (`std.device`), der seinen Wert nur im Rumpf von `lock` hergibt, bei gesperrten Unterbrechungen; die Form ist die von `Mutex`. Ein gewöhnliches Modul-`var`, das beide benutzen, ist ein Übersetzungsfehler. `@Interrupt("…")` (09) verlangt eine Funktion ohne Parameter, ohne Wurf, ohne Warten und mit `@NoGc`. Die Zelle liegt ohne Heap fest im Speicher (01 ZS38); `Atomic` bekommt Breiten wie `uint32`, und was ein Chip nicht in einem Schritt kann, ist dort ein Fehler; geteilte Geräte liegen in einer Zelle | Vergessen wird ein Übersetzungsfehler; eine Form, die es schon gibt | Nichts, der Programmierer schützt selbst; der Compiler sperrt nur bis zur nötigen Dringlichkeit (RTIC, Ada) — Tür | 5.5 |


## Nachtrag 2026-12-24 — `std.thread`: parallele Schleifen und der gemeinsame Pool (Lyric 5.3)

Aus der Runde „Jobs“ (Maintainer, 2026-12-24; Kennungen J, Gesamtbild und Regeln in 06, Prüfer in 03,
Attribut in 09, Debug-Prüfung in 01). **(E)** = mit der Empfehlung vorgelegt, nicht einzeln
bestätigt. Die Namen sind entschieden (J11); die Signaturen sind die Form, die die Beispiele in 06
zeigen, und beim Bau zu bestätigen.

| # | Regel | Begründung | Ab |
|---|---|---|---|
| J11 (Namen) | **`std.thread`** bekommt `parallelForEach(xs) { &p => … }`, `parallelChunks(xs, n) { part, start => … }` und `parallelFold(xs, start, (acc, x) => …, (a, b) => …)`, dazu `Pool.shared()`; alle drei Schleifen und `parallelMap` nehmen die Angaben **`piece:`** (Stückgröße) und **`on:`** (eigener `Pool`). Der Rumpf-Parameter trägt `@Parallel` (09) | Passt zu `parallelMap`; keine Verwechslung mit `it.forEach` und `it.chunks` | 5.3 |
| J4 (Signatur) | **`parallelFold`** nimmt zwei Funktionen: Element dazu, zwei Zwischenergebnisse zusammen; der Startwert muss neutral sein (Doku, nicht prüfbar). Es gibt keine Kurzformen für Summe und Minimum (Tür) | Eine Funktion deckt alles ab | 5.3 |
| J5 (Aufteilung) | **Die Stücke hängen nur von der Länge ab**, nie von der Zahl der Kerne; höchstens 256, bei kurzen Listen eines je Element; `parallelFold` führt in der Reihenfolge der Liste zusammen. Die Zahl wird beim Bau gemessen, eine spätere Änderung steht im Changelog | Gleiche Ergebnisse bei jedem Lauf desselben Programms | 5.3 |
| J9 (Pool) | **`Pool.shared()`** gibt den Pool des Programms für einzelne Aufgaben (`Pool.shared().spawn(() => …)`); ein freier Thread nimmt sich Aufgaben, die noch nicht begonnen haben. Die bisherige Zusage der Spec, `pool.spawn` verteile der Reihe nach (Spec 10 §11 Regel 2), fällt weg | Besser verteilt auch für heutige Nutzer von `Pool` | 5.3 |
| J7, J8 | **Fehler, Panik, Abbruch, Warten:** wie in 06 (früh stoppen, erster Fehler in der Reihenfolge der Liste; **(E)** Panik und Abbruch wie dort beschrieben); `parallelMap` wird mit umgestellt | siehe 06 | 5.3 |

**Offen (Versuche vor dem Bau).** Die Zahl der Stücke auf einem freien Rechner, die Zeiten von
`parallelMap` danach wiederholt (06, „Vor dem Bau“).


## Nachtrag 2026-12-24 — `std.gc`: Zahlen, Speichergrenze, `Weak<T>` (Lyric 5.3)

Aus der Runde „GC-Schnittstelle“ (Maintainer, 2026-12-24; Kennungen GC1–GC5, die Regeln, das
Beispiel und die Messungen stehen in 01). **Entschieden, Ziel 5.3, nicht gebaut.** **(E)** = mit der
Empfehlung vorgelegt, nicht einzeln bestätigt. Die Namen der Felder sind vorläufig.

| # | Regel | Ab |
|---|---|---|
| GC1 (Fläche) | **`std.gc`:** `gc.stats(): GcStats` (ein Struct, gezählt seit dem Start; **(E)** Sammlungen gesamt, jung, voll; Pausen als Summe, längste, Median, 99 %; Speicher vom Betriebssystem und davon benutzt; Zeiten als `Duration`), `gc.collect()` (eine volle Sammlung), `gc.setHeapLimit(bytes)` (GC2) | 5.3 |
| GC3 (Fläche) | **`Weak<T>`** in `std.gc`: `Weak<T>.new(object): Weak<T>`, `get(): ?T`; **(E)** nur Klassen (GC4); nicht `Plain` | 5.3 |

**Nicht in der Fläche.** Ein Rückruf beim Tod, eine Warteschlange (Tür), eine weiche Grenze (Tür).
Die Runden-Messung „vor dem Bau“ (Histogramm der Pausen, Liste der alten schwachen Verweise) steht
in 01. Auf Chips ohne GC gibt es `std.gc` nicht (01 ZS38).

---

**Bereich 10 ist damit vollständig entschieden** (B1–B13, 2026-09-29). Nachträge in anderen
Bereichen aus diesem: 03 A2 (`StringView`), 04 D6 (`showTo`), 04 D7 (`Clone` folgt der
Konformanz), 05 K7/R7, 08 S3a, 01 K7a, 09 Q1 (`Box` als `comptime`-Wert).
Es bleiben 11 (Werkzeuge und Interop) und 12 (Migration).
