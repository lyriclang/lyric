# 01 — Ausführungsmodell und Laufzeit

Lebendes Dokument des Bereichs 1. Jede Frage L1–L12 bekommt einen Abschnitt; **entschieden** oder
**offen** steht in der Überschrift. Basis: `00-positionierung.md` (nativ über C-Backend,
Compiler bleibt C#, C#/Go-Klasse, stackful Koroutinen möglich).

## Bestandsaufnahme Lyric 4 (zur Erinnerung, was nicht übernommen wird)

`LyrValue` = `ulong Bits` + `object? Ref`, 16 Bytes je Wert; Objekt und Struct = `LyrValue[]`
(16 B je Feld) mit `structcopy`; String = .NET-`string`; Optional über Null/Marker (`??T`
unmöglich); Interface = Fat Pointer; Stack-VM mit ~23 Zyklen je Dispatch; gepoolte
`Frame`-Objekte, `MaxCallDepth` 1024; stackful Koroutinen über `CoroutineChain` (Frames werden
beim Yield eingesammelt); Handler-Tabellen je Funktion; kein eigener GC (.NET); JIT opt-in
(lehnt Closures, Rekursion, `yield`, Wurf, Enums ab); `.lyrbc` 4.0. Nichts davon überlebt Z1;
bewährt haben sich die Formen: stackful, Handler-Tabellen, Fat-Pointer-Interfaces.

## L1 — Speicherverwaltung: **entschieden** (2026-09-28)

**Tracing-GC, gestuft, nicht bewegend, präziser Heap mit konservativen Stacks.**

Randbedingungen, aus denen es folgt: der C-Backend liefert keine Stack-Maps; stackful
Koroutinen bedeuten viele Stacks; die C-ABI hält Zeiger außerhalb; die Zielklasse verlangt
Bump-Allokation inline.

| Achse | Entscheidung | Begründung |
|---|---|---|
| Wurzeln | **Stack konservativ** (Haupt- und jeder Koroutinen-Stack, wortweise, Innenzeiger zählen), **Heap präzise** über Typdeskriptoren | kein Shadow-Stack (5–10 % Prolog), kein Stack-Map-Problem; Präzedenz Ruby ≥2.7, JavaScriptCore |
| Bewegen | **nie** — die eine Tür, die zugeht | konservative Wurzeln, C-Innenzeiger und FFI verlangen sonst Pinning überall; „Zeiger sind stabil" macht jede FFI-Regel trivial |
| Heap-Organisation | **Immix-Mark-Region**: 32-KB-Blöcke, 256-B-Zeilen, Größenklassen, Large-Object-Space; Bump-Allokation in Zeilen; Sweep faul je Zeile | Bump-Geschwindigkeit ohne Bewegen; Fragmentierung über Zeilenrecycling |
| Generational | **ja, Stufe 3, über Sticky-Mark-Bits** (kein Kopieren; Mark-Bits bleiben stehen, junger Zyklus markiert ab geänderten alten Objekten) *(gebaut M11 S6: die Karte je Zeile, 13 M11 P8)* | verträgt sich mit nicht-bewegend |
| Nebenläufig | **Stufe 4** (Go-Hybrid-Barrier, paralleles Sweeping), Ziel Pausen im ms-Bereich; **Minor nach 5.0** | dieselbe Barrier-Stelle wie Stufe 3, keine Backend-Änderung |
| Finalizer | **nein** (klassisch: Wiederbelebung, Extra-Zyklus, undefinierte Reihenfolge) | Java deprecated, Go rät ab |
| Weak References | **ja**, mit **Rückruf nach dem Tod** (Java-`Cleaner`-Form: die Aktion sieht nur den rohen Handle, nie das Objekt). *Seit 2026-12-24 (GC3, GC4, Nachtrag „`std.gc`“ unten): die Primitive der Laufzeit bleibt, aber Lyric bekommt `Weak<T>` ohne Rückruf und ohne Warteschlange; den Rückruf nach dem Tod gibt es für Lyric-Code nicht (Ziel 5.3, nicht gebaut). *Überholt (Maintainer 2026-12-24, OP10): der GC schließt vergessene Dateien und Verbindungen nicht, er warnt nur im Debug-Bau (01 GC5); nur eigenen Speicher (10 ZS20) gibt die Laufzeit selbst frei, ohne Lyric-Code** | das Netz für vergessene FFI-Handles; gratis im Tracing-GC |
| Ressourcenfreigabe (Sprache) | deterministisch: `defer` plus **typgebundene Scope-Freigabe** (Form entscheidet Bereich 5); Debug-Profil warnt beim Tod eines nicht freigegebenen Ressourcen-Objekts *(nicht gebaut; die Warnung beim Übersetzen gibt es, 05 R3. Der Bau der Warnung im Debug-Bau ist seit 2026-12-24 entschieden, GC5, Ziel 5.3; OP10 bestätigt, dass der GC nicht schließt, nur warnt)* | Destruktoren auf Werttypen (RAII) sind eine Bereich-2-Tür |
| Refcount | **nein** als Grundmechanismus (Zählverkehr auf dem schnellen Code, atomar unter Threads, Zyklen als Sammler oder Nutzerbürde); opt-in „besitzende Werttypen" ist eine Bereich-2-Frage | Koka/Nim/Swift geprüft |

**Verworfen**: Boehm als Endzustand (konservativer Heap, Fragmentierung, langsame Allokation —
bleibt Stufe 1); Shadow-Stack (Prologkosten); bewegende Sammler G1/ZGC (Expertenwerk,
FFI-Pinning); MMTk (Rust im Runtime, Binding-Vertrag so groß wie ein eigener einfacher GC);
Perceus/ORC/ARC (siehe Refcount).

### Die Stufen

| Stufe | Inhalt | Im emittierten C sichtbar |
|---|---|---|
| 0 | **Runtime-Vertrag**: `lyr_alloc(desc, size)`; Typdeskriptor (Größe, Referenzfeld-Bitmap, VTable-Anker); `LYR_WRITE_BARRIER(obj, field, val)`; `LYR_SAFEPOINT()`; Stack-Registrierung (Thread- und Koroutinen-Stacks); `lyr_pin`/`lyr_unpin` als No-Op-Platzhalter der FFI-Regel; Weak-Handles mit Rückruf | Barrier-Makro, Poll-Makro, Deskriptor je Allokation — **ab Tag eins emittiert** |
| 1 | Boehm dahinter; Barrier und Poll leer | — |
| 2 | eigener GC: Immix-Heap *(auf einem Chip gibt es keinen GC-Heap, ZS38 unten)*, präzises Marking, konservativer Scan aller registrierten Stacks, Stop-the-World *(gebaut M11 S1–S4, Vorgabe seit M11 S5; Boehm bleibt als Profilfeld `gc = "boehm"`; wählbar bis zum nächsten Major, Regel für abgelöste Komponenten: 11 AK1)* | Bump-Fast-Path inline (~5 Instruktionen), Slow-Path-Aufruf |
| 3 | Sticky-Mark-Bits generational; Barrier wird echt (Remembered-Set) *(gebaut M11 S6: die Barriere setzt das Kartenbyte der Zeile des Slots — Karten statt Remembered-Set —, ein Koroutinenwechsel die Karte der Koroutine)* | Barrier-Makro bekommt Körper |
| 4 | nebenläufiges Marking, paralleles Sweeping | Barrier-Körper ändert sich, Polls tragen Phasenwechsel |

**5.0 liefert Stufe 3.** Stufe 4 ist ein Minor.

## L6 — Threads im Runtime: **entschieden** (2026-09-28)

**Thread-fähig ab Vertrag 0, unabhängig davon, ob Bereich 6 Threads anbietet.** Drei Dinge,
die man nicht nachrüsten kann und in der Ein-Thread-Version nichts kosten:

1. **Allokation pro Thread** — jeder Thread besitzt seinen aktuellen Immix-Block; Bump-Pointer
   thread-lokal, kein Lock im Fast-Path.
2. **Wurzeln pro Thread** — eine Liste registrierter Stacks, nicht „der Stack".
3. **Safepoint-Polls im emittierten C** — Load und Branch auf ein globales Flag an
   Schleifenrücksprüngen und Funktionseingängen (~1 %). *Seit 5.2 (OP11, lyric#959) fragt im Release-Profil eine Zählschleife ohne Aufruf, Allokation und innere Schleife nur noch je Block von 1024 Durchläufen; siehe den Nachtrag zu SC4 unten.* Stop-the-World hält jeden Thread an
   bekannter Stelle an; Signale sind mit einem C-Backend riskant (unbekannter Compilerzustand).
   Nebeneffekt: dieselben Polls tragen kooperative Koroutinen-Präemption oder ein Zeitbudget,
   falls L10 es will.

## L2 — Wertdarstellung: **entschieden** (2026-09-28)

**Ein Wert kostet, was er ist.** Unter L1 (nicht bewegend, präziser Heap, konservativer Stack):

| # | Wert | Darstellung | Verworfen |
|---|---|---|---|
| V1 | Skalare | C-Typen direkt: `int64_t`, `double`, `uint8_t` (bool), `uint32_t` (char = Code-Punkt); natürliche Ausrichtung | — |
| V2 | Struct | **C-Struct by value**, Felder inline, verschachtelt inline; Übergabe by value (clang reicht große Structs selbst per Zeiger) | Heap-Objekt mit Kopie (Lyric 4) |
| V3 | Klassenobjekt | **ein Wort Header**: Zeiger auf den Typdeskriptor; Mark-Bits in Immix-Seitenmetadaten; **Identitäts-Hash = Adresse** (nichts bewegt sich; nicht reproduzierbar zwischen Läufen — akzeptiert) | Java/C#-Header 12–16 B |
| V4 | Typdeskriptor | statisch je Typ: Größe, Referenz-Bitmap, Name/Modul, Anker für Interface-Tabellen; **Typidentität = Deskriptor-Zeiger** — Downcast/Typ-Pattern auf Interface-Werten ist ein Zeigervergleich | — |
| V5 | `?T` | Referenz-`T`: Null-Zeiger (Niche, 0 B); Enum: Niche im Tag; sonst `{T; bool}`. **`??T` ist darstellbar**; ob erlaubt, entscheidet Bereich 3 | — |
| V6 | Enum mit Nutzlast | **Tag + Union inline** (Rust); rekursive Nutzlast braucht `?` oder eine Klasse als Indirektion | Heap-Objekt je Variante |
| V7 | Interface-Wert | **Fat Pointer** {Daten, VTable}, 16 B; VTable statisch je (Typ, Interface); ein Struct wird beim Übergang **geboxt** — **immer** (Nachtrag 2026-10-01, M4 S1: die In-Slot-Form für Ein-Wort-Werte ist verworfen — das Datenwort ist stets eine Referenz, die Bitmap eines Typs mit Interface-Feldern bleibt exakt für M11; Go 1.4 nahm dieselbe Form für seinen präzisen GC zurück; der Normalfall ist ohnehin monomorph oder devirtualisiert, die Box der Fallback); bei Constraints wird monomorphisiert, dann gibt es keinen Interface-Wert | VTable im Header (nur Klassen); Swift-Inline-Puffer (Kopien je Übergabe, drei Wörter) |
| V8 | Closure | {Funktionszeiger, Umgebung}, 16 B; Umgebung Heap-Objekt, erstes Argument; freie Funktion = Closure mit Null-Umgebung. Capture-Semantik (Bereich 2) trägt beides: by-ref = Box, by-value = Kopie | — |
| V9 | String | **ein Wort**: Zeiger auf {Header, Länge, UTF-8-Bytes inline}; unveränderlich. Substrings als eigener **View-Typ** {Innenzeiger, Länge} — gratis und sicher, weil unbeweglich und Innenzeiger verstanden werden; ob die Sprache ihn hat: Bereich 3/10 | Go-{ptr,len} (16 B je Feld, String = View); SSO (verwirrt den Scan, Branches überall) |
| V10 | Array | {Header, Länge, Elemente inline}; **Struct-Elemente zusammenhängend** (`Vec3[]` ist ein Block); Referenz-Elemente sind Zeiger. Views {Innenzeiger, Länge} gratis — die 4.x-Absage an Slices beruhte auf einer VM ohne Innenzeiger | — |
| V11 | Tupel | anonymes C-Struct inline | — |
| V12 | Generics | **Monomorphisierung**, konkrete Layouts, kein Boxing; Sharing über Referenztypen (C#) als spätere Optimierung ohne Layoutänderung | Erasure (Java), Witness Tables (Swift) |

Größen: `bool` 1, `int` 8, `Vec3` 24, Referenz 8, Interface 16, `?int` 16, `?Vec3` 32,
`?Klasse` 8. Lyric 4: 16 für alles plus Heap je Struct.

**Folgen für andere Bereiche**: Innenzeiger und Typidentität öffnen Views und Typ-Patterns
(Bereich 3); Struct-Kopien sind Speicherkopien — ob große Structs eine Kostenregel bekommen,
ist Bereich 2.
## L3 — Aufrufkonvention und Stack: **entschieden** (2026-09-28)

| # | Entscheidung | Verworfen |
|---|---|---|
| S1 | Lyric-Funktionen sind **C-Funktionen der Plattform-ABI** (SysV, Win64, AAPCS64); Structs by value, Tupel als Struct-Rückgabe; versteckte Parameter nur wo ein Feature sie braucht (Closure-Umgebung als erstes Argument, Fehlerslot nach L5). Jede exportierte Funktion ist ohne Adapter aus C aufrufbar. | eigene Konvention |
| S2 | Locals sind C-Locals; kein Frame-Objekt, kein Pool, kein Operandenstapel | — |
| S3 | **Überlauf = Stack-Pointer-Prüfung im Prolog** gegen eine thread-lokale Grenze (ein Vergleich, mit dem Safepoint-Poll verschmelzbar), **Guard-Page + Signal-Handler als Netz**; Überlauf ist eine **Panik mit Backtrace**, kein Segfault. *Review 2026-10-05 (M6-25): die Prolog-Prüfung kommt mit M11; bis dahin trägt das Netz allein. Gebaut mit M11 S4 (2026-10-15): die Rahmenadresse gegen die Grenze, 16 KiB Reserve darunter — der Panikpfad braucht gemessen 6–8 KiB im Release —, ein großer Rahmen prüft mit dem Doppelten seiner Locals* | Tiefenzähler (zählt Frames statt Bytes) |
| S4 | **`main` auf dem OS-Stack**, Größe per Linker-Flag auf **8 MB** auf allen Plattformen, Grenzen beim Start ermittelt (`pthread_getattr_np`/`VirtualQuery`). Begründung: ein laufzeiteigener Hauptstack kauft Uniformität und zahlt mit TEB-Umschreibung unter Windows (SEH, `__chkstk`) und Reibung in gdb/ASan/valgrind — ausgerechnet dort, wo man am meisten debuggt | laufzeiteigener Hauptstack (zuerst empfohlen, revidiert) |
| S5 | Tail Calls (`musttail`): Tür, kein Plan | — |

## L4 — Koroutinen im Runtime: **entschieden** (2026-09-28)

| # | Entscheidung | Verworfen |
|---|---|---|
| K1 | **Feste Reservierung, träges Commit**: `mmap`/`VirtualAlloc` reserviert, Seiten werden beim Zugriff physisch; **256 KB Standard**, je Erzeugung konfigurierbar (*Durchsicht 2026-10-15, Sweep W5: 256 KB im Release-Profil, 2 MB in den anderen — `-O0`-Frames sind etwa viermal so groß, und JSON verspricht 512 Ebenen in jedem Task*); Stacks nach dem Tod gepoolt. Unter Windows mit `PAGE_GUARD` und TEB-Update (`StackBase`/`StackLimit`/`DeallocationStack`), ASan-Annotation beim Wechsel | wachsende Stacks (Kopieren — unmöglich mit konservativem Scan und C-Zeigern in den Stack); segmentierte Stacks (Hot-Split, von Go und Rust verworfen) |
| K2 | **Eigene Assembler-Routine je ABI** (callee-saved Register + SP, ~20 Instruktionen): x86-64 SysV, x86-64 Win64, AArch64; ~10–20 ns je Wechsel | `ucontext` (Syscall, deprecated), Windows Fibers (nur dort) |
| K3 | Jede Koroutine registriert ihre Stackgrenzen (L6); suspendiert wird vom gesicherten SP bis zur Basis gescannt, die Register liegen dort | — |
| K4 | **Yield durch C-Frames ist erlaubt** (ein Callback läuft auf dem Stack der Koroutine; mechanisch harmlos). Die Laufzeit führt je Koroutine einen **Fremd-Frame-Zähler** (FFI-Eintritt/-Austritt); daran hängen zwei Regeln: **kein Abbruch und keine GC-Aufgabe** einer Koroutine mit Zähler > 0 ohne Fehler/Warnung (C-Frames lassen sich nicht abwickeln), **keine Thread-Migration** bei Zähler > 0 (TLS, GL-Kontexte, thread-gebundene Mutexe; Go pinnt während cgo). Nicht-reentrante Bibliotheken und gehaltene Locks während eines Yields sind dokumentierte Verantwortung, nicht prüfbar | Lua-Verbot „yield across C-call boundary" — würde jeden Callback-Event-Loop unbenutzbar machen |
| K5 | **asymmetrisch** als Primitiv (`yield` kehrt zum Resumer zurück); symmetrisch darüber baubar | — |
| K6 | **kooperativ**; Präemption über die Safepoint-Polls bleibt Tür | — |
| K7 | Die Laufzeit liefert nur Primitive: `create(fn, stackSize)`, `resume`, `yield`, `status`, TLS „aktuelle Koroutine"; Scheduler, Tasks, Channels, M:N sind **Bereich 6** | — |
| K7a | **Nachtrag (Bereich 10 I7)**: `close(co)` auf einer schwebenden Koroutine wickelt ihren Stack ab (Resume mit Abbruchsignal, `defer`/`using` laufen, kein weiteres `yield` erlaubt → Panik); Grundlage für `Coroutine<T> :: [Closeable]` | Python `GeneratorExit`, Kotlin Cancellation |

Gegenüber Lyric 4: dasselbe Modell (stackful, Helfer dürfen anhalten), billiger (kein
Frame-Einsammeln beim Yield), und neu: Yield aus einem Callback, der durch C läuft. Die eine
Tür, die zugeht: wachsende Stacks — wer viele tief rekursive Koroutinen will, konfiguriert die
Reservierung.

## L5 — Fehler-ABI: **entschieden** (2026-09-28)

**Fehlerrückgabe** (Status + Slot), wie Swift, Zig, Go. Erzwungen durch zwei frühere
Entscheidungen: `setjmp`/`longjmp` überspringt Frames (zerstört `defer`, undefiniert über
Koroutinen-Wechsel), tabellenbasiertes Unwinding kann keine C-Frames abwickeln — und K4 erlaubt
C-Frames mitten im Stack. Nebeneffekt, der Bereich 5 prägt: **ein Wurf kostet wie ein Return**;
die Zwillingsdoktrin (`OrThrow`-Paare, `TryParse`) verliert ihren Grund.

| # | Entscheidung | Verworfen |
|---|---|---|
| E1 | **Swift-Form in C**: der normale Rückgabewert bleibt der C-Rückgabewert; jede werfende Funktion bekommt einen **versteckten Zeigerparameter auf den Fehlerslot des Aufrufers**; Status = Slot nicht null. Nicht TLS (Zugriffskosten, Koroutinen teilen Threads). | Zig-Form (Status als Rückgabe, Wert per Out-Parameter — verunstaltet Signaturen, verliert Registerrückgabe); `Result`-Struct als Rückgabe |
| E2 | Fehlerwert = **Zeiger auf Heap-Objekt mit Typdeskriptor**; Typtest = Deskriptorvergleich (V4); Allokation nur beim Wurf. *Seit 2026-12-23 (ZS33, 5.4): nennt `throws` nur konkrete Typen, reist der Fehler als Wert in einem Platz im Rahmen des Aufrufers, ohne Objekt; das Objekt bleibt für bloßes `throws` und die Übergänge dorthin* | Inline-Fehlerwerte (machen `catch (e: T)` zum Layoutproblem) — *der Grund trägt bei einer geschlossenen `throws`-Liste nicht mehr: der Platz ist so groß wie der größte genannte Typ* |
| E3 | Prüfstelle nach jedem werfenden Aufruf: `if (unlikely(err)) goto L_cleanup_N;` — Cleanup-Labels in umgekehrter `defer`-Reihenfolge, am Ende Weitergabe in den eigenen Slot (Zig-Emission) | — |
| E4 | `defer` beim Wurf läuft über die Cleanup-Kette; **wirft ein `defer` während der Weitergabe, gewinnt der erste Fehler, der zweite wird angehängt** (Java `addSuppressed`) — beantwortet SPEC-RUNDE 5 als ABI-Frage | Go (Panik im `defer` ersetzt) |
| E5 | **Paniken sind keine Fehler**: Index, Division durch null, Überlauf, Stacküberlauf → Meldung, Backtrace, Prozessende; Prozess-weiter Hook für Hosts. Ob es ein `recover` an Koroutinengrenzen gibt, entscheidet Bereich 5 — die ABI erlaubt es (Panik als Wurf einer nicht fangbaren Klasse an der Grenze). *Auf einem Chip ohne Betriebssystem gilt ZS36 (unten): Stehenbleiben, Neustart oder ein eigener Behandler* | Panik als gewöhnliche Exception |
| E6 | C hinein: `extern "C"` wirft nie; ein C-Status wird vom Aufrufer übersetzt (Bibliothekssache) | — |
| E7 | C hinaus: ein Wurf **darf C nicht durchqueren**. Standard: Callback-Typ ist nicht-werfend (Compiler erzwingt). Explizit: Wrapper fängt, legt den Fehler in der Koroutine ab, gibt C einen Status; nach Rückkehr aus C wird er weitergeworfen (Form: Bereich 11) | — |
| E8 | **Backtrace auf Fehlerobjekten nur im Debug-Profil** (libbacktrace / `RtlCaptureStackBackTrace`); Release nur, wenn der Typ es verlangt; Paniken immer mit Trace. *Prüfung 2026-10-07: der Release hält keinen Trace auf Fehlerobjekten (Spec 06 gilt); „wenn der Typ es verlangt“ hat keine Form — eine Tür* | Go/Rust-Linie |

## L7 — Was `.lyrbc` ersetzt: **entschieden** (2026-09-28)

**Die Quelle ist das Format.** Kein stabiles Binärmodul in 5.0; die Stabilitätszusage liegt auf
Sprache und Quelle, nicht auf Bytes (Go, Zig, Nim, Rust/crates.io). Dazu ein **Build-Cache je
Modul** — typisierte Schnittstelle, serialisiertes IR, erzeugtes C, Objektdatei, adressiert über
Inhalts-Hash — der **kein Format verspricht** und mit jeder Toolchain-Version verfallen darf.

| Fall | Antwort |
|---|---|
| Closed Source | **nicht bedient** (Maintainer: nicht wichtig). Ausweg: C-ABI, `lib.a` + `.lyr` mit `extern "C"`. Toolchain-gebundene Artefakte aus dem Cache (Rust-`.rlib`-Stufe): Tür |
| Schnelle Builds | der Cache |
| Plugins zur Laufzeit | native `.so`/`.dll` über die C-ABI, oder Lyric-Script (Z3) |
| Vorgebaute Pakete, Toolchain-übergreifend, Werkzeuge ohne Quelle | Quelle |
| **Ein Programm, zwei Ausführungsarten** (IR interpretieren: Sandbox, Hot-Reload) | **Tür**: das IR wird **interpretierbar gebaut** — serialisierbar, typisiert, selbstbeschreibend, ohne Backend-Annahmen im IR. Kostet Disziplin im Entwurf, **keine Laufzeit im kompilierten Code** (das C entsteht aus demselben IR). **Z4 bleibt**: Lyric-Script ist weiterentwickeltes Lyric 4, nicht interpretiertes Lyric 5 |

**Stabilität**: nie „ewig" — mit „5.0 ist der letzte Major" wäre das ein Versprechen ohne
Ausstieg, das genau einfriert, was sich in Minors entwickeln soll. **Stirbt**: das
`.lyrbc`-Kapitel für Lyric 5, der Verifier als Ladeprüfung, `lyrvm`, `lyrpack`. `.lyrbc` bleibt
das Format von Lyric-Script.

**Nachtrag 2026-12-23 — die Reihenfolge des Caches (01 R1).** Der Build-Cache wird in zwei Schritten
gebaut: **zuerst Senken und C je Modul, danach die Exportdaten der Prüfung.** Grund ist die
Verteilung der Zeit bei einem großen Paket (Messung der Phasenzeiten, `check` warm): Prüfen 8,0 s
(44 %), comptime-Stellen 4,5 s, Senken 2,3 s; beim `build` nach einer geänderten Zeile kommen 4,2 s
Emittieren dazu. Ein Cache nur für das Prüfen holt höchstens die Hälfte. Ob Schritt 2 noch in 5.2
passt, wird nach Schritt 1 entschieden. Der Cache verspricht weiter kein Format.

## L8 — C-Emission: **entschieden** (2026-09-28)

| # | Entscheidung | Verworfen |
|---|---|---|
| C1 | **C11** plus `__builtin_expect`, `__attribute__`, `restrict`, `_Thread_local`. **Kein MSVC** als Backend-Compiler; unter Windows `zig cc` oder clang | MSVC |
| C2 | **eine `.c` je Lyric-Modul**; Debug ohne LTO. **ThinLTO im Release: Uhr** — entschieden nach Messpunkt 3 (M8a), wenn die Einheitengrenzen von C3 messbar kosten. Befund M3 S8 (2026-10-01): `zig cc -flto=thin` bricht den Cross-Link nach Windows (zigs mingw-Brücke verliert `frexpf`, `modfl`, `wmemchr`, …) und verzehnfacht die Link-Zeit der Suite; Messpunkt 2 hält ohne. Alternative zum LTO: kleine Instanzen `static inline` in der Einheit des Aufrufers. *Review 2026-10-05 (B11): die Uhr ist fällig, ThinLTO wird angestrebt.* *Prüfung 2026-10-07: gebaut ist eine `.c` je Programm und eine je generischer Instanz — die Abweichung steht hiermit fest; neu entschieden, wenn die Bauzeit es verlangt, spätestens mit Messpunkt 1 kalt (M15)* *Messpunkt 1 kalt, 2026-10-28 (M15 S1, WSL2, 8 Kerne): hello baut aus dem Archiv mit vorgebauter Laufzeit in ~0,5 s (zigs eigener Cache warm; beim allerersten Bau ~3,5 s, zig übersetzt dann seine libc — ohne vorgebaute Laufzeit 1,4 s bzw. 6 s), davon ~0,34 s Frontend und std-Prüfung (`lyric check` allein), ~0,16 s C und Link. Eine Einheit je Modul spart am kleineren Teil: **die Abweichung steht fest, die Uhr ist zu**. Die Ratsche „kalt ≤ 400 ms“ (11 C9) verfehlt das Frontend, nicht das C* | Unity-Build als Release-Option: Tür *Entschieden 2026-12-23 (O14): im Debug-Bau gilt C2 je Lyric-Modul statt je Programm (C2′); der Release-Bau bleibt. Grund: der Cache je Modul (11 Build-Cache) braucht eine Einheit je Modul. Ab 5.2.* |
| C3 | generische Instanziierungen **whole-program gesammelt**, je Instanz eine Hash-benannte Cache-Einheit, einmal kompiliert (C hat kein COMDAT) | `static` je Einheit |
| C4 | Mangling `lyr_<modul>_<name>` + kurzer Typ-Hash bei Überladung/Instanz; lesbar in gdb und perf | — |
| C5 | Form: aus dem IR, Blöcke + `goto`, Werte in Locals; `if`/`while` wo der Block es hergibt; `__builtin_expect` auf Fehlerprüfungen | — |
| C6 | `#line` überall → gdb/lldb/perf/Sanitizer zeigen `.lyr`-Quelle | — |
| C7 | Runtime `liblyr.a`, **statisch gelinkt** → eine Binary; Debug-Variante mit ASan/UBSan als Profil. **Gemessen (WSL Arch, 2026-09-29)**: `zig cc 0.16-dev` hat **keine ASan/TSan-Runtime** (Linkfehler), aber UBSan mit eigener Meldung („thread panic: signed integer overflow … bug.c:7:53"); clang 22 hat ASan, UBSan, TSan, und ASan verträgt den Stackwechsel einer Koroutine. **Folge**: das Sanitizer-Profil kompiliert mit clang, Release und Cross mit `zig cc` — beide C11, dieselbe Emission. valgrind 3.25 braucht auf Arch `DEBUGINFOD_URLS` (glibc gestrippt) | dynamische Runtime |
| C8 | **C-Compiler installiert voraussetzen**, Erkennung `zig cc` > clang > gcc, `zig cc` empfohlen; Bündelung: Tür | Bündelung in 5.0 |
| C9 | Cross-Build über das Ziel-Tripel von `zig cc` | — |
| C10 | Der Nutzer sieht das C nie, außer `lyric build --emit-c`; Cache unter `out/` | — |

## L9 — Laufzeitbibliothek: **entschieden** (2026-09-28)

**Die C-Schicht ist so dünn, wie es die Sicherheit erlaubt** — Schätzung 5–10 k Zeilen, die
Hälfte GC. Lyric-Code ist unter D so schnell wie das C daneben und hat Typen, Tests und den
GC-Vertrag umsonst (Go: kleine Runtime, Bibliothek in Go; Rust: `core` in Rust).

| In C | In Lyric |
|---|---|
| GC, Allokation, Weak-Refs, Deskriptoren (L1) | — |
| Stack-Reservierung, Kontextwechsel (L3/L4) | Scheduler, Tasks, Channels (Bereich 6) |
| Panik-Pfad, Backtrace-Erfassung (L5) | Fehlertypen, Formatierung |
| String-Layout, UTF-8-Validierung, Vergleich/Hash (SIMD-fähig), Zahl↔Text | Suche, Split, Case-Mapping |
| **keine Container** (Array-Layout ist Compiler-Sache) | `List`, `Map`, `Set` monomorphisiert |
| dünne Syscall-Hüllen: Datei, Socket, Prozess, Zeit, Zufall, Umgebung — kein Puffern | Reader/Writer, Pfade, JSON |
| Thread-Primitive, TLS, Atomics, Signal-Handler | — |

## L10 — Determinismus und Budget: **entschieden** (2026-09-28)

| | Entscheidung |
|---|---|
| Instruktions-/Zeitbudget | **nein** — Rolle von Lyric-Script. Die Safepoint-Polls bleiben; ein Budget darauf ist eine Tür für Hosts |
| Numerik | **deterministisch als Standard**: IEEE binary64/32 ohne Fast-Math (`-ffp-model=strict`, SSE2/NEON), definierte Integer-Semantik (Bereich 3). **Fast-Math, FMA-Kontraktion u. ä. per Flag/Profil zuschaltbar**, nie stillschweigend. *Runde 2026-12-20 (SIMD): dazu die Erlaubnis je Funktion (`@Float { .reassociate }`, SM10; *seit 2026-12-24 mit eigenem Vertrag, Nachtrag „Gleitkomma-Erlaubnisse“ unten, und `fastMath` im Profil nur noch als Vorgabe für den eigenen Code, GK4*); „SSE2“ ist die Basis, die Vorgabe kann auf `x86-64-v2` steigen (SM16)* |
| „Never a process abort" | **aufgegeben**: Paniken beenden den Prozess (E5), mit Hook für Hosts; Isolation über Lyric-Script oder Kindprozess |

## L11 — Start und Binärgröße: **entschieden** (2026-09-28)

| | Ziel | Wie |
|---|---|---|
| Start | **< 5 ms** Hallo-Welt (Go ~1 ms, .NET-JIT 50–100 ms) | statisch gelinkt, kein JIT, GC-Heap träge, keine leere Modulinitialisierung |
| Größe | **< 2 MB** Hallo-Welt (Go ~2 MB, Rust ~300 KB) | Reachability whole-program auf Funktionsebene (nicht Erreichbares wird nicht emittiert), `-Os`/`-O2` je Profil, Debug-Info getrennt |
| Abhängigkeiten | **null** außer libc; optional statisch gegen musl (`zig cc`-Flag) | — |

## L12 — Debugging und Profiling: **entschieden** (2026-09-28)

| | Entscheidung |
|---|---|
| Debug-Info | DWARF/PDB über den C-Compiler, `#line` macht Lyric-Zeilen daraus; **gdb/lldb ab Tag eins**, kein eigener Debugger; der DAP wird ein Adapter über lldb-dap/gdb (Bereich 11) |
| Typen im Debugger | C-Structs sichtbar; **Pretty-Printer** (lldb/gdb-Python) für Strings, Optionals, Interfaces, wie Rust |
| Backtraces | libbacktrace / `RtlCaptureStackBackTrace`, symbolisiert; Koroutinen-Stacks als eigene Segmente („resumed from …") |
| Profiling | `perf`, Instruments, VTune, Tracy nativ — **kein eigener Profiler**; lesbare Namen (C4) |
| Sanitizer-Profil | `lyric build --profile asan` (ASan + UBSan, Koroutinen annotiert, GC-Fast-Path aus) |
| Panik-Ausgabe | Meldung + Backtrace mit `.lyr`-Positionen; Debug immer, Release bei Panik (E8) |

## Review 2026-10-05 — Nachträge beim Bauen (M4–M8a)

Entscheidungen des Maintainers aus der Durchsicht der offenen Punkte vor dem Abschluss von M8a.
Die Kennungen sind die des Reviews; „Betrifft“ nennt, was die Zeile ändert oder schärft. Wo eine
ältere Zeile dieses Dokuments dem widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| B10 | Der **IR-Optimierer** (Inliner, Skalarersetzung, Devirtualisierung) läuft im **Release-Profil**; Debug bleibt ohne. Vor dem Einschalten laufen alle Suiten und die Konformanz mit ihm | L8 |
| B11 | **ThinLTO wird angestrebt**: die Uhr aus C2 ist mit Messpunkt 3 fällig geworden (die Einheitengrenzen kosten bei `sorting` 27 %). Scheitert der Cross-Link nach Windows erneut, wird neu entschieden — zwischen dem IR-Inliner allein, `static inline`-Kopien und einem Unity-Build. *Review 2026-10-06 (R9b, entschieden): ThinLTO kommt NICHT ins Release-Profil — nach dem IR-Optimierer (B10, `sorting` −25 %) lag sein Gewinn an Messpunkt 3 im Rauschen, die Bauzeit stieg um 27–90 %. Das Feld `lto` wirkt auf jedem Ziel: `-flto=thin` beim Kompilieren, nie am Link (dort baute zig seine mingw-libc als Bitcode — die Ursache des Windows-Fehlers); macOS ohne (zigs Mach-O-Linker nimmt kein Bitcode)* | L8 C2 |
| B13 | **Typbezeichner im C tragen den vollen Pfad** (07 K2), keine laufenden Nummern. **Gesenkt und emittiert wird nur, was das Programm erreicht** — Funktionen, Typen, Tabellen und Modul-Bindungen. Eine nie gelesene Bindung mit effektfreiem Initialisierer entfällt; jede andere Bindung eines erreichten Moduls bleibt (07 G2) | L8 C4, L11 |
| B14 | **Map-Layout** (entschieden 2026-10-06 nach der Messung R9c): die Kontrollwörter in einem Array für sich, Schlüssel und Wert **nebeneinander** in einem Slot-Array (`(?MapSlot<K, V>)[]`, ein Merker je Slot); die leere Tabelle durch Wiederholung gefüllt (`filled(n, x)` seit M8a S16 — `[x] * n` klont ein Objekt in jeden Slot, 03 §5.1), nicht über `arrayOf`. Gemessen an `maps`: ein Lookup ohne Treffer liest nur das Kontroll-Array, das im Cache bleibt; ein Treffer liest einen Slot statt zweier Arrays — 1,79× → 1,43× Go. Verworfen: Gos Gruppen (das Kontrollwort zwischen den Slots — der billige Fehlgriff ginge verloren), `{key: ?K, value: ?V}` (zwei Merker, 32 B: 1,52×), Array-Daten auf 32 B ausgerichtet (−1 %, eine Änderung an jedem Array) | 10 C4 |
| B16 | **Kopier-Primitiv**: ein `memmove`-Intrinsic mit Elementgröße für `T[]` und `Slice<T>`; `copyInto`, das Wachstum von `List` und `Deque`, der Sortierpuffer und `toArray` laufen darüber | L9 |
| M5-4 | **Unerreichbarer Boden**: wo der Emitter „unerreichbar“ schreibt, steht im Debug-Profil eine Panik `LYR-RT0017` mit Trace, im Release `__builtin_trap()`. Undefiniertes Verhalten gibt es an dieser Stelle in keinem Profil | L8 |
| M5-12 | **Eine Funktionswert-ABI**: jeder Funktionswert führt den Fehlerzeiger, ob er wirft oder nicht. *Gemessen 2026-10-06 (R9c): indirekte Aufrufe mit und ohne den Zeiger, 1–3 Argumente, Linux und Windows — kein messbarer Unterschied, auch wo er unter Windows auf den Stack geht (3 Argumente); nicht gemessen: Registerdruck in Aufrufern mit vielen lebenden Werten* | L5 |
| M6-25 | **Die Prolog-Prüfung (S3) kommt mit M11**, verschmolzen mit dem Safepoint-Poll. Bis dahin gilt das Netz allein (Guard-Page und Handler): ein Überlauf beendet den Prozess mit Bericht, statt wie jede Panik nur den Task zu verlassen (05 E8) *Erledigt mit M11 S4 (2026-10-15): die Prüfung steht, das Netz bleibt unter dem C der Laufzeit und fremdem Code.* | L3 S3 |
| M6-26 | `main` läuft nur dann als Task auf einem Koroutinen-Stack, wenn das Programm warten kann (06 T6); die Stackgröße von `main` ist in beiden Fällen gleich | L4 |
| — | **Panik-Codes aus dem Review**: `LYR-RT0016` „changed while it was walked“ (10 I9), `LYR-RT0017` unerreichbarer Boden, `LYR-RT0018` „every task waits and nothing can wake one“ (06), `LYR-RT0019` vergiftetes Schloss (06) | L5 |

## Review 2026-10-07 — die offenen Punkte nach M8a

Entscheidungen des Maintainers aus der gemeinsamen Durchsicht der offenen Punkte, die der Lauf
R0–S16 gesammelt hat. Die Kennung ist der Slice, der den Punkt fand; „Betrifft“ nennt, was die
Zeile ändert oder schärft; die Uhr steht in der Zeile. Wo eine ältere Zeile dieses Dokuments dem
widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| S13 | **Release-Traces sind bestmöglich.** Im Release-Profil kann ein Rahmen fehlen: der einer Funktion, die der IR-Inliner in ihren Rufer einbettet (B10), und der einer Funktion, die mit einem Aufruf endet — der C-Compiler setzt den Rahmen des Gerufenen an ihre Stelle (Sibling-Call): `fn main(): int { return check(3); }` zeigt nur `check`. Debug zeigt jeden Rahmen. So hält es Rust im Release; Go eliminiert keine Endaufrufe. Verworfen: `-fno-optimize-sibling-calls` im Release — Kosten für jedes Programm, für einen Rahmen, den Debug ohnehin zeigt. Die Spec sagt es in 13 §1.4 Regel 2 (S16) | E8, B10 |
| S13 | **Der Wachstumspfad des `StringBuilder` steht aus der Reihe**: eine eigene Funktion (Rusts `#[cold]`-Muster, `do_reserve_and_handle`); eingebettet wird nur die Prüfung auf Platz. Sonst spleißt der IR-Inliner (≤ 24 Ops je Gerufenem, ≤ 64 Stellen je Rufer) den ganzen Pfad in jeden f-String — `synth`: C 208 → 403 KB, Bau 4,08 → 4,61 s. Verworfen: das Budget je Rufer an der Größe statt an den Stellen messen — es ändert den Code jedes Programms und braucht eine neue Vermessung. Uhr: M8c | B10, 10 S6 |


## Review 2026-11-10 — die offenen Punkte aus M17 S5 und S6

Entscheidungen des Maintainers („alle nach Empfehlung“) zu dem, was die Lesung der Spec gegen
die Bereiche in M17 S5 und S6 fand. Die Kennung ist die der Liste im Plan (13, Nachtrag
2026-11-10); „Betrifft“ nennt die Zeile, die sich ändert; die Uhr steht in der Zeile. Wo eine
ältere Zeile dieses Dokuments widerspricht, gilt die Zeile hier.

| # | Entscheidung | Betrifft |
|---|---|---|
| B14 | **Weak-Referenzen bleiben eine Primitive der Laufzeit** (L1, gebaut in M11): `lyr_weak_*` mit Rückruf beim Leeren steht in 13 §1 der Spec; eine Fläche in Lyric (`Weak<T>`) ist eine Tür nach 5.0. *Überholt am 2026-12-24 (GC3): `Weak<T>` kommt in `std.gc`, Ziel 5.3, nicht gebaut; der Rückruf mit `lyr_weak_*` bleibt eine Primitive der Laufzeit, GC4 gibt ihn nicht nach Lyric* | L1 |
| C3 | **Kein Panik-Haken im Vertrag des Hosts in 5.0**: die Laufzeit hat einen (`lyr_set_panic_hook` in `lyr/panic.h`, mit eigenem Test), aber `lyric.h` sagt ihn nicht zu, und `lyr/…` bleibt intern (11 E9). Spec 13 §1.4 Punkt 5 beschrieb ihn als Teil des Vertrags — der Satz fällt (M17 S12a). Ein Host, der vom Ende erfahren will, liest die Fehlerausgabe (`stderr_write`) und den Exit-Code 101. Ihn in `lyric.h` aufzunehmen ist eine Tür nach 5.0 | L1, 11 H1, E9 |

## Review 2026-11-24 — die C-Emission, gemessen an `lyric-script`

C2 hielt die Abweichung „eine `.c` je Programm“ fest, gemessen an `hello` (0,16 s C), und sollte neu entschieden
werden, wenn die Bauzeit es verlangt. `lyric-script` (S8, 92 Dateien) verlangt es. Gemessen am 2026-11-24 unter
WSL2 mit 8 Kernen, `out/` leer:

| | |
|---|---|
| Bau, Debug | 31,5 s, davon C 21,0 s, Frontend und Emission ~9,5 s |
| Programm-Einheit | 911.979 Zeilen, 24 MB; 427.054 davon `#line` |
| sie allein, `-O0 -g` / `-O2` | 9,1 s / **90,8 s**, je auf einem Kern |
| Instanz-Einheiten | 554, zusammen ~294.000 Zeilen, parallel |
| größte Funktionen (C-Zeilen / Quelle) | `runTask` 32.262 / ~2.290, `FnGen.to` 15.218 / ~1.130, `specExpr` 11.996 / ~3.770 |
| synthetisiertes `equals` von `NativeFn` | 157 Varianten → 9.901 Zeilen, **Frame 47.776 Bytes** |

Jede Änderung an irgendeinem Modul übersetzt die ganze Programm-Einheit neu. Bei `-O2` bestimmen die größten
Funktionen die Zeit, denn clangs Optimierer wächst mit der Funktionsgröße schneller als linear. Die
SSA-Temporären kosten dagegen kaum: `mem2reg` räumt sie ab `-O1` weg. Bei `-O0` kosten sie Stack und
etwas Übersetzungszeit. Andere Sprachen über C (Nim, Lean 4, Koka, Cython, Vala, Haxe) übersetzen eine Einheit je
Quellmodul, parallel und je Modul gecacht, und optimieren vor C. V geht mit einer Datei und tcc für den Debug-Bau
(zig bringt kein tcc). Gambit und Chicken zeigen den Preis riesiger Funktionen. GHC verließ C wegen Tail-Calls,
präziser Stack-Maps und festgenagelter Register; keins davon trifft Lyric (`musttail` gibt es in clang, der
Stack wird konservativ gescannt).

Entscheidungen des Maintainers („alles nach Empfehlung“, 2026-11-24). Die Uhren stehen in 13, Nachtrag 2026-11-24.

| # | Entscheidung | Betrifft |
|---|---|---|
| C2′ | **Eine Einheit je Lyric-Modul**, wie C2 ursprünglich entschied, statt einer je Programm. Typen, Deskriptoren und Prototypen in einem Header je Programm; jede Modul-Einheit gecacht nach ihrem Text und dem des Headers; Instanzen bleiben eigene Einheiten (C3). Inlining über Modulgrenzen bleibt dem IR-Inliner; kein LTO im Release (B11). Ein Unity-Build bleibt die Tür aus C2. **Vor 5.0** | C2, C3 |
| C11 | **Was der Compiler synthetisiert, ist kompakt**: `equals`, `hash`, `compare`, `debug` eines Enums vergleichen erst den Tag und gehen nur für Varianten mit Nutzlast in einen `switch`, ohne den Wert je Variante zu kopieren. Ein Fehler, kein Design: **sofort** | 09, 05 |
| C12 | **Kalte Pfade werden ausgelagert**: der Weg einer Panik, eines `throw` und einer Fehlerprüfung, die das Programm verlässt, steht in eigenen `noinline`-Funktionen mit `__attribute__((cold))`. Der heiße Code wird kleiner, der Optimierer schneller. **Vor 5.0** | C5 |
| C13 | **`#line` nur bei einem Zeilenwechsel**. Ein `match` über den Tag wird ein C-`switch`, Kopien wie `t0 = this` propagiert das IR weg, `if`/`while` stehen, wo der Block es hergibt (C5). Lesbarkeit, kleinere `-O0`-Frames, etwas Übersetzungszeit; am Maschinencode ab `-O1` ändert es nichts. **Vor 5.0, nach C2′** | C5, C6 |
| C14 | **Große Funktionen teilt der Compiler selbst**: ein `match`-Arm oder Block über einer Größenschwelle, der kalt ist oder wenig nach außen springt, wird eine interne Funktion (gelesene Lokale als Argumente, geänderte über einen Frame). Ein heißer Dispatch (eine Interpreter-Schleife) bleibt eine Funktion. Ohne Wissen über die Hitze lagert der Compiler nur Kaltes aus; ein Hinweis dafür ist mit C16 zu entscheiden *(2026-12-24: `@Cold` ist der einzige Hinweis, C16)*. **Tür nach 5.0** | C5, L12 |
| C15 | **Polymorphisierung**: Instanzen, die sich nur in Objekt-Typargumenten unterscheiden, teilen einen Rumpf (gleiche Darstellung als Zeiger). **Tür nach 5.0** | C3 |
| C16 | **Ein Hinweis auf Hitze** (`@Cold`/`@Hot` oder eine Messung aus einem Profil) ist nicht entschieden. Er kommt mit C14 zur Entscheidung. **Tür nach 5.0**. *Stand 2026-12-24 (SC3, 11 Nachtrag „Bauschalter“): `@Cold` gibt es (09 A11), mehr kommt nicht; ein `@Hot` und ein Hinweis aus einem Profil sind nicht vorgesehen, `likely`/`unlikely` bleiben eine Tür* | 09 A1 |
| C17 | **Der Weg über C bleibt.** Ein eigenes Backend über LLVM-IR oder Maschinencode (GHC, Rust, Swift, Zig) ist keine Tür: es kostet das Cross-Compiling, die libc und die C-ABI, die `zig cc` mitbringt, und keiner der Gründe GHCs trifft Lyric | L8 |

## Review 2026-12-20 — Lyric 5.2: Build-Cache je Modul, große Release-Bauten, erzeugtes C

Nach 5.1.1 hat der Maintainer den Umfang von 5.2 entschieden. Hierher gehört, was Bau und C-Emission
betrifft; das inkrementelle Frontend, die CLI und die Schalter stehen in 11, die Formatter-Regel in 08.
Gemessen an einem Paket mit 148 Modulen: Der zweite Debug-Bau nach einer geänderten Zeile dauert
31,5 s, der C-Compiler davon unter 1 s. Die Uhr jeder Zeile ist 5.2; verfolgt wird in den Issues des
Milestones „5.2“.

| # | Entscheidung | Begründung | Verworfen oder offen | Betrifft |
|---|---|---|---|---|
| R1 | **Der Build-Cache je Modul wird in 5.2 gebaut.** L7 hat ihn entschieden; bisher gibt es den Cache der Objekte (C2′). Ein zweiter Bau prüft, senkt und schreibt nur, was sich geändert hat, und was davon abhängt. Der Schlüssel einer Einheit ist der Inhalt ihres Moduls, der Bau-Abdruck ihrer Importe (11, Review 2026-12-20, W11), Profil und Ziel. Der Cache verspricht weiter kein Format (L7) | Der zweite Bau kostet heute fast so viel wie der erste; den C-Compiler zu sparen genügt nicht, weil er den kleinsten Teil ausmacht | **Entschieden (2026-12-23)**: in zwei Schritten — (1) Senken und C je Modul, (2) danach die Exportdaten der Prüfung (Weg a). Die Zahlen und der Grund stehen in L7 (Nachtrag 2026-12-23). Ob Schritt 2 in 5.2 passt, wird nach Schritt 1 entschieden. Ein Bau-Dienst (b) und die Objekte allein (c: unter 1 s von 31,5 s) sind damit nicht der Weg | L7, C2′ |
| R2 | **Im Debug-Bau gehört jede Funktion der C-Einheit ihres Moduls**; Instanzen generischer Funktionen bleiben eigene Einheiten (C3). Ein Modul wird ganz gesenkt, Unerreichtes wirft der Linker weg. Im Release bleibt die Reachability über das ganze Programm (L11) | Voraussetzung für R1: eine Einheit, deren Inhalt von der Reachability des ganzen Programms abhängt, hat keinen stabilen Schlüssel | — | C2′, L11 |
| R3 | **Große Release-Einheiten teilt der Compiler von selbst nach Größe**, und die Zeitgrenzen für den C-Compiler und den Linker sind im Manifest einstellbar (`ccTimeout`, `linkTimeout`) | Eine einzelne C-Einheit mit 113 MB lief über die feste Zeitgrenze; ein großes Test-Binary ließ sich im Release nicht bauen | Verworfen: die feste Grenze nur zu erhöhen. Sie verschiebt das Problem zum nächsten größeren Programm. Verworfen: `units` im Profil — die feste Teilung löst den Anlass ohne Einstellung, und `lto` optimiert über Einheiten hinweg | C2′, 11 W2 |
| R4 | **Ein möglicher Fehlübersetzer ab `-O1` wird geklärt, bevor am Optimierer oder am erzeugten C etwas geändert wird.** Dazu wird `-fno-strict-aliasing` eingeschaltet und gemessen, was es kostet, und das erzeugte C wird auf Zugriffe durch Zeiger fremden Typs durchgesehen (`Ptr.cast`, Enum-Nutzlasten, Interface-Werte). Bestätigt sich der Fehler, geht die Reparatur als Patch hinaus | Beobachtet wurden Fehler, die nur in den Stufen 1 und 2 auftraten und nie im Debug. Jede Optimierung, die danach kommt, würde sonst auf unsicherem Grund gemessen | **Offen** bis zum Ergebnis: der Schalter bleibt immer an, oder das C liest überall über `memcpy` und braucht ihn nicht. Das zweite ist sauberer und ändert den Emitter in der Breite | L8, C5 |
| R5 | **Vier Verbesserungen am erzeugten C**, nach R4: (1) eine Modulbindung mit konstantem Initialisierer wird gefaltet statt beim Start gesetzt und bei jedem Gebrauch geladen — als Optimierung ohne Zusage; die Zusage gibt die Bindungsart `const` (Runde 2026-12-20, 03 KW1–KW3); (2) eine Zählschleife `for (i in 0..xs.length())` bekommt keine Überlaufprüfung am Zähler und keine Indexprüfung für `xs[i]`, solange `xs` in der Schleife nicht neu zugewiesen wird; (3) was nicht exportiert ist und seine Einheit nicht verlässt, ist `static`; (4) `#line` steht nur bei einem Zeilenwechsel (C13, entschieden am 2026-11-24 und noch nicht so gebaut: in einem Programm mit 1.560 Zeilen C sind 664 `#line`) | Alle vier sind am erzeugten C eines kleinen Programms belegt, in Debug und Release | Verworfen: ein Schalter, der die Indexprüfung im ganzen Programm abstellt. Entfernt wird eine Prüfung nur, wo die Form der Schleife allein beweist, dass sie nie anschlägt; eine falsch entfernte Prüfung ist ein Speicherfehler | C5, C13 |

## Review 2026-12-20 (2) — SIMD: Reduktionen, Erkennung, Übergabe, Basis, eingebaute Funktionen

Aus der Runde „SIMD“ (Maintainer, 2026-12-20; Zielversion 5.3). Die Kennungen sind **SM1–SM19**
(V*n* der Runde = SM*n*): `std.simd` steht in 10, die Typregeln in 03, die Attribute in 09, die
Profilfelder in 11. Hier stehen, was die Laufzeit und das erzeugte C angeht. Wo eine ältere Zeile
dieses Dokuments widerspricht (L10), gilt die Zeile hier. Zahlen mit der Kennzeichnung
**Vorversuch** stammen aus einem Bericht (`zig` 0.16.0, ein Windows-x86-64-Rechner mit AVX2 ohne
AVX-512; sonst nur übersetzt und die Assembly gelesen) und sind nicht unabhängig nachgestellt.

| # | Regel | Begründung | Vorbild |
|---|---|---|---|
| SM10 | **Gleitkomma-Reduktionen (`sum`, `product`) rechnen in einer festen, aufgeschriebenen Baumreihenfolge** (paarweise), auf jedem Ziel bitgleich; frei nur unter `@Float { .reassociate }` (Vertrag: Nachtrag „Gleitkomma-Erlaubnisse“ unten und 09 A11). Die `Vec`-Operationen und `v.sum()` zählen als eigene Rechnung der Funktion (GK3, **(E)**). `min`/`max` geben NaN, sobald ein Argument oder ein Element NaN ist, in jeder Reihenfolge (auch mit `fastMath` im Profil, GK4) — so wie künftig auch die skalaren (Entscheidung 2026-12-23; 10, Befund 1: heute sind sie asymmetrisch) | Determinismus (L10); `comptime` bitgleich zur Laufzeit (09 Q7). **Vorversuch:** `reassociate` je Funktion lässt sich ohne `-ffast-math` an der Datei einschalten (`#pragma clang fp reassociate(on)`), es bleibt an den Operationen auch nach dem Einsetzen; ein Skalarprodukt wurde damit rund 8-fach schneller und ändert sein Ergebnis | — |
| SM13 | **Die Laufzeit erkennt die CPU selbst**, einmal beim Start (`cpuid`/`xgetbv`, auch der Zustand des Betriebssystems für AVX und AVX-512) | **Vorversuch:** `__builtin_cpu_supports` und `target_clones` linken mit `zig` 0.16.0 nicht (`__cpu_model` und `__cpu_indicator_init` aus der compiler-rt fehlen, gleich auf Linux, Windows und macOS); die eigene Erkennung linkt und lief auf Windows | Highway |
| SM14 | **Ein `Vec` geht über eine nicht eingebettete Funktionsgrenze immer über den Speicher**, nie in Registern | **Vorversuch** (Windows, `-mavx2` gegen Basis, je Aufrufer und Aufgerufener): Aufrufer AVX2 gegen Aufgerufener Basis ergab einen Absturz, Basis gegen AVX2 falsche Werte; unter SysV (nur übersetzt) wird ein 256-Bit-Parameter mit AVX auf `ymm` und ohne AVX auf dem Stapel übergeben. Ein 256-Bit-`Vec` in einer Schnittstelle würde je nach Fassung verschieden übergeben | — |
| SM16 | **Basis-Befehlssatz**: `x86-64-v2` als Vorgabe, über `targetCpu` änderbar (11 P3), **erst wenn eine Messung an den eigenen Benchmarks einen Gewinn zeigt**; sonst bleibt `x86-64`. Changelog-Eintrag; `lyric doctor` (11 W20) nennt die Stufe. Der erzeugte C-Befehl heißt für `zig` `x86_64_v2` (Unterstrich) | Kein Absturz auf alten CPUs ohne belegten Nutzen. **Vorversuch:** `popcount` und das Zählen eines Zeichens rund 1,6-fach schneller mit `x86_64_v2`, `sqrt` unverändert | — |
| SM17 | **`sqrt abs fma min max floor ceil round trunc` werden als eingebaute Operationen gesenkt**, skalar und auf `Vec`, mit einem Bitgleichheits-Test je Funktion. `-fno-math-errno` entfällt als Frage. Wie die Funktionen heute gesenkt werden und was der Test vergleichen muss: 10, Befund 2 | Ein Befehl statt eines Aufrufs je Element: die heutige Form (ein Aufruf eines Symbols mit Namensetikett) erreicht den Gewinn auch mit dem Flag nicht (Vorversuch) | — |

**Angepasst im selben Zug.**

- **L10**, Zeile „Numerik“: die Aussage „IEEE binary64/32 ohne Fast-Math … zuschaltbar“ gilt weiter; hinzu kommen die **Erlaubnis je
  Funktion** (`@Float { … }`, SM10) und der Basis-Befehlssatz (SM16): „SSE2“ ist die Basis, die
  Vorgabe kann auf `x86-64-v2` steigen.

**Offen** (Befund; die fünf Messungen mit Slice stehen in 10, „Befund (3)“): ob SM16 die Vorgabe
anhebt; ob die Erkennung (SM13) auf AArch64 und macOS gleich einfach ist (nicht geprüft); ob ein
Zielmerkmal in einem Fassungswechsel den C-Cache-Schlüssel (R1) ändert — er ist je Einheit
(Fassung) verschieden und trägt das Merkmal, sonst nimmt ein Release-Bau nach einem Debug-Bau den
falschen Code (der Schlüssel enthielt schon einmal `target` und `profile` nicht, 13 S12d).


## Review 2026-12-23 — Fehler als Wert, Panik und Speicher ohne GC (Neuaufriss)

Aus dem Neuaufriss von Speicher, Zeigern und Bare Metal (Maintainer, 2026-12-23; Kennungen ZS, siehe
03). Hier steht, was die Laufzeit und die Fehler-ABI ändert. Die Wörter `@NoGc` und `@Panic` stehen
in 09, die Geräte in 10, Start und Board in 11.

| # | Regel | Begründung | Verworfen | Ab |
|---|---|---|---|---|
| ZS33 | **Fehler als Wert.** Nennt `throws` nur konkrete Typen, reist der Fehler als Wert in einem Platz beim Aufrufer, ohne Objekt; das gilt für alle Programme, nicht nur ohne GC. Am Übergang zu bloßem `throws` wird der Fehler in ein Objekt gepackt. In `@NoGc` sind die geworfenen Typen `Plain` (03 ZS22) und ein `defer` darf nicht werfen (ein zweiter Fehler hätte keinen Platz). Die Spur im Debug-Bau gibt es nur mit Heap. Kehrt E2 für diesen Fall um | Fehler sehen überall gleich aus; ein Wurf kostet heute grob 40–85 ns (Messung der Runde, 5.1.1, 20 Mio. Aufrufe, jeder zweite wirft), derselbe Fehler als Rückgabewert einen Bruchteil | Kein `throw` in `@NoGc`, Fehler nur als Rückgabewert (zwei Fehlerformen); ein reservierter Platz je Thread (TLS, E1 verwirft es) | 5.4 |
| ZS55 | **In `@NoGc` ist bloßes `throws` verboten**; die Fehlertypen stehen da | Jeder Fehler bräuchte sonst einen Platz auf dem GC-Heap | Bloßes `throws` mit Heap-Ausnahme | 5.4 |
| ZS32 | **`@NoGc` an einer Funktion verspricht**, dass sie und alles Aufgerufene den GC-Heap nicht berühren. Öffentlich steht es ausdrücklich da, im Paket leitet der Compiler es ab; ein Ziel ohne GC verlangt es für alles Erreichte. Eigener Speicher (Arena, 10 ZS20) bleibt erlaubt. Bei Aufrufen über ein Interface steht das Versprechen am Interface (04); die Meldung nennt die Aufrufkette. Ein Lint schlägt `@NoGc` vor. Module, die ein Betriebssystem brauchen, gibt es auf dem Ziel nicht (Schichten, 11 Bare-Metal). Das Attribut: 09 A11 | Ein Mechanismus für Bare Metal, Echtzeit-Threads und Callbacks | Nur das Ziel entscheidet, und es wird geprüft, was das Programm erreicht (Zig); ein Paket erklärt seine Schicht (Rust `no_std`) | 5.4 |
| ZS36 | *(Der Schalter `panic` für Chips bleibt bis 5.5 offen, Maintainer 2026-12-24.)* **Panik ohne Betriebssystem:** ohne Angabe bleibt der Chip stehen; die Vorgabe wählt der Schalter `panic` (Stehenbleiben oder Neustart); eine Funktion mit `@Panic` im Programm ersetzt sie. Genau eine, nie in einer Bibliothek; sie ist `@NoGc`, wirft nicht und kehrt nie zurück; Unterbrechungen sind gesperrt, und `lock` einer schon belegten `InterruptMutex` (10 ZS35) geht dort trotzdem. Der Debug-Bau meldet Text, der Release nur Art, Datei und Zeile. Am PC ändert sich nichts (E5) | Einfach am Anfang, vollständig, wenn es ernst wird | Fest eingebaut, ohne Wahl; das Programm muss einen Behandler stellen, sonst Fehler (Rust) | 5.5 |
| ZS38 | **Auf einem Chip gibt es keinen GC-Heap.** Dort stehen Werte, Behälter mit fester Kapazität im Typ (`FixedList<T, N>`, 10) und Arenen über festen Bereichen. Ein Objekt an einem Modul-`let`, das einmal beim Start entsteht, bekommt einen festen Platz im Speicher (das trägt Arena und `InterruptMutex`); ein `using let` einer Arena in einer Funktion geht dort nicht | Der heutige GC reserviert mindestens 4 GiB Adressraum und sammelt frühestens nach 4 MiB; er passt auf keinen kleinen Chip. Keine Pausen, kein zweiter GC | Ein kleiner Mark-Sweep-GC zum Einschalten — Tür, wenn ein echtes Projekt ihn braucht; Referenzzählung (Embedded Swift) | 5.5 |


## Review 2026-12-24 — Schreibprüfung in parallelen Rümpfen (Lyric 5.3)

Aus der Runde „Jobs“ (Maintainer, 2026-12-24; Gesamtbild in 06, Prüfer beim Übersetzen in 03).

| # | Regel | Begründung | Ab |
|---|---|---|---|
| J10 | **Im Debug-Bau prüft das Programm jedes Schreiben, solange ein paralleler Rumpf läuft.** Erlaubt sind der eigene Abschnitt, lokale Variablen und Objekte, die der Rumpf selbst angelegt hat; sonst eine Panik mit Feld und Ort. Ausgenommen sind `Atomic` und Schreiben unter einem gehaltenen `Mutex`. Ist das Erkennen eigener Objekte zu teuer, prüft sie nur Modul-`var` und Objekte von vor der Schleife, soweit billig feststellbar. `tsan` bleibt daneben | Schließt die Lücke des Prüfers (Interface, Funktionswert), läuft auf jedem System, schlägt beim ersten Lauf an | 5.3 |

**Offen (Versuch vor dem Bau).** Die Kosten der Prüfung im Debug; ein Panik-Code ist noch nicht vergeben.


## Nachtrag 2026-12-24 — Gleitkomma-Erlaubnisse: `@Float` und `fastMath` (Lyric 5.3)

Entschieden vom Maintainer am 2026-12-24 (Kennungen GK1–GK4; Belege: Versuche mit `zig cc` 0.16.0 und
`lyric` 5.1.1 am selben Tag). **(E)** = mit der Empfehlung vorgelegt, vom Maintainer nicht einzeln
bestätigt. Es ersetzt die Festlegung vom 2026-12-20 (fünf einzelne Erlaubnisse, `fastMath` als
Kurzform für alle fünf). Die Zeile „Numerik“ in L10 gilt weiter: **die Vorgabe ist genaues Rechnen,
auf jedem Ziel gleich**.

```lyric
@Float { .reassociate, .fuse }
fn dot(a: float32[], b: float32[]): float32 {
    var sum: float32 = 0.0;
    for (i in 0..a.length()) { sum += a[i] * b[i]; }
    return sum;
}

@Float { .exact }
fn compensatedSum(xs: float[]): float { … }     // bleibt genau, auch mit fastMath im Profil
```

| # | Regel | Begründung | Ab |
|---|---|---|---|
| GK1 | **`@Float` steht nur an der Funktion**, nicht an Blöcken oder einzelnen Rechnungen. Der Block ist eine Tür (technisch möglich, ließe sich ohne Bruch nachrüsten) | Attribute stehen heute nur an Deklarationen (Versuch mit 5.1.1: `LYR-SEM0053` an einem Block); am Funktionskopf sieht man, dass das Ergebnis nicht überall gleich ist | 5.3 |
| GK2 | **Drei einzelne Erlaubnisse: `.reassociate`** (umordnen), **`.fuse`** (`a * b + c` in einem Schritt) und **`.reciprocal`** (Division als Multiplikation mit dem Kehrwert), beliebig kombiniert; dazu **`.exact`** (nimmt die Funktion von der Vorgabe des Profils aus, GK4). Kein `.all`. Keine Erlaubnis nimmt an, dass es kein NaN gibt. **(E)** Der Name `.fuse` statt `contract`; **(E)** ein Hinweis bei `.fuse` ohne `.reassociate`, wenn die Funktion in einer Schleife aufsummiert | Verschieden starke Folgen, also einzeln wählbar; „kein NaN“ und „kein Vorzeichen der Null“ gibt es in `clang` nur zusammen mit allem anderen (`float_control(precise, off)`) und lassen `x != x` bei NaN `false` werden — die fünf der Runde vom 2026-12-20 gehen so nicht. Gemessen, Skalarprodukt über 4096 `float32`, bester von 7, Größenordnung (der Rechner war nicht frei): genau 76 ms, nur `.fuse` 74 ms (auf `x86-64-v3` 145 ms, also langsamer), `.reassociate` 8,5 ms, alle drei 8,6 ms; Division genau 26 ms, `.reciprocal` 4,9 ms | 5.3 |
| GK3 | **Die Erlaubnis gilt nur für den eigenen Text der Funktion**, samt der Lambdas darin; eine aufgerufene Funktion rechnet nach ihrem eigenen Attribut, sonst genau. **(E)** Operationen aus `std.simd` (`a + b`, `v.sum()`) zählen als eigene Rechnung; **(E)** `comptime` rechnet immer genau, mit Erlaubnis darf die Laufzeit davon abweichen. Tür: `.inherit` am Aufgerufenen | Man liest eine Funktion und weiß, wie sie rechnet; fremde sorgfältige Summen bleiben heil | 5.3 |
| GK4 | **`fastMath = true` im Profil ist nur noch eine Vorgabe für den eigenen Code**: jede Funktion des eigenen Pakets verhält sich, als stünden `.reassociate`, `.fuse` und `.reciprocal` daran; `std` und fremde Pakete rechnen, wie ihr Autor es geschrieben hat; `@Float { .exact }` nimmt eine Funktion aus. Die Annahme „kein NaN“ fällt ganz weg. **Folge:** die Zusagen von `min`/`max` zu NaN und zur Null (10 Befund 1) gelten auch mit `fastMath`. Verhaltensänderung, gehört in den Changelog | Ein Mechanismus; heute (gemessen mit 5.1.1, `lyric run --profile release --fast-math`) gilt der Schalter für alle Programmeinheiten, auch `std` und fremde Pakete: `x != x` bei NaN ist `false`, `nan.isNan()` ist `false` und `f"{nan}"` druckt `1.0`. Ein `#pragma float_control(precise, on)` an der Funktion hilft unter `-ffast-math` an der Datei nicht | 5.3 |

**Ersetzt.** Die Festlegung vom 2026-12-20 (fünf Erlaubnisse, `fastMath` als Kurzform für alle fünf);
die Sätze aus O10 und O16, dass NaN- und Nullregel von `min`/`max` mit `fastMath` nicht gelten; die
Zeile „Offen“ zu `@Float` in 09 (der Vertrag steht jetzt in 09 A11 und hier, Schreibweise
`@Float { .reassociate }`).

**Für den Bau.** Alle Dateien werden genau übersetzt (`-ffp-contract=off`, nie `-ffast-math`). Die
Erlaubnis hängt im IR an jeder einzelnen Rechnung, denn `Ir/Inliner.cs` setzt kleine Funktionen vor
dem C-Code ein; im C steht sie als `#pragma clang fp` am Anfang eines Blocks. Wie Rechnungen mit
verschiedenen Erlaubnissen in einer C-Funktion ausgegeben werden, klärt der Bau. Tests: Skalarprodukt
vektorisiert mit `.reassociate`, der Aufrufer ohne Attribut nicht; eine eingesetzte Funktion ohne
Attribut bleibt genau; `f"{nan}"` und `isNan()` richtig mit `fastMath`; `.exact` unter `fastMath`
gleich dem genauen Lauf.

**Offen.** `gcc` als `--cc` ist nicht geprüft; kennt er das Pragma nicht, rechnet das Programm genau
und der Bau sagt es. **Türen:** `@Float` an Block und Schleife; `.inherit`.


## Nachtrag 2026-12-24 — Die Schnittstelle zum GC: `std.gc` (Lyric 5.3)

Entschieden vom Maintainer am 2026-12-24 (Kennungen GC1–GC5; Belege und Messungen: Versuche mit
`lyric` 5.1.1 am selben Tag). **Entschieden, Ziel 5.3, nichts davon ist gebaut.** **(E)** = mit der
Empfehlung vorgelegt, vom Maintainer nicht einzeln bestätigt. Die Fläche (Namen, Signaturen) steht in
10, Nachtrag „`std.gc`“.

```lyric
import std.gc;

gc.setHeapLimit(512 * 1024 * 1024);
let before = gc.stats();
work();
let after = gc.stats();
println(f"{after.collections - before.collections} Sammlungen, längste Pause {after.pauses.max}");
gc.collect();

let weak = Weak<Image>.new(image);
if (let alive = weak.get()) { draw(alive); }
loaded.retain({ path, weak => weak.get() != null });
```

| # | Regel | Begründung | Verworfen | Ab |
|---|---|---|---|---|
| GC1 | **`gc.stats()` liefert alle Zahlen auf einmal als Struct**, gezählt seit dem Start; Abschnitte misst man als Differenz. **(E)** Umfang: Sammlungen gesamt, jung, voll; Pausen als Summe, längste, Median, 99 %; Speicher vom Betriebssystem und davon benutzt; Zeiten als `Duration`. Dazu `gc.collect()` (eine volle Sammlung auf Zuruf; die Doku sagt, dass ein Programm es selten braucht) | Ein GC, überschaubare Zahlen, der Compiler prüft die Namen | Benannte Werte; ein Rückruf je Sammlung | 5.3 |
| GC2 | **Die Speichergrenze setzt das Programm selbst: `gc.setHeapLimit(bytes)`**; kein Feld in `lyric.toml`, keine eigene Umgebungsvariable (wer sie will, liest sie und übergibt sie). **(E)** An der Grenze bleibt es wie heute: volle Sammlung, dann Panik `LYR-RT0005`; gezählt wird nur der GC-Heap (nicht Koroutinen-Stapel, eigener Speicher, Speicher in C). **(E)** Eine weiche Grenze ist eine Tür | Sichtbar im Code, jede Herkunft der Zahl möglich. Gemessen (5.1.1, release): `lyr_gc_set_heap_limit(64 MiB)` über `extern "C"` wirkt sofort und endet mit `panic [LYR-RT0005]: out of memory allocating 1048592 bytes`; kurz unter der Grenze sammelt ein Programm ständig (aus `take_block` in `gc_immix.c` gelesen, nicht gemessen) | Ein Feld in `lyric.toml`; eine Umgebungsvariable der Laufzeit (die Laufzeit liest heute keine eigene) | 5.3 |
| GC3 | **`Weak<T>` kommt nach `std.gc`**: `Weak<T>.new(object)`, `get(): ?T`; für Zwischenspeicher und Anmeldungen, Kreise räumt der GC selbst auf. Löst die Tür aus B14 ein. **(E)** Eine junge Sammlung sieht nur Verweise auf junge Objekte an. Ein Objekt kann länger leben als erwartet, auch nach `gc.collect()` (Stapel werden konservativ gelesen) | Gemessen kostet es nur, wer es benutzt: 1 Mio. lebende Objekte, junge Sammlung 0,02 ms ohne, 0,1 ms mit 10 000, 1,6 ms mit 100 000, 18,6 ms mit 1 Mio. schwachen Verweisen (rund 10 bis 20 ns je Verweis und Sammlung; Windows, laute Maschine, 5.1.1, Größenordnung); ohne den GC nicht nachzubauen | — | 5.3 |
| GC4 | **Kein Rückruf und keine Warteschlange beim Tod eines Objekts**: ein Programm sieht mit `get()` nach, eine Map räumt mit `retain` auf. Die Warteschlange ist eine Tür. **(E)** `Weak<T>` nimmt nur Klassen | Eigener Code läuft nur dort, wo er steht: der Rückruf der Laufzeit läuft auf dem Thread, der als Nächstes ein Objekt anlegt, also mitten in fremdem Code, womöglich unter einem gehaltenen `Mutex` | Ein Rückruf in Lyric (die Cleaner-Form aus L1 als Fläche) | 5.3 |
| GC5 | **Die Warnung im Debug-Bau (als Entscheidung bestätigt durch OP10, 2026-12-24), wenn der GC ein nicht geschlossenes `Resource`-Objekt wegräumt, wird gebaut** (L1 verspricht sie; gebaut ist nur die Warnung beim Übersetzen, 05 R3). Mit GC4 vorgelegt, nicht widersprochen | Ein Versprechen ohne Termin; nutzt denselben Teil der Laufzeit (`lyr_weak_new` hat heute keinen Aufrufer außerhalb der Tests der Laufzeit). **Entschieden (Maintainer, 2026-12-24, OP10): der GC schließt vergessene Dateien und Verbindungen nicht, er warnt nur im Debug-Bau; eigenen Speicher (10 ZS20) gibt die Laufzeit selbst frei, ohne Lyric-Code** | — | 5.3, 5.4 |

**Für den Bau.**
- `gc_stats.c` behält jede Pause für immer (8 Bytes je Pause, bei 10 Sammlungen je Sekunde rund 7 MB am Tag, 2,5 GB im Jahr), und jeder Aufruf sortiert alle; vor der öffentlichen Fläche ein Histogramm mit fester Größe (Median und 99 % werden damit Näherungen). Offener Punkt 35: noch in 5.2 beheben?
- Junge Sammlungen sehen heute alle schwachen Verweise an; die alten kommen in eine eigene Liste.
- Ein gestorbenes `Weak<T>` muss seinen Datensatz loswerden, ohne Rückruf in Lyric (wie bei Koroutinen).
- `Weak<T>` ist nicht `Plain` (03 ZS22). Threads: `get()` und eine Sammlung schließen sich aus, weil die Welt steht; die Regel für `Shared` ist festzulegen.
- 11 B13 bleibt: `lyr_gc_collect` und `lyr_gc_stats` stehen nicht im öffentlichen C-Header.
- Beide Sammler: Boehm hat keine jungen Sammlungen, die Zahl ist dort 0.
- Chips ohne GC: `std.gc` gibt es dort nicht (ZS38).
- Vorgeschlagener Schnitt: C1 `std.gc` mit `stats`, `collect`, `setHeapLimit` und fester Größe für die Pausen; C2 `Weak<T>`, eigene Liste für alte Verweise, Warnung im Debug-Bau.

**Entschieden am 2026-12-24 (OP5, OP9):** ob `gc.stats()` in einer `@NoGc`-Funktion aufrufbar ist, klärt der Bau von `@NoGc` (5.4); die Laufzeit behält die GC-Pausen in einem Histogramm fester Größe (5.2).

**Gemessen, nicht entschieden.** Zwei Millionen lebende kleine Objekte: 9 junge und 2 volle Sammlungen, längste Pause 33 ms, Median 5,6 ms, Heap 77 MiB, volle Sammlung auf Zuruf 56 ms. Danach 30 Mio. kurzlebige Objekte: keine einzige Sammlung mehr (vermutlich legt der Übersetzer sie gar nicht an; nicht geprüft).

**Türen.** Eine Warteschlange toter Objekte; eine weiche Speichergrenze; Pausen in Scheiben (eigene Runde nach den Messungen).


## Nachtrag 2026-12-24 — Die Länge eines Arrays einmal vor der Schleife laden (Lyric 5.2)

Aus der Runde „Bauschalter und Hinweise“ (Maintainer, 2026-12-24; Kennung SC4; die anderen Punkte
stehen in 11 und 09). SC4 wurde mit SC3 vorgelegt und nicht widersprochen, am 2026-12-24 erst allein versucht, ohne Gewinn gemessen und nicht eingebaut (siehe „Berichtigung“ unten), **dann zusammen mit Zählschleifen in Blöcken gebaut (OP11, lyric#959, siehe „Gebaut“ unten)**. Er ergänzt R5 (Verbesserungen am erzeugten C).

| # | Regel | Begründung | Ab |
|---|---|---|---|
| SC4 | **Der Compiler lädt die Länge eines Arrays einmal vor der Schleife**; **alle Prüfungen bleiben**. Ein kleiner Slice am erzeugten C, noch in 5.2, **wenn `bench/` einen Gewinn zeigt**. Löst Punkt 38. **Verhältnis zu R5 (2) (Maintainer, 2026-12-24): beide gelten, SC4 ersetzt nichts.** In `for (i in 0..xs.length())` ist `xs[i]` nachweislich innerhalb der Grenzen, dort entfällt die Prüfung (R5 (2)). SC4 gilt für alle anderen Zugriffe in Schleifen: die Prüfung bleibt, nur die Länge wird einmal vor der Schleife geladen, solange die Variable in der Schleife nicht neu zugewiesen, als Ort weitergegeben oder von einer Lambda verändert wird. „Alle Prüfungen bleiben“ heißt: SC4 nimmt keine weg | Ursache: der C-Compiler lädt die Länge nach jedem Schreiben neu, weil das Schreiben sie verändert haben könnte; in Lyric ist die Länge eines Arrays fest. Gemessen (Windows, laute Maschine, `zig cc` -O2, Schleife `out[i] = a[i] + b[i] * 0.5` über 4096 `float32`, 100 000-mal, Bestwert aus 4, in C nachgebaut mit Indexprüfung wie in Lyric): wie heute 306 bis 417 ms, Länge einmal geladen bei allen Prüfungen 61 bis 70 ms, ohne Prüfungen 60 bis 64 ms (rund fünfmal so schnell); Lyric 5.1.1 release selbst 441 ms. ***Diese Zahlen gelten nur ohne die GC-Abfrage in der Schleife (`LYR_LOOP_POLL`), siehe „Berichtigung“*** | 5.2, **gebaut mit OP11** (siehe „Gebaut“) |

**Nicht geprüft.** Slices und `List` (die Messung galt `T[]`), und ob es andere Schleifen langsamer
macht. R5 (2) und SC4 gelten nebeneinander (siehe die Zeile oben).

**Berichtigung (2026-12-24, erster Versuch; überholt durch „Gebaut“ unten).** SC4 allein war **versucht, brachte in `bench/` nichts und war nicht eingebaut.** Die Messung oben ließ die Abfrage weg, mit der jede Schleife alle 1024 Durchläufe prüft, ob der GC anhalten will (`LYR_LOOP_POLL`); sie verhindert den Umbau durch den C-Compiler. Mit der Abfrage bringt die einmal geladene Länge in Lyric fast nichts: `vec` 245 auf 235 ms, `sorting` 131 auf 131 ms, `loops` 674 auf 711 ms. In C mit Abfrage nachgemessen (zwei Läufe): wie heute 375 bis 396 ms; Länge einmal geladen 343 bis 356 ms; **Abfrage zwischen Blöcken zu 1024 Durchläufen und Länge einmal geladen 71 bis 75 ms**; Blöcke allein 399 bis 429 ms; ganz ohne Abfrage 62 bis 68 ms. In Lyric war das zu diesem Zeitpunkt nicht gebaut; den Weg (Zählschleifen in Blöcken, die Abfrage dazwischen; 13, Nachtrag 2026-10-16, nennt ihn als Strip-Mining) hat der Maintainer am 2026-12-24 als Versuch freigegeben (OP11, Punkt 39).

**Gebaut (OP11, lyric#959, Lyric 5.2).** Im **Release-Profil** läuft eine Zählschleife ohne Aufruf, Allokation und innere Schleife in **Blöcken von 1024 Durchläufen** mit einer GC-Abfrage je Block, und **die Länge eines indizierten Arrays wird einmal vor der Schleife gelesen**. **Jede Indexprüfung bleibt.** Gemeint sind Schleifen `for (i in a..b)` über `int`; erkannt wird nicht `..=`, ein anderer Zählertyp, ein Rumpf mit (nicht eingesetztem) Aufruf, Allokation, Closure oder zweiter Schleife; dort und im Debug-Profil bleibt die Abfrage je Durchlauf. Die Länge wird nur für einen Namen mit deklariertem Array-Typ vorgezogen, den die Schleife nicht neu zuweist, nicht als Ort weitergibt und keine Lambda beschreibt. Gemessen (Windows, Release, 9 Läufe, nachher/vorher, Minimum): die Testschleife (`vec`) **295 auf 49 ms (0,17 der Zeit)**, eine kurze innere Schleife 184 auf 125 ms (0,68); kein Benchmark ist außerhalb des Rauschens langsamer. 13 (Nachtrag 2026-12-24) nennt die beiden früheren Messreihen.

---

**Bereich 1 ist damit vollständig entschieden** (L1–L12, 2026-09-28).
