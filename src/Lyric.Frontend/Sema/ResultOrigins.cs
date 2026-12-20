using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>
/// Which module's check wrote each entry of the program's tables (strand F, F2 step 1). Nothing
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
    internal void NoteBlock(string table, ModuleSymbol? writing, ExtensionBlock block)
    {
        if (writing is not null) { Note(table, writing); return; }
        Note(table, block.Module);
        _fallbacks[table] = _fallbacks.GetValueOrDefault(table) + 1;
    }

    /// <summary>How many entries of a table took the block's module because no module was current.</summary>
    public int FallbacksOf(string table) => _fallbacks.GetValueOrDefault(table);

    /// <summary>The size a table of the checker (not of the result) had when its check ended.</summary>
    internal void Declare(string table, int size) => _sizes[table] = size;

    public IReadOnlyList<string> Of(string table) => _origins.TryGetValue(table, out var list) ? list : [];

    internal IReadOnlyDictionary<string, int> Declared => _sizes;
}

/// <summary>A list of the program that records, for each element, the module that added it.</summary>
public sealed class OriginList<T> : List<T>
{
    private readonly TypeResult _owner;
    private readonly string _table;

    internal OriginList(TypeResult owner, string table) => (_owner, _table) = (owner, table);

    public new void Add(T item)
    {
        base.Add(item);
        _owner.Origins.Note(_table, _owner.Writing);
    }

    /// <summary>The elements of the parent's list, with the origins the parent recorded.</summary>
    internal void AddFrom(OriginList<T> parent, ResultOrigins parentOrigins)
    {
        var origins = parentOrigins.Of(_table);
        for (var i = 0; i < parent.Count; i++)
        {
            base.Add(parent[i]);
            _owner.Origins.Note(_table, i < origins.Count ? origins[i] : ResultOrigins.None);
        }
    }
}
