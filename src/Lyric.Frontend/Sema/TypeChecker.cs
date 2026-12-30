using System.Numerics;
using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>
/// Type checking of expressions. Walks function bodies, manages the local scopes (parameters, then
/// block locals), resolves expression names and assigns every expression a <see cref="LyrType"/>
/// in the <see cref="TypeResult"/>.
///
/// Arithmetic is strict: both operands have the same type, and only untyped literals adapt through
/// a range fit. `+` and `*` also serve string and T[] as concatenation and repetition. `as`
/// converts between numeric types only.
/// </summary>
public sealed partial class TypeChecker
{
    private readonly Compilation _comp;
    private readonly BindingResult _binding;
    private readonly DiagnosticEngine _de;
    private readonly TypeResult _result;
    private readonly ICompilerProgress? _progress;
    [ThreadStatic]
    private static TypeResult? t_activeTypes;
    private readonly Dictionary<GlobalSymbol, LyrType> _globals = new(ReferenceEqualityComparer.Instance);

    // The aliases currently being expanded, and the ones already reported as cyclic. An alias names a
    // type rather than being one, so expanding it is a recursion with no base case of its own.
    private readonly HashSet<TypeSymbol> _expanding = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<TypeSymbol> _cyclic = new(ReferenceEqualityComparer.Instance);

    /// <summary>The type nodes whose misplaced <c>throws</c> has already been reported. A signature
    /// is resolved once per declaration and once per call site; the mistake is one.</summary>
    private readonly HashSet<TypeNode> _reportedThrows = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// What an operator desugar has already decided, keyed by the synthetic member node.
    ///
    /// <para>A type may conform to <c>Mul&lt;Vec2, Vec2&gt;</c> and <c>Mul&lt;float, Vec2&gt;</c> at
    /// once — the one place in the language where two instances of one interface stand on a single
    /// type. Both are called <c>mul</c>, so a lookup BY NAME cannot pick between them; the operator
    /// picks by the type of its right operand and leaves the answer here. The member lookup reads it
    /// instead of searching, which is also what keeps the two out of SEM0044: they are not an
    /// ambiguity, they are a choice already made.</para>
    /// </summary>
    private readonly Dictionary<MemberExpr, (LyrType Type, Symbol Symbol)> _operatorTarget =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The synthesized member expressions whose receiver is an IMPLICIT FORM the operator has
    /// typed already: <c>.Red == c</c> desugars to <c>.Red.equals(c)</c>, and in receiver
    /// position <c>.Red</c> has no context of its own — its type is the one the operand
    /// check gave it. Written source never puts an implicit form there and gets LYR-SEM0113.
    /// </summary>
    private readonly HashSet<MemberExpr> _typedReceiver = new(ReferenceEqualityComparer.Instance);

    /// <summary>The member expressions standing in CALLEE position, marked by
    /// <see cref="CheckTargetOfCall"/>: only there may a generic function's unsubstituted name
    /// appear (§8.1) — everywhere else it is refused as a value (LYR-SEM0052).</summary>
    private readonly HashSet<MemberExpr> _calleePosition = new(ReferenceEqualityComparer.Instance);

    /// <summary>The call a member callee stands in, with the call's scope: a static through two
    /// bounds of one generic interface, <c>T.from(x)</c>, is chosen by the call's arguments.</summary>
    private readonly Dictionary<MemberExpr, (CallExpr Call, SymbolTable Scope)> _callOfCallee = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Is a global initializer running? Then a global that has not been computed yet is an ERROR
    /// rather than merely an unknown type.
    ///
    /// <para>Without this flag the lookup silently yields <see cref="LyrType.Error"/>, the sema
    /// reports nothing, and the lowering trips over an <c>&lt;error&gt;</c> type later.
    /// <c>Error</c> means "already reported", so something has to be reported here.</para>
    /// </summary>
    private bool _inGlobalInitializer;
    /// <summary>The root of everything thrown, caught and declared: <c>std.core</c>'s <c>Error</c>.
    /// Null without a standard library, and throwability is then not
    /// asked — a missing root must not cascade into every throw.</summary>
    private readonly TypeSymbol? _error;

    /// <summary>What a clause's <c>e.backtrace()</c> answers: <c>std.core</c>'s <c>Backtrace</c>.
    /// Null without it — then a binding answers
    /// nothing of its record.</summary>
    private readonly TypeSymbol? _backtrace;

    /// <summary>The clause bindings that tell of their record here (06 §4): those of the
    /// clauses being checked, in the function being checked — a lambda's body starts without
    /// them, since what it captures is a value.</summary>
    private HashSet<LocalSymbol> _askable = new(ReferenceEqualityComparer.Instance);

    /// <summary>What a <c>using let</c> binding closes: <c>std.core</c>'s <c>Closeable</c>.
    /// Null without a standard library.</summary>
    private readonly TypeSymbol? _closeable;
    private readonly TypeSymbol? _identity;

    /// <summary>What a coroutine's suspended <c>yield</c> throws when <c>close()</c> unwinds it:
    /// <c>std.task</c>'s <c>Cancelled</c>, which the compilation
    /// loads for a program with coroutines. Null without it — then a yield throws nothing and a
    /// coroutine has no <c>close()</c>.</summary>
    private readonly TypeSymbol? _cancelled;
    private readonly TypeSymbol? _task;  // std.task's Task: besides a coroutine, the type that carries an error (10 §2)
    private readonly FunctionSymbol? _same;  // the builtin identity test
    private readonly TypeSymbol? _coroutine; // the builtin Coroutine<T>, mapped to CoroutineOf
    private readonly TypeSymbol? _slice;     // the builtin Slice<T>, mapped to SliceOf
    private readonly TypeSymbol? _stringView; // the builtin StringView, mapped to StringViewType
    private readonly TypeSymbol? _range, _rangeInclusive; // std.core's Range<T> and RangeInclusive<T>

    /// <summary>The <c>Iterator&lt;T&gt;</c> interface from <c>std.iter</c>, what <c>for-in</c> checks
    /// against. <c>null</c> when the stdlib is not loaded; the loop head then reports the ordinary
    /// "not iterable" diagnostic.</summary>
    private readonly TypeSymbol? _coreIndex;     // std.core's Index<K>: 'x[k]'
    private readonly TypeSymbol? _coreIndexSet;
    private readonly TypeSymbol? _coreLength;    // std.core's Length: 'x[^n]' through a type's own index
    private readonly TypeSymbol? _coreAsSlice;   // std.core's AsSlice<T>: 'x[a..b]' through the view
    // 'Format': the format language — a spec checked here, the hole a call of std.core's (12 §2).
    private readonly TypeSymbol? _coreFormat;
    private readonly TypeSymbol? _debug;  // and IndexSet<K>: 'x[k] = v'
    // 'Contains<T>': what 'x in xs' asks of the right operand's type.
    private readonly TypeSymbol? _coreContains;
    // 'FromArrayLiteral<T>': what an array literal becomes where a type is expected.
    private readonly TypeSymbol? _fromArrayLiteral;

    private LyrType _currentReturn = LyrType.Void;
    private LyrType? _currentYield; // the yield type when the current function is a coroutine

    /// <summary>Non-null while a generator lambda without a coroutine context infers its yield type:
    /// every yield of that lambda lands here instead of being checked.</summary>
    private List<LyrType>? _yieldInference;

    /// <summary>Non-null while a block lambda infers its return type: every <c>return</c> of that
    /// lambda lands here instead of being checked against a known type. Saved and restored on
    /// every lambda entry, so a nested lambda's returns never leak into the outer collection.</summary>
    private List<LyrType>? _returnInference;
    private LyrType? _currentThis;
    private ModuleSymbol? _currentModuleValue;
    // for extension visibility; the result learns it too, to record the origin of what is written
    private ModuleSymbol? _currentModule
    {
        get => _currentModuleValue;
        set { _currentModuleValue = value; _result.Writing = value; }
    }
    private Dictionary<Symbol, LyrType> _narrowed = new(ReferenceEqualityComparer.Instance); // ?T narrowed to T inside a proven non-null region
    private readonly CancellationToken _cancellation;
    private int _cancelPoll;

    /// <summary>The modules this run checks; <c>null</c> for every module not cached. The program-wide passes visit what lies in
    /// these modules and read the rest as they read a cached module: as answers already given.</summary>
    private readonly IReadOnlySet<ModuleSymbol>? _scope;

    private bool Checks(ModuleSymbol module) => !_comp.IsCached(module) && (_scope is null || _scope.Contains(module));

    /// <summary>Whether this run checks the block at <paramref name="index"/> of the registry: its module is checked and it is not a cached one.</summary>
    private bool ChecksBlock(int index, ExtensionBlock block) => index >= _comp.CachedExtensionCount && Checks(block.Module);

    private HashSet<FileId>? _scopeFiles;

    /// <summary>Whether a position lies in a file of a module this run checks.</summary>
    private bool ChecksFile(FileId file)
    {
        if (_scope is null) return true;
        _scopeFiles ??= [.. _scope.Select(m => _comp.AstOf(m).Span.File)];
        return _scopeFiles.Contains(file);
    }

    private void PollCancel()
    {
        if ((++_cancelPoll & 0x7F) == 0)
            _cancellation.ThrowIfCancellationRequested();
    }

    public TypeChecker(Compilation comp, BindingResult binding, DiagnosticEngine de,
        CancellationToken cancellation = default, TypeResult? cachedTypes = null, ICompilerProgress? progress = null,
        string? queryMarker = null, IReadOnlySet<ModuleSymbol>? scope = null,
        TypeResult? continuing = null)
    {
        _scope = scope;
        _marker = queryMarker;
        _cancellation = cancellation;
        _comp = comp;
        _binding = binding;
        _de = de;
        _progress = progress;
        _result = continuing ?? new TypeResult(cachedTypes);
        if (continuing is not null)
            foreach (var claim in continuing.ExportSymbols) _exportSymbols.TryAdd(claim.Symbol, claim.At);
        _result.ResolveBlockAnswer = BlockAnswerFor;
        _result.BlockInWorld = BlockInWorld;
        _result.SourceText = comp.TextOf;
        _result.UseModules(comp);
        _result.ConformanceBlock = ConformanceBlockFor;
        _result.BlockBinding = BlockBindingFor;
        _result.BlanketBlockFor = BlanketBlockOf;
        _result.Satisfies = SatisfiesAt;
        _result.ValueInterface = iface => ValueUsable(iface, out _);
        _result.MetaFields = MetaFieldsOf;
        _result.MetaVariants = MetaVariantsOf;
        _result.MetaConformances = MetaConformancesOf;
        _result.MetaMembers = MetaMembersOf;
        _error = comp.FindModule(["std", "core"])?.Members.LookupLocal("Error") as TypeSymbol is { Kind: TypeSymbolKind.Interface } root ? root : null;
        _backtrace = comp.FindModule(["std", "core"])?.Members.LookupLocal("Backtrace") as TypeSymbol is { Kind: TypeSymbolKind.Struct } backtrace ? backtrace : null;
        _closeable = comp.FindModule(["std", "core"])?.Members.LookupLocal("Closeable") as TypeSymbol is { Kind: TypeSymbolKind.Interface } closeable ? closeable : null;
        _identity = comp.FindModule(["std", "core"])?.Members.LookupLocal("Identity") as TypeSymbol is { Kind: TypeSymbolKind.Interface } identity ? identity : null;
        _cancelled = comp.FindModule(["std", "task"])?.Members.LookupLocal("Cancelled") as TypeSymbol is { Kind: TypeSymbolKind.Class } cancelled ? cancelled : null;
        _task = comp.FindModule(["std", "task"])?.Members.LookupLocal("Task") as TypeSymbol is { Kind: TypeSymbolKind.Class } task ? task : null;
        _same = comp.Builtins.LookupLocal("same") as FunctionSymbol;
        _coroutine = comp.Builtins.LookupLocal("Coroutine") as TypeSymbol;
        _slice = comp.Builtins.LookupLocal("Slice") as TypeSymbol;
        _stringView = comp.Builtins.LookupLocal("StringView") as TypeSymbol;

        // The protocol is std.core's: what 'for' walks is an Iterable.
        _coreIterable = comp.FindModule(["std", "core"])?.Members.LookupLocal("Iterable") is TypeSymbol { Kind: TypeSymbolKind.Interface } coreIterable
            ? coreIterable : null;
        _coreIterator = comp.FindModule(["std", "core"])?.Members.LookupLocal("Iterator") is TypeSymbol { Kind: TypeSymbolKind.Interface } coreIterator
            ? coreIterator : null;
        // Whatever the module mode: a build from a stdlib root alone (the emitter's tests) checks
        // std.core's Zip as a package build does, and 'Join' is stdlib5's alone.
        if (comp.FindModule(["std", "core"])?.Members is { } coreMembers
            && coreMembers.LookupLocal("Join") is TypeSymbol { Kind: TypeSymbolKind.Struct } join
            && coreMembers.LookupLocal("Error") is TypeSymbol { Kind: TypeSymbolKind.Interface } errorRoot)
            JoinRoots.AddOrUpdate(join, errorRoot);

        // 'Index<K>' and 'IndexSet<K>' live in std.core and are to '[i]' what 'Iterator' is to 'for-in':
        // the compiler knows one built-in form, the array and its view, and binds everything else to
        // an interface from the library.
        _coreIndex = comp.FindModule(["std", "core"])?.Members.LookupLocal("Index")
            is TypeSymbol { Kind: TypeSymbolKind.Interface } coreIndex ? coreIndex : null;
        _coreIndexSet = comp.FindModule(["std", "core"])?.Members.LookupLocal("IndexSet")
            is TypeSymbol { Kind: TypeSymbolKind.Interface } coreIndexSet ? coreIndexSet : null;
        _coreLength = comp.FindModule(["std", "core"])?.Members.LookupLocal("Length")
            is TypeSymbol { Kind: TypeSymbolKind.Interface } coreLength ? coreLength : null;
        _coreAsSlice = comp.FindModule(["std", "core"])?.Members.LookupLocal("AsSlice")
            is TypeSymbol { Kind: TypeSymbolKind.Interface } coreAsSlice ? coreAsSlice : null;
        _coreFormat = comp.FindModule(["std", "core"])?.Members.LookupLocal("Format")
            is TypeSymbol { Kind: TypeSymbolKind.Interface } coreFormat ? coreFormat : null;
        _debug = comp.FindModule(["std", "core"])?.Members.LookupLocal("Debug")
            is TypeSymbol { Kind: TypeSymbolKind.Interface } debug ? debug : null;
        _coreContains = comp.FindModule(["std", "core"])?.Members.LookupLocal("Contains")
            is TypeSymbol { Kind: TypeSymbolKind.Interface } coreContains ? coreContains : null;
        _fromArrayLiteral = comp.FindModule(["std", "core"])?.Members.LookupLocal("FromArrayLiteral")
            is TypeSymbol { Kind: TypeSymbolKind.Interface } fromLiteral ? fromLiteral : null;

        // 'Equatable<T>' is what '==' desugars through on a user type, 'Ordered<T>' what the four
        // comparisons desugar through — the same pattern as 'Iterator' for 'for-in': the compiler
        // knows the built-in scalars, and everything else binds to an interface from the stdlib.
        var core = comp.FindModule(["std", "core"])?.Members;
        _equatable = core?.LookupLocal("Equatable") as TypeSymbol;
        _clone = core?.LookupLocal("Clone") as TypeSymbol;
        _range = core?.LookupLocal("Range") as TypeSymbol;
        _rangeInclusive = core?.LookupLocal("RangeInclusive") as TypeSymbol;
        _box = core?.LookupLocal("Box") as TypeSymbol;
        _coreMembers = core;
        _ordered = core?.LookupLocal("Ordered") as TypeSymbol;
        _add = core?.LookupLocal("Add") as TypeSymbol;
        _sub = core?.LookupLocal("Sub") as TypeSymbol;
        _mul = core?.LookupLocal("Mul") as TypeSymbol;
        _div = core?.LookupLocal("Div") as TypeSymbol;
        _rem = core?.LookupLocal("Rem") as TypeSymbol;
        _neg = core?.LookupLocal("Neg") as TypeSymbol;
        _bitAnd = core?.LookupLocal("BitAnd") as TypeSymbol;
        _bitOr = core?.LookupLocal("BitOr") as TypeSymbol;
        _bitXor = core?.LookupLocal("BitXor") as TypeSymbol;
        _bitNot = core?.LookupLocal("BitNot") as TypeSymbol;
        _shl = core?.LookupLocal("Shl") as TypeSymbol;
        _shr = core?.LookupLocal("Shr") as TypeSymbol;
        _display = core?.LookupLocal("Display") as TypeSymbol;
        _onModule = core?.LookupLocal("OnModule") as TypeSymbol;
        _onType = core?.LookupLocal("OnType") as TypeSymbol;
        _onFunction = core?.LookupLocal("OnFunction") as TypeSymbol;
    }

    /// <summary>The three attribute markers, under the same rules as <see cref="_equatable"/>:
    /// which of them an attribute struct declares decides where it may sit.</summary>
    private readonly TypeSymbol? _onModule;

    /// <inheritdoc cref="_onModule"/>
    private readonly TypeSymbol? _onType;

    /// <inheritdoc cref="_onModule"/>
    private readonly TypeSymbol? _onFunction;

    /// <summary>The rest of the operator interfaces, on the same footing
    /// as <see cref="_add"/>: present where <c>std.core</c> declares them.</summary>
    private readonly TypeSymbol? _rem, _neg, _bitAnd, _bitOr, _bitXor, _bitNot, _shl, _shr;

    /// <summary>What an f-string hole renders a non-scalar value through (§6.6): the hole becomes
    /// <c>value.show()</c> when the type conforms. Null without a standard library, and such a hole
    /// is then the diagnostic it always was.</summary>
    private readonly TypeSymbol? _display;

    /// <summary>The four arithmetic interfaces, under the same rules as <see cref="_equatable"/>.</summary>
    private readonly TypeSymbol? _add;
    private readonly TypeSymbol? _sub;
    private readonly TypeSymbol? _mul;
    private readonly TypeSymbol? _div;

    /// <summary>What <c>==</c> on a user type resolves through. Null without a standard library,
    /// and user-type equality is then a diagnostic rather than a crash.</summary>
    private readonly TypeSymbol? _equatable;

    /// <summary>What <c>&lt;</c> and its three siblings resolve through, under the same rules.</summary>
    private readonly TypeSymbol? _ordered;

    /// <summary>std.core's <c>Box</c>: the one class whose value a <c>comptime</c> site
    /// may leave behind — its value is fixed, so a fresh box is as good as the evaluated one.</summary>
    private readonly TypeSymbol? _box;

    /// <summary>std.core's members: the attribute markers by name.</summary>
    private readonly SymbolTable? _coreMembers;

    /// <summary>What <c>[x] * n</c> asks of an element that is or holds an object (03 §5.1),
    /// under the same rules.</summary>
    private readonly TypeSymbol? _clone;

    /// <summary>The context type a value block's tail checks against (§3.1, §6.9): the match
    /// expression's context for a block arm, the lambda's return type for a block body. Set by
    /// the owner around <see cref="CheckBlock"/>, and only read by the tail itself.</summary>
    private LyrType? _tailExpected;

    /// <summary>The expression an expression statement stands for while it is checked: where a
    /// value goes nowhere, <c>try?</c> over a <c>void</c> call has nothing to make optional and
    /// only drops the error.</summary>
    private Expr? _statementValue;

    /// <summary>A loop around the statement being checked: what a <c>break</c> or
    /// <c>continue</c> finds — and for a <c>loop</c>, the values its breaks give and its plain
    /// breaks.</summary>
    private sealed class LoopContext(bool givesValue, string? label, LyrType? expected)
    {
        public bool GivesValue => givesValue;
        public string? Label => label;
        public LyrType? Expected => expected;
        public List<LyrType> Values { get; } = new();
        public List<Span> Plain { get; } = new();
    }

    /// <summary>The loops around the statement being checked, innermost last. A lambda starts with
    /// none: its body is a function of its own.</summary>
    private List<LoopContext> _loops = new();

    /// <summary>In a <c>defer</c> body, the number of loops around the <c>defer</c>: a jump to one of
    /// them, or a <c>return</c>, would leave the body while the scope is being left
    /// (<c>LYR-SEM0236</c>). -1 outside a <c>defer</c> body; a lambda's body starts outside one.</summary>
    private int _deferFloor = -1;

    /// <summary>Modules imported by active <see cref="ImportStmt"/>s in enclosing lexical blocks,
    /// pushed on encounter and popped when leaving their <see cref="Block"/>.</summary>
    private readonly List<ModuleSymbol> _activeLocalImports = [];

    private bool Reaches(ExtensionBlock block) => block.Decl.Interfaces.Length > 0 || Sees(block.Module);

    // whether the module being checked sees another through its own imports: the same few are asked of over and
    // over, and each time the imports' paths are resolved. As long as this checker: an edit is checked by a new one.
    private readonly Dictionary<(ModuleSymbol From, ModuleSymbol To), bool> _sees = [];

    private bool Sees(ModuleSymbol to)
    {
        if (_currentModule is not { } from) return true;
        if (_activeLocalImports.Count > 0) return _comp.Sees(from, to, localImports: _activeLocalImports);
        if (!_sees.TryGetValue((from, to), out var sees)) _sees[(from, to)] = sees = _comp.Sees(from, to);
        return sees;
    }

    private bool Reaches(ExtensionMethod method) => method.InConformanceBlock || Sees(method.Module);

    public TypeResult Check()
    {
        var previousTypes = t_activeTypes;
        t_activeTypes = _result;
        // what is said while a module is being checked is that module's: a recheck of it takes it back
        var previousHome = _de.HomeOf;
        _de.HomeOf = () => _result.Writing?.FullName;
        try
        {
            var checkedTypes = CheckInner();
            ReportValuesThatAreNoLength();
            return checkedTypes;
        }
        catch (NestingTooDeep deep)
        {
            // §12.4, reported once. The walk that hit the bound has unwound past everything that
            // could have said it, and the partial result is still handed back: the caller stops on
            // HasErrors, and a null here would only move the crash.
            _de.Report("LYR-SEM0105", Severity.Error, deep.At,
                $"this nests deeper than the checker walks ({MaxNesting} levels, or fewer where its stack is smaller) — the language "
                + "sets no limit, this implementation does, and the alternative was taking the "
                + "process down");
            _result.NestingExceeded = true;
            return _result;
        }
        finally
        {
            t_activeTypes = previousTypes;
            _de.HomeOf = previousHome;
            CompilerPosition.End();
        }
    }

    private TypeResult CheckInner()
    {
        var errorsAtStart = _de.ErrorCount;
        var initOrder = _comp.InitializationOrder().ToList();
        var userModuleCount = initOrder.Count(Checks);

        // The program's lists keep the pass an entry was made in: a module checked again puts its entries back where its pass had them.
        // The associated types first: every conformance's answers are read before any
        // signature that names 'T.Item' is substituted — a body may be checked before the type
        // it instantiates is declared. Then the unasked 'Debug' blocks are settled, before
        // anything can bind to one: a module's initializer is a body too.
        _result.Phase = 0;
        BindAssociatedTypes();
        ProbeImplicitBlocks();

        // DEPENDENCY order, not discovery order: a module's globals are computed after those of
        // everything it imports, so an initializer may read across an import it declared itself.
        _result.Phase = 1;
        foreach (var module in initOrder)
            if (Checks(module))
                CollectConstants(module);
        foreach (var module in initOrder)
            if (Checks(module))
            {
                var globalsStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                ComputeGlobals(module);
                _progress?.ModuleDone(Phase.Check, module.FullName, System.Diagnostics.Stopwatch.GetElapsedTime(globalsStarted));
            }

        // The same order for the declarations, and for a reason that took a bug to find: an
        // attribute's field DEFAULT is written in the module that declares the attribute and read
        // in every module that uses it. What it means — a name for a variant, a name for a
        // constant — is settled when its own declaration is checked, so checking a use first
        // asked a question nobody had answered yet, and '@Saved' without arguments failed across
        // a module line while the same code in one file compiled.
        _result.Phase = 2;
        var checkedModules = 0;
        foreach (var module in initOrder)
        {
            if (!Checks(module)) continue;
            checkedModules++;
            if (userModuleCount > 0)
                _progress?.UpdateDetail($"modules {checkedModules}/{userModuleCount}");
            _currentModule = module;
            var moduleStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var ast = _comp.AstOf(module);
            CheckAttributes(ast.Attributes, AttributeSite.Module, targetIsGeneric: false,
                module.Members, "the module header");
            CheckOverloadSets(module.Members, $"module '{module.FullName}'", inInterface: false);
            foreach (var decl in ast.Declarations)
                CheckDecl(decl, module);
            _progress?.ModuleDone(Phase.Check, module.FullName, System.Diagnostics.Stopwatch.GetElapsedTime(moduleStarted));
        }
        _progress?.UpdateDetail("types");
        _result.Phase = 3;
        CheckExtensionBlocks(); // extend bodies, conformance
        _result.Phase = 4;
        CheckMethodSets();      // one name, one function per type
        CheckStaticSets();      // one constant of a name per type (05 §6)
        _result.Phase = 5;
        ExpandMetaDefaults();
        _result.Phase = 6;
        foreach (var asked in _metaAttributeCalls) CheckFieldAttributeQuery(asked);
        CheckInlineFunctions();
        _result.Phase = 7;
        RecordAskedConformances();
        _result.Phase = 8;
        JudgeContextless(errorsAtStart); // the '[]' outside every function body
        _currentModule = null;
        new FlowAnalyzer(_comp, _result, _de, _scope).Run(); // definite assignment
        _result.Settle();
        return _result;
    }

    // --- declarations ---

    private void ComputeGlobals(ModuleSymbol module)
    {
        PollCancel();
        // This pass runs before the declaration walk, so the module context is set here as
        // well: an initializer's expression check reads it — extension visibility. Null would mean "bare snippet" for every
        // global of a real module.
        _currentModule = module;

        // A constant that is one per instance is folded where it is read: there is no order among such constants, and the rule of slots — an initializer
        // reads what stands before it (LYR-SEM0057) — is not theirs. Their written types are
        // settled first, so one may name another that stands later; what an initializer may not
        // do is name its own constant (CheckConstantInitializer). Muted: each type is resolved
        // again, and reported, where its constant is checked.
        using (_de.Mute())
            foreach (var decl in _comp.AstOf(module).Declarations)
            {
                (IEnumerable<StaticBindingDecl> Statics, SymbolTable? Scope) folded = decl switch
                {
                    StructDecl s when module.Members.LookupLocal(s.Name) is TypeSymbol { Generics.Length: > 0 } t
                        => (s.Members.OfType<StaticBindingDecl>(), t.Members),
                    ClassDecl c when module.Members.LookupLocal(c.Name) is TypeSymbol { Generics.Length: > 0 } t
                        => (c.Members.OfType<StaticBindingDecl>(), t.Members),
                    EnumDecl e when module.Members.LookupLocal(e.Name) is TypeSymbol { Generics.Length: > 0 } t
                        => (e.Statics, t.Members),
                    ExtendDecl { Generics.Length: > 0 } x when _comp.Extensions.Of(x) is { } block
                        => (x.Statics, block.MethodScope),
                    _ => ([], null),
                };
                if (folded.Scope is null) continue;
                foreach (var sb in folded.Statics)
                    if (!sb.Binding.IsConst && sb.Binding.Type is { } written && folded.Scope.LookupLocal(sb.Binding.Name) is GlobalSymbol early)
                        _globals.TryAdd(early, ResolveType(written, folded.Scope));
            }

        foreach (var decl in _comp.AstOf(module).Declarations)
        {
            // A 'static let' is the same mechanism under a type's name (04 §1 rule 2), initialized
            // at its declaration's place: typed here, before any body reads it — a function may
            // stand before the type whose constant it reads.
            switch (decl)
            {
                case StructDecl or ClassDecl when module.Members.LookupLocal(((INamedDecl)decl).Name) is TypeSymbol owner:
                    foreach (var sb in (decl is StructDecl s ? s.Members : ((ClassDecl)decl).Members).OfType<StaticBindingDecl>())
                        CheckStaticBinding(sb, owner.Members, perInstance: owner.Generics.Length > 0);
                    continue;
                case ComptimeAssertDecl asserted:
                    CheckComptimeAssert(asserted.Assert, module.Members);
                    continue;
                case EnumDecl e when module.Members.LookupLocal(e.Name) is TypeSymbol owner:
                    foreach (var sb in e.Statics) CheckStaticBinding(sb, owner.Members, perInstance: owner.Generics.Length > 0);
                    foreach (var asserted in e.Asserts) CheckComptimeAssert(asserted.Assert, owner.Members);
                    continue;
                case InterfaceDecl i when module.Members.LookupLocal(i.Name) is TypeSymbol iface:
                    foreach (var sb in i.Statics) CheckInterfaceStatic(sb, iface);
                    continue;
                case ExtendDecl x when _comp.Extensions.Of(x) is { } block:
                    foreach (var sb in x.Statics) CheckBlockStatic(sb, block);
                    continue;
            }
            if (decl is not GlobalBindingDecl g) continue;
            if (g.Binding.IsConst)
            {
                if (module.Members.LookupLocal(g.Binding.Name) is GlobalSymbol constant)
                    TypeOfConstant(constant, g.Binding.NameSpan);
                continue;
            }
            var declared = g.Binding.Type is not null ? ResolveType(g.Binding.Type, module.Members) : null;
            LyrType type;
            if (g.Binding.Initializer is not null)
            {
                _inGlobalInitializer = true;
                var quiet = _de.ErrorCount;
                var initT = CheckExpr(g.Binding.Initializer, module.Members, declared);
                quiet = _de.ErrorCount - quiet;
                _inGlobalInitializer = false;
                if (declared is not null) { CheckAssignable(g.Binding.Initializer, initT, declared, g.Span); type = declared; }
                // The same rule as a local binding (§7.1): 'null' and '[]' fix no type.
                else if (quiet == 0 && Unfixed(initT) is { } nothing)
                {
                    _de.Report("LYR-SEM0010", Severity.Error, g.Span,
                        $"'{g.Binding.Name}' needs a type — '{nothing}' fixes none on its own");
                    type = LyrType.Error;
                }
                else type = initT;
            }
            else type = declared ?? LyrType.Error;

            if (module.Members.LookupLocal(g.Binding.Name) is not GlobalSymbol gs) continue;
            _globals[gs] = type;
            _result.BindGlobal(gs, type);   // for the lowering
        }
    }

    /// <summary>
    /// The two rules a set of same-named functions has to keep.
    ///
    /// <para>ONE: they are told apart by HOW MANY arguments they take and by nothing else
    /// — a call counts its arguments and finds one candidate — no ranking,
    /// no conversion rank, no ambiguity at the call, no interaction with inference. Two whose
    /// argument counts overlap for any number — defaults widen a count to a range — are a
    /// redeclaration (LYR-SEM0085), at the declaration and never at a call.</para>
    ///
    /// <para>TWO: an INTERFACE member may not be overloaded at all. A method table holds one
    /// function per slot and the slot is found by name; two of a name would need two slots, and
    /// every implementing type would owe both. The same structural reason that gives generic
    /// members no slot (LYR-SEM0088).</para>
    /// </summary>
    private void CheckOverloadSets(SymbolTable scope, string what, bool inInterface, TypeSymbol? owner = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var symbol in scope.Symbols)
        {
            if (symbol is not FunctionSymbol fn || !seen.Add(fn.Name)) continue;

            var overloads = scope.OverloadsLocal(fn.Name);
            if (overloads.Count < 2) continue;

            if (inInterface)
            {
                for (var i = 1; i < overloads.Count; i++)
                    _de.Report("LYR-SEM0088", Severity.Error,
                        overloads[i].Declaration?.Span ?? default,
                        $"'{fn.Name}' cannot be overloaded in {what} — a method table holds one "
                        + "function per slot and finds it by name; give the two distinct names",
                        new DiagnosticNote(overloads[0].Declaration?.Span ?? default,
                            $"'{fn.Name}' is already declared here"));
                continue;
            }

            for (var i = 0; i < overloads.Count; i++)
                for (var j = i + 1; j < overloads.Count; j++)
                {
                    var (aMin, aMax) = ArityOf(overloads[i]);
                    var (bMin, bMax) = ArityOf(overloads[j]);
                    if (aMin > bMax || bMin > aMax) continue;
                    if (owner is not null && AnswerTwoInstances(owner, overloads[i], overloads[j])) continue;
                    var shared = Math.Max(aMin, bMin);
                    _de.Report("LYR-SEM0085", Severity.Error,
                        overloads[j].Declaration?.Span ?? default,
                        $"'{fn.Name}' is declared twice in {what} taking {shared} argument(s) — "
                        + "overloads are told apart by how many arguments they take, never by their "
                        + "types; give the two distinct names",
                        new DiagnosticNote(overloads[i].Declaration?.Span ?? default,
                            $"the other one takes {DisplayArity(overloads[i])}"));
                }
        }
    }

    /// <summary>
    /// Two members of one name and count that answer two instances of one generic interface the
    /// type conforms to (05 §3 rule 5): <c>from(v: int)</c> for <c>From&lt;int&gt;</c> beside
    /// <c>from(v: string)</c> for <c>From&lt;string&gt;</c>. The instance tells them apart, and a
    /// call by its arguments' types.
    /// </summary>
    private bool AnswerTwoInstances(TypeSymbol owner, FunctionSymbol a, FunctionSymbol b, LyrType? receiver = null)
    {
        var answers = new List<(TypeSymbol Iface, LyrType Instance, FunctionSymbol Member)>();

        void CollectFrom(IEnumerable<(TypeSymbol iface, Dictionary<GenericParamSymbol, LyrType> subst)> conformanceList,
            LyrType at, Func<FunctionSymbol, bool> acceptsCandidate)
        {
            foreach (var (iface, subst) in conformanceList)
            {
                if (iface.Generics.Length == 0) continue;
                if (iface.Members.LookupLocal(a.Name) is not FunctionSymbol { Declaration: FunctionDecl promised } member) continue;
                var want = (FnType)Substitute(FnTypeOf(member), WithSelf(subst, iface, at));
                if (ContainsError(want)) continue;
                var instance = InstanceOfConformance(iface, subst);
                foreach (var candidate in new[] { a, b })
                    if (acceptsCandidate(candidate) && SignatureMismatch(want, promised, candidate, at) is null)
                        answers.Add((iface, instance, candidate));
            }
        }

        var ownSeen = new List<LyrType>();
        var ownList = DeclaredInterfaceNodes(owner).SelectMany(node => ClosureOfNode(node, ownSeen));
        CollectFrom(ownList, SelfType(owner), c => _comp.Extensions.BlockOf(c) is null);

        foreach (var block in _comp.Extensions.Blocks)
        {
            if (!ReferenceEquals(block.Target, owner) || !Reaches(block)) continue;
            if (receiver is not null && block.Decl.Target is NamedType { TypeArguments.Length: > 0 }
                && BlockSubstitution(block, receiver, open: true) is null)
                continue;
            var blockAt = block.Decl.Target is NamedType { TypeArguments.Length: > 0 } ? BlockTargetType(block) : SelfType(owner);
            var blockSeen = new List<LyrType>();
            var blockList = block.Decl.Interfaces.SelectMany(node => ClosureOfNode(node, blockSeen, block.MethodScope));
            CollectFrom(blockList, blockAt, c =>
            {
                var ownerBlock = _comp.Extensions.BlockOf(c);
                return ReferenceEquals(ownerBlock, block) || ownerBlock is null;
            });
        }

        return answers.Any(x => ReferenceEquals(x.Member, a)
            && answers.Any(y => ReferenceEquals(y.Member, b) && ReferenceEquals(x.Iface, y.Iface) && !LyrType.Equal(x.Instance, y.Instance)));
    }

    /// <summary>The interface instance a conformance names, rebuilt from the substitution the
    /// closure walk produced: <c>Equatable&lt;int&gt;</c> rather than bare <c>Equatable</c>. A
    /// non-generic interface is its own instance.</summary>
    private static LyrType InstanceOfConformance(TypeSymbol iface,
        Dictionary<GenericParamSymbol, LyrType> subst)
    {
        if (iface.Generics.Length == 0) return new NamedRef(iface);

        var arguments = new LyrType[iface.Generics.Length];
        for (var i = 0; i < arguments.Length; i++)
            arguments[i] = subst.TryGetValue(iface.Generics[i], out var bound)
                ? bound
                : new TypeParamType(iface.Generics[i]);
        return new GenericInstance(iface, arguments);
    }

    private void CheckDecl(Decl decl, ModuleSymbol module)
    {
        PollCancel();
        switch (decl)
        {
            case FunctionDecl fn:
                var fnAttributes = CheckAttributes(fn.Attributes, AttributeSite.Function, fn.Generics.Length > 0,
                    module.Members, "a function");
                if (fnAttributes.Exists(IsCanonicalTest)) CheckTest(fn, module);
                foreach (var attribute in fn.Attributes)
                    if (_result.RefOf(attribute) is TypeSymbol named && ReferenceEquals(named, _coreMembers?.LookupLocal("Export")))
                        CheckExport(fn, attribute, module);
                RequireBody(fn, module);
                if (fn.IsMacro) CheckMacroSignature(fn);
                CheckFunction(fn, module.Members, thisType: null);
                break;
            case StructDecl s:
                CheckAttributes(s.Attributes, AttributeSite.Type, s.Generics.Length > 0,
                    module.Members, "a struct");
                CheckValueTypeIsFinite(s, s.Name, "struct", module);
                if (module.Members.LookupLocal(s.Name) is TypeSymbol sType)
                {
                    CheckOverloadSets(sType.Members, $"'{s.Name}'", inInterface: false, sType);
                    CheckLayout(sType);
                }
                CheckMethods(s.Name, s.Members, module);
                CheckTypeConformance(s.Name, s.Interfaces, module, s.Delegates);
                break;
            case ClassDecl c:
                CheckAttributes(c.Attributes, AttributeSite.Type, c.Generics.Length > 0,
                    module.Members, "a class");
                if (module.Members.LookupLocal(c.Name) is TypeSymbol cType)
                {
                    CheckOverloadSets(cType.Members, $"'{c.Name}'", inInterface: false, cType);
                    CheckLayout(cType);
                }
                CheckMethods(c.Name, c.Members, module);
                CheckTypeConformance(c.Name, c.Interfaces, module, c.Delegates);
                break;
            case EnumDecl e:
                CheckAttributes(e.Attributes, AttributeSite.Type, e.Generics.Length > 0,
                    module.Members, "an enum");
                foreach (var variant in e.Variants)
                {
                    CheckAttributes(variant.Attributes, AttributeSite.Variant, e.Generics.Length > 0,
                        module.Members, "a variant");
                    // a struct payload's field is a field (11 §1 rule 4): it takes what 'OnField' admits
                    foreach (var payloadField in variant.StructFields ?? [])
                        CheckAttributes(payloadField.Attributes, AttributeSite.Field, e.Generics.Length > 0,
                            module.Members, "a field");
                    // A payload's type is written here, so a bound it breaks is said here, once, whatever
                    // reaches the variant first; its default is checked as a struct field's (03 §4 rule 2
                    // under §2.4): against the field's type, the enum's parameters in scope.
                    var defaults = module.Members;
                    if (module.Members.LookupLocal(e.Name) is TypeSymbol { Generics.Length: > 0 } generic)
                    {
                        defaults = new SymbolTable(module.Members);
                        foreach (var parameter in generic.Generics) defaults.TryDeclare(parameter);
                    }
                    foreach (var payload in variant.TupleFields ?? []) ResolveType(payload, defaults);
                    foreach (var payloadField in variant.StructFields ?? [])
                    {
                        var fieldType = ResolveType(payloadField.Type, defaults);
                        if (payloadField.Default is null) continue;
                        CheckAssignable(payloadField.Default, CheckExpr(payloadField.Default, defaults, fieldType),
                            fieldType, payloadField.Default.Span);
                    }
                }
                CheckValueTypeIsFinite(e, e.Name, "enum", module);
                if (module.Members.LookupLocal(e.Name) is TypeSymbol eType)
                {
                    CheckOverloadSets(eType.Members, $"'{e.Name}'", inInterface: false);
                    CheckLayout(eType);
                }
                CheckEnumMethods(e, module);
                CheckTypeConformance(e.Name, e.Interfaces, module);
                break;
            case InterfaceDecl i:
                CheckAttributes(i.Attributes, AttributeSite.Interface, i.Generics.Length > 0,
                    module.Members, "an interface");
                foreach (var type in i.Types)
                    CheckAttributes(type.Attributes, AttributeSite.AssociatedType, i.Generics.Length > 0,
                        module.Members, "an associated type");
                CheckInterfaceParents(i, module);
                RequireSealedInModule(i.Interfaces, module, i.Name);
                // An interface's members are public always: a conformance
                // is visible wherever the type and the interface are, and a member nobody could
                // call through the interface would be no member of it. 'pub' says nothing here,
                // and a word that says nothing is refused rather than ignored.
                foreach (var member in i.Members)
                {
                    // The one word an interface member takes: 'private' on a helper with a body.
                    if (member.Visibility == VisibilityWord.None || member.IsPrivateHelper) continue;
                    _de.Report("LYR-SEM0118", Severity.Error, member.NameSpan, member.Visibility == VisibilityWord.Private
                        ? $"'private' on '{member.Name}' — a private member of an interface is a helper and has a body; a requirement takes no word"
                        : $"'{Word(member.Visibility)}' on '{member.Name}' — an interface's members are as visible as the interface; drop it");
                }
                if (module.Members.LookupLocal(i.Name) is TypeSymbol iface)
                {
                    CheckOverloadSets(iface.Members, $"interface '{i.Name}'", inInterface: true);
                    CheckLayout(iface);
                }
                CheckMethods(i.Name, i.Members, module);
                break;
            // ExtendDecl goes to CheckExtensionBlocks after all types; GlobalBindingDecl to ComputeGlobals.
            // In Lyric 5 their attributes, and an alias's, are checked here.
            case ExtendDecl x:
                CheckAttributes(x.Attributes, AttributeSite.Extend, x.Generics.Length > 0,
                    module.Members, "an extend block");
                break;
            case GlobalBindingDecl g:
                CheckAttributes(g.Attributes, AttributeSite.Binding, targetIsGeneric: false,
                    module.Members, "a module-level binding");
                break;
            case TypeAliasDecl alias:
                CheckAttributes(alias.Attributes, AttributeSite.Alias, alias.Generics.Length > 0,
                    module.Members, "a type alias");
                // An alias without parameters names one type, and its bounds are met where it is
                // written; one with parameters is checked at each use, with the arguments in place.
                if (alias.Generics.Length == 0 && module.Members.LookupLocal(alias.Name) is TypeSymbol { Kind: TypeSymbolKind.Alias } aliasType)
                    ExpandConcreteAlias(aliasType, alias.Span);
                break;
        }
    }

}
