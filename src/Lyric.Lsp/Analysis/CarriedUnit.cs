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

/// <summary>A request's hold on the model it answers from: the read lease, and the token that says the model is about to change.</summary>
public sealed class RequestLease(IDisposable lease, CancellationToken changing) : IDisposable
{
    public CancellationToken Changing { get; } = changing;
    public void Dispose() => lease.Dispose();
}
