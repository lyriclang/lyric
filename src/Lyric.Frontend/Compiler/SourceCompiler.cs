using System.Diagnostics;
using Lyric.AST;
using Lyric.Core;
using Lyric.Ir;
using Lyric.Ir.Interp;
using Lyric.Ir.Lowering;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Compiler;

/// <summary>
/// The pipeline source to AST to symbols to types to IR, as a library.
///
/// <para>One front end for the whole toolchain. With a copy of the preamble per command, only one
/// of them wired up the <see cref="Compilation.ModuleLoader"/>, and <c>check</c> silently treated
/// every standard library import as opaque.</para>
///
/// <para>This class NEVER RENDERS ITSELF. It collects into
/// <see cref="CompileResult.Diagnostics"/> and leaves the output to the caller;
/// <see cref="DiagnosticEngine.RenderText"/> says each finding once, so a second call after more
/// reports adds those alone.</para>
/// </summary>
public static class SourceCompiler
{
    /// <summary>
    /// Everything a build does except writing the bytes. The basis of <c>lyrc check</c>.
    ///
    /// <para>Lowering is part of it: a limit the backend cannot express is reported as
    /// <c>LYR-ICE0002</c>, and stopping after the sema would let <c>check</c> answer 'ok' for a
    /// program that <c>build</c> rejects.</para>
    /// </summary>
    public static CompileResult Check(string path, CompilerOptions? options = null) =>
        Check(ScriptSource.FromDisk(path), options);

    /// <summary>Up to the mid-level IR. The basis of <c>lyrc lower</c>.</summary>
    public static CompileResult Lower(string path, CompilerOptions? options = null) =>
        Lower(ScriptSource.FromDisk(path), options);

    /// <inheritdoc cref="Check(string, CompilerOptions?)"/>
    public static CompileResult Check(ScriptSource source, CompilerOptions? options = null) =>
        Run(source, Stage.Check, options ?? new CompilerOptions());

    /// <inheritdoc cref="Lower(string, CompilerOptions?)"/>
    public static CompileResult Lower(ScriptSource source, CompilerOptions? options = null) =>
        Run(source, Stage.Lower, options ?? new CompilerOptions());

    /// <summary>
    /// The program of a model whose check stopped where <see cref="CompilerOptions.Carry"/> says, or was carried on by edits
    /// (<c>IncrementalCheck.Apply</c>), evaluated, lowered and linted: the second half of a build, from the tables a check
    /// left instead of from a new check. It makes what <see cref="Lower(ScriptSource, CompilerOptions?)"/> makes of the same
    /// text — the IR, and the findings with it — or the carried tables are not what a fresh check gives.
    /// </summary>
    /// <param name="diagnostics">What the check said, as a <see cref="DiagnosticEngine.Fork"/>: what this says after it goes into the
    /// copy, and the engine that was forked stays what the check said, for the next edit.</param>
    /// <param name="warnings">Whether the warnings are said first (<see cref="Semantics.WarningsAgain"/>): after an edit that was
    /// taken in place with <c>warnings: false</c>; a model straight from the check has them said.</param>
    public static CompileResult LowerChecked(SemanticModel model, SourceManager sources, DiagnosticEngine diagnostics,
        CompilerOptions options, bool warnings)
    {
        using var positionScope = CompilerPosition.Scope(sources, options.Cancellation);
        diagnostics.TakeBackLayer(TailLayer);
        if (warnings) Semantics.WarningsAgain(model.Compilation, model.Binding, diagnostics, model.Types);
        if (diagnostics.HasErrors)
        {
            LintFilter.Apply(model.Compilation, model.Types, diagnostics, StringFieldsOf(model.Types, null), options.LintLevels, options.RootPackage,
                options.WarnDeps, Written(options, sources), complete: false);
            return new CompileResult(sources, diagnostics, null, model);
        }
        return Finish(model.Compilation, model.Binding, model.Types, diagnostics, sources, model, options with { Lower = true, LibraryRoots = false }, null, null,
            new PhaseClock(), EmbedReaderFor(sources, options));
    }

    /// <summary>The program's entry module with its macros expanded (<c>lyric expand</c>):
    /// resolved and expanded, not checked; <see cref="CompileResult.Expanded"/> holds the tree, the
    /// parsed one where the program has no site.</summary>
    public static CompileResult Expand(ScriptSource source, CompilerOptions? options = null) =>
        Run(source, Stage.Expand, options ?? new CompilerOptions());

    private enum Stage { Check, Lower, Expand }

    /// <summary>The detail of the check that expands macros, and of the one that runs the
    /// <c>comptime</c> sites: what a progress display tells them from the program's check by.</summary>
    public const string MacrosDetail = "macros", SitesDetail = "compile-time sites",
        StdDetail = "std", StdCachedDetail = "std (cached)";

    private static CompileResult Run(ScriptSource source, Stage stage, CompilerOptions options)
    {
        // every run is timed, whoever listens: the phases and the modules are kept (CompileResult.Profile)
        var timings = new PhaseTimings(options.Progress);
        var result = RunCore(source, stage, options with { Progress = timings });
        return result with { Profile = timings.Snapshot() };
    }

    private static CompileResult RunCore(ScriptSource source, Stage stage, CompilerOptions options)
    {
        var report = options.Progress;
        var times = new PhaseClock();
        StdlibSnapshot? stdSnapshot = null;
        var stdCacheHit = false;
        // A query on a module of a package that was checked whole: the snapshot that check used,
        // not the cache's own — the symbols of the modules attached below point into it.
        var packageSeed = options.IdeQuery && stage == Stage.Check && options.PackageSeed is { } offered && offered.Serves(options)
            ? offered : null;
        var seedTime = TimeSpan.Zero;
        if (packageSeed is not null)
        {
            stdSnapshot = packageSeed.Std;
            stdCacheHit = true;
            times.Mark(PhaseClock.Std);
        }
        else if (options.StdlibCache is { } stdCache)
        {
            var userText = source.TryReadText(options.SourceOverlay);
            stdCache.TryGetOrBuild(options, userText is null ? [] : [userText], out stdSnapshot, out stdCacheHit);
            // A cold cache builds the library's snapshot here; without an entry of its own that
            // time would be charged to reading the file.
            times.Mark(PhaseClock.Std);
        }

        var sources = packageSeed is not null ? packageSeed.Sources.Fork()
            : stdSnapshot is not null ? stdSnapshot.Sources.Fork() : SourcesFor(options);
        var diagnostics = new DiagnosticEngine(sources);

        report?.BeginPhase(Phase.Read, source.DisplayName);
        if (source.Open(sources, diagnostics) is not { } id)
        {
            report?.EndPhase();
            return new CompileResult(sources, diagnostics, null);
        }
        report?.EndPhase();
        times.Mark(PhaseClock.Read);

        report?.BeginPhase(Phase.Parse, source.DisplayName);
        var entryParse = Stopwatch.GetTimestamp();
        var parsedEntry = ParsedModule.Parse(sources, id, diagnostics);
        var entry = parsedEntry.Ast;
        report?.ModuleDone(Phase.Parse, source.ModuleName ?? "main", Stopwatch.GetElapsedTime(entryParse));
        report?.EndPhase();
        times.Mark(PhaseClock.Parse);

        // The module loader times itself: Compilation.Resolve loads the imported modules
        // internally, so the load/resolve boundary is not observable from outside. The wrapper
        // subtracts its own duration from the resolve time.
        var loaderTime = TimeSpan.Zero;
        var loaded = new List<string>();

        // What every exit after the parse hands back: the phases so far, and how many modules the
        // loader supplied, which is the part of a query that a faster loader would remove.
        CompileResult Done(CompileResult result) => result with { Times = times.Phases, ModulesLoaded = loaded.Count, EntryFile = id };

        var stdlib = BuildModuleLoader(sources, diagnostics, options, source.BaseDirectory);

        // what the package's last check can give this module: the modules its buffer imports, as
        // they were checked there
        var seedStarted = Stopwatch.GetTimestamp();
        var closure = packageSeed?.ClosureFor(source.ModuleName, entry, options.SourceOverlay);
        if (packageSeed is not null) seedTime += Stopwatch.GetElapsedTime(seedStarted);
        var cachedBinding = packageSeed?.BindingFor(closure) ?? stdSnapshot?.Binding;
        var cachedTypes = packageSeed?.TypesFor(closure) ?? stdSnapshot?.Types;

        // what the loader gave, by module name: a rebuild after a macro's expansion
        // serves it again, with the expanded tree where there is one, and parses nothing twice
        var parsedModules = new Dictionary<string, LoadedModule>(StringComparer.Ordinal);
        Compilation? compilation = null;
        Compilation Build(IReadOnlyDictionary<string, Module>? trees)
        {
            var built = new Compilation(sources, diagnostics, stdSnapshot?.Builtins)
            {
                Library = options.Library,
                WarnNative = options.WarnDeps,
                PackageDependencies = options.PackageDependencies,
                KnownPackages = options.PackageRoots?.Keys.ToHashSet(StringComparer.Ordinal),
                KnownLengths = options.KnownLengths,
                SkipCachedImports = packageSeed is not null,
                CachedImportsOf = packageSeed is null ? null : packageSeed.ImportsOfCached,
                ModuleOnDisk = ModuleProbe(options),
                // The standard library is ordinary Lyric source and is loaded on demand.
                ModuleLoader = modulePath =>
                {
                    var name = string.Join('.', modulePath);
                    if (parsedModules.TryGetValue(name, out var again))
                        return trees is not null && trees.TryGetValue(name, out var expanded) ? again with { Ast = expanded } : again;
                    report?.UpdateDetail(name);

                    // A name under a module that is attached is an item of it, not a module: said
                    // so without the disk once a query under this seed has found that out.
                    var underModule = packageSeed is not null && modulePath.Length > 1
                        && compilation?.FindModule(modulePath[..^1]) is not null;
                    if (underModule && packageSeed!.KnownMissing(name)) return null;

                    var started = Stopwatch.GetTimestamp();
                    var result = stdlib(modulePath);
                    var took = Stopwatch.GetElapsedTime(started);
                    loaderTime += took;
                    if (result is not null) report?.ModuleDone(Phase.Parse, name, took);
                    if (underModule && result is null) packageSeed!.RememberMissing(name);

                    if (result is not null)
                    {
                        loaded.Add(name);
                        parsedModules[name] = result;
                    }
                    return result;
                },
            };
            stdSnapshot?.AttachTo(built);
            if (closure is not null)
            {
                var attachStarted = Stopwatch.GetTimestamp();
                packageSeed!.AttachTo(built, closure);
                seedTime += Stopwatch.GetElapsedTime(attachStarted);
            }
            var entryName = source.ModuleName ?? "main";
            var entryTree = trees is not null && trees.TryGetValue(entryName, out var expandedEntry) ? expandedEntry : entry;
            built.Entry = built.AddModule(entryTree, source.ModuleName, documentation: parsedEntry.Documentation);
            return built;
        }
        compilation = Build(null);

        // 'std' is the standard library's name: a single file named std.lyr
        // would claim it — a package cannot, its manifest refuses the name.
        if (options.PackageRoots is not null && source.ModuleName is "std")
            diagnostics.Report("LYR-RES0013", Severity.Error, new Span(id, 0, 0),
                "'std' is the standard library's name — a single file named std.lyr would claim it; rename the file");

        options.Cancellation.ThrowIfCancellationRequested();
        report?.BeginPhase(Phase.Load, stdSnapshot is not null ? (stdCacheHit ? StdCachedDetail : StdDetail) : "");
        var resolveStarted = Stopwatch.GetTimestamp();
        using var positionScope = CompilerPosition.Scope(sources, options.Cancellation);
        var binding = compilation.Resolve(options.Cancellation, cachedBinding);
        var resolveTime = Stopwatch.GetElapsedTime(resolveStarted);
        report?.EndPhase(loaderTime);
        report?.ReportPhase(Phase.Resolve, ModuleCount(loaded), resolveTime - loaderTime);
        // The loader runs inside the resolve; its share gets an entry of its own, as above. So does
        // the seed's: what it took to choose and attach the modules of the package's last check.
        if (packageSeed is not null) times.Carve(PhaseClock.Seed, seedTime);
        times.Mark(PhaseClock.Load, PhaseClock.Resolve, loaderTime);

        var embed = EmbedReaderFor(sources, options);

        // macros: every site is expanded before its module is checked; a program
        // without a site pays nothing
        if (!diagnostics.HasErrors && MacroExpander.Sites(compilation, skipCached: packageSeed is not null).Count > 0)
        {
            report?.BeginPhase(Phase.Check, MacrosDetail);
            var expanded = MacroExpander.Expand(compilation, binding, diagnostics, sources, options, embed, trees =>
            {
                var again = Build(trees);
                CompilerPosition.Begin(sources);
                return (again, again.Resolve(options.Cancellation, cachedBinding));
            }, cachedTypes);
            report?.EndPhase();
            if (expanded is null) return Done(new CompileResult(sources, diagnostics, null));
            (compilation, binding) = expanded.Value;
            entry = compilation.AstOf(compilation.Entry!);
        }
        if (stage == Stage.Expand) return Done(new CompileResult(sources, diagnostics, null) { Expanded = diagnostics.HasErrors ? null : entry });

        options.Cancellation.ThrowIfCancellationRequested();
        var parsed = diagnostics.HasErrors; // an error before the check: no program to compute a length with
        report?.BeginPhase(Phase.Check, ModuleCount(loaded));
        var types = Semantics.Analyze(compilation, binding, diagnostics, ideQuery: options.IdeQuery,
            cancellation: options.Cancellation, cachedTypes: cachedTypes, progress: report,
            queryMarker: options.IdeQuery ? options.QueryMarker : null);
        if (compilation.PendingLengths.Count > 0 && !parsed)
        {
            report?.EndPhase();
            // what was said so far is said of a program whose lengths are not known: taken again
            return RunCore(source, stage, options with
            {
                KnownLengths = LengthRound.Next(compilation, binding, types, options, embed),
            });
        }
        if (options.CheckAgain is { } again) types = again(compilation, binding, diagnostics, types);
        report?.EndPhase();
        times.Mark(PhaseClock.Check);
        options.Cancellation.ThrowIfCancellationRequested();

        // From here on every exit carries it. A program WITH errors still has a model, and that is
        // the case an editor cares about most: the text under a cursor is usually mid-edit.
        var model = new SemanticModel(compilation, entry, binding, types);

        // A build that stays in its process takes the check as it is, to go on from it after the edits that follow (LowerChecked).
        if (options.Carry) return Done(new CompileResult(sources, diagnostics, null, model));
        // On a faulty AST or an interactive completion/signature query no evaluation is necessary.
        if (options.IdeQuery) return Done(new CompileResult(sources, diagnostics, null, model));
        if (diagnostics.HasErrors)
            return Done(Stopped(compilation, types, diagnostics, options, sources, model, comptime: null, complete: false));

        // 'comptime' sites: a lowering that hoists each into a function of its own
        // — the module's only roots, so it holds what the sites reach —, the IR interpreter over
        // it, and the real lowering writes each site's value as a constant.
        types.SourcePlace = SourcePlaceFor(sources, options);
        ComptimeTable? comptime;
        if (stdSnapshot is not null && types.ComptimeSites.Count == stdSnapshot.Types.ComptimeSites.Count && !types.HasPerInstanceSites)
        {
            comptime = stdSnapshot.Comptime;
            if (comptime?.Inactive is { } inactive && !inactive.IsEmpty && comptime.Values is not null)
            {
                InactiveUses.Check(compilation, binding, types, diagnostics, inactive, comptime.Values);
                if (diagnostics.HasErrors) return Done(new CompileResult(sources, diagnostics, null, model));
            }
        }
        else
        {
            if (types.ComptimeSites.Count > 0) report?.BeginPhase(Phase.Check, SitesDetail);
            var evaluated = EvaluateSites(compilation, binding, types, diagnostics, options, embed, out comptime);
            if (types.ComptimeSites.Count > 0) report?.EndPhase();
            if (!evaluated) return Done(Stopped(compilation, types, diagnostics, options, sources, model, comptime, complete: false));
        }
        ComputedLengthsHold(compilation, types, diagnostics, comptime);
        WarnDeprecated(compilation, binding, types, diagnostics, options, comptime);
        if (diagnostics.HasErrors) return Done(Stopped(compilation, types, diagnostics, options, sources, model, comptime)); // an 'until' come due
        if (!options.Lower) return Done(Unlowered(compilation, types, diagnostics, options, sources, model, embed, comptime));

        // Lowering limits arrive as LYR-ICE0002 in the same engine and are rendered with file, line and
        // column like any other error.
        //
        // The verifier runs INSIDE the lowering now, and twice — once on what the lowering produced,
        // once on what the optimizations left of it. Neither point is reachable from out here, so
        // the lowering times itself and this caller subtracts, the same arrangement as the module
        // loader inside 'Resolve' above.
        report?.BeginPhase(Phase.Lower);
        var timings = new LoweringTimings();
        var lowering = Stopwatch.StartNew();
        // A program roots in its entry's 'main': a 'pub' function nothing reaches is no part of
        // the binary.
        var ir = ModuleLowerer.Lower(compilation, binding, types, diagnostics,
            optimize: options.Optimize, libraryRoots: false, passes: options.Passes,
            comptime: comptime, timings: timings);
        var lowered = lowering.Elapsed;
        if (ir is not null) report?.UpdateDetail(FunctionCount(ir));
        report?.EndPhase(lowered - timings.Verification);
        if (timings.Verified && ir is not null)
            report?.ReportPhase(Phase.Verify,
                timings.Runs > 1 ? $"{FunctionCount(ir)}, {timings.Runs} runs" : FunctionCount(ir),
                timings.Verification);
        // the lints' levels (16 §5), once every warning is in
        LintFilter.Apply(compilation, types, diagnostics, StringFieldsOf(types, comptime), options.LintLevels, options.RootPackage, options.WarnDeps,
                Written(options, sources));
        return Done(new CompileResult(sources, diagnostics, ir, model)
            { Embedded = embed.Read, ComptimeValues = comptime?.Values, Inactive = comptime?.Inactive });
    }

    /// <summary>
    /// <c>@Deprecated</c>: its uses warn with what its value says —
    /// computed now, so <c>message</c> may be any string a <c>comptime</c> site makes —, and its
    /// <c>until</c> comes due against the version the toolchain claims.
    /// </summary>
    private static void WarnDeprecated(Compilation compilation, BindingResult binding, TypeResult types,
        DiagnosticEngine diagnostics, CompilerOptions options, ComptimeTable? comptime)
    {
        var fieldsOf = StringFieldsOf(types, comptime);
        var analyzer = new WarningAnalyzer(compilation, binding, types, diagnostics);
        analyzer.RunDeprecated(fieldsOf, options.ToolchainVersion ?? ToolchainVersion.Value);
        analyzer.RunForbidImports(fieldsOf);
    }

    /// <summary>An attribute's string fields by name, as the compiler computed its value.</summary>
    private static Func<AttributeNode, IReadOnlyDictionary<string, string>?> StringFieldsOf(TypeResult types, ComptimeTable? comptime) =>
        attribute =>
        {
            if (types.AttributeValueOf(attribute) is not { } site
                || comptime?.Values?.GetValueOrDefault(types.ComptimeSites.IndexOf(site)) is not StructConst value
                || (types.RefOf(attribute) as TypeSymbol)?.Declaration is not StructDecl declared)
                return null;
            // the struct's fields in their order, which is the order of the value's (its layout)
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            var names = declared.Members.OfType<FieldDecl>().Select(f => f.Name).ToArray();
            for (var i = 0; i < Math.Min(names.Length, value.Fields.Length); i++)
                if (value.Fields[i] is StringConst text) fields[names[i]] = text.Value;
            return fields;
        };

    /// <summary>'embed' reads relative to the module that calls, within its package's
    /// directory: the one a package's source root lies in.</summary>
    private static EmbedReader EmbedReaderFor(SourceManager sources, CompilerOptions options) =>
        new(sources.GetPath, whyMissing: options.EmbedMissing, packageDirectories:
            options.PackageRoots?.Values.Select(root => Path.GetDirectoryName(Path.GetFullPath(root))!).ToList() ?? []);

    /// <summary>Where a span begins as the binary names it: a standard-library source
    /// relative to the library's parent directory, as its <c>#line</c> has it; a package's under
    /// the name the build writes for the package's directory (<see cref="CompilerOptions.PlaceNames"/>);
    /// anything else as the source manager has it. Forward slashes on every system, so a program
    /// that prints its <c>@callerFile</c> prints the same on each.</summary>
    internal static Func<Span, (string File, int Line)> SourcePlaceFor(SourceManager sources, CompilerOptions options)
    {
        var stdlib = Path.GetFullPath(options.StdlibRoot ?? StdlibLoader.DefaultRoot());
        var places = options.PlaceNames ?? [];
        return span =>
        {
            var path = sources.GetPath(span.File);
            return (PlaceName(path, stdlib, places).Replace('\\', '/'), sources.LocateStart(span).Line);
        };
    }

    private static string PlaceName(string path, string stdlib, IReadOnlyList<(string From, string To)> places)
    {
        if (!Path.IsPathRooted(path)) return path;
        var full = Path.GetFullPath(path);
        if (Inside(full, stdlib)) return Path.GetRelativePath(Path.GetDirectoryName(stdlib) ?? "", full);
        foreach (var (from, to) in places)
            if (Inside(full, from)) return Path.Combine(to, Path.GetRelativePath(from, full));
        return path;
    }

    private static bool Inside(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return relative != "." && !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    /// <summary>
    /// The 'comptime' sites of a compilation evaluated: a
    /// lowering that hoists each into a function of its own — the module's only roots, so it holds
    /// what the sites reach —, the IR interpreter over it. <paramref name="comptime"/> holds the
    /// values the real lowering writes as constants; <c>null</c> where there is no site. False after
    /// reporting.
    ///
    /// <para>First the sites alone are lowered with what they reach
    /// (<see cref="ComptimeTable.SitesOnly"/>), quietly. Where that has anything to say — a site
    /// that fails, one of a binding the program never reaches among them —, it is said by nobody:
    /// everything is lowered and evaluated again, and that run reports.</para>
    /// </summary>
    internal static bool EvaluateSites(Compilation compilation, BindingResult binding, TypeResult types,
        DiagnosticEngine diagnostics, CompilerOptions options, EmbedReader embed,
        out ComptimeTable? comptime)
    {
        comptime = null;
        if (types.ComptimeSites.Count == 0) return true;
        var quietly = new DiagnosticEngine(compilation.Sources);
        if (EvaluateSites(compilation, binding, types, quietly, options, embed, out comptime, sitesOnly: true)
            && quietly.Count == 0)
            return true;
        return EvaluateSites(compilation, binding, types, diagnostics, options, embed, out comptime, sitesOnly: false);
    }

    private static bool EvaluateSites(Compilation compilation, BindingResult binding, TypeResult types,
        DiagnosticEngine diagnostics, CompilerOptions options, EmbedReader embed,
        out ComptimeTable? comptime, bool sitesOnly)
    {
        comptime = null;
        var hoisting = new ComptimeTable { Hoist = true, SitesOnly = sitesOnly, BuildFollows = options.Lower };
        var hoisted = ModuleLowerer.Lower(compilation, binding, types, diagnostics,
            optimize: false, libraryRoots: false, passes: options.Passes, comptime: hoisting);
        if (hoisted is null || diagnostics.HasErrors) return false;

        // '@When' first: what it leaves out is checked, but its sites are not evaluated
        // — a site of another target's code may read what this one does not have
        var when = WhenSites(compilation, types);
        // the standard library's sites run under the default budget, not the program's
        var stdFiles = compilation.Modules.Where(compilation.IsNative).Select(m => compilation.AstOf(m).Span.File).ToHashSet();
        bool Standard(int site) => stdFiles.Contains(types.ComptimeSites[site].Span.File);
        // an editor's budget caps the program's: its analysis is asked again at the next keystroke
        var quiet = options.EditorBudget is { } cap && cap < options.ComptimeBudget;
        var budget = quiet ? options.EditorBudget!.Value : options.ComptimeBudget;
        var chosen = when.Count == 0 ? new Dictionary<int, IrConstValue>()
            : ComptimeEvaluator.Evaluate(hoisted, types, diagnostics, budget, options.OverflowChecks,
                embed, options.Build, include: when.ContainsKey, standard: Standard, quiet: quiet);
        if (chosen is null) return false;
        var inactive = new Inactivity();
        foreach (var (site, (decl, file)) in when)
            if (chosen.GetValueOrDefault(site) is StructConst { Fields: [BoolConst { Value: false }, ..] })
                if (decl is null) inactive.Module(file); else inactive.Declaration(decl);
        var rest = ComptimeEvaluator.Evaluate(hoisted, types, diagnostics, budget, options.OverflowChecks,
            embed, options.Build, include: i => !when.ContainsKey(i) && !inactive.Covers(types.ComptimeSites[i].Span) && !(hoisting.Skipped?.Contains(i) ?? false),
            standard: Standard, quiet: quiet);
        if (rest is null) return false;
        var instances = ComptimeEvaluator.EvaluateInstances(hoisted, types, diagnostics, hoisting.InstanceSites,
            budget, options.OverflowChecks, embed, options.Build, quiet: quiet);
        if (instances is null) return false;
        var values = new Dictionary<int, IrConstValue>(rest);
        foreach (var (site, value) in chosen) values[site] = value;
        ReportFailedAsserts(compilation, types, diagnostics, values, instances, hoisting.Required);
        if (diagnostics.HasErrors) return false;
        InactiveUses.Check(compilation, binding, types, diagnostics, inactive, values);
        if (diagnostics.HasErrors) return false;
        comptime = new ComptimeTable { Values = values, InstanceValues = instances, Inactive = inactive, Skipped = hoisting.Skipped };
        return true;
    }

    /// <summary>A <c>comptime assert</c> whose condition came to <c>false</c>: said where the
    /// instance was asked for, the condition's place beside it.</summary>
    private static void ReportFailedAsserts(Compilation compilation, TypeResult types, DiagnosticEngine diagnostics,
        IReadOnlyDictionary<int, IrConstValue> values,
        IReadOnlyDictionary<(int Site, string Instance), IrConstValue> instances,
        IReadOnlyDictionary<(int Site, string Instance), Requirement> required)
    {
        HashSet<ComptimeExpr>? left = null;
        for (var i = 0; i < types.ComptimeSites.Count; i++)
        {
            var site = types.ComptimeSites[i];
            if (site.AssertText is not { } text) continue;
            if (!values.Values.Concat(instances.Values).Any(v => v is BoolConst { Value: false })) return;
            if ((left ??= LeftOut(compilation, types, values)).Contains(site)) continue;
            var said = text.Length == 0 ? "" : $": {text}";
            if (!types.IsPerInstanceSite(site))
            {
                if (values.TryGetValue(i, out var value) && value is BoolConst { Value: false })
                    diagnostics.Report("LYR-CT0008", Severity.Error, site.Span, $"the assertion does not hold{said}");
                continue;
            }

            foreach (var (at, asked) in required.Where(r => r.Key.Site == i).OrderBy(r => r.Key.Instance, StringComparer.Ordinal))
            {
                if (!instances.TryGetValue(at, out var value) || value is not BoolConst { Value: false }) continue;
                var with = asked.Values.Length == 0 ? "" : $" (with {asked.Values})";
                var notes = new List<DiagnosticNote> { new(site.Span, "the condition stands here") };
                if (asked.Chain.Count > 1)
                    notes.Add(new(asked.At ?? site.Span, "asked for through " + string.Join(" → ", asked.Chain)));
                diagnostics.Report(new Diagnostic("LYR-CT0008", Severity.Error, asked.At ?? site.Span,
                    $"the assertion does not hold{said}{with}", [.. notes]));
            }
        }
    }

    /// <summary>The conditions standing in a branch a <c>comptime if</c> did not choose: they are no
    /// part of the program. A branch each instance chooses is not among them — there the lowering
    /// asks only the chosen one.</summary>
    private static HashSet<ComptimeExpr> LeftOut(Compilation compilation, TypeResult types, IReadOnlyDictionary<int, IrConstValue> values)
    {
        var left = new HashSet<ComptimeExpr>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<(Node Node, bool Out)>();
        foreach (var module in compilation.Modules) pending.Push((compilation.AstOf(module), false));

        bool? Chosen(Expr condition) =>
            condition is ComptimeExpr site && values.GetValueOrDefault(types.ComptimeSites.IndexOf(site)) is BoolConst value
                ? value.Value : null;

        while (pending.Count > 0)
        {
            var (node, outside) = pending.Pop();
            switch (node)
            {
                case ComptimeAssertStmt asserted when outside:
                    left.Add(asserted.Condition);
                    break;
                case IfStmt { Comptime: true } f when Chosen(f.Condition) is { } taken:
                    pending.Push((f.Condition, outside));
                    pending.Push((f.Then, outside || !taken));
                    if (f.Else is { } otherwise) pending.Push((otherwise, outside || taken));
                    continue;
                case ComptimeIfExpr f when Chosen(f.Condition) is { } taken:
                    pending.Push((f.Then, outside || !taken));
                    pending.Push((f.Else, outside || taken));
                    continue;
            }
            foreach (var child in AstChildren.Of(node)) pending.Push((child, outside));
        }
        return left;
    }

    /// <summary>A computed length was taken from a program that did not know it: the constant has
    /// to come to the same value in the program that does.</summary>
    private static void ComputedLengthsHold(Compilation compilation, TypeResult types,
        DiagnosticEngine diagnostics, ComptimeTable? comptime)
    {
        bool Differs(BindingStmt constant, long value, out long now)
        {
            now = value;
            if (constant.ConstSite is not { } site
                || comptime?.Values?.GetValueOrDefault(types.ComptimeSites.IndexOf(site)) is not IntConst evaluated) return false;
            now = (long)evaluated.Value;
            return now != value;
        }

        var computed = compilation.ComputedConstants.DistinctBy(c => c.Constant).ToList();
        foreach (var (constant, value) in computed)
            if (Differs(constant, value, out var now))
                diagnostics.Report("LYR-SEM0242", Severity.Error, constant.Span,
                    $"'{constant.Name}' depends on itself through a length: it is {value} before that length is known and {now} after");
        foreach (var (constant, value) in compilation.ReadConstants.DistinctBy(c => c.Constant))
            if (computed.All(c => !ReferenceEquals(c.Constant, constant)) && Differs(constant, value, out var now))
                diagnostics.Report("LYR-SEM0244", Severity.Error, constant.Span,
                    $"a length was read from '{constant.Name}' as {value}, but the program computes {now}");
    }

    /// <summary>The sites of the <c>@When</c>s of <c>std.core</c>: each with the declaration
    /// it sits on, or <c>null</c> and the module's file for one on the module header.</summary>
    private static Dictionary<int, (Decl? Decl, FileId File)> WhenSites(Compilation compilation, TypeResult types)
    {
        var found = new Dictionary<int, (Decl?, FileId)>();
        if (compilation.FindModule(["std", "core"])?.Members.LookupLocal("When") is not TypeSymbol when) return found;
        void Note(AttributeNode[] attributes, Decl? decl, FileId file)
        {
            foreach (var attribute in attributes)
                if (ReferenceEquals(types.RefOf(attribute), when) && types.AttributeValueOf(attribute) is { } site)
                    found[types.ComptimeSites.IndexOf(site)] = (decl, file);
        }
        foreach (var module in compilation.Modules)
        {
            var ast = compilation.AstOf(module);
            Note(ast.Attributes, null, ast.Span.File);
            foreach (var decl in ast.Declarations)
                Note(decl switch
                {
                    FunctionDecl f => f.Attributes,
                    StructDecl s => s.Attributes,
                    ClassDecl c => c.Attributes,
                    EnumDecl e => e.Attributes,
                    InterfaceDecl i => i.Attributes,
                    TypeAliasDecl a => a.Attributes,
                    GlobalBindingDecl g => g.Attributes,
                    ExtendDecl x => x.Attributes,
                    _ => [],
                }, decl, ast.Span.File);
        }
        return found;
    }

    /// <summary>Whether a file is one the toolchain wrote from a header: no lint looks at it.</summary>
    private static Func<FileId, bool>? Written(CompilerOptions options, SourceManager sources)
    {
        if (options.PackageBindingRoots is not { Count: > 0 } roots) return null;
        var prefixes = roots.Values.Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r)) + Path.DirectorySeparatorChar).ToList();
        return file => sources.GetPath(file) is { Length: > 0 } path
                       && prefixes.Any(p => Path.GetFullPath(path).StartsWith(p, StringComparison.Ordinal));
    }

    /// <summary>
    /// The module loader every run uses: 'std' from the standard library, a package's from its
    /// roots, everything else from the program's directory.
    ///
    /// <para>The split is by module path rather than by trying one root and then the other. A
    /// precedence rule would let a file at '&lt;program&gt;/std/io/console.lyr' shadow the standard
    /// library silently, and silently is the part that makes it a trap.</para>
    /// </summary>
    private static Func<string[], LoadedModule?> BuildModuleLoader(
        SourceManager sources, DiagnosticEngine diagnostics, CompilerOptions options,
        string fallbackSourceRoot)
    {
        options.Cancellation.ThrowIfCancellationRequested();
        var fromStdlib = StdlibLoader.ForRoot(options.StdlibRoot ?? StdlibLoader.DefaultRoot(),
            sources, diagnostics, options.SourceOverlay, SeedOf(options));
        var fromProject = StdlibLoader.ForProject(
            options.SourceRoot ?? fallbackSourceRoot, sources, diagnostics, options.SourceOverlay);

        // Packages: the name in front, the file under the source root without it, its name
        // exactly as the module path writes it on every platform.
        var packages = options.PackageRoots?.ToDictionary(
            entry => entry.Key,
            entry => (Root: entry.Value,
                Load: StdlibLoader.ForProject(entry.Value, sources, diagnostics, options.SourceOverlay)),
            StringComparer.Ordinal);
        // A package's tests/: 'app.tests.x' is tests/x.lyr — under 'lyric test' alone.
        var tests = options.PackageTestRoots?.ToDictionary(
            entry => entry.Key,
            entry => (Root: entry.Value,
                Load: StdlibLoader.ForProject(entry.Value, sources, diagnostics, options.SourceOverlay)),
            StringComparer.Ordinal);
        // A package's gen/: 'app.gen.x' is gen/x.lyr, what its build
        // script wrote — a module of the package as any other.
        var generated = options.PackageGenRoots?.ToDictionary(
            entry => entry.Key,
            entry => (Root: entry.Value,
                Load: StdlibLoader.ForProject(entry.Value, sources, diagnostics, options.SourceOverlay)),
            StringComparer.Ordinal);

        // A package's bindings: 'app.rl' is rl.lyr there, what the build made of a header.
        var bound = options.PackageBindingRoots?.ToDictionary(
            entry => entry.Key,
            entry => (Root: entry.Value,
                Load: StdlibLoader.ForProject(entry.Value, sources, diagnostics, options.SourceOverlay)),
            StringComparer.Ordinal);

        var loader = (string[] modulePath) =>
        {
            if (modulePath is ["std", ..]) return fromStdlib(modulePath);

            if (packages is not null)
            {
                // the build refuses a module that lies under src/, gen/ or tests/ too (RES0016)
                if (modulePath is [var binder, _, ..] && bound is not null
                    && bound.TryGetValue(binder, out var bindingRoot) && NamedExactly(bindingRoot.Root, modulePath[1..])
                    && File.Exists(Path.Combine([bindingRoot.Root, .. modulePath[1..^1], modulePath[^1] + ".lyr"])))
                    return bindingRoot.Load(modulePath[1..]);
                // 'lyric test' refuses a module that lies under both before it compiles (RES0015).
                if (modulePath is [var owner, "tests", _, ..] && tests is not null
                    && tests.TryGetValue(owner, out var testRoot) && NamedExactly(testRoot.Root, modulePath[2..])
                    && File.Exists(Path.Combine([testRoot.Root, .. modulePath[2..^1], modulePath[^1] + ".lyr"])))
                    return testRoot.Load(modulePath[2..]);
                if (modulePath is [var maker, "gen", _, ..] && generated is not null
                    && generated.TryGetValue(maker, out var genRoot) && NamedExactly(genRoot.Root, modulePath[2..])
                    && File.Exists(Path.Combine([genRoot.Root, .. modulePath[2..^1], modulePath[^1] + ".lyr"])))
                    return genRoot.Load(modulePath[2..]);
                if (modulePath.Length == 0 || !packages.TryGetValue(modulePath[0], out var package)) return null;
                // The root module: 'src/lib.lyr' is the module of the
                // package's own name, and there is no module '<package>.lib' beside it.
                if (modulePath is [_, Compilation.RootModuleFile]) return null;
                string[] file = modulePath.Length == 1 ? [Compilation.RootModuleFile] : modulePath[1..];
                return NamedExactly(package.Root, file) ? package.Load(file) : null;
            }

            return fromProject(modulePath);
        };

        return loader;
    }

    /// <summary>A compilation's source manager: the seed's fork where the options hold a seed of
    /// the library they read, a fresh one otherwise.</summary>
    private static SourceManager SourcesFor(CompilerOptions options) =>
        SeedOf(options) is { } seed ? seed.Fork() : new SourceManager();

    /// <summary>The options' seed, where it is one of the library the options read.</summary>
    private static StdlibSeed? SeedOf(CompilerOptions options) =>
        options.StdlibSeed is { } seed && options.PackageRoots is not null
        && seed.Serves(options.StdlibRoot ?? StdlibLoader.DefaultRoot()) ? seed : null;

    /// <summary>The end of an editor's check, where <see cref="CompilerOptions.Lower"/> is off: the
    /// lints' levels over what was said, no IR. What only the lowering finds — a monomorphization
    /// that does not end (<c>LYR-SEM0197</c>) — is the build's to say.</summary>
    private static CompileResult Unlowered(Compilation compilation, TypeResult types, DiagnosticEngine diagnostics,
        CompilerOptions options, SourceManager sources, SemanticModel model, EmbedReader embed, ComptimeTable? comptime)
    {
        LintFilter.Apply(compilation, types, diagnostics, StringFieldsOf(types, comptime), options.LintLevels, options.RootPackage, options.WarnDeps,
                Written(options, sources));
        return new CompileResult(sources, diagnostics, null, model)
            { Embedded = embed.Read, ComptimeValues = comptime?.Values, Inactive = comptime?.Inactive };
    }

    /// <summary>
    /// The answer of a build that stops behind the check. Its warnings are said as a whole build says
    /// them (<see cref="LintFilter"/>): without it the stop brings those of std and of the packages and
    /// the ones '@Allow' and the levels take back, and the one error stands among thousands of them.
    /// <paramref name="complete"/> says whether every warning was met, which '@Allow' needs.
    /// </summary>
    private static CompileResult Stopped(Compilation compilation, TypeResult types, DiagnosticEngine diagnostics,
        CompilerOptions options, SourceManager sources, SemanticModel model, ComptimeTable? comptime, bool complete = true)
    {
        LintFilter.Apply(compilation, types, diagnostics, StringFieldsOf(types, comptime), options.LintLevels, options.RootPackage, options.WarnDeps,
                Written(options, sources), complete);
        return new CompileResult(sources, diagnostics, null, model);
    }

    /// <summary>
    /// Everything <see cref="Check(ScriptSource, CompilerOptions?)"/> does, over every root of a
    /// project at once: ONE compilation, one source manager, one model.
    ///
    /// <para>One compilation rather than one per root, because symbols are identity objects. An
    /// editor asking "who uses this function" needs the uses in OTHER files bound to the same
    /// symbol the declaration produced, and two compilations of the same text produce two symbol
    /// worlds with nothing to compare.</para>
    ///
    /// <para>Every root is registered before anything resolves, so an import between two roots
    /// finds the module already there instead of reading its file a second time. A root's name
    /// comes from its header when it has one, and from the caller otherwise —
    /// <see cref="ScriptSource.ModuleName"/> is where a caller says what a headerless file is
    /// called, and for a file under the source root that must be the same derivation the import
    /// path makes in the other direction, or the import will not find it.</para>
    ///
    /// <para>Checked as a workspace, not as an executable: two roots may both declare 'main',
    /// because each is the entry point of its own program (see
    /// <see cref="Semantics.Analyze"/>).</para>
    /// </summary>
    public static CompileResult CheckProject(
        IReadOnlyList<ScriptSource> roots, CompilerOptions? options = null)
    {
        options ??= new CompilerOptions();
        var used = new StdlibSnapshot?[1];
        var timings = new PhaseTimings(options.Progress);
        var result = CheckProjectCore(roots, options with { Progress = timings }, used);
        result = result with { Profile = timings.Snapshot() };
        // what a query on one of the package's modules may start from
        return result.Model is { } model && used[0] is { } std
            ? result with { Seed = new PackageSeed(model, result.Sources, std, options) }
            : result;
    }

    private static CompileResult CheckProjectCore(
        IReadOnlyList<ScriptSource> roots, CompilerOptions options, StdlibSnapshot?[] used)
    {
        StdlibSnapshot? stdSnapshot = null;
        var stdCacheHit = false;
        if (options.StdlibCache is { } stdCache)
        {
            var texts = roots.Select(r => r.TryReadText(options.SourceOverlay))
                .Where(t => t is not null)!;
            stdCache.TryGetOrBuild(options, texts!, out stdSnapshot, out stdCacheHit);
        }
        used[0] = stdSnapshot;

        var sources = stdSnapshot is not null ? stdSnapshot.Sources.Fork() : SourcesFor(options);
        var diagnostics = new DiagnosticEngine(sources);

        var baseLoader = BuildModuleLoader(sources, diagnostics, options,
            roots.Count > 0 ? roots[0].BaseDirectory : Directory.GetCurrentDirectory());

        var times = new PhaseClock();
        var report = options.Progress;
        var parsedRoots = new List<(ParsedModule Parsed, string? Name)>(roots.Count);
        report?.BeginPhase(Phase.Parse, $"{roots.Count} modules");
        foreach (var root in roots)
        {
            options.Cancellation.ThrowIfCancellationRequested();
            if (root.Open(sources, diagnostics) is not { } id) continue;

            var rootParse = Stopwatch.GetTimestamp();
            var parsed = ParsedModule.Parse(sources, id, diagnostics);
            report?.ModuleDone(Phase.Parse, root.ModuleName ?? root.DisplayName, Stopwatch.GetElapsedTime(rootParse));
            parsedRoots.Add((parsed, root.ModuleName));
        }

        // No root could even be opened. The diagnostics say why, and there is no module to hang a
        // model on.
        report?.EndPhase();
        if (parsedRoots.Count == 0) return new CompileResult(sources, diagnostics, null);
        times.Mark(PhaseClock.Parse);
        options.Cancellation.ThrowIfCancellationRequested();

        var parsedModules = new Dictionary<string, LoadedModule>(StringComparer.Ordinal);
        Compilation Build(IReadOnlyDictionary<string, Module>? trees, out ModuleSymbol? entrySymbol)
        {
            var built = new Compilation(sources, diagnostics, stdSnapshot?.Builtins)
            {
                ModuleLoader = modulePath =>
                {
                    var name = string.Join('.', modulePath);
                    if (parsedModules.TryGetValue(name, out var again))
                        return trees is not null && trees.TryGetValue(name, out var expanded) ? again with { Ast = expanded } : again;
                    var started = Stopwatch.GetTimestamp();
                    var loaded = baseLoader(modulePath);
                    if (loaded is not null)
                    {
                        parsedModules[name] = loaded;
                        report?.ModuleDone(Phase.Parse, name, Stopwatch.GetElapsedTime(started));
                    }
                    return loaded;
                },
                WarnNative = options.WarnDeps,
                PackageDependencies = options.PackageDependencies,
                KnownPackages = options.PackageRoots?.Keys.ToHashSet(StringComparer.Ordinal),
                KnownLengths = options.KnownLengths,
                ModuleOnDisk = ModuleProbe(options),
            };
            stdSnapshot?.AttachTo(built);
            entrySymbol = null;
            var programs = new List<ModuleSymbol>();
            foreach (var (parsed, name) in parsedRoots)
            {
                var tree = name is not null && trees is not null && trees.TryGetValue(name, out var expandedRoot)
                    ? expandedRoot : parsed.Ast;
                var added = built.AddModule(tree, name, documentation: parsed.Documentation);
                entrySymbol ??= added;
                if (name is not null && options.ProgramEntries?.Contains(name) == true) programs.Add(added);
            }
            if (programs.Count > 0) (built.Entry, built.Entries) = (programs[0], programs);
            return built;
        }

        var compilation = Build(null, out var entryModule);
        var entry = compilation.AstOf(entryModule!);

        using var positionScope = CompilerPosition.Scope(sources, options.Cancellation);
        if (stdSnapshot is not null)
        {
            report?.BeginPhase(Phase.Load, stdCacheHit ? StdCachedDetail : StdDetail);
            report?.EndPhase();
        }
        report?.BeginPhase(Phase.Resolve);
        var binding = compilation.Resolve(options.Cancellation, stdSnapshot?.Binding);
        report?.EndPhase();
        var broken = diagnostics.HasErrors; // an error before the check: no program to compute a length with
        times.Mark(PhaseClock.Resolve);
        options.Cancellation.ThrowIfCancellationRequested();

        var embed = EmbedReaderFor(sources, options);
        if (!diagnostics.HasErrors && MacroExpander.Sites(compilation).Count > 0)
        {
            report?.BeginPhase(Phase.Check, MacrosDetail);
            var expanded = MacroExpander.Expand(compilation, binding, diagnostics, sources, options, embed, trees =>
            {
                var again = Build(trees, out var nextEntry);
                entryModule = nextEntry;
                CompilerPosition.Begin(sources);
                return (again, again.Resolve(options.Cancellation, stdSnapshot?.Binding));
            }, stdSnapshot?.Types);
            report?.EndPhase();
            if (expanded is null) return new CompileResult(sources, diagnostics, null) { Times = times.Phases };
            (compilation, binding) = expanded.Value;
            entry = compilation.AstOf(entryModule!);
        }

        // several programs at once: say before anything is checked whether one compilation stands for them
        if (options.ProgramEntries is not null && ProgramsTogether.Apart(compilation, binding) is { } apart)
            return new CompileResult(sources, diagnostics, null) { Times = times.Phases, Apart = apart };

        report?.BeginPhase(Phase.Check, $"{compilation.Modules.Count} modules");
        var types = Semantics.Analyze(compilation, binding, diagnostics, singleProgram: false,
            ideQuery: options.IdeQuery, cancellation: options.Cancellation, cachedTypes: stdSnapshot?.Types, progress: report);
        report?.EndPhase();
        if (compilation.PendingLengths.Count > 0 && !broken)
            return CheckProjectCore(roots, options with
            {
                KnownLengths = LengthRound.Next(compilation, binding, types, options, EmbedReaderFor(sources, options)),
            }, used);
        times.Mark(PhaseClock.Check);
        options.Cancellation.ThrowIfCancellationRequested();

        var model = new SemanticModel(compilation, entry, binding, types);

        if (options.IdeQuery) return new CompileResult(sources, diagnostics, null, model) { Times = times.Phases };
        if (diagnostics.HasErrors)
        {
            var stopped = Stopped(compilation, types, diagnostics, options, sources, model, comptime: null, complete: false) with { Times = times.Phases };
            if (options.ProgramEntries is null) return stopped;
            return (ProgramsTogether.Borrowed(compilation, binding, types, listed: false) ?? ProgramsTogether.ApartWithErrors(diagnostics.Diagnostics)) is { } why
                ? stopped with { Apart = why }
                : stopped with { Standing = true };
        }

        if (options.ProgramEntries is null)
            return Finish(compilation, binding, types, diagnostics, sources, model, options, stdSnapshot, report, times, embed);

        if (ProgramsTogether.Borrowed(compilation, binding, types, listed: false) is { } borrowed)
            return new CompileResult(sources, diagnostics, null, model) { Times = times.Phases, Apart = borrowed };
        var listed = false;
        if (types.MetaConformances is { } conformances)
            types.MetaConformances = type => { listed = true; return conformances(type); };
        var together = Finish(compilation, binding, types, diagnostics, sources, model, options, stdSnapshot, report, times, embed);
        return listed && ProgramsTogether.Borrowed(compilation, binding, types, listed: true) is { } asked
            ? together with { Apart = asked }
            : together;
    }

    /// <summary>What a check that went through says after it: the values of the compile-time sites, the deprecations, the lints. The messages are
    /// under a layer of their own, so that a check that is taken again can take them back.</summary>
    private static CompileResult Finish(Compilation compilation, BindingResult binding, TypeResult types, DiagnosticEngine diagnostics,
        SourceManager sources, SemanticModel model, CompilerOptions options, StdlibSnapshot? stdSnapshot, ICompilerProgress? report,
        PhaseClock times, EmbedReader embed)
    {
        var layer = diagnostics.Layer;
        diagnostics.Layer = TailLayer;
        try
        {
            // Every build that lowers evaluates — a library by itself too; an
            // attribute's value is read from here ('lyric test' its '@Test').
            types.SourcePlace = SourcePlaceFor(sources, options);
            ComptimeTable? comptime;
            var evaluated = true;
            if (stdSnapshot is not null && types.ComptimeSites.Count == stdSnapshot.Types.ComptimeSites.Count && !types.HasPerInstanceSites)
            {
                comptime = stdSnapshot.Comptime;
                if (comptime?.Inactive is { } inactive && !inactive.IsEmpty && comptime.Values is not null)
                {
                    InactiveUses.Check(compilation, binding, types, diagnostics, inactive, comptime.Values);
                    if (diagnostics.HasErrors) evaluated = false;
                }
            }
            else
            {
                if (types.ComptimeSites.Count > 0) report?.BeginPhase(Phase.Check, SitesDetail);
                evaluated = EvaluateSites(compilation, binding, types, diagnostics, options, embed, out comptime);
                if (types.ComptimeSites.Count > 0) report?.EndPhase();
            }
            times.Mark(PhaseClock.Evaluate);
            if (evaluated) ComputedLengthsHold(compilation, types, diagnostics, comptime);
            if (!evaluated)
                return Stopped(compilation, types, diagnostics, options, sources, model, comptime, complete: false) with { Times = times.Phases };
            WarnDeprecated(compilation, binding, types, diagnostics, options, comptime);
            if (diagnostics.HasErrors) // an 'until' come due
                return Stopped(compilation, types, diagnostics, options, sources, model, comptime) with { Times = times.Phases };
            options.Cancellation.ThrowIfCancellationRequested();
            if (!options.Lower)
            {
                var unlowered = Unlowered(compilation, types, diagnostics, options, sources, model, embed, comptime);
                times.Mark(PhaseClock.Lint);
                return unlowered with { Times = times.Phases };
            }

            report?.BeginPhase(Phase.Lower);
            var ir = ModuleLowerer.Lower(compilation, binding, types, diagnostics,
                optimize: options.Optimize, libraryRoots: options.LibraryRoots, passes: options.Passes, comptime: comptime);
            report?.EndPhase();
            times.Mark(PhaseClock.Lower);
            if (ir is null)
                return Stopped(compilation, types, diagnostics, options, sources, model, comptime) with { Times = times.Phases };
            LintFilter.Apply(compilation, types, diagnostics, StringFieldsOf(types, comptime), options.LintLevels, options.RootPackage, options.WarnDeps,
                    Written(options, sources));
            times.Mark(PhaseClock.Lint);

            return new CompileResult(sources, diagnostics, ir, model)
                { Embedded = embed.Read, ComptimeValues = comptime?.Values, Inactive = comptime?.Inactive, Times = times.Phases };
        }
        finally { diagnostics.Layer = layer; }
    }

    /// <summary>The layer what a check says after it (the sites, the deprecations, the lints) is said under.</summary>
    public const string TailLayer = "tail";

    /// <summary>
    /// What <see cref="Finish"/> says, said again over a model that an edit was taken in: the old messages are taken back, and the sites and the lints
    /// are gone over once more. For the editor's check, which does not lower.
    /// </summary>
    /// <param name="warnings">Whether the warnings are said first (<see cref="Semantics.WarningsAgain"/>): an editor that took the edit in place says them here.</param>
    /// <remarks>Stops where <see cref="CompilerOptions.Cancellation"/> is cancelled, at the next function, site or module, and says nothing of it: the diagnostics
    /// are what it had said until then, which is why an editor gives it a copy (<see cref="DiagnosticEngine.Fork"/>).</remarks>
    public static string FinishAgain(SemanticModel model, SourceManager sources, DiagnosticEngine diagnostics, CompilerOptions options, PackageSeed? seed, bool warnings = false)
    {
        using var positionScope = CompilerPosition.Scope(sources, options.Cancellation);
        // what the last run's sites said is taken back first: an error of it left standing would end the warning passes at once
        diagnostics.TakeBackLayer(TailLayer);
        if (warnings) Semantics.WarningsAgain(model.Compilation, model.Binding, diagnostics, model.Types);
        if (diagnostics.HasErrors)
        {
            // what a build that stops at the check says: its warnings as the allows and the levels leave them
            LintFilter.Apply(model.Compilation, model.Types, diagnostics, StringFieldsOf(model.Types, null), options.LintLevels, options.RootPackage, options.WarnDeps,
                Written(options, sources), complete: false);
            return "the program has errors";
        }
        var embed = EmbedReaderFor(sources, options);
        var times = new PhaseClock();
        Finish(model.Compilation, model.Binding, model.Types, diagnostics, sources, model, options with { Lower = false }, seed?.Std, null, times, embed);
        return string.Join(", ", times.Phases.Select(p => $"{p.Phase} {p.Time.TotalMilliseconds:F0} ms"));
    }


    /// <summary>
    /// Whether the file of a module path is named exactly as the path writes it: on a file
    /// system that ignores case, <c>import app.Util</c> would otherwise read <c>util.lyr</c> on one
    /// machine and nothing on the next. Segment by segment, by the names the directories list.
    /// </summary>
    private static bool NamedExactly(string root, string[] path)
    {
        var directory = root;
        for (var i = 0; i < path.Length; i++)
        {
            var name = i == path.Length - 1 ? path[i] + ".lyr" : path[i];
            if (!Directory.Exists(directory)) return false;
            var found = Directory.EnumerateFileSystemEntries(directory, name, new EnumerationOptions
            {
                MatchCasing = MatchCasing.CaseInsensitive,
                RecurseSubdirectories = false,
            }).Select(Path.GetFileName).ToList();
            if (found.Count > 0 && !found.Contains(name, StringComparer.Ordinal)) return false;
            directory = Path.Combine(directory, name);
        }
        return true;
    }

    /// <summary>Whether a package of the program holds the module of a path as a file, named
    /// exactly (<see cref="Compilation.ModuleOnDisk"/>); <c>null</c> without packages. The root
    /// module's file is the module of the package's name, not one named <c>lib</c>.</summary>
    private static Func<string[], bool>? ModuleProbe(CompilerOptions options) =>
        options.PackageRoots is not { } roots
            ? null
            : path => path.Length > 1 && roots.TryGetValue(path[0], out var root)
                      && path is not [_, Compilation.RootModuleFile]
                      && File.Exists(Path.Combine([root, .. path[1..^1], path[^1] + ".lyr"]))
                      && NamedExactly(root, path[1..]);

    private static string ModuleCount(List<string> loaded) =>
        loaded.Count == 0 ? "1 module" : $"{loaded.Count + 1} modules";

    private static string FunctionCount(IrModule ir) =>
        ir.Functions.Count == 1 ? "1 function" : $"{ir.Functions.Count} functions";

    /// <summary>
    /// Reads a file into a fresh <see cref="SourceManager"/>: the shared preamble of the debug
    /// commands <c>tokenize</c> and <c>parse</c>, which branch off before the resolver and do not
    /// go through <see cref="Run"/>.
    /// </summary>
    public static (SourceManager Sources, DiagnosticEngine Diagnostics, FileId Id) Read(string path)
    {
        var sources = new SourceManager();
        var diagnostics = new DiagnosticEngine(sources);
        try
        {
            return (sources, diagnostics, sources.AddFromDisk(path));
        }
        catch
        {
            diagnostics.Report(CliDiagnostics.FileUnreadable, Severity.Error, default,
                $"failed to read file: {path}");
            return (sources, diagnostics, FileId.None);
        }
    }
}

/// <summary>
/// The front end's answer about a program, as opposed to its output.
///
/// <para>The three tables belong together and are useless apart: a symbol from
/// <see cref="Binding"/> is looked up in <see cref="Types"/>, and both are keyed by nodes that only
/// <see cref="Compilation"/> can hand out. Passing them as one value keeps a caller from holding a
/// binding table from one run beside a type table from another.</para>
/// </summary>
/// <param name="Entry">The module that was compiled, as opposed to the ones it imported.</param>
public sealed record SemanticModel(
    Compilation Compilation,
    Module Entry,
    BindingResult Binding,
    TypeResult Types)
{
    /// <summary>
    /// What was written above each declaration, across every module that was read.
    ///
    /// <para>Forwarded rather than stored: the compilation gathers it as modules arrive, and a copy
    /// here would be a second table to keep in step with the first.</para>
    /// </summary>
    public DocumentationTable Documentation => Compilation.Documentation;
}

/// <summary>
/// What a compiler run needs besides the source file.
///
/// <para>A record rather than a growing parameter list.</para>
/// </summary>
public sealed record CompilerOptions
{
    /// <summary>For a file <c>embed</c> did not find, absolute: why, where the build knows a reason
    /// the compiler cannot — a package from git holds its package content alone. <c>null</c> for
    /// none.</summary>
    public Func<string, string?>? EmbedMissing { get; init; }

    /// <summary>Where the standard library lives. <c>null</c> means
    /// <c>StdlibLoader.DefaultRoot()</c>: <c>LYRIC_STDLIB</c> or the directory next to the
    /// binary.</summary>
    public string? StdlibRoot { get; init; }

    /// <summary>The standard library parsed once (<see cref="Parsing.StdlibSeed"/>): an editor's
    /// compilations follow each other and need not parse it again. Taken where it is the seed of
    /// <see cref="StdlibRoot"/>.</summary>
    public Parsing.StdlibSeed? StdlibSeed { get; init; }

    /// <summary>Cached resolved and checked <c>std</c> snapshots across compilations.</summary>
    public StdlibCache? StdlibCache { get; init; }

    /// <summary>The last complete check of the package the queried module belongs to, from
    /// <see cref="CompileResult.Seed"/> of <see cref="SourceCompiler.CheckProject"/>. Read by an
    /// <see cref="IdeQuery"/> only: the modules the queried module imports are taken from it.</summary>
    public PackageSeed? PackageSeed { get; init; }

    /// <summary>Given what the check made: the result the compiler goes on with. A caller that takes modules out of the result and
    /// checks them again returns the result it ends with; the proof that a module can be checked alone is such a caller.
    /// No tool of the compiler sets it (not the command line, not the language server): only tests do.</summary>
    public Func<Compilation, BindingResult, DiagnosticEngine, TypeResult, TypeResult>? CheckAgain { get; init; }

    /// <summary>An editor's cap on the budget of each <c>comptime</c> site, below the program's own
    /// (<see cref="ComptimeBudget"/>): a site of the program that runs out of it stays without a
    /// value and without a finding, which the build gives under the program's budget. The
    /// standard library's sites keep theirs.</summary>
    public long? EditorBudget { get; init; }

    /// <summary>Whether the compilation is lowered after it checked. An editor's is not: it shows
    /// what the checker and the evaluation say, and the lowering's findings are the build's.</summary>
    public bool Lower { get; init; } = true;

    /// <summary>Whether the run stops when the check is done, with the model and what the check said: a build that is kept in its
    /// process (<c>build --watch</c>) goes on from there, <see cref="SourceCompiler.LowerChecked"/> after each edit.</summary>
    public bool Carry { get; init; }

    /// <summary>For <see cref="SourceCompiler.CheckProject"/> of several programs at once
    /// (<c>lyric check</c>): the modules among the roots that are a program's entry. Each is held
    /// to the rules of an entry, and <see cref="CompileResult.Apart"/> says where one compilation
    /// would not say what the programs say one by one.</summary>
    public IReadOnlyList<string>? ProgramEntries { get; init; }

    /// <summary>Whether <see cref="SourceCompiler.CheckProject"/> lowers from every <c>pub</c>
    /// function, as a library's does; without, from the programs' <c>main</c>s alone.</summary>
    public bool LibraryRoots { get; init; } = true;

    /// <summary>Whether the build is a library C links (<c>lyric build --lib</c>): the entry module
    /// is the library's root, which has no <c>main</c> to start from — its exports are the roots.</summary>
    public bool Library { get; init; }

    /// <summary>Stops the compilation between its phases — an editor's, when the text it reads has
    /// changed meanwhile — with an <see cref="OperationCanceledException"/>.</summary>
    public CancellationToken Cancellation { get; init; }

    /// <summary>Fast interactive query mode (completion/signatureHelp): skips lints, warning passes,
    /// doc-link checks, comptime site hoisting/evaluation, and lowering after type checking.</summary>
    public bool IdeQuery { get; init; }

    /// <summary>With <see cref="IdeQuery"/>: the text an editor put where the cursor is. The checker
    /// notes which type the position of the name containing it expects, and offers a way to ask
    /// whether a symbol's type fits it (<see cref="TypeResult.Expectation"/>). <c>null</c> notes nothing.</summary>
    public string? QueryMarker { get; init; }

    /// <summary>Where phase reports go. <c>null</c> means nobody is listening, and the compiler
    /// then runs with no output dependency at all.</summary>
    public ICompilerProgress? Progress { get; init; }

    /// <summary>
    /// Where the program's own modules are looked up. <c>null</c> means the directory of the entry
    /// file, which is what a program without a project file gets.
    ///
    /// <para>Filled from the manifest by the tools that read one.
    /// Deliberately not discovered here: a program being compiled must not be able to widen what
    /// the compiler looks at by placing a file beside itself, so the decision belongs to the
    /// caller.</para>
    /// </summary>
    public string? SourceRoot { get; init; }

    /// <summary>
    /// Lyric 5's packages, by name, each naming its source root:
    /// <c>["app"] = "…/app/src"</c> makes <c>import app.net.http</c> read
    /// <c>…/app/src/net/http.lyr</c> — the package's name is the first segment of every module
    /// path, its files lie under the root without it.
    ///
    /// <para>Set, it is the whole of what a program reaches besides <c>std</c>: there is no lookup
    /// beside the entry file, and a single file — given none — imports only <c>std</c>. Every module
    /// is named by its path then, and a <c>module</c> header is refused (LYR-RES0008).</para>
    /// </summary>
    public IReadOnlyDictionary<string, string>? PackageRoots { get; init; }

    /// <summary>What each package declares it imports from, by name;
    /// <c>null</c> where no package rules apply.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>>? PackageDependencies { get; init; }

    /// <summary>The name the binary writes for each directory its sources lie in, as
    /// the build hands the C compiler its <c>-ffile-prefix-map</c>: what <c>@callerFile</c> gives
    /// is then what a backtrace shows, and no machine's path. Without, a source's path as
    /// the source manager has it.</summary>
    public IReadOnlyList<(string From, string To)>? PlaceNames { get; init; }

    /// <summary>The version the toolchain claims, which a <c>@Deprecated</c>'s <c>until</c> comes
    /// due against: <c>lyric5</c>'s own. Without,
    /// <see cref="Lyric.Core.ToolchainVersion.Value"/>.</summary>
    public string? ToolchainVersion { get; init; }

    /// <summary>Each package's lint levels (spec 16 §5), by name: its <c>[lints]</c>, the root's with the
    /// command line's in front.</summary>
    public IReadOnlyDictionary<string, LintSettings>? LintLevels { get; init; }

    /// <summary>The package the build is for: the warnings of the others are not said unless
    /// <see cref="WarnDeps"/>.</summary>
    public string? RootPackage { get; init; }

    /// <summary><c>--warn-deps</c>: the dependencies' warnings are said too.</summary>
    public bool WarnDeps { get; init; }

    /// <summary>
    /// A package's <c>tests/</c>, by the package's name: its files are
    /// modules of the package, <c>tests/math.lyr</c> in <c>app</c> is <c>app.tests.math</c>. Only
    /// <c>lyric test</c> names them; a build of a program reaches no test.
    /// </summary>
    public IReadOnlyDictionary<string, string>? PackageTestRoots { get; init; }

    /// <summary>
    /// A package's <c>gen/</c>, by the package's name: what its build
    /// script wrote, modules of the package — <c>gen/schema.lyr</c> in <c>app</c> is
    /// <c>app.gen.schema</c>.
    /// </summary>
    public IReadOnlyDictionary<string, string>? PackageGenRoots { get; init; }

    /// <summary>
    /// A package's modules made from C headers (spec 15 §5.4), by the package's name: the
    /// directory that holds them — <c>rl.lyr</c> there is <c>app.rl</c>. No lint looks at them.
    /// </summary>
    public IReadOnlyDictionary<string, string>? PackageBindingRoots { get; init; }

    /// <summary>
    /// Text to use instead of what lies on disk, by absolute file path. A module found at one of
    /// these paths is read from here, and one that exists only here is found all the same.
    ///
    /// <para>An editor holds the authoritative text of every file it has open, saved or not. Without
    /// this, a program is compiled against its own buffer and against the SAVED version of every
    /// module it imports, and the two disagree for as long as an edit is unsaved.</para>
    ///
    /// <para>Supply it with a comparer that matches the platform's idea of path equality; it is
    /// looked up with <see cref="Path.GetFullPath(string)"/> applied to the candidate.</para>
    /// </summary>
    public IReadOnlyDictionary<string, string>? SourceOverlay { get; init; }

    /// <summary>
    /// Whether the SourceMap section is written. Both profiles keep it: a panic that names a line
    /// is worth the bytes, and the moment it is needed is the moment nobody planned for it.
    ///
    /// <para>Turning it off produces exactly the file a build produced before the section existed,
    /// which is what makes stripping a decision with no other consequence.</para>
    /// </summary>
    public bool SourceMap { get; init; } = Profile.Default.SourceMap;

    /// <summary>Whether the DebugInfo section (slot names) and the Names entries no attribute row
    /// demands are written. The debug profile keeps them: the moment a debugger is attached is
    /// the moment nobody planned for it. The release profile drops them.</summary>
    public bool DebugInfo { get; init; } = Profile.Default.DebugInfo;

    /// <summary>Whether the IR optimizations (inlining, scalar replacement, devirtualization)
    /// run. The debug profile turns them off: an inlined callee has no frame to show, and a
    /// scalar-replaced struct no longer exists as one value. The three defaults here are
    /// <see cref="Profile.Default"/>'s, so <c>new CompilerOptions()</c> IS the default profile.</summary>
    public bool Optimize { get; init; } = Profile.Default.Optimize;

    /// <summary>Which of the optimizations run when <see cref="Optimize"/> is on. All of them
    /// unless a diagnostic switch (<c>--no-inline</c> and its siblings) takes one out to bisect a
    /// finding.</summary>
    public IrPasses Passes { get; init; } = IrPasses.All;

    /// <summary>Whether integer overflow panics, the profile's <c>overflowChecks</c>: at
    /// compile time as in the binary, so <c>comptime f()</c> is <c>f()</c>.</summary>
    public bool OverflowChecks { get; init; } = true;

    /// <summary>The steps one <c>comptime</c> site may take.</summary>
    public long ComptimeBudget { get; init; } = ComptimeEvaluator.DefaultBudget;

    /// <summary>The computed values of constants a length names, from the round before this one
    /// (<see cref="LengthRound"/>).</summary>
    internal IReadOnlyDictionary<Lyric.Resolver.LengthKey, Lyric.Resolver.ComputedLength> KnownLengths { get; init; } =
        new Dictionary<Lyric.Resolver.LengthKey, Lyric.Resolver.ComputedLength>();

    /// <summary>What the build is for and as: <c>std.core</c>'s <c>target</c> and
    /// <c>profile</c> — a cross-build's target, not the host's. The host in the debug profile
    /// without.</summary>
    public BuildFacts Build { get; init; } = BuildFacts.Host;
}

/// <summary>
/// What a compiler run leaves behind. <see cref="Ir"/> is <c>null</c> when the lowering was not
/// reached or not requested;
/// </summary>
/// <param name="Model">
/// What the front end knew when it was done: the modules, the resolved names, the types. It is
/// <c>null</c> only when the run stopped before the sema, which happens when the source could not
/// be opened at all.
///
/// <para>Carried out rather than dropped because a batch compile is not the only caller. Everything
/// a tool can say ABOUT a program rather than about its bytes — a type under the cursor, the
/// declaration a name refers to — is in these three tables, and rebuilding them outside would mean
/// running the front end a second time and getting a second answer to the same question.</para>
/// </param>
/// <summary>A stopwatch read at the end of each phase: what each one took since the last.</summary>
internal sealed class PhaseClock
{
    public const string Parse = "parse", Resolve = "resolve", Check = "check", Evaluate = "evaluate",
        Lower = "lower", Lint = "lint", Read = "read", Load = "load", Std = "std", Seed = "seed";

    private readonly List<(string, TimeSpan)> _phases = [];
    private long _last = Stopwatch.GetTimestamp();

    public IReadOnlyList<(string Phase, TimeSpan Time)> Phases => _phases;

    /// <summary>Ends <paramref name="phase"/>, first recording <paramref name="inner"/> as the part of it
    /// that has a name of its own, so the two add up to the time since the last mark.</summary>
    public void Mark(string inner, string phase, TimeSpan innerTime)
    {
        var now = Stopwatch.GetTimestamp();
        var whole = Stopwatch.GetElapsedTime(_last, now);
        _phases.Add((inner, innerTime));
        _phases.Add((phase, whole > innerTime ? whole - innerTime : TimeSpan.Zero));
        _last = now;
    }

    /// <summary>Records <paramref name="phase"/> as having taken <paramref name="time"/> out of the
    /// span that the next mark closes, which is then shorter by as much.</summary>
    public void Carve(string phase, TimeSpan time)
    {
        _phases.Add((phase, time));
        _last += (long)(time.TotalSeconds * Stopwatch.Frequency);
    }

    public void Mark(string phase)
    {
        var now = Stopwatch.GetTimestamp();
        _phases.Add((phase, Stopwatch.GetElapsedTime(_last, now)));
        _last = now;
    }
}

public sealed record CompileResult(
    SourceManager Sources,
    DiagnosticEngine Diagnostics,
    IrModule? Ir,
    SemanticModel? Model = null)
{
    /// <summary>No error was reported. Warnings do not count.</summary>
    public bool Ok => !Diagnostics.HasErrors;

    /// <summary>The files <c>embed</c> read while the program compiled,
    /// absolute: inputs of the build beside its sources.</summary>
    public IReadOnlyList<string> Embedded { get; init; } = [];

    /// <summary>Each 'comptime' site's value by its index in the model's sites, where the
    /// compilation evaluated any — an attribute's among them.</summary>
    public IReadOnlyDictionary<int, IrConstValue>? ComptimeValues { get; init; }

    /// <summary>What the build leaves out: a <c>@Test</c> there is no test of this target.</summary>
    public Lyric.Ir.Lowering.Inactivity? Inactive { get; init; }

    /// <summary>The entry module after the macros' expansion, from
    /// <see cref="SourceCompiler.Expand"/> alone; <c>null</c> after an error.</summary>
    public Module? Expanded { get; init; }

    /// <summary>Where the compile's time went, phase by phase in the order they ran, as far as it got:
    /// from <see cref="SourceCompiler.CheckProject"/> and from a single file once it has been parsed;
    /// <c>null</c> otherwise.</summary>
    public IReadOnlyList<(string Phase, TimeSpan Time)>? Times { get; init; }

    /// <summary>What the run took by phase and by module, however it ended; the phases once each,
    /// the modules' parse and check (<c>--timings</c>).</summary>
    public CompileProfile? Profile { get; init; }

    /// <summary>Why the programs of <see cref="CompilerOptions.ProgramEntries"/> are to be checked
    /// one by one; <c>null</c> where this compilation stands for all of them.</summary>
    public string? Apart { get; init; }

    /// <summary>Of a check of several programs at once that found an error: its errors are the
    /// programs', and none needs to be checked by itself.</summary>
    public bool Standing { get; init; }

    /// <summary>How many modules the module loader supplied to a single-file compile, the entry not
    /// among them; <c>null</c> from the entries that do not count.</summary>
    public int? ModulesLoaded { get; init; }

    /// <summary>The file the compile opened for its source, in <see cref="Sources"/>: a compile that
    /// started from a package's sources holds an older file of the same path beside it, so a path
    /// does not say which. <see cref="FileId.None"/> where the source was never opened.</summary>
    public FileId EntryFile { get; init; }

    /// <summary>What a query on a module of this package may start from, from
    /// <see cref="SourceCompiler.CheckProject"/> alone; <c>null</c> otherwise.</summary>
    public PackageSeed? Seed { get; init; }

    /// <summary>Renders every diagnostic exactly once and reports whether the run was clean.
    /// </summary>
    public bool Render(TextWriter error)
    {
        Diagnostics.RenderText(error);
        return Ok;
    }
}
