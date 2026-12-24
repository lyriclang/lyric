using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>
/// Which module's check wrote each entry of the program's tables. Nothing
/// reads it but the tests: the checker's answers do not change. It is the first half of
/// "removing a module removes the entries it wrote": the origin is recorded where the entry is made,
/// from <see cref="TypeResult.Writing"/>, the module the checker has current at that moment.
/// An entry written while no module is current has the origin <see cref="None"/>, which the test
/// reports as a finding, not as an answer.
/// </summary>
public sealed class ResultOrigins
{
    /// <summary>The origin of an entry written outside any module's check.</summary>
    public const string None = "";

    // the tables of the checker; an entry of the result carries its own askers
    private readonly Dictionary<string, List<string>> _origins = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _sizes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _fallbacks = new(StringComparer.Ordinal);

    internal void Note(string table, ModuleSymbol? module) => Note(table, module?.FullName ?? None);

    internal void Note(string table, string origin)
    {
        if (!_origins.TryGetValue(table, out var list)) _origins[table] = list = [];
        list.Add(origin);
    }

    /// <summary>Notes an entry that carries a block. Written while no module is current (a pass after the module loop, or the
    /// lowering asking the checker's questions) the origin is the block's module, and the entry is counted as a fallback.</summary>
    internal Askers NoteBlock(string table, ModuleSymbol? writing, ExtensionBlock block)
    {
        if (writing is not null) return new Askers(writing.FullName);
        _fallbacks[table] = _fallbacks.GetValueOrDefault(table) + 1;
        return new Askers(block.Module.FullName);
    }

    /// <summary>How many entries of a table took the block's module because no module was current.</summary>
    public int FallbacksOf(string table) => _fallbacks.GetValueOrDefault(table);

    /// <summary>The size a table of the checker (not of the result) had when its check ended.</summary>
    internal void Declare(string table, int size) => _sizes[table] = size;

    public IReadOnlyList<string> Of(string table) => _origins.TryGetValue(table, out var list) ? list : [];

    internal IReadOnlyDictionary<string, int> Declared => _sizes;
}

/// <summary>The modules that asked for one entry of a program table, the one that made it first. An entry that is
/// recorded once however often it is asked for keeps every asker: it is only nobody's when all of them are gone.</summary>
internal sealed class Askers
{
    private readonly List<string> _modules;

    internal Askers(string first, int phase = 0) => (_modules, Phase) = ([first], phase);
    internal Askers(Askers other) => (_modules, Phase) = ([.. other._modules], other.Phase);

    /// <summary>The pass of the check that made the entry (<see cref="TypeResult.Phase"/>).</summary>
    internal int Phase { get; }

    internal string First => _modules[0];

    internal bool AnyOf(IReadOnlySet<string> modules) => _modules.Exists(modules.Contains);

    internal void Add(ModuleSymbol? module)
    {
        if (module is not null && !_modules.Contains(module.FullName)) _modules.Add(module.FullName);
    }

    /// <summary>Takes a module off the askers; <c>true</c> where none is left and the entry is nobody's.</summary>
    internal bool Remove(string module)
    {
        _modules.Remove(module);
        return _modules.Count == 0;
    }
}

/// <summary>A list of the program that records, for each element, the modules that asked for it.</summary>
public sealed class OriginList<T> : List<T>
{
    private readonly TypeResult _owner;
    private readonly List<Askers> _askers = [];
    private Dictionary<string, int>? _keys;

    internal OriginList(TypeResult owner) => _owner = owner;

    // where the entries of a module that was taken out stood: the module's entries come back there when it is checked again
    private Dictionary<(string, int), int>? _seats;

    public new void Add(T item) => Put(item);

    /// <summary>Puts an element where the asking module's seat is, else at the end; says where.</summary>
    private int Put(T item)
    {
        var asker = _owner.Writing?.FullName ?? ResultOrigins.None;
        var at = Count;
        if (_seats is not null && _seats.TryGetValue((asker, _owner.Phase), out var seat))
        {
            at = seat;
            foreach (var other in _seats.Keys.ToArray()) if (_seats[other] >= at) _seats[other]++;
            if (_keys is not null)
                foreach (var key in _keys.Keys.ToArray()) if (_keys[key] >= at) _keys[key]++;
        }
        base.Insert(at, item);
        _askers.Insert(at, new Askers(asker, _owner.Phase));
        return at;
    }

    /// <summary>The module is checked again: its entries have come back, and a later check of it is a first one.</summary>
    internal void Settle() => _seats = null;

    /// <summary>Adds an element the program holds once: a later module that asks for the same
    /// <paramref name="key"/> becomes one more asker of the first one's element.</summary>
    internal void AddDistinct(string key, T item)
    {
        _keys ??= new Dictionary<string, int>(StringComparer.Ordinal);
        if (_keys.TryGetValue(key, out var at)) { _askers[at].Add(_owner.Writing); return; }
        _keys[key] = Put(item);
    }

    /// <summary>Adds an element the program holds once, known by <paramref name="known"/>: a module that asks for it again becomes
    /// one more asker of the element that is there.</summary>
    internal void AddDistinct(Func<T, bool> known, T item)
    {
        for (var i = 0; i < Count; i++)
            if (known(this[i])) { _askers[i].Add(_owner.Writing); return; }
        Add(item);
    }

    internal IEnumerable<string> FirstAskers => _askers.Select(a => a.First);

    /// <summary>The elements one of the modules asked for.</summary>
    internal IEnumerable<T> AskedBy(IReadOnlySet<string> modules) => this.Where((_, i) => _askers[i].AnyOf(modules));

    /// <summary>Takes out what <paramref name="declaredThere"/> names and what only <paramref name="module"/> asked
    /// for; the rest keeps its order.</summary>
    internal void RemoveFrom(string module, Func<T, bool> declaredThere, Action<T>? taken = null)
    {
        var items = ToArray();
        var askers = _askers.ToArray();
        var keys = _keys?.ToDictionary(k => k.Value, k => k.Key);
        base.Clear();
        _askers.Clear();
        _keys?.Clear();
        var seats = new Dictionary<(string, int), int>();
        var kept = new int[items.Length + 1];
        var span = new Dictionary<(string, int), (int First, int Last, int Count)>();
        for (var i = 0; i < items.Length; i++)
        {
            kept[i] = Count;
            var (first, phase) = (askers[i].First, askers[i].Phase);
            if (askers[i].Remove(module) | declaredThere(items[i]))
            {
                taken?.Invoke(items[i]);
                seats.TryAdd((first, phase), Count);
                span[(first, phase)] = span.TryGetValue((first, phase), out var s) ? (s.First, i, s.Count + 1) : (i, i, 1);
                continue;
            }
            if (keys is not null && keys.TryGetValue(i, out var key)) _keys![key] = Count;
            base.Add(items[i]);
            _askers.Add(askers[i]);
        }
        kept[items.Length] = Count;
        // the seats hold only where what a (first asker, phase) took out stood together
        foreach (var s in span.Values) if (s.Last - s.First + 1 != s.Count) _owner.SeatBreaks++;
        // seats of an earlier removal that was not made good yet move to where their place is now
        if (_seats is not null)
            foreach (var (key, at) in _seats) seats.TryAdd(key, kept[Math.Min(at, items.Length)]);
        if (seats.Count > 0) _seats = seats;
    }

    /// <summary>The elements of the parent's list, with the askers the parent recorded.</summary>
    internal void AddFrom(OriginList<T> parent)
    {
        for (var i = 0; i < parent.Count; i++)
        {
            base.Add(parent[i]);
            _askers.Add(new Askers(parent._askers[i]));
        }
        if (parent._keys is not null) _keys = new Dictionary<string, int>(parent._keys, StringComparer.Ordinal);
    }
}
