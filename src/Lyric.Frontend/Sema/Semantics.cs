using Lyric.Core;
using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>The overall sema entry point: type checking and the flow analyses through the
/// TypeChecker, plus the structural rules. The resolver runs before it and supplies the
/// <see cref="BindingResult"/>.</summary>
public static class Semantics
{
    /// <param name="singleProgram">Whether this compilation is one executable. The entry contract
    /// allows exactly one 'main' per executable; a workspace compilation holds several programs at
    /// once, and there a second 'main' is another program rather than a duplicate. The shape rule
    /// for 'main' applies either way.</param>
    public static TypeResult Analyze(Compilation compilation, BindingResult binding,
        DiagnosticEngine de, bool singleProgram = true, bool ideQuery = false,
        CancellationToken cancellation = default, TypeResult? cachedTypes = null,
        ICompilerProgress? progress = null, string? queryMarker = null)
    {
        cancellation.ThrowIfCancellationRequested();
        var checker = new TypeChecker(compilation, binding, de, cancellation, cachedTypes, progress, queryMarker);
        var types = checker.Check();
        checker.OfferExpectation(types);

        // A NESTING BOUND STOPS THE WHOLE PIPELINE, not just the checker. Both walkers below
        // recurse over the same tree the checker gave up on, and 'SemaRules.WalkExpr' proved it:
        // the checker reported LYR-SEM0098 as it should and the process died three lines later,
        // in the walk that followed. Whatever cannot be checked cannot be walked either.
        if (types.NestingExceeded || ideQuery) return types;

        AfterTheCheck(compilation, binding, de, types, checker, singleProgram, cancellation);
        return types;
    }

    /// <summary>The passes that read the program after the check: the rules, the thrown types, the warnings. What they say belongs to the
    /// module whose file it is about.</summary>
    private static void AfterTheCheck(Compilation compilation, BindingResult binding, DiagnosticEngine de, TypeResult types, TypeChecker checker,
        bool singleProgram, CancellationToken cancellation)
    {
        var previous = de.HomeFor;
        de.HomeFor = HomeByFile(compilation);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            Layered(de, RulesLayer, () => new SemaRules(compilation, binding, types, de, singleProgram).Run());
            cancellation.ThrowIfCancellationRequested();
            // Marked propagation and coverage; whether an element covers a thrown type is
            // the checker's conformance question, asked where the site stands.
            Layered(de, ExceptionLayer, () => new ExceptionAnalyzer(compilation, types, de, checker.ThrownCoveredBy, checker.ErrorRoot, checker.CancelledType).Run());
            Layered(de, BorrowLayer, () => new BorrowAnalyzer(compilation, binding, types, de, checker.MayHoldView).Run());
            if (compilation.FollowKeeps) Layered(de, BorrowLayer, checker.FollowWrites);
            cancellation.ThrowIfCancellationRequested();
            Warnings(compilation, binding, de, types);
        }
        finally { de.HomeFor = previous; }
    }

    // Warnings describe a program that compiles. Over a broken one the reference tables are
    // partial, and a warning computed from half a table is a guess with a confident tone.
    private static void Warnings(Compilation compilation, BindingResult binding, DiagnosticEngine de, TypeResult types, bool setLinks = true)
    {
        if (setLinks) compilation.DocLinks = new DocLinks(compilation, binding, types);
        if (de.HasErrors) return;
        var layer = de.Layer;
        de.Layer = WarningLayer;
        try { new WarningAnalyzer(compilation, binding, types, de).Run(); }
        finally { de.Layer = layer; }
    }

    /// <summary>The layer the warnings are said under.</summary>
    public const string WarningLayer = "warnings";
    private const string RulesLayer = "rules";
    private const string ExceptionLayer = "exceptions";
    private const string BorrowLayer = "borrows";

    private static void Layered(DiagnosticEngine de, string layer, Action run)
    {
        var previous = de.Layer;
        de.Layer = layer;
        try { run(); }
        finally { de.Layer = previous; }
    }

    /// <summary>The name of the module a place is in; a synthesized file belongs to the module of the place it was written for.</summary>
    public static Func<Span, string?> HomeByFile(Compilation compilation)
    {
        var byFile = new Dictionary<FileId, string>();
        foreach (var m in compilation.Modules) byFile[compilation.AstOf(m).Span.File] = m.FullName;
        return span =>
        {
            var file = span.File;
            for (var hops = 0; hops < 16 && compilation.Sources.OriginOf(file) is { } made; hops++) file = made.At.File;
            return byFile.GetValueOrDefault(file);
        };
    }

    /// <summary>The passes after the check again, after some modules were checked again. They read the whole program, and what one module
    /// says can hang on the body of another (a warning for a function nothing calls any more, the thrown types of a callee, what a
    /// <c>close</c> does), so what they said before is all taken back, whichever module it is said of, and they say it again for every one.</summary>
    /// <param name="warnings">Whether the warnings are said as well; an editor says them apart, after the rest (<see cref="WarningsAgain"/>).</param>
    /// <param name="rechecked">The modules the check was made again for: the rules say again what they say of these, whose text and whose names' declarations
    /// are what was made again; what they said of the others stands. Null: of every module.</param>
    public static void AfterTheCheckAgain(Compilation compilation, BindingResult binding, DiagnosticEngine de, TypeResult types, TypeChecker checker, bool warnings = true,
        IReadOnlyCollection<ModuleSymbol>? rechecked = null)
    {
        if (types.NestingExceeded) return;
        // set here, where an editor holds the model for writing: the warnings read it afterwards, with others reading it too
        compilation.DocLinks = new DocLinks(compilation, binding, types);
        var scope = rechecked is null ? null : new HashSet<ModuleSymbol>(rechecked, ReferenceEqualityComparer.Instance);
        var homes = rechecked?.Select(m => m.FullName).ToHashSet(StringComparer.Ordinal);
        if (homes is null) de.TakeBackLayer(RulesLayer); else de.TakeBackLayerFor(RulesLayer, homes);
        de.TakeBackLayer(ExceptionLayer);
        de.TakeBackLayer(BorrowLayer);
        if (warnings) de.TakeBackLayer(WarningLayer);
        TypeChecker.CoherenceAgain(compilation, binding, de, types);
        var previousFor = de.HomeFor;
        de.HomeFor = HomeByFile(compilation);
        try
        {
            de.OnlyHomes = homes;
            try { Layered(de, RulesLayer, () => new SemaRules(compilation, binding, types, de, singleProgram: true, scope).Run()); }
            finally { de.OnlyHomes = null; }
            Layered(de, ExceptionLayer, () => new ExceptionAnalyzer(compilation, types, de, checker.ThrownCoveredBy, checker.ErrorRoot, checker.CancelledType).Run());
            Layered(de, BorrowLayer, () => new BorrowAnalyzer(compilation, binding, types, de, checker.MayHoldView).Run());
            if (compilation.FollowKeeps) Layered(de, BorrowLayer, checker.FollowWrites);
            if (warnings) Warnings(compilation, binding, de, types);
        }
        finally { de.HomeFor = previousFor; }
    }

    /// <summary>The warnings said again, what the passes after the check say besides them being what it was.</summary>
    public static void WarningsAgain(Compilation compilation, BindingResult binding, DiagnosticEngine de, TypeResult types)
    {
        if (types.NestingExceeded) return;
        de.TakeBackLayer(WarningLayer);
        var previousFor = de.HomeFor;
        de.HomeFor = HomeByFile(compilation);
        try { Warnings(compilation, binding, de, types, setLinks: false); }
        finally { de.HomeFor = previousFor; }
    }
}
