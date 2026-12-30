using System.Collections.Concurrent;
using Lyric.AST;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Lsp.Analysis;

/// <summary>
/// One finished analysis as seen from ONE FILE, kept so questions can be answered between compiles.
///
/// <para>They belong together and are useless apart: the model is keyed by nodes whose spans point
/// at <see cref="File"/> in <see cref="Sources"/>, and <see cref="Text"/> is what those offsets
/// count into. A position converted against any other text addresses this tree at the wrong
/// place.</para>
///
/// <para><see cref="Root"/> is the module AST of this file, the walk root for every question about
/// a cursor in it. A workspace compilation holds many modules, and <see cref="SemanticModel.Entry"/>
/// is the right root for exactly one of them; several snapshots of one project share the model and
/// differ in exactly this member, the file and the text.</para>
///
/// <para><see cref="Sources"/> is carried rather than reached through the model: a
/// <c>Compilation</c> keeps its source manager to itself, and a span cannot be turned into a line
/// and a column without one.</para>
/// </summary>
/// <param name="ProjectWide">Whether the compilation behind this snapshot covered a whole project.
/// A rename trusts a project compilation to be complete; a buffer-rooted one it does not.</param>
public sealed record AnalysisSnapshot(
    Compiler.SemanticModel Model,
    Core.SourceManager Sources,
    Core.FileId File,
    Module Root,
    string Text,
    int Version,
    bool ProjectWide);

/// <summary>
/// Turns buffer and disk changes into published diagnostics.
///
/// <para>The unit of analysis is a PACKAGE where there is one: a module under the <c>src/</c> or
/// <c>tests/</c> of a <c>lyric.toml</c> is compiled together with every other module of the
/// package (<see cref="PackageUnit"/>), as one compilation with one symbol world — which is what
/// makes an answer about "every place this name occurs" complete instead of
/// complete-for-one-buffer. A document outside every package is a single file, checked alone with
/// std, as <c>lyric check</c> checks it.</para>
///
/// <para>The compiler is run WHOLE for every analysis, project or not. It has no incremental mode,
/// and building one before the cost is known would be optimising a number nobody has measured in
/// this process. The cost is dominated by the standard library rather than by the user's files,
/// and it is the same work <c>lyric check</c> does.</para>
///
/// <para>A run in flight stops between two phases of the compiler when its token is cancelled
/// (<see cref="CompilerOptions.Cancellation"/>); within a phase it runs on, and its result is
/// discarded. For a keystroke-driven server the second is the distinction that matters — the
/// wasted milliseconds are invisible, a published stale answer is not.</para>
/// </summary>
public sealed class AnalysisService : IDisposable
{
    private readonly DocumentStore _documents;
    private readonly Func<PublishDiagnosticsParams, CancellationToken, Task> _publish;
    private readonly Func<string, MessageType, CancellationToken, Task> _log;
    private readonly Func<CancellationToken, Task>? _onAnalysisComplete;
    private readonly TimeSpan _debounce;
    private readonly string? _stdlibRoot;

    /// <summary>The toolchain's version: which catalog pages a diagnostic links to.</summary>
    private readonly string? _toolVersion;

    public LspTelemetry Telemetry { get; } = new();
    public WorkspaceSymbolIndex SymbolIndex { get; } = new();
    public StdlibCache StdlibCache { get; } = new();

    private sealed record CachedUnitEntry(
        PackageUnit? Unit,
        PackageUnit.Refusal? Refused,
        DateTime ManifestWriteUtc,
        DateTime LockWriteUtc);

    /// <summary>What an analysis found in one file. <see cref="Version"/> is the version of the
    /// open document the analysis read, or <c>null</c> for a file that was not open and was read
    /// from disk. Every range in <see cref="Findings"/> counts in the text of that version.</summary>
    public sealed record FileFindings(
        Core.SourceManager Sources,
        IReadOnlyList<Core.Diagnostic> Findings,
        int? Version);

    public sealed record CachedSyntax(
        int Version,
        SourceManager Sources,
        FileId File,
        Module Root,
        bool HasErrors = false);

    private readonly ConcurrentDictionary<string, CachedUnitEntry> _unitCache =
        new(DocumentUri.PathComparer);

    private readonly ConcurrentDictionary<string, CachedSyntax> _syntaxCache =
        new(DocumentUri.PathComparer);

    private readonly ConcurrentQueue<string> _singleFileLru = new();

    /// <summary>What the newest analysis of each file found, as the compiler said it — with the
    /// changes its notes suggest, which the code actions offer.</summary>
    private readonly ConcurrentDictionary<string, FileFindings> _findings =
        new(DocumentUri.PathComparer);

    /// <summary>The findings of the newest analysis of a file, with the source manager their spans
    /// count in and the version of the document they were computed for; <c>null</c> before one.</summary>
    public FileFindings? FindingsOf(string path) =>
        _findings.TryGetValue(path, out var found) ? found : null;

    /// <summary>The standard library parsed once, on a thread of its own from the start: an
    /// analysis before it is ready parses the library itself.</summary>
    private readonly Task<StdlibSeed> _seed;

    /// <summary>The pending analysis per triggering path. Replacing an entry cancels the run it
    /// stands for. Keyed by the trigger rather than by the unit, because the unit is not known
    /// until a project file has been read, and the debounce must not wait on disk I/O.</summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _pending =
        new(DocumentUri.PathComparer);

    /// <summary>The newest version of each path that an analysis has settled the waiters for. A wait
    /// that registers AFTER that settle has nobody left to release it; this is what it looks at.
    /// Dropped with the document, whose versions start again when it is reopened.</summary>
    private readonly ConcurrentDictionary<string, int> _settledVersion = new(DocumentUri.PathComparer);

    /// <summary>
    /// The analysis currently running per UNIT — the source root for a project, the document path
    /// for a file outside one. Two documents of one project both schedule the project; the second
    /// run withdraws the first here, so the unit is compiled once per burst rather than once per
    /// buffer.
    /// </summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _running =
        new(DocumentUri.PathComparer);

    /// <summary>
    /// What was last said about a project file, by the directory the search started in.
    ///
    /// <para>The project file is read on every analysis — it is one small file and the compile
    /// beside it costs milliseconds — but SAYING something about it belongs to a change. Logging a
    /// warning per keystroke would bury the one line that matters under the same line.</para>
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _projectNotices =
        new(DocumentUri.PathComparer);

    /// <summary>
    /// Which files the last analysis of a unit READ, by unit key.
    ///
    /// <para>Taken from the compilation itself rather than from the imports in the text: the
    /// resolver already followed them, transitively and through the project file's roots, and a
    /// second answer to "what does this depend on" would be the one that is wrong.</para>
    /// </summary>
    private readonly ConcurrentDictionary<string, HashSet<string>> _dependencies =
        new(DocumentUri.PathComparer);

    /// <summary>The unit a document was last analysed under. What the cascade consults to avoid
    /// re-analysing the unit that was just analysed under another of its own documents.</summary>
    private readonly ConcurrentDictionary<string, string> _unitOf =
        new(DocumentUri.PathComparer);

    /// <summary>
    /// The URIs a unit's last round published to, by unit key.
    ///
    /// <para>Diagnostics are state the server owns in the client. A file that leaves the project —
    /// deleted, renamed, or its never-saved buffer closed — must have its squiggles withdrawn, and
    /// the only side that remembers having published them is this one.</para>
    /// </summary>
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _published =
        new(DocumentUri.PathComparer);

    /// <summary>A package's last complete check with the manifest and the lock it was made under.</summary>
    private sealed record UnitSeed(PackageSeed Seed, DateTime ManifestWriteUtc, DateTime LockWriteUtc);

    /// <summary>The last complete check of each package, by the unit's root: what a query on one of its
    /// modules starts from (<see cref="PackageSeed"/>). Replaced by every package analysis that has a
    /// model; it is not used once the manifest or the lock changed (<see cref="SeedFor"/>) and the
    /// compiler itself refuses it for other options or another standard library
    /// (<see cref="PackageSeed.Serves"/>).</summary>
    private readonly ConcurrentDictionary<string, UnitSeed> _seeds = new(DocumentUri.PathComparer);

    /// <summary>Set to <c>1</c> to answer every query without the seed: how the two are measured
    /// against each other.</summary>
    private static readonly bool NoPackageSeed = Environment.GetEnvironmentVariable("LYRIC_NO_PACKAGE_SEED") == "1";

    private static (DateTime Manifest, DateTime Lock) StampsOf(PackageUnit unit) =>
        (SafeWriteUtc(unit.ManifestFile), SafeWriteUtc(Path.Combine(unit.Root, PackageUnit.LockName)));

    /// <summary>The check a query on a module of <paramref name="unit"/> may start from, or
    /// <c>null</c>: none was made, the manifest or the lock is not as it was then, or the seed was
    /// switched off.</summary>
    public PackageSeed? SeedFor(PackageUnit unit)
    {
        if (NoPackageSeed || !_seeds.TryGetValue(Path.GetFullPath(unit.Root), out var held)) return null;
        var (manifest, lockFile) = StampsOf(unit);
        return manifest == held.ManifestWriteUtc && lockFile == held.LockWriteUtc ? held.Seed : null;
    }

    /// <summary>Whether the model of a package is kept and an edit of an open buffer is taken in it (<see cref="IncrementalCheck"/>) rather than the
    /// package compiled again. On unless <c>LYRIC_LSP_CARRY</c> says <c>0</c> or the owner of the service sets it: the answers are the same, the
    /// time is not, and a model that is changed in place is held behind a lock that the requests take.</summary>
    public bool CarryModels { get; init; } = CarryByEnvironment;

    /// <summary>Whether models are kept: unless <c>LYRIC_LSP_CARRY</c> says <c>0</c>.</summary>
    public static bool CarryByEnvironment => Environment.GetEnvironmentVariable("LYRIC_LSP_CARRY") != "0";

    /// <summary>
    /// How long an edit may take in a carried model, under its write lease: the check of the edit, not what is said after it (the warnings, the
    /// sites, the lints), which runs under a read lease and is withdrawn by the next edit. A request that comes while the model changes waits for the change, so
    /// two edits in a row that take longer than this make the package one that is not carried: it is compiled whole, as it is without the switch, and the
    /// requests are answered from the last model while it runs.
    ///
    /// <para>Set by hand (<c>LYRIC_LSP_CARRY_BUDGET_MS</c> or the owner of the service) it is that and nothing else. Otherwise it follows from the package:
    /// a tenth of what the last full compile of it took, and never less than <see cref="CarryFloor"/>, so that a package whose edits take seconds but whose
    /// full compile takes minutes keeps its model; and never less than what the edits took that were given up for a full compile that then cost more
    /// than they did (<see cref="BudgetOf"/>). There is no upper limit: an edit that is a tenth of a full compile waits for a request as long as that
    /// tenth, and what the limit would refuse is a full compile that costs ten times as much, with the requests answered from the last model meanwhile.</para>
    /// </summary>
    public TimeSpan? CarryBudget { get; init; } =
        int.TryParse(Environment.GetEnvironmentVariable("LYRIC_LSP_CARRY_BUDGET_MS"), out var budgetMs) ? TimeSpan.FromMilliseconds(budgetMs) : null;

    /// <summary>The least that an edit may take in a carried model when nothing else is known of the package.</summary>
    public TimeSpan CarryFloor { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>What the last full compile of each package took; kept when its model is dropped.</summary>
    private readonly ConcurrentDictionary<string, TimeSpan> _wholeTook = new(DocumentUri.PathComparer);

    /// <summary>The slowest of the two edits in a row that made a package give up its model, until the full compile after it says whether that paid.</summary>
    private readonly ConcurrentDictionary<string, TimeSpan> _givenUp = new(DocumentUri.PathComparer);

    /// <summary>What a package's edits may take, learned: the edits that were given up for a full compile that cost more than they did.</summary>
    private readonly ConcurrentDictionary<string, TimeSpan> _learned = new(DocumentUri.PathComparer);

    private TimeSpan BudgetOf(string unitKey)
    {
        if (CarryBudget is { } set) return set;
        var budget = CarryFloor;
        if (_wholeTook.TryGetValue(unitKey, out var whole) && TimeSpan.FromTicks(whole.Ticks / 10) > budget) budget = TimeSpan.FromTicks(whole.Ticks / 10);
        if (_learned.TryGetValue(unitKey, out var learned) && learned > budget) budget = learned;
        return budget;
    }

    /// <summary>The package was compiled whole in <paramref name="took"/>. Where its model had been given up for edits that were slower than that was, the
    /// edits were cheaper than the compile that replaced them: giving it up did not pay, and edits as slow as those are carried from now on.</summary>
    private void NoteWholeCompile(string unitKey, TimeSpan took)
    {
        _wholeTook[unitKey] = took;
        if (_givenUp.TryRemove(unitKey, out var slowest) && took > slowest)
            _learned.AddOrUpdate(unitKey, slowest, (_, known) => known > slowest ? known : slowest);
    }

    /// <summary>For tests: said at the stages of an edit that is taken in a carried model (<c>begin</c>, <c>applied</c>, <c>refused</c>,
    /// <c>released</c>) with the token of the analysis, and run where it is said.</summary>
    public Action<string, CancellationToken>? InPlaceStage { get; init; }

    /// <summary>For tests: what the times of the work are taken as. Asked with <c>edit</c> (the check of an edit taken in a carried model, under its
    /// write lease) or <c>full</c> (the package compiled whole) and the time it took, and answers the time to count; the clock is not waited on.</summary>
    public Func<string, TimeSpan, TimeSpan> Measured { get; init; } = (_, real) => real;

    private readonly ConcurrentDictionary<string, int> _slowInARow = new(StringComparer.Ordinal);

    /// <summary>The slowest of the edits in a row that were over the limit so far.</summary>
    private readonly ConcurrentDictionary<string, TimeSpan> _slowest = new(DocumentUri.PathComparer);

    private readonly ConcurrentDictionary<string, CarriedUnit> _carried = new(DocumentUri.PathComparer);

    /// <summary>
    /// The last analysis that produced a model, per file path.
    ///
    /// <para>Kept because a question about the program has to be answerable while the program does
    /// not parse. Half the time a cursor rests somewhere, the buffer is mid-edit; a server that
    /// only answered from the current text would go silent exactly when someone is looking
    /// something up. The answer is then one edit old, which is visible and harmless, as against no
    /// answer, which reads as "there is nothing here".</para>
    ///
    /// <para>The TEXT is kept with it: a position from the client has to be turned into an offset
    /// against the text the model was built from, not against the buffer that has moved on.</para>
    /// </summary>
    private readonly ConcurrentDictionary<string, AnalysisSnapshot> _lastGood =
        new(DocumentUri.PathComparer);

    /// <summary>
    /// What waits for an analysis to have said something about a file, by path.
    ///
    /// <para>Two kinds of question wait here and differ only in what they want. One wants the
    /// file's FIRST analysis (E20): before it there is no model, and an answer of null would read
    /// as "nothing here" — a client does not ask again. It wants version 0, which any analysis
    /// supplies. The other is a pull of diagnostics, which wants the version of the text it was
    /// asked about: an analysis that compiled that version or a later one answers it, whichever
    /// trigger started the analysis.</para>
    ///
    /// <para>Completed with the newest snapshot once an analysis has settled the path, or with what
    /// there is once an analysis of the file ended without one. All under <see cref="_waiterGate"/>:
    /// the registration and the settling of one path must not pass each other.</para>
    /// </summary>
    private readonly Dictionary<string, List<Waiter>> _waiters = new(DocumentUri.PathComparer);

    private readonly object _waiterGate = new();

    private sealed class Waiter(int wanted)
    {
        /// <summary>The document version this waiter wants said something about; 0 for the
        /// file's first analysis, whatever its version.</summary>
        public int Wanted { get; } = wanted;

        public TaskCompletionSource<AnalysisSnapshot?> Source { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Shows that an analysis runs, where the client draws progress: called with what is
    /// analysed, reported to with its phases, and disposed when the analysis ends.</summary>
    private readonly Func<string, IAnalysisProgress?>? _progress;

    /// <summary>How long a later analysis runs before it is shown; see <see cref="AnalysisPhases"/>.</summary>
    private readonly TimeSpan _progressDelay;

    /// <summary>How long a completion or signature-help query may take before it is written to the
    /// client's log; shorter ones say nothing.</summary>
    public static readonly TimeSpan SlowQueryThreshold = TimeSpan.FromSeconds(1);

    private readonly TimeSpan _slowQuery;

    private bool _disposed;

    private readonly PackageUnit.Finder _findPackage;

    /// <summary>The refusal last published on a manifest, by the package's root: what the next
    /// lookup compares with, to publish a change and to withdraw it when the package loads.</summary>
    private readonly ConcurrentDictionary<string, PackageUnit.Refusal> _manifestFaults =
        new(DocumentUri.PathComparer);

    public AnalysisService(
        DocumentStore documents,
        Func<PublishDiagnosticsParams, CancellationToken, Task> publish,
        Func<string, MessageType, CancellationToken, Task> log,
        TimeSpan debounce,
        string? stdlibRoot = null,
        string? toolVersion = null,
        Func<string, IAnalysisProgress?>? progress = null,
        TimeSpan? progressDelay = null,
        Func<CancellationToken, Task>? onAnalysisComplete = null,
        PackageUnit.Finder? findPackage = null,
        TimeSpan? slowQuery = null)
    {
        _slowQuery = slowQuery ?? SlowQueryThreshold;
        _findPackage = findPackage ?? PackageUnit.Find;
        _toolVersion = toolVersion;
        _progress = progress;
        _progressDelay = progressDelay ?? TimeSpan.FromMilliseconds(750);
        _documents = documents;
        _publish = publish;
        _log = log;
        _onAnalysisComplete = onAnalysisComplete;
        _debounce = debounce;
        _stdlibRoot = stdlibRoot;
        _seed = Task.Run(() => StdlibSeed.Shared(stdlibRoot ?? Lyric5.Build.Pipeline.StdlibRoot));
        // what the library exports is offered as an import beside what the workspace exports
        SymbolIndex.UseStdlib(_seed);
        _ = _seed.ContinueWith(_ => SymbolIndex.WarmStdlib(), TaskContinuationOptions.OnlyOnRanToCompletion);
    }

    /// <summary>
    /// Plans an analysis of this version and returns at once.
    ///
    /// <para>The caller is the read loop, which must not wait: while it waits it reads no
    /// messages, and one of the unread ones is the edit that makes this analysis obsolete.</para>
    /// </summary>
    public void Schedule(OpenDocument document)
    {
        if (_disposed) return;

        // A pull for an older version of this text will not be answered by the analysis planned
        // here, which is of the newer one: it is let go now, to be told so, instead of waiting for
        // a compile whose result it cannot use.
        ReleaseWaiters(document.Path, wanted => wanted > 0 && wanted < document.Version);
        _ = RunAsync(document, Swap(document.Path));
    }

    /// <summary>
    /// Plans an analysis because a file CHANGED ON DISK — a save from another program, a branch
    /// switch, a delete. Returns at once, like <see cref="Schedule"/>.
    ///
    /// <para>A burst of these — a checkout touches many files — lands many triggers on one unit;
    /// the per-unit run replacement makes the unit compile once at the end rather than once per
    /// file, at the price of a few discarded starts.</para>
    /// </summary>
    public void ChangedOnDisk(string path)
    {
        if (_disposed) return;
        InvalidateUnitCacheFor(path);
        if (!File.Exists(path)) SymbolIndex.RemoveFile(path);
        _ = RunDiskAsync(path, Swap(path));
    }

    private void InvalidateUnitCacheFor(string path)
    {
        if (PackageUnit.IsManifest(path))
        {
            _unitCache.Clear();
            _seeds.Clear();
            return;
        }
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (dir is null) return;
        foreach (var key in _unitCache.Keys)
        {
            if (dir.StartsWith(key, StringComparison.OrdinalIgnoreCase)
                || key.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
                _unitCache.TryRemove(key, out _);
        }
    }

    /// <summary>Fast syntax-only parse cached per open document version for immediate outline and folding.</summary>
    public CachedSyntax ParseSyntax(OpenDocument document)
    {
        if (_syntaxCache.TryGetValue(document.Path, out var cached) && cached.Version == document.Version)
        {
            Telemetry.RecordSyntaxCacheHit();
            return cached;
        }

        var sm = new Core.SourceManager();
        var de = new Core.DiagnosticEngine(sm);
        var id = sm.AddVirtual(document.Path, document.Text);
        var parsed = ParsedModule.Parse(sm, id, de);
        var entry = new CachedSyntax(document.Version, sm, id, parsed.Ast, de.HasErrors);
        _syntaxCache[document.Path] = entry;
        return entry;
    }

    /// <summary>Looks up the cached or disk <see cref="PackageUnit"/> for <paramref name="path"/>.</summary>
    public PackageUnit? UnitForPath(string path) => FindPackageUnitCached(path, out _);

    private CancellationTokenSource Swap(string key)
    {
        var source = new CancellationTokenSource();
        if (_pending.TryRemove(key, out var previous)) Retire(previous);
        _pending[key] = source;
        return source;
    }

    /// <summary>
    /// Cancels and disposes a source that left <see cref="_pending"/>. Its run may have finished
    /// and disposed it meanwhile (<see cref="Release"/>): then there is nothing left to cancel — and
    /// <c>Cancel</c> on a disposed source throws, which once took <see cref="Dispose"/> down.
    /// </summary>
    private static void Retire(CancellationTokenSource source)
    {
        try { source.Cancel(); }
        catch (ObjectDisposedException) { /* its run is already past the finish line */ }
        source.Dispose();
    }

    private async Task RunAsync(OpenDocument document, CancellationTokenSource source)
    {
        var token = source.Token;
        try
        {
            if (_debounce > TimeSpan.Zero)
                await Task.Delay(_debounce, token).ConfigureAwait(false);

            // The cheapest of the three guards, and the one that catches the common case: the user
            // is still typing, so several versions were superseded before any of them compiled.
            if (!_documents.IsCurrent(document)) return;

            await AnalyzeAsync(document, token).ConfigureAwait(false);
            await AnalyzeDependentsAsync(document.Path, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // A newer version arrived. Nothing to report: the run that replaced this one will.
        }
        catch (Exception exception)
        {
            // A compiler fault must not take the connection down with it. The user keeps the
            // diagnostics of the last run, which are stale but were true of a real state of the
            // file, and the reason lands in the client's log rather than nowhere.
            await SafeLogAsync(
                $"analysis of {document.Path} failed: {exception.GetType().Name}: {exception.Message}")
                .ConfigureAwait(false);
            Settle(document.Path);
        }
        finally
        {
            Release(document.Path, source);
        }
    }

    private async Task RunDiskAsync(string path, CancellationTokenSource source)
    {
        var token = source.Token;
        try
        {
            if (_debounce > TimeSpan.Zero)
                await Task.Delay(_debounce, token).ConfigureAwait(false);

            // An open buffer is authoritative over its own disk file, but the ordinary path is
            // taken all the same: what the disk change may have altered is a file the buffer's
            // program READS, and the compile is what finds out.
            if (_documents.ByPath(path) is { } open)
            {
                await AnalyzeAsync(open, token).ConfigureAwait(false);
                await AnalyzeDependentsAsync(path, token).ConfigureAwait(false);
                return;
            }

            var unit = await UnitForAsync(path).ConfigureAwait(false);
            if (unit is not null && (PackageUnit.IsManifest(path) || unit.ModuleOf(path) is not null))
            {
                await AnalyzeProjectAsync(unit, trigger: null, token).ConfigureAwait(false);
            }

            // A closed file some OPEN unit reads: the unit's last compile read the old bytes.
            await AnalyzeDependentsAsync(path, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // A newer trigger arrived; its run answers.
        }
        catch (Exception exception)
        {
            await SafeLogAsync(
                $"analysis after a change to {path} failed: "
                + $"{exception.GetType().Name}: {exception.Message}").ConfigureAwait(false);
            Settle(path);
        }
        finally
        {
            Release(path, source);
        }
    }

    /// <summary>One analysis's time, phase by phase, as a line of the log.</summary>
    internal static string Timings(string unit, int modules, IReadOnlyList<(string Phase, TimeSpan Time)>? phases, TimeSpan total,
        Lyric.Compiler.CompileProfile? profile = null)
    {
        return $"analysed {unit}: {modules} {(modules == 1 ? "module" : "modules")} in {total.TotalMilliseconds:F0} ms{PhaseList(phases)}{ProfileList(profile)}";
    }

    /// <summary>What <c>lyric check --timings</c> says, in a line: the modules the checker walked and
    /// the three that took longest, parse and check together.</summary>
    private static string ProfileList(Lyric.Compiler.CompileProfile? profile)
    {
        if (profile is null) return "";
        var slowest = profile.Modules.OrderByDescending(m => m.Parse + m.Check).Take(3)
            .Select(m => $"{m.Module} {(m.Parse + m.Check).TotalMilliseconds:F0} ms");
        return $"; {profile.ModulesChecked} checked; slowest {string.Join(", ", slowest)}";
    }

    private static string PhaseList(IReadOnlyList<(string Phase, TimeSpan Time)>? phases) =>
        phases is null ? "" : " (" + string.Join(", ", phases.Select(p => $"{p.Phase} {p.Time.TotalMilliseconds:F0} ms")) + ")";

    /// <summary>The log line of a query that took <paramref name="total"/>, in the form of the
    /// package analysis's, so the two read alike.</summary>
    public static string SlowQuery(string kind, string file, TimeSpan total, IReadOnlyList<(string Phase, TimeSpan Time)>? phases) =>
        $"{kind} in {file}: {total.TotalMilliseconds:F0} ms{PhaseList(phases)}";

    private async Task LogIfSlowAsync(string kind, string path, TimeSpan total, QueryCost? cost)
    {
        if (total < _slowQuery) return;
        await SafeLogAsync(SlowQuery(kind, Path.GetFileName(path), total, cost?.Phases), MessageType.Log)
            .ConfigureAwait(false);
    }

    private void Release(string key, CancellationTokenSource source)
    {
        if (_pending.TryGetValue(key, out var current) && current == source)
            _pending.TryRemove(key, out _);
        source.Dispose();
    }

    /// <summary>
    /// The package of this path, or <c>null</c> when there is none or it cannot be loaded.
    ///
    /// <para>A PACKAGE THAT CANNOT BE LOADED IS SAID WHERE THE FAULT IS: one diagnostic on the file
    /// the refusal names — the manifest — at its position, withdrawn when the package loads again.
    /// The files of the package are then given their syntax errors only (<see cref="LookupAsync"/>
    /// tells the caller which case it is in): checked alone, they would report every name of a
    /// dependency that could not be loaded as unknown, hundreds of findings in files that are not
    /// at fault and a message nobody can act on in the place it stands.</para>
    ///
    /// <para>The log keeps the reason too, once per change.</para>
    /// </summary>
    private async Task<PackageUnit?> UnitForAsync(string path) =>
        (await LookupAsync(path).ConfigureAwait(false)).Unit;

    /// <summary>What <see cref="LookupAsync"/> found: the package, or why a manifest that is there
    /// could not be loaded; neither where no manifest lies above the file.</summary>
    private readonly record struct UnitLookup(PackageUnit? Unit, PackageUnit.Refusal? Refused, string? Root);

    private async Task<UnitLookup> LookupAsync(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (directory is null) return default;

        var found = Lookup(path);
        // a manifest that is refused leaves no package to start a query from
        if (found.Unit is null && found.Root is not null) _seeds.TryRemove(found.Root, out _);
        await NoticeAsync(directory, found.Refused?.Text ?? string.Empty, MessageType.Error).ConfigureAwait(false);
        await ReportRefusalAsync(found.Root, found.Refused).ConfigureAwait(false);
        return found;
    }

    /// <summary>Publishes a refusal on the file it names when it differs from the one last
    /// published for this package, and withdraws the last one when there is none any more.</summary>
    private async Task ReportRefusalAsync(string? root, PackageUnit.Refusal? refusal)
    {
        if (root is null) return;
        _manifestFaults.TryGetValue(root, out var previous);
        if (Equals(previous, refusal)) return;

        if (previous is not null && !(refusal is not null && DocumentUri.PathComparer.Equals(previous.File, refusal.File)))
            await PublishManifestAsync(previous.File, []).ConfigureAwait(false);

        if (refusal is null)
        {
            _manifestFaults.TryRemove(root, out _);
            return;
        }

        _manifestFaults[root] = refusal;
        var line = Math.Max(refusal.Line - 1, 0);
        var column = Math.Max(refusal.Column - 1, 0);
        var (endLine, endColumn) = refusal.EndLine > 0
            ? (refusal.EndLine - 1, Math.Max(refusal.EndColumn - 1, 0))
            : (line, Math.Max(LineLength(refusal.File, line), column + 1));
        await PublishManifestAsync(refusal.File,
        [
            new LspDiagnostic
            {
                Range = new Protocol.Range
                {
                    Start = new Position { Line = line, Character = column },
                    End = new Position { Line = endLine, Character = endColumn },
                },
                Severity = LspSeverity.Error,
                Code = refusal.Code,
                CodeDescription = _toolVersion is not null && DiagnosticCatalog.Entries.ContainsKey(refusal.Code)
                    ? new CodeDescription { Href = DiagnosticCatalog.PageUrl(refusal.Code, _toolVersion) }
                    : null,
                Message = refusal.Message,
            },
        ]).ConfigureAwait(false);
    }

    private async Task PublishManifestAsync(string file, IReadOnlyList<LspDiagnostic> diagnostics)
    {
        var uri = _documents.ByPath(file)?.Uri ?? DocumentUri.FromFilePath(file);
        try { await _publish(new PublishDiagnosticsParams { Uri = uri, Diagnostics = diagnostics }, CancellationToken.None).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* the connection is going away */ }
    }

    private static int LineLength(string file, int line)
    {
        try { return File.ReadLines(file).Skip(line).FirstOrDefault()?.TrimEnd().Length ?? 0; }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    private PackageUnit? FindPackageUnitCached(string path, out PackageUnit.Refusal? refused)
    {
        var found = Lookup(path);
        refused = found.Refused;
        return found.Unit;
    }

    private UnitLookup Lookup(string path)
    {
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full);
        if (directory is null) return default;

        var manifestPath = Lyric5.Build.Project.FindManifest(directory);
        if (manifestPath is null) return default;

        var rootDir = Path.GetDirectoryName(Path.GetFullPath(manifestPath)) ?? directory;
        var manifestWrite = SafeWriteUtc(manifestPath);
        var lockPath = Path.Combine(rootDir, PackageUnit.LockName);
        var lockWrite = SafeWriteUtc(lockPath);

        if (_unitCache.TryGetValue(rootDir, out var cached)
            && cached.ManifestWriteUtc == manifestWrite
            && cached.LockWriteUtc == lockWrite
            && (cached.Unit is null || cached.Unit.ModuleOf(full) is null || FileExistsInUnit(cached.Unit, full)))
        {
            Telemetry.RecordPackageCacheHit();
            return new UnitLookup(cached.Unit, cached.Refused, rootDir);
        }

        Telemetry.RecordPackageCacheMiss();
        var unit = _findPackage(full, out var refused);

        // A refusal of the moment — git did not finish, or is not there — is not remembered: the
        // next analysis asks again, and a package that was only slow is loaded then.
        if (refused is { Transient: true }) _unitCache.TryRemove(rootDir, out _);
        else _unitCache[rootDir] = new CachedUnitEntry(unit, refused, manifestWrite, lockWrite);
        return new UnitLookup(unit, refused, rootDir);
    }

    private static DateTime SafeWriteUtc(string path)
    {
        try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue; }
        catch (IOException) { return DateTime.MinValue; }
    }

    private bool FileExistsInUnit(PackageUnit unit, string fullPath)
    {
        if (_documents.ByPath(fullPath) is not null) return true;
        foreach (var (file, _) in unit.Files)
            if (DocumentUri.PathComparer.Equals(file, fullPath))
                return true;
        return !File.Exists(fullPath);
    }

    /// <summary>
    /// Re-analyses every open document whose unit's last compilation read this path, except the
    /// unit that was just analysed.
    ///
    /// <para>ONE LEVEL ONLY: a cascaded run does not cascade again. Two modules may import each
    /// other — that is a diagnostic rather than a crash, so both still compile — and a transitive
    /// cascade over such a pair would not terminate. One level is also all that is needed: a change
    /// reaches every unit that reads the changed file, and a unit that reads THAT one was itself
    /// re-read in the process.</para>
    /// </summary>
    private async Task AnalyzeDependentsAsync(string changedPath, CancellationToken token)
    {
        string full;
        try { full = Path.GetFullPath(changedPath); }
        catch (ArgumentException) { return; }

        var changedUnit = _unitOf.TryGetValue(changedPath, out var unit) ? unit : changedPath;
        var visited = new HashSet<string>(DocumentUri.PathComparer) { changedUnit };

        foreach (var other in _documents.All)
        {
            if (DocumentUri.PathComparer.Equals(other.Path, changedPath)) continue;

            var key = _unitOf.TryGetValue(other.Path, out var k) ? k : other.Path;
            if (!visited.Add(key)) continue;
            if (!_dependencies.TryGetValue(key, out var reads) || !reads.Contains(full)) continue;

            token.ThrowIfCancellationRequested();
            await AnalyzeAsync(other, token).ConfigureAwait(false);
        }
    }

    /// <summary>Every file a compilation put in its source manager, as absolute paths. A virtual
    /// name that is not a path is dropped rather than guessed at.</summary>
    private static HashSet<string> FilesRead(Core.SourceManager sources)
    {
        var files = new HashSet<string>(DocumentUri.PathComparer);

        for (var i = 1; i <= sources.FileCount; i++)
        {
            try { files.Add(Path.GetFullPath(sources.GetPath(new Core.FileId(i)))); }
            catch (ArgumentException) { /* not a path; it can match no document */ }
        }

        return files;
    }

    /// <summary>Says something about a manifest only when it differs from what was last said
    /// about it.</summary>
    private async Task NoticeAsync(string directory, string message, MessageType type)
    {
        if (_projectNotices.TryGetValue(directory, out var previous)
            && string.Equals(previous, message, StringComparison.Ordinal))
            return;

        _projectNotices[directory] = message;
        if (message.Length > 0) await SafeLogAsync(message, type).ConfigureAwait(false);
    }

    /// <summary>
    /// How a lone document is compiled: as a module of its package, under the package's options, or
    /// alone; with the text of everything else the editor holds.
    ///
    /// <para>One place, because the analysis and the completion have to compile the same program.
    /// Two option sets that differ in the package would answer two different questions about one
    /// file, and only one of them would be on screen.</para>
    /// </summary>
    private async Task<(CompilerOptions Options, string? Module)> OptionsForAsync(OpenDocument document,
        CancellationToken cancellationToken = default)
    {
        var unit = await UnitForAsync(document.Path).ConfigureAwait(false);
        return unit?.ModuleOf(document.Path) is { } module
            ? (Options(unit.Options, cancellationToken) with
                {
                    PackageSeed = SeedFor(unit),
                }, module)
            : (Options(PackageUnit.SingleFileOptions(document.Path), cancellationToken), PackageUnit.SingleFileModule(document.Path));
    }

    /// <summary>The steps a <c>comptime</c> site of the program may take in the editor, a tenth of
    /// the default: a keystroke's analysis does not wait seconds on one site.</summary>
    public const long EditorBudget = Lyric.Ir.Interp.ComptimeEvaluator.DefaultBudget / 10;

    /// <summary>What the editor compiles under: the unit's options, the library parsed once, no
    /// lowering — the editor shows what the checker and the evaluation say —, and the run's token,
    /// which stops a compilation whose text has changed between two of its phases.</summary>
    private CompilerOptions Options(CompilerOptions unit, CancellationToken cancellationToken) => unit with
    {
        StdlibRoot = _stdlibRoot ?? unit.StdlibRoot,
        StdlibSeed = _seed.IsCompletedSuccessfully ? _seed.Result : null,
        StdlibCache = StdlibCache,
        Lower = false,
        EditorBudget = EditorBudget,
        Cancellation = cancellationToken,

        // Everything the editor holds, not only the files this run starts from. Without it a
        // program is checked against the last SAVE of every module it imports, and the two
        // disagree for as long as an edit is unsaved.
        SourceOverlay = _documents.Overlay(),
    };

    /// <summary>
    /// The completions at an offset in a document's CURRENT text.
    ///
    /// <para>Not from the last good analysis: that model was built from the text before the
    /// keystroke that triggered this, and its spans are indices into that text. A compile of its own
    /// is what makes the answer about what the user is looking at.</para>
    /// </summary>
    public Task<IReadOnlyList<CompletionItem>?> CompleteAsync(
        OpenDocument document, int offset, CancellationToken cancellationToken) =>
        CompleteAsync(document, offset, snippetSupport: false, cancellationToken);

    public async Task<IReadOnlyList<CompletionItem>?> CompleteAsync(
        OpenDocument document, int offset, bool snippetSupport, CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var (options, module) = await OptionsForAsync(document, cancellationToken).ConfigureAwait(false);

        QueryCost? cost = null;
        var items = await Task.Run(
            () => CompletionProvider.At(document.Path, document.Text, offset, options, module, snippetSupport, SymbolIndex,
                measured: measured => cost = measured),
            cancellationToken).ConfigureAwait(false);
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        Telemetry.RecordCompletion(elapsed);
        if (cost is not null) Telemetry.RecordCompletionPhases(cost);
        await LogIfSlowAsync("completion", document.Path, elapsed, cost).ConfigureAwait(false);
        return items;
    }

    /// <summary>
    /// The signature at an offset in a document's CURRENT text — compiled fresh, like completion
    /// and for the same reason: the request came from typing <c>(</c> or <c>,</c>, and the last
    /// good model predates exactly that keystroke.
    /// </summary>
    public async Task<SignatureHelp?> SignatureHelpAsync(
        OpenDocument document, int offset, CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var (options, module) = await OptionsForAsync(document, cancellationToken).ConfigureAwait(false);

        QueryCost? cost = null;
        var help = await Task.Run(
            () => SignatureHelpProvider.At(document.Path, document.Text, offset, options, module,
                measured: measured => cost = measured),
            cancellationToken).ConfigureAwait(false);
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        Telemetry.RecordSignatureHelp(elapsed);
        if (cost is not null) Telemetry.RecordSignatureHelpPhases(cost);
        await LogIfSlowAsync("signature help", document.Path, elapsed, cost).ConfigureAwait(false);
        return help;
    }

    /// <summary>
    /// The document's module with its macros expanded, in the formatter's form — what
    /// <c>lyric expand</c> prints —, or the first finding that stopped the expansion.
    /// </summary>
    public async Task<(string? Text, string? Refused)> ExpandAsync(OpenDocument document, CancellationToken cancellationToken)
    {
        var (options, module) = await OptionsForAsync(document, cancellationToken).ConfigureAwait(false);
        var result = await Task.Run(() => SourceCompiler.Expand(ScriptSource.FromBuffer(document.Path, document.Text, module),
            options with { Cancellation = cancellationToken }), cancellationToken).ConfigureAwait(false);
        if (result.Expanded is { } expanded)
            return (Lyric.Formatting.AstFormatter.FormatDeclarations(expanded.Declarations), null);
        var errors = result.Diagnostics.SortedSnapshot().Where(d => d.Severity == Core.Severity.Error).ToList();
        return (null, errors.Count == 0 ? "the module does not expand" : $"{errors[0].Code}: {errors[0].Message}");
    }

    /// <summary>Compiles the unit this document belongs to and publishes its diagnostics, without
    /// the debounce. The analysis a test drives directly.</summary>
    public async Task AnalyzeAsync(OpenDocument document, CancellationToken cancellationToken)
    {
        Telemetry.RecordAnalysisStart();

        // The first analysis of an open file is the wait an editor shows (E20): before it, nothing
        // answers. Reported from its start, the package's manifest and graph included, which take
        // seconds the first time. A later one is reported once it has run for a while: in a small
        // package it is over before that, in a large one it takes seconds at every keystroke.
        var what = Path.GetFileName(document.Path);
        using var progress = LastGood(document.Path) is null
            ? AnalysisPhases.Now(_progress, what)
            : AnalysisPhases.After(_progress, what, _progressDelay);

        var (unit, refused, _) = await LookupAsync(document.Path).ConfigureAwait(false);

        if (unit is not null && unit.ModuleOf(document.Path) is not null)
        {
            await AnalyzeProjectAsync(unit, document, cancellationToken, progress).ConfigureAwait(false);
            return;
        }

        if (refused is not null)
        {
            await AnalyzeSyntaxAsync(document, cancellationToken).ConfigureAwait(false);
            return;
        }

        await AnalyzeSingleAsync(document, cancellationToken, progress).ConfigureAwait(false);
    }

    /// <summary>
    /// The whole package as one compilation: every module under <c>src/</c> and <c>tests/</c>,
    /// saved or not, plus every open buffer there that was never saved at all.
    /// </summary>
    private async Task AnalyzeProjectAsync(
        PackageUnit unit, OpenDocument? trigger, CancellationToken cancellationToken, ICompilerProgress? phases = null)
    {
        var unitKey = Path.GetFullPath(unit.Root);

        // A second trigger for the same unit withdraws the run of the first; see _running.
        using var run = BeginRun(unitKey, cancellationToken);
        var token = run.Token;

        var roots = CollectRoots(unit);
        if (roots.Count == 0)
        {
            if (trigger is not null) Settle(trigger.Path);
            return;
        }

        // The buffers that go into this compile, captured BEFORE it: the version guard below has
        // to ask about exactly what was compiled, not about whatever is open afterwards.
        var captured = new Dictionary<string, OpenDocument?>(roots.Count, DocumentUri.PathComparer);
        var scripts = new List<ScriptSource>(roots.Count);
        foreach (var path in roots)
        {
            var name = unit.ModuleOf(path)!;
            if (_documents.ByPath(path) is { } open)
            {
                captured[path] = open;
                scripts.Add(ScriptSource.FromBuffer(path, open.Text, name));
            }
            else
            {
                captured[path] = null;
                scripts.Add(ScriptSource.FromDisk(path, name));
            }
        }

        var options = Options(unit.Options, token) with { Progress = phases };
        var stamps = StampsOf(unit); // of what this compile reads: taken before it starts

        // Off the caller's thread: the compile is synchronous and CPU-bound, and the caller is
        // either the read loop or a test.
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        CompileResult? result = null;
        var inPlace = false;
        InPlaceDone? prepared = null;
        if (CarryModels && trigger is not null && _carried.TryGetValue(unitKey, out var carried)
            && carried.ManifestStamp == stamps.Manifest && carried.LockStamp == stamps.Lock)
        {
            (result, prepared) = await TakeInPlaceAsync(unitKey, carried, roots, captured, options, token).ConfigureAwait(false);
            inPlace = result is not null;
            InPlaceStage?.Invoke("released", token);
        }
        var compiledWhole = result is null;
        var wholeStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        result ??= await Task.Run(() => SourceCompiler.CheckProject(scripts, options), token).ConfigureAwait(false);
        var wholeTook = compiledWhole ? Measured("full", System.Diagnostics.Stopwatch.GetElapsedTime(wholeStarted)) : TimeSpan.Zero;
        if (!inPlace && CarryModels)
        {
            _slowInARow.TryRemove(unitKey, out _);
            if (compiledWhole) NoteWholeCompile(unitKey, wholeTook);
            StoreCarried(unitKey, result, roots, stamps);
        }

        token.ThrowIfCancellationRequested();

        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        Telemetry.RecordAnalysis(elapsed);
        // An analysis without a model (a macro that fails, no root that could be read) says nothing
        // about the package that the last one did not: it leaves the seed where it is.
        if (result.Seed is { } packageSeed) _seeds[unitKey] = new UnitSeed(packageSeed, stamps.Manifest, stamps.Lock);

        // What 'lyric check -v' says of a build, said of each analysis in the client's log: where
        // an editor that waits spends its time.
        await SafeLogAsync(Timings(Path.GetFileName(unit.Root), roots.Count, result.Times, elapsed, result.Profile),
            MessageType.Log).ConfigureAwait(false);

        // Recorded even when the result is discarded below: what this unit reads does not depend
        // on whether its diagnostics are still wanted.
        _dependencies[unitKey] = FilesRead(result.Sources);
        foreach (var path in roots) _unitOf[path] = unitKey;

        // Asked AFTER the compile as well as before it, for EVERY buffer that went in. The compile
        // takes long enough for a file to have changed while it ran, and that is precisely when
        // publishing does damage.
        foreach (var open in captured.Values)
            if (open is not null && !_documents.IsCurrent(open))
                return;
        if (trigger is not null && !_documents.IsCurrent(trigger)) return;

        var diagnostics = prepared?.Sorted ?? result.Diagnostics.SortedSnapshot();
        if (prepared is null && result.Model is { } compiledModel)
            SymbolIndex.UpdateCompilation(compiledModel, result.Sources);

        var published = new List<string>(roots.Count);
        foreach (var path in roots)
        {
            var capturedOpen = captured[path];
            var capturedVersion = capturedOpen?.Version ?? 0;
            if (capturedOpen is not null ? !_documents.IsCurrent(capturedOpen) : _documents.ByPath(path) is not null)
            {
                Settle(path, capturedVersion);
                continue;
            }

            var file = prepared is not null ? prepared.Files.GetValueOrDefault(path) : DiagnosticMapper.FindFile(result.Sources, path);
            var uri = capturedOpen?.Uri ?? DocumentUri.FromFilePath(path);

            // Errors do not disqualify a model — unless severe parse recovery truncated the module
            // while we already have a healthier snapshot.
            if (!inPlace && file.IsValid && result.Model is { } model && RootOf(model, file) is { } moduleAst)
            {
                var nextSnap = new AnalysisSnapshot(model, result.Sources, file, moduleAst,
                    result.Sources.GetText(file), capturedOpen?.Version ?? 0, ProjectWide: true);
                StoreLastGood(path, nextSnap, result.Diagnostics, trackSingleFileLru: false);
            }

            published.Add(uri);
            if (file.IsValid) _findings[path] = new FileFindings(result.Sources, diagnostics.Where(d => d.Span.File == file).ToList(),
                capturedOpen?.Version);

            // A held hover is answered after the diagnostics, not before: settled first, its answer
            // could overtake them on the wire.
            try
            {
                await _publish(new PublishDiagnosticsParams
                {
                    Uri = uri,
                    Version = capturedOpen?.Version,
                    Diagnostics = file.IsValid
                        ? prepared?.Mapped.GetValueOrDefault(path) ?? DiagnosticMapper.ForFile(result.Sources, diagnostics, file, _toolVersion)
                        : [],
                }, token).ConfigureAwait(false);
            }
            finally { Settle(path, capturedVersion); }
        }

        // Withdraw what the last round said about files that are no longer in the project: a
        // deleted file's squiggles otherwise outlive the file. Asked by PATH, not by URI: a file
        // was published under the URI this server builds while it was closed and under the
        // editor's once it is open ('file:///c:/…' against 'file:///c%3A/…'), and compared as text
        // the two spellings made a file that is still there look gone — its fresh analysis was
        // dropped right after it was made, and a hover there waited for one that never came.
        var stillThere = new HashSet<string>(roots, DocumentUri.PathComparer);
        if (_published.TryGetValue(unitKey, out var previous))
        {
            foreach (var uri in previous)
                if (!stillThere.Contains(PathOf(uri)))
                {
                    _lastGood.TryRemove(PathOf(uri), out _);
                    SymbolIndex.RemoveFile(PathOf(uri));
                    await _publish(new PublishDiagnosticsParams { Uri = uri, Diagnostics = [] },
                        token).ConfigureAwait(false);
                }
        }
        _published[unitKey] = published;

        // A diagnostic addressed to no file — a root that could not be read — would be dropped by
        // the per-file filter and the editor would show clean documents that do not compile.
        foreach (var diagnostic in diagnostics)
            if (!diagnostic.Span.File.IsValid)
                await SafeLogAsync($"{diagnostic.Code}: {diagnostic.Message}").ConfigureAwait(false);

        // what is said after the check of an edit that was taken in the model is said when it is done, apart from the check
        InPlaceStage?.Invoke("published", token);
        if (prepared is not null && prepared.Carried.TailGeneration != prepared.Generation)
            StartTail(unitKey, prepared, roots, captured, options);

        if (_onAnalysisComplete is not null)
            await _onAnalysisComplete(token).ConfigureAwait(false);
    }

    /// <summary>
    /// What a check says after it — the warnings, the values of the compile-time sites, the deprecations, the lints — for an edit that was taken in a
    /// carried model, said apart from the edit: under a read lease, into a copy of the diagnostics, and the next edit withdraws it (it stops at its
    /// next function, site or module). What it said is put in place and published when it is done; until then the messages of the file that was
    /// edited are the check's alone and those of the other files are what they were.
    /// </summary>
    private void StartTail(string unitKey, InPlaceDone done, List<string> roots, Dictionary<string, OpenDocument?> captured, CompilerOptions options)
    {
        var carried = done.Carried;
        carried.TailGeneration = done.Generation;
        var cts = carried.BeginTail();
        var tailOptions = options with { Cancellation = cts.Token, Progress = null };
        carried.Tail = Task.Run(() => RunTailAsync(unitKey, done, roots, captured, tailOptions, cts.Token), CancellationToken.None);
    }

    private async Task RunTailAsync(string unitKey, InPlaceDone done, List<string> roots, Dictionary<string, OpenDocument?> captured,
        CompilerOptions options, CancellationToken token)
    {
        var carried = done.Carried;
        try
        {
            InPlaceStage?.Invoke("tail-begin", token);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            DiagnosticEngine fork;
            string times;
            using (await carried.Lock.ReadAsync(token).ConfigureAwait(false))
            {
                if (carried.Generation != done.Generation) return;
                InPlaceStage?.Invoke("tail-running", token);
                fork = carried.Diagnostics.Fork();
                times = await Task.Run(() => SourceCompiler.FinishAgain(done.Model, carried.Sources, fork, options, carried.Seed, warnings: true),
                    CancellationToken.None).ConfigureAwait(false);
            }
            var tookTail = clock.ElapsedMilliseconds;
            InPlaceStage?.Invoke("tail", token);
            IReadOnlyList<Diagnostic> sorted;
            var files = new Dictionary<string, FileId>(DocumentUri.PathComparer);
            var mapped = new Dictionary<string, List<LspDiagnostic>>(DocumentUri.PathComparer);
            // put in place under the write lease, and only if no edit came meanwhile: what it said is of the model it read
            using (await carried.Lock.WriteAsync(token).ConfigureAwait(false))
            {
                if (carried.Generation != done.Generation || !_carried.TryGetValue(unitKey, out var now) || !ReferenceEquals(now, carried)) return;
                carried.Diagnostics.Adopt(fork);
                sorted = carried.Diagnostics.SortedSnapshot();
                foreach (var path in roots)
                {
                    var file = DiagnosticMapper.FindFile(carried.Sources, path);
                    files[path] = file;
                    if (file.IsValid) mapped[path] = DiagnosticMapper.ForFile(carried.Sources, sorted, file, _toolVersion);
                }
            }
            await SafeLogAsync($"what is said after the check of an edit: {tookTail} ms ({times})", MessageType.Log).ConfigureAwait(false);
            foreach (var path in roots)
            {
                token.ThrowIfCancellationRequested();
                var open = captured[path];
                if (open is not null ? !_documents.IsCurrent(open) : _documents.ByPath(path) is not null) continue;
                var file = files[path];
                if (!file.IsValid) continue;
                _findings[path] = new FileFindings(carried.Sources, sorted.Where(d => d.Span.File == file).ToList(), open?.Version);
                await _publish(new PublishDiagnosticsParams
                {
                    Uri = open?.Uri ?? DocumentUri.FromFilePath(path),
                    Version = open?.Version,
                    Diagnostics = mapped[path],
                }, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            // a model that failed in what it says after the check is not kept
            if (_carried.TryGetValue(unitKey, out var now) && ReferenceEquals(now, carried)) _carried.TryRemove(unitKey, out _);
            await SafeLogAsync("the model is not kept: what is said after the check failed: " + e.Message, MessageType.Log).ConfigureAwait(false);
        }
    }

    /// <summary>Where <paramref name="old"/> and <paramref name="text"/> differ: what stands before <c>start</c> and after <c>oldEnd</c> (in the old
    /// text) is the same in both, and the new text is longer by <c>delta</c>.</summary>
    internal static (int Start, int OldEnd, int Delta) ChangedStretch(string old, string text)
    {
        var start = 0;
        var most = Math.Min(old.Length, text.Length);
        while (start < most && old[start] == text[start]) start++;
        var tail = 0;
        while (tail < most - start && old[old.Length - 1 - tail] == text[text.Length - 1 - tail]) tail++;
        return (start, old.Length - tail, text.Length - old.Length);
    }

    /// <summary>Done when the work after the check of the last edit taken in the model of the package of <paramref name="path"/> is; for tests. The
    /// check of the edit is waited for first: it begins the work after it when it is done, which can be after its messages were published.</summary>
    public async Task TailOf(string path)
    {
        while (AnalysisPlanned(path)) await Task.Delay(5).ConfigureAwait(false);
        await (CarriedFor(path)?.Tail ?? Task.CompletedTask).ConfigureAwait(false);
    }

    /// <summary>A document of a package that could not be loaded: its syntax errors only. What
    /// the package would have resolved is not known, so nothing is resolved or checked — the
    /// refusal is on the manifest, where the fault is.</summary>
    private async Task AnalyzeSyntaxAsync(OpenDocument document, CancellationToken cancellationToken)
    {
        var sources = new Core.SourceManager();
        var engine = new Core.DiagnosticEngine(sources);
        var file = sources.AddVirtual(document.Path, document.Text);
        ParsedModule.Parse(sources, file, engine);
        var findings = engine.SortedSnapshot();

        cancellationToken.ThrowIfCancellationRequested();
        if (!_documents.IsCurrent(document)) return;

        _findings[document.Path] = new FileFindings(sources, findings.Where(d => d.Span.File == file).ToList(),
            document.Version);
        _unitOf[document.Path] = document.Path;
        _published[document.Path] = [document.Uri];

        try
        {
            await _publish(new PublishDiagnosticsParams
            {
                Uri = document.Uri,
                Version = document.Version,
                Diagnostics = DiagnosticMapper.ForFile(sources, findings, file, _toolVersion),
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { Settle(document.Path); }

        if (_onAnalysisComplete is not null)
            await _onAnalysisComplete(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A document outside every project: compiled from itself, exactly as before the
    /// server knew what a project was.</summary>
    private async Task AnalyzeSingleAsync(OpenDocument document, CancellationToken cancellationToken,
        ICompilerProgress? phases = null)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var (options, module) = await OptionsForAsync(document, cancellationToken).ConfigureAwait(false);
        options = options with { Progress = phases };

        var result = await Task.Run(
            () => SourceCompiler.Check(
                ScriptSource.FromBuffer(document.Path, document.Text, module), options),
            cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        Telemetry.RecordAnalysis(System.Diagnostics.Stopwatch.GetElapsedTime(started));

        _dependencies[document.Path] = FilesRead(result.Sources);
        _unitOf[document.Path] = document.Path;

        if (!_documents.IsCurrent(document)) return;

        var file = DiagnosticMapper.FindFile(result.Sources, document.Path);
        if (file.IsValid)
            _findings[document.Path] = new FileFindings(
                result.Sources, result.Diagnostics.SortedSnapshot().Where(d => d.Span.File == file).ToList(),
                document.Version);
        var diagnostics = file.IsValid
            ? DiagnosticMapper.ForFile(result.Sources, result.Diagnostics.SortedSnapshot(), file, _toolVersion)
            : [];

        if (file.IsValid && result.Model is { } model)
        {
            SymbolIndex.UpdateCompilation(model, result.Sources);
            var nextSnap = new AnalysisSnapshot(model, result.Sources, file, model.Entry, document.Text,
                document.Version, ProjectWide: false);
            StoreLastGood(document.Path, nextSnap, result.Diagnostics, trackSingleFileLru: true);
        }

        // The entry file is missing from the source manager only when the run never opened it. The
        // diagnostic explaining why is in the result and is addressed to no file, so it would be
        // dropped by the filter and the editor would show a clean document that does not compile.
        if (!file.IsValid)
        {
            foreach (var diagnostic in result.Diagnostics.SortedSnapshot())
                await SafeLogAsync($"{diagnostic.Code}: {diagnostic.Message}").ConfigureAwait(false);
        }

        _published[document.Path] = [document.Uri];

        // Settled after the diagnostics are out, as in the project analysis.
        try
        {
            await _publish(new PublishDiagnosticsParams
            {
                Uri = document.Uri,
                Version = document.Version,
                Diagnostics = diagnostics,
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { Settle(document.Path, document.Version); }

        if (_onAnalysisComplete is not null)
            await _onAnalysisComplete(cancellationToken).ConfigureAwait(false);
    }

    private void StoreLastGood(
        string path, AnalysisSnapshot candidate, Core.DiagnosticEngine diagnostics, bool trackSingleFileLru)
    {
        if (_lastGood.TryGetValue(path, out var existing) && ShouldPreserveLastGood(existing, candidate.Root, candidate.File, diagnostics))
            return;

        _lastGood[path] = candidate;
        if (trackSingleFileLru)
        {
            _singleFileLru.Enqueue(path);
            while (_singleFileLru.Count > 64 && _singleFileLru.TryDequeue(out var oldest))
            {
                if (!DocumentUri.PathComparer.Equals(oldest, path) && _documents.ByPath(oldest) is null)
                {
                    _lastGood.TryRemove(oldest, out _);
                    SymbolIndex.RemoveFile(oldest);
                }
            }
        }
    }

    private static bool ShouldPreserveLastGood(
        AnalysisSnapshot existing, Module nextRoot, Core.FileId file, Core.DiagnosticEngine diagnostics)
    {
        var hasSyntaxError = false;
        foreach (var d in diagnostics.Diagnostics)
        {
            if (d.Span.File == file && d.Severity == Core.Severity.Error
                && (d.Code.StartsWith("LYR-PAR", StringComparison.Ordinal)
                    || d.Code.StartsWith("LYR-LEX", StringComparison.Ordinal)))
            {
                hasSyntaxError = true;
                break;
            }
        }
        if (!hasSyntaxError) return false;
        if (nextRoot.Declarations.Length < existing.Root.Declarations.Length) return true;
        foreach (var decl in nextRoot.Declarations)
            if (diagnostics.IsUnparsed(decl.Span))
                return true;
        return false;
    }

    public int AnalysedCount => _lastGood.Count;

    /// <summary>
    /// What closing a document means depends on what the document was.
    ///
    /// <para>A package module's diagnostics belong to the PACKAGE, not to the buffer: they stay, and
    /// the project is re-analysed because the authority over the text just moved back to the disk —
    /// which may hold something older than the buffer did. A never-saved buffer has no disk side at
    /// all; the re-analysis no longer finds it and withdraws its diagnostics through the ordinary
    /// bookkeeping.</para>
    ///
    /// <para>A document outside every package takes its diagnostics with it, as it always did: an
    /// empty list rather than no message, because a server that simply stops talking about a file
    /// leaves its last squiggles in the editor for as long as the session lasts.</para>
    /// </summary>
    public async Task CloseAsync(OpenDocument document, CancellationToken cancellationToken)
    {
        if (_pending.TryRemove(document.Path, out var pending)) Retire(pending);
        Settle(document.Path);
        _settledVersion.TryRemove(document.Path, out _);

        var unit = await UnitForAsync(document.Path).ConfigureAwait(false);
        if (unit is not null && unit.ModuleOf(document.Path) is not null)
        {
            // The document is already out of the store, so the re-analysis reads the disk.
            ChangedOnDisk(document.Path);
            return;
        }

        // The model goes with the buffer. Keeping it would answer questions about a file the editor
        // has closed, from text it no longer holds.
        _lastGood.TryRemove(document.Path, out _);
        _syntaxCache.TryRemove(document.Path, out _);
        _published.TryRemove(document.Path, out _);
        _unitOf.TryRemove(document.Path, out _);
        _dependencies.TryRemove(document.Path, out _);

        await _publish(new PublishDiagnosticsParams
        {
            Uri = document.Uri,
            Diagnostics = [],
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The newest analysis of this file that produced a model, or <c>null</c> when none ever
    /// did — a file whose very first version failed to open.
    /// </summary>
    public AnalysisSnapshot? LastGood(string path) =>
        _lastGood.TryGetValue(path, out var snapshot) ? snapshot : null;

    /// <summary>
    /// <see cref="LastGood"/>, waiting for the file's first analysis where there is none yet
    /// (E20): <c>null</c> only when that analysis ended without a model, or the file was closed.
    /// </summary>
    public async Task<AnalysisSnapshot?> FirstAsync(string path, CancellationToken cancellationToken)
    {
        if (LastGood(path) is { } known) return known;

        var held = RequestLease.Current.Value;
        held?.Suspend();
        var waiter = Register(path, wanted: 0);
        try
        {
            // Stored between the look above and the registration: nothing would settle it again.
            if (LastGood(path) is not null || _disposed) Settle(path, 0);
            return await waiter.Source.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Forget(path, waiter);
            if (held is not null && !cancellationToken.IsCancellationRequested) await held.ResumeAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits until an analysis has said something about this version of the document — or a later
    /// one — and returns; the caller then reads what was said. Where an analysis of the path is
    /// planned or running it is that analysis that is waited for: a second one started here would
    /// be withdrawn by it, as a run of the same unit replaces the one before. Only where nothing is
    /// planned does the wait start one itself.
    ///
    /// <para>Returns also when the text moved past the version meanwhile, when the analysis failed,
    /// and when the service is disposed — the caller compares versions to tell. Throws only for its
    /// own <paramref name="cancellationToken"/>: a run of this wait's own that a newer one
    /// withdraws leaves it waiting for the newer one.</para>
    /// </summary>
    /// <param name="reported">Whether something has been said of this version already. Asked AFTER
    /// the wait is registered, so that an analysis finishing between the caller's own look and
    /// the registration is not waited for in vain.</param>
    public async Task AwaitReportAsync(OpenDocument document, Func<bool> reported, CancellationToken cancellationToken)
    {
        // a request that waits for an analysis does not hold the model that analysis changes: it would be withdrawn by the very thing it waits for
        var held = RequestLease.Current.Value;
        held?.Suspend();
        var waiter = Register(document.Path, document.Version);
        try
        {
            // An analysis of this version may have said its piece between the caller's look and the
            // registration, and said nothing a predicate can see (a text with a syntax error keeps
            // the older model): its settle is over, and no later one is coming.
            if (reported() || _disposed || _settledVersion.GetValueOrDefault(document.Path) >= document.Version) return;

            if (!AnalysisPlanned(document.Path))
            {
                try
                {
                    await AnalyzeAsync(document, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Withdrawn by a newer run of the unit, which settles this wait.
                }
            }

            await waiter.Source.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Forget(document.Path, waiter);
            if (held is not null && !cancellationToken.IsCancellationRequested) await held.ResumeAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Whether an analysis that would say something of this path is waiting for its
    /// debounce or running: the path's own planned run, or the run of the unit it was last
    /// analysed under.</summary>
    private bool AnalysisPlanned(string path) =>
        _pending.ContainsKey(path)
        || (_unitOf.TryGetValue(path, out var unitKey) && _running.ContainsKey(unitKey));

    private Waiter Register(string path, int wanted)
    {
        var waiter = new Waiter(wanted);
        lock (_waiterGate)
        {
            if (!_waiters.TryGetValue(path, out var list)) _waiters[path] = list = [];
            list.Add(waiter);
        }
        return waiter;
    }

    /// <summary>Takes a waiter out that was not settled — its own question was cancelled.</summary>
    private void Forget(string path, Waiter waiter)
    {
        lock (_waiterGate)
        {
            if (!_waiters.TryGetValue(path, out var list)) return;
            list.Remove(waiter);
            if (list.Count == 0) _waiters.Remove(path);
        }
    }

    /// <summary>
    /// Answers what waits on this file with what there is: every waiter, or — with a
    /// <paramref name="version"/> — those that want that version or an earlier one, which is what
    /// an analysis of that version supplies.
    /// </summary>
    private void Settle(string path, int? version = null)
    {
        // Recorded BEFORE the waiters are released: a wait registering meanwhile either is among
        // them or finds the record.
        if (version is { } settled && settled > 0)
            _settledVersion.AddOrUpdate(path, settled, (_, known) => Math.Max(known, settled));
        ReleaseWaiters(path, wanted => version is null || wanted <= version);
    }

    private void ReleaseWaiters(string path, Func<int, bool> due)
    {
        List<Waiter>? released = null;
        lock (_waiterGate)
        {
            if (!_waiters.TryGetValue(path, out var list)) return;
            foreach (var waiter in list)
                if (due(waiter.Wanted)) (released ??= []).Add(waiter);
            if (released is null) return;
            foreach (var waiter in released) list.Remove(waiter);
            if (list.Count == 0) _waiters.Remove(path);
        }

        var snapshot = LastGood(path);
        foreach (var waiter in released) waiter.Source.TrySetResult(snapshot);
    }

    /// <summary>
    /// One snapshot per live compilation — what a question WITHOUT a document behind it (the
    /// workspace symbol search) iterates. The per-file snapshots of one project share their model,
    /// so distinctness by model identity is distinctness by compilation.
    /// </summary>
    public IReadOnlyList<AnalysisSnapshot> CurrentCompilations() =>
        _lastGood.Values
            .DistinctBy(snapshot => snapshot.Model, ReferenceEqualityComparer.Instance)
            .ToList();

    /// <summary>Keeps the model of an analysis of a whole package for the edits that follow it.</summary>
    private void StoreCarried(string unitKey, CompileResult result, List<string> roots, (DateTime Manifest, DateTime Lock) stamps)
    {
        _carried.TryRemove(unitKey, out _);
        void Not(string why) => _ = SafeLogAsync("the model of " + Path.GetFileName(unitKey) + " is not kept: " + why, MessageType.Log);
        if (result.Model is not { } model) { Not("there is none"); return; }
        // requests and what is said after an edit read the model at once: what reading it would fill is filled now
        model.Types.FreezeModules();
        // a program that expands macros is made of trees the macros wrote: an edit is not taken in the model of one
        if (MacroExpander.Sites(model.Compilation).Count > 0) { Not("the program expands macros"); return; }
        var modules = new Dictionary<string, ModuleSymbol>(DocumentUri.PathComparer);
        foreach (var path in roots)
        {
            var file = DiagnosticMapper.FindFile(result.Sources, path);
            if (!file.IsValid) { Not("a file of the package is not in the sources"); return; }
            var module = model.Compilation.Modules.FirstOrDefault(m => model.Compilation.AstOf(m).Span.File == file);
            if (module is null) { Not("a file of the package is no module"); return; }
            modules[path] = module;
        }
        var entry = model.Compilation.Modules.FirstOrDefault(m => model.Compilation.AstOf(m).Span.File == model.Entry.Span.File);
        if (entry is null) { Not("the entry is no module"); return; }
        var unit = new CarriedUnit(model.Compilation, model.Binding, result.Diagnostics, model.Types, result.Sources, modules,
            stamps.Manifest, stamps.Lock) { Entry = entry, Seed = result.Seed };
        _carried[unitKey] = unit;
        StartDependencies(unitKey, unit);
    }

    /// <summary>
    /// What each module's check depends on is made after the package was opened, apart from the edits: under a read lease, withdrawn by the first
    /// edit (it stops at its next module), and put in the model under the write lease if no edit came meanwhile. The first edit that wants it
    /// and does not find it makes it itself.
    /// </summary>
    private void StartDependencies(string unitKey, CarriedUnit unit)
    {
        var generation = unit.Generation;
        var cts = unit.BeginTail();
        unit.Tail = Task.Run(async () =>
        {
            try
            {
                IReadOnlyDictionary<string, IReadOnlyCollection<string>> table;
                using (await unit.Lock.ReadAsync(cts.Token).ConfigureAwait(false))
                {
                    if (unit.Generation != generation) return;
                    table = IncrementalCheck.MakeDependencies(unit.Compilation, unit.Binding, unit.Types, "lsp", cts.Token);
                }
                using (await unit.Lock.WriteAsync(cts.Token).ConfigureAwait(false))
                {
                    if (unit.Generation != generation || !_carried.TryGetValue(unitKey, out var now) || !ReferenceEquals(now, unit)) return;
                    IncrementalCheck.KeepDependencies(unit.Compilation, table);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                await SafeLogAsync("what each module depends on could not be made: " + e.Message, MessageType.Log).ConfigureAwait(false);
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Takes the buffers that differ from what the carried model was made of in the model, under its write lease: the requests that run are withdrawn,
    /// the requests that come wait, and the model, its sources and the snapshots of the package's files are replaced together. <c>null</c> when it
    /// cannot be done — an edit was refused, the roots are not the ones the model has — in which case the model is dropped and the package is compiled
    /// again, with the snapshots it had.
    /// </summary>
    private async Task<(CompileResult? Result, InPlaceDone? Done)> TakeInPlaceAsync(string unitKey, CarriedUnit carried, List<string> roots,
        Dictionary<string, OpenDocument?> captured, CompilerOptions options, CancellationToken token)
    {
        if (roots.Count != carried.Modules.Count || roots.Any(r => !carried.Modules.ContainsKey(r))) { _carried.TryRemove(unitKey, out _); return (null, null); }
        var texts = new List<(string Path, ModuleSymbol Module, string Text)>();
        foreach (var path in roots)
        {
            string? text;
            try { text = captured[path]?.Text ?? File.ReadAllText(path); }
            catch (IOException) { _carried.TryRemove(unitKey, out _); return (null, null); }
            var module = carried.Modules[path];
            var file = carried.Compilation.AstOf(module).Span.File;
            if (carried.Sources.GetText(file) != text) texts.Add((path, module, text));
        }
        InPlaceStage?.Invoke("begin", token);
        // nothing differs: the model stands as it is, and what is published is what it says
        carried.CancelTail();
        carried.CancelRequests();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var lease = await carried.Lock.WriteAsync(token).ConfigureAwait(false);
        var waited = clock.ElapsedMilliseconds;
        clock.Restart();
        string? refusal = null;
        var untouched = true;
        Exception? failed = null;
        carried.Types.ThawModules();
        // what the warnings and the sites said stands until what is said after the check replaces it; the check of a module takes back what was said
        // of it, so it is set aside while that runs
        var aside = carried.Diagnostics.Detach([Semantics.WarningLayer, SourceCompiler.TailLayer]);
        var before = new Dictionary<FileId, string>();
        foreach (var (_, edited, _) in texts)
        {
            var editedFile = carried.Compilation.AstOf(edited).Span.File;
            before[editedFile] = carried.Sources.GetText(editedFile);
        }
        // what the warnings and the sites said at places of an edited file stands at places of the old text: it is said again after the check
        var movedAside = false;
        void MoveAside()
        {
            if (movedAside) return;
            movedAside = true;
            foreach (var (_, edited, text) in texts)
            {
                var editedFile = carried.Compilation.AstOf(edited).Span.File;
                // the messages the edit did not touch stay, moved with the text, until what is said after the check replaces them: they do not vanish
                // at a keystroke and come back seconds later
                var (start, oldEnd, delta) = ChangedStretch(before[editedFile], text);
                aside.Move(editedFile, start, oldEnd, delta);
            }
        }
        // what an edit that changed what other modules read says of its own module is said as soon as it is known, and the modules that depend on it
        // are checked after it: said for one text only, where the other files of the package are as they were
        void SayEarly()
        {
            try
            {
                foreach (var path in roots)
                    if (captured[path] is { } open && !_documents.IsCurrent(open)) return;
                MoveAside();
                var early = carried.Diagnostics.SortedSnapshotWith(aside);
                foreach (var path in roots)
                {
                    var file = DiagnosticMapper.FindFile(carried.Sources, path);
                    if (!file.IsValid) continue;
                    var opened = captured[path];
                    _publish(new PublishDiagnosticsParams
                    {
                        Uri = opened?.Uri ?? DocumentUri.FromFilePath(path),
                        Version = opened?.Version,
                        Diagnostics = DiagnosticMapper.ForFile(carried.Sources, early, file, _toolVersion),
                    }, token).GetAwaiter().GetResult();
                }
                InPlaceStage?.Invoke("early", token);
            }
            // what is said at the end stands; what failed is written down, or the first message would stop one day without a word
            catch (Exception e) { _ = SafeLogAsync("what is said first of an edit failed: " + e.Message, MessageType.Log); }
        }
        try
        {
            await Task.Run(() =>
            {
                foreach (var (_, module, text) in texts)
                {
                    var r = IncrementalCheck.Apply(carried.Compilation, carried.Binding, carried.Diagnostics, carried.Types, module, text, "lsp", warnings: false,
                        afterTheModule: texts.Count == 1 ? SayEarly : null);
                    if (!r.Done) { refusal = r.Fallback; untouched = untouched && r.Kept; return; }
                    untouched = false;
                    carried.Types = r.Types;
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) { failed = e; untouched = false; }
        if (failed is not null || refusal is not null)
        {
            await SafeLogAsync(failed is not null ? "an edit failed in the model: " + failed.Message : "an edit is not taken in the model: " + refusal, MessageType.Log).ConfigureAwait(false);
            if (!untouched)
            {
                // the model is not the text any more: nothing that holds it is answered from
                _carried.TryRemove(unitKey, out _);
                foreach (var path in roots) _lastGood.TryRemove(path, out _);
            }
            else { carried.Types.FreezeModules(); carried.Diagnostics.Reattach(aside); }
            // an edit that was refused before the model was changed leaves it and what it says of places as they were: the package is compiled
            // whole and the model that comes of that replaces it
            InPlaceStage?.Invoke("refused", token);
            return (null, null);
        }
        InPlaceStage?.Invoke("applied", token);
        carried.Generation++;
        carried.Types.FreezeModules();
        MoveAside();
        carried.Diagnostics.Reattach(aside);
        var checkedIn = clock.ElapsedMilliseconds;
        clock.Restart();
        var model = new Compiler.SemanticModel(carried.Compilation, carried.Compilation.AstOf(carried.Entry), carried.Binding, carried.Types);
        // the snapshots say what the model says now, whatever becomes of the rest of the work
        foreach (var path in roots)
        {
            var module = carried.Modules[path];
            var ast = carried.Compilation.AstOf(module);
            var version = captured[path]?.Version ?? 0;
            var next = new AnalysisSnapshot(model, carried.Sources, ast.Span.File, ast, carried.Sources.GetText(ast.Span.File), version, ProjectWide: true);
            StoreLastGood(path, next, carried.Diagnostics, trackSingleFileLru: false);
        }
        var snapshotsIn = clock.ElapsedMilliseconds;
        InPlaceStage?.Invoke("snapshots", token);
        clock.Restart();
        // what is published of this edit is read here, under the lease: the next edit changes the model as soon as it is let go
        var sorted = carried.Diagnostics.SortedSnapshot();
        SymbolIndex.UpdateCompilation(model, carried.Sources);
        var files = new Dictionary<string, FileId>(DocumentUri.PathComparer);
        var mapped = new Dictionary<string, List<LspDiagnostic>>(DocumentUri.PathComparer);
        foreach (var path in roots)
        {
            var file = DiagnosticMapper.FindFile(carried.Sources, path);
            files[path] = file;
            if (file.IsValid) mapped[path] = DiagnosticMapper.ForFile(carried.Sources, sorted, file, _toolVersion);
        }
        var took = Measured("edit", TimeSpan.FromMilliseconds(checkedIn + snapshotsIn));
        await SafeLogAsync($"an edit is taken in the model: waited {waited} ms, check {checkedIn} ms, snapshots {snapshotsIn} ms", MessageType.Log).ConfigureAwait(false);
        // the requests that came meanwhile have waited this long; two slow edits in a row make the next ones compiled whole, which holds nothing
        var budget = BudgetOf(unitKey);
        if (took <= budget) { _slowInARow.TryRemove(unitKey, out _); _slowest.TryRemove(unitKey, out _); }
        else if (_slowest.AddOrUpdate(unitKey, took, (_, known) => known > took ? known : took) is var slowest && _slowInARow.AddOrUpdate(unitKey, 1, (_, n) => n + 1) >= 2)
        {
            _carried.TryRemove(unitKey, out _);
            _givenUp[unitKey] = slowest;
            _slowest.TryRemove(unitKey, out _);
            await SafeLogAsync($"the model of {Path.GetFileName(unitKey)} is not kept: two edits in a row took longer than {budget.TotalMilliseconds:F0} ms in it", MessageType.Log).ConfigureAwait(false);
        }
        return (new CompileResult(carried.Sources, carried.Diagnostics, null, model), new InPlaceDone(sorted, files, mapped, carried, model, carried.Generation));
    }

    /// <summary>What the edit of a carried model gives to be published: read under its lease.</summary>
    private sealed record InPlaceDone(IReadOnlyList<Diagnostic> Sorted, Dictionary<string, FileId> Files, Dictionary<string, List<LspDiagnostic>> Mapped,
        CarriedUnit Carried, Compiler.SemanticModel Model, int Generation);

    /// <summary>What a request holds while it answers: the read lease of the model of the file it asks about, or of every model that is
    /// carried where it asks about none. <c>null</c> where no model is carried.</summary>
    public RequestLease? BeginRequest(string? path, CancellationTokenSource request) =>
        CarryModels ? new RequestLease(() => CarriedUnitsFor(path), (key, unit) => _carried.TryGetValue(key, out var now) && ReferenceEquals(now, unit), request) : null;

    private IReadOnlyList<(string Key, CarriedUnit Unit)> CarriedUnitsFor(string? path) =>
        path is not null
            ? _unitOf.TryGetValue(path, out var unitKey) && _carried.TryGetValue(unitKey, out var one) ? [(unitKey, one)] : []
            : _carried.Select(e => (e.Key, e.Value)).ToList();

    /// <summary>The model carried for the package of <paramref name="path"/>, for tests.</summary>
    public CarriedUnit? CarriedFor(string path) =>
        _unitOf.TryGetValue(path, out var unitKey) && _carried.TryGetValue(unitKey, out var carried) ? carried : null;

    /// <summary>
    /// Every root of the package: its modules as the disk knows them, plus the open buffers among
    /// them the disk does not know yet.
    ///
    /// <para>Sorted, so the compilation is the same one whatever order the triggers arrived in —
    /// the first root becomes <see cref="SemanticModel.Entry"/>, and an unstable choice there would
    /// make two analyses of one state disagree.</para>
    /// </summary>
    private List<string> CollectRoots(PackageUnit unit)
    {
        var files = new HashSet<string>(DocumentUri.PathComparer);
        foreach (var (file, _) in unit.Files) files.Add(Path.GetFullPath(file));
        foreach (var open in _documents.All)
            if (unit.ModuleOf(open.Path) is not null)
                files.Add(Path.GetFullPath(open.Path));

        var roots = files.ToList();
        roots.Sort(StringComparer.OrdinalIgnoreCase);
        return roots;
    }

    /// <summary>The module AST a file was parsed into, or <c>null</c> for a file that holds no
    /// module of this compilation — which happens when the file could not be read.</summary>
    private static Module? RootOf(Compiler.SemanticModel model, Core.FileId file)
    {
        foreach (var module in model.Compilation.Modules)
        {
            var ast = model.Compilation.AstOf(module);
            if (ast.Span.File == file) return ast;
        }

        return null;
    }

    /// <summary>The path form of a URI this server itself published under; falls back to the URI
    /// when it cannot be read back, in which case it matches no stored path and nothing is
    /// removed.</summary>
    private static string PathOf(string uri) =>
        DocumentUri.TryToFilePath(uri, out var path) ? path : uri;

    private sealed class RunLease(
        ConcurrentDictionary<string, CancellationTokenSource> running,
        string unitKey,
        CancellationTokenSource cts) : IDisposable
    {
        public CancellationToken Token => cts.Token;

        public void Dispose()
        {
            running.TryRemove(new KeyValuePair<string, CancellationTokenSource>(unitKey, cts));
            cts.Dispose();
        }
    }

    private RunLease BeginRun(string unitKey, CancellationToken outer)
    {
        var run = CancellationTokenSource.CreateLinkedTokenSource(outer);

        if (_running.TryRemove(unitKey, out var previous))
        {
            try { previous.Cancel(); }
            catch (ObjectDisposedException) { /* its owner is already past the finish line */ }
        }

        _running[unitKey] = run;
        return new RunLease(_running, unitKey, run);
    }

    /// <summary>Logging must not itself throw on a connection that is already going down.</summary>
    private async Task SafeLogAsync(string message, MessageType type = MessageType.Error)
    {
        try
        {
            await _log(message, type, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // The client is gone. There is nowhere left to report this.
        }
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var unit in _carried.Values) unit.CancelTail();
        string[] waiting;
        lock (_waiterGate) waiting = [.. _waiters.Keys];
        foreach (var path in waiting) Settle(path);
        foreach (var pending in _pending.Values) Retire(pending);
        _pending.Clear();

        foreach (var running in _running.Values)
        {
            try { running.Cancel(); }
            catch (ObjectDisposedException) { /* already finished */ }
        }
        _running.Clear();
    }
}
