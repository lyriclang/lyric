using System.Numerics;
using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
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
        if (PointeeField(baseType, mem, instMemberAt) is { } reached) return reached;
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
            [.. new[] { hiddenHere ?? HiddenBlockMember(baseType, mem.Member) ?? UnloadedBlockMember(baseType, mem.Member), ImportNote(unimported),
                PointeeHelp(baseType, mem.Member) }.OfType<DiagnosticNote>()]);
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
    // A member that was refused stays an error: '?<error>' would be refused again where it is called.
    private static LyrType Optionalized(LyrType t) => t is Optional || t.IsError ? t : new Optional(t);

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
                    Written($"copy it first: '{_comp.TextOf(mem.Target.Span)}.toArray().{mem.Member}(…)'", mem.Target, ".toArray()"));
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
            if (receiver is SliceOf { ReadOnly: true } onlyRead && BlockTargetType(block) is SliceOf { ReadOnly: false }
                && _comp.HoldsBorrowsIn(span.File))
                _de.Report(new Diagnostic("LYR-SEM0247", Severity.Error, span,
                    $"'{mem.Member}' is a method of 'Slice<mut T>', and this view is only read",
                    onlyRead.WriteNote() is { } note ? [note] : null));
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
            SliceOf s => s with { Element = Fix(s.Element) },
            InlineArrayOf ia => new InlineArrayOf(Fix(ia.Element), ia.Length),
            TupleOf tu => new TupleOf(tu.Elements.Select(Fix).ToArray()) { Labels = tu.Labels },
            FnType f => new FnType(f.Parameters.Select(Fix).ToArray(), Fix(f.Return)) { Throws = ThrownAfter(f.Throws.Select(Fix)), Places = f.Places, Kept = f.Kept, Written = f.Written, IsC = f.IsC },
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
    private Replacement? ImportFix(string module, Applicability applicability = Applicability.Safe)
    {
        if (_currentModule is not { } current || _comp.Unwatched(current) || _comp.IsNative(current)) return null;
        return ImportSite.Import(_comp.Sources, _comp.AstOf(current), module, applicability);
    }

    /// <summary>The import a function of <c>std.core</c> needs that the preamble does not bind, as
    /// <c>arrayOf</c>; <c>null</c> for a name it has no public function of. Safe where the name is
    /// written and unknown; where a message only advises the function, the import repairs nothing by
    /// itself and waits for the reader.</summary>
    private DiagnosticNote? CoreImport(string name, Applicability applicability = Applicability.Safe) =>
        _comp.FindModule(["std", "core"])?.Members.LookupLocal(name) is FunctionSymbol found
        && _currentModule is { } from && _comp.Visible(found, from) && ImportFix($"std.core {{ {name} }}", applicability) is { } write
            ? DiagnosticNote.Suggest($"write 'import std.core {{ {name} }};'", write)
            : null;

    /// <summary>The import a print function of <c>std.io</c> needs, which the preamble does not
    /// bind: <c>println</c> is the first name a program of another language writes.</summary>
    private DiagnosticNote? PrintImport(string name) =>
        name is "println" or "print" or "eprintln" or "eprint" && ImportFix($"std.io {{ {name} }}") is { } write
            ? DiagnosticNote.Suggest($"write 'import std.io {{ {name} }};'", write)
            : null;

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
        var hidden = HiddenCandidate(ts, member, out var unimported) ?? HiddenBlockMember(receiver, member) ?? UnloadedBlockMember(receiver, member);
        var near = NameSuggestion.Note(member, MemberFacts
            .OfInstance(_comp, _binding, ts, _currentModule)
            .Select(candidate => candidate.Symbol.Name));
        DiagnosticNote[] notes = [.. new[] { hidden, ImportNote(unimported), near }.Where(n => n is not null).Select(n => n!.Value)];
        _de.Report("LYR-SEM0012", Severity.Error, span, $"'{PointerTypes.Shown(ts)}' has no member '{member}'" + RecordNote(member, ts), notes);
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

}
