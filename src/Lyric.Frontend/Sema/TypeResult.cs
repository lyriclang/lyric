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
            ["_assocAnswers"] = _assocAnswers.Values.Sum(by => by.Values.Sum(list => list.Count)),
            ["_blockAnswers"] = _blockAnswers.Count,
            ["_conformanceImpls"] = _conformanceImpls.Values.Sum(list => list.Count),
            ["_blockConformances"] = _blockConformances.Count,
            ["_witnessArguments"] = _witnessArguments.Count,
            ["_expansions"] = _expansions.Count,
        };
        foreach (var (table, size) in Origins.Declared) sizes[table] = size;
        return sizes.ToDictionary(e => e.Key, e => (e.Value, Origins.Of(e.Key)), StringComparer.Ordinal);
    }

    public TypeResult(TypeResult? parent = null)
    {
        _parent = parent;
        ComptimeSites = new SiteList(this);
        Exports = new OriginList<CExport>(this, "Exports");
        CHeaderTypes = new OriginList<string>(this, "CHeaderTypes");
        ReparsedRoots = new OriginList<Node>(this, "ReparsedRoots");
        if (parent is not null)
        {
            ComptimeSites.AddFrom(parent.ComptimeSites, parent.Origins);
            Exports.AddFrom(parent.Exports, parent.Origins);
            CHeaderTypes.AddFrom(parent.CHeaderTypes, parent.Origins);
            foreach (var q in parent.Quotes)
            {
                Quotes.Add(q);
                _quoteModule[q] = parent.QuoteModule(q);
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

    /// <summary>In a query that marked a position: what that position expects and how a symbol's
    /// type measures against it. <c>null</c> where the position expects nothing a ranking can use.</summary>
    public MarkerExpectation? Expectation { get; internal set; }

    /// <summary>The expression types, references and type arguments, a container a module.</summary>
    private readonly ModuleIndex _modules = new();

    /// <summary>Says whose modules the containers are: before the first write.</summary>
    internal void UseModules(Compilation compilation) => _modules.Use(compilation);

    /// <summary>Says that a body parsed again is <paramref name="owner"/>'s, whatever file its text stands in. Before
    /// anything is written about it.</summary>
    internal void RegisterReparsed(Node root, ModuleSymbol owner) => _modules.Reparsed(root, owner);

    /// <summary>The module a registered node was parsed again for; <c>null</c> for a node its file places.</summary>
    internal ModuleSymbol? ReparsedModuleOf(Node node) => _modules.ReparsedModuleOf(node);

    /// <summary>How many nodes are placed by the module that asked and not by their file; the map is gone with the result.</summary>
    public int ReparsedNodes => _modules.ReparsedNodes;

    /// <summary>Per container, the nodes its tables hold, in the order of the walk (the module's name, empty for none).</summary>
    public IEnumerable<(string Module, IReadOnlyList<Node> Types, IReadOnlyList<Node> Refs, IReadOnlyList<Node> TypeArguments)> Containers() =>
        _modules.InOrder().Select(t => (t.Module?.FullName ?? "", (IReadOnlyList<Node>)[.. t.Types.Keys],
            (IReadOnlyList<Node>)[.. t.Refs.Keys], (IReadOnlyList<Node>)[.. t.TypeArguments.Keys]));

    /// <summary>The type of each module <c>let</c> and <c>static let</c>. The TypeChecker fills it,
    /// the lowering reads it: a global has no expression its type could hang on.</summary>
    private readonly Dictionary<GlobalSymbol, LyrType> _globals =
        new(ReferenceEqualityComparer.Instance);

    public void BindGlobal(GlobalSymbol symbol, LyrType type) => _globals[symbol] = type;
    private readonly HashSet<Node> _exhaustiveMatches = new(ReferenceEqualityComparer.Instance);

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

    /// <summary>The quotes of the program, in the order the checker met them, each
    /// with the module it stands in: the lowering numbers them for the interpreter, which builds
    /// the tree, and a free name of the content is that module's.</summary>
    public List<QuoteExpr> Quotes { get; } = [];
    private readonly Dictionary<QuoteExpr, string> _quoteModule = new(ReferenceEqualityComparer.Instance);
    public void NoteQuote(QuoteExpr quote, string module)
    {
        if (_quoteModule.TryAdd(quote, module)) Quotes.Add(quote);
    }
    public string QuoteModule(QuoteExpr quote) => _quoteModule[quote];

    private readonly Dictionary<AttributeNode, ComptimeExpr> _attributeValues = new(ReferenceEqualityComparer.Instance);

    /// <summary>A Lyric 5 attribute's value: the struct it writes, as the
    /// <c>comptime</c> site the checker made of it — one of <see cref="ComptimeSites"/>, whose
    /// evaluated constant holds every field, written or defaulted.</summary>
    public ComptimeExpr? AttributeValueOf(AttributeNode attribute) =>
        _attributeValues.GetValueOrDefault(attribute) ?? _parent?.AttributeValueOf(attribute);

    internal void SetAttributeValue(AttributeNode attribute, ComptimeExpr value) => _attributeValues[attribute] = value;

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

    public void BindRef(Node node, Symbol symbol) => _modules.Of(node).Refs[node] = symbol;

    private readonly Dictionary<ImportDecl, List<ImportBindingSymbol>> _localImportBindings = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ImportDecl, List<ModuleSymbol>> _localImportModules = new(ReferenceEqualityComparer.Instance);

    public void RecordLocalImportBinding(ImportDecl import, ImportBindingSymbol binding)
    {
        if (!_localImportBindings.TryGetValue(import, out var list))
            _localImportBindings[import] = list = [];
        list.Add(binding);
    }

    public IReadOnlyList<ImportBindingSymbol> LocalImportBindings(ImportDecl import) =>
        _localImportBindings.TryGetValue(import, out var list) ? list : (_parent?.LocalImportBindings(import) ?? []);

    public IEnumerable<ImportBindingSymbol> AllLocalImportBindings =>
        _parent is null
            ? _localImportBindings.Values.SelectMany(x => x)
            : _localImportBindings.Values.SelectMany(x => x).Concat(_parent.AllLocalImportBindings);

    public void RecordLocalImportModules(ImportDecl import, IEnumerable<ModuleSymbol> modules)
    {
        if (!_localImportModules.TryGetValue(import, out var list))
            _localImportModules[import] = list = [];
        foreach (var m in modules)
            if (!list.Any(existing => ReferenceEquals(existing, m)))
                list.Add(m);
    }

    public IReadOnlyList<ModuleSymbol> LocalImportModules(ImportDecl import) =>
        _localImportModules.TryGetValue(import, out var list) ? list : (_parent?.LocalImportModules(import) ?? []);

    /// <summary>The parameters <c>@callerExpr</c> sits on, each with the
    /// parameter whose argument's text it gives, and where that text comes from.</summary>
    private readonly Dictionary<Param, string> _callerExpr = new(ReferenceEqualityComparer.Instance);

    public void BindCallerExpr(Param parameter, string target) => _callerExpr[parameter] = target;

    private readonly HashSet<Expr> _cstrArguments = new(ReferenceEqualityComparer.Instance);

    /// <summary>A <c>string</c> argument of a C function's <c>CStr</c> parameter: it crosses as
    /// its bytes, without a copy.</summary>
    public bool IsCStrArgument(Expr argument) => _cstrArguments.Contains(argument) || (_parent?.IsCStrArgument(argument) ?? false);
    internal void MarkCStrArgument(Expr argument) => _cstrArguments.Add(argument);

    private readonly Dictionary<Expr, (ulong? IntBits, double? FloatValue)> _adaptedConstants = new(ReferenceEqualityComparer.Instance);

    internal void SetAdaptedIntConstant(Expr expr, ulong bits) => _adaptedConstants[expr] = (bits, null);
    internal void SetAdaptedFloatConstant(Expr expr, double value) => _adaptedConstants[expr] = (null, value);

    public bool TryGetAdaptedConstant(Expr expr, out ulong? intBits, out double? floatValue)
    {
        if (_adaptedConstants.TryGetValue(expr, out var entry))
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

    private readonly HashSet<Expr> _cCallbacks = new(ReferenceEqualityComparer.Instance);

    /// <summary>A function — named, or a lambda that captures nothing — where a C function's
    /// pointer is expected: C calls it through a trampoline.</summary>
    public bool IsCCallback(Expr source) => _cCallbacks.Contains(source) || (_parent?.IsCCallback(source) ?? false);
    internal void MarkCCallback(Expr source) => _cCallbacks.Add(source);

    private readonly Dictionary<CallExpr, int> _callbackUserdata = new(ReferenceEqualityComparer.Instance);

    /// <summary><c>Callback&lt;C&gt;.new(closure)</c>: which of <c>C</c>'s parameters is the
    /// userdata — its first or its last —, or <c>null</c> for any other call.</summary>
    public int? CallbackUserdataOf(CallExpr call) =>
        _callbackUserdata.TryGetValue(call, out var at) ? at : _parent?.CallbackUserdataOf(call);
    internal void SetCallbackUserdata(CallExpr call, int at) => _callbackUserdata[call] = at;

    /// <summary><c>std.ffi</c>'s <c>lib.symbol&lt;F&gt;(name)</c> with <c>F</c> a C function's type:
    /// the lowering reads the symbol's address, which a value of <c>F</c> is.</summary>
    private readonly HashSet<CallExpr> _librarySymbols = new(ReferenceEqualityComparer.Instance);

    public bool IsLibrarySymbol(CallExpr call) => _librarySymbols.Contains(call) || (_parent?.IsLibrarySymbol(call) ?? false);
    internal void SetLibrarySymbol(CallExpr call) => _librarySymbols.Add(call);

    /// <summary>The parameter whose argument's text <paramref name="parameter"/> takes, or
    /// <c>null</c> where no <c>@callerExpr</c> sits on it.</summary>
    public string? CallerExprOf(Param parameter) =>
        _callerExpr.GetValueOrDefault(parameter) ?? _parent?.CallerExprOf(parameter);

    /// <summary>The parameters <c>@callerLine</c> or <c>@callerFile</c> sits on, each with
    /// what of the call's place it takes.</summary>
    private readonly Dictionary<Param, CallerPlace> _callerPlace = new(ReferenceEqualityComparer.Instance);

    public void BindCallerPlace(Param parameter, CallerPlace place) => _callerPlace[parameter] = place;

    /// <summary>What of the call's place <paramref name="parameter"/> takes, or <c>null</c> where
    /// neither <c>@callerLine</c> nor <c>@callerFile</c> sits on it.</summary>
    public CallerPlace? CallerPlaceOf(Param parameter) =>
        _callerPlace.TryGetValue(parameter, out var place) ? place : _parent?.CallerPlaceOf(parameter);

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

    /// <summary>The parameters of a block only its conformance names (05 §13 rule 9), as a call of
    /// its member bound them — <c>U</c> of <c>m.into()</c> by the type the position expects. The
    /// lowering adds them to what the receiver binds.</summary>
    private readonly Dictionary<Node, IReadOnlyDictionary<GenericParamSymbol, LyrType>> _openBlockArguments = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ImplicitMemberExpr, GenericInstance> _implicitInstances = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ImplicitMemberExpr, LyrType> _implicitExpected = new(ReferenceEqualityComparer.Instance);

    public void SetImplicitInstance(ImplicitMemberExpr member, GenericInstance instance) => _implicitInstances[member] = instance;

    /// <summary>The instance whose static an implicit member names: <c>.of(f)</c> at an expected <c>Result&lt;int, E&gt;</c>.</summary>
    public GenericInstance? ImplicitInstanceOf(ImplicitMemberExpr member) =>
        _implicitInstances.GetValueOrDefault(member) ?? _parent?.ImplicitInstanceOf(member);

    public void SetImplicitExpected(ImplicitMemberExpr member, LyrType expected) => _implicitExpected[member] = expected;

    /// <summary>The expected contextual type recorded at <paramref name="member"/> when the checker inspected an implicit member expression.</summary>
    public LyrType? ImplicitExpectedOf(ImplicitMemberExpr member) =>
        _implicitExpected.GetValueOrDefault(member) ?? _parent?.ImplicitExpectedOf(member);

    public void SetOpenBlockArguments(Node call, IReadOnlyDictionary<GenericParamSymbol, LyrType> bound) => _openBlockArguments[call] = bound;

    public IReadOnlyDictionary<GenericParamSymbol, LyrType>? OpenBlockArgumentsOf(Node call) =>
        _openBlockArguments.GetValueOrDefault(call) ?? _parent?.OpenBlockArgumentsOf(call);

    /// <summary>The instance of a generic interface a member reached through a type parameter's
    /// constraint belongs to — <c>Into&lt;Centimeters&gt;</c> of <c>t.into()</c> under
    /// <c>T :: [Into&lt;Centimeters&gt;]</c> —, in the generic body's terms: the lowering asks the
    /// block that gives it at the instance for exactly that one (05 §13 rule 9).</summary>
    private readonly Dictionary<MemberExpr, LyrType> _constraintInstances = new(ReferenceEqualityComparer.Instance);

    public void RecordConstraintInstance(MemberExpr member, LyrType instance) => _constraintInstances[member] = instance;

    /// <summary>The qualified calls <c>I.m(this)</c> written in the type's own implementation of
    /// <c>m</c>: they reach the interface's default, not the implementation they stand in.</summary>
    private readonly HashSet<MemberExpr> _defaultCalls = new(ReferenceEqualityComparer.Instance);
    public void MarkDefaultCall(MemberExpr member) => _defaultCalls.Add(member);
    public bool IsDefaultCall(MemberExpr member) => _defaultCalls.Contains(member) || (_parent?.IsDefaultCall(member) ?? false);

    public LyrType? ConstraintInstanceOf(MemberExpr member) =>
        _constraintInstances.GetValueOrDefault(member) ?? _parent?.ConstraintInstanceOf(member);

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
    private readonly Dictionary<AssociatedTypeSymbol, Dictionary<TypeSymbol, List<(LyrType Instance, LyrType Answer, ExtensionBlock? Block)>>> _assocAnswers =
        new(ReferenceEqualityComparer.Instance);
    private readonly List<(AssociatedTypeSymbol Member, ExtensionBlock Block, LyrType Answer)> _blockAnswers = [];
    private readonly HashSet<FunctionDecl> _metaDefaults = new(ReferenceEqualityComparer.Instance);

    internal Func<AssociatedTypeSymbol, LyrType, LyrType?>? ResolveBlockAnswer { get; set; }

    /// <summary>Records what <paramref name="conformer"/> answers for <paramref name="member"/> at
    /// <paramref name="instance"/>. <paramref name="block"/> is the block that gave the conformance,
    /// where one did: the symbol of the conformer is the same in every check that holds it, and the
    /// block is what says whose answer this is (see <see cref="BlockInWorld"/>).</summary>
    public void BindAssociated(AssociatedTypeSymbol member, TypeSymbol conformer, LyrType instance, LyrType answer,
        ExtensionBlock? block = null)
    {
        if (!_assocAnswers.TryGetValue(member, out var byConformer))
            _assocAnswers[member] = byConformer = new Dictionary<TypeSymbol, List<(LyrType, LyrType, ExtensionBlock?)>>(ReferenceEqualityComparer.Instance);
        if (!byConformer.TryGetValue(conformer, out var list))
            byConformer[conformer] = list = new List<(LyrType, LyrType, ExtensionBlock?)>();
        list.Add((instance, answer, block));
        Origins.Note("_assocAnswers", Writing);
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
                foreach (var (at, answer, _) in seen)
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
        _blockAnswers.Add((member, block, answer));
        Origins.NoteBlock("_blockAnswers", Writing, block);
    }

    /// <summary>Whether a block that an earlier check recorded — in a parent — is in the world of this
    /// one. A package's last check recorded the blocks of every module of the package; a query that
    /// starts from it has attached only the modules its buffer imports, and an answer or a
    /// conformance of another module's block would be one the buffer cannot see. Unset: all are.</summary>
    internal Func<ExtensionBlock, bool>? BlockInWorld { get; set; }

    private bool InWorld(ExtensionBlock block) => BlockInWorld?.Invoke(block) ?? true;

    public IEnumerable<(AssociatedTypeSymbol Member, ExtensionBlock Block, LyrType Answer)> AllBlockAnswers =>
        _parent is null ? _blockAnswers : _blockAnswers.Concat(_parent.AllBlockAnswers.Where(a => InWorld(a.Block)));

    public IEnumerable<(AssociatedTypeSymbol Member, ExtensionBlock Block, LyrType Answer)> OwnBlockAnswers =>
        _blockAnswers;

    public void MarkMetaDefault(FunctionDecl fn) => _metaDefaults.Add(fn);
    public bool IsMetaDefault(FunctionDecl fn) => _metaDefaults.Contains(fn) || (_parent?.IsMetaDefault(fn) ?? false);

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
    private readonly Dictionary<(TypeSymbol, TypeSymbol, string), List<(LyrType Instance, LyrType? Self, FunctionSymbol Impl)>>
        _conformanceImpls = new();

    // The conformances a GENERIC block gave, as the sema proved them at a use: the
    // instance, the interface, the block. A row in the lowering's tables is built for exactly
    // these, since a block's constraints may hold for one instance and not for another.
    private readonly List<(LyrType Instance, TypeSymbol Iface, ExtensionBlock Block)> _blockConformances = new();

    public void RecordBlockConformance(LyrType instance, TypeSymbol iface, ExtensionBlock block)
    {
        if (BlockConformanceRecorded(instance, iface, block)) return;
        _blockConformances.Add((instance, iface, block));
        Origins.NoteBlock("_blockConformances", Writing, block);
    }

    public bool BlockConformanceRecorded(LyrType instance, TypeSymbol iface, ExtensionBlock block) =>
        _blockConformances.Any(e => ReferenceEquals(e.Block, block) && ReferenceEquals(e.Iface, iface) && LyrType.Equal(e.Instance, instance))
        || (_parent?.BlockConformanceRecorded(instance, iface, block) ?? false);

    private IEnumerable<(LyrType Instance, TypeSymbol Iface, ExtensionBlock Block)> AllBlockConformances =>
        _parent is null ? _blockConformances : _blockConformances.Concat(_parent.AllBlockConformances.Where(e => InWorld(e.Block)));

    /// <summary>The conformances a block on a shape or a blanket block gave a shape (05 §13 rules 6,
    /// 8), as the sema proved them: a value of the interface is made from the shape in a box.</summary>
    public IEnumerable<(LyrType Shape, TypeSymbol Iface, ExtensionBlock Block)> ShapeConformances =>
        AllBlockConformances.Where(e => (e.Block.IsConstructorTarget || e.Block.IsBlanketTarget)
            && e.Instance is ArrayOf or SliceOf or InlineArrayOf or Optional or TupleOf or FnType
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
    private readonly List<(FunctionSymbol Witness, LyrType Instance, LyrType[] Arguments)> _witnessArguments = new();

    public void RecordWitnessArguments(FunctionSymbol witness, LyrType instance, LyrType[] arguments)
    {
        if (!_witnessArguments.Any(w => ReferenceEquals(w.Witness, witness) && LyrType.Equal(w.Instance, instance)))
        {
            _witnessArguments.Add((witness, instance, arguments));
            Origins.Note("_witnessArguments", Writing);
        }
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
            _conformanceImpls[key] = entries = new List<(LyrType, LyrType?, FunctionSymbol)>();
        if (!entries.Any(e => LyrType.Equal(e.Instance, instance)
                && (self is null ? e.Self is null : e.Self is not null && LyrType.Equal(e.Self, self))))
        {
            entries.Add((instance, self, impl));
            Origins.Note("_conformanceImpls", Writing);
        }
    }

    /// <summary><c>:: [Walker by legs]</c>: the field a type delegates an interface's
    /// members to — the interface and every parent of it. The lowering builds the forwarders
    /// from it; the checker answers member lookups with it.</summary>
    private readonly Dictionary<(TypeSymbol, TypeSymbol), (string Field, FieldSymbol Symbol)> _delegations = new();

    public void RecordDelegation(TypeSymbol implementer, TypeSymbol iface, string field, FieldSymbol symbol) =>
        _delegations[(implementer, iface)] = (field, symbol);

    public string? DelegationOf(TypeSymbol implementer, TypeSymbol iface) =>
        _delegations.TryGetValue((implementer, iface), out var d) ? d.Field : _parent?.DelegationOf(implementer, iface);

    public IEnumerable<(TypeSymbol Interface, string Field)> DelegationsOf(TypeSymbol implementer)
    {
        var own = _delegations.Where(e => ReferenceEquals(e.Key.Item1, implementer)).Select(e => (e.Key.Item2, e.Value.Field));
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

        if (pool.Count == 1 && (instance is null || self is null || pool[0].Self is null || pool[0].SelfSubst is not null || LyrType.Equal(pool[0].Self!, self)))
            return pool[0].Impl;
        if (instance is null)
            return pool.Count > 0 && pool.All(e => ReferenceEquals(e.Impl, pool[0].Impl)) ? pool[0].Impl : null;

        foreach (var entry in pool)
        {
            var inst = entry.SelfSubst is not null ? TypeChecker.Substitute(entry.Instance, entry.SelfSubst, this) : entry.Instance;
            if (LyrType.Equal(inst, instance))
                return entry.Impl;
        }
        return _parent?.ConformanceImpl(implementer, iface, member, instance, self);
    }

    /// <summary>The pulls — a <c>resume</c> or a <c>next()</c> — whose coroutine may throw.
    ///
    /// <para>Recorded by the checker because it is the pass that knows the receiver's TYPE, and
    /// read by the exception analysis, which is the pass that knows what handles it. The throw
    /// site of a coroutine is the pull, never the call: a call builds a suspended frame and runs
    /// nothing.</para></summary>
    private readonly Dictionary<Node, LyrType[]> _throwingPulls = new(ReferenceEqualityComparer.Instance);

    public void MarkThrowingPull(Node pull, LyrType[] thrown) => _throwingPulls[pull] = thrown;

    /// <summary>The yields of coroutine bodies: where <c>close()</c> finds the coroutine
    /// suspended, such a yield throws <c>Cancelled</c>. Recorded by the checker, which knows whose
    /// body a yield stands in — a lambda's yield in a body is the other, dynamic kind.</summary>
    private readonly HashSet<YieldStmt> _bodyYields = new(ReferenceEqualityComparer.Instance);

    public void MarkBodyYield(YieldStmt yield) => _bodyYields.Add(yield);

    public bool IsBodyYield(YieldStmt yield) => _bodyYields.Contains(yield) || (_parent?.IsBodyYield(yield) ?? false);

    /// <summary>The generator lambdas: a lambda with a yield of its own, of type
    /// <c>fn(…) -> Coroutine&lt;Y, R&gt;</c>, lowered as a coroutine's factory and body.</summary>
    private readonly HashSet<LambdaExpr> _generatorLambdas = new(ReferenceEqualityComparer.Instance);

    public void MarkGeneratorLambda(LambdaExpr lambda) => _generatorLambdas.Add(lambda);

    /// <summary>The arguments a call spreads over its variadic parameter, <c>f(xs...)</c>
    /// (08 §1.1 rule 1): checked to be the rest, alone, and of the parameter's array type — the
    /// lowering hands such an argument on as the array it is.</summary>
    private readonly HashSet<Expr> _spreads = new(ReferenceEqualityComparer.Instance);

    public void MarkSpread(Expr argument) => _spreads.Add(argument);

    public bool IsSpread(Expr argument) => _spreads.Contains(argument) || (_parent?.IsSpread(argument) ?? false);

    public bool IsGeneratorLambda(LambdaExpr lambda) => _generatorLambdas.Contains(lambda) || (_parent?.IsGeneratorLambda(lambda) ?? false);

    public LyrType[]? ThrownByPull(Node pull) =>
        _throwingPulls.TryGetValue(pull, out var t) ? t : _parent?.ThrownByPull(pull);

    /// <summary>The members a clause's binding answers of its record, <c>e.suppressed()</c> and
    /// <c>e.backtrace()</c>: the member, and the binding whose record the
    /// lowering keeps for the clause and reads.</summary>
    private readonly Dictionary<MemberExpr, LocalSymbol> _recordQueries = new(ReferenceEqualityComparer.Instance);

    public void MarkRecordQuery(MemberExpr member, LocalSymbol binding) => _recordQueries[member] = binding;

    public LocalSymbol? RecordQueryOf(MemberExpr member) =>
        _recordQueries.GetValueOrDefault(member) ?? _parent?.RecordQueryOf(member);

    // --- errors ---------------------------------------------------------

    private readonly Dictionary<Node, LyrType[]> _declaredThrows = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<CallExpr, LyrType[]> _callThrows = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<CatchClause, LyrType> _catchTypes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<CatchClause, LyrType[]> _catchSets = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TypePattern, LyrType> _typesTested = new(ReferenceEqualityComparer.Instance);

    /// <summary>The thrown set a function declares, resolved — the bare <c>throws</c> as
    /// <c>Error</c>; empty when it throws nothing. What its BODY may throw: for a coroutine
    /// function that is what its pulls throw, not its call.</summary>
    public void RecordDeclaredThrows(FunctionDecl fn, LyrType[] set) => _declaredThrows[fn] = set;

    public LyrType[] DeclaredThrows(FunctionDecl fn) =>
        _declaredThrows.GetValueOrDefault(fn) ?? _parent?.DeclaredThrows(fn) ?? [];

    /// <summary>The program's <c>main</c> throws <paramref name="thrown"/> although it does not
    /// say so (<c>Cancelled</c>, which it covers itself): from here on its set holds
    /// it, and its call may throw — what the lowering asks for the error slot.</summary>
    public void RecordEntryThrows(FunctionDecl main, LyrType thrown)
    {
        var declared = DeclaredThrows(main);
        if (!declared.Any(t => LyrType.Equal(t, thrown))) _declaredThrows[main] = [.. declared, thrown];
        _throwsAtCall.Add(main);
    }

    private readonly HashSet<FunctionDecl> _throwsAtCall = new(ReferenceEqualityComparer.Instance);

    public void RecordThrowsAtCall(FunctionDecl fn) => _throwsAtCall.Add(fn);

    /// <summary>Whether a CALL of the function may throw: its set is non-empty and it is no
    /// coroutine function, whose clause belongs to its pulls. What a back end gives the caller's
    /// error slot.</summary>
    public bool ThrowsAtCall(FunctionDecl fn) => _throwsAtCall.Contains(fn) || (_parent?.ThrowsAtCall(fn) ?? false);

    /// <summary>What a call may throw, in its instance's terms — the checker's settled callee,
    /// overloads and generic substitution done. Recorded for throwing calls only.</summary>
    public void RecordCallThrows(CallExpr call, LyrType[] set) => _callThrows[call] = set;

    public LyrType[] CallThrows(CallExpr call) =>
        _callThrows.GetValueOrDefault(call) ?? _parent?.CallThrows(call) ?? [];

    /// <summary>The type a typed <c>catch</c> clause names, resolved.</summary>
    public void RecordCatchType(CatchClause clause, LyrType type) => _catchTypes[clause] = type;

    public LyrType? CatchType(CatchClause clause) =>
        _catchTypes.GetValueOrDefault(clause) ?? _parent?.CatchType(clause);

    /// <summary>
    /// The set a catch binding carries: the types of a set clause, or
    /// what reaches a clause without a type. A rethrow of the binding throws exactly it, a match
    /// over the binding is exhaustive without a default; stored, the binding is an <c>Error</c>.
    /// </summary>
    public void RecordCatchSet(CatchClause clause, LyrType[] set) => _catchSets[clause] = set;

    public LyrType[]? CatchSet(CatchClause clause) =>
        _catchSets.GetValueOrDefault(clause) ?? _parent?.CatchSet(clause);

    /// <summary>The type a type pattern tests, resolved — named or not.</summary>
    public void RecordTypeTested(TypePattern pattern, LyrType type) => _typesTested[pattern] = type;

    public LyrType? TypeTested(TypePattern pattern) =>
        _typesTested.GetValueOrDefault(pattern) ?? _parent?.TypeTested(pattern);

    private readonly Dictionary<TypeSetPattern, LyrType[]> _typeSets = new(ReferenceEqualityComparer.Instance);

    /// <summary>The types a type-set pattern tests, resolved — the set its binding carries.</summary>
    public void RecordTypeSet(TypeSetPattern pattern, LyrType[] set) => _typeSets[pattern] = set;

    public LyrType[]? TypeSet(TypeSetPattern pattern) =>
        _typeSets.GetValueOrDefault(pattern) ?? _parent?.TypeSet(pattern);

    private readonly Dictionary<VariantPattern, TypeSymbol> _patternAliases = new(ReferenceEqualityComparer.Instance);

    /// <summary>The type alias a pattern's path is written through — <c>C</c> of <c>C.Red</c> and of
    /// <c>C { x }</c> — which the pattern's own symbol (the variant, the struct) does not say.</summary>
    public void RecordPatternAlias(VariantPattern pattern, TypeSymbol alias) => _patternAliases[pattern] = alias;

    public TypeSymbol? PatternAlias(VariantPattern pattern) =>
        _patternAliases.GetValueOrDefault(pattern) ?? _parent?.PatternAlias(pattern);

    public IEnumerable<KeyValuePair<VariantPattern, TypeSymbol>> AllPatternAliases =>
        _parent is null ? _patternAliases : _patternAliases.Concat(_parent.AllPatternAliases);

    private readonly Dictionary<CallExpr, StructInitExpr> _shorthands = new(ReferenceEqualityComparer.Instance);

    /// <summary><c>Point { v }</c>, read as a call with a trailing block, which the checker found to be
    /// the shorthand initializer: checked as that, and lowered as that.</summary>
    public void DesugarShorthand(CallExpr call, StructInitExpr init) => _shorthands[call] = init;

    public StructInitExpr? ShorthandOf(CallExpr call) =>
        _shorthands.GetValueOrDefault(call) ?? _parent?.ShorthandOf(call);

    public Symbol? RefOf(Node node) =>
        _modules.Of(node).Refs.TryGetValue(node, out var s) ? s : _parent?.RefOf(node);

    /// <summary>References bound in this compilation alone (excluding any cached parent).</summary>
    public IEnumerable<KeyValuePair<Node, Symbol>> OwnReferences => _modules.InOrder().SelectMany(t => t.Refs);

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
        _globals.TryGetValue(symbol, out var t) ? t : _parent?.TypeOfGlobal(symbol) ?? LyrType.Error;

    // Exhaustiveness: matches proven by the TypeChecker. Flow and definite-assignment analysis read
    // this without needing type knowledge of their own.
    public void MarkMatchExhaustive(Node match) => _exhaustiveMatches.Add(match);
    public bool IsMatchExhaustive(Node match) =>
        _exhaustiveMatches.Contains(match) || (_parent?.IsMatchExhaustive(match) ?? false);

    // Captures: which outer locals, parameters and 'this' a lambda captures implicitly. The consumer
    // is closure lifting.
    private static readonly IReadOnlyList<Symbol> NoCaptures = [];
    private readonly Dictionary<Node, (IReadOnlyList<Symbol> Symbols, bool This)> _captures = new(ReferenceEqualityComparer.Instance);

    private readonly Dictionary<MemberExpr, (LambdaExpr Lambda, LocalSymbol Receiver)> _methodValues = new(ReferenceEqualityComparer.Instance);

    /// <summary><c>obj.method</c> as a value: the lambda that calls it on what the local holds.</summary>
    public void SetMethodValue(MemberExpr member, LambdaExpr lambda, LocalSymbol receiver) =>
        _methodValues[member] = (lambda, receiver);
    public (LambdaExpr Lambda, LocalSymbol Receiver)? MethodValueOf(MemberExpr member) =>
        _methodValues.TryGetValue(member, out var value) ? value : _parent?.MethodValueOf(member);

    public void SetCaptures(Node lambda, IReadOnlyList<Symbol> symbols, bool capturesThis) =>
        _captures[lambda] = (symbols, capturesThis);
    public (IReadOnlyList<Symbol> Symbols, bool CapturesThis) CapturesOf(Node lambda) =>
        _captures.TryGetValue(lambda, out var c) ? c : _parent?.CapturesOf(lambda) ?? (NoCaptures, false);

    /// <summary>
    /// Locals a closure SHARES with its enclosing function: they live in a heap cell rather than in a
    /// frame slot.
    ///
    /// <para>A captured <c>var</c> has to be shared: when the closure writes, the function sees it,
    /// and the other way round. A frame slot cannot do that once the frame ends and the closure
    /// lives on.</para>
    ///
    /// <para>Only <c>var</c>. A <c>let</c> and a parameter never change — assigning to a parameter is
    /// <c>LYR-SEM0019</c> — so for them "copy the value" and "share the variable" are
    /// indistinguishable, and the copy is cheaper.</para>
    /// </summary>
    private readonly HashSet<Symbol> _boxed = new(ReferenceEqualityComparer.Instance);

    public void MarkBoxed(Symbol symbol) => _boxed.Add(symbol);

    /// <summary>
    /// The method call an operator expression stands for.
    ///
    /// <para><c>==</c> on an <c>Equatable</c> type IS <c>a.equals(b)</c>: the checker builds that
    /// call from synthetic nodes, checks it through the ordinary member path, and stores it here.
    /// The lowering emits the stored call instead of a <c>BinOp</c> — deriving the method a second
    /// time there would be a second answer to which function an operator means.</para>
    ///
    /// <para>Only the call is stored; what to make of its result follows from the operator on the
    /// node itself. <c>!=</c> negates <c>equals</c>, and the four orderings compare what
    /// <c>compare</c> answered against zero — a stored flag beside the node's own operator would be
    /// a second copy of it.</para>
    ///
    /// <para>The synthetic nodes hang in no tree, so syntax walks never meet them; they reuse the
    /// REAL operand nodes as receiver and argument, which is what makes the stored call lower the
    /// operands exactly once.</para>
    /// </summary>
    private readonly Dictionary<Node, CallExpr> _operatorCalls =
        new(ReferenceEqualityComparer.Instance);

    public void DesugarOperator(Node op, CallExpr call) => _operatorCalls[op] = call;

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

    private readonly Dictionary<ForInStmt, ForInProtocol> _forIns = new(ReferenceEqualityComparer.Instance);

    /// <summary>An f-string written into one builder: the builder's local, the call
    /// that makes it, the calls that append the pieces in order, the call that takes the text.</summary>
    public sealed record InterpolationPlan(LocalSymbol Builder, CallExpr Start, CallExpr[] Pieces, CallExpr Finish);

    private readonly Dictionary<InterpolatedStringExpr, InterpolationPlan> _interpolations = new(ReferenceEqualityComparer.Instance);

    public void RecordInterpolation(InterpolatedStringExpr text, InterpolationPlan plan) => _interpolations[text] = plan;

    public InterpolationPlan? InterpolationOf(InterpolatedStringExpr text) =>
        _interpolations.TryGetValue(text, out var plan) ? plan : _parent?.InterpolationOf(text);

    public void RecordForIn(ForInStmt loop, CallExpr iter, CallExpr next, LocalSymbol cursor, DeferStmt? close = null,
        bool closeIfCloseable = false) =>
        _forIns[loop] = new ForInProtocol(iter, next, cursor) { Close = close, CloseIfCloseable = closeIfCloseable };

    public ForInProtocol? ForInOf(ForInStmt loop) => _forIns.TryGetValue(loop, out var p) ? p : _parent?.ForInOf(loop);

    /// <summary>A <c>for</c> over an array, a view or an inline array in Lyric 5: the index loop.</summary>
    private readonly HashSet<ForInStmt> _indexed = new(ReferenceEqualityComparer.Instance);

    public void MarkIndexed(ForInStmt loop) => _indexed.Add(loop);

    public bool IsIndexed(ForInStmt loop) => _indexed.Contains(loop) || (_parent?.IsIndexed(loop) ?? false);

    public CallExpr? OperatorCallOf(Node op) => _operatorCalls.GetValueOrDefault(op) ?? _parent?.OperatorCallOf(op);

    /// <summary>A range on a type that gives a view of itself (std.core's <c>AsSlice&lt;T&gt;</c>):
    /// <c>list[a..b]</c> checked as <c>list.asSlice()[a..b]</c>, the index the lowering
    /// takes in its place.</summary>
    private readonly Dictionary<IndexExpr, IndexExpr> _rangesThroughViews = new(ReferenceEqualityComparer.Instance);

    public void DesugarRangeThroughView(IndexExpr range, IndexExpr throughView) => _rangesThroughViews[range] = throughView;

    public IndexExpr? RangeThroughViewOf(IndexExpr range) =>
        _rangesThroughViews.GetValueOrDefault(range) ?? _parent?.RangeThroughViewOf(range);

    /// <summary>An array literal that stands for a <c>FromArrayLiteral&lt;T&gt;</c>,
    /// with the element type its elements were checked against: the lowering builds the array of
    /// them and calls the expected type's <c>fromLiteral</c>.</summary>
    private readonly Dictionary<ArrayLitExpr, LyrType> _literalsInto = new(ReferenceEqualityComparer.Instance);

    public void RecordLiteralInto(ArrayLitExpr literal, LyrType element) => _literalsInto[literal] = element;

    public LyrType? LiteralElementOf(ArrayLitExpr literal) =>
        _literalsInto.GetValueOrDefault(literal) ?? _parent?.LiteralElementOf(literal);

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

    /// <summary>The arguments of a call that names some of them, in PARAMETER order: the
    /// entry of a parameter the call leaves to its default is <c>null</c>; what overflows into a
    /// <c>params</c> tail follows the fixed parameters. Absent for a call that names nothing,
    /// whose arguments stand in parameter order already.</summary>
    private readonly Dictionary<Node, Expr?[]> _arranged = new(ReferenceEqualityComparer.Instance);

    public void SetArrangedArguments(Node call, Expr?[] arranged) => _arranged[call] = arranged;

    public Expr?[]? ArrangedArgumentsOf(Node call) =>
        _arranged.TryGetValue(call, out var a) ? a : _parent?.ArrangedArgumentsOf(call);

    /// <summary>The type arguments of a call; empty when the callee is not generic.</summary>
    public LyrType[] TypeArgumentsOf(Node call) =>
        _modules.Of(call).TypeArguments.TryGetValue(call, out var args) ? args : _parent?.TypeArgumentsOf(call) ?? [];

    /// <summary>Does this symbol live in a cell rather than in a frame slot? The lowering asks at
    /// EVERY access site, outside the closure too, because both sides have to see the same
    /// cell.</summary>
    public bool IsBoxed(Symbol symbol) => _boxed.Contains(symbol) || (_parent?.IsBoxed(symbol) ?? false);

    /// <summary>The lambda literals an <c>inline fn</c>'s call sets in place:
    /// no closure, their <c>return</c> the enclosing function's, their loops its loops.</summary>
    private readonly HashSet<LambdaExpr> _inlineLambdas = new(ReferenceEqualityComparer.Instance);

    public void MarkInlineLambda(LambdaExpr lambda) => _inlineLambdas.Add(lambda);

    public bool IsInlineLambda(LambdaExpr lambda) => _inlineLambdas.Contains(lambda) || (_parent?.IsInlineLambda(lambda) ?? false);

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

    private readonly Dictionary<CallExpr, ModuleSymbol> _metaFrom = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ComptimeExpr> _metaSites = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ForInStmt, MetaRound[]> _metaRounds = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<FieldByInfoExpr, MemberExpr> _fieldMembers = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LocalSymbol, MetaField> _knownFields = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(FunctionDecl Default, TypeSymbol Conformer), (FunctionDecl Expansion, LyrType Self)> _expansions = new();

    /// <summary>The module a question to <c>std.meta</c> is asked from: whose fields it may see.</summary>
    public ModuleSymbol? MetaFromOf(CallExpr call) =>
        _metaFrom.GetValueOrDefault(call) ?? _parent?.MetaFromOf(call);
    internal void SetMetaFrom(CallExpr call, ModuleSymbol module) => _metaFrom[call] = module;

    private readonly HashSet<CallExpr> _metaFromConformer = new(ReferenceEqualityComparer.Instance);

    /// <summary>A question about <c>Self</c> in a default of an interface marked
    /// <c>@SeesConformer</c> (11 §4 rule 10; W10), checked once for every conformer: the lowering
    /// asks it with the module of the conformer it answers for, not the interface's.</summary>
    public bool MetaFromConformer(CallExpr call) =>
        _metaFromConformer.Contains(call) || (_parent?.MetaFromConformer(call) ?? false);
    internal void MarkMetaFromConformer(CallExpr call) => _metaFromConformer.Add(call);

    /// <summary>A <c>comptime</c> expression that is a question to <c>std.meta</c>: answered per
    /// instance by the lowering, never a site of its own.</summary>
    public bool IsMetaSite(ComptimeExpr site) =>
        _metaSites.Contains(site) || (_parent?.IsMetaSite(site) ?? false);
    internal void MarkMetaSite(ComptimeExpr site) => _metaSites.Add(site);

    /// <summary>A <c>comptime for</c> over the fields of a known type, one body per field.</summary>
    public MetaRound[]? MetaRoundsOf(ForInStmt loop) =>
        _metaRounds.GetValueOrDefault(loop) ?? _parent?.MetaRoundsOf(loop);
    internal void SetMetaRounds(ForInStmt loop, MetaRound[] rounds) => _metaRounds[loop] = rounds;

    /// <summary><c>e.[f]</c> as the member access it is in its round.</summary>
    public MemberExpr? FieldMemberOf(FieldByInfoExpr access) =>
        _fieldMembers.GetValueOrDefault(access) ?? _parent?.FieldMemberOf(access);
    internal void SetFieldMember(FieldByInfoExpr access, MemberExpr member) => _fieldMembers[access] = member;

    /// <summary>The field a round's variable holds the info of: a constant where it is read.</summary>
    public MetaField? KnownFieldOf(LocalSymbol variable) =>
        _knownFields.GetValueOrDefault(variable) ?? _parent?.KnownFieldOf(variable);
    internal void SetKnownField(LocalSymbol variable, MetaField field) => _knownFields[variable] = field;

    /// <summary>A default whose body walks the fields of <c>Self</c>, set in place for one
    /// conformer: parsed again, checked with <c>Self</c> that conformer.</summary>
    public FunctionDecl? ExpansionOf(FunctionDecl @default, TypeSymbol conformer) =>
        _expansions.TryGetValue((@default, conformer), out var found) ? found.Expansion : _parent?.ExpansionOf(@default, conformer);
    /// <summary>The <c>Self</c> an expansion was checked with: a generic conformer's instance over
    /// its conformance block's parameters, which the lowering binds to the instance's arguments.</summary>
    public LyrType? ExpansionSelfOf(FunctionDecl @default, TypeSymbol conformer) =>
        _expansions.TryGetValue((@default, conformer), out var found) ? found.Self : _parent?.ExpansionSelfOf(@default, conformer);
    internal void SetExpansion(FunctionDecl @default, TypeSymbol conformer, FunctionDecl expansion, LyrType self)
    {
        if (_expansions.TryAdd((@default, conformer), (expansion, self))) Origins.Note("_expansions", Writing);
        else _expansions[(@default, conformer)] = (expansion, self);   // rewritten: the first writer stays the origin
    }

    // ------------------------------------------------------------------ variants and initializers over infos
    private readonly Dictionary<LocalSymbol, MetaVariant> _knownVariants = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LocalSymbol, MetaVariant> _knownPayloads = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LocalSymbol, MetaMember> _knownMembers = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LocalSymbol, MetaParam> _knownParams = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<CallExpr, TypeAliasDecl> _aliasAsked = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TypeTestExpr, MetaVariant> _variantTests = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<PayloadByInfoExpr, (MetaVariant Variant, MetaField Field)> _payloadAccesses = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Expr, Expr> _rewrites = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<VariantInitExpr, (EnumVariantSymbol Variant, LyrType Enum, Expr?[] Values)> _variantInits = new(ReferenceEqualityComparer.Instance);

    /// <summary>The variant a round's variable holds the info of (a loop over <c>variants</c>).</summary>
    public MetaVariant? KnownVariantOf(LocalSymbol variable) =>
        _knownVariants.GetValueOrDefault(variable) ?? _parent?.KnownVariantOf(variable);
    internal void SetKnownVariant(LocalSymbol variable, MetaVariant variant) => _knownVariants[variable] = variant;

    /// <summary>The variant whose payload a round's variable walks (a loop over <c>v.payload</c>);
    /// the field itself is <see cref="KnownFieldOf"/>.</summary>
    public MetaVariant? KnownPayloadOf(LocalSymbol variable) =>
        _knownPayloads.GetValueOrDefault(variable) ?? _parent?.KnownPayloadOf(variable);
    internal void SetKnownPayload(LocalSymbol variable, MetaVariant variant) => _knownPayloads[variable] = variant;

    /// <summary>The member a round's variable holds the info of (a loop over <c>members</c>).</summary>
    public MetaMember? KnownMemberOf(LocalSymbol variable) =>
        _knownMembers.GetValueOrDefault(variable) ?? _parent?.KnownMemberOf(variable);
    internal void SetKnownMember(LocalSymbol variable, MetaMember member) => _knownMembers[variable] = member;

    /// <summary>The parameter a round's variable holds the info of (a loop over <c>m.parameters</c>; X4).</summary>
    public MetaParam? KnownParamOf(LocalSymbol variable) =>
        _knownParams.GetValueOrDefault(variable) ?? _parent?.KnownParamOf(variable);
    internal void SetKnownParam(LocalSymbol variable, MetaParam parameter) => _knownParams[variable] = parameter;

    /// <summary><c>typeAttribute&lt;T, A&gt;()</c> whose <c>T</c> is written as an alias: the alias, whose
    /// own attributes are the answer — the type argument itself resolves through it.</summary>
    public TypeAliasDecl? AliasAskedOf(CallExpr call) =>
        _aliasAsked.GetValueOrDefault(call) ?? _parent?.AliasAskedOf(call);
    internal void SetAliasAsked(CallExpr call, TypeAliasDecl alias) => _aliasAsked[call] = alias;

    /// <summary><c>e is v</c> in a round: the variant tested, by its position.</summary>
    public MetaVariant? VariantTestOf(TypeTestExpr test) =>
        _variantTests.GetValueOrDefault(test) ?? _parent?.VariantTestOf(test);
    internal void SetVariantTest(TypeTestExpr test, MetaVariant variant) => _variantTests[test] = variant;

    /// <summary><c>e.[v, p]</c> in a round: the variant and its payload field.</summary>
    public (MetaVariant Variant, MetaField Field)? PayloadAccessOf(PayloadByInfoExpr access) =>
        _payloadAccesses.TryGetValue(access, out var found) ? found : _parent?.PayloadAccessOf(access);
    internal void SetPayloadAccess(PayloadByInfoExpr access, (MetaVariant Variant, MetaField Field) found) => _payloadAccesses[access] = found;

    private readonly Dictionary<IfStmt, bool> _decidedIfs = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Node, FunctionDecl> _reparsedOwners = new(ReferenceEqualityComparer.Instance);

    /// <summary>The function a round's loop was parsed again from: its 'mut' is the round's.</summary>
    public FunctionDecl? ReparsedOwnerOf(Node root) =>
        _reparsedOwners.GetValueOrDefault(root) ?? _parent?.ReparsedOwnerOf(root);
    internal void SetReparsedOwner(Node root, FunctionDecl? owner) { if (owner is not null) _reparsedOwners[root] = owner; }

    /// <summary>A <c>comptime if</c> statement whose condition a round decided: the
    /// branch the checker checked, the one the lowering takes.</summary>
    public bool? DecidedIf(IfStmt stmt) =>
        _decidedIfs.TryGetValue(stmt, out var chosen) ? chosen : _parent?.DecidedIf(stmt);
    internal void SetDecidedIf(IfStmt stmt, bool chosen) => _decidedIfs[stmt] = chosen;

    /// <summary>What the lowering takes for an expression instead of itself: the chosen arm of a
    /// <c>comptime if</c> a round decided, an initializer over infos as the named one it stands
    /// for, <c>E.[v](…)</c> as the call of the variant.</summary>
    public Expr? RewriteOf(Expr expr) =>
        _rewrites.GetValueOrDefault(expr) ?? _parent?.RewriteOf(expr);
    internal void SetRewrite(Expr from, Expr to) => _rewrites[from] = to;

    /// <summary><c>E.[v] { … }</c>: the variant, the enum, and the payload's values in the
    /// payload's order.</summary>
    public (EnumVariantSymbol Variant, LyrType Enum, Expr?[] Values)? VariantInitOf(VariantInitExpr init) =>
        _variantInits.TryGetValue(init, out var found) ? found : _parent?.VariantInitOf(init);
    internal void SetVariantInit(VariantInitExpr init, (EnumVariantSymbol Variant, LyrType Enum, Expr?[] Values) found) => _variantInits[init] = found;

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
    private readonly TypeResult _owner;

    internal SiteList(TypeResult owner) => _owner = owner;

    public int Count => _sites.Count;

    public ComptimeExpr this[int index] => _sites[index];

    public void Add(ComptimeExpr site)
    {
        if (_index.TryAdd(site, _sites.Count))
        {
            _sites.Add(site);
            _owner.Origins.Note("ComptimeSites", _owner.Writing);
        }
    }

    /// <summary>The parent's sites in its order, with the origins it recorded.</summary>
    internal void AddFrom(SiteList parent, ResultOrigins parentOrigins)
    {
        var origins = parentOrigins.Of("ComptimeSites");
        for (var i = 0; i < parent.Count; i++)
            if (_index.TryAdd(parent[i], _sites.Count))
            {
                _sites.Add(parent[i]);
                _owner.Origins.Note("ComptimeSites", i < origins.Count ? origins[i] : ResultOrigins.None);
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
public sealed record CExport(FunctionDecl Function, string Symbol, string Declaration);
