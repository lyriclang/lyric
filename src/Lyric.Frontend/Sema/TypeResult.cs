using Lyric.Core;
using Lyric.AST;
using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>
/// The side table of type checking: the type of every expression plus the resolved symbols of
/// expression references (identifier to local, parameter, global, function, …). Like
/// <see cref="BindingResult"/> it leaves the AST immutable.
/// </summary>
public sealed class TypeResult
{
    private readonly TypeResult? _parent;

    /// <summary>The module whose check is writing now; the checker sets it where it sets its current module
    ///. <c>null</c> outside any module's check.</summary>
    public ModuleSymbol? Writing { get; set; }

    // the value parameters the check of a module found to be lengths, by the module's name
    private readonly Dictionary<string, List<GenericParamSymbol>> _lengthsFound = new(StringComparer.Ordinal);

    internal void LengthFound(GenericParamSymbol parameter, ModuleSymbol? module)
    {
        parameter.LengthFound = true;
        var name = module?.FullName ?? ResultOrigins.None;
        if (!_lengthsFound.TryGetValue(name, out var found)) _lengthsFound[name] = found = [];
        found.Add(parameter);
    }

    /// <summary>The declarations of those of a module: no signature says it, so the fingerprint does.</summary>
    internal IEnumerable<Node?> LengthsFoundIn(ModuleSymbol module) =>
        _lengthsFound.TryGetValue(module.FullName, out var found) ? found.Select(p => (Node?)p.Declaration) : [];

    /// <summary>The pass of the check that is writing now, counted from the first: where in a program-wide list a module's entry stands
    /// is the pass first and the module's place in the order second.</summary>
    internal int Phase { get; set; }

    /// <summary>How often a module was taken out of a list where the entries one (asker, pass) had made did not stand together:
    /// the places a recheck puts them back to hold only when they do, so a recheck is proved only where this is <c>0</c>.</summary>
    public int SeatBreaks { get; internal set; }

    /// <summary>Which module's check wrote each entry of the program's tables.</summary>
    public ResultOrigins Origins { get; } = new();

    /// <summary>For every program table that records its origins: how many entries it holds and the origin of each.
    /// The two must agree; a writer that made an entry without noting it shows as a difference.</summary>
    public IReadOnlyDictionary<string, (int Entries, IReadOnlyList<string> Origins)> OriginReport()
    {
        var sizes = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["ComptimeSites"] = ComptimeSites.Count,
            ["Exports"] = Exports.Count,
            ["CHeaderTypes"] = CHeaderTypes.Count,
            ["ReparsedRoots"] = ReparsedRoots.Count,
            ["_inheritedDefaults"] = InheritedDefaults.Count,
            ["_askedInterfaces"] = AskedInterfaces.Count,
            ["_exportSymbols"] = ExportSymbols.Count,
            ["_assocAnswers"] = _assocAnswers.Values.Sum(by => by.Values.Sum(list => list.Count)),
            ["_blockAnswers"] = _blockAnswers.Count,
            ["_conformanceImpls"] = _conformanceImpls.Values.Sum(list => list.Count),
            ["_blockConformances"] = _blockConformances.Count,
            ["_witnessArguments"] = _witnessArguments.Count,
            ["_expansions"] = _expansions.Count,
        };
        var origins = new Dictionary<string, IEnumerable<string>>(StringComparer.Ordinal)
        {
            ["ComptimeSites"] = ComptimeSites.FirstAskers,
            ["Exports"] = Exports.FirstAskers,
            ["CHeaderTypes"] = CHeaderTypes.FirstAskers,
            ["ReparsedRoots"] = ReparsedRoots.FirstAskers,
            ["_inheritedDefaults"] = InheritedDefaults.FirstAskers,
            ["_askedInterfaces"] = AskedInterfaces.FirstAskers,
            ["_exportSymbols"] = ExportSymbols.FirstAskers,
            ["_assocAnswers"] = _assocAnswers.Values.SelectMany(by => by.Values).SelectMany(list => list).Select(e => e.By.First),
            ["_blockAnswers"] = _blockAnswers.Select(e => e.By.First),
            ["_conformanceImpls"] = _conformanceImpls.Values.SelectMany(list => list).Select(e => e.By.First),
            ["_blockConformances"] = _blockConformances.Select(e => e.By.First),
            ["_witnessArguments"] = _witnessArguments.Select(e => e.By.First),
            ["_expansions"] = _expansions.Values.Select(e => e.By.First),
        };
        foreach (var (table, size) in Origins.Declared) (sizes[table], origins[table]) = (size, Origins.Of(table));
        return sizes.ToDictionary(e => e.Key, e => (e.Value, (IReadOnlyList<string>)origins[e.Key].ToList()), StringComparer.Ordinal);
    }

    /// <summary>
    /// Takes a module out of this result, so that it can be checked again: its container, and of the program's tables
    /// every entry that names a declaration of the module or that no other module asked for. An entry another module
    /// asked for too stays, with one asker less. What the parent holds is not touched, and neither is the compilation:
    /// its blocks go by <see cref="ExtensionRegistry.RemoveFrom"/>.
    /// </summary>
    public void RemoveFrom(ModuleSymbol module, bool withWhatNamesIt = false)
    {
        var name = module.FullName;
        if (_lengthsFound.Remove(name, out var lengths))
            foreach (var parameter in lengths) parameter.LengthFound = false;
        bool Declared(Symbol symbol) => ReferenceEquals(_modules.Of(symbol).Module, module);
        bool Written(Node node) => ReferenceEquals(_modules.Of(node).Module, module);
        bool Block(ExtensionBlock block) => ReferenceEquals(block.Module, module);
        // with the flag set, an entry another module asked for goes too where it names a declaration of the module
        bool Named(bool names) => withWhatNamesIt && names;

        // a default written in the module is set in place from its text again when the module is checked again, for every conformer:
        // what the expansion wrote about the nodes it made (the rewrites of its initializers, the members of its field reads) lies in the
        // module's container, which goes
        var withdrawn = new List<Span>();
        foreach (var (key, value) in _expansions.ToArray())
            if (value.By.Remove(name) | Written(key.Default) | Named(Declared(key.Conformer)))
            {
                _expansions.Remove(key);
                Retire(value.Expansion);
                if (Written(key.Default)) withdrawn.Add(key.Default.Span);
            }

        bool InWithdrawn(Node n) => withdrawn.Exists(d => d.File == n.Span.File && d.Start <= n.Span.Start && n.Span.End <= d.End);
        // every question of where something is declared is asked before the module's container goes
        ComptimeSites.RemoveFrom(name, site => Written(site) || InWithdrawn(site));
        Exports.RemoveFrom(name, e => Written(e.Function));
        CHeaderTypes.RemoveFrom(name, _ => false);
        ExportSymbols.RemoveFrom(name, _ => false);
        AskedInterfaces.RemoveFrom(name, _ => false);
        // a default of an interface of this module stays for the conformers of other modules: it is theirs to ask for again
        InheritedDefaults.RemoveFrom(name, e => Declared(e.Conformer));
        Quotes.RemoveAll(Written);

        foreach (var (member, byConformer) in _assocAnswers.ToArray())
        {
            foreach (var (conformer, list) in byConformer.ToArray())
            {
                list.RemoveAll(e => e.By.Remove(name) | Named(Declared(conformer) | (e.Block is not null && Block(e.Block))));
                if (list.Count == 0) byConformer.Remove(conformer);
            }
            if (Named(Declared(member)) || byConformer.Count == 0) _assocAnswers.Remove(member);
        }
        _blockAnswers.RemoveAll(e => e.By.Remove(name) | Named(Declared(e.Member) | Block(e.Block)));
        _blockConformances.RemoveAll(e => e.By.Remove(name) | Named(Declared(e.Iface) | Block(e.Block)));
        _witnessArguments.RemoveAll(e => e.By.Remove(name) | Named(Declared(e.Witness)));
        foreach (var (key, list) in _conformanceImpls.ToArray())
        {
            list.RemoveAll(e => e.By.Remove(name) | Named(Declared(key.Item1) | Declared(key.Item2) | Declared(e.Impl)));
            if (list.Count == 0) _conformanceImpls.Remove(key);
        }
        // the roots last but one: whose a reparsed node is, is said by the map the container leaves with; and the roots a round of
        // a withdrawn expansion parsed again, which lie inside the default, in the interface's file
        ReparsedRoots.RemoveFrom(name, n => Written(n) || InWithdrawn(n), root => { if (CollectRetired) _retiredExpansions.Add(root); });
        // the trees parsed again for the module are of the module's last check; the next makes its own, and nothing asks for these
        { var left = _modules.Remove(module); if (CollectRetired) _retiredExpansions.AddRange(left); }
    }

    /// <summary>The module taken out has been checked again: the lists that kept its places let them go.</summary>
    internal void Settle()
    {
        ComptimeSites.Settle();
        Exports.Settle();
        CHeaderTypes.Settle();
        ReparsedRoots.Settle();
        InheritedDefaults.Settle();
        AskedInterfaces.Settle();
        ExportSymbols.Settle();
    }

    public TypeResult(TypeResult? parent = null)
    {
        _parent = parent;
        ComptimeSites = new SiteList(this);
        Exports = new OriginList<CExport>(this);
        CHeaderTypes = new OriginList<string>(this);
        ReparsedRoots = new OriginList<Node>(this);
        InheritedDefaults = new OriginList<InheritedDefault>(this);
        AskedInterfaces = new OriginList<LyrType>(this);
        ExportSymbols = new OriginList<ExportClaim>(this);
        if (parent is not null)
        {
            ComptimeSites.AddFrom(parent.ComptimeSites);
            Exports.AddFrom(parent.Exports);
            CHeaderTypes.AddFrom(parent.CHeaderTypes);
            foreach (var q in parent.Quotes)
            {
                Quotes.Add(q);
                _modules.Of(q).QuoteModule[q] = parent.QuoteModule(q);
            }
        }
    }

    /// <summary>
    /// Whether the check gave up because a construct nested deeper than it walks (§12.4).
    ///
    /// <para>Read by <c>Semantics.Analyze</c>, which then runs none of the walkers behind the
    /// checker: they recurse over the same tree, so the diagnostic would be reported correctly and
    /// the process would die in the next pass anyway. A flag rather than a search of the
    /// diagnostics for the code, because "did this analysis finish" is a fact about the analysis.
    /// </para>
    /// </summary>
    public bool NestingExceeded { get; internal set; }

    /// <summary>How many interfaces' parent chains the conformance search has walked: a step count a
    /// test holds against the number of blocks, where a clock would not.</summary>
    public int InterfaceWalks { get; internal set; }

    /// <summary>In a query that marked a position: what that position expects and how a symbol's
    /// type measures against it. <c>null</c> where the position expects nothing a ranking can use.</summary>
    public MarkerExpectation? Expectation { get; internal set; }

    /// <summary>Every table of the checked code, a container a module; what belongs to the program as a whole stays here.</summary>
    private readonly ModuleIndex _modules = new();

    /// <summary>Says whose modules the containers are: before the first write.</summary>
    internal void UseModules(Compilation compilation) => _modules.Use(compilation);

    /// <summary>Fills what asking where a node lies would otherwise fill as it is asked, so that the result can be read by several threads at
    /// once: the work after a check and the requests of an editor. Run under the lock that keeps them out; <see cref="ThawModules"/> before a
    /// check changes the result again.</summary>
    public void FreezeModules() => _modules.Freeze();

    /// <summary>Lets the result be written again by a check.</summary>
    public void ThawModules() => _modules.Thaw();

    /// <summary>Says that a body parsed again is <paramref name="owner"/>'s, whatever file its text stands in. Before
    /// anything is written about it.</summary>
    internal void RegisterReparsed(Node root, ModuleSymbol owner) => _modules.Reparsed(root, owner);

    /// <summary>The module a registered node was parsed again for; <c>null</c> for a node its file places.</summary>
    internal ModuleSymbol? ReparsedModuleOf(Node node) => _modules.ReparsedModuleOf(node);

    /// <summary>How many nodes are placed by the module that asked and not by their file; the map is gone with the result.</summary>
    public int ReparsedNodes => _modules.ReparsedNodes;

    public void BindGlobal(GlobalSymbol symbol, LyrType type) => _modules.Of(symbol).Globals[symbol] = type;

    public void SetType(Expr expr, LyrType type) => _modules.Of(expr).Types[expr] = type;

    /// <summary>
    /// Every <c>comptime</c> expression the checker accepted, in the order it met them. The
    /// order is the identity: site <c>i</c> becomes the evaluator's function
    /// <c>&lt;comptime:i&gt;</c> in the first lowering and reads value <c>i</c> in the second,
    /// and both runs check the same sources in the same order.
    /// </summary>
    public SiteList ComptimeSites { get; }

    /// <summary>The program's exports (<c>@Export</c>) in the order the checker met them: each
    /// function with its C symbol and its declaration as the library's header writes it.</summary>
    public OriginList<CExport> Exports { get; }

    /// <summary>The definitions of the <c>@Layout</c> types the exports' declarations name, each
    /// after the types its own fields name.</summary>
    public OriginList<string> CHeaderTypes { get; }

    /// <summary>Every default a conformer takes from an interface, with the conformer as 'Self'.</summary>
    internal OriginList<InheritedDefault> InheritedDefaults { get; }

    /// <summary>The interfaces a type test or a type pattern asks about (05 §9 rules 2, 5), each once.</summary>
    internal OriginList<LyrType> AskedInterfaces { get; }

    /// <summary>The C symbols the exports claimed, each with where.</summary>
    internal OriginList<ExportClaim> ExportSymbols { get; }

    /// <summary>The quotes of the program, in the order the checker met them, each
    /// with the module it stands in: the lowering numbers them for the interpreter, which builds
    /// the tree, and a free name of the content is that module's.</summary>
    public List<QuoteExpr> Quotes { get; } = [];
    public void NoteQuote(QuoteExpr quote, string module)
    {
        if (_modules.Of(quote).QuoteModule.TryAdd(quote, module)) Quotes.Add(quote);
    }
    public string QuoteModule(QuoteExpr quote) => _modules.Of(quote).QuoteModule[quote];

    /// <summary>A Lyric 5 attribute's value: the struct it writes, as the
    /// <c>comptime</c> site the checker made of it — one of <see cref="ComptimeSites"/>, whose
    /// evaluated constant holds every field, written or defaulted.</summary>
    public ComptimeExpr? AttributeValueOf(AttributeNode attribute) =>
        _modules.Of(attribute).AttributeValues.GetValueOrDefault(attribute) ?? _parent?.AttributeValueOf(attribute);

    internal void SetAttributeValue(AttributeNode attribute, ComptimeExpr value) => _modules.Of(attribute).AttributeValues[attribute] = value;

    /// <summary>Every typed expression with its type. The consumer is the test that checks the
    /// <see cref="ErrorType"/> invariant; without an enumeration it could only be checked where
    /// someone already looks.</summary>
    public IEnumerable<KeyValuePair<Expr, LyrType>> AllTypes =>
        _parent is null ? OwnTypes : OwnTypes.Concat(_parent.AllTypes);

    private IEnumerable<KeyValuePair<Expr, LyrType>> OwnTypes => _modules.InOrder().SelectMany(t => t.Types);
    public LyrType TypeOf(Expr expr) =>
        _modules.Of(expr).Types.TryGetValue(expr, out var t) ? t : _parent?.TypeOf(expr) ?? LyrType.Error;

    /// <summary>Did the checker give this expression the error type? Unlike <see cref="TypeOf"/>,
    /// not for a node it gives no type of its own, such as the range in <c>xs[1..]</c>.</summary>
    public bool IsRefused(Expr expr) =>
        _modules.Of(expr).Types.TryGetValue(expr, out var t) ? t.IsError : (_parent?.IsRefused(expr) ?? false);

    /// <summary>Every type an expression of the program has: what a value of an interface can hold.</summary>
    public IEnumerable<LyrType> ExpressionTypes =>
        _parent is null ? OwnTypes.Select(t => t.Value) : OwnTypes.Select(t => t.Value).Concat(_parent.ExpressionTypes);

    /// <summary>The types of the expressions of the modules in <paramref name="scope"/>, each with its module; of every module for <c>null</c>.</summary>
    internal IEnumerable<(ModuleSymbol? Module, LyrType Type)> ExpressionTypesIn(IReadOnlySet<ModuleSymbol>? scope) =>
        _modules.InOrder().Where(t => scope is null || t.Module is { } m && scope.Contains(m)).SelectMany(t => t.Types.Values.Select(v => (t.Module, v)))
            .Concat(scope is null ? _parent?.ExpressionTypes.Select(v => ((ModuleSymbol?)null, v)) ?? [] : []);

    /// <summary>The types of the expressions of the modules that are not in <paramref name="scope"/>, those of the parent included.</summary>
    internal IEnumerable<(ModuleSymbol? Module, LyrType Type)> ExpressionTypesOutside(IReadOnlySet<ModuleSymbol> scope) =>
        _modules.InOrder().Where(t => t.Module is not { } m || !scope.Contains(m)).SelectMany(t => t.Types.Values.Select(v => (t.Module, v)))
            .Concat(_parent?.ExpressionTypes.Select(v => ((ModuleSymbol?)null, v)) ?? []);

    public void BindRef(Node node, Symbol symbol) => _modules.Of(node).Refs[node] = symbol;

    public void RecordLocalImportBinding(ImportDecl import, ImportBindingSymbol binding)
    {
        if (!_modules.Of(import).LocalImportBindings.TryGetValue(import, out var list))
            _modules.Of(import).LocalImportBindings[import] = list = [];
        list.Add(binding);
    }

    public IReadOnlyList<ImportBindingSymbol> LocalImportBindings(ImportDecl import) =>
        _modules.Of(import).LocalImportBindings.TryGetValue(import, out var list) ? list : (_parent?.LocalImportBindings(import) ?? []);

    private IEnumerable<ImportBindingSymbol> OwnLocalImportBindings =>
        _modules.InOrder().SelectMany(t => t.LocalImportBindings.Values).SelectMany(x => x);

    public IEnumerable<ImportBindingSymbol> AllLocalImportBindings =>
        _parent is null
            ? OwnLocalImportBindings
            : OwnLocalImportBindings.Concat(_parent.AllLocalImportBindings);

    public void RecordLocalImportModules(ImportDecl import, IEnumerable<ModuleSymbol> modules)
    {
        if (!_modules.Of(import).LocalImportModules.TryGetValue(import, out var list))
            _modules.Of(import).LocalImportModules[import] = list = [];
        foreach (var m in modules)
            if (!list.Any(existing => ReferenceEquals(existing, m)))
                list.Add(m);
    }

    public IReadOnlyList<ModuleSymbol> LocalImportModules(ImportDecl import) =>
        _modules.Of(import).LocalImportModules.TryGetValue(import, out var list) ? list : (_parent?.LocalImportModules(import) ?? []);

    public void BindCallerExpr(Param parameter, string target) => _modules.Of(parameter).CallerExpr[parameter] = target;

    /// <summary>A <c>string</c> argument of a C function's <c>CStr</c> parameter: it crosses as
    /// its bytes, without a copy.</summary>
    public bool IsCStrArgument(Expr argument) => _modules.Of(argument).CstrArguments.Contains(argument) || (_parent?.IsCStrArgument(argument) ?? false);
    internal void MarkCStrArgument(Expr argument) => _modules.Of(argument).CstrArguments.Add(argument);

    internal void SetAdaptedIntConstant(Expr expr, ulong bits) => _modules.Of(expr).AdaptedConstants[expr] = (bits, null);
    internal void SetAdaptedFloatConstant(Expr expr, double value) => _modules.Of(expr).AdaptedConstants[expr] = (null, value);

    public bool TryGetAdaptedConstant(Expr expr, out ulong? intBits, out double? floatValue)
    {
        if (_modules.Of(expr).AdaptedConstants.TryGetValue(expr, out var entry))
        {
            intBits = entry.IntBits;
            floatValue = entry.FloatValue;
            return true;
        }
        if (_parent is not null) return _parent.TryGetAdaptedConstant(expr, out intBits, out floatValue);
        intBits = null;
        floatValue = null;
        return false;
    }

    /// <summary>A function — named, or a lambda that captures nothing — where a C function's
    /// pointer is expected: C calls it through a trampoline.</summary>
    public bool IsCCallback(Expr source) => _modules.Of(source).CCallbacks.Contains(source) || (_parent?.IsCCallback(source) ?? false);
    internal void MarkCCallback(Expr source) => _modules.Of(source).CCallbacks.Add(source);

    /// <summary><c>Callback&lt;C&gt;.new(closure)</c>: which of <c>C</c>'s parameters is the
    /// userdata — its first or its last —, or <c>null</c> for any other call.</summary>
    public int? CallbackUserdataOf(CallExpr call) =>
        _modules.Of(call).CallbackUserdata.TryGetValue(call, out var at) ? at : _parent?.CallbackUserdataOf(call);
    /// <summary>For an array or a view a C function takes as a pointer to its first element:
    /// whether that pointer writes; <c>null</c> for any other argument.</summary>
    public bool? ViewArgumentOf(Expr argument) =>
        _modules.Of(argument).ViewArguments.TryGetValue(argument, out var writes) ? writes : _parent?.ViewArgumentOf(argument);
    internal void MarkViewArgument(Expr argument, bool writes) => _modules.Of(argument).ViewArguments[argument] = writes;

    internal void SetCallbackUserdata(CallExpr call, int at) => _modules.Of(call).CallbackUserdata[call] = at;

    public bool IsLibrarySymbol(CallExpr call) => _modules.Of(call).LibrarySymbols.Contains(call) || (_parent?.IsLibrarySymbol(call) ?? false);
    internal void SetLibrarySymbol(CallExpr call) => _modules.Of(call).LibrarySymbols.Add(call);

    /// <summary>Whether <c>p.x</c> is the field <c>x</c> of what the pointer <c>p</c> points at.</summary>
    public bool IsPointeeField(MemberExpr member) =>
        _modules.Of(member).PointeeFields.Contains(member) || (_parent?.IsPointeeField(member) ?? false);
    internal void MarkPointeeField(MemberExpr member) => _modules.Of(member).PointeeFields.Add(member);

    /// <summary>Whether <c>&amp;x</c> is the address of <c>x</c> as a pointer.</summary>
    public bool IsAddress(Expr mark) => _modules.Of(mark).Addresses.Contains(mark) || (_parent?.IsAddress(mark) ?? false);
    internal void MarkAddress(Expr mark) => _modules.Of(mark).Addresses.Add(mark);

    /// <summary>Every <c>&amp;x</c> of the program that is an address.</summary>
    internal IEnumerable<Expr> AddressMarks =>
        _modules.InOrder().SelectMany(t => t.Addresses).Concat(_parent?.AddressMarks ?? []);

    /// <summary>The parameter whose argument's text <paramref name="parameter"/> takes, or
    /// <c>null</c> where no <c>@callerExpr</c> sits on it.</summary>
    public string? CallerExprOf(Param parameter) =>
        _modules.Of(parameter).CallerExpr.GetValueOrDefault(parameter) ?? _parent?.CallerExprOf(parameter);

    public void BindCallerPlace(Param parameter, CallerPlace place) => _modules.Of(parameter).CallerPlace[parameter] = place;

    /// <summary>What of the call's place <paramref name="parameter"/> takes, or <c>null</c> where
    /// neither <c>@callerLine</c> nor <c>@callerFile</c> sits on it.</summary>
    public CallerPlace? CallerPlaceOf(Param parameter) =>
        _modules.Of(parameter).CallerPlace.TryGetValue(parameter, out var place) ? place : _parent?.CallerPlaceOf(parameter);

    /// <summary>The source text of a span — what a call wrote —, for the lowering.</summary>
    public Func<Lyric.Core.Span, string>? SourceText { get; internal set; }

    /// <summary>Where a span begins, as the binary names it: the file
    /// as a backtrace has it, and the line. The compiler sets it before it lowers.</summary>
    public Func<Lyric.Core.Span, (string File, int Line)>? SourcePlace { get; internal set; }

    /// <summary>The block a call through a constraint reaches on a concrete type where no symbol
    /// of the type holds the conformance (05 §13 rules 6, 8), with the block's method of the
    /// member's name — the sema's answer at the instance the lowering reached. Given the instance
    /// the constraint asks for (<c>Into&lt;Centimeters&gt;</c>), it binds the parameters only the
    /// block's conformance names (rule 9): <c>Open</c>, empty where there are none.</summary>
    public Func<LyrType, FunctionSymbol, LyrType?, (ExtensionBlock Block, FunctionSymbol? Method, IReadOnlyDictionary<GenericParamSymbol, LyrType> Open)?>? ConformanceBlock { get; internal set; }

    public void SetImplicitInstance(ImplicitMemberExpr member, GenericInstance instance) => _modules.Of(member).ImplicitInstances[member] = instance;

    /// <summary>The instance whose static an implicit member names: <c>.of(f)</c> at an expected <c>Result&lt;int, E&gt;</c>.</summary>
    public GenericInstance? ImplicitInstanceOf(ImplicitMemberExpr member) =>
        _modules.Of(member).ImplicitInstances.GetValueOrDefault(member) ?? _parent?.ImplicitInstanceOf(member);

    public void SetImplicitExpected(ImplicitMemberExpr member, LyrType expected) => _modules.Of(member).ImplicitExpected[member] = expected;

    /// <summary>The expected contextual type recorded at <paramref name="member"/> when the checker inspected an implicit member expression.</summary>
    public LyrType? ImplicitExpectedOf(ImplicitMemberExpr member) =>
        _modules.Of(member).ImplicitExpected.GetValueOrDefault(member) ?? _parent?.ImplicitExpectedOf(member);

    public void SetOpenBlockArguments(Node call, IReadOnlyDictionary<GenericParamSymbol, LyrType> bound) => _modules.Of(call).OpenBlockArguments[call] = bound;

    public IReadOnlyDictionary<GenericParamSymbol, LyrType>? OpenBlockArgumentsOf(Node call) =>
        _modules.Of(call).OpenBlockArguments.GetValueOrDefault(call) ?? _parent?.OpenBlockArgumentsOf(call);

    public void RecordConstraintInstance(MemberExpr member, LyrType instance) => _modules.Of(member).ConstraintInstances[member] = instance;

    public void MarkDefaultCall(MemberExpr member) => _modules.Of(member).DefaultCalls.Add(member);
    public bool IsDefaultCall(MemberExpr member) => _modules.Of(member).DefaultCalls.Contains(member) || (_parent?.IsDefaultCall(member) ?? false);

    public LyrType? ConstraintInstanceOf(MemberExpr member) =>
        _modules.Of(member).ConstraintInstances.GetValueOrDefault(member) ?? _parent?.ConstraintInstanceOf(member);

    /// <summary>Whether a type conforms to an interface — the sema's answer at an instance the
    /// lowering reached, for a question the checked code could not settle: is the concrete
    /// iterator of a generic loop Closeable.</summary>
    public Func<LyrType, TypeSymbol, bool>? Satisfies { get; internal set; }

    /// <summary>Whether an interface can be the type of a value — only such a one has a
    /// table, and only its defaults are lowered once for it.</summary>
    public Func<TypeSymbol, bool>? ValueInterface { get; internal set; }

    public Func<ExtensionBlock, LyrType, LyrType?, (Dictionary<GenericParamSymbol, LyrType> Subst, LyrType[] Opened)?>? BlockBinding { get; internal set; }

    public Func<LyrType, TypeSymbol, ExtensionBlock?>? BlanketBlockFor { get; internal set; }

    /// <summary>Per-compilation associated-type answers (keeps shared stdlib symbols immutable).</summary>
    private readonly Dictionary<AssociatedTypeSymbol, Dictionary<TypeSymbol, List<(LyrType Instance, LyrType Answer, ExtensionBlock? Block, Askers By)>>> _assocAnswers =
        new(ReferenceEqualityComparer.Instance);
    private readonly List<(AssociatedTypeSymbol Member, ExtensionBlock Block, LyrType Answer, Askers By)> _blockAnswers = [];

    internal Func<AssociatedTypeSymbol, LyrType, LyrType?>? ResolveBlockAnswer { get; set; }

    /// <summary>Records what <paramref name="conformer"/> answers for <paramref name="member"/> at
    /// <paramref name="instance"/>. <paramref name="block"/> is the block that gave the conformance,
    /// where one did: the symbol of the conformer is the same in every check that holds it, and the
    /// block is what says whose answer this is (see <see cref="BlockInWorld"/>).</summary>
    public void BindAssociated(AssociatedTypeSymbol member, TypeSymbol conformer, LyrType instance, LyrType answer,
        ExtensionBlock? block = null)
    {
        if (!_assocAnswers.TryGetValue(member, out var byConformer))
            _assocAnswers[member] = byConformer = new Dictionary<TypeSymbol, List<(LyrType, LyrType, ExtensionBlock?, Askers)>>(ReferenceEqualityComparer.Instance);
        if (!byConformer.TryGetValue(conformer, out var list))
            byConformer[conformer] = list = new List<(LyrType, LyrType, ExtensionBlock?, Askers)>();
        list.Add((instance, answer, block, new Askers(Writing?.FullName ?? ResultOrigins.None)));
    }

    public LyrType? AssociatedAnswer(AssociatedTypeSymbol member, TypeSymbol conformer, LyrType? instance, bool exact = false) =>
        AssociatedAnswer(member, conformer, instance, exact, null);

    /// <param name="visible">What the asking result — the leaf of the chain — allows of the blocks a
    /// parent recorded; <c>null</c> at the leaf itself, whose own answers all count.</param>
    private LyrType? AssociatedAnswer(AssociatedTypeSymbol member, TypeSymbol conformer, LyrType? instance, bool exact,
        Func<ExtensionBlock, bool>? visible)
    {
        if (_assocAnswers.TryGetValue(member, out var byConformer)
            && byConformer.TryGetValue(conformer, out var list) && list.Count > 0)
        {
            var seen = visible is null ? list : list.Where(e => e.Block is null || visible(e.Block)).ToList();
            if (instance is not null)
                foreach (var (at, answer, _, _) in seen)
                    if (LyrType.Equal(at, instance)) return answer;
            if (!exact && seen.Count > 0) return seen[0].Answer;
        }
        return _parent?.AssociatedAnswer(member, conformer, instance, exact, visible ?? BlockInWorld);
    }

    public LyrType? BuiltinAssociatedAnswer(AssociatedTypeSymbol member, string name, LyrType? instance) =>
        BuiltinAssociatedAnswer(member, name, instance, null);

    private LyrType? BuiltinAssociatedAnswer(AssociatedTypeSymbol member, string name, LyrType? instance,
        Func<ExtensionBlock, bool>? visible)
    {
        if (_assocAnswers.TryGetValue(member, out var byConformer))
            foreach (var conformer in byConformer.Keys)
                if (conformer.Kind == TypeSymbolKind.Builtin && conformer.Name == name
                    && AssociatedAnswer(member, conformer, instance, false, visible) is { } answered)
                    return answered;
        return _parent?.BuiltinAssociatedAnswer(member, name, instance, visible ?? BlockInWorld);
    }

    public void RecordBlockAnswer(AssociatedTypeSymbol member, ExtensionBlock block, LyrType answer)
    {
        _blockAnswers.Add((member, block, answer, Origins.NoteBlock("_blockAnswers", Writing, block)));
    }

    /// <summary>Whether a block that an earlier check recorded — in a parent — is in the world of this
    /// one. A package's last check recorded the blocks of every module of the package; a query that
    /// starts from it has attached only the modules its buffer imports, and an answer or a
    /// conformance of another module's block would be one the buffer cannot see. Unset: all are.</summary>
    internal Func<ExtensionBlock, bool>? BlockInWorld { get; set; }

    private bool InWorld(ExtensionBlock block) => BlockInWorld?.Invoke(block) ?? true;

    public IEnumerable<(AssociatedTypeSymbol Member, ExtensionBlock Block, LyrType Answer)> AllBlockAnswers =>
        _parent is null ? OwnBlockAnswers : OwnBlockAnswers.Concat(_parent.AllBlockAnswers.Where(a => InWorld(a.Block)));

    public IEnumerable<(AssociatedTypeSymbol Member, ExtensionBlock Block, LyrType Answer)> OwnBlockAnswers =>
        _blockAnswers.Select(e => (e.Member, e.Block, e.Answer));

    /// <summary>The instance of a generic interface a written <c>T.Item</c> is asked of, for the
    /// lowering, which reads the path again from the syntax.</summary>
    public void RecordPathInstance(NamedType path, LyrType instance) => _modules.Of(path).PathInstances[path] = instance;

    public LyrType? PathInstance(NamedType path) =>
        _modules.Of(path).PathInstances.GetValueOrDefault(path) ?? _parent?.PathInstance(path);

    public void MarkMetaDefault(FunctionDecl fn) => _modules.Of(fn).MetaDefaults.Add(fn);
    public bool IsMetaDefault(FunctionDecl fn) => _modules.Of(fn).MetaDefaults.Contains(fn) || (_parent?.IsMetaDefault(fn) ?? false);

    /// <summary>
    /// Which function satisfied which conformance: keyed by (implementing type, interface,
    /// member), holding one entry per INSTANCE.
    ///
    /// <para>Recorded because since 3.0 the answer is not readable from the name. A type may
    /// conform to one interface twice — <c>Equatable&lt;Tag&gt;</c> and <c>Equatable&lt;int&gt;</c>
    /// — and satisfy the two with two overloaded <c>equals</c>. The vtable rows are per instance
    /// and each needs ITS one; resolving by name gives both rows the first, which is a silent
    /// wrong call. The conformance check has already compared the signatures, so the lowering
    /// reads its answer instead of comparing again.</para>
    /// </summary>
    private readonly Dictionary<(TypeSymbol, TypeSymbol, string), List<(LyrType Instance, LyrType? Self, FunctionSymbol Impl, Askers By)>>
        _conformanceImpls = new();

    // The conformances a GENERIC block gave, as the sema proved them at a use: the
    // instance, the interface, the block. A row in the lowering's tables is built for exactly
    // these, since a block's constraints may hold for one instance and not for another.
    private readonly List<(LyrType Instance, TypeSymbol Iface, ExtensionBlock Block, Askers By)> _blockConformances = new();

    public void RecordBlockConformance(LyrType instance, TypeSymbol iface, ExtensionBlock block)
    {
        foreach (var e in _blockConformances)
            if (ReferenceEquals(e.Block, block) && ReferenceEquals(e.Iface, iface) && LyrType.Equal(e.Instance, instance))
            {
                e.By.Add(Writing);
                return;
            }
        if (_parent?.BlockConformanceRecorded(instance, iface, block) ?? false) return;
        _blockConformances.Add((instance, iface, block, Origins.NoteBlock("_blockConformances", Writing, block)));
    }

    /// <summary>Drops the recorded conformances that <paramref name="holds"/> no longer answers yes to.</summary>
    public void KeepBlockConformances(Func<LyrType, ExtensionBlock, bool> holds)
    {
        // Asking may record more, at the end: the answers are collected first and taken out from the
        // end, so that the places asked about stand.
        var fallen = new List<int>();
        for (int i = 0, count = _blockConformances.Count; i < count; i++)
            if (!holds(_blockConformances[i].Instance, _blockConformances[i].Block)) fallen.Add(i);
        for (var i = fallen.Count - 1; i >= 0; i--) _blockConformances.RemoveAt(fallen[i]);
    }

    public bool BlockConformanceRecorded(LyrType instance, TypeSymbol iface, ExtensionBlock block) =>
        _blockConformances.Any(e => ReferenceEquals(e.Block, block) && ReferenceEquals(e.Iface, iface) && LyrType.Equal(e.Instance, instance))
        || (_parent?.BlockConformanceRecorded(instance, iface, block) ?? false);

    private IEnumerable<(LyrType Instance, TypeSymbol Iface, ExtensionBlock Block)> AllBlockConformances =>
        _parent is null ? OwnBlockConformances : OwnBlockConformances.Concat(_parent.AllBlockConformances.Where(e => InWorld(e.Block)));

    private IEnumerable<(LyrType Instance, TypeSymbol Iface, ExtensionBlock Block)> OwnBlockConformances =>
        _blockConformances.Select(e => (e.Instance, e.Iface, e.Block));

    /// <summary>The conformances a block on a shape or a blanket block gave a shape (05 §13 rules 6,
    /// 8), as the sema proved them: a value of the interface is made from the shape in a box.</summary>
    public IEnumerable<(LyrType Shape, TypeSymbol Iface, ExtensionBlock Block)> ShapeConformances =>
        AllBlockConformances.Where(e => (e.Block.IsConstructorTarget || e.Block.IsBlanketTarget || e.Instance is SliceOf or CoroutineOf)
            && e.Instance is ArrayOf or SliceOf or InlineArrayOf or Optional or TupleOf or FnType or CoroutineOf
            && !TypeChecker.MentionsTypeParam(e.Instance));

    /// <summary>The blanket block that gives a built-in type the interface, and the type as the sema
    /// recorded it — what a box of the built-in's value is a value of.</summary>
    public (ExtensionBlock Block, LyrType Instance)? BlanketConformanceOfBuiltin(TypeSymbol builtin, TypeSymbol iface) =>
        AllBlockConformances.Where(e => e.Block.IsBlanketTarget && ReferenceEquals(e.Iface, iface)
                && e.Instance is PrimitiveType or StringViewType && TypeFacts.Display(e.Instance) == builtin.Name)
            .Select(e => ((ExtensionBlock, LyrType)?)(e.Block, e.Instance)).FirstOrDefault();

    /// <summary>The blanket block that gives <paramref name="instance"/> the interface, as the sema
    /// proved it (05 §13 rule 8): a value of the interface is made through it.</summary>
    public ExtensionBlock? BlanketConformanceOf(LyrType instance, TypeSymbol iface) =>
        AllBlockConformances.FirstOrDefault(e => e.Block.IsBlanketTarget && ReferenceEquals(e.Iface, iface)
            && LyrType.Equal(e.Instance, instance)).Block;

    /// <summary>A generic member as the witness of a plain interface member: its
    /// own type arguments as the conformance to that interface instance bound them —
    /// <c>contains&lt;P&gt;</c> for <c>Contains&lt;char&gt;</c> is <c>contains&lt;char&gt;</c>.</summary>
    private readonly List<(FunctionSymbol Witness, LyrType Instance, LyrType[] Arguments, Askers By)> _witnessArguments = new();

    public void RecordWitnessArguments(FunctionSymbol witness, LyrType instance, LyrType[] arguments)
    {
        foreach (var w in _witnessArguments)
            if (ReferenceEquals(w.Witness, witness) && LyrType.Equal(w.Instance, instance))
            {
                w.By.Add(Writing);
                return;
            }
        _witnessArguments.Add((witness, instance, arguments, new Askers(Writing?.FullName ?? ResultOrigins.None)));
    }

    /// <summary>The witness's type arguments for the interface instance; for the interface alone,
    /// where one conformance names it, that one's.</summary>
    public LyrType[]? WitnessArgumentsOf(FunctionSymbol witness, LyrType? instance)
    {
        foreach (var w in _witnessArguments)
            if (ReferenceEquals(w.Witness, witness) && (instance is null || LyrType.Equal(w.Instance, instance)))
                return w.Arguments;
        return _parent?.WitnessArgumentsOf(witness, instance);
    }

    public void RecordConformanceImpl(TypeSymbol implementer, TypeSymbol iface, string member,
        LyrType instance, FunctionSymbol impl, LyrType? self = null)
    {
        var key = (implementer, iface, member);
        if (!_conformanceImpls.TryGetValue(key, out var entries))
            _conformanceImpls[key] = entries = new List<(LyrType, LyrType?, FunctionSymbol, Askers)>();
        foreach (var e in entries)
            if (LyrType.Equal(e.Instance, instance)
                && (self is null ? e.Self is null : e.Self is not null && LyrType.Equal(e.Self, self)))
            {
                e.By.Add(Writing);
                return;
            }
        entries.Add((instance, self, impl, new Askers(Writing?.FullName ?? ResultOrigins.None)));
    }

    public void RecordDelegation(TypeSymbol implementer, TypeSymbol iface, string field, FieldSymbol symbol) =>
        _modules.Of(implementer).Delegations[(implementer, iface)] = (field, symbol);

    public string? DelegationOf(TypeSymbol implementer, TypeSymbol iface) =>
        _modules.Of(implementer).Delegations.TryGetValue((implementer, iface), out var d) ? d.Field : _parent?.DelegationOf(implementer, iface);

    public IEnumerable<(TypeSymbol Interface, string Field)> DelegationsOf(TypeSymbol implementer)
    {
        // every delegation of a type is kept where the type is declared
        var own = _modules.Of(implementer).Delegations.Where(e => ReferenceEquals(e.Key.Item1, implementer)).Select(e => (e.Key.Item2, e.Value.Field));
        return _parent is null ? own : own.Concat(_parent.DelegationsOf(implementer));
    }

    /// <summary>The implementation for one conformance, or <c>null</c> when the name was never
    /// ambiguous and the ordinary lookup answers just as well.</summary>
    public FunctionSymbol? ConformanceImpl(TypeSymbol implementer, TypeSymbol iface, string member,
        LyrType? instance, LyrType? self = null)
    {
        if (!_conformanceImpls.TryGetValue((implementer, iface, member), out var entries))
            return _parent?.ConformanceImpl(implementer, iface, member, instance, self);

        var pool = new List<(LyrType Instance, LyrType? Self, Dictionary<GenericParamSymbol, LyrType>? SelfSubst, FunctionSymbol Impl)>();
        if (self is not null)
        {
            foreach (var e in entries)
                if (e.Self is not null && LyrType.Equal(e.Self, self))
                    pool.Add((e.Instance, e.Self, null, e.Impl));
            if (pool.Count == 0)
                foreach (var e in entries)
                    if (e.Self is not null)
                    {
                        var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
                        if (TypeFacts.Match(e.Self, self, map))
                            pool.Add((e.Instance, e.Self, map, e.Impl));
                    }
            if (pool.Count == 0)
                foreach (var e in entries)
                    if (e.Self is null)
                        pool.Add((e.Instance, e.Self, null, e.Impl));
        }

        if (pool.Count == 0)
            foreach (var e in entries)
                pool.Add((e.Instance, e.Self, null, e.Impl));

        // std.core's lists name the interface bare, and the entry reads 'Add<Self>'.
        bool Serves((LyrType Instance, LyrType? Self, Dictionary<GenericParamSymbol, LyrType>? SelfSubst, FunctionSymbol Impl) e) =>
            e.SelfSubst is null && LyrType.Equal(AtSelf(iface, e.Instance, self), instance!);

        // The one entry here may serve another instance than the one asked for: a scalar's own
        // 'add' stands in the results under std.core's, the program's 'add' for another operand
        // here. An entry of exactly the instance, wherever it is kept, is the answer.
        if (instance is not null && !pool.Any(Serves)
            && _parent?.ExactConformanceImpl(implementer, iface, member, instance, self) is { } exact)
            return exact;

        if (pool.Count == 1 && (instance is null || self is null || pool[0].Self is null || pool[0].SelfSubst is not null || LyrType.Equal(pool[0].Self!, self)))
            return pool[0].Impl;
        if (instance is null)
            return pool.Count > 0 && pool.All(e => ReferenceEquals(e.Impl, pool[0].Impl)) ? pool[0].Impl : null;

        foreach (var entry in pool)
        {
            var inst = entry.SelfSubst is not null ? TypeChecker.Substitute(entry.Instance, entry.SelfSubst, this) : entry.Instance;
            if (LyrType.Equal(AtSelf(iface, inst, self), instance))
                return entry.Impl;
        }
        return _parent?.ConformanceImpl(implementer, iface, member, instance, self);
    }

    private LyrType AtSelf(TypeSymbol iface, LyrType instance, LyrType? self) =>
        self is not null && iface.SelfParam is { } parameter
            ? TypeChecker.Substitute(instance,
                new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance) { [parameter] = self }, this)
            : instance;

    private FunctionSymbol? ExactConformanceImpl(TypeSymbol implementer, TypeSymbol iface, string member,
        LyrType instance, LyrType? self)
    {
        if (_conformanceImpls.TryGetValue((implementer, iface, member), out var entries))
            foreach (var e in entries)
                if (LyrType.Equal(AtSelf(iface, e.Instance, self), instance))
                    return e.Impl;
        return _parent?.ExactConformanceImpl(implementer, iface, member, instance, self);
    }

    public void MarkThrowingPull(Node pull, LyrType[] thrown) => _modules.Of(pull).ThrowingPulls[pull] = thrown;

    public void MarkBodyYield(YieldStmt yield) => _modules.Of(yield).BodyYields.Add(yield);

    public bool IsBodyYield(YieldStmt yield) => _modules.Of(yield).BodyYields.Contains(yield) || (_parent?.IsBodyYield(yield) ?? false);

    public void MarkGeneratorLambda(LambdaExpr lambda) => _modules.Of(lambda).GeneratorLambdas.Add(lambda);

    public void MarkSpread(Expr argument) => _modules.Of(argument).Spreads.Add(argument);

    public bool IsSpread(Expr argument) => _modules.Of(argument).Spreads.Contains(argument) || (_parent?.IsSpread(argument) ?? false);

    public bool IsGeneratorLambda(LambdaExpr lambda) => _modules.Of(lambda).GeneratorLambdas.Contains(lambda) || (_parent?.IsGeneratorLambda(lambda) ?? false);

    public LyrType[]? ThrownByPull(Node pull) =>
        _modules.Of(pull).ThrowingPulls.TryGetValue(pull, out var t) ? t : _parent?.ThrownByPull(pull);

    public void MarkRecordQuery(MemberExpr member, LocalSymbol binding) => _modules.Of(member).RecordQueries[member] = binding;

    public LocalSymbol? RecordQueryOf(MemberExpr member) =>
        _modules.Of(member).RecordQueries.GetValueOrDefault(member) ?? _parent?.RecordQueryOf(member);

    // --- errors ---------------------------------------------------------

    /// <summary>The thrown set a function declares, resolved — the bare <c>throws</c> as
    /// <c>Error</c>; empty when it throws nothing. What its BODY may throw: for a coroutine
    /// function that is what its pulls throw, not its call.</summary>
    public void RecordDeclaredThrows(FunctionDecl fn, LyrType[] set) => _modules.Of(fn).DeclaredThrows[fn] = set;

    public LyrType[] DeclaredThrows(FunctionDecl fn) =>
        _modules.Of(fn).DeclaredThrows.GetValueOrDefault(fn) ?? _parent?.DeclaredThrows(fn) ?? [];

    /// <summary>The program's <c>main</c> throws <paramref name="thrown"/> although it does not
    /// say so (<c>Cancelled</c>, which it covers itself): from here on its set holds
    /// it, and its call may throw — what the lowering asks for the error slot.</summary>
    public void RecordEntryThrows(FunctionDecl main, LyrType thrown)
    {
        var declared = DeclaredThrows(main);
        if (!declared.Any(t => LyrType.Equal(t, thrown))) _modules.Of(main).DeclaredThrows[main] = [.. declared, thrown];
        _modules.Of(main).ThrowsAtCall.Add(main);
    }

    public void RecordThrowsAtCall(FunctionDecl fn) => _modules.Of(fn).ThrowsAtCall.Add(fn);

    /// <summary>Whether a CALL of the function may throw: its set is non-empty and it is no
    /// coroutine function, whose clause belongs to its pulls. What a back end gives the caller's
    /// error slot.</summary>
    public bool ThrowsAtCall(FunctionDecl fn) => _modules.Of(fn).ThrowsAtCall.Contains(fn) || (_parent?.ThrowsAtCall(fn) ?? false);

    /// <summary>What a call may throw, in its instance's terms — the checker's settled callee,
    /// overloads and generic substitution done. Recorded for throwing calls only.</summary>
    public void RecordCallThrows(CallExpr call, LyrType[] set) => _modules.Of(call).CallThrows[call] = set;

    public LyrType[] CallThrows(CallExpr call) =>
        _modules.Of(call).CallThrows.GetValueOrDefault(call) ?? _parent?.CallThrows(call) ?? [];

    /// <summary>The type a typed <c>catch</c> clause names, resolved.</summary>
    public void RecordCatchType(CatchClause clause, LyrType type) => _modules.Of(clause).CatchTypes[clause] = type;

    public LyrType? CatchType(CatchClause clause) =>
        _modules.Of(clause).CatchTypes.GetValueOrDefault(clause) ?? _parent?.CatchType(clause);

    /// <summary>
    /// The set a catch binding carries: the types of a set clause, or
    /// what reaches a clause without a type. A rethrow of the binding throws exactly it, a match
    /// over the binding is exhaustive without a default; stored, the binding is an <c>Error</c>.
    /// </summary>
    public void RecordCatchSet(CatchClause clause, LyrType[] set) => _modules.Of(clause).CatchSets[clause] = set;

    public LyrType[]? CatchSet(CatchClause clause) =>
        _modules.Of(clause).CatchSets.GetValueOrDefault(clause) ?? _parent?.CatchSet(clause);

    /// <summary>The type a type pattern tests, resolved — named or not.</summary>
    public void RecordTypeTested(TypePattern pattern, LyrType type) => _modules.Of(pattern).TypesTested[pattern] = type;

    public LyrType? TypeTested(TypePattern pattern) =>
        _modules.Of(pattern).TypesTested.GetValueOrDefault(pattern) ?? _parent?.TypeTested(pattern);

    /// <summary>The types a type-set pattern tests, resolved — the set its binding carries.</summary>
    public void RecordTypeSet(TypeSetPattern pattern, LyrType[] set) => _modules.Of(pattern).TypeSets[pattern] = set;

    public LyrType[]? TypeSet(TypeSetPattern pattern) =>
        _modules.Of(pattern).TypeSets.GetValueOrDefault(pattern) ?? _parent?.TypeSet(pattern);

    /// <summary>The type alias a pattern's path is written through — <c>C</c> of <c>C.Red</c> and of
    /// <c>C { x }</c> — which the pattern's own symbol (the variant, the struct) does not say.</summary>
    public void RecordPatternAlias(VariantPattern pattern, TypeSymbol alias) => _modules.Of(pattern).PatternAliases[pattern] = alias;

    public TypeSymbol? PatternAlias(VariantPattern pattern) =>
        _modules.Of(pattern).PatternAliases.GetValueOrDefault(pattern) ?? _parent?.PatternAlias(pattern);

    private IEnumerable<KeyValuePair<VariantPattern, TypeSymbol>> OwnPatternAliases => _modules.InOrder().SelectMany(t => t.PatternAliases);

    public IEnumerable<KeyValuePair<VariantPattern, TypeSymbol>> AllPatternAliases =>
        _parent is null ? OwnPatternAliases : OwnPatternAliases.Concat(_parent.AllPatternAliases);

    /// <summary><c>Point { v }</c>, read as a call with a trailing block, which the checker found to be
    /// the shorthand initializer: checked as that, and lowered as that.</summary>
    public void DesugarShorthand(CallExpr call, StructInitExpr init) => _modules.Of(call).Shorthands[call] = init;

    public StructInitExpr? ShorthandOf(CallExpr call) =>
        _modules.Of(call).Shorthands.GetValueOrDefault(call) ?? _parent?.ShorthandOf(call);

    public Symbol? RefOf(Node node) =>
        _modules.Of(node).Refs.TryGetValue(node, out var s) ? s : _parent?.RefOf(node);

    /// <summary>References bound in this compilation alone (excluding any cached parent).</summary>
    public IEnumerable<KeyValuePair<Node, Symbol>> OwnReferences => _modules.InOrder().SelectMany(t => t.Refs);

    /// <summary>The modules whose declarations the check of <paramref name="module"/> named: the homes of the symbols its references
    /// (in declarations and in bodies alike) are bound to, other than the module itself. That is what the check read,
    /// whatever the module imports — a module that is handed a type of another through a signature and uses a member of it
    /// is in it, a module that only passes the value on is not.</summary>
    public IReadOnlyCollection<ModuleSymbol> ReferencedModules(ModuleSymbol module) =>
        _modules.InOrder().Where(t => ReferenceEquals(t.Module, module)).SelectMany(t => t.Refs.Values)
            .Select(DeclaringModule).OfType<ModuleSymbol>().Where(m => !ReferenceEquals(m, module)).Distinct().ToList();

    /// <summary>The type of every expression the check of <paramref name="module"/> typed.</summary>
    public IEnumerable<LyrType> ExpressionTypesOf(ModuleSymbol module) =>
        _modules.InOrder().Where(t => ReferenceEquals(t.Module, module)).SelectMany(t => t.Types.Values);

    // an import binding is its importer's own symbol: what it stands for is declared where its target is
    internal static ModuleSymbol? DeclaringModule(Symbol symbol) => symbol switch
    {
        ImportBindingSymbol { Target: { } target } => DeclaringModule(target),
        ModuleSymbol m => m,
        _ => symbol.Home,
    };

    /// <summary>The references of the given modules' containers; every container's where <paramref name="scope"/> is <c>null</c>.</summary>
    internal IEnumerable<KeyValuePair<Node, Symbol>> OwnReferencesIn(IReadOnlySet<ModuleSymbol>? scope) =>
        scope is null ? OwnReferences : _modules.InOrder().Where(t => t.Module is { } m && scope.Contains(m)).SelectMany(t => t.Refs);

    /// <summary>
    /// Every node bound to a symbol, uses and declarations alike.
    ///
    /// <para>Declarations are in here because the definite-assignment analysis needs them: a
    /// <c>BindingStmt</c>, a <c>Param</c>, a <c>ForInStmt</c> and the pattern bindings are each
    /// bound to the symbol they THEMSELVES declare. A consumer asking for uses separates the two by
    /// <c>ReferenceEquals(symbol.Declaration, node)</c> — no flag is needed, the symbol already
    /// knows where it was declared.</para>
    /// </summary>
    public IEnumerable<KeyValuePair<Node, Symbol>> AllReferences =>
        _parent is null ? OwnReferences : OwnReferences.Concat(_parent.AllReferences);

    /// <summary>The type of a module <c>let</c> or <c>static let</c>. Separate from
    /// <see cref="TypeOf"/>, because a global is not an expression: its type hangs on the symbol,
    /// not on a use site.</summary>
    public LyrType TypeOfGlobal(GlobalSymbol symbol) =>
        _modules.Of(symbol).Globals.TryGetValue(symbol, out var t) ? t : _parent?.TypeOfGlobal(symbol) ?? LyrType.Error;

    /// <summary>The type the checker found for a binding declaration: a module <c>let</c>, or the <c>static let</c> of a struct, class, enum,
    /// interface or extend block; <c>null</c> where none was bound (a declaration that was not checked). Found by the declaration itself.</summary>
    public LyrType? TypeOfDeclaredBinding(Node declaration)
    {
        foreach (var (symbol, type) in _modules.Of(declaration).Globals)
            if (ReferenceEquals(symbol.Declaration, declaration)) return type;
        return _parent?.TypeOfDeclaredBinding(declaration);
    }

    // Exhaustiveness: matches proven by the TypeChecker. Flow and definite-assignment analysis read
    // this without needing type knowledge of their own.
    public void MarkMatchExhaustive(Node match) => _modules.Of(match).ExhaustiveMatches.Add(match);
    public bool IsMatchExhaustive(Node match) =>
        _modules.Of(match).ExhaustiveMatches.Contains(match) || (_parent?.IsMatchExhaustive(match) ?? false);

    // Captures: which outer locals, parameters and 'this' a lambda captures implicitly. The consumer
    // is closure lifting.
    private static readonly IReadOnlyList<Symbol> NoCaptures = [];

    /// <summary><c>obj.method</c> as a value: the lambda that calls it on what the local holds.</summary>
    public void SetMethodValue(MemberExpr member, LambdaExpr lambda, LocalSymbol receiver) =>
        _modules.Of(member).MethodValues[member] = (lambda, receiver);
    public (LambdaExpr Lambda, LocalSymbol Receiver)? MethodValueOf(MemberExpr member) =>
        _modules.Of(member).MethodValues.TryGetValue(member, out var value) ? value : _parent?.MethodValueOf(member);

    public void SetCaptures(Node lambda, IReadOnlyList<Symbol> symbols, bool capturesThis) =>
        _modules.Of(lambda).Captures[lambda] = (symbols, capturesThis);
    public (IReadOnlyList<Symbol> Symbols, bool CapturesThis) CapturesOf(Node lambda) =>
        _modules.Of(lambda).Captures.TryGetValue(lambda, out var c) ? c : _parent?.CapturesOf(lambda) ?? (NoCaptures, false);

    public void MarkBoxed(Symbol symbol) => _modules.Of(symbol).Boxed.Add(symbol);

    public void DesugarOperator(Node op, CallExpr call) => _modules.Of(op).OperatorCalls[op] = call;

    /// <summary>A <c>for</c> over Lyric 5's protocol: the two calls the loop
    /// makes and the hidden variable the iterator lives in, checked as written calls are.</summary>
    public sealed record ForInProtocol(CallExpr IterCall, CallExpr NextCall, LocalSymbol Cursor)
    {
        /// <summary>The close of a Closeable iterator, a defer of the loop's own.</summary>
        public DeferStmt? Close { get; init; }

        /// <summary>The close stands for an iterator whose type names a type parameter:
        /// whether it is Closeable is the INSTANCE's to say — the lowering keeps
        /// the close where the concrete iterator is one, and drops it otherwise.</summary>
        public bool CloseIfCloseable { get; init; }
    }

    /// <summary>An f-string written into one builder: the builder's local, the call
    /// that makes it, the calls that append the pieces in order, the call that takes the text.</summary>
    public sealed record InterpolationPlan(LocalSymbol Builder, CallExpr Start, CallExpr[] Pieces, CallExpr Finish);

    public void RecordInterpolation(InterpolatedStringExpr text, InterpolationPlan plan) => _modules.Of(text).Interpolations[text] = plan;

    public InterpolationPlan? InterpolationOf(InterpolatedStringExpr text) =>
        _modules.Of(text).Interpolations.TryGetValue(text, out var plan) ? plan : _parent?.InterpolationOf(text);

    public void RecordForIn(ForInStmt loop, CallExpr iter, CallExpr next, LocalSymbol cursor, DeferStmt? close = null,
        bool closeIfCloseable = false) =>
        _modules.Of(loop).ForIns[loop] = new ForInProtocol(iter, next, cursor) { Close = close, CloseIfCloseable = closeIfCloseable };

    public ForInProtocol? ForInOf(ForInStmt loop) => _modules.Of(loop).ForIns.TryGetValue(loop, out var p) ? p : _parent?.ForInOf(loop);

    public void MarkIndexed(ForInStmt loop) => _modules.Of(loop).Indexed.Add(loop);

    public bool IsIndexed(ForInStmt loop) => _modules.Of(loop).Indexed.Contains(loop) || (_parent?.IsIndexed(loop) ?? false);

    public CallExpr? OperatorCallOf(Node op) => _modules.Of(op).OperatorCalls.GetValueOrDefault(op) ?? _parent?.OperatorCallOf(op);

    public void DesugarRangeThroughView(IndexExpr range, IndexExpr throughView) => _modules.Of(range).RangesThroughViews[range] = throughView;

    public IndexExpr? RangeThroughViewOf(IndexExpr range) =>
        _modules.Of(range).RangesThroughViews.GetValueOrDefault(range) ?? _parent?.RangeThroughViewOf(range);

    public void RecordLiteralInto(ArrayLitExpr literal, LyrType element) => _modules.Of(literal).LiteralsInto[literal] = element;

    public LyrType? LiteralElementOf(ArrayLitExpr literal) =>
        _modules.Of(literal).LiteralsInto.GetValueOrDefault(literal) ?? _parent?.LiteralElementOf(literal);

    /// <summary>
    /// The type arguments of a call site, inferred or written.
    ///
    /// <para>The sema derives them anyway to check the call; without storing them here the lowering
    /// would have to run the inference A SECOND TIME to know which instance of <c>id&lt;T&gt;</c> to
    /// call — two truths about the same question, and the second one would have no diagnostics to
    /// speak up with.</para>
    ///
    /// <para>The order is that of the generics declaration, not that of the arguments: it is what
    /// identifies an instance.</para>
    /// </summary>
    public void SetTypeArguments(Node call, LyrType[] arguments) =>
        _modules.Of(call).TypeArguments[call] = arguments;

    public void SetArrangedArguments(Node call, Expr?[] arranged) => _modules.Of(call).Arranged[call] = arranged;

    public Expr?[]? ArrangedArgumentsOf(Node call) =>
        _modules.Of(call).Arranged.TryGetValue(call, out var a) ? a : _parent?.ArrangedArgumentsOf(call);

    /// <summary>The type arguments of a call; empty when the callee is not generic.</summary>
    public LyrType[] TypeArgumentsOf(Node call) =>
        _modules.Of(call).TypeArguments.TryGetValue(call, out var args) ? args : _parent?.TypeArgumentsOf(call) ?? [];

    /// <summary>Does this symbol live in a cell rather than in a frame slot? The lowering asks at
    /// EVERY access site, outside the closure too, because both sides have to see the same
    /// cell.</summary>
    public bool IsBoxed(Symbol symbol) => _modules.Of(symbol).Boxed.Contains(symbol) || (_parent?.IsBoxed(symbol) ?? false);

    public void MarkInlineLambda(LambdaExpr lambda) => _modules.Of(lambda).InlineLambdas.Add(lambda);

    public bool IsInlineLambda(LambdaExpr lambda) => _modules.Of(lambda).InlineLambdas.Contains(lambda) || (_parent?.IsInlineLambda(lambda) ?? false);

    // ------------------------------------------------------------------ std.meta

    /// <summary>A field as <c>std.meta.fields</c> answers it: name, type, position in the
    /// declaration, word, whether it is a <c>var</c>.</summary>
    public sealed record MetaField(string Name, LyrType Type, int Index, Visibility Visibility, bool IsVar, FieldSymbol? Symbol)
    {
        /// <summary>The field's declaration where it has no symbol — a variant's payload field.</summary>
        public FieldDecl? Declaration { get; init; }

        /// <summary>The attributes the field carries: what <c>attribute&lt;A&gt;(f)</c> reads.</summary>
        public AttributeNode[] Attributes => (Declaration ?? Symbol?.Declaration as FieldDecl)?.Attributes ?? [];

        /// <summary>Whether the field's declaration writes an initializer: the type's own
        /// default counts for nothing; a payload's field as a struct's.</summary>
        public bool HasDefault => (Declaration ?? Symbol?.Declaration as FieldDecl)?.Default is not null;
    }

    /// <summary>A variant as <c>std.meta.variants</c> answers it, its payload's fields.</summary>
    public sealed record MetaVariant(string Name, int Index, MetaField[] Payload)
    {
        /// <summary>The attributes the variant carries: what <c>variantAttribute&lt;A&gt;(v)</c> reads.</summary>
        public AttributeNode[] Attributes { get; init; } = [];

        /// <summary>The integer C holds for it in an enum with <c>@Layout</c>; its index in any other.</summary>
        public long Value { get; init; }
    }

    /// <summary>One round of a <c>comptime for</c> over the fields of a known type: its own body,
    /// parsed again, its variable — whose value is the field's info —, the field.</summary>
    public sealed record MetaRound(Block Body, LocalSymbol Variable, MetaField Field);

    /// <summary>The fields of a type that a module may name, as the checker reads them;
    /// asked by the lowering, too, for an instance it settles.</summary>
    public Func<LyrType, ModuleSymbol?, MetaField[]>? MetaFields { get; internal set; }

    /// <summary>A function of a type's own body as <c>std.meta.members</c> answers it.</summary>
    public sealed record MetaMember(string Name, Visibility Visibility, bool IsStatic, bool IsMut)
    {
        /// <summary>The member's declaration — a function, a <c>static let</c>, an associated type —,
        /// whose attributes <c>memberAttribute&lt;A&gt;(m)</c> reads.</summary>
        public Decl? Declaration { get; init; }

        /// <summary>What it is, by std.core's <c>MemberKind</c>.</summary>
        public string Kind { get; init; } = "Function";

        /// <summary>A function's parameters, in declaration order; none for another member.</summary>
        public MetaParam[] Parameters { get; init; } = [];

        public AttributeNode[] Attributes => Declaration switch
        {
            FunctionDecl f => f.Attributes,
            StaticBindingDecl s => s.Attributes,
            AssociatedTypeDecl a => a.Attributes,
            _ => [],
        };
    }

    /// <summary>A parameter as <c>m.parameters</c> answers it: its declaration carries its default
    /// and its attributes.</summary>
    public sealed record MetaParam(string Name, LyrType Type, int Index, Param? Declaration)
    {
        public bool HasDefault => Declaration?.Default is not null;

        public AttributeNode[] Attributes => Declaration?.Attributes ?? [];
    }

    /// <summary>The functions of a type's own body that a module may name.</summary>
    public Func<LyrType, ModuleSymbol?, MetaMember[]>? MetaMembers { get; internal set; }

    /// <summary>The variants of an enum (its instance's payload types).</summary>
    public Func<LyrType, MetaVariant[]>? MetaVariants { get; internal set; }

    /// <summary>The interfaces a type conforms to, its parents' with them.</summary>
    public Func<LyrType, TypeSymbol[]>? MetaConformances { get; internal set; }

    private readonly Dictionary<(FunctionDecl Default, TypeSymbol Conformer), (FunctionDecl Expansion, LyrType Self, Askers By)> _expansions = new();

    /// <summary>The module a question to <c>std.meta</c> is asked from: whose fields it may see.</summary>
    public ModuleSymbol? MetaFromOf(CallExpr call) =>
        _modules.Of(call).MetaFrom.GetValueOrDefault(call) ?? _parent?.MetaFromOf(call);
    internal void SetMetaFrom(CallExpr call, ModuleSymbol module) => _modules.Of(call).MetaFrom[call] = module;

    /// <summary>A question about <c>Self</c> in a default of an interface marked
    /// <c>@SeesConformer</c> (11 §4 rule 10; W10), checked once for every conformer: the lowering
    /// asks it with the module of the conformer it answers for, not the interface's.</summary>
    public bool MetaFromConformer(CallExpr call) =>
        _modules.Of(call).MetaFromConformer.Contains(call) || (_parent?.MetaFromConformer(call) ?? false);
    internal void MarkMetaFromConformer(CallExpr call) => _modules.Of(call).MetaFromConformer.Add(call);

    /// <summary>A <c>comptime</c> expression that is a question to <c>std.meta</c>: answered per
    /// instance by the lowering, never a site of its own.</summary>
    public bool IsMetaSite(ComptimeExpr site) =>
        _modules.Of(site).MetaSites.Contains(site) || (_parent?.IsMetaSite(site) ?? false);
    internal void MarkMetaSite(ComptimeExpr site) => _modules.Of(site).MetaSites.Add(site);

    /// <summary>The site of a block's constant whose value names a type parameter: evaluated once
    /// for each instance of the function around it.</summary>
    public bool IsPerInstanceSite(ComptimeExpr site) =>
        _modules.Of(site).PerInstanceSites.Contains(site) || (_parent?.IsPerInstanceSite(site) ?? false);
    internal void MarkPerInstanceSite(ComptimeExpr site) => _modules.Of(site).PerInstanceSites.Add(site);

    /// <summary>Whether any site is one per instance: the evaluating lowering then needs the
    /// program's own roots, which is where the instances come from.</summary>
    public bool HasPerInstanceSites
    {
        get
        {
            foreach (var site in ComptimeSites)
                if (IsPerInstanceSite(site)) return true;
            return false;
        }
    }

    /// <summary>A <c>comptime for</c> over the fields of a known type, one body per field.</summary>
    public MetaRound[]? MetaRoundsOf(ForInStmt loop) =>
        _modules.Of(loop).MetaRounds.GetValueOrDefault(loop) ?? _parent?.MetaRoundsOf(loop);
    internal void SetMetaRounds(ForInStmt loop, MetaRound[] rounds)
    {
        var table = _modules.Of(loop).MetaRounds;
        // the rounds this one replaces are trees nothing asks for any more
        // each body is compared, not the array: a new array may carry a body of the old one on, and what the binding holds of a live tree stays
        if (CollectRetired && table.TryGetValue(loop, out var before) && !ReferenceEquals(before, rounds))
        {
            var kept = new HashSet<Node>(rounds.Select(r => r.Body), ReferenceEqualityComparer.Instance);
            foreach (var round in before) if (!kept.Contains(round.Body)) _retiredExpansions.Add(round.Body);
        }
        table[loop] = rounds;
    }

    /// <summary><c>e.[f]</c> as the member access it is in its round.</summary>
    public MemberExpr? FieldMemberOf(FieldByInfoExpr access) =>
        _modules.Of(access).FieldMembers.GetValueOrDefault(access) ?? _parent?.FieldMemberOf(access);
    internal void SetFieldMember(FieldByInfoExpr access, MemberExpr member) => _modules.Of(access).FieldMembers[access] = member;

    /// <summary>The field a round's variable holds the info of: a constant where it is read.</summary>
    public MetaField? KnownFieldOf(LocalSymbol variable) =>
        _modules.Of(variable).KnownFields.GetValueOrDefault(variable) ?? _parent?.KnownFieldOf(variable);
    internal void SetKnownField(LocalSymbol variable, MetaField field) => _modules.Of(variable).KnownFields[variable] = field;

    /// <summary>A default whose body walks the fields of <c>Self</c>, set in place for one
    /// conformer: parsed again, checked with <c>Self</c> that conformer.</summary>
    public FunctionDecl? ExpansionOf(FunctionDecl @default, TypeSymbol conformer) =>
        _expansions.TryGetValue((@default, conformer), out var found) ? found.Expansion : _parent?.ExpansionOf(@default, conformer);
    /// <summary>The <c>Self</c> an expansion was checked with: a generic conformer's instance over
    /// its conformance block's parameters, which the lowering binds to the instance's arguments.</summary>
    public LyrType? ExpansionSelfOf(FunctionDecl @default, TypeSymbol conformer) =>
        _expansions.TryGetValue((@default, conformer), out var found) ? found.Self : _parent?.ExpansionSelfOf(@default, conformer);
    private readonly List<Node> _retiredExpansions = [];

    /// <summary>Whether what an edit replaces is noted for letting go: set by the check that goes on with a result, which empties the list at its end;
    /// a whole run has nobody to empty it.</summary>
    internal bool CollectRetired { get; set; }

    /// <summary>An expansion that goes, and the trees of the rounds of its comptime loops, which are trees of their own parsed again from it.</summary>
    private void Retire(FunctionDecl expansion)
    {
        // an expansion is parsed again from the text of its default for each conformer, so its tree shares no node with the one that replaces it
        if (!CollectRetired) return;
        _retiredExpansions.Add(expansion);
        var pending = new Stack<Node>();
        pending.Push(expansion);
        while (pending.Count > 0)
        {
            var n = pending.Pop();
            foreach (var c in NodeText.Children(n)) pending.Push(c);
            if (n is ForInStmt loop && MetaRoundsOf(loop) is { } rounds)
                foreach (var round in rounds) { _retiredExpansions.Add(round.Body); pending.Push(round.Body); }
        }
    }

    /// <summary>The expansions that were taken out or written again since the last call: the nodes of their trees were bound by the check, and
    /// nothing asks for them any more, so what they were bound to has to go with them or each edit would leave a copy behind.</summary>
    internal List<Node> TakeRetiredExpansions()
    {
        var taken = _retiredExpansions.ToList();
        _retiredExpansions.Clear();
        return taken;
    }

    /// <summary>Takes back what the check wrote about <paramref name="nodes"/>, the trees of expansions that are gone.</summary>
    internal void ForgetNodes(HashSet<Node> nodes) => _modules.Forget(nodes);

    internal void SetExpansion(FunctionDecl @default, TypeSymbol conformer, FunctionDecl expansion, LyrType self)
    {
        // rewritten: the first writer stays the first asker
        if (_expansions.TryGetValue((@default, conformer), out var before))
        {
            before.By.Add(Writing);
            if (!ReferenceEquals(before.Expansion, expansion)) Retire(before.Expansion);
        }
        _expansions[(@default, conformer)] = (expansion, self, before.By ?? new Askers(Writing?.FullName ?? ResultOrigins.None));
    }

    /// <summary>The variant a round's variable holds the info of (a loop over <c>variants</c>).</summary>
    public MetaVariant? KnownVariantOf(LocalSymbol variable) =>
        _modules.Of(variable).KnownVariants.GetValueOrDefault(variable) ?? _parent?.KnownVariantOf(variable);
    internal void SetKnownVariant(LocalSymbol variable, MetaVariant variant) => _modules.Of(variable).KnownVariants[variable] = variant;

    /// <summary>The variant whose payload a round's variable walks (a loop over <c>v.payload</c>);
    /// the field itself is <see cref="KnownFieldOf"/>.</summary>
    public MetaVariant? KnownPayloadOf(LocalSymbol variable) =>
        _modules.Of(variable).KnownPayloads.GetValueOrDefault(variable) ?? _parent?.KnownPayloadOf(variable);
    internal void SetKnownPayload(LocalSymbol variable, MetaVariant variant) => _modules.Of(variable).KnownPayloads[variable] = variant;

    /// <summary>The member a round's variable holds the info of (a loop over <c>members</c>).</summary>
    public MetaMember? KnownMemberOf(LocalSymbol variable) =>
        _modules.Of(variable).KnownMembers.GetValueOrDefault(variable) ?? _parent?.KnownMemberOf(variable);
    internal void SetKnownMember(LocalSymbol variable, MetaMember member) => _modules.Of(variable).KnownMembers[variable] = member;

    /// <summary>The parameter a round's variable holds the info of (a loop over <c>m.parameters</c>; X4).</summary>
    public MetaParam? KnownParamOf(LocalSymbol variable) =>
        _modules.Of(variable).KnownParams.GetValueOrDefault(variable) ?? _parent?.KnownParamOf(variable);
    internal void SetKnownParam(LocalSymbol variable, MetaParam parameter) => _modules.Of(variable).KnownParams[variable] = parameter;

    /// <summary><c>typeAttribute&lt;T, A&gt;()</c> whose <c>T</c> is written as an alias: the alias, whose
    /// own attributes are the answer — the type argument itself resolves through it.</summary>
    public TypeAliasDecl? AliasAskedOf(CallExpr call) =>
        _modules.Of(call).AliasAsked.GetValueOrDefault(call) ?? _parent?.AliasAskedOf(call);
    internal void SetAliasAsked(CallExpr call, TypeAliasDecl alias) => _modules.Of(call).AliasAsked[call] = alias;

    /// <summary><c>e is v</c> in a round: the variant tested, by its position.</summary>
    public MetaVariant? VariantTestOf(TypeTestExpr test) =>
        _modules.Of(test).VariantTests.GetValueOrDefault(test) ?? _parent?.VariantTestOf(test);
    internal void SetVariantTest(TypeTestExpr test, MetaVariant variant) => _modules.Of(test).VariantTests[test] = variant;

    /// <summary><c>e.[v, p]</c> in a round: the variant and its payload field.</summary>
    public (MetaVariant Variant, MetaField Field)? PayloadAccessOf(PayloadByInfoExpr access) =>
        _modules.Of(access).PayloadAccesses.TryGetValue(access, out var found) ? found : _parent?.PayloadAccessOf(access);
    internal void SetPayloadAccess(PayloadByInfoExpr access, (MetaVariant Variant, MetaField Field) found) => _modules.Of(access).PayloadAccesses[access] = found;

    /// <summary>The function a round's loop was parsed again from: its 'mut' is the round's.</summary>
    public FunctionDecl? ReparsedOwnerOf(Node root) =>
        _modules.Of(root).ReparsedOwners.GetValueOrDefault(root) ?? _parent?.ReparsedOwnerOf(root);
    internal void SetReparsedOwner(Node root, FunctionDecl? owner) { if (owner is not null) _modules.Of(root).ReparsedOwners[root] = owner; }

    /// <summary>A <c>comptime if</c> statement whose condition a round decided: the
    /// branch the checker checked, the one the lowering takes.</summary>
    public bool? DecidedIf(IfStmt stmt) =>
        _modules.Of(stmt).DecidedIfs.TryGetValue(stmt, out var chosen) ? chosen : _parent?.DecidedIf(stmt);
    internal void SetDecidedIf(IfStmt stmt, bool chosen) => _modules.Of(stmt).DecidedIfs[stmt] = chosen;

    /// <summary>What the lowering takes for an expression instead of itself: the chosen arm of a
    /// <c>comptime if</c> a round decided, an initializer over infos as the named one it stands
    /// for, <c>E.[v](…)</c> as the call of the variant.</summary>
    public Expr? RewriteOf(Expr expr) =>
        _modules.Of(expr).Rewrites.GetValueOrDefault(expr) ?? _parent?.RewriteOf(expr);
    internal void SetRewrite(Expr from, Expr to) => _modules.Of(from).Rewrites[from] = to;

    /// <summary><c>E.[v] { … }</c>: the variant, the enum, and the payload's values in the
    /// payload's order.</summary>
    public (EnumVariantSymbol Variant, LyrType Enum, Expr?[] Values)? VariantInitOf(VariantInitExpr init) =>
        _modules.Of(init).VariantInits.TryGetValue(init, out var found) ? found : _parent?.VariantInitOf(init);
    internal void SetVariantInit(VariantInitExpr init, (EnumVariantSymbol Variant, LyrType Enum, Expr?[] Values) found) => _modules.Of(init).VariantInits[init] = found;

    /// <summary>What was parsed again — a round's body, a default set in place —: nodes of their
    /// own over text the walkers read once, at the declaration. What they say of it, the written
    /// nodes said.</summary>
    public OriginList<Node> ReparsedRoots { get; }

    /// <summary>Reparsed roots from this compilation and any cached parent.</summary>
    public IEnumerable<Node> AllReparsedRoots =>
        _parent is null ? ReparsedRoots : ReparsedRoots.Concat(_parent.AllReparsedRoots);
}

/// <summary>
/// The <c>comptime</c> sites in the order the checker met them, each known BY ITS NODE.
/// An AST node is a record, equal to any node of the same text at the same place — and a body
/// parsed again for a round or a conformer is exactly that: its sites are sites of their own, with
/// values of their own. A list's <c>IndexOf</c> found the first of them for every one.
/// </summary>
public sealed class SiteList : IReadOnlyList<ComptimeExpr>
{
    private readonly List<ComptimeExpr> _sites = [];
    private readonly Dictionary<ComptimeExpr, int> _index = new(ReferenceEqualityComparer.Instance);
    private readonly List<Askers> _askers = [];
    private readonly TypeResult _owner;

    internal SiteList(TypeResult owner) => _owner = owner;

    internal IEnumerable<string> FirstAskers => _askers.Select(a => a.First);

    public int Count => _sites.Count;

    public ComptimeExpr this[int index] => _sites[index];

    // where the sites of a module that was taken out stood: they come back there when it is checked again
    private Dictionary<(string, int), int>? _seats;

    public void Add(ComptimeExpr site)
    {
        if (_index.ContainsKey(site)) return;
        var asker = _owner.Writing?.FullName ?? ResultOrigins.None;
        var at = _sites.Count;
        if (_seats is not null && _seats.TryGetValue((asker, _owner.Phase), out var seat))
        {
            at = seat;
            foreach (var other in _seats.Keys.ToArray()) if (_seats[other] >= at) _seats[other]++;
            foreach (var key in _index.Keys.ToArray()) if (_index[key] >= at) _index[key]++;
        }
        _index[site] = at;
        _sites.Insert(at, site);
        _askers.Insert(at, new Askers(asker, _owner.Phase));
    }

    /// <summary>The module is checked again: its sites have come back.</summary>
    internal void Settle() => _seats = null;

    /// <summary>Takes out what <paramref name="declaredThere"/> names and what only <paramref name="module"/> asked
    /// for; the rest keeps its order, and is numbered again.</summary>
    internal void RemoveFrom(string module, Func<ComptimeExpr, bool> declaredThere)
    {
        var sites = _sites.ToArray();
        var askers = _askers.ToArray();
        _sites.Clear();
        _askers.Clear();
        _index.Clear();
        var seats = new Dictionary<(string, int), int>();
        var kept = new int[sites.Length + 1];
        var span = new Dictionary<(string, int), (int First, int Last, int Count)>();
        for (var i = 0; i < sites.Length; i++)
        {
            kept[i] = _sites.Count;
            var (first, phase) = (askers[i].First, askers[i].Phase);
            if (askers[i].Remove(module) | declaredThere(sites[i]))
            {
                seats.TryAdd((first, phase), _sites.Count);
                span[(first, phase)] = span.TryGetValue((first, phase), out var s) ? (s.First, i, s.Count + 1) : (i, i, 1);
                continue;
            }
            _index[sites[i]] = _sites.Count;
            _sites.Add(sites[i]);
            _askers.Add(askers[i]);
        }
        kept[sites.Length] = _sites.Count;
        foreach (var s in span.Values) if (s.Last - s.First + 1 != s.Count) _owner.SeatBreaks++;
        // seats of an earlier removal that was not made good yet move to where their place is now
        if (_seats is not null)
            foreach (var (key, at) in _seats) seats.TryAdd(key, kept[Math.Min(at, sites.Length)]);
        if (seats.Count > 0) _seats = seats;
    }

    /// <summary>The parent's sites in its order, with the askers it recorded.</summary>
    internal void AddFrom(SiteList parent)
    {
        for (var i = 0; i < parent.Count; i++)
            if (_index.TryAdd(parent[i], _sites.Count))
            {
                _sites.Add(parent[i]);
                _askers.Add(new Askers(parent._askers[i]));
            }
    }

    public bool Contains(ComptimeExpr site) => _index.ContainsKey(site);

    public int IndexOf(ComptimeExpr site) => _index.TryGetValue(site, out var index) ? index : -1;

    public IEnumerator<ComptimeExpr> GetEnumerator() => _sites.GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>What of a call's place a parameter takes where the call leaves it out.</summary>
public enum CallerPlace
{
    /// <summary><c>@callerLine</c>: the line the call begins on.</summary>
    Line,

    /// <summary><c>@callerFile</c>: the file the call stands in.</summary>
    File,
}

/// <summary>A function C calls (<c>@Export</c>): its declaration, the symbol C calls it by, and
/// that symbol's declaration in C — <c>int64_t geo_add(int64_t a, int64_t b)</c>, or with
/// <c>LyrStatus</c> where it throws.</summary>
internal readonly record struct InheritedDefault(TypeSymbol Iface, FunctionDecl Member, TypeSymbol Conformer, LyrType Self, Span At);

internal readonly record struct ExportClaim(string Symbol, Span At);

public sealed record CExport(FunctionDecl Function, string Symbol, string Declaration);
