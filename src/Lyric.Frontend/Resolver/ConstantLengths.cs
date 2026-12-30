using Lyric.AST;
using Lyric.Core;

namespace Lyric.Resolver;

/// <summary>Where a constant is declared, as two compilations of the same sources both say it.</summary>
public readonly record struct LengthKey(string File, int Start);

/// <summary>What the round before found for a constant a length names: its value, or why it has
/// none.</summary>
public sealed record ComputedLength(long? Value, string Why = "", string Code = "LYR-SEM0244");

/// <summary>A length whose constant has to be computed by the program: a module's or a type's,
/// whose value takes more than arithmetic.</summary>
public sealed record PendingLength(BindingStmt Constant, GlobalSymbol Symbol, NamedLength Named);

/// <summary>
/// The lengths of <c>T[N]</c> a constant names. A length decides which blocks an inline array gets,
/// and those are written before anything is checked — so it is folded here, from the declarations
/// alone: numbers, arithmetic over them and other constants. A module's or a type's constant whose
/// value takes more is left pending: the compiler computes it and compiles again, knowing it
/// (<see cref="Compilation.PendingLengths"/>).
///
/// <para>Arithmetic is done on plain <c>int</c>s only, and only where nothing overflows: a value
/// of another width computes differently, and no type is checked here. So a number is never one
/// the program's own evaluation would not give.</para>
/// </summary>
internal sealed class ConstantLengths
{
    /// <summary>The bindings and imports of a block, the innermost block first. A binding that is
    /// no constant hides a constant of its name further out.</summary>
    private sealed record Locals(Dictionary<string, BindingStmt> Bindings, ImportStmt[] Imports, Locals? Outer);

    /// <summary>What a name means in the blocks around it: a binding of one, or what an import of
    /// one brings; <c>Holding</c> is the blocks around the declaration.</summary>
    private readonly record struct Nearer(BindingStmt? Binding, Symbol? Imported, Locals Holding);

    /// <summary>A block's names have their order, as with 'let': what stands after
    /// <paramref name="at"/> is not seen there.</summary>
    private Nearer? InBlocks(string name, Span? at, Locals? locals, ModuleSymbol module)
    {
        for (; locals is not null; locals = locals.Outer)
        {
            var binding = locals.Bindings.GetValueOrDefault(name) is { } own && Before(own.Span, at) ? own : null;
            for (var i = locals.Imports.Length - 1; i >= 0; i--)
            {
                var import = locals.Imports[i];
                if (!Before(import.Span, at) || (binding is not null && Before(import.Span, binding.Span))) continue;
                if (Imported(import.Import, module, name) is { } brought) return new Nearer(null, brought, locals);
            }
            if (binding is not null) return new Nearer(binding, null, locals);
        }
        return null;
    }

    /// <summary>Where a name stands: the module, the blocks around it, the position (none is behind
    /// everything) and the value parameters of the declarations around it.</summary>
    private readonly record struct Place(ModuleSymbol Module, Locals? Locals, Span? At = null, string[]? Values = null);

    /// <summary>Whether what is at <paramref name="earlier"/> ends before <paramref name="at"/>. The
    /// offsets of two files say nothing of each other: what a macro expanded stands where its site
    /// stands.</summary>
    private bool Before(Span earlier, Span? at)
    {
        if (at is not { } place) return true;
        if (earlier.File != place.File) (earlier, place) = (Written(earlier), Written(place));
        return earlier.End <= place.Start;
    }

    private Span Written(Span span)
    {
        while (_comp.Sources.OriginOf(span.File) is { } origin) span = origin.At;
        return span;
    }

    /// <summary>A constant found, and where its initializer's names stand.</summary>
    private readonly record struct Found(BindingStmt Binding, Symbol? Symbol, Place Place);

    /// <summary><c>Sized</c> is a value of a written integer type: passed on as it is, never
    /// computed with.</summary>
    private enum Outcome { Value, Sized, NoConstant, Cycle, NotFoldable, Failed }

    private static bool IsNumber(Outcome outcome) => outcome is Outcome.Value or Outcome.Sized;

    private readonly Compilation _comp;
    private readonly DiagnosticEngine _de;
    private readonly HashSet<BindingStmt> _folding = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<BindingStmt> _said = new(ReferenceEqualityComparer.Instance);

    private ConstantLengths(Compilation comp, DiagnosticEngine de)
    {
        _comp = comp;
        _de = de;
    }

    public static void Fold(Compilation comp, DiagnosticEngine de)
    {
        var folder = new ConstantLengths(comp, de);
        var anywhere = HoldsConstants(comp);
        foreach (var module in comp.Modules)
            if (!comp.IsCached(module) && (anywhere || Concerns(comp.AstOf(module))))
                folder.Walk(comp.AstOf(module), new Place(module, null));
    }

    /// <summary>Folds the constants of a module declared anew, and the lengths in it.</summary>
    public static void FoldModule(Compilation comp, DiagnosticEngine de, ModuleSymbol module)
    {
        if (HoldsConstants(comp) || Concerns(comp.AstOf(module))) new ConstantLengths(comp, de).Walk(comp.AstOf(module), new Place(module, null));
    }

    // a tree with neither a constant nor a length written by a name has nothing to fold
    private static bool Concerns(Module tree) => tree.MayHoldConstants || tree.MayNameLengths;

    // a value argument names a constant like any type argument: where the program declares one, any module may name it
    private static bool HoldsConstants(Compilation comp) =>
        comp.Modules.Any(module => !comp.IsCached(module) && comp.AstOf(module).MayHoldConstants);

    /// <summary>The numbers of a tree's constants: what a length elsewhere can be made of.</summary>
    public static string Numbers(Node tree)
    {
        if (tree is Module { MayHoldConstants: false }) return "";
        var numbers = new List<string>();
        var pending = new Stack<Node>([tree]);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (node is BindingStmt { FoldedNumber: { } number } constant) numbers.Add($"{constant.Name}={number}");
            foreach (var child in AstChildren.Of(node)) pending.Push(child);
        }
        numbers.Sort(StringComparer.Ordinal);
        return string.Join(",", numbers);
    }

    // a stack of its own: a program's nesting is not bounded by this thread's
    private void Walk(Node root, Place outer)
    {
        var pending = new Stack<(Node, Place)>();
        pending.Push((root, outer));
        while (pending.Count > 0)
        {
            var (node, place) = pending.Pop();
            var declared = AstChildren.Of(node).OfType<GenericParam>().Where(g => g.ValueType is not null).Select(g => g.Name).ToArray();
            if (declared.Length > 0) place = place with { Values = [.. place.Values ?? [], .. declared] };
            if (node is NamedType { IsArgument: true, TypeArguments.Length: 0 } argument
                     && !(argument.Path is [var parameter] && NamesValueParameter(parameter, place with { At = argument.Span })))
                ValueArgument(argument.Path, argument.Span, place with { At = argument.Span });
            // the count of '[x] * n' is a number of the translation where an inline array is asked
            if (node is BinaryExpr { Operator: BinaryOp.Mul, Left: ArrayLitExpr { Elements.Length: 1 } } repeat)
                foreach (var (path, span) in NamesIn(repeat.Right))
                    if (!(path is [var counted] && NamesValueParameter(counted, place with { At = span })))
                        ValueArgument(path, span, place with { At = span });
            if (node is Block block)
            {
                var bindings = new Dictionary<string, BindingStmt>(StringComparer.Ordinal);
                foreach (var statement in block.Statements)
                    if (statement is BindingStmt binding)
                        bindings[binding.Name] = binding;
                var imports = block.Statements.OfType<ImportStmt>().ToArray();
                if (bindings.Count > 0 || imports.Length > 0)
                    place = place with { Locals = new Locals(bindings, imports, place.Locals) };
            }
            else if (node is ArrayType { LengthName: { } named })
            {
                _comp.HasNamedLengths = true;
                Resolve(named, place);
            }
            else if (node is BindingStmt { IsConst: true, Initializer: { } initializer } constant && place.Locals is null)
                constant.FoldedNumber = Known(constant) is { } computed ? computed.Value
                    : Of(constant, initializer, place) is (var outcome, var number) && IsNumber(outcome) ? number : null;

            foreach (var child in AstChildren.Of(node)) pending.Push((child, place));
        }
    }

    // the names arithmetic is made of, a dotted one as one path
    private static IEnumerable<(string[] Path, Span Span)> NamesIn(Expr count)
    {
        switch (count)
        {
            case IdentifierExpr id:
                yield return ([id.Name], id.Span);
                break;
            case MemberExpr member:
                foreach (var (path, _) in NamesIn(member.Target)) yield return ([.. path, member.Member], member.Span);
                break;
            case UnaryExpr unary:
                foreach (var name in NamesIn(unary.Operand)) yield return name;
                break;
            case BinaryExpr binary:
                foreach (var name in NamesIn(binary.Left)) yield return name;
                foreach (var name in NamesIn(binary.Right)) yield return name;
                break;
        }
    }

    /// <summary>A constant named as a value argument is folded as a length is; a name that is no
    /// constant is left to the checker, which knows whether it is a type.</summary>
    private void ValueArgument(string[] written, Span at, Place place)
    {
        var (outcome, number) = Lookup(written, place, out var found);
        if (found is not { Binding: { IsConst: true } constant } named) return;
        _comp.HasNamedLengths = true;
        if (IsNumber(outcome))
        {
            // a constant of a function body is folded where it is asked for
            constant.FoldedNumber = number;
        }
        else if (outcome == Outcome.NotFoldable && named.Symbol is GlobalSymbol symbol)
            _comp.PendingLengths.Add(new PendingLength(constant, symbol, new NamedLength(written, at, [at])));
        else if (outcome == Outcome.Failed && Known(constant) is { } failed && _said.Add(constant))
            _de.Report(failed.Code, Severity.Error, at, failed.Why);
    }

    /// <summary>Whether a name is a value parameter here: no constant of a block is nearer.</summary>
    private bool NamesValueParameter(string name, Place place) =>
        place.Values?.Contains(name) == true && InBlocks(name, place.At, place.Locals, place.Module) is null;

    private void Resolve(NamedLength named, Place place)
    {
        var written = string.Join('.', named.Path);
        var at = place with { At = named.Span };
        // a value parameter's name: the instance says which number it is
        if (named.Path is [var parameter] && NamesValueParameter(parameter, at)) return;
        // a name a 'quote' wrote is the macro's module's
        if (named.QuotedFrom is { } quoted && _comp.FindModule(quoted.Split('.')) is { } home) at = new Place(home, null);
        var (outcome, value) = Lookup(named.Path, at, out var found);
        named.Symbol = found?.Symbol;
        named.Constant = found?.Binding;
        switch (outcome)
        {
            case Outcome.Value or Outcome.Sized when value is > 0 and <= int.MaxValue:
                named.Value = (int)value;
                // held against the evaluation: a number read wrongly is never a silent one
                _comp.ReadConstants.Add((found!.Value.Binding, value));
                return;
            case Outcome.Value or Outcome.Sized:
                Say(named, $"the length of an inline array is a positive number, and '{written}' is {value}");
                return;
            case Outcome.NoConstant:
                Say(named, $"the length of an inline array is a number or a 'const', and '{written}' is none");
                return;
            case Outcome.NotFoldable when found is { Symbol: GlobalSymbol symbol, Binding: var binding }:
                _comp.PendingLengths.Add(new PendingLength(binding, symbol, named));
                return;
            case Outcome.Failed when Known(found!.Value.Binding) is { } failed:
                // said once, however many lengths name it
                if (_said.Add(found.Value.Binding)) _de.Report(failed.Code, Severity.Error, named.Span, failed.Why);
                return;
            case Outcome.NotFoldable:
                Say(named, $"'{written}' cannot be a length yet: its value has to be written as a number, "
                    + "or as arithmetic over such constants");
                return;
            // a circle of constants is said where they are declared
        }
    }

    private ComputedLength? Known(BindingStmt constant) =>
        _comp.KnownLengths.GetValueOrDefault(KeyOf(_comp.Sources, constant));

    public static LengthKey KeyOf(SourceManager sources, BindingStmt constant) =>
        new(sources.GetPath(constant.Span.File), constant.Span.Start);

    private void Say(NamedLength named, string message) =>
        _de.Report("LYR-SEM0244", Severity.Error, named.Span, message);

    private (Outcome, long) Lookup(string[] path, Place place, out Found? found)
    {
        found = Find(path, place);
        if (found is not { Binding: { IsConst: true, Initializer: { } initializer } binding } constant)
            return (found is { Binding.IsConst: true } ? Outcome.Cycle : Outcome.NoConstant, 0);
        if (Known(binding) is { } computed)
        {
            if (computed.Value is not { } value) return (Outcome.Failed, 0);
            _comp.ComputedConstants.Add((binding, value));
            return (Outcome.Value, value);
        }
        if (!_folding.Add(binding)) return (Outcome.Cycle, 0);
        var result = Of(binding, initializer, constant.Place);
        _folding.Remove(binding);
        return result;
    }

    /// <summary>A constant's value under the type it is declared with.</summary>
    private (Outcome, long) Of(BindingStmt constant, Expr initializer, Place place)
    {
        var (outcome, value) = Value(initializer, place);
        if (constant.Type is null || !IsNumber(outcome)) return (outcome, value);
        return constant.Type is NamedType { Path: [var name], TypeArguments.Length: 0 } && IsIntegerName(name)
            ? (name is "int" or "int64" ? outcome : Outcome.Sized, value)
            : (Outcome.NotFoldable, 0);
    }

    private static bool IsIntegerName(string name) =>
        name is "int" or "int8" or "int16" or "int32" or "int64" or "uint" or "uint8" or "uint16" or "uint32" or "uint64";

    private (Outcome, long) Value(Expr expr, Place place)
    {
        // a long chain of operators is a deep tree, and this thread's stack is not
        if (!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
            return (Outcome.NotFoldable, 0);
        switch (expr)
        {
            case IntLiteralExpr { Value: <= long.MaxValue } literal:
                return (literal.Suffix is null ? Outcome.Value : Outcome.Sized, (long)literal.Value);
            case UnaryExpr { Operator: UnaryOp.Neg } negation:
            {
                var (outcome, value) = Value(negation.Operand, place);
                return outcome != Outcome.Value ? (outcome == Outcome.Sized ? Outcome.NotFoldable : outcome, 0) : value == long.MinValue ? (Outcome.NotFoldable, 0) : (Outcome.Value, -value);
            }
            case BinaryExpr binary:
            {
                var (leftOutcome, left) = Value(binary.Left, place);
                if (leftOutcome != Outcome.Value) return (leftOutcome == Outcome.Sized ? Outcome.NotFoldable : leftOutcome, 0);
                var (rightOutcome, right) = Value(binary.Right, place);
                if (rightOutcome != Outcome.Value) return (rightOutcome == Outcome.Sized ? Outcome.NotFoldable : rightOutcome, 0);
                try
                {
                    long? result = binary.Operator switch
                    {
                        BinaryOp.Add => checked(left + right),
                        BinaryOp.Sub => checked(left - right),
                        BinaryOp.Mul => checked(left * right),
                        BinaryOp.Div when right != 0 => checked(left / right),
                        BinaryOp.Rem when right != 0 => checked(left % right),
                        BinaryOp.Shl when right is >= 0 and < 63 && left >= 0 && left <= long.MaxValue >> (int)right => left << (int)right,
                        BinaryOp.Shr when right is >= 0 and < 64 => left >> (int)right,
                        _ => null,
                    };
                    return result is { } folded ? (Outcome.Value, folded) : (Outcome.NotFoldable, 0);
                }
                catch (OverflowException)
                {
                    return (Outcome.NotFoldable, 0);
                }
            }
            case IdentifierExpr or MemberExpr when PathOf(expr) is { } path:
                return Lookup(path, place, out _);
            default:
                return (Outcome.NotFoldable, 0);
        }
    }

    private static string[]? PathOf(Expr expr) => expr switch
    {
        IdentifierExpr id => [id.Name],
        MemberExpr { IsOptional: false } member when PathOf(member.Target) is { } head => [.. head, member.Member],
        _ => null,
    };

    /// <summary>The binding a name is: a local of a block around, a binding of the module or of an
    /// import, or a member of a type any of those names.</summary>
    private Found? Find(string[] path, Place place)
    {
        var nearer = InBlocks(path[0], place.At, place.Locals, place.Module);
        if (nearer is { Binding: { } local, Holding: var holding })
            return path.Length == 1 ? new Found(local, null, new Place(place.Module, holding, local.Span with { End = local.Span.Start })) : null;

        var symbol = nearer is { Imported: { } brought } ? brought : Named(place.Module, path[0]);
        for (var i = 1; i < path.Length && symbol is not null; i++)
        {
            symbol = symbol switch
            {
                ModuleSymbol module => module.Members.LookupLocal(path[i]),
                TypeSymbol type => type.Members.LookupLocal(path[i]),
                _ => null,
            };
            if (symbol is not null && !_comp.Visible(symbol, place.Module)) return null;
        }

        return symbol is GlobalSymbol global && BindingOf(global) is { } binding
            ? new Found(binding, global, new Place(global.Home ?? place.Module, null))
            : null;
    }

    private static BindingStmt? BindingOf(GlobalSymbol symbol) => symbol.Declaration switch
    {
        GlobalBindingDecl global => global.Binding,
        StaticBindingDecl member => member.Binding,
        _ => null,
    };

    /// <summary>What a name is at the top of a module: a declaration of it, or what an import of it
    /// binds. The imports are not resolved yet, so their targets are read from the tree.</summary>
    private Symbol? Named(ModuleSymbol module, string name)
    {
        if (module.Members.LookupLocal(name) is { } own and not ImportBindingSymbol) return own;
        foreach (var import in _comp.AstOf(module).Declarations.OfType<ImportDecl>())
            if (Imported(import, module, name) is { } brought) return brought;
        return null;
    }

    /// <summary>What an import binds under a name, seen from <paramref name="module"/>.</summary>
    private Symbol? Imported(ImportDecl import, ModuleSymbol module, string name)
    {
        var target = _comp.Modules.FirstOrDefault(m => m.FullName == string.Join('.', import.Path));
        if (target is null) return null;
        if (import.Clause is ImportSelective selective)
        {
            for (var i = 0; i < selective.Names.Length; i++)
                if ((selective.Renames?[i] ?? selective.Names[i]) == name
                    && target.Members.LookupLocal(selective.Names[i]) is { } imported && _comp.Visible(imported, module))
                    return imported;
            return null;
        }
        return (import.Clause is ImportAlias alias ? alias.Alias : import.Path[^1]) == name ? target : null;
    }
}
