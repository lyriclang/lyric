using Lyric.AST;
using Lyric.Core;
using Lyric.Sema;

namespace Lyric.Ir.Lowering;

/// <summary>Where an instance was asked for: the outermost request, the instances between it and
/// the one asserting, and the values of the parameters the condition names.</summary>
public sealed record Requirement(Span? At, IReadOnlyList<string> Chain, string Values);

/// <summary>
/// How the lowering treats a <c>comptime</c> site. Three modes, and the same site lowers
/// differently under each:
///
/// <list type="bullet">
/// <item><b>No table</b> (a check, an editor): the inner expression is lowered as if the prefix
/// were not there. The value is the same; only the moment differs, and a check has no moment.
/// </item>
/// <item><b>Hoist</b> (the evaluation pass): the inner expression is lowered in place as above,
/// AND every site becomes a parameterless function <c>&lt;comptime:i&gt;</c> that returns it.
/// Those functions are the module's only roots, so what reaches the evaluator is exactly what
/// the sites need.</item>
/// <item><b>Values</b> (the real pass): the site is replaced by the literal the evaluator
/// produced for it. A missing value is a compiler bug, not a diagnostic.</item>
/// </list>
/// </summary>
public sealed class ComptimeTable
{
    /// <summary>The name of site <paramref name="index"/>'s evaluation function. Angle brackets,
    /// like <c>&lt;globals&gt;</c>: no source can spell it.</summary>
    public static string FunctionName(int index) => $"<comptime:{index}>";

    /// <summary>The name of the evaluation function of a site that is one per instance.</summary>
    public static string FunctionName(int index, string instance) => $"<comptime:{index}@{instance}>";

    /// <summary>What the hoisting pass found to evaluate per instance: each site with the
    /// instance's type arguments and the function lowered for it.</summary>
    public Dictionary<(int Site, string Instance), FunctionId> InstanceSites { get; } = new();

    /// <summary>The values of <see cref="InstanceSites"/>, for the real lowering.</summary>
    public IReadOnlyDictionary<(int Site, string Instance), IrConstValue>? InstanceValues { get; init; }

    /// <summary>For each asserted condition that is one per instance: what asked for the
    /// instance, and the values it was asked with.</summary>
    public Dictionary<(int Site, string Instance), Requirement> Required { get; } = new();

    public bool Hoist { get; init; }

    /// <summary>The hoisting pass asked to lower what the sites and the globals' initializers reach,
    /// and to leave every other function a stub (<see cref="IrFunction.Elided"/>). It does so where
    /// that changes nothing: with it, no binding's site is skipped as one the program does not
    /// reach, since the program's reach is not looked at. Where a binding's initializer does more
    /// than give its value, or the pass is for a build with no <c>main</c>, that difference would
    /// show, and everything is lowered.</summary>
    public bool SitesOnly { get; init; }

    /// <summary>The only sites to lower: what the constants of a length reach, asked of a program
    /// that may not check yet outside them.</summary>
    public IReadOnlySet<ComptimeExpr>? Only { get; init; }

    /// <summary>Whether a real lowering follows the hoisting pass: a check and an editor stop at
    /// the values.</summary>
    public bool BuildFollows { get; init; }

    /// <summary>The sites of module bindings no program reaches: the hoisting
    /// pass fills it, the evaluator leaves them out, and the real pass lowers each as the
    /// expression it holds - into an initializer the pruning drops with its global.</summary>
    public HashSet<int>? Skipped { get; set; }

    /// <summary>The macros an expansion round runs: roots of the hoisting pass, and the
    /// only macros it lowers. The real pass lowers none.</summary>
    public IReadOnlySet<Lyric.Resolver.FunctionSymbol>? MacroRoots { get; init; }

    /// <summary>The modules whose sites are not expanded yet: their bodies and their
    /// globals' initializers hold holes the lowering cannot type, and the round runs none of
    /// them, so the hoisting pass lowers each as a stub.</summary>
    public IReadOnlySet<Lyric.Resolver.ModuleSymbol>? Unexpanded { get; init; }

    public IReadOnlyDictionary<int, IrConstValue>? Values { get; init; }

    /// <summary>What the build leaves out: the real lowering builds none of it.</summary>
    public Inactivity? Inactive { get; init; }

    /// <summary>A runner's boxed value as the constant the site's type expects. The runner
    /// answers by tag; the site's sema type says which literal to write.</summary>
    public static IrConstValue Constant(object value, LyrType type) => type switch
    {
        PrimitiveType { Kind: PrimitiveKind.Bool } => new BoolConst((bool)value),
        PrimitiveType { Kind: PrimitiveKind.Char } => new CharConst(System.Convert.ToInt32(value)),
        PrimitiveType { Kind: PrimitiveKind.String } => new StringConst((string)value),
        PrimitiveType { Kind: PrimitiveKind.Float or PrimitiveKind.Float32 }
            => new FloatConst(System.Convert.ToDouble(value)),
        PrimitiveType => new IntConst(value switch
        {
            ulong u => u,
            long l => unchecked((ulong)l),
            _ => unchecked((ulong)System.Convert.ToInt64(value)),
        }),
        _ => throw new InternalCompilationException(
            $"comptime: a site of type '{TypeFacts.Display(type)}' survived the sema"),
    };
}
