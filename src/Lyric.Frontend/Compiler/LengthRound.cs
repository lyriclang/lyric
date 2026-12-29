using Lyric.AST;
using Lyric.Core;
using Lyric.Ir;
using Lyric.Ir.Interp;
using Lyric.Ir.Lowering;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Compiler;

/// <summary>
/// The round a length takes whose constant only the program can compute
/// (<c>const n = f(); … T[n]</c>): the program as it was just checked, the length still unknown,
/// evaluates those constants, and is then compiled again knowing them. A constant whose value
/// reaches a length naming itself is a circle and is not evaluated; one reaching another's such
/// length waits for the next round.
/// </summary>
internal static class LengthRound
{
    /// <summary>What a constant reaches: whether it comes back to itself through a length, whether
    /// it needs another pending one first, and the sites its evaluation needs.</summary>
    private sealed record Reach(string? Circle, bool Waits, HashSet<ComptimeExpr> Sites);

    public static Dictionary<LengthKey, ComputedLength> Next(Compilation compilation, BindingResult binding,
        TypeResult types, CompilerOptions options, EmbedReader embed)
    {
        var known = new Dictionary<LengthKey, ComputedLength>(compilation.KnownLengths);
        var pending = compilation.PendingLengths.DistinctBy(p => p.Constant).ToList();
        var open = pending.Select(p => p.Symbol).ToHashSet();
        var waiting = new List<PendingLength>();
        foreach (var length in pending)
        {
            var reach = Walk(length, open, types);
            if (reach.Circle is { } circle)
                known[ConstantLengths.KeyOf(compilation.Sources, length.Constant)] = new ComputedLength(null, circle, "LYR-SEM0242");
            else if (reach.Waits)
                waiting.Add(length);
            else
                known[ConstantLengths.KeyOf(compilation.Sources, length.Constant)] =
                    Evaluate(length, reach.Sites, compilation, binding, types, options, embed);
        }
        // every round says something new, or the next would be this one again
        if (known.Count == compilation.KnownLengths.Count)
            foreach (var length in waiting)
                known[ConstantLengths.KeyOf(compilation.Sources, length.Constant)] = new ComputedLength(null,
                    $"the value of '{length.Constant.Name}' cannot be computed for a length");
        return known;
    }

    private static ComputedLength Evaluate(PendingLength length, HashSet<ComptimeExpr> sites, Compilation compilation,
        BindingResult binding, TypeResult types, CompilerOptions options, EmbedReader embed)
    {
        var name = length.Constant.Name;
        var said = new DiagnosticEngine(compilation.Sources);
        ComputedLength Failed() => new(null,
            $"the value of '{name}' cannot be computed for a length"
            + (said.Diagnostics.FirstOrDefault(d => d.Severity == Severity.Error) is { } first ? ": " + first.Message : ""));

        if (length.Constant.ConstSite is not { } site || types.ComptimeSites.IndexOf(site) is not (>= 0 and var index))
            return Failed();
        try
        {
            types.SourcePlace = SourceCompiler.SourcePlaceFor(compilation.Sources, options);
            var table = new ComptimeTable { Hoist = true, SitesOnly = true, Only = sites };
            var hoisted = ModuleLowerer.Lower(compilation, binding, types, said,
                optimize: false, libraryRoots: false, passes: options.Passes, comptime: table);
            if (hoisted is null) return Failed();
            var wanted = sites.Select(types.ComptimeSites.IndexOf).ToHashSet();
            var values = ComptimeEvaluator.Evaluate(hoisted, types, said, options.ComptimeBudget, options.OverflowChecks,
                embed, options.Build, include: wanted.Contains);
            return values?.GetValueOrDefault(index) switch
            {
                IntConst number => new ComputedLength((long)number.Value),
                null => Failed(),
                _ => new ComputedLength(null, $"the length of an inline array is a number, and '{name}' is none"),
            };
        }
        // the program around the constant was checked with the length unknown, and need not hold
        catch (InternalCompilationException)
        {
            return Failed();
        }
    }

    /// <summary>Everything the constant's value is made of: the functions it calls, the constants
    /// it reads, the fields of the types it makes — and the lengths written in any of them.</summary>
    private static Reach Walk(PendingLength start, HashSet<GlobalSymbol> open, TypeResult types)
    {
        var sites = new HashSet<ComptimeExpr>(ReferenceEqualityComparer.Instance);
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance) { start.Constant };
        var waits = false;
        var pending = new Stack<(Node Node, string Path)>();

        void Constant(BindingStmt constant, string path)
        {
            if (constant.ConstSite is { } site) sites.Add(site);
            if (constant.Initializer is { } initializer) pending.Push((initializer, path));
            if (constant.Type is { } written) pending.Push((written, path));
        }

        Constant(start.Constant, $"'{start.Constant.Name}'");
        while (pending.Count > 0)
        {
            var (node, path) = pending.Pop();
            var symbol = node is Expr referring ? types.RefOf(referring) : null;
            if (node is ArrayType { LengthName.Symbol: GlobalSymbol named })
            {
                var through = $"{path} → the length '{named.Name}'";
                if (BindingOf(named) is { } of)
                {
                    if (of == start.Constant)
                        return new Reach($"'{start.Constant.Name}' depends on itself: {through}", false, sites);
                    waits |= open.Contains(named);
                    if (seen.Add(of)) Constant(of, through);
                }
            }
            if (symbol is ImportBindingSymbol import) symbol = import.Target;
            if (symbol is FunctionSymbol { Declaration: FunctionDecl function } && seen.Add(function))
                pending.Push((function, $"{path} → '{function.Name}'"));
            else if (symbol is GlobalSymbol global && BindingOf(global) is { IsConst: true } read && seen.Add(read))
                Constant(read, $"{path} → '{global.Name}'");

            if (node is ComptimeExpr comptime) sites.Add(comptime);
            if (node is BindingStmt { IsConst: true, ConstSite: { } local }) sites.Add(local);
            if (node is Expr typed && TypeFacts.SymbolOf(types.TypeOf(typed)) is { Declaration: Decl declared } && seen.Add(declared))
                foreach (var field in AstChildren.Of(declared).OfType<FieldDecl>())
                    pending.Push((field, path));

            foreach (var child in AstChildren.Of(node)) pending.Push((child, path));
        }
        return new Reach(null, waits, sites);
    }

    private static BindingStmt? BindingOf(GlobalSymbol symbol) => symbol.Declaration switch
    {
        GlobalBindingDecl global => global.Binding,
        StaticBindingDecl member => member.Binding,
        _ => null,
    };
}
