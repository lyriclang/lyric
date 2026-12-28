namespace Lyric5.Build;

/// <summary>
/// What the front end took is given back before something long begins: the C compiler, which
/// wants its own memory, or the program a <c>run</c> or a <c>test</c> starts, which may run for
/// hours while the driver waits. Nothing is allocated meanwhile, so the runtime would not collect
/// on its own.
/// </summary>
public static class FrontEndMemory
{
    /// <summary>The heap above which a full collection is worth its time: a small program's build
    /// stays below it and pays nothing.</summary>
    private const long Large = 200L << 20;

    /// <summary>For a test: the size above which to collect, who is told what the front end held,
    /// and who is told once it was let go. Per flow, so that tests beside each other do not hear
    /// one another.</summary>
    public sealed record Watcher(long Above, Action<object> Held, Action Released);

    public static readonly AsyncLocal<Watcher?> Watch = new();

    /// <summary>A full collection, the freed memory returned to the system, where the heap is
    /// large. Whoever calls it holds nothing of the front end any more.</summary>
    public static void Release()
    {
        var watch = Watch.Value;
        if (GC.GetTotalMemory(forceFullCollection: false) > (watch?.Above ?? Large))
        {
            // the sources, which the position of a crash would be said by
            Lyric.Core.CompilerPosition.Forget();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
        watch?.Released();
    }
}
