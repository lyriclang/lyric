using Lyric.Core;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Lsp.Analysis;

/// <summary>
/// A lock many readers and one writer hold across <c>await</c>: a request holds a read lease for as long as it answers, an edit taken in place the
/// write lease for as long as it changes the model. A writer that waits keeps new readers out, so an edit waits for the requests that run and no
/// longer; a request waits for one edit.
/// </summary>
public sealed class UnitLock
{
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly SemaphoreSlim _room = new(1, 1);
    private int _readers;

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    public async Task<IDisposable> ReadAsync(CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Interlocked.Increment(ref _readers) == 1)
            {
                try { await _room.WaitAsync(cancellationToken).ConfigureAwait(false); }
                catch { Interlocked.Decrement(ref _readers); throw; }
            }
        }
        finally { _turn.Release(); }
        return new Lease(() => { if (Interlocked.Decrement(ref _readers) == 0) _room.Release(); });
    }

    public async Task<IDisposable> WriteAsync(CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await _room.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch { _turn.Release(); throw; }
        return new Lease(() => { _room.Release(); _turn.Release(); });
    }

    /// <summary>How many requests hold a read lease now (for tests).</summary>
    public int Readers => Volatile.Read(ref _readers);
}

/// <summary>
/// The model of a package as the last analysis left it, kept so that the next edit of an open buffer is taken in it
/// (<see cref="IncrementalCheck"/>) rather than the package compiled again. It is changed in place, so everything that holds it — the snapshots of the
/// package's files, the workspace symbols — sees the change; <see cref="Lock"/> is what makes that a whole one: a request holds a read lease, an
/// edit the write lease, and the text, the sources and the model are replaced together under it.
/// </summary>
public sealed class CarriedUnit(Compilation compilation, BindingResult binding, DiagnosticEngine diagnostics, TypeResult types,
    SourceManager sources, IReadOnlyDictionary<string, ModuleSymbol> modules, DateTime manifestStamp, DateTime lockStamp)
{
    public Compilation Compilation { get; } = compilation;
    public BindingResult Binding { get; } = binding;
    public DiagnosticEngine Diagnostics { get; } = diagnostics;
    public SourceManager Sources { get; } = sources;

    /// <summary>The result of the check the model stands on; an edit that is taken gives the next.</summary>
    public TypeResult Types { get; set; } = types;

    /// <summary>The module each root of the package is, by the path of its file.</summary>
    public IReadOnlyDictionary<string, ModuleSymbol> Modules { get; } = modules;

    /// <summary>The module the model's entry is: the one that was compiled, as opposed to the ones it imported.</summary>
    public required ModuleSymbol Entry { get; init; }

    /// <summary>What the analysis offers a query: its snapshot of the standard library is the one the tail of a check goes on with.</summary>
    public Lyric.Compiler.PackageSeed? Seed { get; init; }

    public DateTime ManifestStamp { get; } = manifestStamp;
    public DateTime LockStamp { get; } = lockStamp;
    public UnitLock Lock { get; } = new();

    // the requests that run on the model; a change of it withdraws them, they want the new one
    private CancellationTokenSource _requests = new();

    public CancellationToken RequestsToken
    {
        get { lock (this) return _requests.Token; }
    }

    /// <summary>How many edits the model has taken: what is said after the check is for one of them, and is let go where the model has taken another.</summary>
    public int Generation { get; set; }

    /// <summary>The generation the work after the check was begun for.</summary>
    public int TailGeneration { get; set; } = -1;

    /// <summary>The work after the check of the last edit: running, or done.</summary>
    public Task Tail { get; set; } = Task.CompletedTask;

    private CancellationTokenSource? _tail;

    /// <summary>Begins the work after the check: its token is cancelled by the next edit.</summary>
    public CancellationTokenSource BeginTail()
    {
        var next = new CancellationTokenSource();
        CancellationTokenSource? old;
        lock (this) { old = _tail; _tail = next; }
        try { old?.Cancel(); } catch (ObjectDisposedException) { }
        return next;
    }

    /// <summary>Withdraws the work after the check, which holds a read lease until it stops at its next function, site or module.</summary>
    public void CancelTail()
    {
        CancellationTokenSource? old;
        lock (this) old = _tail;
        try { old?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Withdraws the requests that run on the model.</summary>
    public void CancelRequests()
    {
        CancellationTokenSource old;
        lock (this)
        {
            old = _requests;
            _requests = new CancellationTokenSource();
        }
        try { old.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}

/// <summary>
/// A request's hold on the models it answers from: the read leases, taken in a fixed order, and the cancellation of the request when one of the
/// models is about to change. A request that waits for an analysis does not hold it (<see cref="Suspend"/>): the analysis is what changes the model.
/// </summary>
public sealed class RequestLease : IDisposable
{
    /// <summary>The lease of the request that runs on this thread of work, which the waits for an analysis let go of.</summary>
    public static readonly AsyncLocal<RequestLease?> Current = new();

    private readonly Func<IReadOnlyList<(string Key, CarriedUnit Unit)>> _units;
    private readonly Func<string, CarriedUnit, bool> _isCurrent;
    private readonly CancellationTokenSource _request;
    private readonly List<(IDisposable Lease, CancellationTokenRegistration Changing)> _held = [];

    public RequestLease(Func<IReadOnlyList<(string Key, CarriedUnit Unit)>> units, Func<string, CarriedUnit, bool> isCurrent, CancellationTokenSource request)
    {
        _units = units;
        _isCurrent = isCurrent;
        _request = request;
    }

    /// <summary>Takes the read lease of each model, in the order of their keys. A model that was replaced while the lease was waited for is not the one
    /// the request is to answer from: what was taken is let go and the models are looked up again.</summary>
    public async Task AcquireAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var stale = false;
            foreach (var (key, unit) in _units().OrderBy(u => u.Key, StringComparer.Ordinal))
            {
                var lease = await unit.Lock.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (!_isCurrent(key, unit)) { lease.Dispose(); stale = true; break; }
                var changing = unit.RequestsToken.Register(() => { try { _request.Cancel(); } catch (ObjectDisposedException) { } });
                _held.Add((lease, changing));
            }
            if (!stale) return;
            Suspend();
        }
    }

    /// <summary>Lets go of the leases, for a wait for an analysis.</summary>
    public void Suspend()
    {
        foreach (var (lease, changing) in _held) { changing.Dispose(); lease.Dispose(); }
        _held.Clear();
    }

    public Task ResumeAsync(CancellationToken cancellationToken) => AcquireAsync(cancellationToken);

    /// <summary>How many models it holds (for tests).</summary>
    public int Held => _held.Count;

    public void Dispose() => Suspend();
}
