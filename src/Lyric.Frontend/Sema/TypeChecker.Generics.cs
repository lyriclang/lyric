using System.Numerics;
using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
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
            InlineArrayOf { Param: { } length } ia when map.TryGetValue(length, out var given) => given switch
            {
                // no length: said where the value is written
                ValueArg v when v.Value <= 0 || v.Value > int.MaxValue => LyrType.Error,
                ValueArg v => new InlineArrayOf(Substitute(ia.Element, map, keepSet: false, resolvedTypes), (int)v.Value),
                TypeParamType forwarded => new InlineArrayOf(Substitute(ia.Element, map, keepSet: false, resolvedTypes), 0, forwarded.Param),
                _ => new InlineArrayOf(Substitute(ia.Element, map, keepSet: false, resolvedTypes), ia.Length, length),
            },
            InlineArrayOf ia => ia with { Element = Substitute(ia.Element, map, keepSet: false, resolvedTypes) },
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
            AssocOf a => ResolveAssociated(Substitute(a.Base, map, keepSet: false, resolvedTypes), a.Member,
                a.Instance is { } asked ? Substitute(asked, map, keepSet: false, resolvedTypes) : InstanceFromMap(a.Member, map), resolvedTypes),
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
            case TypeParamType or AssocOf: return Open(@base, member, instance);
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
            default: return Open(@base, member, instance);
        }
    }

    /// <summary><c>T.Item</c> while <c>T</c> is open, keeping the instance it is asked of.</summary>
    private static AssocOf Open(LyrType @base, AssociatedTypeSymbol member, LyrType? instance) =>
        new(@base, member)
        {
            Instance = instance is GenericInstance { Arguments.Length: > 0 } of && ReferenceEquals(of.Definition, member.Owner)
                ? WithoutFixations(of)
                : null,
        };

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
    private (AssociatedTypeSymbol Member, LyrType Type, LyrType At)[] FixationsOf(NamedType constraint, GenericParamSymbol gp)
    {
        if (Conformance.InterfaceOf(constraint, _binding) is not { } iface) return [];
        var closure = InterfaceClosure(iface, ResolveType(constraint, _currentModule?.Members ?? _comp.Builtins)).ToList();
        var selves = SelvesOf(closure, new TypeParamType(gp));
        var all = new List<(AssociatedTypeSymbol, LyrType, LyrType)>();
        foreach (var (_, instance) in closure)
            if (instance is GenericInstance { Fixations: { Length: > 0 } written })
                foreach (var (member, type) in written)
                    all.Add((member, Substitute(type, selves), Substitute(WithoutFixations(instance), selves)));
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
            AssocOf { Base: TypeParamType tp } a when FixedAnswer(tp.Param, a) is { } answer => answer,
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
    private LyrType? FixedAnswer(GenericParamSymbol gp, AssocOf asked)
    {
        foreach (var constraint in BoundsOf(gp))
            if (constraint is NamedType nt)
                foreach (var (fixedMember, answer, at) in FixationsOf(nt, gp))
                    if (ReferenceEquals(fixedMember, asked.Member)
                        && (asked.Instance is null || LyrType.Equal(at, asked.Instance))) return answer;
        return null;
    }

    /// <summary>The associated types of a type parameter's constraint, fixed at the constraint
    /// (<c>T :: [Iterator&lt;Item = int&gt;]</c>): <c>T.Item</c> is <c>int</c> wherever it stands.</summary>
    private static LyrType ApplyFixations(LyrType type, GenericParamSymbol gp,
        (AssociatedTypeSymbol Member, LyrType Type, LyrType At)[] fixations)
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
            if (!Checks(module)) continue;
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
            if (!ChecksBlock(i, block)) continue;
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
            if (!Checks(module)) continue;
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
                        if (Array.FindIndex(written, f => ReferenceEquals(f.Member, member)) is var listed && listed >= 0)
                            RefuseSecondAnswer(own, member, answer, written[listed].Type);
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

    /// <summary>A list that fixes an associated type has answered it: a <c>type</c> beside it that
    /// says another is refused (<c>LYR-SEM0042</c>), one that says the same is not.</summary>
    private void RefuseSecondAnswer(AssociatedTypeSymbol own, AssociatedTypeSymbol member, LyrType answer, LyrType listed)
    {
        if (answer.IsError || listed.IsError || LyrType.Equal(answer, listed)) return;
        _de.Report("LYR-SEM0042", Severity.Error, own.Declaration!.Span,
            $"'type {member.Name}' says '{TypeFacts.Display(answer)}', and the list fixes it to '{TypeFacts.Display(listed)}'");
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
            // 'Mul<float, Out = V>' answers 'Out' where it stands (05 §8 rule 3).
            var listed = Conformance.InterfaceOf(node, _binding) is not null
                && ResolveType(node, block?.MethodScope ?? _currentModule!.Members) is GenericInstance { Fixations: { } named }
                ? named : [];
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
                    LyrType? fixedTo = null;
                    if (Array.FindIndex(listed, f => ReferenceEquals(f.Member, member)) is var found && found >= 0)
                    {
                        fixedTo = Substitute(listed[found].Type, SelfMap(iface, SelfType(ts)));
                        if (toTarget is not null) fixedTo = Substitute(fixedTo, toTarget);
                    }
                    if (answer.bound is { } written)
                    {
                        var resolved = ResolveType(written, answers);
                        if (toTarget is not null) resolved = Substitute(resolved, toTarget);
                        if (fixedTo is not null) RefuseSecondAnswer(answer.own, member, resolved, fixedTo);
                        _result.BindAssociated(member, ts, instance, resolved, block);
                        _boundChecks.Add((member, resolved, SelfType(ts), answer.own.Declaration?.Span ?? NodeSpan(node), $"'{ts.Name}'"));
                        continue;
                    }
                    if (fixedTo is not null)
                    {
                        _result.BindAssociated(member, ts, instance, fixedTo, block);
                        _boundChecks.Add((member, fixedTo, SelfType(ts), NodeSpan(node), $"'{ts.Name}'"));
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
                    : BoundsOf(gp).OfType<NamedType>().SelectMany(c => ClosureOfNode(c).Select(p => p.iface));
                foreach (var iface in interfaces)
                    if (iface.Members.LookupLocal(name) is AssociatedTypeSymbol member)
                        return gp.SelfOf is null
                            ? AskedOf(gp, iface, member, span)
                            : new AssocOf(new TypeParamType(gp), member);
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

    /// <summary><c>T.Item</c> of the conformance a constraint of <c>T</c> names. Two constraints naming
    /// two instances of the interface have two answers, and the path says neither
    /// (<c>LYR-SEM0128</c>) unless both fix it alike.</summary>
    private LyrType AskedOf(GenericParamSymbol gp, TypeSymbol iface, AssociatedTypeSymbol member, Span span)
    {
        var instances = new List<(LyrType At, LyrType? Fixed)>();
        foreach (var constraint in BoundsOf(gp))
        {
            if (constraint is not NamedType nt || Conformance.InterfaceOf(nt, _binding) is not { } direct) continue;
            var closure = InterfaceClosure(direct, ResolveType(nt, _currentModule?.Members ?? _comp.Builtins)).ToList();
            var selves = SelvesOf(closure, new TypeParamType(gp));
            foreach (var (part, instance) in closure)
            {
                if (!ReferenceEquals(part, iface)) continue;
                var at = Substitute(WithoutFixations(instance), selves);
                var fixedTo = FixationsOf(nt, gp).FirstOrDefault(f => ReferenceEquals(f.Member, member) && LyrType.Equal(f.At, at)).Type;
                var known = instances.FindIndex(i => LyrType.Equal(i.At, at));
                if (known < 0) instances.Add((at, fixedTo));
                else if (instances[known].Fixed is null) instances[known] = (at, fixedTo);
            }
        }
        if (instances.Count > 1
            && !instances.All(i => i.Fixed is { } f && LyrType.Equal(f, instances[0].Fixed ?? LyrType.Error)))
            return Report(span, "LYR-SEM0128",
                $"'{gp.Name}.{member.Name}' is ambiguous: "
                + string.Join(" and ", instances.Select(i => $"'{TypeFacts.Display(i.At)}'"))
                + $" each answer '{member.Name}' — fix it in the constraints, '{member.Name} = …'");
        return Open(new TypeParamType(gp), member, instances.Count > 0 ? instances[0].At : null);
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
            // 'T[N]' binds 'N' to the length the argument has
            case InlineArrayOf { Param: { } length } pi when arg is InlineArrayOf ai:
                map.TryAdd(length, ai.Param is { } forwarded ? new TypeParamType(forwarded) : new ValueArg(ai.Length));
                UnifyInfer(pi.Element, ai.Element, map, argSpan);
                break;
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
            // '*mut int' where '*T' is asked binds 'T' with 'int', as the coercion will read it.
            // Where '*void' is asked nothing is left to bind.
            case GenericInstance pp when PointerTypes.TryRead(pp, out var wantedPointee, out _)
                && PointerTypes.TryRead(arg, out var givenPointee, out _):
                UnifyInfer(wantedPointee, givenPointee, map, argSpan);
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
    private static bool HasOpenParam(LyrType t, Dictionary<GenericParamSymbol, LyrType> map) =>
        ParamsIn(t).Any(p => !map.ContainsKey(p));

    /// <summary>Every type and value parameter a type names, wherever it stands in it.</summary>
    internal static IEnumerable<GenericParamSymbol> ParamsIn(LyrType type)
    {
        IEnumerable<LyrType> parts = type switch
        {
            AssocOf a => a.Instance is { } asked ? [a.Base, asked] : [a.Base],
            Optional o => [o.Inner],
            ArrayOf a => [a.Element],
            SliceOf s => [s.Element],
            InlineArrayOf ia => [ia.Element],
            TupleOf tu => tu.Elements,
            FnType f => [.. f.Parameters, f.Return, .. f.Throws],
            GenericInstance g => [.. g.Arguments, .. g.Fixations?.Select(f => f.Type) ?? [],
                .. g.Throws is { } thrown ? new[] { thrown } : []],
            RangeOf r => [r.Element],
            CoroutineOf c => [c.Yield, c.Result, .. c.Throws],
            ThrownSet set => set.Members,
            _ => [],
        };
        if (type is TypeParamType tp) yield return tp.Param;
        if (type is InlineArrayOf { Param: { } length }) yield return length;
        foreach (var part in parts)
            foreach (var param in ParamsIn(part))
                yield return param;
    }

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
            if (!CheckValueArgument(generics[i], args[i], argAt)) met = false;
            else if (generics[i].ValueType is null) met &= CheckSatisfies(generics[i], args[i], map, argAt);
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

            // an interface bound to a parameter may be what a test against the parameter asks about
            if (TypeFacts.KindOf(arg) == TypeSymbolKind.Interface && !MentionsTypeParam(arg))
                _result.AskedInterfaces.AddDistinct(known => LyrType.Equal(known, arg), arg);
            if (Satisfies(arg, iface, wanted)) continue;

            met = false;
            _de.Report(new Diagnostic("LYR-SEM0028", Severity.Error, span,
                $"type '{TypeFacts.Display(arg)}' does not satisfy constraint "
                + $"'{TypeFacts.Display(wanted)}' on '{param.Name}'")
            {
                Labels = c.Span.File.IsValid ? [new LabeledSpan(c.Span, $"constraint on '{param.Name}' declared here")] : null,
            });
        }
        if (met && param.Constraints.Length > 0)
            _heldUnsettled?.Add((_currentModule, param, arg, new(substitution, ReferenceEqualityComparer.Instance), span, [.. _assumedBounds]));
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
        // the empty interface asks nothing: a struct, a class, an enum and a built-in type
        // satisfy it undeclared, as their values are an 'Any' undeclared (05 §9 rule 1)
        if (IsAny(wanted) && (TypeFacts.SymbolOf(arg) is { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum }
                              || BoxesAsBuiltin(arg)))
            return true;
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

        TypeParamType tp => BoundsOf(tp.Param).Any(c =>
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
            if (block.Decl.Target is not NamedType { TypeArguments.Length: > 0 } && OpenParametersOf(block).Length == 0)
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
                    ? BoundsOf(here.Param).Any(c => Conformance.InterfaceOf(c, _binding) is { } has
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
        // Asked of the chain first: a block of std rarely gives the interface asked for, and resolving
        // its node and walking its parents made a scalar with many blocks costly at every question.
        if (Conformance.InterfaceOf(node, _binding) is not { } direct || !ChainOf(direct).Contains(iface)) return false;
        _result.InterfaceWalks++;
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
                    // A generic block answers in its own parameters: 'type Out = W<T>'.
                    if (!LyrType.Equal(Substitute(ResolveAssociated(self, member, Substitute(Substitute(declared, selfMap), ofInstance), _result), ofInstance),
                            Substitute(fixedTo, ofInstance))) { all = false; break; }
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

}
