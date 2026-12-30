using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;
using static Lyric.Sema.TypeResult;

namespace Lyric.Sema;

/// <summary>The tables of the checked code of one module: what is written about its nodes while it is checked. Removing
/// a module from a result is removing its container; nothing of another module is in it.</summary>
internal sealed class ModuleTables(ModuleSymbol? module)
{
    /// <summary><c>null</c> for the container of the nodes no module of the compilation holds.</summary>
    public ModuleSymbol? Module { get; } = module;

    public readonly Dictionary<Expr, LyrType> Types = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<Node, Symbol> Refs = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<Node, LyrType[]> TypeArguments = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<Node, LyrType[]> DeclaredThrows = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<CallExpr, LyrType[]> CallThrows = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<CatchClause, LyrType> CatchTypes = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<CatchClause, LyrType[]> CatchSets = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<TypePattern, LyrType> TypesTested = new(ReferenceEqualityComparer.Instance);
    public readonly HashSet<FunctionDecl> ThrowsAtCall = new(ReferenceEqualityComparer.Instance);
    /// <summary>The pulls — a <c>resume</c> or a <c>next()</c> — whose coroutine may throw.
    ///
    /// <para>Recorded by the checker because it is the pass that knows the receiver's TYPE, and
    /// read by the exception analysis, which is the pass that knows what handles it. The throw
    /// site of a coroutine is the pull, never the call: a call builds a suspended frame and runs
    /// nothing.</para></summary>
    public readonly Dictionary<Node, LyrType[]> ThrowingPulls = new(ReferenceEqualityComparer.Instance);
    public readonly HashSet<Node> ExhaustiveMatches = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<TypeSetPattern, LyrType[]> TypeSets = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<VariantPattern, TypeSymbol> PatternAliases = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<CallExpr, StructInitExpr> Shorthands = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<ForInStmt, ForInProtocol> ForIns = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<InterpolatedStringExpr, InterpolationPlan> Interpolations = new(ReferenceEqualityComparer.Instance);
    /// <summary>A <c>for</c> over an array, a view or an inline array in Lyric 5: the index loop.</summary>
    public readonly HashSet<ForInStmt> Indexed = new(ReferenceEqualityComparer.Instance);
    /// <summary>A range on a type that gives a view of itself (std.core's <c>AsSlice&lt;T&gt;</c>):
    /// <c>list[a..b]</c> checked as <c>list.asSlice()[a..b]</c>, the index the lowering
    /// takes in its place.</summary>
    public readonly Dictionary<IndexExpr, IndexExpr> RangesThroughViews = new(ReferenceEqualityComparer.Instance);
    /// <summary>An array literal that stands for a <c>FromArrayLiteral&lt;T&gt;</c>,
    /// with the element type its elements were checked against: the lowering builds the array of
    /// them and calls the expected type's <c>fromLiteral</c>.</summary>
    public readonly Dictionary<ArrayLitExpr, LyrType> LiteralsInto = new(ReferenceEqualityComparer.Instance);
    /// <summary>The arguments of a call that names some of them, in PARAMETER order: the
    /// entry of a parameter the call leaves to its default is <c>null</c>; what overflows into a
    /// <c>params</c> tail follows the fixed parameters. Absent for a call that names nothing,
    /// whose arguments stand in parameter order already.</summary>
    public readonly Dictionary<Node, Expr?[]> Arranged = new(ReferenceEqualityComparer.Instance);
    /// <summary>The lambda literals an <c>inline fn</c>'s call sets in place:
    /// no closure, their <c>return</c> the enclosing function's, their loops its loops.</summary>
    public readonly HashSet<LambdaExpr> InlineLambdas = new(ReferenceEqualityComparer.Instance);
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
    public readonly Dictionary<Node, CallExpr> OperatorCalls =
        new(ReferenceEqualityComparer.Instance);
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
    public readonly HashSet<Symbol> Boxed = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<Node, (IReadOnlyList<Symbol> Symbols, bool This)> Captures = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<MemberExpr, (LambdaExpr Lambda, LocalSymbol Receiver)> MethodValues = new(ReferenceEqualityComparer.Instance);
    /// <summary>The arguments a call spreads over its variadic parameter, <c>f(xs...)</c>
    /// (08 §1.1 rule 1): checked to be the rest, alone, and of the parameter's array type — the
    /// lowering hands such an argument on as the array it is.</summary>
    public readonly HashSet<Expr> Spreads = new(ReferenceEqualityComparer.Instance);
    /// <summary>The yields of coroutine bodies: where <c>close()</c> finds the coroutine
    /// suspended, such a yield throws <c>Cancelled</c>. Recorded by the checker, which knows whose
    /// body a yield stands in — a lambda's yield in a body is the other, dynamic kind.</summary>
    public readonly HashSet<YieldStmt> BodyYields = new(ReferenceEqualityComparer.Instance);
    /// <summary>The generator lambdas: a lambda with a yield of its own, of type
    /// <c>fn(…) -> Coroutine&lt;Y, R&gt;</c>, lowered as a coroutine's factory and body.</summary>
    public readonly HashSet<LambdaExpr> GeneratorLambdas = new(ReferenceEqualityComparer.Instance);
    /// <summary>The members a clause's binding answers of its record, <c>e.suppressed()</c> and
    /// <c>e.backtrace()</c>: the member, and the binding whose record the
    /// lowering keeps for the clause and reads.</summary>
    public readonly Dictionary<MemberExpr, LocalSymbol> RecordQueries = new(ReferenceEqualityComparer.Instance);
    public readonly HashSet<FunctionDecl> MetaDefaults = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<NamedType, LyrType> PathInstances = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<CallExpr, ModuleSymbol> MetaFrom = new(ReferenceEqualityComparer.Instance);
    public readonly HashSet<ComptimeExpr> MetaSites = new(ReferenceEqualityComparer.Instance);
    public readonly HashSet<ComptimeExpr> PerInstanceSites = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<ForInStmt, MetaRound[]> MetaRounds = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<FieldByInfoExpr, MemberExpr> FieldMembers = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<LocalSymbol, MetaField> KnownFields = new(ReferenceEqualityComparer.Instance);
    public readonly HashSet<CallExpr> MetaFromConformer = new(ReferenceEqualityComparer.Instance);
    // ------------------------------------------------------------------ variants and initializers over infos
    public readonly Dictionary<LocalSymbol, MetaVariant> KnownVariants = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<LocalSymbol, MetaVariant> KnownPayloads = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<LocalSymbol, MetaMember> KnownMembers = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<LocalSymbol, MetaParam> KnownParams = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<CallExpr, TypeAliasDecl> AliasAsked = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<TypeTestExpr, MetaVariant> VariantTests = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<PayloadByInfoExpr, (MetaVariant Variant, MetaField Field)> PayloadAccesses = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<Expr, Expr> Rewrites = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<VariantInitExpr, (EnumVariantSymbol Variant, LyrType Enum, Expr?[] Values)> VariantInits = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<IfStmt, bool> DecidedIfs = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<Node, FunctionDecl> ReparsedOwners = new(ReferenceEqualityComparer.Instance);
    /// <summary>The type of each module <c>let</c> and <c>static let</c>. The TypeChecker fills it,
    /// the lowering reads it: a global has no expression its type could hang on.</summary>
    public readonly Dictionary<GlobalSymbol, LyrType> Globals =
        new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<QuoteExpr, string> QuoteModule = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<AttributeNode, ComptimeExpr> AttributeValues = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<ImportDecl, List<ImportBindingSymbol>> LocalImportBindings = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<ImportDecl, List<ModuleSymbol>> LocalImportModules = new(ReferenceEqualityComparer.Instance);
    /// <summary>The parameters <c>@callerExpr</c> sits on, each with the
    /// parameter whose argument's text it gives, and where that text comes from.</summary>
    public readonly Dictionary<Param, string> CallerExpr = new(ReferenceEqualityComparer.Instance);
    public readonly HashSet<Expr> CstrArguments = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<Expr, (ulong? IntBits, double? FloatValue)> AdaptedConstants = new(ReferenceEqualityComparer.Instance);
    public readonly HashSet<Expr> CCallbacks = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<CallExpr, int> CallbackUserdata = new(ReferenceEqualityComparer.Instance);
    /// <summary><c>std.ffi</c>'s <c>lib.symbol&lt;F&gt;(name)</c> with <c>F</c> a C function's type:
    /// the lowering reads the symbol's address, which a value of <c>F</c> is.</summary>
    public readonly HashSet<CallExpr> LibrarySymbols = new(ReferenceEqualityComparer.Instance);
    /// <summary>The member accesses <c>p.x</c> that reach a field of what a pointer points at.</summary>
    public readonly HashSet<MemberExpr> PointeeFields = new(ReferenceEqualityComparer.Instance);
    /// <summary>The marks <c>&amp;x</c> that are the address of <c>x</c>, a pointer, and not a
    /// place handed to a place parameter.</summary>
    public readonly HashSet<Expr> Addresses = new(ReferenceEqualityComparer.Instance);
    /// <summary>The arrays and views handed to a C function's pointer parameter, each with
    /// whether that pointer writes.</summary>
    public readonly Dictionary<Expr, bool> ViewArguments = new(ReferenceEqualityComparer.Instance);
    /// <summary>The parameters <c>@callerLine</c> or <c>@callerFile</c> sits on, each with
    /// what of the call's place it takes.</summary>
    public readonly Dictionary<Param, CallerPlace> CallerPlace = new(ReferenceEqualityComparer.Instance);
    /// <summary>The parameters of a block only its conformance names (05 §13 rule 9), as a call of
    /// its member bound them — <c>U</c> of <c>m.into()</c> by the type the position expects. The
    /// lowering adds them to what the receiver binds.</summary>
    public readonly Dictionary<Node, IReadOnlyDictionary<GenericParamSymbol, LyrType>> OpenBlockArguments = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<ImplicitMemberExpr, GenericInstance> ImplicitInstances = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<ImplicitMemberExpr, LyrType> ImplicitExpected = new(ReferenceEqualityComparer.Instance);
    /// <summary>The instance of a generic interface a member reached through a type parameter's
    /// constraint belongs to — <c>Into&lt;Centimeters&gt;</c> of <c>t.into()</c> under
    /// <c>T :: [Into&lt;Centimeters&gt;]</c> —, in the generic body's terms: the lowering asks the
    /// block that gives it at the instance for exactly that one (05 §13 rule 9).</summary>
    public readonly Dictionary<MemberExpr, LyrType> ConstraintInstances = new(ReferenceEqualityComparer.Instance);
    /// <summary>The qualified calls <c>I.m(this)</c> written in the type's own implementation of
    /// <c>m</c>: they reach the interface's default, not the implementation they stand in.</summary>
    public readonly HashSet<MemberExpr> DefaultCalls = new(ReferenceEqualityComparer.Instance);
    /// <summary><c>:: [Walker by legs]</c>: the field a type delegates an interface's
    /// members to — the interface and every parent of it. The lowering builds the forwarders
    /// from it; the checker answers member lookups with it.</summary>
    public readonly Dictionary<(TypeSymbol, TypeSymbol), (string Field, FieldSymbol Symbol)> Delegations = new();

    private static readonly System.Reflection.FieldInfo[] TableFields = [.. typeof(ModuleTables).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)
        .Where(f => f.FieldType.IsGenericType && (f.FieldType.GetGenericTypeDefinition() == typeof(Dictionary<,>) || f.FieldType.GetGenericTypeDefinition() == typeof(HashSet<>)))];

    /// <summary>Takes back what was written about <paramref name="nodes"/> and about the symbols they declare: the nodes are of a tree that is gone.</summary>
    public void Forget(HashSet<Node> nodes)
    {
        bool Gone(object key) => key is Node n ? nodes.Contains(n) : key is Symbol { Declaration: { } d } && nodes.Contains(d);
        foreach (var field in TableFields)
        {
            var table = field.GetValue(this)!;
            if (table is System.Collections.IDictionary dict)
            {
                if (dict.Count == 0) continue;
                var doomed = new List<object>();
                foreach (var key in dict.Keys) if (Gone(key)) doomed.Add(key);
                foreach (var key in doomed) dict.Remove(key);
            }
            else
            {
                var doomed = new List<object>();
                foreach (var item in (System.Collections.IEnumerable)table) if (Gone(item)) doomed.Add(item);
                if (doomed.Count == 0) continue;
                var remove = table.GetType().GetMethod("Remove", [field.FieldType.GetGenericArguments()[0]])!;
                foreach (var item in doomed) remove.Invoke(table, [item]);
            }
        }
    }
}

/// <summary>Finds the container of a node. A node belongs to the module whose file it stands in — a file made for a
/// derived block or a macro counts as the file it was made from —, except a node of a body parsed again, which belongs to
/// the module that asked for it. Where that is another module than the file's, the body's nodes are registered when it is
/// parsed, before anything is written about them.</summary>
internal sealed class ModuleIndex
{
    private Compilation? _compilation;
    private readonly Dictionary<ModuleSymbol, ModuleTables> _byModule = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Node, ModuleTables> _reparsed = new(ReferenceEqualityComparer.Instance);
    private readonly ModuleTables _unplaced = new(null);
    private ModuleTables?[] _byFile = new ModuleTables?[64];
    private bool[] _fileHasReparsed = new bool[64];

    public void Use(Compilation compilation) => _compilation = compilation;

    // set where the index is filled for every module and file and read from by several threads: a read then writes nothing
    private volatile bool _frozen;

    /// <summary>Fills the container of every module and the place of every file now there is, and from here on a read writes nothing, so that
    /// requests and the work after a check can ask it at once.</summary>
    public void Freeze()
    {
        if (_compilation is null) return;
        _frozen = false;
        var byFile = new Dictionary<FileId, ModuleSymbol>();
        foreach (var module in _compilation.Modules)
        {
            For(module);
            byFile.TryAdd(_compilation.AstOf(module).Span.File, module);
        }
        var count = _compilation.Sources.FileCount;
        if (count + 1 > _byFile.Length) Array.Resize(ref _byFile, count + 1);
        Array.Clear(_byFile);
        for (var at = 1; at <= count; at++)
        {
            var written = new FileId(at);
            for (var hops = 0; hops < 16 && _compilation.Sources.OriginOf(written) is { } made; hops++) written = made.At.File;
            _byFile[at] = byFile.TryGetValue(written, out var owner) ? For(owner) : _unplaced;
        }
        _frozen = true;
    }

    /// <summary>Lets the index be written again, where a check is about to change what it stands on.</summary>
    public void Thaw() => _frozen = false;

    /// <summary>How many nodes of bodies parsed again for another module than their file's are registered. The map lives
    /// and dies with the result.</summary>
    public int ReparsedNodes => _reparsed.Count;

    /// <summary>Forgets a module's container, and the parsed-again nodes that led into it; says which they were.</summary>
    public IReadOnlyList<Node> Remove(ModuleSymbol module)
    {
        if (!_byModule.Remove(module, out var tables)) return [];
        var left = new List<Node>();
        foreach (var (node, at) in _reparsed.ToArray())
            if (ReferenceEquals(at, tables)) { _reparsed.Remove(node); left.Add(node); }
        Array.Clear(_byFile);
        return left;
    }

    public ModuleTables Of(Node node)
    {
        var file = node.Span.File;
        var at = file.Value;
        // only a file a body was parsed again from can hold a node that is not its module's
        if ((uint)at < (uint)_fileHasReparsed.Length && _fileHasReparsed[at] && _reparsed.TryGetValue(node, out var asked)) return asked;
        if ((uint)at < (uint)_byFile.Length && _byFile[at] is { } known) return known;
        return Place(file);
    }

    /// <summary>An entry keyed by a symbol lies where the symbol is declared; one without a declaration in the container
    /// of no module.</summary>
    public ModuleTables Of(Symbol symbol) => symbol.Declaration is { } declaration ? Of(declaration) : _unplaced;

    /// <summary>Takes back what was written about <paramref name="nodes"/>, wherever it lies, and the registration that led there.</summary>
    public void Forget(HashSet<Node> nodes)
    {
        var where = new Dictionary<ModuleTables, HashSet<Node>>(ReferenceEqualityComparer.Instance);
        foreach (var node in nodes)
        {
            var tables = Of(node);
            if (!where.TryGetValue(tables, out var set)) where[tables] = set = new HashSet<Node>(ReferenceEqualityComparer.Instance);
            set.Add(node);
        }
        foreach (var (tables, set) in where) tables.Forget(set);
        foreach (var node in nodes) _reparsed.Remove(node);
    }

    public ModuleSymbol? ReparsedModuleOf(Node node) => _reparsed.TryGetValue(node, out var tables) ? tables.Module : null;

    public void Reparsed(Node root, ModuleSymbol owner)
    {
        var tables = For(owner);
        // the file already leads there: nothing to keep
        if (ReferenceEquals(tables, Place(root.Span.File))) return;
        var at = root.Span.File.Value;
        if (at >= 0)
        {
            if (at >= _fileHasReparsed.Length) Array.Resize(ref _fileHasReparsed, Math.Max(at + 1, _fileHasReparsed.Length * 2));
            _fileHasReparsed[at] = true;
        }
        var walk = new Stack<Node>();
        walk.Push(root);
        while (walk.TryPop(out var node))
        {
            _reparsed[node] = tables;
            foreach (var child in AstChildren.Of(node)) walk.Push(child);
        }
    }

    /// <summary>Every container, in the compilation's module order and last the one of no module: the order every walk over
    /// a whole table takes, so that what comes of it does not hang on a hash.</summary>
    public IEnumerable<ModuleTables> InOrder()
    {
        if (_compilation is not null)
            foreach (var module in _compilation.Modules)
                if (_byModule.TryGetValue(module, out var tables))
                    yield return tables;
        yield return _unplaced;
    }

    private ModuleTables For(ModuleSymbol module)
    {
        if (!_byModule.TryGetValue(module, out var tables)) _byModule[module] = tables = new ModuleTables(module);
        return tables;
    }

    private ModuleTables Place(FileId file)
    {
        if (_compilation is null || !file.IsValid) return _unplaced;
        var written = file;
        for (var hops = 0; hops < 16 && _compilation.Sources.OriginOf(written) is { } made; hops++) written = made.At.File;
        var found = _unplaced;
        foreach (var module in _compilation.Modules)
            if (_compilation.AstOf(module).Span.File == written)
            {
                // read by several threads: what is not in the index is not put there
                if (_frozen)
                {
                    // the place is worked out and not kept; a module that was not there when the index was filled is a fault, said where tests run
                    if (_byModule.TryGetValue(module, out var known)) return known;
                    System.Diagnostics.Debug.Fail("a module the frozen index does not know was asked for");
                    return new ModuleTables(module);
                }
                found = For(module);
                break;
            }
        if (_frozen) return found;
        if (file.Value >= _byFile.Length) Array.Resize(ref _byFile, Math.Max(file.Value + 1, _byFile.Length * 2));
        _byFile[file.Value] = found;
        return found;
    }
}
