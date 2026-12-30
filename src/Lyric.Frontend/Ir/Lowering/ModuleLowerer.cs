using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Ir.Lowering;

/// <summary>
/// What a lowering run measured about itself, for callers that show a timing table.
///
/// <para>Only verification, and only because the verifier is the expensive part and runs at two
/// points inside the lowering — a caller can no longer bracket it from outside. Everything else a
/// caller can time around the call.</para>
/// </summary>
public sealed class LoweringTimings
{
    /// <summary>The sum of both verification runs. Zero when none ran.</summary>
    public TimeSpan Verification { get; internal set; }

    /// <summary>Whether verification ran at all — distinct from a duration of zero, which a fast
    /// enough check on a small module really can be.</summary>
    public bool Verified { get; internal set; }

    /// <summary>How many times the verifier ran: one when nothing optimized the module, two when
    /// something did. A reader of the timing table is owed the difference — the second run is why
    /// the release profile pays roughly twice what the debug profile pays for the same line.</summary>
    public int Runs { get; internal set; }
}

/// <summary>
/// The entry point of the lowering: a type-checked compilation to an <see cref="IrModule"/>.
///
/// <para>TWO PASSES. Pass 1 assigns every function to be lowered its <see cref="FunctionId"/>, pass 2
/// lowers the bodies. Without the split every forward call and every (mutual) recursion fails, because
/// the target would have no id while the call is lowered. The same solution as the two-pass
/// declaration in the resolver.</para>
///
/// <para>THE VERIFIER RUNS AS ACCEPTANCE, AND IT RUNS TWICE. A finding is a bug in this lowering or
/// in an optimization rather than a user diagnostic, which is why <see cref="IrVerifier.VerifyOrThrow"/>
/// throws — and which of the two it is, only the position tells: once on what the lowering produced,
/// once on what the passes left of it. It used to run once, at the very end, and that hid a whole
/// class of finding: an extension overload that collided with its sibling in the symbol table was
/// inlined into its only caller, pruned as unreachable, and verified clean. Always on in tests;
/// otherwise <see cref="Pipeline.VerifiesIr"/> decides, as LLVM's verifier is on in assert builds
/// and runs BETWEEN passes when it is.</para>
///
/// <para>WHAT IS SKIPPED: bodyless declarations, which have nothing to lower, and generic functions.
/// The latter need the worklist monomorphization — one instance per concrete type argument tuple,
/// starting from the roots. A call to a skipped function finds no id and reports that as
/// <c>LYR-ICE0002</c> rather than silently producing wrong code.</para>
/// </summary>
public static class ModuleLowerer
{
    /// <summary>How often the downstream tables are drained in turn before the compiler gives up. Every
    /// round has to produce something new, or the loop ends anyway; the bound only catches two tables
    /// feeding each other forever.</summary>
    private const int MaxLoweringRounds = 100;

    /// <summary>A pass-1 function's substitution: none — but an interface's member, whose 'Self'
    /// is the interface here: the default as a value of the interface reaches it, through the
    /// table. Its instances per conformer bind 'Self' to the conformer.</summary>
    private static Dictionary<GenericParamSymbol, LyrType> SelfSubstitution(TypeSymbol? receiver) =>
        receiver is { Kind: TypeSymbolKind.Interface, SelfParam: { } self }
            ? new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance) { [self] = new NamedRef(receiver) }
            : NoSubstitution;

    internal static readonly Dictionary<GenericParamSymbol, LyrType> NoSubstitution =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Does the verifier run when the caller says nothing else? Yes in debug builds, no in release,
    /// and <c>LYRIC_VERIFY_IR</c> overrides both — as LLVM's verifier is on in assert builds and
    /// reachable by flag otherwise.
    ///
    /// <para>The variable is not a convenience. Every CI job of this repository builds
    /// <c>--configuration Release</c>, so until it existed the verifier ran on no path that went
    /// through <c>SourceCompiler</c>: not the tooling tests, not the conformance suite, not the
    /// examples. The unit tests escaped that only because all 92 of them pass <c>verify:</c>
    /// explicitly.</para>
    ///
    /// <para>Measured over 400 functions and 18,400 instructions: lowering with verification takes
    /// 30 ms, without it 2.8 ms. The check is therefore 90% of the total time, most of it in the
    /// availability data flow, which allocates hash sets per block and iterates to a fixed point.</para>
    ///
    /// <para>What a build without it gets wrong, nothing later catches: the C compiler sees only what
    /// is left of the mistake. A new invariant belongs in the verifier, and the CI always runs it.</para>
    ///
    /// <para>The condition itself lives in <see cref="Pipeline.VerifiesIr"/>: it also decides which
    /// phases <c>--verbose</c> lists, and the tooling tests ask that question too.</para>
    /// </summary>
    public static bool VerifyByDefault => Pipeline.VerifiesIr;

    /// <summary>Lowers the compilation. Returns <c>null</c> when scope boundaries were reported as
    /// <c>LYR-ICE0002</c>; the cause then stands in <paramref name="de"/>.</summary>
    /// <param name="verify"><c>null</c> means <see cref="VerifyByDefault"/>. Tests set the value
    /// explicitly, so their result does not depend on the build configuration.</param>
    /// <param name="optimize">Whether the optimizations run at all. Off in the debug profile and in
    /// tests that pin the SHAPE of lowered code — a test about monomorphization asserts an instance
    /// the inliner would fold away, and turning the optimizer off there keeps the test about its
    /// subject.</param>
    /// <param name="libraryRoots">Whether a compile WITHOUT an entry point prunes from its `pub`
    /// functions (§4.6 of the specification, since 2.0). The drivers pass <c>true</c>; the default
    /// stays <c>false</c> so a test lowering a bare snippet keeps every function it wrote.</param>
    /// <param name="passes">Which of the optimizations run when <paramref name="optimize"/> is on.
    /// A diagnostic switch takes one out to bisect a finding; without <paramref name="optimize"/>
    /// the set is not consulted.</param>
    /// <param name="comptime">How <c>comptime</c> sites lower: <c>null</c> as their inner
    /// expression (a check), hoisted into evaluator functions, or replaced by evaluated values.
    /// See <see cref="ComptimeTable"/>.</param>
    /// <param name="timings">Filled with what the run spent on verification, for <c>--verbose</c>.
    /// The caller used to lower with <c>verify:false</c> and verify itself just to time the step;
    /// that stopped working the moment one of the two runs had to happen mid-pipeline. The same
    /// shape as the module loader, which also times itself and lets its caller subtract.</param>
    /// <param name="maxInstances">How many instances of generic functions the module may ask for
    /// before the lowering gives up; a test sets a lower count.</param>
    public static IrModule? Lower(Compilation compilation, BindingResult binding, TypeResult types,
        DiagnosticEngine de, bool? verify = null, bool optimize = true, bool libraryRoots = false,
        IrPasses passes = IrPasses.All, ComptimeTable? comptime = null, LoweringTimings? timings = null,
        int maxInstances = InstanceTable.DefaultMaxInstances, Func<ModuleSymbol, bool>? fastMath = null)
    {
        try
        {
            return LowerCore(compilation, binding, types, de, verify, optimize, libraryRoots, passes, comptime, timings, maxInstances, fastMath);
        }
        finally
        {
            CompilerPosition.End();
        }
    }

    private static IrModule? LowerCore(Compilation compilation, BindingResult binding, TypeResult types,
        DiagnosticEngine de, bool? verify, bool optimize, bool libraryRoots,
        IrPasses passes, ComptimeTable? comptime, LoweringTimings? timings, int maxInstances,
        Func<ModuleSymbol, bool>? fastMath)
    {
        // Receiver == null means a free function or a 'static fn'. Otherwise the type whose instance is
        // passed as parameter 0.
        var pending = new List<(FunctionDecl Decl, string Name, TypeSymbol? Receiver, TypeNode? ExtendTarget)>();
        var macroRoots = new List<FunctionId>(); // the macros of an expansion round
        var ids = new Dictionary<FunctionSymbol, FunctionId>(ReferenceEqualityComparer.Instance);
        var imports = new ImportTable();
        var typeTable = new TypeTable(binding) { Compilation = compilation, Types = types, Comptime = comptime };
        typeTable.Floats = FloatPermissions.Of(compilation, types, fastMath);
        var globals = new GlobalTable();
        var exportRoots = new List<FunctionId>();
        FunctionId? entry = null;
        var failed = false;
        // the functions C calls (@Export): roots of every build, the program's and the library's
        var exported = new Dictionary<FunctionDecl, CExport>(ReferenceEqualityComparer.Instance);
        foreach (var export in types.Exports) exported[export.Function] = export;
        var exports = new List<IrExport>();

        // Pass 1: the function table. The order is module order then declaration order and therefore
        // deterministic; FunctionIds index the list the C is emitted from.
        // what the build leaves out gets no id, no body and no slot
        bool Built(Decl decl) => comptime?.Inactive is not { } inactive || !inactive.IsInactive(decl);

        foreach (var module in compilation.Modules)
        {
            CompilerPosition.Check();
            foreach (var decl in compilation.AstOf(module).Declarations)
            {
                if (decl is not FunctionDecl function || !Built(function)) continue;

                // A GENERIC native is a template rather than a row: one import per type argument
                // tuple a call site asks for, built there and interned by name AND signature —
                // which the import table has distinguished since coroutines, whose 'isDone' is
                // emitted once per coroutine signature and answered by one runtime function.
                if (function.Generics.Length > 0)
                {
                    if (function.Body is null && compilation.IsNative(module)
                        && module.Members.FunctionFor(function.Name, function) is { } nativeTemplate)
                        imports.DeclareTemplate(nativeTemplate,
                            NameMangling.ForFunction(module, function.Name), function, module);
                    continue;
                }

                if (module.Members.FunctionFor(function.Name, function) is not { } symbol) continue;

                // Bodyless in a stdlib module means a native declaration. The signature is in Lyric, the
                // implementation lives in the runtime, under that name. In user code the
                // sema already rejected this as LYR-SEM0051.
                if (function.Body is null)
                {
                    // An 'extern' declaration is a native the PROGRAM declares: the import is
                    // named after the ABI and the symbol rather than after the module — 'C:abs'.
                    if (!compilation.IsNative(module) && function.Extern is null) continue;

                    // Caught rather than thrown: a native signature with a type the lowering does not
                    // know is a scope boundary like any other, and the user should see a diagnostic with
                    // a position rather than a compiler crash.
                    try
                    {
                        var aliases = LocalAliases(compilation, module);
                        // A C function takes its parameters as C does: a struct whole, by value, and
                        // each value in the form C holds it — never flattened, which is the
                        // runtime's own natives' wire.
                        if (function.Extern is { Abi: "C" } cSpec)
                        {
                            var cTypes = function.Parameters
                                .Select(p => typeTable.Lower(ResolveLocalAliases(p.Type, aliases, binding)!)).ToArray();
                            var cReturn = function.ReturnType is { } written
                                ? typeTable.Lower(ResolveLocalAliases(written, aliases, binding)!)
                                : new IrScalarType(IrScalar.Void);
                            imports.Declare(symbol, new IrImport(NameMangling.ForExtern(cSpec, function.Name), cTypes, cReturn)
                                {
                                    CParams = [.. cTypes.Select(t => CFormOf(t, typeTable, compilation))],
                                    CReturn = CFormOf(cReturn, typeTable, compilation),
                                    CVariadic = function.CVariadic is not null,
                                    StdName = compilation.IsNative(module) ? NameMangling.ForFunction(module, function.Name) : null,
                                    Declared = compilation.IsNative(module) ? null : function.Span,
                                },
                                new ImportShape([.. cTypes.Select(t => new ImportParam(t, null, []))], null));
                            continue;
                        }

                        var (flattened, parameters) = LowerNativeParameters(module, function,
                            typeTable, aliases, binding);

                        // A struct RETURN wires as void plus a trailing out-parameter of the
                        // struct's type; the call site passes a hidden buffer and copies the
                        // value out. See ImportReturn.
                        var returnNode = ResolveLocalAliases(function.ReturnType, aliases, binding);
                        var returned = NativeStructParameter(module, returnNode, typeTable, binding);
                        var wireReturn = returned is { } r
                            ? new IrScalarType(IrScalar.Void)
                            : NativeType(returnNode, typeTable);
                        if (returned is { } outParam)
                            flattened = [.. flattened, outParam.Declared];

                        imports.Declare(symbol, new IrImport(
                            NameMangling.ForFunction(module, function.Name),
                            flattened, wireReturn),
                            new ImportShape(parameters, returned is { } ret
                                ? new ImportReturn(ret.Struct!.Value, ret.Fields)
                                : null));
                    }
                    catch (UnsupportedConstructException ex)
                    {
                        LoweringDiagnostics.ReportUnsupported(de, ex);
                        failed = true;
                    }
                    continue;
                }

                // a macro is lowered for its expansion only: in the hoisting pass of
                // a round, and only when the expander names it; the program never calls one, and
                // its body reads syntax the gate refuses at run time
                if (function.IsMacro && !(comptime is { Hoist: true, MacroRoots: { } wanted } && wanted.Contains(symbol))) continue;

                var id = new FunctionId(pending.Count);
                ids[symbol] = id;
                pending.Add((function, NameMangling.ForFunction(module, function.Name)
                    + OverloadSuffixFor(module.Members, function), null, null));
                if (function.IsMacro) macroRoots.Add(id);

                // A library's surface: the pub functions of the COMPILED modules, never the standard
                // library's — its pubs rooting would keep every program whole. Ids in 'pending' are
                // final (position is the id), so recording them here is safe.
                if (libraryRoots && function.IsPublic && !compilation.IsNative(module))
                    exportRoots.Add(id);

                // An export: C's values come in and go back in their forms, as a C function's go
                // out and come back.
                if (exported.TryGetValue(function, out var exportedAs))
                {
                    try
                    {
                        var aliases = LocalAliases(compilation, module);
                        var parameters = function.Parameters
                            .Select(p => typeTable.Lower(ResolveLocalAliases(p.Type, aliases, binding)!)).ToArray();
                        var returned = function.ReturnType is { } written
                            ? typeTable.Lower(ResolveLocalAliases(written, aliases, binding)!)
                            : new IrScalarType(IrScalar.Void);
                        exports.Add(new IrExport(id, exportedAs.Symbol, [.. parameters.Select(t => CFormOf(t, typeTable, compilation))],
                            CFormOf(returned, typeTable, compilation), function.Throws is not null));
                        exportRoots.Add(id);
                    }
                    catch (UnsupportedConstructException ex)
                    {
                        LoweringDiagnostics.ReportUnsupported(de, ex);
                        failed = true;
                    }
                }

                // The entry contract: exactly one 'main' per executable. The sema checked that it is
                // unique; here it is only recorded — the entry module's, where the compilation knows
                // one (in Lyric 5 a 'main' elsewhere is an ordinary function). A library C links
                // starts from nothing of its own.
                if (function.Name != "main" || compilation.Library) continue;
                if (compilation.Entry is not null && !compilation.IsEntry(module)) continue;
                // of several programs in one compilation, each 'main' is a root
                if (compilation.Entries.Count > 1) exportRoots.Add(id);

                if (function.Parameters.Length == 0) { entry = id; continue; }

                // There are two forms: 'fn main(): int' and 'fn main(args: string[]): int'. The second
                // gets its array from the runtime, which reads the form from the entry's signature.
                if (function.Parameters is [{ Type: ArrayType { Element: NamedType arg } }]
                    && arg.Path[^1] == "string")
                {
                    entry = id;
                    continue;
                }

                LoweringDiagnostics.ReportUnsupported(de, LoweringDiagnostics.Untranslatable, function.Span,
                    "'main' takes either no parameters or exactly one 'string[]'");
                failed = true;
            }

            // Methods are ordinary functions with the receiver as parameter 0, the same convention as
            // CIL. The difference between an instance and a static method is therefore the parameter list
            // alone, and the vtable only has to decide WHICH function is called, not what it looks like.
            foreach (var decl in compilation.AstOf(module).Declarations.Where(Built))
            {
                CompilerPosition.Check();
                // Classes and enums both carry methods; for the lowering they are the same case, with the
                // receiver as parameter 0, only the member list sits elsewhere in the AST.
                var (typeName, members) = decl switch
                {
                    ClassDecl c when c.Generics.Length == 0 => (c.Name, c.Members),
                    StructDecl v when v.Generics.Length == 0 => (v.Name, v.Members),
                    EnumDecl e when e.Generics.Length == 0 => (e.Name, e.Methods.Cast<Decl>().ToArray()),
                    // The default methods of an interface are ordinary functions with the receiver as
                    // parameter 0, except that its static type is the interface itself. A 'this.foo()'
                    // inside therefore becomes a callvirt, which is right: which implementation runs is
                    // settled only at runtime. Abstract methods without a body fall through the body check
                    // below.
                    InterfaceDecl i when i.Generics.Length == 0 => (i.Name, i.Members.Cast<Decl>().ToArray()),
                    _ => (null, null),
                };
                if (typeName is null || members is null) continue;
                if (module.Members.LookupLocal(typeName) is not TypeSymbol type) continue;
                // A constraint-only interface has no table, and its defaults exist only as
                // instances per conformer; lowered once with 'Self' the interface, one naming 'Self'
                // beyond 'this' would not even lower.
                if (type.Kind == TypeSymbolKind.Interface && types.ValueInterface?.Invoke(type) == false) continue;

                foreach (var member in members)
                {
                    if (member is not FunctionDecl method) continue;
                    if (method.Generics.Length > 0) continue;
                    if (type.Members.FunctionFor(method.Name, method) is not { } symbol) continue;

                    if (method.Body is null) continue;

                    ids[symbol] = new FunctionId(pending.Count);
                    pending.Add((method, NameMangling.ForMethod(module, typeName, method.Name)
                            + OverloadSuffixFor(type.Members, method),
                        method.IsStatic ? null : type, null));
                }
            }
        }

        // extend blocks get NO ids here. An extension method is requested at its first call
        // (ExtensionTable), the same worklist shape as for lambdas and monomorphized instances and for
        // the same reason: only what is used should stand in the program.

        // Globals are collected BEFORE the bodies: a function may read a constant that stands further
        // down in the source. The same two-phase shape as for the FunctionIds.
        CompilerPosition.Check();
        try
        {
            globals.Collect(compilation, types, typeTable, Built);
        }
        catch (UnsupportedConstructException ex)
        {
            LoweringDiagnostics.ReportUnsupported(de, ex);
            return null;
        }

        // Coroutine bodies come after the written functions and the initializer, lifted lambdas behind
        // them. The position IS the FunctionId, so the order has to be settled before the first body is
        // lowered: a lambda in the initializer (`let f = () => 1;`) would otherwise shift its own id.
        // All three kinds of downstream function share ONE counter: they grow simultaneously and without
        // bound, so none can reserve a range of its own.
        // No reserved slot for the global initializer anymore: it draws from this counter like
        // every other downstream function. The old '+1 if globals' broke the moment PASS 2 both
        // requested an extension AND created a global (a struct-return buffer does) — the
        // initializer then landed on an id the extension already held.
        // The evaluation pass: every comptime site becomes a parameterless function returning its
        // expression, and those functions are the module's ONLY roots. The pruning then keeps
        // exactly what the sites reach.
        var comptimeReturns = new Dictionary<FunctionDecl, IrType>(ReferenceEqualityComparer.Instance);
        // The hoisting pass keeps the program's own roots aside: a module
        // binding's site is evaluated only where the program reaches the binding.
        var realEntry = entry;
        var realRoots = exportRoots.ToList();
        var siteFunction = new Dictionary<int, int>();
        var siteGlobal = new Dictionary<int, GlobalSymbol>();
        if (comptime is { Hoist: true })
        {
            // a site that is one per instance is found where the program makes the instance, so
            // the program's own roots stay
            if (comptime.Only is not null || !types.HasPerInstanceSites) exportRoots.Clear();
            else if (entry is { } main) exportRoots.Add(main);
            entry = null; // this pass is no program: nothing of a program's is pruned away
            exportRoots.AddRange(macroRoots);
            // a constant's site is evaluated whether or not the program reads it
            var bindings = BindingSpans.Of(globals.Pending.Where(e => !e.Binding.IsConst).Select(e => (e.Binding.Span, e.Symbol)));
            for (var i = 0; i < types.ComptimeSites.Count; i++)
            {
                CompilerPosition.Check();
                var site = types.ComptimeSites[i];
                if (types.IsPerInstanceSite(site)) continue; // lowered by the instance that holds it
                if (comptime.Only is { } only && !only.Contains(site)) continue;
                var name = ComptimeTable.FunctionName(i);
                siteFunction[i] = pending.Count;
                if (bindings.Holding(site.Span) is { } holder) siteGlobal[i] = holder;
                var decl = new FunctionDecl(Visibility: VisibilityWord.Pub, IsMut: false, IsStatic: false, Name: name,
                    Generics: [], Parameters: [], ReturnType: null, Throws: null,
                    Body: new Block([new ReturnStmt(site.Inner, site.Span)], site.Span), Span: site.Span)
                    { NameSpan = site.Span };
                comptimeReturns[decl] = typeTable.Lower(types.TypeOf(site), site.Span);
                exportRoots.Add(new FunctionId(pending.Count));
                pending.Add((decl, name, null, null));
            }
        }

        var nextId = new FunctionIds(pending.Count);
        var coroutines = new CoroutineTable(nextId);
        var instances = new InstanceTable(nextId, compilation, maxInstances);
        typeTable.AssertedInstance = instances.RequireTypeAsserts;
        typeTable.InstanceChain = instances.Chain;
        var lambdas = new LambdaTable(nextId);
        var extensions = new ExtensionTable(nextId, compilation.Extensions);
        typeTable.Extensions = extensions;

        // Pass 2: the bodies. Scope boundaries are reported rather than thrown, so the user sees all the
        // missing constructs of their program in one run rather than one per call.
        var functions = new List<IrFunction>(pending.Count);
        var reported = new HashSet<(Span Span, string Message)>();
        var unending = false;
        // the files of the modules an expansion round has not expanded yet: their
        // bodies hold holes, nobody runs them this round, and each is lowered as a stub that
        // keeps its id and its signature
        var unexpandedFiles = comptime?.Unexpanded?.Select(m => compilation.AstOf(m).Span.File).ToHashSet();
        // 'comptime' alone: what the sites reach is lowered and the rest holds its id (see
        // ComptimeTable.SitesOnly)
        var sitesOnly = comptime is { Hoist: true, SitesOnly: true, MacroRoots: null, Unexpanded: null }
                        && (comptime.Only is not null || !types.HasPerInstanceSites)
                        && (!comptime.BuildFollows || (realEntry is not null && siteGlobal.Values.All(globals.IsEffectFree)));

        IrFunction? LowerPending(int index)
        {
            var (written, name, receiver, extendTarget) = pending[index];
            var decl = written.Body is { } held && unexpandedFiles?.Contains(written.Span.File) == true
                ? written with { Body = new Block([], held.Span) }
                : written;
            try
            {
                // A coroutine becomes TWO functions: the factory carries the written name and
                // returns the coroutine, the body is registered and appended at the end. '<'
                // cannot occur in a Lyric identifier, so the body's name collides with nothing.
                if (CoroutineReturn(decl) is not null)
                {
                    var body = FunctionLowerer.ForCoroutineBody(decl, $"{name}.<body>", receiver, types, ids,
                        imports, typeTable, SelfSubstitution(receiver), globals, lambdas, instances, receiverTypeNode: extendTarget);
                    return CoroutineFactory.Build(name, body.CoroutineType!, coroutines.Register(body),
                        body.Parameters, decl.Span);
                }

                return new FunctionLowerer(decl, name, types, ids, imports, typeTable,
                    SelfSubstitution(receiver), globals, lambdas, instances, receiver,
                    receiverTypeNode: extendTarget,
                    returnTypeOverride: comptimeReturns.GetValueOrDefault(written)).Run();
            }
            catch (UnsupportedConstructException ex)
            {
                // A scope boundary in the layout of a type hits every function using it, and it should be
                // reported once: the user should see all the MISSING CONSTRUCTS of their program, not
                // every place the same one is missing.
                if (reported.Add((ex.Span, ex.Message)))
                    LoweringDiagnostics.ReportUnsupported(de, ex);
                failed = true;
                // Once the instances are used up, every function that asks for one more would say so.
                if (ex.Code == LoweringDiagnostics.Unending) unending = true;
                return null;
            }
        }

        // The work list of the narrow pass: a function enters it when an instruction lowered so far
        // names it, or a row of a type made into an interface value does — as the pruning reaches.
        var waiting = new Stack<int>();
        var asked = new bool[sitesOnly ? pending.Count : 0];
        var lifted = new HashSet<int>();
        void Want(FunctionId id)
        {
            if (id.Value >= asked.Length || asked[id.Value]) return;
            asked[id.Value] = true;
            waiting.Push(id.Value);
        }
        void Scan(IrFunction function)
        {
            foreach (var block in function.Blocks)
                foreach (var op in block.Insts)
                {
                    if (Reachability.NamedBy(op) is { } named) Want(named);
                    if (op is MakeInterface made) lifted.Add(made.Concrete.Value);
                }
        }
        void LowerWanted()
        {
            while (!unending && waiting.Count > 0)
            {
                var index = waiting.Pop();
                if (LowerPending(index) is not { } function) continue;
                functions[index] = function;
                Scan(function);
            }
        }

        if (sitesOnly)
        {
            for (var index = 0; index < pending.Count; index++)
                functions.Add(new IrFunction(pending[index].Name, new IrScalarType(IrScalar.Void), 0, [], [], []) { Elided = true });
            foreach (var root in exportRoots) Want(root);
            LowerWanted();
        }
        else
        {
            for (var index = 0; index < pending.Count && !unending; index++)
                if (LowerPending(index) is { } function) functions.Add(function);
        }

        // A skipped function would shift the FunctionIds of the following ones, so the module build is
        // beyond saving. No partial result is returned.
        if (failed) return null;

        // The initializer is BUILT here — its lambdas and instances must be requested before the
        // drain rounds — but it lands in the downstream batch and merges by id like the rest.
        FunctionId? globalInit = null;
        var downstreamSeed = new List<(FunctionId Id, IrFunction Function)>();
        var initializerOf = new Dictionary<int, FunctionId>();
        if (!globals.IsEmpty)
        {
            try
            {
                globalInit = nextId.Next();
                downstreamSeed.Add((globalInit.Value,
                    GlobalInitializer.Build(globals, types, ids, imports, typeTable, lambdas, instances)));
                // The hoisting pass gives each global an initializer of its own as well, which the
                // interpreter runs at the global's first access; roots, so the pruning
                // keeps them.
                if (comptime is { Hoist: true })
                    foreach (var (global, each) in GlobalInitializer.BuildEach(globals, types, ids, imports, typeTable, lambdas, instances))
                    {
                        var id = nextId.Next();
                        downstreamSeed.Add((id, each));
                        exportRoots.Add(id);
                        initializerOf[global.Value] = id;
                    }
            }
            catch (UnsupportedConstructException ex)
            {
                LoweringDiagnostics.ReportUnsupported(de, ex);
                return null;
            }
        }

        // The downstream functions: coroutine bodies, monomorphized instances and lifted lambdas. Each
        // kind can request the others while being lowered, so they are drained in turn until nothing
        // more arrives, and sorted by id at the end, because the position in the list IS the id.
        var deferred = new List<(FunctionId Id, IrFunction Function)>();
        var late = new List<(FunctionId Id, IrFunction Function)>();
        var (scannedSeed, scannedDeferred, scannedLate) = (0, 0, 0);
        // the narrow pass: what the functions built so far name, lowered; true when that lowered any
        bool Follow()
        {
            if (!sitesOnly) return false;
            for (; scannedSeed < downstreamSeed.Count; scannedSeed++) Scan(downstreamSeed[scannedSeed].Function);
            for (; scannedDeferred < deferred.Count; scannedDeferred++) Scan(deferred[scannedDeferred].Function);
            for (; scannedLate < late.Count; scannedLate++) Scan(late[scannedLate].Function);
            var any = waiting.Count > 0;
            LowerWanted();
            return any;
        }
        try
        {
            for (var round = 0; round < MaxLoweringRounds; round++)
            {
                var before = deferred.Count;
                var followed = Follow();
                deferred.AddRange(coroutines.LowerAll());
                deferred.AddRange(instances.LowerAll(types, ids, imports, typeTable, globals, lambdas));
                deferred.AddRange(lambdas.LowerAll(types, ids, imports, typeTable, globals, instances));
                deferred.AddRange(extensions.LowerAll(types, ids, imports, typeTable, globals,
                    lambdas, instances));
                if (deferred.Count == before && !followed) break;
            }
        }
        catch (UnsupportedConstructException ex)
        {
            LoweringDiagnostics.ReportUnsupported(de, ex);
            return null;
        }

        if (failed) return null;

        // NOT appended yet: BuildImpls below may request ids, and the late rounds may lower
        // bodies whose ids interleave with these. Both batches merge by id at the end — the
        // position in the list IS the id, and batch-wise appending broke that the first time a
        // module carried enough extensions for the id ranges to overlap.

        // The vtable rows FIRST, because they can request an extension nobody has called yet:
        // 'extend A :: [I]' is needed as soon as an A lands in an I slot, even when the method appears
        // nowhere directly in the source.
        // A FIXED POINT over the rows and what they pull in, not one pass. A row may request a
        // method that interns further types while it is lowered — the default of a generic
        // interface builds its adapter ('Iterator<int>.where' constructs a FilterIterator<int>)
        // and lifts it into the interface — and those types need rows of their own. One pass left
        // them without, which the verifier caught as "no impl row says it implements it".
        //
        // Rebuilding rather than appending: BuildImpls reads the tables and produces the whole
        // list, and every request behind it is idempotent, so a second round costs a walk and
        // yields the rows the first one could not know about. The type table only grows and the
        // set of reachable instantiations is finite, so this terminates on its own; the round
        // count is the same belt the other worklists wear.
        var impls = new List<IrImpl>();
        try
        {
            var settled = false;
            for (var pass = 0; pass < MaxLoweringRounds && !settled; pass++)
            {
                var typesBefore = typeTable.Interned.Count();
                var liftedBefore = typeTable.Lifted.Count;
                var askedBefore = typeTable.Asked.Count;

                impls = BuildImpls(typeTable, binding, compilation, ids, extensions, instances, types,
                    lambdas, de, ref failed);
                if (failed) return null;

        // The forwarders the rows and the calls asked for, now that the rows they
                // call into are there; one whose row is not there yet waits for the next pass.
                var rows = impls;
                lambdas.BuildForwarders(request => BuildForwarder(request, typeTable, rows, last: false));

                DrainLate(late, coroutines, instances, lambdas, extensions, types, ids, imports,
                    typeTable, globals);
                // every method a row of a lifted type names may run through an interface value
                var grew = false;
                while (sitesOnly)
                {
                    foreach (var row in impls)
                        if (lifted.Contains(row.Type.Value))
                            foreach (var method in row.Methods) Want(method);
                    if (!Follow()) break;
                    grew = true;
                    DrainLate(late, coroutines, instances, lambdas, extensions, types, ids, imports,
                        typeTable, globals);
                }
                if (failed) return null;

                // a value made into an interface by what this pass lowered may need a row the
                // pass did not build
                settled = !grew && typeTable.Interned.Count() == typesBefore && typeTable.Lifted.Count == liftedBefore
                          && typeTable.Asked.Count == askedBefore;
            }

            // Still growing when the passes ran out: the set of instantiations this program asks
            // for is not finite, and monomorphization only terminates when it is. Saying so is the
            // whole point — without it the module goes on incomplete and the VERIFIER reports a
            // missing vtable row, which is true and useless: it names a type nobody wrote.
            if (!settled)
            {
                LoweringDiagnostics.ReportUnsupported(de, LoweringDiagnostics.Unending, default,
                    "the monomorphization does not terminate: every round asks for further type instances",
                    "a method whose result type is built from its own element type demands an instance for the next "
                    + "one, and so on without end — write it as a free function, which is instantiated per use rather than per instance");
                return null;
            }

            // A forwarder still open has no row to call into: through the field's table then.
            // Every id that was handed out gets its function — the list is indexed by id.
            var final = impls;
            lambdas.BuildForwarders(request => BuildForwarder(request, typeTable, final, last: true));
            DrainLate(late, coroutines, instances, lambdas, extensions, types, ids, imports,
                typeTable, globals);
            while (Follow())
                DrainLate(late, coroutines, instances, lambdas, extensions, types, ids, imports,
                    typeTable, globals);
            if (failed) return null;
        }
        catch (UnsupportedConstructException ex)
        {
            LoweringDiagnostics.ReportUnsupported(de, ex);
            return null;
        }

        // ONE merge over both downstream batches, by id. A gap would shift every function after
        // it under a wrong id — the inliner and the vtable rows index the list by id — so a hole
        // is an internal error with a name, never a silent mis-splice.
        var downstream = downstreamSeed.Concat(deferred).Concat(late)
            .OrderBy(entry => entry.Id.Value).ToList();
        foreach (var (id, function) in downstream)
        {
            if (id.Value != functions.Count)
                throw new InternalCompilationException(
                    $"ir: downstream function '{function.Name}' has id {id.Value}, "
                    + $"but slot {functions.Count} is next — the id space has a hole");
            functions.Add(function);
        }

        // The hidden out-buffers behind struct-returning natives: one object per import, built
        // BEFORE every other initializer, because a module-level 'let' may itself call such a
        // native. Injected as IR rather than lowered from AST — the buffer has no expression.
        if (imports.ResultBuffers.Count > 0)
        {
            if (globalInit is null)
            {
                globalInit = new FunctionId(functions.Count);
                functions.Add(EmptyGlobalInit());
            }

            var init = functions[globalInit.Value.Value];
            var at = 0;
            foreach (var (global, structType) in imports.ResultBuffers)
            {
                var dest = new TempId(init.Temps.Count);
                init.Temps.Add(new IrTemp(dest, new IrStructType(structType)));
                init.Blocks[0].Insts.Insert(at++,
                    new NewObject(dest, structType, new IrStructType(structType), default));
                init.Blocks[0].Insts.Insert(at++, new StoreGlobal(global, dest, default));
            }
        }

        // The narrow pass builds a table's methods for the types made into an interface value alone:
        // the table of another names stubs, and nothing dispatches through it.
        if (sitesOnly) impls = [.. impls.Where(row => row.Methods.All(method => !functions[method.Value].Elided))];

        if (comptime is { Hoist: true }) exportRoots.AddRange(comptime.InstanceSites.Values);
        var result = new IrModule(functions)
        {
            EntryFunction = entry, Imports = imports.Used, Types = typeTable.Defs,
            Globals = globals.Defs, GlobalInit = globalInit,
            Impls = impls,
            ExportRoots = exportRoots,
            Quotes = typeTable.Quotes,
            // the hoisting pass computes the sites alone, whose functions are its only roots
            Exports = comptime is { Hoist: true } ? [] : exports,
            Header = comptime is { Hoist: true } || exports.Count == 0
                ? IrHeader.Empty
                : new IrHeader([.. types.CHeaderTypes],
                    [.. types.Exports.Where(e => exports.Exists(x => x.Symbol == e.Symbol)).Select(e => e.Declaration)]),
        };
        if (failed) return null;

        // main is a task where the program waits: when what it reaches asks for its
        // thread's scheduler, std.task's loop runs main's context. A program that never waits runs
        // main on the thread's own stack, and cannot tell. Asking whether one runs is no wait:
        // what runs only where std.task's schedulerRuns says yes — a file's
        // call parked on the I/O pool — does not count.
        if (entry is not null
            && compilation.FindModule(["std", "task"])?.Members.LookupLocal("runMain") is FunctionSymbol loop
            && ids.TryGetValue(loop, out var loopId)
            && Reachability.CallsImport(result, "std.task.currentScheduler", unless: "std.task.schedulerRuns"))
            result.TaskMain = loopId;

        // A library's exports are tasks where what they reach waits, the same question: each runs
        // under std.task's loop for the embedding, and the host pumps what one left running.
        if (compilation.Library && exports.Count > 0 && !sitesOnly
            && compilation.FindModule(["std", "task"]) is { } task
            && EmbeddingOf(task, ids) is { } embedding
            && Reachability.CallsImport(result, "std.task.currentScheduler", unless: "std.task.schedulerRuns"))
            result.Embedding = embedding;

        var verifies = verify ?? VerifyByDefault;
        if (timings is not null) timings.Verified = verifies;

        // THE FIRST VERIFICATION, and the one that names a culprit: what stands here is what this
        // lowering produced, untouched. It used to run at the very end, behind the optimizations and
        // behind the pruning, which made two findings impossible to tell apart and one impossible to
        // see at all — a malformed body in a function nobody calls was deleted before anyone looked.
        // LLVM is the precedent quoted for the verifier's existence; it also runs it BETWEEN passes,
        // for this reason.
        if (verifies) Timed(timings, () => IrVerifier.VerifyOrThrow(result, "after the lowering"));

        // A program that never sets a scheduler answers no wherever it asks whether one runs:
        // what only the yes would run — the I/O pool's park — goes before the global pruning, so
        // the pool's bindings can go with it. A program's only.
        var narrowed = entry is not null && SchedulerFree.Run(result);

        // A module binding nothing reads, whose initializer only gives its value, goes —
        // here, while the init function is as the lowering wrote it, so its ranges hold. A program's
        // only: a library keeps what it declares.
        var prunedGlobals = entry is not null && GlobalPruning.Run(result, globals.InitRanges);

        // Inlining BEFORE the pruning: a body spliced into its last caller leaves a function
        // nobody calls, and the pruning that follows deletes it in the same run. Scalar
        // replacement BEHIND the inliner, because a returned value escapes its own function but
        // not the caller it was inlined into — without that order the analysis finds nothing.
        var enabled = optimize ? passes : IrPasses.None;
        if (enabled != IrPasses.None)
        {
            if (enabled.HasFlag(IrPasses.Inline)) Inliner.Run(result);
            if (enabled.HasFlag(IrPasses.ScalarReplacement)) ScalarReplacement.Run(result);

            // Forwarding just handed receivers to their call sites; when one turns out to be a
            // single mkiface, the callvirt becomes a direct call — which the inliner can see, so
            // the pipeline runs once more behind it.
            if (enabled.HasFlag(IrPasses.Devirtualize) && Devirtualizer.Run(result))
            {
                if (enabled.HasFlag(IrPasses.Inline)) Inliner.Run(result);
                if (enabled.HasFlag(IrPasses.ScalarReplacement)) ScalarReplacement.Run(result);
            }

            // Behind the others: a body they left without a call is one that can run in blocks.
            if (enabled.HasFlag(IrPasses.StripMining)) StripMining.Run(result);
        }

        // A module binding's site is evaluated where the program reaches the binding:
        // from the program's own roots and the sites outside bindings, the globals touched,
        // each one's own initializer walked in turn - a table built of another. The sites of the
        // rest are left out of the evaluation, their initializers out of the roots, and the real
        // pass lowers them as the expressions they hold, which the pruning drops with the global.
        if (comptime is { Hoist: true } && siteGlobal.Count > 0 && !sitesOnly)
        {
            var roots = new List<FunctionId>(realRoots);
            roots.AddRange(macroRoots);
            roots.AddRange(comptime.InstanceSites.Values);
            foreach (var (site, function) in siteFunction)
                if (!siteGlobal.ContainsKey(site)) roots.Add(new FunctionId(function));
            // an initializer that does more than give its value runs whether or not its binding is
            // read: what it reads is reached
            foreach (var (symbol, _, _) in globals.Pending)
                if (!globals.IsEffectFree(symbol) && initializerOf.TryGetValue(globals.IdOf(symbol).Value, out var running))
                    roots.Add(running);
            var touched = new HashSet<int>();
            for (var grew = true; grew;)
            {
                grew = false;
                var walk = new IrModule(result.Functions) { EntryFunction = realEntry, Imports = result.Imports, Types = result.Types, Globals = result.Globals, Impls = result.Impls, ExportRoots = roots };
                foreach (var f in Reachability.Collect(walk))
                    foreach (var block in result.Functions[f].Blocks)
                        foreach (var op in block.Insts)
                        {
                            var global = op switch { LoadGlobal l => l.Global.Value, StoreGlobal s => s.Global.Value, AddrGlobal a => a.Global.Value, _ => -1 };
                            if (global >= 0 && touched.Add(global) && initializerOf.TryGetValue(global, out var init)) { roots.Add(init); grew = true; }
                        }
            }
            var skipped = new HashSet<int>();
            foreach (var (site, symbol) in siteGlobal)
                if (!touched.Contains(globals.IdOf(symbol).Value)) skipped.Add(site);
            comptime.Skipped = skipped;
            var kept = new List<FunctionId>(macroRoots);
            kept.AddRange(comptime.InstanceSites.Values);
            foreach (var (site, function) in siteFunction)
                if (!skipped.Contains(site)) kept.Add(new FunctionId(function));
            foreach (var (global, init) in initializerOf)
                if (touched.Contains(global)) kept.Add(init);
            result.ExportRoots.Clear();
            result.ExportRoots.AddRange(kept);
        }

        // The pruning still runs before the second verification, and this saving is the one that may
        // stay: deleting a whole function cannot make another one malformed. What the saving used to
        // cover up — a malformed body nobody calls — the first verification has already seen.
        Reachability.Prune(result);

        // What an instance moved through C's memory: a fault where its value holds a reference,
        // which is asked here, every type laid out.
        foreach (var (moved, span, refusal) in instances.ThroughCMemory)
            if (result.HoldsReferences(typeTable.Lower(moved, span)))
                instances.Refused.Add(refusal);

        // What the instances may not do: all of it, not the first only — several generic functions
        // may each move the same wrong type.
        if (instances.Refused.Count > 0)
        {
            foreach (var refusal in instances.Refused) LoweringDiagnostics.ReportUnsupported(de, refusal);
            return null;
        }

        // 'embed' reads its file while the program compiles: what a 'comptime' site
        // reaches may call it, what the program runs never does. Asked of the pruned module — a
        // function only a site called was lowered all the same, and is gone now.
        if (comptime is not { Hoist: true } && entry is not null
            && result.Imports.FindIndex(import => import.Is("std.core.embed")) is var embed and >= 0)
        {
            var calls = result.Functions.SelectMany(f => f.Blocks).SelectMany(b => b.Insts)
                .OfType<CallImport>().Where(call => call.Target.Value == embed).ToList();
            foreach (var call in calls)
                de.Report("LYR-CT0004", Severity.Error, call.Span,
                    "'embed' reads its file while the program compiles, and this call would run in the program — "
                    + "let a 'comptime' site make it: 'comptime embed(\"…\")'");
            if (calls.Count > 0) return null;
        }

        // THE SECOND VERIFICATION, and it names the other culprit. Only when something changed the
        // module: otherwise it is what the first run already accepted, and a second pass over it
        // would buy nothing for 90% of the lowering time. A program's debug build changes it too,
        // through the scheduler question and the pruned globals.
        if (verifies && (enabled != IrPasses.None || prunedGlobals || narrowed))
            Timed(timings, () => IrVerifier.VerifyOrThrow(result, "after the optimizations"));

        return result;
    }

    /// <summary>std.task's four functions of the embedding, each lowered, or null.</summary>
    private static IrEmbedding? EmbeddingOf(ModuleSymbol task, Dictionary<FunctionSymbol, FunctionId> ids)
    {
        FunctionId? Of(string name) =>
            task.Members.LookupLocal(name) is FunctionSymbol f && ids.TryGetValue(f, out var id) ? id : null;
        return Of("runExport") is { } run && Of("stepEmbedded") is { } step && Of("runEmbedded") is { } pump
               && Of("endEmbedded") is { } end
            ? new IrEmbedding(run, step, pump, end)
            : null;
    }

    /// <summary>Runs the action and adds its duration to the tally. The verifier is 90% of the
    /// lowering time, so <c>--verbose</c> showing it as part of 'lower' would misname the bill; ONE
    /// tally for both runs, because the table reports a pipeline stage, not a number of calls.</summary>
    private static void Timed(LoweringTimings? timings, Action action)
    {
        if (timings is null)
        {
            action();
            return;
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        action();
        timings.Verification += clock.Elapsed;
        timings.Runs++;
    }

    /// <summary>The module-local type aliases, for resolving native signatures on the syntax
    /// level: <c>type Entity = int</c> beside <c>fn destroy(e: Entity);</c>. The wire carries
    /// the layout.</summary>
    private static Dictionary<string, TypeNode> LocalAliases(Compilation compilation,
        ModuleSymbol module) =>
        compilation.AstOf(module).Declarations.OfType<TypeAliasDecl>()
            .GroupBy(a => a.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Aliased, StringComparer.Ordinal);

    private static TypeNode? ResolveLocalAliases(TypeNode? node,
        Dictionary<string, TypeNode> aliases, BindingResult binding)
    {
        if (node is null) return null;
        // The guard bounds a cyclic alias pair; the sema diagnoses the cycle itself.
        var guard = 0;
        while (node is NamedType { TypeArguments.Length: 0 } named && guard++ < 16)
        {
            if (named.Path.Length == 1 && aliases.TryGetValue(named.Path[0], out var target))
            {
                node = target;
                continue;
            }

            // An IMPORTED alias — selective ('TextureId') or module-qualified
            // ('world.TextureId'). §3.5 restricts the resolution to no module: the wire carries
            // the LAYOUT, and an alias IS its underlying, so a sibling module's handle type
            // resolves exactly like a local one (Erato's A9). The resolver bound the name; the
            // aliased node then resolves in ITS module's terms on the next round.
            var bound = binding.Resolve(named);
            if (bound is ImportBindingSymbol imported) bound = imported.Target;
            if (bound is TypeSymbol { Kind: TypeSymbolKind.Alias, Declaration: TypeAliasDecl aliased })
            {
                node = aliased.Aliased;
                continue;
            }

            break;
        }

        // Rebuild a wrapper ONLY when something inside actually changed: downstream lookups go
        // through the binding table BY NODE, and a needlessly fresh node has no entries there.
        switch (node)
        {
            case NullableType opt:
                var inner = ResolveLocalAliases(opt.Inner, aliases, binding)!;
                return ReferenceEquals(inner, opt.Inner) ? node : opt with { Inner = inner };
            case PointerType pointer:
                var pointee = ResolveLocalAliases(pointer.Inner, aliases, binding)!;
                return ReferenceEquals(pointee, pointer.Inner) ? node : pointer with { Inner = pointee };
            case ArrayType arr:
                var element = ResolveLocalAliases(arr.Element, aliases, binding)!;
                return ReferenceEquals(element, arr.Element) ? node : arr with { Element = element };
            case ThrowingType th:
                var carried = ResolveLocalAliases(th.Inner, aliases, binding)!;
                var thrown = th.Thrown.Select(t => ResolveLocalAliases(t, aliases, binding)!).ToArray();
                return ReferenceEquals(carried, th.Inner) && thrown.Select((t, i) => ReferenceEquals(t, th.Thrown[i])).All(same => same)
                    ? node
                    : th with { Inner = carried, Thrown = thrown };
            default:
                return node;
        }
    }

    /// <summary>How a value of this type crosses into C: <c>std.ffi</c>'s pointers and C strings
    /// and their optionals as C's pointers, an enum with <c>@Layout</c> as its integer, the rest as
    /// it is.</summary>
    internal static IrCForm CFormOf(IrType type, TypeTable typeTable, Compilation compilation)
    {
        var ffi = compilation.FindModule(["std", "ffi"])?.Members;
        bool Is(IrType t, string name) => t is IrStructType s && ffi?.LookupLocal(name) is TypeSymbol wanted
                                          && ReferenceEquals(typeTable.SymbolOfId(s.Type), wanted);
        if (Is(type, "Ptr") || Is(type, "ReadPtr")) return new IrCForm(IrCKind.Pointer);
        if (Is(type, "CStr")) return new IrCForm(IrCKind.CString);
        if (type is IrOptionalType { Inner: var inner })
        {
            if (Is(inner, "Ptr") || Is(inner, "ReadPtr")) return new IrCForm(IrCKind.OptionalPointer);
            if (Is(inner, "CStr")) return new IrCForm(IrCKind.OptionalCString);
            // an address that may be absent: only a C function's pointer crosses so, the checker's
            // table refusing every other optional integer
            if (inner is IrScalarType { Kind: IrScalar.CFn }) return new IrCForm(IrCKind.OptionalFunction);
        }
        if (type is IrEnumType e && typeTable.SymbolOfId(e.Type) is { Declaration: EnumDecl declared } symbol
            && declared.Attributes.FirstOrDefault(a => a.Path is ["Layout"])?.Positional is IdentifierExpr { Name: var form })
        {
            var integer = form switch
            {
                "C" => "int",
                "int" => "int64_t",
                "uint" => "uint64_t",
                _ => form + "_t",
            };
            // C's integers where the variants are given them, numbered as C numbers its constants
            var values = TypeChecker.LayoutValues(declared).Select(v => TypeChecker.AsInt64(v ?? 0)).ToArray();
            return new IrCForm(IrCKind.Enum, integer, declared.Variants.Length, typeTable.ModuleNameOf(symbol) + "." + symbol.Name,
                values.Where((v, i) => v != i).Any() ? values : null);
        }
        if (type is IrInterfaceType iface && typeTable.SymbolOfId(iface.Type) is { Declaration: InterfaceDecl ifaceDecl }
            && ifaceDecl.Attributes.Any(a => a.Path is ["Layout"] && a.Positional is IdentifierExpr { Name: "C" }))
        {
            return new IrCForm(IrCKind.Interface);
        }
        return IrCForm.Value;
    }

    /// <summary>
    /// The parameters of a native declaration: the flattened wire types plus the declared shape.
    ///
    /// <para>A struct parameter — declared in the SAME native module — is flattened to its fields, so
    /// the import table sees scalars. The call site emits one field
    /// load per slot; the shape is what tells it to.</para>
    /// </summary>
    private static (IrType[] Flattened, ImportParam[] Shape) LowerNativeParameters(
        ModuleSymbol module, FunctionDecl function,
        TypeTable typeTable, Dictionary<string, TypeNode> aliases, BindingResult binding)
    {
        var flattened = new List<IrType>(function.Parameters.Length);
        var shape = new ImportParam[function.Parameters.Length];

        for (var i = 0; i < function.Parameters.Length; i++)
        {
            var node = ResolveLocalAliases(function.Parameters[i].Type, aliases, binding)!;
            if (NativeStructParameter(module, node, typeTable, binding) is { } flat)
            {
                shape[i] = flat;
                flattened.AddRange(flat.Fields);
            }
            else
            {
                var lowered = NativeType(node, typeTable);
                // A place parameter of one of the library's own natives (03 §2.3a) is the place
                // itself on the wire.
                if (function.Parameters[i].IsPlace)
                    lowered = new IrPlaceType(lowered);
                shape[i] = new ImportParam(lowered, null, []);
                flattened.Add(lowered);
            }
        }

        return (flattened.ToArray(), shape);
    }

    /// <summary>
    /// A type in the signature of one of the library's own natives: a primitive, an optional, an
    /// array of primitives — as <see cref="DeclaredTypes"/> has it —, or what the runtime holds
    /// without knowing a layout: a reference — an object, a coroutine — or a function value, whose
    /// two words the runtime's ABI fixes.
    /// </summary>
    private static IrType NativeType(TypeNode? node, TypeTable typeTable)
    {
        try
        {
            return DeclaredTypes.Lower(node);
        }
        catch (UnsupportedConstructException) when (node is not null)
        {
            return typeTable.Lower(node);
        }
    }

    /// <summary>An initializer with nothing to initialize: the carrier for injected buffer
    /// construction when the module has no globals of its own.</summary>
    private static IrFunction EmptyGlobalInit()
    {
        var blocks = new List<IrBlock>();
        _ = new BlockBuilder(blocks);
        blocks[0].Terminator = new Return(null, default);

        return new IrFunction(GlobalInitializer.Name, new IrScalarType(IrScalar.Void), 0,
            new List<IrLocal>(), new List<IrTemp>(), blocks)
        {
            Entry = new BlockId(0),
        };
    }

    /// <summary>A value struct used as a parameter of a native declaration, or <c>null</c> when
    /// the node is anything else.
    ///
    /// <para>The struct may come from ANOTHER module: a library of several files declares <c>Vec2</c>
    /// once and names it wherever a native takes or returns one, selectively imported or
    /// module-qualified. What crosses the wire is the LAYOUT, and a layout belongs to the program
    /// rather than to the file that declared it — the same reason an imported alias resolves here
    /// (§3.5).</para>
    /// </summary>
    /// <exception cref="UnsupportedConstructException">The struct has a field that cannot be
    /// flattened. Scalars and strings only: an array or object field would put a module layout
    /// into the runtime's hands.</exception>
    private static ImportParam? NativeStructParameter(ModuleSymbol module, TypeNode? node,
        TypeTable typeTable, BindingResult binding)
    {
        if (node is not NamedType { TypeArguments.Length: 0 } named) return null;

        // The declaring module first — that path needs no binding entry — then whatever the
        // resolver bound the node to, which is what carries an import or a qualified path.
        var bound = named.Path.Length == 1
            ? module.Members.LookupLocal(named.Path[0]) ?? binding.Resolve(named)
            : binding.Resolve(named);
        while (bound is ImportBindingSymbol imported) bound = imported.Target;

        if (bound is not TypeSymbol { Kind: TypeSymbolKind.Struct } symbol) return null;

        var type = typeTable.Intern(symbol);
        var layout = typeTable.Defs[type.Value];

        foreach (var field in layout.FieldTypes)
            if (field is not IrScalarType)
                throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
                    $"a struct in a native signature is flattened to scalars, and a field of "
                    + $"'{symbol.Name}' is none — scalar and string fields only", node.Span);

        return new ImportParam(new IrStructType(type), type, layout.FieldTypes);
    }

    /// <summary>The instance of a default set in place for <paramref name="type"/> that fills
    /// its row, or none.</summary>
    private static FunctionId? ExpandedDefault(TypeSymbol type, LyrType conformer, TypeSymbol iface, string slot,
        TypeResult types, BindingResult binding, InstanceTable instances)
    {
        foreach (var parent in Conformance.WithParents(iface, binding))
            if (parent.Members.LookupLocal(slot) is FunctionSymbol { Declaration: FunctionDecl { Body: not null } decl } method
                && types.ExpansionOf(decl, type) is not null)
                return instances.RequestDefault(method, decl, parent, conformer, decl.Span);
        return null;
    }

    /// <summary>
    /// The vtable rows: for every interned class and every interned interface it implements, the target
    /// function slot by slot.
    ///
    /// <para>AFTER the lowering, because only then is it settled which types reach the program at all —
    /// the same rule as for types and imports. Interfaces are already interned by then, because every
    /// <c>mkiface</c> and <c>callvirt</c> needed their id while lowering.</para>
    ///
    /// <para>THE RESOLUTION ORDER IS DECIDED HERE, NOT AT RUNTIME: own member before interface default.
    /// The dispatch therefore finds a finished function index and has to search for nothing.</para>
    ///
    /// <para>Sorted deterministically: the rows land in the emitted C, and the same input
    /// has to give byte-identical output. The enumeration order of a dictionary does not do that.</para>
    /// </summary>
    private static List<IrImpl> BuildImpls(TypeTable typeTable, BindingResult binding,
        Compilation compilation, Dictionary<FunctionSymbol, FunctionId> ids,
        ExtensionTable extensions, InstanceTable instances, TypeResult types,
        LambdaTable lambdas, DiagnosticEngine de, ref bool failed)
    {
        var impls = new List<IrImpl>();
        var interned = typeTable.Interned.ToList();
        var interfaces = interned.Where(t => t.Symbol.Kind == TypeSymbolKind.Interface).ToList();
        if (interfaces.Count == 0 && typeTable.FixedInterfaces.Count == 0) return impls;

        // The types a value of is made into an interface value: only theirs are dispatched through.
        // Every table of such a type is built, not the one of the interface alone — the pruning keeps
        // them all, and an upcast or a type test reaches them.
        var held = typeTable.Lifted.Select(l => l.Concrete).ToHashSet();

        foreach (var (type, typeId) in interned
                     .Where(t => t.Symbol.Kind is TypeSymbolKind.Class or TypeSymbolKind.Struct
                                 or TypeSymbolKind.Enum)
                     .OrderBy(t => t.Id.Value))
        {
            CompilerPosition.Check();
            foreach (var (iface, ifaceId) in interfaces.OrderBy(t => t.Id.Value))
            {
                // Conformance may be declared OR come from an 'extend T :: [I]'. The vtable row is the
                // same; which of the two established it is no longer distinguishable at runtime.
                var viaExtension = ExtendBlocksFor(compilation, type, iface, binding);
                // A GENERIC block gives the conformance where the sema proved it for this
                // instance: its constraints may hold for one instance and not for another.
                var ofInstance = typeTable.InstanceOf(typeId);
                viaExtension = viaExtension
                    .Where(b => b.Decl.Target is not NamedType { TypeArguments.Length: > 0 }
                                || (ofInstance is not null && (types.BlockConformanceRecorded(ofInstance, iface, b)
                                    || (b.Generics.Length == 0 && types.BlockBinding?.Invoke(b, ofInstance, typeTable.InstanceOf(ifaceId)) is not null))))
                    .ToList();
                // 'Any' is conformed to by every struct, class and enum, undeclared:
                // its row is the descriptor alone.
                var isAny = ReferenceEquals(iface, compilation.FindModule(["std", "core"])?.Members.LookupLocal("Any"));
                // A table with methods asks for their instances: one nothing dispatches through
                // would ask for what no code calls. 'Any' and a table without a method ask for none.
                if (!isAny && !held.Contains(typeId) && typeTable.MethodSlotsOf(ifaceId).Length > 0) continue;
                LyrType reached = ofInstance is not null ? ofInstance : new NamedRef(type);
                var ifaceInstance = typeTable.InstanceOf(ifaceId);
                if (!isAny && !Conformance.Implements(type, iface, binding) && viaExtension.Count == 0)
                {
                    if (typeTable.RowWanted(typeId, ifaceId, held => LiftedInto(typeTable, held, iface, interfaces, binding))
                        && (types.BlanketConformanceOf(reached, iface) ?? types.BlanketBlockFor?.Invoke(reached, iface)) is { } blanket)
                    {
                        if (BlanketRow(blanket, reached, iface, ifaceInstance, typeTable.MethodSlotsOf(ifaceId), types, binding, ids, instances) is { } row)
                            impls.Add(new IrImpl(typeId, ifaceId, row));
                        else
                        {
                            LoweringDiagnostics.ReportUnsupported(de, LoweringDiagnostics.Untranslatable, type.Declaration?.Span ?? default,
                                $"'{type.Name}' is a '{iface.Name}' through a blanket block, but a member of it is not lowerable");
                            failed = true;
                        }
                    }
                    continue;
                }

                // SEVERAL conformances to one interface — 'Mul<Vec2, Vec2>' beside
                // 'Mul<float, Vec2>' — are several ROWS, one per interned instance, and each has
                // to find its own implementation. Resolving by name would give both rows the same
                // method: the name is what the two share.
                //
                // Only then. With a single conformance the sites below are the ones the chain
                // would have walked anyway, and the resolution stays exactly what it was.
                var sites = ConformanceSites(compilation, type, iface, binding);
                var ownDeclares = true;
                if (sites.Count > 1)
                {
                    var span = type.Declaration?.Span ?? default;
                    // Of a generic type's instance, a list names the parameters of where it
                    // stands, the declaration's or its block's: 'Add<W<T>>' is read at the instance.
                    bool IsThisRow(ConformanceSite site)
                    {
                        // A bare 'Add' is 'Add<Self>': the type's own Self, generic or not.
                        var names = new Dictionary<string, LyrType>(StringComparer.Ordinal) { ["Self"] = reached };
                        if (ofInstance is null)
                        {
                            using var plain = typeTable.PushSubstitution(names);
                            return typeTable.InterfaceOf(site.Node, span).Type == ifaceId;
                        }
                        if (site.Block is not { } block)
                            for (var g = 0; g < Math.Min(type.Generics.Length, ofInstance.Arguments.Length); g++)
                                names[type.Generics[g].Name] = ofInstance.Arguments[g];
                        else if (types.BlockBinding?.Invoke(block, ofInstance, null) is { } bound)
                            foreach (var (parameter, argument) in bound.Subst) names[parameter.Name] = argument;
                        else if (block.Generics.Length > 0) return false; // no block of this instance
                        using var scope = typeTable.PushSubstitution(names);
                        return typeTable.InterfaceOf(site.Node, span).Type == ifaceId;
                    }
                    var exact = sites.Where(IsThisRow).ToList();

                    // Nothing matched exactly: the conformance is reached through a parent, where
                    // the instance stands on the child. Left to the chain, as before.
                    if (exact.Count > 0)
                    {
                        ownDeclares = exact.Any(site => site.Block is null);
                        viaExtension = exact.Where(site => site.Block is not null)
                            .Select(site => site.Block!)
                            .Distinct()
                            .ToList();
                    }
                }

                var slots = typeTable.MethodSlotsOf(ifaceId);
                var methods = new FunctionId[slots.Length];
                var complete = true;

                for (var i = 0; i < slots.Length; i++)
                {
                    // The order is: own member, then extension, then the interface's default. An
                    // extension method does NOT stand in 'type.Members' — it belongs to the extend block,
                    // not to the target type.
                    //
                    // For a generic instance the method belongs to the INSTANCE rather than to the
                    // definition: 'ListIterator<int>.next' arises only through the monomorphization, and
                    // the definition has no lowerable version.
                    // The last resort walks the interface CHAIN: a slot may be a parent's member,
                    // and its default then lives on the parent, not on 'iface' itself. The
                    // chain-prefix slot layout keeps the parent's own dispatches valid through a
                    // child-typed receiver.
                    // What the CONFORMANCE CHECK settled, where a name no longer settles it: two
                    // overloads of one name satisfying two instances of one interface. Asked
                    // first, because the lookups below go by name and would give both rows the
                    // same function.
                    var chosen = types.ConformanceImpl(type, iface, slots[i],
                        ifaceInstance,
                        (LyrType?)ofInstance ?? (type.Generics.Length == 0 ? new NamedRef(type) : null));

                    var target = (chosen is not null
                                     ? ResolveChosenImpl(chosen, typeId, ifaceInstance, compilation, ids, extensions, typeTable, instances, types)
                                     : null)
                                 ?? ResolveInInstance(typeTable, typeId, slots[i], instances)
                                 ?? (ownDeclares ? Resolve(type, slots[i], ids) : null)
                                 ?? ResolveInExtensions(viaExtension, slots[i], extensions, typeTable, typeId, instances)
                                 // a default set in place for this type: its own instance —
                                 // the interface's one walks no one's fields
                                 ?? ExpandedDefault(type, typeTable.InstanceOf(typeId) ?? (LyrType)new NamedRef(type), iface,
                                     slots[i], types, binding, instances)
                                 ?? Conformance.WithParents(iface, binding)
                                     .Select(p => Resolve(p, slots[i], ids))
                                     .FirstOrDefault(f => f is not null)
                                 // The default of a GENERIC interface, which lives on the
                                 // instance: 'Source<int>.twice' is its own function, exactly as
                                 // 'Box<int>.get' is. Pass 1 cannot lower it — a default of
                                 // 'Source<T>' has no T until an instance names one — so the
                                 // request happens here, where the row that needs it is built.
                                 ?? ResolveInInstance(typeTable, ifaceId, slots[i], instances);
                    if (target is { } id) { methods[i] = id; continue; }

                    // Delegated: the slot forwards to the field — the type's own members and
                    // the interface's defaults came first above, as the rule says.
                    if (types.DelegationOf(type, iface) is { } field)
                    {
                        methods[i] = lambdas.RequestForwarder(type, typeId, iface, ifaceId, i, field);
                        continue;
                    }

                    if (!isAny && typeTable.RowWanted(typeId, ifaceId, held => LiftedInto(typeTable, held, iface, interfaces, binding))
                        && (types.BlanketConformanceOf(reached, iface) ?? types.BlanketBlockFor?.Invoke(reached, iface)) is { } blanketFallback
                        && BlanketRow(blanketFallback, reached, iface, ifaceInstance, typeTable.MethodSlotsOf(ifaceId), types, binding, ids, instances) is { } fallbackRow)
                    {
                        impls.Add(new IrImpl(typeId, ifaceId, fallbackRow));
                        complete = false;
                        break;
                    }

                    // The sema already checked conformance. If something is missing here all the same, it
                    // is a lowering gap — a generic or bodyless implementation pass 1 skipped.
                    LoweringDiagnostics.ReportUnsupported(de, LoweringDiagnostics.Untranslatable,
                        type.Declaration?.Span ?? default,
                        $"'{type.Name}' implements '{iface.Name}', but its '{slots[i]}' is not "
                        + "lowerable (generic or bodiless)");
                    complete = false;
                    break;
                }

                if (complete) impls.Add(new IrImpl(typeId, ifaceId, methods));
                else failed = true;
            }
        }

        // A built-in's box: a row for each interface a block on the built-in
        // names, or reaches as a parent — 'extend int :: [Display]' —, the slot's method from any
        // block on it, else the interface's default: 'showTo' left to 'Display'. And 'Any', which
        // every built-in is undeclared: its row is the descriptor alone.
        var any = compilation.FindModule(["std", "core"])?.Members.LookupLocal("Any");
        foreach (var (builtin, _, boxId) in typeTable.BuiltinBoxes)
        {
            var onBuiltin = compilation.Extensions.Blocks.Where(b => ReferenceEquals(b.Target, builtin)).ToList();
            foreach (var (iface, ifaceId) in interfaces.OrderBy(t => t.Id.Value))
            {
                var reaches = ReferenceEquals(iface, any) || onBuiltin.Any(b => b.Decl.Interfaces.Any(node =>
                    Conformance.InterfaceOf(node, binding) is { } named
                    && Conformance.WithParents(named, binding).Any(p => ReferenceEquals(p, iface))));
                if (!reaches)
                {
                    // a blanket conformance (05 §13 rule 8), where a value of the built-in is made
                    // into the interface or a type test asks about it
                    if (typeTable.RowWanted(boxId, ifaceId, held => LiftedInto(typeTable, held, iface, interfaces, binding))
                        && types.BlanketConformanceOfBuiltin(builtin, iface) is { } blanketOf
                        && BlanketRow(blanketOf.Block, blanketOf.Instance, iface, typeTable.InstanceOf(ifaceId), typeTable.MethodSlotsOf(ifaceId), types, binding, ids, instances) is { } row)
                        impls.Add(new IrImpl(boxId, ifaceId, row));
                    continue;
                }
                var slots = typeTable.MethodSlotsOf(ifaceId);
                var methods = new FunctionId[slots.Length];
                var complete = true;
                var builtinIfaceInstance = typeTable.InstanceOf(ifaceId);
                for (var i = 0; i < slots.Length; i++)
                {
                    var chosen = types.ConformanceImpl(builtin, iface, slots[i], builtinIfaceInstance);
                    var target = (chosen is not null
                                     ? ResolveChosenImpl(chosen, boxId, builtinIfaceInstance, compilation, ids, extensions, typeTable, instances, types)
                                     : null)
                                 ?? ResolveInExtensions(onBuiltin, slots[i], extensions, typeTable, boxId, instances)
                                 ?? Conformance.WithParents(iface, binding)
                                     .Select(p => Resolve(p, slots[i], ids))
                                     .FirstOrDefault(f => f is not null)
                                 ?? ResolveInInstance(typeTable, ifaceId, slots[i], instances);
                    if (target is { } id) { methods[i] = id; continue; }
                    LoweringDiagnostics.ReportUnsupported(de, LoweringDiagnostics.Untranslatable, default,
                        $"'{builtin.Name}' implements '{iface.Name}', but its '{slots[i]}' is not lowerable");
                    complete = false;
                    break;
                }
                if (complete) impls.Add(new IrImpl(boxId, ifaceId, methods));
                else failed = true;
            }
        }

        // A shape's box (05 §13 rule 6): a row for each interface a block gave the shape — on its
        // constructor, or a blanket block —, the slot's method from that block, else the default.
        // A tuple is a struct of the table's already, and its row stands on that type.
        // Only where a shape's value was made into an interface: lowering a shape interns what it
        // holds, and a conformance no value goes through has no business in the module.
        var shapeHeld = typeTable.Lifted
            .Where(l => typeTable.ShapeBoxes.Any(b => b.Id == l.Concrete) || typeTable.Defs[l.Concrete.Value].Name == "<tuple>")
            .ToList();
        var shapeLifts = shapeHeld
            .Select(l => interfaces.FirstOrDefault(i => i.Id == l.Iface).Symbol)
            .OfType<TypeSymbol>()
            .ToList();
        // and the interfaces a type test asks about, where a shape's value is in one at all
        var asked = interfaces.Where(i => typeTable.Asked.Contains(i.Id)).Select(i => i.Symbol).ToList();
        foreach (var (shape, iface, block) in shapeHeld.Count == 0 ? [] : types.ShapeConformances.ToList())
        {
            if (!shapeLifts.Any(into => Conformance.WithParents(into, binding).Any(p => ReferenceEquals(p, iface)))
                && !asked.Any(a => ReferenceEquals(a, iface))) continue;
            var lowered = typeTable.LowerValue(shape, default);
            TypeId? holderId = lowered is IrStructType tuple ? tuple.Type
                : typeTable.ShapeBoxes.Where(b => IrType.Equal(b.Payload, lowered)).Select(b => (TypeId?)b.Id).FirstOrDefault();
            if (holderId is not { } boxId) continue;
                foreach (var (_, ifaceId) in interfaces.Where(i => ReferenceEquals(i.Symbol, iface)))
                {
                    if (!typeTable.RowWanted(boxId, ifaceId, held => LiftedInto(typeTable, held, iface, interfaces, binding))) continue;
                    if (impls.Any(r => r.Type == boxId && r.Interface == ifaceId)) continue;
                    if (BlanketRow(block, shape, iface, typeTable.InstanceOf(ifaceId), typeTable.MethodSlotsOf(ifaceId), types, binding, ids, instances) is { } row)
                        impls.Add(new IrImpl(boxId, ifaceId, row));
                    else
                    {
                        LoweringDiagnostics.ReportUnsupported(de, LoweringDiagnostics.Untranslatable, block.Decl.Span,
                            $"'{TypeFacts.Display(shape)}' is a '{iface.Name}' through a block, but a member of it is not lowerable");
                        failed = true;
                    }
                }
        }

        // A value of an interface with its associated types fixed: a row for each type
        // that conforms and answers as the value is written — 'SliceIter<int>' for 'Iterator<Item =
        // int>', no 'SliceIter<string>' —, a slot from the type's members, else the interface's
        // default for the type, whose 'this' is the type's value.
        foreach (var (fixedType, fixedId) in typeTable.FixedInterfaces)
        {
            var iface = fixedType.Definition;
            foreach (var (type, typeId) in interned
                         .Where(t => t.Symbol.Kind is TypeSymbolKind.Class or TypeSymbolKind.Struct or TypeSymbolKind.Enum)
                         .OrderBy(t => t.Id.Value))
            {
                var ofInstance = typeTable.InstanceOf(typeId);
                LyrType concrete = ofInstance is not null ? ofInstance : new NamedRef(type);
                var viaExtension = ExtendBlocksFor(compilation, type, iface, binding)
                    .Where(b => b.Decl.Target is not NamedType { TypeArguments.Length: > 0 }
                                || (ofInstance is not null && types.BlockConformanceRecorded(ofInstance, iface, b)))
                    .ToList();
                if (!Conformance.Implements(type, iface, binding) && viaExtension.Count == 0) continue;
                if (!AnswersAsTheValue(concrete, fixedType, binding, types)) continue;
                var slots = typeTable.MethodSlotsOf(fixedId);
                var methods = new FunctionId[slots.Length];
                var complete = true;
                for (var i = 0; i < slots.Length; i++)
                {
                    var target = ResolveInInstance(typeTable, typeId, slots[i], instances)
                                 ?? Resolve(type, slots[i], ids)
                                 ?? ResolveInExtensions(viaExtension, slots[i], extensions, typeTable, typeId, instances)
                                 ?? DefaultFor(iface, slots[i], concrete, instances, binding);
                    if (target is { } id) { methods[i] = id; continue; }
                    LoweringDiagnostics.ReportUnsupported(de, LoweringDiagnostics.Untranslatable, type.Declaration?.Span ?? default,
                        $"'{type.Name}' is an '{TypeFacts.Display(fixedType)}', but its '{slots[i]}' is not lowerable");
                    complete = false;
                    break;
                }
                if (complete) impls.Add(new IrImpl(typeId, fixedId, methods));
                else failed = true;
            }
        }

        return impls;
    }

    /// <summary>Whether a type answers every associated type of a fixed interface value as the
    /// value does: the fixed ones as written, the others as the interface's default —
    /// a throwing iterator is no value of an <c>Iterator&lt;Item = string&gt;</c>, whose
    /// <c>Error</c> is <c>never</c>.</summary>
    private static bool AnswersAsTheValue(LyrType concrete, GenericInstance fixedType, BindingResult binding, TypeResult types) =>
        Conformance.WithParents(fixedType.Definition, binding)
            .SelectMany(part => part.Members.Symbols.OfType<AssociatedTypeSymbol>())
            .All(member => LyrType.Equal(TypeChecker.ResolveAssociated(concrete, member, types: types),
                                         TypeChecker.ResolveAssociated(fixedType, member, types: types)));

    /// <summary>The interface's default of a slot for one conformer: an instance whose
    /// 'Self' is the conformer — what a fixed value's row holds where the type leaves it.</summary>
    private static FunctionId? DefaultFor(TypeSymbol iface, string slot, LyrType conformer,
        InstanceTable instances, BindingResult binding)
    {
        foreach (var part in Conformance.WithParents(iface, binding))
            if (part.Members.LookupLocal(slot) is FunctionSymbol { Declaration: FunctionDecl { Body: not null } decl } method)
                return instances.RequestDefault(method, decl, part, conformer, decl.Span);
        return null;
    }

    /// <summary>
    /// Is this a coroutine function, and of which type? It stands there syntactically:
    /// <c>Coroutine&lt;Y, R&gt;</c> is a built-in type rather than a library class.
    /// </summary>
    internal static NamedType? CoroutineReturn(FunctionDecl decl) =>
        decl.ReturnType is NamedType { TypeArguments.Length: 1 or 2 } named && CoroutineShape.IsCoroutine(decl)
            ? named
            : null;

    /// <summary>One place a conformance to an interface was written: a node in the type's own
    /// <c>::</c> list, or one in an <c>extend</c> block together with that block.</summary>
    private readonly record struct ConformanceSite(TypeNode Node, ExtensionBlock? Block);

    /// <summary>The suffix that separates one declaration from its overloads, empty when the name
    /// is declared once. The ordinal is the declaration's position among them, used only when the
    /// written parameter types are not enough to tell two apart.</summary>
    private static string OverloadSuffixFor(SymbolTable scope, FunctionDecl function)
    {
        var overloads = scope.OverloadsLocal(function.Name);
        if (overloads.Count < 2) return "";

        var ordinal = 0;
        var clashes = 0;
        var mine = NameMangling.OverloadSuffix(function.Parameters, 0);
        for (var i = 0; i < overloads.Count; i++)
        {
            if (overloads[i].Declaration is not FunctionDecl other) continue;
            if (ReferenceEquals(other, function)) { ordinal = clashes; break; }
            if (NameMangling.OverloadSuffix(other.Parameters, 0) == mine) clashes++;
        }

        return NameMangling.OverloadSuffix(function.Parameters, ordinal);
    }

    /// <summary>Every site that names this interface DIRECTLY, in declaration order — the type's
    /// own list first, then the extend blocks. A conformance reached through a parent is not one:
    /// its instance stands on the child, and the row for it resolves through the chain.</summary>
    private static List<ConformanceSite> ConformanceSites(Compilation compilation, TypeSymbol type,
        TypeSymbol iface, BindingResult binding)
    {
        var sites = new List<ConformanceSite>();
        var declared = type.Declaration switch
        {
            ClassDecl c => c.Interfaces,
            StructDecl v => v.Interfaces,
            EnumDecl e => e.Interfaces,
            _ => (TypeNode[])[],
        };

        foreach (var node in declared)
            if (ReferenceEquals(Conformance.InterfaceOf(node, binding), iface))
                sites.Add(new ConformanceSite(node, null));

        foreach (var block in compilation.Extensions.Blocks)
        {
            if (!ReferenceEquals(block.Target, type)) continue;
            foreach (var node in block.Decl.Interfaces)
                if (ReferenceEquals(Conformance.InterfaceOf(node, binding), iface))
                    sites.Add(new ConformanceSite(node, block));
        }
        return sites;
    }

    /// <summary>
    /// The forwarder of one delegated slot: <c>fn walk(d) { this.legs.walk(d); }</c> as IR
    /// — the receiver, the field where it lies, and the call of the field type's own function for
    /// the slot: the one its row of the interface holds. A field that holds an interface value
    /// is called through that value's table. The receiver of a struct or an enum is the caller's
    /// place, as every method's is.
    ///
    /// <para>A direct call on the field, because a <c>mut fn</c> writes it. Lifted into the
    /// interface first, a struct in the field was COPIED, and the copy was written: a delegated
    /// <c>mut fn</c> never changed the field, in a struct and in a class alike. A hand-written
    /// forwarder is this <c>loadfield</c> and <c>call</c>.</para>
    /// </summary>
    /// <param name="rows">The rows built so far: the field type's row is looked up in them.</param>
    /// <param name="last">Whether this is the last chance: without the row, the field is lifted
    /// and the slot called through its table, as before. Else <c>null</c> — not yet.</param>
    private static IrFunction? BuildForwarder(LambdaTable.ForwarderRequest request, TypeTable typeTable,
        IReadOnlyList<IrImpl> rows, bool last)
    {
        var (_, type, typeId, iface, ifaceId, slot, field) = request;
        var name = $"{type.Name}.{typeTable.MethodSlotsOf(ifaceId)[slot]}<by {field}>";
        var def = typeTable.Defs[typeId.Value];
        var fieldIndex = Array.IndexOf(def.FieldNames, field);
        if (fieldIndex < 0)
            throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable, $"'{type.Name}' delegates to '{field}', which its layout does not hold", type.Declaration?.Span ?? default);
        var fieldType = def.FieldTypes[fieldIndex];
        if (iface.Members.LookupLocal(typeTable.MethodSlotsOf(ifaceId)[slot]) is not FunctionSymbol { Declaration: FunctionDecl promised })
            throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable, $"'{iface.Name}' has no declaration for slot {slot}", type.Declaration?.Span ?? default);
        // A generic interface's member in the instance's terms: 'fn key(): K' of 'Keyed<int>' is an 'int'.
        var ofInstance = typeTable.InstanceOf(ifaceId) is { } instance
            ? instance.Definition.Generics.Zip(instance.Arguments).ToDictionary(pair => pair.First.Name, pair => pair.Second, StringComparer.Ordinal)
            : null;
        IrType[] parameters;
        IrType returnType;
        using (ofInstance is not null ? typeTable.PushSubstitution(ofInstance) : null)
        {
            parameters = promised.Parameters.Select(p => typeTable.Lower(p.Type)).ToArray();
            returnType = promised.ReturnType is null ? new IrScalarType(IrScalar.Void) : typeTable.Lower(promised.ReturnType);
        }
        var isClass = type.Kind == TypeSymbolKind.Class;
        IrType receiver = isClass ? new IrRefType(typeId) : type.Kind == TypeSymbolKind.Enum ? new IrEnumType(typeId) : new IrStructType(typeId);

        var locals = new List<IrLocal> { new(new LocalId(0), "this", receiver) };
        for (var i = 0; i < parameters.Length; i++)
            locals.Add(new IrLocal(new LocalId(i + 1), promised.Parameters[i].Name, parameters[i]));
        var temps = new List<IrTemp>();
        TempId Temp(IrType t) { var id = new TempId(temps.Count); temps.Add(new IrTemp(id, t)); return id; }

        var blocks = new List<IrBlock>();
        var b = new BlockBuilder(blocks);
        var self = Temp(receiver);
        b.Emit(new LoadLocal(self, new LocalId(0), receiver, default));
        var held = Temp(fieldType);
        b.Emit(new LoadField(held, self, typeId, new FieldId(fieldIndex), fieldType, default));

        // What is called, and on what: the field's own function on the field itself, or the
        // slot through a table — the field's own value of the interface, or (the last resort)
        // the field lifted into it.
        TempId callee;
        FunctionId? direct = null;
        var ifaceType = new IrInterfaceType(ifaceId);
        if (fieldType is IrInterfaceType already)
        {
            // A value of a child interface is one of the parent (05 §11): its table for the
            // parent, found through the concrete type's conformance list as at any coercion.
            if (already.Type != ifaceId)
            {
                var up = Temp(ifaceType);
                b.Emit(new Downcast(up, held, ifaceId, ifaceType, default));
                held = up;
            }
            callee = held;
        }
        else
        {
            var concrete = fieldType switch
            {
                IrRefType r => r.Type,
                IrStructType s => s.Type,
                IrEnumType e => e.Type,
                _ => throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable, $"'{type.Name}' delegates '{iface.Name}' to '{field}', whose type cannot carry an interface value", type.Declaration?.Span ?? default),
            };
            // the field's value is dispatched through here: its table is wanted
            typeTable.MarkLifted(concrete, ifaceId);
            foreach (var row in rows)
                if (row.Type == concrete && row.Interface == ifaceId && slot < row.Methods.Length)
                {
                    direct = row.Methods[slot];
                    break;
                }
            if (direct is null && !last) return null;
            if (direct is not null) callee = held;
            else
            {
                callee = Temp(ifaceType);
                b.Emit(new MakeInterface(callee, held, concrete, ifaceId, default));
            }
        }

        var args = new TempId[parameters.Length + 1];
        args[0] = callee;
        for (var i = 0; i < parameters.Length; i++)
        {
            args[i + 1] = Temp(parameters[i]);
            b.Emit(new LoadLocal(args[i + 1], new LocalId(i + 1), parameters[i], default));
        }
        var isVoid = returnType is IrScalarType { Kind: IrScalar.Void };
        TempId? result = isVoid ? null : Temp(returnType);
        if (direct is { } own) b.Emit(new Call(result, own, args, default));
        else b.Emit(new CallVirt(result, ifaceId, slot, args, returnType, default));

        // The slot's member throws: the forwarder does, as the function written by hand
        // would — the error its call set goes on through the caller's slot, the value
        // on to the return. Built as a function that throws nothing, it had no slot to pass the
        // error through: the error was dropped, and the call answered a zero.
        var slotThrows = typeTable.Defs[ifaceId.Value].SlotThrows;
        var throws = slot < slotThrows.Length && slotThrows[slot];
        if (throws)
        {
            var failed = b.NewBlock();
            var went = b.NewBlock();
            b.Seal(new ErrorBranch(failed, went, default));
            b.SwitchTo(failed);
            b.Seal(new Propagate(default));
            b.SwitchTo(went);
        }
        b.Seal(new Return(result, default));

        return new IrFunction(name, returnType, locals.Count, locals, temps, blocks)
        {
            Entry = new BlockId(0),
            ReceiverByRef = !isClass,
            Throws = throws,
        };
    }

    /// <summary>The visible <c>extend T :: [I]</c> blocks that establish exactly this conformance. Empty
    /// means that if it holds at all, it is declared.</summary>
    private static List<ExtensionBlock> ExtendBlocksFor(Compilation compilation, TypeSymbol type,
        TypeSymbol iface, BindingResult binding)
    {
        var found = new List<ExtensionBlock>();
        foreach (var block in compilation.Extensions.Blocks)
        {
            if (!ReferenceEquals(block.Target, type)) continue;
            foreach (var node in block.Decl.Interfaces)
                if (ReferenceEquals(Conformance.InterfaceOf(node, binding), iface))
                {
                    found.Add(block);
                    break;
                }
        }
        return found;
    }

    /// <summary>
    /// Drains everything the vtable rows pulled in, until nothing more arrives.
    ///
    /// <para>All FOUR kinds, not two: a row for a generic instance requests its method
    /// (<c>ListIterator&lt;int&gt;.next</c>), which arises only through the monomorphization; a
    /// default of a generic interface requests a lambda and further instances behind it. A kind
    /// missing here leaves a row pointing at a FunctionId nobody filled, which the verifier
    /// reports as "targets f7, which is out of range".</para>
    /// </summary>
    private static void DrainLate(List<(FunctionId Id, IrFunction Function)> late,
        CoroutineTable coroutines, InstanceTable instances, LambdaTable lambdas,
        ExtensionTable extensions, TypeResult types,
        Dictionary<FunctionSymbol, FunctionId> ids, ImportTable imports, TypeTable typeTable,
        GlobalTable globals)
    {
        for (var round = 0; round < MaxLoweringRounds; round++)
        {
            var before = late.Count;
            late.AddRange(coroutines.LowerAll());
            late.AddRange(instances.LowerAll(types, ids, imports, typeTable, globals, lambdas));
            late.AddRange(extensions.LowerAll(types, ids, imports, typeTable, globals, lambdas,
                instances));
            late.AddRange(lambdas.LowerAll(types, ids, imports, typeTable, globals, instances));
            if (late.Count == before) return;
        }
    }

    /// <summary>The method of a generic instance, requested through the monomorphization. <c>null</c>
    /// when the type is not generic or does not have the method.</summary>
    private static FunctionId? ResolveInInstance(TypeTable typeTable, TypeId typeId, string method,
        InstanceTable instances)
    {
        if (typeTable.InstanceOf(typeId) is not { } instance) return null;
        if (instance.Definition.Members.LookupLocal(method) is not FunctionSymbol symbol) return null;
        if (symbol.Declaration is not FunctionDecl declaration || declaration.Body is null) return null;

        return instances.RequestMethod(symbol, declaration, instance, default);
    }

    private static FunctionId? ResolveChosenImpl(FunctionSymbol chosen, TypeId typeId, LyrType? ifaceInstance,
        Compilation compilation, Dictionary<FunctionSymbol, FunctionId> ids,
        ExtensionTable extensions, TypeTable typeTable, InstanceTable instances, TypeResult types)
    {
        if (ids.TryGetValue(chosen, out var id)) return id;
        if (chosen.Declaration is not FunctionDecl { Body: not null } decl) return null;

        if (compilation.Extensions.BlockOf(chosen) is { Target: { } blockTarget } block)
        {
            if (block.Generics.Length > 0)
            {
                if (typeTable.InstanceOf(typeId) is not { } instance || block.TargetType is not { } pattern) return null;
                Dictionary<GenericParamSymbol, LyrType> map;
                LyrType[] opened = [];
                if (types.BlockBinding is { } bindBlock)
                {
                    if (bindBlock(block, instance, ifaceInstance) is not { } bound) return null;
                    (map, opened) = bound;
                }
                else
                {
                    map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
                    if (!TypeFacts.Match(pattern, instance, map)) return null;
                }
                return instances.RequestExtension(chosen, decl, block, map, instance, default,
                    opened.Length > 0 ? opened : null);
            }
            return extensions.Request(chosen, decl, block.Module, blockTarget,
                decl.IsStatic ? null : blockTarget, decl.IsStatic ? null : block.Decl.Target);
        }

        if (typeTable.InstanceOf(typeId) is { } ownInstance)
            return instances.RequestMethod(chosen, decl, ownInstance, default);

        return null;
    }

    private static FunctionId? ResolveInExtensions(List<ExtensionBlock> blocks, string method,
        ExtensionTable extensions, TypeTable typeTable, TypeId typeId, InstanceTable instances)
    {
        foreach (var block in blocks)
        {
            if (block.MethodScope.LookupLocal(method) is not FunctionSymbol symbol) continue;
            if (symbol.Declaration is not FunctionDecl decl || decl.Body is null) continue;
            if (block.Target is not { } target) continue;

            // A generic block's method for THIS instance: the block's parameters as the
            // instance binds them.
            if (block.Generics.Length > 0)
            {
                if (typeTable.InstanceOf(typeId) is not { } instance || block.TargetType is not { } pattern) continue;
                var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
                if (!TypeFacts.Match(pattern, instance, map)) continue;
                return instances.RequestExtension(symbol, decl, block, map, instance, default);
            }

            // requests it if that has not happened yet: a vtable row is a use
            return extensions.Request(symbol, decl, block.Module, target,
                decl.IsStatic ? null : target, decl.IsStatic ? null : block.Decl.Target);
        }
        return null;
    }

    /// <summary>Was a value of the type made into the interface, or into a child of it?</summary>
    private static bool LiftedInto(TypeTable typeTable, TypeId concrete, TypeSymbol iface,
        List<(TypeSymbol Symbol, TypeId Id)> interfaces, BindingResult binding) =>
        typeTable.Lifted.Any(l => l.Concrete == concrete
            && interfaces.FirstOrDefault(i => i.Id == l.Iface).Symbol is { } into
            && Conformance.WithParents(into, binding).Any(p => ReferenceEquals(p, iface)));

    /// <summary>The table a blanket block gives a type (05 §13 rule 8): each slot the block's member
    /// with its parameter bound by the type — the block implements the interface's whole chain —,
    /// else the interface's default for the type. <c>null</c> where a slot has neither.</summary>
    private static FunctionId[]? BlanketRow(ExtensionBlock block, LyrType reached, TypeSymbol iface, LyrType? ifaceInstance,
        string[] slots, TypeResult types, BindingResult binding, Dictionary<FunctionSymbol, FunctionId> ids, InstanceTable instances)
    {
        Dictionary<GenericParamSymbol, LyrType> map;
        LyrType[] opened = [];
        if (types.BlockBinding is { } bindBlock)
        {
            if (bindBlock(block, reached, ifaceInstance) is not { } bound) return null;
            (map, opened) = bound;
        }
        else
        {
            map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
            if (block.TargetType is not { } pattern || !TypeFacts.Match(pattern, reached, map)) return null;
        }
        var row = new FunctionId[slots.Length];
        for (var i = 0; i < slots.Length; i++)
        {
            FunctionId? target = block.MethodScope.LookupLocal(slots[i]) is FunctionSymbol member
                                 && member.Declaration is FunctionDecl { Body: not null } decl
                ? instances.RequestExtension(member, decl, block, map, reached, default,
                    opened.Length > 0 ? opened : null)
                : null;
            target ??= TypeFacts.SymbolOf(reached) is { } holder
                ? ExpandedDefault(holder, reached, iface, slots[i], types, binding, instances)
                : null;
            target ??= DefaultFor(iface, slots[i], reached, instances, binding);
            if (target is not { } id) return null;
            row[i] = id;
        }
        return row;
    }

    private static FunctionId? Resolve(TypeSymbol owner, string method,
        Dictionary<FunctionSymbol, FunctionId> ids) =>
        owner.Members.LookupLocal(method) is FunctionSymbol symbol
        && ids.TryGetValue(symbol, out var id)
            ? id
            : null;
}
