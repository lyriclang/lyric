using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>
/// The borrow rules of edition 5.4, a walk of its own after the check, over the modules of that
/// edition alone. A view a function is handed is borrowed unless its parameter says <c>keep</c>:
/// it may be read, passed on and returned, and it may not be put where it outlives the call. A
/// struct, tuple, enum, optional or closure is as borrowed as what it holds. A
/// view of an array in the function's own frame is never taken at all (LYR-SEM0115, in every
/// edition), so a returned view is a caller's or a managed one.
///
/// <para>What it does not follow yet: a view declared in a block that ends before the variable
/// holding it, and an argument turned into an interface value.</para>
/// </summary>
internal sealed class BorrowAnalyzer(Compilation compilation, BindingResult binding, TypeResult types, DiagnosticEngine de,
    Func<LyrType, bool> mayHoldView)
{
    /// <summary>The locals that hold a borrowed view, each by its declaration, with the
    /// parameter the view came from.</summary>
    private readonly Dictionary<Node, string> _locals = new(ReferenceEqualityComparer.Instance);
    /// <summary>The parameters that are borrowed: the function's without <c>keep</c>, and those of
    /// the lambdas in it.</summary>
    private HashSet<Node> _borrowable = new(ReferenceEqualityComparer.Instance);
    private bool _thisBorrowed;
    private FunctionDecl? _function;
    private Dictionary<FunctionDecl, ExtendDecl>? _blocks;
    private bool _reporting;
    private bool _changed;
    /// <summary>With <see cref="Compilation.FollowKeeps"/>: the parameters and receivers a
    /// <c>keep</c> is about to be written on, which their callers are told of at once.</summary>
    private readonly HashSet<Node> _assumed = new(ReferenceEqualityComparer.Instance);
    private bool _assuming;
    /// <summary>Who calls a function, as the first walk of them all saw it: whom an assumed
    /// <c>keep</c> has walked again, and no one else.</summary>
    private readonly Dictionary<FunctionDecl, HashSet<FunctionDecl>> _callers = new(ReferenceEqualityComparer.Instance);
    private readonly Queue<FunctionDecl> _again = new();
    /// <summary>The methods of the package's own interfaces a method answers: what it keeps, they
    /// will say, and so will their callers.</summary>
    private readonly Dictionary<FunctionDecl, List<FunctionDecl>> _answers = new(ReferenceEqualityComparer.Instance);
    /// <summary>The methods that answer an interface of another package: their signature is that
    /// interface's, and no <c>keep</c> is offered in it.</summary>
    private readonly HashSet<FunctionDecl> _foreignBound = new(ReferenceEqualityComparer.Instance);
    /// <summary>The parameters of lambdas written for an expected function type: a <c>keep</c> at
    /// one would promise more than that type, so none is offered.</summary>
    private readonly HashSet<LambdaParam> _promised = new(ReferenceEqualityComparer.Instance);
    /// <summary>The package of the module being walked.</summary>
    private string? _package;

    public void Run()
    {
        FindBindings();
        // what a caller has to keep follows from what its callee will: found first, then said
        if (compilation.FollowKeeps)
        {
            _assuming = true;
            Modules();
            while (_again.TryDequeue(out var caller)) Function(caller);
            _assuming = false;
        }
        Modules();
    }

    private void Modules()
    {
        foreach (var module in compilation.Modules)
        {
            if (compilation.IsCached(module) || compilation.EditionOf(module) == Editions.Five) continue;
            _package = Compilation.PackageOf(module);
            foreach (var declaration in compilation.AstOf(module).Declarations) Declaration(declaration);
        }
    }

    /// <summary>Whether <c>lyric fix --edition</c> writes <c>keep</c> into the type a lambda is
    /// written for as well: one this package writes, where the next pass says so.</summary>
    private bool ToBeWritten(FnType expected) =>
        compilation.FollowKeeps && expected.Written is { } written && _package is { } package
        && compilation.Modules.Any(module => Compilation.PackageOf(module) == package
                                             && compilation.AstOf(module).Span.File == written.Span.File);

    private void FindBindings()
    {
        foreach (var module in compilation.Modules)
        {
            if (compilation.EditionOf(module) == Editions.Five) continue;
            var package = Compilation.PackageOf(module);
            var own = new HashSet<Node>(compilation.Modules.Where(m => Compilation.PackageOf(m) == package)
                .SelectMany(m => compilation.AstOf(m).Declarations), ReferenceEqualityComparer.Instance);
            foreach (var declaration in compilation.AstOf(module).Declarations)
            {
                var (faces, methods) = declaration switch
                {
                    ClassDecl c => (c.Interfaces, c.Members.OfType<FunctionDecl>()),
                    StructDecl s => (s.Interfaces, s.Members.OfType<FunctionDecl>()),
                    EnumDecl e => (e.Interfaces, e.Methods),
                    ExtendDecl x => (x.Interfaces, x.Methods),
                    _ => ([], Enumerable.Empty<FunctionDecl>()),
                };
                foreach (var face in faces)
                    if ((binding.Resolve(face) is ImportBindingSymbol import ? import.Target : binding.Resolve(face))
                        is TypeSymbol { Declaration: InterfaceDecl asked })
                        foreach (var method in methods)
                            foreach (var promised in asked.Members.OfType<FunctionDecl>().Where(m => m.Name == method.Name))
                                if (!own.Contains(asked)) _foreignBound.Add(method);
                                else if (_answers.TryGetValue(method, out var all)) all.Add(promised);
                                else _answers[method] = [promised];
            }
        }
    }

    private void Declaration(Node node)
    {
        if (node is FunctionDecl function) Function(function);
        else
            foreach (var child in AstChildren.Of(node))
                Declaration(child);
    }

    private void Function(FunctionDecl function)
    {
        if (function.Body is not { } body) return;
        _function = function;
        _locals.Clear();
        _borrowable = new HashSet<Node>(function.Parameters.Where(p => !p.IsKept), ReferenceEqualityComparer.Instance);

        _thisBorrowed = function.Keeps is not { This: true };

        // a loop hands a view from one round to the next, so the origins settle before anything is said
        _reporting = false;
        do
        {
            _changed = false;
            Walk(body);
        } while (_changed);
        _reporting = true;
        Walk(body);
        _reporting = false;
    }

    private void Walk(Node node)
    {
        switch (node)
        {
            // a lambda's parameters are lent by whoever calls it
            case LambdaExpr lambda:
                if (types.TypeOf(lambda) is FnType { Expected: { } expected } && !ToBeWritten(expected))
                    _promised.UnionWith(lambda.Parameters);
                var kept = types.TypeOf(lambda) is FnType typed ? typed.Kept : [];
                for (var i = 0; i < lambda.Parameters.Length; i++)
                    if (!(i < kept.Length && kept[i]))
                        _borrowable.Add(lambda.Parameters[i]);
                break;
            case MatchStmt match:
                foreach (var arm in match.Arms) Bind(arm.Pattern, OriginOf(match.Scrutinee));
                break;
            case MatchExpr match:
                foreach (var arm in match.Arms) Bind(arm.Pattern, OriginOf(match.Scrutinee));
                break;
            case DestructuringStmt parts:
                Bind(parts.Pattern, OriginOf(parts.Initializer));
                break;
            case LetPatternStmt let:
                Bind(let.Pattern, OriginOf(let.Initializer));
                break;
            case LetCondExpr let:
                Bind(let.Pattern, OriginOf(let.Initializer));
                break;
            case BindingStmt { Initializer: { } value } bound:
                if (OriginOf(value) is { } from)
                {
                    if (bound.Type is { } written && binding.Resolve(written) is TypeSymbol { Declaration: InterfaceDecl })
                        Kept(value, from, "an interface value");
                    else Note(bound, from);
                }
                break;
            case AssignExpr { Operator: null } assign:
                if (OriginOf(assign.Value) is { } origin) Assigned(assign, origin);
                break;
            case ArrayLitExpr array:
                foreach (var element in array.Elements)
                    if (OriginOf(element) is { } inside)
                        Kept(element, inside, "an array element");
                break;
            case StructInitExpr init when IsClass(types.TypeOf(init)):
                foreach (var field in init.Fields)
                    if (OriginOf(field.Value) is { } held)
                        Kept(field.Value, held, "a class field");
                break;
            case CallExpr call:
                Arguments(call);
                break;
        }

        foreach (var child in AstChildren.Of(node)) Walk(child);
    }

    /// <summary>Every name a pattern binds shows what the matched value showed.</summary>
    private void Bind(Node pattern, string? origin)
    {
        if (origin is null) return;
        Note(pattern, origin);
        foreach (var child in AstChildren.Of(pattern)) Bind(child, origin);
    }

    private void Assigned(AssignExpr assign, string origin) => Assigned(assign.Target, assign.Value, origin);

    private void Assigned(Expr target, Expr value, string origin)
    {
        switch (target)
        {
            case IndexExpr:
                Kept(value, origin, "an array element");
                break;
            case MemberExpr member when IsClass(types.TypeOf(member.Target)):
                Kept(value, origin, "a class field");
                break;
            case MemberExpr member when SymbolOf(member) is GlobalSymbol:
                Kept(value, origin, "a variable of the module or the type");
                break;
            // a field of a struct: whatever holds the struct holds the view
            case MemberExpr member:
                Assigned(member.Target, value, origin);
                break;
            case ThisExpr:
                Kept(value, origin, "the receiver, which is the caller's");
                break;
            case IdentifierExpr name:
                switch (SymbolOf(name))
                {
                    case GlobalSymbol:
                        Kept(value, origin, "a variable of the module");
                        break;
                    case LocalSymbol local when IsInterface(local.Type):
                        Kept(value, origin, "an interface value");
                        break;
                    case ParameterSymbol { IsPlace: true }:
                        Kept(value, origin, "the caller's variable");
                        break;
                    case { Declaration: { } declared }:
                        Note(declared, origin);
                        break;
                }
                break;
        }
    }

    private bool IsInterfaceType(TypeNode written)
    {
        if (written is NullableType optional) return IsInterfaceType(optional.Inner);
        var symbol = binding.Resolve(written);
        return (symbol is ImportBindingSymbol import ? import.Target : symbol) is TypeSymbol { Declaration: InterfaceDecl };
    }

    private void Arguments(CallExpr call)
    {
        if (SymbolOf(call.Callee) is not FunctionSymbol { Declaration: FunctionDecl callee })
        {
            // a function value says in its type what it keeps
            if (types.TypeOf(call.Callee) is not FnType { Kept: var mayKeep }) return;
            var parameters = ((FnType)types.TypeOf(call.Callee)).Parameters;
            for (var i = 0; i < call.Arguments.Length && i < parameters.Length; i++)
                if (i < mayKeep.Length && mayKeep[i] && OriginOf(call.Arguments[i]) is { } lent)
                    Kept(call.Arguments[i], lent, "a parameter the function's type marks 'keep'");
                else if (IsInterface(parameters[i]) && OriginOf(call.Arguments[i]) is { } boxed)
                    Kept(call.Arguments[i], boxed, "an interface value, as the function's parameter is one");
            return;
        }
        KeptTypes(call, callee);
        if (_assuming && _function is { } from)
        {
            if (!_callers.TryGetValue(callee, out var callers)) _callers[callee] = callers = new(ReferenceEqualityComparer.Instance);
            callers.Add(from);
        }
        if ((callee.Keeps is { This: true } || _assumed.Contains(callee)) && call.Callee is MemberExpr receiver
            && OriginOf(receiver.Target) is { } held)
            Kept(receiver.Target, held, $"'{callee.Name}', which keeps its receiver");
        for (var i = 0; i < call.Arguments.Length; i++)
        {
            var written = call.ArgumentNames?[i];
            var parameter = written is null
                ? callee.Parameters.ElementAtOrDefault(i) ?? callee.Parameters.LastOrDefault(p => p.IsEllipsis)
                : callee.Parameters.FirstOrDefault(p => p.Name == written);
            if (parameter is not null && (parameter.IsKept || _assumed.Contains(parameter)) && OriginOf(call.Arguments[i]) is { } origin)
                Kept(call.Arguments[i], origin, $"the parameter 'keep {parameter.Name}' of '{callee.Name}'");
            // an interface value is a heap value nothing follows: who holds it holds the view
            else if (parameter is not null && IsInterfaceType(parameter.Type) && OriginOf(call.Arguments[i]) is { } boxed)
                Kept(call.Arguments[i], boxed, $"an interface value, as the parameter '{parameter.Name}' of '{callee.Name}' is one");
        }
    }

    /// <summary><c>keep T</c> and <c>keep I.Item</c>: the callee keeps values of that type, taken
    /// from the source whose type is <c>T</c> or <c>I</c> — the receiver of a block's method, or the
    /// argument of that type parameter. A managed source meets it, and so does a type that cannot
    /// hold a view.</summary>
    private void KeptTypes(CallExpr call, FunctionDecl callee)
    {
        foreach (var kept in callee.Keeps?.Types ?? [])
        {
            if (kept is not NamedType { Path: var path } || path.Length > 2) continue;
            var index = Array.FindIndex(callee.Generics, g => g.Name == path[0]);
            GenericParam? parameter;
            Expr? source;
            LyrType type;
            if (index >= 0)
            {
                parameter = callee.Generics[index];
                var at = Array.FindIndex(callee.Parameters, p => p.Type is NamedType { Path: [var named] } && named == path[0]);
                source = at >= 0 && at < call.Arguments.Length ? call.Arguments[at] : null;
                var arguments = types.TypeArgumentsOf(call);
                type = index < arguments.Length ? arguments[index] : LyrType.Error;
            }
            else
            {
                parameter = BlockOf(callee)?.Generics.FirstOrDefault(g => g.Name == path[0]);
                source = call.Callee is MemberExpr member ? member.Target : null;
                type = source is null ? LyrType.Error : types.TypeOf(source);
            }
            if (parameter is null || source is null || ReadsStoredElements(source) || OriginOf(source) is not { } origin) continue;
            if (path.Length == 2)
            {
                if (Associated(parameter, path[1]) is not { } associated) continue;
                type = TypeChecker.ResolveAssociated(type, associated, null, types);
            }
            if (mayHoldView(type)) Kept(source, origin, $"what '{callee.Name}' keeps of it, '{string.Join('.', path)}'");
        }
    }

    /// <summary><c>xs.iter()</c> over a view or an array: what it yields stood in an array, and
    /// that is managed. Through an adapter the source is followed no further.</summary>
    private bool ReadsStoredElements(Expr source) =>
        source is CallExpr { Callee: MemberExpr { Member: "iter" } member } && types.TypeOf(member.Target) is SliceOf or ArrayOf;

    private AssociatedTypeSymbol? Associated(GenericParam parameter, string name) => parameter.Constraints
        .Select(c => binding.Resolve(c) is ImportBindingSymbol import ? import.Target : binding.Resolve(c))
        .OfType<TypeSymbol>()
        .Select(face => face.Members.LookupLocal(name))
        .OfType<AssociatedTypeSymbol>()
        .FirstOrDefault();

    private ExtendDecl? BlockOf(FunctionDecl method)
    {
        _blocks ??= compilation.Modules
            .SelectMany(module => compilation.AstOf(module).Declarations.OfType<ExtendDecl>())
            .SelectMany(block => block.Methods.Select(m => (m, block)))
            .ToDictionary(pair => pair.m, pair => pair.block, (IEqualityComparer<FunctionDecl>)ReferenceEqualityComparer.Instance);
        return _blocks.GetValueOrDefault(method);
    }

    private void Kept(Expr value, string origin, string where)
    {
        if (!_reporting) return;
        if (_assuming)
        {
            Assume(origin);
            return;
        }
        var from = origin == "this" ? "the receiver" : $"the parameter '{origin}'";
        de.Report(new Diagnostic("LYR-SEM0246", Severity.Error, value.Span,
            $"this view is borrowed from {from} — it cannot be kept in {where}", WaysOut(value, origin)));
    }

    /// <summary>The <c>keep</c> the run would offer for a view of <paramref name="origin"/>.</summary>
    private void Assume(string origin)
    {
        if (_function is not { } function || _foreignBound.Contains(function)) return;
        var asked = _answers.GetValueOrDefault(function) ?? [];
        if (origin == "this")
        {
            if (KeepThis(function) is null) return;
            Assumed(function, function);
            foreach (var promised in asked) Assumed(promised, promised);
            return;
        }
        var at = Array.FindIndex(function.Parameters, p => p.Name == origin && !p.IsPlace && _borrowable.Contains(p));
        if (at < 0) return;
        Assumed(function.Parameters[at], function);
        foreach (var promised in asked)
            if (at < promised.Parameters.Length) Assumed(promised.Parameters[at], promised);
    }

    private void Assumed(Node kept, FunctionDecl of)
    {
        if (!_assumed.Add(kept) || !_callers.TryGetValue(of, out var callers)) return;
        foreach (var caller in callers) _again.Enqueue(caller);
    }

    /// <summary>What to do about it, each as a change: say 'keep' where the parameter is declared,
    /// or keep a copy of the elements, where they are no views themselves.</summary>
    private DiagnosticNote[] WaysOut(Expr value, string origin)
    {
        var notes = new List<DiagnosticNote>();
        if (_function is { } bound && _foreignBound.Contains(bound))
        {
            // the signature is another package's: only a copy is a way out
        }
        else if (_borrowable.OfType<Param>().FirstOrDefault(p => p.Name == origin) is { IsPlace: false, NameSpan.File.IsValid: true } parameter)
            notes.Add(DiagnosticNote.Suggest(
                $"say 'keep {origin}' in the signature: the caller then hands a view that may be kept",
                new Replacement(new Span(parameter.NameSpan.File, parameter.NameSpan.Start, parameter.NameSpan.Start),
                    "keep ", Applicability.NeedsReview)));
        else if (_borrowable.OfType<LambdaParam>().FirstOrDefault(p => p.Name == origin) is { IsPlace: false, Implicit: false, NameSpan.File.IsValid: true } own
                 && !_promised.Contains(own))
            notes.Add(DiagnosticNote.Suggest($"say 'keep {origin}' at the lambda's parameter",
                new Replacement(new Span(own.NameSpan.File, own.NameSpan.Start, own.NameSpan.Start), "keep ", Applicability.NeedsReview)));
        if (origin == "this" && _function is { } method && KeepThis(method) is { } receiver)
            notes.Add(receiver);
        if (value is IdentifierExpr or MemberExpr or IndexExpr && value.Span.File.IsValid
            && types.TypeOf(value) is SliceOf view && !mayHoldView(view.Element))
            notes.Add(DiagnosticNote.Suggest("or keep a copy: '.iter().toArray()'",
                new Replacement(new Span(value.Span.File, value.Span.End, value.Span.End),
                    ".iter().toArray()", Applicability.NeedsReview)));
        if (notes.Count == 0)
            notes.Add(DiagnosticNote.Help(origin == "this"
                ? "say 'keep this' after the return type, or keep a copy of what it shows"
                : "keep a copy of what the view shows instead"));
        return [.. notes];
    }

    /// <summary>'keep this' in a signature: after the return type, or before the body where none
    /// is written. Null where a <c>keep</c> clause is there already, or there is no place.</summary>
    internal static DiagnosticNote? KeepThis(FunctionDecl method)
    {
        if (method.Keeps is not null) return null;
        var (span, text) = method.ReturnType is { Span.File.IsValid: true } returned
            ? (new Span(returned.Span.File, returned.Span.End, returned.Span.End), " keep this")
            : method is { Throws: null, Body.Span.File.IsValid: true }
                ? (new Span(method.Body.Span.File, method.Body.Span.Start, method.Body.Span.Start), "keep this ")
                : (default, "");
        return text.Length == 0 ? null
            : DiagnosticNote.Suggest("say 'keep this' in the signature: the caller then hands a receiver that may be kept",
                new Replacement(span, text, Applicability.NeedsReview));
    }

    private void Note(Node local, string origin)
    {
        if (_locals.TryAdd(local, origin)) _changed = true;
    }

    /// <summary>The parameter a view is borrowed from; <c>null</c> where the expression is no view
    /// or a managed one.</summary>
    private string? OriginOf(Expr expr)
    {
        // a tuple or a struct just built is asked for its parts, whatever its type says
        if (expr is TupleLitExpr tuple) return First(tuple.Elements);
        if (!mayHoldView(types.TypeOf(expr))) return null;
        return expr switch
        {
            IdentifierExpr name => SymbolOf(name) switch
            {
                ParameterSymbol { Declaration: Param p } when _borrowable.Contains(p) => p.Name,
                ParameterSymbol { Declaration: LambdaParam p } when _borrowable.Contains(p) => p.Name,
                { Declaration: { } declared } => _locals.GetValueOrDefault(declared),
                _ => null,
            },
            ThisExpr => _thisBorrowed ? "this" : null,
            LambdaExpr lambda => Captured(lambda.Body, lambda.Span),
            StructInitExpr init when !IsClass(types.TypeOf(init)) => First(init.Fields.Select(f => f.Value)),
            WithExpr with => First(with.Fields.Select(f => f.Value).Prepend(with.Target)),
            MemberExpr member when !IsClass(types.TypeOf(member.Target)) => OriginOf(member.Target),
            IndexExpr { Index: RangeExpr or SliceRangeExpr } slice => OriginOf(slice.Target),
            CallExpr call => First(
                (call.Callee is MemberExpr receiver ? new[] { receiver.Target } : []).Concat(call.Arguments)),
            IfExpr choice => First([choice.Then, choice.Else]),
            BinaryExpr binary => First([binary.Left, binary.Right]),
            CastExpr cast => OriginOf(cast.Operand),
            UnaryExpr unary => OriginOf(unary.Operand),
            MatchExpr match => First(match.Arms.Select(a => a.Body).OfType<Expr>()),
            _ => null,
        };
    }

    private string? First(IEnumerable<Expr> parts) => parts.Select(OriginOf).FirstOrDefault(origin => origin is not null);

    /// <summary>What a closure holds on to: the first borrowed name its body reads from
    /// outside it. Its own parameters and locals are not held by the closure.</summary>
    private string? Captured(Node node, Span lambda)
    {
        if (node is IdentifierExpr or ThisExpr && !IsOwn((Expr)node, lambda) && OriginOf((Expr)node) is { } origin) return origin;
        foreach (var child in AstChildren.Of(node))
            if (Captured(child, lambda) is { } found)
                return found;
        return null;
    }

    private bool IsOwn(Expr name, Span lambda) =>
        name is IdentifierExpr id && SymbolOf(id)?.Declaration is { } declared
        && declared.Span.File == lambda.File && declared.Span.Start >= lambda.Start && declared.Span.End <= lambda.End;

    private Symbol? SymbolOf(Node node)
    {
        var symbol = types.RefOf(node) ?? binding.Resolve(node);
        return symbol is ImportBindingSymbol import ? import.Target : symbol;
    }

    private static bool IsClass(LyrType type) => type switch
    {
        NamedRef named => named.Symbol.Declaration is ClassDecl,
        GenericInstance instance => instance.Definition.Declaration is ClassDecl,
        Optional optional => IsClass(optional.Inner),
        _ => false,
    };

    private static bool IsInterface(LyrType type) => type switch
    {
        NamedRef named => named.Symbol.Declaration is InterfaceDecl,
        GenericInstance instance => instance.Definition.Declaration is InterfaceDecl,
        Optional optional => IsInterface(optional.Inner),
        _ => false,
    };
}
