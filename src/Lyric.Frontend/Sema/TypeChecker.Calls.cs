using System.Numerics;
using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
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

    /// <summary>
    /// <c>E.M { x = 1 }</c> as a block's last expression reads as a trailing block that assigns, which
    /// no variant takes. Said once, with the parentheses that make it the initializer; <c>null</c> where
    /// the call is no such thing. With two fields or more the parser says it.
    /// </summary>
    private LyrType? FieldReadAsBlock(CallExpr call, SymbolTable scope, SymbolTable calleeScope, LyrType? expected)
    {
        if (call.Arguments is not [LambdaExpr { Form: LambdaForm.Trailing, Body: AssignExpr { Operator: null, Target: IdentifierExpr field } assigned } block]
            || block.Parameters.Any(p => !p.Implicit))
            return null;
        var variant = call.Callee switch
        {
            ImplicitMemberExpr im => EnumFromExpected(expected)?.def.Members.LookupLocal(im.Name),
            MemberExpr when NamePath(call.Callee) is { } names => ResolveInitTargetForRewrite(names, calleeScope, call.Span),
            _ => null,
        };
        if (variant is not EnumVariantSymbol { Declaration: EnumVariant { StructFields: not null } }) return null;
        CheckExpr(assigned.Value, scope);
        _de.Report(new Diagnostic("LYR-SEM0031", Severity.Error, call.Span,
            $"'{variant.Name}' takes its fields in braces, and a '{{' in this place is read as a block — "
            + $"write the variant in parentheses, '({_comp.TextOf(call.Callee.Span)} {{ {field.Name} = … }})'",
            [DiagnosticNote.Suggest("put it in parentheses",
                new Replacement(call.Span, $"({_comp.TextOf(call.Span)})", Applicability.Safe))]));
        return LyrType.Error;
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

    /// <summary><c>f(a &lt; b, c &gt; (d))</c> is a call of <c>a</c> with type arguments (02 §7 rule 1):
    /// the message says how it was read, and where it is two comparisons — more than one type
    /// argument — offers the parentheses that make the first one a comparison again.</summary>
    private LyrType ReportReadAsTypeArguments(CallExpr call, LyrType calleeType, TypeNode[] read)
    {
        // the comparison begins where the call does and ends with the first type argument; behind an
        // operator the parentheses would take too little, '(x + a < b)' being meant
        var note = read is [NamedType { TypeArguments.Length: 0 } or ArrayType, _, ..]
            && _comp.TextOf(new Span(call.Span.File, 0, call.Span.Start)).TrimEnd() is [.., '(' or ',' or '[' or '{' or '=']
            && new Span(call.Span.File, call.Span.Start, read[0].Span.End) is var comparison
                ? DiagnosticNote.Suggest("to compare, put the comparison in parentheses",
                    new Replacement(comparison, $"({_comp.TextOf(comparison)})", Applicability.NeedsReview))
                : DiagnosticNote.Help("where '<' compares, put the comparison in parentheses");
        _de.Report("LYR-SEM0013", Severity.Error, call.Span,
            $"'{TypeFacts.Display(calleeType)}' is not callable — '<' … '>' before '(' is read as the type arguments of a call",
            note);
        return LyrType.Error;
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

    // --- calls, members, struct initializers, composites ---

    // Two phases: type the non-lambda arguments eagerly, infer the type arguments from them, then
    // check the lambdas with the substituted parameter type as context — their actual type binds the
    // remaining type arguments, such as U from the lambda return.
    /// <param name="expected">The expected type of the CALL. Needed for an enum variant alone:
    /// 'let o: Opt&lt;int&gt; = Opt.Some(7);' names the instance only on the left.</param>
    /// <summary>
    /// <c>f(line = 3)</c> for <c>f(line: 3)</c>: an argument that assigns to a name nobody can
    /// assign to — none, a parameter, a <c>let</c> — is a named argument written with the
    /// initializer's '='. Said once, and checked as the named argument it was meant to be.
    /// </summary>
    private CallExpr MeantAsNamed(CallExpr call, SymbolTable scope)
    {
        Expr[]? arguments = null;
        string?[]? names = null;
        for (var i = 0; i < call.Arguments.Length; i++)
        {
            if (call.Arguments[i] is not AssignExpr { Operator: null, Target: IdentifierExpr target } assign
                || call.ArgumentNames is { } given && i < given.Length && given[i] is not null
                || NameOf(target, scope) is not (null or ParameterSymbol { IsPlace: false }
                    or LocalSymbol { IsMutable: false, Declaration: BindingStmt { Initializer: not null } }))
                continue;
            arguments ??= [.. call.Arguments];
            names ??= call.ArgumentNames is { } all ? [.. all] : new string?[call.Arguments.Length];
            arguments[i] = assign.Value;
            names[i] = target.Name;
            var sign = new Span(target.Span.File, target.Span.Start, assign.Value.Span.Start);
            // Said once the call has been checked: a callee with no such parameter has the one
            // message that says both.
            _assigningArguments[assign.Value] = new Diagnostic("LYR-SEM0119", Severity.Error, assign.Span,
                $"'{target.Name} = …' assigns; a named argument is written '{target.Name}: …'",
                [DiagnosticNote.Suggest("name the argument",
                    new Replacement(sign, $"{target.Name}: ", Applicability.NeedsReview))]);
        }
        return arguments is null ? call : call with { Arguments = arguments, ArgumentNames = names };
    }

    /// <summary>The message of an argument <see cref="MeantAsNamed"/> read as a named one, by the value
    /// that stays in the call, until the call has been checked.</summary>
    private readonly Dictionary<Expr, Diagnostic> _assigningArguments = new(ReferenceEqualityComparer.Instance);

    private LyrType CheckCall(CallExpr call, SymbolTable scope, LyrType? expected = null)
    {
        call = MeantAsNamed(call, scope);
        foreach (var argument in call.Arguments)
            if (argument is UnaryExpr { Operator: UnaryOp.Place }) _argumentMarks.Add(argument);
        var type = CheckCallAsMeant(call, scope, expected);
        foreach (var argument in call.Arguments)
            if (_assigningArguments.Remove(argument, out var assigns)) _de.Report(assigns);
        return type;
    }

    private LyrType CheckCallAsMeant(CallExpr call, SymbolTable scope, LyrType? expected)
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
        if (FieldReadAsBlock(call, scope, calleeScope, expected) is { } refused) return refused;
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
            foreach (var a in call.Arguments) // type them anyway, to avoid follow-up errors
                // where the callee is unknown, so is what a lambda would be given: said once, at the callee
                if (calleeType.IsError && a is LambdaExpr lambda)
                    CheckExpr(a, scope, new FnType([.. lambda.Parameters.Select(_ => LyrType.Error)], LyrType.Error));
                else CheckOrphanArgument(a, scope);
            if (calleeType.IsError) return LyrType.Error;
            if (call.TypeArguments is not { Length: > 0 } read)
                return Report(call.Span, "LYR-SEM0013", $"'{TypeFacts.Display(calleeType)}' is not callable");
            return ReportReadAsTypeArguments(call, calleeType, read);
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
                argTypes[i] = given is UnaryExpr { Operator: UnaryOp.Place } mark
                    ? fn.PlaceAt(i) ? CheckPlaceArgument(mark, scope)
                    : CheckMarked(mark, scope, fn, decl, i, ConcreteExpectation(expecting, decl, i, Spreads(call, given)))
                    : CheckExpr(given, scope, ConcreteExpectation(expecting, decl, i, Spreads(call, given)));

        // 'typeIdOf' asks about a value: an optional may be none, and is unpacked first
        if (fsym is { Name: "typeIdOf", Home.FullName: "std.core" } && argTypes is [Optional { } absent])
            _de.Report("LYR-SEM0246", Severity.Error, call.Arguments[0].Span,
                $"'typeIdOf' takes a value, and '{TypeFacts.Display(absent)}' may hold none; unpack it first");

        // Phase B: type arguments from the eagerly typed arguments.
        var substituted = fn;
        int? missingTypeArgs = null;
        Span lastWrittenTypeArg = default;
        if (inferable.Length > 0)
        {
            map ??= new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
            if (fsym is { Generics: [var first, ..] } && _givenTypeArgument.TryGetValue(call, out var fixedArgument))
                map[first] = fixedArgument;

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
                    // 'p.cast<Hwnd>()' makes a pointer to a 'Hwnd' and no value of it, so a C type
                    // without content may be written there
                    _behindPointer = fsym.Name == "cast" && call.Callee is MemberExpr { Target: var pointer }
                        && _result.TypeOf(pointer) is { } held && PointerTypes.TryRead(held, out _, out _);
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
                InferFromLiteral(fn.Parameters[i], args[i]!, map, scope);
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
        InlineArrayOf ia => ia.Param is not null || MentionsTypeParam(ia.Element),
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
                // an array or a view where a C function takes a pointer: its first element's
                // address, for the call
                if ((decl?.Extern is { Abi: "C" } || fn.IsC) && argTypes[i] is { IsError: false } viewed
                    && ViewForPointer(a, viewed, fn.Parameters[i]))
                    continue;
                // an address handed to C is good for the call; one handed to Lyric is the
                // program's word that nothing keeps it too long
                if (a is UnaryExpr { Operator: UnaryOp.Place } && _result.IsAddress(a)
                    && !(decl?.Extern is { Abi: "C" } || fn.IsC))
                    AddressInUnsafe(a.Span);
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
                        Written("to hand the array on as the rest, spread it: write '...' behind the argument", a, "..."));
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
                WarnOfPointee(handed, a.Span);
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
                var assigned = _assigningArguments.Remove(argument);
                _de.Report("LYR-SEM0119", Severity.Error, argument.Span,
                    $"'{decl.Name}' has no parameter '{name}' — its parameters are "
                    + string.Join(", ", parameters.Select(p => $"'{p.Name}'"))
                    + (assigned ? ", and a named argument is written 'name: …'" : ""));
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
                // the mark is written before the name; only where the name is written (not a pattern, not a block's
                // own 'it') is there a place to put it
                // a bare 'p => …' has no list to hold the mark: it is written with one, '(&p) => …'
                var bare = lam.Form == LambdaForm.Bare;
                var marked = bare ? $"(&{p.Name})" : $"&{p.Name}";
                DiagnosticNote[] mark = expFn.PlaceAt(i) && !p.Implicit && p.Pattern is null && p.Span.File.IsValid
                    ? [DiagnosticNote.Suggest($"write '{marked}'",
                        bare
                            ? new Replacement(p.Span, marked, Applicability.Safe)
                            : new Replacement(new Span(p.Span.File, p.Span.Start, p.Span.Start), "&", Applicability.Safe))]
                    : [];
                _de.Report("LYR-SEM0157", Severity.Error, p.Span, !expFn.PlaceAt(i)
                    ? $"'&{p.Name}' takes a place, and the function expected here is handed a value"
                    : p.Implicit
                        ? "this block is handed a place — name the parameter and mark it, '{ &n => … }', so the body shows what it may write"
                        : p.Pattern is not null
                            ? "this parameter is handed a place, and a pattern binds values — name it and mark it, '&pair'"
                            : $"'{p.Name}' is handed a place: write '{marked}', so the body shows what it may write", mark);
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

    /// <summary>Every callee a call names: an 'inline fn' is called, never a value.</summary>
    private readonly HashSet<Expr> _callees = new(ReferenceEqualityComparer.Instance);

    /// <summary>Says something at a place of a module's own file, whichever pass says it: it is that module's.</summary>
    private void SayAt(Span at, Action say)
    {
        var saved = _result.Writing;
        _result.Writing = _comp.Modules.FirstOrDefault(m => _comp.AstOf(m).Span.File == at.File) ?? saved;
        try { say(); }
        finally { _result.Writing = saved; }
    }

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
        foreach (var (node, symbol) in _result.OwnReferencesIn(_scope))
            if (symbol is FunctionSymbol { Declaration: FunctionDecl { IsInline: true } } called && node is Expr used
                && !_callees.Contains(used))
                SayAt(used.Span, () => _de.Report("LYR-SEM0183", Severity.Error, used.Span,
                    $"'{called.Name}' is an inline function: it is called, and set in place there — it is no value"));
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
                    else if (ChecksFile(fn.NameSpan.File)) SayAt(fn.NameSpan, () => _de.Report("LYR-SEM0184", Severity.Error, fn.NameSpan, $"'{fn.Name}' cannot be inline — {why}"));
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
                    && ChecksFile(id.Span.File)
                    && !(parent is CallExpr c && ReferenceEquals(c.Callee, id))
                    && !(parent is CallExpr passed && InlineOf(TargetSymbol(passed.Callee)) is not null))
                    SayAt(id.Span, () => _de.Report("LYR-SEM0181", Severity.Error, id.Span,
                        $"'{id.Name}' is set in place at every call of '{fn.Name}' — it is called here, not kept, returned or captured"));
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
                {
                    if (ChecksFile(at.Span.File)) SayAt(at.Span, () => _de.Report("LYR-SEM0182", Severity.Error, at.Span,
                        $"'{to.Name}' is an inline function this call reaches again — it would be set in place without end"));
                }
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
        InlineArrayOf ia => ia.Param is not null || ContainsTypeParam(ia.Element),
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
                        // a local constant is its value, nothing a closure holds
                        && sym is not LocalSymbol { Declaration: BindingStmt { IsConst: true } }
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
                case ComptimeAssertStmt a: WalkNode(a.Condition); return;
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

}
