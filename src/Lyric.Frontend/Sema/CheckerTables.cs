namespace Lyric.Sema;

/// <summary>Whose a table of the checker is, for the checker that works per module (strand F, F1).</summary>
public enum TableClass
{
    /// <summary>Every entry is keyed by a node or symbol of one module and written while that module is
    /// checked: dropping the entries of a module and checking it again rebuilds them, and no other
    /// module's entry is touched.</summary>
    Module,

    /// <summary>The program's: the content spans modules (the registry of conformances and blocks, an
    /// order that is an identity, what is written into a header every module shares) or the entry's
    /// key belongs to a module other than the one being checked.</summary>
    Program,

    /// <summary>Recomputed from other state at no cost but time, or working state of one function or
    /// expression that is empty between two checks. A cache that records "said once" for a diagnostic
    /// is one too, but see <see cref="TableClassification.CrossModule"/>.</summary>
    Cache,

    /// <summary>Not state: a table filled once and never written.</summary>
    Constant,
}

/// <param name="Owner"><c>TypeChecker</c> or <c>TypeResult</c>.</param>
/// <param name="Name">The field's name; an auto-property's, without its backing field's decoration.</param>
/// <param name="CrossModule">Whether a module's check writes into an entry about another module
/// (the evidence is in <c>docs/internals/checker-tables.md</c>).</param>
/// <param name="Why">One line of evidence; the document has the writers and the readers.</param>
public sealed record TableClassification(string Owner, string Name, TableClass Class, bool CrossModule, string Why);

/// <summary>
/// Every collection the checker keeps — the fields of <c>TypeChecker</c> and the tables of
/// <c>TypeResult</c> — with the class it has. Two tests hold it to the code
/// (<c>CheckerTablesTests</c>): a collection field without a row is red, and so is a row without a
/// field. A new table is classified here, with the evidence in the document, before it is merged.
/// </summary>
public static class CheckerTables
{
    public static readonly IReadOnlyList<TableClassification> All =
    [
        new("TypeChecker", "_askedForValue", TableClass.Cache, false, "recursion guard, always removed in finally, empty between calls."),
        new("TypeChecker", "_callees", TableClass.Module, false, "key is a node of the code being checked and only written while checking it; consumer is a global post pass …"),
        new("TypeChecker", "_witnessWordsSaid", TableClass.Cache, true, "report-once dedup for a diagnostic"),
        new("TypeChecker", "_globals", TableClass.Module, false, "key symbol declared in the module being processed, written only in that module's …"),
        new("TypeChecker", "_expanding", TableClass.Cache, false, "recursion guard, empty between calls."),
        new("TypeChecker", "_cyclic", TableClass.Cache, true, "report-once dedup"),
        new("TypeChecker", "_reportedThrows", TableClass.Cache, true, "report-once dedup"),
        new("TypeChecker", "_operatorTarget", TableClass.Cache, false, "hand-off from desugar to the immediately following CheckExpr(meant); keys are freshly created nodes (belong …"),
        new("TypeChecker", "_typedReceiver", TableClass.Cache, false, "same hand-off pattern as _operatorTarget; fresh nodes."),
        new("TypeChecker", "_calleePosition", TableClass.Cache, false, "per-node mark set immediately before CheckExpr(callee) and consulted during that …"),
        new("TypeChecker", "_callOfCallee", TableClass.Cache, false, "lookup context for the current call; read only while the callee is being …"),
        new("TypeChecker", "_askable", TableClass.Cache, false, "lexically scoped stack-like state."),
        new("TypeChecker", "_yieldInference", TableClass.Cache, false, "per-lambda working state."),
        new("TypeChecker", "_returnInference", TableClass.Cache, false, "per-lambda working state."),
        new("TypeChecker", "_narrowed", TableClass.Cache, false, "flow-sensitive per-function state, reset at every function body …"),
        new("TypeChecker", "_loops", TableClass.Cache, false, "per-function stack."),
        new("TypeChecker", "_activeLocalImports", TableClass.Cache, false, "lexically scoped working state, emptied at block exit"),
        new("TypeChecker", "_foldedConstants", TableClass.Module, false, "written only for statics of the module being computed; read cross-module only in init …"),
        new("TypeChecker", "_whoseAsked", TableClass.Cache, true, "report-once dedup"),
        new("TypeChecker", "_writtenSets", TableClass.Cache, true, "memo/identity cache; can be recreated (but then _checkedSets entries must go with it, since the clause …"),
        new("TypeChecker", "_checkedSets", TableClass.Cache, true, "report-once dedup"),
        new("TypeChecker", "_bareRefused", TableClass.Cache, false, "hand-off within one call check."),
        new("TypeChecker", "_typeBodies", TableClass.Cache, false, "pure cache recomputable from _comp.Modules; never invalidated, so it goes stale if modules or types are …"),
        new("TypeChecker", "_typeTests", TableClass.Cache, false, "helper for narrowing within the same condition"),
        new("TypeChecker", "_askedInterfaces", TableClass.Program, false, "the consumer crosses modules: interfaces from tests in any module are combined with the expression types of …"),
        new("TypeChecker", "_exportSymbols", TableClass.Program, false, "whole-program uniqueness of C symbols across modules; entries of a cached module are not loaded (only …"),
        new("TypeChecker", "_headerTypes", TableClass.Program, true, "dedups program-wide header output; the entries are types that may live in other modules than the exporting …"),
        new("TypeChecker", "_headerTypesDone", TableClass.Program, true, "with _headerTypes: which layout structs the shared C header already …"),
        new("TypeChecker", "_delegatedCloseables", TableClass.Cache, false, "a work list filled and drained (Clear) inside the one program-wide BindAssociatedTypes() call; empty between …"),
        new("TypeChecker", "_boundChecks", TableClass.Cache, false, "transient phase queue, drained and cleared in the same method that fills …"),
        new("TypeChecker", "_worldBlocks", TableClass.Cache, false, "pure cache of _comp.Extensions.Blocks, rebuilt on count change (note: invalidated only by count, not …"),
        new("TypeChecker", "_answerProbes", TableClass.Cache, false, "\"currently asking\" re-entrancy guard, empty outside the call."),
        new("TypeChecker", "_chains", TableClass.Cache, false, "memo of a pure function of the interface symbol and the interface/parent declarations (\"worked out once per …"),
        new("TypeChecker", "_blockProbes", TableClass.Cache, false, "re-entrancy guard, empty outside BlockConforms."),
        new("TypeChecker", "_givenBeside", TableClass.Cache, false, "memo; value depends on OTHER blocks of the whole compilation (foreach other in _comp.Extensions.Blocks), so …"),
        new("TypeChecker", "_openReceivers", TableClass.Cache, false, "key is an expression node of the code currently checked, written and read by the same call check …"),
        new("TypeChecker", "_metaPending", TableClass.Cache, false, "scoped \"currently inside the pending body\" flag set (Add/Remove paired around the body …"),
        new("TypeChecker", "_metaAttributeCalls", TableClass.Module, false, "each entry is a call node of the code being checked in the writing module, written only while checking that …"),
        new("TypeChecker", "_metaPendingEver", TableClass.Module, false, "keys are LocalSymbols declared in the function body being checked (loop var); written in that body's check …"),
        new("TypeChecker", "_roundOwner", TableClass.Module, false, "keyed by loop-variable LocalSymbols of the function being checked, written/read while checking that …"),
        new("TypeChecker", "_inheritedDefaults", TableClass.Program, true, "check-run but entries span modules) — Iface/Member belong to module B (interface), Conformer to module A, At …"),
        new("TypeChecker", "_tokens", TableClass.Cache, false, "lazily lexed cache of file text (recomputable from _comp.Sources); keys can be files of any module …"),
        new("TypeChecker", "_contextless", TableClass.Cache, false, "per-function (or per-top-level unit) working list, judged when the unit is done; nothing outlives it except …"),
        new("TypeChecker", "_unsafeOperations", TableClass.Cache, false, "transient stack, balanced in CheckBlock's try/finally."),
        new("TypeChecker", "_walked", TableClass.Cache, false, "transient per-block stack, popped at block end."),
        new("TypeChecker", "_boundsChecked", TableClass.Cache, false, "duplication cache) with a correctness side effect: dropping it only makes the bounds check run (and, if …"),
        new("TypeChecker", "_blockTargets", TableClass.Cache, false, "lazily built cache of all blocks' targets; never refreshed after first use (stale if blocks are added later …"),
        new("TypeChecker", "_aliasBodies", TableClass.Cache, false, "lazy whole-program cache recomputable from the ASTs; (would need per-module partition or invalidation for …"),
        new("TypeChecker", "_compilerWritten", TableClass.Cache, false, "nodes are freshly created by the checker while checking code of the current module and consumed only when …"),
        new("TypeChecker", "LayoutForms", TableClass.Constant, false, "constant."),
        new("TypeChecker", "CKeywords", TableClass.Constant, false, "constant."),
        new("TypeChecker", "JoinRoots", TableClass.Cache, false, "global mutable CACHE/side table (weak, keyed by symbol identity, so entries are per compilation and die with …"),
        new("TypeChecker", "EmptySubst", TableClass.Constant, false, "must stay empty; mutable type, so a latent hazard if any callee mutated a passed map (none …"),
        new("TypeChecker", "CompilerInstructions", TableClass.Constant, false, "constant."),
        new("TypeResult", "_types", TableClass.Module, false, "every key is an expression node, written while that node is checked, and the entry stays attached to the …"),
        new("TypeResult", "_refs", TableClass.Module, true, "key node is in the module being checked"),
        new("TypeResult", "_globals", TableClass.Module, false, "key symbol declared in the module being processed, written only in that module's …"),
        new("TypeResult", "_exhaustiveMatches", TableClass.Module, false, "current-node write."),
        new("TypeResult", "ComptimeSites", TableClass.Program, false, "the order across the whole program is the identity"),
        new("TypeResult", "Exports", TableClass.Program, false, "entries are keyed by a function of one module, but the list order is the header's order, and symbol …"),
        new("TypeResult", "CHeaderTypes", TableClass.Program, true, "program-wide ordered list with checker-local dedupe state; content depends on which export met a type …"),
        new("TypeResult", "Quotes", TableClass.Cache, false, "an ordered duplicate of the keys of _quoteModule, with no reader"),
        new("TypeResult", "_quoteModule", TableClass.Module, false, "key in the module's AST, value that module's name"),
        new("TypeResult", "_attributeValues", TableClass.Module, false, "key attribute on a declaration of the module being checked (blocks …"),
        new("TypeResult", "_localImportBindings", TableClass.Module, false, "key in the module's body; a re-check of the same statement appends duplicates (no dedupe), but only within …"),
        new("TypeResult", "_localImportModules", TableClass.Module, false, "a."),
        new("TypeResult", "_callerExpr", TableClass.Module, false, "key is a param of a function declared in the module being checked."),
        new("TypeResult", "_cstrArguments", TableClass.Module, false, "a."),
        new("TypeResult", "_adaptedConstants", TableClass.Module, false, "a."),
        new("TypeResult", "_cCallbacks", TableClass.Module, false, "a."),
        new("TypeResult", "_callbackUserdata", TableClass.Module, false, "a."),
        new("TypeResult", "_librarySymbols", TableClass.Module, false, "a."),
        new("TypeResult", "_callerPlace", TableClass.Module, false, "a."),
        new("TypeResult", "_openBlockArguments", TableClass.Module, false, "a."),
        new("TypeResult", "_implicitInstances", TableClass.Module, false, "a."),
        new("TypeResult", "_implicitExpected", TableClass.Module, false, "editor-facing side info; if the LSP no longer needs it, it is droppable (like …"),
        new("TypeResult", "_constraintInstances", TableClass.Module, false, "the key sits in the generic body (checked once, in its own …"),
        new("TypeResult", "_defaultCalls", TableClass.Module, false, "the key is synthesized from the call being checked."),
        new("TypeResult", "_assocAnswers", TableClass.Program, true, "it is a registry of conformance answers whose key combines symbols of three origins: the interface's module …"),
        new("TypeResult", "_blockAnswers", TableClass.Program, false, "\"the first block that reaches the type\" depends on the program-wide list order across …"),
        new("TypeResult", "_metaDefaults", TableClass.Module, false, "key in the interface's own module, written while checking it"),
        new("TypeResult", "_conformanceImpls", TableClass.Program, true, "keyed by (implementer, interface, member)"),
        new("TypeResult", "_blockConformances", TableClass.Program, true, "demand-driven registry, written wherever a question is asked, including during lowering, and with entries …"),
        new("TypeResult", "_witnessArguments", TableClass.Program, true, "same origin as _conformanceImpls"),
        new("TypeResult", "_delegations", TableClass.Module, false, "the implementer is the type declared in the module being checked"),
        new("TypeResult", "_throwingPulls", TableClass.Module, false, "a."),
        new("TypeResult", "_bodyYields", TableClass.Module, false, "a."),
        new("TypeResult", "_generatorLambdas", TableClass.Module, false, "a."),
        new("TypeResult", "_spreads", TableClass.Module, false, "a."),
        new("TypeResult", "_recordQueries", TableClass.Module, false, "a."),
        new("TypeResult", "_declaredThrows", TableClass.Module, false, "key function in the module being checked"),
        new("TypeResult", "_callThrows", TableClass.Module, false, "a."),
        new("TypeResult", "_catchTypes", TableClass.Module, false, "a."),
        new("TypeResult", "_catchSets", TableClass.Module, false, "key is a CatchClause inside the checked function, written in the same function …"),
        new("TypeResult", "_typesTested", TableClass.Module, false, "leaning: effectively only read by the checker right after writing it, for a …"),
        new("TypeResult", "_throwsAtCall", TableClass.Module, false, "key is the FunctionDecl itself, written when that function is …"),
        new("TypeResult", "_typeSets", TableClass.Module, false, "same function."),
        new("TypeResult", "_patternAliases", TableClass.Module, false, "key pattern is in the checked function; foreign alias is only the value (read dependency on B's alias …"),
        new("TypeResult", "_shorthands", TableClass.Module, false, "a."),
        new("TypeResult", "_captures", TableClass.Module, false, "key lambda and captured symbols are all inside one function."),
        new("TypeResult", "_methodValues", TableClass.Module, false, "a."),
        new("TypeResult", "_boxed", TableClass.Module, false, "symbol is created and used in one function (decide via …"),
        new("TypeResult", "_operatorCalls", TableClass.Module, false, "key is the operator node in the checked code; callee identity is only …"),
        new("TypeResult", "_forIns", TableClass.Module, false, "a."),
        new("TypeResult", "_interpolations", TableClass.Module, false, "string's own nodes; helper calls point into std.core only as …"),
        new("TypeResult", "_indexed", TableClass.Module, false, "a."),
        new("TypeResult", "_rangesThroughViews", TableClass.Module, false, "a."),
        new("TypeResult", "_literalsInto", TableClass.Module, false, "a."),
        new("TypeResult", "_typeArguments", TableClass.Module, false, "key is the call node in the checked module; callee generic function may be in module B but nothing is …"),
        new("TypeResult", "_arranged", TableClass.Module, false, "a."),
        new("TypeResult", "_inlineLambdas", TableClass.Module, false, "a."),
        new("TypeResult", "_metaFrom", TableClass.Module, false, "for source-written queries the value equals the module containing the …"),
        new("TypeResult", "_metaSites", TableClass.Module, false, "a."),
        new("TypeResult", "_metaRounds", TableClass.Module, false, "decisive test passes (key and reparsed nodes are in module M's function); depends on B's declarations for …"),
        new("TypeResult", "_fieldMembers", TableClass.Module, false, "a (the key node is in a round body of the checked function)."),
        new("TypeResult", "_knownFields", TableClass.Module, false, "symbol belongs to the function being checked (reparsed copy)"),
        new("TypeResult", "_expansions", TableClass.Program, true, "the key pairs two modules; written in a whole-program post-phase, not while checking either module's own …"),
        new("TypeResult", "_metaFromConformer", TableClass.Module, false, "written when interface module B's default body is checked; key in …"),
        new("TypeResult", "_knownVariants", TableClass.Module, false, "a (symbol of the reparsed round in the checked function)."),
        new("TypeResult", "_knownPayloads", TableClass.Module, false, "internal helper state of the round, c-leaning: only read while the same function is …"),
        new("TypeResult", "_knownMembers", TableClass.Module, false, "a."),
        new("TypeResult", "_knownParams", TableClass.Module, false, "a."),
        new("TypeResult", "_aliasAsked", TableClass.Module, false, "a."),
        new("TypeResult", "_variantTests", TableClass.Module, false, "a."),
        new("TypeResult", "_payloadAccesses", TableClass.Module, false, "a."),
        new("TypeResult", "_rewrites", TableClass.Module, false, "a."),
        new("TypeResult", "_variantInits", TableClass.Module, false, "a."),
        new("TypeResult", "_decidedIfs", TableClass.Module, false, "a."),
        new("TypeResult", "_reparsedOwners", TableClass.Module, false, "key and owner both belong to the same function (same module), unless the owner is itself a fresh default …"),
        new("TypeResult", "ReparsedRoots", TableClass.Program, true, "a for the round roots (410/431/460/702/740); b for the expansion roots …"),
        new("TypeResult", "NoCaptures", TableClass.Constant, false, "n/a (constant; neither module- nor program-owned data; nothing to drop or …"),
    ];
}
