using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>
/// The borrow rules of edition 5.4, a walk of its own after the check, over the modules of that
/// edition alone. A view a function is handed is borrowed unless its parameter says <c>keep</c>:
/// it may be read, passed on and returned, and it may not be put where it outlives the call. A
/// view of an array in the function's own frame is never taken at all (LYR-SEM0115, in every
/// edition), so a returned view is a caller's or a managed one.
///
/// <para>What it does not follow yet: a view inside a struct, tuple, enum or closure, a view
/// declared in a block that ends before the variable holding it, an argument turned into an
/// interface value, and lambdas' own parameters.</para>
/// </summary>
internal sealed class BorrowAnalyzer(Compilation compilation, BindingResult binding, TypeResult types, DiagnosticEngine de)
{
    /// <summary>The locals that hold a borrowed view, each by its declaration, with the
    /// parameter the view came from.</summary>
    private readonly Dictionary<Node, string> _locals = new(ReferenceEqualityComparer.Instance);
    private HashSet<Param> _borrowable = new(ReferenceEqualityComparer.Instance);
    private bool _reporting;
    private bool _changed;

    public void Run()
    {
        foreach (var module in compilation.Modules)
        {
            if (compilation.IsCached(module) || compilation.EditionOf(module) == Editions.Five) continue;
            foreach (var declaration in compilation.AstOf(module).Declarations) Declaration(declaration);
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
        _locals.Clear();
        _borrowable = new HashSet<Param>(function.Parameters.Where(p => !p.IsKept), ReferenceEqualityComparer.Instance);

        // a loop hands a view from one round to the next, so the origins settle before anything is said
        _reporting = false;
        do
        {
            _changed = false;
            Walk(body);
        } while (_changed);
        _reporting = true;
        Walk(body);
    }

    private void Walk(Node node)
    {
        switch (node)
        {
            case LambdaExpr: return;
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

    private void Assigned(AssignExpr assign, string origin)
    {
        switch (assign.Target)
        {
            case IndexExpr:
                Kept(assign.Value, origin, "an array element");
                break;
            case MemberExpr member when IsClass(types.TypeOf(member.Target)):
                Kept(assign.Value, origin, "a class field");
                break;
            case MemberExpr member when SymbolOf(member) is GlobalSymbol:
                Kept(assign.Value, origin, "a variable of the module or the type");
                break;
            case IdentifierExpr name:
                switch (SymbolOf(name))
                {
                    case GlobalSymbol:
                        Kept(assign.Value, origin, "a variable of the module");
                        break;
                    case LocalSymbol local when IsInterface(local.Type):
                        Kept(assign.Value, origin, "an interface value");
                        break;
                    case { Declaration: { } declared }:
                        Note(declared, origin);
                        break;
                }
                break;
        }
    }

    private void Arguments(CallExpr call)
    {
        if (SymbolOf(call.Callee) is not FunctionSymbol { Declaration: FunctionDecl callee }) return;
        for (var i = 0; i < call.Arguments.Length; i++)
        {
            var written = call.ArgumentNames?[i];
            var parameter = written is null
                ? callee.Parameters.ElementAtOrDefault(i) ?? callee.Parameters.LastOrDefault(p => p.IsEllipsis)
                : callee.Parameters.FirstOrDefault(p => p.Name == written);
            if (parameter is { IsKept: true } && OriginOf(call.Arguments[i]) is { } origin)
                Kept(call.Arguments[i], origin, $"the parameter 'keep {parameter.Name}' of '{callee.Name}'");
        }
    }

    private void Kept(Expr value, string origin, string where)
    {
        if (!_reporting) return;
        de.Report("LYR-SEM0246", Severity.Error, value.Span,
            $"this view is borrowed from the parameter '{origin}' — it cannot be kept in {where}");
    }

    private void Note(Node local, string origin)
    {
        if (_locals.TryAdd(local, origin)) _changed = true;
    }

    /// <summary>The parameter a view is borrowed from; <c>null</c> where the expression is no view
    /// or a managed one.</summary>
    private string? OriginOf(Expr expr)
    {
        if (!IsView(types.TypeOf(expr))) return null;
        return expr switch
        {
            IdentifierExpr name => SymbolOf(name) switch
            {
                ParameterSymbol { Declaration: Param p } when _borrowable.Contains(p) => p.Name,
                { Declaration: { } declared } => _locals.GetValueOrDefault(declared),
                _ => null,
            },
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

    private Symbol? SymbolOf(Node node)
    {
        var symbol = types.RefOf(node) ?? binding.Resolve(node);
        return symbol is ImportBindingSymbol import ? import.Target : symbol;
    }

    private static bool IsView(LyrType type) => type switch
    {
        SliceOf => true,
        Optional optional => IsView(optional.Inner),
        _ => false,
    };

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
