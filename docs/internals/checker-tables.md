# The checker's tables, by owner

Strand F, slice F1 (lyriclang/lyric#843). Status: 2026-12-20, `develop` after 5.1.1. Nothing in the
checker changed for this document; the class of each table is also in code
(`src/Lyric.Frontend/Sema/CheckerTables.cs`), and `CheckerTablesTests` fails when a collection is added to
`TypeChecker` or `TypeResult` without a row there.

## What was counted, and how

- **`TypeChecker`**: every field that holds a collection (anything enumerable, an array, a
  `ConditionalWeakTable`), static ones included, found by reflection over the declared fields of the
  15 files `TypeChecker.<Topic>.cs`: **56**. The brief's "about 74" counted something wider; the other
  fields are the checker's single-value state (the core symbols it looks up once, `_currentModule`,
  `_currentReturn`, flags and counters). They are not tables and are not classified; see "Not
  classified" below.
- **`TypeResult`**: the same rule over its fields, an auto-property counted under its name
  (`ComptimeSites`, `Exports`, `CHeaderTypes`, `Quotes`, `ReparsedRoots`): **77** (`_globals` exists
  in both classes).
- Each class below is given by the code: who writes (every call site), who reads, what the key is.
  Four readers of the code (one each for 27, 27, 39 and 38 tables) produced the sections in the
  appendix; the cross-module list and the proposal were put together and checked against the code by
  hand. Where a call could not be settled the text says "unclear" with the reason; the list is at
  the end of the first half.

## The classes

- **Module** (a): every entry is keyed by a node or symbol of one module and written while that module is
  checked. Test: if module M were checked again alone, could all entries whose key lies in M be dropped and
  made again without touching another module's entries?
- **Program** (b): the content spans modules, or the key lies in a module other than the one being
  checked, or the order of the whole list is an identity.
- **Cache** (c): recomputed from other state at the cost of time, or working state of one function or
  expression that is empty between two checks (stacks, recursion guards, hand-offs, "said once" sets).
- **Constant**: filled once at start and never written.

| | Module | Program | Cache | Constant | Total |
|---|---:|---:|---:|---:|---:|
| `TypeChecker` | 8 | 5 | 42 | 4 | 59 |
| `TypeResult` | 65 | 11 | 1 | 1 | 78 |


The shape of it: nearly all of `TypeResult` is module-owned (65 of 77), nearly all of `TypeChecker` is
working state that a new checker run has anyway (39 of 56). What has to be taken apart is small: the
ten program tables of `TypeResult` (`ComptimeSites`, `Exports`, `CHeaderTypes`, `_assocAnswers`,
`_blockAnswers`, `_conformanceImpls`, `_blockConformances`, `_witnessArguments`, `_expansions`
and `ReparsedRoots`, which is mixed), the five program fields of `TypeChecker`, and the registries outside both
classes (below).


### `TypeChecker`

| Table | Class | Crosses a module | Why (the evidence is in the appendix) |
|---|---|---|---|
| `_noLength` | Cache |  | values that are no length, filled by the check and read at its end; a checker checks once. |
| `_forwardedValues` | Cache |  | values handed on between parameters, filled by the check and read at its end; a checker checks once. |
| `_askedForValue` | Cache |  | recursion guard, always removed in finally, empty between calls. |
| `_callees` | Module |  | key is a node of the code being checked and only written while checking it; consumer is a global post pass ite |
| `_witnessWordsSaid` | Cache | yes | report-once dedup for a diagnostic |
| `_globals` | Module |  | key symbol declared in the module being processed, written only in that module's ComputeGlobals. |
| `_expanding` | Cache |  | recursion guard, empty between calls. |
| `_constants` | Module | yes | written by CollectConstants for the modules this run checks, before any check; read on demand from any of them, which is why a constant needs no order. |
| `_constStack` | Cache |  | the constants being checked, popped in finally, empty between calls. |
| `_cyclic` | Cache | yes | report-once dedup |
| `_reportedThrows` | Cache | yes | report-once dedup |
| `_written` | Cache |  | the targets of a plain `=`; added right before the target is checked, read while it is. |
| `_argumentMarks` | Cache |  | the address marks that are arguments of a call; filled when the call is met, read while its arguments are checked. |
| `_operatorTarget` | Cache |  | hand-off from desugar to the immediately following CheckExpr(meant); keys are freshly created nodes (belong to |
| `_typedReceiver` | Cache |  | same hand-off pattern as _operatorTarget; fresh nodes. |
| `_givenTypeArgument` | Cache |  | hand-off from a desugar to the CheckExpr of the call it wrote; fresh nodes. |
| `_calleePosition` | Cache |  | per-node mark set immediately before CheckExpr(callee) and consulted during that check |
| `_callOfCallee` | Cache |  | lookup context for the current call; read only while the callee is being checked |
| `_askable` | Cache |  | lexically scoped stack-like state. |
| `_yieldInference` | Cache |  | per-lambda working state. |
| `_returnInference` | Cache |  | per-lambda working state. |
| `_narrowed` | Cache |  | flow-sensitive per-function state, reset at every function body (Stmt:24). |
| `_loops` | Cache |  | per-function stack. |
| `_sees` | Cache |  | memo of `Compilation.Sees` over the modules' own imports; as long as the checker, and an edit is checked by a new one |
| `_activeLocalImports` | Cache |  | lexically scoped working state, emptied at block exit |
| `_foldedConstants` | Module |  | written only for statics of the module being computed; read cross-module only in init order |
| `_whoseAsked` | Cache | yes | report-once dedup |
| `_writtenSets` | Cache | yes | memo/identity cache; can be recreated (but then _checkedSets entries must go with it, since the clause object |
| `_checkedSets` | Cache | yes | report-once dedup |
| `_bareRefused` | Cache |  | hand-off within one call check. |
| `_assigningArguments` | Cache |  | hand-off within one call check, empty after it. |
| `_typeBodies` | Cache |  | pure cache recomputable from _comp.Modules; never invalidated, so it goes stale if modules or types are added |
| `_typeTests` | Cache |  | helper for narrowing within the same condition |
| `_askedInterfaces` | Program |  | the consumer crosses modules: interfaces from tests in any module are combined with the expression types of AL |
| `_exportSymbols` | Program |  | whole-program uniqueness of C symbols across modules; entries of a cached module are not loaded (only _result. |
| `_headerTypes` | Program | yes | dedups program-wide header output; the entries are types that may live in other modules than the exporting fun |
| `_headerTypesDone` | Program | yes |  |
| `_delegatedCloseables` | Cache |  | a work list filled and drained (Clear) inside the one program-wide BindAssociatedTypes() call; empty between p |
| `_boundChecks` | Cache |  | transient phase queue, drained and cleared in the same method that fills it. |
| `_worldBlocks` | Cache |  | pure cache of _comp.Extensions.Blocks, rebuilt on count change (note: invalidated only by count, not content). |
| `_answerProbes` | Cache |  | "currently asking" re-entrancy guard, empty outside the call. |
| `_chains` | Cache |  | memo of a pure function of the interface symbol and the interface/parent declarations ("worked out once per ch |
| `_blockProbes` | Cache |  | re-entrancy guard, empty outside BlockConforms. |
| `_givenBeside` | Cache |  | memo; value depends on OTHER blocks of the whole compilation (foreach other in _comp.Extensions.Blocks), so no |
| `_openReceivers` | Cache |  | key is an expression node of the code currently checked, written and read by the same call check; per-expressi |
| `_metaPending` | Cache |  | scoped "currently inside the pending body" flag set (Add/Remove paired around the body check). |
| `_metaAttributeCalls` | Module |  | each entry is a call node of the code being checked in the writing module, written only while checking that no |
| `_metaPendingEver` | Module |  | keys are LocalSymbols declared in the function body being checked (loop var); written in that body's check; re |
| `_roundOwner` | Module |  | keyed by loop-variable LocalSymbols of the function being checked, written/read while checking that function's |
| `_inheritedDefaults` | Program | yes | check-run but entries span modules) — Iface/Member belong to module B (interface), Conformer to module A, At t |
| `_tokens` | Cache |  | lazily lexed cache of file text (recomputable from _comp.Sources); keys can be files of any module (interface |
| `_contextless` | Cache |  | per-function (or per-top-level unit) working list, judged when the unit is done; nothing outlives it except di |
| `_unsafeOperations` | Cache |  | transient stack, balanced in CheckBlock's try/finally. |
| `_walked` | Cache |  | transient per-block stack, popped at block end. |
| `_boundsChecked` | Module |  | key is a `TypeNode` of one module's tree; read only as a guard on its own two writes; losing it repeats a diagnostic (decided in F2 step 0, below). |
| `_blockTargets` | Cache |  | lazily built cache of all blocks' targets; never refreshed after first use (stale if blocks are added later; f |
| `_aliasBodies` | Cache |  | lazy whole-program cache recomputable from the ASTs; (would need per-module partition or invalidation for incr |
| `_compilerWritten` | Cache |  | nodes are freshly created by the checker while checking code of the current module and consumed only when that |
| `LayoutForms` | Constant |  | constant. |
| `CKeywords` | Constant |  | constant. |
| `JoinRoots` | Cache |  | global mutable CACHE/side table (weak, keyed by symbol identity, so entries are per compilation and die with i |
| `EmptySubst` | Constant |  | must stay empty; mutable type, so a latent hazard if any callee mutated a passed map (none seen). |
| `CompilerInstructions` | Constant |  | constant. |

### `TypeResult`

| Table | Class | Crosses a module | Why (the evidence is in the appendix) |
|---|---|---|---|
| `_types` | Module |  | every key is an expression node, written while that node is checked, and the entry stays attached to the node' |
| `_refs` | Module | yes | key node is in the module being checked |
| `_globals` | Module |  | key symbol declared in the module being processed, written only in that module's ComputeGlobals. |
| `_exhaustiveMatches` | Module |  | current-node write. |
| `ComptimeSites` | Program |  | the order across the whole program is the identity |
| `Exports` | Program |  | entries are keyed by a function of one module, but the list order is the header's order, and symbol uniqueness |
| `CHeaderTypes` | Program | yes | program-wide ordered list with checker-local dedupe state; content depends on which export met a type first. |
| `Quotes` | Cache |  | an ordered duplicate of the keys of _quoteModule, with no reader |
| `_quoteModule` | Module |  | key in the module's AST, value that module's name |
| `_attributeValues` | Module |  | key attribute on a declaration of the module being checked (blocks: block.Module). |
| `_localImportBindings` | Module |  | key in the module's body; a re-check of the same statement appends duplicates (no dedupe), but only within the |
| `_localImportModules` | Module |  | a. |
| `_callerExpr` | Module |  | key is a param of a function declared in the module being checked. |
| `_cstrArguments` | Module |  | a. |
| `_adaptedConstants` | Module |  | a. |
| `_cCallbacks` | Module |  | a. |
| `_callbackUserdata` | Module |  | a. |
| `_librarySymbols` | Module |  | a. |
| `_callerPlace` | Module |  | a. |
| `_openBlockArguments` | Module |  | a. |
| `_implicitInstances` | Module |  | a. |
| `_implicitExpected` | Module |  | editor-facing side info; if the LSP no longer needs it, it is droppable (like c). |
| `_constraintInstances` | Module |  | the key sits in the generic body (checked once, in its own module) |
| `_defaultCalls` | Module |  | the key is synthesized from the call being checked. |
| `_assocAnswers` | Program | yes | it is a registry of conformance answers whose key combines symbols of three origins: the interface's module B, |
| `_lengthsFound` | Program |  | by the module checked; the flags it names live on symbols other modules read, and go when the module is checked again. |
| `_blockAnswers` | Program |  | "the first block that reaches the type" depends on the program-wide list order across modules |
| `_metaDefaults` | Module |  | key in the interface's own module, written while checking it |
| `_conformanceImpls` | Program | yes | keyed by (implementer, interface, member) |
| `_blockConformances` | Program | yes | demand-driven registry, written wherever a question is asked, including during lowering, and with entries abou |
| `_witnessArguments` | Program | yes | same origin as _conformanceImpls |
| `_delegations` | Module |  | the implementer is the type declared in the module being checked |
| `_throwingPulls` | Module |  | a. |
| `_bodyYields` | Module |  | a. |
| `_generatorLambdas` | Module |  | a. |
| `_spreads` | Module |  | a. |
| `_recordQueries` | Module |  | a. |
| `_declaredThrows` | Module |  | key function in the module being checked |
| `_callThrows` | Module |  | a. |
| `_catchTypes` | Module |  | a. |
| `_catchSets` | Module |  | key is a CatchClause inside the checked function, written in the same function check. |
| `_typesTested` | Module |  | leaning: effectively only read by the checker right after writing it, for a diagnostic). |
| `_throwsAtCall` | Module |  | key is the FunctionDecl itself, written when that function is checked |
| `_typeSets` | Module |  | same function. |
| `_patternAliases` | Module |  | key pattern is in the checked function; foreign alias is only the value (read dependency on B's alias declarat |
| `_shorthands` | Module |  | a. |
| `_captures` | Module |  | key lambda and captured symbols are all inside one function. |
| `_methodValues` | Module |  | a. |
| `_boxed` | Module |  | symbol is created and used in one function (decide via symbol.Declaration). |
| `_operatorCalls` | Module |  | key is the operator node in the checked code; callee identity is only value |
| `_forIns` | Module |  | a. |
| `_interpolations` | Module |  | string's own nodes; helper calls point into std.core only as value). |
| `_indexed` | Module |  | a. |
| `_rangesThroughViews` | Module |  | a. |
| `_literalsInto` | Module |  | a. |
| `_typeArguments` | Module |  | key is the call node in the checked module; callee generic function may be in module B but nothing is written |
| `_arranged` | Module |  | a. |
| `_inlineLambdas` | Module |  | a. |
| `_metaFrom` | Module |  | for source-written queries the value equals the module containing the key |
| `_metaSites` | Module |  | a. |
| `_metaRounds` | Module |  | decisive test passes (key and reparsed nodes are in module M's function); depends on B's declarations for cont |
| `_fieldMembers` | Module |  | a (the key node is in a round body of the checked function). |
| `_knownFields` | Module |  | symbol belongs to the function being checked (reparsed copy) |
| `_expansions` | Program | yes | the key pairs two modules; written in a whole-program post-phase, not while checking either module's own code |
| `_metaFromConformer` | Module |  | written when interface module B's default body is checked; key in B. |
| `_knownVariants` | Module |  | a (symbol of the reparsed round in the checked function). |
| `_knownPayloads` | Module |  | internal helper state of the round, c-leaning: only read while the same function is checked). |
| `_knownMembers` | Module |  | a. |
| `_knownParams` | Module |  | a. |
| `_aliasAsked` | Module |  | a. |
| `_variantTests` | Module |  | a. |
| `_payloadAccesses` | Module |  | a. |
| `_rewrites` | Module |  | a. |
| `_variantInits` | Module |  | a. |
| `_decidedIfs` | Module |  | a. |
| `_reparsedOwners` | Module |  | key and owner both belong to the same function (same module), unless the owner is itself a fresh default (then |
| `ReparsedRoots` | Program | yes | a for the round roots (410/431/460/702/740); b for the expansion roots (578) |
| `NoCaptures` | Constant |  | n/a (constant; neither module- nor program-owned data; nothing to drop or recompute). |

## Writes across a module's border

Every place where the check of one module writes into an entry that belongs to another, or into
state every module shares. File names are relative to `src/Lyric.Frontend/Sema/`; `TC` is
`TypeChecker`, `TR` `TypeResult`.

1. **Conformances and blocks (the registry).** `CheckExtensionBlocks` (`TypeChecker.Declarations.cs:507`)
   checks the `extend` block of module N for a type of module M with `_currentModule = block.Module`, and from
   there writes, about M's type: `_conformanceImpls` and `_witnessArguments` (`TypeChecker.Conformance.cs:505, 529, 535`),
   `_witnessWordsSaid` (`:619`), and queues `_inheritedDefaults` (`:488`; for shape blocks `TypeChecker.Declarations.cs:751`).
   Associated-type answers go to `_assocAnswers` from the loop over all blocks (`TypeChecker.Generics.cs:277-296`; writes at
   `:600, 608, 620, 626`) and from the delegated-closeable fixpoint run with `_currentModule = null` (`:320, 329`).
   `_blockAnswers` follows the program-wide block order ("the first block that reaches the type").
2. **`_blockConformances` is demand-driven.** `Satisfies` (`TypeChecker.Generics.cs:1231, 1297`) records the answer
   wherever the question is asked, in any module's check and **after the check, from the lowering** through the
   `SatisfiesAt` delegate (`Ir/Lowering/FunctionLowerer.cs:2081, 7004`). The table is not finished when the checker is.
3. **Inherited default bodies (`ExpandMetaDefaults`).** The post pass (`TypeChecker.cs:403`, `TypeChecker.Meta.cs:557-578`) re-parses an interface
   default of module B for each conformer in module A and checks the copy with `_currentModule` = the conformer's
   module (or B's, for `@SeesConformer`). Every node-keyed table of `TypeResult` receives entries keyed on those fresh
   nodes (they are in no module's AST; they are listed in `ReparsedRoots`), plus `_expansions` (`:577`, keyed by the pair
   (member of B, conformer of A)) and `_metaFrom` (`TypeChecker.Calls.cs:817`), `_quoteModule` (`:567`).
4. **A signature of another module resolved at the call.** `FnTypeOf` (`TypeChecker.Expressions.cs:508-517`) resolves the
   type nodes of the callee's signature, B's, when A's call is checked: `_reportedThrows` (`TypeChecker.TypeResolution.cs:199`),
   `_writtenSets` (`:188, 206`), `_whoseAsked` (`:218`), `_checkedSets` and `BindRef` into **`_refs`** for B's `throws` node
   (`TypeChecker.Errors.cs:82, 100`). The first module to ask wins, because `_checkedSets` gates the `BindRef`.
5. **Aliases.** `_cyclic` (`TypeChecker.TypeResolution.cs:274`) takes an alias declared in B while A is checked and reports at B's span.
6. **The C header.** `@Export` in A pulls the layout types of B into the header: `_headerTypes`, `_headerTypesDone`,
   `CHeaderTypes` (`TypeChecker.Ffi.cs:539-575`); `_exportSymbols` is whole-program uniqueness.
7. **`_askedInterfaces`** (`TypeChecker.Expressions.cs:600`, consumed in `RecordAskedConformances`, `:625`): interfaces from type tests of
   every module are combined with the expression types of every module after the module loop.
8. **Registry edits.** `ProbeImplicitBlocks` (`TypeChecker.Declarations.cs:388-400`, before the module loop) checks implicit blocks and
   `Extensions.Withdraw`s some (`:382, 398`): the registry in `Compilation` is changed, and what the probe wrote into
   node-keyed tables stays even for a withdrawn block.
9. **After the checker.** `ExceptionAnalyzer.RecordEntryThrows` (`ExceptionAnalyzer.cs:574` into `TypeResult.cs:578`) writes the entry
   module's `main`.

Not a write across: a **generic body is checked once, in its own module**; an instantiation does not re-check it, so no
entry about B's nodes appears while A is checked (`_typeArguments`, `_implicitInstances`, `_constraintInstances` hold
A's call nodes). Macros are expanded before the checker runs. A cached standard library enters as a `_parent`
`TypeResult` that is read, never written.

Reads across the border (no write, but the dependency a recheck must know): `_globals` and `_foldedConstants` of imported
modules (in initialization order); `_metaRounds`, `_knownFields`, `_knownVariants`, `_knownMembers`, `_knownParams`
(content from the asked type's declaration); `_aliasAsked`, `_patternAliases` (alias in B); `_chains`, `_givenBeside`, `_worldBlocks`,
`_blockTargets`, `_aliasBodies` (caches over all blocks or all ASTs, filled once, never refreshed).

## Not classified, and unclear

- The checker's single-value fields (several dozen: core symbols such as `_error`, `_task`, `_slice`; `_currentModule`, `_currentReturn`,
  `_depth`, `_probing`, …). They are set once or per function; none is a table.
- **Tables outside the two classes**: inventoried in "F2 step 0" below. `Compilation.Documentation` is a table but not a collection field.
- The three entries that were "unclear" (`_boundsChecked`, `_callees`, the owner of an implicit block) are decided in "F2 step 0" below.
- Readers were searched in `src/` only; a test may read a table the document calls checker-internal (`_typesTested`, `_knownPayloads`).
- The report of the spike that `PackageSeed.cs` points to could not be found in the repository, the issues or the notes folders; this
  document went by the code and by the commit that introduced `PackageSeed` (`069738bda`).

## F2 step 0: the tables outside the two classes, and the three open entries

Read in F2 step 0 (reading only, nothing was changed in the checker). The resolver's tables the checker writes into or reads
are classified in the same four classes and guarded by the same test (`CheckerTables.cs`, owners `Compilation`, `ExtensionRegistry`,
`ExtensionBlock`, `BindingResult`, `ModuleSymbol`, `SymbolTable`): **28 more rows, Module 15, Program 4, Cache 4, Constant 5.** The
test found five collections of `ExtensionBlock` that the first inventory did not know (they are per block, classed Module).

| Owner | Table | Class | Crosses | Writers → readers (who needs it) |
|---|---|---|---|---|
| `Compilation` | `_modules` | Program | | `AddModule`, `AttachCached` → everything; the order is an identity (`FirstOrDefault` lookups, `InitializationOrder`) |
| `Compilation` | `_asts`, `_loaded` | Module | | per module, at declaration; `AstOf` is read by lowering, `LoadedAstOf` by macros and the seeds |
| `Compilation` | `_native`, `_cached` | Module | | one flag per module |
| `Compilation` | `KnownLengths` | Constant | | set at construction (`LengthRound`), read by `ConstantLengths` |
| `Compilation` | `PendingLengths`, `ComputedConstants` | Program | | `ConstantLengths` → `LengthRound` and the check after the sites; a compilation with computed lengths takes no edit in place |
| `Compilation` | `ReadConstants` | Program | | `ConstantLengths` → the check after the sites |
| `Compilation` | `_preludeSources`, `_asked` | Cache | | lazy, once; stale if the prelude is attached after the first `Sees` call |
| `Compilation` | `DependencyTable` | Cache | | the modules each module's check reads; kept by an edit taken in place and made again for the modules it checked and those whose list holds one of them (`IncrementalCheck`) |
| `Compilation` | `PackageDependencies`, `KnownPackages`, `WellKnownModules`, `CancelledHome`, `PointerHome` | Constant | | |
| `ExtensionRegistry` | `_blocks` | Program | **yes** | `Resolver.cs:459` per module, `:213` for core on behalf of another module, `Withdraw` (`Declarations.cs:382, 398`) program-wide → about 80 readers incl. lowering (`TypeTable`, `InstanceTable`, `ModuleLowerer`, `GlobalTable`, `FunctionLowerer`) |
| `ExtensionRegistry` | `_withdrawn` | Program | | the implicit blocks a check took back; `Reinstate` puts those of the modules a check goes over back to be tried again, `RemoveFromExcept`/`RemoveFrom` drop a module's own when it is declared again |
| `ExtensionRegistry` | `_byTarget`, `_blockOf`, `_onType`, `_ofDecl`, `_blanket`, `_wide` | Cache | | `BuildIndex` clears and refills them after every `Add`; `Withdraw` takes its block out of them |
| `ExtensionBlock` | `FixationBindings`, `OpenParameters`, `UnboundParameters`, `Generics`, `Methods` | Module | | per block; set at `Declarations.cs:846-855, 887-890, 922-928` while the block's module is current |
| `BindingResult` | `_bindings` | Module | | `Resolver.cs:520,521,1032,1240,1242`, `TypeResolution.cs:97`; keys are nodes of the module being resolved or checked; `_parent` is the cached std result. Read by lowering (`TypeTable` 7, `ModuleLowerer` 3) |
| `BindingResult` | `_qualifiers` | Module | | keyed by file; the one writer that looked foreign, `MacroExpander.cs:131`, takes the file of the macro's user, so it does not cross. Read by `WarningAnalyzer` and the editor, not by lowering |
| `BindingResult` | `_synthesizedInterfaces` | Module | | `Resolver.cs:1024` → editor only |
| `ModuleSymbol` | `Members` (a `SymbolTable`: `_byName`, `_ordered`, `_overloads`) | Module | | `DeclareTop` and `DeclareImport` write only the module's own table; an import copies a reference into the importer's table and never writes the target's. Read by lowering (about 55 sites) |
| `ModuleSymbol` | `Path` | Constant | | constructor |

`Compilation.Documentation` (a `DocumentationTable`) is a table too and spans modules (`Resolver.cs:415` records an entry for a replaced
declaration; `Absorb`); it is Program and read by the editor only. It is not a collection field, so the guard test does not see it.

**What this adds to the picture.** The Program class is now nine tables, not five-plus-ten: `_modules`, `_cachedInlineArrayLengths`,
`InlineArrayBlocks`, `_blocks` and the documentation, besides the registries of F1. Two of them cross for a structural reason:

- *The inline-array blocks.* `T[N]` written in module A makes a block that is owned by `std.core`. Its owner (`block.Module`) is `core`;
  its demander is A. An origin that names only the owner would keep the block when A is dropped, which is right (another module may need
  the same length), and would lose that A asked for it. The block must carry its owner and the registry no demander: a block that nobody
  asks for any more is harmless, since lengths are only ever added.
- *`Withdraw`.* Probing the implicit blocks (`ProbeImplicitBlocks`, `Declarations.cs:373-403`) deletes a block from the program-wide list and
  rebuilds both indexes. It is a program-wide pass that runs before the module loop (`TypeChecker.cs:374` against `:383`) and iterates to a
  fixpoint, because one type's rendering reads another's (`:370-371`): a struct in B that derives `Debug` over a field of a type in A is
  kept or withdrawn depending on A's block. It cannot run per module.

### The three entries that were open

1. **`_boundsChecked` is Module** (it was classed Cache). The key is the `TypeNode` of the written use (`TypeResolution.cs:293-295, 400-402`), and a node
   belongs to exactly one module's tree (the synthesized blocks are parsed into the declaring module's own tree). The only readers are
   the two `Contains` guards on the same two writes, so another module cannot reach an entry. The entry is made only when the check was clean or
   its report was audible (`|| !_de.IsMuted`); losing it makes the bounds check run again and a diagnostic repeat, never be lost. When a module
   is rechecked its entries are to be dropped with the module (a stale entry would silence a diagnostic that should come again), which is what "Module"
   means here. One caution for the container: `ExpandAlias` (`:283`) resolves an alias body declared in module B while A is checked. The write goes to the *use's* node, which is A's, so the entry is filed by the node's file, not by `_currentModule`; only that rule survives a lazy resolution of B's own nodes during A's check. Generic alias bodies are excluded by `AliasBodies`.
2. **`_callees` is Module, with a global post pass.** One writer (`Calls.cs:816`, while a call is checked), one reader (`CheckInlineFunctions`,
   `Calls.cs:1679-1685`, called once from `TypeChecker.cs:405`), nothing outside the checker reads it. A cached module is not checked
   (`TypeChecker.cs:363, 385`; `Calls.cs:1689`) and `OwnReferences` excludes the cached parent's references, so cached modules contribute no entry and need none. The
   join walks all of `OwnReferences` against the one set: with a set per module the lookup must go to the set of the module that owns the
   reference's node, or SEM0183 would be reported for every call whose callee is in another container. It also has to run after
   `CheckExtensionBlocks` (`:400`), which checks bodies of extension blocks after the module loop.
3. **The owner of an implicit block is `block.Module`, and it is always the module that declares the type.** `Resolver.Synthesize` (`Resolver.cs:357-400`)
   builds the blocks of *one* declaration from that declaration's own interface list and declares them into that same module; a `derive` in
   A for a type of B does not occur (an `extend` of B's type in A is a written block). `block.Module` is set at the block's constructor
   (`Resolver.cs:422-460`). The one block family with a foreign demander is the inline-array one above, owned by `core`. So the
   origin of an implicit block needs no new field. Its *survival* is decided by a program-wide pass (the fixpoint above), and the registry
   has to treat that as a program fact, not as the module's.

### Do the numbers of `ComptimeSites` reach the generated C?

**No.** The index is the position in `TypeResult.ComptimeSites` (`SiteList`, `TypeResult.cs:1059-1080`: a list plus a reference-keyed dictionary;
`Add` is a no-op for a known site), written only at `TypeChecker.Meta.cs:237` in the order the checker meets a site, one counter for the program. It
is used as a key between the checker, the hoisting pass and the evaluator:

- `ModuleLowerer.cs:386-400` makes a hoisting function per site and names it `<comptime:i>` (`ComptimeTable.cs:26`); the evaluator finds it by
  `EndsWith("<comptime:i>")` (`ComptimeEvaluator.cs:43-62`) and stores `values[i]`;
- the real lowering asks `IndexOf(site)` and emits the *value* as a literal (`FunctionLowerer.cs:3181`, `EmitComptimeValue`): the C carries the value, never the index;
- the hoisted module goes to the interpreter (`optimize:false`, `Hoist = true`, `SourceCompiler.cs:386-388`), not to the emitter, so no name
  `<comptime:i>` becomes a C symbol (`CEmitter.FunctionName` would turn it into `lyr__<comptime_i>` with a hash, but nothing sends it there);
- `GlobalInitializer.cs:43`, `InactiveUses.cs:30,36`, `SourceCompiler.cs:256, 324, 396, 409, 430, 724` and `TestRun.cs:274` use it only as an index.

What the order does change: the order in which comptime diagnostics are reported (`Evaluate` iterates in index order) and what a budget is spent on first.
What it must not do: leave the list partial between the hoisting pass and the real lowering; `IndexOf` would be -1 and `FunctionLowerer.cs:3186-3188`
throws a `Bug`. The std snapshot is safe because a child `TypeResult` copies the parent's sites (`TypeResult.cs:18-21`) and the two counts are compared
(`SourceCompiler.cs:256, 724`). So a per-module list concatenated in initialization order is allowed, provided the concatenation is one list for both passes.

**Counters that do reach the C, and what they depend on** (not checker order, but they decide whether F2 may change "the C is the same"):
the lambda name `{enclosing}.<lambda{_pending.Count}>` (`LambdaTable.cs:122`) and the built names `<{what}{_built.Count}>` (`LambdaTable.cs:53`) are numbered
in *lowering* order and become C symbols (`CEmitter.cs:415`); the function ids (`FunctionIds.cs:22`) order the emitted function list; the overload ordinal
(`InstanceTable.cs:105-112`) depends on declaration order inside a group; the string literal pool `lyr_lit{_literals.Count}` (`CEmitter.cs:3107`) is numbered in
emission order. All four follow module order and function order, which F2 does not touch; they are the reason that a byte comparison of the C is the
right gate for every F2 step, and that module order must stay what it is. `TypeResult.Quotes` is numbered in checker order and "the lowering numbers them for the
interpreter" (`TypeResult.cs:76-83`); how that number is used was not traced, and it is not known whether it reaches an output.

## F2 step 1: the origin of every entry of a program table

**What was built.** `TypeResult.Writing` is the module whose check is writing; the checker's `_currentModule` sets it where it sets itself. Each
program table notes the origin of an entry where it makes the entry (`ResultOrigins`, `OriginList<T>`): the ten tables of `TypeResult` that F1 called Program
(`ComptimeSites`, `Exports`, `CHeaderTypes`, `ReparsedRoots`, `_assocAnswers`, `_blockAnswers`, `_conformanceImpls`, `_blockConformances`, `_witnessArguments`,
`_expansions`) and four of the checker's own (`_inheritedDefaults`, `_askedInterfaces`, `_exportSymbols`, `_headerTypes`). Nothing reads an origin but the
tests. `TypeResult.OriginReport()` gives, per table, the number of entries and the origin of each; the two must agree. The node-keyed (Module) tables
are not changed: their origin is the file of the key, which the test below checks.

**What the tests say** (`ResultOriginsTests`; red once against a writer that did not note: `_conformanceImpls: 4 entries, 0 origins`):

- *Every entry has an origin that is a module of the compilation, and the origins add up to the table*, for a three-module program and for a program over
  the standard library with an `@Export` and a `@Layout(C)` type. The second program makes entries in all fourteen tables (the test asserts it, so a table
  the program does not reach cannot pass for free). Entries by origin over the standard library (the largest three origins of each):
  `ComptimeSites` 118 (`std.core` 115, `std.hash` 2, `main` 1); `ReparsedRoots` 143 (`std.core` 125, `std.math` 18); `_assocAnswers` 213 (`std.core` 123,
  `std.iter` 55, `std.collections` 23); `_conformanceImpls` 542 (`std.core` 406, `std.collections` 65, `std.iter` 45); `_inheritedDefaults` 186 (`std.core` 132,
  `std.iter` 28, `std.hash` 11, `main` 2); `_expansions` 18 (all `std.math`); `_blockAnswers` 4 and `_witnessArguments` 1 (`std.core`); `_askedInterfaces` 2 (`std.fmt`).
- *Every node-keyed Module table splits into the modules by file.* All 28 such tables that hold entries over the standard library resolve every key to
  a module, with one step the first inventory did not know: a file **made** for a derived block or a macro is not a module's file, so the key's module is that of the text it
  was made from (`SourceManager.OriginOf`, followed to a written file). Of the 19,519 entries of `_types`, 2,837 are in such files.

**What F1 had missed.**

1. *Entries written with no module current.* Two `_blockConformances` entries of the standard-library program are made while the checker has no current
   module: a pass after the module loop (`CheckExtensionBlocks` and the passes after it run with `_currentModule = null`), and the lowering asks the same
   question later (`SatisfiesAt`, `FunctionLowerer.cs:2081, 7004`), when nothing is current at all. The registry's blocks carry their module, so
   `NoteBlock` takes the block's module and counts the entry as a fallback (`ResultOrigins.FallbacksOf`). **An origin by the writer is not always
   available; for block-carrying entries the block's module is the second source, and it is the one to remove by.**
2. *Expansions are filed in one module and made by another.* A default that walks the fields of `Self` is parsed again for each conformer; its
   nodes stand in the file of the default's module and belong to the conformer's. Their owner is the asker, found by the root they hang from
   (`ReparsedRoots`), not by file: filed by file they would be dropped with the default's module and left stale for the conformer's.
   *Correction (F2 step 2):* the first version of this item said that 921 node-keyed entries over the standard library were made by `std.math`
   for defaults of `std.core`. That was wrong: all 18 expansions of that program are of types of `std.core`; `std.math` was only the module that happened
   to be current when the origin was noted (`ExpandMetaDefaults` had restored it). The origin is now the conformer's, set where the expansion is recorded.
   The crossing is real where the conformer is in another module than the default, and the test now has such a program.
3. *Only these tables.* No other Module table of `TypeResult` has an entry whose file and asker differ; this was the question the F1 proposal
   (item 3) could only suspect.

**What it did not change.** The C and the diagnostics of the three measurement packages are byte-identical before and after (the table is in the report of the PR). The
conformance suite, run against the working tree, debug profile, with the pin at the merge of lyric-spec#458, is in the report too.

## F2 step 2: the tables of the checked code, a container a module

`TypeResult` keeps `_types`, `_refs` and `_typeArguments` (the first part) in one `ModuleTables` per module; `ModuleIndex` finds the container of a node. The public face of `TypeResult`
is unchanged, so lowering, analyzers and the editor do not change. The second part moved every other table of class Module there too: what is left in
`TypeResult` is the program's (the lists across modules, the `comptime` sites) and caches.

*Keys that are not nodes.* A table keyed by a symbol (`_globals`, `_boxed`, the `_known…` tables of a comptime round) is filed where the symbol is declared, one
keyed by a pair (`_delegations`) where the implementing type is declared; a symbol without a declaration goes to the container of no module. `_quoteModule` is
keyed by a `QuoteExpr`, a node.

*Routing.* A body parsed again belongs to the module that asked: the conformer's for an expansion, the module being checked for a round (that of the reparsed outer body
where there is one). Where that is another module than the file's, its nodes are registered when the body is parsed (`TypeChecker.Reparsed`), before anything is written
about them; otherwise the file leads there and nothing is kept (registering every reparsed node made 358,942 entries on the large package). Every other node
goes by its file, a synthesized file followed to the file it was made from, the answer remembered per file. Nothing is registered after a write, so a node never
changes container. A node of no module (no file) is in the container of no module.

*Order.* A walk over a whole table (`AllTypes`, `ExpressionTypes`, `OwnReferences`, `AllReferences`, `AllPatternAliases`, `AllLocalImportBindings`) takes the containers in the compilation's module order and each in
the order of writing (`ModuleContainersTests`).

*The map of reparsed nodes* lives and dies with the `TypeResult`; a result is written by one check and a language server builds a new one for the next, with the old one as
a parent that is read only. Nothing grows across runs.

## F2 step 3: the program's tables give a module's entries back

`TypeResult.RemoveFrom(module)` takes a module out of a result so that it can be checked again: its container, its nodes in the map of
reparsed bodies, and of the program's tables the entries described below. `ExtensionRegistry.RemoveFrom(module)` does the same for the
blocks. Nothing in the compiler calls either yet; the recheck after a change will.

*Askers.* Each entry of a program table of the result carries the modules that asked for it, the one that made it first. Entries recorded
once however often they are asked for (block conformances, witness arguments, conformance implementations, expansions, the header's
types) gain an asker each time another module asks. An entry goes when no asker is left, or when it names a declaration of the removed
module (a symbol, a block or a node of it), whoever else asked. The lowering asks with no module current and adds no asker.

*The header's types* are now written by every exporting module and kept once, by name, so that each is an asker of the ones its exports
name. The order of first appearance is what it was. `_headerTypes` in the checker is therefore a cache of one module.

*What stays for the recheck to decide.*

- The order of `ComptimeSites`, `Exports`, `CHeaderTypes` and `ReparsedRoots` after a recheck: what stays keeps its order, what the
  rechecked module makes again is appended. A fresh check would have it in the module's place. The proposal below keeps the lists per
  module; that is to be done with the recheck, where the equality with a fresh check is tested.
- `_blockConformances` stays a table of the program and is not moved to the caches: the lowering reads it, and could not rebuild it
  without the checker.
- A module that only imports the removed one can hold types that name its declarations (a `List` of one of them). Which modules are
  removed together is the recheck's question; it removes the importers whose answer may change.
- The checker's own program tables (`_inheritedDefaults`, `_askedInterfaces`, `_exportSymbols`) live as long as one check. A recheck of one
  module has to fill `_exportSymbols` from `Exports`, or two modules could export one C symbol.

## F2 step 4a: a checker given a set of modules

`TypeChecker` takes an optional set of modules (`scope`); without one it checks every module that is not cached, as before. With one, the
program-wide passes of `Check` visit only what lies in the set: the globals and declarations of each module, the bounds and answers of
associated types (of types and of blocks), the conformance words of blocks, the method and static sets, the body checks of blocks, the
inline functions and the flow analysis. A block is checked when it is not cached and its module is in the set.

*What a pass reads of the rest.* The coherence pass compares a block of the set with every other block, and reports only where one of
the two is in the set, as it already did for a cached block: a module out of the set counts as one already answered. The inline check builds
its call graph from every module's inline functions, since a cycle may run through a module out of the set, and says what it finds only
in files of the set.

*What is not scoped, and why.* The asked conformances read every expression type of the result against the interfaces asked, a program
table of the checker; they are filled from the result in 4b. The probe of implicit blocks and the expansion of inherited defaults are
filtered by the module of the block and of the conformer. The flow analysis and the first loop of the inline check read the result's
references: in a fresh result a module out of the set has none, so a test of them needs a result that is carried on (4b).

## F2 step 4b: a checker that goes on with a result

`TypeChecker` takes `continuing`, a result that has had modules taken out (`RemoveFrom`); with `scope` the modules to check again it
checks those, writes into the same result and leaves the rest of it as it is. The proof is `CheckAgainTests`: for each module of nine small
programs (an `extend` block in a module that owns neither the type nor the interface, a generic instanced in two modules, two modules that
export over one header type, a default of an interface taken in another module, a default that walks the conformer's fields, `comptime`
sites, derived conformances, a type test asking about an interface, and a module that only imports) the program is checked, the module is
taken out, checked again, and the program is lowered to C. The C is the C of the whole check byte for byte; so are the four ordered lists
and the size of every program table at the end of the check (the lowering asks again what it needs, so the C alone cannot say that a table
lost an entry).

*What a result now holds that the checker used to.* Three tables of the checker were program tables in all but place: the defaults a
conformer takes (`InheritedDefaults`), the interfaces a type test asks about (`AskedInterfaces`) and the C symbols the exports claimed
(`ExportSymbols`). They are lists of the result with askers; the checker's dictionary of symbols is built from the last one when it goes on.

*Order.* A list that is the program's order (`ComptimeSites`, `Exports`, `CHeaderTypes`, `ReparsedRoots`, and the three above) keeps, for each entry, the
pass of the check that made it (`Phase`). Taking a module out leaves a seat for each (asker, pass) at the place its first entry had; the entries
the module makes when it is checked again go back to those seats, and `Settle` lets the seats go when the run is over. Nothing is sorted: the
list is what a fresh check makes because every entry is put where that check put it. A module that had entries in two passes
(a `comptime` global in the first, a `comptime` in a body in the third) has a seat in each.

*Who asked.* Two passes wrote entries under whichever module the checker had last, which a recheck cannot take back: the expansion of an
inherited default (the conformer's, whichever module's names its check sees) and the asked conformances (the module whose expression has
the type). Both write under the module they are about now. The asked conformances ask the types of the modules of the run against every
interface asked, and the types of the others against the interfaces a module of the run asked.

*The seats hold only if the entries stand together.* The invariant: in a fresh check the entries of one (first asker, pass) of a list stand
side by side. Then the module's entries taken out leave one gap, and the seat puts what the module writes again into that gap. In the pass
over the declarations that is so because the modules are checked one after the other. In the passes over the whole program (the
associated types and the probe, the extension blocks, the method and static sets, the asked conformances) it holds because they walk a list
that is grouped by module: the registry of extension blocks is filled module by module in the order of the modules, the explicit blocks and
the ones the compiler writes for a struct's header together (the resolver declares both while it declares the module). The only blocks that
come apart are the ones for inline arrays: they are written for `std.core` after all modules, so `std.core`'s own entries would stand in two
places. `std.core` is the loaded library and is never taken out; should a caller do it, the counter below says so.
`OriginList.RemoveFrom` and `SiteList.RemoveFrom` check the invariant: if the entries a (first asker, pass) took out do not stand side by
side (something that stays lies between the first and the last, or there is a gap), `TypeResult.SeatBreaks` counts up. The proof tests
require it to be `0`, so a violation is shown at once and not first as a difference in the C. Two modules taken out one after the other
keep their seats: the seat of the first is moved by what the second takes out.
The proof has no program in which a module's blocks are apart (one with two `extend` blocks and a block of another module between them
cannot be written: the resolver registers a module's blocks together); `apart` holds a module with an explicit block and one for a header
conformance, with a second module's blocks after them, and `Two_modules_taken_out_together…` takes two modules out at once.

*What `RemoveFrom` takes.* What no module but this one asked for. An entry that only names a declaration of the module and that another
module asked for stays: the module's own recheck cannot make it again, and for a module that is checked again with the same
declarations it is still right. `RemoveFrom(module, withWhatNamesIt: true)` takes those too, for a module whose declarations are made again;
the modules that asked for them are then to be checked again with it (which modules those are is F3's to say).

*Inline reports.* SEM0181, SEM0182 and SEM0184 are made only at original nodes of a module's own declarations (the list of inline
functions comes from the module's syntax tree, and the walk goes over those bodies), never at a node that was parsed again for another
module (a meta default's expansion, `RegisterReparsed`). A module is one file, so the file decides which module a report belongs to
(`ChecksFile`). Should parsed-again bodies ever be walked there, the check has to ask the container of the node instead of its file.

*A default is set in place again with the module that writes it.* An expansion (a default of an interface set in place for a
conformer) is made from the default's text, and what it wrote about the nodes it made (the rewrite of an initializer over infos, the member
of a field read) lies in the container of the module the default is written in, because those nodes have no place of their own. So
`RemoveFrom` takes the expansions of the defaults the module writes, whoever asked for them, with their sites and parsed-again roots
(the ones that lie inside the default); the checker that goes on sets the default in place again for every conformer, because its module is
in the set (`ExpandMetaDefaults`). Before this, a recheck of such a module left the old expansions with their types gone, and the lowering
met an initializer without a type. The program that showed it is `building` in the proof test; the proof at whole packages found it first.

*Diagnostics have a home.* `DiagnosticEngine` keeps with each diagnostic the module whose check said it (the checker names it: the
module being written, `TypeResult.Writing`; the flow analysis and the program-wide passes name the module of the place they report
at). `TakeBack(module)` takes back what the module's check said, and what no module's check said (the parser's, the resolver's) and what
other modules said stays. A caller that takes a module out of a result takes its diagnostics back with it; the checker that goes on says them
again, and what comes out is what the whole check said (`DiagnosticHomeTests`, and the same comparison in the proof tests).
A diagnostic that two modules say at one place with one text is kept once (`Report` drops an equal one) and has both modules as homes,
so it goes only when neither says it any more; one said outside any module's check has no home to lose and stays. The order of the list
is not the order of the output: every render goes through `SortedSnapshot`, a total order (file, span, code, severity, message), so a
diagnostic made again by a recheck, which stands last in the list, is printed where the whole check printed it. The proof compares the
sorted lists. (An editor reading the list itself should sort too.)

*The proof at whole packages* (`PackageProofTests`): the program of the standard library, the `jsonserver` example, and the packages that
`LYRIC_PROOF_PACKAGES` names (`dir|program`, separated by `;`; the large package is run so and is not named anywhere). From each compile the
test takes the first module nobody imports, the one most imported, and the first with an `extend` block, and checks each taken out and
checked again, and the first two together: same C, same lists, same table sizes, same diagnostics, and `SeatBreaks` is `0`.

*Not shown.* A new interface asked in a module that is checked again, against the types of the other modules, is the second call of the asked
conformances; an unchanged recheck cannot reach it (the entries are the other modules' own), an edit does.

## What the earlier work already does

`PackageSeed` (the editor's answer for one module of a package) attaches the checked closure of a module's imports to a new
compilation as parents: the binding and type tables are shared as `_parent`, the registry's blocks are **filtered by the declaring
module** when attached, and the type tables' block-keyed entries of modules that are not attached are not answers there (an associated type
or a conformance another module's block gave). That is the Program class handled by filtering, for reads. `StdlibCache` does the same for
the standard library, validated by timestamp and length. F2 generalizes the first from "modules this module imports" to "every other module".

## Proposal for F2

**Containers.** One container per module holds that module's Module-class tables: the node-keyed ones of `TypeResult` (types, refs,
throws sets, patterns, lowering plans, meta tables, …) and the module's globals. Reads find the container by the node's file, since a
module is one file, with the freshly parsed default expansions (item 3) mapped to their owner explicitly, because their spans lie in
B's file. `TypeResult` keeps its public face (`TypeOf`, `RefOf`, …) and forwards, so lowering, the analyzers and the editor do not change in
this step. The checker's own working state (the 39 caches) stays in the `TypeChecker` instance, which is made new for each run; what it
needs from earlier runs it takes from the containers, not from its own tables.

**The program's registry.** The Program tables become one registry whose every entry carries its **origin**: the module whose
check wrote it (`_currentModule` at the write, the block's module for block entries; for an expansion both modules). Removing a module removes
the entries with that origin, and the ones whose origin list names it. Order-identity lists (`ComptimeSites`, `Exports`, `CHeaderTypes`) are
kept per module and concatenated in initialization order when read. `_exportSymbols` and `_headerTypes` are derived from that
concatenation instead of being kept. `_blockConformances` is a cache in disguise, written by lowering: it moves to the cache class
and is rebuilt on demand rather than carried across a recheck.

**How an entry carries its module.** As a field of the entry for registry tables, and by file for node-keyed ones. A module that
other modules wrote into (item 4: the `throws` node of B bound by A's check) is repaired at the source: the `BindRef` is made where B's
signature is resolved (during B's own check), and the checker-local `_checkedSets` gate, which today makes "the first asker wins", is
replaced by a test on the result.

**Order of work.**
1. *(Done in F2 step 1, see above.)* Origin tracking with no change of reads: the program tables record the writer's module (or the block's, or the asker for expansions); a test
   checks that every entry has an origin and that the sum over modules equals the whole.
2. The Module tables move behind the container façade, one table family at a time (expressions and references first, since
   most of the rest hangs on them), with the whole conformance suite and bytewise equal C after each family.
3. The registry: blocks, answers, impls and witnesses with origins and `RemoveFrom(module)`; then the three ordered lists.
4. Make the "said once" sets and the lazily built caches per run, and give the report-once diagnostics a defined home (the
   `Diagnostics` of the module that owns the position), since a recheck must be able to say them again.
5. Only then a test that checks one module alone in a program (drop, check again, compare with a fresh whole check) — that test is F6's
   seed, and is the proof that F2 is complete.

**Risks.**
- The inherited defaults (item 3) tie two modules in both directions: a change in B's default body changes every conformer's copy in
  other modules, and B's file does not import them. The reverse dependency has to be stored in the registry (expansion → both origins).
  This is the likeliest place for a stale answer.
- `_blockConformances` and lowering: anything the lowering asks the checker after the check changes the result after F2's snapshot.
- Add-only sets and tables (`_indexed`, `_boxed`, `_inlineLambdas`, the implicit-block probe's leftovers) cannot unset a stale entry; a module's
  entries must be removed before it is checked again, not overwritten.
- Report-once state is behaviour: today a dropped diagnostic is never said again (`_reportedThrows`, `_cyclic`, `_witnessWordsSaid`).
- Entry numbering: `ComptimeSites` are numbered across the program in discovery order. The numbers do not reach the C (see F2 step 0), but the list must
  stay one list for the hoisting pass and the real lowering; a per-module list concatenated in initialization order is allowed.
- The resolver's registries (F2 step 0) hold the structural crossings: inline-array blocks owned by `core` and demanded by every module, and `Withdraw`, a program-wide fixpoint.

**Alternatives.**
- *A journal instead of containers*: keep the global dictionaries; every writer also appends its key to the current module's journal; removing a
  module deletes by journal. The smallest change (no reader moves), exact for Module tables, but no separate object to hand to another thread, to
  fingerprint (F3) or to serialize (strand B), and the journal costs memory in proportion to the result.
- *A new checker per module over parents*, as `PackageSeed` does: check a module with the results of the modules it imports as `_parent`. Fits the
  existing mechanism, but chains of 160 parents make every read slow, it cannot see a module that is not imported (blocks, conformances: the Program class), and a cycle of
  conformances between modules has no order.
- *Queries (the Salsa model)*: decided against (11 E1); the inventory supports that decision, since 65 of 77 result tables are keyed by nodes and are rebuilt by
  re-walking a module's body, and what is global is a few registries, not many cross-referencing queries.

**For F3 (the fingerprint of a module).** Cut it so that it names what a module's result depends on (its text, the fingerprints of what it imports, the registry entries it reads) and not the checker's working state, so that lowering and the C emission, which cost almost as much as checking (F0 measurement), can use the same fingerprint as their cache key. The lowering reads the program tables (`_blocks`, `InlineArrayBlocks`, the instance numbering) that F2 gives an origin, so the fingerprint needs the origin lists to say which modules a result was built against.

Choice: containers with a façade, as in the strand's plan, started with the journal-like origin tracking of step 1, which costs little and
turns the "unclear" and "unverified" items above into tests before anything is moved.


## The fingerprint of a module (F3a)

`ModuleFingerprint.Of(module, binding, types, toolchain)` is a 128-bit hash over what an importer's check can depend on, read from the
module's declarations and the resolver's binding: functions (name, `mut`, `static`, `inline`, generics with constraints, parameters with their
types and defaults, result, `throws`, extern ABI, whether there is a body), structs and classes (head, interfaces, delegations, **every field,
private ones too**, non-private methods and statics), enums (variants and payloads in order, methods, statics), interfaces (non-helper members,
associated types, statics, `sealed`), aliases, `let`/`var` (the written type, else the type the checker found), `pub import`, attributes, and the
visibility word of each. Left out: bodies (so far; `inline` and `macro` bodies, generic bodies, `extend` blocks and the values of constants
come with F3b and F3c), comments and layout, `private` top-level declarations and private methods. A type is written by its module and its name
(`app.lib.P`), a type parameter by its name; the toolchain version is the first line of the hashed text. `FingerprintFactors` names the kinds,
so that a test can leave one out.

**Why private fields are in.** The fields of a type are read from outside wherever a derived property of the type is asked, and the
property depends on all of them: the places are `PayloadTypes`/`HoldsReference` (`[x] * n`, `LYR-SEM0136`), the conformance and delegation
checks (`TypeChecker.Conformance.cs` 353, 475), the containment and recursion check of generics (`Generics.cs` 318), the C layout and header
(`Ffi.cs` 331, 582), initializers and patterns over a foreign type (`Expressions.cs` 1277, 1468, 1516; `Match.cs` 690, 1077), and the test
that no field is hidden from the initializer (`HiddenField`, `Members.cs` 1249). Every one of them walks `Members` of the foreign
`TypeSymbol`, private fields included. Taking only the derived properties would mean tracking each of those walks; the fields are the
smaller and safer choice.

**What a module's check depends on is not its import list (for F4).** `TypeResult.ReferencedModules(module)` gives, from the module's container
of references (`Refs`: every name the check resolved, in declarations and bodies), the modules those symbols are declared in (an import binding
counts for its target's module, since it is its importer's own symbol). The tables already hold it: a module that is handed a type of `far`
by `mid` and uses a member of it has `far` in the set although it imports only `mid` (`ModuleFingerprintTests`). A module that only passes the
value on has not: it names nothing of the type. Whether that is enough (the checks that read a type's conformances or fields without naming
a symbol, as `==` on a value of that type does) is the open question F4 has to answer before it trusts the set; the safe form is the set plus
the modules of the types of every expression the module checked.

### What F3b adds: what acts without an import

- **Every `extend` and conformance block**, whatever its visibility word, with its target, interfaces, generics, associated types, every
  method's signature (private ones too: their names meet those of other blocks) and statics. **`ModuleFingerprint.Registry`** hashes the blocks
  of the whole registry, in no order, from the blocks themselves; the inline-array blocks that `T[n]` makes in the core module are in it, so the
  lengths in use are. A module that adds, takes out or changes a block changes the registry's fingerprint and not the fingerprint of a module
  that does not import it: F4's rule "the set of blocks changes, check everything" reads the registry, not the module (`ModuleFingerprintTests`).
- **Bodies the check of another module reads:** an `inline` function (set in place at the caller), a `macro` (run by the interpreter when its importer is
  read), an interface default that writes `comptime` code or that the checker found to build `Self` (each conformer expands its copy). An ordinary
  default's body and a method's body are not in.
- **The value of a `let`** is read by no check: the interpreter runs `comptime` sites when the program is lowered (`SourceCompiler`), and the check
  only reads types. So the value of a `let`, `pub` or not, is in the build fingerprint (F3c), not here. The one reader inside a check is a macro:
  the interpreter fills the globals of the macro's module and runs what the macro calls, so **a module that declares a macro is hashed whole**
  (its whole tree without positions, bodies and globals' values included). What a macro calls in *another* module is not followed: F4 has the
  set of dependencies for that (a macro module depends on what its body references).
- **A macro's module reads more than itself.** The interpreter that runs a macro runs what the macro calls, in whatever module. So the fingerprint of a
  module with a macro carries the whole tree of every module its references reach, over and over, the standard library apart (it cannot change in
  the course of a run) — `FingerprintFactors.MacroClosure`; the test has three modules and the control that leaves the factor out. The *user*
  of the macro does not carry it: it depends on the macro's module, whose fingerprint does.
- **The value of a `static let` is part of the interface.** A constant of a generic type is folded where it is read (`CheckConstantInitializer`), and
  whether a constant names itself through other constants (`LYR-SEM0169`) reads their initializers, which may stand in other modules. A module-level `let`
  has no such reader.
- **What the check does with a value, case by case** (read in the code, not in the tables):
  `comptime if` and `comptime for`: `RoundConstant` decides only literals and facts about a round's variable (a field's `isVar`, `index`, `name`, `hasDefault`;
  a variant's `index`, `name`, `value`; a member's `kind`; a type's kind and name; `attribute<A>(f)`): declarations, all in the fingerprint; no
  identifier is looked up for its value. `comptime assert`, other `comptime` expressions and the `@When` expressions: sites, evaluated by the interpreter
  *after* the check (`SourceCompiler`, the comptime stage), whose messages (a failed evaluation, the budget, `InactiveUses`) are said only when the
  check had no errors and the run is no completion query. `T[N]`: the length is an integer literal in the parser (`LYR-PAR0043`); a constant is a door.
  Attribute arguments: checked as a typed `comptime` struct (`SetAttributeValue`), value taken at lowering; `@Layout` and `@Export` read literal tokens and the
  words of their forms only (`Ffi.cs`). `AttributeValues.LiteralOf`, which does read a `let`, is called by the 4.x checker only.
  **What F4 takes from it:** the messages of the comptime stage are not the check's: they depend on the build fingerprint (every body and every `let` value that
  evaluation can reach), so a language server that shows them (it runs the stage with a tenth of the budget) has to run the stage again whenever a build
  fingerprint changed, and to take back the messages of the last run first.
- The structure of a body or an initializer is written by reflection over the node records (everything but the spans), so that a new kind of node
  cannot be one the fingerprint forgets.

## Appendix: the evidence, table by table

As produced by the readers of the code: where the table is declared, key and value, writers, readers, and the reasoning. The cross-module lines are collected above.

### TypeChecker

#### _noLength, _forwardedValues
- Declared: ValueParams, `List<...>`.
- Writers: `CheckValueArgument`. Readers: `ReportValuesThatAreNoLength`, at the end of `Check`.
- Class: c - working state of one check.
- Cross-module writes: none.

#### _askedForValue
- Declared: Assign:460, `HashSet<TypeSymbol>` (reference eq.)
- Key/Value: interface TypeSymbol currently being asked in `ConstraintWithin`/`ValueUsable`; no value.
- Writers: Assign:451 Add, Assign:456 Remove (try/finally).
- Readers: Assign:451 (the Add is the test).
- Class: c - recursion guard, always removed in `finally`, empty between calls.
- Cross-module writes: none (symbol may belong to another module, but the entry lives only for the duration of the call).

#### _callees
- Declared: Calls:1667, `HashSet<Expr>`
- Key/Value: the callee Expr node of every CallExpr checked (incl. synthesized callee nodes); no value.
- Writers: Calls:816 Add (in CheckCall, for the call being checked).
- Readers: Calls:1683 (CheckInlineFunctions, post pass: an OwnReferences node resolving to an `inline fn` that is not in `_callees` is "used as value", SEM0183).
- Class: a - key is a node of the code being checked and only written while checking it; consumer is a global post pass iterating `_result.OwnReferences`. Caveat: the post pass needs the set for ALL modules whose references it iterates, so incremental use needs this per-module state kept (not dropped) for unchanged modules, or the reader restricted to the re-checked module's nodes.
- Cross-module writes: none.

#### _witnessWordsSaid
- Declared: Conf:641, `HashSet<Symbol>`
- Key/Value: the witness Symbol (FunctionSymbol or GlobalSymbol) whose visibility is narrower than the conformance (SEM0167 already said); no value.
- Writers: Conf:619 Add (in CheckWitnessWord; called Conf:507, 537, 581 from CheckTypeConformance).
- Readers: Conf:619 (the Add is the test).
- Class: c - report-once dedup for a diagnostic. Note it is written in the post pass `CheckExtensionBlocks` (Decl:507, `_currentModule = block.Module`) and also per type in CheckDecl (cs:645/656/694). The comment at Conf:617 says the same member may answer from two lists in different blocks, so one entry is shared across blocks/modules.
- Cross-module writes: CROSS-MODULE WRITE: Conf:619 - while checking an extend block of module A (Decl:507), the witness found by `CandidateMethods(implementer, module)` (Conf:316) may be a member of the implementer's own body in module B; the dedup entry is then keyed on B's symbol. (Dedup only: no semantic result, but the diagnostic is emitted for whichever conformance reaches it first.)

#### _globals
- Declared: cs:28, `Dictionary<GlobalSymbol, LyrType>`
- Key/Value: GlobalSymbol (module `let`, `static let` of a type/enum/interface/extend block) -> its settled type.
- Writers: Decl:148 (CheckStaticBinding, own type's/block's static), Decl:263 (CheckInterfaceStatic), cs:446 TryAdd (ComputeGlobals muted pre-pass, folded statics of generic types/enums/blocks of THIS module's decls), cs:493 (module `let`). All four reached only from `ComputeGlobals(module)` (cs:366), i.e. while `_currentModule = module` and with keys looked up in `module.Members`, `owner.Members`, `iface.Members`, `block.MethodScope` of declarations in that same module (`_comp.AstOf(module).Declarations`). Each write also does `_result.BindGlobal(gs, type)`.
- Readers: Decl:276 GlobalTypeOf (fallback `_result.TypeOfGlobal`), Expr:241 TypeOfGlobalReference (fallback `_result.TypeOfGlobal`, comment: attached/cached module settled its globals in the parent's table). Both are read from any module (cross-module READ, ordered by init order).
- Class: a - every key belongs to the module being computed and `_result` carries the same data for cached modules (the readers already fall back to it).
- Cross-module writes: none. (Extend block statics: the block's symbols belong to the module that declares the block, not the target type's module.)

#### _expanding
- Declared: cs:32, `HashSet<TypeSymbol>`
- Key/Value: alias TypeSymbol currently being expanded.
- Writers: TR:272 Add, TR:299 Remove (finally).
- Readers: TR:272.
- Class: c - recursion guard, empty between calls.
- Cross-module writes: none (transient).

#### _cyclic
- Declared: cs:33, `HashSet<TypeSymbol>`
- Key/Value: alias TypeSymbol already reported as cyclic (SEM0064).
- Writers: TR:274 Add (inside ExpandAlias when `_expanding.Add` fails).
- Readers: TR:274.
- Class: c - report-once dedup. The report is at `decl.Span` of the alias.
- Cross-module writes: CROSS-MODULE WRITE: TR:274 - a use of alias `X` (declared in module B) expanded while checking module A inserts B's alias into the set and emits the diagnostic at B's span; whichever module reaches the cycle first reports it.

#### _reportedThrows
- Declared: cs:37, `HashSet<TypeNode>`
- Key/Value: `ThrowingType` (a `T throws E` type node) whose misplaced throws (SEM0084) was reported.
- Writers: TR:199 Add (ResolveType case ThrowingType).
- Readers: TR:199.
- Class: c - report-once dedup. Entry persists, so a dropped-and-rechecked module would not re-emit the diagnostic unless the entry is dropped. Note the Add happens even when `_de` is muted (the report is then swallowed and later resolutions return Error silently).
- Cross-module writes: CROSS-MODULE WRITE: TR:199 - `FnTypeOf(f)` (Expr:508, resolves the declaration's parameter/return type nodes against `_comp.Builtins`) is called at every call site, so a call in module A resolves the signature type nodes of a function declared in module B and writes B's TypeNode into the set.

#### _written

Written by `CheckAssign` for a plain `=` — the target and every member and element on the way to it — and read by `RequireUnsafeUnionRead`: a union field that is only written needs no `unsafe`. Nodes of the code being checked.

#### _argumentMarks

- Class: c.
- Writers: `CheckCall` adds every `&x` among a call's arguments.
- Readers: `CheckUnary` and `CheckAddress`, while those arguments are checked, to tell an argument from an `&x` that stands elsewhere.
- Cross-module writes: none; the nodes are those of the code being checked.

#### _operatorTarget
- Declared: cs:49, `Dictionary<MemberExpr, (LyrType Type, Symbol Symbol)>`
- Key/Value: synthesized MemberExpr (operator/`new`/for-in/using-close desugar) -> chosen member's FnType and symbol.
- Writers: Calls:730 (default-call/qualified desugar), Operators:465 (binary operator desugar), Stmt:742 (using-let close). All write the member node created for the expression being checked.
- Readers: Members:23 (member lookup consults the pre-made choice), Calls:742 (`ContainsKey`, skips overload selection).
- Class: c - hand-off from desugar to the immediately following `CheckExpr(meant)`; keys are freshly created nodes (belong to no module), entry is never read again after that expression is checked.
- Cross-module writes: none (value may mention another module's symbol, key is local).

#### _typedReceiver
- Declared: cs:58, `HashSet<MemberExpr>`
- Key/Value: synthesized MemberExpr whose receiver is already typed; no value.
- Writers: Calls:524 (`Type(...)` factory), Calls:729, Operators:279 and :466, Stmt:706 (for-in iterator member), Stmt:741.
- Readers: Members:19.
- Class: c - same hand-off pattern as `_operatorTarget`; fresh nodes.
- Cross-module writes: none.

#### _givenTypeArgument
- Declared: Operators, beside `DesugarToFreeCall`, `Dictionary<CallExpr, LyrType>`
- Key/Value: a call the compiler wrote -> the type argument it is given instead of inferring it.
- Writers: `DesugarToFreeCall`, right before `CheckExpr(call)`.
- Readers: the inference of that call's type arguments (Calls).
- Class: c - hand-off from a desugar to the check of the node it made; the key is a fresh node, never read after that call is checked.
- Cross-module writes: none.

#### _calleePosition
- Declared: cs:63, `HashSet<MemberExpr>`
- Key/Value: MemberExpr in callee position (written or synthesized); no value.
- Writers: Calls:573 (CheckTargetOfCall, the callee being checked), Expr:1666 (RefuseMemberWithArguments, fresh node).
- Readers: Expr:167, Members:52, 73, 110, 123, 142, 283, 375.
- Class: c - per-node mark set immediately before `CheckExpr(callee)` and consulted during that check. Keys that are written AST nodes of the checked module would also satisfy (a), but the content is never used across checks.
- Cross-module writes: none.

#### _callOfCallee
- Declared: cs:67, `Dictionary<MemberExpr, (CallExpr Call, SymbolTable Scope)>`
- Key/Value: member callee -> the enclosing call and its scope.
- Writers: Calls:622 (indexer assignment at the top of CheckCall).
- Readers: Members:632 (resolving `T.from(x)` through two bounds of one generic interface: re-checks the call's arguments muted).
- Class: c - lookup context for the current call; read only while the callee is being checked. Holds a SymbolTable reference forever (memory only).
- Cross-module writes: none.

#### _askable
- Declared: cs:91, `HashSet<LocalSymbol>` (field is reassigned, not readonly)
- Key/Value: clause-binding LocalSymbols of catch clauses currently being checked.
- Writers: Err:222 Add / Err:224 Remove (CheckClauses around the clause body); Calls:1472 save, Calls:1480 `new`, Calls:1551/1660 restore (lambda entry/exit).
- Readers: Members:270 (AskedBinding).
- Class: c - lexically scoped stack-like state.
- Cross-module writes: none.

#### _yieldInference
- Declared: cs:130, `List<LyrType>?`
- Key/Value: list collecting the yield types of a generator lambda being inferred; null otherwise.
- Writers: Calls:1771 save, Calls:1775 set, Calls:1781 restore.
- Readers: Stmt:397, 404.
- Class: c - per-lambda working state.
- Cross-module writes: none.

#### _returnInference
- Declared: cs:135, `List<LyrType>?`
- Key/Value: list collecting return types of a block lambda being inferred.
- Writers: Calls:1469 save, 1484 null, 1548 restore, 1615 set, 1619 null, 1657 restore, 1776 set.
- Readers: Stmt:362.
- Class: c - per-lambda working state.
- Cross-module writes: none.

#### _narrowed
- Declared: cs:138, `Dictionary<Symbol, LyrType>`
- Key/Value: local/param Symbol -> the type it is narrowed to inside a proven non-null region.
- Writers: Stmt:24 (fresh per function body), 95 (restore), 129/296-297, 796-825 (if/else merge), 854/957-959 (snapshots), 944 (facts), 825 `[symbol] = type`; Match:22-48 (snapshot/restore); Operators:110 snapshot, Operators:1067 `Remove` (reassignment); all in function bodies being checked.
- Readers: Expr:305 (identifier type lookup), Stmt:296 ContainsKey, snapshots copy it.
- Class: c - flow-sensitive per-function state, reset at every function body (Stmt:24).
- Cross-module writes: none.

#### _loops
- Declared: cs:310, `List<LoopContext>`
- Key/Value: stack of enclosing loop contexts of the current function.
- Writers: Stmt:863 Add, Stmt:865 RemoveAt (finally); Calls:1470/1478/1549/1658 swap per lambda.
- Readers: Stmt:420, 432, 869, 874-875.
- Class: c - per-function stack.
- Cross-module writes: none.

#### _sees
- Declared: cs, `Dictionary<(ModuleSymbol From, ModuleSymbol To), bool>` (readonly)
- Key/Value: the module being checked and one it may see -> whether its own imports bring it (`Compilation.Sees`).
- Writers: cs `Sees`, asked by both `Reaches`, only where no local import is active.
- Readers: the same.
- Class: c - a memo. An edit that changes an import is checked by a new checker (`IncrementalCheck`), which starts without it.
- Cross-module writes: none.

#### _activeLocalImports
- Declared: cs:319, `List<ModuleSymbol>` (readonly)
- Key/Value: modules brought in by local `import` statements of the enclosing blocks (value = module list; no key).
- Writers: Stmt:316 AddRange (ImportStmt in a block), Stmt:147-148 RemoveRange (block exit; saved count at Stmt:130).
- Readers: cs:322, 325 (`Sees`, the visibility test), Stmt:130/147.
- Class: c - lexically scoped working state, emptied at block exit. (Same statement also writes `_result.RecordLocalImportModules`, which is the persistent record.)
- Cross-module writes: none (the imported module is only read).

#### _foldedConstants
- Declared: Decl:158, `Dictionary<GlobalSymbol, Expr>`
- Key/Value: GlobalSymbol of a constant of a generic type/enum/extend block (`perInstance`) -> its initializer Expr.
- Writers: Decl:171 (CheckConstantInitializer, called from CheckStaticBinding Decl:149 inside ComputeGlobals of the owner's module).
- Readers: Decl:241 (NamesItself: follows constants named by an initializer to find self-reference cycles; may follow into constants of imported modules, filled earlier because of init order).
- Class: a - written only for statics of the module being computed; read cross-module only in init order. Caveat: unlike `_globals` there is no fallback to `_result` for cached modules, so after a cached module the entry is simply missing (cycle detection through it silently skipped; an import cycle is impossible by RES0005, so harmless).
- Cross-module writes: none.

#### _whoseAsked
- Declared: Err:71, `HashSet<ThrowsClause>`
- Key/Value: ThrowsClause already reported by `LeavesOpenWhoseThrows` (SEM0165); no value.
- Writers: Err:62 Add.
- Readers: Err:62.
- Class: c - report-once dedup. Callers: TR:218 (function type being resolved), Stmt:75 (function declaration check), Calls:1532 (lambda).
- Cross-module writes: CROSS-MODULE WRITE (possible): TR:218 - a FunctionType node from module B's signature type resolved while checking module A (via `FnTypeOf` at a call) adds B's clause. For the Stmt:75 and Calls:1532 callers the clause belongs to the function/lambda being checked (own module).

#### _writtenSets
- Declared: Err:107, `Dictionary<ThrowingType, ThrowsClause>`
- Key/Value: written `T throws E1, E2` type node -> the ThrowsClause made from it (one clause object per node so `_checkedSets` dedups).
- Writers: TR:188 and TR:206 (ResolveType case ThrowingType, created on first resolution of that node).
- Readers: TR:187, 205 (same sites).
- Class: c - memo/identity cache; can be recreated (but then `_checkedSets` entries must go with it, since the clause object is the key there).
- Cross-module writes: CROSS-MODULE WRITE: TR:188/206 - same path as `_reportedThrows`: `FnTypeOf` of a function in module B called from module A resolves B's type nodes and creates entries keyed by B's node.

#### _checkedSets
- Declared: Err:110, `HashSet<ThrowsClause>`
- Key/Value: ThrowsClause whose diagnostics (SEM0030/0137) and `BindRef` already ran; no value.
- Writers: Err:82 Add (ResolveThrownSet).
- Readers: Err:82 (`report` flag).
- Class: c - report-once dedup. Also gates `_result.BindRef(node, named)` at Err:104, so it is not only about diagnostics: a clause resolved first under a mute would never get its refs bound.
- Cross-module writes: CROSS-MODULE WRITE: Err:82 - callers TR:189/207/221, Expr:539 (CoroutineThrowsOf from FnTypeOfInner), Calls:1464/1803. Through `FnTypeOf` the clause of a function declared in module B is added while checking A's call, and then `_result.BindRef(node, ...)` (Err:104) writes into B's node, with `scope` = `_comp.Builtins`.

#### _bareRefused
- Declared: Expr:416, `HashSet<Node>`
- Key/Value: IdentifierExpr found as a bare member name and refused (SEM0055); no value.
- Writers: Expr:421 Add (RefuseBare).
- Readers: Calls:743 (a call whose callee was refused does not go through overload selection).
- Class: c - hand-off within one call check.
- Cross-module writes: none.

#### _assigningArguments
- Declared: Calls, `Dictionary<Expr, Diagnostic>`
- Key/Value: the value of an argument written `name = value` and read as a named one (node identity) -> the message about the `=`.
- Writers: MeantAsNamed (add); the argument arrangement removes one it has said with another message.
- Readers: CheckCall, which reports and removes what is left.
- Class: c - hand-off within one call check, empty after it.
- Cross-module writes: none.

#### _typeBodies
- Declared: Expr:447, `Dictionary<SymbolTable, string>?` (lazy)
- Key/Value: type-body SymbolTable -> `'TypeName'` for diagnostics.
- Writers: Expr:455-458 (built once on first TypeBodyOf, from ALL `_comp.Modules` including cached ones).
- Readers: Expr:460 (TypeBodyOf, from MethodOwner for the SEM0055 message).
- Class: c - pure cache recomputable from `_comp.Modules`; never invalidated, so it goes stale if modules or types are added after the first read (relevant for an incremental/long-lived checker).
- Cross-module writes: none (one-shot whole-program build, program-scope cache).

#### _typeTests
- Declared: Expr:564, `Dictionary<TypeTestExpr, LyrType>`
- Key/Value: `x is T` node -> the resolved target type (only for valid targets).
- Writers: Expr:595 (CheckTypeTest, own node).
- Readers: Stmt:1073 (condition fact extraction for narrowing, same function body).
- Class: c - helper for narrowing within the same condition. Also passes the (a) test (keys are nodes of the checked module, written only while checking it).
- Cross-module writes: none.

#### _askedInterfaces
- Declared: Expr:600, `List<LyrType>` (de-duplicated with LyrType.Equal)
- Key/Value: interface types asked by any `is`/type-pattern test of the whole program (list; no key).
- Writers: Expr:639 (CheckTestTarget; reached from CheckTypeTest and type patterns).
- Readers: Expr:610, 625, 638 (RecordAskedConformances, post pass cs:406: for every type of every expression in `_result.ExpressionTypes` it calls `Satisfies(type, iface, asked)`, which records conformances for the lowering).
- Class: b - the consumer crosses modules: interfaces from tests in any module are combined with the expression types of ALL modules; an incremental run would have to redo it for the union (tests of module A x types of module B).
- Cross-module writes: none to this field itself; the post pass's `Satisfies` records conformances for types of module B because of a test in module A (cs:406 -> Expr:625).

#### _exportSymbols
- Declared: Ffi:415, `Dictionary<string, Span>` (ordinal)
- Key/Value: C symbol name -> span of the `@Export` that claimed it.
- Writers: Ffi:441 (CheckExport, reached from cs:630 for functions of the module being checked).
- Readers: Ffi:439 (duplicate-symbol test, SEM0099).
- Class: b - whole-program uniqueness of C symbols across modules; entries of a cached module are not loaded (only `_result.Exports` is consulted for the "already exported" function test at Ffi:427), so a re-check would need to seed it from `_result.Exports`.
- Cross-module writes: none (key is the symbol, claimed by the current module, but the table's meaning is global).

#### _headerTypes
- Declared: Ffi:579, `HashSet<TypeSymbol>`
- Key/Value: `@Layout` type already written to the C header; no value. Companion `_headerTypesDone` (not in my share) tracks completed ones.
- Writers: Ffi:539 Add (CHeaderType, called while declaring an export's C signature, CheckExport; also adds definitions to `_result.CHeaderTypes`, a program-wide list).
- Readers: Ffi:539 (the Add), Ffi:540 (with `_headerTypesDone`).
- Class: b - dedups program-wide header output; the entries are types that may live in other modules than the exporting function.
- Cross-module writes: CROSS-MODULE WRITE: Ffi:539 (+ `_result.CHeaderTypes.Add` at Ffi:545, 560, 575) - an `@Export` in module A whose signature names a `@Layout` struct/enum/interface declared in module B adds B's TypeSymbol and appends its header definition once for the whole program.

#### _headerTypesDone

- Class: Program — 

#### _delegatedCloseables
- Declared: TypeChecker.Generics.cs:306, List<(TypeSymbol Conformer, LyrType Instance, FieldSymbol Field, AssociatedTypeSymbol Member, Span At)>
- Key/Value: no key; queue of conformers (type symbol) that delegate `Closeable` to a field.
- Writers: Generics.cs:614 (`Add`, in BindAssociatedTypes(ts,...)); Generics.cs:331 (`Clear`).
- Readers: Generics.cs:311,314,325 (ResolveDelegatedCloseables, called at :296 right after the bind loops).
- Class: c — a work list filled and drained (Clear) inside the one program-wide BindAssociatedTypes() call; empty between phases, not a result. (Entries are about the conformer type's own module, written while visiting that module's types or a block; the resolution result goes to `_result.BindAssociated`, not this list.)
- Cross-module writes: none in this list itself. (Note: the line-614 path is also reached for blocks, Generics.cs:278-283, where `ts` = block.Target may be in another module than block.Module = `_currentModule`.)

#### _boundChecks
- Declared: Generics.cs:362, List<(AssociatedTypeSymbol Member, LyrType Answer, LyrType Conformer, Span At, string Who)>
- Key/Value: no key; queued "answer meets its bound" checks.
- Writers: Generics.cs:447 (BindBlockAnswers, per block), :601 and :609 (BindAssociatedTypes(ts,...)); Generics.cs:303 `Clear`.
- Readers: Generics.cs:301-302 (loop at the end of BindAssociatedTypes()).
- Class: c — transient phase queue, drained and cleared in the same method that fills it.
- Cross-module writes: none in the list (entry about conformer ts from block of another module possible via blocks loop, Generics.cs:278-283: `_currentModule = block.Module`, `target` = block.Target maybe in another module; the entry only queues a check, result is a diagnostic).

#### _worldBlocks
- Declared: Generics.cs:462, HashSet<ExtensionBlock>? (+ `_worldBlockCount` :463)
- Key/Value: set of all extend blocks of the compilation (`_comp.Extensions.Blocks`), reference equality.
- Writers: Generics.cs:472 (rebuilt when `Blocks.Count` differs from `_worldBlockCount`).
- Readers: Generics.cs:475 (BlockInWorld).
- Class: c — pure cache of `_comp.Extensions.Blocks`, rebuilt on count change (note: invalidated only by count, not content).
- Cross-module writes: none (spans all modules by construction; program-wide cache).

#### _answerProbes
- Declared: Generics.cs:479, HashSet<(AssociatedTypeSymbol, string)>
- Key/Value: (associated-type member, Display of concrete type) of a BlockAnswerFor question in flight.
- Writers: Generics.cs:487 (Add), :495 (Remove in finally).
- Readers: Generics.cs:487 (recursion guard).
- Class: c — "currently asking" re-entrancy guard, empty outside the call.
- Cross-module writes: none.

#### _chains
- Declared: Generics.cs:1261, Dictionary<TypeSymbol, HashSet<TypeSymbol>> (reference equality)
- Key/Value: interface symbol -> it plus its transitive parents (`Conformance.WithParents(iface, _binding)`).
- Writers: Generics.cs:1257 (indexer, only in ChainOf).
- Readers: Generics.cs:1256 (ChainOf), used by CouldGive (:1247-1251) and other callers of ChainOf.
- Class: c — memo of a pure function of the interface symbol and the interface/parent declarations ("worked out once per check"). Interface may live in any module; a change to an interface's parent list in module B would stale the entry.
- Cross-module writes: none (entry about interface of any module, but it is derived data; written while checking whichever module asks first — cache semantics only).

#### _blockProbes
- Declared: Generics.cs:1271, HashSet<(ExtensionBlock Block, string Type)>
- Key/Value: (block, Display(type)) being asked whether the block reaches the type.
- Writers: Generics.cs:1290 (Add), :1301 (Remove in finally).
- Readers: Generics.cs:1290 (recursion guard).
- Class: c — re-entrancy guard, empty outside BlockConforms.
- Cross-module writes: none.

#### _givenBeside
- Declared: Generics.cs:1312, Dictionary<ExtensionBlock, HashSet<TypeSymbol>> (reference equality)
- Key/Value: block -> parents of its shape that another block on the same shape gives.
- Writers: Generics.cs:1326 (indexer; the empty `given` set is stored first, then filled by the loop at ~:1333+ over `_comp.Extensions.Blocks`).
- Readers: Generics.cs:1324 (ParentsGivenBeside, itself called e.g. from Declarations.cs:~739 CheckBlockConformance and Generics conformance code).
- Class: c — memo; value depends on OTHER blocks of the whole compilation (`foreach other in _comp.Extensions.Blocks`), so not module-owned data; recomputable from blocks.
- Cross-module writes: none as a store; but the cached value of a block in module A is derived from blocks of all modules (stale if module B's blocks change).

#### _openReceivers
- Declared: Members.cs:1279, Dictionary<MemberExpr, (GenericParamSymbol[] Params, LyrType Receiver, string TypeName)>
- Key/Value: member-access AST node `Type.member` (callee of a call whose generic type was named without arguments) -> the receiver's still-open type parameters.
- Writers: Members.cs:55 (indexer, in member-expression check, while checking that very expression).
- Readers: Calls.cs:850 (TryGetValue on `call.Callee` when checking the call that directly follows). Never removed.
- Class: a (leaning c/transient) — key is an expression node of the code currently checked, written and read by the same call check; per-expression working state that survives only as garbage.
- Cross-module writes: none (the TypeName/params come from the other module's type, but the entry is keyed by the current module's node).

#### _metaPending
- Declared: Meta.cs:314, HashSet<LocalSymbol>
- Key/Value: loop variable of a comptime `for` over fields/variants/members/params whose rounds come later.
- Writers: Meta.cs:376, 681, 718, 1060 (Add); :381, :685, :722, :1068 (Remove).
- Readers: Meta.cs:208,209,367,507,523,542,767,964,1082,1186; Operators.cs:33 (`.Count > 0`); TypeResolution.cs:172.
- Class: c — scoped "currently inside the pending body" flag set (Add/Remove paired around the body check).
- Cross-module writes: none.

#### _metaAttributeCalls
- Declared: Meta.cs:318, List<CallExpr>
- Key/Value: call nodes of `std.meta.attribute/variantAttribute/memberAttribute/parameterAttribute`.
- Writers: Calls.cs:818 (Add, when checking that call).
- Readers: TypeChecker.cs:404 (post-pass loop `CheckFieldAttributeQuery`, after ExpandMetaDefaults). Never cleared.
- Class: a — each entry is a call node of the code being checked in the writing module, written only while checking that node; the consuming loop is a program-wide post pass (the loop for one module could be restricted to nodes of that module). Entries inside reparsed default expansions (ExpandMetaDefaults) are fresh nodes owned by the conformer expansion (see _inheritedDefaults).
- Cross-module writes: none for ordinary code; via ExpandMetaDefaults (post-pass, `_currentModule` = conformer.Home or iface.Home) a call node of a reparsed interface default (module B's source) is written while processing a conformer of module A's request — see _inheritedDefaults.

#### _metaPendingEver
- Declared: Meta.cs:321, HashSet<LocalSymbol>
- Key/Value: loop variables whose rounds came after the body was checked once (never shrinks).
- Writers: Meta.cs:377, 682, 719, 1061 (Add, together with _metaPending).
- Readers: Expressions.cs:576; Meta.cs:478 (CheckFieldAttributeQuery), :605 (RoundVariable).
- Class: a — keys are LocalSymbols declared in the function body being checked (loop var); written in that body's check; read by CheckFieldAttributeQuery (post pass) for the same local. (Locals belong to exactly one function/module.)
- Cross-module writes: none (same ExpandMetaDefaults caveat: locals of a reparsed interface default).

#### _roundOwner
- Declared: Meta.cs:324, Dictionary<LocalSymbol, LyrType>
- Key/Value: round variable (field/variant/member/param loop variable) -> the type it holds a field of.
- Writers: Meta.cs:405,426,454,697,735,997,1144 (indexer). Never removed.
- Readers: Expressions.cs:580,581; Meta.cs:514,515,530,687,724,760,1094,1193,1222,1223; TypeResolution.cs:167 (TryGetValue).
- Class: a — keyed by loop-variable LocalSymbols of the function being checked, written/read while checking that function's comptime loops (values may be types of other modules but the key is own).
- Cross-module writes: none (ExpandMetaDefaults caveat as above: locals of the reparsed copy of module B's default, checked on behalf of conformer in module A; these locals are fresh per expansion).

#### _inheritedDefaults
- Declared: Meta.cs:327, List<(TypeSymbol Iface, FunctionDecl Member, TypeSymbol Conformer, LyrType Self, Span At)>
- Key/Value: no key; queue of (interface default method, conformer) pairs.
- Writers: Conformance.cs:488 (CheckTypeConformance(implementer,...), conformer = `implementer`); Declarations.cs:751 (CheckBlockConformance, conformer = `TypeFacts.SymbolOf(shapeType)`). Never cleared.
- Readers: Meta.cs:557 (ExpandMetaDefaults, program-wide post pass); consumption writes `_result.SetExpansion(member, conformer, ...)` and `_result.ReparsedRoots.Add(fresh)` (Meta.cs:~577-578), checks the reparsed copy with `_currentModule = conformer.Home` or `iface.Home`.
- Class: b (queue is per-check-run but entries span modules) — Iface/Member belong to module B (interface), Conformer to module A, `At` to the entry; the consumer creates results keyed by (member of B, conformer of A). Could be a: re-checking conformer's module regenerates entries whose Conformer is in M, but entries of M's interfaces' defaults for conformers in other modules would also have to be redone.
- Cross-module writes: Declarations.cs:507 calls CheckTypeConformance(block.Target, ..., block.Module, ...) from CheckExtensionBlocks, so Conformance.cs:488 may add an entry whose Conformer (block.Target) lies in module B while checking module A's `extend` block. Likewise Declarations.cs:751 for shape blocks (builtin shape symbol). Entry content: (interface of any module, default fn of the interface's module, conformer).

#### _tokens
- Declared: Meta.cs:330, Dictionary<FileId, List<Token>>
- Key/Value: source file -> lexed token buffer.
- Writers: Meta.cs:593 (indexer, in Reparsed).
- Readers: Meta.cs:592 (TryGetValue in Reparsed; Reparsed is called from ReparsedLoop and ExpandMetaDefaults, Meta.cs:~551).
- Class: c — lazily lexed cache of file text (recomputable from `_comp.Sources`); keys can be files of any module (interface default's file) but data is derived.
- Cross-module writes: none as data (cache of other modules' files can be created while checking module A; harmless for correctness, must be invalidated if file text changes).

#### _contextless
- Declared: Statements.cs:103, List<ArrayLitExpr> (non-readonly, swapped per function)
- Key/Value: empty array literals with no element-type context.
- Writers: Statements.cs:25 (fresh list per CheckFunction, restored :91), Expressions.cs:1180 (Add), Statements.cs:384 (RemoveAll).
- Readers: Statements.cs:118 (JudgeContextless, at end of function :88 and at top level TypeChecker.cs:~403 for globals/constants).
- Class: c — per-function (or per-top-level unit) working list, judged when the unit is done; nothing outlives it except diagnostics.
- Cross-module writes: none. (The outer instance of the field at top level collects `[]` of whatever module is being checked between function bodies; judged in the final JudgeContextless(errorsAtStart) after all modules — a program-wide pending list for global initializers in all modules; unklar only whether it would be flushed per module; it is not.)

#### _unsafeOperations
- Declared: Statements.cs:169, List<int>
- Key/Value: stack, per enclosing `unsafe {}` block, count of memory operations.
- Writers: Statements.cs:139 (Add), :153 (RemoveAt), :261 (increments).
- Readers: Statements.cs:152, :261.
- Class: c — transient stack, balanced in CheckBlock's try/finally.
- Cross-module writes: none.

#### _walked
- Declared: Statements.cs:282, List<Dictionary<Symbol, Span>>
- Key/Value: stack of frames, per block being checked: iterator binding symbol -> span of the loop that walked it.
- Writers: Statements.cs:131 (Add frame), :159 (RemoveAt), :683 (frame indexer), Operators.cs:1004 (`frame.Remove`).
- Readers: Statements.cs:674 (NoteWalk), Operators.cs:1004.
- Class: c — transient per-block stack, popped at block end.
- Cross-module writes: none.

#### _boundsChecked
- Declared: TypeResolution.cs:17, HashSet<TypeNode> (reference equality)
- Key/Value: written type node (an instantiation `Name<...>` in source, or the `use` node of an alias use) whose bounds were checked and found fine (or reported audibly).
- Writers: TypeResolution.cs:295 (Add, alias expansion `use`), :402 (Add, `n`).
- Readers: TypeResolution.cs:293, :400.
- Class: c (de-duplication cache) with a correctness side effect: dropping it only makes the bounds check run (and, if unmuted, its diagnostic repeat) again; ResolveType of a node is repeated by design ("a type node resolves more than once"). Key is a TypeNode of the module being resolved, normally own module; but signatures of imported symbols may be resolved lazily while checking module A (ResolveType of a node in module B, `_currentModule` possibly A) — unklar whether that happens (FnTypeOf/FieldType of imported symbols); if so the entry for a B-node is written during A. Classified c because the entry is derivable.
- Cross-module writes: possible but unverified: TypeResolution.cs:402 when ResolveType is invoked on a TypeNode of another module's declaration (lazy signature resolution) — not proven.

#### _blockTargets
- Declared: TypeResolution.cs:23 (property BlockTargets :20), HashSet<TypeNode>?
- Key/Value: `Decl.Target` type node of every extend block in the compilation (synthesized included).
- Writers: TypeResolution.cs:20 (lazy init `??=` from `_comp.Extensions.Blocks`).
- Readers: TypeResolution.cs:400 (BlockTargets.Contains).
- Class: c — lazily built cache of all blocks' targets; never refreshed after first use (stale if blocks are added later; fine for one run).
- Cross-module writes: none (built from all modules at once).

#### _aliasBodies
- Declared: TypeResolution.cs:30 (property AliasBodies :28), HashSet<TypeNode>?
- Key/Value: all type nodes inside the right side of every generic alias of every module (`foreach module in _comp.Modules`, `_comp.AstOf(module)`; CollectAliasBodies :32-44).
- Writers: TypeResolution.cs:28 (lazy `??=`).
- Readers: TypeResolution.cs:400.
- Class: c — lazy whole-program cache recomputable from the ASTs; (would need per-module partition or invalidation for incremental use).
- Cross-module writes: none (built once over all modules).

#### _compilerWritten
- Declared: TypeResolution.cs:465, HashSet<Node> (reference equality)
- Key/Value: `IdentifierExpr` nodes the compiler created as callees of desugared calls (f-string pieces, operator helpers).
- Writers: Expressions.cs:916 (Piece), Operators.cs:484 (DesugarToFreeCall). Never removed.
- Readers: Calls.cs:26; Expressions.cs:386, 407, 476; TypeResolution.cs:469 (WrittenByCompiler), :474 (NameOf).
- Class: a — nodes are freshly created by the checker while checking code of the current module and consumed only when that very call is checked (immediately after creation); no sharing across modules. Droppable per module as far as semantics (it is also effectively transient, since the node is only consulted during its own check; the results keep the nodes in TypeResult via `DesugarOperator`).
- Cross-module writes: none.

## Static fields

#### LayoutForms
- Declared: TypeChecker.Ffi.cs:200, `static readonly string[]` — constant list of layout form names; uses :217, :224 (`Contains`). Never mutated. Class: constant.

#### CKeywords
- Declared: TypeChecker.Ffi.cs:480, `static readonly HashSet<string>` — C keyword set; only `Contains` (Ffi.cs:488). Mutable type but never written after init. Class: constant.

#### JoinRoots
- Declared: Generics.cs:1121, `static readonly ConditionalWeakTable<TypeSymbol, TypeSymbol>` — std.core `Join` struct symbol -> `Error` root of that compilation.
- Writers: TypeChecker.cs:192 (`AddOrUpdate`, in the constructor when std.core exists). Readers: Generics.cs:1130 (ReduceJoin), :1141 (IsOpenJoin) — both `internal static`, called without a checker instance.
- Class: process-global mutable CACHE/side table (weak, keyed by symbol identity, so entries are per compilation and die with it). Not per-module; derived from std.core members. Written once per TypeChecker construction. Note: shared across concurrent compilations in the same process (thread-safe type). Relevant for incrementality only in that it must be re-registered when std.core's symbols change.

#### EmptySubst
- Declared: Match.cs:1312, `static readonly Dictionary<GenericParamSymbol, LyrType>` (empty, reference-equality). Used as the "no substitution" argument everywhere (Assignability, Calls, Conformance, Declarations, Expressions, Generics, Match, Members, Meta, Operators). No writer found (`WithSelf` Generics.cs:14-26 copies instead of mutating when it adds Self; returns the same instance if iface has no SelfParam). Class: constant — must stay empty; mutable type, so a latent hazard if any callee mutated a passed map (none seen).

#### CompilerInstructions
- Declared: TypeResolution.cs:568, `static readonly string[]` of names ("Deprecated", ... "Export"); reader TypeResolution.cs:573 (IsCompilerInstruction). Class: constant.

### TypeResult

#### _types
- Declared: TR:47 `Dictionary<Expr,LyrType>` | Key/Value: the expression node being checked, and the type the checker gave it (also re-typing of literals).
- Writers: `SetType` (TR:58). Call sites:
  - Assignability.cs:153, 194, 197: `AdaptLiteralType` re-types the literal tree being adapted.
  - Calls.cs:566 (generic callee identifier), 1097 (open receiver target).
  - Expressions.cs:72 (`CheckExprInner`), 108 (`CheckTarget`, the main write), 137, 138, 1016, 1095.
  - Members.cs:63.
  - Meta.cs:1021 (synthesized `expanded`).
  - Operators.cs:891 (`AdaptEmptyArray`).
  - Statements.cs:739, 744, 746 (synthesized for-in close call), 969, 1095.
- Readers:
  - `TypeOf`: FL (about 60 uses), GlobalTable/ModuleLowerer, Interp/SyntaxBridge, ExceptionAnalyzer, Flow/FlowAnalyzer, SemaRules, WarningAnalyzer*, the checker itself, and LSP (CodeActionProvider:361, CompletionProvider:99/155/400/626/674, ExtractFunction:179/211/227, ExtractVariable:84, HoverProvider:95, InlineVariable:99, NavigationProviders:24, RefactorFacts:184 (many), SignatureHelpProvider:127).
  - `IsRefused`: ExceptionAnalyzer:331, LSP ExtractFunction:228, ExtractVariable:85.
  - `ExpressionTypes`: TC.Expressions.cs:613 (`RecordAskedConformances`) iterates ALL types of the whole program to decide which conformances to record.
  - `AllTypes`: tests only.
  - Cross-module reads in the checker: `NotConstant` (Declarations.cs:208) reads `TypeOf` of another module's static initializer.
- Parent: fall-through (`TypeOf`, `IsRefused`; `AllTypes`/`ExpressionTypes` concat parent); not copied in the ctor.
- Class: **a** — every key is an expression node, written while that node is checked, and the entry stays attached to the node's own module. Two qualifiers:
  - Keys inside the FRESH re-parsed trees of ExpandMetaDefaults (Meta.cs:574) and synthesized nodes are tied to the originating node/function, not to a module AST. The fresh trees come from the interface's file but are triggered by every conformer's module.
  - Entries for withdrawn implicit blocks linger.
- Cross-module writes:
  - Meta.cs:574 (`ExpandMetaDefaults` -> `CheckFunction(fresh,…)` -> `SetType` at Expressions.cs:108 etc.): the fresh copy of an interface-B default is typed while a conformer of module A is the trigger.
  - The keys are fresh nodes, so no module-B original entry is touched. The program-wide read `RecordAskedConformances` consumes the table.

#### _refs
- Declared: TR:48 `Dictionary<Node,Symbol>` | Key/Value: the node that mentions or declares a symbol (identifier, member, type path, pattern binding, param, for/catch variable, attribute, throws-clause type node) -> its resolved symbol. Declarations are bound too (used by definite assignment).
- Writers: `BindRef` (TR:114). Call sites by file:
  - Calls.cs:304, 552, 564, 599, 643, 747, 1520.
  - Declarations.cs:1147.
  - Errors.cs:34, 100, 386, 399, 413.
  - Expressions.cs:296, 304, 420, 1258, 1363, 1449, 1612, 1633, 1692, 1846, 1907.
  - Match.cs:859, 887, 902, 972, 1044, 1071, 1171, 1179, 1232, 1235, 1238, 1241, 1321, 1326, 1331, 1342, 1353.
  - Members.cs:188, 317, 327, 406, 428, 671.
  - Meta.cs:373, 403, 424, 452, 680, 695, 717, 732, 995, 1059, 1100, 1141 (loop variables of comptime rounds, on the fresh round nodes).
  - Statements.cs:39, 524, 645, 738 (synthesized `at`), 743 (synthesized `member`).
  - TypeResolution.cs:549.
  - All sites except Errors.cs:100 bind the node being checked at that moment.
- Readers:
  - `RefOf`: about 190 uses in about 39 files: FL (70), FlowAnalyzer (15), SemaRules (14), WarningAnalyzer*, ExceptionAnalyzer, AttributeValues/DocLinks/LintFilter, SourceCompiler, GlobalTable, LSP (Definition, Hover, Rename, Reference, ScopeCompletion, SemanticTokens, InlayHint, …), Lyric5.Build/TestRun:273, the checker (e.g. Declarations.cs:199, 238 reading another module's initializer).
  - `OwnReferences`: WarningAnalyzer.cs:70/493/646/810/1194, Lints.cs:23/307, and the checker's `CheckInlineFunctions` (Calls.cs:1681), a whole-program scan.
  - `AllReferences`: InactiveUses.cs:52, LSP Reference/Rename/ExtractFunction.
- Parent: fall-through (`RefOf`); `AllReferences` concat; `OwnReferences` is own only; not copied in the ctor.
- Class: **a** — key node is in the module being checked. Qualifiers as for `_types` (fresh trees, synthesized nodes, implicit-block probes). One real exception below.
- Cross-module writes:
  - CROSS-MODULE WRITE: Errors.cs:100 (`ResolveThrownSet` -> `_result.BindRef(node, named)`) — the `throws` entry type node of a function-type or `Task<…> throws E` annotation (TypeResolution.cs:187, 205, 221) is bound when the annotation is FIRST resolved. That can happen from `FnTypeOf(callee)` (Expressions.cs:508-517, `ResolveType(p.Type, …)`) while checking module A's call of a function whose signature lives in module B. The gate `_checkedSets.Add(clause)` (Errors.cs:82) makes the first resolver win, so the entry for B's node is written during A's check. The diagnostics of that clause are reported there too.
  - Meta.cs:574 (fresh trees, see `_types`).

#### _globals
- Declared: TR:52 `Dictionary<GlobalSymbol,LyrType>` | Key/Value: symbol of a module `let`, a `static let` of a type/block, or an interface `static` -> its type.
- Writers: `BindGlobal` (TR:55). Call sites: TC.cs:494 (module `let`), Declarations.cs:149 (`CheckStaticBinding`), Declarations.cs:264 (`CheckInterfaceStatic`). All run only from `ComputeGlobals(module)` (TC.cs:456-467), i.e. while processing the module that declares the symbol (a block's statics come from the block's `ExtendDecl` in this module's AST).
- Readers: `TypeOfGlobal`: FL:5336, 5402; GlobalTable.cs:142, 145, 278; SemaRules.cs:192; checker (Expressions.cs:243, Expectation.cs:84, Declarations.cs:276); LSP CompletionProvider:958, HoverProvider:194, NavigationProviders:33; Lyric5.Doc Surface.cs:294. Initializers also read imported modules' globals (dependency order, TC.cs:362).
- Parent: fall-through. Not copied.
- Class: **a** — key symbol declared in the module being processed, written only in that module's `ComputeGlobals`.
- Cross-module writes: none.

#### _exhaustiveMatches
- Declared: TR:56 `HashSet<Node>` | Key: a match statement/expression (or catch-set match) proven exhaustive.
- Writers: `MarkMatchExhaustive` (TR:674). Call site: Match.cs:307 (`CheckExhaustiveness`), for the match being checked.
- Readers: Flow.cs:33, 55 (`AlwaysReturns`; also called by `CheckFunction` Statements.cs:82), FlowAnalyzer.cs:266.
- Parent: fall-through.
- Class: **a** — current-node write.
- Cross-module writes: none (the fresh-tree case of ExpandMetaDefaults aside).

#### ComptimeSites (auto-property, backing field)
- Declared: TR:66 `SiteList` (a list plus a `Dictionary<ComptimeExpr,int>` index, TR:1059) | Key/Value: every accepted `pure` `comptime` expression, including the synthesized attribute value from `CheckAttribute5`, in the order the checker met them. The index is the identity: `<comptime:i>` function, value `i`.
- Writers: `ComptimeSites.Add` at TC.Meta.cs:237 (`CheckComptime`; dedupe via `Contains`). It is reached for ordinary `comptime`, for attribute values (Declarations.cs:1197), for f-string holes checked twice, and for fresh trees.
- Readers:
  - InactiveUses.cs:30, 36.
  - SourceCompiler.cs:256, 267, 269, 324, 385, 396 (uses `Span.File` to tell std sites), 409, 430, 724, 735, 737.
  - StdlibCache.cs:164.
  - ComptimeEvaluator.cs:40.
  - FL:3181, GlobalInitializer.cs:43, ML:386-388.
  - Lyric5.Build/TestRun.cs:274.
- Parent: COPIED in the ctor (TR:20-21), so the child keeps the parent's indices. SourceCompiler compares counts with the std snapshot.
- Class: **b** — the order across the whole program is the identity. A module's sites are not contiguous: they come from the `ComputeGlobals` pass of all modules first, then the decl pass, then `CheckExtensionBlocks`/`ExpandMetaDefaults`. Re-checking one module would renumber everything after it. The per-site module is derivable from `ct.Span.File`.
- Cross-module writes: none strictly. Sites inside fresh trees from ExpandMetaDefaults (Meta.cs:574) are triggered by conformers of other modules.

#### Exports
- Declared: TR:70 `List<CExport>` | Value: `(FunctionDecl, C symbol, C declaration text)` of each `@Export` function, in encounter order.
- Writers: Ffi.cs:476 `_result.Exports.Add` in `CheckExport` (Ffi.cs:425), called from `CheckDecl` (TC.cs:630) for a top-level `FunctionDecl` of the module being checked. Dedupe `Exports.Exists` (Ffi.cs:428). C-symbol uniqueness uses checker-local `_exportSymbols` (Ffi.cs:415, 439), so which module claims a symbol first depends on module order.
- Readers: ML:145, ML:635 (header: `Exports.Where(...).Select(Declaration)`).
- Parent: COPIED (TR:22).
- Class: **b** — entries are keyed by a function of one module, but the list order is the header's order, and symbol uniqueness (`_exportSymbols`) is program-wide state. It could be split by module, but the order and uniqueness check are global.
- Cross-module writes: none for the entry itself. The related header text is below.

#### CHeaderTypes
- Declared: TR:74 `List<string>` | Value: C definitions of the `@Layout` types an export's declaration names, each after the types its fields name.
- Writers: Ffi.cs:548, 553, 564, 574 (`CHeaderType`, reached only through `CDeclarator` from `CheckExport`). Deduped by checker-local `_headerTypes` / `_headerTypesDone` (Ffi.cs:539, 579-580), NOT by TypeResult.
- Readers: ML:634.
- Parent: COPIED (TR:23). The dedupe sets are not copied, so a child checker could append a duplicate if it met a type the parent already defined.
- Class: **b** — program-wide ordered list with checker-local dedupe state; content depends on which export met a type first.
- Cross-module writes:
  - CROSS-MODULE WRITE: Ffi.cs:548/553/564/574 — while checking an `@Export` function of module A, the C definition of a `@Layout` struct/enum/interface declared in module B (and, transitively, of B's field types, `CHeaderType` Ffi.cs:535-577) is appended to the global list. Whichever export is checked first emits it.

#### Quotes
- Declared: TR:79 `List<QuoteExpr>` | Value: the `quote` expressions in encounter order (filled with `_quoteModule`).
- Writers: `NoteQuote` (TR:81-84) from Meta.cs:88 (`CheckQuote`).
- Readers: none outside TypeResult (only the ctor copy at TR:24-27). The lowering now numbers quotes itself (`TypeTable.NoteQuote`, TypeTable.cs:59; FL:1229).
- Parent: COPIED (TR:24-27).
- Class: **c** — an ordered duplicate of the keys of `_quoteModule`, with no reader. Safe to drop or recompute.
- Cross-module writes: none.

#### _quoteModule
- Declared: TR:80 `Dictionary<QuoteExpr,string>` | Key/Value: the quote node -> `_currentModule?.FullName ?? ""` at the time it was first checked (`TryAdd`, first wins).
- Writers: `NoteQuote` (TR:81) <- Meta.cs:88.
- Readers: `QuoteModule` at FL:1229 (lowering numbers the quote and records its module); TR:27 (ctor copy).
- Parent: COPIED (TR:27). It is not a fall-through, and `QuoteModule` throws `KeyNotFound` for a missing key.
- Class: **a** — key in the module's AST, value that module's name. One qualifier: inside fresh ExpandMetaDefaults trees the value is `conformer.Home` or `iface.Home` (Meta.cs:567), not necessarily the quote's lexical module.
- Cross-module writes: none for the entries themselves (see qualifier).

#### _attributeValues
- Declared: TR:87 `Dictionary<AttributeNode,ComptimeExpr>` | Key/Value: an attribute use -> the synthesized `ComptimeExpr(StructInitExpr)` site, also added to `ComptimeSites`.
- Writers: `SetAttributeValue` (TR:95) <- Declarations.cs:1198 (`CheckAttribute5`). `CheckAttribute5` is reached via `CheckAttributes` from: TC.cs:392 and `CheckDecl` (TC.cs:625-734); Declarations.cs:38, 341, 347 (members), 418, 457, 470 (block members); `CheckParameterAttributes` (TypeResolution.cs:539) from `CheckFunction` (Statements.cs:46).
- Readers:
  - `AttributeValueOf`: SourceCompiler.cs:323, 429; FL:7079; Lyric5.Build/TestRun.cs:273.
  - Also AttributeValues.cs, WarningAnalyzer and LintFilter may use it.
- Parent: fall-through.
- Class: **a** — key attribute on a declaration of the module being checked (blocks: `block.Module`).
- Cross-module writes: none.

#### _localImportBindings
- Declared: TR:116 `Dictionary<ImportDecl,List<ImportBindingSymbol>>` | Key/Value: the local `import` statement inside a body -> the binding symbols it declared.
- Writers: `RecordLocalImportBinding` (TR:119; appends, NO dedupe) <- Statements.cs:312 (`CheckStmt` `ImportStmt`, `_currentModule` non-null).
- Readers: `LocalImportBindings` / `AllLocalImportBindings`: WarningAnalyzer.cs:860; LSP NodeFinder:218, ScopeCompletion:224, SemanticTokensProvider:110, RenameProvider:225/506/698.
- Parent: fall-through per key; `AllLocalImportBindings` concat.
- Class: **a** — key in the module's body; a re-check of the same statement appends duplicates (no dedupe), but only within the module.
- Cross-module writes: none.

#### _localImportModules
- Declared: TR:117 `Dictionary<ImportDecl,List<ModuleSymbol>>` | Key/Value: local import -> modules it imports.
- Writers: `RecordLocalImportModules` (TR:134; dedupes modules) <- Statements.cs:317.
- Readers: `LocalImportModules`: WarningAnalyzer.cs:1005; LSP CompletionProvider:844.
- Parent: fall-through.
- Class: **a**.
- Cross-module writes: none. (Values name other modules' symbols, but the key is the module's own import.)

#### _callerExpr
- Declared: TR:148 `Dictionary<Param,string>` | Key/Value: parameter with `@callerExpr(other)` -> the name of the other parameter.
- Writers: `BindCallerExpr` (TR:150) <- TypeResolution.cs:560 (`CheckParameterAttributes`, from `CheckFunction` Statements.cs:46 on the function being checked).
- Readers: `CallerExprOf`: FL:8045, 8338 (the lowering reads it for a callee's param, possibly of another module, when lowering a call).
- Parent: fall-through.
- Class: **a** — key is a param of a function declared in the module being checked.
- Cross-module writes: none (the lowering only reads across modules).

#### _cstrArguments
- Declared: TR:152 `HashSet<Expr>` | Key: an argument expression passed as `string` into a C `CStr` parameter.
- Writers: `MarkCStrArgument` (TR:157) <- Calls.cs:1255, 1313 (`CheckCallArgs`, for the call's own arguments).
- Readers: `IsCStrArgument`: FL:8385, 8394, 8700.
- Parent: fall-through.
- Class: **a**.
- Cross-module writes: none.

#### _adaptedConstants
- Declared: TR:159 `Dictionary<Expr,(ulong?,double?)>` | Key/Value: a pure constant expression -> its adapted int bits / float value.
- Writers: `SetAdaptedIntConstant` / `SetAdaptedFloatConstant` (TR:161-162) <- Assignability.cs:169, 180, 190 (`AdaptLiteralType`, on the expression being assigned).
- Readers: `TryGetAdaptedConstant`: FL:2419.
- Parent: fall-through.
- Class: **a**.
- Cross-module writes: none.

#### _cCallbacks
- Declared: TR:178 `HashSet<Expr>` | Key: a function expression that is passed where a C function's pointer is expected.
- Writers: `MarkCCallback` (TR:183) <- Assignability.cs:342 (inside `IsAssignable`, guarded by `!_probing`). It is written from a predicate that may be asked speculatively (overload selection), but only on the argument node being checked.
- Readers: `IsCCallback`: FL:2418.
- Parent: fall-through.
- Class: **a**.
- Cross-module writes: none.

#### _callbackUserdata
- Declared: TR:185 `Dictionary<CallExpr,int>` | Key/Value: `Callback<C>.new(…)` call -> index of the userdata parameter.
- Writers: `SetCallbackUserdata` (TR:191) <- Statements.cs:204 (`CallbackClosureType`).
- Readers: `CallbackUserdataOf`: FL:2439.
- Parent: fall-through.
- Class: **a**.
- Cross-module writes: none.

#### _librarySymbols
- Declared: TR:195 `HashSet<CallExpr>` | Key: `lib.symbol<F>(…)` calls with a C function type.
- Writers: `SetLibrarySymbol` (TR:198) <- Statements.cs:231 (`CheckLibrarySymbol`, called from Calls.cs:1116).
- Readers: `IsLibrarySymbol`: FL:2441.
- Parent: fall-through.
- Class: **a**.
- Cross-module writes: none.

#### _callerPlace
- Declared: TR:207 `Dictionary<Param,CallerPlace>` | Key/Value: parameter with `@callerLine` / `@callerFile` -> Line or File.
- Writers: `BindCallerPlace` (TR:209) <- TypeResolution.cs:600 (`CheckCallerPlace` <- `CheckParameterAttributes` 540).
- Readers: `CallerPlaceOf`: FL:8054, 8348.
- Parent: fall-through.
- Class: **a**.
- Cross-module writes: none.

#### _openBlockArguments
- Declared: TR:233 `Dictionary<Node,IReadOnlyDictionary<GenericParamSymbol,LyrType>>` | Key/Value: a call -> the block-only type parameters (05 §13 rule 9) bound by that call.
- Writers: `SetOpenBlockArguments` (TR:249) <- Calls.cs:1070 (key `call`, inference of the call being checked).
- Readers: `OpenBlockArgumentsOf`: FL:6255.
- Parent: fall-through.
- Class: **a**.
- Cross-module writes: none.

#### _implicitInstances
- Declared: TR:234 `Dictionary<ImplicitMemberExpr,GenericInstance>` | Key/Value: `.of(f)` style implicit member -> the generic instance whose static it names.
- Writers: `SetImplicitInstance` (TR:237) <- Calls.cs:601 (`CheckImplicitMember`).
- Readers: `ImplicitInstanceOf`: FL:7523.
- Parent: fall-through.
- Class: **a**.
- Cross-module writes: none.

#### _implicitExpected
- Declared: TR:235 `Dictionary<ImplicitMemberExpr,LyrType>` | Key/Value: implicit member -> the expected contextual type (only when non-error; overwritten per check).
- Writers: `SetImplicitExpected` (TR:243) <- Calls.cs:588 (`CheckImplicitMember`).
- Readers: `ImplicitExpectedOf`: LSP CompletionProvider:136 only (no compiler consumer).
- Parent: fall-through.
- Class: **a** — editor-facing side info; if the LSP no longer needs it, it is droppable (like **c**).
- Cross-module writes: none.

#### _constraintInstances
- Declared: TR:258 `Dictionary<MemberExpr,LyrType>` | Key/Value: member access through a type parameter's constraint -> the interface instance, in the generic body's terms.
- Writers: `RecordConstraintInstance` (TR:260) <- Members.cs:495 (`MemberOfTypeParam`), Members.cs:649 (`StaticMemberOfTypeParam`); key `at` is the member expression being checked.
- Readers: `ConstraintInstanceOf`: FL:6066, 6192, 6344, 6607, 6632.
- Parent: fall-through.
- Class: **a** — the key sits in the generic body (checked once, in its own module). Instances do not write here.
- Cross-module writes: none.

#### _defaultCalls
- Declared: TR:264 `HashSet<MemberExpr>` | Key: the synthesized `member` of `I.m(this)` inside the type's own `m`.
- Writers: `MarkDefaultCall` (TR:265) <- Calls.cs:719.
- Readers: `IsDefaultCall`: FL:7611.
- Parent: fall-through.
- Class: **a** — the key is synthesized from the call being checked.
- Cross-module writes: none.

#### _assocAnswers
- Declared: TR:285 `Dictionary<AssociatedTypeSymbol, Dictionary<TypeSymbol, List<(Instance, Answer, ExtensionBlock?)>>>` | Key/Value: (associated type symbol of an interface, conformer type symbol) -> the answers per conformance instance, with the block that gave it (null for a conformance in the type's own list).
- Writers: `BindAssociated` (TR:296). Call sites:
  - Generics.cs:600, 608, 620, 626 (`BindAssociatedTypes(ts, entries, answers, at, toTarget, block)`). It is called per module type (Generics.cs:274, `_currentModule = module`) and per block (Generics.cs:294-295, `_currentModule = block.Module`).
  - Generics.cs:320, 329 (`ResolveDelegatedCloseables`, a fixpoint over `_delegatedCloseables` of ALL modules, `_currentModule = null`).
- Readers:
  - `AssociatedAnswer` / `BuiltinAssociatedAnswer`: Generics.cs:102-106 (`resolvedTypes?` argument of the static `Substitute`/`ResolveAssociated` chain), 316, 327, 595.
  - Lowering uses them through the static `TypeChecker.Substitute(…, types)` (TypeTable.cs, ML).
  - Own-before-parent fall-through; the first matching answer wins (`seen[0]`, TR:321), so list order matters.
- Parent: fall-through, with block-gated visibility `BlockInWorld` for parent entries that carry a block (TR:311-338).
- Class: **b** — it is a registry of conformance answers whose key combines symbols of three origins: the interface's module B, the conformer's module M and the block's module N. The same (member, conformer) pair is written while processing block N, not M. Entries are readable only by "first answer wins" over a program-wide order. Natural owner of an entry: `Block?.Module ?? conformer.Home`.
- Cross-module writes:
  - CROSS-MODULE WRITE: Generics.cs:600/608/620/626 via the block loop at Generics.cs:277-296 — while checking an `extend T :: [I]` block of module N, an answer is stored in the entry (member of module B's interface, conformer T of module M). The `ExtensionBlock` is part of the value.
  - CROSS-MODULE WRITE: Generics.cs:320/329 — a delegated-closeable answer for a conformer of any module, in one program-wide fixpoint.

#### _lengthsFound
- Declared: TypeResult, `Dictionary<string, List<GenericParamSymbol>>` by module name.
- Writers: `TypeResult.LengthFound`, from the type resolution of a `T[N]` and from the values handed on. Readers: `RemoveFrom`, which clears the flags, and the fingerprint.
- Class: **b** - the flag it clears is read by the checks of other modules.
- Cross-module writes: none (a parameter is found in the check of its own module).

#### _blockAnswers
- Declared: TR:287 `List<(AssociatedTypeSymbol Member, ExtensionBlock Block, LyrType Answer)>` | Value: what a blanket or shape block answers for an associated type, in the block's own parameters.
- Writers: `RecordBlockAnswer` (TR:340) <- Generics.cs:446 (`BindBlockAnswers`, from Generics.cs:290 with `_currentModule = block.Module`).
- Readers: `AllBlockAnswers`: Generics.cs:490 (`BlockAnswerFor`: the first block, in list order, whose substitution reaches the type), 500 (`BlockAnswersOf(block)`, Declarations.cs:755). `OwnBlockAnswers`: no reader found.
- Parent: parent entries concatenated and filtered by `InWorld(block)` (TR:352); not copied.
- Class: **b** — "the first block that reaches the type" depends on the program-wide list order across modules. The entries themselves carry `Block` and could be partitioned by `Block.Module`.
- Cross-module writes: none (the entry is written while processing the block's own module N).

#### _metaDefaults
- Declared: TR:288 `HashSet<FunctionDecl>` | Key: an interface default fn that walks `Self`'s fields and is later set in place per conformer.
- Writers: `MarkMetaDefault` (TR:357) <- Meta.cs:383, Meta.cs:1044 (key `_outerFunction`, while checking the interface's own body in `CheckMethods` with `_metaIface = ts`, Declarations.cs:91-94).
- Readers: `IsMetaDefault`: Meta.cs:559 only (`ExpandMetaDefaults`, a program-wide phase that reads it across modules).
- Parent: fall-through.
- Class: **a** — key in the interface's own module, written while checking it. The consumer is program-wide.
- Cross-module writes: none.

#### _conformanceImpls
- Declared: TR:371 `Dictionary<(TypeSymbol implementer, TypeSymbol iface, string member), List<(Instance, Self, FunctionSymbol Impl)>>` | Value: which function satisfies an interface member for a conformance instance.
- Writers: `RecordConformanceImpl` (TR:432; dedupes by instance+self) <- Conformance.cs:505 (generic member), 529 (plain member), both inside `CheckTypeConformance` (Conformance.cs:310). Callers of `CheckTypeConformance`:
  - the type's own list from `CheckDecl` (TC.cs:645, 656, 694; `module` = the type's own module);
  - blocks from `CheckExtensionBlocks` (Declarations.cs:507, `block.Module`, `implementer = block.Target`).
- Readers:
  - `ConformanceImpl`: FL:6065, 6067, 6145, 6345-6348, 6689, 7612; ML:1128, 1214.
  - Own entries first, then the parent only when the key is absent or no entry matched (TR:462-503).
- Parent: fall-through, key-by-key.
- Class: **b** — keyed by (implementer, interface, member). The implementer is a type of module M, but entries for it are also written while checking blocks of OTHER modules N. Instances are program-wide.
- Cross-module writes:
  - CROSS-MODULE WRITE: Conformance.cs:505 / 529 reached from Declarations.cs:507 — while checking a conformance block of module N for a type `block.Target` of module M, the entry (M.T, I, member) is written. `impl` may be M's own method or N's block method.

#### _blockConformances
- Declared: TR:377 `List<(Instance, Iface, ExtensionBlock)>` | Value: a generic/blanket/shape block that gives an interface to an instance, as proven by the checker.
- Writers: `RecordBlockConformance` (TR:379; deduped by `BlockConformanceRecorded`) <- Generics.cs:1231 (`ImplementsWithExtensions`), Generics.cs:1297 (`BlockConforms`). Both are inside `Satisfies`, which is asked from ANY module's checking and, after the check, from the lowering through the `Satisfies` delegate (FL:2081, 7004; `SatisfiesAt` Generics.cs:1427 with `_currentModule = null`). `RecordAskedConformances` (Expressions.cs:608) deliberately asks it for every expression type of the whole program.
- Readers: `BlockConformanceRecorded`: ML:1054, 1286; `ShapeConformances`: ML:1248; `BlanketConformanceOf`: ML:1065, 1162; `BlanketConformanceOfBuiltin`: ML:1203. Parent entries are filtered by `InWorld(block)` (TR:389).
- Parent: concatenated with `InWorld` filter; not copied.
- Class: **b** — demand-driven registry, written wherever a question is asked, including during lowering, and with entries about instances and blocks from any module.
- Cross-module writes:
  - CROSS-MODULE WRITE: Generics.cs:1231 / 1297 — while checking module A, a conformance proof of (instance, iface) by a block of module B is recorded.
  - Also at lowering time (via `SatisfiesAt`), after all checking.

#### _witnessArguments
- Declared: TR:414 `List<(FunctionSymbol Witness, LyrType Instance, LyrType[] Arguments)>` | Value: a generic member used as the witness of a plain interface member, with its own type arguments for the conformance instance.
- Writers: `RecordWitnessArguments` (TR:416; deduped on (witness, instance)) <- Conformance.cs:535 (`CheckTypeConformance`, same two callers as `_conformanceImpls`).
- Readers: `WitnessArgumentsOf`: FL:6632.
- Parent: own list first, then parent (TR:429); not copied.
- Class: **b** — same origin as `_conformanceImpls`. A conformance block of module N can pick a method of module M's type as witness.
- Cross-module writes:
  - CROSS-MODULE WRITE: Conformance.cs:535 reached from Declarations.cs:507 — a block of module N records the witness (possibly a method of M's type) for a conformance of M's type.

#### _delegations
- Declared: TR:446 `Dictionary<(TypeSymbol implementer, TypeSymbol iface),(string Field, FieldSymbol)>` | Value: the field a type delegates an interface (and its parents) to (`:: [Walker by legs]`).
- Writers: `RecordDelegation` (TR:448) <- Conformance.cs:365, only inside `CheckTypeConformance` when `delegates` is non-null. That is only the type's OWN conformance list from `CheckDecl` (TC.cs:645, 656; enums pass none); blocks pass `delegates = null`.
- Readers: `DelegationOf`: FL:6472, ML:1155, Conformance.cs:473, Members.cs:992; `DelegationsOf`: Conformance.cs:55, 208.
- Parent: fall-through; `DelegationsOf` concatenates.
- Class: **a** — the implementer is the type declared in the module being checked. (The type's own list is the only writer.)
- Cross-module writes: none.

#### _throwingPulls
- Declared: TR:512 `Dictionary<Node,LyrType[]>` | Key/Value: a member node `co.next` / `co.close` in callee position -> the set the coroutine pull may throw.
- Writers: `MarkThrowingPull` (TR:514) <- Members.cs:123, 142 (the member expression being checked).
- Readers: `ThrownByPull`: ExceptionAnalyzer.cs:341, 508; FL:3271, 3290.
- Parent: fall-through.
- Class: **a**.
- Cross-module writes: none.

#### _bodyYields
- Declared: TR:519 `HashSet<YieldStmt>` | Key: a yield of a coroutine body.
- Writers: `MarkBodyYield` (TR:521) <- Statements.cs:402.
- Readers: `IsBodyYield`: ExceptionAnalyzer.cs:291.
- Parent: fall-through.
- Class: **a**.
- Cross-module writes: none.

#### _generatorLambdas
- Declared: TR:527 `HashSet<LambdaExpr>` | Key: a lambda with a yield of its own.
- Writers: `MarkGeneratorLambda` (TR:529) <- Calls.cs:1553.
- Readers: `IsGeneratorLambda`: FL:313, LambdaTable.cs:146, ExceptionAnalyzer.cs:445.
- Parent: fall-through.
- Class: **a**.
- Cross-module writes: none.

#### _spreads
- Declared: TR:534 `HashSet<Expr>` | Key: a call argument spread over a variadic parameter.
- Writers: `MarkSpread` (TR:536) <- Calls.cs:1287 (`CheckCallArgs`).
- Readers: `IsSpread`: FL:8020.
- Parent: fall-through.
- Class: **a**.
- Cross-module writes: none.

#### _recordQueries
- Declared: TR:548 `Dictionary<MemberExpr,LocalSymbol>` | Key/Value: `e.suppressed()` / `e.backtrace()` member -> the catch binding it asks.
- Writers: `MarkRecordQuery` (TR:550) <- Members.cs:285 (`RecordQuery`, on `mem`).
- Readers: `RecordQueryOf`: FL:1443, 7459.
- Parent: fall-through.
- Class: **a**.
- Cross-module writes: none.

#### _declaredThrows
- Declared: TR:557 `Dictionary<Node,LyrType[]>` | Key/Value: a function declaration -> its resolved `throws` set.
- Writers:
  - `RecordDeclaredThrows` (TR:566) <- Errors.cs:36 (`CheckThrowsClause`, called only from `CheckFunction`, Statements.cs:77, on the function being checked; also the fresh function of ExpandMetaDefaults).
  - `RecordEntryThrows` (TR:574-579) <- ExceptionAnalyzer.cs:574 (after the check, in the exception analysis of `main`, `IsEntry(fn)`: the program's entry module only). It adds `Cancelled` to `_declaredThrows[main]` and adds `main` to `_throwsAtCall`.
- Readers: `DeclaredThrows`: FL:203-204; ExceptionAnalyzer.cs:178, 640. The checker's own `DeclaredThrowsOf` recomputes from the clause, not from the table.
- Parent: fall-through (`?? []`).
- Class: **a** — key function in the module being checked. The `RecordEntryThrows` mutation is a post-check write on the entry module's own `main`.
- Cross-module writes: none.

#### _callThrows
- Declared: TR:558 `Dictionary<CallExpr,LyrType[]>` | Key/Value: a throwing call -> the set it may throw, in its instance's terms.
- Writers: `RecordCallThrows` (TR:592) <- Calls.cs:1133 (`CheckCall`), Statements.cs:748 (synthesized `closeCall` of a generic for-in).
- Readers: `CallThrows`: ExceptionAnalyzer.cs:346, 350, 473, 506, 509, 511; FL:3290, 7373, 7394; Statements.cs:747.
- Parent: fall-through (`?? []`).
- Class: **a**.
- Cross-module writes: none.

#### _catchTypes
- Declared: TR:559 `Dictionary<CatchClause,LyrType>` | Key/Value: a typed `catch` clause -> its resolved type.
- Writers: `RecordCatchType` (TR:598) <- Errors.cs:400.
- Readers: `CatchType`: ExceptionAnalyzer.cs:680, FL:1355, Errors.cs:254.
- Parent: fall-through.
- Class: **a**.
- Cross-module writes: none.

#### _catchSets
- Declared: TR.cs:560, `Dictionary<CatchClause, LyrType[]>` (reference-equality).
- Key/Value: CatchClause node of a `try`/`try` expr catch (module of the code being checked) -> the thrown-type set the clause binding carries (types may come from any module).
- Writers: `RecordCatchSet` (TR.cs:608). Call sites: TC.Errors.cs:209 (CheckClauses, clause without type: "what reaches it", computed via ExceptionAnalyzer.Escaping over the try body), TC.Errors.cs:389 (BindCatch, set form `catch (e in [A,B])`). Both reached from TC.Statements.cs:427, TC.Errors.cs:303/317.
- Readers: FL.cs:1353 (lowering), EA.cs:484, 677 (exception analysis), TC.Errors.cs:253, 402, TC.Match.cs:341 (checker, same clause).
- Parent: fall-through only.
- Class: a - key is a CatchClause inside the checked function, written in the same function check.
- Cross-module writes: none (CMW-1 possible for catch clauses inside a re-parsed default body).

#### _typesTested
- Declared: TR.cs:561, `Dictionary<TypePattern, LyrType>`.
- Key/Value: TypePattern (`c: Circle`) -> resolved tested type.
- Writers: `RecordTypeTested` (TR.cs:614); single call site TC.Match.cs:847 (BindPattern).
- Readers: ONLY TC.Match.cs:353 (MissingFromSet, the checker's own exhaustiveness hint for a catch set in the same match). No lowering/analyzer/LSP reader.
- Parent: fall-through only.
- Class: a (c-leaning: effectively only read by the checker right after writing it, for a diagnostic).
- Cross-module writes: none (CMW-1 for patterns in a re-parsed default).

#### _throwsAtCall
- Declared: TR.cs:581, `HashSet<FunctionDecl>`.
- Key/Value: FunctionDecl whose CALL may throw (set non-empty). Set.
- Writers: `RecordThrowsAtCall` (TR.cs:583): TC.Errors.cs:37 (CheckThrowsClause, called from CheckFunction TC.Statements.cs:77; so for every function checked: module functions TC.cs:633, type members TC.Declarations.cs:93/343, extend-block methods 420/458/471, and the `fresh` expansions TC.Meta.cs:574). Also `RecordEntryThrows` (TR.cs:574-579, adds `main`): called from EA.cs:574, i.e. from the ExceptionAnalyzer run AFTER the checker (Semantics.cs:36), only for `main` of the entry module (EA.cs:189 `IsEntry`: `ReferenceEquals(_comp.Entry, _module)`), when `main` leaks `Cancelled`.
- Readers: FL.cs:204 (lowering: error slot of a call; reads for callee decls of any module).
- Parent: fall-through only.
- Class: a - key is the FunctionDecl itself, written when that function is checked. Note: RecordEntryThrows is written by the analyzer pass, and depends on a program-level fact (`_comp.Entry`), but the key is still the entry module's own `main`.
- Cross-module writes: none (CMW-1: `fresh` FunctionDecl of an expansion is a key; also `_declaredThrows[main]` is mutated by RecordEntryThrows, other agent's table).

#### _typeSets
- Declared: TR.cs:619, `Dictionary<TypeSetPattern, LyrType[]>`.
- Key/Value: TypeSetPattern (`s in [A, B]`) -> resolved set.
- Writers: `RecordTypeSet` (TR.cs:622); call site TC.Match.cs:881.
- Readers: EA.cs:491 (analysis), TC.Match.cs:345, 354 (checker).
- Parent: fall-through only.
- Class: a - same function.
- Cross-module writes: none (CMW-1 possible).

#### _patternAliases
- Declared: TR.cs:627, `Dictionary<VariantPattern, TypeSymbol>`.
- Key/Value: VariantPattern whose path goes through a type alias -> the alias TypeSymbol (alias may be declared in another module; only the VALUE is foreign).
- Writers: `RecordPatternAlias` (TR.cs:631); call site TC.Match.cs:1305 (PathNamesMatched). May be called repeatedly for the same pattern (overwrites).
- Readers: Lsp/Analysis/NodeFinder.cs:120, 129 (LSP: go-to-definition/rename of the alias); `AllPatternAliases` (TR.cs:636) has no readers found.
- Parent: fall-through (`AllPatternAliases` concats parent).
- Class: a - key pattern is in the checked function; foreign alias is only the value (read dependency on B's alias declaration).
- Cross-module writes: none (CMW-1 possible).

#### _shorthands
- Declared: TR.cs:639, `Dictionary<CallExpr, StructInitExpr>`.
- Key/Value: CallExpr `Point { v }` (parsed as call with trailing block) -> the StructInitExpr it was desugared to (synthetic node).
- Writers: `DesugarShorthand` (TR.cs:643); call site TC.Calls.cs:656.
- Readers: FL.cs:7406 (lowering), Lsp/Analysis/RefactorFacts.cs:171.
- Parent: fall-through only.
- Class: a.
- Cross-module writes: none (CMW-1 possible).

#### _captures
- Declared: TR.cs:681, `Dictionary<Node, (IReadOnlyList<Symbol> Symbols, bool This)>`.
- Key/Value: LambdaExpr (also synthetic lambdas from BindReceiver, TC.Members.cs:262) -> outer locals/params (symbols of the enclosing function) captured and whether `this` is captured.
- Writers: `SetCaptures` (TR.cs:691); call site TC.Calls.cs:1967 (end of lambda check; only when something is captured, no removal otherwise). Synthetic-lambda case reaches it through CheckExpr in TC.Members.cs:263.
- Readers: FL.cs:500 (closure lifting), TC.Assignability.cs:394 (checker). Missing entry returns the static `NoCaptures`.
- Parent: fall-through only (`?? _parent?.CapturesOf(...) ?? (NoCaptures,false)`).
- Class: a - key lambda and captured symbols are all inside one function.
- Cross-module writes: none (CMW-1 possible for lambdas in an expanded default).

#### _methodValues
- Declared: TR.cs:683, `Dictionary<MemberExpr, (LambdaExpr, LocalSymbol)>`.
- Key/Value: MemberExpr `obj.method` used as a value -> synthetic lambda calling it on the `$receiver` local (declaration null, TC.Members.cs:245).
- Writers: `SetMethodValue` (TR.cs:686); call site TC.Members.cs:264 (BindReceiver, from CheckMethodValue TC.Members.cs:236).
- Readers: FL.cs:4848, 5516.
- Parent: fall-through only.
- Class: a.
- Cross-module writes: none (CMW-1 possible).

#### _boxed
- Declared: TR.cs:708, `HashSet<Symbol>`.
- Key/Value: LocalSymbol (mutable `var` or local `fn`) captured by a closure -> membership.
- Writers: `MarkBoxed` (TR.cs:710); call site TC.Calls.cs:1975 (same capture walk as SetCaptures; symbol is a local of the enclosing function). Add-only.
- Readers: FL.cs:1727, 4319 (lowering, at every access), Lsp/Analysis/ExtractFunction.cs:169, Lsp/Analysis/RefactorFacts.cs:419, 448, 452 (LSP refactoring).
- Parent: fall-through only.
- Class: a - symbol is created and used in one function (decide via `symbol.Declaration`).
- Cross-module writes: none (CMW-1 possible).

#### _operatorCalls
- Declared: TR.cs:729, `Dictionary<Node, CallExpr>`.
- Key/Value: operator / index / construction node (BinaryExpr, UnaryExpr, PostfixExpr, IndexExpr, AssignExpr, CallExpr `Type(...)`, in-checker synthetic `binary` of compound assign) -> synthetic CallExpr that the operator stands for (callee member may live in std.core or any module; only the value refers there).
- Writers: `DesugarOperator` (TR.cs:732). Call sites: TC.Calls.cs:527 (CheckConstruction, `T(..)` -> `T.new`), TC.Calls.cs:732 (`Iface.m(x)` qualified), TC.Expressions.cs:1045 (DesugarIndex), TC.Operators.cs:60 (unary), 281 (`in`/`!in`), 471 (DesugarToMethodCall), 488 (DesugarToFreeCall), 1042 (compound assignment `a op= b`; key = AssignExpr, value from the synthetic binary's entry).
- Readers (`OperatorCallOf`, TR.cs:773): FL.cs:2710, 2713, 2745, 2746, 2798, 2810, 3117, 3147, 3396, 3495, 5019, 5317, 5578, 7402 (lowering); EA.cs:348, 473 (analysis); SemaRules.cs:623, 720, 853; WarningAnalyzer.cs:1384; TC.Expressions.cs:1065, 1081; TC.Operators.cs:971, 1038 (checker); Lsp/Analysis/RefactorFacts.cs:300, 373.
- Parent: fall-through only.
- Class: a - key is the operator node in the checked code; callee identity is only value. Largest consumer set in the file.
- Cross-module writes: none (CMW-1 possible).

#### _forIns
- Declared: TR.cs:747, `Dictionary<ForInStmt, ForInProtocol>`.
- Key/Value: ForInStmt over the iterator protocol -> record (iter CallExpr, next CallExpr, cursor LocalSymbol, optional synthetic Close DeferStmt, CloseIfCloseable).
- Writers: `RecordForIn` (TR.cs:760); call site TC.Statements.cs:752 (CheckForInProtocol).
- Readers: FL.cs:1925, EA.cs:254, TC.Statements.cs:673.
- Parent: fall-through only.
- Class: a.
- Cross-module writes: none (CMW-1 possible).

#### _interpolations
- Declared: TR.cs:753, `Dictionary<InterpolatedStringExpr, InterpolationPlan>`.
- Key/Value: f-string -> plan (builder LocalSymbol, start call, piece calls, finish call; synthetic nodes calling std.core `fstring*` helpers).
- Writers: `RecordInterpolation` (TR.cs:755); call site TC.Expressions.cs:880.
- Readers: FL.cs:8766.
- Parent: fall-through only.
- Class: a (hole expressions are the f-string's own nodes; helper calls point into std.core only as value).
- Cross-module writes: none (CMW-1 possible).

#### _indexed
- Declared: TR.cs:767, `HashSet<ForInStmt>`.
- Key/Value: ForInStmt over array/view/inline array -> membership.
- Writers: `MarkIndexed` (TR.cs:769); call site TC.Statements.cs:630. Add-only.
- Readers: FL.cs:1928.
- Parent: fall-through only.
- Class: a.
- Cross-module writes: none (CMW-1 possible).

#### _rangesThroughViews
- Declared: TR.cs:778, `Dictionary<IndexExpr, IndexExpr>`.
- Key/Value: `list[a..b]` IndexExpr on an `AsSlice<T>` type -> synthetic IndexExpr over `list.asSlice()`.
- Writers: `DesugarRangeThroughView` (TR.cs:780); call site TC.Expressions.cs:944 (CheckIndex).
- Readers: FL.cs:5028.
- Parent: fall-through only.
- Class: a.
- Cross-module writes: none (CMW-1 possible).

#### _literalsInto
- Declared: TR.cs:788, `Dictionary<ArrayLitExpr, LyrType>`.
- Key/Value: array literal that stands for a `FromArrayLiteral<T>` -> element type.
- Writers: `RecordLiteralInto` (TR.cs:790); call site TC.Expressions.cs:1155 (CheckArrayLit).
- Readers: FL.cs:4967 (`LiteralElementOf`).
- Parent: fall-through only.
- Class: a.
- Cross-module writes: none (CMW-1 possible).

#### _typeArguments
- Declared: TR.cs:806, `Dictionary<Node, LyrType[]>`.
- Key/Value: CallExpr (generic callee) or the TypePath/generic function value node `tp` -> type arguments in generic-declaration order; may mention type parameters of the ENCLOSING generic function (because bodies are checked once), the lowering substitutes per instance.
- Writers: `SetTypeArguments` (TR.cs:809). Call sites: TC.Calls.cs:1084 (call to generic function, key = call), TC.Expressions.cs:1747 (generic function used as a value, key = `tp`).
- Readers (`TypeArgumentsOf`, TR.cs:824): FL.cs:5707, 6111, 6157, 6392, 7802, 7806, 7917, 8259, 8516, 8528, 8538 (lowering/instance selection), TC.Meta.cs:213, 353, 976 (std.meta queries: `about` type), TC.Statements.cs:216.
- Parent: fall-through (`?? [] `).
- Class: a - key is the call node in the checked module; callee generic function may be in module B but nothing is written about B's nodes (B's body is not re-checked per instance). This is the table where a cross-module write was most expected; none found.
- Cross-module writes: none (CMW-1 possible).

#### _arranged
- Declared: TR.cs:816, `Dictionary<Node, Expr?[]>`.
- Key/Value: CallExpr with named arguments -> arguments in PARAMETER order (null = hole to be filled from the default; the Expr entries are the call's own argument nodes only).
- Writers: `SetArrangedArguments` (TR.cs:818); call site TC.Calls.cs:1406 (ArrangeArguments, called from CheckCall TC.Calls.cs:813; also synthetic `meant` calls).
- Readers: FL.cs:7948 (lowering; materializes holes from the callee's defaults).
- Parent: fall-through only.
- Class: a.
- Cross-module writes: none (CMW-1 possible).

#### _inlineLambdas
- Declared: TR.cs:834, `HashSet<LambdaExpr>`.
- Key/Value: lambda literal passed to an `inline fn` function parameter -> membership. The lambda belongs to the CALLER's module; whether the callee (maybe in B) is `inline` is a read dependency.
- Writers: `MarkInlineLambda` (TR.cs:836); call site TC.Calls.cs:833 (before phase C of the call). Add-only.
- Readers: FL.cs:495, 7175 (lowering), TC.Assignability.cs:394, TC.Calls.cs:1475 (checker, before the lambda is checked).
- Parent: fall-through only.
- Class: a.
- Cross-module writes: none (CMW-1 possible).

#### _metaFrom
- Declared: TR.cs:915, `Dictionary<CallExpr, ModuleSymbol>`.
- Key/Value: CallExpr of a std.meta query (`fields`, `members`, `attribute`, ...) -> the module the question is asked from (whose private/internal fields it may see) = `_currentModule` at the check.
- Writers: `SetMetaFrom` (TR.cs:925); call site TC.Calls.cs:817.
- Readers: FL.cs:6997 (`MetaFromConformer(call) && ... ? home : MetaFromOf(call)`).
- Parent: fall-through only.
- Class: a - for source-written queries the value equals the module containing the key. EXCEPTION below.
- Cross-module writes: CROSS-MODULE WRITE: TC.Calls.cs:817 reached from TC.Meta.cs:574 (ExpandMetaDefaults) - key = call inside the re-parsed copy of interface-module B's default, value = `conformer.Home` (module A) when `SeesConformer(iface)` (TC.Meta.cs:567), else `iface.Home`.

#### _metaSites
- Declared: TR.cs:916, `HashSet<ComptimeExpr>`.
- Key/Value: `comptime <std.meta query>` expression -> membership ("answered per instance by the lowering").
- Writers: `MarkMetaSite` (TR.cs:940); call site TC.Meta.cs:177 (CheckComptime). Add-only.
- Readers: FL.cs:3178 (lowering), TC.Statements.cs:605 (checker: choose CheckMetaLoop).
- Parent: fall-through only.
- Class: a.
- Cross-module writes: none (CMW-1 possible).

#### _metaRounds
- Declared: TR.cs:917, `Dictionary<ForInStmt, MetaRound[]>`.
- Key/Value: `comptime for` over fields/variants/members/parameters/payload (the original loop node) -> one round per element: (re-parsed body Block, round LocalSymbol, MetaField). The re-parsed nodes are copies of the SAME function (same file/module as the key), re-parsed from `_outerFunction` (TC.Meta.cs:583-595). Round contents depend on the asked-about type, which may be declared in module B (read dependency).
- Writers: `SetMetaRounds` (TR.cs:945). Call sites: TC.Meta.cs:412 (variants), 433 (members), 462 (fields, CheckMetaLoop), 704 (parameters, CheckParameterLoop), 742 (payload, CheckPayloadLoop).
- Readers: FL.cs:1916 (lowering), TC.Calls.cs:1838 (capture walk).
- Parent: fall-through only.
- Class: a - decisive test passes (key and reparsed nodes are in module M's function); depends on B's declarations for content.
- Cross-module writes: none for source-written loops; CMW-1 for a loop inside an expanded default (key = loop in the `fresh` copy).

#### _fieldMembers
- Declared: TR.cs:918, `Dictionary<FieldByInfoExpr, MemberExpr>`.
- Key/Value: `e.[f]` / `E.[v]` / `e.[m](..)` callee node in a round -> the member access it stands for (synthetic MemberExpr).
- Writers: `SetFieldMember` (TR.cs:950). Call sites: TC.Meta.cs:516 (`E.[v]` unit variant), 539 (`e.[f]`), 1224 (`E.[v](..)` callee).
- Readers: FL.cs:6976 (lowering), SemaRules.cs:766, 895, 951, 1047 (analysis).
- Parent: fall-through only.
- Class: a (the key node is in a round body of the checked function).
- Cross-module writes: none (CMW-1 possible).

#### _knownFields
- Declared: TR.cs:919, `Dictionary<LocalSymbol, MetaField>`.
- Key/Value: round variable (LocalSymbol declared on a `fresh` re-parsed loop or StructInitRound node) -> the field its info holds (MetaField may reference a FieldSymbol/declaration of module B's type).
- Writers: `SetKnownField` (TR.cs:955). Call sites: TC.Meta.cs:453 (CheckMetaLoop), 733 (payload loop), 996 (struct init rounds), 1142 (variant init rounds).
- Readers: FL.cs:2507, 5470, 7066; TC.Meta.cs:205-206, 495, 528, 604, 959, 1111; TC.TypeResolution.cs:164 (T.[f] resolution); TC.Expressions.cs (via RoundVariable).
- Parent: fall-through only.
- Class: a - symbol belongs to the function being checked (reparsed copy). Content depends on B's field declarations.
- Cross-module writes: none for source-written loops; CMW-1 inside expansions.

#### _expansions
- Declared: TR.cs:920, `Dictionary<(FunctionDecl Default, TypeSymbol Conformer), (FunctionDecl Expansion, LyrType Self)>` - NOTE: no ReferenceEqualityComparer; the tuple key uses default equality (FunctionDecl is a record -> structural equality, TypeSymbol class identity).
- Key/Value: (interface default FunctionDecl of module B, conformer TypeSymbol of module A) -> the default re-parsed and checked with `Self` = conformer, and the Self type.
- Writers: `SetExpansion` (TR.cs:965); the single call site TC.Meta.cs:577 inside ExpandMetaDefaults (TC.cs:403, after all modules; driven by `_inheritedDefaults` filled by TC.Conformance.cs:488 and TC.Declarations.cs:751).
- Readers: InstanceTable.cs:472, 481; ModuleLowerer.cs:1010 (lowering); TC.Meta.cs:559 (idempotence check, `?? parent`).
- Parent: fall-through (`ExpansionOf`/`ExpansionSelfOf` ask the parent), no copy.
- Class: b - the key pairs two modules; written in a whole-program post-phase, not while checking either module's own code. (Natural owner = module of the conformer, but the written nodes are copies of B's text.)
- Cross-module writes: CROSS-MODULE WRITE: TC.Meta.cs:577 - entry about interface-default of module B written while processing a conformer of module A (and the whole body check at TC.Meta.cs:574 writes all node-keyed tables, see CMW-1).

#### _metaFromConformer
- Declared: TR.cs:927, `HashSet<CallExpr>`.
- Key/Value: std.meta query on `Self` inside a default of an interface marked `@SeesConformer` -> membership (lowering then asks with the conformer's module).
- Writers: `MarkMetaFromConformer` (TR.cs:934); call site TC.Calls.cs:828 (only while `_metaIface` is set, i.e. when the interface's own body is checked, TC.Declarations.cs:92; during ExpandMetaDefaults `_metaIface` is null so it is not rewritten for the copy).
- Readers: FL.cs:6997.
- Parent: fall-through only.
- Class: a - written when interface module B's default body is checked; key in B.
- Cross-module writes: none.

#### _knownVariants
- Declared: TR.cs:969, `Dictionary<LocalSymbol, MetaVariant>`.
- Key/Value: round variable of a loop over `variants<E>()` -> variant info.
- Writers: `SetKnownVariant` (TR.cs:982); call site TC.Meta.cs:404 (CheckMetaLoop, overVariants).
- Readers: FL.cs:2509, 5471, 7067; TC.Meta.cs:206, 474, 495, 508, 604, 754, 1212; TC.Expressions.cs:576, 579.
- Parent: fall-through only.
- Class: a (symbol of the reparsed round in the checked function).
- Cross-module writes: none (CMW-1 possible).

#### _knownPayloads
- Declared: TR.cs:970, `Dictionary<LocalSymbol, MetaVariant>`.
- Key/Value: round variable walking `v.payload` -> the variant whose payload it walks.
- Writers: `SetKnownPayload` (TR.cs:988); call sites TC.Meta.cs:734 (CheckPayloadLoop), 1143 (variant-init rounds).
- Readers: TC.Meta.cs:755, 1111 (checker only); no lowering reader found.
- Parent: fall-through only.
- Class: a (checker-internal helper state of the round, c-leaning: only read while the same function is checked).
- Cross-module writes: none (CMW-1 possible).

#### _knownMembers
- Declared: TR.cs:971, `Dictionary<LocalSymbol, MetaMember>`.
- Key/Value: round variable of a loop over `members<T>()` -> member info.
- Writers: `SetKnownMember` (TR.cs:993); call site TC.Meta.cs:425.
- Readers: FL.cs:2511, 5472, 7068; TC.Meta.cs:207, 495, 604, 676, 1191; checker.
- Parent: fall-through only.
- Class: a.
- Cross-module writes: none (CMW-1 possible).

#### _knownParams
- Declared: TR.cs:972, `Dictionary<LocalSymbol, MetaParam>`.
- Key/Value: round variable over `m.parameters` -> parameter info.
- Writers: `SetKnownParam` (TR.cs:998); call site TC.Meta.cs:696 (CheckParameterLoop).
- Readers: FL.cs:2513, 5473, 7069; TC.Meta.cs:207, 477, 496, 605.
- Parent: fall-through only.
- Class: a.
- Cross-module writes: none (CMW-1 possible).

#### _aliasAsked
- Declared: TR.cs:973, `Dictionary<CallExpr, TypeAliasDecl>`.
- Key/Value: `typeAttribute<Alias, A>()` call -> the alias declaration (may be in module B; only the value).
- Writers: `SetAliasAsked` (TR.cs:1004); call site TC.Calls.cs:824.
- Readers: FL.cs:7070 (lowering).
- Parent: fall-through only.
- Class: a.
- Cross-module writes: none (CMW-1 possible).

#### _variantTests
- Declared: TR.cs:974, `Dictionary<TypeTestExpr, MetaVariant>`.
- Key/Value: `e is v` in a round (v = round variable) -> variant tested.
- Writers: `SetVariantTest` (TR.cs:1009); call site TC.Expressions.cs:582 (CheckTypeTest).
- Readers: FL.cs:2640.
- Parent: fall-through only.
- Class: a.
- Cross-module writes: none (CMW-1 possible).

#### _payloadAccesses
- Declared: TR.cs:975, `Dictionary<PayloadByInfoExpr, (MetaVariant, MetaField)>`.
- Key/Value: `e.[v, p]` -> variant and payload field.
- Writers: `SetPayloadAccess` (TR.cs:1014); call site TC.Meta.cs:764.
- Readers: FL.cs:6868.
- Parent: fall-through only.
- Class: a.
- Cross-module writes: none (CMW-1 possible).

#### _rewrites
- Declared: TR.cs:976, `Dictionary<Expr, Expr>`.
- Key/Value: expression -> expression the lowering uses instead (chosen arm of `comptime if`, expanded struct-init over infos, `E.[v](..)` / `e.[m](..)` as an ordinary call).
- Writers: `SetRewrite` (TR.cs:1035). Call sites: TC.Meta.cs:784 (comptime-if arm), 1022 (init over infos -> expanded StructInitExpr), 1209 (member call by name), 1225 (variant call).
- Readers: FL.cs:2417, 4383.
- Parent: fall-through only.
- Class: a.
- Cross-module writes: none (CMW-1 possible).

#### _variantInits
- Declared: TR.cs:977, `Dictionary<VariantInitExpr, (EnumVariantSymbol, LyrType, Expr?[])>`.
- Key/Value: `E.[v] { ... }` -> variant symbol (of the enum, maybe module B), enum type, payload value expressions (own nodes).
- Writers: `SetVariantInit` (TR.cs:1041); call site TC.Meta.cs:1165.
- Readers: FL.cs:6938.
- Parent: fall-through only.
- Class: a.
- Cross-module writes: none (CMW-1 possible).

#### _decidedIfs
- Declared: TR.cs:1016, `Dictionary<IfStmt, bool>`.
- Key/Value: `comptime if` statement decided inside a round -> chosen branch.
- Writers: `SetDecidedIf` (TR.cs:1028); call site TC.Statements.cs:789 (CheckIf).
- Readers: FL.cs:1850 (lowering).
- Parent: fall-through only.
- Class: a.
- Cross-module writes: none (CMW-1 possible).

#### _reparsedOwners
- Declared: TR.cs:1017, `Dictionary<Node, FunctionDecl>`.
- Key/Value: re-parsed round loop root (`fresh` ForInStmt) -> the function it was parsed again from (`_outerFunction`), so SemaRules can know its `mut`-ness.
- Writers: `SetReparsedOwner` (TR.cs:1022; ignores null owner). Call sites: TC.Meta.cs:406, 427, 455, 698, 736 (all in the round builders; NOT for expansion roots TC.Meta.cs:578 nor init-round rewrites).
- Readers: SemaRules.cs:66 only.
- Parent: fall-through only.
- Class: a - key and owner both belong to the same function (same module), unless the owner is itself a `fresh` default (then CMW-1, owner = expansion `fresh`).
- Cross-module writes: none for source-written loops (CMW-1 for loops nested in an expansion).

#### ReparsedRoots (auto-property, backing field is compiler generated)
- Declared: TR.cs:1046, `public List<Node> ReparsedRoots { get; } = []` (+ `AllReparsedRoots` TR.cs:1049 concatenating parent).
- Key/Value: list of re-parsed roots (round-loop copies and expanded default FunctionDecls), in discovery order. The list order has no identity meaning (only enumerated).
- Writers: direct `.Add` (public API, no method): TC.Meta.cs:410, 431, 460, 702, 740 (round loops of the checked function) and TC.Meta.cs:578 (expansion `fresh` in ExpandMetaDefaults).
- Readers: SemaRules.cs:61; WarningAnalyzer.cs:68, 93, 737. All read ONLY the own list (`ReparsedRoots`), never `AllReparsedRoots` (no readers of the latter found), so the analyzers see only roots of the current compilation.
- Parent: not copied; own list only (parent via `AllReparsedRoots`, unused).
- Class: a for the round roots (410/431/460/702/740); b for the expansion roots (578). Mixed table: needs a split (round roots per module, expansion roots per pair) for an incremental design.
- Cross-module writes: CROSS-MODULE WRITE: TC.Meta.cs:578 - copy of interface module B's default added while processing a conformer of module A.

#### NoCaptures (static)
- Declared: TR.cs:680, `private static readonly IReadOnlyList<Symbol> NoCaptures = []`.
- Immutable shared empty-list sentinel returned by `CapturesOf` (TR.cs:694) when no entry exists. Not state.
- Class: n/a (constant; neither module- nor program-owned data; nothing to drop or recompute).

---
