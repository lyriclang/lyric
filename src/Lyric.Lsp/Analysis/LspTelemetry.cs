using Lyric.Lsp.Protocol;

namespace Lyric.Lsp.Analysis;

/// <summary>
/// Bounded latency percentiles and cache/cancellation counters for <c>lyric/serverStatus</c>.
/// </summary>
public sealed class LspTelemetry
{
    private const int WindowSize = 128;

    private readonly object _gate = new();
    private readonly double[] _analysisSamples = new double[WindowSize];
    private int _analysisCount;
    private int _analysisCursor;

    private readonly double[] _completionSamples = new double[WindowSize];
    private int _completionCount;
    private int _completionCursor;

    private readonly double[] _signatureSamples = new double[WindowSize];
    private int _signatureCount;
    private int _signatureCursor;

    private readonly PhaseRings _completionPhases = new();
    private readonly PhaseRings _signaturePhases = new();
    private int _lastCompletionModulesLoaded;

    private long _analysisStarts;
    private long _packageCacheHits;
    private long _packageCacheMisses;
    private long _syntaxCacheHits;
    private int _cancelledRequests;

    public void RecordAnalysis(TimeSpan duration) =>
        Record(_analysisSamples, ref _analysisCount, ref _analysisCursor, duration.TotalMilliseconds);

    public void RecordCompletion(TimeSpan duration) =>
        Record(_completionSamples, ref _completionCount, ref _completionCursor, duration.TotalMilliseconds);

    public void RecordSignatureHelp(TimeSpan duration) =>
        Record(_signatureSamples, ref _signatureCount, ref _signatureCursor, duration.TotalMilliseconds);

    /// <summary>The phases of the compile behind a completion, recorded beside its total so the two
    /// cover the same window.</summary>
    public void RecordCompletionPhases(QueryCost cost)
    {
        lock (_gate) _completionPhases.Record(cost);
        Volatile.Write(ref _lastCompletionModulesLoaded, cost.ModulesLoaded);
    }

    public void RecordSignatureHelpPhases(QueryCost cost)
    {
        lock (_gate) _signaturePhases.Record(cost);
    }

    /// <summary>An analysis was begun — counted at its start, so a run that a newer one withdraws is
    /// in the count although it never records a duration.</summary>
    public void RecordAnalysisStart() => Interlocked.Increment(ref _analysisStarts);

    public void RecordPackageCacheHit() => Interlocked.Increment(ref _packageCacheHits);
    public void RecordPackageCacheMiss() => Interlocked.Increment(ref _packageCacheMisses);
    public void RecordSyntaxCacheHit() => Interlocked.Increment(ref _syntaxCacheHits);
    public void RecordCancellation() => Interlocked.Increment(ref _cancelledRequests);

    private void Record(double[] ring, ref int count, ref int cursor, double ms)
    {
        lock (_gate)
        {
            ring[cursor] = ms;
            cursor = (cursor + 1) % WindowSize;
            if (count < WindowSize) count++;
        }
    }

    public ServerStatusResult Snapshot(string version, int openDocuments, int analysedFiles, int indexedSymbols,
        long stdlibCacheHits = 0, long stdlibCacheMisses = 0)
    {
        double a50, a95, c50, c95, s50, s95;
        QueryPhasesStatus completionPhases, signaturePhases;
        lock (_gate)
        {
            (a50, a95) = Percentiles(_analysisSamples, _analysisCount);
            (c50, c95) = Percentiles(_completionSamples, _completionCount);
            (s50, s95) = Percentiles(_signatureSamples, _signatureCount);
            completionPhases = _completionPhases.Snapshot();
            signaturePhases = _signaturePhases.Snapshot();
        }

        return new ServerStatusResult
        {
            Version = version,
            OpenDocuments = openDocuments,
            AnalysedFiles = analysedFiles,
            IndexedSymbols = indexedSymbols,
            CancelledRequests = Volatile.Read(ref _cancelledRequests),
            PackageCacheHits = Interlocked.Read(ref _packageCacheHits),
            PackageCacheMisses = Interlocked.Read(ref _packageCacheMisses),
            SyntaxCacheHits = Interlocked.Read(ref _syntaxCacheHits),
            StdlibCacheHits = stdlibCacheHits,
            StdlibCacheMisses = stdlibCacheMisses,
            ManagedMemoryMb = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 2),
            AnalysisP50Ms = Math.Round(a50, 2),
            AnalysisP95Ms = Math.Round(a95, 2),
            CompletionP50Ms = Math.Round(c50, 2),
            CompletionP95Ms = Math.Round(c95, 2),
            SignatureHelpP50Ms = Math.Round(s50, 2),
            SignatureHelpP95Ms = Math.Round(s95, 2),
            AnalysisStarts = Interlocked.Read(ref _analysisStarts),
            CompletionPhases = completionPhases,
            SignatureHelpPhases = signaturePhases,
            LastCompletionModulesLoaded = Volatile.Read(ref _lastCompletionModulesLoaded),
        };
    }

    /// <summary>One window of samples per phase of a compile, as long as the totals'; the caller
    /// holds the telemetry's lock.</summary>
    private sealed class PhaseRings
    {
        private readonly double[][] _samples = QueryCost.PhaseNames.Select(_ => new double[WindowSize]).ToArray();
        private int _count;
        private int _cursor;

        public void Record(QueryCost cost)
        {
            for (var i = 0; i < _samples.Length; i++)
            {
                var phase = QueryCost.PhaseNames[i];
                var ms = 0.0;
                foreach (var (name, time) in cost.Phases)
                    if (name == phase) ms += time.TotalMilliseconds;
                _samples[i][_cursor] = ms;
            }
            _cursor = (_cursor + 1) % WindowSize;
            if (_count < WindowSize) _count++;
        }

        public QueryPhasesStatus Snapshot()
        {
            PhaseLatency Of(string phase)
            {
                var (p50, p95) = Percentiles(_samples[QueryCost.PhaseNames.ToList().IndexOf(phase)], _count);
                return new PhaseLatency { P50Ms = Math.Round(p50, 2), P95Ms = Math.Round(p95, 2) };
            }
            return new QueryPhasesStatus
            {
                Std = Of("std"), Read = Of("read"), Parse = Of("parse"), Seed = Of("seed"),
                Load = Of("load"), Resolve = Of("resolve"), Check = Of("check"),
            };
        }
    }

    private static (double P50, double P95) Percentiles(double[] ring, int count)
    {
        if (count == 0) return (0.0, 0.0);
        var copy = new double[count];
        Array.Copy(ring, copy, count);
        Array.Sort(copy);
        var p50 = copy[(int)((count - 1) * 0.50)];
        var p95 = copy[(int)((count - 1) * 0.95)];
        return (p50, p95);
    }
}
