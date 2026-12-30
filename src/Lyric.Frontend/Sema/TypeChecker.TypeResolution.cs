using System.Numerics;
using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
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
        // what stands directly behind a pointer may be a type without content; what stands in it
        // may not
        var behind = _behindPointer;
        _behindPointer = false;
        try { return ResolveTypeInner(node, scope, behind); }
        finally { _depth--; }
    }

    /// <summary>Set for the one type a pointer points at, while it is resolved.</summary>
    private bool _behindPointer;

    /// <summary>Whether a type is a C struct of which only the name is known.</summary>
    internal static bool IsOpaque(LyrType type) =>
        type is NamedRef { Symbol.Declaration: StructDecl { OpaqueIn: not null } };

    /// <summary>Whether the name of a length means, in this scope, the constant its value was
    /// read from. The values are read before any scope exists; a nearer name of another kind — a
    /// parameter, a pattern's binding, a type — must never be passed over for a number further
    /// out.</summary>
    private static bool MeansTheConstantRead(NamedLength length, SymbolTable scope)
    {
        static Symbol? Behind(Symbol? symbol)
        {
            while (symbol is ImportBindingSymbol import) symbol = import.Target;
            return symbol;
        }

        var meant = Behind(scope.Lookup(length.Path[0]));
        // a signature is read in a scope without the module's names
        if (meant is null) return true;
        for (var i = 1; i < length.Path.Length; i++)
            meant = Behind(meant switch
            {
                ModuleSymbol module => module.Members.LookupLocal(length.Path[i]),
                TypeSymbol type => type.Members.LookupLocal(length.Path[i]),
                _ => null,
            });
        return meant switch
        {
            // by its place: a body parsed again has nodes of its own for the same declaration
            LocalSymbol local => local.Declaration is BindingStmt declared && length.Constant is { } read && declared.Span == read.Span,
            GlobalSymbol global => ReferenceEquals(global, length.Symbol),
            _ => false,
        };
    }

    private LyrType ResolveTypeInner(TypeNode node, SymbolTable scope, bool behind)
    {
        switch (node)
        {
            case ValueTypeNode { Value: IntLiteralExpr literal }:
                if (literal.Suffix is not null || literal.Value > long.MaxValue)
                    return Report(node.Span, "LYR-SEM0245", "a value argument is an 'int'");
                return new ValueArg((long)literal.Value);
            case NamedType n:
                if (ConstantArgument(n, scope) is { } constantValue) return constantValue;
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
                    if (n.Path.Length == 2 && reached is AssocOf { Instance: { } asked }) _result.RecordPathInstance(n, asked);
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
                if (sym is GenericParamSymbol { ValueType: not null } && !n.IsArgument)
                    return Report(nNameAt, "LYR-SEM0245", $"'{sym.Name}' is a value parameter, no type");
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
                if (!behind && sym is TypeSymbol { Declaration: StructDecl { OpaqueIn: not null } } opaque)
                    return Report(nNameAt, "LYR-SEM0099",
                        $"'{opaque.Name}' is a C type without content: nothing holds a value of it — "
                        + $"it stands behind a pointer, '*{opaque.Name}' or '*mut {opaque.Name}'");
                if (sym is TypeSymbol { Kind: TypeSymbolKind.Alias })
                    _behindPointer = behind;
                if (sym is TypeSymbol { Kind: TypeSymbolKind.Alias } aliased)
                    return ExpandAlias(aliased, scope, n, n.Span);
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
            case PointerType pointer:
            {
                _behindPointer = true;
                var pointee = ResolveType(pointer.Inner, scope);
                return PointerTypes.Definition(_comp, pointer.Mutable) is { } definition
                    ? new GenericInstance(definition, [pointee])
                    : LyrType.Error; // without the library there is no pointer, which was reported
            }
            case ArrayType { Length: { } n } ia:
                if (ia.LengthName is { } length && !MeansTheConstantRead(length, scope))
                    return Report(length.Span, "LYR-SEM0244",
                        $"'{string.Join('.', length.Path)}' is no 'const' here: a length means what the name means "
                        + "in an expression at its place");
                // the resolver folded the constant; here it is named, so that it is not unused
                if (ia.LengthName is { } named && scope.Lookup(named.Path[0]) is { } head)
                {
                    _binding.MarkQualifier(named.Span.File, head);
                    _result.BindRef(ia, named.Symbol as Symbol ?? head);
                }
                return new InlineArrayOf(ResolveType(ia.Element, scope), n);
            case ArrayType { LengthName.Path: [var parameterName] } sized
                    when (_binding.Resolve(sized) ?? scope.Lookup(parameterName)) is GenericParamSymbol { ValueType: not null } parameter:
                if (!parameter.UsedAsLength) _result.LengthFound(parameter, _result.Writing);
                _result.BindRef(sized, parameter);
                return new InlineArrayOf(ResolveType(sized.Element, scope), 0, parameter);
            // A length written by a name that has no value is never a 'T[]'. With lengths still to
            // be computed this check is one of a first round, whose messages are taken back.
            case ArrayType { LengthName: { } unread } when _comp.PendingLengths.Count == 0:
                if (_de.ErrorCount == 0)
                    _de.Report("LYR-SEM0244", Severity.Error, unread.Span,
                        $"the length '{string.Join('.', unread.Path)}' has no value here");
                return LyrType.Error;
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
        var written = use is null ? [] : WithValueNames(alias.Generics, use);
        if (use?.ArgumentNames is { } names && names.Where((fixes, i) => fixes is not null && written[i] is not NamedArgumentNode).Any())
        {
            Report(span, "LYR-SEM0128", $"the alias '{alias.Name}' declares no associated type to fix — it names a type, and fixes go to that one");
            return null;
        }
        written = InOrder(alias.Name, alias.Generics, written, span);
        var args = FillDefaults(alias, written.Where(a => !IsPlaceholder(a)).Select(a => ResolveType(a, scope)).ToArray());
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
        CheckConstraints(alias.Generics, args, aliasAt, writtenArgs: written);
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
        var written = WithValueNames(ts.Generics, n);
        var named = new List<TypeNode>();
        var unnamed = new List<TypeNode>();
        for (var i = 0; i < written.Length; i++)
        {
            if (written[i] is NamedArgumentNode) { named.Add(written[i]); continue; }
            if (named.Count > 0 && n.ArgumentNames?[i] is null) { named.Add(written[i]); continue; }
            _behindPointer = PointerTypes.IsPointer(ts);
            var resolved = ResolveType(n.TypeArguments[i], scope);
            if (n.ArgumentNames is { } names && i < names.Length && names[i] is { } fixes)
            {
                if (ts.Kind == TypeSymbolKind.Interface && FindAssociated(ts, fixes) is { } member)
                {
                    if (resolved is NeverType && !NeverMayAnswer(member)) RefuseNever(member, n.TypeArguments[i].Span);
                    (fixations ??= new()).Add((member, resolved));
                }
                else // reported, and the type read without it: no follow-up errors
                    Report(n.TypeArguments[i].Span, "LYR-SEM0128",
                        $"'{ts.Name}' declares no associated type '{fixes}' to fix");
                continue;
            }
            if (resolved is NeverType && positional.Count < ts.Generics.Length)
                CheckNeverArgument(ts.Generics[positional.Count], n.TypeArguments[i].Span);
            positional.Add(resolved);
            unnamed.Add(n.TypeArguments[i]);
        }
        var ordered = n.TypeArguments;
        if (named.Count > 0)
        {
            ordered = InOrder(ts.Name, ts.Generics, [.. unnamed, .. named], n.Span).Where(a => !IsPlaceholder(a)).ToArray();
            positional = ordered.Select(a => ResolveType(a, scope)).ToList();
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
                 && (CheckConstraints(ts.Generics, args, nNameAt, writtenArgs: ordered) || !_de.IsMuted))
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
    private Symbol? NameOf(IdentifierExpr id, SymbolTable scope)
    {
        // a name a 'quote', or a synthesized block, wrote is its module's, not the site's
        if (id.QuotedFrom is { } from && HomeScope(from) is { } home) scope = home;
        return _compilerWritten.Contains(id)
            ? CoreMember(id.Name, internals: true) ?? scope.Lookup(id.Name)
            : scope.Lookup(id.Name) ?? ImplicitMember(id, id.Name);
    }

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
        ["Deprecated", "AlwaysInline", "NoInline", "Cold", "MustUse", "NonExhaustive", "callerLine", "callerFile", "Allow", "Warn", "Deny", "When", "Shared", "SeesConformer", "Layout", "Export", "Packed", "Align"];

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
        // '+' joins two arrays; a view is copied into one first
        var view = b.Operator != BinaryOp.Add ? null
            : l is ArrayOf left && CopiedElement(r) is { } rightElement && LyrType.Equal(left.Element, rightElement) ? b.Right
            : r is ArrayOf right && CopiedElement(l) is { } leftElement && LyrType.Equal(right.Element, leftElement) ? b.Left
            : null;
        var viewType = view is null ? null : view == b.Right ? r : l;
        _de.Report("LYR-SEM0003", Severity.Error, b.Span,
            $"operator '{OperatorText(b.Operator)}' is not applicable to '{TypeFacts.Display(l)}' and '{TypeFacts.Display(r)}'{hint}",
            view is null ? [] : [Written($"'+' joins two arrays — copy the view into one with '{CopySuffix(viewType!)}'", view, CopySuffix(viewType!))]);
        return LyrType.Error;
    }
}
