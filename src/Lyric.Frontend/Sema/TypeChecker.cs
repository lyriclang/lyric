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
    private ModuleSymbol? _currentModule; // for extension visibility
    private Dictionary<Symbol, LyrType> _narrowed = new(ReferenceEqualityComparer.Instance); // ?T narrowed to T inside a proven non-null region
    private readonly CancellationToken _cancellation;
    private int _cancelPoll;

    private void PollCancel()
    {
        if ((++_cancelPoll & 0x7F) == 0)
            _cancellation.ThrowIfCancellationRequested();
    }

    public TypeChecker(Compilation comp, BindingResult binding, DiagnosticEngine de,
        CancellationToken cancellation = default, TypeResult? cachedTypes = null, ICompilerProgress? progress = null,
        string? queryMarker = null)
    {
        _marker = queryMarker;
        _cancellation = cancellation;
        _comp = comp;
        _binding = binding;
        _de = de;
        _progress = progress;
        _result = new TypeResult(cachedTypes);
        _result.ResolveBlockAnswer = BlockAnswerFor;
        _result.BlockInWorld = BlockInWorld;
        _result.SourceText = comp.TextOf;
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

    private bool Reaches(ExtensionBlock block) =>
        _comp.Reaches(_currentModule, block, _activeLocalImports.Count > 0 ? _activeLocalImports : null);

    private bool Reaches(ExtensionMethod method) =>
        _comp.Reaches(_currentModule, method, _activeLocalImports.Count > 0 ? _activeLocalImports : null);

    public TypeResult Check()
    {
        var previousTypes = t_activeTypes;
        t_activeTypes = _result;
        try
        {
            return CheckInner();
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
            CompilerPosition.End();
        }
    }

    private TypeResult CheckInner()
    {
        var errorsAtStart = _de.ErrorCount;
        var initOrder = _comp.InitializationOrder().ToList();
        var userModuleCount = initOrder.Count(m => !_comp.IsCached(m));

        // DEPENDENCY order, not discovery order: a module's globals are computed after those of
        // everything it imports, so an initializer may read across an import it declared itself.
        foreach (var module in initOrder)
            if (!_comp.IsCached(module))
                ComputeGlobals(module);

        // The associated types first: every conformance's answers are read before any
        // signature that names 'T.Item' is substituted — a body may be checked before the type
        // it instantiates is declared.
        BindAssociatedTypes();
        ProbeImplicitBlocks();

        // The same order for the declarations, and for a reason that took a bug to find: an
        // attribute's field DEFAULT is written in the module that declares the attribute and read
        // in every module that uses it. What it means — a name for a variant, a name for a
        // constant — is settled when its own declaration is checked, so checking a use first
        // asked a question nobody had answered yet, and '@Saved' without arguments failed across
        // a module line while the same code in one file compiled.
        var checkedModules = 0;
        foreach (var module in initOrder)
        {
            if (_comp.IsCached(module)) continue;
            checkedModules++;
            if (userModuleCount > 0)
                _progress?.UpdateDetail($"modules {checkedModules}/{userModuleCount}");
            _currentModule = module;
            var ast = _comp.AstOf(module);
            CheckAttributes(ast.Attributes, AttributeSite.Module, targetIsGeneric: false,
                module.Members, "the module header");
            CheckOverloadSets(module.Members, $"module '{module.FullName}'", inInterface: false);
            foreach (var decl in ast.Declarations)
                CheckDecl(decl, module);
        }
        _progress?.UpdateDetail("types");
        CheckExtensionBlocks(); // extend bodies, conformance
        CheckMethodSets();      // one name, one function per type
        CheckStaticSets();      // one constant of a name per type (05 §6)
        ExpandMetaDefaults();
        foreach (var asked in _metaAttributeCalls) CheckFieldAttributeQuery(asked);
        CheckInlineFunctions();
        RecordAskedConformances();
        JudgeContextless(errorsAtStart); // the '[]' outside every function body
        _currentModule = null;
        new FlowAnalyzer(_comp, _result, _de).Run(); // definite assignment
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
                    ExtendDecl { Generics.Length: > 0 } x when _comp.Extensions.Blocks.FirstOrDefault(b => ReferenceEquals(b.Decl, x)) is { } block
                        => (x.Statics, block.MethodScope),
                    _ => ([], null),
                };
                if (folded.Scope is null) continue;
                foreach (var sb in folded.Statics)
                    if (sb.Binding.Type is { } written && folded.Scope.LookupLocal(sb.Binding.Name) is GlobalSymbol early)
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
                case EnumDecl e when module.Members.LookupLocal(e.Name) is TypeSymbol owner:
                    foreach (var sb in e.Statics) CheckStaticBinding(sb, owner.Members, perInstance: owner.Generics.Length > 0);
                    continue;
                case InterfaceDecl i when module.Members.LookupLocal(i.Name) is TypeSymbol iface:
                    foreach (var sb in i.Statics) CheckInterfaceStatic(sb, iface);
                    continue;
                case ExtendDecl x when _comp.Extensions.Blocks.FirstOrDefault(b => ReferenceEquals(b.Decl, x)) is { } block:
                    foreach (var sb in x.Statics) CheckBlockStatic(sb, block);
                    continue;
            }
            if (decl is not GlobalBindingDecl g) continue;
            var declared = g.Binding.Type is not null ? ResolveType(g.Binding.Type, module.Members) : null;
            LyrType type;
            if (g.Binding.Initializer is not null)
            {
                _inGlobalInitializer = true;
                var quiet = _de.ErrorCount;
                var initT = CheckExpr(g.Binding.Initializer, module.Members);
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

    /// <summary>
    /// A bodyless function is a NATIVE DECLARATION: the signature is written in Lyric, the
    /// implementation lives in the runtime, under that name. Reserved for the stdlib —
    /// in user code nothing could supply the body.
    /// </summary>
    /// <remarks>Interfaces are exempt: there, bodyless means abstract, and conformance checks that.
    /// <see cref="CheckMethods"/> therefore calls this for struct, class and enum only.</remarks>
    private void RequireBody(FunctionDecl fn, ModuleSymbol module)
    {
        if (fn.Body is not null || _comp.IsNative(module)) return;

        // An 'extern' declaration is the one bodyless form user code may write: the body lives
        // in C, and the linker binds it by symbol.
        if (fn.Extern is { } spec)
        {
            CheckExtern(fn, spec, module);
            return;
        }

        _de.Report("LYR-SEM0051", Severity.Error, fn.Span,
            $"'{fn.Name}' has no body; only standard-library modules may declare native functions");
    }

    /// <summary>The one foreign boundary is C: another ABI is refused where it is written.</summary>
    private void CheckExtern(FunctionDecl fn, ExternSpec spec, ModuleSymbol module)
    {
        if (spec.Abi == "C") CheckCExtern(fn, spec, module);
        else
            _de.Report("LYR-SEM0099", Severity.Error, spec.Span,
                $"unknown ABI \"{spec.Abi}\" — this compiler binds \"C\"");
    }

    /// <summary>
    /// <c>extern "C" fn add(a: int, b: int): int;</c> — the C ABI's first stage: a C function the program calls by its symbol, the function's name unless
    /// <c>= "symbol"</c> names another, with the scalars C has as they are — integers, floats,
    /// <c>bool</c> — and <c>void</c> as a return. Strings, pointers, structs and callbacks are the
    /// type table's; the checker refuses what no first-stage binding carries.
    /// </summary>
    private void CheckCExtern(FunctionDecl fn, ExternSpec spec, ModuleSymbol module)
    {
        if (spec.Symbol is { } symbol && !CIdentifier.IsMatch(symbol))
            _de.Report("LYR-SEM0099", Severity.Error, spec.Span, $"'{symbol}' is no C function's name");
        if (fn.Generics.Length > 0)
            _de.Report("LYR-SEM0099", Severity.Error, fn.Span,
                $"'{fn.Name}' is extern and cannot have type parameters — a C function is one signature");
        if (fn.Throws is not null)
            _de.Report("LYR-SEM0099", Severity.Error, fn.Throws.Span, $"'{fn.Name}' is a C function, and a C function throws nothing");
        // C's variadic arguments follow a named one: the callee finds them from it
        if (fn.CVariadic is { } dots && fn.Parameters.Length == 0)
            _de.Report("LYR-SEM0099", Severity.Error, dots,
                $"'{fn.Name}' takes C's variadic arguments, and they follow a parameter — declare the one before '...'");
        foreach (var p in fn.Parameters)
        {
            // A place (03 §2.3a) is an address of Lyric's, and C's addresses are 'Ptr's: no place
            // crosses. It was taken here once, and the lowering — which has no wire for it —
            // stopped the toolchain.
            if (p.IsPlace)
                _de.Report("LYR-SEM0099", Severity.Error, p.Span,
                    $"parameter '{p.Name}' of extern '{fn.Name}' takes a place ('&'), which does not cross into C — "
                    + "what C takes by address is a 'Ptr'");
            var type = ResolveType(p.Type, module.Members);
            if (CFault(type, CSite.Parameter, IsStdModule(module)) is { } fault)
                _de.Report("LYR-SEM0099", Severity.Error, p.Type.Span,
                    $"parameter '{p.Name}' of extern '{fn.Name}' has type '{TypeFacts.Display(type)}', which does not "
                    + $"cross into C — {fault}");
        }
        if (fn.ReturnType is { } ret)
        {
            var type = ResolveType(ret, module.Members);
            if (CFault(type, CSite.Return, IsStdModule(module)) is { } fault)
                _de.Report("LYR-SEM0099", Severity.Error, ret.Span,
                    $"extern '{fn.Name}' returns '{TypeFacts.Display(type)}', which does not come back from C — {fault}");
        }
    }

    /// <summary>Where a type stands at C's boundary: a C function's parameter or result, or a
    /// field of a <c>@Layout(C)</c> struct.</summary>
    private enum CSite { Parameter, Return, Field }

    /// <summary>
    /// What may cross into C, and where — the one table the checker, the lowering and the
    /// specification read: <c>null</c> where the type crosses, else why not. The integers and the
    /// floats, <c>bool</c> and <c>char</c> as they are; <c>void</c> as a result; <c>std.ffi</c>'s
    /// <c>Ptr&lt;T&gt;</c> and <c>CStr</c> as C's pointers, and their optionals as the null one,
    /// a field's too; a C function's pointer and its optional as a nullable pointer everywhere; a <c>@Layout(C)</c> struct
    /// by value; an enum with <c>@Layout</c> as its integer, beside a struct's fields; an inline
    /// array as a field. A <c>string</c> crosses where a <c>CStr</c> parameter takes it, as its
    /// bytes.
    /// <para>One row more for the standard library's own C functions, which are the runtime's
    /// (<paramref name="std"/>): an object of the runtime's — a <c>string</c>, an array, an object of
    /// a class, a coroutine, or the optional of one — crosses as the runtime's pointer to it, a
    /// parameter or a result. The runtime is the one C that knows those objects.</para>
    /// </summary>
    private string? CFault(LyrType type, CSite site, bool std = false)
    {
        const string table = "integers, floats, bool, char, a 'Ptr', a 'CStr' and a '@Layout(C)' struct do";
        if (std && site != CSite.Field && IsRuntimeObject(type is Optional { Inner: var held } ? held : type))
            return null;
        switch (type)
        {
            case { IsError: true }:
                return null;
            case PrimitiveType { Kind: PrimitiveKind.Void }:
                return site == CSite.Return ? null : "'void' is a result's, nothing else's";
            case PrimitiveType { Kind: PrimitiveKind.String }:
                return site == CSite.Parameter
                    ? "declare the parameter 'CStr' (std.ffi): a 'string' argument crosses into it as its bytes"
                    : "a string crosses into C as a 'CStr' (std.ffi), and C's text comes back as one";
            case PrimitiveType:
                return null;
            case GenericInstance g when IsFfiType(g.Definition, "Ptr"):
                return null;
            case NamedRef r when IsFfiType(r.Symbol, "CStr"):
                return null;
            // an optional pointer is its address, 0 for none: one word, a field's as well
            case Optional { Inner: var inner } when IsFfiPointer(inner):
                return null;
            case Optional { Inner: FnType { IsC: true } }:
                return null;
            case NamedRef { Symbol: { Kind: TypeSymbolKind.Struct } s }:
                return LayoutOf(s) == "C" ? null
                    : $"'{s.Name}' is laid out by the compiler; '@Layout(C)' lays it out as C does";
            case GenericInstance { Definition: { Kind: TypeSymbolKind.Struct } d }:
                return $"'{d.Name}' is generic, and '@Layout(C)' lays out one struct, not one per instance";
            case NamedRef { Symbol: { Kind: TypeSymbolKind.Enum } e }:
                if (LayoutOf(e) is null) return $"'{e.Name}' is laid out by the compiler; '@Layout(C)' or '@Layout(uint8)' makes it C's integer";
                return site == CSite.Field ? "an enum crosses as a parameter or a result; a C struct's enum field is its integer" : null;
            case NamedRef { Symbol: { Kind: TypeSymbolKind.Interface } iface }:
                if (LayoutOf(iface) != "C") return $"'{iface.Name}' is laid out by the compiler; '@Layout(C)' gives it a C vtable";
                return site == CSite.Field ? "an interface crosses as a parameter or a result; a C struct field holds a 'Ptr' or 'GcHandle'" : null;
            case InlineArrayOf ia when site == CSite.Field:
                return CFault(ia.Element, CSite.Field);
            // a C function's pointer is one word, wherever C holds it
            case FnType { IsC: true }:
                return null;
            case FnType:
                return "a Lyric function value holds its environment; C's function pointer is an 'extern \"C\" fn(…) -> T', "
                       + "which a function or a lambda that captures nothing becomes";
            default:
                return table;
        }
    }

    /// <summary>
    /// <c>extern "C" fn(int) -&gt; int</c>: a pointer to a C function, which C calls and which Lyric
    /// calls as C's. Its parameters and its result cross as a C function's do; it throws nothing
    /// and takes no place. The ABI is C's, the one boundary.
    /// </summary>
    private LyrType ResolveCFunctionType(FunctionType f, string abi, LyrType[] parameters, LyrType result)
    {
        if (abi != "C")
        {
            _de.Report("LYR-SEM0099", Severity.Error, f.AbiSpan, $"unknown ABI \"{abi}\" — this compiler binds \"C\"");
            return LyrType.Error;
        }
        if (f.Throws is { } thrown)
            _de.Report("LYR-SEM0099", Severity.Error, thrown.Span, "a C function throws nothing — its type has no 'throws'");
        if (f.Places.Contains(true))
            _de.Report("LYR-SEM0099", Severity.Error, f.Span,
                "a place does not cross into C — what C takes by address is a 'Ptr'");
        for (var i = 0; i < parameters.Length; i++)
            if (CFault(parameters[i], CSite.Parameter) is { } fault)
                _de.Report("LYR-SEM0099", Severity.Error, f.Parameters[i].Span,
                    $"a C function's parameter of type '{TypeFacts.Display(parameters[i])}' does not cross into C — {fault}");
        if (CFault(result, CSite.Return) is { } returned)
            _de.Report("LYR-SEM0099", Severity.Error, f.ReturnType.Span,
                $"a C function's result of type '{TypeFacts.Display(result)}' does not come back from C — {returned}");
        return new FnType(parameters, result) { IsC = true };
    }

    /// <summary>A module of the standard library, whose C functions are the runtime's.</summary>
    private static bool IsStdModule(ModuleSymbol module) => module.Path is ["std", ..];

    /// <summary>An object the runtime holds and knows: a <c>string</c>, an array, an object of a
    /// class, a coroutine — what std's C functions take and give as the runtime's pointer.</summary>
    private static bool IsRuntimeObject(LyrType type) => type is PrimitiveType { Kind: PrimitiveKind.String }
        or ArrayOf or CoroutineOf
        or NamedRef { Symbol.Kind: TypeSymbolKind.Class } or GenericInstance { Definition.Kind: TypeSymbolKind.Class };

    /// <summary>Is this <c>std.ffi</c>'s type of this name?</summary>
    private bool IsFfiType(TypeSymbol symbol, string name) =>
        _comp.FindModule(["std", "ffi"])?.Members.LookupLocal(name) is TypeSymbol ffi && ReferenceEquals(symbol, ffi);

    /// <summary>A <c>Ptr&lt;T&gt;</c> or a <c>CStr</c>: what C holds by address.</summary>
    private bool IsFfiPointer(LyrType type) =>
        type is GenericInstance g && IsFfiType(g.Definition, "Ptr") || type is NamedRef r && IsFfiType(r.Symbol, "CStr");

    /// <summary>The forms <c>@Layout</c> takes: C's own, or an enum's integer type.</summary>
    private static readonly string[] LayoutForms =
        ["C", "int8", "int16", "int32", "int64", "int", "uint8", "uint16", "uint32", "uint64", "uint"];

    /// <summary>What <c>@Layout</c> says of a type — <c>"C"</c> or an integer type — or <c>null</c>
    /// where it stands not, read off the declaration by its path: an unchecked declaration elsewhere
    /// answers too.</summary>
    private static string? LayoutOf(TypeSymbol type)
    {
        var attributes = type.Declaration switch
        {
            StructDecl s => s.Attributes,
            EnumDecl e => e.Attributes,
            ClassDecl c => c.Attributes,
            InterfaceDecl i => i.Attributes,
            _ => [],
        };
        return attributes.FirstOrDefault(a => a.Path is ["Layout"])?.Positional is IdentifierExpr { Name: var form }
               && LayoutForms.Contains(form) ? form : null;
    }

    /// <summary><c>@Layout(C)</c> and <c>@Layout(uint8)</c>: the form the attribute takes, a name
    /// as <c>@callerExpr</c>'s is.</summary>
    private void CheckLayoutForm(AttributeNode attribute)
    {
        if (attribute.Positional is IdentifierExpr { Name: var form } && LayoutForms.Contains(form) && attribute.Fields.Length == 0)
            return;
        _de.Report("LYR-SEM0099", Severity.Error, attribute.Span,
            "'@Layout' takes C's layout or an enum's integer type: '@Layout(C)', '@Layout(uint8)'");
    }

    /// <summary>
    /// A type that says <c>@Layout</c>: a struct's fields each cross as a field, in the order
    /// they are written; an enum has no payload, and its integer holds every variant. A class is
    /// an object and never C's; a generic type is one per instance.
    /// </summary>
    private void CheckLayout(TypeSymbol type)
    {
        var attribute = type.Declaration switch
        {
            StructDecl s => s.Attributes,
            EnumDecl e => e.Attributes,
            ClassDecl c => c.Attributes,
            InterfaceDecl i => i.Attributes,
            _ => [],
        };
        var layout = attribute.FirstOrDefault(a => a.Path is ["Layout"]);
        // a variant's integer is C's: only an enum C holds as one has it
        if ((layout is null || LayoutOf(type) is null) && type.Declaration is EnumDecl plain)
            foreach (var variant in plain.Variants)
                if (variant.Value is { } written)
                    _de.Report("LYR-SEM0099", Severity.Error, written.Span,
                        $"variant '{variant.Name}' is given an integer, which C holds for it — only an enum with '@Layout' is C's integer");
        if (layout is null || LayoutOf(type) is not { } form) return;
        if (type.Kind == TypeSymbolKind.Class)
        {
            _de.Report("LYR-SEM0099", Severity.Error, layout.Span,
                $"'{type.Name}' is a class, an object behind its header — '@Layout' lays out a struct, an enum, or an interface");
            return;
        }
        if (type.Generics.Length > 0)
        {
            _de.Report("LYR-SEM0099", Severity.Error, layout.Span,
                $"'{type.Name}' is generic — '@Layout' lays out one type, not one per instance");
            return;
        }
        if (type.Kind == TypeSymbolKind.Interface)
        {
            var ifaceDecl = (InterfaceDecl)type.Declaration!;
            if (form != "C")
                _de.Report("LYR-SEM0099", Severity.Error, layout.Span,
                    $"'@Layout({form})' makes an enum an integer — an interface is laid out as C's vtable, '@Layout(C)'");
            if (ifaceDecl.Interfaces.Length > 0)
                _de.Report("LYR-SEM0099", Severity.Error, layout.Span,
                    $"@Layout(C) interface '{type.Name}' cannot extend super-interfaces");
            if (ifaceDecl.Types.Length > 0)
                _de.Report("LYR-SEM0099", Severity.Error, layout.Span,
                    $"@Layout(C) interface '{type.Name}' cannot declare associated types");
            var seenMethods = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in ifaceDecl.Members)
            {
                if (member.IsPrivateHelper) continue;
                if (member.IsStatic)
                {
                    _de.Report("LYR-SEM0099", Severity.Error, member.NameSpan,
                        $"method '{member.Name}' of '@Layout(C)' interface '{type.Name}' cannot be static");
                    continue;
                }
                if (member.Generics.Length > 0)
                {
                    _de.Report("LYR-SEM0099", Severity.Error, member.NameSpan,
                        $"method '{member.Name}' of '@Layout(C)' interface '{type.Name}' cannot be generic");
                    continue;
                }
                if (member.Throws is not null)
                {
                    _de.Report("LYR-SEM0099", Severity.Error, member.Throws.Span,
                        $"method '{member.Name}' of '@Layout(C)' interface '{type.Name}' cannot declare 'throws'");
                }
                if (!seenMethods.Add(member.Name))
                {
                    _de.Report("LYR-SEM0099", Severity.Error, member.NameSpan,
                        $"method '{member.Name}' of '@Layout(C)' interface '{type.Name}' cannot be overloaded");
                }
                if (type.Members.LookupLocal(member.Name) is not FunctionSymbol fnSym) continue;
                foreach (var p in member.Parameters)
                {
                    if (p.IsPlace)
                        _de.Report("LYR-SEM0099", Severity.Error, p.Span,
                            $"parameter '{p.Name}' of '@Layout(C)' method '{member.Name}' cannot take '&'");
                    var pt = ResolveType(p.Type, type.Members);
                    if (CFault(pt, CSite.Parameter) is { } pFault)
                        _de.Report("LYR-SEM0099", Severity.Error, p.Type.Span,
                            $"parameter '{p.Name}' of '@Layout(C)' interface '{type.Name}.{member.Name}' has type '{TypeFacts.Display(pt)}', "
                            + $"which C does not hold — {pFault}");
                }
                var rt = member.ReturnType is { } retNode ? ResolveType(retNode, type.Members) : LyrType.Void;
                if (member.ReturnType is not null && CFault(rt, CSite.Return) is { } rFault)
                    _de.Report("LYR-SEM0099", Severity.Error, member.ReturnType.Span,
                        $"return type of '@Layout(C)' interface '{type.Name}.{member.Name}' is '{TypeFacts.Display(rt)}', "
                        + $"which C does not hold — {rFault}");
            }
            return;
        }
        if (type.Kind == TypeSymbolKind.Struct)
        {
            if (form != "C")
                _de.Report("LYR-SEM0099", Severity.Error, layout.Span,
                    $"'@Layout({form})' makes an enum an integer — a struct is laid out as C's, '@Layout(C)'");
            foreach (var field in (type.Declaration as StructDecl)!.Members.OfType<FieldDecl>())
            {
                if (type.Members.LookupLocal(field.Name) is not FieldSymbol fs) continue;
                var fieldType = FieldType(fs);
                if (CFault(fieldType, CSite.Field) is { } fault)
                    _de.Report("LYR-SEM0099", Severity.Error, field.Type.Span,
                        $"field '{field.Name}' of '@Layout(C)' struct '{type.Name}' has type '{TypeFacts.Display(fieldType)}', "
                        + $"which C does not hold — {fault}");
            }
            return;
        }
        var declared = (EnumDecl)type.Declaration!;
        foreach (var variant in declared.Variants)
            if (variant.TupleFields is { Length: > 0 } || variant.StructFields is { Length: > 0 })
                _de.Report("LYR-SEM0099", Severity.Error, variant.Span,
                    $"variant '{variant.Name}' carries a payload — an enum with '@Layout' is C's integer, one per variant");
        var (min, max) = IntegerRange(form);
        var values = LayoutValues(declared);
        var seen = new Dictionary<BigInteger, string>();
        for (var i = 0; i < values.Length; i++)
        {
            var variant = declared.Variants[i];
            var at = variant.Value?.Span ?? variant.NameSpan;
            if (values[i] is not { } value)
            {
                // where the value is not written, it follows one that could not be read: said there
                if (variant.Value is { } written)
                    _de.Report("LYR-SEM0099", Severity.Error, written.Span,
                        $"variant '{variant.Name}' is given no integer literal — C's integer for it is written as one: '4', '-1', '0x10'");
                continue;
            }
            if (value < min || value > max)
                _de.Report("LYR-SEM0099", Severity.Error, at,
                    variant.Value is null
                        ? $"variant '{variant.Name}' is {value}, one more than the variant before, and '{form}' holds {min} to {max}"
                        : $"variant '{variant.Name}' is {value}, and '{form}' holds {min} to {max}");
            else if (!seen.TryAdd(value, variant.Name))
                _de.Report("LYR-SEM0099", Severity.Error, at,
                    $"variant '{variant.Name}' is {value}, as '{seen[value]}' is — each variant is its own integer, so C's integer names one");
        }
    }

    /// <summary>The integers <c>@Layout(form)</c> holds: C's <c>int</c> for <c>C</c>.</summary>
    private static (BigInteger Min, BigInteger Max) IntegerRange(string form) => form switch
    {
        "int8" => (sbyte.MinValue, sbyte.MaxValue), "uint8" => (0, byte.MaxValue),
        "int16" => (short.MinValue, short.MaxValue), "uint16" => (0, ushort.MaxValue),
        "uint32" => (0, uint.MaxValue), "int" or "int64" => (long.MinValue, long.MaxValue),
        "uint" or "uint64" => (0, ulong.MaxValue),
        _ => (int.MinValue, int.MaxValue),
    };

    /// <summary>
    /// The integer C holds for each variant of an enum with <c>@Layout</c>, numbered as C numbers an
    /// enum's constants: the integer written after <c>=</c>, else one more than the variant before,
    /// the first 0. <c>null</c> where it is written as no integer literal, or follows one that is.
    /// </summary>
    internal static BigInteger?[] LayoutValues(EnumDecl declared)
    {
        var values = new BigInteger?[declared.Variants.Length];
        BigInteger? next = 0;
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = declared.Variants[i].Value is { } written ? IntegerOf(written) : next;
            next = values[i] + 1;
        }
        return values;
    }

    private static BigInteger? IntegerOf(Expr written) => written switch
    {
        IntLiteralExpr { Suffix: null } literal => literal.Value,
        UnaryExpr { Operator: UnaryOp.Neg, Operand: IntLiteralExpr { Suffix: null } literal } => -(BigInteger)literal.Value,
        _ => null,
    };

    /// <summary><c>@Export</c> and <c>@Export("c_name")</c>: a bare one, or the symbol as a string
    /// written out — the header and the linker read it before anything is computed.</summary>
    private void CheckExportForm(AttributeNode attribute)
    {
        if (attribute.Fields.Length == 0 && attribute.Positional is null or StringLiteralExpr) return;
        _de.Report("LYR-SEM0099", Severity.Error, attribute.Span,
            "'@Export' takes the C symbol as a string written out, '@Export(\"geo_area\")', or nothing for the function's own name");
    }

    /// <summary>The symbols the program exports, each with where it was claimed: two functions
    /// cannot both be one symbol.</summary>
    private readonly Dictionary<string, Span> _exportSymbols = new(StringComparer.Ordinal);

    /// <summary>
    /// <c>@Export("geo_area") pub fn area(…)</c>: a function C calls by a symbol. It has a body
    /// and one signature — <c>pub</c>, no type parameters, not <c>inline</c> —, and what it takes and
    /// gives crosses as for a C function the program calls (<see cref="CFault"/>), the other way:
    /// a <c>string</c> is no parameter here, C's text comes in as a <c>CStr</c>. It may throw; C
    /// then gets <c>LyrStatus</c>. Its declaration in C, and the types that declaration names, go
    /// into the header the library carries.
    /// </summary>
    private void CheckExport(FunctionDecl fn, AttributeNode export, ModuleSymbol module)
    {
        // a function is one export, however often a declaration is checked
        if (_result.Exports.Exists(e => ReferenceEquals(e.Function, fn))) return;
        var symbol = (export.Positional as StringLiteralExpr)?.Value ?? fn.Name;
        var faults = 0;
        void Refuse(Span span, string message)
        {
            _de.Report("LYR-SEM0099", Severity.Error, span, message);
            faults++;
        }
        if (!CIdentifier.IsMatch(symbol)) Refuse(export.Span, $"'{symbol}' is no C function's name");
        else if (symbol.StartsWith("lyr_", StringComparison.Ordinal) || symbol.StartsWith("LYR_", StringComparison.Ordinal))
            Refuse(export.Span, $"'{symbol}' begins as the runtime's own names do ('lyr_') — name the export otherwise");
        else if (_exportSymbols.TryGetValue(symbol, out var first) && first != export.Span)
            Refuse(export.Span, $"'{symbol}' is exported already by another function — one C symbol is one function");
        else _exportSymbols[symbol] = export.Span;
        if (fn.Body is null) Refuse(fn.NameSpan, $"'{fn.Name}' has no body to export — an export is a Lyric function C calls");
        if (!fn.IsPublic) Refuse(fn.NameSpan, $"'{fn.Name}' is exported, and an export is 'pub': C calls it from outside every module");
        if (fn.Generics.Length > 0) Refuse(fn.NameSpan, $"'{fn.Name}' is generic — an export is one signature, and C has no type arguments");
        if (fn.IsInline) Refuse(fn.NameSpan, $"'{fn.Name}' is 'inline', set in place at every call — an export is a function C calls");
        if (fn.IsMacro) Refuse(fn.NameSpan, $"'{fn.Name}' is a macro, which runs while the program compiles — C cannot call it");
        var parameters = new List<LyrType>();
        foreach (var p in fn.Parameters)
        {
            var type = ResolveType(p.Type, module.Members);
            parameters.Add(type);
            if (p.IsPlace)
                Refuse(p.Span, $"parameter '{p.Name}' of export '{fn.Name}' takes a place ('&'), which C cannot hand — what C hands by address is a 'Ptr'");
            else if (type is PrimitiveType { Kind: PrimitiveKind.String })
                Refuse(p.Type.Span, $"parameter '{p.Name}' of export '{fn.Name}' is a 'string', and C hands its text as a 'CStr' (std.ffi) — "
                                    + "declare it so, and 'toString()' copies it");
            else if (CFault(type, CSite.Parameter) is { } fault)
                Refuse(p.Type.Span, $"parameter '{p.Name}' of export '{fn.Name}' has type '{TypeFacts.Display(type)}', which C cannot hand — {fault}");
        }
        var result = fn.ReturnType is { } written ? ResolveType(written, module.Members) : LyrType.Void;
        if (fn.ReturnType is { } returned && CFault(result, CSite.Return) is { } resultFault)
            Refuse(returned.Span, $"export '{fn.Name}' returns '{TypeFacts.Display(result)}', which C cannot take — {resultFault}");
        if (faults > 0 || parameters.Concat([result]).Any(t => t.IsError)) return;

        // its declaration as C reads it: the parameters by their names, a throwing export's result
        // through the last one
        var names = fn.Parameters.Select(p => CHeaderName(p.Name)).ToList();
        var declared = parameters.Select((t, i) => CDeclarator(t, names[i])).ToList();
        string declaration;
        if (fn.Throws is not null)
        {
            if (result is not PrimitiveType { Kind: PrimitiveKind.Void }) declared.Add(CDeclarator(result, "*lyr_out"));
            declaration = $"LyrStatus {symbol}({(declared.Count == 0 ? "void" : string.Join(", ", declared))})";
        }
        else declaration = CDeclarator(result, $"{symbol}({(declared.Count == 0 ? "void" : string.Join(", ", declared))})");
        _result.Exports.Add(new CExport(fn, symbol, declaration));
    }

    /// <summary>C's keywords, which a parameter's name in the header is not.</summary>
    private static readonly HashSet<string> CKeywords =
    [
        "auto", "break", "case", "char", "const", "continue", "default", "do", "double", "else", "enum", "extern",
        "float", "for", "goto", "if", "inline", "int", "long", "register", "restrict", "return", "short", "signed",
        "sizeof", "static", "struct", "switch", "typedef", "union", "unsigned", "void", "volatile", "while",
        "bool", "true", "false",
    ];

    private static string CHeaderName(string name) => CKeywords.Contains(name) || name.StartsWith("lyr_", StringComparison.Ordinal) ? name + "_" : name;

    /// <summary>
    /// The C declaration of <paramref name="inner"/> — a name, a pointer to it, a function's head —
    /// of a type that crosses (<see cref="CFault"/>): C's integer of each width, <c>bool</c>, a
    /// <c>char</c> as its scalar value; a <c>Ptr&lt;T&gt;</c> as <c>T *</c> (<c>void *</c> where C
    /// has no name for <c>T</c>), a <c>CStr</c> as <c>const char *</c>, either's optional alike; a
    /// C function's pointer in C's form; a <c>@Layout</c> type by the name the header defines it
    /// under, its module's path and its own (<c>geo_Point</c>).
    /// </summary>
    private string CDeclarator(LyrType type, string inner)
    {
        string Named(string c) => inner.Length == 0 ? c : $"{c} {inner}";
        switch (type)
        {
            case PrimitiveType { Kind: var kind }:
                return Named(kind switch
                {
                    PrimitiveKind.Int => "int64_t", PrimitiveKind.Uint => "uint64_t",
                    PrimitiveKind.Int8 => "int8_t", PrimitiveKind.Int16 => "int16_t", PrimitiveKind.Int32 => "int32_t",
                    PrimitiveKind.Uint8 => "uint8_t", PrimitiveKind.Uint16 => "uint16_t", PrimitiveKind.Uint32 => "uint32_t",
                    PrimitiveKind.Float => "double", PrimitiveKind.Float32 => "float",
                    PrimitiveKind.Bool => "bool", PrimitiveKind.Char => "uint32_t",
                    _ => "void",
                });
            case Optional { Inner: var held }:
                return CDeclarator(held, inner);
            case GenericInstance g when IsFfiType(g.Definition, "Ptr"):
                var pointee = g.Arguments is [var target] && CFault(target, CSite.Field) is null && target is not FnType
                    ? target : LyrType.Void;
                return CDeclarator(pointee, "*" + inner);
            case NamedRef r when IsFfiType(r.Symbol, "CStr"):
                return Named("const char *").Replace("* ", "*");
            case FnType f:
                var parameters = f.Parameters.Length == 0 ? "void" : string.Join(", ", f.Parameters.Select(p => CDeclarator(p, "")));
                return CDeclarator(f.Return, $"(*{inner})({parameters})");
            case InlineArrayOf ia:
                return CDeclarator(ia.Element, $"{inner}[{ia.Length}]");
            case NamedRef { Symbol: var s }:
                return Named(CHeaderType(s));
            default:
                return Named("void");
        }
    }

    /// <summary>A <c>@Layout</c> type's name in the header, its definition added to the header's
    /// types — after every type its fields name, a type through a pointer only declared ahead.</summary>
    private string CHeaderType(TypeSymbol type)
    {
        var name = $"{string.Join('_', ModuleOfType(type))}_{type.Name}".TrimStart('_');
        // a struct whose fields are still being written — through a pointer to itself — by its tag
        if (!_headerTypes.Add(type))
            return type.Kind == TypeSymbolKind.Struct && !_headerTypesDone.Contains(type) ? $"struct {name}" : name;
        if (type.Kind == TypeSymbolKind.Enum && type.Declaration is EnumDecl declared)
        {
            var values = LayoutValues(declared);
            var constants = string.Join(", ", declared.Variants.Select((v, i) => $"{name}_{v.Name} = {values[i] ?? i}"));
            var definition = LayoutOf(type) == "C"
                ? $"typedef enum {name} {{ {constants} }} {name};"
                : $"typedef {CDeclarator(new PrimitiveType(LayoutKind(LayoutOf(type)!)), "")} {name};\nenum {{ {constants} }};";
            _result.CHeaderTypes.Add(definition);
            return name;
        }
        if (type.Kind == TypeSymbolKind.Interface && type.Declaration is InterfaceDecl idecl)
        {
            _result.CHeaderTypes.Add($"typedef struct {name} {name};");
            var slots = new List<string> { "    const void *desc;" };
            foreach (var member in idecl.Members)
            {
                if (member.IsPrivateHelper || member.IsStatic || member.Generics.Length > 0) continue;
                var mParams = new List<string> { $"{name} self" };
                foreach (var p in member.Parameters)
                    mParams.Add(CDeclarator(ResolveType(p.Type, type.Members), CHeaderName(p.Name)));
                var rType = member.ReturnType is { } retNode ? ResolveType(retNode, type.Members) : LyrType.Void;
                slots.Add($"    {CDeclarator(rType, $"(*{CHeaderName(member.Name)})({string.Join(", ", mParams)})")};");
            }
            _result.CHeaderTypes.Add(
                $"typedef struct {name}_vtable {{\n{string.Join('\n', slots)}\n}} {name}_vtable;\n"
                + $"struct {name} {{\n    void *data;\n    const {name}_vtable *vt;\n}};");
            _headerTypesDone.Add(type);
            return name;
        }
        var fields = new List<string>();
        foreach (var field in (type.Declaration as StructDecl)?.Members.OfType<FieldDecl>() ?? [])
            if (type.Members.LookupLocal(field.Name) is FieldSymbol fs)
                fields.Add($"    {CDeclarator(FieldType(fs), CHeaderName(field.Name))};");
        _result.CHeaderTypes.Add($"typedef struct {name} {{\n{string.Join('\n', fields)}\n}} {name};");
        _headerTypesDone.Add(type);
        return name;
    }

    private readonly HashSet<TypeSymbol> _headerTypes = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<TypeSymbol> _headerTypesDone = new(ReferenceEqualityComparer.Instance);

    private static PrimitiveKind LayoutKind(string form) => form switch
    {
        "int8" => PrimitiveKind.Int8, "int16" => PrimitiveKind.Int16, "int32" => PrimitiveKind.Int32,
        "uint8" => PrimitiveKind.Uint8, "uint16" => PrimitiveKind.Uint16, "uint32" => PrimitiveKind.Uint32,
        "uint" or "uint64" => PrimitiveKind.Uint,
        _ => PrimitiveKind.Int,
    };

    /// <summary>The path of the module that declares a type, by identity; empty where none does.</summary>
    private string[] ModuleOfType(TypeSymbol type)
    {
        foreach (var module in _comp.Modules)
            if (ReferenceEquals(module.Members.LookupLocal(type.Name), type))
                return module.Path;
        return [];
    }

    private static readonly System.Text.RegularExpressions.Regex CIdentifier = new("^[A-Za-z_][A-Za-z0-9_]*$");

    private void CheckMethods(string typeName, Decl[] members, ModuleSymbol module)
    {
        if (module.Members.LookupLocal(typeName) is not TypeSymbol ts) return;
        var isInterface = ts.Kind == TypeSymbolKind.Interface;
        // 'this' in an interface's body is the conformer, 'Self': a default is generic over
        // it and monomorphized per conformer — through a value of the interface, the
        // interface is the conformer.
        var thisType = isInterface && ts.SelfParam is { } selfParam ? new TypeParamType(selfParam) : SelfType(ts);
        // 'never' as a parameter's default stands where
        // the bound is 'Error': 'MapIter<I, U>' is 'MapIter<I, U, never>'.
        foreach (var generic in ts.Generics)
            if (generic.Declaration is GenericParam { Default: { } fallback }
                && ResolveType(fallback, DeclarationScope(ts)) is NeverType)
                CheckNeverArgument(generic, fallback.Span);
        foreach (var m in members)
        {
            // Member attributes (2.1): the list parses on struct/class members; only the
            // row-less '@Deprecated' passes (the Member target above). Interface members carry
            // one since 2.15, under the same restriction and through this same path.
            var memberAttributes = m switch
            {
                FunctionDecl mf => mf.Attributes,
                StaticBindingDecl msb => msb.Attributes,
                FieldDecl mfd => mfd.Attributes,
                _ => [],
            };
            CheckAttributes(memberAttributes, m switch
                {
                    FunctionDecl => AttributeSite.Method,
                    StaticBindingDecl => AttributeSite.StaticLet,
                    _ => AttributeSite.Field,
                },
                targetIsGeneric: ts.Generics.Length > 0, ts.Members, "a member");

            // Typed and checked with the module's bindings (ComputeGlobals).
            if (m is StaticBindingDecl) continue;

            // A field default is an EXPRESSION and has to be checked like any other. Without this
            // visit its type never reaches the side table, the lowering reads an ErrorType at the
            // construction site (LowerObjectInit) and fails with "ir: type not lowerable: <error>".
            //
            // It only shows when an initializer OMITS the field: 'K { v = 9 }' never evaluates the
            // default, 'K { }' does.
            //
            // The field's type is the context: a literal adapts to it and '.Red' reads the enum
            // from it, as at every other coercion site.
            //
            // With the type's PARAMETERS in scope: 'items: List<T> =
            // List<T>.new()'. The parameters alone — the type's members are no part of a
            // default's scope: it has no 'this' and names a static through the type.
            if (m is FieldDecl field)
            {
                var defaults = module.Members;
                if (ts.Generics.Length > 0)
                {
                    defaults = new SymbolTable(module.Members);
                    foreach (var parameter in ts.Generics) defaults.TryDeclare(parameter);
                }
                var fieldType = ResolveType(field.Type, defaults);
                // A constraint written for a field's value is said here, once; its reads take it as no type (FieldType).
                if (ValueTypeAt(fieldType, field.Type.Span).IsError) fieldType = LyrType.Error;
                if (field.Default is not null)
                    CheckAssignable(field.Default, CheckExpr(field.Default, defaults, fieldType),
                        fieldType, field.Default.Span);
                continue;
            }

            if (m is not FunctionDecl fn) continue;
            if (!isInterface) RequireBody(fn, module);

            // A GENERIC interface member gets no table slot — a slot holds one function and this is
            // one per instantiation. Abstract, every conformer writes it and a constraint reaches it
            // by monomorphization, the interface no value type; as a default it is complete
            // in itself and may not be overridden (below).

            CheckMemberModifiers(fn);

            // A static member has no receiver, so 'this' is not bound there; CheckExpr reports it as
            // LYR-SEM0008.
            var savedIface = _metaIface;
            _metaIface = isInterface ? ts : null;
            CheckFunction(fn, ts.Members, fn.IsStatic ? null : thisType);
            _metaIface = savedIface;
        }
    }

    /// <summary>
    /// <c>static mut fn</c> is an error: <c>mut</c> speaks about the receiver, and a static member
    /// has none.
    ///
    /// <para><c>mut</c> on a class method stays allowed. It enforces nothing there — a reference is
    /// mutable through every binding anyway — but it is a readability convention, and interfaces
    /// declare <c>mut fn</c> that implementing classes have to satisfy.</para>
    /// </summary>
    private void CheckMemberModifiers(FunctionDecl fn)
    {
        if (fn.IsStatic && fn.IsMut)
            _de.Report("LYR-SEM0054", Severity.Error, fn.Span,
                $"'{fn.Name}' is static and cannot be 'mut' — a static member has no receiver");
    }

    /// <summary>A <c>static let</c> constant. Its initializer is checked in the scope it stands in —
    /// the type's, a block's — but without <c>this</c>: there is no instance it could refer to.</summary>
    /// <param name="perInstance">The constant of a generic type or of a generic block: one per
    /// instance, folded where it is read — so its
    /// initializer is a constant, <see cref="CheckConstantInitializer"/>.</param>
    private void CheckStaticBinding(StaticBindingDecl sb, SymbolTable scope, bool perInstance = false)
    {
        var outerThis = _currentThis;
        _currentThis = null;

        var declared = sb.Binding.Type is { } t ? ResolveType(t, scope) : null;

        // As with a module 'let': inside an initializer a global that has not been computed yet is an
        // error, not an unknown type.
        _inGlobalInitializer = true;
        var quiet = _de.ErrorCount;
        var init = sb.Binding.Initializer is { } e ? CheckExpr(e, scope, declared) : null;
        quiet = _de.ErrorCount - quiet;
        _inGlobalInitializer = false;

        if (declared is null && init is null)
            _de.Report("LYR-SEM0010", Severity.Error, sb.Span,
                $"'{sb.Binding.Name}' needs a type or an initializer");
        // The same rule as a local binding (§7.1): 'null' and '[]' fix no type on their own.
        else if (declared is null && quiet == 0 && Unfixed(init) is { } nothing)
        {
            _de.Report("LYR-SEM0010", Severity.Error, sb.Span,
                $"'{sb.Binding.Name}' needs a type — '{nothing}' fixes none on its own");
            init = LyrType.Error;
        }
        else if (declared is not null && init is not null)
            CheckAssignable(sb.Binding.Initializer!, init, declared, sb.Span);

        if (scope.LookupLocal(sb.Binding.Name) is GlobalSymbol gs)
        {
            _globals[gs] = declared ?? init ?? LyrType.Error;
            _result.BindGlobal(gs, _globals[gs]);   // for the lowering
            if (perInstance && sb.Binding.Initializer is { } folded && quiet == 0) CheckConstantInitializer(gs, sb, folded);
        }

        _currentThis = outerThis;
    }

    /// <summary>The constants of generic types and blocks, with their initializers: what a read
    /// folds, and what <see cref="NamesItself"/> follows.</summary>
    private readonly Dictionary<GlobalSymbol, Expr> _foldedConstants = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The initializer of a constant that is one per instance. It is
    /// folded where the constant is read — nothing runs for it before the entry, and no order
    /// among the instances of a program is asked, which only a compilation that has found them
    /// all could give. So it is a CONSTANT: a literal, <c>null</c>, an empty literal, another
    /// constant (<c>T.zero</c> under a constraint too), a unit variant, a struct initializer of
    /// these. What would run is refused with what it is and the way out (<c>LYR-SEM0169</c>).
    /// Richer initializers come with <c>comptime</c>.
    /// </summary>
    private void CheckConstantInitializer(GlobalSymbol constant, StaticBindingDecl sb, Expr initializer)
    {
        _foldedConstants[constant] = initializer;
        if (NotConstant(initializer) is { } found)
        {
            _de.Report("LYR-SEM0169", Severity.Error, found.At,
                $"'{sb.Binding.Name}' is a constant of a generic type — one per instance, folded where it is read, so its "
                + $"value is a constant: a literal, 'null', an empty literal, another constant, a struct of these — and "
                + $"this is {found.What}; write a 'static fn {sb.Binding.Name}()' for a value that is computed");
            return;
        }
        if (NamesItself(constant, initializer, new HashSet<GlobalSymbol>(ReferenceEqualityComparer.Instance)))
            _de.Report("LYR-SEM0169", Severity.Error, initializer.Span,
                $"'{sb.Binding.Name}' is a constant of a generic type, folded where it is read — and its value names "
                + $"'{sb.Binding.Name}' itself, directly or through another constant");
    }

    /// <summary>Why an expression is no constant initializer (<see cref="CheckConstantInitializer"/>),
    /// and where; <c>null</c> for one that is.</summary>
    private (string What, Span At)? NotConstant(Expr e)
    {
        switch (e)
        {
            case IntLiteralExpr or FloatLiteralExpr or BoolLiteralExpr or CharLiteralExpr or StringLiteralExpr or NullLiteralExpr:
            case UnaryExpr { Operator: UnaryOp.Neg, Operand: IntLiteralExpr or FloatLiteralExpr }:
            case ArrayLitExpr { Elements.Length: 0 }:
                return null;
            case ArrayLitExpr:
                return ("an array with elements", e.Span);
            case IdentifierExpr or MemberExpr or ImplicitMemberExpr or TypePathExpr:
                return _result.RefOf(e) switch
                {
                    GlobalSymbol { Declaration: StaticBindingDecl } => null,
                    EnumVariantSymbol { Declaration: EnumVariant { TupleFields: null, StructFields: null } } => null,
                    GlobalSymbol module => ($"the module's binding '{module.Name}', which is filled when the program starts", e.Span),
                    _ => ("a value that is read when the program runs", e.Span),
                };
            case StructInitExpr init:
            {
                var built = _result.TypeOf(init);
                if (TypeFacts.KindOf(built) is not TypeSymbolKind.Struct)
                    return (TypeFacts.SymbolOf(built) is { Kind: TypeSymbolKind.Class } made
                        ? $"an object of the class '{made.Name}', which is made when the program runs and has an identity"
                        : "an initializer of no struct", e.Span);
                foreach (var field in init.Fields)
                    if (NotConstant(field.Value) is { } inside) return inside;
                // A field the initializer leaves out takes its default, which is an expression too.
                if (TypeFacts.SymbolOf(built)?.Declaration is StructDecl declared)
                    foreach (var member in declared.Members)
                        if (member is FieldDecl { Default: { } standing } omitted
                            && !init.Fields.Any(f => f.Name == omitted.Name) && NotConstant(standing) is not null)
                            return ($"a struct whose field '{omitted.Name}' takes a default that is none", e.Span);
                return null;
            }
            case CallExpr:
                return ("a call", e.Span);
            case BinaryExpr or UnaryExpr or PostfixExpr or CastExpr:
                return ("an operation", e.Span);
            case InterpolatedStringExpr:
                return ("a string that is put together when the program runs", e.Span);
            default:
                return ("an expression that is evaluated when the program runs", e.Span);
        }
    }

    /// <summary>Whether the value of a folded constant names the constant again — itself, or
    /// through the other folded constants it reads. Folding it would not end.</summary>
    private bool NamesItself(GlobalSymbol start, Expr e, HashSet<GlobalSymbol> seen)
    {
        if (e is IdentifierExpr or MemberExpr or ImplicitMemberExpr or TypePathExpr && _result.RefOf(e) is GlobalSymbol read)
        {
            if (ReferenceEquals(read, start)) return true;
            if (_foldedConstants.TryGetValue(read, out var other) && seen.Add(read) && NamesItself(start, other, seen)) return true;
        }
        if (e is StructInitExpr init)
            foreach (var field in init.Fields)
                if (NamesItself(start, field.Value, seen)) return true;
        return false;
    }

    /// <summary>An interface's constant (05 §7 rule 2): a declaration — a type, read with
    /// <c>Self</c> as the conformer — that every conforming type answers with a <c>static let</c>
    /// of its own. A value here would be nobody's.</summary>
    private void CheckInterfaceStatic(StaticBindingDecl sb, TypeSymbol iface)
    {
        if (sb.Binding.Initializer is not null)
            _de.Report("LYR-SEM0127", Severity.Error, sb.Span,
                $"'{sb.Binding.Name}' is a static member of an interface and declares only — every conforming "
                + $"type answers it with a 'static let' of its own, reached as 'T.{sb.Binding.Name}'; drop the value");
        var type = sb.Binding.Type is { } written
            ? ResolveType(written, iface.Members)
            : Report(sb.Span, "LYR-SEM0010", $"'{sb.Binding.Name}' needs a type — the one its conformers answer with");
        if (iface.Members.LookupLocal(sb.Binding.Name) is GlobalSymbol gs)
        {
            _globals[gs] = type;
            _result.BindGlobal(gs, type);
        }
    }

    /// <summary>A block's constant (05 §6 rule 2): the type's, checked as one in its body is. A
    /// generic block's is one per instance of the block's parameters — it
    /// was refused, undecided (<c>LYR-SEM0159</c>).</summary>
    private void CheckBlockStatic(StaticBindingDecl sb, ExtensionBlock block) =>
        CheckStaticBinding(sb, block.MethodScope, perInstance: block.Decl.Generics.Length > 0);

    /// <summary>A constant's type, as its declaration's check settled it.</summary>
    private LyrType GlobalTypeOf(GlobalSymbol constant) =>
        _globals.TryGetValue(constant, out var type) ? type : _result.TypeOfGlobal(constant);

    /// <summary>The constant of this name a type holds — in its body, or added by a block
    /// (05 §6 rule 2); a generic block holds none. <paramref name="seen"/> asks the blocks the
    /// current module sees, the way a member lookup does; a conformance asks all of them.</summary>
    private GlobalSymbol? StaticOf(TypeSymbol type, string name, bool seen = false)
    {
        if (type.Members.LookupLocal(name) is GlobalSymbol own) return own;
        foreach (var block in _comp.Extensions.Blocks)
        {
            if (!ReferenceEquals(block.Target, type) || block.Decl.Generics.Length > 0) continue;
            if (seen && !Reaches(block)) continue;
            if (block.MethodScope.LookupLocal(name) is GlobalSymbol added) return added;
        }
        return null;
    }

    /// <summary>The constant of this name a GENERIC block the current module sees adds to a type
    /// (one per instance of the block's parameters), with the block.</summary>
    private (ExtensionBlock Block, GlobalSymbol Constant)? GenericBlockStatic(TypeSymbol type, string name)
    {
        foreach (var block in _comp.Extensions.Blocks)
        {
            if (!ReferenceEquals(block.Target, type) || block.Decl.Generics.Length == 0) continue;
            if (!Reaches(block)) continue;
            if (block.MethodScope.LookupLocal(name) is GlobalSymbol added) return (block, added);
        }
        return null;
    }

    /// <summary>
    /// One constant of a name per type (05 §6 rule 2, as for functions): a block's
    /// may not repeat one the type's body or another block declares, nor a member of another
    /// kind — <c>T.name</c> would have two answers (<c>LYR-SEM0121</c>).
    /// </summary>
    private void CheckStaticSets()
    {
        var all = _comp.Extensions.Blocks;
        for (var i = _comp.CachedExtensionCount; i < all.Count; i++)
        {
            if (all[i].Target is not { } target) continue;
            foreach (var sb in all[i].Decl.Statics)
            {
                // The type's own member of the name, a method of another block, or a constant an
                // earlier block declares: 'T.name' would have two answers.
                var name = sb.Binding.Name;
                Span? other = target.Members.LookupLocal(name) is { } member ? member.Declaration?.Span ?? default : null;
                for (var j = 0; j < all.Count && other is null; j++)
                    if (j != i && ReferenceEquals(all[j].Target, target)
                        && all[j].MethodScope.LookupLocal(name) is { } clash && (clash is not GlobalSymbol || j < i))
                        other = clash.Declaration?.Span ?? default;
                if (other is { } where)
                    _de.Report("LYR-SEM0121", Severity.Error, sb.Span,
                        $"'{name}' is a member of '{target.Name}' already, and a type holds one member of a name — rename the constant",
                        new DiagnosticNote(where, $"'{name}' is declared here"));
            }
        }
    }

    private void CheckEnumMethods(EnumDecl e, ModuleSymbol module)
    {
        if (module.Members.LookupLocal(e.Name) is not TypeSymbol ts) return;
        var thisType = SelfType(ts);
        foreach (var fn in e.Methods)
        {
            CheckAttributes(fn.Attributes, AttributeSite.Method,
                targetIsGeneric: ts.Generics.Length > 0, ts.Members, "a member");
            CheckFunction(fn, ts.Members, thisType);
        }
        // Typed and checked with the module's bindings, as a struct's are; their attributes here.
        foreach (var sb in e.Statics)
            CheckAttributes(sb.Attributes, AttributeSite.StaticLet,
                targetIsGeneric: ts.Generics.Length > 0, ts.Members, "a member");
    }

    // `this` inside a method: for a generic type the self-instance Stack<T>, with the type parameters
    // as arguments; otherwise plainly the reference.
    /// <summary>The type a built-in symbol stands for: a scalar by its name, or the view of a
    /// string's bytes — the one built-in without parameters that is no scalar.</summary>
    private static LyrType? BuiltinType(TypeSymbol builtin) =>
        builtin.Name == "StringView" ? LyrType.StringView : TypeFacts.FromBuiltinName(builtin.Name);

    private static LyrType SelfType(TypeSymbol ts) =>
        // A builtin's 'Self' is the primitive ('extend int :: [Equatable]'): its symbol stands
        // in no type, the scalar does.
        ts.Kind == TypeSymbolKind.Builtin && BuiltinType(ts) is { } primitive ? primitive
        : ts.Generics.Length == 0
            ? new NamedRef(ts)
            : new GenericInstance(ts, Array.ConvertAll(ts.Generics, g => (LyrType)new TypeParamType(g)));

    /// <summary>
    /// The implicit synthesis — the <c>Debug</c> every type gets where it can —
    /// is checked MUTED before any body can bind to it, and a block whose body does
    /// not check is withdrawn: the type then has no <c>debug()</c>, as a type with an interface
    /// or a function among its fields has none to give, and nobody is told, because nobody
    /// asked. To a fixpoint, since one type's rendering reads another's.
    /// </summary>
    private void ProbeImplicitBlocks()
    {
        // A type that writes its Debug in a block has written one (05 §14 rule 7): the implicit
        // one stands back — std's containers write theirs under a constraint.
        var cachedCount = _comp.CachedExtensionCount;
        if (_debug is { } debug)
            foreach (var block in _comp.Extensions.Blocks.Skip(cachedCount).Where(b => b.IsImplicit && b.Target is not null).ToArray())
                if (_comp.Extensions.Blocks.Any(other => !other.IsImplicit && ReferenceEquals(other.Target, block.Target)
                        && other.Decl.Interfaces.Any(node => ReferenceEquals(Conformance.InterfaceOf(node, _binding), debug))))
                    _comp.Extensions.Withdraw(block);

        bool withdrew;
        do
        {
            withdrew = false;
            foreach (var block in _comp.Extensions.Blocks.Skip(cachedCount).Where(b => b.IsImplicit && b.Target is not null).ToArray())
            {
                _currentModule = block.Module;
                int errors;
                using (var probe = _de.Probe())
                {
                    CheckBlockBodies(block);
                    errors = probe.Errors;
                }
                if (errors == 0) continue;
                _comp.Extensions.Withdraw(block);
                withdrew = true;
            }
        } while (withdrew);
        _currentModule = null;
    }

    /// <summary>The body check of a block's methods: the outer scope is the block's method scope,
    /// which carries cross-calls and the method generics; <c>this</c> is the target type — the
    /// primitive for builtins, the reference otherwise, the instance with the block's own
    /// parameters for <c>List&lt;T&gt;</c> and <c>Slice&lt;T&gt;</c>.</summary>
    private void CheckBlockBodies(ExtensionBlock block)
    {
        var thisType = block.Decl.Target is NamedType { TypeArguments.Length: > 0 }
            ? BlockTargetType(block)
            : block.Target!.Kind == TypeSymbolKind.Builtin
                ? BuiltinType(block.Target)
                : new NamedRef(block.Target);
        foreach (var fn in block.Decl.Methods)
        {
            CheckAttributes(fn.Attributes, AttributeSite.Method,
                targetIsGeneric: false, block.MethodScope, "a member");
            CheckFunction(fn, block.MethodScope, thisType);
        }
    }

    // extend blocks: check the bodies, the orphan rule and interface conformance. Runs after all
    // types, so member lookup goes through the complete registry.
    private void CheckExtensionBlocks()
    {
        var blocks = _comp.Extensions.Blocks;
        for (var i = _comp.CachedExtensionCount; i < blocks.Count; i++)
        {
            var block = blocks[i];
            _currentModule = block.Module;
            CheckConformanceWords(block);
            CheckBlockParameters(block);

            if (block.IsConstructorTarget)
            {
                // An inline array is no target. Its members are
                // the three it has built in and, where it lies in the heap, a view's — so a
                // block on 'Slice<T>' is the block that reaches it. One on 'T[4]' was taken and
                // added nothing: its member was "no member" at every call. The one exception is
                // the compiler's own: 'Equatable' and 'Hashable' per written length.
                if (block.Decl.Target is ArrayType { Length: not null } && !_comp.InlineArrayBlocks.Contains(block.Decl))
                {
                    _de.Report("LYR-SEM0047", Severity.Error, block.Decl.Target.Span,
                        $"an extend block does not target an inline array, '{TypeFacts.Display(BlockTargetType(block))}' — it has "
                        + "'length()', 'isEmpty()' and 'toArray()', and where it lies in the heap the members of a view: "
                        + "write the block on 'Slice<T>'");
                    continue;
                }

                // A built-in constructor as the target: 'this' is the shape at the
                // block's parameters, and a conformance it names is checked there (05 §13 rule 6).
                CheckBlockConformance(block);
                foreach (var fn in block.Decl.Methods)
                {
                    CheckAttributes(fn.Attributes, AttributeSite.Method, targetIsGeneric: false, block.MethodScope, "a member");
                    CheckFunction(fn, block.MethodScope, BlockTargetType(block));
                }
                continue;
            }

            if (block.IsBlanketTarget)
            {
                // A blanket block: its members reach every type its constraints admit,
                // 'this' the parameter; a conformance it names, every such type (05 §13 rule 8).
                CheckBlockConformance(block);
                foreach (var fn in block.Decl.Methods)
                {
                    CheckAttributes(fn.Attributes, AttributeSite.Method, targetIsGeneric: false, block.MethodScope, "a member");
                    CheckFunction(fn, block.MethodScope, BlockTargetType(block));
                }
                continue;
            }

            if (block.Target is null)
            {
                // An unresolvable target, where RES0002 was already reported, against a resolved but
                // non-extendable one — a function type, an alias. Only the latter reports SEM0047.
                if (block.Decl.Target is not NamedType || _binding.Resolve(block.Decl.Target) is not (null or ErrorSymbol))
                    _de.Report("LYR-SEM0047", Severity.Error, block.Decl.Target.Span,
                        "an extend target is a named type, plain or an instance, or a built-in constructor — an array, an optional, a tuple, a function type");
                continue; // without a target there is no useful body check
            }

            // The arguments the block writes itself meet the type's bounds like any written
            // instance; a target that does not stands without a body check or a conformance, which
            // would only repeat the one refusal at every use of the type.
            if (!block.IsImplicit && !WrittenTargetMeetsBounds(block)) continue;

            // An interface is extended through the generic form only: 'extend Walker
            // { … }' would be a second spelling of 'extend<T :: [Walker]> T { … }', and a
            // conformance of an interface to an interface has no meaning either.
            if (block.Target.Kind == TypeSymbolKind.Interface)
            {
                _de.Report("LYR-SEM0124", Severity.Error, block.Decl.Target.Span,
                    $"'{block.Target.Name}' is an interface, which an extend block does not extend — "
                    + $"write the generic form, 'extend<T :: [{block.Target.Name}]> T {{ … }}'");
                continue;
            }

            // Body check — an implicit block's was probed already, and what survived checks.
            if (!block.IsImplicit) CheckBlockBodies(block);

            // No orphan rule: coherence is checked whole-program, and an extend may
            // stand in any module.
            CheckTypeConformance(block.Target, block.Decl.Interfaces, block.Module, block.Target.Name,
                self: block.Decl.Target is NamedType { TypeArguments.Length: > 0 } ? BlockTargetType(block) : null,
                from: block);
        }
        CheckCoherence();
    }

    /// <summary>
    /// A conformance is global: visible wherever its type and its
    /// interface are, its methods with it — no word narrows it, on the block or on a method in it
    /// (<c>LYR-SEM0150</c>). Two package-private <c>Hashable</c> conformances would be two hash
    /// functions for one <c>Set&lt;Foo&gt;</c>. An inherent block's word is its methods' default and
    /// stays.
    /// </summary>
    private void CheckConformanceWords(ExtensionBlock block)
    {
        if (block.Decl.Interfaces.Length == 0) return;
        if (block.Decl.Visibility != VisibilityWord.None)
        {
            var start = block.Decl.Span.Start;
            _de.Report("LYR-SEM0150", Severity.Error,
                new Span(block.Decl.Span.File, start, start + Word(block.Decl.Visibility).Length),
                $"a conformance is as visible as its type and its interface — '{Word(block.Decl.Visibility)}' narrows nothing here; drop it");
        }
        foreach (var fn in block.Decl.Methods)
            if (fn.Visibility != VisibilityWord.None)
                _de.Report("LYR-SEM0150", Severity.Error, fn.NameSpan,
                    $"'{Word(fn.Visibility)}' on '{fn.Name}' — a conformance's methods are as visible as the conformance; drop it");
    }

    private static string Word(VisibilityWord word) => word switch
    {
        VisibilityWord.Pub => "pub",
        VisibilityWord.Internal => "internal",
        VisibilityWord.Private => "private",
        _ => "",
    };

    /// <summary>
    /// Coherence: one conformance per type instance and interface instance in the
    /// whole program. A block that could meet another conformance on one instance — the type's
    /// own declaration, another block, a generic block beside a concrete one — is refused where
    /// it stands (<c>LYR-SEM0133</c>); no specialization.
    /// </summary>
    private void CheckCoherence()
    {
        // Per SITE — a type's own list, one block — the interfaces written DIRECTLY: a parent
        // written out beside its child is one conformance (§1.3), and what a chain reaches is
        // not written twice by being reached twice. Across sites the same direct interface on
        // overlapping instances is the duplicate.
        var seen = new List<(int Site, TypeSymbol Target, LyrType Instance, LyrType Iface, Span At, bool IsCached)>();
        var site = 0;
        void Note(TypeSymbol target, LyrType instance, TypeNode node, LyrType self, SymbolTable scope, bool isCached)
        {
            if (Conformance.InterfaceOf(node, _binding) is not { } iface) return;
            var ifaceInstance = Substitute(ResolveType(node, scope), SelfMap(iface, self));
            if (!isCached)
            {
                foreach (var (priorSite, priorTarget, priorInstance, priorIface, priorAt, _) in seen)
                    if (priorSite != site && ReferenceEquals(priorTarget, target) && TypeFacts.Overlaps(priorInstance, instance)
                        && TypeFacts.Overlaps(priorIface, ifaceInstance))
                    {
                        _de.Report(new Diagnostic("LYR-SEM0133", Severity.Error, NodeSpan(node),
                            $"'{TypeFacts.Display(instance)}' conforms to '{TypeFacts.Display(ifaceInstance)}' twice — one conformance per type and interface, whole-program; no specialization")
                        {
                            Labels = priorAt.File.IsValid ? [new LabeledSpan(priorAt, "previous conformance here")] : null,
                        });
                        break;
                    }
            }
            seen.Add((site, target, instance, ifaceInstance, NodeSpan(node), isCached));
        }
        foreach (var module in _comp.Modules)
        {
            var isCached = _comp.IsCached(module);
            _currentModule = module;
            foreach (var symbol in module.Members.Symbols)
                if (symbol is TypeSymbol { Kind: TypeSymbolKind.Class or TypeSymbolKind.Struct or TypeSymbolKind.Enum } ts && DeclaredInModule(ts, module))
                {
                    site++;
                    foreach (var node in DeclaredInterfaceNodes(ts))
                        Note(ts, SelfType(ts), node, SelfType(ts), DeclarationScope(ts), isCached);
                }
        }
        var blocks = _comp.Extensions.Blocks;
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            // A view's block is a shape's, compared below with the others.
            if (block.Target is not { } target || block.Decl.Interfaces.Length == 0 || IsShapeBlock(block)) continue;
            var isCached = i < _comp.CachedExtensionCount;
            _currentModule = block.Module;
            site++;
            var instance = block.Decl.Target is NamedType { TypeArguments.Length: > 0 } ? BlockTargetType(block) : SelfType(target);
            foreach (var node in block.Decl.Interfaces)
                Note(target, instance, node, instance, block.MethodScope, isCached);
        }

        // The blocks no target symbol stands for (05 §13 rules 6, 8) implement every interface of
        // their chains with methods of their own, so two of them meeting on one type are two
        // implementations, and the lowering asks for one by the interface alone: compared over
        // the chains, by interface rather than instance. A blanket block excludes a type's own
        // conformance and a shape's block where it reaches the type or the shape, another
        // blanket block anywhere, even where no type could meet both; a shape's block, another
        // block on an overlapping shape.
        var blockSites = new List<(ExtensionBlock Block, LyrType Target, List<(TypeSymbol Iface, Span At)> Chain, bool IsCached)>();
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (block.Decl.Interfaces.Length == 0 || !(block.IsBlanketTarget || IsShapeBlock(block))) continue;
            var isCached = i < _comp.CachedExtensionCount;
            _currentModule = block.Module;
            var target = BlockTargetType(block);
            var chain = new List<(TypeSymbol Iface, Span At)>();
            foreach (var node in block.Decl.Interfaces)
            {
                if (Conformance.InterfaceOf(node, _binding) is not { } iface) continue;
                var nodeSpan = NodeSpan(node);
                var beside = ParentsGivenBeside(block);
                var reached = Conformance.WithParents(iface, _binding).Where(r => !beside.Contains(r)).ToList();
                TypeSymbol? SharedWith(IEnumerable<TypeSymbol> other) =>
                    other.FirstOrDefault(p => reached.Any(r => ReferenceEquals(r, p)));
                string? clash = null;
                Span priorClashAt = default;
                // Said at the type's own conformance, the one the blanket excludes (rule 8): a
                // blanket of the library cannot be changed where it stands, the program's can.
                var excluded = false;
                if (block.IsBlanketTarget)
                    foreach (var (_, _, instance, priorIface, priorAt, priorCached) in seen)
                    {
                        if (isCached && priorCached) continue;
                        if (TypeFacts.SymbolOf(priorIface) is { } written
                            && SharedWith(Conformance.WithParents(written, _binding)) is { } shared
                            && ReachesInTheProgram(block, instance, priorIface))
                        {
                            _de.Report(new Diagnostic("LYR-SEM0133", Severity.Error, priorAt,
                                $"'{TypeFacts.Display(instance)}' conforms to '{TypeFacts.Display(priorIface)}' on its own, and a blanket block "
                                + $"gives '{shared.Name}' to every type its constraints admit, this one included — one conformance per type "
                                + "and interface, whole-program; no specialization")
                            {
                                Labels = nodeSpan.File.IsValid ? [new LabeledSpan(nodeSpan, "the blanket block's conformance")] : null,
                            });
                            excluded = true;
                        }
                    }
                // The shared interface first: it is a lookup, and two blocks of the library rarely
                // share one, where whether they meet is a substitution of the one into the other —
                // asked of every pair first, it was a tenth of every analysis.
                if (!isCached && clash is null && !excluded)
                    foreach (var (prior, priorTarget, priorChain, _) in blockSites)
                    {
                        var hit = priorChain.FirstOrDefault(p => reached.Any(r => ReferenceEquals(r, p.Iface)));
                        if (hit.Iface is { } shared && Meets(block, target, prior, priorTarget))
                        {
                            clash = $"another block gives '{shared.Name}' to '{TypeFacts.Display(priorTarget)}'";
                            priorClashAt = hit.At;
                            break;
                        }
                    }
                if (clash is not null)
                    _de.Report(new Diagnostic("LYR-SEM0133", Severity.Error, nodeSpan,
                        $"{clash} — one conformance per type and interface, whole-program; no specialization")
                    {
                        Labels = priorClashAt.File.IsValid ? [new LabeledSpan(priorClashAt, "previous conformance here")] : null,
                    });
                foreach (var r in reached) chain.Add((r, nodeSpan));
            }
            blockSites.Add((block, target, chain, isCached));
        }
        _currentModule = null;
    }

    /// <summary>Whether a blanket block reaches a type at the instance its own conformance names
    /// (05 §13 rules 8, 9): asked of the whole program, as coherence is (rule 4) — the block that
    /// makes <c>int</c> a <c>From&lt;Meters&gt;</c> stands where the type does, not where the blanket
    /// does, and from std.core it was not seen.</summary>
    private bool ReachesInTheProgram(ExtensionBlock block, LyrType instance, LyrType wanted)
    {
        var saved = _currentModule;
        _currentModule = null;
        try { return BlockSubstitution(block, instance, wanted) is not null; }
        finally { _currentModule = saved; }
    }

    /// <summary>
    /// Whether two blocks without a target symbol can give a conformance to one type (05 §13 rules
    /// 6, 8): two shapes' blocks where the shapes overlap; a blanket block and a shape's where the
    /// blanket reaches the shape — the shape, or an overlapping one another block names, meeting
    /// the blanket's constraints, which a shape does through a block naming them alone (rule 6);
    /// two blanket blocks always, as no negative reasoning over every type is made.
    /// </summary>
    private bool Meets(ExtensionBlock a, LyrType aTarget, ExtensionBlock b, LyrType bTarget)
    {
        if (a.IsBlanketTarget && b.IsBlanketTarget) return true;
        if (!a.IsBlanketTarget && !b.IsBlanketTarget) return TypeFacts.Overlaps(aTarget, bTarget);
        var (blanket, shape) = a.IsBlanketTarget ? (a, bTarget) : (b, aTarget);
        if (BlockSubstitution(blanket, shape) is not null) return true;
        foreach (var other in _comp.Extensions.Blocks)
            if (IsShapeBlock(other) && other.Decl.Interfaces.Length > 0
                && BlockTargetType(other) is var named && TypeFacts.Overlaps(named, shape)
                && BlockSubstitution(blanket, named) is not null)
                return true;
        return false;
    }

    /// <summary>
    /// A conformance a shape's block or a blanket block gives (05 §13 rules 6, 8): every abstract
    /// member of the interfaces' chains implemented in the block itself, with the signature the
    /// interface writes at the block's target, 'Self' read as the target. Such a block is generic
    /// and so answers no constant (05 §6 rule 2).
    /// </summary>
    private void CheckBlockConformance(ExtensionBlock block)
    {
        if (block.Decl.Interfaces.Length == 0) return;
        var self = BlockTargetType(block);
        var name = TypeFacts.Display(self);
        var seen = new List<LyrType>();
        foreach (var node in block.Decl.Interfaces)
        {
            if (Conformance.InterfaceOf(node, _binding) is not { } direct)
            {
                _de.Report("LYR-SEM0078", Severity.Error, NodeSpan(node),
                    $"only an interface can stand in the conformance list of the block on '{name}'");
                continue;
            }
            foreach (var (iface, instance) in InterfaceClosure(direct, ResolveType(node, block.MethodScope)))
            {
                if (seen.Any(t => LyrType.Equal(t, instance))) continue;
                seen.Add(instance);
                if (iface.Declaration is not InterfaceDecl idecl) continue;
                // a parent another block on the shape gives is that block's to answer
                if (ParentsGivenBeside(block).Contains(iface)) continue;
                var subst = instance is GenericInstance gi ? SubstMap(gi) : EmptySubst;
                var implied = ReferenceEquals(iface, direct) ? "" : $" (implied by '{direct.Name}')";
                foreach (var im in idecl.Members)
                {
                    if (im.Generics.Length > 0 || im.IsPrivateHelper) continue;
                    if (block.MethodScope.LookupLocal(im.Name) is not FunctionSymbol found)
                    {
                        if (im.Body is null)
                            _de.Report("LYR-SEM0020", Severity.Error, NodeSpan(node),
                                $"the block on '{name}' does not implement abstract method '{im.Name}' of interface '{iface.Name}'{implied}",
                                new DiagnosticNote(im.Span, $"'{im.Name}' is declared here"));
                        else if (self is { } shapeType && TypeFacts.SymbolOf(shapeType) is { } shape)
                            _inheritedDefaults.Add((iface, im, shape, shapeType, NodeSpan(node)));
                        continue;
                    }
                    var want = (FnType)ApplyAnswers(Substitute(FnTypeOf(FnSym(iface, im.Name)!), WithSelf(subst, iface, self)),
                        self, BlockAnswersOf(block));
                    if (ContainsError(want)) continue;
                    if (SignatureMismatch(want, im, found, self) is { } reason)
                        _de.Report(new Diagnostic("LYR-SEM0042", Severity.Error, DeclNameSpan(found.Declaration, NodeSpan(node)),
                            $"'{name}.{im.Name}' does not match interface '{iface.Name}'{implied}: {reason}")
                        {
                            Labels = im.NameSpan.File.IsValid ? [new LabeledSpan(im.NameSpan, "interface method declared here")] : null,
                        });
                    else
                        CheckCloseWithinError(self, iface, im, found, name, NodeSpan(node));
                }
                foreach (var st in idecl.Statics)
                    _de.Report("LYR-SEM0020", Severity.Error, NodeSpan(node),
                        $"the block on '{name}' cannot answer the static '{st.Binding.Name}' of interface '{iface.Name}'{implied} — "
                        + "a generic block holds no constant");
            }
        }
    }

    /// <summary>The arguments a block's target writes without the block's own parameters meet the
    /// bounds of the type, once, at the argument: 'extend Sorted&lt;Plain&gt;' is refused where
    /// 'fn f(s: Sorted&lt;Plain&gt;)' is. An argument naming a block parameter takes the type's
    /// bounds with it and is left to the blocks' own matching.</summary>
    private bool WrittenTargetMeetsBounds(ExtensionBlock block)
    {
        if (block.Decl.Target is not NamedType { TypeArguments.Length: > 0 } written
            || BlockTargetType(block) is not GenericInstance instance
            || !ReferenceEquals(instance.Definition, block.Target)
            || instance.Arguments.Any(ContainsError))
            return true;
        var generics = instance.Definition.Generics;
        var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < generics.Length && i < instance.Arguments.Length; i++) map[generics[i]] = instance.Arguments[i];
        var met = true;
        for (var i = 0; i < generics.Length && i < instance.Arguments.Length && i < written.TypeArguments.Length; i++)
            if (!MentionsTypeParam(instance.Arguments[i]))
                met &= CheckSatisfies(generics[i], instance.Arguments[i], map,
                    written.TypeArguments[i].Span.File.IsValid ? written.TypeArguments[i].Span : written.Span);
        return met;
    }

    /// <summary>The target of a block as a type, <c>List&lt;T&gt;</c> with the block's own
    /// parameters; resolved once.</summary>
    private LyrType BlockTargetType(ExtensionBlock block) =>
        block.TargetType ??= ResolveType(block.Decl.Target, block.MethodScope);

    /// <summary>
    /// What a generic block's parameters are for one receiver: the target matched against it, and
    /// the block's constraints holding for what the match bound — <c>extend&lt;T :: [Display]&gt;
    /// List&lt;T&gt;</c> applies to <c>List&lt;int&gt;</c> and not to <c>List&lt;Foo&gt;</c>.
    /// <c>null</c> where it does not apply.
    /// <para>A parameter only the conformance names (05 §13 rule 9) takes its answer from
    /// <paramref name="wanted"/>, the instance a constraint asks for. Where none is asked — a
    /// member looked up on a receiver, which the call then binds — <paramref name="open"/> leaves
    /// it unbound, and the constraints that still name it unchecked.</para>
    /// </summary>
    private Dictionary<GenericParamSymbol, LyrType>? BlockSubstitution(ExtensionBlock block, LyrType receiver,
        LyrType? wanted = null, bool open = false)
    {
        var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        if (!TypeFacts.Match(BlockTargetType(block), receiver, map)) return null;
        FixationBindingsOf(block);
        if (!ApplyFixations(block, map)) return null;
        var openParameters = OpenParametersOf(block);
        if (wanted is GenericInstance asked && openParameters.Length > 0) BindOpenParameters(block, receiver, asked, map);
        foreach (var g in block.Generics)
        {
            if (!map.TryGetValue(g, out var bound))
            {
                if (open && openParameters.Contains(g)) continue;
                return null;
            }
            foreach (var c in g.Constraints)
            {
                if (ConstraintInterface(c) is not { } ci) continue;
                var required = Substitute(ResolveType(c, block.MethodScope), map);
                if (open && openParameters.Any(p => !map.ContainsKey(p) && MentionsParam(required, p))) continue;
                if (!Satisfies(bound, ci, required)) return null;
            }
        }
        return map;
    }

    /// <summary>The fixations of the block's constraints that name its parameters, once per block:
    /// <c>T</c> from <c>I :: [Iterator&lt;Item = T&gt;]</c> (05 §13 rule 2), and <c>K</c>, <c>V</c>
    /// from <c>I :: [Iterator&lt;Item = (K, V)&gt;]</c> — the fixed type a pattern the receiver's
    /// answer is matched against (the pairs <c>toMap</c> takes).</summary>
    private (LyrType, GenericParamSymbol, AssociatedTypeSymbol, GenericParamSymbol[])[] FixationBindingsOf(ExtensionBlock block)
    {
        if (block.FixationBindings is { } known) return known;
        var found = new List<(LyrType, GenericParamSymbol, AssociatedTypeSymbol, GenericParamSymbol[])>();
        block.FixationBindings = []; // a constraint naming the block again finds nothing yet
        foreach (var from in block.Generics)
            foreach (var c in from.Constraints)
                if (ResolveType(c, block.MethodScope) is GenericInstance { Fixations: { } fixations })
                    foreach (var (member, fixedTo) in fixations)
                    {
                        var named = block.Generics.Where(p => !ReferenceEquals(p, from) && MentionsParam(fixedTo, p)).ToArray();
                        if (named.Length > 0) found.Add((fixedTo, from, member, named));
                    }
        return block.FixationBindings = found.ToArray();
    }

    /// <summary>A block's fixations applied to a map its target began (05 §13 rule 2): a parameter
    /// only a fixation names takes the receiver's answer — the answer matched against the fixed type
    /// where that is a structure, <c>(K, V)</c> of <c>Iterator&lt;Item = (K, V)&gt;</c>. False where
    /// the answer does not fit the structure. The checker and the lowering bind alike.</summary>
    internal static bool ApplyFixations(ExtensionBlock block, Dictionary<GenericParamSymbol, LyrType> map, TypeResult? types = null)
    {
        foreach (var (pattern, from, member, named) in block.FixationBindings ?? [])
        {
            if (!map.TryGetValue(from, out var source)) continue;
            if (pattern is TypeParamType { Param: var p })
            {
                if (!map.ContainsKey(p)) map[p] = ResolveAssociated(source, member, types: types);
            }
            else if (named.Any(n => !map.ContainsKey(n)) && !TypeFacts.Match(pattern, ResolveAssociated(source, member, types: types), map))
                return false;
        }
        return true;
    }

    /// <summary>
    /// The block's parameters that are bound by NOTHING: neither the target names them nor a
    /// fixation of a bound parameter's constraint (05 §13 rule 2) — the two places
    /// <see cref="BlockSubstitution"/> takes a parameter's answer from. With one such parameter
    /// the block matches no receiver. Once per block.
    /// </summary>
    private GenericParamSymbol[] UnboundParametersOf(ExtensionBlock block)
    {
        if (block.UnboundParameters is { } known) return known;
        if (block.Generics.Length == 0 || BlockTargetType(block) is not { IsError: false } target)
            return block.UnboundParameters = [];
        var bound = BoundByTheReceiver(block, target);
        var open = OpenParametersOf(block);
        return block.UnboundParameters = block.Generics.Where(g => !bound.Contains(g) && !open.Contains(g)).ToArray();
    }

    /// <summary>The block's parameters a receiver binds: those the target names, and those a
    /// fixation of a bound parameter's constraint names (05 §13 rule 2).</summary>
    private HashSet<GenericParamSymbol> BoundByTheReceiver(ExtensionBlock block, LyrType target)
    {
        var bound = new HashSet<GenericParamSymbol>(ReferenceEqualityComparer.Instance);
        foreach (var g in block.Generics)
            if (MentionsParam(target, g)) bound.Add(g);
        var fixations = FixationBindingsOf(block);
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var (_, from, _, named) in fixations)
                if (bound.Contains(from))
                    foreach (var n in named)
                        if (bound.Add(n)) grew = true;
        }
        return bound;
    }

    /// <summary>
    /// The block's parameters only its conformance names (05 §13 rule 9): <c>U</c> in
    /// <c>extend&lt;T, U :: [From&lt;T&gt;]&gt; T :: [Into&lt;U&gt;]</c>. No receiver binds them;
    /// the instance a constraint asks for does — <c>Into&lt;Centimeters&gt;</c> binds <c>U</c> —,
    /// and at a call of the block's member the call does, as it binds the member's own parameters
    /// (the arguments, then the type the position expects). Once per block.
    /// </summary>
    private GenericParamSymbol[] OpenParametersOf(ExtensionBlock block)
    {
        if (block.OpenParameters is { } known) return known;
        block.OpenParameters = []; // a conformance naming the block again finds none yet
        if (block.Generics.Length == 0 || block.Decl.Interfaces.Length == 0
            || BlockTargetType(block) is not { IsError: false } target)
            return block.OpenParameters;
        var bound = BoundByTheReceiver(block, target);
        var named = block.Decl.Interfaces.Select(node => ResolveType(node, block.MethodScope)).ToArray();
        return block.OpenParameters = block.Generics
            .Where(g => !bound.Contains(g) && named.Any(conformance => MentionsParam(conformance, g))).ToArray();
    }

    /// <summary>The block's open parameters (<see cref="OpenParametersOf"/>) bound by the instance
    /// asked for: each conformance of the block, its chain included, matched against
    /// <paramref name="wanted"/> where it is of the same interface — the first that matches.</summary>
    private void BindOpenParameters(ExtensionBlock block, LyrType receiver, GenericInstance wanted,
        Dictionary<GenericParamSymbol, LyrType> map)
    {
        foreach (var node in block.Decl.Interfaces)
        {
            if (Conformance.InterfaceOf(node, _binding) is not { } direct) continue;
            foreach (var (iface, instance) in InterfaceClosure(direct, ResolveType(node, block.MethodScope)))
            {
                if (!ReferenceEquals(iface, wanted.Definition)) continue;
                var trial = new Dictionary<GenericParamSymbol, LyrType>(map, ReferenceEqualityComparer.Instance);
                if (!TypeFacts.Match(Substitute(Substitute(instance, SelfMap(iface, receiver)), map), wanted, trial)) continue;
                foreach (var (p, t) in trial) map.TryAdd(p, t);
                return;
            }
        }
    }

    /// <summary>
    /// A block whose parameter is bound by nothing reaches no type, and none of its members can
    /// be called: <c>extend&lt;T, U&gt; Box&lt;T&gt;</c>. Said where the parameter is declared
    /// (LYR-SEM0170). It was said at a call, as constraints the receiver "does not satisfy"
    /// (LYR-SEM0134) — of which the block may have none.
    /// </summary>
    private void CheckBlockParameters(ExtensionBlock block)
    {
        if (UnboundParametersOf(block) is not { Length: > 0 } unbound) return;
        var names = string.Join(", ", unbound.Select(g => $"'{g.Name}'"));
        var at = unbound[0].Declaration is INamedDecl { NameSpan: { IsEmpty: false } name } ? name : block.Decl.Target.Span;
        var (parameter, it, binds) = unbound.Length == 1 ? ("parameter", "it", "binds") : ("parameters", "them", "bind");
        _de.Report("LYR-SEM0170", Severity.Error, at,
            $"nothing {binds} the block's {parameter} {names}: the target '{TypeFacts.Display(BlockTargetType(block))}' does not name {it}, "
            + $"and no constraint of a parameter it names fixes {it} ('S :: [Source<Item = {unbound[0].Name}>]') — "
            + "the block reaches no type");
    }

    private static Dictionary<GenericParamSymbol, LyrType> Merge(Dictionary<GenericParamSymbol, LyrType> a, Dictionary<GenericParamSymbol, LyrType> b)
    {
        var merged = new Dictionary<GenericParamSymbol, LyrType>(a, ReferenceEqualityComparer.Instance);
        foreach (var (k, v) in b) merged[k] = v;
        return merged;
    }

    /// <summary>Does the type conform to the interface — by its own list, or through an extend
    /// block anywhere in the program?</summary>
    private bool ConformsTo(TypeSymbol ts, TypeSymbol iface)
    {
        if (Conformance.Implements(ts, iface, _binding)) return true;
        foreach (var block in _comp.Extensions.Blocks)
        {
            if (!ReferenceEquals(block.Target, ts)) continue;
            foreach (var node in block.Decl.Interfaces)
                if (Conformance.InterfaceOf(node, _binding) is { } declared
                    && Conformance.WithParents(declared, _binding).Any(p => ReferenceEquals(p, iface)))
                    return true;
        }
        return false;
    }

    /// <summary>
    /// One method set per type: own members, inherent extension members,
    /// the implementations of its conformances — own, in a conformance block, a default, or
    /// delegated — hold every name ONCE, and a collision is an error where the second comer is
    /// declared (<c>LYR-SEM0121</c>), never a silent preference. The exceptions are the rules
    /// themselves: an own member IS the implementation of every conformance's member of that
    /// name; a default is overridden by an own member or a conformance block; two conformance
    /// blocks may each implement one name for their interface, scoped to it, and the
    /// unqualified call is then refused where it stands. Two defaults nobody overrides are the
    /// type's to settle (<c>LYR-SEM0043</c>).
    /// </summary>
    private void CheckMethodSets()
    {
        foreach (var module in _comp.Modules)
        {
            if (_comp.IsCached(module)) continue;
            _currentModule = module;
            foreach (var symbol in module.Members.Symbols)
                if (symbol is TypeSymbol { Kind: TypeSymbolKind.Class or TypeSymbolKind.Struct or TypeSymbolKind.Enum } ts
                    && DeclaredInModule(ts, module))
                    CheckMethodSet(ts);
        }
    }

    private enum Provenance { Own, Inherent, Block, Default, Delegated, Blanket }

    /// <summary>Do two functions of one name take a number of arguments in common — a call could
    /// not tell them apart (08 §1.2 rule 2)?</summary>
    private static bool CountsOverlap(Symbol a, Symbol b)
    {
        if (a is not FunctionSymbol f || b is not FunctionSymbol g) return true;
        var (aMin, aMax) = ArityOf(f);
        var (bMin, bMax) = ArityOf(g);
        return aMin <= bMax && bMin <= aMax;
    }

    private void CheckMethodSet(TypeSymbol ts)
    {
        var entries = new List<(string Name, Provenance Kind, Symbol Symbol, Span Span, string Where)>();
        var blockOf = new Dictionary<Symbol, ExtensionBlock>(ReferenceEqualityComparer.Instance);
        foreach (var s in ts.Members.Symbols)
            if (s is FunctionSymbol own)
                entries.Add((own.Name, Provenance.Own, own, own.Declaration?.Span ?? default, $"'{ts.Name}'"));
        foreach (var ext in _comp.Extensions.MethodsFor(ts))
        {
            entries.Add((ext.Symbol.Name, ext.InConformanceBlock ? Provenance.Block : Provenance.Inherent,
                ext.Symbol, ext.Symbol.Declaration?.Span ?? default,
                ext.InConformanceBlock ? $"the conformance block of '{ts.Name}'" : $"an extension of '{ts.Name}'"));
            blockOf[ext.Symbol] = ext.Block;
        }
        // A blanket block's members reach the type where its constraints admit it —
        // BEHIND the type's own, as the lookup asks them: a kind of their own here, because one
        // the type has a member for is hidden, not a collision.
        foreach (var block in _comp.Extensions.Blocks)
            if (block.IsBlanketTarget && BlockSubstitution(block, SelfType(ts)) is not null
                // A conformance it gives that the type declares itself is the coherence check's
                // (SEM0133), not a second report about its methods.
                && !block.Decl.Interfaces.Any(node => Conformance.InterfaceOf(node, _binding) is { } given
                    && DeclaredInterfaceNodes(ts).Any(own => ReferenceEquals(Conformance.InterfaceOf(own, _binding), given))))
                foreach (var m in block.Methods)
                    entries.Add((m.Name, Provenance.Blanket, m, m.Declaration?.Span ?? default, "a blanket extension"));
        // A delegated interface's DEFAULTS run on the outer type and are not forwarded:
        // they are the ordinary defaults, and only the abstract members go to the field.
        foreach (var (iface, _) in InterfacesOf(ts))
            foreach (var m in iface.Members.Symbols)
                if (m is FunctionSymbol { Declaration: FunctionDecl { Body: not null, Generics.Length: 0 } } def)
                    entries.Add((def.Name, Provenance.Default, def, ts.Declaration?.Span ?? default, $"a default of '{iface.Name}'"));
        foreach (var (iface, field) in _result.DelegationsOf(ts))
            foreach (var m in iface.Members.Symbols)
                if (m is FunctionSymbol { IsStatic: false, Declaration: FunctionDecl { Body: null } } forwarded)
                    entries.Add((forwarded.Name, Provenance.Delegated, forwarded, ts.Declaration?.Span ?? default, $"'{iface.Name}' delegated to '{field}'"));

        foreach (var group in entries.GroupBy(e => e.Name, StringComparer.Ordinal))
        {
            var list = group.ToList();
            if (list.Count < 2) continue;
            var owns = list.Where(e => e.Kind == Provenance.Own).ToList();
            var inherent = list.Where(e => e.Kind == Provenance.Inherent).ToList();
            var blocks = list.Where(e => e.Kind == Provenance.Block).ToList();
            var defaults = list.Where(e => e.Kind == Provenance.Default).Select(e => e.Symbol).Distinct().ToList();
            var delegations = list.Where(e => e.Kind == Provenance.Delegated).ToList();
            var blankets = list.Where(e => e.Kind == Provenance.Blanket).ToList();
            var name = group.Key;

            // A blanket member. A name the type has — its own, an
            // extension's, a conformance block's, a default it inherits, a member it leaves to
            // a field — comes first on the type, and the blanket member is HIDDEN for it: a call
            // on the type reaches the type's, generic code that reaches the name through the
            // block's constraints calls the block's. Two functions of one name for one type, so
            // a warning where the type's stands. It was an error where the BLOCK stands — a
            // library's blanket block made a user's type an error in the library.
            if (blankets.Count > 0)
            {
                if (list.Count == blankets.Count)
                {
                    // Nothing of the type's: two blanket blocks that give it one name are two
                    // functions with nothing to choose between them.
                    for (var i = 1; i < blankets.Count; i++)
                        _de.Report("LYR-SEM0121", Severity.Error, blankets[i].Span,
                            $"'{name}' is added to '{ts.Name}' twice — a type holds one function of a name",
                            new DiagnosticNote(blankets[0].Span, "the other one is here"));
                    continue;
                }
                WarnHidden(ts, name, owns.Concat(inherent).Concat(blocks).ToList(), defaults, delegations.Count > 0,
                    blankets.Select(b => b.Span).ToList());
            }

            // An own member settles the name for every conformance; what else declares it collides
            // — except a block implementing ANOTHER INSTANCE of an interface the own member
            // implements too ('Mul<float>' beside the own 'mul' of 'Mul<int>'): the
            // operand picks between them, and the block's stays reachable qualified.
            if (owns.Count > 0)
            {
                foreach (var other in inherent.Concat(blocks))
                {
                    // The type's members are one scope with its inherent blocks' (08 §1.2 rule 1):
                    // a count none of its own takes is an overload beside them.
                    if (other.Kind == Provenance.Inherent && !owns.Any(own => CountsOverlap(own.Symbol, other.Symbol)))
                        continue;
                    if (other.Kind == Provenance.Block && blockOf.TryGetValue(other.Symbol, out var block)
                        && block.Decl.Interfaces.Any(n => ResolveType(n, DeclarationScope(ts)) is GenericInstance { Definition: var heterogeneous }
                            && heterogeneous.Members.LookupLocal(name) is FunctionSymbol))
                        continue;
                    _de.Report("LYR-SEM0121", Severity.Error, other.Span,
                        $"'{name}' is a member of '{ts.Name}' already"
                        + (other.Kind == Provenance.Inherent
                            ? " at this count, and a type holds one function of a name and a count — "
                            : ", and a type holds one function of a name — ")
                        + (other.Kind == Provenance.Block
                            ? $"'{ts.Name}.{name}' implements it for every conformance; drop this one"
                            : "rename the extension, or make it the member"),
                        new DiagnosticNote(owns.FirstOrDefault(own => CountsOverlap(own.Symbol, other.Symbol)) is { Symbol: not null } near
                            ? near.Span : owns[0].Span, $"'{name}' is declared here"));
                }
                continue;
            }

            // Inherent extensions: one, and not beside a default or a conformance's implementation.
            for (var i = 1; i < inherent.Count; i++)
                if (inherent.Take(i).FirstOrDefault(earlier => CountsOverlap(earlier.Symbol, inherent[i].Symbol)) is { Symbol: not null } clash)
                    _de.Report("LYR-SEM0121", Severity.Error, inherent[i].Span,
                        $"'{name}' is added to '{ts.Name}' twice at one count — a type holds one function of a name and a count",
                        new DiagnosticNote(clash.Span, "the other one is here"));
            if (inherent.Count > 0)
            {
                foreach (var block in blocks)
                    _de.Report("LYR-SEM0121", Severity.Error, block.Span,
                        $"'{name}' is both an extension of '{ts.Name}' and the implementation of a conformance — "
                        + "one function of a name: make the extension the implementation, or rename it",
                        new DiagnosticNote(inherent[0].Span, "the extension is here"));
                foreach (var def in defaults)
                    _de.Report("LYR-SEM0121", Severity.Error, inherent[0].Span,
                        $"'{name}' is a default of an interface '{ts.Name}' conforms to, and an extension of the "
                        + "same name is a second function of it — make the extension the conformance's "
                        + "implementation ('extend' with the interface), or rename it",
                        new DiagnosticNote(def.Declaration?.Span ?? default, "the default is here"));
                foreach (var d in delegations)
                    _de.Report("LYR-SEM0121", Severity.Error, inherent[0].Span,
                        $"'{name}' is forwarded by {d.Where}, and an extension of the same name is a second function of it");
                continue;
            }

            // Delegations: one field answers a name, and no default of another interface beside it.
            if (delegations.Count > 0)
            {
                var fields = delegations.Select(d => d.Where).Distinct().ToList();
                if (fields.Count > 1)
                    _de.Report("LYR-SEM0121", Severity.Error, delegations[0].Span,
                        $"'{name}' would be delegated twice on '{ts.Name}': {string.Join(" and ", fields)} — one function of a name; write '{name}' on '{ts.Name}'");
                else if (blocks.Count > 0 || defaults.Count > 0)
                    _de.Report("LYR-SEM0121", Severity.Error, delegations[0].Span,
                        $"'{name}' is forwarded by {delegations[0].Where} and also "
                        + (blocks.Count > 0 ? "implemented in a conformance block" : "a default of another interface")
                        + $" — one function of a name; write '{name}' on '{ts.Name}' or drop one");
                continue;
            }

            // Two defaults, nobody's implementation: the type decides.
            if (blocks.Count == 0 && defaults.Count > 1)
                _de.Report("LYR-SEM0043", Severity.Error, ts.Declaration?.Span ?? default,
                    $"'{ts.Name}' conforms to interfaces that both default '{name}' — implement '{name}' on "
                    + $"'{ts.Name}', one function for both",
                    defaults.Select(d => new DiagnosticNote(d.Declaration?.Span ?? default, "a default is here")).ToArray());
            // Conformance blocks each implementing the name for their interface are the one case
            // of two functions, scoped: the unqualified call is refused where it stands.
        }
    }

    /// <summary>
    /// The warning for a blanket member a type's own hides (<c>LYR-SEM0168</c>):
    /// where the type's member stands — the function the author wrote, in the body or in a
    /// block of the type; for a default the type inherits, or a member it leaves to a field, at
    /// the type, which is what its author wrote.
    /// </summary>
    private void WarnHidden(TypeSymbol ts, string name,
        List<(string Name, Provenance Kind, Symbol Symbol, Span Span, string Where)> written, List<Symbol> defaults,
        bool delegated, List<Span> hidden)
    {
        var (subject, at, reached) = written.Count > 0
            ? ($"'{ts.Name}.{name}'", (written[0].Symbol.Declaration as FunctionDecl)?.NameSpan ?? written[0].Span, "this one")
            : defaults.Count > 0
                ? ($"'{name}', a default of '{InterfaceNameOf(defaults[0])}',", TypeNameSpan(ts), "the default")
                : ($"'{name}', which '{ts.Name}' leaves to '{DelegatedTo(ts, name)}',", TypeNameSpan(ts), "the field's");
        if (!delegated && written.Count == 0 && defaults.Count == 0) return;
        _de.Report("LYR-SEM0168", Severity.Warning, at,
            $"{subject} hides the blanket member '{name}' for '{ts.Name}': a call on a '{ts.Name}' reaches {reached}, "
            + $"and generic code that reaches '{name}' through the block's constraints calls the block's — two "
            + "functions of one name; rename one, unless they are meant to differ",
            hidden.Select(span => new DiagnosticNote(span, "the blanket member is here")).ToArray());
    }

    /// <summary>The name of the interface a default belongs to.</summary>
    private static string InterfaceNameOf(Symbol member) =>
        (member as FunctionSymbol)?.Home?.Members.Symbols.OfType<TypeSymbol>()
            .FirstOrDefault(t => t.Kind == TypeSymbolKind.Interface && t.Members.Symbols.Contains(member))?.Name
        ?? "an interface";

    /// <summary>The field a type leaves a member to.</summary>
    private string DelegatedTo(TypeSymbol ts, string name)
    {
        foreach (var (iface, field) in _result.DelegationsOf(ts))
            if (iface.Members.LookupLocal(name) is FunctionSymbol) return field;
        return "a field";
    }

    /// <summary>Where a type's name stands in its declaration.</summary>
    private static Span TypeNameSpan(TypeSymbol ts) => ts.Declaration switch
    {
        StructDecl s => s.NameSpan,
        ClassDecl c => c.NameSpan,
        EnumDecl e => e.NameSpan,
        { } other => other.Span,
        null => default,
    };

    private bool DeclaredInModule(TypeSymbol ts, ModuleSymbol module) =>
        ReferenceEquals(module.Members.LookupLocal(ts.Name), ts);

    private static bool IsSealed(TypeSymbol iface) => iface.Declaration is InterfaceDecl { IsSealed: true };

    /// <summary>
    /// A sealed interface's conformers stand in the module that declares it — a type, a
    /// conformance block, a child interface alike; the set is closed there, and a match of type
    /// patterns over it may rely on that.
    /// </summary>
    private void RequireSealedInModule(TypeNode[] interfaces, ModuleSymbol module, string name)
    {
        foreach (var node in interfaces)
            foreach (var (iface, _) in ClosureOfNode(node))
                if (IsSealed(iface) && !DeclaredInModule(iface, module))
                    _de.Report("LYR-SEM0132", Severity.Error, NodeSpan(node),
                        $"'{iface.Name}' is sealed: its conformers stand in the module that declares it, and '{name}' does not");
    }

    /// <summary>The conformers of a sealed interface: the structs, classes and enums of its module
    /// that reach it, directly or through a parent, in their own list or in a conformance block
    /// of that module.</summary>
    private IEnumerable<TypeSymbol> SealedConformers(TypeSymbol iface)
    {
        var module = _comp.Modules.FirstOrDefault(m => DeclaredInModule(iface, m));
        if (module is null) yield break;
        bool Reaches(TypeNode node) => ClosureOfNode(node).Any(p => ReferenceEquals(p.iface, iface));
        var seen = new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance);
        foreach (var symbol in module.Members.Symbols)
            if (symbol is TypeSymbol { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum } ts
                && DeclaredInModule(ts, module) && DeclaredInterfaceNodes(ts).Any(Reaches) && seen.Add(ts))
                yield return ts;
        foreach (var block in _comp.Extensions.Blocks)
            if (ReferenceEquals(block.Module, module)
                && block.Target is { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum } target
                && block.Decl.Interfaces.Any(Reaches) && seen.Add(target))
                yield return target;
    }

    /// <summary>What the type patterns leave uncovered of a sealed interface's conformers, as the
    /// patterns to add.</summary>
    private List<string> MissingConformers(TypeSymbol iface, List<Pattern> pats)
    {
        var covered = new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance);
        foreach (var p in pats)
            foreach (var node in p switch { TypePattern tp => new[] { tp.Type }, TypeSetPattern ts => ts.Types, _ => [] })
                if (node is NamedType nt && _binding.Resolve(nt) is { } bound
                    && (bound is ImportBindingSymbol ib ? ib.Target : bound) is TypeSymbol tested)
                    covered.Add(tested);
        return SealedConformers(iface).Where(c => !covered.Contains(c)).Select(c => $"_: {c.Name}").ToList();
    }

    // --- interface conformance with a signature match ---

    /// <summary>
    /// <c>Identity</c> is an object's: the equality it gives is the object itself, its
    /// hash the address. A struct or an enum is a value and has neither — refused where the
    /// synthesis meets it, and here for a block that writes the conformance by hand. The list comes
    /// back without what was refused: the members of a conformance that cannot be are not asked.
    /// </summary>
    private TypeNode[] RequireIdentityOfAnObject(TypeSymbol implementer, TypeNode[] interfaces, string name)
    {
        // A coroutine is an object too: std.core's block gives it Identity.
        if (_identity is null || implementer.Kind is TypeSymbolKind.Class or TypeSymbolKind.Interface
            || ReferenceEquals(implementer, _coroutine)) return interfaces;
        bool Refused(TypeNode node) => Conformance.InterfaceOf(node, _binding) is { } iface
            && Conformance.WithParents(iface, _binding).Any(p => ReferenceEquals(p, _identity));
        foreach (var node in interfaces.Where(Refused))
            _de.Report("LYR-SEM0135", Severity.Error, NodeSpan(node), Synthesis.IdentityOfAValue(name));
        return interfaces.Where(n => !Refused(n)).ToArray();
    }

    private void CheckTypeConformance(string typeName, TypeNode[] interfaces, ModuleSymbol module, string?[]? delegates = null)
    {
        if (module.Members.LookupLocal(typeName) is TypeSymbol ts)
            CheckTypeConformance(ts, interfaces, module, typeName, delegates);
    }

    // One matching implementation per abstract interface method, either an own member or a visible
    // extension; default methods may be missing. The signature has to match exactly.
    /// <param name="delegates">The field an entry delegates to (<c>Walker by legs</c>), by
    /// index: its members the type does not write itself are forwarded, and conformance is
    /// satisfied by that.</param>
    /// <param name="self">What <c>Self</c> is for the conformer: the block's target instance for a
    /// generic block (<c>List&lt;T&gt;</c> with the block's own T), else the type itself.</param>
    /// <param name="from">The block whose list this is, for a conformance an <c>extend</c> block
    /// declares; <c>null</c> for the type's own list.</param>
    private void CheckTypeConformance(TypeSymbol implementer, TypeNode[] interfaces, ModuleSymbol module, string name,
        string?[]? delegates = null, LyrType? self = null, ExtensionBlock? from = null)
    {
        if (interfaces.Length == 0) return;
        RequireSealedInModule(interfaces, module, name);
        interfaces = RequireIdentityOfAnObject(implementer, interfaces, name);
        var candidates = CandidateMethods(implementer, module);
        // A string reaches the members written once on its view — at a call, and as the
        // witness of a conformance alike: 'extend string :: [Contains<char>] { }' is
        // answered by the view's 'contains', a name the string's own blocks leave free.
        if (implementer is { Kind: TypeSymbolKind.Builtin, Name: "string" } && _stringView is { } ofText)
            foreach (var (viewName, viewMembers) in CandidateMethods(ofText, module))
                candidates.TryAdd(viewName, viewMembers);

        // Of several candidates of one name, those written where THIS conformance is declared
        // come first: two blocks of one type may each give a 'greet', one for 'Greeter'
        // and one for 'Waver', and a block's member is its own interfaces'. The first that fit
        // was the answer recorded for both conformances — and the record is what the lowering
        // reads: a static through a constraint, 'T.label()', called the other block's.
        if (from is not null)
            foreach (var sameName in candidates.Values)
            {
                if (sameName.Count < 2) continue;
                var here = sameName.Where(c => ReferenceEquals(_comp.Extensions.BlockOf(c), from)).ToList();
                if (here.Count == 0 || here.Count == sameName.Count) continue;
                var elsewhere = sameName.Where(c => !ReferenceEquals(_comp.Extensions.BlockOf(c), from)).ToList();
                sameName.Clear();
                sameName.AddRange(here);
                sameName.AddRange(elsewhere);
            }
        var delegated = new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < interfaces.Length; i++)
        {
            if (delegates is null || i >= delegates.Length || delegates[i] is not { } field) continue;
            if (Conformance.InterfaceOf(interfaces[i], _binding) is not { } target) continue;
            foreach (var reached in Conformance.WithParents(target, _binding)) delegated.Add(reached);
            if (implementer.Members.LookupLocal(field) is not FieldSymbol fs)
            {
                _de.Report("LYR-SEM0123", Severity.Error, NodeSpan(interfaces[i]),
                    $"'{name}' delegates '{target.Name}' to '{field}', which is no field of it");
                continue;
            }
            // The field conforms to the interface, or is a value of it (or of a child of it).
            var fieldType = FieldType(fs);
            var ok = fieldType is NamedRef { Symbol: { Kind: TypeSymbolKind.Interface } held }
                ? Conformance.WithParents(held, _binding).Any(p => ReferenceEquals(p, target))
                : TypeFacts.SymbolOf(fieldType) is { } sym && ConformsTo(sym, target);
            if (!ok)
            {
                _de.Report("LYR-SEM0123", Severity.Error, NodeSpan(interfaces[i]),
                    $"'{name}' delegates '{target.Name}' to '{field}', and '{field}: "
                    + $"{TypeFacts.Display(fieldType)}' does not conform to it");
                continue;
            }
            foreach (var reached in Conformance.WithParents(target, _binding))
                _result.RecordDelegation(implementer, reached, field, fs);
        }
        // One instance list across the walk: a parent written out beside its child is checked
        // once, while two instances of one interface are still two conformances to check.
        var seen = new List<LyrType>();
        // A parent another block on the same shape gives, under constraints this block entails, is
        // that block's to answer, not this one's (ParentsGivenBeside).
        if (from is not null)
            foreach (var parent in ParentsGivenBeside(from)) seen.Add(WithoutFixations(new NamedRef(parent)));

        // A generic member of an interface with no value takes a conformer's own in the default's
        // place, checked against it below: no value's static type chooses between them. A GENERIC
        // interface refuses that for now (2.17): its defaults are still lowered for its value, so a
        // call would pick its target by the receiver's static type — the default through the
        // interface, the override through the concrete type — and a default calling the member on
        // 'this' would run past the conformer's own. SEM0079 refuses the same failure in a chain.
        foreach (var node in interfaces)
        {
            if (Conformance.InterfaceOf(node, _binding) is not { } iface) continue;
            foreach (var contributed in Conformance.WithParents(iface, _binding))
            {
                if (ReplacesGenericDefaults(contributed)) continue;
                foreach (var symbol in contributed.Members.Symbols)
                    if (symbol is FunctionSymbol { Generics.Length: > 0, Declaration: FunctionDecl { Body: not null } } generic
                        && candidates.TryGetValue(generic.Name, out var owns))
                        foreach (var own in owns)
                        {
                            if (own.Declaration is not { } ownDeclaration) continue;
                            _de.Report("LYR-SEM0082", Severity.Error, ownDeclaration.Span,
                                $"'{name}.{generic.Name}' stands in place of a generic default of the generic "
                                      + $"interface '{contributed.Name}', which is not possible yet — a default of "
                                      + $"'{contributed.Name}' that calls '{generic.Name}' on 'this' would not reach "
                                      + "it; give it another name",
                                new DiagnosticNote(generic.Declaration?.Span ?? default,
                                    $"'{generic.Name}' is declared here"));
                        }
            }
        }

        // The ENTRIES of this one list, resolved: an entry repeating an earlier one at the same
        // arguments is refused (3.6.0). Entries, not closures — a parent written out beside its
        // child is documenting style, and a repetition ACROSS declarations may live in another
        // module, where refusing it would let an upstream adoption break a downstream build.
        var entrySeen = new List<(LyrType Type, Span Span)>();

        foreach (var node in interfaces)
        {
            if (Conformance.InterfaceOf(node, _binding) is not { } direct)
            {
                // An unknown name was the resolver's error already; a known one that is not an
                // interface is this one. Until 2.15 it was NOTHING: the entry was skipped, so
                // 'struct S :: [Vec2]' declared a conformance nobody ever checked and nobody
                // reported — the quietest way for a mistake to survive a compiler.
                var written = node is NamedType nt ? _binding.Resolve(nt) : null;
                if (written is ImportBindingSymbol imported) written = imported.Target;
                if (written is not null and not ErrorSymbol)
                    _de.Report("LYR-SEM0078", Severity.Error, NodeSpan(node),
                        $"only an interface can stand in the conformance list of '{name}' — "
                        + $"'{written.Name}' is not one");
                continue;
            }

            var entry = ResolveType(node, from?.MethodScope ?? _currentModule?.Members ?? _comp.Builtins);
            if (entrySeen.FirstOrDefault(e => LyrType.Equal(e.Type, entry)) is { Type: not null } first)
            {
                _de.Report("LYR-SEM0078", Severity.Error, NodeSpan(node),
                    $"'{TypeFacts.Display(entry)}' repeats an earlier entry of this list — one "
                    + "conformance, declared once",
                    new DiagnosticNote(first.Span, "the first entry is here"));
                continue;
            }
            entrySeen.Add((entry, NodeSpan(node)));
            // A parent's associated type the interface's list fixes is the conformer's answer
            // (05 §8 rule 7).
            CheckFixedAnswers(node, direct, entry, self ?? SelfType(implementer), name);


            foreach (var (iface, subst) in ClosureOfNode(node, seen, from?.MethodScope))
            {
                if (iface.Declaration is not InterfaceDecl idecl) continue;
                var implied = ReferenceEquals(iface, direct) ? "" : $" (implied by '{direct.Name}')";

                foreach (var im in idecl.Members)
                {
                    // A generic DEFAULT that cannot be replaced (LYR-SEM0082 above) is no part of
                    // the contract. One that can is: a conformer's own of the name
                    // answers it and has its signature — compared below, as an abstract generic
                    // member's is, with the conformer's parameters read as the interface's.
                    if (im.Generics.Length > 0 && im.Body is not null && !ReplacesGenericDefaults(iface)) continue;
                    // Nor is a PRIVATE helper: the interface's defaults call it, no
                    // conformer answers it, and a method of its name in a conformer is the
                    // conformer's own.
                    if (im.IsPrivateHelper) continue;

                    var found = candidates.TryGetValue(im.Name, out var c) ? c : null;
                    if (found is null)
                    {
                        if (delegated.Contains(iface))
                        {
                            // Forwarded to the field (05 §5 rule 1) — a generic member too, one
                            // forwarder per use. A field of an interface holds no generic member:
                            // such an interface is no type of a value (LYR-SEM0126).
                            // As if 'mut fn m(…) { this.field.m(…); }' were written (05 §5): a
                            // 'mut fn' writes the field's value, so a VALUE in the field — a
                            // struct, an enum, a builtin — is in a 'var' field, as the written
                            // forwarder would need it (LYR-SEM0019 there). A reference — a class,
                            // a value of an interface — is written through, whatever the field.
                            if (im.IsMut && im.Body is null
                                     && _result.DelegationOf(implementer, iface) is { } to
                                     && implementer.Members.LookupLocal(to) is FieldSymbol { Declaration: FieldDecl { IsVar: false } } fixedField
                                     && FieldType(fixedField) is var heldType && !heldType.IsError
                                     && heldType is not (ArrayOf or CoroutineOf)
                                     && TypeFacts.KindOf(heldType) is not (TypeSymbolKind.Class or TypeSymbolKind.Interface))
                                _de.Report("LYR-SEM0019", Severity.Error, NodeSpan(node),
                                    $"'{name}' delegates 'mut fn {im.Name}' of '{iface.Name}' to '{to}', a value in a field "
                                    + $"that is no 'var' — forwarded, '{im.Name}' would write it; declare the field 'var {to}'",
                                    new DiagnosticNote(fixedField.Declaration?.Span ?? default, $"'{to}' is declared here"));
                            continue;
                        }
                        if (im.Body is null) // abstract and not implemented
                            _de.Report("LYR-SEM0020", Severity.Error, NodeSpan(node),
                                $"'{name}' does not implement abstract method '{im.Name}' of interface '{iface.Name}'{implied}",
                                new DiagnosticNote(im.Span, $"'{im.Name}' is declared here"));
                        else _inheritedDefaults.Add((iface, im, implementer, self ?? SelfType(implementer), NodeSpan(node)));
                        continue; // a default method is inherited
                    }
                    var at = self ?? SelfType(implementer);
                    var want = (FnType)Substitute(FnTypeOf(FnSym(iface, im.Name)!), WithSelf(subst, iface, at));
                    // An associated type the conformer did not answer was reported where it
                    // stands (SEM0128); the signature that reads it has nothing to compare.
                    if (ContainsError(want)) continue;

                    if (im.Generics.Length > 0)
                    {
                        var promisedGeneric = FnSym(iface, im.Name)!;
                        if (found.FirstOrDefault(candidate => GenericSignatureMismatch(want, promisedGeneric, candidate) is null)
                            is { } answering)
                        {
                            // Recorded as a plain member's answer is: no table holds a generic
                            // member, and the lowering asks which block's it is by the interface.
                            _result.RecordConformanceImpl(implementer, iface, im.Name,
                                InstanceOfConformance(iface, subst), answering, self);
                            CheckWitnessWord(answering, implementer, iface, name, NodeSpan(node));
                            continue;
                        }
                        var differs = GenericSignatureMismatch(want, promisedGeneric, found[0])!;
                        _de.Report(new Diagnostic("LYR-SEM0042", Severity.Error, DeclNameSpan(found[0].Declaration, NodeSpan(node)),
                            $"'{name}.{im.Name}' does not match interface '{iface.Name}'{implied}: {differs}")
                        {
                            Labels = im.NameSpan.File.IsValid ? [new LabeledSpan(im.NameSpan, "interface method declared here")] : null,
                        });
                        continue;
                    }

                    // With several candidates the CONFORMANCE decides which one is meant, so a
                    // match anywhere in the list satisfies it. Only when none fits is there
                    // something to report, and then the single-candidate case reports as before:
                    // one name, one implementation, one reason it does not match.
                    if (found.FirstOrDefault(candidate => SignatureMismatch(want, im, candidate, at) is null)
                        is { } satisfying)
                    {
                        // The lowering builds one vtable row per instance and cannot tell two
                        // overloads apart by name; this is the comparison it would otherwise have
                        // to repeat.
                        _result.RecordConformanceImpl(implementer, iface, im.Name,
                            InstanceOfConformance(iface, subst), satisfying, self);
                        // A generic member as the witness: the instance the lowering
                        // calls, its own parameters as the conformance bound them.
                        if (satisfying.Generics.Length > 0 && im.Generics.Length == 0
                            && WitnessArguments(want, satisfying, WitnessSignature(satisfying, at), OwnerSubstOf(satisfying, at)) is { } witness)
                            _result.RecordWitnessArguments(satisfying, InstanceOfConformance(iface, subst),
                                satisfying.Generics.Select(g => witness[g]).ToArray());
                        CheckWitnessWord(satisfying, implementer, iface, name, NodeSpan(node));
                        CheckCloseWithinError(at, iface, im, satisfying, name, NodeSpan(node));
                        continue;
                    }

                    var impl = found[0];
                    if (found.Count > 1)
                        _de.Report(new Diagnostic("LYR-SEM0042", Severity.Error, NodeSpan(node),
                            $"'{name}' has {found.Count} '{im.Name}', and none of them matches "
                            + $"interface '{iface.Name}'{implied}: expected "
                            + $"'{TypeFacts.Display(want)}'",
                            found.Select(candidate => new DiagnosticNote(
                                DeclNameSpan(candidate.Declaration, default),
                                $"this one is '{TypeFacts.Display(FnTypeOf(candidate))}'")).ToArray())
                        {
                            Labels = im.NameSpan.File.IsValid ? [new LabeledSpan(im.NameSpan, "interface method declared here")] : null,
                        });
                    else if (SignatureMismatch(want, im, impl, at) is { } reason)
                        _de.Report(new Diagnostic("LYR-SEM0042", Severity.Error, DeclNameSpan(impl.Declaration, NodeSpan(node)),
                            $"'{name}.{im.Name}' does not match interface '{iface.Name}'{implied}: {reason}")
                        {
                            Labels = im.NameSpan.File.IsValid ? [new LabeledSpan(im.NameSpan, "interface method declared here")] : null,
                        });
                }

                // Its constants (05 §7 rule 2): answered in the type's body or in a block, with the
                // type the interface writes, 'Self' read as the conformer.
                foreach (var st in idecl.Statics)
                {
                    if (iface.Members.LookupLocal(st.Binding.Name) is not GlobalSymbol promised) continue;
                    // The type's constant of the name — or, for a conformance a GENERIC block
                    // declares, the constant that block holds: one per instance of the block's
                    // parameters (04 §1 rule 6), and the instances the block reaches are the
                    // ones that conform.
                    if ((StaticOf(implementer, st.Binding.Name)
                         ?? (from is { Decl.Generics.Length: > 0 } ? from.MethodScope.LookupLocal(st.Binding.Name) as GlobalSymbol : null))
                        is not { } answer)
                    {
                        _de.Report("LYR-SEM0020", Severity.Error, NodeSpan(node),
                            $"'{name}' does not answer the static '{st.Binding.Name}' of interface '{iface.Name}'{implied} — "
                            + $"declare 'static let {st.Binding.Name}' on it",
                            new DiagnosticNote(st.Span, $"'{st.Binding.Name}' is declared here"));
                        continue;
                    }
                    CheckWitnessWord(answer, implementer, iface, name, NodeSpan(node));
                    var wanted = Substitute(GlobalTypeOf(promised), WithSelf(subst, iface, self ?? SelfType(implementer)));
                    var answered = GlobalTypeOf(answer);
                    if (!ContainsError(wanted) && !answered.IsError && !LyrType.Equal(wanted, answered))
                        _de.Report(new Diagnostic("LYR-SEM0042", Severity.Error, DeclNameSpan(answer.Declaration, NodeSpan(node)),
                            $"'{name}.{st.Binding.Name}' does not match interface '{iface.Name}'{implied}: it is "
                            + $"'{TypeFacts.Display(answered)}', expected '{TypeFacts.Display(wanted)}'")
                        {
                            Labels = st.Binding.NameSpan.File.IsValid ? [new LabeledSpan(st.Binding.NameSpan, "interface constant declared here")] : null,
                        });
                }
            }
        }
    }

    /// <summary>
    /// The word of a member that answers an interface. A conformance is as visible as its type and its interface, whichever is narrower,
    /// and it cannot be narrowed — so a member that answers it and is written narrower, in
    /// the type's body or in an inherent block, would be called through the interface by callers
    /// its own name refuses. It says the conformance's word itself (<c>LYR-SEM0167</c>), as Swift
    /// asks of a witness.
    ///
    /// <para>A conformance block's members need no check: they take the block's visibility — the
    /// resolver declares them as wide as can be —, and a word on one is refused
    /// (<c>LYR-SEM0150</c>).</para>
    /// </summary>
    private void CheckWitnessWord(Symbol witness, TypeSymbol implementer, TypeSymbol iface, string typeName, Span entry)
    {
        var (written, how) = witness switch
        {
            FunctionSymbol fn => (fn.Visibility, $"{(fn.IsStatic ? "static " : "")}{(fn.IsMut ? "mut " : "")}fn {fn.Name}"),
            GlobalSymbol constant => (constant.Visibility, $"static let {constant.Name}"),
            _ => (Visibility.Public, ""),
        };
        var needed = implementer.Visibility < iface.Visibility ? implementer.Visibility : iface.Visibility;
        if (written >= needed || witness.Declaration is not { } declaration) return;
        // One member may answer the same interface from two lists, a parent written out beside
        // its child in another block: said once.
        if (!_witnessWordsSaid.Add(witness)) return;

        static string Said(Visibility visibility) => visibility switch
        {
            Visibility.Public => "pub",
            Visibility.Internal => "internal",
            _ => "private",
        };
        var at = declaration switch
        {
            FunctionDecl fn => fn.NameSpan,
            StaticBindingDecl constant => constant.NameSpan,
            _ => declaration.Span,
        };
        var write = needed == Visibility.Public ? $"'pub {how}'" : $"'{how}' — no word, or 'internal'";
        _de.Report("LYR-SEM0167", Severity.Error, at,
            $"'{witness.Name}' answers '{iface.Name}.{witness.Name}' for '{typeName}' and is {Said(written)}, but "
            + $"the conformance is {Said(needed)} — as visible as '{typeName}' and '{iface.Name}' — and "
            + $"would call it where its own name is refused: write {write}",
            new DiagnosticNote(entry, "the conformance is declared here"));
    }

    private readonly HashSet<Symbol> _witnessWordsSaid = new(ReferenceEqualityComparer.Instance);

    /// <summary>Whether a conformer's own member takes the place of a generic default of this
    /// interface: in Lyric 5, for an interface that is generic in
    /// nothing — the one whose defaults are instantiated per conformer.</summary>
    private bool ReplacesGenericDefaults(TypeSymbol iface) => iface.Generics.Length == 0;

    /// <summary>Why a conformer's generic member does not answer an abstract generic one of the
    /// interface, or <c>null</c>: as many type parameters, the same constraints on each, and
    /// the signature equal once the conformer's parameters are read as the interface's.</summary>
    private string? GenericSignatureMismatch(FnType want, FunctionSymbol promised, FunctionSymbol candidate)
    {
        if (candidate.Generics.Length != promised.Generics.Length)
            return $"it takes {candidate.Generics.Length} type parameter(s), the interface's member {promised.Generics.Length}";
        var renamed = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < candidate.Generics.Length; i++)
            renamed[candidate.Generics[i]] = new TypeParamType(promised.Generics[i]);
        for (var i = 0; i < candidate.Generics.Length; i++)
        {
            var asked = promised.Generics[i].Constraints.Select(ConstraintInterface).OfType<TypeSymbol>().ToHashSet(ReferenceEqualityComparer.Instance);
            var given = candidate.Generics[i].Constraints.Select(ConstraintInterface).OfType<TypeSymbol>().ToHashSet(ReferenceEqualityComparer.Instance);
            if (!asked.SetEquals(given))
                return $"its type parameter '{candidate.Generics[i].Name}' is constrained otherwise than the interface's '{promised.Generics[i].Name}'";
        }
        var have = Substitute(FnTypeOf(candidate), renamed);
        return LyrType.Equal(want, have) ? null
            : $"it is '{TypeFacts.Display(have)}', expected '{TypeFacts.Display(want)}'";
    }

    // The parent list of an interface: every entry an interface, no chain back to the declaring
    // one, and no member redeclared. An inherited member keeps its declaring interface — a name
    // occurring twice along one chain would make the same call dispatch differently through the
    // child and through the parent, so redeclaration is refused rather than given override
    // semantics the method tables do not have.
    private void CheckInterfaceParents(InterfaceDecl decl, ModuleSymbol module)
    {
        if (decl.Interfaces.Length == 0) return;
        if (module.Members.LookupLocal(decl.Name) is not TypeSymbol self) return;

        // SEVERAL parents since 2.16. The rule before it said one, on the grounds that a parent's
        // default method needs its own slot indexes to stay valid behind a child-typed receiver.
        // Measured: they do. The dispatch table is keyed by (concrete type, interface) and the
        // lowering emits a row per interface in the closure, so every parent keeps its own slot
        // numbering and nothing is remapped. What a second parent really costs is the rule below.

        // The same repetition rule the conformance list has (3.6.0): the ENTRIES of one parent
        // list, compared as resolved types, so '[G<int>, G<string>]' stays two entries and
        // '[P, P]' is one written twice.
        var entrySeen = new List<(LyrType Type, Span Span)>();

        foreach (var node in decl.Interfaces)
        {
            if (Conformance.InterfaceOf(node, _binding) is not { } parent)
            {
                // An unknown name was the resolver's error already; a known one that is not an
                // interface is this one.
                var s = node is NamedType nt ? _binding.Resolve(nt) : null;
                if (s is ImportBindingSymbol ib) s = ib.Target;
                if (s is not null and not ErrorSymbol)
                    _de.Report("LYR-SEM0078", Severity.Error, NodeSpan(node),
                        $"only an interface can stand in the parent list of '{decl.Name}'");
                continue;
            }
            if (Conformance.WithParents(parent, _binding).Any(p => ReferenceEquals(p, self)))
            {
                _de.Report("LYR-SEM0078", Severity.Error, NodeSpan(node),
                    ReferenceEquals(parent, self)
                        ? $"interface '{decl.Name}' cannot inherit itself"
                        : $"interface '{decl.Name}' inherits itself through '{parent.Name}' — the parent chain cannot be circular");
                continue;
            }

            var entry = ResolveType(node, DeclarationScope(self));
            if (entrySeen.FirstOrDefault(e => LyrType.Equal(e.Type, entry)) is { Type: not null } first)
                _de.Report("LYR-SEM0078", Severity.Error, NodeSpan(node),
                    $"'{TypeFacts.Display(entry)}' repeats an earlier entry of this list — one "
                    + "parent, named once",
                    new DiagnosticNote(first.Span, "the first entry is here"));
            else entrySeen.Add((entry, NodeSpan(node)));
        }

        // Seeding with 'self' keeps a cyclic chain from presenting the declaring interface's own
        // members as inherited ones. The set is shared across the parents, which is what makes a
        // DIAMOND cost nothing: a shared ancestor is walked once, so its members arrive once and
        // the two paths to it are indistinguishable afterwards — as they should be, since they
        // lead to the same declaration.
        var seen = new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance) { self };
        var inherited = new Dictionary<string, (TypeSymbol Iface, FunctionSymbol Fn)>(StringComparer.Ordinal);

        // Per NODE rather than per symbol, so the clash can be reported at the entry that brought
        // the second one rather than at the whole declaration.
        foreach (var node in decl.Interfaces)
        {
            if (Conformance.InterfaceOf(node, _binding) is not { } parent) continue;

            foreach (var iface in Conformance.WithParents(parent, _binding, seen))
                foreach (var sym in iface.Members.Symbols)
                {
                    if (sym is not FunctionSymbol fn) continue;
                    if (inherited.TryAdd(fn.Name, (iface, fn))) continue;

                    // Two parents, one name, two declarations — the one thing several parents
                    // genuinely cost. A slot holds one method, and a call through the child would
                    // have to pick; there is no rule that picks correctly, so this is refused
                    // rather than resolved. (The same name reached twice through a diamond does
                    // not land here: the set above walked that ancestor once.)
                    var first = inherited[fn.Name];
                    _de.Report("LYR-SEM0079", Severity.Error, NodeSpan(node),
                        $"'{decl.Name}' inherits '{fn.Name}' from both '{first.Iface.Name}' and "
                        + $"'{iface.Name}' — one slot cannot hold two methods; rename one of them",
                        new DiagnosticNote(first.Fn.Declaration?.Span ?? default,
                            $"'{fn.Name}' is declared here"),
                        new DiagnosticNote(fn.Declaration?.Span ?? default,
                            $"and here"));
                }
        }

        foreach (var m in decl.Members)
            if (inherited.TryGetValue(m.Name, out var have))
                _de.Report("LYR-SEM0079", Severity.Error, m.Span,
                    $"'{m.Name}' redeclares a member of parent interface '{have.Iface.Name}' — "
                    + "an inherited member keeps its declaring interface; rename this one",
                    new DiagnosticNote(have.Fn.Declaration?.Span ?? default,
                        $"'{m.Name}' is declared here"));
    }

    /// <summary>A type that is an <c>Iterator</c> and <c>Closeable</c> throws in <c>close()</c> only
    /// what its <c>Error</c> allows: a loop over a generic iterator closes the
    /// instance's iterator where it is Closeable, and the one clause that covers the loop's
    /// <c>next()</c> covers that close too. Asked where a conformance to <c>Closeable</c> was
    /// verified — in the type's own list or in a block —, of the type that conforms.</summary>
    private void CheckCloseWithinError(LyrType at, TypeSymbol iface, FunctionDecl im, FunctionSymbol impl, string name, Span where)
    {
        if (_coreIterator is null || _closeable is null || !ReferenceEquals(iface, _closeable) || im.Name != "close") return;
        if (at.IsError || !Satisfies(at, _coreIterator, new NamedRef(_coreIterator))) return;
        if (FnSym(_coreIterator, "next") is not { } next) return;
        var allowed = ((FnType)Substitute(FnTypeOf(next), WithSelf(EmptySubst, _coreIterator, at))).Throws;
        if (allowed.Any(a => a.IsError)) return;
        foreach (var thrown in WitnessSignature(impl, at).Throws)
        {
            if (thrown.IsError || allowed.Any(a => ThrownCoveredBy(thrown, a, _currentModule))) continue;
            var error = allowed.Length == 0 ? "'never'" : string.Join(", ", allowed.Select(a => $"'{TypeFacts.Display(a)}'"));
            _de.Report("LYR-SEM0174", Severity.Error, impl.Declaration?.Span ?? where,
                $"'{name}.close' throws '{TypeFacts.Display(thrown)}', and the Error of the iterator '{name}' is {error} — "
                + "a Closeable iterator's close() throws only what its Error allows, so a loop that closes it is covered "
                + "by the clause that covers its next()",
                new DiagnosticNote(where, $"'{name}' is an Iterator and Closeable here"));
            return;
        }
    }

    /// <summary>Own methods plus visible extension methods, by name; the own one first.
    ///
    /// <para>ALL of them per name, not one: a type conforming to <c>Mul&lt;Vec2, Vec2&gt;</c> and
    /// <c>Mul&lt;float, Vec2&gt;</c> has two <c>mul</c>, and each conformance is served by the one
    /// whose signature it demands. Keeping a single candidate per name would report the other
    /// conformance as unimplemented against an implementation standing right there.</para></summary>
    private Dictionary<string, List<FunctionSymbol>> CandidateMethods(TypeSymbol ts, ModuleSymbol module)
    {
        var map = new Dictionary<string, List<FunctionSymbol>>();
        void Add(FunctionSymbol fn)
        {
            if (!map.TryGetValue(fn.Name, out var list)) map[fn.Name] = list = new List<FunctionSymbol>();
            if (!list.Any(f => ReferenceEquals(f, fn))) list.Add(fn);
        }

        foreach (var s in ts.Members.Symbols)
            if (s is FunctionSymbol fn) Add(fn);
        foreach (var ext in _comp.Extensions.MethodsFor(ts))
            if (_comp.Reaches(module, ext)) Add(ext.Symbol);
        return map;
    }

    private static FunctionSymbol? FnSym(TypeSymbol iface, string name) =>
        iface.Members.LookupLocal(name) as FunctionSymbol;

    // Signature comparison, invariant: arity, parameter types, return type, mut, and throws ⊆.
    /// <summary>The binding of a generic member's own parameters that makes it the plain interface
    /// member <paramref name="want"/>: its parameters and return unified with the
    /// member's, every own parameter bound, every constraint holding for what it bound. <c>null</c>
    /// where none does.</summary>
    private Dictionary<GenericParamSymbol, LyrType>? WitnessArguments(FnType want, FunctionSymbol impl, FnType have,
        Dictionary<GenericParamSymbol, LyrType>? ownerSubst = null)
    {
        if (want.Parameters.Length != have.Parameters.Length) return null;
        var found = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        using (_de.Mute())
        {
            for (var i = 0; i < want.Parameters.Length; i++) UnifyInfer(have.Parameters[i], want.Parameters[i], found, default);
            UnifyInfer(have.Return, want.Return, found, default);
        }
        var binding = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        foreach (var g in impl.Generics)
        {
            if (!found.TryGetValue(g, out var bound)) return null;
            binding[g] = bound;
        }
        var constraintSubst = ownerSubst is null
            ? binding
            : new Dictionary<GenericParamSymbol, LyrType>(binding, ReferenceEqualityComparer.Instance);
        if (ownerSubst is not null)
            foreach (var (param, bound) in ownerSubst) constraintSubst.TryAdd(param, bound);
        foreach (var g in impl.Generics)
            foreach (var c in g.Constraints)
                if (ConstraintInterface(c) is { } ci
                    && !Satisfies(binding[g], ci, Substitute(ResolveType(c, _currentModule?.Members ?? _comp.Builtins), constraintSubst)))
                    return null;
        return binding;
    }

    private Dictionary<GenericParamSymbol, LyrType>? OwnerSubstOf(FunctionSymbol member, LyrType? at)
    {
        if (at is null) return null;
        if (_comp.Extensions.BlockOf(member) is { Generics.Length: > 0 } block)
            return BlockSubstitution(block, at, open: true);
        if (at is GenericInstance gi && gi.Definition.Members.OverloadsLocal(member.Name).Any(m => ReferenceEquals(m, member)))
            return SubstMap(gi);
        return null;
    }

    /// <summary>A candidate's signature at the site's target: from a GENERIC block it speaks in that
    /// block's own parameters, which the target binds.</summary>
    private FnType WitnessSignature(FunctionSymbol impl, LyrType? at) =>
        at is not null && _comp.Extensions.BlockOf(impl) is { Generics.Length: > 0 } block
        && BlockSubstitution(block, at) is { } map
            ? (FnType)Substitute(FnTypeOf(impl), map)
            : FnTypeOf(impl);

    private string? SignatureMismatch(FnType want, FunctionDecl ifaceMethod, FunctionSymbol impl, LyrType? at = null)
    {
        var decl = (FunctionDecl)impl.Declaration!;
        // A candidate from a GENERIC block speaks in that block's own parameters: 'Pair<T>' of
        // 'extend<T :: [Equatable]> Pair<T>' is not the 'Pair<T>' of the site checking an
        // implied parent from another block. Read at this site's target, where the block's
        // parameters bind to ours.
        var have = WitnessSignature(impl, at);
        if (ifaceMethod.IsStatic != decl.IsStatic)
            return ifaceMethod.IsStatic ? "expected a static member" : "expected an instance member, found a static one";
        // A GENERIC member answers a plain one where its parameters bind to the member's:
        // 'contains<P :: [Pattern]>(p: P)' is 'Contains<char>.contains(x: char)' at
        // 'P = char', 'char' being a Pattern — read at that binding, and compared as written.
        if (impl.Generics.Length > 0 && ifaceMethod.Generics.Length == 0)
        {
            if (WitnessArguments(want, impl, have) is not { } binding)
                return $"its type parameters {string.Join(", ", impl.Generics.Select(g => $"'{g.Name}'"))} do not bind "
                       + $"to '{TypeFacts.Display(want)}' under their constraints";
            have = (FnType)Substitute(have, binding);
        }
        if (want.Parameters.Length != have.Parameters.Length)
            return $"expected {want.Parameters.Length} parameter(s), found {have.Parameters.Length}";
        for (var i = 0; i < want.Parameters.Length; i++)
            if (!LyrType.Equal(want.Parameters[i], have.Parameters[i]))
                return $"parameter {i + 1} is '{TypeFacts.Display(have.Parameters[i])}', expected '{TypeFacts.Display(want.Parameters[i])}'";
            else if (want.PlaceAt(i) != have.PlaceAt(i))
                return want.PlaceAt(i)
                    ? $"parameter {i + 1} takes a value, and the interface member's takes a place ('&')"
                    : $"parameter {i + 1} takes a place ('&'), and the interface member's takes a value";
        if (!LyrType.Equal(want.Return, have.Return))
            return $"returns '{TypeFacts.Display(have.Return)}', expected '{TypeFacts.Display(want.Return)}'";
        if (decl.IsMut && !ifaceMethod.IsMut)
            return "must not be 'mut'";
        // An implementation throws at most what the member allows: every type of its
        // set covered by the member's, both read at the conformance instance.
        if (have.Throws.FirstOrDefault(t => !want.Throws.Any(w => ThrownCoveredBy(t, w, _currentModule))) is { } extra)
            return want.Throws.Length == 0
                ? $"throws '{TypeFacts.Display(extra)}', and the interface member throws nothing"
                : $"throws '{TypeFacts.Display(extra)}', which the interface member's 'throws' does not cover";
        return null;
    }

    private static Span NodeSpan(TypeNode n) => n.Span;

    /// <summary>
    /// A second parameter of one name (<c>LYR-RES0001</c>, §7.1a).
    ///
    /// <para>It compiled. <c>fn f(x: int, x: int)</c> declared both, the first won every lookup,
    /// and the argument written for the second went nowhere — measured: <c>f(1, 2)</c> returning
    /// <c>x</c> answered 1. A second binding of a name can only replace the first or be
    /// unreachable, and both readings silently discard an argument the caller wrote out.</para>
    ///
    /// <para>The same rule as <c>LYR-RES0001</c> for a module or type body and
    /// <c>LYR-SEM0097</c> for a pattern; the parameter list was the one scope nobody had asked
    /// about. The CODE names the rule rather than the phase — the resolver never declares
    /// parameter symbols, so there is no RES-phase place to put it.</para>
    /// </summary>
    private void ReportDuplicateParameter(string name, Span at, Span? previous)
    {
        // '_' IS THE DELIBERATE NON-NAME (§7.1) and may repeat, here as in a pattern: 'fn g(_: int,
        // _: int)' says twice that it ignores an argument, which is not a collision but the way to
        // write one. A first version of this check refused it, and its own control test caught
        // that -- which is what a control is for.
        if (name == "_") return;

        _de.Report(new Diagnostic("LYR-RES0001", Severity.Error, at,
            $"'{name}' is already declared in this parameter list")
        {
            Labels = previous is { File.IsValid: true } where ? [new LabeledSpan(where, "first declared here")] : null,
        });
    }

    /// <summary>A macro takes syntax and gives syntax: every
    /// parameter and the result are types of <c>std.syntax</c>, or arrays of them; no type
    /// parameters, since a site hands over trees, not values with types.</summary>
    private void CheckMacroSignature(FunctionDecl fn)
    {
        var syntax = _comp.FindModule(["std", "syntax"]);
        var file = syntax is null ? FileId.None : _comp.AstOf(syntax).Span.File;
        bool Syntactic(TypeNode t) => t switch
        {
            ArrayType a => Syntactic(a.Element),
            NamedType n => (_binding.Resolve(n) is ImportBindingSymbol { Target: var imported } ? imported : _binding.Resolve(n)) is TypeSymbol { Declaration: { } d } && d.Span.File == file,
            _ => false,
        };
        foreach (var p in fn.Parameters)
            if (!Syntactic(p.Type))
                _de.Report("LYR-SEM0186", Severity.Error, p.Type.Span,
                    $"a macro takes syntax: '{p.Name}' needs a type of std.syntax (Expr, Block, Ident, Literal, Type, Stmt[] ...), as what a site hands over is a tree, not a value");
        if (fn.ReturnType is null || !Syntactic(fn.ReturnType))
            _de.Report("LYR-SEM0186", Severity.Error, fn.ReturnType?.Span ?? fn.NameSpan,
                $"a macro gives syntax back: '{fn.Name}' needs a return type of std.syntax (Expr, Stmt[], Block, Decl ...), which is what stands at the site");
        if (fn.Generics.Length > 0)
            _de.Report("LYR-SEM0186", Severity.Error, fn.Generics[0].Span, $"a macro has no type parameters: '{fn.Name}' sees syntax, which carries no types");
        // an attribute macro: its first parameter a declaration, its result one or several
        if (fn.Parameters.Length > 0 && IsDeclarationKind(fn.Parameters[0].Type) && fn.ReturnType is { } ret && Syntactic(ret)
            && !(ret is NamedType { Path: ["Decl"] } or ArrayType { Element: NamedType { Path: ["Decl"] } }))
            _de.Report("LYR-SEM0186", Severity.Error, ret.Span,
                $"an attribute macro gives declarations back: '{fn.Name}' takes a declaration and sits on one, so its result is a 'Decl' or a 'Decl[]' that stands in the declaration's place");
    }

    /// <summary>Whether a parameter type names a declaration of std.syntax: the marker of an
    /// attribute macro.</summary>
    private static bool IsDeclarationKind(TypeNode type) =>
        type is NamedType { Path: ["Decl" or "StructDecl" or "ClassDecl" or "FnDecl" or "EnumDecl" or "InterfaceDecl" or "ExtendDecl" or "LetDecl"] };

    /// <summary><c>quote { ... }</c>: a value of std.syntax - an Expr for a
    /// lone tail, Stmt[] or Block for statements, Decl or Decl[] for declarations, the expected type
    /// deciding where the content allows two. The splices are checked as the function's code,
    /// each against its position in the content: a name takes an Ident, a statement of its own
    /// takes statements, a block or an expression, an expression takes an expression, a name, a
    /// literal or a block.</summary>
    private LyrType CheckQuote(QuoteExpr q, SymbolTable scope, LyrType? expected)
    {
        var syntax = _comp.FindModule(["std", "syntax"]);
        if (syntax is null)
            return Report(q.Span, "LYR-SEM0194", "'quote' builds a tree of std.syntax, which this program does not reach — 'import std.syntax;' first");
        LyrType Of(string name) => syntax.Members.LookupLocal(name) is TypeSymbol t ? new NamedRef(t) : LyrType.Error;
        string? KindOf(LyrType? t) => t switch
        {
            NamedRef { Symbol: var s } when ReferenceEquals(syntax.Members.LookupLocal(s.Name), s) => s.Name,
            ArrayOf { Element: NamedRef { Symbol: var s } } when ReferenceEquals(syntax.Members.LookupLocal(s.Name), s) => s.Name + "[]",
            _ => null,
        };
        var positions = SplicePositions(q);
        for (var i = 0; i < q.Splices.Length; i++)
        {
            var type = CheckExpr(q.Splices[i], scope);
            if (type.IsError) continue;
            var kind = KindOf(type);
            var position = positions.GetValueOrDefault(i, "expression");
            var allowed = position switch
            {
                "name" => kind is "Ident",
                "type" => kind is "Type",
                "statement" => kind is "Stmt" or "Stmt[]" or "Block" or "Expr" or "Ident" or "Literal",
                _ => kind is "Expr" or "Ident" or "Literal" or "Block",
            };
            if (!allowed)
                _de.Report("LYR-SEM0193", Severity.Error, q.Splices[i].Span,
                    $"a splice in {position} position takes " + position switch
                    {
                        "name" => "an Ident",
                        "type" => "a Type",
                        "statement" => "statements, a block, an expression, a name or a literal",
                        _ => "an expression, a name, a literal or a block",
                    } + $" of std.syntax, not a '{TypeFacts.Display(type)}'");
        }
        _result.NoteQuote(q, _currentModule?.FullName ?? "");
        // A free name of the content is this module's wherever the tree ends up (rule 8): an
        // import it names is used here, though the content is checked nowhere.
        if (_currentModule is { } home)
        {
            void Mark(string name)
            {
                if (home.Members.LookupLocal(name) is ImportBindingSymbol imported) _binding.MarkQualifier(q.Span.File, imported);
            }
            void Walk(Node node)
            {
                switch (node)
                {
                    case IdentifierExpr id: Mark(id.Name); break;
                    case NamedType { Path: [var head, ..] }: Mark(head); break;
                    case SpliceExpr: return; // the function's code, checked above
                }
                foreach (var child in AstChildren.Of(node)) Walk(child);
            }
            foreach (var n in q.Content) Walk(n);
        }
        if (q.Declarations)
            return q.Content.Length == 1 && KindOf(expected) == "Decl" ? Of("Decl") : new ArrayOf(Of("Decl"));
        var wanted = KindOf(expected);
        if (q.Content is [TailExprStmt] && wanted is not ("Stmt[]" or "Block")) return Of("Expr");
        if (wanted == "Block") return Of("Block");
        return new ArrayOf(Of("Stmt"));
    }

    /// <summary>Where each splice of a quote stands: a name ("#i" as a declaration's name), a
    /// statement of its own, or an expression.</summary>
    private static Dictionary<int, string> SplicePositions(QuoteExpr q)
    {
        var positions = new Dictionary<int, string>();
        void Walk(Node node)
        {
            switch (node)
            {
                case INamedDecl { Name: ['#', .. var digits] } when int.TryParse(digits, out var named):
                    positions[named] = "name";
                    break;
                case NamedType { Path: [['#', .. var typeDigits]] } when int.TryParse(typeDigits, out var typed):
                    positions[typed] = "type";
                    break;
                case ExprStmt { Expr: SpliceExpr s }:
                    positions[s.Index] = "statement";
                    break;
                case TailExprStmt { Expr: SpliceExpr s }:
                    positions[s.Index] = "statement";
                    break;
                case SpliceExpr s:
                    positions.TryAdd(s.Index, "expression");
                    return; // its inner is the function's code, not the content's
            }
            foreach (var child in AstChildren.Of(node)) Walk(child);
        }
        foreach (var n in q.Content) Walk(n);
        return positions;
    }

    /// <summary>The scope of the module a quote wrote a name in, or <c>null</c>.</summary>
    private SymbolTable? HomeScope(string module) => _comp.FindModule(module.Split('.'))?.Members;

    /// <summary>The macro a bare name means here, or <c>null</c>.</summary>
    private static FunctionSymbol? MacroNamed(string name, SymbolTable scope) => scope.Lookup(name) switch
    {
        FunctionSymbol { IsMacro: true } f => f,
        ImportBindingSymbol { Target: FunctionSymbol { IsMacro: true } f } => f,
        _ => null,
    };

    private void CheckFunction(FunctionDecl fn, SymbolTable outerScope, LyrType? thisType)
    {
        CompilerPosition.At("checking", fn.Name, fn.Span);
        var savedReturn = _currentReturn;
        var savedYield = _currentYield;
        var savedThis = _currentThis;
        var savedNarrowed = _narrowed;
        var savedContextless = _contextless;
        var savedOuter = _outerFunction;
        _outerFunction ??= fn;
        var errorsBefore = _de.ErrorCount;
        _currentThis = thisType;
        _narrowed = new(ReferenceEqualityComparer.Instance);
        _contextless = [];

        var scope = new SymbolTable(outerScope);
        // The function's own type parameters (fn map<U>) go into the body scope. Signature types are
        // already bound by the resolver, but body types (let x: U) resolve through this scope only.
        if (outerScope.FunctionFor(fn.Name, fn) is { } fsym)
            foreach (var g in fsym.Generics) scope.TryDeclare(g);
        foreach (var p in fn.Parameters)
        {
            var pt = ValueTypeAt(ResolveType(p.Type, scope), p.Type.Span);
            var ps = new ParameterSymbol(p.Name, pt, p) { IsPlace = p.IsPlace };
            if (!scope.TryDeclare(ps))
                ReportDuplicateParameter(p.Name, p.Span,
                    Array.Find(fn.Parameters, q => q.Name == p.Name && !ReferenceEquals(q, p))?.Span);
            _result.BindRef(p, ps); // for definite-assignment analysis
            // A place comes from the caller (03 §2.3a): a default and a 'params' array are values
            // the call makes, no place anyone holds.
            if (p.IsPlace && (p.Default is not null || p.IsParams))
                _de.Report("LYR-SEM0156", Severity.Error, p.Span, p.IsParams
                    ? $"'{p.Name}' takes a place, and {(p.IsEllipsis ? "a variadic parameter" : "'params'")} collects values into an array the call makes — no place of the caller's"
                    : $"'{p.Name}' takes a place, and a default is a value the call makes — no place of the caller's");
            if (p.Attributes.Length > 0) CheckParameterAttributes(fn, p, pt, outerScope);
            if (p.Default is not null)
            {
                CheckAssignable(p.Default, CheckExpr(p.Default, scope, pt), pt, p.Span);
                // A default runs at the call, before the receiver is anyone's: it may
                // read the parameters before it and nothing of 'this'. The sema sees the method's
                // scope here, so without this walk the lowering met 'this' outside a method.
                if (Descendants(p.Default).OfType<ThisExpr>().FirstOrDefault() is { } receiver)
                    _de.Report("LYR-SEM0120", Severity.Error, receiver.Span,
                        $"a default of '{p.Name}' cannot read 'this' — it is evaluated at the call, "
                        + "before the receiver; it may read the parameters before it");
            }
        }
        _currentReturn = fn.ReturnType is not null ? ValueTypeAt(ResolveType(fn.ReturnType, scope), fn.ReturnType.Span) : LyrType.Void;
        // Coroutine — 'Coroutine<…>' and a yield of its own: the body never produces the
        // coroutine value, which the runtime builds at the call. Its 'return' gives the coroutine's
        // result, so coverage asks for one where the result is not void; the yield context
        // comes besides. A function that returns a coroutine without yielding is an ordinary one.
        var coroutine = _currentReturn is CoroutineOf co && CoroutineShape.IsCoroutine(fn) ? co : null;
        // Its body runs after the call has returned, when the caller's place may be gone (03 §2.3a).
        if (coroutine is not null && fn.Parameters.FirstOrDefault(p => p.IsPlace) is { } held)
            _de.Report("LYR-SEM0158", Severity.Error, held.Span,
                $"'{held.Name}' takes a place, and '{fn.Name}' is a coroutine: its body runs after the call "
                + "has returned, when the place may be gone");
        _currentYield = coroutine?.Yield;
        var result = coroutine?.Result;
        // A generator's clause is its coroutine's (10 §1 rule 6): it has nobody else to belong to.
        // Where a clause leaves open whose it is, the body is not held to the return type:
        // whichever was meant, a mismatch there would be a second message about one mistake.
        if (fn.Throws is { } whose && coroutine is null && LeavesOpenWhoseThrows(_currentReturn, fn.ReturnGrouped, whose))
            _currentReturn = LyrType.Error;
        CheckThrowsClause(fn, scope);

        if (fn.Body is not null)
        {
            CheckBlock(fn.Body, scope);
            if (!TypeFacts.IsVoid(result ?? _currentReturn) && !Flow.AlwaysReturns(fn.Body, _result))
                _de.Report("LYR-SEM0017", Severity.Error, fn.Span, _currentReturn is NeverType
                    ? $"'{fn.Name}' returns 'never', and a path of it ends — end every path in a throw, a panic or a call that does not return"
                    : result is not null
                        ? $"not all code paths of '{fn.Name}' return the coroutine's result, '{TypeFacts.Display(result)}'"
                        : $"not all code paths of '{fn.Name}' return a value");
        }

        JudgeContextless(errorsBefore);
        _contextless = savedContextless;
        _currentReturn = savedReturn;
        _currentYield = savedYield;
        _currentThis = savedThis;
        _narrowed = savedNarrowed;
        _outerFunction = savedOuter;
    }

    /// <summary>The empty array literals of the unit being checked — a function, or the rest of the
    /// program: globals, constants, defaults — that no position gave an element type while they
    /// were checked. A later step may still give one (an argument's, through
    /// <see cref="AdaptEmptyArray"/>), so they are judged when the unit is done.</summary>
    private List<ArrayLitExpr> _contextless = [];

    /// <summary>
    /// A <c>[]</c> whose position gives it no element type is refused at the literal (03 §5.1
    /// rule 2): the target of an index or a member, an operand of <c>+</c>, a hole of an f-string,
    /// a <c>for</c>'s iterable. Its type stayed an array of the error type, which no one had
    /// reported — and the lowering died on it as an internal exception.
    /// <para>Only where the unit is otherwise sound: a binding says <c>LYR-SEM0010</c> of its own
    /// <c>[]</c>, an inference or <c>[] == []</c> <c>LYR-SEM0060</c>, and any error stops the build
    /// before the lowering anyway — a second line would be about the same mistake.</para>
    /// </summary>
    private void JudgeContextless(int errorsBefore)
    {
        if (_de.ErrorCount != errorsBefore) return;
        // A literal checked twice — the target of a call, a hole of an f-string — is one literal.
        foreach (var literal in _contextless.Distinct(ReferenceEqualityComparer.Instance).Cast<ArrayLitExpr>())
            if (Unfixed(_result.TypeOf(literal)) is not null)
                _de.Report("LYR-SEM0060", Severity.Error, literal.Span,
                    "'[]' fixes no type of its own, and nothing here gives it one — write one: 'let none: int[] = [];'");
    }

    // --- statements ---

    private void CheckBlock(Block block, SymbolTable parent)
    {
        var scope = new SymbolTable(parent);
        var savedNarrowed = new Dictionary<Symbol, LyrType>(_narrowed, ReferenceEqualityComparer.Instance);
        var savedLocalImports = _activeLocalImports.Count;
        _walked.Add(new Dictionary<Symbol, Span>(ReferenceEqualityComparer.Instance));
        if (block.Unsafe is { } word)
        {
            // within another, the word says nothing the outer one does not
            if (_unsafeDepth > 0)
                _de.Report("LYR-SEM0234", Severity.Warning, word,
                    "this block stands within an 'unsafe' block already, which covers what it holds; drop the word");
            _unsafeDepth++;
            _unsafeOperations.Add(0);
        }
        try
        {
            foreach (var stmt in block.Statements) CheckStmt(stmt, scope);
        }
        finally
        {
            if (_activeLocalImports.Count > savedLocalImports)
                _activeLocalImports.RemoveRange(savedLocalImports, _activeLocalImports.Count - savedLocalImports);
            if (block.Unsafe is { } closing)
            {
                _unsafeDepth--;
                var operations = _unsafeOperations[^1];
                _unsafeOperations.RemoveAt(_unsafeOperations.Count - 1);
                if (operations == 0 && _unsafeDepth == 0)
                    _de.Report("LYR-SEM0234", Severity.Warning, closing,
                        "this 'unsafe' block calls none of std.ffi's memory operations, so the word says nothing; drop it");
            }
        }
        _walked.RemoveAt(_walked.Count - 1); // a loop inside ran or did not: it speaks for no statement after the block
        EndScope(savedNarrowed); // narrowings established inside the block by an early exit end here
    }

    /// <summary>How many <c>unsafe { … }</c> blocks enclose what is checked: within one,
    /// <c>std.ffi</c>'s memory operations may be called.</summary>
    private int _unsafeDepth;

    /// <summary>Per enclosing <c>unsafe</c> block, innermost last, how many memory operations it
    /// holds so far — one in an inner block counts for every block around it.</summary>
    private readonly List<int> _unsafeOperations = [];

    /// <summary>
    /// <c>Callback&lt;C&gt;.new(closure)</c>: <c>C</c> is a C function's type whose first or last
    /// parameter is the <c>Ptr&lt;void&gt;</c> C hands back; the closure is a Lyric function of the
    /// others, which throws nothing. The type it takes, and where the userdata stands for the
    /// lowering; <c>null</c> for any other call, and where <c>C</c> is refused.
    /// </summary>
    private FnType? CallbackClosureType(FnType fn, FunctionDecl? decl, CallExpr call)
    {
        if (decl is null || _comp.FindModule(["std", "ffi"])?.Members.LookupLocal("Callback") is not TypeSymbol callback
            || !ReferenceEquals(callback.Members.LookupLocal("new")?.Declaration, decl)
            || fn.Return is not GenericInstance { Arguments: [var c] } || c.IsError || MentionsTypeParam(c))
            return null;
        if (c is not FnType { IsC: true } cFunction)
        {
            _de.Report("LYR-SEM0099", Severity.Error, call.Span,
                $"a Callback's type is the C function's, 'extern \"C\" fn(…)', not '{TypeFacts.Display(c)}'");
            return null;
        }
        bool IsUserdata(LyrType t) => t is GenericInstance { Arguments: [PrimitiveType { Kind: PrimitiveKind.Void }] } p
                                      && IsFfiType(p.Definition, "Ptr");
        var parameters = cFunction.Parameters;
        var first = parameters.Length > 0 && IsUserdata(parameters[0]);
        var last = parameters.Length > 1 && IsUserdata(parameters[^1]);
        if (first == last)
        {
            _de.Report("LYR-SEM0099", Severity.Error, call.Span,
                first
                    ? $"'{TypeFacts.Display(c)}' has a 'Ptr<void>' first and last — the userdata is one of them: "
                      + "type the other as what it points at"
                    : $"'{TypeFacts.Display(c)}' has no userdata — its first or last parameter is the 'Ptr<void>' C hands back");
            return null;
        }
        var at = first ? 0 : parameters.Length - 1;
        _result.SetCallbackUserdata(call, at);
        return new FnType([.. parameters.Where((_, i) => i != at)], cFunction.Return);
    }

    /// <summary><c>lib.symbol&lt;F&gt;(name)</c> of <c>std.ffi</c>'s <c>Library</c>: <c>F</c> is a C
    /// function's type, which the address of the symbol is a value of.</summary>
    private void CheckLibrarySymbol(FnType fn, FunctionDecl? decl, CallExpr call)
    {
        if (decl is null || _comp.FindModule(["std", "ffi"])?.Members.LookupLocal("Library") is not TypeSymbol library)
            return;
        if (ReferenceEquals(library.Members.LookupLocal("verifyInterface")?.Declaration, decl))
        {
            var targs = _result.TypeArgumentsOf(call);
            if (targs.Length == 1 && !targs[0].IsError && !MentionsTypeParam(targs[0]))
            {
                if (targs[0] is not NamedRef { Symbol: { Kind: TypeSymbolKind.Interface } iface }
                    || iface.Declaration is not InterfaceDecl ifaceDecl
                    || !ifaceDecl.Attributes.Any(a => a.Path is ["Layout"] && a.Positional is IdentifierExpr { Name: "C" }))
                    _de.Report("LYR-SEM0099", Severity.Error, call.Span,
                        $"ABI verification expects a '@Layout(C)' interface, not '{TypeFacts.Display(targs[0])}'");
            }
            return;
        }
        if (!ReferenceEquals(library.Members.LookupLocal("symbol")?.Declaration, decl)
            || fn.Return is not Optional { Inner: var f } || f.IsError || MentionsTypeParam(f))
            return;
        if (f is FnType { IsC: true })
            _result.SetLibrarySymbol(call);
        else
            _de.Report("LYR-SEM0099", Severity.Error, call.Span,
                $"a library's symbol is a C function, 'extern \"C\" fn(…)', not '{TypeFacts.Display(f)}'");
    }

    /// <summary>
    /// <c>std.ffi</c>'s memory operations — a pointer's <c>read</c>, <c>write</c>,
    /// <c>offset</c> and <c>cast</c>, <c>alloc</c> and <c>free</c> — the closed list of what holds
    /// to what the compiler cannot see: within an <c>unsafe</c> block only. What is read or
    /// written is what C holds, as a field of a <c>@Layout(C)</c> struct is.
    /// </summary>
    private void CheckUnsafeCall(CallExpr call, FnType fn, FunctionDecl? decl)
    {
        if (decl is null || _comp.FindModule(["std", "ffi"])?.Members is not { } ffi) return;
        var ptr = ffi.LookupLocal("Ptr") as TypeSymbol;
        string? operation = null;
        foreach (var name in (string[])["read", "write", "offset", "cast", "fromAddress", "of"])
            if (ReferenceEquals(ptr?.Members.LookupLocal(name)?.Declaration, decl)) operation = $"Ptr.{name}";
        foreach (var name in (string[])["alloc", "free", "copyBytes"])
            if (ReferenceEquals(ffi.LookupLocal(name)?.Declaration, decl)) operation = name;
        var handle = ffi.LookupLocal("GcHandle") as TypeSymbol;
        if (ReferenceEquals(handle?.Members.LookupLocal("from")?.Declaration, decl)) operation = "GcHandle.from";
        // a handle holds an object: what the collector keeps by a root
        if (ReferenceEquals(handle?.Members.LookupLocal("pin")?.Declaration, decl)
            && fn.Parameters is [{ IsError: false } held] && !MentionsTypeParam(held)
            && held is not (NamedRef { Symbol.Kind: TypeSymbolKind.Class } or GenericInstance { Definition.Kind: TypeSymbolKind.Class }))
            _de.Report("LYR-SEM0099", Severity.Error, call.Span,
                $"a GcHandle holds an object of a class, which the collector keeps by its handle — not a '{TypeFacts.Display(held)}'");
        if (operation is null) return;
        for (var i = 0; i < _unsafeOperations.Count; i++) _unsafeOperations[i]++;
        if (_unsafeDepth == 0)
            _de.Report("LYR-SEM0233", Severity.Error, call.Span,
                $"'{operation}' holds to what the compiler cannot see — that the memory is there and of its type: "
                + "call it in an 'unsafe { … }' block");
        var moved = operation switch
        {
            "Ptr.read" => fn.Return,
            "Ptr.write" => fn.Parameters.Length > 0 ? fn.Parameters[0] : null,
            "Ptr.of" => fn.Parameters.Length > 0 ? fn.Parameters[0] : null,
            "alloc" => fn.Return is GenericInstance { Arguments: [var element] } ? element : null,
            _ => null,
        };
        if (moved is { IsError: false } && !MentionsTypeParam(moved) && CFault(moved, CSite.Field) is { } fault)
            _de.Report("LYR-SEM0099", Severity.Error, call.Span,
                $"'{operation}' moves a '{TypeFacts.Display(moved)}', which C does not hold — {fault}");
    }

    /// <summary>The iterator bindings a loop walked, one frame per block being checked (07 §2
    /// rule 4): a later loop over one of them, in that block or an inner one, goes on where the
    /// earlier stopped.</summary>
    private readonly List<Dictionary<Symbol, Span>> _walked = [];

    /// <summary>
    /// Leaves a region: the narrowings it ESTABLISHED end with it, the ones it ENDED stay ended.
    ///
    /// <para>The distinction is the whole point. An assignment ends a narrowing "from that point
    /// on" (§7.4), and restoring the state before the region wholesale undid exactly that: after
    /// <c>if (o != null) { if (c) { o = null; } … }</c> the sema believed <c>o</c> was still an
    /// <c>int</c>, typed <c>o + 1</c>, and the program panicked with <c>LYR-VM0007</c> — a sound
    /// analysis reporting nothing about a program that cannot run.</para>
    /// </summary>
    private void EndScope(Dictionary<Symbol, LyrType> before)
    {
        foreach (var symbol in before.Keys.ToList())
            if (!_narrowed.ContainsKey(symbol)) before.Remove(symbol);
        _narrowed = before;
    }

    private void CheckStmt(Stmt stmt, SymbolTable scope)
    {
        PollCancel();
        // Statements inside statements do not count toward the bound; they end where the stack ends.
        if (!StackGuard.HasRoom()) throw new NestingTooDeep(stmt.Span);
        switch (stmt)
        {
            case Block b: CheckBlock(b, scope); break;
            case ImportStmt impStmt:
                if (_currentModule is not null)
                {
                    Lyric.Resolver.Resolver.ResolveLocalImport(_comp, _comp.Sources, _de, _currentModule, impStmt.Import, scope,
                        binding => _result.RecordLocalImportBinding(impStmt.Import, binding));
                    var importedMods = _comp.ImportedModules(_currentModule, impStmt.Import).ToList();
                    if (importedMods.Count > 0)
                    {
                        _activeLocalImports.AddRange(importedMods);
                        _result.RecordLocalImportModules(impStmt.Import, importedMods);
                    }
                }
                break;
            // The tail of a value block: checked against the context the block stands in, so a
            // literal tail adapts like an expression arm would (§3.1). Its type is read back by
            // whoever owns the block — a match arm, a lambda — through the side table.
            case TailExprStmt tail: CheckExpr(tail.Expr, scope, _tailExpected); break;
            case BindingStmt bnd: CheckBinding(bnd, scope); break;
            case DestructuringStmt d: CheckDestructuring(d, scope); break;
            case LetPatternStmt lp: CheckLetPattern(lp, scope); break;
            case IfStmt f: CheckIf(f, scope); break;
            case WhileStmt w: InLoop(new LoopContext(false, w.Label, null), () => CheckWhile(w, scope)); break;
            case DoWhileStmt d:
                InLoop(new LoopContext(false, d.Label, null), () => { CheckBlock(d.Body, scope); CheckCondition(d.Condition, scope); });
                break;
            case ForInStmt fo: InLoop(new LoopContext(false, fo.Label, null), () => CheckForIn(fo, scope)); break;
            case ReturnStmt r:
                // the function's result is no measure for it: what it returns is checked as a value only
                if (_deferFloor >= 0)
                {
                    _de.Report("LYR-SEM0236", Severity.Error, r.Span,
                        "'return' in a 'defer' body — the body runs while its scope is being left, and has nowhere to return to");
                    if (r.Value is not null) CheckExpr(r.Value, scope);
                    break;
                }
                // In a coroutine 'return' ends the body with the coroutine's result: a value
                // where the type names one, 'Coroutine<Y, R>'; a bare 'return;' where it does not.
                if (_currentYield is not null && _currentReturn is CoroutineOf ending)
                {
                    if (r.Value is not null && TypeFacts.IsVoid(ending.Result))
                    {
                        CheckExpr(r.Value, scope);
                        _de.Report("LYR-SEM0039", Severity.Error, r.Span,
                            $"'{TypeFacts.Display(ending)}' returns nothing: its body ends with a bare 'return;' — "
                            + "a coroutine that returns a value says what in its type, 'Coroutine<Y, R>'");
                    }
                    else if (r.Value is not null)
                        CheckAssignable(r.Value, CheckExpr(r.Value, scope, ending.Result), ending.Result, r.Span);
                    else if (!TypeFacts.IsVoid(ending.Result) && !ending.Result.IsError)
                        _de.Report("LYR-SEM0226", Severity.Error, r.Span,
                            $"'return' without a value in a coroutine whose result is '{TypeFacts.Display(ending.Result)}'");
                }
                // A block lambda inferring its return type: the returns are COLLECTED here and
                // unified afterwards — there is nothing to check assignability against yet.
                else if (_returnInference is { } inferred)
                    inferred.Add(r.Value is not null ? CheckExpr(r.Value, scope) : LyrType.Void);
                // A function returning 'never' does not return: a 'return' would — unless
                // what it returns does not return either.
                else if (_currentReturn is NeverType)
                {
                    if (r.Value is null || CheckExpr(r.Value, scope) is not NeverType)
                        _de.Report("LYR-SEM0146", Severity.Error, r.Span,
                            "a function returning 'never' does not return — end the path in a throw, a panic or a call that does not return");
                }
                else if (r.Value is not null) CheckAssignable(r.Value, CheckExpr(r.Value, scope, _currentReturn), _currentReturn, r.Span);
                else if (!TypeFacts.IsVoid(_currentReturn) && !_currentReturn.IsError)
                    _de.Report("LYR-SEM0226", Severity.Error, r.Span, "return without a value in a non-void function");
                break;
            case ExprStmt es:
            {
                var savedStatement = _statementValue;
                _statementValue = es.Expr;
                CheckExpr(es.Expr, scope);
                _statementValue = savedStatement;
                // '[];' has no effect, which is what SemaRules says of it (LYR-SEM0022); the
                // missing type is the same mistake.
                if (es.Expr is ArrayLitExpr { Elements.Length: 0 } dropped) _contextless.RemoveAll(l => ReferenceEquals(l, dropped));
                break;
            }
            case ThrowStmt t:
                CheckThrown(CheckExpr(t.Value, scope), t.Span);
                break;
            case YieldStmt y:
                // Since 4.0 'yield' is legal in EVERY function (§10a): which chain it suspends
                // is a runtime fact, so outside a coroutine body the value is typed as what it
                // is — there is no context to adapt against — and the meeting with the chain is
                // checked where it happens, by panic. Inside a body the chain IS known, so the
                // static check stays: the better error, kept, and the half of LYR-SEM0038 that
                // survives the 4.0 narrowing.
                var yv = y.Value is not null ? CheckExpr(y.Value, scope, _yieldInference is null ? _currentYield : null) : null;
                if (_currentYield is null)
                    break;
                // A yield of the body: where 'close()' finds the coroutine suspended, it throws
                // 'Cancelled' — a site the exception analysis covers by the body itself.
                _result.MarkBodyYield(y);
                // A generator lambda without a coroutine context collects its yields: they give its 'Y'.
                if (_yieldInference is { } yieldsSoFar)
                {
                    yieldsSoFar.Add(yv ?? LyrType.Void);
                    break;
                }
                if (yv is null)
                {
                    if (!TypeFacts.IsVoid(_currentYield) && !_currentYield.IsError)
                        _de.Report("LYR-SEM0038", Severity.Error, y.Span,
                            $"'yield' without a value requires 'Coroutine<void>', this coroutine yields '{TypeFacts.Display(_currentYield)}'");
                }
                else CheckAssignable(y.Value!, yv, _currentYield, y.Span);
                break;
            case DeferStmt de:
            {
                var savedFloor = _deferFloor;
                _deferFloor = _loops.Count;
                try { CheckStmt(de.Body, scope); }
                finally { _deferFloor = savedFloor; }
                break;
            }
            case TryStmt tr:
                CheckBlock(tr.Body, scope);
                CheckClauses(tr.Body, tr.Catches, scope, (clause, catchScope) => CheckBlock(clause.Body, catchScope));
                break;
            case MatchStmt m: CheckMatch(m, m.Scrutinee, m.Arms, scope, asExpression: false); break;
            case BreakStmt br: CheckBreak(br, scope); break;
            case ContinueStmt co:
                if (co.Label is null && _loops.Count == 0)
                    _de.Report("LYR-SEM0147", Severity.Error, co.Span,
                        "'continue' stands outside a loop — a lambda's body is no part of the loop around the lambda");
                else if (TargetOf(co.Label) is { } continued && LeavesDefer(continued))
                    _de.Report("LYR-SEM0236", Severity.Error, co.Span,
                        "'continue' in a 'defer' body goes to a loop around the 'defer' — the body runs while its scope is being left");
                break;
            // an error statement needs no check.
        }
    }

    private void CheckBinding(BindingStmt bnd, SymbolTable scope)
    {
        // a local 'fn': bound before its lambda is checked, which calls it
        if (bnd.LocalFunction && bnd.Type is not null && bnd.Initializer is not null)
        {
            var fnType = ValueTypeAt(ResolveType(bnd.Type, scope), bnd.Type.Span);
            var self = new LocalSymbol(bnd.Name, fnType, false, bnd);
            DeclareLocal(self, bnd, scope);
            CheckAssignable(bnd.Initializer, CheckExpr(bnd.Initializer, scope, fnType), fnType, bnd.Span);
            return;
        }
        var declared = bnd.Type is not null ? ValueTypeAt(ResolveType(bnd.Type, scope), bnd.Type.Span) : null;
        var quiet = _de.ErrorCount;
        var initT = bnd.Initializer is not null ? CheckExpr(bnd.Initializer, scope, declared) : null;
        quiet = _de.ErrorCount - quiet;

        LyrType type;
        if (declared is not null && initT is not null) { CheckBindingAssignable(bnd.Initializer!, initT, declared, bnd.Span, bnd.Type); type = declared; }
        else if (declared is not null) type = declared;
        // 'null' and '[]' fix no type of their own (§7.1 of the specification). Without this
        // report the null type or the empty array's error element flowed SILENTLY into the
        // lowering, which died on it as an internal exception — a crash for a two-line program.
        else if (quiet == 0 && Unfixed(initT) is { } nothing)
        {
            _de.Report("LYR-SEM0010", Severity.Error, bnd.Span,
                $"binding '{bnd.Name}' needs a type — '{nothing}' fixes none on its own");
            type = LyrType.Error;
        }
        else if (initT is not null) type = initT;
        else { _de.Report("LYR-SEM0010", Severity.Error, bnd.Span, $"binding '{bnd.Name}' needs a type or an initializer"); type = LyrType.Error; }

        var local = new LocalSymbol(bnd.Name, type, bnd.IsMutable, bnd);
        DeclareLocal(local, bnd, scope);

        // 'using let': what it binds is Closeable, and the close it owes its
        // scope is checked as the defer it is — a site of this scope, the keyword its mark.
        if (bnd.Cleanup is { } cleanup && !type.IsError)
        {
            // A coroutine is Closeable — by its built-in 'close()', not through a table.
            if (type is CoroutineOf && _cancelled is not null
                || _closeable is not null && ThrownCoveredBy(type, new NamedRef(_closeable), _currentModule))
                CheckStmt(cleanup, scope);
            else
                _de.Report("LYR-SEM0143", Severity.Error, cleanup.Span,
                    $"'using' closes what it binds — '{TypeFacts.Display(type)}' is no 'Closeable'");
        }
    }

    /// <summary>A binding's name into its scope, once, and its symbol on its node.</summary>
    private void DeclareLocal(LocalSymbol local, BindingStmt bnd, SymbolTable scope)
    {
        // A name is bound once in a scope (Lyric 5; decided 2026-10-07, N1a). The table kept the first
        // binding and refused the second without a word, so the name went on meaning the first; a
        // block's own binding may still hide an outer one — another scope. A parameter counts as
        // bound in the body's own block, whose table is the parameters' child (decided the same day,
        // as C#, Java and Go have it): a 'let' of its name there hid it in silence.
        var fresh = scope.TryDeclare(local);
        // '_' binds nothing (09 §1 rule 1): 'let _ = f();' twice in a block keeps two values
        // nobody reads, and is no name bound twice
        if (bnd.Name != "_")
        {
            if (!fresh)
            {
                var prev = scope.LookupLocal(bnd.Name)?.Declaration;
                var prevAt = DeclNameSpan(prev, default);
                _de.Report(new Diagnostic("LYR-SEM0176", Severity.Error, bnd.NameSpan,
                    $"'{bnd.Name}' is bound in this scope already — give the second binding another name, or a block of its own")
                {
                    Labels = prevAt.File.IsValid ? [new LabeledSpan(prevAt, "first bound here")] : null,
                });
            }
            else if (scope.Parent?.LookupLocal(bnd.Name) is ParameterSymbol existingParam)
            {
                var paramAt = DeclNameSpan(existingParam.Declaration, default);
                _de.Report(new Diagnostic("LYR-SEM0176", Severity.Error, bnd.NameSpan,
                    $"'{bnd.Name}' is a parameter, bound in this block already — give the binding another name, or a block of its own")
                {
                    Labels = paramAt.File.IsValid ? [new LabeledSpan(paramAt, "parameter declared here")] : null,
                });
            }
        }
        _result.BindRef(bnd, local); // for definite-assignment analysis
    }

    /// <summary>
    /// The written form inside an inferred type that fixes NO type — <c>"null"</c> or <c>"[]"</c> —
    /// or <c>null</c> when the type is fixed and the binding needs no annotation.
    ///
    /// <para>ASKED OF THE TYPE, NOT OF THE WRITTEN FORM. The test used to be syntactic —
    /// "is the initializer an empty array literal" — and therefore saw only the outermost one.
    /// Six shapes got past it and died in the lowering as an internal exception:
    /// <c>[[]]</c>, <c>[[[]]]</c>, <c>(1, [])</c>, <c>[null]</c>, <c>([], [])</c> and the same at
    /// module level. The unfixed element sits at an arbitrary depth, so the depth is where it is
    /// looked for.</para>
    ///
    /// <para>A BARE <see cref="ErrorType"/> answers <c>null</c> deliberately: reached through an
    /// array it is the empty literal's marker and <c>"[]"</c> names it, but standing alone it is
    /// some other failure and this diagnostic would guess at its cause. The caller asks only when
    /// the initializer reported nothing, so an error that named itself is never spoken over.</para>
    /// </summary>
    private static string? Unfixed(LyrType? type, bool inArray = false) => type switch
    {
        NullType => "null",
        ErrorType => inArray ? "[]" : null,
        ArrayOf a => Unfixed(a.Element, true),
        Optional o => Unfixed(o.Inner, inArray),
        TupleOf t => t.Elements.Select(e => Unfixed(e, inArray)).FirstOrDefault(n => n is not null),
        _ => null,
    };

    /// <summary>The one <c>RangeExpr</c> that may stand as a value: the iterable of the
    /// <c>for-in</c> currently being checked. See <see cref="CheckRange"/>.</summary>
    private Expr? _rangeInPosition;

    /// <summary>std.core's <c>Iterable</c>, what a Lyric 5 <c>for</c> walks.</summary>
    private readonly TypeSymbol? _coreIterable;

    /// <summary>std.core's <c>Iterator</c>, which a coroutine is built in.</summary>
    private readonly TypeSymbol? _coreIterator;

    private void CheckForIn(ForInStmt fo, SymbolTable scope)
    {
        var outerRange = _rangeInPosition;
        _rangeInPosition = fo.Iterable;
        var iterType = CheckExpr(fo.Iterable, scope);
        _rangeInPosition = outerRange;
        // A head takes the plain mark (07 §2 rule 6): 'try?', 'try!' and the catching form would
        // take the head's value, and the pulls at every pass would stand outside them. Refused, the
        // loop walks nothing.
        if (RefusedHead(fo) is { } refused)
        {
            _de.Report("LYR-SEM0163", Severity.Error, refused.KeywordSpan,
                "a loop's head takes the plain 'try' mark — it covers the source and every 'next()'; "
                + "to catch what they throw, put the loop in a 'try { … }' block");
            iterType = LyrType.Error;
        }
        // 'comptime for': over an array a site computes, its body unrolled per element —
        // a name for the element, which each round binds to a value of its own
        if (fo.Comptime && !iterType.IsError)
        {
            if (fo.Pattern is not null)
                _de.Report("LYR-SEM0100", Severity.Error, fo.Iterable.Span,
                    "a 'comptime for' binds the element to a name — take it apart in the body");
            else if (iterType is not (ArrayOf or InlineArrayOf))
                _de.Report("LYR-SEM0100", Severity.Error, fo.Iterable.Span,
                    $"a 'comptime for' walks an array its site computes — this one is '{TypeFacts.Display(iterType)}'");
        }
        // 'comptime for (p in m.parameters)': the body once per parameter of the member's function
        if (fo.Comptime && fo.Pattern is null && fo.Iterable is ComptimeExpr { Inner: MemberExpr { Member: "parameters", Target: IdentifierExpr overParams } }
            && RoundVariable(overParams, scope) is { } overMember && iterType is ArrayOf paramArray)
        {
            CheckParameterLoop(fo, overMember, paramArray.Element, scope);
            return;
        }
        // 'comptime for (p in v.payload)': the body once per field of the variant's payload
        if (fo.Comptime && fo.Pattern is null && fo.Iterable is ComptimeExpr { Inner: MemberExpr { Member: "payload", Target: IdentifierExpr over } }
            && RoundVariable(over, scope) is { } overVariant && iterType is ArrayOf payloadArray)
        {
            CheckPayloadLoop(fo, overVariant, payloadArray.Element, scope);
            return;
        }
        // 'comptime for (f in fields<T>())': the body once per field
        if (fo.Comptime && fo.Pattern is null && fo.Iterable is ComptimeExpr walkedMeta && _result.IsMetaSite(walkedMeta)
            && walkedMeta.Inner is CallExpr metaCall && iterType is ArrayOf metaArray)
        {
            CheckMetaLoop(fo, metaCall, metaArray.Element, scope);
            return;
        }
        // A string is no sequence of one kind: its characters and its lines are each a walk of
        // their own. Refused here, where the loop is written, with the walk most loops mean.
        // A 'comptime for' walks an array alone, and said so above.
        if (!fo.Comptime && iterType is PrimitiveType { Kind: PrimitiveKind.String })
        {
            var at = fo.Iterable.Span;
            var simple = fo.Iterable is IdentifierExpr or MemberExpr or CallExpr or StringLiteralExpr;
            _de.Report(new Diagnostic("LYR-SEM0232", Severity.Error, at,
                "a 'string' is not iterable — '.chars()' gives its characters, '.lines()' its lines",
                simple ? [DiagnosticNote.Suggest("walk its characters", new Replacement(new Span(at.File, at.End, at.End), ".chars()", Applicability.Safe))] : []));
            iterType = LyrType.Error;
        }
        // Anything but a range literal — the counted loop — and the shapes the compiler walks
        // itself goes through the protocol.
        var protocol = !(fo.Iterable is RangeExpr && iterType is RangeOf)
                       && iterType is not (ArrayOf or SliceOf or InlineArrayOf or ErrorType)
                       && iterType is not PrimitiveType { Kind: PrimitiveKind.String };
        // An array, a view, an inline array: the index loop, no iterator.
        var indexed = iterType is ArrayOf or SliceOf or InlineArrayOf;
        if (indexed) _result.MarkIndexed(fo);
        var elem = protocol ? CheckForInProtocol(fo, iterType, scope) : iterType switch
        {
            ArrayOf a => a.Element,
            SliceOf s => s.Element,
            InlineArrayOf ia => ia.Element,
            RangeOf r => r.Element,
            _ => LyrType.Error,
        };

        if (protocol && !elem.IsError) NoteWalk(fo, iterType);

        var loopScope = new SymbolTable(scope);
        var loopVar = new LocalSymbol(fo.Variable, elem, false, fo);
        loopScope.TryDeclare(loopVar);
        _result.BindRef(fo, loopVar); // for definite-assignment analysis

        // 'for ((k, v) in …)': the element still has its (hidden) slot; the pattern binds the
        // names from it. It has to hold for every element — a test has no failure path here.
        if (fo.Pattern is { } pattern) BindIrrefutable(pattern, loopVar.Type, loopScope, "a for-loop head");

        CheckBlock(fo.Body, loopScope);
    }

    /// <summary>A loop head's <c>try?</c>, <c>try!</c> or catching form (07 §2 rule 6), which only
    /// the plain mark may be.</summary>
    internal static TryExpr? RefusedHead(ForInStmt fo) =>
        fo.Iterable is TryExpr head && (head.Kind != TryKind.Propagate || head.Catches.Length > 0) ? head : null;

    /// <summary>
    /// A second loop over one iterator binding (07 §2 rule 4). Where the
    /// binding's <c>iter()</c> gives the iterator itself and that may be an object several bindings
    /// reach — a class, or an open type a class may answer —, a loop after an earlier one over the
    /// same binding goes on where that one stopped, often at the end, and runs no pass without a
    /// word. Warned where the earlier loop stands before it in the same block or an enclosing one,
    /// no assignment to the binding between: a loop in a branch may not have run. A struct is
    /// walked as a copy per loop and warns not; an <c>Iterable</c> that makes a new iterator neither.
    /// </summary>
    private void NoteWalk(ForInStmt fo, LyrType iterType)
    {
        var walked = fo.Iterable is TryExpr { Value: var marked } ? marked : fo.Iterable;
        if (walked is not IdentifierExpr id || _result.RefOf(id) is not Symbol binding
            || binding is not (LocalSymbol or ParameterSymbol)) return;
        if (_result.ForInOf(fo) is not { } walk || !LyrType.Equal(walk.Cursor.Type, iterType) || !MayBeShared(iterType)) return;
        foreach (var frame in _walked)
        {
            if (!frame.TryGetValue(binding, out var earlier)) continue;
            _de.Report("LYR-SEM0162", Severity.Warning, fo.Iterable.Span,
                $"'{id.Name}' was walked by a loop before — an iterator is not reset, and this loop goes on "
                + "where that one stopped",
                new DiagnosticNote(earlier, "the loop that walked it; take a fresh iterator for each loop, or walk it once"));
            return;
        }
        if (_walked.Count > 0) _walked[^1][binding] = fo.Iterable.Span;
    }

    /// <summary>Whether a value of the type may be an object several bindings reach: a class or an
    /// interface value, a coroutine, or an open type a class may answer — no struct, enum or scalar.</summary>
    private static bool MayBeShared(LyrType type) =>
        type is TypeParamType or AssocOf or CoroutineOf
        || TypeFacts.KindOf(type) is TypeSymbolKind.Class or TypeSymbolKind.Interface;

    /// <summary>
    /// <c>for (x in e)</c> over Lyric 5's protocol: the two calls the loop makes, written
    /// and checked as a program's — <c>e.iter()</c> once, then <c>next()</c> on a hidden variable
    /// that holds the iterator, until it answers <c>null</c>. The element is what <c>next</c>
    /// answers. Recorded for the lowering, which lowers them as the calls they are: an own member,
    /// a block's, a blanket block's, through a constraint — no second way.
    /// </summary>
    private LyrType CheckForInProtocol(ForInStmt fo, LyrType iterType, SymbolTable scope)
    {
        var span = fo.Iterable.Span;
        if (!Satisfies(iterType, _coreIterable!, new NamedRef(_coreIterable!)))
            return Report(span, "LYR-SEM0007",
                $"'{TypeFacts.Display(iterType)}' is not iterable — 'for' walks an Iterable, and every Iterator is one");
        var iterMember = new MemberExpr(fo.Iterable, "iter", IsOptional: false, span) { MemberSpan = default };
        _typedReceiver.Add(iterMember);
        var iterCall = new CallExpr(iterMember, [], span);
        var cursorType = CheckExpr(iterCall, scope);
        if (cursorType.IsError) return LyrType.Error;
        var cursor = new LocalSymbol("$iterator", cursorType, true, fo);
        var cursorScope = new SymbolTable(scope);
        cursorScope.TryDeclare(cursor);
        var nextMember = new MemberExpr(new IdentifierExpr("$iterator", span), "next", IsOptional: false, span) { MemberSpan = default };
        var nextCall = new CallExpr(nextMember, [], span);
        var produced = CheckExpr(nextCall, cursorScope);
        if (produced.IsError) return LyrType.Error;
        // A Closeable iterator is closed on every way out but a panic, as a
        // 'using' binding closes what it binds — asked of the type the checked code knows.
        DeferStmt? close = null;
        var closeIfCloseable = false;
        if (cursorType is CoroutineOf && _cancelled is not null
            || _closeable is not null && ThrownCoveredBy(cursorType, new NamedRef(_closeable), _currentModule))
        {
            var closeCall = new CallExpr(new MemberExpr(new IdentifierExpr("$iterator", span), "close", IsOptional: false, span) { MemberSpan = default }, [], span);
            CheckExpr(closeCall, cursorScope);
            close = new DeferStmt(new ExprStmt(closeCall, span), span);
        }
        // The iterator's type names a type parameter: whether it is Closeable is known only where
        // the loop is lowered for a concrete type, and there the INSTANCE closes.
        // The call is built here, bound to Closeable's member — the lowering resolves it
        // on the concrete type, or drops it where that type is no Closeable. It throws what the
        // loop's next() throws, the iterator's Error: the rule at the declaration (LYR-SEM0174)
        // holds every Closeable iterator's close() to that, so one clause covers both calls.
        else if (_closeable is not null && MentionsTypeParam(cursorType)
                 && _closeable.Members.LookupLocal("close") is FunctionSymbol promisedClose)
        {
            var at = new IdentifierExpr("$iterator", span);
            _result.BindRef(at, cursor);
            _result.SetType(at, cursorType);
            var member = new MemberExpr(at, "close", IsOptional: false, span) { MemberSpan = default };
            _typedReceiver.Add(member);
            _operatorTarget[member] = (FnTypeOf(promisedClose), promisedClose);
            _result.BindRef(member, promisedClose);
            _result.SetType(member, FnTypeOf(promisedClose));
            var closeCall = new CallExpr(member, [], span);
            _result.SetType(closeCall, LyrType.Void);
            var thrownByNext = _result.CallThrows(nextCall);
            if (thrownByNext.Length > 0) _result.RecordCallThrows(closeCall, thrownByNext);
            close = new DeferStmt(new ExprStmt(closeCall, span), span);
            closeIfCloseable = true;
        }
        _result.RecordForIn(fo, iterCall, nextCall, cursor, close, closeIfCloseable);
        return produced is Optional item ? item.Inner : produced;
    }

    /// <summary>Binds a pattern that is not allowed to fail — a for-loop head or a lambda
    /// parameter. A refutable pattern is LYR-SEM0098 with the way out named.</summary>
    private void BindIrrefutable(Pattern pattern, LyrType type, SymbolTable scope, string where)
    {
        if (!type.IsError && !IsIrrefutable(pattern, type))
            _de.Report("LYR-SEM0098", Severity.Error, pattern.Span,
                $"this pattern can fail on a '{TypeFacts.Display(type)}', and {where} has no path for a miss — bind a name and use 'let … else' in the body");
        BindPattern(pattern, type, scope);
    }

    /// <summary>
    /// A <c>throws</c> clause: a SET of types that conform to <c>Error</c>
    /// (<c>LYR-SEM0030</c>), each named once (<c>LYR-SEM0137</c>); the bare form is
    /// <c>Error</c>. The resolved set is recorded for the exception analysis — not for a
    /// coroutine function, whose clause describes the pulls of the coroutine it returns.
    /// </summary>
    private void CheckThrowsClause(FunctionDecl fn, SymbolTable scope)
    {
        if (fn.Throws is not { } clause) return;
        var seen = new List<(LyrType Type, Span Span)>();
        foreach (var node in clause.Types)
        {
            var t = ResolveType(node, scope);
            if (t.IsError) continue;
            if (!IsThrowable(t))
                _de.Report("LYR-SEM0030", Severity.Error, node.Span,
                    $"'{TypeFacts.Display(t)}' in 'throws' does not conform to 'Error' — what is thrown is an 'Error'");
            if (seen.FirstOrDefault(s => LyrType.Equal(s.Type, t)) is { Type: not null } first)
                _de.Report("LYR-SEM0137", Severity.Error, node.Span,
                    $"'{TypeFacts.Display(t)}' is named twice in 'throws' — a set names each type once",
                    new DiagnosticNote(first.Span, "named first here"));
            else seen.Add((t, node.Span));
            if (TypeFacts.SymbolOf(t) is { } thrown) _result.BindRef(node, thrown);
        }
        _result.RecordDeclaredThrows(fn, ClauseSetOf(fn));
        if (DeclaredThrowsOf(fn).Length > 0) _result.RecordThrowsAtCall(fn);
    }

    /// <summary>
    /// A <c>throws</c> behind a return type that may carry a set of its own — a task, a coroutine,
    /// under any <c>?</c> — says whose it is: <c>(Task&lt;int&gt; throws E)</c>
    /// returns a task that may end in the error, <c>(Task&lt;int&gt;) throws E</c> throws itself.
    /// Without the parentheses the clause was the function's, and who meant the task's learned it
    /// from a mismatch between the body's value and the return type, with no word about the
    /// clause. A function type as the return type is the parser's to see (<c>LYR-PAR0056</c>):
    /// what a name means is not. Said once per clause — a type is resolved again wherever it is
    /// used — and answered every time, so that the type is the same wherever it is asked.
    /// </summary>
    private bool LeavesOpenWhoseThrows(LyrType returned, bool grouped, ThrowsClause clause)
    {
        if (grouped) return false;
        var carrier = returned;
        while (carrier is Optional optional) carrier = optional.Inner; // '?Task<int> throws E' is '?(Task<int> throws E)' as a type
        var what = carrier switch
        {
            CoroutineOf { Throws.Length: 0 } => "coroutine",
            GenericInstance { Definition: var held, Throws: null } when _task is not null && ReferenceEquals(held, _task) => "task",
            _ => null, // nothing to carry a set, or one that carries its own already: '?(Task<int> throws A) throws B'
        };
        if (what is null) return false;
        if (!_whoseAsked.Add(clause)) return true;
        var type = TypeFacts.Display(returned);
        _de.Report("LYR-SEM0165", Severity.Error, clause.Span,
            $"this 'throws' stands behind '{type}', which may carry a set of its own — it could be the {what}'s or the function's",
            DiagnosticNote.Help($"'({type} throws …)' returns a {what} that may end in the error; '({type}) throws …' throws itself"));
        return true;
    }

    /// <summary>The clauses <see cref="LeavesOpenWhoseThrows"/> has spoken about.</summary>
    private readonly HashSet<ThrowsClause> _whoseAsked = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The set a function type or a lambda writes, under a declaration's rules:
    /// every type throwable (<c>LYR-SEM0030</c>), each named once (<c>LYR-SEM0137</c>), the bare form
    /// <c>Error</c>. Reported once per clause — a parameter's type is resolved again through its
    /// function's type at every call.
    /// </summary>
    private LyrType[] ResolveThrownSet(ThrowsClause clause, SymbolTable scope)
    {
        if (clause.Types.Length == 0) return _error is { } root ? [new NamedRef(root)] : [];
        var report = _checkedSets.Add(clause);
        var set = new List<(LyrType Type, Span Span)>();
        foreach (var node in clause.Types)
        {
            var t = ResolveType(node, scope);
            if (t.IsError) continue;
            if (report && !IsThrowable(t))
                _de.Report("LYR-SEM0030", Severity.Error, node.Span,
                    $"'{TypeFacts.Display(t)}' in 'throws' does not conform to 'Error' — what is thrown is an 'Error'");
            if (set.FindIndex(s => LyrType.Equal(s.Type, t)) is var first && first >= 0)
            {
                if (report)
                    _de.Report("LYR-SEM0137", Severity.Error, node.Span,
                        $"'{TypeFacts.Display(t)}' is named twice in 'throws' — a set names each type once",
                        new DiagnosticNote(set[first].Span, "named first here"));
                continue;
            }
            set.Add((t, node.Span));
            if (report && TypeFacts.SymbolOf(t) is { } named) _result.BindRef(node, named);
        }
        return set.Select(s => s.Type).ToArray();
    }

    /// <summary>The clause a written type's set is checked as, one per node, so its diagnostics
    /// come once however often the type is resolved.</summary>
    private readonly Dictionary<ThrowingType, ThrowsClause> _writtenSets = new(ReferenceEqualityComparer.Instance);

    /// <summary>The written sets whose diagnostics are out (<see cref="ResolveThrownSet"/>).</summary>
    private readonly HashSet<ThrowsClause> _checkedSets = new(ReferenceEqualityComparer.Instance);

    /// <summary>A set after a substitution: <c>never</c> names nothing — <c>throws E</c> at
    /// <c>E = never</c> is no clause —, an entry bound to a set names its members, and two entries
    /// bound to one type are one.</summary>
    internal static LyrType[] ThrownAfter(IEnumerable<LyrType> substituted)
    {
        var set = new List<LyrType>();
        foreach (var entry in substituted)
            foreach (var t in entry is ThrownSet several ? several.Members : [entry])
                if (t is not NeverType && !set.Any(s => LyrType.Equal(s, t))) set.Add(t);
        return set.ToArray();
    }

    /// <summary>What a function's clause names, resolved — the bare form as <c>Error</c>,
    /// nothing without a clause. What its BODY may throw, a coroutine's included.</summary>
    private LyrType[] ClauseSetOf(FunctionDecl fn)
    {
        if (fn.Throws is not { } clause) return [];
        if (clause.Types.Length == 0) return _error is { } root ? [new NamedRef(root)] : [];
        return clause.Types.Select(t => ResolveType(t, _comp.Builtins)).Where(t => !t.IsError).ToArray();
    }

    /// <summary>What a CALL of this function may throw: the clause's set — except for a coroutine
    /// function, whose clause belongs to the coroutine it returns (<see cref="CoroutineThrowsOf"/>):
    /// its call builds a frame and runs nothing.</summary>
    private LyrType[] DeclaredThrowsOf(FunctionDecl fn) =>
        CoroutineShape.IsCoroutine(fn) && ResolveType(fn.ReturnType!, _comp.Builtins) is CoroutineOf ? [] : ClauseSetOf(fn);

    /// <summary>What a <c>throw</c> throws conforms to <c>Error</c>: a
    /// struct, a class or an enum that conforms, an interface value of it or of a child of it, a
    /// type parameter constrained to it.</summary>
    private void CheckThrown(LyrType thrown, Span span)
    {
        if (!IsThrowable(thrown))
            _de.Report("LYR-SEM0030", Severity.Error, span,
                $"cannot throw '{TypeFacts.Display(thrown)}' — what is thrown conforms to 'Error'");
    }

    /// <summary>The root as a type, for the exception analysis.</summary>
    internal LyrType? ErrorRoot => _error is null ? null : new NamedRef(_error);

    /// <summary><c>std.task</c>'s <c>Cancelled</c>, what a yield of a body throws at close.</summary>
    internal LyrType? CancelledType => _cancelled is null ? null : new NamedRef(_cancelled);

    private bool IsThrowable(LyrType t) =>
        _error is null || ThrownCoveredBy(t, new NamedRef(_error), _currentModule);

    /// <summary>The expression a <c>try</c> marks, the marks taken off: <c>try f();</c> is the
    /// call statement it marks, as the statement rules see it.</summary>
    internal static Expr Unmarked(Expr expr)
    {
        while (expr is TryExpr tried) expr = tried.Value;
        return expr;
    }

    /// <summary>
    /// Whether an element of a thrown set — a <c>throws</c> entry, a <c>catch</c> type — covers a
    /// thrown type: it IS that type, on the instance —
    /// <c>Box&lt;int&gt;</c> is not <c>Box&lt;string&gt;</c> — or an interface the type conforms
    /// to, <c>Error</c> covering everything thrown. Asked at <paramref name="at"/>, the module the
    /// site stands in: a conformance from an extend block counts where it is seen. A shape — an
    /// array, an optional, a function — conforms to nothing.
    /// </summary>
    internal bool ThrownCoveredBy(LyrType thrown, LyrType element, ModuleSymbol? at)
    {
        if (thrown.IsError || element.IsError || thrown is NeverType) return true;
        if (LyrType.Equal(thrown, element)) return true;
        // An open join covers each of its parts, and is covered where both of them are.
        if (IsOpenJoin(element) && element is GenericInstance covering
            && (ThrownCoveredBy(thrown, covering.Arguments[0], at) || ThrownCoveredBy(thrown, covering.Arguments[1], at)))
            return true;
        if (IsOpenJoin(thrown) && thrown is GenericInstance joined)
            return ThrownCoveredBy(joined.Arguments[0], element, at) && ThrownCoveredBy(joined.Arguments[1], element, at);
        // An associated type is thrown through its bound, 'type Error :: [Error]'.
        if (thrown is not (NamedRef or GenericInstance or TypeParamType or PrimitiveType or AssocOf)) return false;
        if (TypeFacts.SymbolOf(element) is not { Kind: TypeSymbolKind.Interface } iface) return false;
        var saved = _currentModule;
        _currentModule = at ?? saved;
        try { return Satisfies(thrown, iface, element); }
        finally { _currentModule = saved; }
    }

    /// <summary>
    /// The clauses of a try, in order: each bound in a scope of its own and held against the
    /// clauses above it before <paramref name="body"/> checks it. A clause without a type
    /// gets the set that reaches it first — what <paramref name="tried"/> throws past every try
    /// inside it, less what the clauses above take whole — so a match in its body can be exhaustive
    /// over it.
    /// </summary>
    private void CheckClauses(Node tried, CatchClause[] clauses, SymbolTable scope, Action<CatchClause, SymbolTable> body)
    {
        for (var i = 0; i < clauses.Length; i++)
        {
            var above = clauses[..i];
            if (clauses[i].TakesAll)
            {
                var escaping = Escaping(tried);
                var reaching = escaping.Where(t => !above.Any(c => TakesWhole(c, t))).ToArray();
                _result.RecordCatchSet(clauses[i], reaching);
                // The clauses above take every type the block throws: this one is dead (a
                // warning). A block that throws nothing at all has its own
                // sentence, for all its clauses (LYR-SEM0139).
                if (reaching.Length == 0 && escaping.Length > 0)
                    _de.Report("LYR-SEM0171", Severity.Warning, KeywordSpan(clauses[i]),
                        "nothing reaches this clause — the clauses above take every type the block throws "
                        + $"({string.Join(", ", escaping.Select(t => $"'{TypeFacts.Display(t)}'"))}); remove it");
            }
            var catchScope = BindCatch(clauses[i], scope);
            CheckAgainstAbove(clauses[i], above);
            // Its binding tells of the record while its own body runs (06 §4).
            var binding = clauses[i].BindingName is not null ? _result.RefOf(clauses[i]) as LocalSymbol : null;
            if (binding is not null) _askable.Add(binding);
            body(clauses[i], catchScope);
            if (binding is not null) _askable.Remove(binding);
        }
    }

    /// <summary>What reaches a clause without a type: what the sites under the try throw
    /// past every try inside it — the exception analysis's own walk, run muted, so there is one
    /// notion of a site — less what the clauses above take whole.</summary>
    private LyrType[] Escaping(Node tried)
    {
        using (_de.Mute())
            return new ExceptionAnalyzer(_comp, _result, _de, ThrownCoveredBy, ErrorRoot, CancelledType).Escaping(tried, _currentModule);
    }

    /// <summary>The word <c>catch</c> of a clause, for a diagnostic about the clause as a whole.</summary>
    private static Span KeywordSpan(CatchClause clause) =>
        new(clause.Span.File, clause.Span.Start, Math.Min(clause.Span.End, clause.Span.Start + "catch".Length));

    /// <summary>
    /// The type of a binding that carries a set: where only ONE type can
    /// arrive, the binding is that type — its fields and its variants are there, as in a typed
    /// clause —; with several, or none, it is the root, and the set is what a rethrow and a match
    /// ask.
    /// </summary>
    private LyrType BindingOf(LyrType[] set) =>
        // An open join is several types under one name: no type for a value.
        set is [var one] && !one.IsError && !IsOpenJoin(one) ? one : _error is not null ? new NamedRef(_error) : LyrType.Error;

    /// <summary>The types a clause names: its type, or its set's; none for the clause without a type.</summary>
    private LyrType[] CaughtTypes(CatchClause clause) =>
        clause.BindingTypes.Length > 0 ? _result.CatchSet(clause) ?? []
        : _result.CatchType(clause) is { } caught ? [caught] : [];

    /// <summary>Does a clause take every value of a type — the type itself, or an interface it
    /// conforms to, among what the clause names; everything, for the clause without a type?</summary>
    private bool TakesWhole(CatchClause clause, LyrType thrown) =>
        clause.TakesAll || CaughtTypes(clause).Any(c => ThrownCoveredBy(thrown, c, _currentModule));

    /// <summary>
    /// A clause against the clauses above it: a type caught a second time is refused
    /// (<c>LYR-SEM0141</c>), and so is one a type caught before it takes whole — an interface it
    /// conforms to, <c>Error</c> — since no value of it can reach the clause
    /// (<c>LYR-SEM0142</c>). Within a set the same holds from left to right. A clause below the one
    /// without a type is SEM0035's, and not asked again.
    /// </summary>
    private void CheckAgainstAbove(CatchClause clause, CatchClause[] above)
    {
        if (above.Any(c => c.TakesAll)) return;
        var nodes = clause.BindingTypes.Length > 0 ? clause.BindingTypes : clause.BindingType is { } one ? [one] : [];
        var mine = CaughtTypes(clause);
        if (mine.Length != nodes.Length) return;
        var before = above.SelectMany(CaughtTypes).ToList();
        for (var i = 0; i < mine.Length; i++)
        {
            var t = mine[i];
            if (t.IsError) continue;
            if (before.FirstOrDefault(b => LyrType.Equal(b, t)) is not null)
                _de.Report("LYR-SEM0141", Severity.Error, NodeSpan(nodes[i]),
                    $"'{TypeFacts.Display(t)}' is caught twice — one clause per type");
            else if (before.FirstOrDefault(b => !b.IsError && ThrownCoveredBy(t, b, _currentModule)) is { } taker)
                _de.Report("LYR-SEM0142", Severity.Error, NodeSpan(nodes[i]),
                    $"no '{TypeFacts.Display(t)}' reaches this — '{TypeFacts.Display(taker)}' is caught before it, "
                    + $"and every '{TypeFacts.Display(t)}' is one");
            before.Add(t);
        }
    }

    /// <summary>
    /// The <c>try</c> family as an expression. A mark is worth its operand,
    /// and so is <c>try!</c> — an error panics. <c>try?</c> is worth <c>?T</c>, never flattened: "the
    /// call failed" stays apart from "the call gave null". The expression form is worth its operand
    /// or the value of the clause that took the error, unified like the arms of a <c>match</c>.
    /// </summary>
    private LyrType CheckTry(TryExpr tried, SymbolTable scope, LyrType? expected)
    {
        if (tried.Kind != TryKind.Propagate)
        {
            var signed = CheckSignedTry(tried, scope, expected);
            // Clauses after 'try?' or 'try!' were refused by the parser (PAR0051); they are checked
            // all the same, so nothing downstream meets a body without types.
            CheckClauses(tried.Value, tried.Catches, scope, (clause, catchScope) => ClauseValue(clause, catchScope, null, valueless: true));
            return signed;
        }

        var operand = CheckExpr(tried.Value, scope, expected);
        if (tried.Catches.Length == 0) return operand;

        // With a context every part checks against it and the expression HAS it, as an 'if' or a
        // 'match' expression does (§6.9); without one the parts unify.
        var context = expected is not null && !expected.IsError;
        if (context) CheckAssignable(tried.Value, operand, expected!, tried.Value.Span);
        var values = new List<LyrType> { operand };
        var valueSpans = new List<Span> { tried.Value.Span };
        var valueless = TypeFacts.IsVoid(operand);
        CheckClauses(tried.Value, tried.Catches, scope, (clause, catchScope) =>
        {
            if (ClauseValue(clause, catchScope, context ? expected : null, valueless) is { } value)
            {
                values.Add(value);
                valueSpans.Add(clause.Span);
            }
        });
        return context ? expected! : UnifyArms(values, tried.Span, "a 'try' expression's value and its clauses", valueSpans);
    }

    /// <summary><c>try?</c> and <c>try!</c>: worth <c>?T</c> unflattened, and the value.</summary>
    private LyrType CheckSignedTry(TryExpr tried, SymbolTable scope, LyrType? expected)
    {
        if (tried.Kind == TryKind.Force) return CheckExpr(tried.Value, scope, expected);
        var value = CheckExpr(tried.Value, scope, expected is Optional wanted ? wanted.Inner : null);
        if (value.IsError) return value;
        // Over an operand that never gives a value the form would be worth '?never' — always null,
        // and 'never' stands only as a return type.
        if (value is NeverType)
            return Report(tried.KeywordSpan, "LYR-SEM0145",
                "'try?' over an expression that never gives a value would be worth '?never' — and 'never' stands only as a return type");
        if (!TypeFacts.IsVoid(value)) return new Optional(value);
        // Nothing to make optional: as a statement it drops the error, and that is all it does.
        return ReferenceEquals(_statementValue, tried) ? value : Report(tried.KeywordSpan, "LYR-SEM0140",
            "'try?' over an expression without a value has nothing to make optional — it stands "
            + "as a statement, where it drops the error");
    }

    /// <summary>A clause of the expression form, bound: the body a value block whose tail is the
    /// clause's value. A body without a tail leaves — by return, throw, break or continue — unless
    /// the expression has no value at all; leaving, it contributes nothing (<c>null</c>).</summary>
    private LyrType? ClauseValue(CatchClause clause, SymbolTable catchScope, LyrType? expected, bool valueless)
    {
        var savedTail = _tailExpected;
        _tailExpected = valueless ? null : expected;
        CheckBlock(clause.Body, catchScope);
        _tailExpected = savedTail;

        if (clause.Body.Tail is { } tail)
        {
            var value = _result.TypeOf(tail.Expr);
            if (expected is not null && !valueless) CheckAssignable(tail.Expr, value, expected, tail.Span);
            return value;
        }
        if (valueless || Flow.AlwaysExits(clause.Body, _result)) return null;
        _de.Report("LYR-SEM0033", Severity.Error, clause.Span,
            "a clause of a 'try' expression delivers its value — end it in a tail expression without ';', "
            + "or leave on every path");
        return null;
    }

    /// <summary>A clause's binding in a scope of its own: the type it names, checked to be an error;
    /// the root for a set, which the binding carries besides, and for a clause without a type.</summary>
    private SymbolTable BindCatch(CatchClause clause, SymbolTable scope)
    {
        var catchScope = new SymbolTable(scope);
        LyrType bt;
        if (clause.BindingTypes.Length > 0)
        {
            // The set form: every type an error; the binding an 'Error' that carries the
            // set — what it may hold, asked by a rethrow and a match, not a second type.
            var set = new List<LyrType>();
            foreach (var node in clause.BindingTypes)
            {
                var caught = ResolveType(node, scope);
                if (!caught.IsError && !IsThrowable(caught))
                    _de.Report("LYR-SEM0030", Severity.Error, node.Span,
                        $"cannot catch '{TypeFacts.Display(caught)}' — what is caught conforms to 'Error'");
                if (TypeFacts.SymbolOf(caught) is { } named) _result.BindRef(node, named); // for the editor
                set.Add(caught);
            }
            _result.RecordCatchSet(clause, set.ToArray());
            bt = BindingOf(set.ToArray()); // 'catch (e in A)' is 'catch (e: A)'
        }
        else if (clause.BindingType is not null)
        {
            bt = ResolveType(clause.BindingType, scope);
            if (!bt.IsError && !IsThrowable(bt))
                _de.Report("LYR-SEM0030", Severity.Error, clause.BindingType.Span,
                    $"cannot catch '{TypeFacts.Display(bt)}' — what is caught conforms to 'Error'");
            if (TypeFacts.SymbolOf(bt) is { } caught)
                _result.BindRef(clause.BindingType, caught); // for the lowering and the editor
            _result.RecordCatchType(clause, bt);
        }
        else bt = BindingOf(_result.CatchSet(clause) ?? []); // what reaches it: one type, or the root

        // A clause with a NAME scopes it; a clause with a TYPE needs the symbol either way,
        // because the lowering reads the resolved catch type off it — 'catch (_: Boom)' used to
        // leave the clause unbound and took the lowering down with an internal error (#115),
        // which was the exact form the SEM0071 note recommends. The '_' symbol is declared
        // nowhere, so the body cannot reach it, and the warning analyzer skips the name.
        if (clause.BindingName is not null || clause.BindingType is not null)
        {
            var local = new LocalSymbol(clause.BindingName ?? "_", bt, false, clause);
            if (clause.BindingName is not null) catchScope.TryDeclare(local);
            _result.BindRef(clause, local); // for definite-assignment analysis: the catch assigns the binding
        }
        return catchScope;
    }

    private void CheckCondition(Expr cond, SymbolTable scope)
    {
        if (_marker is not null) NoteMarkerPosition(cond, LyrType.Bool); // a query's note only: the condition is checked as before
        var t = CheckExpr(cond, scope);
        if (!TypeFacts.IsBool(t) && !t.IsError)
            _de.Report("LYR-SEM0004", Severity.Error, cond.Span, $"condition must be 'bool', got '{TypeFacts.Display(t)}'");
    }

    // if with nullable narrowing: 'if (x != null)' narrows x to T in the then branch, and
    // 'if (x == null) { return; }' narrows x afterwards through the early exit.
    private void CheckIf(IfStmt f, SymbolTable scope)
    {
        // 'comptime if' chooses by a bool computed while compiling
        if (f.Comptime && f.Condition is LetCondExpr refused)
            _de.Report("LYR-SEM0100", Severity.Error, refused.Span,
                "a 'comptime if' chooses by a bool computed while compiling — a 'let' condition binds a value of the run");
        if (f.Condition is LetCondExpr letCond) { CheckIfLet(f, letCond, scope); return; }

        CheckCondition(f.Condition, scope);
        // a 'comptime if' the round decides: the chosen branch alone — the other may name
        // what this field's type has not ('clone' of a '@Shared' field)
        if (f.Comptime && f.Condition is ComptimeExpr decidedSite && RoundConstant(decidedSite.Inner, scope) is bool chosenBranch)
        {
            _result.SetDecidedIf(f, chosenBranch);
            if (chosenBranch) CheckBlock(f.Then, scope);
            else if (f.Else is not null) CheckStmt(f.Else, scope);
            return;
        }
        var (thenFacts, elseFacts) = NarrowingFacts(f.Condition);

        var before = new Dictionary<Symbol, LyrType>(_narrowed, ReferenceEqualityComparer.Instance);

        Apply(thenFacts);
        CheckBlock(f.Then, scope);
        var afterThen = _narrowed;

        // The else branch starts from the state BEFORE the if, not from what the then branch left:
        // the two are exclusive, and inheriting the then branch's endings would report an error in
        // the else branch about a narrowing only the OTHER branch destroyed.
        var afterElse = before;
        if (f.Else is not null)
        {
            _narrowed = new Dictionary<Symbol, LyrType>(before, ReferenceEqualityComparer.Instance);
            Apply(elseFacts);
            CheckStmt(f.Else, scope);
            afterElse = _narrowed;
        }

        // 'AlwaysExits' rather than 'AlwaysReturns': for narrowing what counts is whether the code
        // after the 'if' is reached at all, and 'continue' leaves the block just as 'return' does.
        var thenExits = Flow.AlwaysExits(f.Then, _result);
        var elseExits = f.Else is not null && Flow.AlwaysExits(f.Else, _result);

        // A narrowing survives the if when every branch that can REACH the code after it still
        // holds the narrowing there. A branch that always exits never reaches it and has no say.
        _narrowed = new Dictionary<Symbol, LyrType>(ReferenceEqualityComparer.Instance);
        foreach (var (symbol, type) in before)
            if ((thenExits || afterThen.ContainsKey(symbol))
                && (elseExits || afterElse.ContainsKey(symbol)))
                _narrowed[symbol] = type;

        if (thenExits) Apply(elseFacts);
        else if (elseExits) Apply(thenFacts);
    }

    /// <summary>
    /// <c>while (x != null) { … }</c> — inside the body x is no longer a <c>?T</c>.
    ///
    /// <para>Sound although a loop may change its variable: the condition is re-checked before EVERY
    /// iteration and therefore holds at the start of the body, and an assignment in the body drops
    /// the narrowing from that point on (see <c>CheckAssign</c>).</para>
    ///
    /// <para><c>do-while</c> deliberately does NOT get this: there the body runs before the first
    /// check, so the condition says nothing at the start of the body.</para>
    /// </summary>
    private void CheckWhile(WhileStmt w, SymbolTable scope)
    {
        if (w.Condition is LetCondExpr letCond)
        {
            // 'while (let x = it.next())': the pattern is tried before EVERY iteration, and the
            // body sees its names — the loop form of the iterator protocol (§7.2).
            CheckBlock(w.Body, BindLetCondition(letCond, scope, "'while let'"));
            return;
        }

        CheckCondition(w.Condition, scope);

        var (thenFacts, _) = NarrowingFacts(w.Condition);
        var snapshot = new Dictionary<Symbol, LyrType>(_narrowed, ReferenceEqualityComparer.Instance);

        Apply(thenFacts);
        CheckBlock(w.Body, scope);
        EndScope(snapshot);
    }

    private void InLoop(LoopContext loop, Action check)
    {
        _loops.Add(loop);
        try { check(); }
        finally { _loops.RemoveAt(_loops.Count - 1); }
    }

    /// <summary>Whether a jump to <paramref name="loop"/> leaves the <c>defer</c> body being checked.</summary>
    private bool LeavesDefer(LoopContext loop) => _deferFloor >= 0 && _loops.IndexOf(loop) < _deferFloor;

    /// <summary>The loop a jump leaves: the one its label names, or the innermost.</summary>
    private LoopContext? TargetOf(string? label)
    {
        for (var i = _loops.Count - 1; i >= 0; i--)
            if (label is null || _loops[i].Label == label) return _loops[i];
        return null;
    }

    /// <summary>
    /// <c>loop { … }</c>: its type is what its breaks give — their values unified, or the
    /// type its position expects, each checked against it; <c>void</c> when they give none;
    /// <c>never</c> when no break leaves it. Some giving a value and some none is
    /// <c>LYR-SEM0149</c>.
    /// </summary>
    private LyrType CheckLoop(LoopExpr loop, SymbolTable scope, LyrType? expected)
    {
        var wanted = expected is null || expected.IsError || expected is NeverType || TypeFacts.IsVoid(expected) ? null : expected;
        var context = new LoopContext(givesValue: true, loop.Label, wanted);
        InLoop(context, () => CheckBlock(loop.Body, scope));
        if (context.Values.Count == 0) return context.Plain.Count == 0 ? LyrType.Never : LyrType.Void;
        foreach (var plain in context.Plain)
            _de.Report("LYR-SEM0149", Severity.Error, plain,
                "this 'break' gives no value, and the loop's other breaks give one — a 'loop' gives a value through every 'break' or through none");
        return wanted ?? UnifyArms(context.Values, loop.Span, "the values of this loop's breaks");
    }

    /// <summary>
    /// <c>break</c>: it leaves the loop its label names, or the innermost — of its
    /// own function, a lambda's body being one (<c>LYR-SEM0147</c>). A value leaves only a
    /// <c>loop</c> (<c>LYR-SEM0148</c>), checked against what the loop's position expects.
    /// </summary>
    private void CheckBreak(BreakStmt br, SymbolTable scope)
    {
        // 'break outr;' where no loop is labeled so and nothing is named so: the parser took the name
        // for a value, and the mistake is the label's.
        if (br.Value is IdentifierExpr { Name: var name } lost && scope.Lookup(name) is null && ImplicitMember(lost, name) is null)
        {
            _de.Report("LYR-SEM0101", Severity.Error, lost.Span,
                $"no enclosing loop is labeled '{name}', and no value is named so");
            return;
        }
        var target = TargetOf(br.Label);
        if (target is null)
        {
            // A label no loop around carries is SemaRules' to report (LYR-SEM0101).
            if (br.Label is null)
                _de.Report("LYR-SEM0147", Severity.Error, br.Span,
                    "'break' stands outside a loop — a lambda's body is no part of the loop around the lambda");
            if (br.Value is not null) CheckExpr(br.Value, scope);
            return;
        }
        if (LeavesDefer(target))
        {
            _de.Report("LYR-SEM0236", Severity.Error, br.Span,
                "'break' in a 'defer' body leaves a loop around the 'defer' — the body runs while its scope is being left");
            if (br.Value is not null) CheckExpr(br.Value, scope);
            return;
        }
        if (br.Value is null) { target.Plain.Add(br.Span); return; }
        if (!target.GivesValue)
        {
            CheckExpr(br.Value, scope);
            _de.Report("LYR-SEM0148", Severity.Error, br.Value.Span,
                "'break' gives a value only to a 'loop' — a 'while' or a 'for' may end without one");
            return;
        }
        var value = CheckExpr(br.Value, scope, target.Expected);
        if (target.Expected is { } wantedType) CheckAssignable(br.Value, value, wantedType, br.Value.Span);
        target.Values.Add(value);
    }

    private void Apply(Dictionary<Symbol, LyrType> facts)
    {
        foreach (var (sym, type) in facts) _narrowed[sym] = type;
    }

    // --- binding conditions and pattern bindings: if-let, while-let, let-else (§7.1, §7.4) ---

    /// <summary>
    /// <c>if (let Pattern = e) { … } else { … }</c>. The pattern's names live in the then
    /// branch only; the else branch sees the scope as it was. Nothing narrows: the binding IS
    /// the proof, and a fresh local of the narrowed type is what the branch gets (§7.4).
    /// </summary>
    private void CheckIfLet(IfStmt f, LetCondExpr letCond, SymbolTable scope)
    {
        var thenScope = BindLetCondition(letCond, scope, "'if let'");
        var snapshot = new Dictionary<Symbol, LyrType>(_narrowed, ReferenceEqualityComparer.Instance);
        CheckBlock(f.Then, thenScope);
        _narrowed = snapshot;
        if (f.Else is not null) CheckStmt(f.Else, scope);
    }

    /// <summary>Checks the initializer, binds the pattern into a scope of its own — the one the
    /// branch or body is checked in — and warns when the pattern cannot fail, because then the
    /// form promises a test it never performs.</summary>
    private SymbolTable BindLetCondition(LetCondExpr letCond, SymbolTable scope, string form)
    {
        var type = CheckExpr(letCond.Initializer, scope);
        _result.SetType(letCond, LyrType.Bool);
        var inner = new SymbolTable(scope);
        BindPattern(letCond.Pattern, type, inner);
        if (!type.IsError && IsIrrefutable(letCond.Pattern, type))
            _de.Report("LYR-SEM0104", Severity.Warning, letCond.Pattern.Span,
                $"this pattern matches every '{TypeFacts.Display(type)}' — the {form} never fails");
        return inner;
    }

    /// <summary>
    /// <c>let Pattern = e;</c> and <c>let Pattern = e else { … };</c>. The names are bound into
    /// the surrounding block; the else block is checked BEFORE them, because it runs when they
    /// do not exist, and it has to leave — the same rule the early exit of §7.4 follows, and
    /// what lets §7.7 count every name as assigned afterwards.
    /// </summary>
    private void CheckLetPattern(LetPatternStmt stmt, SymbolTable scope)
    {
        var declared = stmt.Type is null ? null : ResolveType(stmt.Type, scope);
        var actual = CheckExpr(stmt.Initializer, scope, declared);
        if (declared is not null) CheckBindingAssignable(stmt.Initializer, actual, declared, stmt.Span, stmt.Type);
        var source = declared ?? actual;

        if (stmt.Else is { } els)
        {
            CheckBlock(els, scope);
            if (!Flow.AlwaysExits(els, _result))
                _de.Report("LYR-SEM0098", Severity.Error, els.Span,
                    "the 'else' of a 'let … else' must leave on every path — return, throw, break, continue or panic — because the names are not bound when it runs");
        }

        if (source.IsError) { BindPoison(stmt.Pattern, scope); return; }

        var refutable = !IsIrrefutable(stmt.Pattern, source);
        if (refutable && stmt.Else is null)
            _de.Report("LYR-SEM0098", Severity.Error, stmt.Pattern.Span,
                $"this pattern can fail on a '{TypeFacts.Display(source)}' — add 'else {{ … }}' that leaves, or use 'match'");
        else if (!refutable && stmt.Else is not null)
            _de.Report("LYR-SEM0104", Severity.Warning, stmt.Else.Span,
                $"this pattern matches every '{TypeFacts.Display(source)}' — the 'else' never runs");

        BindPattern(stmt.Pattern, source, scope, stmt.IsMutable);
    }

    /// <summary>
    /// What a condition proves about nullable variables, separately for the true and the false
    /// outcome.
    ///
    /// <para>Composite conditions count: for <c>a &amp;&amp; b</c> the then branch gets what BOTH
    /// sides prove, because the branch runs only when both are true. For the else branch nothing
    /// holds: it is reached as soon as ONE side is false, and which one is unknown. For <c>||</c> it
    /// is exactly the other way round.</para>
    ///
    /// <para>That asymmetry is why the two directions are collected separately rather than as one
    /// fact with a sign.</para>
    /// </summary>
    private (Dictionary<Symbol, LyrType> then, Dictionary<Symbol, LyrType> els) NarrowingFacts(Expr cond)
    {
        // '!c' proves what 'c' refutes and refutes what it proves: the two sets
        // change places. So 'if (!(s is Circle)) { return; }' guards — a type test had no guard
        // form but an empty branch — and De Morgan needs no line of its own: a negated '&&'
        // refutes both sides where it is false, by the rule for '&&' below.
        if (cond is UnaryExpr { Operator: UnaryOp.Not } negation)
        {
            var (whenTrue, whenFalse) = NarrowingFacts(negation.Operand);
            return (whenFalse, whenTrue);
        }

        var then = new Dictionary<Symbol, LyrType>(ReferenceEqualityComparer.Instance);
        var els = new Dictionary<Symbol, LyrType>(ReferenceEqualityComparer.Instance);

        if (cond is BinaryExpr { Operator: BinaryOp.LogicalAnd or BinaryOp.LogicalOr } logical)
        {
            var (leftThen, leftElse) = NarrowingFacts(logical.Left);
            var (rightThen, rightElse) = NarrowingFacts(logical.Right);

            if (logical.Operator == BinaryOp.LogicalAnd)
            {
                foreach (var (sym, type) in leftThen) then[sym] = type;
                foreach (var (sym, type) in rightThen) then[sym] = type;
            }
            else
            {
                foreach (var (sym, type) in leftElse) els[sym] = type;
                foreach (var (sym, type) in rightElse) els[sym] = type;
            }

            return (then, els);
        }

        // A test narrows by ONE level, from the type the name has where the test stands:
        // a '??int' proven present is a '?int', and a second test on
        // it reaches the 'int'. Reading the declared type instead narrowed every test to the same
        // level, which was the whole story while optionals did not nest.
        if (cond is BinaryExpr { Operator: BinaryOp.Ne or BinaryOp.Eq } b
            && NullCompared(b) is { } id
            && _result.RefOf(id) is { } sym2 && Narrowable(sym2)
            && (_result.TypeOf(id) is Optional tested ? tested : DeclaredType(sym2) as Optional) is { } opt)
        {
            (b.Operator == BinaryOp.Ne ? then : els)[sym2] = opt.Inner;
        }

        // 'x is Circle': in the branch the test guards, 'x' is a 'Circle' — the smart
        // cast, the same mechanism as the null test. Nothing is known in the other branch.
        if (cond is TypeTestExpr { Operand: IdentifierExpr tid } test
            && _result.RefOf(tid) is { } tsym && Narrowable(tsym) && _typeTests.TryGetValue(test, out var tested2))
            then[tsym] = tested2;

        return (then, els);
    }

    /// <summary>
    /// Whether a test may narrow the name (03 §3.2): not a module-level <c>var</c> and not a place
    /// parameter. What they hold may be written by a call — a place also through another name —
    /// while the test holds, and a narrowing promises every read in its region. <c>if (let v =
    /// x)</c> reads one once. A module-level <c>let</c> narrows: nothing writes it.
    /// </summary>
    private static bool Narrowable(Symbol symbol) =>
        (symbol is ImportBindingSymbol import ? import.Target : symbol)
            is not (ParameterSymbol { IsPlace: true } or GlobalSymbol { Declaration: GlobalBindingDecl { Binding.IsMutable: true } });

    /// <summary><c>&amp;x</c> at a place parameter (03 §2.3a): the place <c>x</c>, of its own type.
    /// Whether it is a place the call may write is the rule of a write, checked with the others in
    /// the walk after this one (SemaRules); that the type is the parameter's exactly, the call's.</summary>
    private LyrType CheckPlaceArgument(UnaryExpr mark, SymbolTable scope)
    {
        var type = CheckExpr(mark.Operand, scope);
        _result.SetType(mark, type);
        return type;
    }

    private static IdentifierExpr? NullCompared(BinaryExpr b) => b switch
    {
        { Left: IdentifierExpr l, Right: NullLiteralExpr } => l,
        { Left: NullLiteralExpr, Right: IdentifierExpr r } => r,
        _ => null
    };

    // --- expressions ---

    // 'expected' is the context type of the position: the binding type, the return type, a field type.
    // Only the forms that need it use it — an empty array literal, a contextual enum variant
    // construction; everything else ignores it.
    /// <summary>
    /// How deeply a type or an expression may nest before the CHECK refuses (§12.4).
    ///
    /// <para>A separate bound from the parser's, and it has to be: the parse can accept what this
    /// walk cannot carry. A chain of a hundred thousand <c>+</c> is read by a LOOP and builds a
    /// left-leaning tree a hundred thousand deep — shallow to read, deep to walk — and it took the
    /// process down in <c>Compute</c>. A wall of <c>[]</c> did the same in <c>ResolveType</c> while
    /// the parser shrugged. That is also why §12.1 gives the two stages their own codes.</para>
    ///
    /// <para>The same number as the parser's, so a program is either accepted by both or refused
    /// by the earlier one, which reports at the better position.</para>
    /// </summary>
    private const int MaxNesting = Parsing.Parser.MaxNesting;

    private int _depth;

    /// <summary>Thrown when the bound is reached, caught once by <c>Check</c>. The same shape as
    /// the parser's, for the same reason: the recursion has to stop, and no frame between here and
    /// the top has anything sensible to return.</summary>
    private sealed class NestingTooDeep(Span at) : Exception
    {
        public Span At { get; } = at;
    }

    private LyrType Deeper(Span at)
    {
        _depth--;
        throw new NestingTooDeep(at);
    }

    private LyrType CheckExpr(Expr expr, SymbolTable scope, LyrType? expected = null)
    {
        PollCancel();
        // A compound assignment's target, met again as its operator's left side (CheckAssign).
        if (ReferenceEquals(expr, _typedTarget)) return _result.TypeOf(expr) ?? LyrType.Error;
        if (++_depth > MaxNesting || !StackGuard.HasRoom()) return Deeper(expr.Span);
        if (_marker is not null) NoteMarkerPosition(expr, expected);
        try { return CheckExprInner(expr, scope, expected); }
        finally { _depth--; }
    }

    /// <summary>The target of the compound assignment being checked: typed where it is written,
    /// and not a second time where the operator reads it — it is one expression, evaluated at
    /// one place, and what is wrong with it is said once ('y += 1' without a 'y' said it
    /// twice).</summary>
    private Expr? _typedTarget;

    private LyrType CheckExprInner(Expr expr, SymbolTable scope, LyrType? expected)
    {
        var type = CheckTarget(expr, scope, expected);
        if (type is not NonValueType nv) return type;

        _de.Report("LYR-SEM0052", Severity.Error, expr.Span,
            $"'{nv.Symbol.Name}' is a {nv.Kind}, not a value{ValueHintFor(nv.Symbol)}");

        _result.SetType(expr, LyrType.Error);
        return LyrType.Error;
    }

    /// <summary>
    /// What to suggest for a TYPE standing where a value belongs.
    ///
    /// <para>The suggestion used to be <c>'X { … }'</c> for every type symbol there is, and only a
    /// struct or a class can take that advice. An enum is built through a variant, an interface is
    /// not built at all, and <c>let i = int;</c> was answered with "did you mean 'int { … }'?" —
    /// a form of the language that does not exist. A suggestion costs the reader the time it takes
    /// to try it, so a wrong one is worse than none.</para>
    ///
    /// <para>An ALIAS gets none either, deliberately: <c>type A = MyStruct</c> could take the
    /// brace form and <c>type A = int</c> could not, and telling them apart here means resolving
    /// the alias in a scope this method does not have. Silence is the answer that is never
    /// wrong.</para>
    /// </summary>
    private static string ValueHintFor(Symbol symbol) => symbol switch
    {
        TypeSymbol { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class } t
            => $" — did you mean '{t.Name} {{ … }}'?",
        TypeSymbol { Kind: TypeSymbolKind.Enum, Declaration: EnumDecl { Variants: [var first, ..] } } e
            => $" — did you mean a variant, such as '{e.Name}.{first.Name}'?",
        _ => "",
    };

    /// <summary>
    /// Like <see cref="CheckExpr"/>, but leaves a <see cref="NonValueType"/> standing. Only for the
    /// TARGET OF A MEMBER ACCESS, where a type or module name is legitimate (<c>Point.new(…)</c>,
    /// <c>console.println(…)</c>) and <c>CheckMember</c> continues through the symbol anyway, not
    /// through the type.
    /// </summary>
    private LyrType CheckTarget(Expr expr, SymbolTable scope, LyrType? expected = null)
    {
        var type = Compute(expr, scope, expected);
        _result.SetType(expr, type);
        return type;
    }

    private LyrType Compute(Expr expr, SymbolTable scope, LyrType? expected)
    {
        switch (expr)
        {
            case IntLiteralExpr il: return il.Suffix is { } isx ? IntSuffixType(isx) : LyrType.Int;
            case FloatLiteralExpr fl: return fl.Suffix is { } fsx ? FloatSuffixType(fsx) : LyrType.Float;
            case StringLiteralExpr: return LyrType.String;
            case ByteStringExpr: return new ArrayOf(new PrimitiveType(PrimitiveKind.Uint8));
            case CharLiteralExpr: return LyrType.Char;
            case BoolLiteralExpr: return LyrType.Bool;
            case NullLiteralExpr: return LyrType.Null;
            case IdentifierExpr id: return CheckIdentifier(id, scope, expected);
            case ImplicitMemberExpr im: return CheckImplicitMember(im, expected);
            case ThisExpr t:
                if (_currentThis is not null) return _currentThis;
                return Report(t.Span, "LYR-SEM0008", "'this' is only valid inside a method");
            case UnaryExpr u: return CheckUnary(u, scope);
            case PostfixExpr p: return CheckPostfix(p, scope);
            // '[x] * 64' where a 'T[64]' is expected builds the inline array at compile time:
            // the count is a literal equal to the type's length.
            case BinaryExpr { Operator: BinaryOp.Mul, Left: ArrayLitExpr { Elements.Length: 1 } one, Right: IntLiteralExpr count } repeat
                when expected is InlineArrayOf inline:
            {
                var element = CheckExpr(one.Elements[0], scope, inline.Element);
                CheckAssignable(one.Elements[0], element, inline.Element, one.Elements[0].Span);
                _result.SetType(one, inline);
                _result.SetType(count, LyrType.Int);
                if (count.Value != (ulong)inline.Length)
                    return Report(repeat.Span, "LYR-SEM0228",
                        $"'{TypeFacts.Display(inline)}' holds {inline.Length} elements; the repetition makes {count.Value}");
                return inline;
            }
            case BinaryExpr b: return CheckBinary(b, scope);
            case AssignExpr a: return CheckAssign(a, scope);
            case RangeExpr r: return CheckRange(r, scope);
            case CastExpr c: return CheckCast(c, scope);
            case TypeTestExpr tt: return CheckTypeTest(tt, scope);
            case IndexExpr ix: return CheckIndex(ix, scope);
            case FieldByInfoExpr byInfo: return CheckFieldByInfo(byInfo, scope, expected);
            case PayloadByInfoExpr payload: return CheckPayloadByInfo(payload, scope, expected);
            case ComptimeIfExpr cif: return CheckComptimeIfExpr(cif, scope, expected);
            case VariantInitExpr vi: return CheckVariantInitByInfo(vi, scope, expected);
            case ArrayLitExpr arr: return CheckArrayLit(arr, scope, expected);
            case WithExpr w: return CheckWith(w, scope);
            case TupleLitExpr tu: return CheckTupleLiteral(tu, scope, expected);
            case InterpolatedStringExpr fs:
                return CheckInterpolation(fs, scope);
            case ErrorExpr: return LyrType.Error;

            case CallExpr { Callee: FieldByInfoExpr byInfoCallee } call: return CheckVariantCallByInfo(call, byInfoCallee, scope, expected);
            case CallExpr call: return CheckCall(call, scope, expected);
            case MemberExpr mem:
            {
                var before = _de.Count;
                var type = CheckMember(mem, scope, expected);
                if (!_calleePosition.Contains(mem) && !type.IsError)
                    type = CheckMemberValue(mem, type, scope, expected);
                // a local that hides a module or a prelude name, where the member is the hidden one's
                if (type is ErrorType && _de.Count > before && ShadowNote(mem) is { } shadow)
                    _de.AddNote(before, d => d.Severity == Severity.Error && d.Span.Start >= mem.Span.Start && d.Span.End <= mem.Span.End, shadow);
                return type;
            }
            case StructInitExpr si: return si.Rounds.Length > 0 || si.Fields.Any(f => f.Info is not null)
                ? CheckInitWithRounds(si, scope, expected) : CheckStructInit(si, scope, expected);
            case TypePathExpr tp: return CheckTypePath(tp, scope, expected);
            case IfExpr iff: return CheckIfExpr(iff, scope, expected);
            case BlockExpr block: return CheckBlockExpr(block, scope, expected);
            case LoopExpr loop: return CheckLoop(loop, scope, expected);
            case LetCondExpr lc:
                // Reached only OUTSIDE an if/while head, where CheckIf/CheckWhile take it first.
                _de.Report("LYR-SEM0098", Severity.Error, lc.Span,
                    "a 'let' condition belongs directly in 'if (…)' or 'while (…)' — it cannot be combined or nested");
                CheckExpr(lc.Initializer, scope);
                BindPoison(lc.Pattern, new SymbolTable(scope));
                return LyrType.Bool;
            case MatchExpr ma:
            {
                var armSpans = new List<Span>();
                var armExprs = new List<Expr?>();
                var armTypes = CheckMatch(ma, ma.Scrutinee, ma.Arms, scope, asExpression: true, expected, armSpans, armExprs);
                // No arm delivers a value — every one is a block that leaves: the match never
                // produces anything, and 'never' says so; the lowering seals it as diverging.
                if (armTypes.Count == 0 && ma.Arms.Length > 0) return LyrType.Never;
                // With a context the arms were checked against it inside; the match HAS it.
                if (expected is not null && !expected.IsError) return expected;
                return UnifyArms(armTypes, ma.Span, armSpans: armSpans, armExprs: armExprs);
            }
            case LambdaExpr lam: return CheckLambda(lam, scope, expected);
            case ComptimeExpr ct: return CheckComptime(ct, scope, expected);
            // an unexpanded site: the expander replaces it before the module is
            // checked for real; this is the pre-expansion pass, whose findings are buffered
            case MacroCallExpr: return LyrType.Error;
            case QuoteExpr q: return CheckQuote(q, scope, expected);
            case SpliceExpr s: return Report(s.Span, "LYR-SEM0193", "a splice '#{...}' stands inside a 'quote' only");
            case ThrowExpr te:
            {
                // The same rule as the statement (SEM0030); the difference is the type. 'never'
                // fits anywhere (IsAssignable) and drops out of every unification, so
                // 'x ?? throw e' is 'T' and a throwing arm leaves the other arms' type alone.
                CheckThrown(CheckExpr(te.Value, scope), te.Span);
                return LyrType.Never;
            }
            // The 'try' family: the types here; what each form covers —
            // which sites, where they propagate — is the exception analysis's question.
            case TryExpr tried: return CheckTry(tried, scope, expected);
            // An attribute is not an expression: it describes the declaration it precedes and has
            // no value. Reporting that rather than silently yielding Error is the difference
            // between "does not work" and "does not work unnoticed".
            case AtIdentifierExpr at:
                return Report(at.Span, "LYR-SEM0053",
                    $"'{at.Name}' is not an expression — an attribute stands before a declaration");

            default: return LyrType.Error;
        }
    }

    /// <summary>
    /// The type of a global being read, and the place where "used before it is initialized" shows.
    ///
    /// <para>Globals are filled module by module in IMPORT order — every module after the ones it
    /// imports — and in declaration order within a module; reading a later one would see a null
    /// value nobody wrote. Go sorts the same way and refuses cycles, and so does this language —
    /// an import cycle is <c>LYR-RES0005</c> before the question ever arises.</para>
    ///
    /// <para>Only INSIDE an initializer is this an error. From a function body every global is
    /// readable wherever it stands, because the init phase is long over by then.</para>
    /// </summary>
    private LyrType TypeOfGlobalReference(GlobalSymbol symbol, Span span)
    {
        if (_globals.TryGetValue(symbol, out var type)) return type;
        // a module attached from an earlier check settled its globals there, in the parent's table
        if (_result.TypeOfGlobal(symbol) is { IsError: false } attached) return attached;
        if (!_inGlobalInitializer) return LyrType.Error;

        return Report(span, "LYR-SEM0057",
            $"'{symbol.Name}' is used before it is initialized; globals are initialized module by "
            + "module in import order and in declaration order within a module, so an initializer "
            + "may read what its own module declared earlier and anything from a module it "
            + "imports");
    }

    /// <summary>
    /// A tuple literal (03 §1.3). Where the position expects a tuple of its
    /// length, each element stands where its element type is expected — the place a binding's
    /// value or an argument stands at: <c>return (0, null);</c> against <c>(int, ?int)</c>,
    /// <c>(1, [])</c> against <c>(int, int[])</c>, <c>(.Red, 1)</c>. The literal then HAS the
    /// type that was asked for, and the lowering builds each element as its element type. An
    /// element that does not fit is the element's error, as a field's value is.
    ///
    /// <para>Until then the elements were typed alone: <c>(0, null)</c> was a
    /// <c>(int, null)</c>, which no tuple type takes, and <c>(1, [])</c> a tuple with the empty
    /// array's error type in it — which silenced the mismatch and reached the lowering
    /// (<c>LYR-ICE0001</c>).</para>
    ///
    /// <para>The LITERAL's elements, not a tuple's: <c>let b: (int, ?int) = a;</c> with an
    /// <c>a: (int, int)</c> converts nothing — a tuple is one value of its type.</para>
    /// </summary>
    private LyrType CheckTupleLiteral(TupleLitExpr tuple, SymbolTable scope, LyrType? expected)
    {
        var asked = (expected is Optional { Inner: var inner } ? inner : expected) as TupleOf;
        if (asked is null || asked.Elements.Length != tuple.Elements.Length)
            return new TupleOf(tuple.Elements.Select(e => CheckExpr(e, scope)).ToArray());
        for (var i = 0; i < tuple.Elements.Length; i++)
        {
            var element = tuple.Elements[i];
            CheckAssignable(element, CheckExpr(element, scope, asked.Elements[i]), asked.Elements[i], element.Span);
        }
        return asked;
    }

    private LyrType CheckIdentifier(IdentifierExpr id, SymbolTable scope, LyrType? expected = null)
    {
        // a name a 'quote' wrote is the macro's module's, not the site's
        if (id.QuotedFrom is { } from && HomeScope(from) is { } home) scope = home;
        // A name that means SEVERAL functions, standing where a value is wanted rather than in
        // callee position. Nothing about the expression chooses, so the expected type has to: a
        // parameter of type 'fn(int) -> string' picks the overload with that shape, and without
        // one there is nothing to pick by.
        if (BareMember(id, scope, called: false) is { } refused) return refused;

        if (scope.Overloads(id.Name) is { Count: > 1 } overloads)
        {
            if (ChooseByExpected(id.Span, id.Name, overloads, FnTypeOf, expected) is not { } chosen)
                return LyrType.Error;
            _result.BindRef(id, chosen);
            return BareChoice(id, chosen, scope, called: false) ?? FnTypeOf(chosen);
        }

        var sym = NameOf(id, scope); // 'Ordering.Less' through the prelude; 'debugArray(xs)', the compiler's, through std.core
        if (sym is null)
            return Report(id.Span, "LYR-SEM0002", $"unknown identifier '{id.Name}'",
                NameSuggestion.Note(id.Name, NamesIn(scope, typesOnly: false), id.Span));
        _result.BindRef(id, sym);
        if (_narrowed.TryGetValue(sym, out var narrowed)) return narrowed; // ?T is T inside the narrowed region
        // A selective import (import std.io.console { println }) binds to a shell; the target is what
        // gets typed. Without this every stdlib call falls into the error branch and is skipped
        // silently, leaving the signature from the .lyr file without effect.
        if (sym is ImportBindingSymbol binding) sym = binding.Target;
        return sym switch
        {
            ParameterSymbol p => p.Type,
            LocalSymbol l => l.Type,
            GlobalSymbol g => TypeOfGlobalReference(g, id.Span),

            // A GENERIC function is not a function value (§8.1): fn values are monomorphic, and
            // an unsubstituted 'fn(T) -> T' fits no function type — it used to flow anyway and
            // explode at the use with a cascade about a 'T' nobody wrote. Callee position never
            // reaches this arm: CheckTargetOfCall short-circuits it, the way it already does for
            // an overload set.
            FunctionSymbol { Generics.Length: > 0 } gf => Report(id.Span, "LYR-SEM0052",
                $"generic function '{gf.Name}' is not a value — a function value is monomorphic; "
                + "call it, or write a lambda that calls it"),
            FunctionSymbol f => FnTypeOf(f),

            // A type or module name is not a value. As a member TARGET it is legitimate all the same,
            // so no immediate error here; CheckExpr reports it where a value is needed.
            TypeSymbol ts => TypeAsNonValue(ts, id.Span),
            GenericParamSymbol gp => new NonValueType(gp, "type parameter"),
            ModuleSymbol ms => new NonValueType(ms, "module"),

            // ExternalSymbol: the module could not be found and was reported as LYR-RES0003, so Error
            // is the correct poison here. A field and a variant do not come this far: BareMember
            // has refused them.
            _ => LyrType.Error
        };
    }

    /// <summary>
    /// The one of several functions a value means: the one whose type is the function type this
    /// position expects, an optional's among them, since a function value stands as a <c>?fn(…)</c>.
    /// None, or nothing to choose by, is <c>LYR-SEM0089</c> with what there is to choose from.
    /// </summary>
    private FunctionSymbol? ChooseByExpected(Span span, string name, IReadOnlyList<FunctionSymbol> set,
        Func<FunctionSymbol, LyrType> typeOf, LyrType? expected)
    {
        var wanted = (expected is Optional held ? held.Inner : expected) as FnType;
        var matching = wanted is null
            ? []
            : set.Where(f => typeOf(f) is FnType given && FitsFunctionType(given, wanted)).ToArray();
        if (matching.Length == 1) return matching[0];
        _de.Report("LYR-SEM0089", Severity.Error, span,
            $"'{name}' names {set.Count} functions, and "
            + (wanted is null
                ? "nothing here says which — a call chooses by its arguments, a value by "
                  + "the type it is wanted as"
                : $"none of them is a '{TypeFacts.Display(wanted)}'"),
            set.Select(f => new DiagnosticNote(f.Declaration?.Span ?? default,
                $"this one is a '{TypeFacts.Display(typeOf(f))}'")).ToArray());
        return null;
    }

    // --- a member's bare name ---

    /// <summary>
    /// A member named bare where nothing gives it a receiver.
    /// Between a type's braces the names of its members are in scope, and a static one
    /// is reached by its name alone. A field or a method that is not static belongs to an
    /// instance and is written through it — <c>this.label</c>, <c>this.size()</c> —, a variant
    /// through its type, as in a pattern (<c>LYR-SEM0111</c>). The bare name is refused here,
    /// once and with what to write.
    ///
    /// <para>It used to be accepted without a word: a field was typed as the error type, which
    /// silences everything after it, a method as its function type without the receiver — and
    /// the lowering met a reference it had no word for (<c>LYR-ICE0002</c>), an error type
    /// (<c>LYR-ICE0001</c>) or a call one argument short (malformed IR). In a method of a
    /// generic type that no instance asked for, nothing was said at all.</para>
    ///
    /// <para>Of a static and a method of one name the call's count chooses first (08 §1.2):
    /// such a set is left to the choice, and <see cref="BareChoice"/> asks again for what was
    /// chosen.</para>
    /// </summary>
    /// <returns>The error type when the name was refused, <c>null</c> when it is no such name.</returns>
    private LyrType? BareMember(IdentifierExpr id, SymbolTable scope, bool called)
    {
        if (_compilerWritten.Contains(id)) return null;
        for (var holder = scope; holder is not null; holder = holder.Parent)
        {
            if (holder.LookupLocal(id.Name) is not { } found) continue;
            return found switch
            {
                FieldSymbol or EnumVariantSymbol when TypeBodyOf(holder) is { } owner
                    => RefuseBare(id, found, owner, called),
                FunctionSymbol when holder.OverloadsLocal(id.Name) is { Count: > 0 } set
                                    && set.All(f => !f.IsStatic) && MethodOwner(set[0], holder) is { } owner
                    => RefuseBare(id, set[0], owner, called),
                _ => null,
            };
        }
        return null;
    }

    /// <summary>The same question for the function a count or an expected type chose among
    /// several of one name.</summary>
    private LyrType? BareChoice(IdentifierExpr id, FunctionSymbol chosen, SymbolTable scope, bool called)
    {
        if (chosen.IsStatic || _compilerWritten.Contains(id)) return null;
        for (var holder = scope; holder is not null; holder = holder.Parent)
            if (holder.LookupLocal(id.Name) is not null)
                return MethodOwner(chosen, holder) is { } owner ? RefuseBare(id, chosen, owner, called) : null;
        return null;
    }

    /// <summary>The bare names refused: a call whose callee is one chooses no function of the
    /// name after it.</summary>
    private readonly HashSet<Node> _bareRefused = new(ReferenceEqualityComparer.Instance);

    private LyrType RefuseBare(IdentifierExpr id, Symbol member, string owner, bool called)
    {
        _result.BindRef(id, member);
        _bareRefused.Add(id);

        var name = id.Name;
        if (member is EnumVariantSymbol)
            return Report(id.Span, "LYR-SEM0055",
                $"'{name}' is a variant of {owner} — a variant is written '.{name}' or '{owner[1..^1]}.{name}'");

        var what = member is FieldSymbol ? "a field" : "a method";
        var how = _currentThis is null
            ? member is FieldSymbol
                ? "there is no 'this' here"
                : $"there is no 'this' here: call it on a value, or declare it 'static fn {name}(…)'"
            : called ? $"call it as 'this.{name}(…)'"
            : member is FieldSymbol ? $"write 'this.{name}'"
            : $"as a value it is 'this.{name}'";
        return Report(id.Span, "LYR-SEM0055", $"'{name}' is {what} of {owner} and needs a receiver — {how}");
    }

    /// <summary>The type a method found bare belongs to, as a diagnostic names it — the type
    /// whose body or whose block holds it; <c>null</c> for a function of a module.</summary>
    private string? MethodOwner(FunctionSymbol method, SymbolTable holder) =>
        _comp.Extensions.BlockOf(method) is { } block
            ? block.Target is { } target ? $"'{target.Name}'" : "the block's type"
            : TypeBodyOf(holder);

    /// <summary>The tables that hold a type's own members, with the type's name in quotes.</summary>
    private Dictionary<SymbolTable, string>? _typeBodies;

    /// <summary>The type whose body <paramref name="table"/> is, as a diagnostic names it;
    /// <c>null</c> for a module's table, a block's and a body's own scopes.</summary>
    private string? TypeBodyOf(SymbolTable table)
    {
        if (_typeBodies is null)
        {
            _typeBodies = new Dictionary<SymbolTable, string>(ReferenceEqualityComparer.Instance);
            foreach (var module in _comp.Modules)
                foreach (var type in module.Members.Symbols.OfType<TypeSymbol>())
                    _typeBodies[type.Members] = $"'{type.Name}'";
        }
        return _typeBodies.GetValueOrDefault(table);
    }

    /// <summary>
    /// Where a call's bare callee is looked up, when that is not the call's own scope: in a call
    /// a field counts only if it can be called. <c>label()</c> beside a
    /// field <c>label: string</c> means the function outside, so a field <c>size</c> or
    /// <c>name</c> closes no function of that name to its type's methods. A local and a
    /// parameter hide whole, as everywhere; a field that holds a function is what the call
    /// means, and so is one that may hold one (<c>?fn() -&gt; int</c> — it says itself that it is
    /// not called before it is unwrapped).
    /// </summary>
    /// <returns>The field passed, the type's body it stands in and the scope the lookup goes on
    /// in — an empty one where the name is nobody else's; <c>null</c> when no field is passed.</returns>
    private (FieldSymbol Passed, SymbolTable Body, SymbolTable Outward)? PastAField(IdentifierExpr callee, SymbolTable scope)
    {
        if (_compilerWritten.Contains(callee)) return null;
        (FieldSymbol Field, SymbolTable Body)? passed = null;
        for (var holder = scope; holder is not null; holder = holder.Parent)
        {
            if (holder.LookupLocal(callee.Name) is not { } found) continue;
            if (found is FieldSymbol field && !CanBeCalled(FieldType(field)))
            {
                passed ??= (field, holder);
                continue;
            }
            return passed is { } before ? (before.Field, before.Body, holder) : null;
        }
        return passed is { } alone ? (alone.Field, alone.Body, Nowhere) : null;
    }

    private static readonly SymbolTable Nowhere = new();

    private static bool CanBeCalled(LyrType type) =>
        type is FnType or Optional { Inner: FnType } || type.IsError;

    private FnType FnTypeOf(FunctionSymbol f)
    {
        // In a default set in place for a conformer 'Self' is the conformer — in the
        // default's body. A member's signature resolved here names ITS interface's Self, which the
        // caller substitutes with the receiver: an 'equals(o: Self)' asked of a field's type 'T'
        // takes a 'T', not the conformer.
        var savedSelf = _selfAs;
        _selfAs = null;
        try { return FnTypeOfInner(f); }
        finally { _selfAs = savedSelf; }
    }

    private FnType FnTypeOfInner(FunctionSymbol f)
    {
        var fn = (FunctionDecl)f.Declaration!;
        // a constraint only goes on as the error type, said where the declaration is checked
        var ps = fn.Parameters.Select(p => ValueTypeAt(ResolveType(p.Type, _comp.Builtins), null)).ToArray();
        // 'never' is a return type like any other: 'panic', 'unreachable' and 'todo' say it
        // in their declarations, and so may any function.
        var ret = fn.ReturnType is not null ? ValueTypeAt(ResolveType(fn.ReturnType, _comp.Builtins), null) : LyrType.Void;
        return new FnType(ps, CoroutineThrowsOf(fn, ret, _comp.Builtins)) { Throws = DeclaredThrowsOf(fn), Places = PlacesOf(fn) };
    }

    /// <summary>Which of a declaration's parameters take a place; empty when none does.</summary>
    private static bool[] PlacesOf(FunctionDecl fn) =>
        fn.Parameters.Any(p => p.IsPlace) ? fn.Parameters.Select(p => p.IsPlace).ToArray() : [];

    /// <summary>
    /// Where a coroutine function's <c>throws</c> clause belongs: on the COROUTINE it returns.
    ///
    /// <para><c>fn gen(): Coroutine&lt;int&gt; throws Exception</c> has one clause and it has always
    /// described one thing — that pulling this coroutine may throw. The call cannot: it runs no
    /// body, it builds a suspended frame. Until 3.0 the clause was checked at the call anyway,
    /// which is why the demand appeared to follow the local variable and vanished at the first
    /// field or optional (#73).</para>
    ///
    /// <para>Only when the return type IS a coroutine. A function returning <c>?Coroutine&lt;T&gt;</c>
    /// is not a coroutine function — it cannot yield — so its clause stays its own.</para>
    /// </summary>
    private LyrType CoroutineThrowsOf(FunctionDecl fn, LyrType declared, SymbolTable scope) =>
        fn.Throws is { } clause && declared is CoroutineOf { Throws.Length: 0 } co && CoroutineShape.IsCoroutine(fn)
            // A coroutine's type carries its pulls' set as the clause writes it: several stay
            // several, as a function's do.
            ? co with { Throws = clause.Types.Length == 0 ? ThrownTypeOf(null, scope) is { } any ? [any] : [] : ResolveThrownSet(clause, scope) }
            : declared;

    /// <summary>What a <c>throws</c> names: the written type, or <c>std.core</c>'s <c>Error</c>
    /// when it names none — the "anything" the typeless clause means.</summary>
    private LyrType? ThrownTypeOf(TypeNode? written, SymbolTable scope) =>
        written is null
            ? _error is { } any ? new NamedRef(any) : null
            : ResolveType(written, scope);

    /// <summary>
    /// Every function a call's callee could mean. One entry — the ordinary case — is not an
    /// overload set and the caller does nothing with it.
    ///
    /// <para>Read off the tables the lookup itself used, and AFTER the callee was checked, so the
    /// receiver of a method call is already typed and nothing is checked twice.</para>
    /// </summary>
    private IReadOnlyList<OverloadCandidate> OverloadCandidates(Expr callee, SymbolTable scope)
    {
        switch (callee)
        {
            case IdentifierExpr id:
            {
                // A desugared operator calls std.core's helper whatever the scope holds.
                var set = _compilerWritten.Contains(id) && CoreOverloads(id.Name, internals: true) is { Count: > 0 } helpers
                    ? helpers : scope.Overloads(id.Name);
                if (set.Count == 0) set = ImplicitOverloads(id, id.Name);
                return set.Select(f => new OverloadCandidate(f, FromExtension: false)).ToArray();
            }

            // A STATIC method or an enum's, where the receiver NAMES the type rather than being
            // a value of it: 'Id.of(7)'. The members are the same table and the same blocks; only
            // the way in differs, and reading the receiver's type as a value type finds nothing
            // here. A builtin's statics are all its blocks': 'int8.parse(s, 16)'. A generic type's
            // are named with type arguments the set does not substitute, so its blocks stay out.
            case MemberExpr mem when ReceiverTypeOf(mem) is NonValueType { Symbol: TypeSymbol named, Instance: var written }:
                return MemberOverloads(named, mem.Member, withBlocks: named.Generics.Length == 0 || written is not null, receiver: written);

            // A MODULE-qualified name ('net.localPort', alias or dotted path): the module's
            // members hold the whole overload set, and the qualified route must see the same
            // set a selective import brings — §4.3a would otherwise depend on the import
            // style. Only public members take part from the outside, as for the single lookup.
            case MemberExpr mem when ModuleReceiverOf(mem.Target, scope) is { } mod:
                return mod.Members.OverloadsLocal(mem.Member)
                    .Where(f => _currentModule is null || _comp.Visible(f, _currentModule))
                    .Select(f => new OverloadCandidate(f, FromExtension: false)).ToArray();

            // A method or an extension. Both scopes contribute, because both are searched when a
            // member is looked up: own members first, then the visible extensions.
            case MemberExpr mem when TypeFacts.SymbolOf(ReceiverTypeOf(mem)) is { } ts:
                return MemberOverloads(ts, mem.Member, withBlocks: true, receiver: ReceiverTypeOf(mem));

            // A block on a shape, 'extend<T> T[]': its members are the scope, where the
            // receiver meets the block's target and constraints.
            case MemberExpr mem when ShapeBlockOverloads(ReceiverTypeOf(mem), mem.Member) is { Count: > 0 } shaped:
                return shaped;

            default:
                return [];
        }
    }

    /// <summary>A type's members of one name, its own first, then its visible blocks' — the one
    /// scope 08 §1.2 counts in. Members of several CONFORMANCE blocks are scoped to their
    /// interfaces, not a set to choose from: the lookup refused the unqualified call
    /// already.</summary>
    private List<OverloadCandidate> MemberOverloads(TypeSymbol ts, string member, bool withBlocks, LyrType? receiver = null)
    {
        var found = ts.Members.OverloadsLocal(member).Where(MayName)
            .Select(f => new OverloadCandidate(f, FromExtension: false)).ToList();
        if (!withBlocks) return found;
        var scoped = ConformanceBlocksNaming(ts, member, receiver) > 1 && !InstancesOfOneInterface(ts, member, receiver);
        foreach (var ext in _comp.Extensions.MethodsFor(ts))
            if (ext.Symbol.Name == member
                && Reaches(ext)
                && MayName(ext.Symbol)
                && (receiver is null || ext.Block.Generics.Length > 0
                    || ext.Block.Decl.Target is not NamedType { TypeArguments.Length: > 0 }
                    || BlockSubstitution(ext.Block, receiver, open: true) is not null)
                && !(scoped && ext.InConformanceBlock)
                && !found.Any(c => ReferenceEquals(c.Fn, ext.Symbol)))
                found.Add(new OverloadCandidate(ext.Symbol, FromExtension: true));
        return found;
    }

    /// <summary>Do the conformance blocks that implement a name all give instances of one generic
    /// interface — <c>From&lt;int&gt;</c> and <c>From&lt;string&gt;</c>?</summary>
    private bool InstancesOfOneInterface(TypeSymbol ts, string member, LyrType? receiver = null)
    {
        var given = _comp.Extensions.MethodsFor(ts)
            .Where(ext => ext.Symbol.Name == member && ext.InConformanceBlock
                && (receiver is null || ext.Block.Generics.Length > 0
                    || ext.Block.Decl.Target is not NamedType { TypeArguments.Length: > 0 }
                    || BlockSubstitution(ext.Block, receiver, open: true) is not null))
            .Select(ext => ext.Block).Distinct()
            .SelectMany(block => block.Decl.Interfaces.Select(node => Conformance.InterfaceOf(node, _binding)))
            .Distinct().ToList();
        return given is [{ Generics.Length: > 0 }];
    }

    /// <summary>How many conformance BLOCKS implement a name — blocks, not members: one block that
    /// holds the name at two counts is an overload set, two blocks that hold it are the
    /// scoped exception.</summary>
    private int ConformanceBlocksNaming(TypeSymbol ts, string member, LyrType? receiver = null) =>
        _comp.Extensions.MethodsFor(ts)
            .Where(ext => ext.Symbol.Name == member && ext.InConformanceBlock
                && (receiver is null || ext.Block.Generics.Length > 0
                    || ext.Block.Decl.Target is not NamedType { TypeArguments.Length: > 0 }
                    || BlockSubstitution(ext.Block, receiver, open: true) is not null))
            .Select(ext => ext.Block).Distinct().Count();

    /// <summary>One function a call could mean, and whether it came from an <c>extend</c> block
    /// rather than from the type itself. The second half decides only where the first cannot: an
    /// own member and an extension that fit a call EQUALLY well are not an ambiguity, because the
    /// member has won that since extensions existed.</summary>
    private readonly record struct OverloadCandidate(FunctionSymbol Fn, bool FromExtension);

    /// <summary>The module a qualified callee's receiver names — an alias (<c>net</c>) or a
    /// dotted path (<c>std.io.net</c>) — and <c>null</c> for every receiver that is a value.
    /// </summary>
    private ModuleSymbol? ModuleReceiverOf(Expr target, SymbolTable scope)
    {
        switch (target)
        {
            case IdentifierExpr id:
            {
                var found = scope.Lookup(id.Name);
                if (found is ImportBindingSymbol ib) found = ib.Target;
                return found as ModuleSymbol;
            }
            case MemberExpr mem when ModuleReceiverOf(mem.Target, scope) is { } outer:
            {
                var inner = outer.Members.LookupLocal(mem.Member);
                if (inner is ImportBindingSymbol ib) inner = ib.Target;
                return inner as ModuleSymbol;
            }
            default:
                return null;
        }
    }

    /// <summary>The receiver's type as the checker recorded it a moment ago, with an optional
    /// receiver unwrapped the way the member lookup unwraps it.</summary>
    private LyrType ReceiverTypeOf(MemberExpr mem)
    {
        var target = _result.TypeOf(mem.Target);
        return mem.IsOptional && target is Optional opt ? opt.Inner : target ?? LyrType.Error;
    }

    /// <summary>The members of one name of the shape blocks that reach the receiver, its target
    /// matched and its constraints held, as the single lookup finds them.</summary>
    private List<OverloadCandidate> ShapeBlockOverloads(LyrType receiver, string member)
    {
        var found = new List<OverloadCandidate>();
        if (!IsShape(receiver)) return found;
        foreach (var block in _comp.Extensions.Blocks)
            if (IsShapeBlock(block) && Reaches(block)
                && block.MethodScope.OverloadsLocal(member) is { Count: > 0 } named
                && BlockSubstitution(block, receiver) is not null)
                found.AddRange(named.Where(MayName).Select(f => new OverloadCandidate(f, FromExtension: true)));
        return found;
    }

    /// <summary>The chosen overload's type, seen from the call site: through the receiver's
    /// instance for a method of a generic type, through the block's binding for a shape's block,
    /// plain otherwise.</summary>
    private LyrType OverloadTypeOf(FunctionSymbol chosen, Expr callee)
    {
        if (callee is MemberExpr mem)
        {
            var rawReceiver = ReceiverTypeOf(mem);
            var receiver = rawReceiver is NonValueType { Instance: { } written } ? written : rawReceiver;
            if (_comp.Extensions.BlockOf(chosen) is { Decl.Target: NamedType { TypeArguments.Length: > 0 } } extBlock
                && BlockSubstitution(extBlock, receiver, open: true) is { } extMap)
                return Substitute(FnTypeOf(chosen), extMap);
            if (IsShape(rawReceiver) && _comp.Extensions.BlockOf(chosen) is { } shapeBlock && IsShapeBlock(shapeBlock)
                && BlockSubstitution(shapeBlock, rawReceiver) is { } shapeMap)
                return Substitute(FnTypeOf(chosen), shapeMap);
            if (receiver is GenericInstance gi)
                return Substitute(FnTypeOf(chosen), SubstMap(gi));
        }
        return FnTypeOf(chosen);
    }

    /// <summary>
    /// Which overload a call means.
    ///
    /// <para><b>The arguments decide, and only the arguments.</b> Not the return type — a call
    /// site does not always have one to offer, and a rule that sometimes reads the context and
    /// sometimes does not is a rule nobody can hold in their head.</para>
    ///
    /// <para>A LAMBDA argument takes no part: it has no type until a parameter gives it one, so
    /// letting it choose would be circular. Candidates are separated by the other arguments, and
    /// when they are not, the call is ambiguous and says so.</para>
    /// </summary>
    /// <returns><c>null</c> when nothing fits or too much does; the diagnostic is already
    /// reported.</returns>
    private FunctionSymbol? SelectOverload(CallExpr call, IReadOnlyList<OverloadCandidate> candidates,
        SymbolTable scope)
    {
        // ONE SYMBOL IS ONE CANDIDATE, however many times it reached this list. Importing a name
        // twice -- 'import std.io.console { println };' written on two lines -- put the same
        // FunctionSymbol into the set twice, and two copies of one function fit each other
        // exactly by construction: the call was then reported AMBIGUOUS between a function and
        // itself, with two identical notes pointing at one declaration.
        //
        // Deduplicated here rather than at the import, because a name may arrive by more than one
        // route -- a namespace import beside a selective one, a re-export -- and none of those
        // routes is the wrong one. What is wrong is counting a function twice because it was
        // named twice.
        if (candidates.Count > 1) candidates = candidates.Distinct().ToArray();

        // The count decides, and the declaration rule made the count decisive: two
        // candidates of one scope never take the same number. Names decide nothing.
        var count = call.Arguments.Length;
        var fitting = candidates.Where(c => Takes(c.Fn, count)).ToList();

        if (fitting.Count == 0)
        {
            var notes = candidates.Select(c => new DiagnosticNote(c.Fn.Declaration?.Span ?? default,
                $"this one takes {DisplayArity(c.Fn)}")).ToList();
            if (HiddenOverload(call, candidates[0].Fn.Name, count) is { } hidden) notes.Add(hidden);
            _de.Report("LYR-SEM0087", Severity.Error, call.Span,
                $"no '{candidates[0].Fn.Name}' takes {count} argument(s)", notes.ToArray());
            return null;
        }

        if (fitting.Count > 1 && ChosenByInstance(call, fitting, scope) is { } byType)
            return byType.Chosen;

        // An own member and an extension of one name: the pair is a declaration error
        // (LYR-SEM0121, where the block is checked), and the call takes the member, saying
        // nothing twice.
        if (fitting.Count > 1 && fitting.Any(f => !f.FromExtension))
            fitting = fitting.Where(f => !f.FromExtension).ToList();

        if (fitting.Count > 1)
        {
            _de.Report("LYR-SEM0086", Severity.Error, call.Span,
                $"'{candidates[0].Fn.Name}' is ambiguous for {count} argument(s): "
                + $"{fitting.Count} declarations take that many",
                fitting.Select(f => new DiagnosticNote(f.Fn.Declaration?.Span ?? default,
                    $"this one takes {DisplayArity(f.Fn)}")).ToArray());
            return null;
        }

        return fitting[0].Fn;
    }

    /// <summary>
    /// Members of one count that answer instances of one generic interface (05 §3 rule 5):
    /// the one whose parameters take the arguments' types — <c>Label.from(3)</c> is the
    /// <c>From&lt;int&gt;</c> one. <c>null</c> where they are no such set; no choice where the
    /// arguments fit none or more than one, the ambiguity reported with the way to write it.
    /// </summary>
    private (FunctionSymbol? Chosen, bool Settled)? ChosenByInstance(CallExpr call, List<OverloadCandidate> fitting, SymbolTable scope)
    {
        if (call.Callee is not MemberExpr mem) return null;
        var rawReceiver = _result.TypeOf(mem.Target);
        var receiver = rawReceiver is NonValueType { Instance: var inst } ? inst : rawReceiver;
        var owner = rawReceiver switch
        {
            NonValueType { Symbol: TypeSymbol named } => named,
            var t when t is not null => TypeFacts.SymbolOf(t),
            _ => null,
        };
        if (owner is null) return null;
        for (var i = 0; i < fitting.Count; i++)
            for (var j = i + 1; j < fitting.Count; j++)
                if (!AnswerTwoInstances(owner, fitting[i].Fn, fitting[j].Fn, receiver)) return null;

        LyrType?[] given;
        using (_de.Mute())
            given = call.Arguments.Select(a => a is LambdaExpr ? null : (LyrType?)CheckExpr(a, scope)).ToArray();
        var taking = fitting.Where(f => OverloadTypeOf(f.Fn, call.Callee) is FnType fn
            && given.Select((t, i) => t is null || i >= fn.Parameters.Length || IsAssignable(call.Arguments[i], t, fn.Parameters[i])).All(ok => ok))
            .ToList();
        if (taking.Count == 1) return (taking[0].Fn, true);
        // A literal takes several types; the one whose parameters are the arguments' own types
        // comes first — '3' is an 'int' and takes the 'From<int>' one beside 'From<float>'.
        var exact = taking.Where(f => OverloadTypeOf(f.Fn, call.Callee) is FnType fn
            && given.Select((t, i) => t is null || i >= fn.Parameters.Length || LyrType.Equal(t, fn.Parameters[i])).All(ok => ok))
            .ToList();
        if (exact.Count == 1) return (exact[0].Fn, true);
        var shown = string.Join(", ", given.Select(t => t is null ? "_" : TypeFacts.Display(t)));
        _de.Report("LYR-SEM0086", Severity.Error, call.Span,
            taking.Count == 0
                ? $"no '{fitting[0].Fn.Name}' of '{owner.Name}' takes ({shown}) — each answers an instance of one interface, and the arguments' types choose"
                : $"'{fitting[0].Fn.Name}' of '{owner.Name}' is ambiguous for ({shown}): {taking.Count} instances take it and none is the argument's own type — write it with 'as'",
            (taking.Count == 0 ? fitting : taking).Select(f => new DiagnosticNote(f.Fn.Declaration?.Span ?? default,
                $"this one takes {TypeFacts.Display(FnTypeOf(f.Fn))}")).ToArray());
        return (null, true);
    }

    /// <summary>
    /// <c>same(a, b)</c>: whether two references are one object.
    /// Identity belongs to references — a class, an array, a coroutine — and both sides have
    /// one type. On a value it is an ERROR, not <c>false</c>: a struct has no identity to ask
    /// about, not even a stable address, and an answer would invent one.
    /// </summary>
    private LyrType CheckSame(CallExpr call, IdentifierExpr callee, SymbolTable scope)
    {
        _result.BindRef(callee, _same!);
        var types = call.Arguments.Select(a => CheckExpr(a, scope)).ToArray();
        if (types.Length != 2)
            return Report(call.Span, "LYR-SEM0014", $"'same' takes two references, got {types.Length} argument(s)");
        if (types[0].IsError || types[1].IsError) return LyrType.Bool;

        foreach (var type in types)
        {
            var reference = TypeFacts.KindOf(type) == TypeSymbolKind.Class || type is ArrayOf or CoroutineOf;
            if (reference) continue;
            Report(call.Span, "LYR-SEM0003",
                $"'same' asks whether two references are one object, and '{TypeFacts.Display(type)}' is "
                + (type is Optional ? "an optional; narrow it first"
                    : "a value, which has no identity; compare values with '=='"));
            return LyrType.Bool;
        }

        if (!LyrType.Equal(types[0], types[1]))
            Report(call.Span, "LYR-SEM0003",
                $"'same' compares two references of one type, got '{TypeFacts.Display(types[0])}' and '{TypeFacts.Display(types[1])}'");
        return LyrType.Bool;
    }

    /// <summary>The interface an expression names — bare, or through a module — and <c>null</c>
    /// for everything else, a local of that name included. A bare name means what it means
    /// everywhere (<see cref="NameOf"/>): the scope's, then the prelude's — <c>Display.show(x)</c>
    /// without an import.</summary>
    private TypeSymbol? InterfaceNamed(Expr target, SymbolTable scope)
    {
        static Symbol? Unwrap(Symbol? symbol) => symbol is ImportBindingSymbol binding ? binding.Target : symbol;
        var named = target switch
        {
            IdentifierExpr id => Unwrap(NameOf(id, scope)),
            MemberExpr { IsOptional: false, Target: IdentifierExpr holder } member
                when Unwrap(scope.Lookup(holder.Name)) is ModuleSymbol module
                => Unwrap(module.Members.LookupLocal(member.Member)),
            _ => null,
        };
        return named is TypeSymbol { Kind: TypeSymbolKind.Interface } iface ? iface : null;
    }

    /// <summary>The class or struct a callee NAMES, when the callee is a type name in call
    /// position: <c>Point</c>, or <c>geometry.Point</c> through a module. A local of that name
    /// shadows the type as it does everywhere, and a bare name means what it means everywhere
    /// (<see cref="NameOf"/>): the scope's, then the prelude's — <c>Exception("…")</c>. Generic
    /// types wait for the generics slice.</summary>
    private TypeSymbol? ConstructedType(Expr callee, SymbolTable scope)
    {
        static Symbol? Unwrap(Symbol? symbol) => symbol is ImportBindingSymbol binding ? binding.Target : symbol;
        var named = callee switch
        {
            IdentifierExpr id => Unwrap(NameOf(id, scope)),
            MemberExpr { IsOptional: false, Target: IdentifierExpr holder } member
                when Unwrap(scope.Lookup(holder.Name)) is ModuleSymbol module
                => Unwrap(module.Members.LookupLocal(member.Member)),
            _ => null,
        };
        if (named is TypeSymbol { Kind: TypeSymbolKind.Alias, Generics.Length: 0 } alias)
        {
            var expanded = ExpandConcreteAlias(alias, callee.Span);
            return TypeFacts.SymbolOf(expanded) is { Kind: TypeSymbolKind.Class or TypeSymbolKind.Struct } target
                ? target : null;
        }
        return named is TypeSymbol { Kind: TypeSymbolKind.Class or TypeSymbolKind.Struct, Generics.Length: 0 } type
            ? type : null;
    }

    /// <summary>
    /// <c>Point { v }</c>: a trailing block holding one name, after a struct, a class or a
    /// struct variant, is the shorthand initializer it reads as, <c>Point { v = v }</c>. The parser
    /// cannot tell it from <c>run { v }</c> and reads a trailing block; what the callee names
    /// decides here. A type with a trailing block was an error before — its factory, if any, is
    /// called with parentheses — so no program that compiled changes its meaning. The name's read
    /// is the block's own node, so every walk over the written call sees it. <c>null</c> where the
    /// call is no such thing. Resolved without a mark or a report: the initializer does that.
    /// </summary>
    private StructInitExpr? ShorthandInitOf(CallExpr call, SymbolTable scope, LyrType? expected)
    {
        // 'T { a = 1; b = 2; }': an initializer whose fields end with ';' reads as a block after a
        // call. Where the name is a type and the block holds nothing but such assignments, it is
        // the initializer — each ';' said, and the fields checked as written.
        if (call.TypeArguments is null
            && call.Arguments is [LambdaExpr { Form: LambdaForm.Trailing, Body: Block { Statements.Length: > 0 } body } assigned]
            && assigned.Parameters.All(p => p.Implicit)
            && body.Statements.All(s => s is ExprStmt { Expr: AssignExpr { Operator: null, Target: IdentifierExpr } }
                                     or TailExprStmt { Expr: AssignExpr { Operator: null, Target: IdentifierExpr } }))
            return SemicolonInitOf(call, body, scope);
        if (call.TypeArguments is not null
            || call.Arguments is not [LambdaExpr { Form: LambdaForm.Trailing, Body: IdentifierExpr field } block]
            || block.Parameters.Any(p => !p.Implicit))
            return null;

        static bool Fielded(Symbol? s) =>
            s is TypeSymbol { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class }
                or EnumVariantSymbol { Declaration: EnumVariant { StructFields: not null } };

        string[] path;
        Span nameSpan;
        var implicitly = false;
        switch (call.Callee)
        {
            case ImplicitMemberExpr im:
                if (EnumFromExpected(expected) is not { } target || !Fielded(target.def.Members.LookupLocal(im.Name))) return null;
                path = [im.Name];
                nameSpan = im.Span with { Start = im.Span.End - im.Name.Length };
                implicitly = true;
                break;
            case IdentifierExpr or MemberExpr when NamePath(call.Callee) is { } names:
            {
                var cur = ResolveInitTargetForRewrite(names, scope, call.Span);
                // 'Triangle { v }' where an enum is expected names its variant, as in an initializer.
                var contextual = cur is null && names.Length == 1 && EnumFromExpected(expected) is { } ex
                    && Fielded(ex.def.Members.LookupLocal(names[0]));
                if (!contextual && !Fielded(cur)) return null;
                path = names;
                nameSpan = call.Callee is MemberExpr m ? m.MemberSpan : call.Callee.Span;
                break;
            }
            default:
                return null;
        }
        return new StructInitExpr(path, [],
            [new StructInitField(field.Name, field, field.Span) { NameSpan = field.Span, IsShorthand = true }], call.Span)
            { NameSpan = nameSpan, IsImplicit = implicitly };
    }

    private Symbol? ResolveInitTargetForRewrite(string[] names, SymbolTable scope, Span span)
    {
        var cur = scope.Lookup(names[0]) ?? ImplicitType(span.File, names[0]);
        for (var i = 1; i < names.Length && cur is not null; i++)
        {
            if (cur is ImportBindingSymbol through) cur = through.Target;
            if (cur is TypeSymbol { Kind: TypeSymbolKind.Alias, Generics.Length: 0 } stepAlias
                && TypeFacts.SymbolOf(ExpandConcreteAlias(stepAlias, span)) is { } stepTarget)
                cur = stepTarget;
            cur = cur switch
            {
                ModuleSymbol mod => mod.Members.LookupLocal(names[i]),
                TypeSymbol t => t.Members.LookupLocal(names[i]),
                _ => null,
            };
        }
        if (cur is ImportBindingSymbol reached) cur = reached.Target;
        if (cur is TypeSymbol { Kind: TypeSymbolKind.Alias, Generics.Length: 0 } finalAlias
            && TypeFacts.SymbolOf(ExpandConcreteAlias(finalAlias, span)) is { } finalTarget)
            cur = finalTarget;
        return cur;
    }

    /// <summary>The initializer a block of assignments after a type's name stands for, each ';' that
    /// ends a field said with the ',' it means; <c>null</c> where the name is no type with fields.</summary>
    private StructInitExpr? SemicolonInitOf(CallExpr call, Block body, SymbolTable scope)
    {
        if (NamePath(call.Callee) is not { } names) return null;
        var cur = ResolveInitTargetForRewrite(names, scope, call.Span);
        if (cur is not (TypeSymbol { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class }
                or EnumVariantSymbol { Declaration: EnumVariant { StructFields: not null } }))
            return null;

        var text = _comp.Sources.GetText(call.Span.File);
        var fields = new List<StructInitField>();
        for (var k = 0; k < body.Statements.Length; k++)
        {
            var statement = body.Statements[k];
            var assignment = (AssignExpr)(statement is ExprStmt e ? e.Expr : ((TailExprStmt)statement).Expr);
            var name = (IdentifierExpr)assignment.Target;
            fields.Add(new StructInitField(name.Name, assignment.Value, assignment.Span) { NameSpan = name.Span });
            if (statement is not ExprStmt) continue;
            // the ';' that ends the statement: a ',' between fields, nothing after the last
            var at = statement.Span.End - 1;
            while (at > assignment.Span.End && char.IsWhiteSpace(text[at])) at--;
            if (text[at] != ';') continue;
            var semi = new Span(call.Span.File, at, at + 1);
            var last = k == body.Statements.Length - 1;
            _de.Report(new Diagnostic("LYR-PAR0064", Severity.Error, semi,
                "an initializer separates its fields with ',' — ';' ends a statement",
                [DiagnosticNote.Suggest(last ? "take it out" : "write ','", new Replacement(semi, last ? "" : ",", Applicability.Safe))]));
        }
        return new StructInitExpr(names, [], fields.ToArray(), call.Span)
            { NameSpan = call.Callee is MemberExpr m ? m.MemberSpan : call.Callee.Span };
    }

    /// <summary>The names of a callee written as a path, <c>geo.Shape.Rect</c>; <c>null</c> for anything else.</summary>
    private static string[]? NamePath(Expr callee) => callee switch
    {
        IdentifierExpr id => [id.Name],
        MemberExpr { IsOptional: false } m when NamePath(m.Target) is { } head => [.. head, m.Member],
        _ => null,
    };

    /// <summary>
    /// <c>Point(1, 2)</c> is <c>Point.new(1, 2)</c>: a type name
    /// in call position means the type's factory, and <c>new</c> is an ordinary static
    /// function — there are no constructors, so there is no half-built <c>this</c>, and a
    /// factory may validate, answer an optional, throw, or hand out an object that exists. The
    /// call is checked as the member call it stands for and stored for the lowering, the seam
    /// the operators use.
    /// </summary>
    /// <param name="named">The scope the type's name was found in — the call's own, or the one
    /// beyond a field of that name (<see cref="PastAField"/>).</param>
    private LyrType CheckConstruction(CallExpr call, TypeSymbol type, SymbolTable scope, SymbolTable named, LyrType? expected)
    {
        if (type.Members.LookupLocal("new") is not FunctionSymbol { Declaration: FunctionDecl { IsStatic: true } })
        {
            foreach (var argument in call.Arguments) CheckExpr(argument, scope);
            return Report(call.Span, "LYR-SEM0013",
                $"'{type.Name}(…)' calls '{type.Name}.new(…)', and '{type.Name}' declares no 'static fn new' — "
                + $"build the value with its initializer, '{type.Name} {{ … }}', or declare the factory");
        }

        // MemberSpan stays invalid, as on the operator desugar: the text writes no 'new'.
        var factory = new MemberExpr(call.Callee, "new", IsOptional: false, call.Callee.Span) { MemberSpan = default };
        // The call as it was written — its names, the parentheses of its arguments — with the
        // factory for its callee. The type arguments were the type's, read where it was resolved.
        var meant = call with { Callee = factory, TypeArguments = null };
        // Typed where the name was found, so the member's target is not looked up again from
        // the call's scope, where a field stands before it.
        if (!ReferenceEquals(named, scope))
        {
            CheckTarget(call.Callee, named);
            _typedReceiver.Add(factory);
        }
        var result = CheckExpr(meant, scope, expected);
        _result.DesugarOperator(call, meant);
        return result;
    }

    /// <summary>
    /// The callee of a call, checked with the expected RESULT type behind it.
    ///
    /// <para>Needed at exactly one place: an enum variant without written type arguments.
    /// <c>Opt.Some(7)</c> names the instance nowhere, <c>let o: Opt&lt;int&gt; = …</c> does — and the
    /// struct form <c>Ev.Hit { … }</c> has always read the context.</para>
    ///
    /// <para>The expected type belongs to the call, not to the callee; it is therefore used ONLY for
    /// resolving the instance and is not passed on as an expectation about the function type.</para>
    /// </summary>
    private LyrType CheckTargetOfCall(Expr callee, SymbolTable scope, LyrType? expected)
    {
        // A name meaning SEVERAL functions is not ambiguous here, and must not be reported as
        // though it were: this is the one position where something else chooses — the arguments,
        // a moment later in CheckCall. The first candidate is bound so the ordinary path has a
        // shape to work with, and the selection rebinds it.
        if (callee is IdentifierExpr bare && BareMember(bare, scope, called: true) is { } refused)
            return refused;

        if (callee is IdentifierExpr id && scope.Overloads(id.Name) is { Count: > 1 } set)
        {
            _result.BindRef(id, set[0]);
            return FnTypeOf(set[0]);
        }

        // A GENERIC function is likewise legitimate here and nowhere else as a bare name: as a
        // VALUE it is refused (fn values are monomorphic, §8.1), as a callee the inference is
        // about to substitute it. The import shell stays the bound symbol, as CheckIdentifier
        // binds it, so unused-import accounting sees the same reference either way.
        if (callee is IdentifierExpr gid && NameOf(gid, scope) is { } found // 'debugArray(xs)': the compiler's, std.core
            && (found is ImportBindingSymbol ib ? ib.Target : found)
                is FunctionSymbol { Generics.Length: > 0 } generic)
        {
            _result.BindRef(gid, found);
            var declared = FnTypeOf(generic);
            _result.SetType(gid, declared); // hover reads the callee's type off the table
            return declared;
        }

        // The member-shaped callee ('m.ident(…)') resolves through CheckMember, which cannot
        // otherwise tell a call from a value use — the same distinction the identifier gets from
        // the short circuit above, carried as a per-node mark.
        if (callee is MemberExpr marked) _calleePosition.Add(marked);

        return callee is MemberExpr or ImplicitMemberExpr ? CheckExpr(callee, scope, expected) : CheckExpr(callee, scope);
    }

    /// <summary>
    /// <c>.Red</c>: a member of the type this position expects, the type unnamed —
    /// a variant as it stands, the callee of <c>.Num(3)</c>, a static member. The
    /// expectation comes from the position: an initializer with a written type, an argument, a
    /// return, an assignment, the other side of <c>==</c>. Where none is, the member has no type
    /// to belong to, and the diagnostic says to name it.
    /// </summary>
    private LyrType CheckImplicitMember(ImplicitMemberExpr im, LyrType? expected)
    {
        if (expected is not null && !expected.IsError)
            _result.SetImplicitExpected(im, expected);

        if (EnumFromExpected(expected) is not { } target)
        {
            var hint = expected is null || expected.IsError
                ? "this position expects no particular type; name the enum"
                : $"this position expects '{TypeFacts.Display(expected)}', which is not an enum";
            return Report(im.Span, "LYR-SEM0113", $"'.{im.Name}' names a member of the type this position expects — {hint}");
        }

        var (type, symbol) = MemberOfType(target.def, im.Name, im.Span, target.instance);
        if (symbol is not null) _result.BindRef(im, symbol);
        // '.of(f)': no receiver to write the instance onto, and the lowering needs it to name the static.
        if (symbol is FunctionSymbol && target.instance is { } asked) _result.SetImplicitInstance(im, asked);
        return type;
    }

    /// <summary>A side of <c>==</c> that is typed by the other: an implicit member, an
    /// array literal — <c>[]</c> fixes no type of its own.</summary>
    private static bool TakesTheOtherSidesType(Expr e) => IsImplicitForm(e) || e is ArrayLitExpr;

    /// <summary>The forms that read the type they belong to from their position.</summary>
    private static bool IsImplicitForm(Expr e) =>
        e is ImplicitMemberExpr or CallExpr { Callee: ImplicitMemberExpr } or StructInitExpr { IsImplicit: true };

    private LyrType CheckUnary(UnaryExpr u, SymbolTable scope)
    {
        var t = CheckExpr(u.Operand, scope);
        if (t.IsError) return LyrType.Error;
        // An operand that gives no value leaves none to operate on: neither does the expression.
        if (t is NeverType) return LyrType.Never;
        switch (u.Operator)
        {
            case UnaryOp.Not:
                if (!TypeFacts.IsBool(t)) BadOp(u.Span, "!", t);
                return LyrType.Bool;
            case UnaryOp.Neg:
                if (TypeFacts.IsNumeric(t)) return t;
                return DesugarUnary(u, t, scope, _neg, "neg", "-") ?? BadOpType(u.Span, "-", t);
            case UnaryOp.BitNot:
                if (TypeFacts.IsInteger(t)) return t;
                return DesugarUnary(u, t, scope, _bitNot, "bitNot", "~") ?? BadOpType(u.Span, "~", t);
            case UnaryOp.FromEnd: // as an index it never reaches here: CheckIndexValue takes it
                return Report(u.Span, "LYR-SEM0114",
                    "'^n' counts from the end inside '[…]' only — as the index, or as a bound of its range");
            case UnaryOp.Place: // at a place parameter it never reaches here: CheckPlaceArgument takes it
                if (_metaPending.Count > 0) return t; // a body checked once, its call's receiver no one's yet: the rounds say it
                return Report(u.Span, "LYR-SEM0157",
                    "'&' hands a place to a place parameter, and this argument's parameter takes a value");
            default: // PreInc and PreDec
                if (!TypeFacts.IsInteger(t)) BadIncrement(u.Span, t);
                else if (!WriteThroughIndex(u.Operand, u, scope)) return LyrType.Error;
                return t;
        }
    }

    /// <summary><c>-x</c> as <c>x.neg()</c>, <c>~x</c> as <c>x.bitNot()</c>: the one
    /// conformance, the call checked through the ordinary member path and recorded as what the
    /// operator means. <c>null</c> where no interface takes part; the caller reports.</summary>
    private LyrType? DesugarUnary(UnaryExpr u, LyrType t, SymbolTable scope, TypeSymbol? iface, string method, string opText)
    {
        if (!CanConform(t) || iface is null) return null;
        if (!Satisfies(t, iface, new NamedRef(iface)))
        {
            _de.Report("LYR-SEM0003", Severity.Error, u.Span,
                $"'{opText}' is not defined for '{TypeFacts.Display(t)}' — it comes from '{iface.Name}': "
                + $"declare the type with ':: [{iface.Name}]' and a 'fn {method}(): {TypeFacts.Display(t)}'");
            return LyrType.Error;
        }
        var member = new MemberExpr(u.Operand, method, IsOptional: false, u.Span) { MemberSpan = default };
        var call = new CallExpr(member, [], u.Span);
        var type = CheckExpr(call, scope);
        if (type.IsError) return LyrType.Error;
        _result.DesugarOperator(u, call);
        return type;
    }

    private LyrType BadOpType(Span span, string op, LyrType t)
    {
        BadOp(span, op, t);
        return t;
    }

    private LyrType CheckPostfix(PostfixExpr p, SymbolTable scope)
    {
        var t = CheckExpr(p.Operand, scope);
        if (t.IsError) return LyrType.Error;
        switch (p.Operator)
        {
            case PostfixOp.ForceUnwrap:
                if (t is Optional o) return o.Inner;
                _de.Report("LYR-SEM0005", Severity.Error, p.Span, $"cannot force-unwrap non-nullable '{TypeFacts.Display(t)}'");
                return t;
            default: // Inc and Dec
                if (!TypeFacts.IsInteger(t)) BadIncrement(p.Span, t);
                else if (!WriteThroughIndex(p.Operand, p, scope)) return LyrType.Error;
                return t;
        }
    }

    private LyrType CheckBinary(BinaryExpr b, SymbolTable scope)
    {
        // 'x == .Red': the implicit member takes the other side's type, and so does an
        // array literal, 'xs == []' (arrays compare). When the side that needs the type
        // is the left one, the right side goes first and lends its type.
        if (b.Operator is BinaryOp.Eq or BinaryOp.Ne && TakesTheOtherSidesType(b.Left) && !TakesTheOtherSidesType(b.Right))
        {
            var rightFirst = CheckExpr(b.Right, scope);
            if (_marker is not null && !rightFirst.IsError) NoteMarkerPosition(b.Left, rightFirst);
            var leftAfter = CheckExpr(b.Left, scope, rightFirst.IsError ? null : rightFirst);
            if (leftAfter.IsError || rightFirst.IsError) return LyrType.Error;
            return CheckBinaryTyped(b, leftAfter, rightFirst, scope);
        }

        var l = CheckExpr(b.Left, scope);

        // Short circuit: the right side runs only when the left is true, and for '||' only when it is
        // false. So while checking the right side, what the left proved holds: 'x != null && x > 0'
        // is well formed, because x is no longer a '?int' in the second part.
        LyrType r;
        if (b.Operator is BinaryOp.LogicalAnd or BinaryOp.LogicalOr)
        {
            var (thenFacts, elseFacts) = NarrowingFacts(b.Left);
            var snapshot = new Dictionary<Symbol, LyrType>(_narrowed, ReferenceEqualityComparer.Instance);
            Apply(b.Operator == BinaryOp.LogicalAnd ? thenFacts : elseFacts);
            r = CheckExpr(b.Right, scope);
            EndScope(snapshot);
        }
        else
        {
            r = CheckExpr(b.Right, scope, b.Operator is BinaryOp.Eq or BinaryOp.Ne && TakesTheOtherSidesType(b.Right) && !l.IsError ? l : null);
            if (_marker is not null && b.Operator is BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge or BinaryOp.Eq or BinaryOp.Ne)
            {
                // a comparison wants the other side's type on a name that is being typed
                if (!l.IsError) NoteMarkerPosition(b.Right, l);
                if (!r.IsError) NoteMarkerPosition(b.Left, r);
            }
        }

        if (l.IsError || r.IsError) return LyrType.Error;
        // An operand that gives no value fits every type: it takes the other one's, so
        // 'ok || fail("…")' is a 'bool' and '1 + unreachable()' an 'int'. '??' has its own rule for
        // a right side that gives none.
        if (b.Operator is not BinaryOp.Coalesce)
        {
            if (l is NeverType && r is NeverType) return LyrType.Never;
            if (l is NeverType) l = r;
            else if (r is NeverType) r = l;
        }
        return CheckBinaryTyped(b, l, r, scope);
    }

    /// <summary>
    /// <c>a &lt;&lt; n</c> and <c>a &gt;&gt; n</c> on two integers (03 §1.6 rule 2,
    /// as in Rust and Go): the count is an integer of ANY type, and the result has
    /// the left operand's. The two sides are not unified as an operator's are. So the left is
    /// what it would be without the shift: a literal is an <c>int</c> here — unified,
    /// <c>1 &lt;&lt; n</c> took the COUNT's type, a <c>uint8</c> that panics at eight — and the
    /// shift adapts as the literal would, wherever a literal adapts
    /// (<see cref="LiteralAdaptsTo"/>). A literal count takes the left's type where it fits it
    /// (nothing can tell, and the instruction has one type then); one that does not fit stays an
    /// <c>int</c> and panics where it runs, as every count outside the width does.
    /// </summary>
    private LyrType ShiftOf(BinaryExpr b, LyrType l, LyrType r)
    {
        if (!LyrType.Equal(l, r) && l is PrimitiveType left && LiteralAdaptsTo(b.Right, left))
            AdaptLiteralType(b.Right, left);
        return l;
    }

    private LyrType CheckBinaryTyped(BinaryExpr b, LyrType l, LyrType r, SymbolTable scope)
    {
        switch (b.Operator)
        {
            case BinaryOp.In or BinaryOp.NotIn: return CheckMembership(b, r, scope);
            case BinaryOp.Add: return CheckAdd(b, l, r, scope);
            case BinaryOp.Mul: return CheckMul(b, l, r, scope);
            case BinaryOp.Sub:
                return UnifyNumeric(b.Left, l, b.Right, r)
                       ?? DesugarArithmetic(b, l, r, scope, _sub, "sub", "-")
                       ?? BadBinary(b, l, r);
            case BinaryOp.Div:
                return UnifyNumeric(b.Left, l, b.Right, r)
                       ?? DesugarArithmetic(b, l, r, scope, _div, "div", "/")
                       ?? BadBinary(b, l, r);
            case BinaryOp.Rem:
                return UnifyNumeric(b.Left, l, b.Right, r)
                       ?? DesugarArithmetic(b, l, r, scope, _rem, "rem", "%")
                       ?? BadBinary(b, l, r);
            // The wrap operators are for integers only: a float knows no wrap (IEEE has
            // its infinities) and a 'char' is not a number.
            case BinaryOp.AddWrap or BinaryOp.SubWrap or BinaryOp.MulWrap:
                if (TypeFacts.IsInteger(l) && TypeFacts.IsInteger(r))
                    return UnifyNumeric(b.Left, l, b.Right, r) ?? BadBinary(b, l, r);
                return BadBinary(b, l, r);
            // The bit operators and the shifts: integers natively, a conforming type through its
            // interface — 'BitAnd<Rhs = Self>', 'Shl<Rhs = int>'.
            case BinaryOp.BitAnd or BinaryOp.BitXor or BinaryOp.BitOr or BinaryOp.Shl or BinaryOp.Shr:
            {
                if (TypeFacts.IsInteger(l) && TypeFacts.IsInteger(r))
                    return b.Operator is BinaryOp.Shl or BinaryOp.Shr
                        ? ShiftOf(b, l, r)
                        : UnifyNumeric(b.Left, l, b.Right, r) ?? BadBinary(b, l, r);
                var (bitIface, bitMethod, bitText) = b.Operator switch
                {
                    BinaryOp.BitAnd => (_bitAnd, "bitAnd", "&"),
                    BinaryOp.BitOr => (_bitOr, "bitOr", "|"),
                    BinaryOp.BitXor => (_bitXor, "bitXor", "^"),
                    BinaryOp.Shl => (_shl, "shl", "<<"),
                    _ => (_shr, "shr", ">>"),
                };
                return DesugarArithmetic(b, l, r, scope, bitIface, bitMethod, bitText) ?? BadBinary(b, l, r);
            }
            case BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge:
                // Numerics keep their opcodes. Two chars order by scalar value (Rust, Swift) —
                // that is not a comparison with a number, which T1e refuses. Everything else
                // orders through 'Ordered' — 'string < string' included, because the stdlib
                // conforms string to Ordered<string>.
                if (UnifyNumeric(b.Left, l, b.Right, r) is not null)
                    return LyrType.Bool;
                if (TypeFacts.IsChar(l) && TypeFacts.IsChar(r))
                    return LyrType.Bool;
                // A view and a string, or two views: their bytes, in order — std.core's
                // 'compareViews', a string giving a view of itself at the argument.
                if (ComparesAsViews(l, r))
                {
                    DesugarToFreeCall(b, "compareViews", scope, b.Left, b.Right);
                    return LyrType.Bool;
                }
                CheckOrdered(b, l, r, scope);
                return LyrType.Bool;
            case BinaryOp.Eq or BinaryOp.Ne:
                // A 'void' value is nothing (03 §9.1 rule 7): there is nothing to compare.
                if (TypeFacts.IsVoid(l) || TypeFacts.IsVoid(r))
                {
                    _de.Report("LYR-SEM0003", Severity.Error, b.Span,
                        $"operator '{(b.Operator is BinaryOp.Eq ? "==" : "!=")}' is not applicable to 'void' — a 'void' value holds nothing to compare");
                    return LyrType.Bool;
                }
                // '?T == ?T', and 'x == 5' with 'x: ?int' through the coercion.
                if (OptionalEquality(l, r) is { } inner)
                {
                    CheckOptionalEquality(b, inner, scope);
                    return LyrType.Bool;
                }
                // A view and a string, or two views: equal where they hold the same bytes.
                if (ComparesAsViews(l, r))
                {
                    DesugarToFreeCall(b, "equalViews", scope, b.Left, b.Right);
                    return LyrType.Bool;
                }
                if (!LyrType.Equal(l, r) && UnifyNumeric(b.Left, l, b.Right, r) is null
                    && l is not NullType && r is not NullType)
                    BadBinary(b, l, r);
                else CheckEquatable(b, l, r, scope);
                return LyrType.Bool;
            case BinaryOp.LogicalAnd or BinaryOp.LogicalOr:
                if (!TypeFacts.IsBool(l) || !TypeFacts.IsBool(r)) BadBinary(b, l, r);
                return LyrType.Bool;
            default: // Coalesce
                return CheckCoalesce(b, l, r);
        }
    }

    /// <summary>
    /// Membership (05 §12 rule 10): <c>x in xs</c> is <c>xs.contains(x)</c> through
    /// <c>Contains&lt;T&gt;</c> — a range, an array, a view, a list, a set, a map's keys — and on a
    /// text any <c>Pattern</c>, through the text's own <c>contains</c>; <c>!in</c> is the negation.
    /// The call is checked as written and recorded for the lowering, which evaluates <c>x</c> before
    /// the container: the operands go left to right, and the call's receiver is the right one.
    /// </summary>
    private LyrType CheckMembership(BinaryExpr b, LyrType r, SymbolTable scope)
    {
        var op = b.Operator is BinaryOp.In ? "in" : "!in";
        // 'x in []': the container gives the element its type, and an empty literal has none.
        if (b.Right is ArrayLitExpr { Elements.Length: 0 })
        {
            _de.Report("LYR-SEM0060", Severity.Error, b.Right.Span,
                $"'[]' fixes no type of its own, and '{op}' asks the container for one — write it: 'let none: int[] = [];'");
            return LyrType.Bool;
        }
        var text = r is StringViewType || TypeFacts.IsString(r);
        if (!text && (_coreContains is not { } contains || ContainsElement(r, contains) is null))
        {
            _de.Report("LYR-SEM0059", Severity.Error, b.Span,
                $"'{op}' is not defined for '{TypeFacts.Display(r)}' — membership comes from "
                + "'Contains<T>' ('fn contains(x: T): bool'): a range, an array, a view, a list, a set, "
                + "a map's keys and a text have it");
            return LyrType.Bool;
        }
        // MemberSpan stays invalid: the operator text carries no member name.
        var member = new MemberExpr(b.Right, "contains", IsOptional: false, b.Span) { MemberSpan = default };
        if (TakesTheOtherSidesType(b.Right)) _typedReceiver.Add(member);
        var call = new CallExpr(member, [b.Left], b.Span);
        if (!CheckExpr(call, scope).IsError) _result.DesugarOperator(b, call);
        return LyrType.Bool;
    }

    /// <summary>The element a container is a <c>Contains</c> of: an array's or a view's through
    /// std.core's blocks, a named type's through its conformance — its own list or a block.</summary>
    private LyrType? ContainsElement(LyrType container, TypeSymbol contains)
    {
        LyrType? element = container switch
        {
            ArrayOf a => a.Element,
            SliceOf s => s.Element,
            InlineArrayOf ia => ia.Element,
            _ => null,
        };
        if (element is not null)
            return Satisfies(container, contains, new GenericInstance(contains, [element])) ? element : null;
        if (TypeSymbolOf(container) is not { } ts) return null;
        var ofInstance = container is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        foreach (var (instance, _) in ConformancesTo(ts, contains, ofInstance))
            if (instance is GenericInstance { Arguments: [var x] }) return x;
        return null;
    }

    /// <summary>The element an array literal takes where <paramref name="target"/> is expected: the
    /// <c>T</c> of the <c>FromArrayLiteral&lt;T&gt;</c> it conforms to, or <c>null</c> where it
    /// conforms to none — a named type, its instance; an array, a view and an inline array take
    /// their literals themselves.</summary>
    private LyrType? LiteralElement(LyrType target, TypeSymbol fromLiteral)
    {
        if (target is not (NamedRef or GenericInstance) || TypeSymbolOf(target) is not { } ts) return null;
        var ofInstance = target is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        foreach (var (instance, _) in ConformancesTo(ts, fromLiteral, ofInstance))
            if (instance is GenericInstance { Arguments: [var x] }) return x;
        return null;
    }

    /// <summary>
    /// What <c>==</c> and <c>!=</c> may compare: scalars, <c>null</c>, and every type that conforms
    /// to <c>Equatable</c>.
    /// </summary>
    /// <remarks>
    /// <para>On a conforming type the operator IS the interface method. The checker builds the call
    /// <c>a.equals(b)</c> from synthetic nodes, checks it through the ordinary member path — which
    /// settles extensions, generic instances and constraint dispatch exactly as a written call
    /// would — and records it for the lowering. No second dispatch mechanism: written as an
    /// operator, resolved as the method.</para>
    ///
    /// <para>CONFORMANCE is required, not the method alone. A type with an <c>equals</c> nobody
    /// declared as <c>Equatable</c> stays rejected — otherwise any method of that name would
    /// silently become an operator, and the diagnostic could not name the contract.</para>
    ///
    /// <para>For everything else the rule lives here as well as in the IR verifier. Without it the
    /// sema lets <c>a == b</c> through and the verifier rejects it afterwards, as a compiler crash
    /// rather than a diagnostic.</para>
    /// </remarks>
    /// <summary>The instance a conformance question about <paramref name="self"/> asks for: the
    /// bare interface where <c>Self</c> names the conformer (<c>Equatable</c>), the
    /// instance at the type where the interface is generic.</summary>
    private static LyrType SelfInstance(TypeSymbol iface, LyrType self) =>
        iface.Generics.Length == 0 ? new NamedRef(iface) : new GenericInstance(iface, [self]);

    private void CheckEquatable(BinaryExpr b, LyrType l, LyrType r, SymbolTable scope)
    {
        if (l is NullType || r is NullType) { CheckNullTest(b, l, r); return; }

        // '[] == []': each side takes the other's type, and neither has one.
        if (b.Left is ArrayLitExpr { Elements.Length: 0 } && b.Right is ArrayLitExpr { Elements.Length: 0 })
        {
            _de.Report("LYR-SEM0060", Severity.Error, b.Span,
                "'[]' fixes no type of its own, and the other side gives it none — write one: 'let none: int[] = [];'");
            return;
        }
        if (l is PrimitiveType or ErrorType) return;

        var op = b.Operator is BinaryOp.Eq ? "==" : "!=";

        // NO unwrapping of '?T': comparing two optionals is not implemented in the backend, where
        // the verifier reports "equality comparison on type ?i64". The common case '?T == null' is
        // already handled above, and flow narrowing covers it too.
        if (l is Optional)
        {
            _de.Report("LYR-SEM0059", Severity.Error, b.Span,
                $"'{op}' is not defined for '{TypeFacts.Display(l)}' — an optional compares "
                + "against 'null'; narrow it first, then compare the value");
            return;
        }

        // A shape compares through the Equatable its block gives (05 §13 rule 6) — an array or a
        // view through std.core's, element by element; else it has no '=='.
        if ((IsShape(l) || l is CoroutineOf) && _equatable is { } shapeEquatable && Satisfies(l, shapeEquatable, SelfInstance(shapeEquatable, l)))
        {
            DesugarToMethodCall(b, "equals", scope);
            return;
        }

        if (CanConform(l))
        {
            if (_equatable is { } equatable && Satisfies(l, equatable, SelfInstance(equatable, l)))
            {
                // A failed check inside the call has reported already; no second message.
                DesugarToMethodCall(b, "equals", scope);
                return;
            }

            _de.Report("LYR-SEM0059", Severity.Error, b.Span,
                $"'{op}' is not defined for '{TypeFacts.Display(l)}' — equality comes from "
                + $"'Equatable': declare the type with ':: [Equatable]' "
                + $"and a 'fn equals(o: {TypeFacts.Display(l)}): bool'");
            return;
        }

        _de.Report("LYR-SEM0059", Severity.Error, b.Span,
            $"'{op}' is not defined for '{TypeFacts.Display(l)}'");
    }

    /// <summary>
    /// <c>x == null</c> where <c>x</c> can never be null (<c>LYR-SEM0059</c>, §6.2).
    ///
    /// <para>The lowering refused it as <c>LYR-ICE0002</c>, which says "this compiler version
    /// cannot lower it yet" about a program no version will ever run — §12.1 keeps that code for
    /// VALID Lyric. The pattern twin has been a sema error all along (<c>LYR-SEM0029</c>, a
    /// <c>null</c> pattern against a non-optional scrutinee); this is the expression side of the
    /// same sentence, and it now reaches <c>lyrc check</c> too.</para>
    ///
    /// <para>A BARE TYPE PARAMETER IS OPAQUE: no null operation on an
    /// expression of type <c>T</c> — not <c>== null</c>, not <c>??</c>, not <c>!</c>, not a
    /// <c>null</c> pattern — only on <c>?…</c>. A generic body is checked at its declaration, and
    /// there <c>T</c> is not an optional; that an instantiation may bind it to one changes
    /// nothing, because a generic <c>?T</c> at <c>T = ?int</c> is <c>??int</c>, and the body
    /// asks about ITS level. Lyric 4 exempted the type parameter here and in <c>??</c> while
    /// <c>!</c> and the pattern refused it — four ways of asking with two answers.</para>
    /// </summary>
    private void CheckNullTest(BinaryExpr b, LyrType l, LyrType r)
    {
        // Which side is the value: 'null == x' is the same test written round the other way.
        var value = l is NullType ? r : l;

        if (value is NullType or ErrorType or Optional) return;

        var op = b.Operator is BinaryOp.Eq ? "==" : "!=";
        if (value is TypeParamType parameter)
        {
            _de.Report("LYR-SEM0059", Severity.Error, b.Span,
                $"'{op} null' on '{parameter.Param.Name}' — a bare type parameter is opaque: whether it is "
                + $"absent is asked of a '?{parameter.Param.Name}'",
                DiagnosticNote.Help($"declare the value '?{parameter.Param.Name}' if it may be absent"));
            return;
        }
        _de.Report("LYR-SEM0059", Severity.Error, b.Span,
            $"'{op} null' on '{TypeFacts.Display(value)}' — a value of this type is never null",
            DiagnosticNote.Help($"declare it '?{TypeFacts.Display(value)}' if it may be absent"));
    }

    /// <summary>Can this type conform to an interface at all? Only what can carry a conformance
    /// list — directly or through an <c>extend</c> block.</summary>
    private static bool CanConform(LyrType t) => t switch
    {
        NamedRef { Symbol.Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum }
            => true,
        GenericInstance { Definition.Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum }
            => true,
        TypeParamType => true,
        StringViewType => true,
        _ => false,
    };

    /// <summary>
    /// Builds <c>left.method(right)</c>, checks it, and records it as what the operator means.
    ///
    /// <para>The synthetic nodes carry the operator expression's span, so anything reported or
    /// mapped from them lands on what the user wrote. They reuse the REAL operand nodes, which is
    /// what makes the lowering evaluate each operand exactly once. The operands were clean — poison
    /// returned before the operator was examined — so their second pass through the checker
    /// reproduces the same table entries.</para>
    /// </summary>
    private LyrType DesugarToMethodCall(BinaryExpr b, string method, SymbolTable scope,
        (LyrType Type, Symbol Symbol)? target = null)
    {
        // MemberSpan stays invalid: this node is synthesized, the operator text carries no member
        // name an editor could point at or edit.
        var member = new MemberExpr(b.Left, method, IsOptional: false, b.Span)
            { MemberSpan = default };
        var call = new CallExpr(member, [b.Right], b.Span);
        if (target is { } t) _operatorTarget[member] = t;
        if (TakesTheOtherSidesType(b.Left)) _typedReceiver.Add(member);

        var type = CheckExpr(call, scope);
        if (type.IsError) return LyrType.Error;

        _result.DesugarOperator(b, call);
        return type;
    }

    /// <summary>
    /// An operator that IS a call of a <c>std.core</c> function: <c>equalOptionals(a, b)</c> for
    /// <c>?T == ?T</c>, <c>repeatArray(xs, n)</c> for <c>[x] * n</c> over objects. The name
    /// resolves as any callee does — the scope first, <c>std.core</c> unasked — and the call is
    /// checked like one written, so inference binds the function's <c>T</c> from the operands.
    /// </summary>
    private LyrType DesugarToFreeCall(Expr b, string function, SymbolTable scope, params Expr[] args)
    {
        var helper = new IdentifierExpr(function, b.Span);
        _compilerWritten.Add(helper); // std.core's helper, not a name of the program's that happens to match
        var call = new CallExpr(helper, args, b.Span);
        var type = CheckExpr(call, scope);
        if (type.IsError) return LyrType.Error;
        _result.DesugarOperator(b, call);
        return type;
    }

    /// <summary>Whether <c>==</c> or an ordering compares the two as views of bytes: a
    /// view on one side, a view or a string on the other — two strings keep their own.</summary>
    private static bool ComparesAsViews(LyrType l, LyrType r) =>
        (l is StringViewType || r is StringViewType)
        && l is StringViewType or PrimitiveType { Kind: PrimitiveKind.String }
        && r is StringViewType or PrimitiveType { Kind: PrimitiveKind.String };

    /// <summary>The value type of an equality between optionals: two
    /// optionals of one type, or an optional and a value of its type, which coerces up at the
    /// argument. <c>null</c> where this is no such equality.</summary>
    private static LyrType? OptionalEquality(LyrType l, LyrType r) =>
        l is Optional lo && (LyrType.Equal(l, r) || LyrType.Equal(lo.Inner, r)) ? lo.Inner
        : r is Optional ro && LyrType.Equal(ro.Inner, l) ? ro.Inner
        : null;

    /// <summary>
    /// <c>?T == ?T</c>: both absent, or both present and equal through the value's own equality
    /// — <c>std.core</c>'s <c>equalOptionals</c> under <c>T :: [Equatable]</c>, which the
    /// scalars satisfy through their conformances in <c>std.core</c>. No ordering on an optional.
    /// </summary>
    private void CheckOptionalEquality(BinaryExpr b, LyrType inner, SymbolTable scope)
    {
        if (inner is ErrorType) return;
        var equatable = inner is PrimitiveType
            || (CanConform(inner) && _equatable is { } eq && Satisfies(inner, eq, SelfInstance(eq, inner)));
        if (!equatable)
        {
            _de.Report("LYR-SEM0059", Severity.Error, b.Span,
                $"'{(b.Operator is BinaryOp.Eq ? "==" : "!=")}' is not defined for '?{TypeFacts.Display(inner)}' — two optionals "
                + $"compare through their values, and '{TypeFacts.Display(inner)}' carries no 'Equatable'");
            return;
        }
        DesugarToFreeCall(b, "equalOptionals", scope, b.Left, b.Right);
    }

    /// <summary>Does a value of this type hold an object — a class, an array, a view, a closure,
    /// an interface value — directly or inside a struct, an enum payload, a tuple, an optional
    /// or an inline array? A string does not count: shared, nobody can tell. What <c>[x] * n</c>
    /// asks before it clones. A type parameter and an associated type count (03 §5.1): an
    /// instance may make them an object, and a generic body is checked once — counted as none, the
    /// instance over an object would be refused as a compiler bug.</summary>
    private bool HoldsReference(LyrType type) => type switch
    {
        ArrayOf or SliceOf or FnType or CoroutineOf => true,
        TypeParamType or AssocOf => true,
        Optional o => HoldsReference(o.Inner),
        InlineArrayOf ia => HoldsReference(ia.Element),
        TupleOf t => t.Elements.Any(HoldsReference),
        _ when TypeFacts.Is(type, TypeSymbolKind.Class) || TypeFacts.Is(type, TypeSymbolKind.Interface) => true,
        _ when TypeFacts.SymbolOf(type) is { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Enum } ts =>
            PayloadTypes(ts, type).Any(HoldsReference),
        _ => false,
    };

    /// <summary>The field types of a struct, or every payload type of an enum, in the instance's
    /// terms.</summary>
    private IEnumerable<LyrType> PayloadTypes(TypeSymbol ts, LyrType instance)
    {
        var subst = instance is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        LyrType Of(LyrType t) => instance is GenericInstance ? Substitute(t, subst) : t;
        switch (ts.Declaration)
        {
            case StructDecl or ClassDecl:
                foreach (var fs in ts.Members.Symbols.OfType<FieldSymbol>()) yield return Of(FieldType(fs));
                break;
            case EnumDecl e:
                foreach (var v in e.Variants)
                {
                    foreach (var t in v.TupleFields ?? []) yield return Of(ResolveType(t, ts.Members));
                    foreach (var f in v.StructFields ?? []) yield return Of(ResolveType(f.Type, ts.Members));
                }
                break;
        }
    }

    /// <summary>
    /// What <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c> and <c>&gt;=</c> may compare beyond numerics:
    /// every type that conforms to <c>Ordered</c>.
    /// </summary>
    /// <remarks>
    /// <para>The desugar is <c>a.compare(b)</c>; which of the four operators stood there decides
    /// how the lowering reads the sign of the answer. One method, four operators — the reason
    /// <c>Ordered</c> has a single <c>compare</c> rather than four members.</para>
    ///
    /// <para><c>string</c> arrives here as a primitive and conforms through the stdlib's own
    /// <c>extend string :: [Ordered&lt;string&gt;]</c> — the same route any type takes, which is
    /// what finally admits <c>string &lt; string</c> without a rule of its own.</para>
    /// </remarks>
    private void CheckOrdered(BinaryExpr b, LyrType l, LyrType r, SymbolTable scope)
    {
        if (!LyrType.Equal(l, r))
        {
            BadBinary(b, l, r);
            return;
        }

        if ((CanConform(l) || l is PrimitiveType)
            && _ordered is { } ordered
            && Satisfies(l, ordered, SelfInstance(ordered, l)))
        {
            DesugarToMethodCall(b, "compare", scope);
            return;
        }

        if (CanConform(l))
        {
            var op = b.Operator switch
            {
                BinaryOp.Lt => "<",
                BinaryOp.Le => "<=",
                BinaryOp.Gt => ">",
                _ => ">=",
            };
            _de.Report("LYR-SEM0003", Severity.Error, b.Span,
                $"'{op}' is not defined for '{TypeFacts.Display(l)}' — ordering comes from "
                + $"'Ordered': declare the type with ':: [Ordered]' and a "
                + $"'fn compare(o: {TypeFacts.Display(l)}): ?Ordering'");
            return;
        }

        BadBinary(b, l, r);
    }

    private LyrType CheckAdd(BinaryExpr b, LyrType l, LyrType r, SymbolTable scope)
    {
        if (UnifyNumeric(b.Left, l, b.Right, r) is { } n) return n;
        if (TypeFacts.IsString(l) && TypeFacts.IsString(r)) return LyrType.String;      // "a" + "b"
        if (l is ArrayOf la && r is ArrayOf ra && LyrType.Equal(la.Element, ra.Element)) // [..] + [..]
            return new ArrayOf(la.Element);
        // A view and a view: a new array, through the block std.core gives
        // 'Slice<T>' — a shape's operator, as its '==' is (05 §13 rule 6).
        if (l is SliceOf ls && r is SliceOf rs && LyrType.Equal(ls.Element, rs.Element)
            && _add is { } add && Satisfies(l, add, new GenericInstance(add, [l])))
            return DesugarToMethodCall(b, "add", scope);
        return DesugarArithmetic(b, l, r, scope, _add, "add", "+") ?? BadBinary(b, l, r);
    }

    private LyrType CheckMul(BinaryExpr b, LyrType l, LyrType r, SymbolTable scope)
    {
        if (UnifyNumeric(b.Left, l, b.Right, r) is { } n) return n;
        // "x" * 3 is std.core's repetition of a text, in the one order: '3 * "x"' is refused,
        // as 'n * [x]' is.
        if (TypeFacts.IsString(l) && TypeFacts.IsInteger(r))
            return DesugarToFreeCall(b, "repeatText", scope, b.Left, b.Right);
        // '[x] * n' repeats; 'n * [x]' does not — one order, as for a string.
        if (l is ArrayOf la && TypeFacts.IsInteger(r))
        {
            // An element that is or holds an object is CLONED into every slot (03 §5.1), never
            // shared: the array is built by std.core's 'repeatArray' under 'T :: [Clone]'. A
            // value element copies natively.
            if (!HoldsReference(la.Element)) return new ArrayOf(la.Element); // [0] * 5
            // A shape — 'int[]', '?C', a tuple — conforms through its block (05 §13.6): 'int[]' is
            // Clone since N2a, so '[[1, 2]] * 3' clones each row. A function value conforms to nothing.
            var cloneable = (la.Element is NamedRef or GenericInstance or TypeParamType || IsShape(la.Element) && la.Element is not FnType)
                && _clone is not null && Satisfies(la.Element, _clone, SelfInstance(_clone, la.Element));
            if (!cloneable)
                return Report(b.Span, "LYR-SEM0136",
                    $"'[x] * n' with an element of type '{TypeFacts.Display(la.Element)}', which "
                    + (MentionsTypeParam(la.Element) ? "an instance may make an object" : "is or holds an object")
                    + ", clones every slot — declare the element type with ':: [Clone]', or build "
                    + "the array with 'arrayOf(n, (i) => …)'");
            return DesugarToFreeCall(b, "repeatArray", scope, b.Left, b.Right);
        }
        return DesugarArithmetic(b, l, r, scope, _mul, "mul", "*") ?? BadBinary(b, l, r);
    }

    /// <summary>
    /// Arithmetic on a conforming type: <c>a + b</c> IS <c>a.add(b)</c>, under the rules of
    /// equality and ordering — conformance required, homogeneous operands, the call checked through
    /// the ordinary member path.
    /// </summary>
    /// <returns><c>null</c> when this is not a case for an interface at all, so the caller falls to
    /// its own rejection; a reported <see cref="ErrorType"/> when it is one and the conformance is
    /// missing.</returns>
    private LyrType? DesugarArithmetic(BinaryExpr b, LyrType l, LyrType r, SymbolTable scope,
        TypeSymbol? iface, string method, string opText)
    {
        if (!CanConform(l) || iface is null) return null;

        // The conformance is picked by the RIGHT operand: 'Mul<float, Vec2>' is what 'v * 2.0'
        // asks for, and its SECOND argument is the result type. Homogeneous arithmetic is the
        // case where both arguments are the receiver's own type, and takes no separate rule.
        if (ArithmeticConformance(b, l, iface, r, method) is { } chosen)
            return DesugarToMethodCall(b, method, scope, chosen);

        var lt = TypeFacts.Display(l);
        var rt = TypeFacts.Display(r);
        var conformance = LyrType.Equal(l, r) ? iface.Name : $"{iface.Name}<{rt}>";
        _de.Report("LYR-SEM0003", Severity.Error, b.Span,
            $"'{opText}' is not defined for '{lt}' and '{rt}' — it comes from '{iface.Name}': "
            + $"declare the type with ':: [{conformance}]' and a "
            + $"'fn {method}(rhs: {rt}): {lt}'"
            + (LyrType.Equal(l, r) ? "" : $", or write the operand as a '{lt}'"));
        return LyrType.Error;
    }

    /// <summary>
    /// The implementation behind <c>a op b</c>: the conformance of <c>a</c>'s type to
    /// <paramref name="iface"/> whose first argument is <c>b</c>'s type, and the method the site
    /// that declared it provides.
    ///
    /// <para>Resolved HERE rather than by the member lookup because the name does not decide: two
    /// conformances contribute two <c>mul</c>, and only the operand type tells them apart. What
    /// comes back is bound to the synthetic member node, so the call — and the lowering after it
    /// — sees one target and no ambiguity.</para>
    /// </summary>
    /// <returns><c>null</c> when no conformance matches; the caller reports.</returns>
    private (LyrType Type, Symbol Symbol)? ArithmeticConformance(
        BinaryExpr b, LyrType receiver, TypeSymbol iface, LyrType argument, string method)
    {
        var candidates = ArithmeticCandidates(receiver, iface, method).ToList();

        // The written type first, an ADAPTED literal second. Two passes rather than one rule,
        // because an exact conformance has to win: a type carrying both 'Mul<int, T>' and
        // 'Mul<float, T>' multiplies by '2' through the int one, and the float one would be just
        // as reachable if a single pass took whatever matched first.
        if (Pick(candidates.Where(c => LyrType.Equal(c.Operand, argument))) is { } exact)
            return exact;

        var adapting = candidates
            .Where(c => c.Operand is PrimitiveType prim && LiteralAdaptsTo(b.Right, prim))
            .ToList();
        if (Pick(adapting) is not { } fitted) return null;

        AdaptLiteralType(b.Right, (PrimitiveType)adapting[0].Operand);
        return fitted;

        (LyrType Type, Symbol Symbol)? Pick(IEnumerable<ArithmeticCandidate> matching)
        {
            (LyrType Type, Symbol Symbol)? found = null;
            var ambiguous = false;
            foreach (var c in matching)
            {
                if (found is null) found = (c.Type, c.Implementation);
                else if (!ReferenceEquals(found.Value.Symbol, c.Implementation)) ambiguous = true;
            }

            // Two conformances agreeing on the operand and differing in what they call: '*' would
            // have two meanings on one pair of types, and nothing in the expression says which.
            // Refused rather than resolved by declaration order, which is not a rule anybody
            // could rely on.
            if (ambiguous)
                _de.Report("LYR-SEM0083", Severity.Error, b.Span,
                    $"'{TypeFacts.Display(receiver)}' conforms to '{iface.Name}' with "
                    + $"'{TypeFacts.Display(argument)}' more than once, and the two do not agree "
                    + "on what to call — one of them has to go");
            return found;
        }
    }

    /// <summary>One way to satisfy <c>a op b</c>: what the conformance takes on the right, and the
    /// function that serves it with its type in the receiver's terms.</summary>
    private readonly record struct ArithmeticCandidate(
        LyrType Operand, LyrType Type, FunctionSymbol Implementation);

    /// <summary>Everything the receiver's type could multiply (add, …) with, one entry per
    /// conformance to <paramref name="iface"/>.</summary>
    private IEnumerable<ArithmeticCandidate> ArithmeticCandidates(
        LyrType receiver, TypeSymbol iface, string method)
    {
        // A TYPE PARAMETER carries its conformance in a constraint, and there is no implementation
        // to point at: the call goes to the interface member and monomorphization fills it in per
        // instantiation. Which constraint, though, is the same question — 'T :: [Mul<float, T>]'
        // and 'T :: [Mul<T, T>]' both provide 'mul', and the operand tells them apart.
        if (receiver is TypeParamType tp)
        {
            foreach (var constraint in tp.Param.Constraints)
            {
                if (constraint is not NamedType nt) continue;
                foreach (var (it, subst) in ClosureOfNode(nt))
                {
                    if (!ReferenceEquals(it, iface) || it.Generics.Length is not (1 or 2)) continue;
                    if (!subst.TryGetValue(it.Generics[0], out var operand)) continue;
                    if (it.Members.LookupLocal(method) is not FunctionSymbol member) continue;
                    // 'Self' in the constraint is the parameter; the 5 shape's 'Out'
                    // stays 'T.Out' until the constraint fixes it ('Add<Out = T>').
                    var withSelf = WithSelf(subst, it, receiver);
                    var signature = Substitute(FnTypeOf(member), withSelf);
                    if (FixationsOf(nt, tp.Param) is { Length: > 0 } fixations)
                        signature = ApplyFixations(signature, tp.Param, fixations);
                    yield return new ArithmeticCandidate(Substitute(operand, withSelf), signature, member);
                }
            }
            yield break;
        }

        if (TypeSymbolOf(receiver) is not { } ts) yield break;
        var ofInstance = receiver is GenericInstance gi ? SubstMap(gi) : EmptySubst;

        foreach (var (instance, site) in ConformancesTo(ts, iface, ofInstance))
        {
            // 'Add<Rhs = Self>' with its 'Out' answer: the one argument is the operand. Another
            // shape is a stdlib mismatch, not a program error; it matches nothing.
            if (instance is not GenericInstance { Arguments.Length: 1 } inst) continue;
            var operandType = Substitute(inst.Arguments[0], SelfMap(iface, receiver));
            if (ImplementationOf(ts, site, method, operandType, ofInstance) is not { } impl)
                continue;

            yield return new ArithmeticCandidate(
                operandType, Substitute(FnTypeOf(impl), ofInstance), impl);
        }
    }

    /// <summary>Every conformance of a type to ONE interface, with the site that declared it:
    /// <c>null</c> for the type's own <c>::</c> list, otherwise the <c>extend</c> block.
    ///
    /// <para>Unlike <see cref="InterfacesOf"/> this does NOT deduplicate by instance — the whole
    /// point is that a type may name the same interface twice with different arguments.</para>
    /// </summary>
    private IEnumerable<(LyrType Instance, ExtensionBlock? Site)> ConformancesTo(
        TypeSymbol ts, TypeSymbol iface, Dictionary<GenericParamSymbol, LyrType> ofInstance)
    {
        foreach (var node in DeclaredInterfaceNodes(ts))
            foreach (var instance in InstancesOfNode(node, ts, iface, ofInstance))
                yield return (instance, null);

        foreach (var block in _comp.Extensions.Blocks)
        {
            if (!ReferenceEquals(block.Target, ts)) continue;
            if (!Reaches(block)) continue;
            var map = ofInstance;
            if (block.Generics.Length > 0)
            {
                if (BlockSubstitution(block, Substitute(SelfType(ts), ofInstance)) is not { } blockMap) continue;
                map = Merge(ofInstance, blockMap);
            }
            foreach (var node in block.Decl.Interfaces)
                foreach (var instance in InstancesOfNode(node, ts, iface, map))
                    yield return (instance, block);
        }
    }

    // What one conformance node contributes for 'iface' — itself when it names it, and every
    // parent that reaches it — in the conforming type's terms.
    private IEnumerable<LyrType> InstancesOfNode(TypeNode node, TypeSymbol ts, TypeSymbol iface,
        Dictionary<GenericParamSymbol, LyrType> ofInstance)
    {
        if (Conformance.InterfaceOf(node, _binding) is not { } direct) yield break;
        foreach (var (p, instance) in InterfaceClosure(direct, ResolveType(node, DeclarationScope(ts))))
            if (ReferenceEquals(p, iface))
                yield return Substitute(instance, ofInstance);
    }

    /// <summary>The method one conformance site provides: the block's own, or — for a conformance
    /// in the type's own list — its member, else a visible extension method that fits the
    /// operand.</summary>
    private FunctionSymbol? ImplementationOf(TypeSymbol ts, ExtensionBlock? site, string method,
        LyrType parameter, Dictionary<GenericParamSymbol, LyrType> ofInstance)
    {
        if (site is not null) return site.MethodScope.LookupLocal(method) as FunctionSymbol;
        if (ts.Members.LookupLocal(method) is FunctionSymbol own) return own;

        // The conformance stands on the type, the implementation in an extension — allowed since
        // extensions exist. With several of them the parameter type decides, which is the same
        // question the conformance check answers with SEM0042.
        foreach (var ext in _comp.Extensions.MethodsFor(ts))
        {
            if (ext.Symbol.Name != method) continue;
            if (!Reaches(ext)) continue;
            if (Substitute(FnTypeOf(ext.Symbol), ofInstance) is FnType { Parameters.Length: 1 } fn
                && LyrType.Equal(fn.Parameters[0], parameter))
                return ext.Symbol;
        }
        return null;
    }

    /// <summary>The declaring symbol behind a conforming type, for the two forms that carry a
    /// conformance list of their own.</summary>
    private static TypeSymbol? TypeSymbolOf(LyrType t) => t switch
    {
        NamedRef nr => nr.Symbol,
        GenericInstance gi => gi.Definition,
        _ => null,
    };

    /// <summary>
    /// Gives an EMPTY array literal its element type from the context.
    /// </summary>
    /// <remarks>
    /// <para><c>[]</c> has no element type of its own; it comes from outside. Where the expected type
    /// is already at hand while checking (<c>let xs: int[] = []</c>), the ordinary context passing
    /// does it; where it is not, it has to be supplied afterwards.</para>
    /// <para>There are two such places: arguments, where the two-phase inference types non-lambda
    /// arguments without context, and <c>??</c>, where only <see cref="IsAssignable"/> is asked
    /// rather than <see cref="CheckAssignable"/>.</para>
    /// <para>The call has to come BEFORE any poison check: the type of the empty literal contains an
    /// <c>ErrorType</c>, but it is not a reported error — it is an open slot the context is about to
    /// close.</para>
    /// </remarks>
    private bool AdaptEmptyArray(Expr expr, LyrType to)
    {
        while (to is Optional optional) to = optional.Inner;

        if (expr is not ArrayLitExpr { Elements.Length: 0 }) return false;
        // A view takes the array of its element type, which stands as a view of itself (03 §5.2
        // rule 4): 'take([])' with 'take(s: Slice<uint8>)'.
        LyrType? array = to switch { ArrayOf => to, SliceOf view => new ArrayOf(view.Element), _ => null };
        if (array is null) return false;

        _result.SetType(expr, array);
        return true;
    }

    private LyrType CheckCoalesce(BinaryExpr b, LyrType l, LyrType r)
    {
        if (l is Optional o)
        {
            // Adapt first, then ask: 'source() ?? []' would otherwise fail on an '<error>[]' on the
            // right, although the target type stands next to it.
            if (AdaptEmptyArray(b.Right, o.Inner)) return o.Inner;

            // ?T ?? T yields T; a literal on the right is a T (03 §1.3), and noted as one — or
            // the lowering stores an 'int' constant where the 'uint8' goes.
            if (IsAssignable(b.Right, r, o.Inner))
            {
                AdaptLiteralType(b.Right, o.Inner);
                return o.Inner;
            }
            if (IsAssignable(b.Right, r, l)) return l;              // ?T ?? ?T yields ?T
            BadBinary(b, l, r);
            return o.Inner;
        }
        if (l is NullType) return r; // null ?? b yields the type of b

        // AN OPTIONAL-ONLY OPERATOR ON SOMETHING THAT IS NEVER NULL. This used to read "no effect,
        // but no type error" and leave the refusal to the lowering, as LYR-ICE0002 — a code §12.1
        // keeps for VALID Lyric, carrying the note "this compiler version cannot lower it yet"
        // about a program no version will ever run. The force-unwrap beside it has been
        // LYR-SEM0005 all along; this is the same rule and now the same code, in the phase that
        // knows the types. 'lyrc check' sees it too, which it did not before.
        //
        // A bare type parameter is opaque, as CheckNullTest says: '??' is asked of a
        // '?T', never of a 'T' that an instantiation might happen to make optional.
        if (l is not ErrorType)
            _de.Report("LYR-SEM0005", Severity.Error, b.Span,
                l is TypeParamType
                    ? $"'??' on '{TypeFacts.Display(l)}' — a bare type parameter is opaque; '??' is asked of a '?{TypeFacts.Display(l)}'"
                    : $"'??' on '{TypeFacts.Display(l)}' — a value of this type is never null, so the "
                      + "right side can never be reached");

        return l;
    }

    private LyrType CheckAssign(AssignExpr a, SymbolTable scope)
    {
        CheckExpr(a.Target, scope); // binds RefOf
        // A string's characters are read and not written: the string is immutable, and a
        // view of it reads.
        if (a.Target is IndexExpr { Index: not SliceRangeExpr } ofText
            && _result.TypeOf(ofText.Target) is StringViewType or PrimitiveType { Kind: PrimitiveKind.String })
            return Report(a.Span, "LYR-SEM0019",
                $"'{TypeFacts.Display(_result.TypeOf(ofText.Target)!)}' is read by index and not written — "
                + "a string is immutable, and a view of it reads");
        // 'x[k] = v' on a type's own index writes 'x.setIndex(k, v)', and a compound
        // 'x[k] op= v' reads and writes it with 'x' and 'k' evaluated ONCE, as on an array's element: the lowering holds the two, and what is
        // stored here is the write — its value argument the operation, a node of its own.
        if (a.Target is IndexExpr { Index: not SliceRangeExpr } written && _coreIndex is { } readIndex
            && _result.TypeOf(written.Target) is var holder && IndexesThrough(holder, readIndex))
        {
            if (NotWrittenByIndex(holder) is { } readOnly) return Report(a.Span, "LYR-SEM0019", readOnly);
            var element = _result.TypeOf(written) ?? LyrType.Error;
            if (element.IsError) return LyrType.Error;

            if (a.Operator is { } compound
                and not (BinaryOp.LogicalAnd or BinaryOp.LogicalOr or BinaryOp.Coalesce))
            {
                // What 'x[k] op v' says, 'x[k] op= v' says: the operation is checked as the one
                // written, its left side the target — typed where it stands, and not again.
                var operation = new BinaryExpr(written, compound, a.Value, a.Span);
                var outer = _typedTarget;
                LyrType computed;
                _typedTarget = written;
                try { computed = CheckExpr(operation, scope); }
                finally { _typedTarget = outer; }
                if (computed.IsError) return LyrType.Error;

                // Through an OPERATOR INTERFACE the rule of a field and of an array's element
                // holds, a simple variable target (below): one question for the three targets,
                // and not this one's to answer alone.
                if (_result.OperatorCallOf(operation) is not null)
                    return Report(a.Span, "LYR-SEM0003",
                        "compound assignment through an operator interface needs a simple "
                        + $"variable target — write it out: 'a = a {OperatorText(compound)} b'");
                if (!IsAssignable(a.Value, computed, element))
                {
                    CheckAssignable(a.Value, computed, element, a.Span);
                    return LyrType.Error;
                }

                _typedTarget = operation;
                try { DesugarIndex(written, a, "setIndex", [KeyOf(written), operation], scope); }
                finally { _typedTarget = outer; }
                return element;
            }

            // '??=' carries the rule of '??', as on a variable (below).
            if (a.Operator is BinaryOp.Coalesce && element is not (Optional or NullType))
                return Report(a.Span, "LYR-SEM0005",
                    $"'??=' on '{TypeFacts.Display(element)}' — a value of this type is never null, so the "
                    + "assignment can never happen");
            DesugarIndex(written, a, "setIndex", [KeyOf(written), a.Value], scope);
            return element;
        }
        var targetSym = a.Target switch
        {
            IdentifierExpr => _result.RefOf(a.Target),
            MemberExpr m => ModuleGlobalOf(m),
            _ => null,
        };
        // The binding holds another iterator from here on: a loop that walked the old one says
        // nothing about the next (07 §2 rule 4).
        if (targetSym is not null)
            foreach (var frame in _walked) frame.Remove(targetSym);
        // For identifier targets take the DECLARED type rather than the narrowed one, or 'x = null' on
        // a narrowed ?T would wrongly be an error.
        var targetType = targetSym is not null ? DeclaredType(targetSym) ?? _result.TypeOf(a.Target) : _result.TypeOf(a.Target);

        // A compound assignment is the operator it carries: whatever 'a = a + b' says, 'a += b'
        // says too. Checked by synthesizing the binary and running it through CheckBinary — the
        // SAME rules as the written form, not a second copy of them.
        //
        // Until this check, the only rule on a compound was that the right operand be assignable to
        // the left, which holds for any value of the target's own type. 'p += p' on a struct passed
        // the checker and the lowering emitted an integer add over two references — the 's += "x"'
        // bug of v1.1.0, one type over, invisible in a release build where the verifier does not
        // run.
        //
        // The short-circuit and coalesce forms keep the old path: their meaning is not "apply the
        // operator to both sides" — '??=' assigns only when the target is null — and running the
        // left side through CheckBinary would apply narrowing rules meant for expressions.
        LyrType value;
        if (a.Operator is { } op
            and not (BinaryOp.LogicalAnd or BinaryOp.LogicalOr or BinaryOp.Coalesce))
        {
            var binary = new BinaryExpr(a.Target, op, a.Value, a.Span);
            var outerTarget = _typedTarget;
            _typedTarget = a.Target;
            try { value = CheckBinary(binary, scope); }
            finally { _typedTarget = outerTarget; }

            // The binary desugars through an operator interface: store the call ON THE ASSIGN,
            // where the lowering finds it and lowers it whole. For an identifier target that
            // evaluates the receiver exactly once — a local load has no side effects. A field or
            // element target would evaluate its object or index a second time through the call,
            // and whether that is allowed is a language question deliberately not answered by an
            // implementation detail — those stay written out.
            if (_result.OperatorCallOf(binary) is { } operatorCall)
            {
                if (a.Target is IdentifierExpr
                    || (a.Target is MemberExpr memTarget && ModuleGlobalOf(memTarget) is not null))
                    _result.DesugarOperator(a, operatorCall);
                else
                    _de.Report("LYR-SEM0003", Severity.Error, a.Span,
                        $"compound assignment through an operator interface needs a simple "
                        + $"variable target — write it out: 'a = a {OperatorText(op)} b'");
            }
        }
        else
        {
            value = CheckExpr(a.Value, scope, targetType);

            // '??=' carries the rule of the '??' it is named after: a target that can never be
            // null can never take the right side. Same code, same reason — see CheckCoalesce.
            if (a.Operator is BinaryOp.Coalesce
                && targetType is not (ErrorType or Optional or NullType))
                _de.Report("LYR-SEM0005", Severity.Error, a.Span,
                    targetType is TypeParamType
                        ? $"'??=' on '{TypeFacts.Display(targetType)}' — a bare type parameter is opaque; "
                          + $"'??=' is asked of a '?{TypeFacts.Display(targetType)}'"
                        : $"'??=' on '{TypeFacts.Display(targetType)}' — a value of this type is never "
                          + "null, so the assignment can never happen");
        }

        // The lvalue and mutability check happens in SemaRules; only type compatibility here.
        CheckAssignable(a.Value, value, targetType, a.Span);
        if (targetSym is not null) _narrowed.Remove(targetSym); // a reassignment drops the narrowing
        return targetType;
    }

    private GlobalSymbol? ModuleGlobalOf(MemberExpr m)
    {
        var holder = _result.RefOf(m.Target);
        if (holder is ImportBindingSymbol { Target: var imported }) holder = imported;
        if (holder is not ModuleSymbol) return null;
        var member = _result.RefOf(m);
        if (member is ImportBindingSymbol { Target: var importedMember }) member = importedMember;
        return member as GlobalSymbol;
    }

    private static string OperatorText(BinaryOp op) => op switch
    {
        BinaryOp.Add => "+",
        BinaryOp.Sub => "-",
        BinaryOp.Mul => "*",
        BinaryOp.Div => "/",
        BinaryOp.Rem => "%",
        BinaryOp.BitAnd => "&",
        BinaryOp.BitOr => "|",
        BinaryOp.BitXor => "^",
        BinaryOp.Shl => "<<",
        BinaryOp.Shr => ">>",
        BinaryOp.AddWrap => "+%",
        BinaryOp.SubWrap => "-%",
        BinaryOp.MulWrap => "*%",
        BinaryOp.Lt => "<",
        BinaryOp.Le => "<=",
        BinaryOp.Gt => ">",
        BinaryOp.Ge => ">=",
        BinaryOp.Eq => "==",
        BinaryOp.Ne => "!=",
        BinaryOp.In => "in",
        BinaryOp.NotIn => "!in",
        BinaryOp.LogicalAnd => "&&",
        BinaryOp.LogicalOr => "||",
        BinaryOp.Coalesce => "??",
        _ => op.ToString(),
    };

    private static LyrType? DeclaredType(Symbol s) => s switch
    {
        LocalSymbol l => l.Type,
        ParameterSymbol p => p.Type,
        _ => null
    };

    /// <summary>
    /// <c>a..b</c>, which is a loop head and not a value.
    ///
    /// <para>The grammar has no range expression — <c>RangePattern</c> in a <c>match</c> and the
    /// iterable of a <c>for-in</c> are the two places <c>..</c> occurs — and
    /// <see cref="RangeOf"/> says of itself that it is the internal type of <c>0..9</c> and not a
    /// spec type. Nothing lowers it, so a range that escapes into a value position reached the
    /// backend and crashed there: <c>let r = 1..5;</c> and <c>[1..3]</c> both did, because an
    /// INFERRED type is the one case nothing checks it against. Where a type is written down the
    /// assignment already refused it.</para>
    ///
    /// <para>Refused here rather than turned into a lowering limit, because it is a rule and not a
    /// gap: a range has no representation to give it, and giving it one would be a language
    /// decision.</para>
    /// </summary>
    private LyrType CheckRange(RangeExpr r, SymbolTable scope)
    {
        var lo = CheckExpr(r.Low, scope);
        var hi = CheckExpr(r.High, scope);
        // Two characters bound a range of characters: 'c in 'a'..='z'', and
        // walked it gives the scalar values between, the surrogates passed over (std.core).
        var chars = TypeFacts.IsChar(lo) && TypeFacts.IsChar(hi);
        var elem = chars ? lo : UnifyNumeric(r.Low, lo, r.High, hi);
        if (elem is null && !lo.IsError && !hi.IsError)
            _de.Report("LYR-SEM0003", Severity.Error, r.Span, $"range bounds must be matching numerics or two characters, got '{TypeFacts.Display(lo)}' and '{TypeFacts.Display(hi)}'");

        // In a 'for' head the range is the counted loop and no value; everywhere
        // else 'a..b' is a 'Range<T>' and 'a..=b' a 'RangeInclusive<T>' of std.core, holding its
        // bounds. Lyric 4 refused the value. A range of characters is the value in a head too: its
        // walk passes over the surrogates, which a counted loop would count.
        if (ReferenceEquals(r, _rangeInPosition) && !chars) return new RangeOf(elem ?? LyrType.Error);
        if (elem is null || elem.IsError) return LyrType.Error;
        var symbol = r.IsInclusive ? _rangeInclusive : _range;
        if (symbol is null)
            return Report(r.Span, "LYR-SEM0090", "a range value needs 'Range' of std.core, which is not loaded");
        return new GenericInstance(symbol, [elem]);
    }

    /// <summary>
    /// <c>x as T</c>: numeric to numeric through an opcode, everything else through <c>Into</c>.
    /// </summary>
    /// <remarks>
    /// <para>The numeric branch stands FIRST and is not overridable: <c>1 as float</c> never
    /// desugars, whatever conformances exist. Beyond it, the cast is a conversion the operand's type
    /// declared — <c>x as T</c> is <c>x.into()</c> where the type conforms to <c>Into&lt;T&gt;</c>,
    /// checked and stored exactly as the operators are.</para>
    ///
    /// <para>Explicit only, by decision: an implicit conversion is a second, invisible mechanism
    /// beside the visible one. And ONE target per type — <c>into</c> is a member name, and a type
    /// has one member of a name; the second conversion is an ordinary named method.</para>
    /// </remarks>
    /// <summary>The types a test resolved, for the narrowing: the test stands in a condition,
    /// and the facts are read off the condition without a scope.</summary>
    private readonly Dictionary<TypeTestExpr, LyrType> _typeTests = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// <c>x is T</c>: the operand is an interface value — on anything else the static
    /// type answers already (<c>LYR-SEM0131</c>) — and <c>T</c> a struct, class, enum, built-in
    /// type (Lyric 5) or an interface a value can have. A type parameter is no test: dynamic
    /// typing takes <c>Any</c>.
    /// </summary>
    private LyrType CheckTypeTest(TypeTestExpr t, SymbolTable scope)
    {
        // 'e is v': is 'e' the variant the round names? In the body checked once, nothing yet.
        if (t.Type is NamedType { Path: [var variantName], TypeArguments.Length: 0 } && scope.Lookup(variantName) is LocalSymbol roundVariable
            && (_result.KnownVariantOf(roundVariable) is not null || _metaPendingEver.Contains(roundVariable)))
        {
            var tested = CheckExpr(t.Operand, scope);
            if (_result.KnownVariantOf(roundVariable) is not { } variant) return LyrType.Bool;
            if (!tested.IsError && !LyrType.Equal(tested, _roundOwner[roundVariable]))
                return Report(t.Operand.Span, "LYR-SEM0185", $"'{variantName}' holds a variant of '{TypeFacts.Display(_roundOwner[roundVariable])}', and this is '{TypeFacts.Display(tested)}'");
            _result.SetVariantTest(t, variant);
            return LyrType.Bool;
        }
        var op = CheckExpr(t.Operand, scope);
        var target = ResolveType(t.Type, scope);
        if (op.IsError || target.IsError) return LyrType.Bool;
        if (TypeFacts.SymbolOf(op) is not { Kind: TypeSymbolKind.Interface })
        {
            _de.Report("LYR-SEM0131", Severity.Error, t.Span,
                $"'is' asks an interface value what it holds; a '{TypeFacts.Display(op)}' is known already"
                + (op is Optional ? " — test for null first, then the value" : ""));
            return LyrType.Bool;
        }
        if (CheckTestTarget(target, t.Type.Span)) _typeTests[t] = target;
        return LyrType.Bool;
    }

    /// <summary>The interfaces a type test or a type pattern asks about (05 §9 rules 2, 5).</summary>
    private readonly List<LyrType> _askedInterfaces = new();

    /// <summary>
    /// For each interface a type test asks about, the conformances a blanket's or a shape's block
    /// gives it, recorded for every type an expression of the program has (05 §9 rule 2): a value
    /// that reaches an interface value has such a type, and the lowering builds the rows the test
    /// reads. Asked here because nothing else asks — a test on an <c>Any</c> knows no type.
    /// </summary>
    private void RecordAskedConformances()
    {
        if (_askedInterfaces.Count == 0) return;
        var byName = new Dictionary<string, List<LyrType>>(StringComparer.Ordinal);
        var held = new List<LyrType>();
        foreach (var type in _result.ExpressionTypes)
        {
            if (!(TypeFacts.SymbolOf(type) is { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum }
                  || BoxesAsBuiltin(type))
                || MentionsTypeParam(type) || ContainsError(type)) continue;
            var shown = TypeFacts.Display(type);
            if (!byName.TryGetValue(shown, out var same)) byName[shown] = same = new List<LyrType>();
            if (same.Any(known => LyrType.Equal(known, type))) continue;
            same.Add(type);
            held.Add(type);
        }
        using (_de.Mute())
            foreach (var asked in _askedInterfaces)
                if (TypeFacts.SymbolOf(asked) is { } iface)
                    foreach (var type in held)
                        Satisfies(type, iface, asked);
    }

    /// <summary>What a value behind an interface can be: a struct, a class, an enum, a built-in
    /// type in Lyric 5, or an interface that is a value type itself.</summary>
    private bool CheckTestTarget(LyrType target, Span span)
    {
        // an interface asked about: the conformances blocks give it are recorded for every type a
        // value of the program has (RecordAskedConformances)
        if (TypeFacts.KindOf(target) == TypeSymbolKind.Interface
            && !_askedInterfaces.Any(known => LyrType.Equal(known, target)))
            _askedInterfaces.Add(target);
        switch (target)
        {
            case TypeParamType tp:
                _de.Report("LYR-SEM0131", Severity.Error, span,
                    $"no type test on the type parameter '{tp.Param.Name}': a value of 'Any' is what a dynamic test takes");
                return false;
            case NamedRef { Symbol.Kind: TypeSymbolKind.Interface } or GenericInstance { Definition.Kind: TypeSymbolKind.Interface }:
                if (!ValueUsable(TypeFacts.SymbolOf(target)!, out var reason, target))
                {
                    _de.Report("LYR-SEM0126", Severity.Error, span,
                        $"'{TypeFacts.Display(target)}' is a constraint, not a type for a value: {reason}");
                    return false;
                }
                return true;
            case NamedRef { Symbol.Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum }
                or GenericInstance { Definition.Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum }:
                return true;
            // A built-in's value lies behind an interface in a box of its own, whose
            // descriptor names the type: the test is exact — an 'int8' is no 'int', nothing widens
            // (05 §9 rule 3), and an alias is the type it names.
            case var builtin when BoxesAsBuiltin(builtin):
                return true;
            default:
                _de.Report("LYR-SEM0131", Severity.Error, span,
                    $"'{TypeFacts.Display(target)}' is never behind an interface value — only a struct, a class, an enum"
                    + ", a built-in type or an interface is");
                return false;
        }
    }

    private LyrType CheckCast(CastExpr c, SymbolTable scope)
    {
        var op = CheckExpr(c.Operand, scope);
        var target = ResolveType(c.Type, scope);
        if (op.IsError || target.IsError) return target;

        // 'as' between numbers always succeeds and is bit-near: a narrowing wraps, a
        // float to an integer saturates and NaN gives 0, an integer to a float rounds. A 'char'
        // meets only 'uint32' — outward freely, inward with a check of the scalar value at
        // runtime — and 'bool' meets no number at all: neither is a number, and a cast
        // that made one would be the arithmetic the type exists to refuse.
        if (TypeFacts.IsNumeric(op) && TypeFacts.IsNumeric(target)) return target;
        if (TypeFacts.IsChar(op) != TypeFacts.IsChar(target)
            && (op is PrimitiveType { Kind: PrimitiveKind.Uint32 } || target is PrimitiveType { Kind: PrimitiveKind.Uint32 }))
            return target;
        if (TypeFacts.IsChar(op) && TypeFacts.IsNumeric(target) || TypeFacts.IsNumeric(op) && TypeFacts.IsChar(target))
        {
            _de.Report("LYR-SEM0006", Severity.Error, c.Span,
                $"cannot cast '{TypeFacts.Display(op)}' to '{TypeFacts.Display(target)}' — a 'char' "
                + "converts to and from 'uint32' only, its scalar value; go through 'as uint32'");
            return target;
        }
        if (TypeFacts.IsBool(op) && (TypeFacts.IsNumeric(target) || TypeFacts.IsChar(target))
            || TypeFacts.IsBool(target) && (TypeFacts.IsNumeric(op) || TypeFacts.IsChar(op)))
        {
            _de.Report("LYR-SEM0006", Severity.Error, c.Span,
                $"cannot cast '{TypeFacts.Display(op)}' to '{TypeFacts.Display(target)}' — 'bool' is "
                + "not a number; write the test or the choice out ('x != 0', 'if (b) 1 else 0')");
            return target;
        }

        // 'as' converts numbers only (03 §1.4); a conversion is a method.
        return Report(c.Span, "LYR-SEM0006",
            $"cannot cast '{TypeFacts.Display(op)}' to '{TypeFacts.Display(target)}' — 'as' converts numbers only; "
            + $"a conversion is a method: '{TypeFacts.Display(target)}.from(v)' or 'v.into()', through a "
            + $"'From<{TypeFacts.Display(op)}>' of '{TypeFacts.Display(target)}'");
    }

    /// <summary>
    /// A hole whose value is not a scalar renders through <c>Display</c> (§6.6): <c>{p}</c> means
    /// <c>{p.show()}</c> when the type conforms, and the call is recorded as what the hole means —
    /// the same seam the operators and <c>as</c> use, so the lowering sees an ordinary method call.
    ///
    /// <para>A format specifier on such a hole is refused: <c>Display</c> has no spec language, and
    /// silently ignoring one would be the classic "it printed, but not what I asked for". What does
    /// not conform stays the error it was, with the conformance named instead of the converter.</para>
    /// </summary>
    private CallExpr? DisplayPiece(InterpHole hole, LyrType type, Func<Expr> output) =>
        // Through 'showTo' into the builder: no string of its own.
        RendersInAHole(hole, type) ? Piece("fstringShown", hole.Span, output(), hole.Expr) : null;

    /// <summary>Whether a value that is no scalar renders in a hole — through <c>Display</c>, and
    /// without a spec, which <c>Display</c> does not read — else refused, the conformance named.</summary>
    private bool RendersInAHole(InterpHole hole, LyrType type)
    {
        // An interface VALUE renders through its vtable when the interface reaches Display —
        // 'd.show()' on a 'd: Display' is a dispatch, not a conformance question.
        var conforms = _display is { } display
                       && (type is NamedRef { Symbol.Kind: TypeSymbolKind.Interface } iface
                           ? Conformance.WithParents(iface.Symbol, _binding).Any(i => ReferenceEquals(i, display))
                           : (CanConform(type) || IsShape(type)) && Satisfies(type, display, new NamedRef(display)));
        if (!conforms)
        {
            _de.Report("LYR-SEM0006", Severity.Error, hole.Expr.Span,
                $"'{TypeFacts.Display(type)}' does not render in an f-string — a value renders "
                + "through 'Display': give the type the conformance ':: [Display]' with a "
                + "'fn show(): string', or narrow and convert it explicitly");
            return false;
        }
        if (hole.FormatSpec is { } spec)
        {
            _de.Report("LYR-SEM0006", Severity.Error, hole.Span,
                $"a format specifier ':{spec}' does not apply to '{TypeFacts.Display(type)}' — "
                + "'Display' renders one way; format the text 'show()' answers instead");
            return false;
        }
        return true;
    }

    /// <summary>
    /// A hole with a format (spec 12 §2): the spec read and checked against what the
    /// value is (<c>LYR-SEM0164</c>), then the hole IS a call of std.core's, written by the compiler
    /// as an operator's helper is — <c>formatted</c> for a <c>Format</c> type (the scalars, checked
    /// here; another type reads its own specs), <c>padded</c> for another <c>Display</c> type,
    /// <c>debugged</c> under <c>?</c>.
    /// </summary>
    private CallExpr? FormattedPiece(InterpHole hole, LyrType type, TypeSymbol format, Func<Expr> output)
    {
        var text = hole.FormatSpec!;
        var spec = FormatSpec.Read(text, out var malformed);
        string helper;
        string? misfit = null;
        if (spec is { Type: '?' })
        {
            // Every scalar has its Debug in std.core.
            if (type is not PrimitiveType && (_debug is not { } debug || !RendersThrough(type, debug)))
            {
                _de.Report("LYR-SEM0006", Severity.Error, hole.Expr.Span,
                    $"'{TypeFacts.Display(type)}' has no 'Debug' for '?' to render through");
                return null;
            }
            helper = "fstringDebugged";
            misfit = spec.MisfitForPadding("'?'");
        }
        else if (type is not PrimitiveType && RendersThrough(type, format))
            helper = "fstringFormatted"; // formats of its own: the type reads the spec as written
        else if (spec is null)
        {
            _de.Report("LYR-SEM0164", Severity.Error, hole.Span, $"':{text}' is no format: {malformed}");
            return null;
        }
        else if (type is PrimitiveType primitive)
        {
            helper = "fstringFormatted";
            misfit = TypeFacts.IsInteger(type) ? spec.MisfitForInteger()
                : TypeFacts.IsFloat(type) ? spec.MisfitForFloat()
                : primitive.Kind is PrimitiveKind.String ? spec.MisfitForString()
                : spec.MisfitForPadding($"'{TypeFacts.Display(type)}'");
        }
        else if (_display is { } display && RendersThrough(type, display))
        {
            helper = "fstringPadded";
            misfit = spec.MisfitForPadding($"'{TypeFacts.Display(type)}', a 'Display' type,");
        }
        else
        {
            _de.Report("LYR-SEM0006", Severity.Error, hole.Expr.Span,
                $"'{TypeFacts.Display(type)}' does not render in an f-string — a value renders "
                + "through 'Display': give the type the conformance ':: [Display]' with a "
                + "'fn show(): string', or narrow and convert it explicitly");
            return null;
        }

        if (misfit is not null)
        {
            _de.Report("LYR-SEM0164", Severity.Error, hole.Span, $"':{text}' does not apply here — {misfit}");
            return null;
        }

        return Piece(helper, hole.Span, output(), hole.Expr, new StringLiteralExpr(text, hole.Span));
    }

    /// <summary>
    /// An f-string: one builder for the whole text, sized for it, each piece
    /// appended in order, the text taken — no string per piece and no chain of concatenations. The
    /// pieces are calls of std.core's <c>fstring…</c> helpers, written by the compiler and checked
    /// as written — a scalar through its own writer (its <c>show()</c> is an f-string itself, so
    /// never through <c>Display</c>), another type through <c>showTo</c>, a hole with a spec through
    /// <c>format</c> or the padding —, recorded for the lowering with the builder's local, as a
    /// <c>for</c> records its <c>$iterator</c>. A text without a hole stays a constant.
    /// </summary>
    private LyrType CheckInterpolation(InterpolatedStringExpr fs, SymbolTable scope)
    {
        var errors = _de.ErrorCount;
        var holes = new List<LyrType>();
        foreach (var seg in fs.Segments)
            if (seg is InterpHole h) holes.Add(CheckExpr(h.Expr, scope));
        if (holes.Count == 0) return LyrType.String;
        // Without a library there is no builder: the lowering says what is missing (LYR-SEM0195).
        if (CoreMember("fstringStart", internals: true) is null) return LyrType.String;

        var span = fs.Span;
        // Twenty bytes a hole: what an integer's digits reserve, so a text of numbers is built
        // without the builder growing; a longer piece grows it, as any append does.
        var room = fs.Segments.OfType<InterpText>().Sum(text => text.Text.Length) + 20 * holes.Count;
        var start = Piece("fstringStart", span, new IntLiteralExpr((ulong)room, null, span));
        var builderType = CheckExpr(start, scope);
        if (builderType.IsError) return LyrType.String;
        var builder = new LocalSymbol("$fstring", builderType, true, fs);
        var inner = new SymbolTable(scope);
        inner.TryDeclare(builder);
        // The builder by its reference: a class, written through it; no '&'.
        Expr Output() => new IdentifierExpr("$fstring", span);

        var pieces = new List<CallExpr>();
        var failed = new List<CallExpr>();
        var whole = true;
        var at = 0;
        foreach (var seg in fs.Segments)
        {
            CallExpr? piece = seg switch
            {
                // The parser decoded the text (InterpText.Value): braces folded, escapes resolved, a
                // multi-line f-string's indentation off.
                InterpText text when text.Value.Length > 0 => Piece("fstringText", text.Span, Output(),
                    new StringLiteralExpr(text.Value, text.Span)),
                InterpHole hole => HolePiece(hole, holes[at++], Output),
                _ => null,
            };
            if (piece is null)
            {
                if (seg is InterpHole) whole = false;
                continue;
            }
            // A piece checks its hole's expression a second time: muted, so what the hole reported
            // — an error it recovered from, a warning — is reported once.
            LyrType type;
            using (_de.Mute()) type = CheckExpr(piece, inner);
            if (!type.IsError) pieces.Add(piece);
            else
            {
                whole = false;
                failed.Add(piece);
            }
        }
        // A piece that failed where nothing was reported fails on its own account: said unmuted.
        if (_de.ErrorCount == errors)
            foreach (var piece in failed) CheckExpr(piece, inner);
        var finish = Piece("fstringEnd", span, new IdentifierExpr("$fstring", span));
        if (whole && !CheckExpr(finish, inner).IsError)
            _result.RecordInterpolation(fs, new TypeResult.InterpolationPlan(builder, start, pieces.ToArray(), finish));
        return LyrType.String;
    }

    /// <summary>What a hole appends: by its value's kind, through its spec, or refused.</summary>
    private CallExpr? HolePiece(InterpHole hole, LyrType type, Func<Expr> output)
    {
        if (type.IsError) return null;
        if (_coreFormat is { } format && hole.FormatSpec is not null) return FormattedPiece(hole, type, format, output);
        if (type is PrimitiveType primitive)
        {
            var writer = primitive.Kind switch
            {
                PrimitiveKind.String => "fstringText",
                PrimitiveKind.Bool => "fstringBool",
                PrimitiveKind.Char => "fstringChar",
                PrimitiveKind.Float => "fstringFloat",
                PrimitiveKind.Float32 => "fstringFloat32",
                PrimitiveKind.Uint or PrimitiveKind.Uint8 or PrimitiveKind.Uint16 or PrimitiveKind.Uint32 => "fstringUint",
                PrimitiveKind.Void => null,
                _ => "fstringInt",
            };
            if (writer is null)
            {
                _de.Report("LYR-SEM0006", Severity.Error, hole.Expr.Span, "'void' is no value and does not render in an f-string");
                return null;
            }
            return Piece(writer, hole.Span, output(), hole.Expr);
        }
        return DisplayPiece(hole, type, output);
    }

    /// <summary>A call of std.core's <paramref name="helper"/>, written by the compiler.</summary>
    private CallExpr Piece(string helper, Span span, params Expr[] arguments)
    {
        var function = new IdentifierExpr(helper, span);
        _compilerWritten.Add(function); // std.core's, whatever the program names so
        return new CallExpr(function, arguments, span);
    }

    /// <summary>Whether a value of <paramref name="type"/> renders through <paramref name="iface"/>:
    /// its conformance, or for an interface value its parents — the vtable dispatches.</summary>
    private bool RendersThrough(LyrType type, TypeSymbol iface) =>
        type is NamedRef { Symbol.Kind: TypeSymbolKind.Interface } value
            ? Conformance.WithParents(value.Symbol, _binding).Any(i => ReferenceEquals(i, iface))
            : (CanConform(type) || IsShape(type)) && Satisfies(type, iface, new NamedRef(iface));

    private LyrType CheckIndex(IndexExpr ix, SymbolTable scope)
    {
        var target = CheckExpr(ix.Target, scope);

        // 'xs[a..b]' takes a view: a Slice<T> of an array or of a view, sharing the
        // elements. The bounds are indices, '^n' among them, either left open.
        if (ix.Index is SliceRangeExpr range)
        {
            // A type that gives a view of itself (std.core's AsSlice<T>): the range of its view — 'list[a..b]' is
            // 'list.asSlice()[a..b]', its bounds checked against the view, which has the length.
            if (_coreAsSlice is { } asSlice && IndexesThrough(target, asSlice))
            {
                var view = new CallExpr(new MemberExpr(ix.Target, "asSlice", IsOptional: false, ix.Target.Span) { MemberSpan = default },
                    [], ix.Target.Span);
                var through = ix with { Target = view };
                var viewed = CheckExpr(through, scope);
                if (viewed.IsError) return LyrType.Error;
                _result.DesugarRangeThroughView(ix, through);
                return viewed;
            }
            if (range.Low is not null) CheckIndexValue(range.Low, target, scope);
            if (range.High is not null) CheckIndexValue(range.High, target, scope);
            return target switch
            {
                ArrayOf a => new SliceOf(a.Element),
                SliceOf s => s,
                InlineArrayOf ia => ViewOfInline(ix.Target, ia, ix.Span),
                // A string's bytes and a view's: a view, no copy, on character boundaries.
                StringViewType or PrimitiveType { Kind: PrimitiveKind.String } => LyrType.StringView,
                ErrorType => LyrType.Error,
                _ => Report(ix.Span, "LYR-SEM0007",
                    $"'{TypeFacts.Display(target)}' has no view to take — a range indexes an array, a 'Slice<T>', "
                    + "a string, a 'StringView' or a type that gives one ('AsSlice<T>' of std.core)"),
            };
        }

        // A string's index is the character that begins at the byte: built in as an
        // array's is — std.core's 'charAtByte' on a view, the index checked there, in range and
        // on a character's first byte.
        if (target is StringViewType or PrimitiveType { Kind: PrimitiveKind.String })
        {
            // From the end a byte is rarely where a character begins: '^n' bounds a range only.
            if (ix.Index is UnaryExpr { Operator: UnaryOp.FromEnd } fromEnd)
                return Report(fromEnd.Span, "LYR-SEM0114",
                    "a string's index is a byte counted from its start, where a character begins; "
                    + "'^n' stands as a bound of a range — 's[^n..]'");
            return DesugarToFreeCall(ix, "charAtByte", scope, ix.Target, ix.Index);
        }

        // A type's own index: 'x[k]' reads 'x.index(k)' through Index<K>.
        if (_coreIndex is { } index && IndexesThrough(target, index))
        {
            // '^n' is sugar for an array's, a view's or a string's length; a type's own 'index'
            // takes the argument as written, and '^n' has no value to pass it.
            if (ix.Index is UnaryExpr { Operator: UnaryOp.FromEnd } fromEnd)
                return FromEndOnOwnIndex(ix, fromEnd, target, scope);
            return DesugarIndex(ix, ix, "index", [ix.Index], scope);
        }

        CheckIndexValue(ix.Index, target, scope);
        return target switch
        {
            ArrayOf a => a.Element,
            SliceOf s => s.Element,
            InlineArrayOf ia => ia.Element,

            ErrorType => LyrType.Error,

            _ => Report(ix.Span, "LYR-SEM0007",
                $"'{TypeFacts.Display(target)}' is not indexable — 'x[k]' reads 'x.index(k)', through an "
                + $"'Index<K>' of '{TypeFacts.Display(target)}'")
        };
    }

    /// <summary><c>x[^n]</c> on a type with its own <c>index</c>: where it conforms to std.core's
    /// <c>Length</c>, <c>x.index(x.length() - n)</c> — the one <c>x</c> node in both calls, which
    /// the lowering evaluates once. Elsewhere refused where it is written, with the subtraction it
    /// stands for as the change — one to look at, since <c>x</c> is written twice there.</summary>
    private LyrType FromEndOnOwnIndex(IndexExpr ix, UnaryExpr fromEnd, LyrType target, SymbolTable scope)
    {
        if (_coreLength is { } length && IndexesThrough(target, length))
        {
            var count = new CallExpr(new MemberExpr(ix.Target, "length", IsOptional: false, fromEnd.Span) { MemberSpan = default },
                [], fromEnd.Span);
            var key = new BinaryExpr(count, BinaryOp.Sub, fromEnd.Operand, fromEnd.Span);
            return DesugarIndex(ix, ix, "index", [key], scope);
        }
        var n = CheckExpr(fromEnd.Operand, scope, LyrType.Int);
        if (!n.IsError) CheckAssignable(fromEnd.Operand, n, LyrType.Int, fromEnd.Operand.Span);
        _result.SetType(fromEnd, LyrType.Int);
        var written = $"{_comp.TextOf(ix.Target.Span)}.length() - {_comp.TextOf(fromEnd.Operand.Span)}";
        _de.Report(new Diagnostic("LYR-SEM0114", Severity.Error, fromEnd.Span,
            $"'{TypeFacts.Display(target)}' is indexed through its own 'index', which takes the index as written — "
            + "'^n' counts from the end of an array, a view, a string or a type that conforms to 'Length'",
            [DiagnosticNote.Suggest($"count from its length: '{written}'", new Replacement(fromEnd.Span, written, Applicability.NeedsReview))]));
        return LyrType.Error;
    }

    /// <summary>Whether a value of the type is indexed through <paramref name="iface"/> of std.core:
    /// its own list or a block conforms, or a constraint of a type parameter does. An
    /// array's, a view's and an inline array's index is built in.</summary>
    private bool IndexesThrough(LyrType target, TypeSymbol iface) => target switch
    {
        ArrayOf or SliceOf or InlineArrayOf or ErrorType or PrimitiveType or StringViewType => false,
        TypeParamType tp => tp.Param.Constraints.Any(c => ConstraintInterface(c) is { } ci
            && Conformance.WithParents(ci, _binding).Any(p => ReferenceEquals(p, iface))),
        _ => TypeFacts.SymbolOf(target) is { } symbol && ConformsTo(symbol, iface),
    };

    /// <summary><c>x[k]</c> as the call <c>x.{method}(…)</c>, checked as one written and stored on
    /// <paramref name="at"/> for the lowering — the read on the index expression, the write on
    /// the assignment.</summary>
    private LyrType DesugarIndex(IndexExpr ix, Expr at, string method, Expr[] arguments, SymbolTable scope)
    {
        var member = new MemberExpr(ix.Target, method, IsOptional: false, ix.Span) { MemberSpan = default };
        var call = new CallExpr(member, arguments, at.Span);
        var type = CheckExpr(call, scope);
        if (type.IsError) return LyrType.Error;
        _result.DesugarOperator(at, call);
        return type;
    }

    /// <summary>Why a value of the type is not written through its index, or <c>null</c> where
    /// it is: it conforms to <c>Index</c> and not to <c>IndexSet</c>.</summary>
    private string? NotWrittenByIndex(LyrType holder) =>
        _coreIndexSet is { } writeIndex && IndexesThrough(holder, writeIndex)
            ? null
            : $"'{TypeFacts.Display(holder)}' is read by index and not written — it conforms to 'Index', not to 'IndexSet'";

    /// <summary>
    /// <c>x[k]++</c> and <c>x[k]--</c> on a type's own index: the read is the
    /// <c>x.index(k)</c> the operand already is, the write <c>x.setIndex(k, …)</c> — stored on
    /// the operator's node, the operand standing where the new value goes; the lowering
    /// evaluates <c>x</c> and <c>k</c> once for the two. False where the type is not written
    /// by index, said here.
    /// </summary>
    private bool WriteThroughIndex(Expr operand, Expr at, SymbolTable scope)
    {
        if (operand is not IndexExpr { Index: not SliceRangeExpr } ix || _result.OperatorCallOf(ix) is null) return true;
        if (NotWrittenByIndex(_result.TypeOf(ix.Target) ?? LyrType.Error) is { } readOnly)
        {
            Report(at.Span, "LYR-SEM0019", readOnly);
            return false;
        }

        var outer = _typedTarget;
        _typedTarget = ix;
        try { return !DesugarIndex(ix, at, "setIndex", [KeyOf(ix), ix], scope).IsError; }
        finally { _typedTarget = outer; }
    }

    /// <summary>The key a type's own index was read under: the index as written, or for
    /// <c>x[^n]</c> the <c>x.length() - n</c> it stands for — the write takes the same node.</summary>
    private Expr KeyOf(IndexExpr ix) =>
        _result.OperatorCallOf(ix) is CallExpr { Arguments: [var key, ..] } ? key : ix.Index;

    /// <summary>
    /// The index is an <c>int</c>: a narrower integer widens to it as at any
    /// coercion site, a <c>uint</c> or a <c>uint64</c> is converted with <c>as</c>, nothing else
    /// stands there. <c>^n</c> counts from the end: sugar for <c>length() - n</c> of the
    /// indexed value, so it stands inside <c>[…]</c> only and on a value that has a length.
    /// </summary>
    private void CheckIndexValue(Expr index, LyrType target, SymbolTable scope)
    {
        if (index is UnaryExpr { Operator: UnaryOp.FromEnd } fromEnd)
        {
            var n = CheckExpr(fromEnd.Operand, scope, LyrType.Int);
            if (!n.IsError) CheckAssignable(fromEnd.Operand, n, LyrType.Int, fromEnd.Operand.Span);
            _result.SetType(fromEnd, LyrType.Int);
            if (target is not (ArrayOf or SliceOf or InlineArrayOf or StringViewType or PrimitiveType { Kind: PrimitiveKind.String }
                    or ErrorType))
                _de.Report("LYR-SEM0114", Severity.Error, fromEnd.Span,
                    $"'^' counts from the end of a value that has a length; '{TypeFacts.Display(target)}' has none");
            return;
        }

        var t = CheckExpr(index, scope, LyrType.Int);
        if (t.IsError) return;
        if (TypeFacts.IsInteger(t) && !LyrType.Equal(t, LyrType.Int) && !TypeFacts.Widens(t, LyrType.Int))
            _de.Report("LYR-SEM0007", Severity.Error, index.Span,
                $"an index is an 'int'; a '{TypeFacts.Display(t)}' does not widen to it — convert with 'as int'");
        else if (!TypeFacts.IsInteger(t))
            _de.Report("LYR-SEM0007", Severity.Error, index.Span, $"an index is an 'int', got '{TypeFacts.Display(t)}'");
    }

    /// <summary>
    /// A view of an inline array is taken where the array is HEAP-RESIDENT: a field
    /// of an object, an element of an array or of a view, or inside a struct that is — reached
    /// through a reference somewhere on the way. A view of a local, a parameter or a field of a
    /// struct local would point into a frame that may end before the view does; that array is
    /// copied or passed whole instead.
    /// </summary>
    private LyrType ViewOfInline(Expr array, InlineArrayOf type, Span span)
    {
        if (IsHeapResident(array)) return new SliceOf(type.Element);
        _de.Report("LYR-SEM0115", Severity.Error, span,
            "a view of an inline array is taken only where the array lies in the heap — this one lies in a frame",
            DiagnosticNote.Help("copy it into an object (a field of a class or an element of an array), or pass the array itself"));
        return LyrType.Error;
    }

    private bool IsHeapResident(Expr expr)
    {
        switch (expr)
        {
            case IndexExpr ix:
                return _result.TypeOf(ix.Target) is ArrayOf or SliceOf || IsHeapResident(ix.Target);
            case MemberExpr m:
                return TypeFacts.KindOf(_result.TypeOf(m.Target)) == TypeSymbolKind.Class || IsHeapResident(m.Target);
            case ThisExpr t:
                return TypeFacts.KindOf(_result.TypeOf(t)) == TypeSymbolKind.Class;
            default:
                return false;
        }
    }

    private LyrType CheckArrayLit(ArrayLitExpr arr, SymbolTable scope, LyrType? expected)
    {
        // A literal where a 'FromArrayLiteral<T>' is expected: the elements check
        // against T, and the literal is that type's 'fromLiteral' of them — 'let s: Set<int> = [1, 2]',
        // 'let m: Map<string, int> = [("a", 1)]'. The empty one too: the type gives its element.
        // Through '?' as every coercion: with '?Set<int>' expected the literal is the set,
        // and the place wraps it.
        var literalTarget = expected is Optional { Inner: var inner } ? inner : expected;
        if (literalTarget is not null && _fromArrayLiteral is { } fromLiteral && LiteralElement(literalTarget, fromLiteral) is { } into)
        {
            foreach (var element in arr.Elements)
                CheckAssignable(element, CheckExpr(element, scope, into), into, element.Span);
            _result.RecordLiteralInto(arr, into);
            return literalTarget;
        }

        // '[a, b, c]' where a 'T[3]' is expected builds the inline array: the
        // literal has exactly the length the type says, or it is refused.
        if (expected is InlineArrayOf inline)
        {
            foreach (var element in arr.Elements)
                CheckAssignable(element, CheckExpr(element, scope, inline.Element), inline.Element, element.Span);
            if (arr.Elements.Length != inline.Length)
                return Report(arr.Span, "LYR-SEM0228",
                    $"'{TypeFacts.Display(inline)}' holds {inline.Length} elements; the literal has {arr.Elements.Length}");
            return inline;
        }

        // A view's element type too: 'take([1, 2])' with 'take(s: Slice<uint8>)'
        // checks the elements against 'uint8' as 'let a: uint8[] = [1, 2]' does; the array the
        // literal builds then stands for the view at the site (§5.2 rule 4).
        var elemExpected = expected switch { ArrayOf ea => ea.Element, SliceOf sv => sv.Element, _ => null };
        if (arr.Elements.Length == 0)
        {
            // Empty: the element type comes from the context alone. Without one it is open — a
            // coercion site may still close it (AdaptEmptyArray), a view's among them —, and it is
            // judged when the unit is done (JudgeContextless).
            if (elemExpected is null) _contextless.Add(arr);
            return new ArrayOf(elemExpected ?? LyrType.Error);
        }
        // With a context the elements check AGAINST it (§3.1 since 2.1): an unsuffixed literal
        // adapts, a misfit is the ordinary assignment error per element, and the array has the
        // context's element type. Without one the elements unify among themselves, as always.
        if (elemExpected is not null && !elemExpected.IsError)
        {
            foreach (var element in arr.Elements)
                CheckAssignable(element, CheckExpr(element, scope, elemExpected), elemExpected,
                    element.Span);
            return new ArrayOf(elemExpected);
        }

        var first = CheckExpr(arr.Elements[0], scope, elemExpected);
        for (var i = 1; i < arr.Elements.Length; i++)
        {
            var t = CheckExpr(arr.Elements[i], scope, elemExpected);
            if (!LyrType.Equal(t, first) && !t.IsError && !first.IsError)
                _de.Report("LYR-SEM0009", Severity.Error, arr.Elements[i].Span,
                    $"array elements must share a type: '{TypeFacts.Display(first)}' vs '{TypeFacts.Display(t)}'");
        }
        return new ArrayOf(first);
    }

    // --- calls, members, struct initializers, composites ---

    // Two phases: type the non-lambda arguments eagerly, infer the type arguments from them, then
    // check the lambdas with the substituted parameter type as context — their actual type binds the
    // remaining type arguments, such as U from the lambda return.
    /// <param name="expected">The expected type of the CALL. Needed for an enum variant alone:
    /// 'let o: Opt&lt;int&gt; = Opt.Some(7);' names the instance only on the left.</param>
    private LyrType CheckCall(CallExpr call, SymbolTable scope, LyrType? expected = null)
    {
        if (call.Callee is MemberExpr calledMember) _callOfCallee[calledMember] = (call, scope);
        // The two calls that are not calls of what their callee names: identity, which the
        // compiler answers itself, and a type name, which means its factory.
        // A bare callee is looked up past a field that cannot be called:
        // 'label()' beside a field 'label: string' means the function outside. The arguments
        // stay in the call's own scope.
        // a callee a 'quote' wrote is found in the macro's module; the arguments stay here
        var calleeScope = call.Callee is IdentifierExpr { QuotedFrom: { } from } && HomeScope(from) is { } home ? home : scope;
        // a macro is never called as a function: its site is written with the '!'
        if (call.Callee is IdentifierExpr macroName && MacroNamed(macroName.Name, scope) is { } macro)
        {
            foreach (var leftover in call.Arguments) CheckOrphanArgument(leftover, scope);
            return Report(call.Callee.Span, "LYR-SEM0187",
                $"'{macro.Name}' is a macro: its expansion is written '{macro.Name}!(...)', and a macro is never called as a function nor used as a value");
        }
        if (call.Callee is IdentifierExpr bare && PastAField(bare, scope) is { } past)
        {
            calleeScope = past.Outward;
            if (NameOf(bare, calleeScope) is null)
            {
                foreach (var leftover in call.Arguments) CheckOrphanArgument(leftover, scope);
                _result.BindRef(bare, past.Passed);
                return Report(bare.Span, "LYR-SEM0013",
                    $"'{bare.Name}' is a field of {TypeBodyOf(past.Body) ?? "this type"} and a "
                    + $"'{TypeFacts.Display(FieldType(past.Passed))}', which is not callable — and "
                    + $"nothing else named '{bare.Name}' is in scope");
            }
        }

        if (call.Callee is IdentifierExpr identity && _same is not null
            && ReferenceEquals(calleeScope.Lookup(identity.Name), _same))
            return CheckSame(call, identity, scope);
        if (ShorthandInitOf(call, calleeScope, expected) is { } shorthand)
        {
            _result.DesugarShorthand(call, shorthand);
            return CheckExpr(shorthand, scope, expected);
        }
        if (ConstructedType(call.Callee, calleeScope) is { } constructed)
            return CheckConstruction(call, constructed, scope, calleeScope, expected);

        // A static member through its interface, 'Make.make<Item>(s)': the interface has no value
        // to call it for (05 §4 rule 2). A type that conforms names it, or a type parameter the
        // interface bounds.
        if (call.Callee is MemberExpr { IsOptional: false } staticQualified
            && InterfaceNamed(staticQualified.Target, scope) is { } staticOwner
            && Conformance.WithParents(staticOwner, _binding)
                .Select(i => i.Members.LookupLocal(staticQualified.Member)).OfType<FunctionSymbol>()
                .FirstOrDefault() is { IsStatic: true })
        {
            foreach (var leftover in call.Arguments) CheckOrphanArgument(leftover, scope);
            var conformer = call.TypeArguments is [NamedType { Path: var written }, ..] ? string.Join(".", written) : "Item";
            return Report(call.Span, "LYR-SEM0231",
                $"'{staticOwner.Name}.{staticQualified.Member}' is a static member of the interface, and the interface has no value "
                + $"to call it for — call it on a type that conforms, '{conformer}.{staticQualified.Member}(…)', or through a type "
                + $"parameter the interface bounds, 'T.{staticQualified.Member}(…)'");
        }

        // 'Walker.describe(x)': the interface's member, called with its receiver as
        // the first argument — the qualified form that reaches an implementation the unqualified
        // call cannot name. Checked as the method call it stands for, on a receiver that
        // conforms, with the member settled here rather than looked up on the receiver's type.
        if (call.Callee is MemberExpr { IsOptional: false } qualified
            && InterfaceNamed(qualified.Target, scope) is { } named
            && Conformance.WithParents(named, _binding)
                .Select(i => i.Members.LookupLocal(qualified.Member)).OfType<FunctionSymbol>()
                .FirstOrDefault() is { IsStatic: false, Generics.Length: 0 } promised
            && named.Generics.Length == 0)
        {
            // Through a module ('shapes.Walker.describe(x)'), the interface is named from here.
            if (qualified.Target is MemberExpr) Reach(named, qualified.Target.Span);
            if (call.Arguments.Length == 0)
                return Report(call.Span, "LYR-SEM0014",
                    $"'{named.Name}.{qualified.Member}' takes the receiver as its first argument");
            var receiverExpr = call.Arguments[0];
            var receiverType = CheckExpr(receiverExpr, scope);
            var conforms = receiverType.IsError
                || (receiverType is NamedRef { Symbol: { Kind: TypeSymbolKind.Interface } held }
                    ? Conformance.WithParents(held, _binding).Any(p => ReferenceEquals(p, named))
                    : TypeFacts.SymbolOf(receiverType) is { } rs && ConformsTo(rs, named));
            if (!conforms)
                return Report(receiverExpr.Span, "LYR-SEM0125",
                    $"'{TypeFacts.Display(receiverType)}' does not conform to '{named.Name}', so "
                    + $"'{named.Name}.{qualified.Member}' is not one of its members");

            var member = new MemberExpr(receiverExpr, qualified.Member, IsOptional: false, qualified.Span) { MemberSpan = qualified.MemberSpan };
            // In the type's own implementation of the member, 'I.m(this)' is the interface's
            // default: the implementation is the call it stands in, and the call would only
            // come back to it.
            if (receiverExpr is ThisExpr && _outerFunction is { Name: var inside } outer && inside == qualified.Member
                && outer.Parameters.Length == call.Arguments.Length - 1
                && _currentThis is { } self && TypeFacts.SymbolOf(self) is { } selfSymbol
                && ReferenceEquals(selfSymbol, TypeFacts.SymbolOf(receiverType)))
            {
                if (promised.Declaration is not FunctionDecl { Body: not null })
                    return Report(call.Span, "LYR-SEM0237",
                        $"'{named.Name}.{qualified.Member}' has no default — in the implementation of '{qualified.Member}', "
                        + $"'{named.Name}.{qualified.Member}(this)' is the default, and '{named.Name}' declares none");
                _result.MarkDefaultCall(member);
            }
            var names = call.ArgumentNames is { } all ? all.Skip(1).ToArray() : null;
            // The call as it was written, but for its receiver: what it spreads and the
            // parentheses of its arguments stay with it.
            var meant = call with
            {
                Callee = member, Arguments = call.Arguments[1..], TypeArguments = null,
                ArgumentNames = names is { } n && n.Any(x => x is not null) ? n : null,
            };
            _typedReceiver.Add(member);
            _operatorTarget[member] = (FnTypeOf(promised), promised);
            var result = CheckExpr(meant, scope, expected);
            _result.DesugarOperator(call, meant);
            return result;
        }

        var calleeType = CheckTargetOfCall(call.Callee, calleeScope, expected);

        // OVERLOADING: the lookup above answered with the first function of the name, which is the
        // right answer whenever there is only one. With several, the arguments decide, and the
        // decision is recorded by rebinding the callee — from here on everything downstream, the
        // lowering included, reads one target and knows nothing of the set.
        if (!(call.Callee is MemberExpr settled && _operatorTarget.ContainsKey(settled))
            && !_bareRefused.Contains(call.Callee)
            && OverloadCandidates(call.Callee, calleeScope) is { Count: > 1 } candidates)
        {
            if (SelectOverload(call, candidates, scope) is not { } chosen) return LyrType.Error;
            _result.BindRef(call.Callee, chosen);
            calleeType = OverloadTypeOf(chosen, call.Callee);
            // Of a static and a method of one name the count chose the method: nothing here
            // is its receiver.
            if (call.Callee is IdentifierExpr counted
                && BareChoice(counted, chosen, calleeScope, called: true) is { } withoutReceiver)
                calleeType = withoutReceiver;
            if (call.Callee is MemberExpr chosenMember)
            {
                // The count may choose one the way in does not reach: a static through a value,
                // a method through the type's name.
                if (ReceiverTypeOf(chosenMember) is var way && way is not NonValueType { Symbol: ModuleSymbol }
                    && chosen.IsStatic != way is NonValueType { Symbol: TypeSymbol })
                {
                    foreach (var a in call.Arguments) CheckOrphanArgument(a, scope);
                    var shown = TypeFacts.Display(way is NonValueType { Symbol: TypeSymbol typeNamed } ? new NamedRef(typeNamed) : way);
                    return chosen.IsStatic
                        ? Report(chosenMember.Span, "LYR-SEM0055",
                            $"'{chosen.Name}' with {call.Arguments.Length} argument(s) is static — call it on the type: '{shown}.{chosen.Name}(…)'")
                        : Report(chosenMember.Span, "LYR-SEM0055",
                            $"'{chosen.Name}' with {call.Arguments.Length} argument(s) is an instance method and needs a receiver — call it on a value");
                }
                // 'w?.m(4)': the chosen one is reached through the chain like the first was.
                if (chosenMember.IsOptional) calleeType = Optionalized(calleeType);
            }
        }

        // 'b?.get()' — optional chaining with a CALL. 'b?.get' is a '?fn() -> int', and without this
        // case the sema reports '"?fn() -> int" is not callable': a statement about an intermediate
        // type nobody wrote down.
        //
        // The call is checked against the unwrapped signature and the RESULT becomes optional: when
        // the receiver is empty no call happens and there is nothing to return.
        //
        // For a method ONLY. If the member holds a function VALUE ('f: fn() -> int') there are two
        // questions and one '?': whether the receiver is there, and whether the field is set.
        // Unwrapping here would answer the second one with yes, and for 'f: ?fn() -> int' that would
        // be a call on null. The language has no '?()', so the form does not exist.
        var optionalCall = false;
        if (call.Callee is MemberExpr { IsOptional: true } chainCallee && calleeType is Optional o)
        {
            if (_result.RefOf(chainCallee) is FunctionSymbol && o.Inner is FnType method)
            {
                optionalCall = true;
                calleeType = method;
            }
            else if (o.Inner is FnType)
            {
                foreach (var a in call.Arguments) CheckExpr(a, scope);
                return Report(call.Span, "LYR-SEM0062",
                    $"'?.' with a call works on a method; '{chainCallee.Member}' holds a function "
                    + "value — read it into a variable first, then call that");
            }
        }

        if (calleeType is not FnType fn)
        {
            foreach (var a in call.Arguments) CheckOrphanArgument(a, scope); // type them anyway, to avoid follow-up errors
            if (calleeType.IsError) return LyrType.Error;
            return Report(call.Span, "LYR-SEM0013", $"'{TypeFacts.Display(calleeType)}' is not callable");
        }

        var fsym = TargetSymbol(call.Callee) as FunctionSymbol;
        var decl = fsym?.Declaration as FunctionDecl;
        // In parameter order, a named argument where its name says; a hole is a parameter
        // the call leaves to its default.
        var args = ArrangeArguments(call, decl);
        // std.ffi's 'Callback<C>.new(closure)': the closure takes C's parameters but its userdata
        if (CallbackClosureType(fn, decl, call) is { } closureType) fn = fn with { Parameters = [closureType] };
        _callees.Add(call.Callee);
        if (_currentModule is { } asker && IsMetaQuery(fsym)) _result.SetMetaFrom(call, asker);
        if (IsMetaQuery(fsym) && fsym!.Name is "attribute" or "variantAttribute" or "memberAttribute" or "parameterAttribute") _metaAttributeCalls.Add(call);
        // 'typeAttribute<Alias, A>()': the alias's own attributes, not
        // its target's — the written name is kept, since the type argument resolves through the alias
        if (IsMetaQuery(fsym) && fsym!.Name == "typeAttribute" && call.TypeArguments is [NamedType aliasName, ..]
            && (_binding.Resolve(aliasName) ?? ResolveTypePath(aliasName.Path, scope, aliasName.Span))
                is TypeSymbol { Kind: TypeSymbolKind.Alias, Declaration: TypeAliasDecl aliasDecl })
            _result.SetAliasAsked(call, aliasDecl);
        // a question about Self in a default of an interface marked @SeesConformer, checked
        // once for every conformer: the lowering asks with the conformer's module
        if (IsMetaQuery(fsym) && _metaIface is { } owner && call.TypeArguments is [NamedType { Path: ["Self"] }, ..] && SeesConformer(owner))
            _result.MarkMetaFromConformer(call);
        // An 'inline fn' sets the lambda literals at its function parameters in place:
        // marked before phase C checks them, so their 'return' is the enclosing function's
        if (decl is { IsInline: true })
            for (var i = 0; i < args.Length && i < fn.Parameters.Length; i++)
                if (args[i] is LambdaExpr inlined && fn.Parameters[i] is FnType) _result.MarkInlineLambda(inlined);
        var argTypes = new LyrType?[args.Length];

        // Phase A: non-lambdas, eagerly — with the declared parameter type as the context, the same
        // one phase C gives a lambda. It is what lets 'f(Opt.Some(5))' name its instance: without
        // it an argument position was the one value position with no expected type, while a
        // binding, a return and a field all had one.
        //
        // Only when the parameter is CONCRETE. In 'fn f<T>(o: Opt<T>)' the parameter still holds the
        // type parameter, and offering 'Opt<T>' as the expected type would fix the instance to
        // something the inference is supposed to determine from this very argument.
        // An OPEN RECEIVER: 'Cell.of(3)', 'Opt.Some(7)', 'Map.new()' —
        // a generic type named without its arguments. Its parameters are bound here with the
        // call's own, and FIRST by the type the position expects, as an initializer's are: in
        // 'let a: Atomic<?int> = Atomic.new(1);' the '1' is checked as a '?int'. The receiver's
        // parameters alone — the function's own keep the rule of every call, arguments first.
        Dictionary<GenericParamSymbol, LyrType>? map = null;
        var openReceiver = call.Callee is MemberExpr openCallee && _openReceivers.TryGetValue(openCallee, out var leftOpen)
            ? leftOpen : ((GenericParamSymbol[] Params, LyrType Receiver, string TypeName)?)null;
        var expecting = fn;
        if (openReceiver is { } unbound)
        {
            map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
            if (expected is not null && !expected.IsError)
            {
                var asked = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
                UnifyInfer(fn.Return, expected, asked, call.Span);
                // '?Cell<int>' asks a function that answers 'Cell<T>' for a 'Cell<int>'.
                if (expected is Optional { Inner: var askedFor } && fn.Return is not Optional)
                    UnifyInfer(fn.Return, askedFor, asked, call.Span);
                foreach (var parameter in unbound.Params)
                    if (asked.TryGetValue(parameter, out var answer) && Unfixed(answer) is null) map[parameter] = answer;
            }
            if (map.Count > 0) expecting = (FnType)Substitute(fn, map);
        }
        // A member of a block whose parameter only the conformance names (05 §13 rule 9): the
        // receiver left it open, and the call binds it as it binds the member's own — 'm.into()'
        // takes its 'U' from the type the position expects.
        var owningBlock = fsym is not null && call.Callee is MemberExpr && _comp.Extensions.BlockOf(fsym) is { Generics.Length: > 0 } ownedBy
            ? ownedBy : null;
        var openInBlock = owningBlock is not null
            ? OpenParametersOf(owningBlock).Where(p => MentionsParam(fn, p)).ToArray()
            : [];
        GenericParamSymbol[] inferable = [.. openReceiver?.Params ?? [], .. openInBlock, .. fsym?.Generics ?? []];

        // An array literal at a position whose type the inference is still to answer is checked
        // after the other arguments, with the type they bound as its target: in
        // 'assertEq(x.toBytesBE(), [2u8, 1u8])' the literal is a 'uint8[2]', on either side. An
        // implicit member alike: 'show<Signal>(.Red)' reads its enum from the written argument.
        var asTarget = new bool[args.Length];
        var asNumericLiteral = new bool[args.Length];
        if (inferable.Length > 0)
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i] is not { } deferred) continue;
                var spread = Spreads(call, deferred);
                var isVariadicTail = decl is { Parameters: [.., { IsParams: true }] } && i >= decl.Parameters.Length - 1;
                if (ConcreteExpectation(expecting, decl, i, spread) is not null) continue;
                if (i < fn.Parameters.Length && !isVariadicTail && TakesTheOtherSidesType(deferred))
                    asTarget[i] = true;
                else if (IsUntypedNumericExpr(deferred))
                    asNumericLiteral[i] = true;
            }

        for (var i = 0; i < args.Length; i++)
            if (args[i] is { } given && given is not LambdaExpr && !asTarget[i] && !asNumericLiteral[i])
                argTypes[i] = given is UnaryExpr { Operator: UnaryOp.Place } mark && fn.PlaceAt(i)
                    ? CheckPlaceArgument(mark, scope)
                    : CheckExpr(given, scope, ConcreteExpectation(expecting, decl, i, Spreads(call, given)));

        // Phase B: type arguments from the eagerly typed arguments.
        var substituted = fn;
        int? missingTypeArgs = null;
        Span lastWrittenTypeArg = default;
        if (inferable.Length > 0)
        {
            map ??= new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);

            // Explicitly written type arguments ('f<int>()') bind FIRST. The inference then runs
            // unchanged and only fills what is still open: 'UnifyInfer' uses 'TryAdd' and therefore
            // overwrites nothing. What is written always wins, and 'id<int>("x")' becomes a type
            // error instead of silently turning into 'id<string>'.
            //
            // They are needed where the arguments give nothing: a factory 'empty<T>(): List<T>' has
            // none and would not be callable without this route.
            if (call.TypeArguments is { Length: > 0 } written && fsym is { Generics.Length: > 0 })
            {
                if (written.Length != fsym.Generics.Length)
                {
                    missingTypeArgs = fsym.Generics.Length - written.Length;
                    lastWrittenTypeArg = written[^1].Span;
                }

                // A placeholder ('collect<_, int>(xs)') is not bound here: it is the one
                // position the inference below is asked to fill, the way it fills every argument
                // of a call written without any. The constraints of a list with a placeholder are
                // checked once the list is complete, with the inferred ones.
                var explicitArgs = new LyrType[Math.Min(written.Length, fsym.Generics.Length)];
                var placeholders = false;
                for (var i = 0; i < explicitArgs.Length; i++)
                {
                    if (IsPlaceholder(written[i])) { placeholders = true; continue; }
                    explicitArgs[i] = ResolveType(written[i], scope);
                    map[fsym.Generics[i]] = explicitArgs[i];
                }
                CheckNeverArguments(fsym.Generics, explicitArgs, written);

                // Constraints apply to written arguments too, or the explicit form would be a way
                // around them — with the parameters of the owning type or block bound by its
                // receiver: 'xs.iter().collect<List<int>>()' and 'own.get<MakeInt>()'.
                var calleeSpan = call.Callee is MemberExpr cme ? cme.MemberSpan : call.Callee.Span;
                var receiverBound = OwnerSubstitutionForCall(call, fsym, owningBlock);
                if (!placeholders && openReceiver is null)
                    CheckConstraints(fsym.Generics, explicitArgs, calleeSpan, receiverBound, written);
            }

            var variadicAt = decl is { Parameters: { Length: > 0 } declared } && declared[^1].IsParams ? declared.Length - 1 : -1;
            var n = Math.Min(fn.Parameters.Length, args.Length);
            for (var i = 0; i < n; i++)
                if (i != variadicAt && args[i] is { } given && given is not LambdaExpr && !asTarget[i] && !asNumericLiteral[i])
                    UnifyInfer(fn.Parameters[i], argTypes[i]!, map, given.Span);
            // The variadic tail (08 §1.1 rule 1) binds through its element, one argument at a time —
            // an array too, which is one element — or through the array itself
            // where the call spreads one over it, 'count(xs...)'.
            if (variadicAt >= 0 && variadicAt < fn.Parameters.Length && fn.Parameters[variadicAt] is ArrayOf tail)
                for (var i = variadicAt; i < args.Length; i++)
                    if (args[i] is { } element && element is not LambdaExpr && !asNumericLiteral[i])
                        UnifyInfer(Spreads(call, element) ? tail : tail.Element, argTypes[i]!, map, element.Span);
            if (fsym is { Generics.Length: > 0 }) BindThroughFixations(fsym.Generics, map);
            for (var i = 0; i < args.Length; i++)
            {
                if (!asTarget[i]) continue;
                var target = ExpectedParamAt((FnType)Substitute(fn, map), decl, i, false);
                argTypes[i] = CheckExpr(args[i]!, scope, target is not null && !MentionsTypeParam(target) ? target : null);
                UnifyInfer(fn.Parameters[i], argTypes[i]!, map, args[i]!.Span);
            }
            // Untyped numeric literals resolve after concrete arguments (and deferred array/implicit
            // arguments) have bound type parameters, so 'max(0.0, f32)' infers 'float32'.
            for (var i = 0; i < args.Length; i++)
            {
                if (!asNumericLiteral[i]) continue;
                var spread = Spreads(call, args[i]!);
                var target = ExpectedParamAt((FnType)Substitute(fn, map), decl, i, spread);
                var concrete = target is not null && !MentionsTypeParam(target) ? target : null;
                argTypes[i] = CheckExpr(args[i]!, scope, concrete);
                if (concrete is null)
                {
                    if (variadicAt >= 0 && i >= variadicAt && variadicAt < fn.Parameters.Length && fn.Parameters[variadicAt] is ArrayOf varTail)
                        UnifyInfer(spread ? varTail : varTail.Element, argTypes[i]!, map, args[i]!.Span);
                    else if (i < fn.Parameters.Length)
                        UnifyInfer(fn.Parameters[i], argTypes[i]!, map, args[i]!.Span);
                }
            }
            substituted = (FnType)Substitute(fn, map);
            if (_marker is not null)
                for (var i = 0; i < args.Length; i++)
                    if (args[i] is { } marked && ExpectedParamAt(substituted, decl, i, Spreads(call, marked)) is { } inferred)
                        NoteMarkerPosition(marked, inferred);
        }

        // Phase C: lambdas with context; their actual type binds the type arguments still open.
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is not LambdaExpr lambda) continue;
            argTypes[i] = CheckExpr(lambda, scope, ExpectedParamAt(substituted, decl, i, Spreads(call, lambda)));
            if (map is not null && i < fn.Parameters.Length)
                UnifyInfer(Substitute(fn.Parameters[i], map), argTypes[i]!, map, lambda.Span);
        }
        if (map is not null)
        {
            // The position's expected type binds what the arguments left open (an
            // assignment, an argument, a return, a field): 'let xs: int[] = empty();'. After the
            // arguments, never over them — 'UnifyInfer' adds and does not overwrite — so a
            // mismatch stays what it is, the assignment's, and is reported there.
            if (expected is not null && !expected.IsError && inferable.Any(g => !map.ContainsKey(g)))
                UnifyInfer(fn.Return, expected, map, call.Span);

            // An owner's or block's member: its own constraints may name the owner's or block's
            // parameters, which the receiver (or settled open receiver) binds.
            if (OwnerSubstitutionForCall(call, fsym, owningBlock, map) is { } ownerMap)
                foreach (var (param, bound) in ownerMap) map.TryAdd(param, bound);

            var callAnchor = call.Callee is MemberExpr cme ? cme.MemberSpan : call.Callee.Span;
            var toCheck = call.TypeArguments is { Length: > 0 } w && !w.Any(IsPlaceholder) && openReceiver is null
                ? openInBlock
                : inferable;
            CheckInferredConstraints(toCheck, map, callAnchor, fsym?.Generics, call.TypeArguments);
            substituted = (FnType)Substitute(fn, map);

            // A type parameter the inference could not bind is reported HERE. Otherwise it silently
            // becomes 'LyrType.Error' and only the lowering trips over it, with a compiler-internal
            // message at a place where the user merely omitted a type argument.
            //
            // Not reported when an argument was already faulty: the cause is reported then, and a
            // second line about a type argument would be follow-up noise. Nor where the type the
            // position expects is the one already said ('let xs: List<Equatable> = List.new()',
            // LYR-SEM0126 at the type): it would have determined the argument.
            var faulty = argTypes.Any(t => t is not null && ContainsError(t)) || expected is { IsError: true };
            if (missingTypeArgs is { } missingCount && fsym is not null)
            {
                // too few: each one left out is a '_' the inference fills, safe only when every
                // omitted parameter actually resolved via inference
                DiagnosticNote[] notes;
                if (missingCount > 0)
                {
                    var inferableMissing = !faulty
                        && fsym.Generics.Skip(call.TypeArguments!.Length).All(map.ContainsKey);
                    notes =
                    [
                        DiagnosticNote.Suggest(
                            $"its type parameters are {string.Join(", ", fsym.Generics.Select(g => g.Name))}; '_' leaves one to the inference",
                            new Replacement(new Span(lastWrittenTypeArg.File, lastWrittenTypeArg.End, lastWrittenTypeArg.End),
                                string.Concat(Enumerable.Repeat(", _", missingCount)),
                                inferableMissing ? Applicability.Safe : Applicability.NeedsReview)),
                    ];
                }
                else notes = [];
                var writtenSpan = TypeArgsSpan(call.TypeArguments!, callAnchor);
                _de.Report(new Diagnostic("LYR-SEM0026", Severity.Error, writtenSpan,
                    $"generic function '{fsym.Name}' expects {fsym.Generics.Length} type "
                    + $"argument(s), got {call.TypeArguments!.Length}", notes)
                {
                    Labels = GenericParamDeclLabel(fsym.Generics),
                });
            }
            if (!faulty && fsym is not null && _pendingRounds == 0)
                foreach (var generic in fsym.Generics)
                    if (!map.ContainsKey(generic))
                        _de.Report(new Diagnostic("LYR-SEM0060", Severity.Error, callAnchor,
                            $"cannot infer type argument '{generic.Name}' for '{fsym.Name}' — " +
                            "no argument determines it; write it explicitly")
                        {
                            Labels = SingleGenericParamLabel(generic),
                        });
            if (openInBlock.Length > 0)
            {
                if (openInBlock.All(map.ContainsKey))
                    _result.SetOpenBlockArguments(call, openInBlock.ToDictionary<GenericParamSymbol, GenericParamSymbol, LyrType>(p => p, p => map[p], ReferenceEqualityComparer.Instance));
                else if (!faulty)
                    foreach (var open in openInBlock.Where(p => !map.ContainsKey(p)))
                        _de.Report(new Diagnostic("LYR-SEM0060", Severity.Error, callAnchor,
                            $"cannot infer '{open.Name}' for '{fsym!.Name}' — the block's conformance names it and nothing here "
                            + $"determines it; give the call a type to answer: 'let x: … = ….{fsym.Name}(…)'")
                        {
                            Labels = SingleGenericParamLabel(open),
                        });
            }

            // For monomorphization: which instance is meant is settled here and nowhere else. In
            // declaration order, because that is the identity of the instance.
            if (fsym is { Generics.Length: > 0 })
                _result.SetTypeArguments(call, fsym.Generics
                    .Select(g => map.TryGetValue(g, out var bound) ? bound : LyrType.Error)
                    .ToArray());

            // The open receiver, settled: written onto the receiver as the instance it names,
            // where every later reader — the lowering first — finds it as if the list stood there.
            // A parameter nothing determined ('null' and '[]' determine none) is said with the
            // form to write, and the call has no type.
            if (openReceiver is { } settling && call.Callee is MemberExpr through)
            {
                var missing = settling.Params
                    .Where(p => !map.TryGetValue(p, out var got) || Unfixed(got) is not null || ContainsError(got)).ToArray();
                if (missing.Length == 0 && Substitute(settling.Receiver, map) is GenericInstance settledAs)
                    _result.SetType(through.Target, new NonValueType(settledAs.Definition, "type", settledAs));
                else
                {
                    if (!faulty)
                        foreach (var parameter in missing)
                            _de.Report(new Diagnostic("LYR-SEM0060", Severity.Error, through.MemberSpan,
                                $"cannot infer type argument '{parameter.Name}' of '{settling.TypeName}' — neither the "
                                + "type this position expects nor an argument determines it; write it: "
                                + $"'{settling.TypeName}<…>.{through.Member}(…)'")
                            {
                                Labels = SingleGenericParamLabel(parameter),
                            });
                    return LyrType.Error;
                }
            }
        }

        CheckCallArgs(call, substituted, args, argTypes, decl);
        CheckUnsafeCall(call, substituted, decl);
        CheckLibrarySymbol(substituted, decl, call);

        // What this call may throw, in its instance's terms: the exception analysis
        // asks whether it is marked and covered. 'task.await()' throws what the task's type says
        // and, as every wait, 'Cancelled' (10 §2) — the handle's error is a thing of its type.
        var thrownHere = AwaitedTask(call) is { } awaited && CancelledType is { } stopped
            ? ThrownAfter(awaited.Throws is { } failure ? [failure, stopped] : [stopped])
            : substituted.Throws;
        // 'close()' of an Iterator that is Closeable throws what its Error allows:
        // the rule at the declaration (LYR-SEM0174) holds every such type to it, so a
        // generic body that closes the iterator it holds needs no clause for 'Error'.
        if (fsym is not null && _closeable is not null && _coreIterator is not null && fsym.Name == "close"
            && ReferenceEquals(_closeable.Members.LookupLocal("close"), fsym)
            && call.Callee is MemberExpr { Target: var closedExpr } && _result.TypeOf(closedExpr) is { } closedType
            && !closedType.IsError && Satisfies(closedType, _coreIterator, new NamedRef(_coreIterator))
            && FnSym(_coreIterator, "next") is { } nextOfClosed)
            thrownHere = ((FnType)Substitute(FnTypeOf(nextOfClosed), WithSelf(EmptySubst, _coreIterator, closedType))).Throws;
        if (thrownHere.Length > 0) _result.RecordCallThrows(call, thrownHere);

        // If the receiver was optional the result is too, collapsed, because optionals do not nest.
        return optionalCall ? Optionalized(substituted.Return) : substituted.Return;
    }

    /// <summary>The task a call awaits — <c>t.await()</c> on a <c>Task</c> of std.task — or null.</summary>
    private GenericInstance? AwaitedTask(CallExpr call) =>
        _task is not null && call.Callee is MemberExpr { Member: "await", IsOptional: false } member
        && _result.TypeOf(member.Target) is GenericInstance handle && ReferenceEquals(handle.Definition, _task)
            ? handle : null;

    /// <summary>
    /// The declared type of parameter <paramref name="i"/>, but only when it names no type parameter
    /// that is still open.
    ///
    /// <para>An expectation is a statement about which instance is meant. A type still holding a
    /// <c>T</c> makes no such statement — it is the question the inference answers from the argument
    /// — and passing it down would answer that question with itself.</para>
    /// </summary>
    private static LyrType? ConcreteExpectation(FnType fn, FunctionDecl? decl, int i, bool spread) =>
        ExpectedParamAt(fn, decl, i, spread) is { } t && !MentionsTypeParam(t) ? t : null;

    /// <summary>Is this an argument the call spreads, <c>f(xs...)</c>?</summary>
    private static bool Spreads(CallExpr call, Expr argument) =>
        call.Spreads is { } spreads && Array.Exists(spreads, s => ReferenceEquals(s.Argument, argument));

    /// <summary>Does this type still carry a type parameter anywhere inside it?</summary>
    internal static bool MentionsTypeParam(LyrType type) => type switch
    {
        TypeParamType => true,
        AssocOf a => MentionsTypeParam(a.Base),
        Optional o => MentionsTypeParam(o.Inner),
        ArrayOf a => MentionsTypeParam(a.Element),
        SliceOf s => MentionsTypeParam(s.Element),
        InlineArrayOf ia => MentionsTypeParam(ia.Element),
        CoroutineOf c => MentionsTypeParam(c.Yield) || MentionsTypeParam(c.Result),
        ThrownSet set => set.Members.Any(MentionsTypeParam),
        TupleOf t => t.Elements.Any(MentionsTypeParam),
        GenericInstance g => g.Arguments.Any(MentionsTypeParam),
        FnType f => f.Parameters.Any(MentionsTypeParam) || MentionsTypeParam(f.Return) || f.Throws.Any(MentionsTypeParam),
        _ => false,
    };

    /// <param name="spread">Whether the argument at <paramref name="i"/> is the one the call
    /// spreads, <c>f(xs...)</c>.</param>
    private static LyrType? ExpectedParamAt(FnType fn, FunctionDecl? decl, int i, bool spread)
    {
        var ps = decl?.Parameters;
        var variadic = ps is { Length: > 0 } && ps[^1].IsParams;
        var fixedCount = variadic ? ps!.Length - 1 : fn.Parameters.Length;
        if (i < fixedCount && i < fn.Parameters.Length) return fn.Parameters[i];
        // The variadic position expects the ELEMENT — that is what names an enum variant's
        // instance in 'f(Opt.Some(1))', and what makes an array literal there one element, an
        // array (the call says which, not the argument's shape). A spread
        // argument is the parameter's array.
        if (variadic && fn.Parameters[^1] is ArrayOf elem) return spread ? elem : elem.Element;
        return null;
    }

    /// <param name="args">In parameter order (<see cref="ArrangeArguments"/>); a <c>null</c> is a
    /// parameter the call leaves to its default.</param>
    private void CheckCallArgs(CallExpr call, FnType fn, Expr?[] args, LyrType?[] argTypes, FunctionDecl? decl)
    {
        var ps = decl?.Parameters;
        var variadic = ps is { Length: > 0 } && ps[^1].IsParams;
        var fixedCount = variadic ? ps!.Length - 1 : ps?.Length ?? fn.Parameters.Length;
        var minRequired = ps is null ? fn.Parameters.Length : ps.Take(fixedCount).Count(p => p.Default is null);
        var given = args.Count(a => a is not null);
        // a C function's '...': any number more, each of a type that crosses
        var cVariadic = decl is { CVariadic: not null, Extern.Abi: "C" };

        // What the call leaves out: by name when it names any argument — then a hole is a
        // parameter, and the parameter is what to say — by count otherwise, as a positional
        // call sees it.
        if (call.ArgumentNames is not null && ps is not null)
        {
            for (var i = 0; i < fixedCount && i < args.Length; i++)
                if (args[i] is null && ps[i].Default is null)
                    _de.Report("LYR-SEM0014", Severity.Error, call.Span,
                        $"call gives no argument for '{ps[i].Name}', which has no default");
        }
        else if (given < minRequired || (!variadic && !cVariadic && given > fn.Parameters.Length))
        {
            // the one of that count this module may not call, where the call names one
            var calleeName = call.Callee switch { MemberExpr m => m.Member, IdentifierExpr i => i.Name, _ => null };
            var hidden = calleeName is not null ? HiddenOverload(call, calleeName, given) : null;
            _de.Report("LYR-SEM0014", Severity.Error, call.Span,
                $"call expects {(variadic || cVariadic ? $"at least {minRequired}" :minRequired == fn.Parameters.Length ? minRequired.ToString() : $"{minRequired}–{fn.Parameters.Length}")} argument(s), got {given}",
                hidden is { } note ? [note] : []);
        }

        // 'f(xs...)' (08 §1.1 rule 1): the argument is the REST — one, at a
        // variadic parameter, alone there, and that parameter's array. Said once where it is
        // not, on the dots; a spread argument that does not fit is then checked as nothing.
        var spreads = call.Spreads ?? [];
        var spreadAt = spreads.Length == 1 ? Array.FindIndex(args, a => ReferenceEquals(a, spreads[0].Argument)) : -1;
        var spreadFits = spreadAt >= 0 && variadic && spreadAt == fixedCount && args.Length == fixedCount + 1
            && fn.Parameters[^1] is ArrayOf;
        if (spreads.Length > 1)
            _de.Report("LYR-SEM0166", Severity.Error, spreads[1].Dots,
                "a call spreads one array, the rest of its arguments — this is a second");
        else if (spreads.Length == 1 && !spreadFits)
            _de.Report("LYR-SEM0166", Severity.Error, spreads[0].Dots,
                !variadic
                    ? $"'...' spreads an array over a variadic parameter, and {CalleeText(call, decl)} has none"
                    : spreadAt >= 0 && spreadAt < fixedCount
                        ? $"'...' spreads an array over the variadic parameter '{ps![^1].Name}', and this argument goes to '{ps[spreadAt].Name}'"
                        : $"a spread is the whole rest — '{ps![^1].Name}' takes the array as its own, and no other argument beside it");

        for (var i = 0; i < args.Length && i < fixedCount && i < fn.Parameters.Length; i++)
        {
            if (args[i] is not { } a || Spreads(call, a)) continue;
            // A place parameter's argument is marked (03 §2.3a); a value parameter's mark was
            // refused where it was checked.
            if (!fn.PlaceAt(i))
            {
                // a C function's 'CStr' — or '?CStr' — takes a 'string' as its bytes, for the call
                if ((decl?.Extern is { Abi: "C" } || fn.IsC) && argTypes[i] is PrimitiveType { Kind: PrimitiveKind.String }
                    && (fn.Parameters[i] is Optional { Inner: var inner } ? inner : fn.Parameters[i]) is NamedRef cstr
                    && IsFfiType(cstr.Symbol, "CStr"))
                {
                    _result.MarkCStrArgument(a);
                    continue;
                }
                var p = ps is not null && i < ps.Length ? ps[i] : null;
                CheckAssignable(a, argTypes[i]!, fn.Parameters[i], a.Span, p?.Name, p?.Type.Span);
                continue;
            }
            if (a is not UnaryExpr { Operator: UnaryOp.Place })
            {
                _de.Report("LYR-SEM0157", Severity.Error, a.Span,
                    $"parameter {(ps is not null ? $"'{ps[i].Name}'" : (i + 1).ToString())} takes a place: hand it one with '&', "
                    + "so the call shows what it may write");
                continue;
            }
            // Nothing widens and nothing is wrapped: the callee writes the parameter's type into
            // the caller's place.
            if (!argTypes[i]!.IsError && !fn.Parameters[i].IsError && !LyrType.Equal(argTypes[i]!, fn.Parameters[i]))
                _de.Report("LYR-SEM0229", Severity.Error, a.Span,
                    $"a place of '{TypeFacts.Display(argTypes[i]!)}' is no place of '{TypeFacts.Display(fn.Parameters[i])}' — "
                    + "a place parameter takes its type exactly, nothing widens into it");
        }

        if (variadic && fn.Parameters[^1] is ArrayOf elem)
        {
            var vp = ps is { Length: > 0 } ? ps[^1] : null;
            for (var i = fixedCount; i < args.Length; i++)
            {
                if (args[i] is not { } a) continue;
                if (Spreads(call, a))
                {
                    if (!spreadFits) continue;
                    CheckAssignable(a, argTypes[i]!, fn.Parameters[^1], a.Span, vp?.Name, vp?.Type.Span);
                    _result.MarkSpread(a);
                    continue;
                }
                // One argument is one element. An array of the parameter's own type was handed
                // on as the rest — who writes that is told what does it.
                if (argTypes[i] is { IsError: false } handed && LyrType.Equal(handed, fn.Parameters[^1])
                    && !IsAssignable(a, handed, elem.Element))
                {
                    _de.Report("LYR-SEM0001", Severity.Error, a.Span,
                        $"'{TypeFacts.Display(handed)}' is one argument here, and '{ps![^1].Name}' takes values of "
                        + $"'{TypeFacts.Display(elem.Element)}'",
                        DiagnosticNote.Help("to hand the array on as the rest, spread it: write '...' behind the argument"));
                    continue;
                }
                CheckAssignable(a, argTypes[i]!, elem.Element, a.Span, vp?.Name, vp?.Type.Span);
            }
        }

        // C's variadic arguments: what crosses as a parameter crosses here, a string as its bytes
        // as into a 'CStr'; C promotes the small ones, the emitter with it.
        if (cVariadic)
            for (var i = fixedCount; i < args.Length; i++)
            {
                if (args[i] is not { } a || Spreads(call, a) || argTypes[i] is not { IsError: false } handed) continue;
                if (handed is PrimitiveType { Kind: PrimitiveKind.String })
                {
                    _result.MarkCStrArgument(a);
                    continue;
                }
                if (CFault(handed, CSite.Parameter) is { } fault)
                    _de.Report("LYR-SEM0099", Severity.Error, a.Span,
                        $"a '{TypeFacts.Display(handed)}' does not cross into C among the variadic arguments of "
                        + $"{CalleeText(call, decl)} — {fault}");
            }
    }

    /// <summary>The callee as a message names it.</summary>
    private static string CalleeText(CallExpr call, FunctionDecl? decl) => decl is not null
        ? $"'{decl.Name}'"
        : call.Callee is IdentifierExpr { Name: var name } ? $"'{name}', a function value," : "a function value";

    /// <summary>
    /// The arguments of a call in PARAMETER order: the positional ones
    /// first, in their order, then each named one where its name says. A name decides nothing
    /// about WHICH function is called — the count does — and names every parameter but a
    /// <c>params</c> tail; a positional argument after a named one, a name given twice or for a
    /// parameter already set, and a name no parameter has are refused (<c>LYR-SEM0119</c>). The
    /// arrangement is recorded for the lowering, which materializes a hole from its default.
    /// </summary>
    private Expr?[] ArrangeArguments(CallExpr call, FunctionDecl? decl)
    {
        if (call.ArgumentNames is not { } names) return call.Arguments;
        if (decl is null)
        {
            _de.Report("LYR-SEM0119", Severity.Error, call.Span,
                "a named argument needs a declared function to name a parameter of — a function value has none");
            return call.Arguments;
        }

        var parameters = decl.Parameters;
        var variadic = parameters.Length > 0 && parameters[^1].IsParams;
        var fixedCount = variadic ? parameters.Length - 1 : parameters.Length;
        var arranged = new List<Expr?>(new Expr?[fixedCount]);
        var positional = 0;
        var namedSeen = false;
        for (var i = 0; i < call.Arguments.Length; i++)
        {
            var argument = call.Arguments[i];
            if (i >= names.Length || names[i] is not { } name)
            {
                if (namedSeen && argument is LambdaExpr { Form: LambdaForm.Trailing })
                {
                    _de.Report("LYR-SEM0119", Severity.Error, argument.Span,
                        "a trailing block is a positional argument, and it stands after a named one — the named ones "
                        + "come last: hand the block over by its parameter's name, or the others by position");
                    // By its position it would take a place a name has filled. It is the last
                    // argument, so the first parameter still free is nobody else's: there it is
                    // checked as what it most likely is, and the one message stays the one.
                    var free = arranged.FindIndex(a => a is null);
                    if (free >= 0) arranged[free] = argument;
                    else arranged.Add(argument);
                    continue;
                }
                if (namedSeen)
                    _de.Report("LYR-SEM0119", Severity.Error, argument.Span,
                        "a positional argument after a named one — the named ones come last");
                if (positional < fixedCount) arranged[positional] = argument;
                else arranged.Add(argument);
                positional++;
                continue;
            }

            namedSeen = true;
            var index = Array.FindIndex(parameters, p => p.Name == name);
            if (index < 0)
            {
                _de.Report("LYR-SEM0119", Severity.Error, argument.Span,
                    $"'{decl.Name}' has no parameter '{name}' — its parameters are "
                    + string.Join(", ", parameters.Select(p => $"'{p.Name}'")));
                continue;
            }
            if (variadic && index == parameters.Length - 1)
            {
                _de.Report("LYR-SEM0119", Severity.Error, argument.Span,
                    $"'{name}' is the {(parameters[^1].IsEllipsis ? "variadic" : "'params'")} parameter, which takes the rest and is not named");
                continue;
            }
            if (arranged[index] is not null)
            {
                _de.Report("LYR-SEM0119", Severity.Error, argument.Span,
                    index < positional
                        ? $"'{name}' is already set by the argument at position {index + 1}"
                        : $"'{name}' is given twice");
                continue;
            }
            arranged[index] = argument;
        }

        var result = arranged.ToArray();
        _result.SetArrangedArguments(call, result);
        return result;
    }

    /// <summary>The node and everything under it, in tree order.</summary>
    private static IEnumerable<Node> Descendants(Node node)
    {
        yield return node;
        foreach (var child in AstChildren.Of(node))
            foreach (var below in Descendants(child)) yield return below;
    }

    private static (int Min, int Max) ArityOf(FunctionSymbol fn)
    {
        if (fn.Declaration is not FunctionDecl decl) return (0, int.MaxValue);
        var variadic = decl.Parameters.Length > 0 && decl.Parameters[^1].IsParams;
        var fixedCount = variadic ? decl.Parameters.Length - 1 : decl.Parameters.Length;
        var min = decl.Parameters.Take(fixedCount).Count(p => p.Default is null);
        return (min, variadic ? int.MaxValue : fixedCount);
    }

    private static bool Takes(FunctionSymbol fn, int count)
    {
        var (min, max) = ArityOf(fn);
        return count >= min && count <= max;
    }

    private static string DisplayArity(FunctionSymbol fn)
    {
        var (min, max) = ArityOf(fn);
        return max == int.MaxValue ? $"{min} or more" : min == max ? $"{min}" : $"{min}–{max}";
    }

    /// <param name="expected">Needed for an enum variant without written type arguments only;
    /// without effect otherwise.</param>
    private LyrType CheckMember(MemberExpr mem, SymbolTable scope, LyrType? expected = null)
    {
        // A chain of members goes through CheckTarget, past the bound; it ends where the stack ends.
        if (!StackGuard.HasRoom()) throw new NestingTooDeep(mem.Span);
        // CheckTarget rather than CheckExpr: a type or module name is allowed here.
        var targetType = _typedReceiver.Contains(mem) ? _result.TypeOf(mem.Target) : CheckTarget(mem.Target, scope);

        // An operator that already resolved its target says so here; see _operatorTarget. The
        // receiver is still checked above, because it is the operand and has to be typed.
        if (_operatorTarget.TryGetValue(mem, out var chosen))
            return targetType.IsError ? LyrType.Error : BindMember(mem, chosen);

        // Whether the receiver NAMES something or produces a value is what CheckTarget has just
        // decided: a NonValueType is a name, everything else is a value. Asking the reference table
        // instead is a second answer to that question and the weaker one — the table knows that
        // 'Point { … }' mentions Point, not that it BUILDS one, and would dispatch the member as if
        // the type itself stood there.
        //
        // An unresolvable import gives an error type and falls through: InstanceMemberOf has no case
        // for it and the IsError check below returns without a second diagnostic.
        // 'Self.A' in a default set in place for a conformer: the conformer's static,
        // not the type parameter's constraint
        if (targetType is NonValueType { Symbol: GenericParamSymbol selfParam } && _selfAs is { } boundSelf && ReferenceEquals(boundSelf.Param, selfParam))
            targetType = boundSelf.Type switch
            {
                NamedRef nr => new NonValueType(nr.Symbol, "type"),
                GenericInstance gi => new NonValueType(gi.Definition, "type", gi),
                _ => targetType,
            };
        switch (targetType)
        {
            case NonValueType { Symbol: TypeSymbol ts } named:
            {
                // A generic type named without its arguments and CALLED through: the call binds them, the
                // type the position expects first, so the member is typed in the parameters still open and
                // the receiver is remembered for it. An enum takes this way as a struct does: the call
                // writes the instance onto the receiver, where the lowering reads it.
                var memberAt = mem.MemberSpan.File.IsValid ? mem.MemberSpan : mem.Span;
                if (named.Instance is null && ts.Generics.Length > 0 && _calleePosition.Contains(mem)
                    && OpenMember(ts, mem.Member, memberAt) is { } openMember)
                {
                    _openReceivers[mem] = (openMember.Params, openMember.Receiver, ts.Name);
                    return BindMember(mem, (openMember.Type, openMember.Symbol));
                }
                var namedInstance = named.Instance ?? ExpectedInstance(expected, ts);
                var namedMember = MemberOfType(ts, mem.Member, memberAt, namedInstance);
                // A constant of the instance the position asks for ('let z: Opt<int> = Opt.zero;'):
                // there is one per instance, and the lowering finds it through the receiver.
                if (named.Instance is null && namedInstance is not null && namedMember.Item2 is GlobalSymbol)
                    _result.SetType(mem.Target, new NonValueType(ts, "type", namedInstance));
                return BindMember(mem, namedMember);
            }

            case NonValueType { Symbol: ModuleSymbol mod }:
                var moduleMember = MemberOfModule(mod, mem.Member, mem.MemberSpan.File.IsValid ? mem.MemberSpan : mem.Span);
                // The qualified twin of the identifier rule (§8.1): a generic function is not a
                // value, and only callee position — marked by CheckTargetOfCall — may hold its
                // unsubstituted name.
                if (moduleMember is (_, FunctionSymbol { Generics.Length: > 0 } qualifiedGeneric)
                    && !_calleePosition.Contains(mem))
                    moduleMember = (Report(mem.Span, "LYR-SEM0052",
                        $"generic function '{qualifiedGeneric.Name}' is not a value — a function "
                        + "value is monomorphic; call it, or write a lambda that calls it"),
                        qualifiedGeneric);
                return BindMember(mem, moduleMember);

            // 'T.parse(s)': a static member through the constraint.
            case NonValueType { Symbol: GenericParamSymbol gp }:
                return BindMember(mem, StaticMemberOfTypeParam(gp, mem.Member, mem.MemberSpan.File.IsValid ? mem.MemberSpan : mem.Span, mem));
        }

        var baseType = mem.IsOptional && targetType is Optional opt ? opt.Inner : targetType;

        // 'length()' on T[] is built in rather than a library method (the length and
        // the index are the primitives), and it is a CALL, with parentheses like every length.
        // Without them the name is refused rather than read as a field: the two forms
        // would otherwise mean one thing, and 'xs.length' read like a field of the array.
        // An element of a tuple, by position or by the label its type gives it.
        if (baseType is TupleOf tuple)
        {
            var at = tuple.Labels is { } labels ? Array.IndexOf(labels, mem.Member) : -1;
            if (at < 0 && int.TryParse(mem.Member, out var position) && mem.Member.All(char.IsAsciiDigit)) at = position;
            if (at < 0 || at >= tuple.Elements.Length)
            {
                // A member a block on the tuple shape adds comes before the refusal.
                if (at < 0 && ConstructorMember(baseType, mem, mem.Span) is { } added)
                    return mem.IsOptional ? Optionalized(added) : added;
                return Report(mem.MemberSpan, "LYR-SEM0012",
                    $"'{TypeFacts.Display(baseType)}' has no element '{mem.Member}' — the elements are '.0' to '.{tuple.Elements.Length - 1}'"
                    + (tuple.Labels is not null ? " and their labels" : ""));
            }
            return mem.IsOptional ? Optionalized(tuple.Elements[at]) : tuple.Elements[at];
        }

        if (baseType is ArrayOf or SliceOf or InlineArrayOf or StringViewType && mem.Member == "length")
        {
            if (_calleePosition.Contains(mem)) return new FnType([], LyrType.Int);
            return Report(mem.MemberSpan, "LYR-SEM0012", "'length' is called: write 'length()'");
        }

        // A coroutine's members are built in: 'next()' pulls — '?Y', the value it yielded
        // or null once the body ended; 'bool' for a coroutine that yields nothing — and a yielded
        // null of a 'Coroutine<?T>' is told apart from the end, '??T'; 'result()' is
        // what the body returned, '?R', null until it ended; 'isDone()' asks without pulling.
        if (baseType is CoroutineOf co && mem.Member == "next")
        {
            // A PULL, so a throw site. 'next()' is lenient about EXHAUSTION — it answers null for
            // a finished coroutine — and says nothing about an exception from the body, which
            // passes straight through it.
            if (co.Throws.Length > 0 && _calleePosition.Contains(mem)) _result.MarkThrowingPull(mem, co.Throws);
            return new FnType([],
                TypeFacts.IsVoid(co.Yield) ? LyrType.Bool : new Optional(co.Yield));
        }
        if (baseType is CoroutineOf finished && mem.Member == "result")
        {
            if (TypeFacts.IsVoid(finished.Result))
                return Report(mem.MemberSpan, "LYR-SEM0012",
                    $"'{TypeFacts.Display(baseType)}' returns nothing, so it has no 'result()' — "
                    + "a coroutine that returns a value says what in its type, 'Coroutine<Y, R>'");
            return new FnType([], new Optional(finished.Result));
        }
        if (baseType is CoroutineOf && mem.Member == "isDone")
            return new FnType([], LyrType.Bool);
        // 'close()' unwinds a suspended coroutine: its yield throws 'Cancelled', its
        // defers run. What escapes the body besides that comes out here — the coroutine's own set,
        // so 'close()' throws what a pull throws, smaller than Closeable's 'Error'.
        if (baseType is CoroutineOf closing && mem.Member == "close" && _cancelled is not null)
        {
            if (closing.Throws.Length > 0 && _calleePosition.Contains(mem)) _result.MarkThrowingPull(mem, closing.Throws);
            return new FnType([], LyrType.Void);
        }

        // What a clause's binding tells of its record (06 §4), where
        // its type has no member of the name — asked muted first: built in, as a coroutine's
        // 'next()' is.
        if (mem.Member is "suppressed" or "backtrace" && AskedBinding(mem) is { } held)
        {
            bool own;
            using (_de.Mute()) own = InstanceMemberOf(baseType, mem, mem.Span) is { IsError: false };
            if (!own) return RecordQuery(mem, held);
        }
        var instMemberAt = mem.MemberSpan.File.IsValid ? mem.MemberSpan : mem.Span;
        if (InstanceMemberOf(baseType, mem, instMemberAt) is { } mt)
            return mem.IsOptional ? Optionalized(mt) : mt;
        // A coroutine's members beside its built-in ones come from the blanket blocks its
        // conformances admit — 'iter()' of every iterator.
        if (baseType is CoroutineOf && BlanketMember(baseType, mem.Member, instMemberAt) is { } blanket)
            return BindMember(mem, blanket);
        if (targetType.IsError) return LyrType.Error;
        string? unimported = null;
        var hiddenHere = TypeFacts.SymbolOf(targetType) is { } owner ? HiddenCandidate(owner, mem.Member, out unimported) : null;
        _de.Report("LYR-SEM0012", Severity.Error, instMemberAt, $"'{TypeFacts.Display(targetType)}' has no member '{mem.Member}'",
            [.. new[] { hiddenHere ?? HiddenBlockMember(baseType, mem.Member), ImportNote(unimported) }.OfType<DiagnosticNote>()]);
        return LyrType.Error;
    }

    /// <summary>
    /// A member named without a call. Of several functions of the name the position's function
    /// type chooses, as for a bare name; the receiver decides what can be reached at all: the
    /// statics through a type, the methods through a value. A coroutine's built-in members have no
    /// symbol and are methods all the same, and what a pull throws is in the value's type.
    /// </summary>
    private LyrType CheckMemberValue(MemberExpr mem, LyrType type, SymbolTable scope, LyrType? expected)
    {
        if (_result.RefOf(mem) is FunctionSymbol named)
        {
            var throughType = ReceiverTypeOf(mem) is NonValueType { Symbol: TypeSymbol };
            var throughModule = ReceiverTypeOf(mem) is NonValueType { Symbol: ModuleSymbol };
            var set = OverloadCandidates(mem, scope).Select(c => c.Fn)
                .Where(f => throughModule || f.IsStatic == throughType).ToArray();
            if (set.Length > 1)
            {
                if (ChooseByExpected(mem.Span, mem.Member, set, f => OverloadTypeOf(f, mem), expected) is not { } chosen)
                    return LyrType.Error;
                _result.BindRef(mem, chosen);
                named = chosen;
                type = OverloadTypeOf(chosen, mem);
                if (mem.IsOptional) type = Optionalized(type);
            }
            return CheckMethodValue(mem, named, type, scope);
        }
        if (ReceiverTypeOf(mem) is CoroutineOf coroutine
            && (mem.IsOptional && type is Optional inner ? inner.Inner : type) is FnType builtin)
        {
            var signature = mem.Member is "next" or "close" && coroutine.Throws.Length > 0
                ? builtin with { Throws = coroutine.Throws }
                : builtin;
            BindReceiver(mem, coroutine, signature, spreadsLast: false, scope);
            return mem.IsOptional ? Optionalized(signature) : signature;
        }
        return type;
    }

    /// <summary>
    /// A method named without a call. A function value is monomorphic (03 §9.4), so a generic
    /// method is no value, nor is a block's member with a parameter only a call binds: nothing
    /// here says what stands for it (<c>LYR-SEM0052</c>).
    /// <para>Any other instance method is a closure bound to its receiver (03 §8.4), and that
    /// closure is written here as the lambda it is: the receiver held in a local, the body the
    /// call. What runs is decided as a call decides it, per instance of a generic body: a type's
    /// own member, a block's, an interface's slot or default.</para>
    /// </summary>
    private LyrType CheckMethodValue(MemberExpr mem, FunctionSymbol method, LyrType type, SymbolTable scope)
    {
        var receiver = _result.TypeOf(mem.Target);
        if (receiver is NonValueType { Symbol: ModuleSymbol }) return type;
        if (method.Generics.Length > 0)
            return Report(mem.Span, "LYR-SEM0052",
                $"generic method '{method.Name}' is not a value — a function value is monomorphic; "
                + "call it, or write a lambda that calls it");
        if (receiver is NonValueType || method.IsStatic) return type;
        if (mem.IsOptional && receiver is Optional held) receiver = held.Inner;
        if (_comp.Extensions.BlockOf(method) is { Generics.Length: > 0 } block
            && BlockSubstitution(block, receiver, open: true) is { } bound
            && OpenParametersOf(block).Any(open => !bound.ContainsKey(open)))
            return Report(mem.Span, "LYR-SEM0052",
                $"'{method.Name}' is not a value — a parameter of its block is bound by a call, and a function "
                + "value is monomorphic; call it, or write a lambda that calls it");
        if (method.Declaration is not FunctionDecl { IsInline: false } declaration
            || (mem.IsOptional && type is Optional inner ? inner.Inner : type) is not FnType signature)
            return type;

        BindReceiver(mem, receiver, signature, spreadsLast: declaration.Parameters is [.., { IsParams: true }], scope);
        return type;
    }

    /// <summary>The closure over a receiver, written as the lambda it is: the receiver held in a
    /// local, the body the call.</summary>
    private void BindReceiver(MemberExpr mem, LyrType receiver, FnType signature, bool spreadsLast, SymbolTable scope)
    {
        var span = mem.Span;
        var holder = new LocalSymbol("$receiver", receiver, false, null);
        var holding = new SymbolTable(scope);
        holding.TryDeclare(holder);
        var parameters = new LambdaParam[signature.Parameters.Length];
        var arguments = new Expr[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            parameters[i] = new LambdaParam($"$p{i}", null, span) { NameSpan = span, IsPlace = signature.PlaceAt(i) };
            Expr argument = new IdentifierExpr(parameters[i].Name, span);
            arguments[i] = parameters[i].IsPlace ? new UnaryExpr(UnaryOp.Place, argument, span) : argument;
        }
        var call = new CallExpr(new MemberExpr(new IdentifierExpr(holder.Name, span), mem.Member, IsOptional: false, span) { MemberSpan = default },
            arguments, span)
        {
            // the rest is one array in the value's type, and handed on as it stands
            Spreads = spreadsLast ? [(arguments[^1], span)] : null,
        };
        var lambda = new LambdaExpr(parameters, null, signature.Throws.Length > 0 ? new TryExpr(call, span) { KeywordSpan = span } : call, span);
        CheckExpr(lambda, holding, signature);
        _result.SetMethodValue(mem, lambda, holder);
    }

    /// <summary>The clause binding this member is asked of, in its clause and not in a lambda there
    /// (06 §4) — null for any other receiver, and without std.core's two types.</summary>
    private LocalSymbol? AskedBinding(MemberExpr mem) =>
        mem.Target is IdentifierExpr && _result.RefOf(mem.Target) is LocalSymbol held && _askable.Contains(held)
        && _error is not null && _backtrace is not null
            ? held
            : null;

    /// <summary>
    /// <c>e.suppressed()</c> and <c>e.backtrace()</c> on a clause's binding (06 §4): the record
    /// lives as long as the clause, so the binding itself answers, and a value stored elsewhere
    /// does not. <c>Error[]</c>, in the order the errors were suppressed; <c>?Backtrace</c>, null
    /// where the profile kept no trace.
    /// </summary>
    private LyrType RecordQuery(MemberExpr mem, LocalSymbol held)
    {
        if (!_calleePosition.Contains(mem))
            return Report(mem.MemberSpan, "LYR-SEM0012", $"'{mem.Member}' is called: write '{mem.Member}()'");
        _result.MarkRecordQuery(mem, held);
        return new FnType([], mem.Member == "suppressed" ? new ArrayOf(new NamedRef(_error!)) : new Optional(new NamedRef(_backtrace!)));
    }

    /// <summary>The sentence a refusal of <c>suppressed</c> or <c>backtrace</c> on an error adds: the
    /// two are the binding's, not the value's.</summary>
    private string RecordNote(string member, TypeSymbol ts) =>
        member is "suppressed" or "backtrace" && _backtrace is not null && IsThrowable(new NamedRef(ts))
            ? " — what was suppressed into an error and where it was thrown are told by a clause's binding, "
              + "in the clause itself, not by an error stored, passed or captured"
            : "";

    /// <summary>
    /// <c>T</c> becomes <c>?T</c>, while <c>?T</c> stays <c>?T</c>.
    ///
    /// <para>Optionals do not nest; the lowering reports <c>??T</c> as <c>LYR-ICE0002</c>. Without the
    /// collapse, <c>b?.v</c> on a field of type <c>?int</c> would be a <c>??int</c>, and the error
    /// would arrive as "cannot assign '?int' to 'int'" one level too late.</para>
    /// </summary>
    private static LyrType Optionalized(LyrType t) => t is Optional ? t : new Optional(t);

    // Instance members over the three "object" types: a concrete one (NamedRef), a generic instance,
    // where the member type has T substituted by the argument, or a type parameter, whose members
    // come from its constraints.
    private LyrType? InstanceMemberOf(LyrType baseType, MemberExpr mem, Span span)
    {
        _memberReceiver = baseType;
        switch (baseType)
        {
            case NamedRef nr when nr.Symbol.Kind == TypeSymbolKind.Interface:
            {
                var (ifaceMemberType, ifaceMemberSym) = InstanceMember(nr.Symbol, mem.Member, span);
                if (ifaceMemberSym is not null) _result.BindRef(mem, ifaceMemberSym);
                var asValue = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
                foreach (var part in Conformance.WithParents(nr.Symbol, _binding))
                    if (part.SelfParam is { } selfOfPart) asValue[selfOfPart] = nr;
                return Substitute(ifaceMemberType, asValue);
            }
            case NamedRef nr:
                return BindMember(mem, InstanceMember(nr.Symbol, mem.Member, span));
            case GenericInstance gi:
                var (t, s) = InstanceMember(gi.Definition, mem.Member, span);
                if (s is not null) _result.BindRef(mem, s);
                // A value of an interface with its associated types fixed: 'Self' is the
                // value — its own interface's and a parent's — so 'Self.Item' reads the fixation.
                if (gi.Definition.Kind == TypeSymbolKind.Interface && gi.Fixations is { Length: > 0 })
                {
                    var asValue = SubstMap(gi);
                    foreach (var part in Conformance.WithParents(gi.Definition, _binding))
                        if (part.SelfParam is { } selfOfPart) asValue[selfOfPart] = gi;
                    return Substitute(t, asValue);
                }
                return Substitute(t, SubstMap(gi));
            case TypeParamType tp:
                return BindMember(mem, MemberOfTypeParam(tp.Param, mem.Member, span, mem));
            case AssocOf assoc:
                return BindMember(mem, MemberOfAssoc(assoc, mem.Member, span));
            // A string reaches the members written once on its view: where its own
            // blocks give no member of the name, 's.m()' is the view's, on a view of all of it.
            case PrimitiveType { Kind: PrimitiveKind.String } text
                when BuiltinSymbol(text) is { } textSymbol && _stringView is { } ofText
                     && !BlocksGive(textSymbol, mem.Member) && BlocksGive(ofText, mem.Member):
                return BindMember(mem, InstanceMember(ofText, mem.Member, span));
            case PrimitiveType p when BuiltinSymbol(p) is { } bs: // extensions on builtins, such as string.shout()
                return BindMember(mem, InstanceMember(bs, mem.Member, span));
            case StringViewType when _stringView is { } view: // std.core's blocks on the view
                return BindMember(mem, InstanceMember(view, mem.Member, span));
            case ArrayOf or SliceOf or InlineArrayOf or Optional or TupleOf or FnType or CoroutineOf:
                return ConstructorMember(baseType, mem, span);
            default:
                return null;
        }
    }

    /// <summary>A member a block on a built-in constructor adds: the block whose
    /// target matches the receiver's shape and whose constraints hold — 'extend&lt;T&gt; T[]',
    /// 'extend&lt;T :: [Display]&gt; ?T', 'extend&lt;T&gt; Slice&lt;T&gt;'.</summary>
    private LyrType? ConstructorMember(LyrType receiver, MemberExpr mem, Span span)
    {
        ExtensionBlock? shapeOnly = null; // the shape matched, the constraints did not

        // An inline array. 'isEmpty()' and 'toArray()' it has
        // wherever it lies, beside 'length()' — built in, no block gives them. A view's members
        // it has where a view of it can be taken: in the heap (§5.3 rule 4), called on a view of
        // all of it, as an array has them. In a frame no view of it exists; the member is
        // refused where it is called, with the way out — a copy.
        if (receiver is InlineArrayOf inline)
        {
            if (mem.Member is "isEmpty" or "toArray")
            {
                if (!_calleePosition.Contains(mem))
                    return Report(mem.MemberSpan, "LYR-SEM0012", $"'{mem.Member}' is called: write '{mem.Member}()'");
                return mem.Member == "isEmpty" ? new FnType([], LyrType.Bool) : new FnType([], new ArrayOf(inline.Element));
            }
            // Its own blocks before a view's: 'equals' and 'hash' of the length are the
            // array's wherever it lies, and a view's 'equals' would ask for a view it may not have.
            if (ShapeBlockMember(receiver, mem, span, ref shapeOnly) is { } own) return own;
            if (ShapeBlockMember(new SliceOf(inline.Element), mem, span, ref shapeOnly) is { } ofView)
            {
                if (IsHeapResident(mem.Target)) return ofView;
                _de.Report("LYR-SEM0115", Severity.Error, mem.MemberSpan,
                    $"'{mem.Member}' is a member of a view, and this inline array lies in a frame rather than the heap",
                    DiagnosticNote.Help($"copy it first: '{_comp.TextOf(mem.Target.Span)}.toArray().{mem.Member}(…)'"));
                return LyrType.Error;
            }
        }

        if (ShapeBlockMember(receiver, mem, span, ref shapeOnly) is { } direct) return direct;
        // An array gives a view of itself (03 §5.2 rule 4): the members written
        // once on 'Slice<T>' reach it after its own blocks' — the lowering passes the whole view.
        if (receiver is ArrayOf whole && ShapeBlockMember(new SliceOf(whole.Element), mem, span, ref shapeOnly) is { } viewed)
            return viewed;
        // A block that reaches no type has said so itself (LYR-SEM0170).
        if (shapeOnly is { } unreachable && UnboundParametersOf(unreachable).Length > 0) return LyrType.Error;
        if (shapeOnly is { } failed)
            return Report(span, "LYR-SEM0134",
                $"'{mem.Member}' is added to '{TypeFacts.Display(BlockTargetType(failed))}' under the block's constraints, "
                + $"which '{TypeFacts.Display(receiver)}' does not satisfy");
        // A blanket member, where the shape satisfies the block's constraints (05 §13 rule 7).
        if (BlanketMember(receiver, mem.Member, span) is { } blanket && blanket.Item2 is { } blanketSymbol)
        {
            _result.BindRef(mem, blanketSymbol);
            return blanket.Item1;
        }
        return null;
    }

    /// <summary>The member of a block on a built-in constructor whose target matches the receiver
    /// and whose constraints hold; <paramref name="shapeOnly"/> keeps the first block whose shape
    /// matched and whose constraints did not.</summary>
    private LyrType? ShapeBlockMember(LyrType receiver, MemberExpr mem, Span span, ref ExtensionBlock? shapeOnly)
    {
        foreach (var block in _comp.Extensions.Blocks)
        {
            if (!IsShapeBlock(block)) continue;
            if (!Reaches(block)) continue;
            if (block.MethodScope.LookupLocal(mem.Member) is not FunctionSymbol found) continue;
            if (BlockSubstitution(block, receiver) is not { } map)
            {
                if (TypeFacts.Match(BlockTargetType(block), receiver, new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance)))
                    shapeOnly ??= block;
                continue;
            }
            _result.BindRef(mem, found);
            if (found.IsStatic)
                return Report(span, "LYR-SEM0074", $"'{mem.Member}' is a static extension and belongs to the type — the instance form is an error");
            var member = Substitute(FnTypeOf(found), map);
            // A block on 'Coroutine<Y, R>' reaches a coroutine whatever its pulls throw: where
            // its member names the target, 'equals(o: Coroutine<Y, R>)', it names the receiver, or
            // two throwing coroutines would not compare.
            if (receiver is CoroutineOf { Throws.Length: > 0 } && Substitute(BlockTargetType(block), map) is CoroutineOf { Throws.Length: 0 } written
                && member is FnType signature)
            {
                LyrType Widened(LyrType type) => LyrType.Equal(type, written) ? receiver : type;
                member = signature with { Parameters = signature.Parameters.Select(Widened).ToArray(), Return = Widened(signature.Return) };
            }
            return member;
        }
        return null;
    }

    /// <summary>
    /// A member a blanket block adds: <c>extend&lt;T :: [I]&gt; T { … }</c> reaches every
    /// type that satisfies its constraints, a type parameter whose constraints imply them included —
    /// the receiver binds <c>T</c>. Asked after every other source of members. A shape conforms to
    /// nothing yet (05 §13 rule 6), so none receives one.
    /// </summary>
    private (LyrType, Symbol?)? BlanketMember(LyrType receiver, string member, Span span)
    {
        if (receiver is not (NamedRef or GenericInstance or TypeParamType or AssocOf or CoroutineOf) && !IsShape(receiver)
            && !(receiver is PrimitiveType primitive && BuiltinSymbol(primitive) is not null) && receiver is not StringViewType)
            return null;
        foreach (var block in _comp.Extensions.Blocks)
        {
            if (!block.IsBlanketTarget) continue;
            if (!Reaches(block)) continue;
            if (block.MethodScope.LookupLocal(member) is not FunctionSymbol found || !MayName(found)) continue;
            // A parameter only the conformance names stays open; the call binds it (05 §13 rule 9).
            if (BlockSubstitution(block, receiver, open: true) is not { } map) continue;
            if (found.IsStatic)
                return (Report(span, "LYR-SEM0074", $"'{member}' is a static extension and belongs to the type — the instance form is an error"), found);
            return (Substitute(FnTypeOf(found), map), found);
        }
        return null;
    }

    // The builtin TypeSymbol for a primitive type, used for extension lookup on string, int and so on.
    private TypeSymbol? BuiltinSymbol(PrimitiveType p) =>
        _comp.Builtins.LookupLocal(TypeFacts.Display(p)) as TypeSymbol;

    /// <summary>Whether a built-in's own blocks, seen from here, give a member of the name — what
    /// a string asks before it reaches its view's.</summary>
    private bool BlocksGive(TypeSymbol builtin, string member) =>
        builtin.Members.LookupLocal(member) is not null
        || _comp.Extensions.Blocks.Any(block => ReferenceEquals(block.Target, builtin)
            && Reaches(block)
            && block.MethodScope.LookupLocal(member) is FunctionSymbol);

    // Members on a type parameter T: what its constraint interfaces provide — the closure, since
    // a constraint on the child interface implies the parents' members too.
    private (LyrType, Symbol?) MemberOfTypeParam(GenericParamSymbol gp, string member, Span span, MemberExpr? at = null)
    {
        foreach (var c in gp.Constraints)
        {
            if (c is not NamedType nt) continue;
            foreach (var (it, subst) in ClosureOfNode(nt))
            {
                // The interface instance the member belongs to, for a block that gives it at the
                // instance with a parameter only its conformance names (05 §13 rule 9).
                if (at is not null && it.Generics.Length > 0 && it.Members.LookupLocal(member) is FunctionSymbol)
                    _result.RecordConstraintInstance(at, new GenericInstance(it,
                        it.Generics.Select(g => subst.TryGetValue(g, out var a) ? a : new TypeParamType(g)).ToArray()));
                if (it.Members.LookupLocal(member) is GlobalSymbol)
                    return (Report(span, "LYR-SEM0055",
                        $"'{member}' is a static member of '{it.Name}' — read it on the type parameter: '{gp.Name}.{member}'"), null);
                if (it.Members.LookupLocal(member) is not FunctionSymbol fn) continue;
                if (fn.IsStatic)
                    return (Report(span, "LYR-SEM0055",
                        $"'{member}' is a static member of '{it.Name}' — call it on the type parameter: '{gp.Name}.{member}(…)'"), fn);
                // A private helper is its interface's defaults' alone — through a
                // constraint from elsewhere it is not there; the interface's own 'this.helper()'
                // comes this way, 'this' being 'Self'.
                if (fn.Declaration is FunctionDecl { IsPrivateHelper: true } && !Inside(it))
                    return (Report(span, "LYR-RES0009",
                        $"'{fn.Name}' is a helper of interface '{it.Name}' — only its defaults call it"), null);

                // Substitute the type arguments OF THE CONSTRAINT. 'T :: [Eq<T>]' means the 'T' in
                // 'Eq<T>.eq(other: T)' is the 'T' of the calling function — two different symbols
                // with the same name. 'Self' is the type parameter itself, and an
                // associated type the constraint fixes is that type.
                //
                // Without the substitution the raw interface type comes back and 'a.eq(b)' fails
                // with "cannot assign 'T' to 'T'".
                var signature = Substitute(FnTypeOf(fn), WithSelf(subst, it, new TypeParamType(gp)));
                if (FixationsOf(nt, gp) is { Length: > 0 } fixations)
                    signature = ApplyFixations(signature, gp, fixations);
                return (signature, fn);
            }
        }
        // A blanket block whose constraints the parameter's imply.
        if (BlanketMember(new TypeParamType(gp), member, span) is { } blanket) return blanket;
        return (Report(span, "LYR-SEM0027",
            $"type parameter '{gp.Name}' has no member '{member}' (no constraint provides it)"), null);
    }

    /// <summary>Members of an associated type through a constraint, <c>A.Iter</c>: what its
    /// bound provides, <c>Self</c> read as the associated type itself.</summary>
    private (LyrType, Symbol?) MemberOfAssoc(AssocOf assoc, string member, Span span)
    {
        foreach (var (it, subst) in AssocBoundClosure(assoc))
        {
            if (it.Members.LookupLocal(member) is not FunctionSymbol fn || fn.IsStatic) continue;
            if (fn.Declaration is FunctionDecl { IsPrivateHelper: true } && !Inside(it)) continue;
            return (Substitute(FnTypeOf(fn), WithSelf(subst, it, assoc)), fn);
        }
        // A blanket block whose constraints the bound reaches, as on a type parameter.
        if (BlanketMember(assoc, member, span) is { } blanket) return blanket;
        return (Report(span, "LYR-SEM0027",
            $"'{TypeFacts.Display(assoc)}' has no member '{member}' — "
            + (assoc.Member.Bounds.Length == 0
                ? $"'{assoc.Member.Owner?.Name}.{assoc.Member.Name}' has no bound to provide one"
                : $"the bound of '{assoc.Member.Owner?.Name}.{assoc.Member.Name}' provides none")), null);
    }

    /// <summary>The interfaces an associated type's bound reaches, parents included: the owner's
    /// <c>Self</c> read as the type the question was asked on.</summary>
    private IEnumerable<(TypeSymbol iface, Dictionary<GenericParamSymbol, LyrType> subst)> AssocBoundClosure(AssocOf assoc)
    {
        foreach (var bound in assoc.Member.Bounds)
        {
            var instance = assoc.Member.Owner is { } owner ? Substitute(bound, SelfMap(owner, assoc.Base)) : bound;
            if (TypeFacts.SymbolOf(instance) is not { Kind: TypeSymbolKind.Interface } direct) continue;
            foreach (var (it, inst) in InterfaceClosure(direct, instance))
                yield return (it, inst is GenericInstance gi ? SubstMap(gi) : EmptySubst);
        }
    }

    /// <summary>Whether an associated type's bound reaches a constraint's interface — the
    /// one way it satisfies one.</summary>
    private bool AssocReaches(AssocOf assoc, TypeSymbol iface, LyrType wanted)
    {
        foreach (var bound in assoc.Member.Bounds)
        {
            var instance = assoc.Member.Owner is { } owner ? Substitute(bound, SelfMap(owner, assoc.Base)) : bound;
            if (TypeFacts.SymbolOf(instance) is not { Kind: TypeSymbolKind.Interface } direct) continue;
            foreach (var (p, inst) in InterfaceClosure(direct, instance))
            {
                if (!ReferenceEquals(p, iface)) continue;
                var selfMap = SelfMap(p, assoc);
                if (Matches(Substitute(WithoutFixations(inst), selfMap), EmptySubst, Substitute(WithoutFixations(wanted), selfMap)))
                    return true;
            }
        }
        return false;
    }

    /// <summary>A block's answers in a type that names them on the block's target (05 §8 rule 3):
    /// <c>I.Iter</c> in a blanket block whose body says <c>type Iter = I;</c> is <c>I</c>.</summary>
    private static LyrType ApplyAnswers(LyrType type, LyrType self, (AssociatedTypeSymbol Member, LyrType Type)[] answers)
    {
        if (answers.Length == 0) return type;
        LyrType Fix(LyrType t) => t switch
        {
            AssocOf a when LyrType.Equal(a.Base, self)
                && Array.FindIndex(answers, f => ReferenceEquals(f.Member, a.Member)) is var i && i >= 0 => answers[i].Type,
            Optional o => new Optional(Fix(o.Inner)),
            ArrayOf ar => new ArrayOf(Fix(ar.Element)),
            SliceOf s => new SliceOf(Fix(s.Element)),
            InlineArrayOf ia => new InlineArrayOf(Fix(ia.Element), ia.Length),
            TupleOf tu => new TupleOf(tu.Elements.Select(Fix).ToArray()) { Labels = tu.Labels },
            FnType f => new FnType(f.Parameters.Select(Fix).ToArray(), Fix(f.Return)) { Throws = ThrownAfter(f.Throws.Select(Fix)), Places = f.Places, IsC = f.IsC },
            GenericInstance g => new GenericInstance(g.Definition, g.Arguments.Select(Fix).ToArray()) { Fixations = g.Fixations, Throws = g.Throws },
            RangeOf r => new RangeOf(Fix(r.Element)),
            CoroutineOf c => c with { Yield = Fix(c.Yield), Result = Fix(c.Result) },
            _ => t,
        };
        return Fix(type);
    }

    /// <summary><c>T.parse(s)</c>: a STATIC member of an interface the type parameter is
    /// constrained by, reachable through the parameter alone — monomorphization makes it the
    /// concrete type's static, a direct call.</summary>
    private (LyrType, Symbol?) StaticMemberOfTypeParam(GenericParamSymbol gp, string member, Span span, MemberExpr? at = null)
    {
        // one answer per bound: 'T :: From<int> & From<string>' has two 'from', one per instance
        var found = new List<(TypeSymbol It, Dictionary<GenericParamSymbol, LyrType> Subst, FunctionSymbol Fn, LyrType Signature)>();
        foreach (var c in gp.Constraints)
        {
            if (c is not NamedType nt) continue;
            foreach (var (it, subst) in ClosureOfNode(nt))
            {
                // 'T.zero' (05 §7 rule 2): the conformer's constant, read where T is known.
                if (found.Count == 0 && it.Members.LookupLocal(member) is GlobalSymbol constant)
                    return (Substitute(GlobalTypeOf(constant), WithSelf(subst, it, new TypeParamType(gp))), constant);
                if (it.Members.LookupLocal(member) is not FunctionSymbol fn) continue;
                if (!fn.IsStatic)
                    return (Report(span, "LYR-SEM0055",
                        $"'{member}' is an instance member of '{it.Name}' and needs a receiver — call it on a value of '{gp.Name}'"), fn);
                var signature = Substitute(FnTypeOf(fn), WithSelf(subst, it, new TypeParamType(gp)));
                if (!found.Any(f => LyrType.Equal(f.Signature, signature))) found.Add((it, subst, fn, signature));
                break;
            }
        }
        if (found.Count == 0)
            return (Report(span, "LYR-SEM0027",
                $"type parameter '{gp.Name}' has no static member '{member}' (no constraint provides it)"), null);
        if (found.Count > 1 && at is not null && found.All(f => ReferenceEquals(f.Fn, found[0].Fn))
            && _callOfCallee.TryGetValue(at, out var site))
        {
            // Bounds that are instances of one generic interface: the call's arguments choose, as
            // they do on a type that conforms to both — the one whose parameters
            // take them, of several the one whose parameters are their own types.
            LyrType?[] given;
            using (_de.Mute())
                given = site.Call.Arguments.Select(a => a is LambdaExpr ? null : (LyrType?)CheckExpr(a, site.Scope)).ToArray();
            bool Takes((TypeSymbol, Dictionary<GenericParamSymbol, LyrType>, FunctionSymbol, LyrType Signature) f, bool exact) =>
                f.Signature is FnType fn && fn.Parameters.Length == given.Length
                && given.Select((t, i) => t is null || t.IsError
                    || (exact ? LyrType.Equal(t, fn.Parameters[i]) : IsAssignable(site.Call.Arguments[i], t, fn.Parameters[i]))).All(ok => ok);
            var taking = found.Where(f => Takes(f, exact: false)).ToList();
            if (taking.Count > 1) taking = found.Where(f => Takes(f, exact: true)).ToList() is { Count: 1 } own ? own : taking;
            if (taking.Count == 1)
            {
                var (it, subst, fn, signature) = taking[0];
                _result.RecordConstraintInstance(at, new GenericInstance(it,
                    it.Generics.Select(g => subst.TryGetValue(g, out var a) ? a : new TypeParamType(g)).ToArray()));
                return (signature, fn);
            }
            var shown = string.Join(", ", given.Select(t => t is null ? "_" : TypeFacts.Display(t)));
            _de.Report("LYR-SEM0086", Severity.Error, site.Call.Span, taking.Count == 0
                    ? $"no '{member}' of the bounds of '{gp.Name}' takes ({shown}) — each bound gives one, and the arguments' types choose"
                    : $"'{member}' of '{gp.Name}' is ambiguous for ({shown}): {taking.Count} bounds take it and none is the arguments' own type — write it with 'as'",
                (taking.Count == 0 ? found : taking).Select(f => new DiagnosticNote(span,
                    $"'{TypeFacts.Display(new GenericInstance(f.It, f.It.Generics.Select(g => f.Subst.TryGetValue(g, out var a) ? a : new TypeParamType(g)).ToArray()))}' gives {TypeFacts.Display(f.Signature)}")).ToArray());
            return (LyrType.Error, found[0].Fn);
        }
        return (found[0].Signature, found[0].Fn);
    }


    /// <summary>The substitution with the interface's <c>Self</c> bound: to the conforming
    /// type at a conformance, to the type parameter at a constraint, to the type at a lookup.</summary>
    private static Dictionary<GenericParamSymbol, LyrType> WithSelf(
        Dictionary<GenericParamSymbol, LyrType> subst, TypeSymbol iface, LyrType self)
    {
        if (iface.SelfParam is not { } param) return subst;
        // The instance's own arguments may name 'Self' too — 'Add' is 'Add<Self>' — and the
        // substitution is one pass, so they are resolved here as well.
        var selfOnly = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance) { [param] = self };
        var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance) { [param] = self };
        foreach (var (key, value) in subst) map[key] = Substitute(value, selfOnly);
        return map;
    }

    /// <summary>The substitution of an interface's <c>Self</c> alone.</summary>
    private static Dictionary<GenericParamSymbol, LyrType> SelfMap(TypeSymbol iface, LyrType self) =>
        WithSelf(EmptySubst, iface, self);

    private static Dictionary<GenericParamSymbol, LyrType> SubstMap(GenericInstance gi)
    {
        var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        var n = Math.Min(gi.Definition.Generics.Length, gi.Arguments.Length);
        for (var i = 0; i < n; i++) map[gi.Definition.Generics[i]] = gi.Arguments[i];
        return map;
    }

    // T to its argument across a type: Stack<T>.items of type T[] becomes int[] for Stack<int>.
    // A set bound to a parameter stays one where a type argument or a thrown type stands, and
    // in a value's place is its root: sets are thrown, not held.
    internal static LyrType Substitute(LyrType type, Dictionary<GenericParamSymbol, LyrType> map, TypeResult? types = null) =>
        Substitute(type, map, keepSet: false, types);

    private static LyrType Substitute(LyrType type, Dictionary<GenericParamSymbol, LyrType> map, bool keepSet, TypeResult? types = null)
    {
        var resolvedTypes = types ?? t_activeTypes;
        if (map.Count == 0) return keepSet ? type : ThrownSet.AsValue(type);
        StackGuard.Check("substituting a type");
        var result = type switch
        {
            TypeParamType tp => map.TryGetValue(tp.Param, out var m) ? m : tp,
            Optional o => new Optional(Substitute(o.Inner, map, keepSet: false, resolvedTypes)),
            ArrayOf a => new ArrayOf(Substitute(a.Element, map, keepSet: false, resolvedTypes)),
            SliceOf s => new SliceOf(Substitute(s.Element, map, keepSet: false, resolvedTypes)),
            InlineArrayOf ia => new InlineArrayOf(Substitute(ia.Element, map, keepSet: false, resolvedTypes), ia.Length),
            TupleOf t => new TupleOf(t.Elements.Select(e => Substitute(e, map, keepSet: false, resolvedTypes)).ToArray()) { Labels = t.Labels },
            FnType f => new FnType(f.Parameters.Select(p => Substitute(p, map, keepSet: false, resolvedTypes)).ToArray(), Substitute(f.Return, map, keepSet: false, resolvedTypes))
                { Throws = ThrownAfter(f.Throws.Select(t => Substitute(t, map, keepSet: true, resolvedTypes))), Places = f.Places, IsC = f.IsC },
            // A join reduces once both its parts are known.
            GenericInstance gi => ReduceJoin(new GenericInstance(gi.Definition, gi.Arguments.Select(a => Substitute(a, map, keepSet: true, resolvedTypes)).ToArray())
            {
                Fixations = gi.Fixations?.Select(f => (f.Member, Substitute(f.Type, map, keepSet: true, resolvedTypes))).ToArray(),
                // 'Task<T> throws E' at 'E = never' throws nothing.
                Throws = gi.Throws is { } thrown && Substitute(thrown, map, keepSet: true, resolvedTypes) is not NeverType and var bound ? bound : null,
            }),
            RangeOf r => new RangeOf(Substitute(r.Element, map, keepSet: false, resolvedTypes)),
            CoroutineOf co => co with
            {
                Yield = Substitute(co.Yield, map, keepSet: false, resolvedTypes), Result = Substitute(co.Result, map, keepSet: false, resolvedTypes),
                Throws = ThrownAfter(co.Throws.Select(t => Substitute(t, map, keepSet: true, resolvedTypes))),
            },
            AssocOf a => ResolveAssociated(Substitute(a.Base, map, keepSet: false, resolvedTypes), a.Member, InstanceFromMap(a.Member, map), resolvedTypes),
            ThrownSet set => ThrownSet.Of(set.Members.Select(m => Substitute(m, map, keepSet: true, resolvedTypes)), set.Root),
            _ => type // primitive, NamedRef, error, null
        };
        return keepSet ? result : ThrownSet.AsValue(result);
    }

    /// <summary>
    /// <c>T.Item</c> once <c>T</c> is known: the conformer's binding of the associated
    /// type, read off the interface's declaration symbol, through the conformer's own type
    /// arguments; still a type parameter, the question stays open as it is.
    /// </summary>
    internal static LyrType ResolveAssociated(LyrType @base, AssociatedTypeSymbol member, LyrType? instance = null, TypeResult? types = null)
    {
        StackGuard.Check("resolving an associated type");
        var resolvedTypes = types ?? t_activeTypes;
        switch (@base)
        {
            case TypeParamType or AssocOf: return new AssocOf(@base, member);
            // A value of an interface: what its type fixes, 'Iterator<Item = int>', else the
            // interface's default — its 'Error' is 'never'.
            case GenericInstance { Definition.Kind: TypeSymbolKind.Interface } face
                when (face.Fixations?.FirstOrDefault(f => ReferenceEquals(f.Member, member)) is { Member: not null } written
                         ? written.Type : member.Default) is { } given:
                return given;
            // An unfixed existential interface value ('Closeable', 'Stream') falls back to its
            // bounded associated type's bound ('Error') conservatively.
            case NamedRef { Symbol.Kind: TypeSymbolKind.Interface }
                when member.Default is not null && member.Bounds is [var bound]:
                return bound;
            case NamedRef nr when (resolvedTypes?.AssociatedAnswer(member, nr.Symbol, instance) ?? member.Answer(nr.Symbol, instance)) is { } bound: return bound;
            case GenericInstance gi when (resolvedTypes?.AssociatedAnswer(member, gi.Definition, instance) ?? member.Answer(gi.Definition, instance)) is { } bound:
                return Substitute(bound, SubstMap(gi), keepSet: false, resolvedTypes);
            case PrimitiveType p when (resolvedTypes?.BuiltinAssociatedAnswer(member, TypeFacts.Display(p), instance) ?? member.BuiltinAnswer(TypeFacts.Display(p), instance)) is { } bound: return bound;
            case StringViewType when (resolvedTypes?.BuiltinAssociatedAnswer(member, "StringView", instance) ?? member.BuiltinAnswer("StringView", instance)) is { } bound: return bound;
            case CoroutineOf co when CoroutineAnswer(co, member) is { } answered: return answered;
            case ErrorType: return LyrType.Error;
            // A conformance a blanket or shape block gives (05 §13 rules 6, 8) answers there.
            case var other when (resolvedTypes?.ResolveBlockAnswer is { } rba ? rba(member, other) : member.BlockAnswer?.Invoke(other)) is { } fromBlock: return fromBlock;
            default: return new AssocOf(@base, member);
        }
    }

    /// <summary>The conformance instance a substitution names, where it binds the interface's
    /// own parameters — the conformance check does; a call site binding 'T' alone does not,
    /// and the question then takes the conformer's first answer.</summary>
    private static LyrType? InstanceFromMap(AssociatedTypeSymbol member, Dictionary<GenericParamSymbol, LyrType> map)
    {
        if (member.Owner is not { Generics.Length: > 0 } owner) return null;
        var args = new LyrType[owner.Generics.Length];
        for (var i = 0; i < args.Length; i++)
            if (!map.TryGetValue(owner.Generics[i], out args[i]!)) return null;
        return new GenericInstance(owner, args);
    }

    /// <summary>
    /// What a constraint fixes for its parameter: the constraint's own fixations,
    /// <c>T :: [Iterator&lt;Item = int&gt;]</c>, and those its interface's parents carry in their
    /// lists, <c>interface Num :: [Add&lt;Out = Self&gt;]</c> (05 §8 rule 7) — every interface's
    /// <c>Self</c> read as the parameter, so <c>x + x</c> under <c>T :: [Num]</c> is a <c>T</c>.
    /// </summary>
    private (AssociatedTypeSymbol Member, LyrType Type)[] FixationsOf(NamedType constraint, GenericParamSymbol gp)
    {
        if (Conformance.InterfaceOf(constraint, _binding) is not { } iface) return [];
        var closure = InterfaceClosure(iface, ResolveType(constraint, _currentModule?.Members ?? _comp.Builtins)).ToList();
        var selves = SelvesOf(closure, new TypeParamType(gp));
        var all = new List<(AssociatedTypeSymbol, LyrType)>();
        foreach (var (_, instance) in closure)
            if (instance is GenericInstance { Fixations: { Length: > 0 } written })
                foreach (var (member, type) in written)
                    all.Add((member, Substitute(type, selves)));
        return all.ToArray();
    }

    /// <summary>An interface instance without the fixations it carries: <c>Iterator&lt;Item =
    /// int&gt;</c> names the conformance <c>Iterator</c> does, <c>Neg&lt;Out = Self&gt;</c> the one
    /// <c>Neg</c> does — a fixation is asked apart (05 §8 rules 5, 7).</summary>
    private static LyrType WithoutFixations(LyrType instance) =>
        instance is GenericInstance { Fixations: not null } fixing
            ? fixing.Definition.Generics.Length == 0 ? new NamedRef(fixing.Definition) : fixing with { Fixations = null }
            : instance;

    /// <summary>Every interface's <c>Self</c> along a closure, read as one conformer: a fixation
    /// written in a parent list names the <c>Self</c> of the interface it stands in.</summary>
    private static Dictionary<GenericParamSymbol, LyrType> SelvesOf(
        IEnumerable<(TypeSymbol iface, LyrType instance)> closure, LyrType conformer)
    {
        var selves = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        foreach (var (iface, _) in closure)
            if (iface.SelfParam is { } self) selves[self] = conformer;
        return selves;
    }

    /// <summary>
    /// A parent's associated type an interface's list fixes, <c>interface Num :: [Add&lt;Out =
    /// Self&gt;]</c> (05 §8 rule 7), is what every conformer answers: another answer does not
    /// conform (<c>LYR-SEM0042</c>), as a signature reading it would not. An answer missing
    /// altogether is <c>LYR-SEM0128</c>'s, where it stands.
    /// </summary>
    private void CheckFixedAnswers(TypeNode node, TypeSymbol direct, LyrType entry, LyrType conformer, string name)
    {
        var closure = InterfaceClosure(direct, entry).ToList();
        var selves = SelvesOf(closure, conformer);
        foreach (var (iface, instance) in closure.Skip(1)) // the entry's own fixations constrain no parent
        {
            if (instance is not GenericInstance { Fixations: { Length: > 0 } written } fixing) continue;
            foreach (var (member, type) in written)
            {
                var want = Substitute(type, selves);
                var answer = ResolveAssociated(conformer, member, Substitute(WithoutFixations(fixing), selves));
                if (answer is AssocOf || answer.IsError || want.IsError || LyrType.Equal(answer, want)) continue;
                _de.Report("LYR-SEM0042", Severity.Error, NodeSpan(node),
                    $"'{name}' answers '{iface.Name}.{member.Name}' with '{TypeFacts.Display(answer)}', and "
                    + $"'{direct.Name}' fixes it to '{TypeFacts.Display(want)}'");
            }
        }
    }

    /// <summary>Whether an associated type stands anywhere in the type.</summary>
    private static bool MentionsAssoc(LyrType type) => type switch
    {
        AssocOf => true,
        Optional o => MentionsAssoc(o.Inner),
        ArrayOf ar => MentionsAssoc(ar.Element),
        SliceOf s => MentionsAssoc(s.Element),
        InlineArrayOf ia => MentionsAssoc(ia.Element),
        TupleOf tu => tu.Elements.Any(MentionsAssoc),
        FnType f => f.Parameters.Any(MentionsAssoc) || MentionsAssoc(f.Return),
        GenericInstance g => g.Arguments.Any(MentionsAssoc),
        _ => false,
    };

    /// <summary>The type with every associated type of a type parameter replaced where one of the
    /// parameter's constraints fixes it (05 §8 rule 5): under <c>I :: [Iterator&lt;Item = T&gt;]</c> an
    /// <c>I.Item[]</c> is a <c>T[]</c>, as a member called through the constraint already reads it.</summary>
    private LyrType ReduceFixed(LyrType type)
    {
        LyrType Fix(LyrType t) => t switch
        {
            AssocOf { Base: TypeParamType tp } a when FixedAnswer(tp.Param, a.Member) is { } answer => answer,
            Optional o => new Optional(Fix(o.Inner)),
            ArrayOf ar => new ArrayOf(Fix(ar.Element)),
            SliceOf s => new SliceOf(Fix(s.Element)),
            InlineArrayOf ia => new InlineArrayOf(Fix(ia.Element), ia.Length),
            TupleOf tu => new TupleOf(tu.Elements.Select(Fix).ToArray()) { Labels = tu.Labels },
            FnType f => new FnType(f.Parameters.Select(Fix).ToArray(), Fix(f.Return)) { Throws = f.Throws, Places = f.Places, IsC = f.IsC },
            GenericInstance g => new GenericInstance(g.Definition, g.Arguments.Select(Fix).ToArray()) { Fixations = g.Fixations, Throws = g.Throws },
            _ => t,
        };
        return Fix(type);
    }

    /// <summary>What a constraint of <paramref name="gp"/> fixes <paramref name="member"/> to, or
    /// <c>null</c>.</summary>
    private LyrType? FixedAnswer(GenericParamSymbol gp, AssociatedTypeSymbol member)
    {
        foreach (var constraint in gp.Constraints)
            if (constraint is NamedType nt)
                foreach (var (fixedMember, answer) in FixationsOf(nt, gp))
                    if (ReferenceEquals(fixedMember, member)) return answer;
        return null;
    }

    /// <summary>The associated types of a type parameter's constraint, fixed at the constraint
    /// (<c>T :: [Iterator&lt;Item = int&gt;]</c>): <c>T.Item</c> is <c>int</c> wherever it stands.</summary>
    private static LyrType ApplyFixations(LyrType type, GenericParamSymbol gp,
        (AssociatedTypeSymbol Member, LyrType Type)[] fixations)
    {
        LyrType Fix(LyrType t) => t switch
        {
            AssocOf { Base: TypeParamType tp } a when ReferenceEquals(tp.Param, gp)
                && Array.FindIndex(fixations, f => ReferenceEquals(f.Member, a.Member)) is var i && i >= 0 => fixations[i].Type,
            Optional o => new Optional(Fix(o.Inner)),
            ArrayOf ar => new ArrayOf(Fix(ar.Element)),
            SliceOf s => new SliceOf(Fix(s.Element)),
            InlineArrayOf ia => new InlineArrayOf(Fix(ia.Element), ia.Length),
            TupleOf tu => new TupleOf(tu.Elements.Select(Fix).ToArray()) { Labels = tu.Labels },
            FnType f => new FnType(f.Parameters.Select(Fix).ToArray(), Fix(f.Return)) { Throws = ThrownAfter(f.Throws.Select(Fix)), Places = f.Places, IsC = f.IsC },
            GenericInstance g => new GenericInstance(g.Definition, g.Arguments.Select(Fix).ToArray()) { Fixations = g.Fixations, Throws = g.Throws },
            RangeOf r => new RangeOf(Fix(r.Element)),
            CoroutineOf c => c with { Yield = Fix(c.Yield), Result = Fix(c.Result) },
            _ => t,
        };
        return Fix(type);
    }

    /// <summary>
    /// Every conformance's answers to the associated types of its interfaces: a
    /// binding in the type's body or in the conformance block, else the interface's default
    /// with <c>Self</c> as the conformer, else refused (<c>LYR-SEM0128</c>). A binding no
    /// interface of the type asks for is refused too (<c>LYR-SEM0129</c>).
    /// </summary>
    private void BindAssociatedTypes()
    {
        BindAssociatedBounds();
        foreach (var module in _comp.Modules)
        {
            if (_comp.IsCached(module)) continue;
            _currentModule = module;
            foreach (var symbol in module.Members.Symbols)
                if (symbol is TypeSymbol { Kind: TypeSymbolKind.Class or TypeSymbolKind.Struct or TypeSymbolKind.Enum } ts
                    && DeclaredInModule(ts, module))
                    BindAssociatedTypes(ts, DeclaredInterfaceNodes(ts), ts.Members, ts.Declaration?.Span ?? default);
        }
        var blocks = _comp.Extensions.Blocks;
        for (var i = _comp.CachedExtensionCount; i < blocks.Count; i++)
        {
            var block = blocks[i];
            // A built-in conforms through its block alone ('extend int :: [Add]'): its answers
            // hang on the builtin's symbol, found by the type's name.
            if (block.Target is not { Kind: TypeSymbolKind.Class or TypeSymbolKind.Struct or TypeSymbolKind.Enum or TypeSymbolKind.Builtin } target
                || IsShapeBlock(block))
            {
                // A blanket or shape block answers for every type it reaches (05 §13 rules 6, 8) —
                // a view's too, whose 'Slice' symbol no question about a 'Slice<int>' asks.
                if (block.Decl.Interfaces.Length > 0 && (block.IsBlanketTarget || IsShapeBlock(block)))
                {
                    _currentModule = block.Module;
                    BindBlockAnswers(block);
                }
                continue;
            }
            _currentModule = block.Module;
            BindAssociatedTypes(target, block.Decl.Interfaces, block.MethodScope, block.Decl.Span, BlockToTarget(block, target), block);
        }
        _currentModule = null;
        ResolveDelegatedCloseables();
        // Every answer meets its bound — asked once all are read, the answers of other types a
        // conformance may need among them.
        foreach (var (member, answer, conformer, at, who) in _boundChecks)
            CheckAnswerBounds(member, answer, conformer, at, who);
        _boundChecks.Clear();
    }

    private readonly List<(TypeSymbol Conformer, LyrType Instance, FieldSymbol Field, AssociatedTypeSymbol Member, Span At)> _delegatedCloseables = new();

    private void ResolveDelegatedCloseables()
    {
        // Iterate until fixed point so chained delegation (A by b -> B by c -> File) resolves cleanly.
        for (var pass = 0; pass < _delegatedCloseables.Count; pass++)
        {
            var progressed = false;
            foreach (var (ts, instance, fs, member, _) in _delegatedCloseables)
            {
                if (_result.AssociatedAnswer(member, ts, instance, exact: true) is not null) continue;
                var fieldType = FieldType(fs);
                var answer = ResolveAssociated(fieldType, member);
                if (answer is AssocOf) continue;
                _result.BindAssociated(member, ts, instance, answer);
                progressed = true;
            }
            if (!progressed) break;
        }
        foreach (var (ts, instance, _, member, _) in _delegatedCloseables)
        {
            if (_result.AssociatedAnswer(member, ts, instance, exact: true) is not null) continue;
            var fallback = member.Default ?? (_error is null ? LyrType.Never : new NamedRef(_error));
            _result.BindAssociated(member, ts, instance, fallback);
        }
        _delegatedCloseables.Clear();
    }

    /// <summary>Infers <c>Closeable.Error</c> from the type's <c>close()</c> method's <c>throws</c>
    /// clause when no explicit <c>type Error = …;</c> is declared.</summary>
    private LyrType? InferCloseableError(TypeSymbol? ts, SymbolTable answers,
        Dictionary<GenericParamSymbol, LyrType>? toTarget, AssociatedTypeSymbol errorMember)
    {
        static FunctionSymbol? FindClose(SymbolTable scope) =>
            scope.OverloadsLocal("close")
                .FirstOrDefault(f => f is { IsStatic: false, Generics.Length: 0, Declaration: FunctionDecl { Parameters.Length: 0 } });

        var close = FindClose(answers);
        var fromAnswers = close is not null;
        if (close is null && ts is not null && !ReferenceEquals(answers, ts.Members)) close = FindClose(ts.Members);
        if (close is null && ts is not null)
            close = _comp.Extensions.MethodsFor(ts)
                .Where(e => !e.InConformanceBlock
                            && e.Symbol is { Name: "close", IsStatic: false, Generics.Length: 0, Declaration: FunctionDecl { Parameters.Length: 0 } })
                .Select(e => e.Symbol)
                .FirstOrDefault();
        if (close?.Declaration is not FunctionDecl closeDecl) return null;

        var thrown = ClauseSetOf(closeDecl);
        if (fromAnswers && toTarget is not null)
            thrown = thrown.Select(t => Substitute(t, toTarget, keepSet: true)).ToArray();
        var root = errorMember.Bounds.FirstOrDefault() ?? (_error is null ? LyrType.Error : new NamedRef(_error));
        return ThrownSet.Of(thrown, root);
    }

    /// <summary>The answers to check against their bounds once every answer is read.</summary>
    private readonly List<(AssociatedTypeSymbol Member, LyrType Answer, LyrType Conformer, Span At, string Who)> _boundChecks = new();

    /// <summary>What every answer conforms to: the bounds of <c>type Iter :: [Iterator];</c>,
    /// resolved in the interface. A bound names an interface (<c>LYR-SEM0078</c> otherwise).</summary>
    private void BindAssociatedBounds()
    {
        foreach (var module in _comp.Modules)
        {
            if (_comp.IsCached(module)) continue;
            _currentModule = module;
            foreach (var symbol in module.Members.Symbols)
            {
                if (symbol is not TypeSymbol { Kind: TypeSymbolKind.Interface } iface || !DeclaredInModule(iface, module)) continue;
                foreach (var member in iface.Members.Symbols.OfType<AssociatedTypeSymbol>())
                {
                    // The default a value of the interface answers with, where it is one
                    // type for every value — no 'Self' in it.
                    if (member.Declaration is AssociatedTypeDecl { Type: { } byDefault }
                        && ResolveType(byDefault, DeclarationScope(iface)) is var defaultAnswer
                        && (iface.SelfParam is not { } selfParam || !MentionsParam(defaultAnswer, selfParam)))
                        member.Default = defaultAnswer;
                    if (member.Declaration is not AssociatedTypeDecl { Bounds.Length: > 0 } decl)
                    {
                        if (member.Declaration is AssociatedTypeDecl { Type: NamedType { Path: ["never"], TypeArguments.Length: 0 } unbounded })
                            RefuseNever(member, unbounded.Span);
                        continue;
                    }
                    var bounds = new List<LyrType>();
                    foreach (var node in decl.Bounds)
                    {
                        if (Conformance.InterfaceOf(node, _binding) is null)
                        {
                            _de.Report("LYR-SEM0078", Severity.Error, NodeSpan(node),
                                $"only an interface can bound the associated type '{iface.Name}.{member.Name}'");
                            continue;
                        }
                        bounds.Add(ResolveType(node, DeclarationScope(iface)));
                    }
                    member.Bounds = bounds.ToArray();
                    if (decl.Type is NamedType { Path: ["never"], TypeArguments.Length: 0 } fallback && !NeverMayAnswer(member))
                        RefuseNever(member, fallback.Span);
                }
            }
        }
        _currentModule = null;
    }

    /// <summary>Every answer a blanket or shape block gives (05 §13 rules 6, 8; 05 §8 rule 3): a
    /// binding in its body, <c>type Iter = I;</c>, or a fixation in its list, <c>:: [Iterable&lt;Iter
    /// = I&gt;]</c>, else the interface's default — in the block's own parameters, answered for
    /// whatever type the block reaches.</summary>
    private void BindBlockAnswers(ExtensionBlock block)
    {
        var target = BlockTargetType(block);
        foreach (var node in block.Decl.Interfaces)
        {
            if (Conformance.InterfaceOf(node, _binding) is not { } direct) continue;
            var entry = ResolveType(node, block.MethodScope);
            var written = entry is GenericInstance { Fixations: { } fixations } ? fixations : [];
            foreach (var (iface, instance) in InterfaceClosure(direct, entry))
            {
                var subst = instance is GenericInstance gi ? SubstMap(gi) : EmptySubst;
                foreach (var member in iface.Members.Symbols.OfType<AssociatedTypeSymbol>())
                {
                    LyrType? answer = null;
                    if (block.MethodScope.LookupLocal(member.Name) is AssociatedTypeSymbol own
                        && own.Declaration is AssociatedTypeDecl { Type: { } bound })
                    {
                        answer = ResolveType(bound, block.MethodScope);
                        RefuseAnswerBound(own);
                    }
                    else if (Array.FindIndex(written, f => ReferenceEquals(f.Member, member)) is var at && at >= 0)
                        answer = written[at].Type;
                    else if (ReferenceEquals(iface, _closeable) && member.Name == "Error"
                             && InferCloseableError(null, block.MethodScope, null, member) is { } inferred)
                        answer = inferred;
                    else if (member.Declaration is AssociatedTypeDecl { Type: { } fallback })
                        answer = Substitute(ResolveType(fallback, DeclarationScope(iface)), WithSelf(subst, iface, target));
                    if (answer is null)
                    {
                        _de.Report("LYR-SEM0128", Severity.Error, NodeSpan(node),
                            $"the block on '{TypeFacts.Display(target)}' does not say what '{iface.Name}'s associated type '{member.Name}' is — write 'type {member.Name} = …;'");
                        continue;
                    }
                    _result.RecordBlockAnswer(member, block, answer);
                    _boundChecks.Add((member, answer, target, NodeSpan(node), $"the block on '{TypeFacts.Display(target)}'"));
                }
            }
        }
    }

    /// <summary>A bound belongs to the declaring interface: an answer carries none
    /// (<c>LYR-SEM0161</c>) — what it must conform to is the interface's to say.</summary>
    private void RefuseAnswerBound(AssociatedTypeSymbol answer)
    {
        if (answer.Declaration is AssociatedTypeDecl { Bounds.Length: > 0 } decl)
            _de.Report("LYR-SEM0161", Severity.Error, NodeSpan(decl.Bounds[0]),
                $"'type {decl.Name}' answers an associated type and carries no bound — the interface that declares it says what every answer conforms to");
    }

    private HashSet<ExtensionBlock>? _worldBlocks;
    private int _worldBlockCount = -1;

    /// <summary>Whether a block is one of this compilation's: what the tables of a parent result hold
    /// about blocks of modules that are not attached here is not an answer.</summary>
    private bool BlockInWorld(ExtensionBlock block)
    {
        var blocks = _comp.Extensions.Blocks;
        if (_worldBlocks is null || _worldBlockCount != blocks.Count)
        {
            _worldBlocks = new HashSet<ExtensionBlock>(blocks, ReferenceEqualityComparer.Instance);
            _worldBlockCount = blocks.Count;
        }
        return _worldBlocks.Contains(block);
    }

    /// <summary>The questions in flight: a block's constraints asked while answering may ask again.</summary>
    private readonly HashSet<(AssociatedTypeSymbol, string)> _answerProbes = new();

    /// <summary>A block's answer for a type with none of its own: the first block that reaches the
    /// type, at the parameters the type binds.</summary>
    private LyrType? BlockAnswerFor(AssociatedTypeSymbol member, LyrType concrete)
    {
        if (concrete is TypeParamType or AssocOf or ErrorType) return null;
        var probe = (member, TypeFacts.Display(concrete));
        if (!_answerProbes.Add(probe)) return null;
        try
        {
            foreach (var (m, block, answer) in _result.AllBlockAnswers)
                if (ReferenceEquals(m, member) && BlockSubstitution(block, concrete) is { } map)
                    return Substitute(answer, map);
            return null;
        }
        finally { _answerProbes.Remove(probe); }
    }

    /// <summary>A block's own answers, as fixations of its target: its signatures read them.</summary>
    private (AssociatedTypeSymbol Member, LyrType Type)[] BlockAnswersOf(ExtensionBlock block) =>
        _result.AllBlockAnswers.Where(a => ReferenceEquals(a.Block, block)).Select(a => (a.Member, a.Answer)).ToArray();

    /// <summary>An answer that does not conform to its bound: <c>LYR-SEM0160</c>.</summary>
    private void CheckAnswerBounds(AssociatedTypeSymbol member, LyrType answer, LyrType conformer, Span at, string who)
    {
        if (answer.IsError || member.Owner is not { } owner) return;
        if (answer is NeverType)
        {
            if (!NeverMayAnswer(member)) RefuseNever(member, at);
            return;
        }
        foreach (var bound in member.Bounds)
        {
            if (TypeFacts.SymbolOf(bound) is not { Kind: TypeSymbolKind.Interface } boundIface) continue;
            var wanted = Substitute(bound, SelfMap(owner, conformer));
            if (Satisfies(answer, boundIface, wanted)) continue;
            _de.Report("LYR-SEM0160", Severity.Error, at,
                $"{who} answers '{owner.Name}.{member.Name}' with '{TypeFacts.Display(answer)}', which does not conform to "
                + $"'{TypeFacts.Display(wanted)}' — the bound every answer of it meets");
        }
    }

    /// <summary>Whether <c>never</c> may answer an associated type: an empty thrown
    /// set, where the member's bound is <c>Error</c> — elsewhere it would type a value that cannot
    /// exist. Before the bounds are bound, the written bound is read.</summary>
    private bool NeverMayAnswer(AssociatedTypeSymbol member) =>
        member.Bounds.Length > 0
            ? _error is { } root && member.Bounds.Any(b => TypeFacts.SymbolOf(b) is { } bound
                && Conformance.WithParents(bound, _binding).Any(p => ReferenceEquals(p, root)))
            : member.Declaration is AssociatedTypeDecl { Bounds: var written }
              && written.Any(n => n is NamedType { Path: [.., "Error"] });

    private void RefuseNever(AssociatedTypeSymbol member, Span at) =>
        _de.Report("LYR-SEM0145", Severity.Error, at,
            $"'never' answers '{member.Owner?.Name}.{member.Name}' only where its bound is 'Error' — an empty thrown set; "
            + "anywhere else it would type a value that cannot exist");

    /// <summary>A written <c>never</c> as a type argument (05):
    /// the empty thrown set where the parameter's bound is <c>Error</c> — <c>DedupIter&lt;I, never&gt;</c>,
    /// <c>f&lt;never&gt;()</c> — as <c>E = never</c> is what a set of nothing binds; for any other
    /// parameter it would type a value that cannot exist. The rule of an associated type's answer
    /// (<see cref="NeverMayAnswer"/>), for a parameter.</summary>
    private void CheckNeverArgument(GenericParamSymbol param, Span at)
    {
        if (_error is { } root && param.Constraints.Any(c => ConstraintInterface(c) is { } bound
                && Conformance.WithParents(bound, _binding).Any(p => ReferenceEquals(p, root))))
            return;
        _de.Report("LYR-SEM0145", Severity.Error, at,
            $"'never' stands for '{param.Name}' only where its bound is 'Error' — an empty thrown set; "
            + "anywhere else it would type a value that cannot exist");
    }

    /// <summary><see cref="CheckNeverArgument"/> over a written list, its arguments as resolved.</summary>
    private void CheckNeverArguments(GenericParamSymbol[] generics, IReadOnlyList<LyrType?> args, IReadOnlyList<TypeNode> written)
    {
        for (var i = 0; i < generics.Length && i < args.Count && i < written.Count; i++)
            if (args[i] is NeverType) CheckNeverArgument(generics[i], written[i].Span);
    }

    /// <summary>A generic block's parameters read as its target's own: <c>extend&lt;U&gt;
    /// Box&lt;U&gt;</c> answers in its <c>U</c>, and the type's answer is asked in Box's own <c>T</c>.
    /// <c>null</c> for a block with no parameters.</summary>
    private Dictionary<GenericParamSymbol, LyrType>? BlockToTarget(ExtensionBlock block, TypeSymbol target)
    {
        if (block.Generics.Length == 0 || BlockTargetType(block) is not GenericInstance written) return null;
        var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < written.Arguments.Length && i < target.Generics.Length; i++)
            if (written.Arguments[i] is TypeParamType tp) map[tp.Param] = new TypeParamType(target.Generics[i]);
        return map;
    }

    /// <param name="toTarget">A generic block's parameters as its target's own, its answers stored in the
    /// type's terms.</param>
    private void BindAssociatedTypes(TypeSymbol ts, TypeNode[] entries, SymbolTable answers, Span at,
        Dictionary<GenericParamSymbol, LyrType>? toTarget = null, ExtensionBlock? block = null)
    {
        var asked = new HashSet<string>(StringComparer.Ordinal);
        var delegates = ReferenceEquals(answers, ts.Members) ? DeclaredDelegates(ts) : null;
        for (var entryIndex = 0; entryIndex < entries.Length; entryIndex++)
        {
            var node = entries[entryIndex];
            var delegatedField = delegates is not null && entryIndex < delegates.Length ? delegates[entryIndex] : null;
            foreach (var (iface, subst) in ClosureOfNode(node))
            {
                // The answer belongs to the conformance INSTANCE: 'Mul<int>' and
                // 'Mul<float>' of one type answer 'Out' each for themselves.
                var instance = Substitute(InstanceOfConformance(iface, subst), SelfMap(iface, SelfType(ts)));
                foreach (var member in iface.Members.Symbols.OfType<AssociatedTypeSymbol>())
                {
                    asked.Add(member.Name);
                    var answer = answers.LookupLocal(member.Name) is AssociatedTypeSymbol own
                        && own.Declaration is AssociatedTypeDecl { Type: { } bound } ? (own, bound) : default;
                    // Answered already: this is a second block of the same conformance, which
                    // coherence refuses as a whole (LYR-SEM0133) — its answers are not
                    // asked again, so the one mistake gets one error.
                    if (_result.AssociatedAnswer(member, ts, instance, exact: true) is not null) continue;
                    if (answer.bound is { } written)
                    {
                        var resolved = ResolveType(written, answers);
                        if (toTarget is not null) resolved = Substitute(resolved, toTarget);
                        _result.BindAssociated(member, ts, instance, resolved, block);
                        _boundChecks.Add((member, resolved, SelfType(ts), answer.own.Declaration?.Span ?? NodeSpan(node), $"'{ts.Name}'"));
                        continue;
                    }
                    if (ReferenceEquals(iface, _closeable) && member.Name == "Error")
                    {
                        if (InferCloseableError(ts, answers, toTarget, member) is { } inferred)
                        {
                            _result.BindAssociated(member, ts, instance, inferred, block);
                            _boundChecks.Add((member, inferred, SelfType(ts), NodeSpan(node), $"'{ts.Name}'"));
                            continue;
                        }
                        if (delegatedField is not null && ts.Members.LookupLocal(delegatedField) is FieldSymbol fs)
                        {
                            _delegatedCloseables.Add((ts, instance, fs, member, NodeSpan(node)));
                            continue;
                        }
                    }
                    if (member.Declaration is AssociatedTypeDecl { Type: { } fallback })
                    {
                        _result.BindAssociated(member, ts, instance, Substitute(ResolveType(fallback, DeclarationScope(iface)),
                            WithSelf(subst, iface, SelfType(ts))), block);
                        continue;
                    }
                    _de.Report("LYR-SEM0128", Severity.Error, NodeSpan(node),
                        $"'{ts.Name}' does not say what '{iface.Name}'s associated type '{member.Name}' is — write 'type {member.Name} = …;'");
                    _result.BindAssociated(member, ts, instance, LyrType.Error, block);
                }
            }
        }
        foreach (var own in answers.Symbols.OfType<AssociatedTypeSymbol>())
        {
            if (!asked.Contains(own.Name))
                _de.Report("LYR-SEM0129", Severity.Error, own.Declaration?.Span ?? at,
                    $"'type {own.Name}' answers no interface — none that '{ts.Name}' conforms to here declares an associated type '{own.Name}'");
            RefuseAnswerBound(own);
        }
    }

    /// <summary>An interface's associated type of that name, its parents' included.</summary>
    private AssociatedTypeSymbol? FindAssociated(TypeSymbol iface, string name)
    {
        foreach (var part in Conformance.WithParents(iface, _binding))
            if (part.Members.LookupLocal(name) is AssociatedTypeSymbol member) return member;
        return null;
    }

    /// <summary>
    /// <c>T.Item</c>, <c>Self.Item</c>, <c>P.Item</c>: the associated type named off a
    /// type parameter (through its constraints, or the interface it is the <c>Self</c> of), or
    /// off a concrete type (its answer).
    /// </summary>
    private LyrType ResolveAssociated(Symbol head, string name, Span span)
    {
        if (head is ImportBindingSymbol ib) head = ib.Target;
        switch (head)
        {
            case GenericParamSymbol gp:
            {
                IEnumerable<TypeSymbol> interfaces = gp.SelfOf is { } self
                    ? Conformance.WithParents(self, _binding)
                    : gp.Constraints.OfType<NamedType>().SelectMany(c => ClosureOfNode(c).Select(p => p.iface));
                foreach (var iface in interfaces)
                    if (iface.Members.LookupLocal(name) is AssociatedTypeSymbol member)
                        return new AssocOf(new TypeParamType(gp), member);
                return Report(span, "LYR-SEM0128",
                    gp.SelfOf is { } owner
                        ? $"'{owner.Name}' declares no associated type '{name}'"
                        : $"no constraint of '{gp.Name}' declares an associated type '{name}' — constrain it by an interface that does");
            }
            case TypeSymbol { Kind: TypeSymbolKind.Interface } iface:
                return Report(span, "LYR-SEM0128",
                    $"'{iface.Name}.{name}' names the associated type of no type in particular — name the type parameter, 'T.{name}', or the conforming type");
            case TypeSymbol ts:
            {
                foreach (var (iface, _) in InterfacesOf(ts))
                    if (iface.Members.LookupLocal(name) is AssociatedTypeSymbol member)
                        return ResolveAssociated(SelfType(ts), member);
                return Report(span, "LYR-SEM0128", $"'{ts.Name}' has no associated type '{name}'");
            }
            default:
                return Report(span, "LYR-SEM0011", $"unresolved type '{head.Name}.{name}'");
        }
    }

    /// <summary>A further step of a path, <c>A.Iter.Item</c> (05 §8 rule 4): the associated type
    /// of that name of what the path has reached — through the bound while that is an open
    /// question, the answer on a type.</summary>
    private LyrType ResolveAssociatedOn(LyrType reached, string name, Span span)
    {
        switch (reached)
        {
            case TypeParamType tp:
                return ResolveAssociated(tp.Param, name, span);
            case AssocOf assoc:
                foreach (var (iface, _) in AssocBoundClosure(assoc))
                    if (iface.Members.LookupLocal(name) is AssociatedTypeSymbol member)
                        return new AssocOf(assoc, member);
                return Report(span, "LYR-SEM0128",
                    $"'{TypeFacts.Display(assoc)}' has no associated type '{name}' — "
                    + (assoc.Member.Bounds.Length == 0
                        ? $"'{assoc.Member.Owner?.Name}.{assoc.Member.Name}' has no bound to declare one"
                        : $"the bound of '{assoc.Member.Owner?.Name}.{assoc.Member.Name}' declares none"));
            default:
                if (TypeFacts.SymbolOf(reached) is { } ts)
                    foreach (var (iface, _) in InterfacesOf(ts))
                        if (iface.Members.LookupLocal(name) is AssociatedTypeSymbol member)
                            return ResolveAssociated(reached, member);
                return Report(span, "LYR-SEM0128", $"'{TypeFacts.Display(reached)}' has no associated type '{name}'");
        }
    }

    // --- generic call inference and constraint satisfaction ---

    // Resolves type parameters: the parameter carries T, the argument is concrete. The first binding
    // wins; contradictions such as pair(1, "x") surface later in CheckCallArgs as type errors.
    /// <summary>
    /// Binds type parameters by running the parameter type and the argument type against each other.
    /// </summary>
    /// <remarks>
    /// <para>The unification is STRUCTURAL: it compares shapes. That covers everything that nests
    /// like a tree — <c>T[]</c> against <c>int[]</c>, <c>fn(T) -&gt; bool</c> against
    /// <c>fn(int) -&gt; bool</c>, <c>Box&lt;T&gt;</c> against <c>Box&lt;int&gt;</c>.</para>
    /// <para>CONFORMANCE is not structural: between <c>RangeIterator</c> and
    /// <c>Iterator&lt;int&gt;</c> there is no similarity of shape but a declaration
    /// (<c>class RangeIterator :: [Iterator&lt;int&gt;]</c>). The last case below looks it up.</para>
    /// </remarks>
    private void UnifyInfer(LyrType param, LyrType arg, Dictionary<GenericParamSymbol, LyrType> map,
        Span argSpan)
    {
        switch (param)
        {
            case TypeParamType tp:
                if (!arg.IsError) map.TryAdd(tp.Param, arg);
                break;
            case ArrayOf pa when arg is ArrayOf aa: UnifyInfer(pa.Element, aa.Element, map, argSpan); break;
            case InlineArrayOf pi when arg is InlineArrayOf ai && pi.Length == ai.Length:
                UnifyInfer(pi.Element, ai.Element, map, argSpan); break;
            case SliceOf ps when arg is SliceOf or ArrayOf:
                UnifyInfer(ps.Element, arg is SliceOf sa ? sa.Element : ((ArrayOf)arg).Element, map, argSpan); break;
            case Optional po when arg is Optional ao: UnifyInfer(po.Inner, ao.Inner, map, argSpan); break;
            // A plain value where '?U' is asked binds 'U' with it, the widening an assignment makes:
            // 'orNone(3)' is 'orNone<int>'. 'null' says nothing about 'U'.
            case Optional po when arg is not NullType: UnifyInfer(po.Inner, arg, map, argSpan); break;
            case TupleOf pt when arg is TupleOf at && pt.Elements.Length == at.Elements.Length:
                for (var i = 0; i < pt.Elements.Length; i++) UnifyInfer(pt.Elements[i], at.Elements[i], map, argSpan);
                break;
            case GenericInstance pg when arg is GenericInstance ag
                && ReferenceEquals(pg.Definition, ag.Definition) && pg.Arguments.Length == ag.Arguments.Length:
                for (var i = 0; i < pg.Arguments.Length; i++) UnifyInfer(pg.Arguments[i], ag.Arguments[i], map, argSpan);
                break;
            case FnType pf when arg is FnType af && pf.Parameters.Length == af.Parameters.Length:
                for (var i = 0; i < pf.Parameters.Length; i++) UnifyInfer(pf.Parameters[i], af.Parameters[i], map, argSpan);
                UnifyInfer(pf.Return, af.Return, map, argSpan);
                // A set written as one type parameter, 'throws E', takes the argument's:
                // nothing thrown binds 'never', one type binds it, several the set of them. The
                // first binding wins, as for every parameter.
                if (pf.Throws is [TypeParamType thrownBy] && !map.ContainsKey(thrownBy.Param) && !af.Throws.Any(t => t.IsError))
                    map[thrownBy.Param] = ThrownSet.Of(af.Throws, ErrorRoot ?? LyrType.Error);
                break;
            case CoroutineOf pc when arg is CoroutineOf ac:
                UnifyInfer(pc.Yield, ac.Yield, map, argSpan);
                UnifyInfer(pc.Result, ac.Result, map, argSpan);
                break;

            // 'Iterator<T>' against 'RangeIterator': the parameter is an instance of an INTERFACE and
            // the argument a type satisfying it. Structurally the two have nothing in common; the
            // connection stands in the argument's declaration.
            //
            // Without this case 'T' stays unbound, and silently: the sema reports nothing and only
            // the lowering finds '<error>' as a type argument. Affected is every generic function
            // whose type parameter occurs in the interface parameter ONLY.
            case GenericInstance { Definition.Kind: TypeSymbolKind.Interface } pi:
                UnifyThroughConformance(pi, arg, map, argSpan);
                break;
        }
    }

    /// <summary>Looks up the conformance to <paramref name="wanted"/> in the argument type and
    /// unifies its type arguments against the written ones.
    ///
    /// <para>SEVERAL conformances to the wanted interface do not choose (LYR-SEM0092, §8.3 rule 4):
    /// the order of a <c>::</c> list must never decide a call, and it did — the same call compiled
    /// or failed depending on which conformance stood first. The open type parameters are bound to
    /// <see cref="ErrorType"/> so the report stays the one sentence: no SEM0060 about the parameter
    /// behind it, no assignment error about an argument the error already explains.</para></summary>
    private void UnifyThroughConformance(GenericInstance wanted, LyrType arg,
        Dictionary<GenericParamSymbol, LyrType> map, Span argSpan)
    {
        // Nothing open, nothing to choose: with 'pick<int>(t, …)' the written argument has
        // already bound T (rule 1), and several conformances stop mattering — the argument is
        // checked against the substituted parameter like any other.
        if (!HasOpenParam(wanted, map)) return;
        if (TypeFacts.SymbolOf(arg) is not { } symbol) return;

        // If the argument is itself an instance ('ArrayIterator<string>'), its substitution has to go
        // on top: the DEFINITION's conformance list says 'Iterator<T>' with the class's type
        // parameter, not 'Iterator<string>'. Without this step a type parameter comes out instead of
        // a concrete type.
        var ofInstance = arg is GenericInstance gi ? SubstMap(gi) : EmptySubst;

        // All conformances to the wanted interface, not the first: InterfacesOf deduplicates by
        // INSTANCE across the type's list and its visible extend blocks, so two hits are genuinely
        // two different conformances.
        var hits = new List<Dictionary<GenericParamSymbol, LyrType>>();
        foreach (var (iface, subst) in InterfacesOf(symbol))
            if (ReferenceEquals(iface, wanted.Definition))
                hits.Add(subst);

        if (hits.Count > 1)
        {
            var instances = hits.Select(subst => TypeFacts.Display(
                new GenericInstance(wanted.Definition, wanted.Definition.Generics
                    .Select(g => subst.TryGetValue(g, out var b) ? Substitute(b, ofInstance) : LyrType.Error)
                    .ToArray())));
            var count = hits.Count == 2 ? "twice" : $"{hits.Count} times";
            _de.Report("LYR-SEM0092", Severity.Error, argSpan,
                $"'{TypeFacts.Display(arg)}' conforms to '{wanted.Definition.Name}' {count} — as "
                + string.Join(" and as ", instances.Select(i => $"'{i}'"))
                + " — and inference through a conformance does not choose; write the type argument "
                + "explicitly");
            BindOpenParamsToError(wanted, map);
            return;
        }

        if (hits.Count == 1)
        {
            // 'subst' maps the INTERFACE's generics onto what stood in the '::'. Walking both in the
            // same order, 'Iterator<T>' against '{T_iface -> int}' binds the calling function's T to
            // int.
            var subst = hits[0];
            var n = Math.Min(wanted.Definition.Generics.Length, wanted.Arguments.Length);
            for (var i = 0; i < n; i++)
                if (subst.TryGetValue(wanted.Definition.Generics[i], out var bound))
                    UnifyInfer(wanted.Arguments[i], Substitute(bound, ofInstance), map, argSpan);
        }
    }

    /// <summary>Does this type mention a type parameter the mapping has not bound yet?</summary>
    private static bool HasOpenParam(LyrType t, Dictionary<GenericParamSymbol, LyrType> map) => t switch
    {
        TypeParamType tp => !map.ContainsKey(tp.Param),
        AssocOf a => HasOpenParam(a.Base, map),
        Optional o => HasOpenParam(o.Inner, map),
        ArrayOf a => HasOpenParam(a.Element, map),
        SliceOf s => HasOpenParam(s.Element, map),
        InlineArrayOf ia => HasOpenParam(ia.Element, map),
        TupleOf tu => tu.Elements.Any(e => HasOpenParam(e, map)),
        FnType f => f.Parameters.Any(p => HasOpenParam(p, map)) || HasOpenParam(f.Return, map)
                    || f.Throws.Any(t => HasOpenParam(t, map)),
        GenericInstance g => g.Arguments.Any(a => HasOpenParam(a, map)),
        RangeOf r => HasOpenParam(r.Element, map),
        CoroutineOf c => HasOpenParam(c.Yield, map) || HasOpenParam(c.Result, map),
        ThrownSet set => set.Members.Any(m => HasOpenParam(m, map)),
        _ => false,
    };

    /// <summary>Binds every type parameter still open inside <paramref name="wanted"/> to
    /// <see cref="ErrorType"/> — the "already reported here" marker that keeps the downstream
    /// checks quiet.</summary>
    private static void BindOpenParamsToError(LyrType wanted, Dictionary<GenericParamSymbol, LyrType> map)
    {
        switch (wanted)
        {
            case TypeParamType tp: map.TryAdd(tp.Param, LyrType.Error); break;
            case Optional o: BindOpenParamsToError(o.Inner, map); break;
            case ArrayOf a: BindOpenParamsToError(a.Element, map); break;
            case SliceOf s: BindOpenParamsToError(s.Element, map); break;
            case InlineArrayOf ia: BindOpenParamsToError(ia.Element, map); break;
            case TupleOf t: foreach (var e in t.Elements) BindOpenParamsToError(e, map); break;
            case FnType f:
                foreach (var p in f.Parameters) BindOpenParamsToError(p, map);
                BindOpenParamsToError(f.Return, map);
                foreach (var t in f.Throws) BindOpenParamsToError(t, map);
                break;
            case GenericInstance g: foreach (var a in g.Arguments) BindOpenParamsToError(a, map); break;
            case RangeOf r: BindOpenParamsToError(r.Element, map); break;
            case CoroutineOf c: BindOpenParamsToError(c.Yield, map); BindOpenParamsToError(c.Result, map); break;
            case ThrownSet set: foreach (var m in set.Members) BindOpenParamsToError(m, map); break;
        }
    }

    /// <summary>
    /// Is there an <see cref="ErrorType"/> anywhere inside this type?
    /// </summary>
    /// <remarks>
    /// <para><c>IsError</c> alone is not enough: a block lambda whose returns disagree has the type
    /// <c>fn(int) -&gt; &lt;error&gt;</c> — intact outside, broken inside. The cause is already
    /// reported, and a second line about a type argument that cannot be inferred would bury it.</para>
    /// </remarks>
    private static bool ContainsError(LyrType type) => type switch
    {
        AssocOf a => ContainsError(a.Base),
        ErrorType => true,
        Optional o => ContainsError(o.Inner),
        ArrayOf a => ContainsError(a.Element),
        SliceOf s => ContainsError(s.Element),
        InlineArrayOf ia => ContainsError(ia.Element),
        TupleOf t => t.Elements.Any(ContainsError),
        FnType f => f.Parameters.Any(ContainsError) || ContainsError(f.Return) || f.Throws.Any(ContainsError),
        GenericInstance g => g.Arguments.Any(ContainsError),
        RangeOf r => ContainsError(r.Element),
        CoroutineOf c => ContainsError(c.Yield) || ContainsError(c.Result),
        ThrownSet set => set.Members.Any(ContainsError),
        _ => false,
    };

    /// <summary>
    /// A function's type parameter bound through the fixation of another's constraint, as a block's
    /// is: in <c>fn f&lt;I :: [Iterator&lt;Item = T&gt;], T&gt;(it: I)</c> the argument binds <c>I</c>,
    /// and <c>T</c> is the answer <c>I</c>'s conformance gives — matched against the fixed type
    /// where that is a structure, <c>Item = (K, V)</c>. Only what the arguments left open is bound.
    /// </summary>
    private void BindThroughFixations(GenericParamSymbol[] generics, Dictionary<GenericParamSymbol, LyrType> map)
    {
        foreach (var from in generics)
        {
            if (!map.TryGetValue(from, out var source) || Unfixed(source) is not null) continue;
            foreach (var c in from.Constraints)
            {
                if (ResolveType(c, _currentModule?.Members ?? _comp.Builtins) is not GenericInstance { Fixations: { } fixations }) continue;
                foreach (var (member, fixedTo) in fixations)
                {
                    if (!generics.Any(g => !ReferenceEquals(g, from) && !map.ContainsKey(g) && MentionsParam(fixedTo, g))) continue;
                    var answer = ResolveAssociated(source, member);
                    if (answer.IsError) continue;
                    if (fixedTo is TypeParamType { Param: var p }) map.TryAdd(p, answer);
                    else
                    {
                        var bound = new Dictionary<GenericParamSymbol, LyrType>(map, ReferenceEqualityComparer.Instance);
                        if (TypeFacts.Match(fixedTo, answer, bound))
                            foreach (var (g, t) in bound) map.TryAdd(g, t);
                    }
                }
            }
        }
    }

    private Dictionary<GenericParamSymbol, LyrType>? OwnerSubstitutionForCall(
        CallExpr call, FunctionSymbol? fsym, ExtensionBlock? owningBlock, Dictionary<GenericParamSymbol, LyrType>? inferred = null)
    {
        if (call.Callee is not MemberExpr { Target: var receiverExpr }) return null;
        var recvType = _result.TypeOf(receiverExpr);
        if (recvType is NonValueType { Instance: { } written }) recvType = written;
        if (owningBlock is not null)
            return BlockSubstitution(owningBlock, recvType, open: true);
        if (recvType is GenericInstance gi && fsym is not null
            && gi.Definition.Members.OverloadsLocal(fsym.Name).Any(m => ReferenceEquals(m, fsym)))
            return SubstMap(gi);
        if (inferred is not null && recvType is NonValueType { Symbol: TypeSymbol { Generics.Length: > 0 } ownerType })
        {
            var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
            foreach (var gp in ownerType.Generics)
                if (inferred.TryGetValue(gp, out var bound)) map[gp] = bound;
            return map.Count > 0 ? map : null;
        }
        return null;
    }

    /// <returns>Whether every argument met its bounds.</returns>
    private bool CheckConstraints(GenericParamSymbol[] generics, LyrType[] args, Span span,
        Dictionary<GenericParamSymbol, LyrType>? around = null, TypeNode[]? writtenArgs = null)
    {
        var n = Math.Min(generics.Length, args.Length);

        // The FULL mapping rather than one parameter at a time: a constraint may name the other type
        // parameters (`<K, V :: [Map<K, V>]>`), and without the other bindings `Map<K, V>` could not
        // resolve to `Map<string, int>` — and those of the block around the member, which its
        // receiver bound.
        var map = around is null
            ? new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance)
            : new Dictionary<GenericParamSymbol, LyrType>(around, ReferenceEqualityComparer.Instance);
        for (var i = 0; i < n; i++) map[generics[i]] = args[i];

        var met = true;
        for (var i = 0; i < n; i++)
        {
            var argAt = writtenArgs is not null && i < writtenArgs.Length && writtenArgs[i].Span.File.IsValid
                ? writtenArgs[i].Span
                : span;
            met &= CheckSatisfies(generics[i], args[i], map, argAt);
        }
        return met;
    }

    private void CheckInferredConstraints(GenericParamSymbol[] generics, Dictionary<GenericParamSymbol, LyrType> map, Span span,
        GenericParamSymbol[]? ownerGenerics = null, TypeNode[]? writtenArgs = null)
    {
        foreach (var g in generics)
            if (map.TryGetValue(g, out var arg))
            {
                var argAt = span;
                if (ownerGenerics is not null && writtenArgs is not null)
                {
                    var idx = Array.IndexOf(ownerGenerics, g);
                    if (idx >= 0 && idx < writtenArgs.Length && !IsPlaceholder(writtenArgs[idx]) && writtenArgs[idx].Span.File.IsValid)
                        argAt = writtenArgs[idx].Span;
                }
                CheckSatisfies(g, arg, map, argAt);
            }
    }

    /// <summary>
    /// Does <paramref name="arg"/> satisfy the constraints of <paramref name="param"/>?
    /// </summary>
    /// <param name="substitution">The bindings of all type parameters at this call site. A constraint
    /// carries its own type argument (`&lt;T :: [Eq&lt;T&gt;]&gt;`), and `Eq&lt;T&gt;` only becomes the
    /// question actually asked once `T := int`.</param>
    private bool CheckSatisfies(GenericParamSymbol param, LyrType arg,
        Dictionary<GenericParamSymbol, LyrType> substitution, Span span)
    {
        var met = true;
        foreach (var c in param.Constraints)
        {
            if (ConstraintInterface(c) is not { } iface) continue;

            // The constraint as a TYPE rather than only as a symbol: 'Src<string>' and 'Src<int>' are
            // the same symbol and different requirements.
            var wanted = Substitute(
                ResolveType(c, _currentModule?.Members ?? _comp.Builtins), substitution);

            if (Satisfies(arg, iface, wanted)) continue;

            met = false;
            _de.Report(new Diagnostic("LYR-SEM0028", Severity.Error, span,
                $"type '{TypeFacts.Display(arg)}' does not satisfy constraint "
                + $"'{TypeFacts.Display(wanted)}' on '{param.Name}'")
            {
                Labels = c.Span.File.IsValid ? [new LabeledSpan(c.Span, $"constraint on '{param.Name}' declared here")] : null,
            });
        }
        return met;
    }

    private TypeSymbol? ConstraintInterface(TypeNode c) => Conformance.InterfaceOf(c, _binding);

    // Does arg satisfy the constraint iface? User types through their declared interface list, a type
    // parameter through its own constraints, and a BUILTIN through a visible 'extend int :: [I]' —
    // the same question as for every other type, answered by the same function.
    /// <param name="wanted">The interface WITH ITS TYPE ARGUMENTS, such as <c>Src&lt;string&gt;</c>.
    /// <c>iface</c> alone would be the symbol <c>Src</c>, under which <c>Ones :: [Src&lt;int&gt;]</c>
    /// would satisfy a <c>Src&lt;string&gt;</c> too.</param>
    private bool Satisfies(LyrType arg, TypeSymbol iface, LyrType wanted)
    {
        StackGuard.Check("checking a constraint");
        if (IsAtomicReference(arg, iface)) return true;
        // An associated type a constraint fixes is its answer in the instance asked for too (05 §8
        // rule 5): 'FromIterator<I.Item>' under 'I :: [Iterator<Item = T>]' is 'FromIterator<T>'.
        if (MentionsAssoc(wanted) && ReduceFixed(wanted) is var reduced && !LyrType.Equal(reduced, wanted))
            wanted = reduced;
        return SatisfiesOnce(arg, iface, wanted);
    }

    /// <summary>
    /// std.sync's <c>AtomicValue</c> (spec 10 §8 rule 1): besides <c>int</c> and
    /// <c>bool</c>, which conform through their blocks, every class and every optional of one — a
    /// reference is one word the machine reads and writes in one step, and no block names every
    /// class. Any other optional is a flag beside a value: two words.
    /// </summary>
    private static bool IsAtomicReference(LyrType arg, TypeSymbol iface) =>
        iface.Home is { FullName: "std.sync" } && iface.Name == "AtomicValue"
        && IsClassReference(arg is Optional optional ? optional.Inner : arg);

    private static bool IsClassReference(LyrType type) =>
        type is NamedRef { Symbol.Kind: TypeSymbolKind.Class } or GenericInstance { Definition.Kind: TypeSymbolKind.Class };

    private bool SatisfiesOnce(LyrType arg, TypeSymbol iface, LyrType wanted) => arg switch
    {
        NamedRef nr => IsTheConstraint(nr, nr.Symbol, iface, wanted)
                       || ImplementsWithExtensions(nr.Symbol, iface, wanted, EmptySubst),

        // For an instance its own arguments count: 'class Box<T> :: [Src<T>]' satisfies exactly
        // 'Src<int>' for 'Box<int>'.
        GenericInstance gi => IsTheConstraint(gi, gi.Definition, iface, wanted)
                              || ImplementsWithExtensions(gi.Definition, iface, wanted, SubstMap(gi)),

        TypeParamType tp => tp.Param.Constraints.Any(c =>
            NodeReaches(c, _currentModule?.Members ?? _comp.Builtins, iface, wanted, EmptySubst, tp))
            || BlockConforms(tp, iface, wanted, shapes: false),

        PrimitiveType prim when BuiltinSymbol(prim) is { } builtin =>
            ImplementsWithExtensions(builtin, iface, wanted, EmptySubst),

        // A view conforms through std.core's blocks on it, as a string does.
        StringViewType when _stringView is { } view => ImplementsWithExtensions(view, iface, wanted, EmptySubst),

        // 'never' has no value and so every conformance vacuously: 'E = never', what a set of
        // nothing binds, satisfies 'E :: [Error]'.
        NeverType => true,

        // A set conforms as its value does, and that is its root: '[IoError, ParseError]' is
        // an 'Error', and not a 'Debug' because both members are.
        ThrownSet set => Satisfies(set.Root, iface, wanted),

        // An associated type through a constraint conforms to what its bound reaches —
        // through a blanket block too, as a type parameter does — and to nothing else:
        // its answer is anybody's until the type is known.
        AssocOf assoc => AssocReaches(assoc, iface, wanted) || BlockConforms(assoc, iface, wanted, shapes: false),

        // A coroutine is an iterator of what it yields and Closeable, built in — the
        // blanket block makes it Iterable — and conforms to nothing else: it passed every
        // constraint here before.
        CoroutineOf co => CoroutineConforms(co, iface, wanted) || BlockConforms(co, iface, wanted, shapes: true),

        // A shape conforms through a block that names the interface, and no other way (05 §13
        // rule 6): what passed every constraint here before failed in the lowering.
        ArrayOf or SliceOf or InlineArrayOf or Optional or TupleOf or FnType => BlockConforms(arg, iface, wanted, shapes: true),

        // 'null' alone is no type a constraint could hold for: bound as a type argument it passed
        // every one and failed in the lowering. A name that is no value is reported
        // where it stands.
        NullType or NonValueType => false,

        // An error was reported where it arose.
        ErrorType => true,

        // Nothing else passes unasked.
        _ => false,
    };

    /// <summary>std.core's <c>Join</c> of each compilation, with the root it reduces to.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TypeSymbol, TypeSymbol> JoinRoots = new();

    /// <summary>
    /// The join of two thrown types, std.core's <c>Join&lt;A, B&gt;</c>,
    /// once both are known: one type where they are one, the other where one is <c>never</c>, the
    /// set of both where they differ. Open, it stays as it is.
    /// </summary>
    internal static LyrType ReduceJoin(GenericInstance gi)
    {
        if (gi.Arguments.Length != 2 || !JoinRoots.TryGetValue(gi.Definition, out var root)) return gi;
        var (a, b) = (gi.Arguments[0], gi.Arguments[1]);
        if (Open(a) || Open(b)) return gi;
        return ThrownSet.Of([a, b], new NamedRef(root));

        static bool Open(LyrType t) => t is TypeParamType or AssocOf
            || t is GenericInstance g && g.Arguments.Any(Open) || t is Optional { Inner: var inner } && Open(inner);
    }

    /// <summary>Whether the type is an unreduced join, whose parts it covers.</summary>
    internal static bool IsOpenJoin(LyrType t) =>
        t is GenericInstance { Arguments.Length: 2 } gi && JoinRoots.TryGetValue(gi.Definition, out _);

    /// <summary>A coroutine's built-in conformances: <c>Iterator</c> with its answers —
    /// a fixation must name them — and <c>Closeable</c> where std.task gives its close.</summary>
    private bool CoroutineConforms(CoroutineOf co, TypeSymbol iface, LyrType wanted)
    {
        if (ReferenceEquals(iface, _closeable))
        {
            if (_cancelled is null) return false;
            return wanted is not GenericInstance { Fixations: { } closeFixations }
                   || closeFixations.All(f => CoroutineAnswer(co, f.Member) is { } answer && LyrType.Equal(answer, f.Type));
        }
        if (!ReferenceEquals(iface, _coreIterator)) return false;
        if (wanted is not GenericInstance { Fixations: { } fixations }) return true;
        return fixations.All(f => CoroutineAnswer(co, f.Member) is { } answer && LyrType.Equal(answer, f.Type));
    }

    /// <summary>A coroutine's answers as an iterator or closeable: its <c>Item</c> what it yields,
    /// its <c>Error</c> what it throws, <c>never</c> where nothing, the set where several — as an
    /// inferred <c>E</c> binds them.</summary>
    internal static LyrType? CoroutineAnswer(CoroutineOf co, AssociatedTypeSymbol member) =>
        member.Owner switch
        {
            { Name: "Iterator", Kind: TypeSymbolKind.Interface } => member.Name switch
            {
                "Item" => co.Yield,
                "Error" => ThrownSet.Of(co.Throws, member.Bounds.FirstOrDefault() ?? LyrType.Error),
                _ => null,
            },
            { Name: "Closeable", Kind: TypeSymbolKind.Interface } when member.Name == "Error" =>
                ThrownSet.Of(co.Throws, member.Bounds.FirstOrDefault() ?? LyrType.Error),
            _ => null,
        };

    /// <summary>
    /// The argument IS the interface the constraint names.
    ///
    /// <para>Asked first because the walk below cannot answer it: it reads the interfaces a type
    /// DECLARES, which for an interface are its parents — so <c>Named</c> found everything above
    /// <c>Named</c> and never <c>Named</c> itself. A value of an interface type could therefore not
    /// be passed to <c>fn show&lt;T :: [Named]&gt;</c>, and said so in the one sentence that cannot
    /// be true: "type 'Named' does not satisfy constraint 'Named' on 'T'".</para>
    ///
    /// <para>It is sound for the same reason the constraint exists: the constraint promises the
    /// members, and an interface value carries a table of exactly those. The call inside the
    /// generic becomes a virtual dispatch rather than a direct one, which is what an interface
    /// value is for.</para>
    ///
    /// <para>The type arguments still have to line up — <c>Src&lt;int&gt;</c> is not
    /// <c>Src&lt;string&gt;</c> — so the same <c>Matches</c> decides it as everywhere else.</para>
    /// </summary>
    private static bool IsTheConstraint(LyrType arg, TypeSymbol ts, TypeSymbol iface, LyrType wanted) =>
        ReferenceEquals(ts, iface) && (Matches(arg, EmptySubst, wanted)
            // A value with its associated types fixed is a value of its interface: what a
            // constraint fixes as well, it answers alike — 'Iterator<Item = int>' is an 'Iterator',
            // and an 'Iterator<Item = int>', and no 'Iterator<Item = string>'.
            || arg is GenericInstance { Fixations.Length: > 0 } fixedArg
               && Matches(WithoutFixations(fixedArg), EmptySubst, WithoutFixations(wanted))
               && (wanted is not GenericInstance { Fixations: { } asked }
                   || asked.All(w => LyrType.Equal(ResolveAssociated(fixedArg, w.Member), w.Type))));

    // Conformance through the declared interfaces OR a visible `extend T :: [I]` block — each
    // reaching through its parents: declaring the child implies the whole chain.
    private bool ImplementsWithExtensions(TypeSymbol ts, TypeSymbol iface, LyrType wanted,
        Dictionary<GenericParamSymbol, LyrType> ofInstance)
    {
        var self = Substitute(SelfType(ts), ofInstance);
        foreach (var node in DeclaredInterfaceNodes(ts))
            if (NodeReaches(node, DeclarationScope(ts), iface, wanted, ofInstance, self))
                return true;

        foreach (var block in _comp.Extensions.Blocks)
        {
            if (!ReferenceEquals(block.Target, ts)) continue;
            if (!Reaches(block)) continue;
            if (block.Decl.Target is not NamedType { TypeArguments.Length: > 0 })
            {
                foreach (var node in block.Decl.Interfaces)
                    if (NodeReaches(node, DeclarationScope(ts), iface, wanted, ofInstance, self))
                        return true;
                continue;
            }
            // A block on an INSTANCE — 'List<int>', or 'List<T>' with the block's own
            // parameters — reaches where its target matches the instance and its constraints hold
            // for what the match bound; the lowering builds a row for exactly the instances
            // proved here.
            if (!CouldGive(block, iface) || BlockSubstitution(block, self, wanted) is not { } blockMap) continue;
            foreach (var node in block.Decl.Interfaces)
                if (NodeReaches(node, block.MethodScope, iface, wanted, blockMap, self))
                {
                    _result.RecordBlockConformance(self, iface, block);
                    return true;
                }
        }
        return BlockConforms(self, iface, wanted, shapes: false);
    }

    /// <summary>
    /// Whether one of a block's interfaces has <paramref name="iface"/> in its chain — what
    /// <see cref="NodeReaches"/> asks first of every node. Asked before the block's substitution,
    /// which matches its target and checks its constraints: a block of the library rarely gives the
    /// interface asked for, and matching each of them first made the question of a conformance
    /// the costliest part of every analysis.
    /// </summary>
    private bool CouldGive(ExtensionBlock block, TypeSymbol iface)
    {
        foreach (var node in block.Decl.Interfaces)
            if (Conformance.InterfaceOf(node, _binding) is { } direct && ChainOf(direct).Contains(iface))
                return true;
        return false;
    }

    /// <summary>An interface and its transitive parents, worked out once per check.</summary>
    private HashSet<TypeSymbol> ChainOf(TypeSymbol iface)
    {
        if (!_chains.TryGetValue(iface, out var chain))
            _chains[iface] = chain = new HashSet<TypeSymbol>(Conformance.WithParents(iface, _binding), ReferenceEqualityComparer.Instance);
        return chain;
    }

    private readonly Dictionary<TypeSymbol, HashSet<TypeSymbol>> _chains = new(ReferenceEqualityComparer.Instance);

    private static bool IsShape(LyrType type) => type is ArrayOf or SliceOf or InlineArrayOf or Optional or TupleOf or FnType;

    /// <summary>Set while asking whether a type conforms without a shape's or a blanket block.</summary>
    private bool _withoutBlocks;

    /// <summary>The blocks being asked whether they reach a type, so a blanket conformance that
    /// needs itself (<c>extend&lt;T :: [J]&gt; T :: [J]</c>, or two that need each other) answers no
    /// rather than asking forever.</summary>
    private readonly HashSet<(ExtensionBlock Block, string Type)> _blockProbes = new();

    /// <summary>
    /// A conformance a block gives where no symbol stands for the target (05 §13 rules 6, 8): a
    /// blanket block, reaching every type its constraints admit, and — for a shape — a block on
    /// its constructor. The match binds the block's parameters, the constraints hold for them, and
    /// the lowering builds on what is recorded here.
    /// </summary>
    private bool BlockConforms(LyrType type, TypeSymbol iface, LyrType wanted, bool shapes)
    {
        if (_withoutBlocks) return false;
        foreach (var block in _comp.Extensions.Blocks)
        {
            if (block.Decl.Interfaces.Length == 0) continue;
            if (!(block.IsBlanketTarget || (shapes && IsShapeBlock(block))))
                continue;
            if (!Reaches(block)) continue;
            if (!CouldGive(block, iface)) continue;
            var probe = (block, TypeFacts.Display(type));
            if (!_blockProbes.Add(probe)) continue;
            try
            {
                if (BlockSubstitution(block, type, wanted) is not { } map) continue;
                foreach (var node in block.Decl.Interfaces)
                    if (NodeReaches(node, block.MethodScope, iface, wanted, map, type))
                    {
                        _result.RecordBlockConformance(type, iface, block);
                        return true;
                    }
            }
            finally { _blockProbes.Remove(probe); }
        }
        return false;
    }

    /// <summary>A block on a shape: a built-in constructor, or the builtin
    /// <c>Slice</c> a view maps to, or <c>Coroutine</c> — types with a symbol and no
    /// declaration, whose instances the sema writes as shapes.</summary>
    private bool IsShapeBlock(ExtensionBlock block) =>
        block.IsConstructorTarget || (block.Target is { } t && (ReferenceEquals(t, _slice) || ReferenceEquals(t, _coroutine)));

    private readonly Dictionary<ExtensionBlock, HashSet<TypeSymbol>> _givenBeside = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The parents a shape's block leaves to another block on the same shape: a block giving
    /// <c>Hashable</c> to a tuple, whose parent <c>Equatable</c> another block gives the tuple under
    /// constraints this block's entail — each interface is synthesized under its own condition,
    /// so a tuple of floats compares and a tuple of strings hashes as well. Such a parent is no part
    /// of this block's chain: its members are not asked of it, coherence does not count it twice,
    /// and a call through it is answered by the other block. A non-generic parent only.
    /// </summary>
    private HashSet<TypeSymbol> ParentsGivenBeside(ExtensionBlock block)
    {
        if (_givenBeside.TryGetValue(block, out var known)) return known;
        var given = new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance);
        _givenBeside[block] = given;
        if (!IsShapeBlock(block) || block.Decl.Interfaces.Length == 0) return given;
        var own = block.Decl.Interfaces.Select(n => Conformance.InterfaceOf(n, _binding)).OfType<TypeSymbol>().ToList();
        var parents = own.SelectMany(i => Conformance.WithParents(i, _binding))
            .Where(p => !own.Any(o => ReferenceEquals(o, p))).ToList();
        if (parents.Count == 0) return given;
        var target = BlockTargetType(block);
        foreach (var other in _comp.Extensions.Blocks)
        {
            if (ReferenceEquals(other, block) || !IsShapeBlock(other) || other.Decl.Interfaces.Length == 0) continue;
            if (ParameterMap(BlockTargetType(other), target) is not { } map || !Entailed(map)) continue;
            foreach (var node in other.Decl.Interfaces)
                if (Conformance.InterfaceOf(node, _binding) is { Generics.Length: 0 } parent
                    && parents.Any(p => ReferenceEquals(p, parent)))
                    given.Add(parent);
        }
        return given;
    }

    /// <summary>How another block's target lies on this one's: each of its type parameters to the
    /// type at the same place; <c>null</c> where the two differ anywhere else.</summary>
    private static Dictionary<GenericParamSymbol, LyrType>? ParameterMap(LyrType from, LyrType to)
    {
        var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        bool Walk(LyrType a, LyrType b)
        {
            switch (a, b)
            {
                case (TypeParamType p, _):
                    if (map.TryGetValue(p.Param, out var bound)) return LyrType.Equal(bound, b);
                    map[p.Param] = b;
                    return true;
                case (TupleOf x, TupleOf y):
                    return x.Elements.Length == y.Elements.Length
                        && x.Elements.Zip(y.Elements).All(e => Walk(e.First, e.Second));
                case (Optional x, Optional y):
                    return Walk(x.Inner, y.Inner);
                case (ArrayOf x, ArrayOf y):
                    return Walk(x.Element, y.Element);
                case (SliceOf x, SliceOf y):
                    return Walk(x.Element, y.Element);
                case (InlineArrayOf x, InlineArrayOf y):
                    return x.Length == y.Length && Walk(x.Element, y.Element);
                default:
                    return LyrType.Equal(a, b);
            }
        }
        return Walk(from, to) ? map : null;
    }

    /// <summary>Whether the other block's constraints hold wherever this one's do: each of its type
    /// parameters, at the type this block has there, meets each of its constraints — a type
    /// parameter of this block through its own constraints and their parents.</summary>
    private bool Entailed(Dictionary<GenericParamSymbol, LyrType> map)
    {
        foreach (var (param, type) in map)
            foreach (var constraint in param.Constraints)
            {
                if (Conformance.InterfaceOf(constraint, _binding) is not { Generics.Length: 0 } wanted) return false;
                var holds = type is TypeParamType here
                    ? here.Param.Constraints.Any(c => Conformance.InterfaceOf(c, _binding) is { } has
                        && Conformance.WithParents(has, _binding).Any(x => ReferenceEquals(x, wanted)))
                    : SatisfiesAt(type, wanted);
                if (!holds) return false;
            }
        return true;
    }

    private (Dictionary<GenericParamSymbol, LyrType> Subst, LyrType[] Opened)? BlockBindingFor(
        ExtensionBlock block, LyrType reached, LyrType? ifaceInstance)
    {
        var saved = _currentModule;
        _currentModule = null;
        try
        {
            if (BlockSubstitution(block, reached, ifaceInstance) is not { } map) return null;
            var opened = OpenParametersOf(block).Where(map.ContainsKey).Select(p => map[p]).ToArray();
            return (map, opened);
        }
        finally { _currentModule = saved; }
    }

    private ExtensionBlock? BlanketBlockOf(LyrType reached, TypeSymbol iface)
    {
        var saved = _currentModule;
        _currentModule = null;
        try
        {
            foreach (var block in _comp.Extensions.Blocks)
            {
                if (!block.IsBlanketTarget || block.Decl.Interfaces.Length == 0 || !CouldGive(block, iface)) continue;
                if (BlockSubstitution(block, reached, new NamedRef(iface), open: true) is null) continue;
                return block;
            }
            return null;
        }
        finally { _currentModule = saved; }
    }

    /// <summary>The conformance question at an instance the lowering reached:
    /// asked outside every module, as <see cref="ConformanceBlockFor"/> is.</summary>
    private bool SatisfiesAt(LyrType concrete, TypeSymbol iface)
    {
        var saved = _currentModule;
        _currentModule = null;
        try { return Satisfies(concrete, iface, new NamedRef(iface)); }
        finally { _currentModule = saved; }
    }

    /// <summary>
    /// For the lowering: the block a call through a constraint reaches on a concrete type where
    /// no symbol of the type holds the conformance (05 §13 rules 6, 8) — a shape's block or a
    /// blanket block, as <see cref="BlockConforms"/> finds it: matching the type, its constraints
    /// holding there, its chain declaring <paramref name="promised"/>. With the block's method of
    /// that name, <c>null</c> where the interface's default stands in for it. <c>null</c>
    /// altogether where the type conforms on its own — its list, a block on it —, which
    /// <see cref="Satisfies"/> asks first as well. Asked again rather than read from a record:
    /// a generic body records its parameters, not what an instance made of them.
    /// </summary>
    private (ExtensionBlock Block, FunctionSymbol? Method, IReadOnlyDictionary<GenericParamSymbol, LyrType> Open)? ConformanceBlockFor(
        LyrType concrete, FunctionSymbol promised, LyrType? wanted)
    {
        var saved = _currentModule;
        _currentModule = null;
        try
        {
            foreach (var block in _comp.Extensions.Blocks)
            {
                if (block.Decl.Interfaces.Length == 0
                    || !(block.IsBlanketTarget || ((IsShape(concrete) || concrete is CoroutineOf) && IsShapeBlock(block))))
                    continue;
                // The instance the constraint asks for binds what only the conformance names (05 §13
                // rule 9); without one such a block reaches the type for no instance in particular.
                if (BlockSubstitution(block, concrete, wanted) is not { } map) continue;
                var open = OpenParametersOf(block).Where(map.ContainsKey).ToDictionary<GenericParamSymbol, GenericParamSymbol, LyrType>(p => p, p => map[p], ReferenceEqualityComparer.Instance);
                foreach (var node in block.Decl.Interfaces)
                {
                    if (Conformance.InterfaceOf(node, _binding) is not { } direct) continue;
                    foreach (var (iface, instance) in InterfaceClosure(direct, ResolveType(node, block.MethodScope)))
                    {
                        if (!ReferenceEquals(iface.Members.LookupLocal(promised.Name), promised)) continue;
                        if (ParentsGivenBeside(block).Contains(iface)) continue;
                        var given = Substitute(Substitute(instance, SelfMap(iface, concrete)), map);
                        bool own;
                        _withoutBlocks = true;
                        try { own = Satisfies(concrete, iface, given); }
                        finally { _withoutBlocks = false; }
                        return own ? null : (block, block.MethodScope.LookupLocal(promised.Name) as FunctionSymbol, open);
                    }
                }
            }
            return null;
        }
        finally { _currentModule = saved; }
    }

    // Does this conformance node reach 'iface' — directly or through a parent — with matching
    // type arguments?
    private bool NodeReaches(TypeNode node, SymbolTable scope, TypeSymbol iface, LyrType wanted,
        Dictionary<GenericParamSymbol, LyrType> ofInstance, LyrType? self = null)
    {
        if (Conformance.InterfaceOf(node, _binding) is not { } direct) return false;
        foreach (var (p, inst) in InterfaceClosure(direct, ResolveType(node, scope)))
        {
            if (!ReferenceEquals(p, iface)) continue;
            // 'Self' on both sides is the conforming type: 'Vec2 :: [Add]' is 'Add<Vec2>'
            // written short, and so is the constraint 'T :: [Add]' at 'T = Vec2'.
            var selfMap = self is null ? EmptySubst : SelfMap(p, self);
            // The fixations are asked below, the arguments here: 'Iterator<Item = int>' names the
            // same conformance as 'Iterator' — on either side, a parent list's 'Neg<Out = Self>'
            // as 'Neg' (05 §8 rule 7).
            var declared = WithoutFixations(inst);
            if (!Matches(Substitute(declared, selfMap), ofInstance, Substitute(WithoutFixations(wanted), selfMap))) continue;
            // A fixation at the constraint, 'T :: [Iterator<Item = int>]', asks the
            // conformer's answer to be that type.
            if (wanted is GenericInstance { Fixations: { Length: > 0 } fixations } && self is not null && self is not TypeParamType)
            {
                var all = true;
                foreach (var (member, fixedTo) in fixations)
                    if (!LyrType.Equal(ResolveAssociated(self, member, Substitute(declared, selfMap)), Substitute(fixedTo, ofInstance))) { all = false; break; }
                if (!all) continue;
            }
            return true;
        }
        return false;
    }

    /// <summary>
    /// Does a declared conformance match what the constraint demands?
    ///
    /// <para>An interface WITHOUT type arguments compares through the symbol — there is nothing to
    /// distinguish there, and <c>ResolveType</c> yields a <c>NamedRef</c>. Only for a generic instance
    /// do the arguments count.</para>
    /// </summary>
    private static bool Matches(LyrType declared, Dictionary<GenericParamSymbol, LyrType> subst,
        LyrType wanted)
    {
        var resolved = Substitute(declared, subst);
        if (resolved is not GenericInstance && wanted is not GenericInstance) return true;
        return LyrType.Equal(resolved, wanted);
    }

    /// <summary>The scope in which a type's conformance list stands; its own type parameters are
    /// visible there (<c>class Box&lt;T&gt; :: [Src&lt;T&gt;]</c>).</summary>
    private SymbolTable DeclarationScope(TypeSymbol ts) => ts.Members;

    private LyrType BindMember(MemberExpr mem, (LyrType type, Symbol? sym) r)
    {
        if (r.sym is not null) _result.BindRef(mem, r.sym);
        return r.type;
    }

    /// <summary>
    /// The symbol a callee expression was bound to, through an import binding to what it imports.
    ///
    /// <para>A question about the table and nothing else. It does NOT answer what kind of thing the
    /// expression is — <c>CheckMember</c> reads that off the type, because the table cannot tell a
    /// type NAME from an expression that builds a value of that type.</para>
    /// </summary>
    private Symbol? TargetSymbol(Expr target)
    {
        var sym = _result.RefOf(target);
        return sym is ImportBindingSymbol ib ? ib.Target : sym;
    }

    /// <summary>Whether the module being checked may name this member — for the sets a
    /// call chooses from, where what may not be named is not there.</summary>
    private bool MayName(Symbol symbol) => _currentModule is null || _comp.Visible(symbol, _currentModule);

    /// <summary>A candidate the lookup of <paramref name="member"/> passed over because this module
    /// cannot see it: a method a block adds to the type in a module not imported here, or one its
    /// module keeps to itself.</summary>
    private DiagnosticNote? HiddenCandidate(TypeSymbol ts, string member) => HiddenCandidate(ts, member, out _);

    private DiagnosticNote? HiddenCandidate(TypeSymbol ts, string member, out string? unimported)
    {
        unimported = null;
        foreach (var ext in _comp.Extensions.MethodsFor(ts))
        {
            if (ext.Symbol.Name != member) continue;
            var at = ext.Symbol.Declaration is FunctionDecl f ? f.NameSpan : default;
            if (!Reaches(ext))
            {
                unimported = ext.Module.FullName;
                return new DiagnosticNote(at, $"'{member}' is added to '{ts.Name}' in module '{ext.Module.FullName}', which this module does not import");
            }
            if (!MayName(ext.Symbol))
                return new DiagnosticNote(at, $"'{member}' is added to '{ts.Name}' in module '{ext.Module.FullName}' and kept there: {_comp.Hidden(ext.Symbol)}");
        }
        return null;
    }

    /// <summary>The edit that writes <c>import M;</c> into the module being checked. It is safe: the
    /// program it is offered for does not compile, and the import only makes visible what the module
    /// asked for by name. <c>null</c> where the file is not the program's own.</summary>
    private Replacement? ImportFix(string module)
    {
        if (_currentModule is not { } current || _comp.Unwatched(current) || _comp.IsNative(current)) return null;
        return ImportSite.Import(_comp.Sources, _comp.AstOf(current), module, Applicability.Safe);
    }

    private DiagnosticNote? ImportNote(string? module) =>
        module is not null && ImportFix(module) is { } write ? DiagnosticNote.Suggest($"write 'import {module};'", write) : null;

    /// <summary>The module to import for a member a block with no type of its own — a blanket block,
    /// a block on a built-in shape — adds to this receiver, and which an import here would make
    /// available. Asked of the modules in the program: one nothing imports was never read.</summary>
    private DiagnosticNote? HiddenBlockMember(LyrType receiver, string member)
    {
        foreach (var block in _comp.Extensions.Blocks)
        {
            if (!block.IsBlanketTarget && !IsShapeBlock(block)) continue;
            if (Reaches(block)) continue;
            if (block.MethodScope.LookupLocal(member) is not FunctionSymbol found || !MayName(found)) continue;
            using (_de.Mute())
                if (BlockSubstitution(block, receiver, open: true) is null
                    && !(receiver is ArrayOf whole && BlockSubstitution(block, new SliceOf(whole.Element), open: true) is not null))
                    continue;
            var name = block.Module.FullName;
            var message = $"'{member}' is added by a block in module '{name}', which this module does not import — write 'import {name};'";
            return ImportFix(name) is { } write ? DiagnosticNote.Suggest(message, write) : new DiagnosticNote(message) { Kind = NoteKind.Help };
        }
        return null;
    }

    /// <summary>An overload that takes the call's count and that this module may not call — a
    /// member its type keeps to itself, one a block adds in a module not imported here, a private
    /// overload beside an imported function: said beside the counts the call could choose from.</summary>
    private DiagnosticNote? HiddenOverload(CallExpr call, string name, int count)
    {
        switch (call.Callee)
        {
            case MemberExpr mem when TypeFacts.SymbolOf(ReceiverTypeOf(mem)) is { } owner:
                foreach (var own in owner.Members.OverloadsLocal(name))
                    if (Takes(own, count) && !MayName(own))
                        return new DiagnosticNote(NameSpanOf(own), $"the one that takes {DisplayArity(own)} is not for this module: {_comp.Hidden(own)}");
                foreach (var ext in _comp.Extensions.MethodsFor(owner))
                    if (ext.Symbol.Name == name && Takes(ext.Symbol, count))
                    {
                        if (!Reaches(ext))
                            return new DiagnosticNote(NameSpanOf(ext.Symbol), $"the one that takes {DisplayArity(ext.Symbol)} is added to "
                                + $"'{owner.Name}' in module '{ext.Module.FullName}', which this module does not import");
                        if (!MayName(ext.Symbol))
                            return new DiagnosticNote(NameSpanOf(ext.Symbol), $"the one that takes {DisplayArity(ext.Symbol)} is not for this module: {_comp.Hidden(ext.Symbol)}");
                    }
                return null;
            case IdentifierExpr id when _result.RefOf(id) is ImportBindingSymbol { Target: FunctionSymbol { Home: { } home } }:
                foreach (var other in home.Members.OverloadsLocal(name))
                    if (Takes(other, count) && !MayName(other))
                        return new DiagnosticNote(NameSpanOf(other), $"the one that takes {DisplayArity(other)} is not for this module: {_comp.Hidden(other)}");
                return null;
            default:
                return null;
        }
    }

    private static Span NameSpanOf(FunctionSymbol fn) =>
        fn.Declaration is FunctionDecl decl ? decl.NameSpan : fn.Declaration?.Span ?? default;

    /// <summary>Where <c>x.m</c> fails on a local <c>x</c> and the module or the prelude name it hides
    /// has an <c>m</c>: the note says that the name is the local here, and what it hides.</summary>
    private DiagnosticNote? ShadowNote(MemberExpr mem)
    {
        if (mem.Target is not IdentifierExpr id || _currentModule is null) return null;
        var (declared, type) = _result.RefOf(id) switch
        {
            LocalSymbol l => (l.Declaration, l.Type),
            ParameterSymbol p => (p.Declaration, p.Type),
            _ => (null, null),
        };
        if (declared is null || type is null) return null;
        var at = declared is INamedDecl named && named.NameSpan.File.IsValid ? named.NameSpan : declared.Span;
        if (_currentModule.Members.LookupLocal(id.Name) is ImportBindingSymbol { Target: ModuleSymbol hidden }
            && hidden.Members.LookupLocal(mem.Member) is not null)
            return new DiagnosticNote(at, $"'{id.Name}' is here the local of type '{TypeFacts.Display(type)}', which hides the module '{hidden.FullName}'");
        if (_comp.PreludeMember(id.Name) is TypeSymbol prelude && prelude.Members.LookupLocal(mem.Member) is not null)
            return new DiagnosticNote(at, $"'{id.Name}' is here the local of type '{TypeFacts.Display(type)}', which hides the prelude's type '{prelude.Name}'");
        return null;
    }

    /// <summary>The member a lookup answers from here: of an overload set the first function this
    /// module may name, so a hidden overload beside a visible one is not there; a name with
    /// nothing visible is reported and answered all the same.</summary>
    private Symbol Reachable(SymbolTable members, string name, Symbol found, Span span)
    {
        if (MayName(found)) return found;
        if (found is FunctionSymbol && members.OverloadsLocal(name).FirstOrDefault(MayName) is { } visible)
            return visible;
        Reach(found, span);
        return found;
    }

    /// <summary>Of a static and a method of one name, the one this way in reaches: a type's name
    /// reaches its statics, a value its methods. The count of a call's arguments then chooses
    /// among all of them, and only the chosen one is held to the way in.</summary>
    private Symbol ReachableThrough(SymbolTable members, string name, Symbol found, Span span, bool statics)
    {
        var reached = Reachable(members, name, found, span);
        return reached is FunctionSymbol fn && fn.IsStatic != statics
               && members.OverloadsLocal(name).FirstOrDefault(f => f.IsStatic == statics && MayName(f)) is { } other
            ? other
            : reached;
    }

    // Member resolution: own members, then visible extensions, then interface default methods.
    private (LyrType, Symbol?) InstanceMember(TypeSymbol ts, string member, Span span)
    {
        // A private helper of an interface is its defaults' to call — on any value of
        // the interface — and nobody else's, its own module's other code included.
        if (ts.Kind == TypeSymbolKind.Interface
            && ts.Members.LookupLocal(member) is FunctionSymbol { Declaration: FunctionDecl { IsPrivateHelper: true } } helper
            && !Inside(ts))
        {
            _de.Report(new Diagnostic("LYR-RES0009", Severity.Error, span,
                $"'{helper.Name}' is a helper of interface '{ts.Name}' — only its defaults call it")
            {
                Labels = Compilation.HiddenLabel(helper) is { } hl ? [hl] : null,
            });
            return (FnTypeOf(helper), helper);
        }

        if (ts.Members.LookupLocal(member) is { } found)
            return ReachableThrough(ts.Members, member, found, span, statics: false) switch
            {
                FieldSymbol fs => (FieldType(fs), fs),

                // A static member belongs to the type, not to the instance.
                FunctionSymbol { IsStatic: true } fn => (Report(span, "LYR-SEM0055",
                    $"'{fn.Name}' is static — call it on the type: '{ts.Name}.{member}(…)'"), fn),

                FunctionSymbol fn => (FnTypeOf(fn), fn),

                GlobalSymbol g => (Report(span, "LYR-SEM0055",
                    $"'{member}' is a static constant — read it from the type: '{ts.Name}.{member}'"), g),

                _ => (Report(span, "LYR-SEM0012", $"'{ts.Name}' has no member '{member}'"), null)
            };
        // An interface value reaches its parent's members: the chain-prefix slot layout puts them
        // in the child's own method table, so the dispatch needs no re-wrapping toward the parent.
        // This also serves 'this' inside a default body, which has the interface's own type.
        if (ts.Kind == TypeSymbolKind.Interface)
            foreach (var (parent, inst) in InterfaceClosure(ts, new NamedRef(ts)))
            {
                if (ReferenceEquals(parent, ts)) continue;
                if (parent.Members.LookupLocal(member) is not FunctionSymbol pfn) continue;
                if (pfn.Declaration is FunctionDecl { IsPrivateHelper: true } && !Inside(parent))
                    _de.Report(new Diagnostic("LYR-RES0009", Severity.Error, span,
                        $"'{pfn.Name}' is a helper of interface '{parent.Name}' — only its defaults call it")
                    {
                        Labels = Compilation.HiddenLabel(pfn) is { } hl ? [hl] : null,
                    });
                var subst = inst is GenericInstance g ? SubstMap(g) : EmptySubst;
                return (Substitute(FnTypeOf(pfn), subst), pfn);
            }
        if (ExtensionMember(ts, member, span, _memberReceiver) is { } ext)
        {
            // The instance path used to fall through to a STATIC extension without checking — the
            // asymmetry the type path never had. Recorded as an accident, a warning through 1.x,
            // an error since 2.0: the clock its message announced has run out. The member still
            // returns so the rest of the expression types.
            if (ext.IsStatic)
                _de.Report("LYR-SEM0074", Severity.Error, span,
                    $"'{member}' is a static extension and belongs to the type — "
                    + $"call '{ts.Name}.{member}(…)'; the instance form is an error");
            return (ExtensionSignature(ext, span), ext);
        }
        if (DefaultMember(ts, member, span) is { } def)
        {
            Reach(def.Item2, span); // an interface's default, as visible as the interface
            return def;
        }
        if (DelegatedMember(ts, member) is { } forwarded) return forwarded;
        // A blanket block's member, asked last: the receiver binds its parameter.
        var receiver = _memberReceiver is GenericInstance own && ReferenceEquals(own.Definition, ts) ? own : SelfType(ts);
        if (BlanketMember(receiver, member, span) is { } blanket) return blanket;
        var hidden = HiddenCandidate(ts, member, out var unimported) ?? HiddenBlockMember(receiver, member);
        var near = NameSuggestion.Note(member, MemberFacts
            .OfInstance(_comp, _binding, ts, _currentModule)
            .Select(candidate => candidate.Symbol.Name));
        DiagnosticNote[] notes = [.. new[] { hidden, ImportNote(unimported), near }.Where(n => n is not null).Select(n => n!.Value)];
        _de.Report("LYR-SEM0012", Severity.Error, span, $"'{ts.Name}' has no member '{member}'" + RecordNote(member, ts), notes);
        return (LyrType.Error, null);
    }

    /// <summary>The receiver a member is looked up on, for a generic block's signature.</summary>
    private LyrType? _memberReceiver;

    /// <summary>A block member's signature for the receiver at hand: a generic block's parameters
    /// bound by the receiver, its constraints checked — the member is not there where
    /// they fail (<c>LYR-SEM0134</c>).</summary>
    private LyrType ExtensionSignature(FunctionSymbol ext, Span span, LyrType? receiver = null)
    {
        var signature = FnTypeOf(ext);
        receiver ??= _memberReceiver; // a static member names its receiver: 'Box<int>.default()'
        if (_comp.Extensions.BlockOf(ext) is not { Decl.Target: NamedType { TypeArguments.Length: > 0 } } block
            || receiver is null) return signature;
        if (BlockSubstitution(block, receiver, open: true) is { } map) return Substitute(signature, map);
        // A block on one instance adds to that instance alone: elsewhere the member is simply
        // not there. A generic block's constraints failing is worth the sentence.
        if (block.Generics.Length == 0)
            return Report(span, "LYR-SEM0012", $"'{TypeFacts.Display(receiver)}' has no member '{ext.Name}'");
        // A block that reaches no type has said so itself (LYR-SEM0170).
        if (UnboundParametersOf(block).Length > 0) return LyrType.Error;
        return Report(span, "LYR-SEM0134",
            $"'{ext.Name}' is added to '{TypeFacts.Display(BlockTargetType(block))}' under the block's constraints, "
            + $"which '{TypeFacts.Display(receiver)}' does not satisfy");
    }

    /// <summary>A visible extension method of this name, meaning the declaring module is the
    /// current one or is imported. The first one wins.
    ///
    /// <para>Several of a name are an OVERLOAD SET since 3.0, not an ambiguity: the call site
    /// chooses among them by its arguments, and reports for itself when they do not separate.
    /// What stays ambiguous here is two extensions offering the same member with the SAME
    /// parameters — nothing could ever tell those apart (LYR-SEM0044).</para></summary>
    private FunctionSymbol? ExtensionMember(TypeSymbol ts, string member, Span span, LyrType? receiver = null)
    {
        List<ExtensionMethod> visible = new();
        foreach (var ext in _comp.Extensions.MethodsFor(ts))
        {
            if (ext.Symbol.Name != member) continue;
            if (!Reaches(ext)) continue;
            if (receiver is not null && ext.Block.Generics.Length == 0
                && ext.Block.Decl.Target is NamedType { TypeArguments.Length: > 0 }
                && BlockSubstitution(ext.Block, receiver, open: true) is null)
                continue;
            // A method its module keeps to itself is not there for this one.
            if (!MayName(ext.Symbol)) continue;
            if (!visible.Any(f => ReferenceEquals(f.Symbol, ext.Symbol))) visible.Add(ext);
        }

        var blocks = visible.Select(v => v.Block).Distinct().ToList();
        if (blocks.Count > 1 && visible.All(v => v.InConformanceBlock)
            && blocks.SelectMany(b => b.Decl.Interfaces.Select(n => Conformance.InterfaceOf(n, _binding))).Distinct().Count() == 1)
            return visible[0].Symbol;
        if (blocks.Count > 1 && visible.All(v => v.InConformanceBlock))
        {
            var interfaces = blocks.Select(b => Conformance.InterfaceOf(b.Decl.Interfaces[0], _binding)?.Name ?? "?").ToList();
            _de.Report("LYR-SEM0122", Severity.Error, span,
                $"'{member}' is implemented on '{ts.Name}' for {string.Join(" and ", interfaces.Select(i => $"'{i}'"))} "
                + (visible[0].Symbol is { IsStatic: true }
                    ? $"separately — reach it through a type parameter one of them bounds: 'fn f<T :: [{interfaces[0]}]>(…)' and 'T.{member}(…)'"
                    : $"separately — qualify the call: '{interfaces[0]}.{member}(…)'"));
            return visible[0].Symbol;
        }

        // Two modules this one sees each add the name at a count both take: the call cannot tell
        // which is meant, and taking the first found would follow the order of the imports.
        var added = visible.Where(v => !v.InConformanceBlock).ToList();
        if (added.FirstOrDefault(a => added.Any(b => !ReferenceEquals(a.Module, b.Module) && CountsOverlap(a.Symbol, b.Symbol))) is { Symbol: not null } first
            && added.First(b => !ReferenceEquals(first.Module, b.Module) && CountsOverlap(first.Symbol, b.Symbol)) is var second)
        {
            _de.Report("LYR-SEM0235", Severity.Error, span,
                $"'{member}' is added to '{ts.Name}' by '{first.Module.FullName}' and by '{second.Module.FullName}', both seen here — "
                + "import only the one meant",
                new DiagnosticNote(first.Symbol.Declaration?.Span ?? default, $"'{first.Module.FullName}' adds it here"),
                new DiagnosticNote(second.Symbol.Declaration?.Span ?? default, $"'{second.Module.FullName}' adds it here"));
            return first.Symbol;
        }

        return visible.Count > 0 ? visible[0].Symbol : null;
    }

    /// <summary>A member a type forwards to a field (<c>:: [Walker by legs]</c>): the
    /// interface's member, typed as the interface declares it.</summary>
    private (LyrType, Symbol?)? DelegatedMember(TypeSymbol ts, string member)
    {
        foreach (var (iface, subst) in InterfacesOf(ts))
        {
            if (_result.DelegationOf(ts, iface) is null) continue;
            if (iface.Members.LookupLocal(member) is not FunctionSymbol { IsStatic: false } fn) continue;
            return (Substitute(FnTypeOf(fn), WithSelf(subst, iface, SelfType(ts))), fn);
        }
        return null;
    }

    // An interface default method, one with a body, through the type's interfaces, declared or via
    // extend. Two defaults from different interfaces give SEM0043, which asks for an explicit
    // override.
    private (LyrType, Symbol?)? DefaultMember(TypeSymbol ts, string member, Span span)
    {
        (LyrType type, Symbol sym)? found = null;
        var ambiguous = false;
        foreach (var (iface, subst) in InterfacesOf(ts))
        {
            if (iface.Members.LookupLocal(member) is not FunctionSymbol fn) continue;
            if (fn.Declaration is not FunctionDecl { Body: not null }) continue; // defaults only, not abstract ones
            if (fn.Declaration is FunctionDecl { IsPrivateHelper: true }) continue; // the interface's own
            var t = Substitute(FnTypeOf(fn), WithSelf(subst, iface, SelfType(ts)));
            if (found is null) found = (t, fn);
            else if (!ReferenceEquals(found.Value.sym, fn)) ambiguous = true;
        }
        // Two defaults nobody overrides were refused at the type's declaration (CheckMethodSet,
        // LYR-SEM0043); here the first answers, so the call types and the error stays one.
        _ = ambiguous;
        return found is { } f ? (f.type, f.sym) : null;
    }

    // All interfaces of a type with their substitution, mapping the interface generics to the type
    // arguments from the '::'. Declared interfaces plus those from visible `extend T :: [I]` blocks.
    private IEnumerable<(TypeSymbol iface, Dictionary<GenericParamSymbol, LyrType> subst)> InterfacesOf(TypeSymbol ts)
    {
        // One instance list across the whole walk: the same instance reached twice — a parent
        // written out beside its child — is one conformance, not two.
        var seen = new List<LyrType>();
        foreach (var node in DeclaredInterfaceNodes(ts))
            foreach (var r in ClosureOfNode(node, seen)) yield return r;
        foreach (var block in _comp.Extensions.Blocks)
        {
            if (!ReferenceEquals(block.Target, ts)) continue;
            if (!Reaches(block)) continue;
            foreach (var node in block.Decl.Interfaces)
                foreach (var r in ClosureOfNode(node, seen)) yield return r;
        }
    }

    private static TypeNode[] DeclaredInterfaceNodes(TypeSymbol ts) => ts.Declaration switch
    {
        StructDecl s => s.Interfaces,
        ClassDecl c => c.Interfaces,
        EnumDecl e => e.Interfaces,
        InterfaceDecl i => i.Interfaces, // the parents, for the child-to-parent transition
        _ => []
    };

    private static string?[]? DeclaredDelegates(TypeSymbol ts) => ts.Declaration switch
    {
        StructDecl s => s.Delegates,
        ClassDecl c => c.Delegates,
        _ => null
    };

    /// <summary>
    /// One resolved interface instance plus its transitive parents, each with the child's type
    /// arguments substituted through: <c>Hashable&lt;S&gt;</c> yields itself and
    /// <c>Equatable&lt;S&gt;</c> when <c>Hashable&lt;T&gt;</c> declares <c>:: [Equatable&lt;T&gt;]</c>.
    ///
    /// <para>Deliberately NOT reached from a value of interface type: a fat pointer carries the
    /// method table of its own interface and nothing above it, so the closure applies where a
    /// conformance is declared, not where an interface value flows.</para>
    /// </summary>
    private IEnumerable<(TypeSymbol iface, LyrType instance)> InterfaceClosure(
        TypeSymbol iface, LyrType instance, HashSet<TypeSymbol>? seen = null)
    {
        seen ??= new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance);
        if (!seen.Add(iface)) yield break;
        yield return (iface, instance);
        if (iface.Declaration is not InterfaceDecl decl) yield break;
        var subst = instance is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        foreach (var node in decl.Interfaces)
        {
            if (Conformance.InterfaceOf(node, _binding) is not { } parent) continue;
            // The parent node stands in the child's scope ('Equatable<T>' with Hashable's T);
            // substituting through the child instance turns it into the conforming type's terms.
            var resolved = Substitute(ResolveType(node, DeclarationScope(iface)), subst);
            foreach (var r in InterfaceClosure(parent, resolved, seen)) yield return r;
        }
    }

    /// <summary>The closure behind one conformance node: the named interface and its transitive
    /// parents, as (definition, substitution) pairs.
    ///
    /// <para><paramref name="seenInstances"/> deduplicates ACROSS a conformance list by the
    /// resolved instance, not by the symbol: a parent written out beside its child is one
    /// conformance, but <c>Mul&lt;Vec2&gt;</c> beside <c>Mul&lt;float&gt;</c> is two — the second
    /// must still reach the signature check that refuses it.</para></summary>
    private IEnumerable<(TypeSymbol iface, Dictionary<GenericParamSymbol, LyrType> subst)>
        ClosureOfNode(TypeNode node, List<LyrType>? seenInstances = null, SymbolTable? scope = null)
    {
        if (Conformance.InterfaceOf(node, _binding) is not { } iface) yield break;
        var resolved = ResolveType(node, scope ?? _currentModule?.Members ?? _comp.Builtins);
        foreach (var (i, inst) in InterfaceClosure(iface, resolved))
        {
            if (seenInstances is not null)
            {
                var key = WithoutFixations(inst);
                if (seenInstances.Any(t => LyrType.Equal(t, key))) continue;
                seenInstances.Add(key);
            }
            yield return (i, inst is GenericInstance gi ? SubstMap(gi) : EmptySubst);
        }
    }

    /// <param name="instance">The instance from a type path with arguments
    /// (<c>Pair&lt;int&gt;.of(3)</c>). When present, the member's type is substituted through it;
    /// otherwise <c>T</c> stands in the result and the error arrives as "cannot assign 'int' to 'T'"
    /// one level too late.</param>
    private (LyrType, Symbol?) MemberOfType(TypeSymbol ts, string member, Span span,
        GenericInstance? instance = null)
    {
        // A generic type WITHOUT arguments in value position: a type path requires them explicitly,
        // as there is no field inference. Saying so here rather than letting the substitution
        // silently not happen is the difference between a message about the cause and one about its
        // consequence.
        if (instance is null && ts.Generics.Length > 0
            && ts.Members.LookupLocal(member) is FunctionSymbol or EnumVariantSymbol or GlobalSymbol)
            return (Report(span, "LYR-SEM0063",
                $"'{ts.Name}' is generic — write its type arguments: "
                + $"'{ts.Name}<{string.Join(", ", ts.Generics.Select(g => g.Name))}>.{member}'"),
                null);

        var subst = instance is null ? EmptySubst : SubstMap(instance);
        LyrType Of(LyrType t) => instance is null ? t : Substitute(t, subst);

        var own = ts.Members.LookupLocal(member);
        return (own is null ? null : ReachableThrough(ts.Members, member, own, span, statics: true)) switch
        {
            // Without 'static' the method needs a receiver; otherwise the lowering would produce a
            // field access without an object.
            FunctionSymbol { IsStatic: false } fn => (Report(span, "LYR-SEM0055",
                $"'{fn.Name}' is an instance method and needs a receiver — " +
                $"call it on a value, or declare it 'static fn {member}(…)'"), fn),

            FunctionSymbol fn => (Of(FnTypeOf(fn)), fn),             // a static fn, such as the factory Point.new
            GlobalSymbol g => (Of(TypeOfGlobalReference(g, span)), g), // static let
            EnumVariantSymbol ev => (Of(VariantConstructorType(ev, ts, span, instance)), ev),

            FieldSymbol => (Report(span, "LYR-SEM0055",
                $"'{member}' is a field of '{ts.Name}' and belongs to an instance, not to the type"), null),

            // A block's constant (05 §6 rule 2), under the type's name.
            _ when StaticOf(ts, member, seen: true) is { } added => (Of(TypeOfGlobalReference(added, span)), added),

            // A generic block's constant (one per instance): the named
            // instance binds the BLOCK's parameters, as it does for a generic block's static
            // function — the constant's type is written in them.
            _ when GenericBlockStatic(ts, member) is { } inBlock => instance is null
                ? (Report(span, "LYR-SEM0063",
                    $"'{ts.Name}' is generic — write its type arguments: "
                    + $"'{ts.Name}<{string.Join(", ", ts.Generics.Select(g => g.Name))}>.{member}'"), inBlock.Constant)
                : BlockSubstitution(inBlock.Block, instance) is { } blockMap
                    ? (Substitute(TypeOfGlobalReference(inBlock.Constant, span), blockMap), inBlock.Constant)
                    : UnboundParametersOf(inBlock.Block).Length > 0
                        ? (LyrType.Error, inBlock.Constant) // the block said so itself (LYR-SEM0170)
                    : (Report(span, "LYR-SEM0134",
                        $"'{member}' is added to '{TypeFacts.Display(BlockTargetType(inBlock.Block))}' under the block's "
                        + $"constraints, which '{TypeFacts.Display(instance)}' does not satisfy"), inBlock.Constant),

            // The same fallback the instance path has: an extension block may add a static member,
            // and the lowering already emits one without a receiver.
            _ => ExtensionMember(ts, member, span, instance) switch
            {
                // A generic block's own parameters are bound by the named instance:
                // 'Box<int>.default()' from 'extend<T :: [Default]> Box<T>' answers 'Box<int>'.
                //
                // Without an instance nothing binds them. The signature was then read at the
                // receiver of the LAST instance lookup — a field of this checker, set by whatever
                // 'x.member' came before: 'let b = Map.new();' behind 'a.insert(…)' was a map of
                // a's instance, behind a list's 'push' "'new' is added to 'Map<K, V, …>', which
                // 'List<int>' does not satisfy". It is the sentence of every bare generic type.
                { IsStatic: true } ext when instance is null && ts.Generics.Length > 0
                    => (Report(span, "LYR-SEM0063",
                        $"'{ts.Name}' is generic — write its type arguments: "
                        + $"'{ts.Name}<{string.Join(", ", ts.Generics.Select(g => g.Name))}>.{member}'"), ext),
                { IsStatic: true } ext => (Of(ExtensionSignature(ext, span, instance ?? SelfType(ts))), ext),

                { } ext => (Report(span, "LYR-SEM0055",
                    $"'{ext.Name}' is an instance method and needs a receiver — " +
                    $"call it on a value, or declare it 'static fn {member}(…)'"), ext),

                // A static default of an interface the type conforms to: the
                // conformer's instance of it, 'Self' the conformer.
                null when StaticDefaultOf(ts, member, instance ?? SelfType(ts)) is var (defaultType, defaultFn) => (defaultType, defaultFn),
                null => (Report(span, "LYR-SEM0012",
                    $"'{ts.Name}' has no static member '{member}'",
                    NameSuggestion.Note(member, ts.Members.Symbols.Select(s => s.Name))), null),
            }
        };
    }

    private (LyrType, Symbol?) MemberOfModule(ModuleSymbol mod, string member, Span span)
    {
        var found = mod.Members.LookupLocal(member);
        // What another module passes on with 'pub import' stands for what it imported.
        while (found is ImportBindingSymbol { Reexported: true } passedOn)
        {
            if (passedOn.Target is ModuleSymbol inner) return (new NonValueType(inner, "module"), inner);
            found = passedOn.Target;
        }
        if (_currentModule is { } from && found is not null && !_comp.Visible(found, from))
        {
            // Of an overload set the first VISIBLE function answers, so the call's selection
            // starts from what this module may name; none visible is the one error.
            if (found is FunctionSymbol
                && mod.Members.OverloadsLocal(member).FirstOrDefault(f => _comp.Visible(f, from)) is { } visible)
                found = visible;
            else
            {
                Reach(found, span);
                // An import of that module is reported as its own and followed all the same.
                if (found is ImportBindingSymbol { Target: var target })
                    return target is ModuleSymbol inner ? (new NonValueType(inner, "module"), inner) : MemberOf(target);
            }
        }
        return MemberOf(found);

        (LyrType, Symbol?) MemberOf(Symbol? symbol) => symbol switch
        {
            FunctionSymbol fn => (FnTypeOf(fn), fn),
            GlobalSymbol g => (TypeOfGlobalReference(g, span), g),
            ExternalSymbol ex => (LyrType.Error, ex),

            // The qualified name stands for the type itself, as the bare name does: as a member
            // TARGET it carries on ('random.Random.seeded(…)' dispatches like 'Random.seeded(…)'),
            // and in value position CheckExpr reports LYR-SEM0052. An Error here instead poisoned
            // the whole chain silently — no diagnostic, and the lowering threw on the <error> type.
            TypeSymbol tsym => (TypeAsNonValue(tsym, span), tsym),
            // a module the parser could not read holds nothing: its users are not told so again
            _ when _de.IsUnparsed(new Span(_comp.AstOf(mod).Span.File, 0, 0)) => (LyrType.Error, null),
            _ => (Report(span, "LYR-SEM0012", $"module '{mod.FullName}' has no member '{member}'",
                NameSuggestion.Note(member, mod.Members.Symbols
                    .Where(s => _currentModule is null || _comp.Visible(s, _currentModule))
                    .Select(s => s.Name))), null)
        };
    }

    /// <summary>Whether the body being checked is one of <paramref name="iface"/>'s own: its
    /// <c>this</c> is the interface.</summary>
    private bool Inside(TypeSymbol iface) =>
        _currentThis is TypeParamType { Param.SelfOf: { } own }
            ? ReferenceEquals(own, iface)
            : ReferenceEquals(TypeFacts.SymbolOf(_currentThis ?? LyrType.Error), iface);

    /// <summary>The first field of <paramref name="ts"/> the module being checked may not name;
    /// <c>null</c> when it may name them all.</summary>
    private FieldSymbol? HiddenField(TypeSymbol ts) =>
        _currentModule is null ? null : ts.Members.Symbols.OfType<FieldSymbol>().FirstOrDefault(f => !MayName(f));

    /// <summary>
    /// Whether a name another module declares may be named from the module being checked —
    /// the question every route through a module path asks, answered by
    /// <see cref="Compilation.Visible"/>; reported at <paramref name="span"/> where it may not. The
    /// caller binds the symbol all the same, so a hidden name fails with one message, not a cascade.
    /// </summary>
    private void Reach(Symbol? symbol, Span span)
    {
        if (symbol is null || _currentModule is null || _comp.Visible(symbol, _currentModule)) return;
        _de.Report(new Diagnostic("LYR-RES0009", Severity.Error, span, _comp.Hidden(symbol))
        {
            Labels = Compilation.HiddenLabel(symbol) is { } hl ? [hl] : null,
        });
    }

    /// <param name="instance">The instance in <c>Opt&lt;int&gt;.Some(5)</c>. It is the RESULT TYPE of
    /// the construction, which the substitution cannot supply, because what stands here is the bare
    /// enum symbol rather than a type parameter.</param>
    /// <summary>
    /// The receivers a call leaves OPEN: a generic
    /// type named without its arguments in callee position — <c>Cell.of(3)</c>,
    /// <c>Opt.Some(7)</c>, <c>Map.new()</c>. <see cref="CheckCall"/> binds the parameters as it
    /// binds the function's own — the type the position expects first, as for an initializer,
    /// then the arguments — and writes the instance it settled onto the receiver, where the
    /// lowering reads it as if the list had been written.
    /// </summary>
    /// <remarks><c>Params</c>: the type's own for a static of its body and for a variant, the
    /// block's for a block's static. <c>Receiver</c>: the type at those parameters.</remarks>
    private readonly Dictionary<MemberExpr, (GenericParamSymbol[] Params, LyrType Receiver, string TypeName)> _openReceivers =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>What a call through a bare generic type may name with the type's arguments left
    /// to it: a static function of the type's body, a variant that takes values, a static of a
    /// generic block. Anything else — a constant, a unit variant, an instance member — keeps
    /// the sentence of <see cref="MemberOfType"/>.</summary>
    private (LyrType Type, Symbol Symbol, GenericParamSymbol[] Params, LyrType Receiver)? OpenMember(
        TypeSymbol ts, string member, Span span)
    {
        var own = ts.Members.LookupLocal(member);
        if (own is not null) own = Reachable(ts.Members, member, own, span);
        switch (own)
        {
            case FunctionSymbol { IsStatic: true } fn:
                return (FnTypeOf(fn), fn, ts.Generics, SelfType(ts));
            case EnumVariantSymbol { Declaration: EnumVariant { TupleFields: not null } } variant
                when SelfType(ts) is GenericInstance self:
                return (VariantConstructorType(variant, ts, span, self), variant, ts.Generics, self);
            case null when ExtensionMember(ts, member, span) is { IsStatic: true } added
                           && _comp.Extensions.BlockOf(added) is { Generics.Length: > 0 } block:
                return (FnTypeOf(added), added, block.Generics, BlockTargetType(block));
            default:
                return null;
        }
    }

    private LyrType VariantConstructorType(EnumVariantSymbol ev, TypeSymbol enumTs, Span span,
        GenericInstance? instance = null)
    {
        var v = (EnumVariant)ev.Declaration!;
        LyrType result = instance is not null ? instance : new NamedRef(enumTs);

        if (v.TupleFields is not null)
            return new FnType(v.TupleFields.Select(t => ResolveType(t, enumTs.Members)).ToArray(), result);
        if (v.StructFields is not null)
            return Report(span, "LYR-SEM0031", $"struct variant '{ev.Name}' must be constructed with '{ev.Name} {{ … }}'");
        return result; // a unit variant as a value
    }

    private LyrType FieldType(FieldSymbol fs) => ValueTypeAt(ResolveType(((FieldDecl)fs.Declaration!).Type, _comp.Builtins), null);

    // --- attributes ---


    /// <summary>Where an attribute stands in Lyric 5: on every declaration.</summary>
    private enum AttributeSite { Module, Function, Method, Field, StaticLet, Variant, Parameter, Type, Interface, Alias, Extend, Binding, AssociatedType }

    /// <summary>The markers that admit an attribute at a site: its own kind first, then
    /// the wider sets that hold it — the first is what a refusal names. The markers inherit
    /// nothing; this table is the hierarchy.</summary>
    private static string[] Admitting(AttributeSite site) => site switch
    {
        AttributeSite.Module => ["OnModule", "OnAny"],
        AttributeSite.Function => ["OnFunction", "OnCallable", "OnTopLevel", "OnDecl", "OnAny"],
        AttributeSite.Method => ["OnMethod", "OnCallable", "OnMember", "OnDecl", "OnAny"],
        AttributeSite.Field => ["OnField", "OnMember", "OnDecl", "OnAny"],
        AttributeSite.StaticLet => ["OnMember", "OnDecl", "OnAny"],
        AttributeSite.Variant => ["OnVariant", "OnMember", "OnDecl", "OnAny"],
        AttributeSite.Parameter => ["OnParameter", "OnDecl", "OnAny"],
        AttributeSite.Type => ["OnType", "OnTypeLike", "OnTopLevel", "OnDecl", "OnAny"],
        AttributeSite.Interface => ["OnInterface", "OnTypeLike", "OnTopLevel", "OnDecl", "OnAny"],
        AttributeSite.Alias => ["OnAlias", "OnTypeLike", "OnTopLevel", "OnDecl", "OnAny"],
        AttributeSite.Extend => ["OnExtend", "OnTopLevel", "OnAny"],
        AttributeSite.Binding => ["OnTopLevel", "OnDecl", "OnAny"],
        _ => ["OnMember", "OnDecl", "OnAny"], // an associated type
    };

    /// <summary>
    /// The attributes of one declaration or of the module header.
    ///
    /// <para>An attribute IS a struct: the name resolves like any type name, the arguments are
    /// checked as its initializer, and where it may sit is the marker interface it declares —
    /// conformance, not the name, the same nominal rule the operators follow. What ends up in the
    /// program has to be a value at compile time, hence the literal rule; and because the
    /// emitted row carries EVERY field, a field the use does not write needs a literal default.
    /// </para>
    /// </summary>
    /// <returns>The attributes' types, each once: what a declaration's own rules ask after
    /// (<see cref="CheckTest"/>).</returns>
    private List<TypeSymbol> CheckAttributes(AttributeNode[] attributes, AttributeSite site,
        bool targetIsGeneric, SymbolTable scope, string targetDescription)
    {
        // Duplicates by resolved symbol, not by written path: two spellings of one type are still
        // one metadata row too many.
        var seen = new List<TypeSymbol>();
        foreach (var attribute in attributes)
        {
            var ts = CheckAttribute5(attribute, site, targetIsGeneric, scope, targetDescription);
            if (ts is null) continue;
            if (seen.Contains(ts))
            {
                if (!IsStackableLintAttribute(ts))
                    _de.Report("LYR-SEM0068", Severity.Error, attribute.PathSpan,
                        $"'@{ts.Name}' sits on this declaration twice");
            }
            else
                seen.Add(ts);
        }
        // two hints that say opposite things, which the C compiler would refuse
        if (_coreMembers is { } core
            && seen.Any(t => ReferenceEquals(t, core.LookupLocal("AlwaysInline")))
            && attributes.FirstOrDefault(a => ReferenceEquals(_result.RefOf(a), core.LookupLocal("NoInline"))) is { } noInline)
            _de.Report("LYR-SEM0177", Severity.Error, noInline.PathSpan,
                "'@NoInline' contradicts the '@AlwaysInline' beside it — a function takes one of the two hints");
        return seen;
    }

    private bool IsStackableLintAttribute(TypeSymbol ts) =>
        _coreMembers is { } core
        && (ReferenceEquals(ts, core.LookupLocal("Allow"))
            || ReferenceEquals(ts, core.LookupLocal("Warn"))
            || ReferenceEquals(ts, core.LookupLocal("Deny"))
            || ReferenceEquals(ts, core.LookupLocal("ForbidImport")));

    /// <summary>
    /// A function marked <c>@Test</c>: <c>lyric test</c> calls
    /// it from a module of its own and with nothing, so it takes no parameters, returns nothing
    /// and is not private. It may throw — an error that leaves it fails the test. A generic one is
    /// refused already, as every attribute on a generic declaration is (SEM0067).
    /// </summary>
    private void CheckTest(FunctionDecl fn, ModuleSymbol module)
    {
        string? fault = null;
        if (fn.Parameters.Length > 0)
            fault = "takes no parameters — 'lyric test' calls it with none";
        else if (module.Members.FunctionFor(fn.Name, fn) is { } symbol && !LyrType.Equal(FnTypeOf(symbol).Return, LyrType.Void))
            fault = "returns nothing — 'lyric test' has no use for a value";
        else if (fn.Visibility == VisibilityWord.Private)
            fault = "is not private — 'lyric test' calls it from a module of its own";
        if (fault is not null)
            _de.Report("LYR-SEM0154", Severity.Error, fn.NameSpan, $"a test {fault}");
    }

    /// <summary>
    /// A Lyric 5 attribute: a struct that declares a
    /// marker admitting the site (<see cref="Admitting"/>), whose value is the struct it writes —
    /// made a <c>comptime</c> site and checked as its initializer is: field names, types,
    /// defaults. One value, which the build evaluates and the runner and the warnings read. The
    /// parenthesized form fills the one field without a default.
    /// </summary>
    private TypeSymbol? CheckAttribute5(AttributeNode attribute, AttributeSite site, bool targetIsGeneric,
        SymbolTable scope, string targetDescription)
    {
        // the call sites call every member "a member": here it names the kind
        targetDescription = site switch
        {
            AttributeSite.Method => "a method",
            AttributeSite.Field => "a field",
            AttributeSite.StaticLet => "a 'static let'",
            _ => targetDescription,
        };
        var (sym, _, _) = ResolveInitPath(attribute.Path, scope, attribute.PathSpan);
        // an attribute macro's site: the expander replaces the declaration before the
        // module is checked for real; this is the pass with the sites still in
        if (sym is FunctionSymbol { IsMacro: true } or ImportBindingSymbol { Target: FunctionSymbol { IsMacro: true } }) return null;
        var written = string.Join('.', attribute.Path);
        var admitting = Admitting(site);
        if (sym is null)
        {
            Report(attribute.PathSpan, "LYR-SEM0011", $"unknown type '{written}'",
                attribute.Path is [var single] ? NameSuggestion.Note(single, NamesIn(scope, typesOnly: true), attribute.PathSpan) : null);
            foreach (var f in attribute.Fields) CheckExpr(f.Value, scope);
            return null;
        }
        if (sym is not TypeSymbol { Kind: TypeSymbolKind.Struct } ts)
        {
            _de.Report("LYR-SEM0065", Severity.Error, attribute.PathSpan,
                $"'@{written}' is not an attribute — an attribute is a struct declaring a marker, here '{admitting[0]}'");
            foreach (var f in attribute.Fields) CheckExpr(f.Value, scope);
            return null;
        }
        _result.BindRef(attribute, ts);
        if (ts.Generics.Length > 0)
        {
            _de.Report("LYR-SEM0065", Severity.Error, attribute.PathSpan,
                $"a generic type cannot be an attribute — '@{ts.Name}' would leave its type arguments to no one");
            return ts;
        }
        if (!admitting.Any(name => _coreMembers?.LookupLocal(name) is TypeSymbol marker
                                   && Satisfies(new NamedRef(ts), marker, new NamedRef(marker))))
        {
            _de.Report("LYR-SEM0065", Severity.Error, attribute.PathSpan,
                $"'@{ts.Name}' cannot sit on {targetDescription} — declare '{ts.Name}' with ':: [{admitting[0]}]', "
                + $"or a marker whose set holds it ({string.Join(", ", admitting.Skip(1))}), to allow it here");
            return ts;
        }
        // A compiler instruction says the same of every instance; data, and a test
        // or benchmark — a root the runner cannot instantiate —, still may not
        if (targetIsGeneric && !IsCompilerInstruction(ts))
            _de.Report("LYR-SEM0067", Severity.Error, attribute.PathSpan,
                "an attribute cannot sit on a generic declaration — one value would stand for every instance");

        if (ReferenceEquals(ts, _coreMembers?.LookupLocal("Layout")))
        {
            CheckLayoutForm(attribute);
            return ts;
        }
        if (ReferenceEquals(ts, _coreMembers?.LookupLocal("Export")))
        {
            CheckExportForm(attribute);
            return ts;
        }

        var fields = attribute.Fields.ToList();
        if (attribute.Positional is { } positional)
        {
            var open = ((ts.Declaration as StructDecl)?.Members.OfType<FieldDecl>() ?? []).Where(f => f.Default is null).ToList();
            if (open.Count != 1 || fields.Count > 0)
            {
                _de.Report("LYR-SEM0094", Severity.Error, attribute.Span,
                    $"'@{ts.Name}' does not take a parenthesized value — the form fills the one field without a default, "
                    + (open.Count == 1 ? "and the fields are written by name here as well" : $"and '{ts.Name}' has {open.Count}"));
                CheckExpr(positional, scope);
                return ts;
            }
            fields.Add(new StructInitField(open[0].Name, positional, positional.Span) { NameSpan = positional.Span });
        }
        // The value: the struct the attribute writes, computed while the program compiles.
        var value = new ComptimeExpr(
            new StructInitExpr(attribute.Path, [], [.. fields], attribute.Span) { NameSpan = attribute.NameSpan },
            attribute.Span);
        CheckExpr(value, scope);
        _result.SetAttributeValue(attribute, value);
        return ts;
    }

    private static IEnumerable<string> Flatten(MemberExpr member) =>
        member.Target is MemberExpr inner
            ? Flatten(inner).Append(member.Member)
            : member.Target is IdentifierExpr id
                ? [id.Name, member.Member]
                : [member.Member];

    /// <summary>
    /// <c>p with { x = 3, pos.y = 4 }</c>: a copy of <c>p</c> with the
    /// named fields replaced, of <c>p</c>'s type — on a struct only: a class would be a
    /// clone with a new identity, a tuple has no field names. A path reaches into a struct the
    /// value holds by value; a field named twice is refused, a field the type does not
    /// have too; no field needs <c>var</c>, since nothing is written in place. The values
    /// see the old <c>p</c>: they are expressions over it, and the copy is what changes.
    /// </summary>
    private LyrType CheckWith(WithExpr w, SymbolTable scope)
    {
        var target = CheckExpr(w.Target, scope);
        if (target.IsError) { foreach (var f in w.Fields) CheckExpr(f.Value, scope); return LyrType.Error; }
        if (TypeFacts.KindOf(target) != TypeSymbolKind.Struct)
        {
            foreach (var f in w.Fields) CheckExpr(f.Value, scope);
            return Report(w.Span, "LYR-SEM0116",
                $"'with' copies a struct with fields replaced; '{TypeFacts.Display(target)}' is "
                + (TypeFacts.KindOf(target) == TypeSymbolKind.Class ? "a class — an object is changed in place, or cloned"
                    : target is TupleOf ? "a tuple, which has no fields to name" : "no struct"));
        }

        // A copy with fields replaced is a construction: where the initializer may not
        // stand, neither may 'with' — the copy would hand out what the factory keeps.
        if (TypeFacts.SymbolOf(target) is { } copied && HiddenField(copied) is { } hidden)
            _de.Report("LYR-RES0009", Severity.Error, w.Span,
                $"'{copied.Name}' cannot be copied with 'with' here: {_comp.Hidden(hidden)}");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in w.Fields)
        {
            var key = string.Join(".", field.Path);
            if (!seen.Add(key))
                _de.Report("LYR-SEM0070", Severity.Error, field.Span, $"duplicate field '{key}' in 'with'");

            // Walk the path: every segment but the last names a struct held by value.
            var holder = target;
            LyrType? fieldType = null;
            for (var i = 0; i < field.Path.Length; i++)
            {
                if (TypeFacts.KindOf(holder) != TypeSymbolKind.Struct)
                {
                    _de.Report("LYR-SEM0116", Severity.Error, field.Span,
                        $"'{string.Join(".", field.Path.Take(i))}' is a '{TypeFacts.Display(holder)}', not a struct — a path in 'with' reaches through structs only");
                    fieldType = null;
                    break;
                }
                var owner = TypeFacts.SymbolOf(holder)!;
                if (owner.Members.LookupLocal(field.Path[i]) is not FieldSymbol fs)
                {
                    _de.Report("LYR-SEM0015", Severity.Error, field.Span, $"'{owner.Name}' has no field '{field.Path[i]}'");
                    fieldType = null;
                    break;
                }
                if (i == field.Path.Length - 1) _result.BindRef(field, fs);
                var subst = holder is GenericInstance gi ? SubstMap(gi) : EmptySubst;
                fieldType = Substitute(FieldType(fs), subst);
                holder = fieldType;
            }

            if (fieldType is null) { CheckExpr(field.Value, scope); continue; }
            CheckAssignable(field.Value, CheckExpr(field.Value, scope, fieldType), fieldType, field.Span);
        }
        return target;
    }

    private LyrType CheckStructInit(StructInitExpr si, SymbolTable scope, LyrType? expected)
    {
        // '.Rect { w = 1 }': the variant of the enum this position expects.
        if (si.IsImplicit)
        {
            if (EnumFromExpected(expected) is { } target
                && target.def.Members.LookupLocal(si.Path[0]) is EnumVariantSymbol implied)
                return CheckVariantInit(si, implied, target.def, target.instance, scope);
            foreach (var f in si.Fields) CheckExpr(f.Value, scope);
            return Report(si.Span, "LYR-SEM0113", EnumFromExpected(expected) is { } known
                ? $"'{known.def.Name}' has no variant '{si.Path[0]}'"
                : $"'.{si.Path[0]} {{ … }}' names a variant of the type this position expects — "
                  + (expected is null || expected.IsError ? "this position expects no particular type; name the enum"
                      : $"this position expects '{TypeFacts.Display(expected)}', which is not an enum"));
        }

        var (sym, owner, ownerInstance) = ResolveInitPath(si.Path, scope, si.Span);

        // An enum struct variant: qualified (Shape.Triangle { … }) or contextual (Triangle { … } in a
        // position with an expected enum type).
        if (sym is EnumVariantSymbol ev && owner is not null)
            return CheckVariantInit(si, ev, owner, ownerInstance ?? ExpectedInstance(expected, owner), scope);
        if (sym is null && si.Path.Length == 1 && EnumFromExpected(expected) is { } ex
            && ex.def.Members.LookupLocal(si.Path[0]) is EnumVariantSymbol cev)
            return CheckVariantInit(si, cev, ex.def, ex.instance, scope);

        // A name from a module that could not be found — 'Rect { … }' or 'missing.Rect { … }' — was
        // reported at its import (LYR-RES0003); the initializer is the error type, its fields checked.
        if (sym is ExternalSymbol || scope.Lookup(si.Path[0]) is ExternalSymbol)
        {
            foreach (var f in si.Fields) CheckExpr(f.Value, scope);
            return LyrType.Error;
        }

        GenericInstance? aliasedInstance = null;
        if (sym is TypeSymbol { Kind: TypeSymbolKind.Alias } aliasSym)
        {
            if (si.TypeArguments.Length > 0 && aliasSym.Generics.Length == 0)
            {
                _de.Report(new Diagnostic("LYR-SEM0026", Severity.Error, TypeArgsSpan(si.TypeArguments, si.NameSpan),
                    $"the type alias '{aliasSym.Name}' expects 0 type argument(s), got {si.TypeArguments.Length}")
                {
                    Labels = aliasSym.Declaration is INamedDecl alDecl ? [new LabeledSpan(alDecl.NameSpan, "declared without type parameters here")] : null,
                });
                foreach (var f in si.Fields) CheckExpr(f.Value, scope);
                return LyrType.Error;
            }
            var use = si.TypeArguments.Length > 0 ? new NamedType(si.Path, si.TypeArguments, si.Span) { NameSpan = si.NameSpan } : null;
            var expanded = ExpandAlias(aliasSym, use is not null ? scope : DeclarationScope(aliasSym), use, si.Span);
            if (expanded.IsError)
            {
                foreach (var f in si.Fields) CheckExpr(f.Value, scope);
                return LyrType.Error;
            }
            if (expanded is GenericInstance gi) { sym = gi.Definition; aliasedInstance = gi; }
            else if (expanded is NamedRef nr) sym = nr.Symbol;
            else sym = TypeFacts.SymbolOf(expanded);
        }

        if (sym is not TypeSymbol ts)
        {
            var siNameAt = si.NameSpan.File.IsValid ? si.NameSpan : si.Span;
            if (sym is null)
                Report(siNameAt, "LYR-SEM0011", $"unknown type '{string.Join('.', si.Path)}'",
                    si.Path is [var single]
                        ? NameSuggestion.Note(single, NamesIn(scope, typesOnly: true))
                        : null);
            // Names alone after a name that is no type: 'run { a, b }' meant the parameters of a
            // trailing block, which end with '=>'.
            else if (si.Fields.Any(f => f.IsShorthand))
            {
                var names = string.Join(", ", si.Fields.Select(f => f.Name));
                _de.Report("LYR-SEM0011", Severity.Error, siNameAt,
                    $"'{string.Join('.', si.Path)}' is no type, and '{{ {names} }}' reads as an initializer's fields",
                    DiagnosticNote.Help($"a trailing block names its parameters before '=>': '{si.Path[^1]} {{ {names} => … }}'"));
            }
            // A name that is no type, before braces that read as an initializer's: 'run { x = 5 }'.
            // It said nothing — the error type went on to the lowering, which stopped on it. The
            // likeliest meaning is a trailing block whose assignment lacks its ';'.
            else
                _de.Report("LYR-SEM0011", Severity.Error, siNameAt,
                    $"'{string.Join('.', si.Path)}' is no type, and '{{ {si.Fields.FirstOrDefault()?.Name ?? "…"} = … }}' "
                    + "reads as an initializer's fields",
                    DiagnosticNote.Help("a trailing block that assigns ends the assignment with ';' — "
                        + $"'{si.Path[^1]} {{ {si.Fields.FirstOrDefault()?.Name ?? "x"} = …; }}'"));
            foreach (var f in si.Fields) CheckExpr(f.Value, scope);
            return LyrType.Error;
        }

        // The initializer names its type, and until now that name was resolved and dropped — the
        // enum variant case records its symbol, this one did not, so nothing knew that
        // 'Point { … }' refers to Point. Safe to record only now that no consumer reads this table
        // to decide what KIND of receiver an expression is.
        _result.BindRef(si, ts);

        // A type with a field this module may not name is built where it may: by its factory, in
        // a module that names all of it — what a reader cannot
        // see is an invariant it cannot keep. Rust and Swift draw the same line. One error; the
        // fields check on as usual.
        if (HiddenField(ts) is { } hidden)
            _de.Report(new Diagnostic("LYR-RES0009", Severity.Error, si.NameSpan.File.IsValid ? si.NameSpan : si.Span,
                $"'{ts.Name}' cannot be built here: {_comp.Hidden(hidden)} — its factory builds it")
            {
                Labels = Compilation.HiddenLabel(hidden) is { } hl ? [hl] : null,
            });

        // A generic type takes its type arguments from what is WRITTEN, else from the context,
        // else from the FIELD VALUES, as a call takes them from its arguments:
        // 'P { v = 1 }' with no context anywhere is a 'P<int>'.
        LyrType result;
        Dictionary<GenericParamSymbol, LyrType> subst;
        Dictionary<StructInitField, LyrType>? prechecked = null;
        if (aliasedInstance is not null)
        {
            subst = SubstMap(aliasedInstance);
            result = aliasedInstance;
        }
        else if (ts.Generics.Length > 0 || si.TypeArguments.Length > 0)
        {
            // Written arguments beat the context, as they do for an enum variant: 'Box<int> { … }'
            // says itself which instance is meant, and that holds where there is no context at all.
            LyrType[] args;
            if (si.TypeArguments.Any(IsPlaceholder))
                args = FillPlaceholders(si, ts, expected, scope, out prechecked);
            else if (si.TypeArguments.Length > 0)
            {
                var resolvedArgs = si.TypeArguments.Select(a => ResolveType(a, scope)).ToArray();
                CheckNeverArguments(ts.Generics, resolvedArgs, si.TypeArguments);
                args = FillDefaults(ts, resolvedArgs);
            }
            else if (InstanceFromExpected(expected, ts) is { } fromContext)
                args = fromContext.Arguments;
            else
                args = FillPlaceholders(si, ts, expected, scope, out prechecked);

            // arguments the context gave were refused where the context names them: the
            // annotation's error is the one, and the initializer that takes them says nothing more
            if (args.Length != ts.Generics.Length && si.TypeArguments.Length == 0 && InstanceFromExpected(expected, ts) is not null)
                return LyrType.Error;
            if (args.Length != ts.Generics.Length)
            {
                var siNameAt = si.NameSpan.File.IsValid ? si.NameSpan : si.Span;
                var arityAt = si.TypeArguments.Length > 0 ? TypeArgsSpan(si.TypeArguments, siNameAt) : siNameAt;
                _de.Report(new Diagnostic("LYR-SEM0026", Severity.Error, arityAt,
                    $"generic type '{ts.Name}' expects {ts.Generics.Length} type argument(s), got "
                    + $"{args.Length} — write them ('{ts.Name}<…> {{ … }}') or use it where the type "
                    + "is known")
                {
                    Labels = GenericParamDeclLabel(ts.Generics),
                });
                // Poison instead of checking the fields against UNBOUND parameters: each would
                // add a "cannot assign 'X' to 'T'" behind the one actual cause.
                return LyrType.Error;
            }
            var gi = new GenericInstance(ts, args);
            subst = SubstMap(gi);
            CheckConstraints(ts.Generics, args, si.NameSpan.File.IsValid ? si.NameSpan : si.Span, writtenArgs: si.TypeArguments);
            result = gi;
        }
        else
        {
            result = new NamedRef(ts);
            subst = EmptySubst;
        }

        // One value per field: the lowering writes fields by name, and a second write has no slot to
        // land in. The first occurrence stands; each repeat is reported at its own span, and its
        // value is still checked below so faults inside it surface too.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in si.Fields)
        {
            if (!seen.Add(field.Name))
                _de.Report("LYR-SEM0070", Severity.Error, field.Span,
                    $"duplicate field '{field.Name}' in initializer for '{ts.Name}'");
            if (ts.Members.LookupLocal(field.Name) is FieldSymbol fs)
            {
                // The initializer field names the declared field, and until now that reference was
                // resolved and dropped — 'x = 1' is a use of 'x' the same way the initializer's
                // head is a use of the type, and every-place-this-name-occurs was blind to it.
                _result.BindRef(field, fs);

                var ft = Substitute(FieldType(fs), subst);
                var given = prechecked is not null && prechecked.TryGetValue(field, out var early)
                    ? early : CheckExpr(field.Value, scope, ft);
                CheckAssignable(field.Value, given, ft, field.Span);
            }
            else
            {
                _de.Report("LYR-SEM0015", Severity.Error, field.Span, $"'{ts.Name}' has no field '{field.Name}'");
                CheckExpr(field.Value, scope);
            }
        }

        ReportOmittedFields(si.Span, ts.Name, DeclaredFields(ts.Declaration), seen, si.Fields, si.Rounds.Length);
        return result;
    }

    /// <summary>
    /// The type arguments of <c>Pair&lt;_, string&gt; { first = 3, second = "x" }</c>:
    /// what is written stands, a placeholder comes from the context when the position names
    /// an instance, else from the field values — each checked with as much of its field type as
    /// is known, its type binding what is open, the way a call's arguments bind its parameters.
    /// An initializer without a list is one whose every argument is a placeholder:
    /// what the context does not answer, the values do.
    /// </summary>
    /// <param name="prechecked">The values checked on the way, so the caller checks none twice;
    /// <c>null</c> when the context answered.</param>
    private LyrType[] FillPlaceholders(StructInitExpr si, TypeSymbol ts, LyrType? expected,
        SymbolTable scope, out Dictionary<StructInitField, LyrType>? prechecked)
    {
        prechecked = null;
        var written = si.TypeArguments.Length == 0
            ? new LyrType?[ts.Generics.Length]
            : si.TypeArguments.Select(a => IsPlaceholder(a) ? null : ResolveType(a, scope)).ToArray();
        if (written.Length != ts.Generics.Length)
            return written.Select(a => a ?? LyrType.Error).ToArray(); // the count is reported by the caller

        if (InstanceFromExpected(expected, ts) is { } fromContext)
            return written.Select((a, i) => a ?? fromContext.Arguments[i]).ToArray();

        var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < written.Length; i++)
            if (written[i] is { } bound) map[ts.Generics[i]] = bound;

        prechecked = new Dictionary<StructInitField, LyrType>(ReferenceEqualityComparer.Instance);
        var reported = _de.Diagnostics.Count;
        foreach (var field in si.Fields)
        {
            if (ts.Members.LookupLocal(field.Name) is not FieldSymbol fs || prechecked.ContainsKey(field)) continue;
            var declared = FieldType(fs);
            var partial = Substitute(declared, map);
            var given = CheckExpr(field.Value, scope, HasOpenParam(partial, map) ? null : partial);
            prechecked[field] = given;
            UnifyInfer(declared, given, map, field.Value.Span);
        }

        // A value that fixes no type on its own ('[]', 'null') binds the parameter to a type with
        // a hole in it; that is not an answer, and it is reported as none — unless the value was
        // already reported, and a second line would be noise behind the cause.
        var filled = new LyrType[written.Length];
        for (var i = 0; i < filled.Length; i++)
        {
            if (written[i] is { } bound) filled[i] = bound;
            else if (map.TryGetValue(ts.Generics[i], out var inferred) && !ContainsError(inferred)
                     && Unfixed(inferred) is null) filled[i] = inferred;
            else
            {
                if (_de.Diagnostics.Count == reported)
                    _de.Report("LYR-SEM0060", Severity.Error, si.TypeArguments.Length > i ? si.TypeArguments[i].Span : si.Span,
                        $"cannot infer type argument '{ts.Generics[i].Name}' for '{ts.Name}' — no field "
                        + (si.TypeArguments.Length > 0 ? "value determines it; write it"
                            : $"value determines it; write it: '{ts.Name}<…> {{ … }}'"));
                filled[i] = LyrType.Error;
            }
        }
        return filled;
    }

    /// <summary>The fields a type declares, in declaration order; empty for anything else.</summary>
    private static IReadOnlyList<FieldDecl> DeclaredFields(Node? declaration) => declaration switch
    {
        ClassDecl c => c.Members.OfType<FieldDecl>().ToArray(),
        StructDecl v => v.Members.OfType<FieldDecl>().ToArray(),
        _ => [],
    };

    /// <summary>
    /// An initializer that leaves a field without a default unset (<c>LYR-SEM0106</c>).
    ///
    /// <para>IT WAS THE LOWERING'S JOB, and the lowering has no business refusing a program: the
    /// same omission answered <c>LYR-ICE0002</c> with the note "this compiler version cannot lower
    /// it yet", which is a promise about a future release for a program that will never be valid.
    /// §12.1 reserves that code for VALID Lyric, so the check belongs here — where it also reaches
    /// <c>lyrc check</c>, which never lowers and therefore used to answer "ok".</para>
    ///
    /// <para>EVERY missing field at once, not the first. The lowering threw on the first one it
    /// met, so a three-field omission took three compiles to find; a checker that can see all of
    /// them has no reason to hand them out one at a time.</para>
    /// </summary>
    private void ReportOmittedFields(Span span, string owner, IReadOnlyList<FieldDecl> declared,
        HashSet<string> given, StructInitField[] written, int rounds)
    {
        // A '?T' field has the default 'null' without saying so.
        var missing = declared.Where(f => f.Default is null && f.Type is not NullableType && !given.Contains(f.Name))
            .Select(f => f.Name).ToArray();
        if (missing.Length == 0) return;

        _de.Report("LYR-SEM0106", Severity.Error, span, missing.Length == 1
            ? $"initializer for '{owner}' omits field '{missing[0]}', which has no default"
            : $"initializer for '{owner}' omits {missing.Length} fields with no default: "
              + string.Join(", ", missing.Select(m => $"'{m}'")),
            OmittedFieldsRepair(span, written, rounds, missing));
    }

    /// <summary>
    /// The omitted fields written into the initializer, each set to <c>panic("not written yet")</c>
    /// — a value of every type, which the program stops at where the author has not said one yet,
    /// as the arms of "add missing match arms" do. A reader chooses the real values, so it is
    /// never applied without one. Not offered for an initializer a macro round wrote.
    /// </summary>
    private DiagnosticNote[] OmittedFieldsRepair(Span init, StructInitField[] written, int rounds, string[] missing)
    {
        if (rounds > 0 || !init.File.IsValid || _currentModule is not { } current
            || _comp.Unwatched(current) || _comp.IsNative(current)
            || written.Any(f => !f.Span.File.IsValid || f.Span.File != init.File)) return [];
        var text = _comp.Sources.GetText(init.File);
        var items = string.Join(", ", missing.Select(m => $"{m} = panic(\"not written yet\")"));
        Replacement fix;
        if (written.Length > 0)
        {
            var at = written.Max(f => f.Span.End);
            fix = new Replacement(new Span(init.File, at, at), ", " + items, Applicability.NeedsReview);
        }
        else
        {
            // 'C { }' and 'C {}': the items go before the closing brace
            var close = init.End - 1;
            if (close < 1 || close >= text.Length || text[close] != '}') return [];
            var lead = char.IsWhiteSpace(text[close - 1]) ? "" : " ";
            fix = new Replacement(new Span(init.File, close, close), lead + items + " ", Applicability.NeedsReview);
        }
        return [DiagnosticNote.Suggest($"write the omitted field{(missing.Length == 1 ? "" : "s")} with a placeholder value", fix)];
    }

    // Path resolution for a struct initializer: runs through modules AND type members, meaning enum
    // variants. Yields the final symbol plus, for an enum variant, the surrounding enum type.
    /// <summary>
    /// <c>Pair&lt;int&gt;</c> as the target of a member access.
    ///
    /// <para>The result is a <see cref="NonValueType"/>, as for an ordinary type name: a type is not
    /// a value, and writing it alone gives <c>LYR-SEM0052</c>. It carries the resolved instance
    /// along.</para>
    /// </summary>
    private LyrType CheckTypePath(TypePathExpr tp, SymbolTable scope, LyrType? expected)
    {
        var (sym, _, _) = ResolveInitPath(tp.Path, scope, tp.Span);
        if (sym is FunctionSymbol fs) return CheckInstantiatedFunction(tp, fs, scope, expected);
        if (sym is TypeSymbol { Kind: TypeSymbolKind.Alias } aliasType)
        {
            var use = new NamedType(tp.Path, tp.TypeArguments, tp.Span) { NameSpan = tp.NameSpan };
            var expanded = ExpandAlias(aliasType, scope, use, tp.Span);
            if (expanded.IsError) return LyrType.Error;
            _result.BindRef(tp, aliasType);
            return expanded switch
            {
                GenericInstance gi => new NonValueType(gi.Definition, "type", gi),
                NamedRef nr => new NonValueType(nr.Symbol, "type"),
                _ when TypeFacts.SymbolOf(expanded) is { } target => new NonValueType(target, "type"),
                _ => LyrType.Error,
            };
        }
        if (sym is not TypeSymbol ts)
        {
            foreach (var a in tp.TypeArguments) if (!IsPlaceholder(a)) ResolveType(a, scope);
            if (tp.Path.Length > 1 && (tp.Path[0] == "this" || scope.Lookup(tp.Path[0]) is LocalSymbol or ParameterSymbol or GlobalSymbol))
                return RefuseMemberWithArguments(tp, scope);
            var tpNameAt = tp.NameSpan.File.IsValid ? tp.NameSpan : tp.Span;
            return Report(tpNameAt, "LYR-SEM0011", $"unknown type '{string.Join('.', tp.Path)}'",
                tp.Path is [var single]
                    ? NameSuggestion.Note(single, NamesIn(scope, typesOnly: true))
                    : null);
        }

        _result.BindRef(tp, ts);

        var resolvedArgs = tp.TypeArguments.Select(a => ResolveType(a, scope)).ToArray();
        CheckNeverArguments(ts.Generics, resolvedArgs, tp.TypeArguments);
        var args = FillDefaults(ts, resolvedArgs);
        if (args.Length != ts.Generics.Length)
        {
            var tpNameAt = tp.NameSpan.File.IsValid ? tp.NameSpan : tp.Span;
            _de.Report(new Diagnostic("LYR-SEM0026", Severity.Error, TypeArgsSpan(tp.TypeArguments, tpNameAt),
                $"generic type '{ts.Name}' expects {ts.Generics.Length} type argument(s), "
                + $"got {args.Length}")
            {
                Labels = GenericParamDeclLabel(ts.Generics),
            });
            return new NonValueType(ts, "type");
        }

        CheckConstraints(ts.Generics, args, tp.NameSpan.File.IsValid ? tp.NameSpan : tp.Span, writtenArgs: tp.TypeArguments);
        return new NonValueType(ts, "type", new GenericInstance(ts, args));
    }

    /// <summary>
    /// <c>c.gm&lt;int&gt;</c>, read as a path because of the list, whose head is a value: a member
    /// of that value with type arguments, not a type. Nothing but a call binds a method's
    /// parameters, so it is no value, and the member is looked up to say what is there.
    /// </summary>
    private LyrType RefuseMemberWithArguments(TypePathExpr tp, SymbolTable scope)
    {
        // 'this' is a keyword, so no name of that spelling heads a path but the receiver itself.
        Expr target = tp.Path[0] == "this" ? new ThisExpr(tp.Span) : new IdentifierExpr(tp.Path[0], tp.Span);
        foreach (var part in tp.Path[1..^1])
            target = new MemberExpr(target, part, IsOptional: false, tp.Span) { MemberSpan = tp.Span };
        var member = new MemberExpr(target, tp.Path[^1], IsOptional: false, tp.Span) { MemberSpan = tp.Span };
        _calleePosition.Add(member);
        if (CheckExpr(member, scope).IsError) return LyrType.Error;
        return _result.RefOf(member) switch
        {
            FunctionSymbol { Generics.Length: > 0 } generic => Report(tp.Span, "LYR-SEM0052",
                $"generic method '{generic.Name}' is not a value, also with its type arguments written — "
                + "only a call binds them on a receiver; call it, or write a lambda that calls it"),
            FunctionSymbol plain => Report(tp.Span, "LYR-SEM0026",
                $"'{plain.Name}' is not generic and takes no type arguments"),
            _ => Report(tp.Span, "LYR-SEM0026", $"'{tp.Path[^1]}' takes no type arguments"),
        };
    }

    /// <summary>
    /// <c>ident&lt;int&gt;</c> as a value: the INSTANCE of a generic function
    /// is a function value like any monomorphic function, where the bare generic name is none
    /// (<c>LYR-SEM0052</c>, §8.1). The arguments are written; a placeholder among them is filled
    /// from the function type this position expects (<c>let f: fn(int) -&gt; int = ident&lt;_&gt;</c>,
    /// T8), and one nothing determines is reported, as at a call.
    /// </summary>
    private LyrType CheckInstantiatedFunction(TypePathExpr tp, FunctionSymbol fs, SymbolTable scope,
        LyrType? expected)
    {
        // The import shell stays the bound symbol where there is one, as CheckIdentifier binds it,
        // so unused-import accounting sees this reference too.
        var shell = tp.Path is [var single] ? scope.Lookup(single) : null;
        _result.BindRef(tp, shell is ImportBindingSymbol ? shell : fs);

        // A method reached through its type: static, it is a function like any other; with a
        // receiver, nothing here supplies the object — the sentence its monomorphic twin
        // 'Counter.bump' gets, the value form being 'obj.bump'.
        if (!fs.IsStatic && MemberOwnerOf(tp.Path, scope) is not null)
            return Report(tp.Span, "LYR-SEM0055",
                $"'{fs.Name}' is an instance method and needs a receiver — call it on a value, "
                + $"or declare it 'static fn {fs.Name}(…)'");

        if (tp.TypeArguments.Length != fs.Generics.Length)
        {
            foreach (var a in tp.TypeArguments) if (!IsPlaceholder(a)) ResolveType(a, scope);
            var tpNameAt = tp.NameSpan.File.IsValid ? tp.NameSpan : tp.Span;
            _de.Report(new Diagnostic("LYR-SEM0026", Severity.Error, TypeArgsSpan(tp.TypeArguments, tpNameAt),
                fs.Generics.Length == 0
                    ? $"'{fs.Name}' is not generic and takes no type arguments"
                    : $"generic function '{fs.Name}' expects {fs.Generics.Length} type argument(s), got {tp.TypeArguments.Length}")
            {
                Labels = fs.Generics.Length > 0
                    ? GenericParamDeclLabel(fs.Generics)
                    : fs.Declaration is FunctionDecl fdecl && fdecl.NameSpan.File.IsValid
                        ? [new LabeledSpan(fdecl.NameSpan, "declared without type parameters here")]
                        : null,
            });
            return LyrType.Error;
        }

        var declared = FnTypeOf(fs);
        var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < fs.Generics.Length; i++)
            if (!IsPlaceholder(tp.TypeArguments[i]))
            {
                map[fs.Generics[i]] = ResolveType(tp.TypeArguments[i], scope);
                if (map[fs.Generics[i]] is NeverType) CheckNeverArgument(fs.Generics[i], tp.TypeArguments[i].Span);
            }

        // What is written binds first (the rule of the call); the expected function type fills
        // the rest, and only the rest, because UnifyInfer never overwrites.
        if (expected is FnType wanted) UnifyInfer(declared, wanted, map, tp.Span);
        foreach (var generic in fs.Generics)
            if (!map.ContainsKey(generic))
            {
                _de.Report(new Diagnostic("LYR-SEM0060", Severity.Error, tp.NameSpan.File.IsValid ? tp.NameSpan : tp.Span,
                    $"cannot infer type argument '{generic.Name}' for '{fs.Name}' — this position "
                    + "expects no particular function type; write it")
                {
                    Labels = SingleGenericParamLabel(generic),
                });
                return LyrType.Error;
            }

        CheckInferredConstraints(fs.Generics, map, tp.NameSpan.File.IsValid ? tp.NameSpan : tp.Span);

        // Which instance is meant is settled here, in declaration order, as for a call.
        _result.SetTypeArguments(tp, fs.Generics.Select(g => map[g]).ToArray());
        return Substitute(declared, map);
    }

    /// <summary>The type whose member the last segment of <paramref name="path"/> is, when the
    /// segment before it names a type; <c>null</c> for a free function, through a module or not.</summary>
    private static TypeSymbol? MemberOwnerOf(string[] path, SymbolTable scope)
    {
        if (path.Length < 2) return null;
        Symbol? cur = scope.Lookup(path[0]);
        if (cur is ImportBindingSymbol ib0) cur = ib0.Target;
        for (var i = 1; i < path.Length - 1 && cur is not null; i++)
        {
            cur = cur switch
            {
                ModuleSymbol mod => mod.Members.LookupLocal(path[i]),
                TypeSymbol t => t.Members.LookupLocal(path[i]),
                _ => null,
            };
            if (cur is ImportBindingSymbol ib) cur = ib.Target;
        }
        return cur as TypeSymbol;
    }

    /// <summary>The <c>_</c> of a type argument list: a position the
    /// inference fills. Only that — anywhere else <see cref="ResolveType"/> refuses it.</summary>
    private static bool IsPlaceholder(TypeNode node) =>
        node is NamedType { Path: ["_"], TypeArguments.Length: 0 };

    private (Symbol? sym, TypeSymbol? owner, GenericInstance? ownerInstance) ResolveInitPath(string[] path, SymbolTable scope, Span span)
    {
        // A public type of std.core is visible without an import, in
        // an initializer as in a type position: 'Exception { text = "…" }'. The scope wins.
        var cur = scope.Lookup(path[0]) ?? ImplicitType(span.File, path[0]);
        if (cur is ImportBindingSymbol ib0)
        {
            // A mention of the import: 'a.Cat { … }' names the module as 'a.make()' does.
            _binding.MarkQualifier(span.File, ib0);
            cur = ib0.Target;
        }
        TypeSymbol? owner = null;
        GenericInstance? ownerInstance = null;
        for (var i = 1; i < path.Length && cur is not null; i++)
        {
            GenericInstance? stepInstance = null;
            if (cur is TypeSymbol { Kind: TypeSymbolKind.Alias, Generics.Length: 0 } stepAlias)
            {
                var expanded = ExpandConcreteAlias(stepAlias, span);
                if (expanded is GenericInstance gi) { cur = gi.Definition; stepInstance = gi; }
                else if (expanded is NamedRef nr) cur = nr.Symbol;
                else if (TypeFacts.SymbolOf(expanded) is { } stepTarget) cur = stepTarget;
            }
            owner = cur as TypeSymbol;
            ownerInstance = stepInstance;
            var throughModule = cur is ModuleSymbol;
            cur = cur switch
            {
                ModuleSymbol mod => mod.Members.LookupLocal(path[i]),
                TypeSymbol t => t.Members.LookupLocal(path[i]),
                _ => null
            };
            if (throughModule) Reach(cur, span);
            if (cur is ImportBindingSymbol ib) cur = ib.Target;
        }
        return cur is EnumVariantSymbol ? (cur, owner, ownerInstance) : (cur, null, null);
    }

    // The expected type (Shape, ?Shape, Opt<int>) yields the enum definition plus its instance.
    private static (TypeSymbol def, GenericInstance? instance)? EnumFromExpected(LyrType? expected)
    {
        var t = expected is Optional o ? o.Inner : expected;
        return t switch
        {
            NamedRef { Symbol: { Kind: TypeSymbolKind.Enum } d } => (d, null),
            GenericInstance { Definition.Kind: TypeSymbolKind.Enum } gi => (gi.Definition, gi),
            _ => null
        };
    }

    private static GenericInstance? ExpectedInstance(LyrType? expected, TypeSymbol owner) =>
        EnumFromExpected(expected) is { } x && ReferenceEquals(x.def, owner) ? x.instance : null;

    /// <summary>
    /// The instance the context asks for, when it is an instance of <paramref name="owner"/>.
    ///
    /// <para>The counterpart of <see cref="ExpectedInstance"/> for a struct or class initializer.
    /// The definition must MATCH: an expectation of <c>Box&lt;int&gt;</c> says nothing about a
    /// <c>Pair { … }</c>, and taking its arguments anyway would silently build the wrong instance.
    /// </para>
    /// </summary>
    private static GenericInstance? InstanceFromExpected(LyrType? expected, TypeSymbol owner)
    {
        var t = expected is Optional o ? o.Inner : expected;
        return t is GenericInstance gi && ReferenceEquals(gi.Definition, owner) ? gi : null;
    }

    private LyrType CheckVariantInit(StructInitExpr si, EnumVariantSymbol ev, TypeSymbol enumTs,
        GenericInstance? instance, SymbolTable scope)
    {
        _result.BindRef(si, ev);
        var v = (EnumVariant)ev.Declaration!;

        // WRITTEN arguments beat the context: 'Ev<int>.Hit { … }' says itself which instance is
        // meant, and that holds where there is no context at all ('let e = …').
        if (si.TypeArguments.Length > 0 && enumTs.Generics.Length > 0)
        {
            var written = si.TypeArguments.Select(a => ResolveType(a, scope)).ToArray();
            if (written.Length != enumTs.Generics.Length)
                _de.Report(new Diagnostic("LYR-SEM0026", Severity.Error, TypeArgsSpan(si.TypeArguments, si.NameSpan),
                    $"generic enum '{enumTs.Name}' expects {enumTs.Generics.Length} type "
                    + $"argument(s), got {written.Length}")
                {
                    Labels = GenericParamDeclLabel(enumTs.Generics),
                });
            else
            {
                CheckConstraints(enumTs.Generics, written, si.NameSpan.File.IsValid ? si.NameSpan : si.Span, writtenArgs: si.TypeArguments);
                instance = new GenericInstance(enumTs, written);
            }
        }

        var subst = instance is not null ? SubstMap(instance) : EmptySubst;

        LyrType result;
        if (instance is not null) result = instance;
        else if (enumTs.Generics.Length > 0 || si.TypeArguments.Length > 0)
        {
            // A generic enum without a context instance, or with type arguments on the variant.
            var siNameAt = si.NameSpan.File.IsValid ? si.NameSpan : si.Span;
            _de.Report(new Diagnostic("LYR-SEM0026", Severity.Error,
                si.TypeArguments.Length > 0 ? TypeArgsSpan(si.TypeArguments, siNameAt) : siNameAt,
                $"generic enum '{enumTs.Name}' expects {enumTs.Generics.Length} type argument(s) "
                + "— write them ('Enum<int>.Variant { … }') or use it where the type is known")
            {
                Labels = GenericParamDeclLabel(enumTs.Generics),
            });
            result = LyrType.Error;
        }
        else result = new NamedRef(enumTs);

        if (v.StructFields is not { } decls)
        {
            _de.Report("LYR-SEM0031", Severity.Error, si.Span, v.TupleFields is not null
                ? $"variant '{ev.Name}' has a tuple payload — construct it as '{ev.Name}(…)'"
                : $"variant '{ev.Name}' has no payload");
            foreach (var f in si.Fields) CheckExpr(f.Value, scope);
            return result;
        }

        // One value per field, as for a struct or class initializer.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in si.Fields)
        {
            if (!seen.Add(field.Name))
                _de.Report("LYR-SEM0070", Severity.Error, field.Span,
                    $"duplicate field '{field.Name}' in initializer for variant '{ev.Name}'");
            if (Array.Find(decls, d => d.Name == field.Name) is { } fd)
            {
                // As for a struct, the field written in an initializer is a use of the declared one.
                if (Array.Find(ev.Fields, s => ReferenceEquals(s.Declaration, fd)) is { } variantField)
                    _result.BindRef(field, variantField);

                var ft = Substitute(ResolveType(fd.Type, enumTs.Members), subst);
                CheckAssignable(field.Value, CheckExpr(field.Value, scope, ft), ft, field.Span);
            }
            else
            {
                _de.Report("LYR-SEM0015", Severity.Error, field.Span, $"variant '{ev.Name}' has no field '{field.Name}'");
                CheckExpr(field.Value, scope);
            }
        }

        ReportOmittedFields(si.Span, ev.Name, decls, seen, si.Fields, si.Rounds.Length);
        return result;
    }

    /// <summary>
    /// An <c>if</c> as an expression, with flow narrowing in both branches, like the statement form.
    /// </summary>
    /// <remarks>
    /// <para>Without the narrowing, <c>if (a == null) 0 else a</c> would be a type error
    /// (<c>LYR-SEM0001</c>) although the statement form <c>if (a == null) { return 0; } return a;</c>
    /// works next to it, for the same proof about the same value.</para>
    /// </remarks>
    private LyrType CheckIfExpr(IfExpr iff, SymbolTable scope, LyrType? expected = null)
    {
        var snapshot = new Dictionary<Symbol, LyrType>(_narrowed, ReferenceEqualityComparer.Instance);
        LyrType thenT;
        LyrType elseT;

        if (iff.Condition is LetCondExpr letCond)
        {
            var thenScope = BindLetCondition(letCond, scope, "'if let'");
            thenT = CheckExpr(iff.Then, thenScope, expected);
            _narrowed = new Dictionary<Symbol, LyrType>(snapshot, ReferenceEqualityComparer.Instance);
            elseT = CheckExpr(iff.Else, scope, expected);
        }
        else
        {
            CheckCondition(iff.Condition, scope);

            var (thenFacts, elseFacts) = NarrowingFacts(iff.Condition);
            Apply(thenFacts);
            thenT = CheckExpr(iff.Then, scope, expected);

            // Back to the state BEFORE the then branch: what held there is precisely what does not hold
            // in the else branch.
            _narrowed = new Dictionary<Symbol, LyrType>(snapshot, ReferenceEqualityComparer.Instance);
            Apply(elseFacts);
            elseT = CheckExpr(iff.Else, scope, expected);
        }

        _narrowed = snapshot;

        // Both branches give nothing: so does the 'if' (06 §9 rule 2), whatever its position
        // wants — as a 'match' whose arms all leave is 'never' there too.
        if (thenT is NeverType && elseT is NeverType) return LyrType.Never;

        // With a context the arms check AGAINST it and the expression HAS it (§3.1/§6.9 since
        // 2.1): an unsuffixed literal arm adapts, and each arm meets the context as an
        // ordinary assignment. Unification among the arms is the contextless rule.
        if (expected is not null && !expected.IsError)
        {
            CheckAssignable(iff.Then, thenT, expected, iff.Then.Span);
            CheckAssignable(iff.Else, elseT, expected, iff.Else.Span);
            return expected;
        }

        return Unify(iff.Then, thenT, iff.Else, elseT, iff.Span);
    }

    /// <summary>
    /// A value block where an expression is wanted — a branch of an 'if' expression, the
    /// right of '??'. It is worth its tail. Without one it gives no value: 'never' when every
    /// path through it leaves — 'return', 'throw', 'break', 'continue' — and nothing otherwise,
    /// which a position that wants a value refuses.
    /// </summary>
    private LyrType CheckBlockExpr(BlockExpr block, SymbolTable scope, LyrType? expected)
    {
        var wanted = expected is null || expected.IsError || expected is NeverType || TypeFacts.IsVoid(expected) ? null : expected;
        var savedTail = _tailExpected;
        _tailExpected = wanted;
        CheckBlock(block.Block, scope);
        _tailExpected = savedTail;

        if (block.Block.Tail is { } tail) return _result.TypeOf(tail.Expr);
        if (Flow.AlwaysExits(block.Block, _result)) return LyrType.Never;
        if (wanted is null) return LyrType.Void;
        _de.Report("LYR-SEM0033", Severity.Error, block.Span,
            "this block stands where a value is wanted — end it in a tail expression without ';', or leave on every path");
        return LyrType.Error;
    }

    /// <summary>
    /// A <c>null</c> branch makes the other one optional: <c>if (c) 5 else null</c> is <c>?int</c>.
    /// Yields <c>null</c> when neither side is the <c>null</c> literal.
    ///
    /// <para>The case does not go through <c>IsAssignable</c> in EITHER direction: <c>null</c> is no
    /// <c>int</c>, and <c>int</c> is no <c>null</c>. The widening rule <c>T</c> to <c>?T</c> applies
    /// only where a target type already stands — an assignment, a parameter, a return. In an arm
    /// unification there is none; the result type arises here.</para>
    ///
    /// <para>One function rather than two, because the <c>if</c> expression and the <c>match</c>
    /// expression have separate unifications.</para>
    /// </summary>
    private static LyrType? WidenAgainstNull(LyrType a, LyrType b)
    {
        if (a is NullType && b is not NullType) return b is Optional ? b : new Optional(b);
        if (b is NullType && a is not NullType) return a is Optional ? a : new Optional(a);
        return null;   // the null/null case too: there the `Equal` above already decided
    }

    private LyrType Unify(Expr ae, LyrType a, Expr be, LyrType b, Span span)
    {
        if (LyrType.Equal(a, b)) return a;
        if (a.IsError) return b;
        if (b.IsError) return a;
        // A diverging branch contributes nothing (§6.9): 'if (c) v else throw e' is the type of 'v'.
        if (a is NeverType) return b;
        if (b is NeverType) return a;

        // A `null` branch makes the other one optional: `if (c) 5 else null` is `?int`.
        //
        // The case does not go through `IsAssignable` in either direction: `null` is not `int`, and
        // `int` is not `null`. The widening rule `T` -> `?T` applies only where a target type already
        // stands — an assignment, a parameter, a return. In an arm unification there is none.
        //
        // `?T` against `T` needs no line of its own: `IsAssignable` carries the widening there,
        // because one of the two sides is the finished target type.
        if (WidenAgainstNull(a, b) is { } widened) return widened;

        // Symmetrically adapt an untyped numeric literal (or pure literal expression) when the other
        // branch has a concrete numeric type and the literal fits it.
        if (TypeFacts.IsNumeric(a) && a is PrimitiveType pa && LiteralAdaptsTo(be, pa))
        {
            AdaptLiteralType(be, pa);
            return a;
        }
        if (TypeFacts.IsNumeric(b) && b is PrimitiveType pb && LiteralAdaptsTo(ae, pb))
        {
            AdaptLiteralType(ae, pb);
            return b;
        }

        if (IsAssignable(be, b, a, coercionSite: false)) return a;
        if (IsAssignable(ae, a, b, coercionSite: false)) return b;
        var aText = TypeFacts.Display(a);
        var bText = TypeFacts.Display(b);
        _de.Report(new Diagnostic("LYR-SEM0016", Severity.Error, be.Span,
            $"incompatible branch types: '{aText}' vs '{bText}'")
        {
            PrimaryLabel = $"found '{bText}' here",
            Labels = ae.Span.File.IsValid ? [new LabeledSpan(ae.Span, $"first branch has type '{aText}' here")] : null,
        });
        return a;
    }

    private List<LyrType> CheckMatch(Node match, Expr scrutinee, MatchArm[] arms, SymbolTable scope, bool asExpression,
        LyrType? expected = null, List<Span>? armSpans = null, List<Expr?>? armExprs = null)
    {
        var st = CheckExpr(scrutinee, scope);
        var bodies = new List<LyrType>();
        var valueless = new List<MatchArm>();
        var patternsClean = true;
        foreach (var arm in arms)
        {
            var armScope = new SymbolTable(scope);
            var before = _de.Diagnostics.Count;
            BindPattern(arm.Pattern, st, armScope);
            if (_de.Diagnostics.Count > before) patternsClean = false;
            if (arm.Guard is not null) CheckCondition(arm.Guard, armScope);
            switch (arm.Body)
            {
                case Block b:
                {
                    var savedTail = _tailExpected;
                    _tailExpected = asExpression ? expected : null;
                    CheckBlock(b, armScope);
                    _tailExpected = savedTail;

                    if (b.Tail is { } tail)
                    {
                        // A block arm WITH a tail delivers the tail's value (§6.9): it takes part
                        // in the unification exactly as an expression arm does. In a match
                        // STATEMENT the value goes nowhere, so the tail is held to the expression
                        // statement rule — a bare value there is the same mistake as 'x;'.
                        var tt = _result.TypeOf(tail.Expr);
                        if (!asExpression)
                        {
                            // An 'if', a 'match' or a 'loop' standing last is the statement it
                            // would be anywhere in the block (the tail rule): no bare value.
                            if (Unmarked(tail.Expr) is not (CallExpr or AssignExpr or ThrowExpr or ErrorExpr or MacroCallExpr
                                or IfExpr or MatchExpr or LoopExpr))
                                _de.Report("LYR-SEM0022", Severity.Error, tail.Span,
                                    "expression statement has no effect (only calls and assignments are allowed)");
                            break;
                        }
                        if (expected is not null && !expected.IsError)
                            CheckAssignable(tail.Expr, tt, expected, tail.Span);
                        bodies.Add(tt);
                        armSpans?.Add(tail.Span);
                        armExprs?.Add(tail.Expr);
                        break;
                    }

                    // Without a tail a block has no value. One that leaves on every path —
                    // 'return', 'throw', 'break', 'continue' — contributes nothing to the
                    // unification; one that runs to its end is worth nothing, which is decided
                    // below, when the other arms are known.
                    if (asExpression && !Flow.AlwaysExits(b, _result)) valueless.Add(arm);
                    break;
                }
                case Expr e:
                    var bt = CheckExpr(e, armScope, expected);
                    // With a context the arm checks AGAINST it (§3.1/§6.9 since 2.1): a
                    // literal arm adapts, a misfit is the assignment error at the arm.
                    if (expected is not null && !expected.IsError)
                        CheckAssignable(e, bt, expected, e.Span);
                    bodies.Add(bt);
                    armSpans?.Add(e.Span);
                    armExprs?.Add(e);
                    break;
            }
        }
        // A block arm that neither delivers a value nor leaves. In a match nobody takes a value
        // from — every arm such a block, or a call that gives none — it is an arm like the
        // others, and the match is worth nothing. Beside an arm that does deliver one, or where
        // the position wants a value, it is the mistake.
        if (valueless.Count > 0)
        {
            var wanted = expected is not null && !expected.IsError && expected is not NeverType && !TypeFacts.IsVoid(expected);
            if (wanted || bodies.Any(t => !t.IsError && t is not NeverType && !TypeFacts.IsVoid(t)))
                foreach (var arm in valueless)
                    _de.Report("LYR-SEM0033", Severity.Error, arm.Span,
                        "a block arm of a match expression delivers the arm's value — end it in a tail "
                        + "expression without ';', or leave on every path");
            else
            {
                bodies.Add(LyrType.Void);
                armExprs?.Add(null);
            }
        }

        // Faulty patterns would only produce follow-up noise, so exhaustiveness is skipped then.
        if (patternsClean && !st.IsError)
            CheckExhaustiveness(match, st, arms, CatchSetOf(scrutinee));
        return bodies;
    }

    // --- exhaustiveness: enum variants, bool and ?T are enumerated, while open types (int, string,
    // --- …) need a '_' or binding arm. Guards do not count. ---

    /// <summary>
    /// An arm no value reaches is a warning (Rust's <c>unreachable_patterns</c>): every
    /// arm after an unguarded arm that matches everything, and an unguarded arm that repeats a
    /// unit variant, a literal or <c>null</c> an unguarded arm above already tests. A warning
    /// and not an error, as the specification says; a typo in a bare name gets this beside the
    /// unused binding it leaves.
    /// </summary>
    private void CheckReachability(LyrType scrutinee, MatchArm[] arms)
    {
        MatchArm? everything = null;
        var tested = new Dictionary<string, MatchArm>(StringComparer.Ordinal);
        foreach (var arm in arms)
        {
            if (everything is { } above)
            {
                _de.Report("LYR-SEM0112", Severity.Warning, arm.Pattern.Span,
                    "unreachable arm: the arm above matches every value", new DiagnosticNote(above.Pattern.Span, "this one"));
                continue;
            }

            if (ExactKey(arm.Pattern) is { } key)
            {
                if (tested.TryGetValue(key, out var earlier))
                {
                    _de.Report("LYR-SEM0112", Severity.Warning, arm.Pattern.Span,
                        $"unreachable arm: '{key}' is matched by an arm above", new DiagnosticNote(earlier.Pattern.Span, "this one"));
                    continue;
                }
                if (arm.Guard is null) tested[key] = arm;
            }

            if (arm.Guard is null && IsIrrefutable(arm.Pattern, scrutinee)) everything = arm;
        }
    }

    /// <summary>A pattern that tests one value and nothing else, as its text: a unit variant,
    /// a literal, <c>null</c>. Anything with a binding or a payload is not one.</summary>
    private static string? ExactKey(Pattern pattern) => pattern switch
    {
        VariantPattern { TupleElements: null, StructFields: null } v => "." + v.Path[^1],
        LiteralPattern { Literal: NullLiteralExpr } => "null",
        LiteralPattern { Literal: IntLiteralExpr n } => n.Value.ToString(),
        LiteralPattern { Literal: UnaryExpr { Operator: UnaryOp.Neg, Operand: IntLiteralExpr n } } => "-" + n.Value,
        LiteralPattern { Literal: StringLiteralExpr s } => "\"" + s.Value + "\"",
        LiteralPattern { Literal: CharLiteralExpr c } => "'" + char.ConvertFromUtf32(c.CodePoint) + "'",
        LiteralPattern { Literal: BoolLiteralExpr b } => b.Value ? "true" : "false",
        _ => null,
    };

    private void CheckExhaustiveness(Node match, LyrType scrutinee, MatchArm[] arms, LyrType[]? set = null)
    {
        CheckReachability(scrutinee, arms);
        var pats = new List<Pattern>();
        foreach (var arm in arms)
            if (arm.Guard is null) Flatten(arm.Pattern, pats);
        _nonExhaustive = null;
        var missing = set is not null ? MissingFromSet(set, pats, scrutinee) : MissingCases(scrutinee, pats);
        if (missing.Count == 0)
        {
            _result.MarkMatchExhaustive(match);
            return;
        }
        // The witness is the point: a name for what is missing beats a count of it. "no arm
        // matches 'Some(false)'" says which value falls through and what to write; "missing
        // case(s): 'Some'" said only that something about 'Some' was wrong, and for a nested
        // payload it was not even that.
        var what = missing is ["_"]
            ? "add a '_' or binding arm to cover the remaining values"
            : missing is [var only]
                ? $"no arm matches '{only}'"
                : $"no arm matches {string.Join(", ", missing.Select(m => $"'{m}'"))}";
        var matchAt = match switch
        {
            MatchExpr me => me.Scrutinee.Span,
            MatchStmt ms => ms.Scrutinee.Span,
            _ => match.Span,
        };
        if (_nonExhaustive is { } open)
            _de.Report("LYR-SEM0050", Severity.Error, matchAt,
                $"match on '{TypeFacts.Display(scrutinee)}' is not exhaustive — {what}",
                DiagnosticNote.Help($"'{open.Name}' is '@NonExhaustive': a later version of its package may add to it, "
                                   + "so a match outside that package covers it with a '_' or binding arm"));
        else
            _de.Report("LYR-SEM0050", Severity.Error, matchAt,
                $"match on '{TypeFacts.Display(scrutinee)}' is not exhaustive — {what}");
    }

    /// <summary>The set a catch binding carries, when the scrutinee is one: the binding
    /// of a set clause or of a clause without a type — a 'let', so it holds what the clause took.</summary>
    private LyrType[]? CatchSetOf(Expr scrutinee) =>
        scrutinee is IdentifierExpr id && _result.RefOf(id) is LocalSymbol { Declaration: CatchClause clause } binding
        // A binding of ONE type is that type, and is matched as a value of it.
        && (_error is null || binding.Type is NamedRef { Symbol: var root } && ReferenceEquals(root, _error))
            ? _result.CatchSet(clause)
            // A type-set pattern's 'let' binding carries its set as a clause's does.
            : scrutinee is IdentifierExpr held
              && _result.RefOf(held) is LocalSymbol { Declaration: TypeSetPattern { Types.Length: > 1 } pattern, IsMutable: false }
                ? _result.TypeSet(pattern) : null;

    /// <summary>What the arms leave of a catch binding's set: every type of the set no
    /// unguarded type pattern covers — the type itself, or an interface it conforms to — as the
    /// pattern to add. A default covers all of it.</summary>
    private List<string> MissingFromSet(LyrType[] set, List<Pattern> pats, LyrType scrutinee)
    {
        if (pats.Any(p => IsIrrefutable(p, scrutinee, nested: false))) return [];
        var tested = pats.OfType<TypePattern>().Select(p => _result.TypeTested(p)).OfType<LyrType>()
            .Concat(pats.OfType<TypeSetPattern>().SelectMany(p => _result.TypeSet(p) ?? [])).ToList();
        return set.Where(t => !tested.Any(u => ThrownCoveredBy(t, u, _currentModule)))
            .Select(t => $"_: {TypeFacts.Display(t)}").ToList();
    }

    private static void Flatten(Pattern p, List<Pattern> into)
    {
        if (p is OrPattern o) foreach (var a in o.Alternatives) Flatten(a, into);
        else into.Add(p);
    }

    /// <summary>
    /// What the arms leave uncovered, as WITNESS PATTERNS: values written the way a pattern is
    /// written, so the answer names what to add rather than what is wrong. Empty means exhaustive.
    ///
    /// <para>Exact where it answers at all. A variant with ONE payload field recurses into that
    /// field, so <c>Some(true)</c> and <c>None</c> over an <c>Opt&lt;bool&gt;</c> report
    /// <c>Some(false)</c>. A variant with several fields is reported as a whole when nothing
    /// covers it and considered covered otherwise — a partial answer per column needs the
    /// pattern matrix, and a witness that turns out to BE covered is worse than none.</para>
    ///
    /// <para><paramref name="nested"/> travels with the meaning of a bare name: at the top of a
    /// match a name over a <c>?T</c> leaves <c>null</c> uncovered, inside a payload it binds the
    /// whole optional and covers it (§7.6).</para>
    /// </summary>
    private List<string> MissingCases(LyrType type, List<Pattern> pats, bool nested = false)
    {
        if (pats.Any(p => IsIrrefutable(p, type, nested))) return [];
        switch (type)
        {
            case Optional o:
            {
                var missing = new List<string>();
                if (!pats.Any(IsNullPattern)) missing.Add("null");
                missing.AddRange(MissingCases(o.Inner, pats.Where(p => !IsNullPattern(p)).ToList(), nested));
                return missing;
            }
            case PrimitiveType { Kind: PrimitiveKind.Bool }:
            {
                var missing = new List<string>();
                if (!pats.Any(p => p is LiteralPattern { Literal: BoolLiteralExpr { Value: true } })) missing.Add("true");
                if (!pats.Any(p => p is LiteralPattern { Literal: BoolLiteralExpr { Value: false } })) missing.Add("false");
                return missing;
            }
            case ArrayOf array:
                return MissingArrayCases(array, pats);
            case SliceOf view:
                return MissingArrayCases(new ArrayOf(view.Element), pats);
            case InlineArrayOf inline:
                return MissingArrayCases(new ArrayOf(inline.Element), pats, inline.Length);
            case TupleOf tuple:
                return MissingTupleCases(tuple, pats);
            default:
                // '@NonExhaustive': outside the package that declares it, a later version
                // may add one more — which only a default covers, as it covers an open type
                if (EnumDefOf(type) is { Declaration: EnumDecl ed } enumTs)
                    return [.. MissingVariants(type, ed, enumTs, pats), .. ForeignNonExhaustive(enumTs, ed.Attributes)];
                // A sealed interface's conformers are a closed set: type patterns
                // cover it; an open interface needs the default.
                if (TypeFacts.SymbolOf(type) is { Kind: TypeSymbolKind.Interface } sealedIface && IsSealed(sealedIface))
                    return [.. MissingConformers(sealedIface, pats),
                        .. ForeignNonExhaustive(sealedIface, ((InterfaceDecl)sealedIface.Declaration!).Attributes)];
                return ["_"]; // an open type is coverable only by a default
        }
    }

    /// <summary>
    /// A TUPLE scrutinee: <c>match ((e, m))</c> over <c>(E, int)</c>.
    ///
    /// <para>There was no case for this at all, so a tuple fell to the default and demanded a
    /// <c>_</c> arm however completely the arms covered it. The lowering has known the form since
    /// 4.4; only the coverage did not.</para>
    ///
    /// <para>DECIDED ONLY WHERE THE DISTINCTIONS LIVE IN ONE COLUMN, and that restriction is the
    /// point rather than an oversight. With one refutable column the other columns are wildcards
    /// in every row, so coverage of the tuple IS coverage of that column — the reduction is exact.
    /// With two, it is not: <c>(A, true)</c> beside <c>(B, false)</c> covers each column and
    /// leaves <c>(A, false)</c> open, so checking columns independently would ACCEPT a match with
    /// a hole. Deciding that properly is the pattern matrix of Maranget's algorithm, and half of
    /// one would be worse than none — a wrong "exhaustive" removes the last arm's test in the
    /// lowering, which turns a missing case into whatever the previous arm did.</para>
    ///
    /// <para>So two or more testing columns keep today's answer: a <c>_</c> or binding arm. That
    /// refuses a match a person may see as complete, which is a cost — but it is the cost that was
    /// already being paid for every tuple, and nothing that compiles today stops compiling.</para>
    /// </summary>
    private List<string> MissingTupleCases(TupleOf tuple, List<Pattern> pats)
    {
        var rows = pats.OfType<TuplePattern>()
            .Where(t => t.Elements.Length == tuple.Elements.Length)
            .ToList();
        if (rows.Count == 0) return ["_"];

        var testing = new List<int>();
        for (var i = 0; i < tuple.Elements.Length; i++)
        {
            var element = tuple.Elements[i];
            if (rows.Any(r => !IsIrrefutable(r.Elements[i], element, nested: true)))
                testing.Add(i);
        }

        // Every row is wildcards throughout: the first one already matches everything.
        if (testing.Count == 0) return [];
        if (testing.Count > 1) return ["_"];

        var column = testing[0];
        var missing = MissingCases(tuple.Elements[column],
            rows.Select(r => r.Elements[column]).ToList(), nested: true);

        return missing.Select(m => TupleWitness(m, column, tuple.Elements.Length)).ToList();
    }

    /// <summary>A hole in one column, written as the tuple it stands for: <c>(_, E.B, _)</c>. The
    /// witness is what makes the diagnostic worth reading, so it keeps its shape here too.</summary>
    private static string TupleWitness(string missing, int column, int arity)
    {
        var parts = new string[arity];
        for (var i = 0; i < arity; i++) parts[i] = i == column ? missing : "_";
        return "(" + string.Join(", ", parts) + ")";
    }

    /// <summary>
    /// <c>["_"]</c> where <paramref name="ts"/> — an enum, a sealed interface — carries
    /// <c>@NonExhaustive</c> of <c>std.core</c> and the match stands outside the package
    /// that declares it; the type is named in <see cref="_nonExhaustive"/> for the diagnostic.
    /// The attribute is read from the declaring module's scope: that module may be checked after
    /// this match, and its attributes bound only then.
    /// </summary>
    private List<string> ForeignNonExhaustive(TypeSymbol ts, AttributeNode[] attributes)
    {
        if (attributes.Length == 0 || _currentModule is not { Path: [var here, ..] }
            || _coreMembers?.LookupLocal("NonExhaustive") is not TypeSymbol marker
            || _comp.Modules.FirstOrDefault(m => DeclaredInModule(ts, m)) is not { Path: [var package, ..] } declaring
            || package == here)
            return [];
        Symbol? Named(AttributeNode a) => a.Path is [var name]
            ? declaring.Members.Lookup(name)
            : _comp.FindModule(a.Path[..^1])?.Members.LookupLocal(a.Path[^1]);
        if (!attributes.Any(a => (_result.RefOf(a) ?? Named(a)) is var found
                                 && ReferenceEquals(found is ImportBindingSymbol shell ? shell.Target : found, marker)))
            return [];
        _nonExhaustive = ts;
        return ["_"];
    }

    /// <summary>The <c>@NonExhaustive</c> type the last coverage question left a default open for.</summary>
    private TypeSymbol? _nonExhaustive;

    /// <summary>The variants no arm covers, each as a witness. A variant with one payload field
    /// is followed into that field, which is where a nested hole usually is.</summary>
    private List<string> MissingVariants(LyrType type, EnumDecl ed, TypeSymbol enumTs, List<Pattern> pats)
    {
        var subst = type is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        var missing = new List<string>();

        foreach (var variant in ed.Variants)
        {
            var rows = pats.Where(p => NamesVariant(p, variant.Name, enumTs)).ToList();
            if (rows.Count == 0) { missing.Add(WitnessOf(variant)); continue; }
            if (rows.Any(p => CoveredVariant(p, type, enumTs) == variant.Name)) continue;

            // One payload field: the hole is inside it, and the recursion names it.
            if (variant.TupleFields is { Length: 1 } fields)
            {
                var column = new List<Pattern>();
                foreach (var row in rows)
                    if (row is VariantPattern { TupleElements: [var only] }) Flatten(only, column);
                var fieldType = Substitute(ResolveType(fields[0], enumTs.Members), subst);
                foreach (var witness in MissingCases(fieldType, column, nested: true))
                    missing.Add($".{variant.Name}({witness})");
                continue;
            }

            missing.Add(WitnessOf(variant));
        }
        return missing;
    }

    /// <summary>Does this pattern name that variant at all — covering it or only partly?</summary>
    private bool NamesVariant(Pattern p, string variant, TypeSymbol enumTs) => p switch
    {
        VariantPattern v => v.Path[^1] == variant,
        _ => false,
    };

    /// <summary>A variant written as a pattern, with its payload left open — in the dotted form,
    /// since a bare name would be a binding.</summary>
    private static string WitnessOf(EnumVariant variant) => variant switch
    {
        { TupleFields: { } tuple } => $".{variant.Name}({string.Join(", ", tuple.Select(_ => "_"))})",
        { StructFields: not null } => "." + variant.Name + " { … }",
        _ => "." + variant.Name,
    };

    /// <summary>
    /// The lengths an array match leaves open. An arm whose fixed positions all bind without
    /// testing covers its length exactly, or every length from there up when it carries a rest;
    /// the answer is the smallest length nothing covers, written as a pattern.
    /// </summary>
    private List<string> MissingArrayCases(ArrayOf array, List<Pattern> pats, int? fixedLength = null)
    {
        var exact = new HashSet<int>();
        var open = int.MaxValue; // the smallest length from which on everything is covered

        foreach (var p in pats)
        {
            if (p is not ArrayPattern ap) continue;
            var positions = ap.Elements.Where(e => e is not RestPattern).ToArray();

            // A test inside a position says nothing about the LENGTH class: '[0, y]' covers
            // some arrays of length two, not all of them.
            if (!positions.All(e => IsIrrefutable(e, array.Element, nested: true))) continue;

            if (ap.Elements.Any(e => e is RestPattern)) open = Math.Min(open, positions.Length);
            else exact.Add(positions.Length);
        }

        // An inline array has one length: only that class needs covering.
        if (fixedLength is { } only)
            return exact.Contains(only) || only >= open ? []
                : [only == 0 ? "[]" : "[" + string.Join(", ", Enumerable.Repeat("_", only)) + "]"];

        for (var n = 0; n < open && n <= 64; n++)
            if (!exact.Contains(n))
                return [n == 0 ? "[]" : "[" + string.Join(", ", Enumerable.Repeat("_", n)) + "]"];

        return [];
    }

    // Which variant does this pattern cover completely, with an irrefutable payload?
    private string? CoveredVariant(Pattern p, LyrType scrutinee, TypeSymbol enumTs)
    {
        switch (p)
        {
            case VariantPattern v when VariantOf(enumTs, v.Path[^1]) is { } ev
                && VariantCovered(v, ev, scrutinee, enumTs):
                return ev.Name;
            default:
                return null;
        }
    }

    private bool VariantCovered(VariantPattern v, EnumVariantSymbol ev, LyrType scrutinee, TypeSymbol enumTs)
    {
        var variant = (EnumVariant)ev.Declaration!;
        var subst = scrutinee is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        if (v.TupleElements is { } elems)
        {
            if (variant.TupleFields is not { } fields || fields.Length != elems.Length) return false;
            for (var i = 0; i < elems.Length; i++)
                if (!IsIrrefutable(elems[i], Substitute(ResolveType(fields[i], enumTs.Members), subst), nested: true))
                    return false;
            return true;
        }
        if (v.StructFields is { } fps)
        {
            if (variant.StructFields is null) return false;
            foreach (var fp in fps)
            {
                if (fp.Pattern is null) continue; // the short form only binds, so it is irrefutable
                var fd = Array.Find(variant.StructFields, f => f.Name == fp.Name);
                if (fd is null || !IsIrrefutable(fp.Pattern, Substitute(ResolveType(fd.Type, enumTs.Members), subst), nested: true))
                    return false;
            }
            return true;
        }
        return variant.TupleFields is null && variant.StructFields is null; // a qualified unit variant
    }

    // Does this pattern match EVERY value of the type?
    private bool IsIrrefutable(Pattern p, LyrType type, bool nested = false)
    {
        switch (p)
        {
            case WildcardPattern:
                return true;
            case OrPattern o:
                return o.Alternatives.Any(a => IsIrrefutable(a, type, nested));
            case BindingPattern b:
                // At the top a name binds the present half of a '?T' and leaves null uncovered;
                // nested it binds the whole optional (BindPattern) and covers it.
                if (type is Optional opt) return nested && BindsWholeOptional(b, opt);
                return true; // a bare name binds, always
            // An array pattern only covers everything when it tests no length: '[..]' and
            // '[..rest]' match every array, anything else asks how many elements there are.
            case ArrayPattern ap:
                return ap.Elements is [RestPattern];
            case TuplePattern t:
                if (type is not TupleOf tt || tt.Elements.Length != t.Elements.Length) return false;
                for (var i = 0; i < t.Elements.Length; i++)
                    if (!IsIrrefutable(t.Elements[i], tt.Elements[i], nested: true)) return false;
                return true;
            case VariantPattern v:
                if (EnumDefOf(type) is { Declaration: EnumDecl ed } enumTs)
                    return ed.Variants.Length == 1 && VariantOf(enumTs, v.Path[^1]) is { } ev
                        && VariantCovered(v, ev, type, enumTs);
                return StructDestructureIrrefutable(v, type);
            default:
                return false; // a literal or a range
        }
    }

    /// <summary>Whether the one name of a pattern is the file's import binding of that struct under
    /// another name: <c>Q</c> of <c>import m { P as Q }</c>. The name is looked up in the file's own
    /// scope; a block's import is not seen here.</summary>
    private bool NamesThroughImport(VariantPattern v, TypeSymbol def)
    {
        if (v.Path.Length != 1) return false;
        foreach (var module in _comp.Modules)
            if (_comp.AstOf(module).Span.File == v.Span.File
                && module.Members.LookupLocal(v.Path[0]) is ImportBindingSymbol binding
                && ReferenceEquals(binding.Target, def))
                return true;
        return false;
    }

    /// <summary>Whether the path of a pattern is a type alias, seen from the file's own scope, that
    /// stands for the matched type <paramref name="type"/> of <paramref name="def"/>.</summary>
    private bool NamesThroughAlias(VariantPattern v, LyrType type, TypeSymbol def)
    {
        foreach (var module in _comp.Modules)
            if (_comp.AstOf(module).Span.File == v.Span.File)
                return PathNamesMatched(v, v.Path.Length, module.Members, type, def, out _);
        return false;
    }

    private bool StructDestructureIrrefutable(VariantPattern v, LyrType type)
    {
        var (def, subst) = DefinitionOf(type);
        // The pattern has to name this very struct; the name it is written with may be an alias.
        if (def is null || v.StructFields is null
            || (v.Path[^1] != def.Name && !NamesThroughImport(v, def) && !NamesThroughAlias(v, type, def))) return false;
        foreach (var fp in v.StructFields)
        {
            if (fp.Pattern is null) continue;
            if (def.Members.LookupLocal(fp.Name) is not FieldSymbol fs) return false;
            if (!IsIrrefutable(fp.Pattern, Substitute(FieldType(fs), subst), nested: true)) return false;
        }
        return true;
    }

    private LyrType UnifyArms(List<LyrType> bodies, Span span, string what = "match arms",
        IReadOnlyList<Span>? armSpans = null, IReadOnlyList<Expr?>? armExprs = null)
    {
        if (bodies.Count == 0) return LyrType.Error;
        var result = bodies[0];
        var firstAt = armSpans is { Count: > 0 } ? armSpans[0] : default;
        var adaptablePrefix = new List<int>();
        if (armExprs is { Count: > 0 } && armExprs[0] is { } firstExpr && IsUntypedNumericExpr(firstExpr))
            adaptablePrefix.Add(0);
        for (var i = 1; i < bodies.Count; i++)
        {
            if (bodies[i].IsError) continue;
            if (result.IsError)
            {
                result = bodies[i];
                firstAt = armSpans is not null && i < armSpans.Count ? armSpans[i] : default;
                adaptablePrefix.Clear();
                if (armExprs is not null && i < armExprs.Count && armExprs[i] is { } e0 && IsUntypedNumericExpr(e0))
                    adaptablePrefix.Add(i);
                continue;
            }
            // A diverging arm ('throw', 'panic') contributes nothing (§6.9): it never delivers a
            // value the others would have to agree with. All arms diverging is 'never'.
            if (bodies[i] is NeverType) continue;
            if (result is NeverType)
            {
                result = bodies[i];
                firstAt = armSpans is not null && i < armSpans.Count ? armSpans[i] : default;
                adaptablePrefix.Clear();
                if (armExprs is not null && i < armExprs.Count && armExprs[i] is { } e1 && IsUntypedNumericExpr(e1))
                    adaptablePrefix.Add(i);
                continue;
            }
            if (LyrType.Equal(result, bodies[i]))
            {
                if (adaptablePrefix.Count > 0)
                {
                    if (armExprs is not null && i < armExprs.Count && armExprs[i] is { } sameExpr && IsUntypedNumericExpr(sameExpr))
                        adaptablePrefix.Add(i);
                    else
                        adaptablePrefix.Clear();
                }
                continue;
            }
            if (WidenAgainstNull(result, bodies[i]) is { } widened) { result = widened; adaptablePrefix.Clear(); continue; }
            if (TypeFacts.IsNumeric(result) && result is PrimitiveType pr
                && armExprs is not null && i < armExprs.Count && armExprs[i] is { } armExpr && LiteralAdaptsTo(armExpr, pr))
            {
                AdaptLiteralType(armExpr, pr);
                adaptablePrefix.Clear();
                continue;
            }
            if (TypeFacts.IsNumeric(bodies[i]) && bodies[i] is PrimitiveType pi
                && armExprs is not null && adaptablePrefix.Count > 0
                && adaptablePrefix.All(k => k < armExprs.Count && armExprs[k] is { } ek && LiteralAdaptsTo(ek, pi)))
            {
                foreach (var k in adaptablePrefix) AdaptLiteralType(armExprs[k]!, pi);
                result = bodies[i];
                firstAt = armSpans is not null && i < armSpans.Count ? armSpans[i] : firstAt;
                adaptablePrefix.Clear();
                continue;
            }
            var mismatchAt = armSpans is not null && i < armSpans.Count && armSpans[i].File.IsValid ? armSpans[i] : span;
            var expectedText = TypeFacts.Display(result);
            var actualText = TypeFacts.Display(bodies[i]);
            _de.Report(new Diagnostic("LYR-SEM0016", Severity.Error, mismatchAt,
                $"{what} have incompatible types: '{expectedText}' vs '{actualText}'")
            {
                PrimaryLabel = mismatchAt == span ? null : $"found '{actualText}' here",
                Labels = firstAt.File.IsValid && firstAt != mismatchAt
                    ? [new LabeledSpan(firstAt, $"first arm has type '{expectedText}' here")]
                    : null,
            });
            break;
        }
        return result;
    }

    // Pattern bindings: every form types its bindings against the scrutinee type. Non-null patterns
    // on a ?T match against T ('null => …, u => u.name'), and errors poison their sub-bindings, so arm
    // bodies do not cascade.
    /// <summary>
    /// <c>let (a, b) = pair;</c>
    ///
    /// <para>The initializer has to yield a tuple of matching arity; the names are bound by the same
    /// routine a <c>match</c> arm uses. Two ways to bind names from a pattern would be two
    /// opportunities for different answers.</para>
    /// </summary>
    private void CheckDestructuring(DestructuringStmt stmt, SymbolTable scope)
    {
        var declared = stmt.Type is null ? null : ResolveType(stmt.Type, scope);
        var actual = CheckExpr(stmt.Initializer, scope, declared);

        if (declared is not null) CheckBindingAssignable(stmt.Initializer, actual, declared, stmt.Span, stmt.Type);
        var source = declared ?? actual;

        if (source.IsError) return; // already reported

        // A FAILED DESTRUCTURING STILL BINDS ITS NAMES, at the error type. Without it the names
        // do not exist at all, and every use of them downstream is a second diagnostic about the
        // first one's consequence: 'let (a, b) = 5;' answered SEM0058 and then "unknown
        // identifier 'a'" and "unknown identifier 'b'", of which only the first was the mistake.
        // BindPattern poisons a whole pattern from an error scrutinee, nesting included.
        if (source is not TupleOf tuple)
        {
            Report(stmt.Initializer.Span, "LYR-SEM0058",
                $"cannot destructure '{TypeFacts.Display(source)}' — only tuples can be taken apart");
            BindPattern(stmt.Pattern, LyrType.Error, scope, stmt.IsMutable);
            return;
        }

        if (tuple.Elements.Length != stmt.Pattern.Elements.Length)
        {
            Report(stmt.Pattern.Span, "LYR-SEM0058",
                $"the pattern binds {stmt.Pattern.Elements.Length} name(s), but "
                + $"'{TypeFacts.Display(tuple)}' has {tuple.Elements.Length} element(s)");
            BindPattern(stmt.Pattern, LyrType.Error, scope, stmt.IsMutable);
            return;
        }

        BindPattern(stmt.Pattern, tuple, scope, stmt.IsMutable);
    }

    private void BindPattern(Pattern pattern, LyrType scrutinee, SymbolTable scope,
        bool mutable = false, bool nested = false)
    {
        if (scrutinee.IsError) { BindPoison(pattern, scope); return; }

        // A non-null pattern over a '?T' matches against 'T' (§7.6) — with one exception: a NAME
        // in nested position ('Some(v)' over 'Opt<?int>', '(a, b)' over '(?int, int)') binds the
        // '?T' as it is and covers it. At the top of a match the null arm is mandatory anyway, so
        // the name after it means "the present rest" and narrows; inside a payload there is no
        // such arm, and a name that silently refused null would leave a hole no arm could name.
        // Rust's 'Some(v)' binds whatever is inside for the same reason.
        if (scrutinee is Optional opt && pattern is not (WildcardPattern or OrPattern) && !IsNullPattern(pattern)
            && !(nested && BindsWholeOptional(pattern, opt)))
        {
            BindPattern(pattern, opt.Inner, scope, mutable, nested);
            return;
        }

        switch (pattern)
        {
            case LiteralPattern lit:
                CheckLiteralPattern(lit, scrutinee, scope);
                return;

            case TypePattern tp:
            {
                // 'c: Circle': the scrutinee is an interface value, the type one it
                // may hold; the name is bound as that type.
                var tested = ResolveType(tp.Type, scope);
                _result.RecordTypeTested(tp, tested);
                if (!tested.IsError && !scrutinee.IsError)
                {
                    if (TypeFacts.SymbolOf(scrutinee) is not { Kind: TypeSymbolKind.Interface })
                        _de.Report("LYR-SEM0131", Severity.Error, tp.Span,
                            $"a type pattern asks an interface value what it holds; a '{TypeFacts.Display(scrutinee)}' is known already");
                    else CheckTestTarget(tested, tp.Type.Span);
                }
                if (tp.Name is { } bound)
                {
                    var tl = new LocalSymbol(bound, tested, mutable, tp);
                    DeclareBinding(scope, tl, tp.NameSpan);
                    _result.BindRef(tp, tl);
                }
                return;
            }

            case TypeSetPattern ts:
            {
                // 's in [Circle, Rect]': one of the types, the form of 'catch (e in [A, B])'.
                // A set of one binds as its type; a larger one as what the scrutinee holds, an
                // interface value carrying the set — a match over it covers the set, a rethrow
                // throws it.
                var interfaceValue = TypeFacts.SymbolOf(scrutinee) is { Kind: TypeSymbolKind.Interface };
                var set = new List<LyrType>();
                foreach (var node in ts.Types)
                {
                    var tested = ResolveType(node, scope);
                    set.Add(tested);
                    if (!tested.IsError && !scrutinee.IsError && interfaceValue) CheckTestTarget(tested, node.Span);
                }
                if (!scrutinee.IsError && !interfaceValue && set.Any(t => !t.IsError))
                    _de.Report("LYR-SEM0131", Severity.Error, ts.Span,
                        $"a type pattern asks an interface value what it holds; a '{TypeFacts.Display(scrutinee)}' is known already");
                _result.RecordTypeSet(ts, set.ToArray());
                if (ts.Name is { } bound)
                {
                    var held = set is [var one] ? one : scrutinee is Optional maybe ? maybe.Inner : scrutinee;
                    var tsl = new LocalSymbol(bound, held, mutable, ts);
                    DeclareBinding(scope, tsl, ts.NameSpan);
                    _result.BindRef(ts, tsl);
                }
                return;
            }

            case BindingPattern b:
                // A bare name is a binding, always. One that spells a variant of the
                // scrutinee's enum would match everything under the variant's name: refused,
                // with the spelling that tests the variant. Lyric 4 read it as the variant.
                if (EnumDefOf(scrutinee) is { } be && VariantOf(be, b.Name) is not null)
                    _de.Report("LYR-SEM0111", Severity.Error, b.Span,
                        $"'{b.Name}' here is a binding that matches every value, and '{be.Name}' has a variant "
                        + $"of that name — a variant is written '.{b.Name}' or '{be.Name}.{b.Name}'");
                var local = new LocalSymbol(b.Name, scrutinee, mutable, b);
                DeclareBinding(scope, local, b.Span);
                _result.BindRef(b, local); // for definite-assignment analysis
                return;

            case TuplePattern t:
                if (scrutinee is TupleOf tup && tup.Elements.Length == t.Elements.Length)
                {
                    for (var i = 0; i < t.Elements.Length; i++)
                        BindPattern(t.Elements[i], tup.Elements[i], scope, mutable, nested: true);
                    return;
                }
                Report(t.Span, "LYR-SEM0029", scrutinee is TupleOf other
                    ? $"tuple pattern has {t.Elements.Length} element(s), but '{TypeFacts.Display(scrutinee)}' has {other.Elements.Length}"
                    : $"tuple pattern cannot match '{TypeFacts.Display(scrutinee)}'");
                BindPoison(t, scope);
                return;

            case ArrayPattern ap:
                BindArrayPattern(ap, scrutinee, scope, mutable);
                return;

            case RestPattern:
                // Only inside an array pattern, where BindArrayPattern takes it; anywhere else
                // the parser never produces one.
                return;

            case VariantPattern v:
                BindVariantPattern(v, scrutinee, scope, mutable);
                return;

            case RangePattern r:
                CheckRangePattern(r, scrutinee, scope);
                return;

            case OrPattern o:
                BindOrPattern(o, scrutinee, scope, nested);
                return;
            // wildcard or error: no binding
        }
    }

    /// <summary>Is this a plain name over a '?T' in nested position — one that binds the whole
    /// optional rather than its present half?</summary>
    private static bool BindsWholeOptional(Pattern pattern, Optional opt) => pattern is BindingPattern;

    /// <summary><c>[a, b]</c> over a <c>T[]</c>: every fixed position binds a <c>T</c>, a named
    /// rest binds a <c>T[]</c> of its own. The length is a TEST, so the pattern is refutable
    /// unless it is nothing but a rest.</summary>
    private void BindArrayPattern(ArrayPattern ap, LyrType scrutinee, SymbolTable scope, bool mutable)
    {
        if (scrutinee is not (ArrayOf or SliceOf or InlineArrayOf))
        {
            Report(ap.Span, "LYR-SEM0029",
                $"array pattern cannot match '{TypeFacts.Display(scrutinee)}' — only an array has elements at positions");
            BindPoison(ap, scope);
            return;
        }
        var array = scrutinee switch
        {
            ArrayOf whole => whole,
            SliceOf view => new ArrayOf(view.Element),
            _ => new ArrayOf(((InlineArrayOf)scrutinee).Element),
        };

        foreach (var element in ap.Elements)
        {
            // '..rest' binds a view of the elements it covers, never a copy.
            if (element is RestPattern { Name: { } restName } rest)
            {
                var local = new LocalSymbol(restName, new SliceOf(array.Element), mutable, rest);
                DeclareBinding(scope, local, rest.Span);
                _result.BindRef(rest, local);
                continue;
            }
            if (element is RestPattern) continue;
            BindPattern(element, array.Element, scope, mutable, nested: true);
        }
    }

    private void CheckLiteralPattern(LiteralPattern lit, LyrType scrutinee, SymbolTable scope)
    {
        if (lit.Literal is NullLiteralExpr)
        {
            if (scrutinee is not Optional)
                _de.Report("LYR-SEM0029", Severity.Error, lit.Span,
                    $"'null' pattern cannot match non-nullable '{TypeFacts.Display(scrutinee)}'");
            return;
        }
        var lt = CheckExpr(lit.Literal, scope);
        if (!lt.IsError && !IsAssignable(lit.Literal, lt, scrutinee))
        {
            _de.Report("LYR-SEM0029", Severity.Error, lit.Span,
                $"literal pattern of type '{TypeFacts.Display(lt)}' cannot match '{TypeFacts.Display(scrutinee)}'");
            return;
        }
        // The literal IS of the scrutinee's type (§3.1): '1' over an 'int8' is an int8, and the
        // side table has to say so, or the lowering compares an i8 against an i64 constant.
        AdaptLiteralType(lit.Literal, scrutinee);
    }

    private void CheckRangePattern(RangePattern r, LyrType scrutinee, SymbolTable scope)
    {
        var lo = CheckExpr(r.Low, scope);
        var hi = CheckExpr(r.High, scope);
        if (lo.IsError || hi.IsError) return;
        var comparable = TypeFacts.IsNumeric(scrutinee) || scrutinee is PrimitiveType { Kind: PrimitiveKind.Char };
        if (!comparable || !IsAssignable(r.Low, lo, scrutinee) || !IsAssignable(r.High, hi, scrutinee))
        {
            _de.Report("LYR-SEM0029", Severity.Error, r.Span,
                $"range pattern of '{TypeFacts.Display(lo)}'..'{TypeFacts.Display(hi)}' cannot match '{TypeFacts.Display(scrutinee)}'");
            return;
        }
        AdaptLiteralType(r.Low, scrutinee);
        AdaptLiteralType(r.High, scrutinee);
    }

    private void BindVariantPattern(VariantPattern v, LyrType scrutinee, SymbolTable scope, bool mutable = false)
    {
        if (EnumDefOf(scrutinee) is { } enumTs)
        {
            // A qualified path (Shape.Circle) has to point at EXACTLY this enum, or at an alias
            // of the matched type.
            if (v.Path.Length > 1
                && !PathNamesMatched(v, v.Path.Length - 1, scope, scrutinee, enumTs, out var aliased))
            {
                Report(v.Span, "LYR-SEM0029", aliased is not null
                    ? $"pattern path '{string.Join('.', v.Path[..^1])}' names '{TypeFacts.Display(aliased)}', but the matched value is '{TypeFacts.Display(scrutinee)}'"
                    : $"pattern path '{string.Join('.', v.Path[..^1])}' does not refer to matched enum '{enumTs.Name}'");
                BindPoison(v, scope);
                return;
            }

            // A pattern's path is strings, like a NamedType's: its qualifier has no node, so
            // the import it steps through is recorded the way a type path's is — without this,
            // an import mentioned only in match arms warned as unused.
            if (v.Path.Length > 1 && scope.Lookup(v.Path[0]) is { } head)
                _binding.MarkQualifier(v.Span.File, head);
            if (VariantOf(enumTs, v.Path[^1]) is not { } ev)
            {
                Report(v.Span, "LYR-SEM0031", $"enum '{enumTs.Name}' has no variant '{v.Path[^1]}'");
                BindPoison(v, scope);
                return;
            }
            _result.BindRef(v, ev);
            BindVariantPayload(v, ev, scrutinee, enumTs, scope, mutable);
            return;
        }

        // struct and class destructuring: Point { x, y }
        var (def, subst) = DefinitionOf(scrutinee);
        if (def is null)
        {
            Report(v.Span, "LYR-SEM0029", $"pattern cannot destructure '{TypeFacts.Display(scrutinee)}'");
            BindPoison(v, scope);
            return;
        }
        if (!PathNamesMatched(v, v.Path.Length, scope, scrutinee, def, out var structAliased))
        {
            Report(v.Span, "LYR-SEM0029", structAliased is not null
                ? $"pattern names '{string.Join('.', v.Path)}', which is '{TypeFacts.Display(structAliased)}', but the matched value is '{TypeFacts.Display(scrutinee)}'"
                : $"pattern names '{string.Join('.', v.Path)}', but the matched value is '{TypeFacts.Display(scrutinee)}'");
            BindPoison(v, scope);
            return;
        }
        if (v.TupleElements is not null)
        {
            Report(v.Span, "LYR-SEM0031", $"'{def.Name}' is not an enum variant — destructure fields with '{def.Name} {{ … }}'");
            BindPoison(v, scope);
            return;
        }
        _result.BindRef(v, def);
        foreach (var fp in v.StructFields ?? [])
        {
            if (def.Members.LookupLocal(fp.Name) is FieldSymbol fs)
            {
                Reach(fs, fp.Span); // a field named in a pattern is named
                BindFieldPattern(fp, Substitute(FieldType(fs), subst), scope, mutable);
            }
            else
            {
                _de.Report("LYR-SEM0015", Severity.Error, fp.Span, $"'{def.Name}' has no field '{fp.Name}'");
                BindPoisonField(fp, scope);
            }
        }
    }

    private void BindVariantPayload(VariantPattern v, EnumVariantSymbol ev, LyrType scrutinee,
        TypeSymbol enumTs, SymbolTable scope, bool mutable = false)
    {
        var variant = (EnumVariant)ev.Declaration!;
        var subst = scrutinee is GenericInstance gi ? SubstMap(gi) : EmptySubst;

        if (v.TupleElements is { } elems)
        {
            if (variant.TupleFields is not { } fields)
            {
                Report(v.Span, "LYR-SEM0031", variant.StructFields is not null
                    ? $"variant '{ev.Name}' has named fields — destructure with '{ev.Name} {{ … }}'"
                    : $"variant '{ev.Name}' has no payload");
                BindPoison(v, scope);
                return;
            }
            if (fields.Length != elems.Length)
            {
                Report(v.Span, "LYR-SEM0031",
                    $"variant '{ev.Name}' has {fields.Length} payload element(s), pattern has {elems.Length}");
                BindPoison(v, scope);
                return;
            }
            for (var i = 0; i < elems.Length; i++)
                BindPattern(elems[i], Substitute(ResolveType(fields[i], enumTs.Members), subst), scope, mutable, nested: true);
            return;
        }

        if (v.StructFields is { } fps)
        {
            if (variant.StructFields is not { } decls)
            {
                Report(v.Span, "LYR-SEM0031", variant.TupleFields is not null
                    ? $"variant '{ev.Name}' has a tuple payload — destructure with '{ev.Name}(…)'"
                    : $"variant '{ev.Name}' has no payload");
                BindPoison(v, scope);
                return;
            }
            foreach (var fp in fps)
            {
                if (Array.Find(decls, f => f.Name == fp.Name) is { } fd)
                {
                    BindFieldPattern(fp, Substitute(ResolveType(fd.Type, enumTs.Members), subst), scope, mutable);
                }
                else
                {
                    _de.Report("LYR-SEM0031", Severity.Error, fp.Span, $"variant '{ev.Name}' has no field '{fp.Name}'");
                    BindPoisonField(fp, scope);
                }
            }
            return;
        }

        // A qualified unit variant (Shape.Empty) must have no payload.
        if (variant.TupleFields is not null || variant.StructFields is not null)
            Report(v.Span, "LYR-SEM0031", $"variant '{ev.Name}' carries a payload — destructure it");
    }

    /// <summary>Declares a name a pattern binds, and refuses a second binding of the same name in
    /// the SAME pattern.
    ///
    /// <para>Both declaration sites used to ignore the answer, so the second binding was dropped
    /// and the first won in silence: <c>P { n = x, m = x }</c> over <c>P { n = 7, m = 9 }</c>
    /// answered 7, and <c>E.B(x, x)</c> the same. A binding the program writes and the compiler
    /// discards is the shape this project refuses on sight, and the mirror image already does —
    /// <c>LYR-SEM0070</c> refuses a duplicate field in an INITIALIZER.</para>
    ///
    /// <para>Shadowing an outer name stays legal: an arm binds into a scope of its own, and only a
    /// clash within one table reaches here. Or-pattern alternatives bind into tables of their own
    /// too, so <c>E.A(x) | E.B(x)</c> — where the name MUST repeat — is untouched.</para></summary>
    private void DeclareBinding(SymbolTable scope, LocalSymbol local, Core.Span span)
    {
        if (scope.TryDeclare(local)) return;

        _de.Report("LYR-SEM0097", Severity.Error, span,
            $"'{local.Name}' is already bound in this pattern — a name binds once, and the second "
            + "one would be dropped");
    }

    private void BindFieldPattern(FieldPattern fp, LyrType type, SymbolTable scope, bool mutable = false)
    {
        if (fp.Pattern is not null) { BindPattern(fp.Pattern, type, scope, mutable, nested: true); return; }
        var local = new LocalSymbol(fp.Name, type, mutable, fp); // short form: the field name binds
        DeclareBinding(scope, local, fp.Span);
        _result.BindRef(fp, local);
    }

    private void BindPoisonField(FieldPattern fp, SymbolTable scope)
    {
        if (fp.Pattern is not null) { BindPoison(fp.Pattern, scope); return; }
        var local = new LocalSymbol(fp.Name, LyrType.Error, false, fp);
        scope.TryDeclare(local);
        _result.BindRef(fp, local);
    }

    // Or-pattern: every alternative binds into a table of its own, and all of them have to bind the
    // same names with the same types. The bindings of the FIRST alternative become the arm scope,
    // consistently with the definite-assignment analysis, which uses alternative 0.
    private void BindOrPattern(OrPattern o, LyrType scrutinee, SymbolTable scope, bool nested = false)
    {
        if (o.Alternatives.Length == 0) return;
        var tables = new List<SymbolTable>(o.Alternatives.Length);
        foreach (var alt in o.Alternatives)
        {
            var t = new SymbolTable(scope);
            BindPattern(alt, scrutinee, t, nested: nested);
            tables.Add(t);
        }
        var reference = tables[0].Symbols.OfType<LocalSymbol>().ToList();
        for (var i = 1; i < tables.Count; i++)
        {
            var alt = tables[i].Symbols.OfType<LocalSymbol>().ToList();
            // the names one side binds and the other does not, said once for the alternative
            var unbound = reference.Select(s => s.Name).Union(alt.Select(s => s.Name))
                .Where(name => reference.All(s => s.Name != name) || alt.All(s => s.Name != name)).ToList();
            if (unbound.Count > 0)
                _de.Report("LYR-SEM0032", Severity.Error, o.Alternatives[i].Span,
                    $"or-pattern alternatives bind different variables: {string.Join(" and ", unbound.Select(n => $"'{n}'"))} "
                    + (unbound.Count == 1 ? "is" : "are") + " not bound in every alternative");
            foreach (var name in reference.Select(s => s.Name).Union(alt.Select(s => s.Name)))
            {
                var a = reference.Find(s => s.Name == name);
                var b = alt.Find(s => s.Name == name);
                if (a is null || b is null)
                    continue;
                else if (!a.Type.IsError && !b.Type.IsError && !LyrType.Equal(a.Type, b.Type))
                    _de.Report("LYR-SEM0032", Severity.Error, o.Alternatives[i].Span,
                        $"'{name}' is bound as '{TypeFacts.Display(a.Type)}' and as '{TypeFacts.Display(b.Type)}' in different or-pattern alternatives");
            }
        }
        foreach (var s in reference) scope.TryDeclare(s);

        // The arm body refers to alternative 0's symbols, so every later alternative's binding
        // node is pointed at the SAME symbol: the lowering then stores into one slot whichever
        // alternative matched, and the unused-name analysis sees one name with its uses rather
        // than a second, never-read one per alternative.
        for (var i = 1; i < o.Alternatives.Length; i++)
            RebindToCanonical(o.Alternatives[i], reference);
    }

    private void RebindToCanonical(Node? node, List<LocalSymbol> canonical)
    {
        switch (node)
        {
            case BindingPattern b when _result.RefOf(b) is LocalSymbol l:
                if (canonical.Find(c => c.Name == l.Name) is { } cb) _result.BindRef(b, cb);
                return;
            case TypePattern tp when _result.RefOf(tp) is LocalSymbol tl:
                if (canonical.Find(c => c.Name == tl.Name) is { } ctp) _result.BindRef(tp, ctp);
                return;
            case TypeSetPattern tsp when _result.RefOf(tsp) is LocalSymbol tsl:
                if (canonical.Find(c => c.Name == tsl.Name) is { } cts) _result.BindRef(tsp, cts);
                return;
            case FieldPattern { Pattern: null } f when _result.RefOf(f) is LocalSymbol l:
                if (canonical.Find(c => c.Name == l.Name) is { } cf) _result.BindRef(f, cf);
                return;
            case FieldPattern f: RebindToCanonical(f.Pattern, canonical); return;
            case TuplePattern t: foreach (var e in t.Elements) RebindToCanonical(e, canonical); return;
            case VariantPattern v:
                foreach (var e in v.TupleElements ?? []) RebindToCanonical(e, canonical);
                foreach (var f in v.StructFields ?? []) RebindToCanonical(f, canonical);
                return;
            case OrPattern o: foreach (var a in o.Alternatives) RebindToCanonical(a, canonical); return;
        }
    }

    // --- pattern helpers ---

    private static bool IsNullPattern(Pattern p) => p is LiteralPattern { Literal: NullLiteralExpr };

    private static TypeSymbol? EnumDefOf(LyrType t) => t switch
    {
        NamedRef { Symbol.Kind: TypeSymbolKind.Enum } nr => nr.Symbol,
        GenericInstance { Definition.Kind: TypeSymbolKind.Enum } gi => gi.Definition,
        _ => null
    };

    private static EnumVariantSymbol? VariantOf(TypeSymbol enumTs, string name) =>
        enumTs.Members.LookupLocal(name) as EnumVariantSymbol;

    private static (TypeSymbol? def, Dictionary<GenericParamSymbol, LyrType> subst) DefinitionOf(LyrType t) => t switch
    {
        NamedRef nr => (nr.Symbol, EmptySubst),
        GenericInstance gi => (gi.Definition, SubstMap(gi)),
        _ => (null, EmptySubst)
    };

    // Resolves the first count segments of a pattern path through the scope: modules and imports;
    // what a module step names is visible from here, or reported.
    private Symbol? ResolveNamePath(string[] path, int count, SymbolTable scope, Span span)
    {
        var cur = scope.Lookup(path[0]);
        if (cur is ImportBindingSymbol ib0) cur = ib0.Target;
        for (var i = 1; i < count && cur is not null; i++)
        {
            cur = cur is ModuleSymbol mod ? mod.Members.LookupLocal(path[i]) : null;
            Reach(cur, span);
            if (cur is ImportBindingSymbol ib) cur = ib.Target;
        }
        return cur;
    }

    /// <summary>
    /// Whether the first <paramref name="count"/> names of a pattern's path name the matched type
    /// <paramref name="matched"/> of <paramref name="scrutinee"/>. An alias is the type it names
    /// (03 §10 rule 1), expanded as it is anywhere: its parameters are the ones the matched type
    /// fixes, and the result is the matched type or it is not — <c>Opt&lt;string&gt;</c> is no
    /// <c>Opt&lt;int&gt;</c>. <paramref name="aliased"/> is what a refused alias stands for.
    /// </summary>
    private bool PathNamesMatched(VariantPattern v, int count, SymbolTable scope, LyrType scrutinee,
        TypeSymbol matched, out LyrType? aliased)
    {
        aliased = null;
        var named = ResolveNamePath(v.Path, count, scope, v.Span);
        if (named is not TypeSymbol { Kind: TypeSymbolKind.Alias } alias) return ReferenceEquals(named, matched);

        // The alias is mentioned by the path, which has no node of its own to record it on.
        _binding.MarkQualifier(v.Span.File, alias);
        _result.RecordPatternAlias(v, alias);
        var expanded = ExpandAlias(alias, DeclarationScope(alias), null, v.Span, scrutinee);
        if (expanded.IsError || scrutinee.IsError || ContainsError(scrutinee)) return true; // said where it arose
        aliased = expanded;
        return ReferenceEquals(DefinitionOf(expanded).def, matched) && LyrType.Equal(expanded, scrutinee);
    }

    private static readonly Dictionary<GenericParamSymbol, LyrType> EmptySubst = new(ReferenceEqualityComparer.Instance);

    private void BindPoison(Pattern pattern, SymbolTable scope)
    {
        switch (pattern)
        {
            case BindingPattern b:
                var lb = new LocalSymbol(b.Name, LyrType.Error, false, b);
                scope.TryDeclare(lb);
                _result.BindRef(b, lb);
                return;
            case TypePattern { Name: { } tname } tp:
                var ltp = new LocalSymbol(tname, LyrType.Error, false, tp);
                scope.TryDeclare(ltp);
                _result.BindRef(tp, ltp);
                return;
            case TypeSetPattern { Name: { } sname } tsp:
                var lts = new LocalSymbol(sname, LyrType.Error, false, tsp);
                scope.TryDeclare(lts);
                _result.BindRef(tsp, lts);
                return;
            case VariantPattern v:
                foreach (var sub in v.TupleElements ?? []) BindPoison(sub, scope);
                foreach (var f in v.StructFields ?? [])
                {
                    if (f.Pattern is not null) BindPoison(f.Pattern, scope);
                    else
                    {
                        var fl = new LocalSymbol(f.Name, LyrType.Error, false, f);
                        scope.TryDeclare(fl);
                        _result.BindRef(f, fl);
                    }
                }
                return;
            case ArrayPattern ap:
                foreach (var sub in ap.Elements)
                {
                    if (sub is RestPattern { Name: { } n } rest)
                    {
                        var lr = new LocalSymbol(n, LyrType.Error, false, rest);
                        scope.TryDeclare(lr);
                        _result.BindRef(rest, lr);
                    }
                    else BindPoison(sub, scope);
                }
                return;
            case TuplePattern t: foreach (var sub in t.Elements) BindPoison(sub, scope); return;
            case OrPattern o: if (o.Alternatives.Length > 0) BindPoison(o.Alternatives[0], scope); return;
        }
    }

    /// <summary>
    /// <c>comptime e</c>: <c>e</c> is checked exactly as it would be
    /// without the prefix — the value is the same — and then held to what the evaluation can
    /// honour. The IR interpreter runs it as a function of its own, without the enclosing
    /// function's frame, so a local, a parameter or <c>this</c> has nothing to stand on there;
    /// and the value has to be one the lowering can write as a literal (<see cref="NoConstant"/>).
    /// A nested <c>comptime</c> is evaluated as part of the outer one.
    /// </summary>
    private LyrType CheckComptime(ComptimeExpr ct, SymbolTable scope, LyrType? expected)
    {
        var type = CheckExpr(ct.Inner, scope, expected);
        if (type.IsError) return type;

        // A question to std.meta is a constant of the type it asks about, which in
        // a generic body is known per instance: the lowering answers it there. No site — a site is
        // evaluated once.
        if (ct.Inner is CallExpr asked && IsMetaQuery(TargetSymbol(asked.Callee)))
        {
            _result.MarkMetaSite(ct);
            return type;
        }

        if (NoConstant(type, new HashSet<string>(StringComparer.Ordinal)) is { } why)
            return Report(ct.Span, "LYR-SEM0100",
                "a 'comptime' expression has to produce a value the compiled module can hold as a literal — "
                + "a scalar, a string, or an array, a struct, an enum, a tuple, an optional or a 'Box' of such — "
                + $"and this one is '{TypeFacts.Display(type)}': {why}");

        // What the site binds itself — the locals of its block, a lambda's parameters, a loop's
        // variable — it may use and assign; what the enclosing function binds has
        // no frame at compile time, and a module's 'var' is the run's, not the build's.
        var ownNodes = SubtreeNodes(ct.Inner);
        bool Own(Symbol symbol) => symbol.Declaration is { } d && ownNodes.Contains(d);
        var pure = true;
        void Walk(Node? node)
        {
            switch (node)
            {
                case null: return;
                case ThisExpr t:
                    pure = false;
                    Report(t.Span, "LYR-SEM0100", "'this' cannot be used in a 'comptime' expression — "
                        + "it is evaluated before any receiver exists");
                    return;
                // A round's variable is its field's info, a constant. One whose rounds come
                // later stands in a body checked once and never built — its site is the rounds'.
                case IdentifierExpr known when _result.RefOf(known) is LocalSymbol round
                                              && (_result.KnownFieldOf(round) is not null || _result.KnownVariantOf(round) is not null
                                                  || _result.KnownMemberOf(round) is not null || _result.KnownParamOf(round) is not null
                                                  || _metaPending.Contains(round)):
                    if (_metaPending.Contains(round)) pure = false;
                    return;
                // a question to std.meta about a type known per instance, inside a larger site
                case CallExpr metaCall when IsMetaQuery(TargetSymbol(metaCall.Callee))
                                            && _result.TypeArgumentsOf(metaCall).Any(MentionsTypeParam):
                    pure = false;
                    Report(metaCall.Span, "LYR-SEM0100", "a 'comptime' expression is evaluated once, and this asks "
                        + "'std.meta' about a type known only per instance — ask it alone, 'comptime …', or outside it");
                    return;
                case IdentifierExpr id when _result.RefOf(id) is (LocalSymbol or ParameterSymbol) and var local && !Own(local):
                    pure = false;
                    Report(id.Span, "LYR-SEM0100", $"'{id.Name}' is a local of the enclosing function and "
                        + "cannot be used in a 'comptime' expression — only module-level names and its own can");
                    return;
                case AssignExpr a when !(RootOf(a.Target) is { } root && _result.RefOf(root) is LocalSymbol own && Own(own)):
                    pure = false;
                    Report(a.Span, "LYR-SEM0100", "a 'comptime' expression assigns only to what it binds itself — "
                        + "a module's variable belongs to the run, not to the build");
                    return;
                default:
                    foreach (var child in AstChildren.Of(node)) Walk(child);
                    return;
            }
        }
        Walk(ct.Inner);

        // once: a hole of an f-string is checked twice — a site listed twice ran twice and
        // reported its error twice
        if (pure && !_result.ComptimeSites.Contains(ct)) _result.ComptimeSites.Add(ct);
        return type;
    }

    /// <summary>The name a place is reached through: <c>t</c> of <c>t[i].x</c>.</summary>
    private static IdentifierExpr? RootOf(Expr place) => place switch
    {
        IdentifierExpr id => id,
        IndexExpr i => RootOf(i.Target),
        MemberExpr m => RootOf(m.Target),
        _ => null,
    };

    /// <summary>
    /// Why a value of <paramref name="type"/> is no literal a <c>comptime</c> site can leave
    /// behind — <c>null</c> where it is one: a scalar, a string, and an array,
    /// an inline array, a tuple, an optional, a struct, an enum or a <c>Box</c> of such. A class
    /// is an object with an identity; a view shows an array it does not own; a function value
    /// holds its captures, a coroutine its stack, an interface value an object of any type.
    /// </summary>
    private string? NoConstant(LyrType type, HashSet<string> seen)
    {
        // a recursive enum, through its Box: once is enough — by the type's text with its
        // modules, since a substituted instance is a new record every time
        if (!seen.Add(TypeFacts.Display(type, s => s.Home is { } home ? $"{home.FullName}.{s.Name}" : s.Name))) return null;
        switch (type)
        {
            case PrimitiveType { Kind: PrimitiveKind.Void }:
                return "'void' is no value";
            case PrimitiveType:
                return null;
            case Optional o:
                return NoConstant(o.Inner, seen);
            case ArrayOf a:
                return NoConstant(a.Element, seen);
            case InlineArrayOf ia:
                return NoConstant(ia.Element, seen);
            case RangeOf r:
                return NoConstant(r.Element, seen);
            case TupleOf t:
                return t.Elements.Select(e => NoConstant(e, seen)).FirstOrDefault(why => why is not null);
            case SliceOf or StringViewType:
                return "a view shows an array or a string it does not own";
            case FnType:
                return "a function value holds what it captures";
            case CoroutineOf:
                return "a coroutine holds its stack";
        }
        switch (TypeFacts.SymbolOf(type))
        {
            case { } box when ReferenceEquals(box, _box):
                return NoConstant(PayloadTypes(box, type).Single(), seen);
            case { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Enum } ts:
                return PayloadTypes(ts, type).Select(p => NoConstant(p, seen)).FirstOrDefault(why => why is not null);
            case { Kind: TypeSymbolKind.Class } c:
                return $"'{c.Name}' is a class, an object with an identity, which no literal makes";
            case { Kind: TypeSymbolKind.Interface }:
                return "an interface value holds an object of any type";
        }
        return type is TypeParamType or AssocOf
            ? "its type is known only per instance, and a site is evaluated once"
            : "the compiled module has no literal for it";
    }

    // A lambda with bidirectional inference: unannotated parameters take the context FnType, and the
    // return context — an annotation before the context — types the body. Block lambdas yield values
    // through 'return' only; without an annotation or a context the type is inferred from the body's
    // returns (v1.13), and a non-void one requires return coverage.
    private LyrType CheckLambda(LambdaExpr lam, SymbolTable scope, LyrType? expected = null)
    {
        // A trailing lambda has the implicit 'it' — one parameter, or none when the context
        // takes none: 'run { … }' beside 'xs.map { it * 2 }'. The parameter node is dropped
        // then, and the lowering skips an unbound implicit parameter.
        var parameters = lam.Parameters;
        if (parameters is [{ Implicit: true }] && expected is FnType { Parameters.Length: 0 })
            parameters = [];
        if (parameters is [{ Implicit: true }] && expected is not FnType { Parameters.Length: 1 })
        {
            Report(lam.Span, "LYR-SEM0045",
                "a trailing lambda takes one parameter, 'it' — the context has to expect a function of one parameter");
            expected = null;
        }

        var expFn = expected is FnType ef && ef.Parameters.Length == parameters.Length ? ef : null;

        // What the lambda throws: the set it writes; else the one its position
        // expects, which the body is then held to; else — no position, or an expected set still
        // waiting for this lambda to bind its type parameter — what the body lets escape, read once
        // the body is checked.
        var thrown = lam.Throws is { } written ? ResolveThrownSet(written, scope)
            : expFn is not null && !expFn.Throws.Any(ContainsTypeParam) ? expFn.Throws : null;

        var savedYield = _currentYield;
        var savedReturn = _currentReturn;
        var savedInference = _returnInference;
        var savedLoops = _loops;
        var savedFloor = _deferFloor;
        var savedAskable = _askable;
        // A lambda an 'inline fn' sets in place is no function of its own: its 'return',
        // 'break', 'continue' and 'yield' are the enclosing function's, and it captures nothing.
        var inline = _result.IsInlineLambda(lam);
        if (!inline)
        {
            _loops = new(); // its loops are its own
            _deferFloor = -1; // and its returns: a lambda in a 'defer' body may return
            _askable = new(ReferenceEqualityComparer.Instance); // a clause's binding is a captured value here (06 §4)
            _currentYield = null; // a lambda is no coroutine: a yield inside it is the DYNAMIC kind
                                  // (§10a) even when the lambda stands inside a coroutine body —
                                  // which chain it meets is decided by who calls it, at runtime
            _returnInference = null; // this lambda's returns are its own, never the outer collection's
        }

        var lambdaScope = new SymbolTable(scope);
        var pTypes = new LyrType[parameters.Length];
        var places = new bool[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var p = parameters[i];
            LyrType pt;
            if (p.Type is not null) pt = ResolveType(p.Type, scope);
            else if (expFn is not null) pt = expFn.Parameters[i];
            else pt = Report(p.Span, "LYR-SEM0045",
                $"lambda parameter '{p.Name}' needs a type annotation (no context type available)");
            // '&n': the parameter takes a place. The mark is the
            // lambda's to write, as '&x' is the call's: where the position hands a place over
            // the parameter says so, and the body shows what it may write. Said here, once —
            // the lambda is then typed as its position wants it, so no mismatch follows.
            places[i] = p.IsPlace;
            if (expFn is not null && expFn.PlaceAt(i) != p.IsPlace)
            {
                _de.Report("LYR-SEM0157", Severity.Error, p.Span, !expFn.PlaceAt(i)
                    ? $"'&{p.Name}' takes a place, and the function expected here is handed a value"
                    : p.Implicit
                        ? "this block is handed a place — name the parameter and mark it, '{ &n => … }', so the body shows what it may write"
                        : p.Pattern is not null
                            ? "this parameter is handed a place, and a pattern binds values — name it and mark it, '&pair'"
                            : $"'{p.Name}' is handed a place: write '&{p.Name}', so the body shows what it may write");
                places[i] = expFn.PlaceAt(i);
            }
            var ps = new ParameterSymbol(p.Name, pt, p) { IsPlace = places[i] };
            // A pattern parameter's '_' is not a name in scope, so there is nothing to declare
            // and nothing to collide.
            if (p.Pattern is null && !lambdaScope.TryDeclare(ps))
                ReportDuplicateParameter(p.Name, p.Span,
                    Array.Find(parameters, q => q.Name == p.Name && !ReferenceEquals(q, p))?.Span);
            _result.BindRef(p, ps); // for definite-assignment analysis: lambda parameters are assigned
            pTypes[i] = pt;

            // '((k, v)) => …': the parameter has its slot, the pattern binds the names from it.
            if (p.Pattern is { } pattern) BindIrrefutable(pattern, pt, lambdaScope, "a lambda parameter");
        }

        var contextRet = lam.ReturnType is not null ? ResolveType(lam.ReturnType, scope) : expFn?.Return;

        // As on a declaration: a set behind a written return type that may carry one says
        // whose it is — but in a generator lambda, whose set is its coroutine's.
        if (lam.Throws is { } whose && lam.ReturnType is not null && !(lam.Body is Block yielding && CoroutineShape.YieldsIn(yielding))
            && LeavesOpenWhoseThrows(contextRet!, lam.ReturnGrouped, whose))
            contextRet = LyrType.Error;

        // A yield of its own makes the lambda a GENERATOR: 'fn(…) -> Coroutine<Y, R>'.
        // Calling it builds the coroutine and throws nothing; what the body throws is the pulls'.
        if (!inline && lam.Body is Block generator && CoroutineShape.YieldsIn(generator))
        {
            // Its body runs after the call has returned, when the caller's place may be gone
            // (03 §2.3a) — as a coroutine function's.
            if (Array.FindIndex(places, held => held) is var holding and >= 0)
                _de.Report("LYR-SEM0158", Severity.Error, parameters[holding].Span,
                    $"'{parameters[holding].Name}' takes a place, and this lambda is a generator: its body runs after "
                    + "the call has returned, when the place may be gone");
            var made = CheckGeneratorLambda(lam, generator, lambdaScope, scope, contextRet);
            _currentReturn = savedReturn;
            _currentYield = savedYield;
            _returnInference = savedInference;
            _loops = savedLoops;
            _deferFloor = savedFloor;
            _askable = savedAskable;
            RecordCaptures(lam);
            _result.MarkGeneratorLambda(lam);
            return new FnType(pTypes, made) { Places = places.Contains(true) ? places : [] };
        }

        // A context return with type parameters still UNBOUND (map(xs, (x) => …), where U is open) is
        // not checked against: the body's actual type binds U in phase C.
        var openGeneric = lam.ReturnType is null && contextRet is not null && ContainsTypeParam(contextRet);
        LyrType ret;
        switch (lam.Body)
        {
            case Expr e:
                var bt = CheckExpr(e, lambdaScope, openGeneric ? null : contextRet);
                if (contextRet is null || openGeneric) ret = bt;
                else
                {
                    ret = contextRet;
                    if (!TypeFacts.IsVoid(contextRet)) // a void context discards the value: () => doStuff()
                        CheckAssignable(e, bt, contextRet, e.Span);
                }
                break;
            case Block b when inline:
            {
                // set in place: a 'return' leaves the enclosing function, so the lambda's
                // value is its tail — or nothing, for a void position
                var savedTail = _tailExpected;
                var wanted = openGeneric ? null : contextRet;
                _tailExpected = wanted is null || TypeFacts.IsVoid(wanted) ? null : wanted;
                CheckBlock(b, lambdaScope);
                if (b.Tail is { } inlineTail)
                {
                    var tailType = _result.TypeOf(inlineTail.Expr);
                    if (wanted is not null && !TypeFacts.IsVoid(wanted)) CheckAssignable(inlineTail.Expr, tailType, wanted, inlineTail.Span);
                    ret = wanted ?? tailType;
                }
                else ret = wanted ?? LyrType.Void;
                if (!TypeFacts.IsVoid(ret) && !ret.IsError && b.Tail is null && !Flow.AlwaysReturns(b, _result))
                    _de.Report("LYR-SEM0046", Severity.Error, lam.Span,
                        "a lambda an inline function sets in place gives its value as its last expression — its 'return' leaves the enclosing function");
                _tailExpected = savedTail;
                break;
            }
            case Block b:
            {
                // A tail is 'return tail;' at the block's end (§6.9, §7.3): it counts as a value
                // return for the void default, joins the inferred returns, checks against the
                // context, and covers the block's end.
                var savedTail = _tailExpected;
                if (contextRet is null && !openGeneric && !HasValueReturn(b) && b.Tail is null)
                {
                    // A block lambda without context that returns no value becomes void, so
                    // side-effect closures (`() => { doStuff(); }`) need no `: void`.
                    ret = LyrType.Void;
                    _currentReturn = LyrType.Void;
                    _tailExpected = null;
                    CheckBlock(b, lambdaScope);
                }
                else if (contextRet is null || openGeneric)
                {
                    // Inference from the body's returns (v1.13), with the same unification match
                    // arms use. The collection diverts every 'return' in THIS lambda; a nested
                    // lambda saves and restores the list, so its returns stay its own.
                    var collected = new List<LyrType>();
                    _returnInference = collected;
                    _currentReturn = LyrType.Error; // nothing reads it while collecting
                    _tailExpected = null;
                    CheckBlock(b, lambdaScope);
                    _returnInference = null;
                    if (b.Tail is { } inferredTail) collected.Add(_result.TypeOf(inferredTail.Expr));
                    ret = collected.Count == 0
                        ? LyrType.Void // openGeneric without a value return: U binds to void
                        : UnifyArms(collected, lam.Span, "the returns of this block lambda");
                    if (!TypeFacts.IsVoid(ret) && !ret.IsError && b.Tail is null && !Flow.AlwaysReturns(b, _result))
                        _de.Report("LYR-SEM0046", Severity.Error, lam.Span,
                            "a non-void block lambda must return or throw on every path");
                }
                else
                {
                    ret = contextRet;
                    _currentReturn = contextRet; // 'return' belongs to the LAMBDA, not to the enclosing function
                    _tailExpected = TypeFacts.IsVoid(contextRet) ? null : contextRet;
                    CheckBlock(b, lambdaScope);
                    if (b.Tail is { } contextTail && !TypeFacts.IsVoid(contextRet)) // a void context discards the value
                        CheckAssignable(contextTail.Expr, _result.TypeOf(contextTail.Expr), contextRet, contextTail.Span);
                    if (!TypeFacts.IsVoid(contextRet) && !contextRet.IsError && b.Tail is null && !Flow.AlwaysReturns(b, _result))
                        _de.Report("LYR-SEM0046", Severity.Error, lam.Span, contextRet is NeverType
                            ? "a block lambda returning 'never' must end every path in a throw, a panic or a call that does not return"
                            : "a non-void block lambda must return or throw on every path");
                }
                _tailExpected = savedTail;
                break;
            }
            default:
                ret = LyrType.Error;
                break;
        }

        // An open '?U' its body answers with a plain value: the lambda gives '?T', widened as a
        // function declared '?T' widens its returns, and 'U' binds to 'T' —
        // 'mapNotNull((s) => try int.parse(s))'.
        if (openGeneric && contextRet is Optional && ret is not (Optional or NullType or NeverType) && !ret.IsError && !TypeFacts.IsVoid(ret))
            ret = new Optional(ret);

        _currentReturn = savedReturn;
        _currentYield = savedYield;
        _returnInference = savedInference;
        _loops = savedLoops;
        _deferFloor = savedFloor;
        _askable = savedAskable;

        if (!inline) RecordCaptures(lam);
        return new FnType(pTypes, ret) { Throws = thrown ?? EscapingOf(lam.Body), Places = places.Contains(true) ? places : [] };
    }

    // ------------------------------------------------------------------ std.meta

    /// <summary>'Self' read as a conformer while a default is set in place for it.</summary>
    private (GenericParamSymbol Param, LyrType Type)? _selfAs;

    /// <summary>The interface whose member is being checked: its defaults walk 'Self's fields.</summary>
    private TypeSymbol? _metaIface;

    /// <summary>The outermost function being checked — what a round parses again.</summary>
    private FunctionDecl? _outerFunction;

    /// <summary>The variables of loops over fields whose rounds come later: in the body checked
    /// once, what 'e.[f]' reads is no one's yet.</summary>
    private readonly HashSet<LocalSymbol> _metaPending = new(ReferenceEqualityComparer.Instance);

    /// <summary>The calls of <c>std.meta.attribute</c>, held to a round's variable once their
    /// arguments are bound.</summary>
    private readonly List<CallExpr> _metaAttributeCalls = [];

    /// <summary>Every variable whose rounds came after its body was checked once.</summary>
    private readonly HashSet<LocalSymbol> _metaPendingEver = new(ReferenceEqualityComparer.Instance);

    /// <summary>The type a round's variable holds a field of.</summary>
    private readonly Dictionary<LocalSymbol, LyrType> _roundOwner = new(ReferenceEqualityComparer.Instance);

    /// <summary>Every default a conformer takes from an interface, with the conformer as 'Self'.</summary>
    private readonly List<(TypeSymbol Iface, FunctionDecl Member, TypeSymbol Conformer, LyrType Self, Span At)> _inheritedDefaults = [];

    /// <summary>A file's tokens, lexed once for every part of it parsed again.</summary>
    private readonly Dictionary<FileId, List<Token>> _tokens = new();

    /// <summary>A question of std.meta: a function of its without a body, which the
    /// compiler answers.</summary>
    private static bool IsMetaQuery(Symbol? symbol) =>
        symbol is FunctionSymbol { Declaration: FunctionDecl { Body: null }, Name: "fields" or "members" or "attribute" or "variantAttribute" or "memberAttribute" or "parameterAttribute" or "typeAttribute" or "variants" or "conformances" or "hasConformance" or "typeName" or "isStruct" or "isClass" or "isEnum" or "isInterface" }
        && symbol.Home is { FullName: "std.meta" or "std.core" };

    /// <summary>
    /// <c>comptime for (f in fields&lt;T&gt;())</c>.
    /// The body is checked once, <c>f</c> a <c>FieldInfo</c>: what it names is bound, and what is
    /// wrong in it is said once. Where <c>T</c> is a type whose fields the checker reads here and
    /// the body reads a field through <c>e.[f]</c> or asks a <c>comptime</c> site about <c>f</c>,
    /// the body is then parsed again once per field and checked with <c>f</c> that field's info
    /// and <c>e.[f]</c> that field, of its own type — the rounds the lowering builds. A default's
    /// <c>Self</c> is known per conformer: the default is set in place for each
    /// (<see cref="ExpandMetaDefaults"/>). A type known only per instance elsewhere has its
    /// rounds built by the lowering, one body for all, and nothing for <c>e.[f]</c> to read
    /// (<c>LYR-SEM0185</c>).
    /// </summary>
    private void CheckMetaLoop(ForInStmt fo, CallExpr asked, LyrType element, SymbolTable scope)
    {
        var question = TargetSymbol(asked.Callee) as FunctionSymbol;
        var about = _result.TypeArgumentsOf(asked) is [var only, ..] ? only : LyrType.Error;
        var reads = Descendants(fo.Body).Any(n => n is FieldByInfoExpr or FieldTypeByInfo or PayloadByInfoExpr or TypeTestExpr or VariantInitExpr or ComptimeIfExpr
            or StructInitRound or ComptimeExpr or IfStmt { Comptime: true } or ForInStmt { Comptime: true }
            || n is CallExpr { Callee: IdentifierExpr { Name: "attribute" or "variantAttribute" or "memberAttribute" or "parameterAttribute" }
                                   or MemberExpr { Member: "attribute" or "variantAttribute" or "memberAttribute" or "parameterAttribute" } });
        var overFields = question?.Name == "fields";
        var overVariants = question?.Name == "variants";
        var overMembers = question?.Name == "members";
        var walks = overFields || overVariants || overMembers;
        var known = walks && about is not (TypeParamType or AssocOf or ErrorType);
        var perConformer = walks && about is TypeParamType { Param: var param }
                           && _metaIface?.SelfParam is { } self && ReferenceEquals(param, self);
        // a question about 'T.[f]' in the body checked once: the rounds come with f's
        var nestedPending = asked.TypeArguments is [FieldTypeByInfo { Info: var fieldVariable }, ..]
                            && scope.Lookup(fieldVariable) is LocalSymbol outer && _metaPending.Contains(outer);
        var rounds = reads && known && _outerFunction is not null;

        var loopScope = new SymbolTable(scope);
        var loopVar = new LocalSymbol(fo.Variable, element, false, fo);
        loopScope.TryDeclare(loopVar);
        _result.BindRef(fo, loopVar);
        if (rounds || perConformer && reads || nestedPending && reads)
        {
            _metaPending.Add(loopVar);
            _metaPendingEver.Add(loopVar);
        }
        var errorsBefore = _de.ErrorCount;
        CheckBlock(fo.Body, loopScope);
        _metaPending.Remove(loopVar);
        if (perConformer && reads && _outerFunction is { } @default && _de.ErrorCount == errorsBefore)
            _result.MarkMetaDefault(@default);
        if (!rounds || _de.ErrorCount != errorsBefore) return;

        var built = new List<TypeResult.MetaRound>();
        if (overVariants)
        {
            // a round per variant: 'v' that variant's info, 'e is v' and 'e.[v, p]' its forms
            foreach (var variant in MetaVariantsOf(about))
            {
                // 'Variants' is for an enum whose variants all are units: a
                // variant with a payload has no value without it, said as such at the entry
                if (_familyExpanding == "Variants" && variant.Payload.Length > 0)
                {
                    _de.Report("LYR-SEM0135", Severity.Error, fo.Span, $"the variant '{variant.Name}' has a payload, and no value without it");
                    continue;
                }
                if (ReparsedLoop(fo) is not { } fresh) return;
                var roundScope = new SymbolTable(scope);
                var variable = new LocalSymbol(fo.Variable, element, false, fresh);
                roundScope.TryDeclare(variable);
                _result.BindRef(fresh, variable);
                _result.SetKnownVariant(variable, variant);
                _roundOwner[variable] = about;
                _result.SetReparsedOwner(fresh, _outerFunction);
                using (_de.Within(new DiagnosticNote(fo.Span, $"in the round for the variant '{variant.Name}' of '{TypeFacts.Display(about)}'")))
                    CheckBlock(fresh.Body, roundScope);
                built.Add(new TypeResult.MetaRound(fresh.Body, variable, new TypeResult.MetaField(variant.Name, LyrType.Error, variant.Index, Visibility.Public, false, null)));
                _result.ReparsedRoots.Add(fresh);
            }
            _result.SetMetaRounds(fo, [.. built]);
            return;
        }
        if (overMembers)
        {
            // a round per member: 'm' that member's info, 'memberAttribute<A>(m)' what it carries
            foreach (var member in MetaMembersOf(about, _currentModule))
            {
                if (ReparsedLoop(fo) is not { } fresh) return;
                var roundScope = new SymbolTable(scope);
                var variable = new LocalSymbol(fo.Variable, element, false, fresh);
                roundScope.TryDeclare(variable);
                _result.BindRef(fresh, variable);
                _result.SetKnownMember(variable, member);
                _roundOwner[variable] = about;
                _result.SetReparsedOwner(fresh, _outerFunction);
                using (_de.Within(new DiagnosticNote(member.Declaration?.Span ?? fo.Span, $"in the round for the member '{member.Name}' of '{TypeFacts.Display(about)}'")))
                    CheckBlock(fresh.Body, roundScope);
                built.Add(new TypeResult.MetaRound(fresh.Body, variable, new TypeResult.MetaField(member.Name, LyrType.Error, 0, member.Visibility, false, null)));
                _result.ReparsedRoots.Add(fresh);
            }
            _result.SetMetaRounds(fo, [.. built]);
            return;
        }
        foreach (var field in MetaFieldsOf(about, _currentModule))
        {
            // a shape the family's synthesis has no form for (05 §14 rule 6): said as such, not as a missing member
            if (_familyExpanding is { } family && FamilyShapeRefusal(family, field) is { } why)
            {
                var fieldAt = DeclNameSpan(field.Symbol?.Declaration, default);
                _de.Report(new Diagnostic("LYR-SEM0135", Severity.Error, fo.Span, why)
                {
                    Labels = fieldAt.File.IsValid ? [new LabeledSpan(fieldAt, $"field '{field.Name}' declared here")] : null,
                });
                continue;
            }
            if (ReparsedLoop(fo) is not { } fresh) return;
            var roundScope = new SymbolTable(scope);
            var variable = new LocalSymbol(fo.Variable, element, false, fresh);
            roundScope.TryDeclare(variable);
            _result.BindRef(fresh, variable);
            _result.SetKnownField(variable, field);
            _roundOwner[variable] = about;
            _result.SetReparsedOwner(fresh, _outerFunction);
            using (_de.Within(new DiagnosticNote(field.Symbol?.Declaration?.Span ?? fo.Span,
                       $"in the round for the field '{field.Name}' of '{TypeFacts.Display(about)}'")))
                CheckBlock(fresh.Body, roundScope);
            built.Add(new TypeResult.MetaRound(fresh.Body, variable, field));
            _result.ReparsedRoots.Add(fresh);
        }
        _result.SetMetaRounds(fo, [.. built]);
    }

    /// <summary><c>std.meta.attribute&lt;A&gt;(f)</c>, <c>variantAttribute&lt;A&gt;(v)</c>,
    /// <c>memberAttribute&lt;A&gt;(m)</c>: the argument is the variable of a loop over
    /// fields, variants or members, whose round knows what it holds — or whose rounds come later.</summary>
    private void CheckFieldAttributeQuery(CallExpr call)
    {
        var query = (TargetSymbol(call.Callee) as FunctionSymbol)?.Name ?? "attribute";
        if (call.Arguments is [IdentifierExpr named] && _result.RefOf(named) is LocalSymbol round
            && (query switch
                {
                    "variantAttribute" => _result.KnownVariantOf(round) is not null,
                    "memberAttribute" => _result.KnownMemberOf(round) is not null,
                    "parameterAttribute" => _result.KnownParamOf(round) is not null,
                    _ => _result.KnownFieldOf(round) is not null,
                } || _metaPendingEver.Contains(round)))
            return;
        var (what, over) = query switch
        {
            "variantAttribute" => ("variant", "std.meta.variants"),
            "memberAttribute" => ("member", "std.meta.members"),
            "parameterAttribute" => ("parameter", "a member's parameters"),
            _ => ("field", "std.meta.fields"),
        };
        _de.Report("LYR-SEM0185", Severity.Error, call.Span,
            $"'{query}' reads the {what} that the variable of a 'comptime for' over '{over}' names, in a round of its own — "
            + $"here there is none: the type's {what}s are known only per instance, or this is no such loop's variable");
    }

    /// <summary>The attributes of what a round's variable holds — its field's, variant's or
    /// member's —, or none where it is pending.</summary>
    private AttributeNode[]? RoundAttributesOf(LocalSymbol round) =>
        _result.KnownFieldOf(round)?.Attributes ?? _result.KnownVariantOf(round)?.Attributes ?? _result.KnownMemberOf(round)?.Attributes
        ?? _result.KnownParamOf(round)?.Attributes;

    /// <summary><c>e.[f]</c>: in a round, the field whose info <c>f</c> holds —
    /// the member access it is, checked as one; in a body checked once whose rounds come later,
    /// no one's yet.</summary>
    private LyrType CheckFieldByInfo(FieldByInfoExpr access, SymbolTable scope, LyrType? expected)
    {
        CheckExpr(access.Info, scope);
        var round = access.Info is IdentifierExpr ? _result.RefOf(access.Info) as LocalSymbol : null;
        // 'E.[v]': the value of the unit variant the round names; in the body checked once,
        // 'Self' is no value yet and the rounds come later
        if (round is not null && _metaPending.Contains(round) && access.Target is IdentifierExpr { Name: "Self" }) return LyrType.Error;
        if (round is not null && _result.KnownVariantOf(round) is { } variant)
        {
            if (variant.Payload.Length > 0)
                return Report(access.Span, "LYR-SEM0185", $"'E.[v]' is the value of a unit variant, and '{variant.Name}' has a payload — build it with 'E.[v](…)' or 'E.[v] {{ … }}'");
            var value = new MemberExpr(access.Target, variant.Name, false, access.Span) { MemberSpan = access.Info.Span };
            var valueType = CheckExpr(value, scope, expected);
            if (!valueType.IsError && !LyrType.Equal(valueType, _roundOwner[round]))
                return Report(access.Target.Span, "LYR-SEM0185", $"'{_comp.TextOf(access.Info.Span)}' holds a variant of '{TypeFacts.Display(_roundOwner[round])}', and this is '{TypeFacts.Display(valueType)}'");
            _result.SetFieldMember(access, value);
            return valueType;
        }
        // a type's name as the target outside a round over variants: 'E.[v]' with no round, one refusal (not
        // 'E is a type, not a value' as well)
        if (TypeOfTypeExpr(access.Target, scope) is not null)
        {
            if (round is not null && _metaPending.Contains(round)) return LyrType.Error;
            return Report(access.Span, "LYR-SEM0185",
                "'E.[v]' is the value of the unit variant that the variable of a 'comptime for' over 'std.meta.variants' names, in a round of its own — here there is none");
        }
        var target = CheckExpr(access.Target, scope);
        if (round is not null && _result.KnownFieldOf(round) is { } field)
        {
            var owner = _roundOwner[round];
            if (!target.IsError && !LyrType.Equal(target, owner))
                return Report(access.Target.Span, "LYR-SEM0185",
                    $"'{_comp.TextOf(access.Info.Span)}' holds a field of '{TypeFacts.Display(owner)}', and this is '{TypeFacts.Display(target)}'");
            var member = new MemberExpr(access.Target, field.Name, false, access.Span) { MemberSpan = access.Info.Span };
            var savedTarget = _typedTarget;
            _typedTarget = access.Target;
            var type = CheckExpr(member, scope, expected);
            _typedTarget = savedTarget;
            _result.SetFieldMember(access, member);
            return type;
        }
        if (round is not null && _metaPending.Contains(round)) return LyrType.Error;
        return Report(access.Span, "LYR-SEM0185",
            "'e.[f]' reads the field that the variable of a 'comptime for' over 'std.meta.fields' names, in a round of its own — "
            + "here there is none: the type's fields are known only per instance, or this is no such loop's variable");
    }

    /// <summary>
    /// The defaults that walk <c>Self</c>'s fields, set in place for each
    /// conformer that takes them: the default parsed again and checked as the conformer's —
    /// <c>Self</c> and <c>this</c> the conformer, the scope the interface's, so it names what the
    /// interface's module names. Its rounds come with the check; the lowering builds the
    /// conformer's instance of the default from it. An error there names the conformer.
    /// </summary>
    private void ExpandMetaDefaults()
    {
        foreach (var (iface, member, conformer, self, entry) in _inheritedDefaults)
        {
            if (!_result.IsMetaDefault(member) || _result.ExpansionOf(member, conformer) is not null) continue;
            if (iface.SelfParam is not { } selfParam || Reparsed(member) is not { } fresh) continue;
            var saved = (_currentModule, _selfAs, _metaIface);
            // The family's defaults ask with the conformer's module: a conformer's
            // internal and private fields compare, hash and clone as its pub ones do. What is
            // wrong in them is said at the conformer's entry (05 §14 rule 6).
            var family = IsFamily(iface);
            _familyExpanding = family ? iface.Name : null;
            (_currentModule, _selfAs, _metaIface) = (SeesConformer(iface) ? conformer.Home : iface.Home, (selfParam, self), null);
            var at = conformer.Declaration is INamedDecl named ? named.NameSpan : conformer.Declaration?.Span ?? member.Span;
            var ifaceName = iface.Name;
            var conformerName = conformer.Name;
            var written = _comp.Sources.OriginOf(entry.File) is { } origin ? origin.At : entry;
            using (_de.Within(new DiagnosticNote(at, $"'{member.Name}' of '{iface.Name}' set in place for '{conformer.Name}', which takes it"), family ? written : null,
                       family ? d => d with { Message = $"'{ifaceName}' is not synthesized for '{conformerName}': {d.Message} — write the member" } : null))
                CheckFunction(fresh, iface.Members, self);
            (_currentModule, _selfAs, _metaIface) = saved;
            _familyExpanding = null;
            _result.SetExpansion(member, conformer, fresh, self);
            _result.ReparsedRoots.Add(fresh);
        }
    }

    /// <summary>The comptime loop at <paramref name="loop"/>'s place in its function parsed again.</summary>
    private ForInStmt? ReparsedLoop(ForInStmt loop) =>
        _outerFunction is { } outer && Reparsed(outer) is { } fresh
            ? Descendants(fresh).OfType<ForInStmt>().FirstOrDefault(f => f.Comptime && f.Span == loop.Span)
            : null;

    /// <summary>A function parsed again from its text: nodes of its own, the same spans.</summary>
    private FunctionDecl? Reparsed(FunctionDecl original)
    {
        var file = original.Span.File;
        if (!_tokens.TryGetValue(file, out var tokens))
            _tokens[file] = tokens = TokenBuffer.Lex(_comp.Sources, file, new DiagnosticEngine(_comp.Sources));
        return Parser.FunctionAt(_comp.Sources, tokens, original.Span);
    }

    // ------------------------------------------------------------------ variants, payloads, initializers over infos

    /// <summary>The variable of a round — of a loop over <c>fields</c>, <c>variants</c> or a
    /// variant's <c>payload</c> —, named alone: known in its round, pending in the body checked
    /// once, or nothing.</summary>
    private LocalSymbol? RoundVariable(Expr e, SymbolTable scope) =>
        e is IdentifierExpr id && scope.Lookup(id.Name) is LocalSymbol local
        && (_result.KnownFieldOf(local) is not null || _result.KnownVariantOf(local) is not null || _result.KnownMemberOf(local) is not null
            || _result.KnownParamOf(local) is not null || _metaPendingEver.Contains(local))
            ? local : null;

    /// <summary>The family's member being set in place, while it is (05 §14 rule 6): a shape its
    /// synthesis has no form for is refused as such.</summary>
    private string? _familyExpanding;

    private static string? FamilyShapeRefusal(string family, TypeResult.MetaField field) => family switch
    {
        "Hashable" when field.Type is ArrayOf or SliceOf or InlineArrayOf { Element: ArrayOf or SliceOf } =>
            $"the field '{field.Name}' is an array or a view, which is no Hashable",
        "Clone" when field.Type is SliceOf or FnType => $"a field of type '{TypeFacts.Display(field.Type)}' has no synthesized clone",
        _ => null,
    };

    /// <summary>The five of 05 §14 and <c>TotalOrder</c>: their defaults in
    /// std.core ask with the conformer's module, and what is wrong in them is said at the
    /// conformer's entry (05 §14 rule 6).</summary>
    private static bool IsFamily(TypeSymbol iface) =>
        (iface.Home is { FullName: "std.core" }
         && iface.Name is "Equatable" or "Hashable" or "Ordered" or "TotalOrder" or "Clone" or "VariantName" or "Variants")
        // the serialization pair: a type's private fields are written and read as its pub ones are
        || (iface.Home is { FullName: "std.codec" } && iface.Name is "Encode" or "Decode");

    /// <summary>Whether the interface's defaults ask with the conformer's module (11 §4 rule 10):
    /// one marked <c>@SeesConformer</c> — std.core's family and
    /// std.codec's pair carry the marker, and a program's interface may —, and the family by
    /// name, for the std of a build without the marker.</summary>
    private bool SeesConformer(TypeSymbol iface)
    {
        if (IsFamily(iface)) return true;
        if (iface.Declaration is not InterfaceDecl { Attributes: { Length: > 0 } attributes }
            || _coreMembers?.LookupLocal("SeesConformer") is not TypeSymbol marker)
            return false;
        static Symbol? Through(Symbol? symbol)
        {
            while (symbol is ImportBindingSymbol { Target: { } target }) symbol = target;
            return symbol;
        }
        foreach (var attribute in attributes)
        {
            // bound where its module was checked, or looked up in the interface's module — the
            // prelude's name or a written path
            if (ReferenceEquals(Through(_result.RefOf(attribute)), marker)) return true;
            var named = attribute.Path is [var name]
                ? iface.Home?.Members.Lookup(name)
                : _comp.FindModule(attribute.Path[..^1])?.Members.LookupLocal(attribute.Path[^1]);
            if (ReferenceEquals(Through(named), marker)) return true;
        }
        return false;
    }

    /// <summary>A static default of an interface <paramref name="ts"/> conforms to,
    /// reached as <c>E.m(…)</c>: its type with <c>Self</c> the conformer, or nothing.</summary>
    private (LyrType, FunctionSymbol)? StaticDefaultOf(TypeSymbol ts, string member, LyrType self)
    {
        foreach (var (iface, subst) in InterfacesOf(ts))
            if (iface.Members.LookupLocal(member) is FunctionSymbol { IsStatic: true, Declaration: FunctionDecl { Body: not null } } fn)
                return (Substitute(FnTypeOf(fn), WithSelf(subst, iface, self)), fn);
        return null;
    }

    private const string RoundsMessage =
        "in a round of its own — here there is none: the type is known only per instance, or this is no such loop's variable";

    /// <summary><c>comptime for (p in m.parameters)</c>: the body once per
    /// parameter of the function the member round names, <c>p</c> that parameter's info —
    /// <c>parameterAttribute&lt;A&gt;(p)</c> what it carries. Where <c>m</c> is pending, the body is
    /// checked once and the rounds come with <c>m</c>'s.</summary>
    private void CheckParameterLoop(ForInStmt fo, LocalSymbol over, LyrType element, SymbolTable scope)
    {
        var known = _result.KnownMemberOf(over);
        var loopScope = new SymbolTable(scope);
        var loopVar = new LocalSymbol(fo.Variable, element, false, fo);
        loopScope.TryDeclare(loopVar);
        _result.BindRef(fo, loopVar);
        _metaPending.Add(loopVar);
        _metaPendingEver.Add(loopVar);
        var errorsBefore = _de.ErrorCount;
        CheckBlock(fo.Body, loopScope);
        _metaPending.Remove(loopVar);
        if (known is null || _de.ErrorCount != errorsBefore || _outerFunction is null) return;
        var owner = _roundOwner[over];
        var built = new List<TypeResult.MetaRound>();
        foreach (var parameter in known.Parameters)
        {
            if (ReparsedLoop(fo) is not { } fresh) return;
            var roundScope = new SymbolTable(scope);
            var variable = new LocalSymbol(fo.Variable, element, false, fresh);
            roundScope.TryDeclare(variable);
            _result.BindRef(fresh, variable);
            _result.SetKnownParam(variable, parameter);
            _roundOwner[variable] = owner;
            _result.SetReparsedOwner(fresh, _outerFunction);
            using (_de.Within(new DiagnosticNote(fo.Span, $"in the round for the parameter '{parameter.Name}' of '{known.Name}'")))
                CheckBlock(fresh.Body, roundScope);
            built.Add(new TypeResult.MetaRound(fresh.Body, variable, new TypeResult.MetaField(parameter.Name, parameter.Type, parameter.Index, Visibility.Public, false, null)));
            _result.ReparsedRoots.Add(fresh);
        }
        _result.SetMetaRounds(fo, [.. built]);
    }

    /// <summary><c>comptime for (p in v.payload)</c>: the body once per field of the
    /// variant's payload, <c>p</c> that field's info — <c>e.[v, p]</c> the field, <c>[p] = …</c>
    /// its initializer. Where <c>v</c> is pending, the body is checked once and the rounds come
    /// with <c>v</c>'s.</summary>
    private void CheckPayloadLoop(ForInStmt fo, LocalSymbol over, LyrType element, SymbolTable scope)
    {
        var known = _result.KnownVariantOf(over);
        var loopScope = new SymbolTable(scope);
        var loopVar = new LocalSymbol(fo.Variable, element, false, fo);
        loopScope.TryDeclare(loopVar);
        _result.BindRef(fo, loopVar);
        _metaPending.Add(loopVar);
        _metaPendingEver.Add(loopVar);
        var errorsBefore = _de.ErrorCount;
        CheckBlock(fo.Body, loopScope);
        _metaPending.Remove(loopVar);
        if (known is null || _de.ErrorCount != errorsBefore || _outerFunction is null) return;
        var owner = _roundOwner[over];
        var built = new List<TypeResult.MetaRound>();
        foreach (var field in known.Payload)
        {
            if (ReparsedLoop(fo) is not { } fresh) return;
            var roundScope = new SymbolTable(scope);
            var variable = new LocalSymbol(fo.Variable, element, false, fresh);
            roundScope.TryDeclare(variable);
            _result.BindRef(fresh, variable);
            _result.SetKnownField(variable, field);
            _result.SetKnownPayload(variable, known);
            _roundOwner[variable] = owner;
            _result.SetReparsedOwner(fresh, _outerFunction);
            using (_de.Within(new DiagnosticNote(fo.Span, $"in the round for the payload field '{field.Name}' of '{known.Name}'")))
                CheckBlock(fresh.Body, roundScope);
            built.Add(new TypeResult.MetaRound(fresh.Body, variable, field));
            _result.ReparsedRoots.Add(fresh);
        }
        _result.SetMetaRounds(fo, [.. built]);
    }

    /// <summary><c>e.[v, p]</c>: the payload field <c>p</c> of the variant <c>v</c> of <c>e</c>,
    /// of the field's own type; a panic at run time where <c>e</c> holds another variant.</summary>
    private LyrType CheckPayloadByInfo(PayloadByInfoExpr access, SymbolTable scope, LyrType? expected)
    {
        CheckExpr(access.Variant, scope);
        CheckExpr(access.Field, scope);
        var rv = RoundVariable(access.Variant, scope);
        var rp = RoundVariable(access.Field, scope);
        var target = CheckExpr(access.Target, scope);
        if (rv is not null && rp is not null && _result.KnownVariantOf(rv) is { } variant
            && _result.KnownPayloadOf(rp) is { } of && _result.KnownFieldOf(rp) is { } field)
        {
            if (of.Index != variant.Index || of.Name != variant.Name)
                return Report(access.Field.Span, "LYR-SEM0185",
                    $"'{_comp.TextOf(access.Field.Span)}' walks the payload of '{of.Name}', and '{_comp.TextOf(access.Variant.Span)}' is '{variant.Name}'");
            var owner = _roundOwner[rv];
            if (!target.IsError && !LyrType.Equal(target, owner))
                return Report(access.Target.Span, "LYR-SEM0185",
                    $"'{_comp.TextOf(access.Variant.Span)}' holds a variant of '{TypeFacts.Display(owner)}', and this is '{TypeFacts.Display(target)}'");
            _result.SetPayloadAccess(access, (variant, field));
            return field.Type;
        }
        if (rv is not null && rp is not null && (_metaPending.Contains(rv) || _metaPending.Contains(rp))) return LyrType.Error;
        return Report(access.Span, "LYR-SEM0185",
            "'e.[v, p]' reads the payload field 'p' of the variant 'v' — 'v' the variable of a 'comptime for' over 'std.meta.variants', "
            + "'p' one over 'v.payload' — " + RoundsMessage);
    }

    /// <summary><c>comptime if (c) a else b</c> as a value: where the round decides <c>c</c>, the
    /// chosen arm alone is checked and stands for the whole; otherwise both arms, of one type, and
    /// the evaluator chooses while lowering.</summary>
    private LyrType CheckComptimeIfExpr(ComptimeIfExpr cif, SymbolTable scope, LyrType? expected)
    {
        var decided = RoundConstant(cif.Condition is ComptimeExpr site ? site.Inner : cif.Condition, scope);
        CheckCondition(cif.Condition, scope);
        if (decided is bool chosen)
        {
            var arm = chosen ? cif.Then : cif.Else;
            var type = CheckExpr(arm, scope, expected);
            _result.SetRewrite(cif, arm);
            return type;
        }
        var thenType = CheckExpr(cif.Then, scope, expected);
        var elseType = CheckExpr(cif.Else, scope, expected ?? thenType);
        if (!thenType.IsError && !elseType.IsError && !LyrType.Equal(thenType, elseType))
            return Report(cif.Span, "LYR-SEM0100",
                $"the two arms of a 'comptime if' are one value: '{TypeFacts.Display(thenType)}' and '{TypeFacts.Display(elseType)}' differ");
        return thenType;
    }

    private static readonly object NullMark = new();
    private static readonly object Present = new();

    /// <summary>What a round decides of an expression: a field's <c>isVar</c>, <c>index</c>,
    /// <c>name</c>, a variant's <c>index</c> and <c>name</c>, whether <c>attribute&lt;A&gt;(f)</c> is
    /// there, literals, and <c>==</c>, <c>!=</c>, the orderings, <c>!</c>, <c>&amp;&amp;</c>, <c>||</c> over
    /// them — or <c>null</c> where it is no such thing, and the site decides while lowering.</summary>
    private object? RoundConstant(Expr e, SymbolTable scope)
    {
        var touched = false;
        var value = RoundConstant(e, scope, ref touched);
        return touched ? value : null;
    }

    private object? RoundConstant(Expr e, SymbolTable scope, ref bool touched)
    {
        switch (e)
        {
            case BoolLiteralExpr b: return b.Value;
            case IntLiteralExpr i: return (long)i.Value;
            case StringLiteralExpr s: return s.Value;
            case NullLiteralExpr: return NullMark;
            case MemberExpr { Target: IdentifierExpr id, IsOptional: false } m when RoundVariable(id, scope) is { } rv:
                touched = true;
                if (_result.KnownFieldOf(rv) is { } f)
                    return m.Member switch { "isVar" => f.IsVar, "index" => (long)f.Index, "name" => f.Name, "hasDefault" => f.HasDefault, _ => null };
                if (_result.KnownVariantOf(rv) is { } v)
                    return m.Member switch { "index" => (long)v.Index, "name" => v.Name, "value" => v.Value, _ => null };
                if (_result.KnownMemberOf(rv) is { } km)
                    return m.Member switch { "name" => km.Name, "isStatic" => km.IsStatic, "isMut" => km.IsMut, "kind" => new KindMark(km.Kind), _ => null };
                if (_result.KnownParamOf(rv) is { } kp)
                    return m.Member switch { "name" => kp.Name, "index" => (long)kp.Index, "hasDefault" => kp.HasDefault, _ => null };
                return null;
            // 'f.type.kind': the kind of the field's type, decided against a 'TypeKind'
            case MemberExpr { Target: MemberExpr { Target: IdentifierExpr kid, Member: "type", IsOptional: false }, Member: "kind", IsOptional: false }
                when RoundVariable(kid, scope) is { } krv && _result.KnownFieldOf(krv) is { } kf:
                touched = true;
                return new KindMark(TypeFacts.TypeKindNameOf(kf.Type));
            case ImplicitMemberExpr { Name: var shortKind }
                when Array.IndexOf(TypeFacts.TypeKindNames, shortKind) >= 0 || Array.IndexOf(TypeFacts.MemberKindNames, shortKind) >= 0:
                return new KindMark(shortKind);
            case MemberExpr { Target: IdentifierExpr { Name: "TypeKind" }, Member: var fullKind, IsOptional: false }
                when Array.IndexOf(TypeFacts.TypeKindNames, fullKind) >= 0:
                return new KindMark(fullKind);
            case MemberExpr { Target: IdentifierExpr { Name: "MemberKind" }, Member: var memberKind, IsOptional: false }
                when Array.IndexOf(TypeFacts.MemberKindNames, memberKind) >= 0:
                return new KindMark(memberKind);
            // 'f.type.name': the field's type as 'typeName' writes it
            case MemberExpr { Target: MemberExpr { Target: IdentifierExpr tid, Member: "type", IsOptional: false }, Member: "name", IsOptional: false }
                when RoundVariable(tid, scope) is { } trv && _result.KnownFieldOf(trv) is { } tf:
                touched = true;
                return TypeFacts.Display(tf.Type);
            // 'v.payload.length()': how many fields a variant's payload has
            case CallExpr { Callee: MemberExpr { Target: MemberExpr { Target: IdentifierExpr pid, Member: "payload", IsOptional: false }, Member: "length" }, Arguments.Length: 0 }
                when RoundVariable(pid, scope) is { } prv && _result.KnownVariantOf(prv) is { } pv:
                touched = true;
                return (long)pv.Payload.Length;
            // 's.startsWith("…")' over a string the round decides
            case CallExpr { Callee: MemberExpr { Target: var receiver, Member: "startsWith" }, Arguments: [StringLiteralExpr prefix] }
                when RoundConstant(receiver, scope, ref touched) is string text:
                return text.StartsWith(prefix.Value, StringComparison.Ordinal);
            case CallExpr { Arguments: [IdentifierExpr arg], TypeArguments: [NamedType attribute] } call
                when call.Callee is IdentifierExpr { Name: "attribute" or "variantAttribute" or "memberAttribute" }
                                    or MemberExpr { Member: "attribute" or "variantAttribute" or "memberAttribute" }
                     && RoundVariable(arg, scope) is { } rv && RoundAttributesOf(rv) is { } carried:
                touched = true;
                return carried.Any(a => a.Path[^1] == attribute.Path[^1]) ? Present : NullMark;
            // the kind of Self in a default set in place: decided, as the round's variables are
            case CallExpr { Arguments.Length: 0, TypeArguments: [NamedType { Path: ["Self"] } asked] } kind
                when _selfAs is not null && kind.Callee is IdentifierExpr { Name: "isEnum" or "isStruct" or "isClass" or "isInterface" } or MemberExpr { Member: "isEnum" or "isStruct" or "isClass" or "isInterface" }
                     && ResolveType(asked, scope) is var about && about is not (TypeParamType or ErrorType):
            {
                touched = true;
                var name = kind.Callee is IdentifierExpr idn ? idn.Name : ((MemberExpr)kind.Callee).Member;
                var kindOf = TypeFacts.KindOf(about);
                return name switch
                {
                    "isEnum" => kindOf == TypeSymbolKind.Enum,
                    "isStruct" => kindOf == TypeSymbolKind.Struct,
                    "isClass" => kindOf == TypeSymbolKind.Class,
                    _ => kindOf == TypeSymbolKind.Interface,
                };
            }
            case UnaryExpr { Operator: UnaryOp.Not } not:
                return RoundConstant(not.Operand, scope, ref touched) is bool inner ? !inner : null;
            case BinaryExpr bin:
            {
                var l = RoundConstant(bin.Left, scope, ref touched);
                if (l is null) return null;
                if (bin.Operator == BinaryOp.LogicalAnd && l is bool la) return la ? RoundConstant(bin.Right, scope, ref touched) as bool? : false;
                if (bin.Operator == BinaryOp.LogicalOr && l is bool lo) return lo ? true : RoundConstant(bin.Right, scope, ref touched) as bool?;
                var r = RoundConstant(bin.Right, scope, ref touched);
                if (r is null) return null;
                return bin.Operator switch
                {
                    BinaryOp.Eq => ConstantEqual(l, r),
                    BinaryOp.Ne => !ConstantEqual(l, r),
                    BinaryOp.Lt when l is long a && r is long b => a < b,
                    BinaryOp.Le when l is long a && r is long b => a <= b,
                    BinaryOp.Gt when l is long a && r is long b => a > b,
                    BinaryOp.Ge when l is long a && r is long b => a >= b,
                    _ => null,
                };
            }
            default: return null;
        }
    }

    /// <summary>A <c>TypeKind</c> a round decides: of <c>f.type.kind</c>, or written.</summary>
    private sealed record KindMark(string Name);

    private static bool ConstantEqual(object l, object r) =>
        (l, r) switch
        {
            (KindMark a, KindMark b) => a.Name == b.Name,
            (long a, long b) => a == b,
            (string a, string b) => a == b,
            (bool a, bool b) => a == b,
            _ => ReferenceEquals(l, r),
        };

    /// <summary>An initializer with items over infos: <c>[f] = e</c> and
    /// <c>comptime for (f in fields&lt;T&gt;()) [f] = e</c> — one named field per round, <c>e</c>
    /// checked with <c>f</c> that field's info, of that field's type. The type is the written one,
    /// or <c>Self</c> in a default: the conformer's at the expansion.</summary>
    private LyrType CheckInitWithRounds(StructInitExpr si, SymbolTable scope, LyrType? expected)
    {
        LyrType? type = null;
        if (si.Path is ["Self"] && _selfAs is { } selfAs) type = selfAs.Type;
        else if (si.Path is not ["Self"] && ResolveInitPath(si.Path, scope, si.Span) is (TypeSymbol ts, _, _))
        {
            if (ts is { Kind: TypeSymbolKind.Alias, Generics.Length: 0 })
            {
                var expandedAlias = ExpandConcreteAlias(ts, si.Span);
                if (expandedAlias is GenericInstance or NamedRef) type = expandedAlias;
            }
            else if (ts.Generics.Length == 0)
                type = new NamedRef(ts);
        }
        if (type is null)
        {
            if (si.Path is ["Self"]) return CheckInitRoundsPending(si, scope); // the interface's own body: the rounds come per conformer
            foreach (var r in si.Rounds) CheckPendingInitRound(r, scope);
            foreach (var f in si.Fields) CheckExpr(f.Value, scope);
            return Report(si.Span, "LYR-SEM0185", "an initializer over infos names a type the place knows — a written type without "
                + "type arguments, or 'Self' in a default; '" + string.Join('.', si.Path) + "' is none");
        }
        var symbol = TypeFacts.SymbolOf(type);
        if (symbol is not { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class })
        {
            foreach (var r in si.Rounds) CheckPendingInitRound(r, scope);
            foreach (var f in si.Fields) CheckExpr(f.Value, scope);
            return Report(si.Span, "LYR-SEM0185", $"an initializer over infos builds a struct or a class; '{TypeFacts.Display(type)}' is neither");
        }
        var subst = type is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        var items = new List<(string Name, Expr Value, Span Span, LyrType Given)>();
        foreach (var item in si.Fields)
        {
            if (item.Info is null)
            {
                items.Add((item.Name, item.Value, item.Span, CheckExpr(item.Value, scope, FieldTypeNamed(symbol, item.Name, subst))));
                continue;
            }
            var rv = RoundVariable(item.Info, scope);
            if (rv is not null && _result.KnownFieldOf(rv) is { } known)
            {
                CheckExpr(item.Info, scope);
                items.Add((known.Name, item.Value, item.Span, CheckExpr(item.Value, scope, known.Type)));
            }
            else if (rv is not null && _metaPending.Contains(rv)) CheckExpr(item.Value, scope);
            else
            {
                CheckExpr(item.Value, scope);
                Report(item.NameSpan, "LYR-SEM0185", "'[f] = …' sets the field that the variable of a 'comptime for' over 'std.meta.fields' names " + RoundsMessage);
            }
        }
        var pending = false;
        foreach (var round in si.Rounds)
        {
            var iterType = CheckExpr(round.Iterable, scope);
            var asked = round.Iterable is ComptimeExpr { Inner: CallExpr call } && TargetSymbol(call.Callee) is FunctionSymbol { Name: "fields" } q && IsMetaQuery(q) ? call : null;
            var about = asked is not null && _result.TypeArgumentsOf(asked) is [var only, ..] ? only : LyrType.Error;
            var element = iterType is ArrayOf arr ? arr.Element : LyrType.Error;
            if (asked is null || about is TypeParamType or ErrorType)
            {
                CheckPendingInitRound(round, scope, element);
                if (asked is null)
                    Report(round.Iterable.Span, "LYR-SEM0185", "a 'comptime for' in an initializer walks 'fields<T>()' of the type built");
                else pending = true;
                continue;
            }
            if (!LyrType.Equal(about, type))
                Report(round.Iterable.Span, "LYR-SEM0185", $"the rounds walk the fields of '{TypeFacts.Display(about)}', and this builds a '{TypeFacts.Display(type)}'");
            foreach (var field in MetaFieldsOf(about, _currentModule))
            {
                if (_outerFunction is null || Reparsed(_outerFunction) is not { } outer) break;
                if (Descendants(outer).OfType<StructInitRound>().FirstOrDefault(r => r.Span == round.Span) is not { } fresh) break;
                var roundScope = new SymbolTable(scope);
                var variable = new LocalSymbol(fresh.Variable, element, false, fresh);
                roundScope.TryDeclare(variable);
                _result.BindRef(fresh, variable);
                _result.SetKnownField(variable, field);
                _roundOwner[variable] = about;
                if (fresh.Item.Info is not IdentifierExpr { Name: var named } || named != fresh.Variable)
                {
                    Report(fresh.Item.NameSpan, "LYR-SEM0185", $"the item of this 'comptime for' sets '[{fresh.Variable}]', the round's own field");
                    break;
                }
                CheckExpr(fresh.Item.Info, roundScope);
                using (_de.Within(new DiagnosticNote(field.Symbol?.Declaration?.Span ?? round.Span, $"in the round for the field '{field.Name}' of '{TypeFacts.Display(about)}'")))
                    items.Add((field.Name, fresh.Item.Value, fresh.Item.Span, CheckExpr(fresh.Item.Value, roundScope, field.Type)));
            }
        }
        if (pending) return type;
        // one value per field, every field of the type set
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var fields = new List<StructInitField>();
        foreach (var (name, value, span, given) in items)
        {
            if (!seen.Add(name)) _de.Report("LYR-SEM0070", Severity.Error, span, $"duplicate field '{name}' in initializer for '{symbol.Name}'");
            if (symbol.Members.LookupLocal(name) is FieldSymbol fs) CheckAssignable(value, given, Substitute(FieldType(fs), subst), span);
            else _de.Report("LYR-SEM0015", Severity.Error, span, $"'{symbol.Name}' has no field '{name}'");
            fields.Add(new StructInitField(name, value, span) { NameSpan = span });
        }
        ReportOmittedFields(si.Span, symbol.Name, DeclaredFields(symbol.Declaration), seen, si.Fields, si.Rounds.Length);
        var expanded = si with { Fields = [.. fields], Rounds = [] };
        _result.SetType(expanded, type);
        _result.SetRewrite(si, expanded);
        return type;
    }

    /// <summary>An argument of a call whose callee is no one's: typed for its own faults, where
    /// '&x' is no fault — whether the parameter takes a place is the callee's to say.</summary>
    private void CheckOrphanArgument(Expr a, SymbolTable scope)
    {
        if (a is UnaryExpr { Operator: UnaryOp.Place } place) CheckExpr(place.Operand, scope);
        else CheckExpr(a, scope);
    }

    private LyrType? FieldTypeNamed(TypeSymbol ts, string name, Dictionary<GenericParamSymbol, LyrType> subst) =>
        ts.Members.LookupLocal(name) is FieldSymbol fs ? Substitute(FieldType(fs), subst) : null;

    /// <summary>The interface's own body of a default that builds <c>Self</c>: its rounds come per
    /// conformer; here the values are checked once with pending variables, and the default is
    /// marked for expansion.</summary>
    private LyrType CheckInitRoundsPending(StructInitExpr si, SymbolTable scope)
    {
        foreach (var item in si.Fields) CheckExpr(item.Value, scope);
        foreach (var round in si.Rounds) CheckPendingInitRound(round, scope);
        if (_outerFunction is { } @default && _metaIface is not null) _result.MarkMetaDefault(@default);
        return _metaIface?.SelfParam is { } self ? new TypeParamType(self) : LyrType.Error;
    }

    /// <summary>The value of a 'comptime for' item checked once, its variable pending.</summary>
    private void CheckPendingInitRound(StructInitRound round, SymbolTable scope, LyrType? element = null)
    {
        if (element is null)
        {
            var iterType = CheckExpr(round.Iterable, scope);
            element = iterType is ArrayOf arr ? arr.Element : LyrType.Error;
        }
        var loopScope = new SymbolTable(scope);
        var loopVar = new LocalSymbol(round.Variable, element, false, round);
        loopScope.TryDeclare(loopVar);
        _result.BindRef(round, loopVar);
        _metaPending.Add(loopVar);
        _metaPendingEver.Add(loopVar);
        if (round.Item.Info is not null) CheckExpr(round.Item.Info, loopScope);
        // The field's type is the instance's: a type argument the value's call leaves
        // open here is bound in the round of each instance, where the field is known.
        _pendingRounds++;
        CheckExpr(round.Item.Value, loopScope);
        _pendingRounds--;
        _metaPending.Remove(loopVar);
    }

    /// <summary>Inside the value of an initializer round whose type is not known yet (a default
    /// checked once, over <c>Self</c>): an inference the field's type would settle is no error.</summary>
    private int _pendingRounds;

    /// <summary><c>E.[v] { … }</c>: the variant <c>v</c> of <c>E</c> built from its
    /// payload's infos — <c>[p] = e</c> per field, or <c>comptime for (p in v.payload) [p] = e</c>.
    /// A unit variant takes no items and is its value.</summary>
    private LyrType CheckVariantInitByInfo(VariantInitExpr vi, SymbolTable scope, LyrType? expected)
    {
        CheckExpr(vi.Variant, scope);
        var rv = RoundVariable(vi.Variant, scope);
        if (rv is not null && _metaPending.Contains(rv))
        {
            foreach (var item in vi.Fields) CheckExpr(item.Value, scope);
            foreach (var round in vi.Rounds) CheckPendingInitRound(round, scope);
            return LyrType.Error;
        }
        if (rv is null || _result.KnownVariantOf(rv) is not { } variant)
        {
            foreach (var item in vi.Fields) CheckExpr(item.Value, scope);
            foreach (var round in vi.Rounds) CheckPendingInitRound(round, scope);
            return Report(vi.Variant.Span, "LYR-SEM0185", "'E.[v] { … }' builds the variant that the variable of a 'comptime for' over 'std.meta.variants' names " + RoundsMessage);
        }
        var owner = _roundOwner[rv];
        var targetType = TypeOfTypeExpr(vi.Target, scope);
        if (targetType is not null && !LyrType.Equal(targetType, owner))
            return Report(vi.Target.Span, "LYR-SEM0185", $"'{_comp.TextOf(vi.Variant.Span)}' holds a variant of '{TypeFacts.Display(owner)}', and this is '{TypeFacts.Display(targetType)}'");
        if (TypeFacts.SymbolOf(owner)?.Members.LookupLocal(variant.Name) is not EnumVariantSymbol ev)
            return Report(vi.Span, "LYR-SEM0185", $"'{TypeFacts.Display(owner)}' has no variant '{variant.Name}'");
        _result.BindRef(vi, ev);
        var values = new Expr?[variant.Payload.Length];
        void Set(TypeResult.MetaField field, Expr value, Span span, LyrType given)
        {
            if (values[field.Index] is not null) _de.Report("LYR-SEM0070", Severity.Error, span, $"duplicate field '{field.Name}' in initializer for variant '{variant.Name}'");
            CheckAssignable(value, given, field.Type, span);
            values[field.Index] = value;
        }
        foreach (var item in vi.Fields)
        {
            var rp = item.Info is not null ? RoundVariable(item.Info, scope) : null;
            if (rp is not null && _result.KnownPayloadOf(rp) is { } of && _result.KnownFieldOf(rp) is { } field && of.Index == variant.Index)
            {
                CheckExpr(item.Info!, scope);
                Set(field, item.Value, item.Span, CheckExpr(item.Value, scope, field.Type));
            }
            else if (item.Info is null && variant.Payload.FirstOrDefault(p => p.Name == item.Name) is { } named)
                Set(named, item.Value, item.Span, CheckExpr(item.Value, scope, named.Type));
            else
            {
                CheckExpr(item.Value, scope);
                Report(item.NameSpan, "LYR-SEM0185", $"an item of 'E.[v] {{ … }}' sets a payload field of '{variant.Name}' — by its name, or '[p] = …' with 'p' a round over 'v.payload'");
            }
        }
        foreach (var round in vi.Rounds)
        {
            var iterType = CheckExpr(round.Iterable, scope);
            var element = iterType is ArrayOf arr ? arr.Element : LyrType.Error;
            if (round.Iterable is not ComptimeExpr { Inner: MemberExpr { Member: "payload", Target: IdentifierExpr over } } || RoundVariable(over, scope) != rv)
            {
                CheckPendingInitRound(round, scope, element);
                Report(round.Iterable.Span, "LYR-SEM0185", $"a 'comptime for' in 'E.[v] {{ … }}' walks 'v.payload' — the payload of '{variant.Name}'");
                continue;
            }
            foreach (var field in variant.Payload)
            {
                if (_outerFunction is null || Reparsed(_outerFunction) is not { } outer) break;
                if (Descendants(outer).OfType<StructInitRound>().FirstOrDefault(r => r.Span == round.Span) is not { } fresh) break;
                var roundScope = new SymbolTable(scope);
                var variable = new LocalSymbol(fresh.Variable, element, false, fresh);
                roundScope.TryDeclare(variable);
                _result.BindRef(fresh, variable);
                _result.SetKnownField(variable, field);
                _result.SetKnownPayload(variable, variant);
                _roundOwner[variable] = owner;
                if (fresh.Item.Info is not IdentifierExpr { Name: var named } || named != fresh.Variable)
                {
                    Report(fresh.Item.NameSpan, "LYR-SEM0185", $"the item of this 'comptime for' sets '[{fresh.Variable}]', the round's own field");
                    break;
                }
                CheckExpr(fresh.Item.Info, roundScope);
                using (_de.Within(new DiagnosticNote(round.Span, $"in the round for the payload field '{field.Name}' of '{variant.Name}'")))
                    Set(field, fresh.Item.Value, fresh.Item.Span, CheckExpr(fresh.Item.Value, roundScope, field.Type));
            }
        }
        // an omitted field as for a written initializer (11 §4 rule 8): its
        // default, 'null' for a '?T', or LYR-SEM0106
        var omitted = variant.Payload.Where((field, i) => values[i] is null
            && field.Declaration?.Default is null && field.Type is not Optional).Select(field => field.Name).ToArray();
        if (omitted.Length > 0)
            _de.Report("LYR-SEM0106", Severity.Error, vi.Span, omitted.Length == 1
                ? $"initializer for variant '{variant.Name}' omits field '{omitted[0]}', which has no default"
                : $"initializer for variant '{variant.Name}' omits {omitted.Length} fields with no default: "
                  + string.Join(", ", omitted.Select(m => $"'{m}'")),
                OmittedFieldsRepair(vi.Span, vi.Fields, vi.Rounds.Length, omitted));
        _result.SetVariantInit(vi, (ev, owner, values));
        return owner;
    }

    /// <summary>The type a value-position expression names — <c>Self</c> in a default, a type's
    /// name —, or <c>null</c> where it names no type.</summary>
    private LyrType? TypeOfTypeExpr(Expr e, SymbolTable scope)
    {
        if (e is IdentifierExpr { Name: "Self" } && _selfAs is { } selfAs) return selfAs.Type;
        if (e is IdentifierExpr id && scope.Lookup(id.Name) is TypeSymbol { Generics.Length: 0 } ts) return new NamedRef(ts);
        return null;
    }

    /// <summary><c>E.[v](…)</c>: the variant's constructor, called — checked as the call it stands
    /// for, <c>E.Name(…)</c>, which the lowering takes. <c>e.[m](…)</c> and <c>T.[m](…)</c> (11 §4
    /// rule 4): the member the round's <c>m</c> names, called — checked as
    /// <c>e.name(…)</c> and <c>T.name(…)</c>, among overloads the arguments choose.</summary>
    private LyrType CheckVariantCallByInfo(CallExpr call, FieldByInfoExpr callee, SymbolTable scope, LyrType? expected)
    {
        CheckExpr(callee.Info, scope);
        var rv = RoundVariable(callee.Info, scope);
        if (rv is not null && _metaPending.Contains(rv))
        {
            foreach (var a in call.Arguments) CheckExpr(a, scope);
            return LyrType.Error;
        }
        if (rv is not null && _result.KnownMemberOf(rv) is { } called)
        {
            var owner = _roundOwner[rv];
            var named = TypeOfTypeExpr(callee.Target, scope);
            var target = named ?? CheckExpr(callee.Target, scope);
            if (!target.IsError && !LyrType.Equal(target, owner))
            {
                foreach (var a in call.Arguments) CheckExpr(a, scope);
                return Report(callee.Target.Span, "LYR-SEM0185",
                    $"'{_comp.TextOf(callee.Info.Span)}' holds a member of '{TypeFacts.Display(owner)}', and this is '{TypeFacts.Display(target)}'");
            }
            var memberCall = new MemberExpr(callee.Target, called.Name, false, callee.Span) { MemberSpan = callee.Info.Span };
            var byName = call with { Callee = memberCall };
            var saved = _typedTarget;
            if (named is null) _typedTarget = callee.Target;
            LyrType result;
            try { result = CheckExpr(byName, scope, expected); }
            finally { _typedTarget = saved; }
            _result.SetRewrite(call, byName);
            return result;
        }
        if (rv is null || _result.KnownVariantOf(rv) is not { } variant)
        {
            foreach (var a in call.Arguments) CheckExpr(a, scope);
            return Report(callee.Span, "LYR-SEM0185", _result.TypeOf(callee.Info) is NamedRef { Symbol.Name: "MemberInfo" }
                ? "'e.[m](…)' calls the member that the variable of a 'comptime for' over 'std.meta.members' names " + RoundsMessage
                : "'E.[v](…)' builds the variant that the variable of a 'comptime for' over 'std.meta.variants' names " + RoundsMessage);
        }
        var member = new MemberExpr(callee.Target, variant.Name, false, callee.Span) { MemberSpan = callee.Info.Span };
        var rewritten = new CallExpr(member, call.Arguments, call.Span, call.TypeArguments) { ArgumentNames = call.ArgumentNames };
        var type = CheckExpr(rewritten, scope, expected);
        if (!type.IsError && !LyrType.Equal(type, _roundOwner[rv]))
            return Report(callee.Target.Span, "LYR-SEM0185", $"'{_comp.TextOf(callee.Info.Span)}' holds a variant of '{TypeFacts.Display(_roundOwner[rv])}', and this is '{TypeFacts.Display(type)}'");
        _result.SetFieldMember(callee, member);
        _result.SetRewrite(call, rewritten);
        return type;
    }

    /// <summary>The fields of a struct or a class that <paramref name="from"/> may name,
    /// in declaration order, of the instance's types; none of any other type.</summary>
    private TypeResult.MetaField[] MetaFieldsOf(LyrType type, ModuleSymbol? from)
    {
        if (TypeFacts.SymbolOf(type) is not { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class } ts) return [];
        var declared = ts.Declaration switch
        {
            StructDecl s => s.Members.OfType<FieldDecl>(),
            ClassDecl c => c.Members.OfType<FieldDecl>(),
            _ => [],
        };
        var subst = type is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        var fields = new List<TypeResult.MetaField>();
        foreach (var written in declared)
        {
            if (ts.Members.LookupLocal(written.Name) is not FieldSymbol symbol) continue;
            if (from is not null && !_comp.Visible(symbol, from)) continue;
            var fieldType = FieldType(symbol);
            fields.Add(new(written.Name, type is GenericInstance ? Substitute(fieldType, subst) : fieldType,
                fields.Count, symbol.Visibility, written.IsVar, symbol));
        }
        return [.. fields];
    }

    /// <summary>The functions of a type's own body that <paramref name="from"/> may name, in
    /// declaration order.</summary>
    private TypeResult.MetaMember[] MetaMembersOf(LyrType type, ModuleSymbol? from)
    {
        if (TypeFacts.SymbolOf(type) is not { } ts) return [];
        // the functions, the constants and the associated types of its own body, in the order
        // written
        IEnumerable<Decl> own = ts.Declaration switch
        {
            StructDecl s => s.Members.Where(m => m is FunctionDecl or StaticBindingDecl or AssociatedTypeDecl),
            ClassDecl c => c.Members.Where(m => m is FunctionDecl or StaticBindingDecl or AssociatedTypeDecl),
            EnumDecl e => [.. e.Methods, .. e.Statics, .. e.Types],
            InterfaceDecl i => [.. i.Members, .. i.Statics, .. i.Types],
            _ => [],
        };
        var subst = type is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        var members = new List<TypeResult.MetaMember>();
        foreach (var decl in own.OrderBy(d => d.Span.Start))
        {
            switch (decl)
            {
                case FunctionDecl fn:
                {
                    if (ts.Members.FunctionFor(fn.Name, fn) is not { } symbol) continue;
                    if (from is not null && !_comp.Visible(symbol, from)) continue;
                    var signature = FnTypeOf(symbol);
                    var parameters = fn.Parameters.Select((p, i) => new TypeResult.MetaParam(p.Name,
                        i < signature.Parameters.Length ? (type is GenericInstance ? Substitute(signature.Parameters[i], subst) : signature.Parameters[i]) : LyrType.Error,
                        i, p)).ToArray();
                    members.Add(new(fn.Name, symbol.Visibility, fn.IsStatic, fn.IsMut) { Declaration = fn, Parameters = parameters });
                    break;
                }
                case StaticBindingDecl constant:
                {
                    var symbol = ts.Members.LookupLocal(constant.Name);
                    if (symbol is not null && from is not null && !_comp.Visible(symbol, from)) continue;
                    var word = symbol is GlobalSymbol global ? global.Visibility : Visibility.Public;
                    members.Add(new(constant.Name, word, true, false) { Declaration = constant, Kind = "Constant" });
                    break;
                }
                case AssociatedTypeDecl associated:
                    members.Add(new(associated.Name, Visibility.Public, true, false) { Declaration = associated, Kind = "AssociatedType" });
                    break;
            }
        }
        return [.. members];
    }

    /// <summary>The variants of an enum, in declaration order, their payloads' fields — a
    /// positional one named by its position.</summary>
    private TypeResult.MetaVariant[] MetaVariantsOf(LyrType type)
    {
        if (TypeFacts.SymbolOf(type) is not { Kind: TypeSymbolKind.Enum, Declaration: EnumDecl e } ts) return [];
        var subst = type is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        LyrType Of(TypeNode written) =>
            type is GenericInstance ? Substitute(ResolveType(written, ts.Members), subst) : ResolveType(written, ts.Members);
        // C's integer for a variant of an enum with '@Layout', its index for any other
        var values = LayoutOf(ts) is not null ? LayoutValues(e) : null;
        return [.. e.Variants.Select((v, i) => new TypeResult.MetaVariant(v.Name, i, v.StructFields is { } named
            ? [.. named.Select((f, j) => new TypeResult.MetaField(f.Name, Of(f.Type), j, Visibility.Public, false, null) { Declaration = f })]
            : [.. (v.TupleFields ?? []).Select((t, j) => new TypeResult.MetaField(
                j.ToString(System.Globalization.CultureInfo.InvariantCulture), Of(t), j, Visibility.Public, false, null))])
        {
            Attributes = v.Attributes,
            Value = values?[i] is { } value ? AsInt64(value) : i,
        })];
    }

    /// <summary>A variant's integer as Lyric's <c>int</c> holds it: one past <c>int</c>'s range, a
    /// <c>uint</c> enum's, by its bits.</summary>
    internal static long AsInt64(BigInteger value) => value > long.MaxValue ? unchecked((long)(ulong)value) : (long)value;

    /// <summary>The interfaces a type conforms to — its list's, its blocks', their parents —, in
    /// the order the modules declare them.</summary>
    private TypeSymbol[] MetaConformancesOf(LyrType type)
    {
        var found = new List<TypeSymbol>();
        foreach (var module in _comp.Modules)
            foreach (var decl in _comp.AstOf(module).Declarations)
                if (decl is InterfaceDecl { Generics.Length: 0 } written
                    && module.Members.LookupLocal(written.Name) is TypeSymbol { Kind: TypeSymbolKind.Interface } iface
                    && SatisfiesAt(type, iface))
                    found.Add(iface);
        return [.. found];
    }

    /// <summary>Every callee a call names: an 'inline fn' is called, never a value.</summary>
    private readonly HashSet<Expr> _callees = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// What an <c>inline fn</c> asks, once every body is checked:
    /// <list type="bullet">
    /// <item>its function parameters are called — or passed on to another <c>inline fn</c>'s —, never
    /// kept, returned or captured: they are set in place (<c>LYR-SEM0181</c>);</item>
    /// <item>it does not reach itself through calls of <c>inline fn</c>s: the setting in place would
    /// not end (<c>LYR-SEM0182</c>);</item>
    /// <item>it is no value: nothing is there to point at (<c>LYR-SEM0183</c>).</item>
    /// </list>
    /// </summary>
    private void CheckInlineFunctions()
    {
        foreach (var (node, symbol) in _result.OwnReferences)
            if (symbol is FunctionSymbol { Declaration: FunctionDecl { IsInline: true } } called && node is Expr used
                && !_callees.Contains(used))
                _de.Report("LYR-SEM0183", Severity.Error, used.Span,
                    $"'{called.Name}' is an inline function: it is called, and set in place there — it is no value");
        var inlines = new List<FunctionDecl>();
        foreach (var module in _comp.Modules)
        {
            if (_comp.IsCached(module)) continue;
            foreach (var decl in _comp.AstOf(module).Declarations)
            {
                IEnumerable<FunctionDecl> fns = decl switch
                {
                    FunctionDecl f => new[] { f },
                    StructDecl s => s.Members.OfType<FunctionDecl>(),
                    ClassDecl c => c.Members.OfType<FunctionDecl>(),
                    EnumDecl e => e.Methods,
                    ExtendDecl x => x.Methods,
                    InterfaceDecl i => i.Members,
                    _ => [],
                };
                // what an expansion does not take: no body, a member called through a
                // table, a receiver or parameter that is the caller's place, a body that yields
                foreach (var fn in fns.Where(fn => fn.IsInline))
                {
                    string? why = decl is InterfaceDecl ? "an interface's member is called through its conformer's table"
                        : fn.Body is null ? "it has no body to set in place"
                        : fn.IsMut ? "its receiver would be the caller's place, which a body set in place does not hold"
                        : fn.Parameters.FirstOrDefault(p => p.IsPlace) is { } place
                            ? $"'{place.Name}' takes a place, which a body set in place does not hold"
                        : CoroutineShape.YieldsIn(fn.Body) ? "its body yields: a coroutine's body runs where it is pulled, not where it is called"
                        : null;
                    if (why is null) inlines.Add(fn);
                    else _de.Report("LYR-SEM0184", Severity.Error, fn.NameSpan, $"'{fn.Name}' cannot be inline — {why}");
                }
            }
        }
        if (inlines.Count == 0) return;

        static FunctionDecl? InlineOf(Symbol? symbol) =>
            symbol is FunctionSymbol { Declaration: FunctionDecl { IsInline: true } inline } ? inline : null;
        var edges = new Dictionary<FunctionDecl, List<(FunctionDecl To, CallExpr At)>>(ReferenceEqualityComparer.Instance);
        foreach (var fn in inlines)
        {
            var lambdas = new HashSet<Symbol>(ReferenceEqualityComparer.Instance);
            foreach (var p in fn.Parameters)
                if (_result.RefOf(p) is ParameterSymbol { Type: FnType } held) lambdas.Add(held);
            var calls = edges[fn] = new();
            void Walk(Node node, Node? parent)
            {
                if (node is CallExpr call && InlineOf(TargetSymbol(call.Callee)) is { } next) calls.Add((next, call));
                if (node is IdentifierExpr id && _result.RefOf(id) is ParameterSymbol p && lambdas.Contains(p)
                    && !(parent is CallExpr c && ReferenceEquals(c.Callee, id))
                    && !(parent is CallExpr passed && InlineOf(TargetSymbol(passed.Callee)) is not null))
                    _de.Report("LYR-SEM0181", Severity.Error, id.Span,
                        $"'{id.Name}' is set in place at every call of '{fn.Name}' — it is called here, not kept, returned or captured");
                foreach (var child in AstChildren.Of(node)) Walk(child, node);
            }
            Walk(fn.Body!, fn);
        }

        // a cycle through calls of inline functions, reported at the call that closes it
        var state = new Dictionary<FunctionDecl, int>(ReferenceEqualityComparer.Instance);
        void Visit(FunctionDecl from)
        {
            state[from] = 1;
            foreach (var (to, at) in edges.GetValueOrDefault(from) ?? [])
            {
                if (state.GetValueOrDefault(to) == 1)
                    _de.Report("LYR-SEM0182", Severity.Error, at.Span,
                        $"'{to.Name}' is an inline function this call reaches again — it would be set in place without end");
                else if (state.GetValueOrDefault(to) == 0) Visit(to);
            }
            state[from] = 2;
        }
        foreach (var fn in inlines)
            if (state.GetValueOrDefault(fn) == 0) Visit(fn);
    }

    /// <summary>
    /// The body of a generator lambda. Its yields give the coroutine's <c>Y</c> and its
    /// returns <c>R</c>: checked against a context that says <c>Coroutine&lt;Y, R&gt;</c>; inferred
    /// from the body where none does, or where the context's coroutine still names a type parameter
    /// — <c>sequence&lt;T&gt;</c>'s argument — which the body then binds. What the body throws belongs
    /// to the coroutine's pulls: the set the lambda writes, the context's, or what escapes the body,
    /// but for the <c>Cancelled</c> its own yields throw at close.
    /// </summary>
    private CoroutineOf CheckGeneratorLambda(LambdaExpr lam, Block body, SymbolTable scope, SymbolTable outer, LyrType? contextRet)
    {
        var known = contextRet is CoroutineOf c && !ContainsTypeParam(c) ? c : null;
        var savedYieldInference = _yieldInference;
        var savedTail = _tailExpected;
        var yields = known is null ? new List<LyrType>() : null;
        var returns = known is null ? new List<LyrType>() : null;
        _yieldInference = yields;
        _returnInference = returns;
        _currentYield = known?.Yield ?? LyrType.Error; // the yields of this body are its own
        _currentReturn = known is not null ? known : LyrType.Error;
        _tailExpected = known is not null && !TypeFacts.IsVoid(known.Result) ? known.Result : null;
        CheckBlock(body, scope);
        _yieldInference = savedYieldInference;
        _tailExpected = savedTail;

        LyrType yielded, result;
        if (known is not null)
        {
            (yielded, result) = (known.Yield, known.Result);
            if (body.Tail is { } tail && !TypeFacts.IsVoid(result))
                CheckAssignable(tail.Expr, _result.TypeOf(tail.Expr), result, tail.Span);
        }
        else
        {
            yielded = UnifyArms(yields!, lam.Span, "the yields of this generator lambda");
            if (body.Tail is { } tail) returns!.Add(_result.TypeOf(tail.Expr));
            result = returns!.Count == 0 ? LyrType.Void : UnifyArms(returns, lam.Span, "the returns of this generator lambda");
        }
        if (!TypeFacts.IsVoid(result) && !result.IsError && body.Tail is null && !Flow.AlwaysReturns(body, _result))
            _de.Report("LYR-SEM0046", Severity.Error, lam.Span,
                $"a generator lambda whose result is '{TypeFacts.Display(result)}' must return it on every path that ends its body");

        LyrType[] thrown;
        if (lam.Throws is { } written)
            thrown = ResolveThrownSet(written, outer);
        else if (contextRet is CoroutineOf { Throws.Length: > 0 } expected && !expected.Throws.Any(ContainsTypeParam))
            thrown = expected.Throws;
        else
            thrown = EscapingOf(body).Where(t => CancelledType is not { } cancelled || !LyrType.Equal(t, cancelled)).ToArray();
        return new CoroutineOf(yielded) { Result = result, Throws = thrown };
    }

    /// <summary>What a lambda's body lets escape: the exception analysis's own walk, run
    /// muted, as for a clause without a type (<see cref="Reaching"/>) — one notion of a site.</summary>
    private LyrType[] EscapingOf(Node body)
    {
        using (_de.Mute())
            return new ExceptionAnalyzer(_comp, _result, _de, ThrownCoveredBy, ErrorRoot, CancelledType).Escaping(body, _currentModule);
    }

    // Does the block return a VALUE on any path (`return expr;`)? Wherever the 'return' stands —
    // the walk is AstChildren's, total over the node types, so the arm of a 'match' expression or
    // a clause of a 'try' expression is not passed by — but NOT in a nested lambda, whose returns
    // belong to it. For the void default: only valueless block lambdas without context may
    // become void.
    private static bool HasValueReturn(Node node) => node switch
    {
        ReturnStmt r => r.Value is not null,
        LambdaExpr => false,
        _ => AstChildren.Of(node).Any(HasValueReturn),
    };

    private HashSet<Node> SubtreeNodes(Node root)
    {
        var nodes = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        void Visit(Node n)
        {
            if (!nodes.Add(n)) return;
            foreach (var child in AstChildren.Of(n)) Visit(child);
            if (n is ForInStmt fo && _result.MetaRoundsOf(fo) is { } rounds)
                foreach (var r in rounds) Visit(r.Body);
        }
        Visit(root);
        return nodes;
    }

    private static bool ContainsTypeParam(LyrType t) => t switch
    {
        TypeParamType => true,
        AssocOf a => ContainsTypeParam(a.Base),
        Optional o => ContainsTypeParam(o.Inner),
        ArrayOf a => ContainsTypeParam(a.Element),
        SliceOf s => ContainsTypeParam(s.Element),
        InlineArrayOf ia => ContainsTypeParam(ia.Element),
        TupleOf tu => tu.Elements.Any(ContainsTypeParam),
        FnType f => ContainsTypeParam(f.Return) || f.Parameters.Any(ContainsTypeParam) || f.Throws.Any(ContainsTypeParam),
        GenericInstance gi => gi.Arguments.Any(ContainsTypeParam),
        RangeOf r => ContainsTypeParam(r.Element),
        CoroutineOf c => ContainsTypeParam(c.Yield) || ContainsTypeParam(c.Result),
        ThrownSet set => set.Members.Any(ContainsTypeParam),
        _ => false
    };

    // Implicit captures: every referenced local and parameter whose declaration lies OUTSIDE the
    // lambda, plus the use of 'this'. A side table for closure lifting.
    private void RecordCaptures(LambdaExpr lam)
    {
        var captured = new List<Symbol>();
        var seen = new HashSet<Symbol>(ReferenceEqualityComparer.Instance);
        var capturesThis = false;

        void WalkNode(Node? node)
        {
            switch (node)
            {
                case null: return;
                case ThisExpr: capturesThis = true; return;
                case IdentifierExpr id:
                    if (_result.RefOf(id) is { } sym && sym is LocalSymbol or ParameterSymbol
                        && !DeclaredInside(sym) && seen.Add(sym))
                    {
                        // A place is the call's, and ends with it (03 §2.3a): nothing outlives the
                        // call to hold it.
                        if (sym is ParameterSymbol { IsPlace: true })
                            _de.Report("LYR-SEM0158", Severity.Error, id.Span,
                                $"'{id.Name}' is a place parameter, and no lambda captures one — the place is the call's "
                                + "and ends with it; read it into a local first");
                        else captured.Add(sym);
                    }
                    return;
                case LambdaExpr inner: // nested: the span test sorts out inner declarations
                    WalkNode(inner.Body);
                    return;
                case Block b: foreach (var s in b.Statements) WalkNode(s); return;
                case BindingStmt bd: WalkNode(bd.Initializer); WalkNode(bd.Cleanup); return;
                case DestructuringStmt ds: WalkNode(ds.Initializer); return;
                case LetPatternStmt lp: WalkNode(lp.Initializer); WalkNode(lp.Else); return;
                case LetCondExpr lc: WalkNode(lc.Initializer); return;
                case IfStmt f: WalkNode(f.Condition); WalkNode(f.Then); WalkNode(f.Else); return;
                case WhileStmt w: WalkNode(w.Condition); WalkNode(w.Body); return;
                case DoWhileStmt d: WalkNode(d.Body); WalkNode(d.Condition); return;
                case ForInStmt fo: WalkNode(fo.Iterable); WalkNode(fo.Body); return;
                case ReturnStmt r: WalkNode(r.Value); return;
                case BreakStmt br: WalkNode(br.Value); return;
                case YieldStmt y: WalkNode(y.Value); return;
                case ThrowStmt t: WalkNode(t.Value); return;
                case DeferStmt de: WalkNode(de.Body); return;
                case ExprStmt es: WalkNode(es.Expr); return;
                case TryStmt tr:
                    WalkNode(tr.Body);
                    foreach (var c in tr.Catches) WalkNode(c.Body);
                    return;
                case MatchStmt m:
                    WalkNode(m.Scrutinee);
                    foreach (var arm in m.Arms) { WalkNode(arm.Guard); WalkNode(arm.Body); }
                    return;
                case MatchExpr ma:
                    WalkNode(ma.Scrutinee);
                    foreach (var arm in ma.Arms) { WalkNode(arm.Guard); WalkNode(arm.Body); }
                    return;
                case UnaryExpr u: WalkNode(u.Operand); return;
                case PostfixExpr p: WalkNode(p.Operand); return;
                case BinaryExpr b2: WalkNode(b2.Left); WalkNode(b2.Right); return;
                case AssignExpr a: WalkNode(a.Target); WalkNode(a.Value); return;
                case RangeExpr r2: WalkNode(r2.Low); WalkNode(r2.High); return;
                case CastExpr c2: WalkNode(c2.Operand); return;
                case TypeTestExpr tt2: WalkNode(tt2.Operand); return;
                case CallExpr call: WalkNode(call.Callee); foreach (var a in call.Arguments) WalkNode(a); return;
                case IndexExpr ix: WalkNode(ix.Target); WalkNode(ix.Index); return;
                case FieldByInfoExpr byInfo: WalkNode(byInfo.Target); WalkNode(byInfo.Info); return;
                case PayloadByInfoExpr pb: WalkNode(pb.Target); WalkNode(pb.Variant); WalkNode(pb.Field); return;
                case ComptimeIfExpr cif: WalkNode(cif.Condition); WalkNode(cif.Then); WalkNode(cif.Else); return;
                case VariantInitExpr vi:
                    WalkNode(vi.Target); WalkNode(vi.Variant);
                    foreach (var f in vi.Fields) WalkNode(f.Value);
                    foreach (var r in vi.Rounds) WalkNode(r.Item.Value);
                    return;
                case MemberExpr mem: WalkNode(mem.Target); return;
                case ComptimeExpr ct: WalkNode(ct.Inner); return;
                case ThrowExpr te: WalkNode(te.Value); return;
                case TryExpr tr: WalkNode(tr.Value); foreach (var c in tr.Catches) WalkNode(c.Body); return;
                case TailExprStmt tail: WalkNode(tail.Expr); return;
                case ArrayLitExpr arr: foreach (var e in arr.Elements) WalkNode(e); return;
                case TupleLitExpr tu: foreach (var e in tu.Elements) WalkNode(e); return;
                case StructInitExpr si:
                    foreach (var f in si.Fields) WalkNode(f.Value);
                    foreach (var r in si.Rounds) WalkNode(r.Item.Value);
                    return;
                case WithExpr w: WalkNode(w.Target); foreach (var f in w.Fields) WalkNode(f.Value); return;
                case InterpolatedStringExpr fs:
                    foreach (var seg in fs.Segments) if (seg is InterpHole h) WalkNode(h.Expr);
                    return;
                case IfExpr iff: WalkNode(iff.Condition); WalkNode(iff.Then); WalkNode(iff.Else); return;
                case LoopExpr lp: WalkNode(lp.Body); return;
                // Every other node, through what AstChildren knows of it: the list above has
                // no case for a view's range, and a local read only in 'xs[lo..]' was no capture
                // — the lowering then met a name it had no slot for.
                default:
                    foreach (var child in AstChildren.Of(node)) WalkNode(child);
                    return;
            }
        }

        var declaredInside = SubtreeNodes(lam);
        bool DeclaredInside(Symbol sym) => sym.Declaration is { } d && declaredInside.Contains(d);

        WalkNode(lam.Body);
        if (captured.Count > 0 || capturesThis)
            _result.SetCaptures(lam, captured, capturesThis);

        // Captured 'var' bindings are shared rather than copied, so they need a cell. Conservatively:
        // what counts is not WHETHER the closure writes, but that it could.
        // A local 'fn' its own body captures too: the closure stands before the binding
        // holds it, so the binding holds a cell the closure reads.
        foreach (var symbol in captured)
            if (symbol is LocalSymbol { IsMutable: true } or LocalSymbol { Declaration: BindingStmt { LocalFunction: true } })
                _result.MarkBoxed(symbol);
    }

    // --- arithmetic, assignability, literal fit ---

    /// <summary>
    /// Brings two numeric operands to one type; an untyped literal adapts to the other.
    /// </summary>
    /// <remarks>
    /// <para>The adaptation is RECORDED here, not only checked. With <c>LiteralAdaptsTo</c> alone the
    /// sema accepts <c>a + 1</c> with <c>a: int8</c> but still notes <c>int</c> for the <c>1</c>, and
    /// the lowering puts a <c>const i64</c> next to an i8 operand — a compiler crash in the IR
    /// verifier with "operand types differ".</para>
    /// <para><see cref="AdaptLiteralType"/> describes the same error for the assignment path.</para>
    /// </remarks>
    private LyrType? UnifyNumeric(Expr le, LyrType l, Expr re, LyrType r)
    {
        if (LyrType.Equal(l, r) && TypeFacts.IsNumeric(l)) return l;

        if (TypeFacts.IsNumeric(l) && l is PrimitiveType pl && LiteralAdaptsTo(re, pl))
        {
            AdaptLiteralType(re, pl);   // r adapts to l
            return l;
        }

        if (TypeFacts.IsNumeric(r) && r is PrimitiveType pr && LiteralAdaptsTo(le, pr))
        {
            AdaptLiteralType(le, pr);   // l adapts to r
            return r;
        }

        return null;
    }

    /// <summary>A binding with a written type, <c>let x: int = "three"</c>: in Lyric 5 the mismatch
    /// is the initializer's, and the written type carries the label — "expected 'int' here".</summary>
    private void CheckBindingAssignable(Expr initializer, LyrType from, LyrType to, Span statement, TypeNode? written)
    {
        if (written is null) { CheckAssignable(initializer, from, to, statement); return; }
        _expectedAt = written.Span;
        try { CheckAssignable(initializer, from, to, initializer.Span); }
        finally { _expectedAt = null; }
    }

    /// <summary>Where the type a mismatch is measured against is written, while a binding is checked.</summary>
    private Span? _expectedAt;

    private void CheckAssignable(Expr expr, LyrType from, LyrType to, Span span,
        string? paramName = null, Span? paramSpan = null)
    {
        // An optional of an interface made here is made the way the interface is, the value
        // lifted and then wrapped: '?Greeter' from a 'Cat' asks what 'Greeter' from a 'Cat'
        // asks. 'null' makes no value of it, and an optional source is not wrapped here — '?Dog'
        // to '?Walker' is no conversion at all.
        var liftedTo = to;
        while (liftedTo is Optional { Inner: var inner } && from is not (NullType or Optional))
            liftedTo = inner;
        // A value of an interface arises here: an interface a table cannot serve — a
        // member naming 'Self' beyond the receiver, a static, a generic one — is a constraint
        // and no type for a value; said where the value would come to be.
        if (TypeFacts.KindOf(liftedTo) == TypeSymbolKind.Interface && !LyrType.Equal(from, liftedTo) && !from.IsError
            && TypeFacts.SymbolOf(liftedTo) is { } boxedInto && !ValueUsable(boxedInto, out var why, liftedTo))
        {
            _de.Report("LYR-SEM0126", Severity.Error, span,
                $"'{boxedInto.Name}' is usable as a constraint only, not as the type of a value — {why}; "
                + $"write 'fn f<T :: [{boxedInto.Name}]>(…)'");
            return;
        }
        // A value of an interface through a shape's block or a blanket conformance (05 §13
        // rules 6, 8) is made — the shape in a box, the type with the block's row.
        if (AdaptEmptyArray(expr, to)) return;

        // An error INSIDE one of the types means the cause is already reported, by the poison rule.
        // Testing only whether the type ITSELF is an ErrorType lets a 'fn(int) -> <error>' through and
        // produces "cannot assign 'fn(int) -> <error>' to 'fn(int) -> U'", which says nothing to the
        // reader and buries the actual message next to it.
        if (ContainsError(from) || ContainsError(to)) return;

        if (!IsAssignable(expr, from, to))
        {
            var fromText = TypeFacts.Display(from);
            var toText = TypeFacts.Display(to);
            // "cannot assign 'T' to 'T'" explains nothing. When the DISPLAY collides the types
            // differ by identity: two declarations sharing a name, or a generic reaching
            // itself at a larger type — which monomorphization refuses (§8.1).
            var hint = fromText == toText
                ? " — two different types share this name (declared in different scopes, or a "
                  + "generic call instantiating itself at a larger type, which cannot be "
                  + "monomorphized)"
                : FixationMismatch(from, to) is { } differs ? $" — {differs}"
                : to is FnType { IsC: true } && from is FnType { IsC: false }
                    ? " — C calls a function by its address alone: a function by its name, or a lambda that captures "
                      + "nothing and throws nothing, of the same signature"
                : "";
            var notes = ConversionHelp(expr, from, to, fromText, toText);
            var labels = paramSpan is { File.IsValid: true } ps && paramName is not null
                ? new[] { new LabeledSpan(ps, $"parameter '{paramName}' expects '{toText}' here") }
                : _expectedAt is { File.IsValid: true } at
                    ? new[] { new LabeledSpan(at, $"expected '{toText}' here") }
                    : null;
            _de.Report(new Diagnostic("LYR-SEM0001", Severity.Error, span, $"cannot assign '{fromText}' to '{toText}'{hint}", notes)
            {
                PrimaryLabel = paramName is not null ? $"expected '{toText}' for parameter '{paramName}'" : null,
                Labels = labels,
            });
            return;
        }

        AdaptLiteralType(expr, to);
    }

    private DiagnosticNote[] ConversionHelp(Expr expr, LyrType from, LyrType to, string fromText, string toText)
    {
        if (from is Optional { Inner: var inner } && (LyrType.Equal(inner, to) || IsAssignable(expr, inner, to)))
            return [DiagnosticNote.Help($"unwrap '{fromText}' with '?? <default>' or narrow with 'if (let v = ...)'")];
        if (to is PrimitiveType { Kind: PrimitiveKind.String })
        {
            if (from is PrimitiveType { Kind: not (PrimitiveKind.String or PrimitiveKind.Void) })
                return [DiagnosticNote.Help($"convert '{fromText}' to 'string' with '.show()' or string interpolation 'f\"{{...}}\"'")];
            if (from is StringViewType)
                return [DiagnosticNote.Help("convert 'StringView' to 'string' with '.toString()'")];
        }
        if ((from is SliceOf sl && to is ArrayOf ar && LyrType.Equal(sl.Element, ar.Element))
            || (from is InlineArrayOf ia && to is ArrayOf iar && LyrType.Equal(ia.Element, iar.Element)))
            return [DiagnosticNote.Help("copy into a heap array with '.toArray()'")];
        if (TypeFacts.IsNumeric(from) && TypeFacts.IsNumeric(to))
            return [DiagnosticNote.Help($"cast explicitly with 'as {toText}'")];
        return [];
    }

    /// <summary>
    /// An untyped literal IS of the target type; it is not converted to it. The side table therefore
    /// has to say so as well, or every later stage takes `let x: int8 = 5` for an `int`.
    /// </summary>
    /// <remarks>Without this step the sema checks the literal fit correctly but keeps noting the
    /// default type; the lowering then produces a `const i64` and pushes it into an i8 slot.</remarks>
    private void AdaptLiteralType(Expr expr, LyrType to)
    {
        while (to is Optional optional) to = optional.Inner; // T to ?T: the literal takes T

        if (to is not PrimitiveType target || !LiteralAdaptsTo(expr, target)) return;

        void RetypePureTree(Expr node)
        {
            _result.SetType(node, target);
            if (node is UnaryExpr { Operator: UnaryOp.Neg } negated)
                RetypePureTree(negated.Operand);
            else if (node is BinaryExpr b)
            {
                RetypePureTree(b.Left);
                RetypePureTree(b.Right);
            }
        }

        if (TryEvalPureInt(expr, out var intVal))
        {
            RetypePureTree(expr);
            if (expr is BinaryExpr || expr is UnaryExpr { Operator: UnaryOp.Neg, Operand: not IntLiteralExpr })
            {
                if (TypeFacts.IsFloat(target))
                    _result.SetAdaptedFloatConstant(expr, (double)intVal);
                else
                {
                    var bits = (ulong)(intVal & new BigInteger(ulong.MaxValue));
                    var mask = target.Kind switch
                    {
                        PrimitiveKind.Int8 or PrimitiveKind.Uint8 => 0xFFUL,
                        PrimitiveKind.Int16 or PrimitiveKind.Uint16 => 0xFFFFUL,
                        PrimitiveKind.Int32 or PrimitiveKind.Uint32 => 0xFFFFFFFFUL,
                        _ => ulong.MaxValue,
                    };
                    _result.SetAdaptedIntConstant(expr, bits & mask);
                }
            }
            return;
        }

        if (HasPureFloatLiteral(expr) && TryEvalPureFloat(expr, out var floatVal))
        {
            RetypePureTree(expr);
            if (expr is BinaryExpr || expr is UnaryExpr { Operator: UnaryOp.Neg, Operand: not FloatLiteralExpr })
                _result.SetAdaptedFloatConstant(expr, floatVal);
            return;
        }

        _result.SetType(expr, target);
        // '-5' is UnaryExpr(Neg, IntLiteral 5); both nodes carry the adapted type.
        if (expr is UnaryExpr { Operator: UnaryOp.Neg } negated)
            _result.SetType(negated.Operand, target);
        // A shift of a literal (03 §1.6 rule 2): the type is its left operand's, and a literal
        // count follows it where it fits, as ShiftOf has it.
        if (expr is BinaryExpr { Operator: BinaryOp.Shl or BinaryOp.Shr } shift)
        {
            AdaptLiteralType(shift.Left, target);
            if (LiteralAdaptsTo(shift.Right, target)) AdaptLiteralType(shift.Right, target);
        }
    }

    /// <summary>
    /// A value type must not contain itself, not even indirectly.
    ///
    /// <para>A struct holds its fields BY SIZE and an enum its payloads, so a value
    /// type that contains itself would be infinitely large. Rust reports "recursive type has
    /// infinite size", C# reports CS0523. For a reference, <c>class Node { next: Node }</c> is
    /// fine: a field holds one machine word.</para>
    ///
    /// <para>What holds a value by size: a field of a struct, a payload of an enum variant, and
    /// through them an optional (<c>?Node</c> is the node and a flag) and a tuple. What breaks
    /// the chain is a reference: a class — <c>Box&lt;T&gt;</c> of <c>std.core</c> is the one made
    /// for it — or an array. Lyric 4 checked structs only and looked through no optional: its
    /// values were heap objects, and <c>enum Tree { Node(Tree, Tree) }</c> ran.</para>
    ///
    /// <para>Without this check the type table would loop forever: a class terminates through
    /// its pre-assigned id, but a value type needs its layout complete before it is finished.</para>
    /// </summary>
    private void CheckValueTypeIsFinite(Decl decl, string name, string kind, ModuleSymbol module)
    {
        if (module.Members.LookupLocal(name) is not TypeSymbol self) return;

        // The path is carried along so the message can name the cycle rather than only its existence:
        // for 'A contains B contains A' that is the whole difference.
        var path = new List<string> { name };
        if (FindValueCycle(self, self, new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance), path))
            _de.Report("LYR-SEM0056", Severity.Error, decl.Span,
                $"{kind} '{name}' contains itself ({string.Join(" -> ", path)}) and would have "
                + "infinite size — a value type cannot hold itself; put the recursive part behind "
                + "a class, such as 'Box<T>' of std.core");
    }

    private bool FindValueCycle(TypeSymbol root, TypeSymbol current,
        HashSet<TypeSymbol> visited, List<string> path)
    {
        if (!visited.Add(current)) return false;

        foreach (var held in HeldByValue(current.Declaration))
        {
            var bound = _binding.Resolve(held);
            if (bound is ImportBindingSymbol import) bound = import.Target;
            if (bound is not TypeSymbol { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Enum } nested) continue;

            path.Add(nested.Name);
            if (ReferenceEquals(nested, root) || FindValueCycle(root, nested, visited, path))
                return true;
            path.RemoveAt(path.Count - 1);
        }

        return false;
    }

    /// <summary>The named types a struct or an enum holds by value: its fields or payloads,
    /// looked through an optional and a tuple. An array and a function type are references and
    /// end the walk; so does a class, which the caller sees by its kind.</summary>
    private static IEnumerable<NamedType> HeldByValue(Node? declaration)
    {
        IEnumerable<TypeNode> written = declaration switch
        {
            StructDecl s => s.Members.OfType<FieldDecl>().Select(f => f.Type),
            EnumDecl e => e.Variants.SelectMany(v =>
                (v.TupleFields ?? []).Concat((v.StructFields ?? []).Select(f => f.Type))),
            _ => [],
        };

        static IEnumerable<NamedType> Inside(TypeNode type) => type switch
        {
            NamedType named => [named],
            NullableType optional => Inside(optional.Inner),
            TupleType tuple => tuple.Elements.SelectMany(Inside),
            ArrayType { Length: not null } inline => Inside(inline.Element), // T[N] holds by value
            _ => [],
        };

        return written.SelectMany(Inside);
    }

    /// <param name="coercionSite">Whether the position is a coercion site — an assignment, an
    /// argument, a return, an initializer — where an unsuffixed literal takes the target's type
    /// (§3.1; the caller records the adaptation afterwards) and an integer widens losslessly
    /// (the lowering converts). False where the answer only decides a type
    /// and nothing writes it back — an arm unification — because a yes on either ground alone
    /// leaves the value at its own type while the result claims the target's; coercion happens
    /// after the unification, never inside it.</param>
    private bool IsAssignable(Expr expr, LyrType from, LyrType to, bool coercionSite = true)
    {
        if (from.IsError || to.IsError) return true;      // poison: no follow-up errors
        if (from is NeverType) return true;               // the bottom type: panic(...) fits anywhere
        if (LyrType.Equal(from, to)) return true;
        // An associated type a constraint fixes is its answer inside any type (05 §8 rule 5).
        if (MentionsAssoc(from) || MentionsAssoc(to))
        {
            var (fixedFrom, fixedTo) = (ReduceFixed(from), ReduceFixed(to));
            if (!LyrType.Equal(fixedFrom, from) || !LyrType.Equal(fixedTo, to))
                return IsAssignable(expr, fixedFrom, fixedTo, coercionSite);
        }
        if (to is Optional inner)                          // T to ?T, widening
        {
            if (from is NullType || IsAssignable(expr, from, inner.Inner, coercionSite)) return true;
            // Through the optional (03 §3.1): a '?T' where a '?U' is expected, when a 'T' stands
            // where a 'U' is — null stays null, a value is coerced. Wrapping goes first, so a
            // '?int' where '??int' is expected stays a present '??int'. Not to a C function's
            // pointer nor from an inline array: those coercions mark or test the expression
            // itself, and the expression here is the optional.
            return coercionSite && from is Optional held
                && inner.Inner is not FnType { IsC: true } && held.Inner is not InlineArrayOf
                && IsAssignable(expr, held.Inner, inner.Inner, coercionSite);
        }
        if (from is NullType) return false;

        // A coroutine that cannot throw fits where one that may is expected: the target promises
        // its readers a 'try', and a value that never throws keeps that promise. The way back is
        // the hole this rule exists for and stays refused — a throwing coroutine in a plain slot
        // is exactly how the demand used to disappear (#73).
        // So does one whose set the target's covers, as for a function value.
        if (to is CoroutineOf wanted && from is CoroutineOf given
            && given.Throws.All(t => wanted.Throws.Any(w => ThrownCoveredBy(t, w, _currentModule))))
            return LyrType.Equal(given.Yield, wanted.Yield) && LyrType.Equal(given.Result, wanted.Result);

        // A task that cannot throw fits where one that may is expected (10 §2), for the same reason.
        // So does one whose error the target's set covers, as for a coroutine.
        if (to is GenericInstance { Throws: { } wantedError } wantedTask && from is GenericInstance { Throws: var givenError } givenTask
            && ReferenceEquals(wantedTask.Definition, givenTask.Definition))
            return LyrType.Equal(givenTask with { Throws = null }, wantedTask with { Throws = null })
                   && (givenError is null || ThrownAfter([givenError]).All(t => ThrownAfter([wantedError]).Any(w => ThrownCoveredBy(t, w, _currentModule))));

        // A function value that throws less fits where one may throw more: the same
        // parameters and return — no variance — and its set covered by the target's. Free
        // at run time, since every function value takes the error slot; never the way back, which
        // is how the demand to mark a call would vanish.
        // A Lyric function as a C function's pointer: of the same signature, and one C can call —
        // named, or a lambda that captures nothing —, through a trampoline the emitter writes.
        if (to is FnType { IsC: true } cWanted && from is FnType { IsC: false } lyricFn)
        {
            if (!coercionSite || !FitsFunctionType(lyricFn, cWanted with { IsC = false }) || !IsCCallbackSource(expr))
                return false;
            if (!_probing) _result.MarkCCallback(expr);
            return true;
        }
        if (to is FnType wantedFn && from is FnType givenFn && FitsFunctionType(givenFn, wantedFn)) return true;

        if (coercionSite && to is SliceOf view && from is ArrayOf whole && LyrType.Equal(whole.Element, view.Element))
            return true;                                                                    // T[] to Slice<T>, A2
        if (coercionSite && to is StringViewType && from is PrimitiveType { Kind: PrimitiveKind.String })
            return true;                                                                    // string to StringView
        if (coercionSite && to is SliceOf viewOfInline && from is InlineArrayOf inlineArray
            && LyrType.Equal(inlineArray.Element, viewOfInline.Element))
        {
            // T[N] to Slice<T>: where the array lies in the heap; otherwise the refusal is
            // reported here, with its reason, and no second message follows.
            if (_probing) return false; // a probe has no array to say where it lies, and reports nothing
            ViewOfInline(expr, inlineArray, expr.Span);
            return true;
        }
        if (coercionSite && to is PrimitiveType pt && LiteralAdaptsTo(expr, pt)) return true; // literal fit
        if (coercionSite && TypeFacts.Widens(from, to)) return true;                           // int8 to int, T1c
        if (ImplementsInterface(from, to)) return true;   // T to I when T :: [I]
        // Every struct, class and enum value is an 'Any' at the transition: the empty
        // interface asks nothing, so nothing has to be declared. A built-in's value
        // too, in its box ('let a: Any = 5', 05 §9 rule 1).
        if (IsAny(to) && (TypeFacts.SymbolOf(from) is { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum }
                          || BoxesAsBuiltin(from)))
            return true;
        // A child interface value where a parent is expected: a coercion, the parent's
        // table found at the transition through the concrete type's conformance list.
        if (TypeFacts.KindOf(from) == TypeSymbolKind.Interface && TypeFacts.KindOf(to) == TypeSymbolKind.Interface
            && TypeFacts.SymbolOf(from) is { } child && TypeFacts.SymbolOf(to) is { } parent && !ReferenceEquals(child, parent)
            && ImplementsWithExtensions(child, parent, to, from is GenericInstance childInstance ? SubstMap(childInstance) : EmptySubst))
            return true;
        return false;
    }

    /// <summary>Whether a function value of type <paramref name="given"/> may stand where
    /// <paramref name="wanted"/> is expected: one signature, its set covered by the
    /// wanted one's — equal sets included.</summary>
    private bool FitsFunctionType(FnType given, FnType wanted) =>
        given.Parameters.Length == wanted.Parameters.Length
        && given.Parameters.Zip(wanted.Parameters).All(p => LyrType.Equal(p.First, p.Second))
        && LyrType.Equal(given.Return, wanted.Return)
        && FnType.SamePlaces(given, wanted)
        && given.IsC == wanted.IsC
        && given.Throws.All(t => wanted.Throws.Any(w => ThrownCoveredBy(t, w, _currentModule)));

    /// <summary>What C can call through a trampoline: a function by its name — free or static, with
    /// a body and no type parameters — or a lambda that captures nothing. A closure's state has
    /// nowhere to go in a C function's pointer.</summary>
    private bool IsCCallbackSource(Expr expr) => expr switch
    {
        LambdaExpr lambda => !_result.IsInlineLambda(lambda) && _result.CapturesOf(lambda) is { Symbols.Count: 0, CapturesThis: false },
        IdentifierExpr or MemberExpr => _result.RefOf(expr) is FunctionSymbol
        {
            Generics.Length: 0, Declaration: FunctionDecl { Body: not null, Extern: null, IsMacro: false },
        } named && (named.IsStatic || ReferenceEquals(named.Home?.Members.LookupLocal(named.Name), named)),
        _ => false,
    };

    /// <summary>
    /// A type written for a value — a binding's, a parameter's, a return — that is an interface no
    /// value of arises, or an optional of one (05 §7 rule 3): said once where it is written
    /// (<c>LYR-SEM0126</c>), and the error type from there on, so its uses and its calls say nothing
    /// more. Silent where <paramref name="at"/> is null — a
    /// signature read again. Within the type too, where a value of it holds values of another —
    /// an element of an array, a view or a tuple, a type argument (<c>List&lt;Equatable&gt;</c>), and
    /// a field's type.
    /// </summary>
    private LyrType ValueTypeAt(LyrType type, Span? at)
    {
        if (type.IsError) return type;
        if (ConstraintWithin(type) is not var (inner, iface, reason)) return type;
        var outer = type;
        while (outer is Optional { Inner: var wrapped }) outer = wrapped;
        if (at is { } span)
            _de.Report("LYR-SEM0126", Severity.Error, span,
                $"'{TypeFacts.Display(inner)}'"
                + (LyrType.Equal(inner, outer) ? "" : $" (in '{TypeFacts.Display(type)}')")
                + $" is usable as a constraint only, not as the type of a value — {reason}; "
                + $"write 'fn f<T :: [{iface.Name}]>(…)'");
        return LyrType.Error;
    }

    /// <summary>The first interface no value of arises that a value of the type would hold: the
    /// type itself through its optionals, an element of an array, a view or a tuple, a type
    /// argument — with the reason <see cref="ValueUsable"/> gives.</summary>
    private (LyrType Inner, TypeSymbol Iface, string Reason)? ConstraintWithin(LyrType type)
    {
        var inner = type;
        while (inner is Optional { Inner: var wrapped }) inner = wrapped;
        switch (inner)
        {
            case ArrayOf a: return ConstraintWithin(a.Element);
            case SliceOf s: return ConstraintWithin(s.Element);
            case InlineArrayOf ia: return ConstraintWithin(ia.Element);
            case TupleOf t:
                foreach (var element in t.Elements)
                    if (ConstraintWithin(element) is { } inElement) return inElement;
                return null;
            case GenericInstance g:
                foreach (var argument in g.Arguments)
                    if (ConstraintWithin(argument) is { } inArgument) return inArgument;
                break;
        }
        if (TypeFacts.KindOf(inner) != TypeSymbolKind.Interface || TypeFacts.SymbolOf(inner) is not { } iface)
            return null;
        // ValueUsable reads the interface's members' signatures, which come here again: an
        // interface being asked about counts as usable inside its own question
        if (!_askedForValue.Add(iface)) return null;
        try
        {
            return ValueUsable(iface, out var reason, inner) ? null : (inner, iface, reason);
        }
        finally { _askedForValue.Remove(iface); }
    }

    /// <summary>The interfaces <see cref="ValueTypeAt"/> is asking about.</summary>
    private readonly HashSet<TypeSymbol> _askedForValue = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Whether an interface can be the type of a VALUE: not when a member
    /// names <c>Self</c> outside the receiver, is static, or is generic — a table slot holds one
    /// function for every conformer, and such a member has no one function. Such an interface is
    /// a constraint, and the diagnostic says so where a value of it would arise.
    /// <para>An interface with associated types is a value's type where <paramref name="instance"/>
    /// answers every one of them — fixed, <c>Iterator&lt;Item = int&gt;</c>, or by the interface's
    /// default, its <c>Error</c> —; a member typed by <c>Self.Item</c> then has one
    /// signature for every value.</para>
    /// </summary>
    private bool ValueUsable(TypeSymbol iface, out string reason, LyrType? instance = null)
    {
        foreach (var part in Conformance.WithParents(iface, _binding))
            foreach (var symbol in part.Members.Symbols)
            {
                // A value fixes its associated types, 'Iterator<Item = int>',
                // or leaves one to the interface's default. Asked before 'Self', which 'Self.Item'
                // mentions as well.
                if (symbol is AssociatedTypeSymbol assoc
                    && (instance is null || ResolveAssociated(instance, assoc) is AssocOf))
                {
                    reason = instance is null
                        ? $"it declares the associated type '{assoc.Name}', and a value of it fixes that type — '{iface.Name}<{assoc.Name} = …>'"
                        : $"its associated type '{assoc.Name}' is not fixed — '{iface.Name}<{assoc.Name} = …>'";
                    return false;
                }
                if (symbol is GlobalSymbol constant)
                { reason = $"it declares the static member '{constant.Name}'"; return false; }
                if (symbol is not FunctionSymbol fn) continue;
                if (fn.IsStatic) { reason = $"it declares the static member '{fn.Name}'"; return false; }
                // A generic member, with a body too: one function per
                // instantiation, and no slot holds that. Not a private helper, which is no member
                // of the contract.
                if (fn.Generics.Length > 0
                    && (fn.Declaration is FunctionDecl { Body: null }
                        || fn.Declaration is FunctionDecl { IsPrivateHelper: false }))
                { reason = $"its member '{fn.Name}' is generic, reached through a constraint alone"; return false; }
            }
        foreach (var part in Conformance.WithParents(iface, _binding))
            foreach (var symbol in part.Members.Symbols)
            {
                if (symbol is not FunctionSymbol fn) continue;
                // (A generic interface's members are the first loop's.)
                // 'Self.Item' is an answer the value's type fixes; 'Self' itself — 'equals(o: Self)' —
                // is the one type no table has a function for.
                if (part.SelfParam is { } self && FnTypeOf(fn) is { } signature
                    && signature.Parameters.Append(signature.Return)
                        .Any(t => instance is not GenericInstance { Fixations.Length: > 0 } ? MentionsParam(t, self) : NamesSelfItself(t, self)))
                { reason = $"its member '{fn.Name}' names 'Self'"; return false; }
            }
        reason = "";
        return true;
    }

    /// <summary>Whether a type names <paramref name="self"/> other than as the base of an associated
    /// type, <c>Self.Item</c>: what a fixed value of the interface does not answer.</summary>
    private static bool NamesSelfItself(LyrType type, GenericParamSymbol self) => type switch
    {
        TypeParamType tp => ReferenceEquals(tp.Param, self),
        AssocOf { Base: TypeParamType } => false,
        AssocOf a => NamesSelfItself(a.Base, self),
        Optional o => NamesSelfItself(o.Inner, self),
        ArrayOf a => NamesSelfItself(a.Element, self),
        SliceOf s => NamesSelfItself(s.Element, self),
        InlineArrayOf ia => NamesSelfItself(ia.Element, self),
        TupleOf tu => tu.Elements.Any(e => NamesSelfItself(e, self)),
        FnType f => f.Parameters.Any(p => NamesSelfItself(p, self)) || NamesSelfItself(f.Return, self),
        GenericInstance g => g.Arguments.Any(a => NamesSelfItself(a, self)),
        _ => false,
    };

    private static bool MentionsParam(LyrType type, GenericParamSymbol param) => type switch
    {
        TypeParamType tp => ReferenceEquals(tp.Param, param),
        AssocOf a => MentionsParam(a.Base, param),
        Optional o => MentionsParam(o.Inner, param),
        ArrayOf a => MentionsParam(a.Element, param),
        SliceOf s => MentionsParam(s.Element, param),
        InlineArrayOf ia => MentionsParam(ia.Element, param),
        TupleOf tu => tu.Elements.Any(e => MentionsParam(e, param)),
        FnType f => f.Parameters.Any(p => MentionsParam(p, param)) || MentionsParam(f.Return, param)
                    || f.Throws.Any(t => MentionsParam(t, param)),
        GenericInstance g => g.Arguments.Any(a => MentionsParam(a, param)),
        RangeOf r => MentionsParam(r.Element, param),
        CoroutineOf c => MentionsParam(c.Yield, param) || MentionsParam(c.Result, param),
        ThrownSet set => set.Members.Any(m => MentionsParam(m, param)),
        _ => false,
    };

    /// <summary>Why a type that conforms is no value of a fixed interface: the first
    /// associated type it answers otherwise than the value — <c>'Countdown' answers 'Error' with
    /// 'Oops', the value with 'never'</c>. <c>null</c> where that is not the reason.</summary>
    private string? FixationMismatch(LyrType from, LyrType to)
    {
        if (to is not GenericInstance { Definition.Kind: TypeSymbolKind.Interface, Fixations.Length: > 0 } face) return null;
        if (!Satisfies(from, face.Definition, new NamedRef(face.Definition))) return null;
        foreach (var member in Conformance.WithParents(face.Definition, _binding).SelectMany(part => part.Members.Symbols.OfType<AssociatedTypeSymbol>()))
        {
            var answered = ReduceFixed(ResolveAssociated(from, member));
            var asked = ResolveAssociated(face, member);
            if (!LyrType.Equal(answered, asked))
                return $"'{TypeFacts.Display(from)}' answers '{member.Name}' with '{TypeFacts.Display(answered)}', "
                       + $"the value with '{TypeFacts.Display(asked)}'";
        }
        return null;
    }

    /// <summary>
    /// Nominal subtyping: a value may stand wherever one of its declared interfaces is expected.
    ///
    /// <para>In THIS direction only. The way back — an interface to a class — would be a downcast, and
    /// the language has none: <c>as</c> converts between numeric types only. An interface value
    /// therefore needs no runtime type check.</para>
    ///
    /// <para>The question itself is answered by <see cref="Conformance"/>, the same place the
    /// conformance check and the IR lowering ask.</para>
    /// </summary>
    private bool ImplementsInterface(LyrType from, LyrType to)
    {
        // The target may be a generic interface ('Src<int>'), in which case it is a GenericInstance
        // rather than a NamedRef. Without this case every assignment to a generic interface is a type
        // error and 'Iterator<T>' is unusable.
        if (TypeFacts.KindOf(to) != TypeSymbolKind.Interface) return false;
        var target = TypeFacts.SymbolOf(to)!;

        // A value of an interface with its associated types fixed holds a type that
        // answers EVERY one of them as the value does — the fixed ones as written, the others as
        // the interface's default: a throwing iterator is no 'Iterator<Item = int>', whose 'Error'
        // is 'never', or a call through the value would throw what its type says it cannot. The
        // table rows are built by the same rule.
        // A type parameter answers through its constraints' fixations, and one they leave open is
        // no answer: its instance may throw.
        if (to is GenericInstance { Fixations.Length: > 0 } face && !LyrType.Equal(from, to)
            && !Conformance.WithParents(target, _binding)
                .SelectMany(part => part.Members.Symbols.OfType<AssociatedTypeSymbol>())
                .All(member => LyrType.Equal(ReduceFixed(ResolveAssociated(from, member)), ResolveAssociated(face, member))))
            return false;

        // Conformance may be DECLARED ('class P :: [I]') or come from a visible 'extend P :: [I]'.
        // Both are the same question, so one function answers it.
        //
        // 'to' is passed on as a whole rather than only its symbol: 'Src<int>' and 'Src<string>' are
        // the same symbol and different types. Without that, an assignment to a generic interface is
        // unsound.
        if (TypeFacts.SymbolOf(from) is { } source)
            return ImplementsWithExtensions(source, target, to,
                from is GenericInstance instance ? SubstMap(instance) : EmptySubst);

        // A built-in's value conforms through std.core's blocks on it, and goes into its interface
        // in a box: 'let d: Display = 5;', 'f(1, "two")' for 'f(xs: Display...)'.
        if (BoxesAsBuiltin(from))
            return Satisfies(from, target, to);
        // A shape's value conforms through a block on its constructor or a blanket block, and goes
        // into its interface in a box as a built-in's does (05 §13 rule 6).
        if (IsShape(from))
            return Satisfies(from, target, to);

        // A type parameter satisfies what its constraints demand. It has no symbol of its own, so it
        // stands here beside rather than inside SymbolOf.
        // Through the constraint's chain: 'this' in a default is 'Self', and passes as its
        // interface and as a parent of it, as an interface value does.
        return from is TypeParamType parameter
               && parameter.Param.Constraints.Any(c =>
                   NodeReaches(c, _currentModule?.Members ?? _comp.Builtins, target, to, EmptySubst, parameter));
    }

    private bool LiteralAdaptsTo(Expr expr, PrimitiveType target)
    {
        if (TryEvalPureInt(expr, out var intVal))
        {
            if (TypeFacts.IsInteger(target)) return BigIntFits(intVal, target.Kind);
            // An integer literal adapts to a float only EXACTLY (§3.1): 2^53+1 meeting a
            // 'float' is the ordinary assignment error, never a silent rounding.
            if (TypeFacts.IsFloat(target))
            {
                var mag = BigInteger.Abs(intVal);
                return mag <= ulong.MaxValue && TypeFacts.IntLiteralExactInFloat((ulong)mag, target.Kind);
            }
            return false;
        }
        // A shift of an untyped literal is untyped as the literal is (03 §1.6 rule 2; Go's rule
        // for a constant shifted by a variable): it is what its left operand would be without
        // the shift, so it adapts wherever that literal would — 'flags & (1 << bit)' is the
        // flags' type, whatever 'bit' is. The count has no say. Lyric 5: there the two sides
        // of a shift are not unified.
        if (TypeFacts.IsInteger(target)
            && expr is BinaryExpr { Operator: BinaryOp.Shl or BinaryOp.Shr, Left: var shifted, Right: var count }
            && !TryEvalPureInt(count, out _))
            return LiteralAdaptsTo(shifted, target);
        if (HasPureFloatLiteral(expr) && TryEvalPureFloat(expr, out _) && TypeFacts.IsFloat(target)) return true;
        return false;
    }

    private static bool IsUntypedNumericExpr(Expr expr) =>
        TryEvalPureInt(expr, out _)
        || (HasPureFloatLiteral(expr) && TryEvalPureFloat(expr, out _))
        || (expr is BinaryExpr { Operator: BinaryOp.Shl or BinaryOp.Shr, Left: var shifted } && IsUntypedNumericExpr(shifted));

    private static bool BigIntFits(BigInteger value, PrimitiveKind target)
    {
        var neg = value < 0;
        var mag = neg ? -value : value;
        return mag <= ulong.MaxValue && TypeFacts.IntLiteralFits(neg, (ulong)mag, target);
    }

    private static bool TryEvalPureInt(Expr expr, out BigInteger value)
    {
        switch (expr)
        {
            case IntLiteralExpr { Suffix: null } n:
                value = n.Value;
                return true;
            case UnaryExpr { Operator: UnaryOp.Neg, Operand: var inner } when TryEvalPureInt(inner, out var v):
                value = -v;
                return true;
            case BinaryExpr { Operator: var op, Left: var left, Right: var right }
                when op is BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div or BinaryOp.Rem
                    or BinaryOp.BitAnd or BinaryOp.BitOr or BinaryOp.BitXor or BinaryOp.Shl or BinaryOp.Shr
                    && TryEvalPureInt(left, out var lv) && TryEvalPureInt(right, out var rv):
                switch (op)
                {
                    case BinaryOp.Add: value = lv + rv; return true;
                    case BinaryOp.Sub: value = lv - rv; return true;
                    case BinaryOp.Mul: value = lv * rv; return true;
                    case BinaryOp.Div: if (rv == 0) { value = 0; return false; } value = lv / rv; return true;
                    case BinaryOp.Rem: if (rv == 0) { value = 0; return false; } value = lv % rv; return true;
                    case BinaryOp.BitAnd: value = lv & rv; return true;
                    case BinaryOp.BitOr: value = lv | rv; return true;
                    case BinaryOp.BitXor: value = lv ^ rv; return true;
                    case BinaryOp.Shl:
                        if (rv < 0 || rv > 128) { value = 0; return false; }
                        value = lv << (int)rv;
                        return true;
                    case BinaryOp.Shr:
                        if (rv < 0 || rv > 128) { value = 0; return false; }
                        value = lv >> (int)rv;
                        return true;
                }
                break;
        }
        value = 0;
        return false;
    }

    private static bool HasPureFloatLiteral(Expr expr) => expr switch
    {
        FloatLiteralExpr { Suffix: null } => true,
        UnaryExpr { Operator: UnaryOp.Neg, Operand: var inner } => HasPureFloatLiteral(inner),
        BinaryExpr { Operator: BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div or BinaryOp.Rem, Left: var l, Right: var r }
            => HasPureFloatLiteral(l) || HasPureFloatLiteral(r),
        _ => false,
    };

    private static bool TryEvalPureFloat(Expr expr, out double value)
    {
        switch (expr)
        {
            case FloatLiteralExpr { Suffix: null } f:
                value = f.Value;
                return true;
            case IntLiteralExpr { Suffix: null } n:
                value = (double)n.Value;
                return true;
            case UnaryExpr { Operator: UnaryOp.Neg, Operand: var inner } when TryEvalPureFloat(inner, out var v):
                value = -v;
                return true;
            case BinaryExpr { Operator: var op, Left: var left, Right: var right }
                when op is BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div or BinaryOp.Rem
                    && TryEvalPureFloat(left, out var lv) && TryEvalPureFloat(right, out var rv):
                value = op switch
                {
                    BinaryOp.Add => lv + rv,
                    BinaryOp.Sub => lv - rv,
                    BinaryOp.Mul => lv * rv,
                    BinaryOp.Div => lv / rv,
                    _ => lv % rv,
                };
                return true;
        }
        value = 0;
        return false;
    }

    // --- type resolution: TypeNode to LyrType ---

    /// <summary>The written instances whose bounds were checked: a type node resolves more than once.
    /// A check made while reports are dropped — an overload's trial, a probe — counts only if it
    /// found nothing: a refusal nobody heard is made again where one is heard.</summary>
    private readonly HashSet<TypeNode> _boundsChecked = new(ReferenceEqualityComparer.Instance);

    /// <summary>The target of every block of the compilation, synthesized ones among them.</summary>
    private HashSet<TypeNode> BlockTargets => _blockTargets ??= new HashSet<TypeNode>(
        _comp.Extensions.Blocks.Select(b => b.Decl.Target), ReferenceEqualityComparer.Instance);

    private HashSet<TypeNode>? _blockTargets;

    /// <summary>The type nodes of the right side of every alias WITH parameters: such an alias is
    /// checked where it is used, with its arguments in place — its parameters carry no constraints
    /// of their own. An alias without parameters names one type, checked where it is declared.</summary>
    private HashSet<TypeNode> AliasBodies => _aliasBodies ??= CollectAliasBodies();

    private HashSet<TypeNode>? _aliasBodies;

    private HashSet<TypeNode> CollectAliasBodies()
    {
        var nodes = new HashSet<TypeNode>(ReferenceEqualityComparer.Instance);
        void Walk(Node node)
        {
            if (node is TypeNode t) nodes.Add(t);
            foreach (var child in AstChildren.Of(node)) Walk(child);
        }
        foreach (var module in _comp.Modules)
            foreach (var alias in _comp.AstOf(module).Declarations.OfType<TypeAliasDecl>())
                if (alias.Generics.Length > 0) Walk(alias.Aliased);
        return nodes;
    }

    /// <summary>Every instance in <paramref name="type"/> against the bounds of its declaration,
    /// reported at <paramref name="span"/>: an alias's expansion, which no node of the use spells.</summary>
    private bool CheckInstanceBounds(LyrType type, Span span)
    {
        var met = true;
        switch (type)
        {
            case GenericInstance { Definition: var definition, Arguments: var args } when !args.Any(ContainsError):
                met &= CheckConstraints(definition.Generics, args, span);
                foreach (var a in args) met &= CheckInstanceBounds(a, span);
                break;
            case Optional { Inner: var inner }: met &= CheckInstanceBounds(inner, span); break;
            case ArrayOf { Element: var element }: met &= CheckInstanceBounds(element, span); break;
            case SliceOf { Element: var sliced }: met &= CheckInstanceBounds(sliced, span); break;
            case InlineArrayOf { Element: var inline }: met &= CheckInstanceBounds(inline, span); break;
            case CoroutineOf { Yield: var yielded }: met &= CheckInstanceBounds(yielded, span); break;
            case TupleOf { Elements: var elements }: foreach (var e in elements) met &= CheckInstanceBounds(e, span); break;
            case FnType { Parameters: var parameters, Return: var returned }:
                foreach (var p in parameters) met &= CheckInstanceBounds(p, span);
                met &= CheckInstanceBounds(returned, span);
                break;
        }
        return met;
    }

    private LyrType ResolveType(TypeNode node, SymbolTable scope)
    {
        if (++_depth > MaxNesting || !StackGuard.HasRoom()) return Deeper(node.Span);
        try { return ResolveTypeInner(node, scope); }
        finally { _depth--; }
    }

    private LyrType ResolveTypeInner(TypeNode node, SymbolTable scope)
    {
        switch (node)
        {
            case NamedType n:
                // The placeholder stands only where an inference fills it — the type arguments of
                // a call, an initializer, an instantiated function — and those sites take it
                // before resolving. 'let x: List<_> = …' is not among them (a binding's
                // type is written or omitted).
                if (IsPlaceholder(n))
                    return Report(n.Span, "LYR-SEM0117",
                        "'_' stands for a type argument the call infers; here nothing infers it — "
                        + "write the type, or omit the annotation");
                var sym = _binding.Resolve(n) ?? ResolveTypePath(n.Path, scope, n.Span);

                // Recorded in the SAME table the resolver writes into. The resolver binds the type
                // names it walks — those in declarations — while the ones inside a function body
                // are reached only from here, and they were resolved and then dropped. One question
                // ("what does this type name refer to") answered by one table, whoever asked it.
                if (sym is not null && _binding.Resolve(n) is null) _binding.Bind(n, sym);

                // 'T.Item': a path whose head is a type or a type parameter, not a module,
                // names an associated type, and every further segment one of what the path has
                // reached ('A.Iter.Item', 05 §8 rule 4). The resolver bound such a node to its
                // HEAD (a module path is bound to the type it reaches), and a signature is
                // resolved against the builtins' scope, so the head is read off the binding when
                // the scope does not have it.
                if (n.Path.Length >= 2 && n.TypeArguments.Length == 0
                    && (scope.Lookup(n.Path[0]) ?? (sym?.Name == n.Path[0] ? sym : null)) is { } pathHead
                    && (pathHead is ImportBindingSymbol { Target: not ModuleSymbol } or GenericParamSymbol or TypeSymbol))
                {
                    var reached = ResolveAssociated(pathHead, n.Path[1], n.Span);
                    for (var i = 2; i < n.Path.Length && !reached.IsError; i++)
                        reached = ResolveAssociatedOn(reached, n.Path[i], n.Span);
                    return reached;
                }
                if (sym is ImportBindingSymbol ibt) sym = ibt.Target;
                var nNameAt = n.NameSpan.File.IsValid ? n.NameSpan : n.Span;
                if (sym is null)
                    return Report(nNameAt, "LYR-SEM0011", $"unresolved type '{string.Join('.', n.Path)}'");
                // 'Self' in the body of a generic type is the type at its own parameters.
                if (n.Path is ["Self"] && n.TypeArguments.Length == 0 && sym is TypeSymbol { Generics.Length: > 0 } selfType)
                    return new GenericInstance(selfType, selfType.Generics.Select(g => (LyrType)new TypeParamType(g)).ToArray());
                // 'Self' of a default set in place for a conformer is the conformer
                if (sym is GenericParamSymbol gp)
                    return _selfAs is { } selfAs && ReferenceEquals(selfAs.Param, gp) ? selfAs.Type : new TypeParamType(gp);
                if (ReferenceEquals(sym, _slice)) // Slice<T> becomes the internal SliceOf
                {
                    if (n.TypeArguments.Length != 1)
                        return Report(TypeArgsSpan(n.TypeArguments, nNameAt), "LYR-SEM0026",
                            $"'Slice' expects exactly 1 type argument, got {n.TypeArguments.Length}");
                    return new SliceOf(ResolveType(n.TypeArguments[0], scope));
                }
                if (ReferenceEquals(sym, _stringView)) // StringView becomes the internal StringViewType
                {
                    if (n.TypeArguments.Length != 0)
                        return Report(TypeArgsSpan(n.TypeArguments, nNameAt), "LYR-SEM0026",
                            $"'StringView' takes no type argument, got {n.TypeArguments.Length}");
                    return LyrType.StringView;
                }
                if (ReferenceEquals(sym, _coroutine)) // Coroutine<Y, R = void> becomes the internal CoroutineOf
                {
                    if (n.TypeArguments.Length is not (1 or 2))
                        return Report(TypeArgsSpan(n.TypeArguments, nNameAt), "LYR-SEM0026",
                            $"'Coroutine' expects 1 or 2 type arguments — what it yields, and what it returns — got {n.TypeArguments.Length}");
                    return new CoroutineOf(ResolveType(n.TypeArguments[0], scope))
                        { Result = n.TypeArguments.Length == 2 ? ResolveType(n.TypeArguments[1], scope) : LyrType.Void };
                }
                // 'Pair<int>' of 'type Pair<T> = (T, T)' is '(int, int)'.
                if (sym is TypeSymbol { Kind: TypeSymbolKind.Alias } aliasSymbol)
                    return ExpandAlias(aliasSymbol, scope, n, n.Span);
                if (sym is TypeSymbol { Kind: not (TypeSymbolKind.Builtin or TypeSymbolKind.Alias) } gts
                    && (gts.Generics.Length > 0 || n.TypeArguments.Length > 0))
                {
                    // A non-generic interface fixed only, 'Iterator<Item = int>', is an instance
                    // too: the fixation is part of the type.
                    return MakeGenericInstance(gts, n, scope);
                }
                return SymbolToType(sym, scope, nNameAt);
            // 'T.[f]' (11 §4 rule 3): the type of the field the round's
            // variable names — of the type the round walks; in the body checked once, before the
            // rounds, no type yet
            case FieldTypeByInfo byInfo:
            {
                if (scope.Lookup(byInfo.Info) is LocalSymbol round)
                {
                    if (_result.KnownFieldOf(round) is { } field)
                    {
                        var owner = ResolveType(byInfo.Owner, scope);
                        if (!owner.IsError && _roundOwner.TryGetValue(round, out var walked) && !LyrType.Equal(owner, walked))
                            return Report(byInfo.Owner.Span, "LYR-SEM0185",
                                $"'{byInfo.Info}' holds a field of '{TypeFacts.Display(walked)}', and this is '{TypeFacts.Display(owner)}'");
                        return field.Type;
                    }
                    if (_metaPending.Contains(round)) return LyrType.Error;
                }
                return Report(byInfo.Span, "LYR-SEM0185",
                    "'T.[f]' is the type of the field that the variable of a 'comptime for' over 'std.meta.fields' names, " + RoundsMessage);
            }
            case ThrowingType tt:
            {
                var carried = ResolveType(tt.Inner, scope);
                if (carried.IsError) return carried;

                // A task carries the error its body may end with (10 §2), as a coroutine
                // carries what its pulls throw: one type, or the set of several its 'E' binds.
                if (carried is GenericInstance { Definition: var held } handle && _task is not null && ReferenceEquals(held, _task))
                {
                    if (tt.Thrown.Length <= 1) return handle with { Throws = ThrownTypeOf(tt.Thrown is [var one] ? one : null, scope) };
                    if (!_writtenSets.TryGetValue(tt, out var several))
                        _writtenSets[tt] = several = new ThrowsClause(tt.Thrown, tt.Span);
                    return handle with { Throws = ThrownSet.Of(ResolveThrownSet(several, scope), ErrorRoot ?? LyrType.Error) };
                }

                // Only a coroutine and a task. Everything else runs at its CALL, and a function's
                // own 'throws' already says so there; a type-level one would be a second spelling
                // for the same fact — and on a value that never runs anything, no spelling at all.
                // Once per node: a parameter or field type is resolved both while its declaration
                // is checked and again through the function type at every call, and the reader
                // does not need the same sentence twice.
                if (carried is not CoroutineOf co)
                    return _reportedThrows.Add(tt) ? Report(tt.Span, "LYR-SEM0084",
                        $"'throws' belongs to a coroutine or a task type, and '{TypeFacts.Display(carried)}' "
                        + "is neither — a call declares what it throws in its own signature")
                        : LyrType.Error;

                // A coroutine's is the set as written, under a clause's rules.
                if (!_writtenSets.TryGetValue(tt, out var written))
                    _writtenSets[tt] = written = new ThrowsClause(tt.Thrown, tt.Span);
                return co with { Throws = ResolveThrownSet(written, scope) };
            }
            case NullableType nn: return new Optional(ResolveType(nn.Inner, scope));
            case ArrayType { Length: { } n } ia: return new InlineArrayOf(ResolveType(ia.Element, scope), n);
            case ArrayType a: return new ArrayOf(ResolveType(a.Element, scope));
            case TupleType t: return new TupleOf(t.Elements.Select(e => ResolveType(e, scope)).ToArray()) { Labels = t.Labels };
            case FunctionType f:
            {
                var parameters = f.Parameters.Select(p => ResolveType(p, scope)).ToArray();
                var result = ResolveType(f.ReturnType, scope);
                // 'fn() -> Task<int> throws E': the call's set, or the task's? As on a declaration.
                if (f.Throws is { } whose && LeavesOpenWhoseThrows(result, f.ReturnGrouped, whose)) return LyrType.Error;
                if (f.Abi is { } abi) return ResolveCFunctionType(f, abi, parameters, result);
                return new FnType(parameters, result)
                    { Throws = f.Throws is { } thrown ? ResolveThrownSet(thrown, scope) : [], Places = f.Places };
            }
            default: return LyrType.Error; // ErrorType
        }
    }

    /// <summary>
    /// The type an alias names. An alias is a NAME for a type, not a type of its own, so it is
    /// replaced by what it names wherever it stands.
    ///
    /// <para>Guarded against a cycle. <c>type A = B; type B = A;</c> expands forever, and the result
    /// was not a diagnostic but a STACK OVERFLOW — which .NET cannot catch, so the compiler process
    /// died instead of the compilation failing. Reported once per alias: the cycle is a property of
    /// the declaration, and one message per use site would be the same fault repeated.</para>
    ///
    /// <para>A generic alias names its type with the arguments of the use in place of
    /// its parameters. They are resolved before the guard is taken: <c>Pair&lt;Pair&lt;int&gt;&gt;</c>
    /// expands the alias inside its own argument, and that is no cycle.</para>
    /// </summary>
    private LyrType ExpandConcreteAlias(TypeSymbol alias, Span span) =>
        ExpandAlias(alias, DeclarationScope(alias), null, span);

    private LyrType TypeAsNonValue(TypeSymbol ts, Span span)
    {
        if (ts is not { Kind: TypeSymbolKind.Alias, Generics.Length: 0 })
            return new NonValueType(ts, "type");
        var expanded = ExpandConcreteAlias(ts, span);
        if (expanded.IsError) return LyrType.Error;
        return expanded switch
        {
            GenericInstance gi => new NonValueType(gi.Definition, "type", gi),
            NamedRef nr => new NonValueType(nr.Symbol, "type"),
            _ when TypeFacts.SymbolOf(expanded) is { } target => new NonValueType(target, "type"),
            _ => new NonValueType(ts, "type"),
        };
    }

    /// <param name="matched">For an alias a pattern is written through: the type the pattern matches.
    /// A pattern spells no type arguments, so the matched type fixes the alias's parameters.</param>
    private LyrType ExpandAlias(TypeSymbol alias, SymbolTable scope, NamedType? use, Span span, LyrType? matched = null)
    {
        if (alias.Declaration is not TypeAliasDecl decl) return LyrType.Error;

        Dictionary<GenericParamSymbol, LyrType>? arguments = null;
        var fixedByMatch = matched is not null && alias.Generics.Length > 0;
        if (!fixedByMatch && (alias.Generics.Length > 0 || use is { TypeArguments.Length: > 0 }))
        {
            if (AliasArguments(alias, use, scope, span) is not { } given) return LyrType.Error;
            arguments = given;
        }

        if (!_expanding.Add(alias))
        {
            if (_cyclic.Add(alias))
                Report(decl.Span, "LYR-SEM0064",
                    $"the type alias '{alias.Name}' expands to itself; an alias names a type and " +
                    "cannot be defined through itself");
            return LyrType.Error;
        }

        try
        {
            var underlying = ResolveType(decl.Aliased, DeclarationScope(alias));
            if (fixedByMatch && !underlying.IsError)
            {
                arguments = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
                UnifyInfer(underlying, matched!, arguments, span);
            }
            if (arguments is not null && !underlying.IsError)
            {
                underlying = Substitute(underlying, arguments);
                // the alias's right side is checked as the use spells it: 'Table<NoHash>' is the use's error
                if (use is not null && !_boundsChecked.Contains(use)
                    && (CheckInstanceBounds(underlying, span) || !_de.IsMuted))
                    _boundsChecked.Add(use);
            }
            return underlying;
        }
        finally { _expanding.Remove(alias); }
    }

    /// <summary>
    /// The arguments of a generic alias's use, by parameter: as for any generic declaration, their
    /// number — a default filling the trailing ones — and their constraints (03 §9.1 rules 3, 5).
    /// An alias has no associated type, so a named argument fixes nothing. <c>null</c> where reported.
    /// </summary>
    private Dictionary<GenericParamSymbol, LyrType>? AliasArguments(TypeSymbol alias, NamedType? use, SymbolTable scope, Span span)
    {
        var written = use?.TypeArguments ?? [];
        if (use?.ArgumentNames is { } names && names.Any(fixes => fixes is not null))
        {
            Report(span, "LYR-SEM0128", $"the alias '{alias.Name}' declares no associated type to fix — it names a type, and fixes go to that one");
            return null;
        }
        var args = FillDefaults(alias, written.Select(a => ResolveType(a, scope)).ToArray());
        var aliasAt = use is not null ? TypeArgsSpan(use.TypeArguments, use.NameSpan.File.IsValid ? use.NameSpan : span) : span;
        if (args.Length != alias.Generics.Length)
        {
            _de.Report(new Diagnostic("LYR-SEM0026", Severity.Error, aliasAt,
                $"the type alias '{alias.Name}' expects {alias.Generics.Length} type argument(s), got {args.Length}")
            {
                Labels = GenericParamDeclLabel(alias.Generics),
            });
            return null;
        }
        if (args.Any(ContainsError)) return null;
        CheckConstraints(alias.Generics, args, aliasAt, writtenArgs: use?.TypeArguments);
        var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < args.Length; i++) map[alias.Generics[i]] = args[i];
        return map;
    }

    private LyrType SymbolToType(Symbol sym, SymbolTable scope, Span span) => sym switch
    {
        TypeSymbol { Kind: TypeSymbolKind.Builtin } t => BuiltinType(t) ?? LyrType.Error,
        TypeSymbol { Kind: TypeSymbolKind.Alias } t => ExpandAlias(t, scope, null, span),
        GenericParamSymbol g => new TypeParamType(g),
        TypeSymbol t => new NamedRef(t),
        ImportBindingSymbol ib => SymbolToType(ib.Target, scope, span),

        // Deliberately silent: an external import is opaque by design, and an error symbol was
        // reported where the resolution failed.
        ExternalSymbol => LyrType.Error,
        ErrorSymbol => LyrType.Error,

        // A name that resolved to something that is NOT a type — a module, a function, a
        // constant. Reported HERE, because an ErrorType may only ever mean "already reported":
        // the silent branch this replaces let 'import std.string;' plus 'let s: string' reach
        // the lowering with an unreported error type, and the lowering threw. The module case
        // names the common trap: a bare import binds the module under its last segment, which
        // can shadow a builtin type.
        ModuleSymbol m => Report(span, "LYR-SEM0011",
            $"'{m.FullName}' is a module, not a type — its import binds the name "
            + $"'{m.Name}'; import selectively or use 'as' to keep the type reachable"),
        _ => Report(span, "LYR-SEM0011", $"'{sym.Name}' is not a type"),
    };

    // Stack<int> becomes a GenericInstance. The arity is checked here; constraint satisfaction runs
    // through the conformance model.
    private LyrType MakeGenericInstance(TypeSymbol ts, NamedType n, SymbolTable scope)
    {
        // 'Iterator<Item = int>': a named argument fixes an associated type of an
        // interface; the positional ones are the type arguments.
        var positional = new List<LyrType>();
        List<(AssociatedTypeSymbol, LyrType)>? fixations = null;
        for (var i = 0; i < n.TypeArguments.Length; i++)
        {
            var resolved = ResolveType(n.TypeArguments[i], scope);
            if (n.ArgumentNames is { } names && i < names.Length && names[i] is { } fixes)
            {
                if (ts.Kind == TypeSymbolKind.Interface && FindAssociated(ts, fixes) is { } member)
                {
                    if (resolved is NeverType && !NeverMayAnswer(member)) RefuseNever(member, n.TypeArguments[i].Span);
                    (fixations ??= new()).Add((member, resolved));
                }
                else // the type is its own error: nothing further is asked of it
                    return Report(n.TypeArguments[i].Span, "LYR-SEM0128",
                        $"'{ts.Name}' declares no associated type '{fixes}' to fix");
                continue;
            }
            if (resolved is NeverType && positional.Count < ts.Generics.Length)
                CheckNeverArgument(ts.Generics[positional.Count], n.TypeArguments[i].Span);
            positional.Add(resolved);
        }
        var args = FillDefaults(ts, positional.ToArray());
        var nNameAt = n.NameSpan.File.IsValid ? n.NameSpan : n.Span;
        if (ts.Generics.Length != args.Length)
            _de.Report(new Diagnostic("LYR-SEM0026", Severity.Error,
                n.TypeArguments.Length > 0 ? TypeArgsSpan(n.TypeArguments, nNameAt) : nNameAt,
                $"generic type '{ts.Name}' expects {ts.Generics.Length} type argument(s), got {args.Length}")
            {
                Labels = GenericParamDeclLabel(ts.Generics),
            });
        // A written instance meets the bounds of its declaration where it is written — in a
        // signature, a field, an annotation —, once for the place, not first where a call builds
        // one: 'fn f(s: Set<NoHash>)' is the signature's error.
        // A block's target names the type with the block's parameters, and those take the type's
        // bounds with it: 'extend<I, E> MapIter<I, E>' is MapIter's, whatever its own list says.
        else if (args.Length > 0 && !args.Any(ContainsError) && !BlockTargets.Contains(n)
                 && !AliasBodies.Contains(n) && !_boundsChecked.Contains(n)
                 && (CheckConstraints(ts.Generics, args, nNameAt, writtenArgs: n.TypeArguments) || !_de.IsMuted))
            _boundsChecked.Add(n);
        if (args.Length == 0 && fixations is null) return new NamedRef(ts);
        return new GenericInstance(ts, args) { Fixations = fixations?.ToArray() };
    }

    /// <summary>
    /// A trailing parameter left unwritten takes its default, resolved in the
    /// declaration's scope — where <c>Self</c> and the earlier parameters stand — the earlier
    /// ones then meaning what was written: <c>Add</c> is <c>Add&lt;Self&gt;</c>, <c>Map&lt;K, V&gt;</c>
    /// is <c>Map&lt;K, V, DefaultHasher&gt;</c>. A list the defaults cannot complete is returned
    /// as it is, for the arity error of the site.
    /// </summary>
    private LyrType[] FillDefaults(TypeSymbol ts, LyrType[] args)
    {
        if (args.Length >= ts.Generics.Length
            || !ts.Generics.Skip(args.Length).All(g => g.Declaration is GenericParam { Default: not null }))
            return args;
        var filled = new List<LyrType>(args);
        for (var i = args.Length; i < ts.Generics.Length; i++)
        {
            var fallback = ((GenericParam)ts.Generics[i].Declaration!).Default!;
            var earlier = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
            for (var j = 0; j < i; j++) earlier[ts.Generics[j]] = filled[j];
            filled.Add(Substitute(ResolveType(fallback, DeclarationScope(ts)), earlier));
        }
        return filled.ToArray();
    }

    // Compact path resolution for body types, which the resolver has not bound.
    private Symbol? ResolveTypePath(string[] path, SymbolTable scope, Span span)
    {
        // A public type of 'std.core' is visible without an import (10 U-series): the last
        // answer, after the scope — the resolver's rule, repeated for the names only the sema
        // reaches.
        var head = scope.Lookup(path[0]) ?? (path.Length == 1 ? ImplicitType(span.File, path[0]) : null);
        if (head is null || path.Length == 1) return head;
        for (var i = 1; i < path.Length && head is ImportBindingSymbol { Target: ModuleSymbol mod } qualifier; i++)
        {
            // The qualifier is a mention of the import, as in the resolver's walk: 'a.Cat { … }'
            // and a body's 'let b: Box<a.Cat>' use 'import app.a' (SEM0072 said they did not).
            _binding.MarkQualifier(span.File, qualifier);
            head = mod.Members.LookupLocal(path[i]);
            Reach(head, span);
        }
        return head;
    }

    // --- helpers ---

    private static LyrType IntSuffixType(IntSuffix s) => new PrimitiveType(s switch
    {
        IntSuffix.I8 => PrimitiveKind.Int8, IntSuffix.I16 => PrimitiveKind.Int16, IntSuffix.I32 => PrimitiveKind.Int32, IntSuffix.I64 => PrimitiveKind.Int,
        IntSuffix.U8 => PrimitiveKind.Uint8, IntSuffix.U16 => PrimitiveKind.Uint16, IntSuffix.U32 => PrimitiveKind.Uint32, _ => PrimitiveKind.Uint
    });

    private static LyrType FloatSuffixType(FloatSuffix s) =>
        new PrimitiveType(s == FloatSuffix.F32 ? PrimitiveKind.Float32 : PrimitiveKind.Float);

    /// <summary>
    /// The calls the compiler writes itself — a desugared operator's helper —, by node:
    /// they name std.core's helper first, whatever the program's scope holds, and std.core rather
    /// than the prelude.
    /// </summary>
    private readonly HashSet<Node> _compilerWritten = new(ReferenceEqualityComparer.Instance);

    /// <summary>Whether <paramref name="at"/> is code the compiler wrote: a desugared call, or a
    /// synthesized conformance.</summary>
    private bool WrittenByCompiler(Node at) => _compilerWritten.Contains(at) || _comp.IsSynthesized(at.Span.File);

    /// <summary>What a bare name means: for a call the compiler wrote, std.core's helper first;
    /// else the scope, then what is named without an import.</summary>
    private Symbol? NameOf(IdentifierExpr id, SymbolTable scope) =>
        _compilerWritten.Contains(id)
            ? CoreMember(id.Name, internals: true) ?? scope.Lookup(id.Name)
            : scope.Lookup(id.Name) ?? ImplicitMember(id, id.Name);

    /// <summary>A name not in scope: the prelude's in a program's own
    /// code — a type, a function, a binding (<c>target</c>, <c>profile</c>) —, std.core's in
    /// what the compiler wrote.</summary>
    private Symbol? ImplicitMember(Node at, string name) =>
        !WrittenByCompiler(at)
            ? _comp.PreludeMember(name) is (TypeSymbol or FunctionSymbol or GlobalSymbol) and var passed ? passed : null
            : CoreMember(name, internals: WrittenByCompiler(at));

    private IReadOnlyList<FunctionSymbol> ImplicitOverloads(Node at, string name) =>
        !WrittenByCompiler(at) ? _comp.PreludeOverloads(name) : CoreOverloads(name, internals: WrittenByCompiler(at));

    private TypeSymbol? ImplicitType(FileId file, string name) =>
        !_comp.IsSynthesized(file) ? _comp.PreludeMember(name) as TypeSymbol : CoreType(name);

    /// <summary>A public type of <c>std.core</c>, visible without an import (10 U-series).</summary>
    private TypeSymbol? CoreType(string name) =>
        _comp.FindModule(["std", "core"])?.Members.LookupLocal(name) is TypeSymbol { Visibility: Visibility.Public } core ? core : null;

    /// <summary>A public type or function of <c>std.core</c>, visible without an import (the
    /// prelude carries what the language itself reaches for — the synthesized conformances do).
    /// <paramref name="internals"/>: for code the compiler wrote, std.core's own helpers too — the
    /// f-string pieces, the synthesized members' array and optional helpers, which no program names.</summary>
    private Symbol? CoreMember(string name, bool internals = false) =>
        _comp.FindModule(["std", "core"])?.Members.LookupLocal(name) switch
        {
            TypeSymbol { Visibility: Visibility.Public } type => type,
            FunctionSymbol fn when fn.Visibility == Visibility.Public || internals => fn,
            _ => null,
        };

    /// <summary>The overloads of a name in <c>std.core</c>, where the scope has none.</summary>
    private IReadOnlyList<FunctionSymbol> CoreOverloads(string name, bool internals = false) =>
        _comp.FindModule(["std", "core"])?.Members.OverloadsLocal(name).Where(f => f.Visibility == Visibility.Public || internals).ToList() ?? [];

    /// <summary>THE <c>Any</c> of <c>std.core</c>, by identity.</summary>
    private bool IsAny(LyrType type) =>
        TypeFacts.SymbolOf(type) is { } ts && ReferenceEquals(ts, _comp.FindModule(["std", "core"])?.Members.LookupLocal("Any"));

    /// <summary>A built-in whose value goes into an interface value in a box of its own:
    /// <c>bool</c>, <c>char</c>, the ten number types, <c>string</c> and the view a
    /// string gives — the ones the lowering boxes (<c>TypeTable.BuiltinOfIr</c>).</summary>
    private static bool BoxesAsBuiltin(LyrType type) =>
        type is PrimitiveType { Kind: not PrimitiveKind.Void } or StringViewType;

    /// <summary>
    /// What sits on a parameter: <c>@callerExpr(p)</c> alone, by its
    /// identity — where a call leaves this parameter out, it gets the text the call wrote for
    /// <c>p</c>, another parameter of the function. So this one is a <c>string</c>, and has a default
    /// for the call that writes it itself.
    /// </summary>
    private void CheckParameterAttributes(FunctionDecl fn, Param p, LyrType type, SymbolTable scope)
    {
        foreach (var attribute in p.Attributes)
        {
            var (sym, _, _) = ResolveInitPath(attribute.Path, scope, attribute.PathSpan);
            var written = string.Join('.', attribute.Path);
            if (sym is not TypeSymbol ts || !ReferenceEquals(ts, _comp.FindModule(["std", "core"])?.Members.LookupLocal("callerExpr")))
            {
                // Lyric 5: a parameter carries what declares a marker for it
                if (sym is TypeSymbol marked)
                {
                    CheckAttribute5(attribute, AttributeSite.Parameter, fn.Generics.Length > 0, scope, "a parameter");
                    if (CallerPlaceOf(marked) is { } place) CheckCallerPlace(attribute, p, type, place, written);
                    continue;
                }
                _de.Report(sym is null ? "LYR-SEM0011" : "LYR-SEM0065", Severity.Error, attribute.PathSpan,
                    sym is null
                        ? $"unknown type '{written}'"
                        : $"'@{written}' cannot sit on a parameter — ':: [OnParameter]' attributes, '@callerExpr', '@callerLine', and '@callerFile' alone do");
                continue;
            }
            _result.BindRef(attribute, ts);
            string? fault = null;
            if (attribute.Positional is not IdentifierExpr { Name: var target } || attribute.Fields.Length > 0)
                fault = "names the parameter whose argument it writes: '@callerExpr(actual)'";
            else if (target == p.Name || !fn.Parameters.Any(q => q.Name == target))
                fault = $"names no other parameter of '{fn.Name}': '{target}'";
            else if (!LyrType.Equal(type, LyrType.String))
                fault = "sits on a 'string' parameter: what it gives is text";
            else if (p.Default is null)
                fault = "sits on a parameter with a default, which a call that writes the argument keeps";
            else
                _result.BindCallerExpr(p, target);
            if (fault is not null)
                _de.Report("LYR-SEM0155", Severity.Error, attribute.Span, $"'@callerExpr' {fault}");
        }
    }

    /// <summary>The compiler instructions of <c>std.core</c> beside <c>@Test</c>, <c>@Bench</c> and
    /// <c>@callerExpr</c> (the closed list of T2): what changes what the compiler does.</summary>
    private static readonly string[] CompilerInstructions =
        ["Deprecated", "AlwaysInline", "NoInline", "Cold", "MustUse", "NonExhaustive", "callerLine", "callerFile", "Allow", "Warn", "Deny", "When", "Shared", "SeesConformer", "Layout", "Export"];

    /// <summary>Whether this is one of <see cref="CompilerInstructions"/>, by identity.</summary>
    private bool IsCompilerInstruction(TypeSymbol ts) =>
        _coreMembers is { } core && CompilerInstructions.Any(name => ReferenceEquals(ts, core.LookupLocal(name)));

    /// <summary><c>@callerLine</c> or <c>@callerFile</c> of <c>std.core</c>, by identity.</summary>
    private CallerPlace? CallerPlaceOf(TypeSymbol ts)
    {
        var core = _comp.FindModule(["std", "core"])?.Members;
        if (ReferenceEquals(ts, core?.LookupLocal("callerLine"))) return CallerPlace.Line;
        if (ReferenceEquals(ts, core?.LookupLocal("callerFile"))) return CallerPlace.File;
        return null;
    }

    /// <summary>
    /// <c>@callerLine</c> on an <c>int</c> parameter, <c>@callerFile</c> on a <c>string</c> one
    /// — where a call leaves the parameter out, it gets that of the call's place. Each with
    /// a default, which a call that writes the argument keeps — the same rule as <c>@callerExpr</c>,
    /// and the same code.
    /// </summary>
    private void CheckCallerPlace(AttributeNode attribute, Param p, LyrType type, CallerPlace place, string written)
    {
        var (wanted, what) = place == CallerPlace.Line ? (LyrType.Int, "an 'int' parameter: what it gives is a line number")
            : (LyrType.String, "a 'string' parameter: what it gives is a path");
        string? fault = null;
        if (!LyrType.Equal(type, wanted))
            fault = $"sits on {what}";
        else if (p.Default is null)
            fault = "sits on a parameter with a default, which a call that writes the argument keeps";
        else
            _result.BindCallerPlace(p, place);
        if (fault is not null)
            _de.Report("LYR-SEM0155", Severity.Error, attribute.Span, $"'@{written}' {fault}");
    }

    /// <summary>Whether this is THE <c>Test</c> attribute of <c>std.core</c>: by identity —
    /// a <c>Test</c> struct of a program's own is data, not a test.</summary>
    private bool IsCanonicalTest(TypeSymbol ts) =>
        ReferenceEquals(ts, _comp.FindModule(["std", "core"])?.Members.LookupLocal("Test"));

    private static Span DeclNameSpan(Node? decl, Span fallback) =>
        decl is INamedDecl named && named.NameSpan.File.IsValid ? named.NameSpan : decl?.Span ?? fallback;

    private static Span TypeArgsSpan(TypeNode[] args, Span fallback) =>
        args.Length > 0 && args[0].Span.File.IsValid && args[^1].Span.File.IsValid
            ? Span.Union(args[0].Span, args[^1].Span)
            : fallback;

    private static LabeledSpan[]? GenericParamDeclLabel(GenericParamSymbol[] generics)
    {
        if (generics.Length == 0) return null;
        var first = DeclNameSpan(generics[0].Declaration, default);
        var last = DeclNameSpan(generics[^1].Declaration, default);
        if (!first.File.IsValid || !last.File.IsValid) return null;
        var span = Span.Union(first, last);
        return span.File.IsValid
            ? [new LabeledSpan(span, $"declared with {generics.Length} type parameter(s) here")]
            : null;
    }

    private static LabeledSpan[]? SingleGenericParamLabel(GenericParamSymbol generic)
    {
        var at = DeclNameSpan(generic.Declaration, default);
        return at.File.IsValid
            ? [new LabeledSpan(at, $"type parameter '{generic.Name}' declared here")]
            : null;
    }

    private LyrType Report(Span span, string code, string message)
    {
        _de.Report(code, Severity.Error, span, message);
        return LyrType.Error;
    }

    /// <summary>As <see cref="Report"/>, with an optional note — the shape a "did you mean"
    /// arrives in, which is a note or nothing.</summary>
    private LyrType Report(Span span, string code, string message, DiagnosticNote? note)
    {
        if (note is { } n) _de.Report(code, Severity.Error, span, message, n);
        else _de.Report(code, Severity.Error, span, message);
        return LyrType.Error;
    }

    /// <summary>Every name visible from a scope, outermost last. For an unknown TYPE the
    /// candidates narrow to what could stand in a type position.</summary>
    private static IEnumerable<string> NamesIn(SymbolTable scope, bool typesOnly)
    {
        for (var table = scope; table is not null; table = table.Parent)
            foreach (var symbol in table.Symbols)
            {
                var target = symbol is ImportBindingSymbol shell ? shell.Target : symbol;
                if (!typesOnly || target is TypeSymbol or GenericParamSymbol or ExternalSymbol)
                    yield return symbol.Name;
            }
    }

    /// <summary><c>++</c> and <c>--</c> step an integer to its neighbour; a float has none, and
    /// <c>x += 1.0</c> says what is meant.</summary>
    private void BadIncrement(Span span, LyrType t) =>
        _de.Report("LYR-SEM0003", Severity.Error, span, TypeFacts.IsNumeric(t)
            ? $"operator '++/--' is not applicable to '{TypeFacts.Display(t)}' — it steps an integer; write '+= 1.0' or '-= 1.0'"
            : $"operator '++/--' is not applicable to '{TypeFacts.Display(t)}'");

    private void BadOp(Span span, string op, LyrType t) =>
        _de.Report("LYR-SEM0003", Severity.Error, span, $"operator '{op}' is not applicable to '{TypeFacts.Display(t)}'");

    /// <summary>
    /// The operator did not apply. Silent when either side CARRIES an error — the operand's own
    /// diagnostic is the one to act on, and '<error>[]' in a sentence about an operator is noise
    /// following it. <see cref="LyrType.IsError"/> alone is not enough: an error inside an array
    /// or a tuple reaches here as a whole type that is not itself the error.
    /// </summary>
    private LyrType BadBinary(BinaryExpr b, LyrType l, LyrType r)
    {
        if (ContainsError(l) || ContainsError(r)) return LyrType.Error;

        var hint = b.Operator switch
        {
            // The two places a reader most likely expected a conversion the language does not
            // make: the hint names the explicit way.
            BinaryOp.AddWrap or BinaryOp.SubWrap or BinaryOp.MulWrap when !TypeFacts.IsInteger(l) || !TypeFacts.IsInteger(r)
                => " — the wrap operators are for integer types only",
            _ when TypeFacts.IsChar(l) != TypeFacts.IsChar(r) && (TypeFacts.IsNumeric(l) || TypeFacts.IsNumeric(r))
                => " — a 'char' is not a number; 'as uint32' reaches its scalar value",
            _ when TypeFacts.IsNumeric(l) && TypeFacts.IsNumeric(r)
                => " — the operands of an operator have one type; convert with 'as' (an integer widens only at an assignment, an argument or a return)",
            _ => "",
        };
        _de.Report("LYR-SEM0003", Severity.Error, b.Span,
            $"operator '{OperatorText(b.Operator)}' is not applicable to '{TypeFacts.Display(l)}' and '{TypeFacts.Display(r)}'{hint}");
        return LyrType.Error;
    }
}
