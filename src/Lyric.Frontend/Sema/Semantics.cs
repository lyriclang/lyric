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
            new SemaRules(compilation, binding, types, de, singleProgram).Run();
            cancellation.ThrowIfCancellationRequested();
            // Marked propagation and coverage; whether an element covers a thrown type is
            // the checker's conformance question, asked where the site stands.
            new ExceptionAnalyzer(compilation, types, de, checker.ThrownCoveredBy, checker.ErrorRoot, checker.CancelledType).Run();
            cancellation.ThrowIfCancellationRequested();
            Warnings(compilation, binding, de, types);
        }
        finally { de.HomeFor = previous; }
    }

    // Warnings describe a program that compiles. Over a broken one the reference tables are
    // partial, and a warning computed from half a table is a guess with a confident tone.
    private static void Warnings(Compilation compilation, BindingResult binding, DiagnosticEngine de, TypeResult types)
    {
        compilation.DocLinks = new DocLinks(compilation, binding, types);
        if (de.HasErrors) return;
        var layer = de.Layer;
        de.Layer = WarningLayer;
        try { new WarningAnalyzer(compilation, binding, types, de).Run(); }
        finally { de.Layer = layer; }
    }

    private const string WarningLayer = "warnings";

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

    /// <summary>The passes after the check again, for some modules: they read the whole program, and what the modules in
    /// <paramref name="modules"/> say is what is kept. What they said before is gone: their check took it back, whoever said it. Warnings
    /// are said only of a program without errors: a program that has errors now that it had none has all its warnings taken back, and one
    /// that has none now that it had some has them said for every module.</summary>
    /// <param name="hadErrors">Whether the program had errors when the passes last ran over all of it.</param>
    public static void AfterTheCheckAgain(Compilation compilation, BindingResult binding, DiagnosticEngine de, TypeResult types, TypeChecker checker,
        IReadOnlySet<string> modules, bool hadErrors)
    {
        if (types.NestingExceeded) return;
        var previousFor = de.HomeFor;
        var previousFilter = de.HomeFilter;
        de.HomeFor = HomeByFile(compilation);
        try
        {
            de.HomeFilter = modules.Contains;
            new SemaRules(compilation, binding, types, de, singleProgram: true).Run();
            new ExceptionAnalyzer(compilation, types, de, checker.ThrownCoveredBy, checker.ErrorRoot, checker.CancelledType).Run();
            if (de.HasErrors) { de.HomeFilter = previousFilter; de.TakeBackLayer(WarningLayer); return; }
            // no errors: the warnings of the modules checked again, or of all of them where the program had errors before
            if (hadErrors) de.HomeFilter = previousFilter;
            Warnings(compilation, binding, de, types);
        }
        finally { de.HomeFilter = previousFilter; de.HomeFor = previousFor; }
    }
}
