using System.Text;
using Lyric.Core;
using Lyric.Ir;

namespace Lyric5.Compiler;

/// <summary>
/// The IR of one module as one C file: C11 against <c>lyr/lyr.h</c>, one
/// C function per IR function in the platform ABI, locals and temps as C locals, blocks
/// as labels and terminators as <c>goto</c>, a <c>#line</c> wherever the source line changes,
/// names mangled <c>lyr_&lt;module&gt;_&lt;name&gt;</c>. Integer arithmetic goes through
/// the runtime's checked forms, the wrap operators and shifts through <c>lyr/numeric.h</c>;
/// floats are C's <c>double</c> and <c>float</c> under IEEE semantics, compiled without
/// contraction; a conversion wraps, saturates or checks as its kind says. Strings are the runtime's
/// <c>LyrStr *</c>, literals static objects. A class is a heap object: a C struct that
/// begins with the header, reached through a pointer, allocated by <c>lyr_alloc</c> with a static
/// descriptor the emitter writes beside it — size, reference bitmap, qualified name — and
/// every reference stored into an object goes through the write barrier. An optional
/// of a reference is that pointer, null when absent — the niche, zero bytes; of anything else a
/// C struct of the value and a flag, held by value like a struct. An enum is a tag and a
/// union of its variants' payloads, inline and by value; an optional of an enum takes a tag no
/// variant has. A struct is a C struct by value: locals,
/// parameters, fields and results hold it; the IR's struct-typed temps are aliases into that
/// storage — <c>load</c> and a struct-typed <c>loadfield</c> alias, <c>newobj</c> and
/// <c>structcopy</c> make fresh storage, <c>store</c>, <c>storefield</c>, arguments and
/// <c>return</c> copy the value — so in C they are pointers, each with its own storage beside it.
///
/// <para>Only what the <see cref="SubsetGate"/> lets through arrives here, so an instruction or a
/// type this emitter has no case for is a bug, not a diagnostic.</para>
/// </summary>
public sealed partial class CEmitter
{
    /// <summary>What the gate lets through but this emitter cannot translate yet: the
    /// driver reports it like a gate refusal (<see cref="SubsetGate.NotYet"/>).</summary>
    public sealed class NotYetException(string what, string milestone)
        : Exception($"not yet in Lyric 5: {what} ({milestone})")
    {
        public string What { get; } = what;
        public string Milestone { get; } = milestone;
    }

    /// <summary>Part of every build cache key: a change in emission is a change in the C, and the
    /// cache must not hand out the old C for it. Bump it with the emission.</summary>
    public const string Version = "r1k";

    private readonly IrModule _module;
    private readonly SourceManager _sources;
    private readonly StringBuilder _out = new();
    private readonly StringBuilder _constants = new();
    private readonly Dictionary<string, string> _objects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _literals = new(StringComparer.Ordinal);
    /// <summary>The number of the next static data of a <c>comptime</c> array (<see cref="StaticArray"/>).</summary>
    private int _data;
    private StringBuilder _fn = null!;
    private IrFunction _function = null!;
    private string[] _storageNames = [];
    private readonly Dictionary<IrFunction, string[]> _localNames = new(ReferenceEqualityComparer.Instance);
    private FileId? _file;

    /// <summary>Which entry of the type table is a variant of which enum, and which number it
    /// has there: the tag.</summary>
    private readonly Dictionary<int, (int Enum, int Tag)> _variants = new();

    /// <summary>What each entry of the type table is called in C (<see cref="TypeToken"/>), made
    /// when first asked for.</summary>
    private readonly string?[] _typeTokens;

    /// <summary>What each global is called in C (<see cref="GlobalName"/>).</summary>
    private readonly string[] _globalNames;

    /// <summary>Per entry of the type table, how many entries before it have its module and its
    /// name: the environments of two lambdas in one function are both named after the function.</summary>
    private readonly int[] _twins;

    private readonly string? _stdlibRoot;

    /// <summary>The generic instance label this emitter writes the unit of, or <c>null</c> for the
    /// module's own unit; <see cref="_scope"/> are the functions that belong to it.</summary>
    private readonly string? _instance;
    private readonly bool _main;
    private readonly EmitKind _kind;
    private readonly List<int> _scope;

    private enum EmitKind { FullMain, Instance, Header, Module, Entry }

    /// <summary>Whether <c>+ - *</c> and negation panic on overflow — or wrap, where a
    /// profile says so.</summary>
    private readonly bool _overflowChecks;
    private readonly bool _optimized;

    /// <summary>The functions that stay inside their unit: <c>static</c>, no prototype in the
    /// program's header, no symbol for the linker (<see cref="InternalFunctions"/>).</summary>
    private HashSet<IrFunction> Internals { get; init; } = new(ReferenceEqualityComparer.Instance);

    private bool IsInternal(IrFunction function) => Internals.Contains(function);

    /// <summary>
    /// The functions no other translation unit names. A function is internal when every use of
    /// it is a call, a closure, a coroutine or a callback made by a function of its own unit, and
    /// nothing outside the code names it: not the entry, the initializer, an export, an attribute
    /// row, a table of an interface. The rest keep the external linkage that the other units,
    /// the runtime and the debugger's names reach them by.
    /// </summary>
    /// <param name="unitOf">The unit each function is written in; two functions with the same key
    /// are in one translation unit.</param>
    internal static HashSet<IrFunction> InternalFunctions(IrModule module, Func<int, string> unitOf)
    {
        var named = new HashSet<int>();
        void Root(FunctionId? id) { if (id is { } f) named.Add(f.Value); }
        Root(module.EntryFunction);
        Root(module.GlobalInit);
        Root(module.TaskMain);
        if (module.Embedding is { } embedding) { Root(embedding.Run); Root(embedding.Step); Root(embedding.Pump); Root(embedding.End); }
        foreach (var export in module.ExportRoots) Root(export);
        foreach (var export in module.Exports) Root(export.Function);
        foreach (var attribute in module.Attributes)
            if (attribute.TargetKind == IrAttributeTarget.Function) named.Add(attribute.Target);
        foreach (var impl in module.Impls)
            foreach (var method in impl.Methods) Root(method);

        // the unit of every function that uses another, per used function
        var usedBy = new Dictionary<int, HashSet<string>>();
        void Use(int target, string unit)
        {
            if (!usedBy.TryGetValue(target, out var units)) usedBy[target] = units = new HashSet<string>(StringComparer.Ordinal);
            units.Add(unit);
        }
        for (var i = 0; i < module.Functions.Count; i++)
        {
            var unit = unitOf(i);
            foreach (var block in module.Functions[i].Blocks)
                foreach (var op in block.Insts)
                    switch (op)
                    {
                        case Call c: Use(c.Target.Value, unit); break;
                        case MakeClosure m: Use(m.Target.Value, unit); break;
                        case MakeCoroutine mc: Use(mc.Body.Value, unit); break;
                        case CCallback cb: Use(cb.Function.Value, unit); break;
                    }
        }

        var result = new HashSet<IrFunction>(ReferenceEqualityComparer.Instance);
        foreach (var (target, units) in usedBy)
            if (!named.Contains(target) && units.Count == 1 && units.Contains(unitOf(target)))
                result.Add(module.Functions[target]);
        return result;
    }

    private CEmitter(IrModule module, SourceManager sources, string? stdlibRoot, string? instance, bool overflowChecks, bool optimized,
        EmitKind kind = EmitKind.FullMain, List<int>? scope = null)
        : this(module, sources, stdlibRoot, instance is null ? null : new HashSet<string>(StringComparer.Ordinal) { instance },
            instance, overflowChecks, optimized, kind, scope)
    { }

    private CEmitter(IrModule module, SourceManager sources, string? stdlibRoot, IReadOnlySet<string>? instances, string? instanceLabel,
        bool overflowChecks, bool optimized, EmitKind kind = EmitKind.FullMain, List<int>? scope = null)
    {
        _module = module;
        _sources = sources;
        _overflowChecks = overflowChecks;
        _optimized = optimized;
        _stdlibRoot = stdlibRoot is null ? null : Path.GetFullPath(stdlibRoot).TrimEnd('/', '\\');
        _instance = instanceLabel;
        _kind = instances is not null ? EmitKind.Instance : kind;
        _main = _kind is EmitKind.FullMain or EmitKind.Entry;
        _scope = scope ?? Enumerable.Range(0, module.Functions.Count)
            .Where(i => instances is null
                ? InstanceOf(module.Functions[i].Name) is null
                : InstanceOf(module.Functions[i].Name) is { } inst && instances.Contains(inst))
            .ToList();
        for (var i = 0; i < module.Types.Count; i++)
            for (var tag = 0; tag < module.Types[i].Variants.Length; tag++)
                _variants[module.Types[i].Variants[tag].Value] = (i, tag);
        _typeTokens = new string?[module.Types.Count];
        _twins = new int[module.Types.Count];
        var named = new Dictionary<(string, string), int>();
        for (var i = 0; i < module.Types.Count; i++)
        {
            var key = (module.Types[i].Module, module.Types[i].Name);
            _twins[i] = named.GetValueOrDefault(key);
            named[key] = _twins[i] + 1;
        }
        _globalNames = module.Globals
            .Select(g => "lyr_g_" + Token(g.Module.Length > 0 ? $"{g.Module}.{g.Name}" : g.Name)).ToArray();
        if (_kind is EmitKind.FullMain or EmitKind.Header) RequireDistinctNames();
    }

    /// <summary>
    /// Two entries under one C name would be one struct for two layouts, and the C compiler would
    /// say so about a line nobody wrote — or, for two globals, say nothing. The names are made so
    /// that it cannot happen (<see cref="TypeToken"/>); this is the place that would notice if it
    /// did. Once per program, in the module's own unit.
    /// </summary>
    private void RequireDistinctNames()
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < _module.Types.Count; i++)
            if (!seen.TryAdd(TypeToken(i), i))
                throw new InvalidOperationException(
                    $"the types '{Qualified(_module.Types[seen[TypeToken(i)]])}' and '{Qualified(_module.Types[i])}' "
                    + $"would both be '{TypeToken(i)}' in C");
        var functions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var function in _module.Functions)
        {
            var name = FunctionName(function.Name);
            if (!functions.TryAdd(name, function.Name) && functions[name] != function.Name)
                throw new InvalidOperationException($"the functions '{functions[name]}' and '{function.Name}' would both be '{name}' in C");
        }
        seen.Clear();
        for (var i = 0; i < _globalNames.Length; i++)
            if (!seen.TryAdd(_globalNames[i], i))
                throw new InvalidOperationException(
                    $"the globals '{_module.Globals[seen[_globalNames[i]]].Name}' and '{_module.Globals[i].Name}' "
                    + $"would both be '{_globalNames[i]}' in C");
    }

    /// <summary>One translation unit of the emission: the module's own (<see cref="Instance"/>
    /// is <c>null</c>) or the cache unit of one generic instance, named by it.</summary>
    public sealed record Unit(string? Instance, string Text);

    /// <summary>One source module's C translation unit, including <see cref="HeaderText"/>.</summary>
    public sealed record ModuleUnit(string Module, string Text);

    /// <summary>Per-module C emission: a shared program header, one translation unit per source module,
    /// an entry/runtime-data unit, and self-contained units per generic instance.</summary>
    public sealed record UnitSet(string HeaderText, IReadOnlyList<ModuleUnit> Modules, string EntryText, IReadOnlyList<Unit> Instances);

    /// <summary>
    /// The C of the module, as units: the module's own — its types, descriptors, globals and
    /// every function that is no generic instance — and one per generic instance, holding the
    /// instance's functions and nothing the program would change under them, so the build caches
    /// its object by content and compiles it once. <paramref name="sources"/> answers the
    /// <c>#line</c> positions.
    /// </summary>
    /// <param name="stdlibRoot">The directory of the standard library, when known: a source
    /// under it is named in <c>#line</c> relative to the directory's parent (<c>stdlib5/std/core.lyr</c>),
    /// so the emitted C is the same on every machine — a golden compares it byte for byte, and
    /// the build cache keys on it.</param>
    /// <param name="overflowChecks">Whether integer overflow panics, as every profile has
    /// it unless it says otherwise: without, <c>+ - *</c> and negation wrap.</param>
    public static IReadOnlyList<Unit> Emit(IrModule module, SourceManager sources, string? stdlibRoot = null, bool overflowChecks = true, bool optimized = false)
    {
        var internals = InternalFunctions(module, i => InstanceOf(module.Functions[i].Name) ?? "");
        var units = new List<Unit> { new(null, new CEmitter(module, sources, stdlibRoot, null, overflowChecks, optimized) { Internals = internals }.Text()) };
        var instances = module.Functions.Select(f => InstanceOf(f.Name)).OfType<string>()
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        foreach (var instance in instances)
            units.Add(new Unit(instance, new CEmitter(module, sources, stdlibRoot, instance, overflowChecks, optimized) { Internals = internals }.Text()));
        return units;
    }

    /// <summary>What a piece of an emission is.</summary>
    public enum PieceKind { Header, Module, Entry, Instance }

    /// <summary>One piece of an emission, as <see cref="Pieces"/> hands it out. <see cref="Name"/>
    /// is the module's for a module's unit and the instance's for an instance's;
    /// <see cref="Order"/> is a module unit's place among the module units (<see cref="UnitSet.Modules"/>),
    /// which are not written in that order.</summary>
    public sealed record Piece(PieceKind Kind, string? Name, string Text, (int Group, string Module, int File, int Part) Order = default)
    {
        /// <summary>The unit holds the standard library's code alone: its modules, and the instances
        /// of what it declares, whatever their type arguments. A debug build optimizes it.</summary>
        public bool Std { get; init; }
    }

    /// <summary>The order the module units stand in, whatever order they were written in.</summary>
    public static readonly IComparer<(int Group, string Module, int File, int Part)> ModuleOrder =
        Comparer<(int Group, string Module, int File, int Part)>.Create((a, b) =>
            a.Group != b.Group ? a.Group.CompareTo(b.Group)
            : string.CompareOrdinal(a.Module, b.Module) is var named and not 0 ? named
            : a.File != b.File ? a.File.CompareTo(b.File)
            : a.Part.CompareTo(b.Part));

    /// <summary>
    /// Splits the program's C into a shared program header (<paramref name="headerInclude"/>),
    /// one translation unit per origin source file, an entry unit holding runtime descriptors,
    /// vtables, globals, <c>main</c>, and exports, plus self-contained generic instance units.
    /// Whatever outweighs <paramref name="partBudget"/> is cut into parts.
    /// </summary>
    public static UnitSet EmitUnits(IrModule module, SourceManager sources, string? stdlibRoot = null,
        bool overflowChecks = true, bool optimized = false, string headerInclude = "prog.h",
        int partBudget = ModulePartBudget)
    {
        string header = "", entry = "";
        var modules = new List<Piece>();
        var instances = new List<Unit>();
        foreach (var piece in Pieces(module, sources, stdlibRoot, overflowChecks, optimized, headerInclude, partBudget))
            switch (piece.Kind)
            {
                case PieceKind.Header: header = piece.Text; break;
                case PieceKind.Entry: entry = piece.Text; break;
                case PieceKind.Module: modules.Add(piece); break;
                default: instances.Add(new Unit(piece.Name, piece.Text)); break;
            }
        return new UnitSet(header, modules.OrderBy(m => m.Order, ModuleOrder).Select(m => new ModuleUnit(m.Name!, m.Text)).ToList(),
            entry, instances);
    }

    /// <summary>
    /// The units of <see cref="EmitUnits"/> one at a time, each written when it is asked for and
    /// held by nothing here: who writes them away holds the C of one unit, not the program's.
    /// The header comes first, then the module units, the entry unit and the instances' units.
    /// </summary>
    public static IEnumerable<Piece> Pieces(IrModule module, SourceManager sources, string? stdlibRoot = null,
        bool overflowChecks = true, bool optimized = false, string headerInclude = "prog.h",
        int partBudget = ModulePartBudget)
    {
        var byFile = new Dictionary<int, List<int>>();
        var entryScope = new List<int>();
        for (var i = 0; i < module.Functions.Count; i++)
        {
            var f = module.Functions[i];
            if (InstanceOf(f.Name) is not null) continue;
            if (IsGlobals(f))
            {
                entryScope.Add(i);
                continue;
            }
            var origin = FirstFileId(f);
            if (origin is { IsValid: true } file)
            {
                while (sources.OriginOf(file) is { At.File.IsValid: true } o) file = o.At.File;
                if (!byFile.TryGetValue(file.Value, out var list)) byFile[file.Value] = list = [];
                list.Add(i);
            }
            else
            {
                entryScope.Add(i);
            }
        }

        // the entry unit's own functions, cut as a module's are: the first part stays with what only
        // the entry unit writes, the others are units as a module's parts are
        var entryParts = ModuleParts(module, entryScope.Where(i => !IsGlobals(module.Functions[i])).ToList(), partBudget);
        if (entryParts.Count > 1)
        {
            var moved = entryParts.Skip(1).SelectMany(part => part).ToHashSet();
            entryScope = entryScope.Where(i => !moved.Contains(i)).ToList();
        }

        // the units the functions are written in, to see which ones no other unit names
        var parts = byFile.ToDictionary(kv => kv.Key, kv => ModuleParts(module, kv.Value, partBudget));
        var unitOf = new string[module.Functions.Count];
        foreach (var (file, filesParts) in parts)
            for (var k = 0; k < filesParts.Count; k++)
                foreach (var f in filesParts[k]) unitOf[f] = $"m{file}.{k}";
        foreach (var f in entryScope) unitOf[f] = "entry";
        for (var k = 1; k < entryParts.Count; k++)
            foreach (var f in entryParts[k]) unitOf[f] = $"entry.{k}";
        for (var i = 0; i < unitOf.Length; i++) unitOf[i] ??= InstanceOf(module.Functions[i].Name) ?? "?";
        var internals = InternalFunctions(module, i => unitOf[i]);

        yield return new Piece(PieceKind.Header, null,
            new CEmitter(module, sources, stdlibRoot, null, overflowChecks, optimized, EmitKind.Header, []) { Internals = internals }.HeaderUnitText());

        foreach (var (file, filesParts) in parts)
        {
            var modName = "";
            for (var k = 0; k < filesParts.Count; k++)
            {
                var emitter = new CEmitter(module, sources, stdlibRoot, null, overflowChecks, optimized, EmitKind.Module, filesParts[k]) { Internals = internals };
                if (k == 0) modName = emitter.ModuleUnitName(new FileId(file));
                var shown = filesParts.Count == 1 ? modName : $"{modName}, part {k + 1} of {filesParts.Count}";
                yield return new Piece(PieceKind.Module, shown, emitter.ModuleUnitText(headerInclude), (0, modName, file, k))
                {
                    Std = InStdlib(sources, stdlibRoot, new FileId(file)),
                };
            }
        }

        // the entry unit's further parts stand behind the modules' units
        for (var k = 1; k < entryParts.Count; k++)
            yield return new Piece(PieceKind.Module, $"the program, part {k + 1} of {entryParts.Count}",
                new CEmitter(module, sources, stdlibRoot, null, overflowChecks, optimized, EmitKind.Module, entryParts[k]) { Internals = internals }
                    .ModuleUnitText(headerInclude),
                (1, "", 0, k));

        yield return new Piece(PieceKind.Entry, null,
            new CEmitter(module, sources, stdlibRoot, null, overflowChecks, optimized, EmitKind.Entry, entryScope) { Internals = internals }.EntryUnitText(headerInclude));

        var instanceNames = module.Functions.Select(f => InstanceOf(f.Name)).OfType<string>()
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var stdInstances = StdInstances(module, sources, stdlibRoot);
        const int InstanceBucketThreshold = 32;
        const int InstanceBucketCount = 32;
        if (instanceNames.Count <= InstanceBucketThreshold)
        {
            foreach (var instance in instanceNames)
                yield return new Piece(PieceKind.Instance, instance,
                    new CEmitter(module, sources, stdlibRoot, instance, overflowChecks, optimized) { Internals = internals }.Text())
                {
                    Std = stdInstances.Contains(instance),
                };
            yield break;
        }

        // std's instances and the program's never share a unit: their C flags may differ
        var buckets = new HashSet<string>?[2 * InstanceBucketCount];
        foreach (var name in instanceNames)
        {
            var bucket = InstanceBucket(name, InstanceBucketCount) + (stdInstances.Contains(name) ? InstanceBucketCount : 0);
            buckets[bucket] ??= new HashSet<string>(StringComparer.Ordinal);
            buckets[bucket]!.Add(name);
        }
        var weightOf = module.Functions
            .Select(f => (Instance: InstanceOf(f.Name), Weight: (long)Weight(f)))
            .Where(f => f.Instance is not null)
            .GroupBy(f => f.Instance!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(f => f.Weight), StringComparer.Ordinal);
        for (var b = 0; b < buckets.Length; b++)
        {
            if (buckets[b] is not { } bucket) continue;
            var std = b >= InstanceBucketCount;
            var number = (b % InstanceBucketCount).ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
            var cut = InstanceParts(bucket, weightOf, partBudget);
            for (var k = 0; k < cut.Count; k++)
            {
                var kind = std ? "std-bucket" : "bucket";
                var name = cut.Count == 1 ? $"{kind}-{number}" : $"{kind}-{number}.{k + 1}";
                var label = $"{name} ({cut[k].Count} instances)";
                yield return new Piece(PieceKind.Instance, name,
                    new CEmitter(module, sources, stdlibRoot, cut[k], label, overflowChecks, optimized) { Internals = internals }.Text())
                {
                    Std = std,
                };
            }
        }
    }

    /// <summary>
    /// How much C a module's unit may hold before it is cut into parts, in IR statements
    /// (<see cref="Weight"/>). A C compiler takes one core per unit, and its time grows with the
    /// unit: a module of a quarter million statements took an optimized build ten minutes on one
    /// core while the others idled. Every function has external linkage and a prototype in the
    /// program's header, so a part needs nothing from its siblings; what each one makes static —
    /// literals, thunks — it makes for itself. Most modules stay far below, and keep one unit.
    /// </summary>
    public const int ModulePartBudget = 80_000;

    /// <summary>The IR statements of a function: its instructions, the jumps that end its blocks,
    /// and the declarations of its temporaries and locals — about the lines of C it becomes.</summary>
    private static int Weight(IrFunction function) =>
        function.Blocks.Sum(b => b.Insts.Count + 1) + function.Temps.Count + function.Locals.Count;

    /// <summary>
    /// The functions of one module's unit (in the order the IR has them), cut into consecutive
    /// parts of about equal weight once they outweigh <paramref name="budget"/>. Read off
    /// the IR alone, so the same program cuts the same on every machine, and the cache keys of
    /// the parts are as stable as the unit's was. Neighbours in the source stay neighbours: what
    /// calls what within a module is often close by, and the C compiler can inline within a part.
    /// </summary>
    private static List<List<int>> ModuleParts(IrModule module, List<int> functions, int budget)
    {
        var weights = functions.Select(i => (long)Weight(module.Functions[i])).ToList();
        var total = weights.Sum();
        if (total <= budget) return [functions];
        var count = (int)((total + budget - 1) / budget);
        var parts = new List<List<int>> { new() };
        long done = 0;
        for (var j = 0; j < functions.Count; j++)
        {
            // a new part begins where the parts so far hold their share; never an empty one
            if (parts[^1].Count > 0 && parts.Count < count && done * count >= total * parts.Count) parts.Add([]);
            parts[^1].Add(functions[j]);
            done += weights[j];
        }
        return parts;
    }

    /// <summary>The instances of one bucket, in name order, cut where the next one would take a
    /// part past <paramref name="budget"/>. An instance is never cut: its functions are one unit's
    /// to each other.</summary>
    private static List<HashSet<string>> InstanceParts(IEnumerable<string> bucket, IReadOnlyDictionary<string, long> weightOf, int budget)
    {
        var parts = new List<HashSet<string>> { new(StringComparer.Ordinal) };
        long held = 0;
        foreach (var name in bucket.Order(StringComparer.Ordinal))
        {
            var weight = weightOf[name];
            if (parts[^1].Count > 0 && held + weight > budget)
            {
                parts.Add(new(StringComparer.Ordinal));
                held = 0;
            }
            parts[^1].Add(name);
            held += weight;
        }
        return parts;
    }

    /// <summary>The instances whose code is the standard library's: every function of theirs that
    /// names a source names one of std's. An instance holding any code of the program or of a
    /// package stays the program's.</summary>
    private static HashSet<string> StdInstances(IrModule module, SourceManager sources, string? stdlibRoot)
    {
        var std = new HashSet<string>(StringComparer.Ordinal);
        var other = new HashSet<string>(StringComparer.Ordinal);
        foreach (var function in module.Functions)
        {
            if (InstanceOf(function.Name) is not { } instance || FirstFileId(function) is not { IsValid: true } file) continue;
            while (sources.OriginOf(file) is { At.File.IsValid: true } o) file = o.At.File;
            (InStdlib(sources, stdlibRoot, file) ? std : other).Add(instance);
        }
        std.ExceptWith(other);
        return std;
    }

    /// <summary>Whether a source is the standard library's: it lies under its root.</summary>
    private static bool InStdlib(SourceManager sources, string? stdlibRoot, FileId file)
    {
        if (stdlibRoot is null) return false;
        var root = Path.GetFullPath(stdlibRoot).TrimEnd('/', '\\');
        var path = sources.GetPath(file);
        var full = Path.IsPathRooted(path) ? Path.GetFullPath(path) : path;
        return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               || full.StartsWith(root + '/', StringComparison.Ordinal);
    }

    private static bool IsGlobals(IrFunction f) =>
        f.Name == "<globals>" || f.Name.StartsWith("<globals>.", StringComparison.Ordinal);

    private static int InstanceBucket(string name, int bucketCount)
    {
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(name))
            hash = (hash ^ b) * 16777619u;
        return (int)(hash % (uint)bucketCount);
    }

    /// <summary>
    /// The header of a library C links (<c>lyric build --lib</c>), <c>&lt;name&gt;.h</c>: the
    /// runtime's API (<c>runtime/include/lyric.h</c>, <paramref name="api"/>) as it is, then the
    /// <c>@Layout</c> types the exports name and the exports, as the checker wrote them.
    /// </summary>
    public static string Header(IrModule module, string name, string api)
    {
        var guard = "LYRIC_LIBRARY_" + new string([.. name.ToUpperInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')]) + "_H";
        var text = new StringBuilder();
        text.Append($"/* {name}.h: the Lyric library {name} as C calls it — written by lyric build --lib. */\n");
        text.Append($"#ifndef {guard}\n#define {guard}\n\n");
        text.Append(api.TrimEnd()).Append("\n\n");
        text.Append("#ifdef __cplusplus\nextern \"C\" {\n#endif\n");
        if (module.Header.Types.Length > 0)
        {
            text.Append("\n/* the types the exports name */\n");
            foreach (var type in module.Header.Types) text.Append(type).Append('\n');
        }
        if (module.Header.Declarations.Length > 0)
        {
            text.Append("\n/* the exports */\n");
            foreach (var declaration in module.Header.Declarations) text.Append("LYRIC_API ").Append(declaration).Append(";\n");
        }
        text.Append("\n#ifdef __cplusplus\n}\n#endif\n\n#endif\n");
        return text.ToString();
    }

    /// <summary>
    /// What a debugger shows the program's C as, a line each, tab-separated — beside the binary as
    /// <c>&lt;binary&gt;.lyric-names</c>: a function's C name and its Lyric name; <c>type</c>, a
    /// struct's C name and the type's Lyric name; <c>variant</c>, an enum's C name, a tag, the
    /// variant's name and whether it has a payload (its member is <c>as.v&lt;tag&gt;</c>);
    /// <c>global</c>, a global's C name and its Lyric name.
    /// </summary>
    public static IReadOnlyList<string> DebugNames(IrModule module, SourceManager sources)
    {
        var emitter = new CEmitter(module, sources, null, null, true, false);
        var lines = new List<string>();
        foreach (var function in module.Functions.DistinctBy(f => FunctionName(f.Name)))
            lines.Add($"{FunctionName(function.Name)}\t{function.Name}");
        for (var i = 0; i < module.Globals.Count; i++)
            lines.Add($"global\t{emitter._globalNames[i]}\t{(module.Globals[i].Module.Length > 0 ? $"{module.Globals[i].Module}.{module.Globals[i].Name}" : module.Globals[i].Name)}");
        for (var i = 0; i < module.Types.Count; i++)
        {
            var def = module.Types[i];
            if (emitter._variants.ContainsKey(i) || def.Name.StartsWith('<') || def.MethodSlots.Length > 0) continue;
            var c = emitter.StructName(new TypeId(i));
            lines.Add($"type\t{c}\t{(def.Module.Length > 0 ? $"{def.Module}.{def.Name}" : def.Name)}");
            for (var tag = 0; tag < def.Variants.Length; tag++)
            {
                var variant = module.Types[def.Variants[tag].Value];
                var own = variant.Name.StartsWith(def.Name + ".", StringComparison.Ordinal) ? variant.Name[(def.Name.Length + 1)..] : variant.Name;
                lines.Add($"variant\t{c}\t{tag}\t{own}\t{(variant.FieldTypes.Length > 1 ? 1 : 0)}");
            }
        }
        return lines;
    }

    /// <summary>All units as one text, for reading (<c>--emit c</c>) and for the goldens. The
    /// units are separate translation units and this text is not one: a struct two of them need
    /// is defined in both.</summary>
    public static string Join(IReadOnlyList<Unit> units) =>
        string.Concat(units.Select(u => u.Instance is null ? u.Text : $"\n/* ==== unit: {u.Instance} ==== */\n{u.Text}"));

    /// <summary>
    /// The cache unit a function belongs to: the generic instance whose body it is or
    /// lies in — <c>std.core.arrayOf&lt;int&gt;</c>; <c>std.core.Range&lt;int&gt;</c> for every
    /// method of that instance; the same for a lambda lifted out of one — or <c>null</c> for the
    /// module itself. Read off the IR name: an instance carries its arguments in angle brackets
    /// right behind an identifier, where a synthesized name (<c>&lt;lambda0&gt;</c>,
    /// <c>&lt;globals&gt;</c>) opens them behind a dot or at the start.
    /// </summary>
    public static string? InstanceOf(string irName)
    {
        for (var i = 1; i < irName.Length; i++)
        {
            if (irName[i] != '<' || !(char.IsAsciiLetterOrDigit(irName[i - 1]) || irName[i - 1] == '_')) continue;
            var depth = 0;
            for (var j = i; j < irName.Length; j++)
            {
                if (irName[j] == '<') depth++;
                else if (irName[j] == '>' && irName[j - 1] != '-' && --depth == 0) return irName[..(j + 1)];
            }
            return null;
        }
        return null;
    }

    // --- names and types -------------------------------------------------------------------------

    /// <summary>
    /// What a Lyric function is called in C: <c>lyr__&lt;module&gt;_&lt;name&gt;</c>. The two
    /// underscores are no name of the runtime's and of no name this emitter makes for its own
    /// (<c>lyr_ty_…</c>, <c>lyr_g_…</c>), so no program's module or function can take one of them:
    /// <c>main</c> of a module <c>run</c> is not the runtime's <c>lyr_run_main</c>.
    /// </summary>
    public static string FunctionName(string irName) => "lyr__" + Token(irName);

    /// <summary>
    /// A name as one C token that no other name gives: a dot is <c>_</c> and an underscore
    /// <c>_0</c>, so <c>a_b.c</c> and <c>a.b_c</c> stay two. What C cannot spell (a generic
    /// instance carries its arguments in the name) is <c>_</c> as well, and such a name ends in
    /// <c>_1</c> and a hash of the whole of it. In front of one of the digits these escapes use,
    /// a dot or such a character is <c>_2</c>, and the name is hashed: so <c>_0</c>, <c>_1</c> and
    /// <c>_2</c> mean one thing each, and the runtime's trace reads each back as one <c>_</c>.
    /// </summary>
    private static string Token(string irName)
    {
        var token = new StringBuilder(irName.Length);
        var hashed = false;
        for (var i = 0; i < irName.Length; i++)
        {
            var c = irName[i];
            if (char.IsAsciiLetterOrDigit(c)) token.Append(c);
            else if (c == '_') token.Append("_0");
            else
            {
                var digit = i + 1 < irName.Length && irName[i + 1] is '0' or '1' or '2';
                token.Append(digit ? "_2" : "_");
                hashed |= digit || c != '.';
            }
        }
        if (!hashed) return token.ToString();
        var hash = (uint)irName.Aggregate(2166136261u, (h, c) => (h ^ c) * 16777619u);
        return $"{token}_1{hash:x8}";
    }

    /// <summary>
    /// The C name of each local of <paramref name="function"/>, by its id: the Lyric name where C can
    /// carry it (<see cref="PlainInC"/>) and no other local of the function has it — every local
    /// is declared at the top of the C function, so two blocks' <c>x</c> would be one —, else
    /// <c>l&lt;id&gt;_&lt;name&gt;</c>. A debugger then shows the program's own names.
    /// </summary>
    private string[] LocalNamesOf(IrFunction function)
    {
        if (_localNames.TryGetValue(function, out var known)) return known;
        var counts = function.Locals.GroupBy(l => l.Name).ToDictionary(g => g.Key, g => g.Count());
        var names = new string[function.Locals.Count];
        foreach (var local in function.Locals)
            names[local.Id.Value] = PlainInC(local.Name) && counts[local.Name] == 1
                ? local.Name
                : $"l{local.Id.Value}_" + Identifier(local.Name);
        _localNames[function] = names;
        return names;
    }

    private string LocalName(IrFunction function, IrLocal local) => LocalNamesOf(function)[local.Id.Value];

    /// <summary>A local the lowering made, not the program: its name starts with a '$' no Lyric
    /// name can hold (<c>$match0</c>, <c>$each3</c>).</summary>
    private static bool IsSynthetic(IrLocal local) => local.Name.StartsWith('$');

    /// <summary>A local of the function being emitted.</summary>
    private string Local(LocalId local) => LocalNamesOf(_function)[local.Value];

    /// <summary>
    /// Names C keeps for itself, or that the emitted C and its headers write without a prefix: the
    /// keywords of C11 and C23, the lowercase macros of the standard headers and the ones a GNU
    /// mode predefines, and the functions the emitter calls bare. A Lyric name among them is
    /// mangled — a local <c>errno</c> or <c>fmod</c> would be the macro or hide the function.
    /// </summary>
    private static readonly HashSet<string> CTaken = new(StringComparer.Ordinal)
    {
        "auto", "break", "case", "char", "const", "continue", "default", "do", "double", "else", "enum", "extern",
        "float", "for", "goto", "if", "inline", "int", "long", "register", "restrict", "return", "short", "signed",
        "sizeof", "static", "struct", "switch", "typedef", "union", "unsigned", "void", "volatile", "while", "asm",
        "alignas", "alignof", "bool", "constexpr", "false", "nullptr", "static_assert", "thread_local", "true",
        "typeof", "typeof_unqual",
        "errno", "stdin", "stdout", "stderr", "assert", "offsetof", "complex", "imaginary", "noreturn", "unreachable",
        "setjmp", "va_arg", "va_start", "va_end", "va_copy", "linux", "unix", "i386",
        "fmod", "fmodf", "main",
    };

    /// <summary>
    /// Whether C can carry a Lyric name as it is: an ASCII identifier that is none of
    /// <see cref="CTaken"/>, not reserved to the implementation (a leading underscore, a name ending
    /// in <c>_t</c>), not a macro's form (capitals, digits and underscores only), and not in a form
    /// the emitter keeps for its own names — <c>lyr_</c>, <c>Lyr</c>, <c>LYR_</c>, a temp
    /// (<c>t3</c>, <c>t3_s</c>) or a mangled name (<c>f_…</c>, <c>l2_…</c>), so that a plain name and
    /// a mangled one never meet.
    /// </summary>
    private static bool PlainInC(string name) =>
        PlainShape().IsMatch(name)
        && !CTaken.Contains(name)
        && !name.EndsWith("_t", StringComparison.Ordinal)
        && !name.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '_')
        && !OwnShape().IsMatch(name);

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z][A-Za-z0-9_]*$")]
    private static partial System.Text.RegularExpressions.Regex PlainShape();

    [System.Text.RegularExpressions.GeneratedRegex("^(?:lyr_|Lyr|LYR_|f_|l[0-9]+_|t[0-9]+(?:_s)?$)")]
    private static partial System.Text.RegularExpressions.Regex OwnShape();

    private static string Temp(TempId temp) => $"t{temp.Value}";

    /// <summary><c>lyr_g_&lt;module&gt;_&lt;name&gt;</c>: a global by the module that declares it
    /// and its name there — not by its place in the table, which moves with every global another
    /// module gains.</summary>
    private string GlobalName(int index) => _globalNames[index];

    /// <summary>A token with its length in front, for a name made of several: the reader of
    /// <c>lyr_fn_ref12_app_main_Box_to_i64</c> knows where the type's name ends, so two different
    /// types cannot spell the same C name.</summary>
    private static string Sized(string token) => $"{token.Length}_{token}";

    /// <summary>
    /// What an entry of the type table is called in C, without a prefix: its module and its name
    /// there — <c>std_core_ParseError</c>; a generic instance with a hash of its arguments behind
    /// it. Not its number in the table: the table holds every type of the standard library, and a
    /// number made each new one there rename every type of every program.
    /// </summary>
    /// <remarks>
    /// What no module declares is named by what it is. A variant is its enum's, a tuple and the
    /// cell of a captured variable are what they hold (the lowering interns both by that), an
    /// environment is the function's its lambda stands in — the second lambda's there with a 2
    /// behind it. Those tokens begin with a digit, which no module's name does, so they stand
    /// apart from every declared type's.
    /// </remarks>
    private string TypeToken(int type) => _typeTokens[type] ??= NameType(type);

    private string NameType(int type)
    {
        var def = _module.Types[type];
        if (_variants.TryGetValue(type, out var of))
        {
            var owner = _module.Types[of.Enum].Name;
            var own = def.Name.StartsWith(owner + ".", StringComparison.Ordinal) ? def.Name[(owner.Length + 1)..] : def.Name;
            return Sized(TypeToken(of.Enum)) + "_" + Identifier(own);
        }
        if (def.Name == "<tuple>") return "0tup" + string.Concat(def.FieldTypes.Select(f => "_" + Mangle(f)));
        if (def.Name == "<cell>") return "0cell_" + Mangle(def.FieldTypes[0]);
        var token = def.Module.Length == 0 ? "0" + Token(def.Name) : Token($"{def.Module}.{def.Name}");
        // Entries of one name are told apart by their order among themselves — which only
        // another entry of that very name can move.
        return _twins[type] == 0 ? token : $"{token}_{_twins[type] + 1}";
    }

    public string CType(IrType type) => type switch
    {
        IrStructType s => StructName(s.Type),
        IrEnumType e => StructName(e.Type),
        IrRefType r => StructName(r.Type) + " *",
        IrArrayType => "LyrArr *",
        IrSliceType s => SliceName(s),
        IrInlineArrayType ia => InlineName(ia),
        IrFunctionType f => FnName(f),
        IrCoroutineType => "LyrCoro *",
        IrInterfaceType => "LyrIface",
        IrOptionalType o when IsNiche(o) || IsTagNiche(o) || IsAddressNiche(o) || IsCFnNiche(o) => CType(o.Inner),
        IrOptionalType o => OptionalName(o),
        IrScalarType { Kind: IrScalar.I8 } => "int8_t",
        IrScalarType { Kind: IrScalar.I16 } => "int16_t",
        IrScalarType { Kind: IrScalar.I32 } => "int32_t",
        IrScalarType { Kind: IrScalar.I64 } => "int64_t",
        IrScalarType { Kind: IrScalar.U8 } => "uint8_t",
        IrScalarType { Kind: IrScalar.U16 } => "uint16_t",
        IrScalarType { Kind: IrScalar.U32 } => "uint32_t",
        IrScalarType { Kind: IrScalar.U64 } => "uint64_t",
        IrScalarType { Kind: IrScalar.F32 } => "float",
        IrScalarType { Kind: IrScalar.F64 } => "double",
        IrScalarType { Kind: IrScalar.Char } => "uint32_t",
        IrScalarType { Kind: IrScalar.Bool } => "uint8_t",
        IrScalarType { Kind: IrScalar.String } => "LyrStr *",
        IrScalarType { Kind: IrScalar.Void } => "void",
        IrScalarType { Kind: IrScalar.CFn } => "void *",
        // A place is the address of the value where it lies.
        IrPlaceType p => CType(p.Value) + " *",
        _ => throw new InvalidOperationException($"the C emitter has no type for {type}; the gate let it through"),
    };

    /// <summary>A declaration, with the pointer star against the name as C is written.</summary>
    private string Declare(IrType type, string name)
    {
        var c = CType(type);
        return c.EndsWith('*') ? c + name : c + " " + name;
    }

    private static bool IsSigned(IrType type) =>
        type is IrScalarType { Kind: IrScalar.I8 or IrScalar.I16 or IrScalar.I32 or IrScalar.I64 };

    private static bool IsFloat(IrType type) => type is IrScalarType { Kind: IrScalar.F32 or IrScalar.F64 };

    private static bool IsInteger(IrType type) => type is IrScalarType
    {
        Kind: IrScalar.I8 or IrScalar.I16 or IrScalar.I32 or IrScalar.I64
        or IrScalar.U8 or IrScalar.U16 or IrScalar.U32 or IrScalar.U64
    };

    /// <summary>The unsigned twin of an integer type and its width, for the operations that
    /// compute in unsigned arithmetic (<c>lyr/numeric.h</c>).</summary>
    private static (string Unsigned, int Bits) Shape(IrType type) => type switch
    {
        IrScalarType { Kind: IrScalar.I8 or IrScalar.U8 } => ("uint8_t", 8),
        IrScalarType { Kind: IrScalar.I16 or IrScalar.U16 } => ("uint16_t", 16),
        IrScalarType { Kind: IrScalar.I32 or IrScalar.U32 } => ("uint32_t", 32),
        IrScalarType { Kind: IrScalar.I64 or IrScalar.U64 } => ("uint64_t", 64),
        _ => throw new InvalidOperationException($"{type} has no unsigned twin; the gate let it through"),
    };

    private static bool IsVoid(IrType type) => type is IrScalarType { Kind: IrScalar.Void };

    private static bool IsString(IrType type) => type is IrScalarType { Kind: IrScalar.String };

    /// <summary>
    /// An optional in the niche: around a reference — a class value, a string, a
    /// coroutine — the pointer itself says whether there is a value, and the optional costs
    /// nothing. Around an optional there is no niche left: <c>??Node</c> tells "absent" from
    /// "present and null", and needs its flag.
    /// </summary>
    private static bool IsNiche(IrType type) =>
        type is IrOptionalType { Inner: IrRefType or IrArrayType or IrCoroutineType or IrScalarType { Kind: IrScalar.String } };

    /// <summary>
    /// A type C holds by value as an aggregate: a struct, and an optional outside the niche.
    /// Locals, fields, parameters and results hold the value; the IR's temps of such a type are
    /// aliases into that storage, pointers in C, each with storage beside it for the values it
    /// makes fresh. One scheme for both, so a narrowed <c>?Point</c> is written in place like
    /// the struct it holds.
    /// </summary>
    // Lowering/HeldValues asks the same of a value it has to keep: change both together
    private static bool IsAggregate(IrType type) =>
        type is IrStructType or IrEnumType or IrInlineArrayType || (type is IrOptionalType && !IsNiche(type) && !IsCFnNiche(type));

    /// <summary>An optional of a C function pointer: one nullable pointer word (<c>NULL</c> when absent),
    /// matching C ABI in parameters, returns, and <c>@Layout(C)</c> struct fields without GC tracing.</summary>
    private static bool IsCFnNiche(IrType type) =>
        type is IrOptionalType { Inner: IrScalarType { Kind: IrScalar.CFn } };

    /// <summary>
    /// An optional of an enum: the enum itself, with a tag no variant has standing for
    /// "no value" (<c>LYR_ENUM_NONE</c>). No flag, no growth. Around that optional there is no
    /// niche left, as for a reference.
    /// </summary>
    private static bool IsTagNiche(IrType type) => type is IrOptionalType { Inner: IrEnumType };

    /// <summary>
    /// An optional of std.ffi's pointer or C string: the struct of the address itself, 0 for "no
    /// value" — C's null, which a <c>Ptr</c> never holds. No flag: a <c>?Ptr</c> is one word, as a
    /// field of a <c>@Layout(C)</c> struct and as C's argument.
    /// </summary>
    private bool IsAddressNiche(IrType type) =>
        type is IrOptionalType { Inner: IrStructType s } && _module.Types[s.Type.Value].IsAddress;

    /// <summary><c>lyr_opt_&lt;inner&gt;</c>: one C struct per optional type outside the niche,
    /// named after what it holds.</summary>
    private string OptionalName(IrOptionalType type) => "lyr_opt_" + Mangle(type.Inner);

    /// <summary><c>lyr_slice_&lt;element&gt;</c>: a view of <c>T[]</c>, a pointer into
    /// the elements and a length — two words, a value C passes and copies as one.</summary>
    private string SliceName(IrSliceType type) => "lyr_slice_" + Mangle(type.Element);

    /// <summary><c>lyr_inl&lt;N&gt;_&lt;element&gt;</c>: an inline array, a struct around a
    /// C array so that C copies it as a value.</summary>
    private string InlineName(IrInlineArrayType type) => $"lyr_inl{type.Length}_" + Mangle(type.Element);

    /// <summary><c>lyr_fn_&lt;signature&gt;</c>: a function value, a pointer to the code and
    /// the environment it runs in — two words, a value. The code takes the environment first,
    /// as <c>void *</c>; a function without one gets a thunk that drops it.</summary>
    private string FnName(IrFunctionType type) => "lyr_" + Mangle(type);

    /// <summary>The C type of the code pointer of a function value: the environment first, the
    /// caller's error slot last — whether the type throws or not. One code pointer per
    /// signature makes a value with a smaller set fit a type with a larger one as it is:
    /// nothing is wrapped, and code that cannot throw never writes the slot.</summary>
    private string CodePointer(IrFunctionType type, string name) =>
        $"{CType(type.Return)} (*{name})(void *{string.Concat(type.Parameters.Select(p => ", " + CType(p)))}, LyrErr **)";

    /// <summary>The name a function's code takes as a function value's target: itself when it
    /// takes an environment, its thunk otherwise (a free function, a lambda without captures).</summary>
    private string CodeOf(IrFunction target) =>
        TakesEnvironment(target) ? FunctionName(target.Name) : "lyr_thunk_" + Token(target.Name);

    /// <summary>Whether the function's parameter 0 is a closure's environment (the lowering
    /// names it so): then the C signature takes it as <c>void *</c> and the body casts.</summary>
    private static bool TakesEnvironment(IrFunction function) =>
        function.ParamCount > 0 && function.Locals[0].Name == "<env>";

    private string Mangle(IrType type) => type switch
    {
        IrScalarType { Kind: IrScalar.String } => "str",
        IrScalarType { Kind: IrScalar.CFn } => "cfn",
        IrScalarType s => s.Kind.ToString().ToLowerInvariant(),
        IrStructType s => "ty" + Sized(TypeToken(s.Type.Value)),
        IrEnumType e => "en" + Sized(TypeToken(e.Type.Value)),
        IrRefType r => "ref" + Sized(TypeToken(r.Type.Value)),
        IrArrayType a => "arr_" + Mangle(a.Element),
        IrSliceType s => "slice_" + Mangle(s.Element),
        IrInlineArrayType ia => $"inl{ia.Length}_" + Mangle(ia.Element),
        IrFunctionType f => "fn" + string.Concat(f.Parameters.Select(p => "_" + Mangle(p))) + "_to_" + Mangle(f.Return),
        IrCoroutineType c => "coro_" + Mangle(c.Yield) + "_to_" + Mangle(c.Result),
        IrInterfaceType i => "iface" + Sized(TypeToken(i.Type.Value)),
        IrOptionalType o => "opt_" + Mangle(o.Inner),
        IrPlaceType p => "place_" + Mangle(p.Value),
        _ => throw new InvalidOperationException($"the C emitter has no name for an optional of {type}; the gate let it through"),
    };

    /// <summary>The type as Lyric writes it, for a descriptor's name.</summary>
    private string Display(IrType type) => type switch
    {
        IrScalarType { Kind: IrScalar.String } => "string",
        IrScalarType { Kind: IrScalar.I64 } => "int",
        IrScalarType { Kind: IrScalar.U64 } => "uint",
        IrScalarType { Kind: IrScalar.F64 } => "float",
        IrScalarType { Kind: IrScalar.F32 } => "float32",
        IrScalarType { Kind: IrScalar.CFn } => "extern \"C\" fn",
        IrScalarType s => s.Kind.ToString().ToLowerInvariant(),
        IrStructType s => Qualified(_module.Types[s.Type.Value]),
        IrEnumType e => Qualified(_module.Types[e.Type.Value]),
        IrRefType r => Qualified(_module.Types[r.Type.Value]),
        IrArrayType a => Display(a.Element) + "[]",
        IrSliceType s => $"Slice<{Display(s.Element)}>",
        IrInlineArrayType ia => $"{Display(ia.Element)}[{ia.Length}]",
        IrFunctionType f => $"fn({string.Join(", ", f.Parameters.Select(Display))}) -> {Display(f.Return)}",
        IrCoroutineType c => IsVoid(c.Result) ? $"Coroutine<{Display(c.Yield)}>" : $"Coroutine<{Display(c.Yield)}, {Display(c.Result)}>",
        IrInterfaceType i => Qualified(_module.Types[i.Type.Value]),
        IrOptionalType o => "?" + Display(o.Inner),
        IrPlaceType p => "&" + Display(p.Value),
        _ => type.ToString() ?? "?",
    };

    private static string Qualified(IrTypeDef def) => def.Module.Length > 0 ? $"{def.Module}.{def.Name}" : def.Name;

    /// <summary><c>lyr_ty_&lt;module&gt;_&lt;Name&gt;</c> (<see cref="TypeToken"/>): what a
    /// debugger shows, and the same in every program that uses the type.</summary>
    private string StructName(TypeId id) => "lyr_ty_" + TypeToken(id.Value);

    private static string Identifier(string name) =>
        new string(name.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());

    /// <summary>A field's C name: its Lyric name where C can carry it (<see cref="PlainInC"/>) — and
    /// not <c>header</c>, which a class's struct holds beside its fields —, else <c>f_&lt;name&gt;</c>.</summary>
    private static string FieldName(string name) => PlainInC(name) && name != "header" ? name : "f_" + Identifier(name);

    private string Field(TypeId type, FieldId field) => FieldName(_module.Types[type.Value].FieldNames[field.Value]);

    private IrType TypeOf(TempId temp) => _function.Temps[temp.Value].Type;

    /// <summary>A zero of the type, for the declarations: every C local starts defined.</summary>
    private static string Zero(IrType type) => type switch
    {
        IrScalarType { Kind: IrScalar.String or IrScalar.CFn } => "NULL",
        IrRefType or IrArrayType or IrCoroutineType or IrPlaceType => "NULL",
        _ when IsNiche(type) || IsCFnNiche(type) => "NULL",
        _ when IsAggregate(type) => "{0}",
        IrSliceType or IrFunctionType or IrInterfaceType => "{0}",
        _ => "0",
    };

    // --- layout ----------------------------------------------------------------------------------

    /// <summary>
    /// The size and alignment C gives a type on every Tier 1 target (all LP64 or LLP64 with
    /// natural alignment: a scalar aligns to its size, a pointer is eight bytes). The emitter
    /// needs the numbers for one thing, the reference bitmap of a descriptor, and it does
    /// not trust them: every class carries a <c>_Static_assert</c> on its size and on each
    /// field offset, so a target that lays a type out differently fails to compile instead of
    /// handing the collector a wrong map.
    /// </summary>
    private (int Size, int Align) LayoutOf(IrType type) => type switch
    {
        IrScalarType { Kind: IrScalar.I8 or IrScalar.U8 or IrScalar.Bool } => (1, 1),
        IrScalarType { Kind: IrScalar.I16 or IrScalar.U16 } => (2, 2),
        IrScalarType { Kind: IrScalar.I32 or IrScalar.U32 or IrScalar.F32 or IrScalar.Char } => (4, 4),
        IrScalarType { Kind: IrScalar.I64 or IrScalar.U64 or IrScalar.F64 or IrScalar.String or IrScalar.CFn } => (8, 8),
        IrRefType or IrArrayType or IrCoroutineType => (8, 8),
        IrSliceType or IrFunctionType or IrInterfaceType => (16, 8),
        IrInlineArrayType ia => (LayoutOf(ia.Element).Size * ia.Length, LayoutOf(ia.Element).Align),
        IrOptionalType o when IsNiche(o) || IsCFnNiche(o) => (8, 8),
        IrOptionalType o when IsTagNiche(o) || IsAddressNiche(o) => LayoutOf(o.Inner),
        IrOptionalType o => OptionalLayout(o),
        IrStructType s => Fields(_module.Types[s.Type.Value], 0).Total,
        IrEnumType e => EnumLayout(_module.Types[e.Type.Value]).Total,
        _ => throw new InvalidOperationException($"the C emitter has no layout for {type}; the gate let it through"),
    };

    /// <summary>The fields of a type laid out from <paramref name="start"/> (8 for a class, past
    /// its header): the offset of each, and the size and alignment of the whole.</summary>
    private (int[] Offsets, (int Size, int Align) Total) Fields(IrTypeDef def, int start)
    {
        if (!def.IsPacked && !def.IsUnion && def.Alignment == 0) return Fields(def.FieldTypes, start);
        var offsets = new int[def.FieldTypes.Length];
        var (at, align) = (start, Math.Max(def.Alignment, start > 0 ? 8 : 1));
        if (def.IsUnion)
        {
            foreach (var field in def.FieldTypes)
            {
                var (size, fieldAlign) = LayoutOf(field);
                at = Math.Max(at, size);
                align = Math.Max(align, fieldAlign);
            }
            return (offsets, ((at + align - 1) / align * align, align));
        }
        for (var i = 0; i < offsets.Length; i++)
        {
            var (size, fieldAlign) = LayoutOf(def.FieldTypes[i]);
            if (def.IsPacked) fieldAlign = 1;
            at = (at + fieldAlign - 1) / fieldAlign * fieldAlign;
            offsets[i] = at;
            at += size;
            align = Math.Max(align, fieldAlign);
        }
        // the unused byte of an empty struct
        if (offsets.Length == 0 && start == 0) at = 1;
        return (offsets, ((at + align - 1) / align * align, align));
    }

    private (int[] Offsets, (int Size, int Align) Total) Fields(IReadOnlyList<IrType> types, int start)
    {
        var offsets = new int[types.Count];
        if (types.Count == 0 && start == 0) return (offsets, (1, 1)); // the unused byte of an empty struct
        var (at, align) = (start, start > 0 ? 8 : 1);
        for (var i = 0; i < types.Count; i++)
        {
            var (size, fieldAlign) = LayoutOf(types[i]);
            at = (at + fieldAlign - 1) / fieldAlign * fieldAlign;
            offsets[i] = at;
            at += size;
            align = Math.Max(align, fieldAlign);
        }
        return (offsets, ((at + align - 1) / align * align, align));
    }

    /// <summary>The payload of a variant: its fields without slot 0, which the IR keeps for the
    /// tag and C keeps in the enum.</summary>
    private static IrType[] Payload(IrTypeDef variant) => variant.FieldTypes.Skip(1).ToArray();

    /// <summary>
    /// An enum: the tag, four bytes, then the union of the variants' payloads, aligned
    /// as the widest of them asks. An enum whose variants carry nothing is the tag alone. Where a
    /// payload holds a reference the union starts at a word, and the tag is declared a word wide:
    /// the size and the offsets are the same.
    /// </summary>
    private ((int Size, int Align) Total, int UnionOffset) EnumLayout(IrTypeDef def)
    {
        var (size, align) = (0, 1);
        foreach (var variant in def.Variants)
        {
            var payload = Payload(_module.Types[variant.Value]);
            if (payload.Length == 0) continue;
            var (s, a) = Fields(payload, 0).Total;
            (size, align) = (Math.Max(size, s), Math.Max(align, a));
        }
        if (size == 0) return ((4, 4), 4);
        var outer = Math.Max(4, align);
        var offset = (4 + align - 1) / align * align;
        return (((offset + size + outer - 1) / outer * outer, outer), offset);
    }

    /// <summary>An optional outside the niche: the value, then the flag, one byte; padded to the
    /// value's alignment.</summary>
    private (int Size, int Align) OptionalLayout(IrOptionalType type)
    {
        var (size, align) = LayoutOf(type.Inner);
        align = Math.Max(align, 1);
        return ((size + 1 + align - 1) / align * align, align);
    }

    /// <summary>A reference: one pointer-sized word the collector follows — a coroutine's among
    /// them, whose object keeps its stack and its environment. An optional in the niche is one,
    /// null when absent.</summary>
    private static bool IsReference(IrType type) =>
        type is IrRefType or IrArrayType or IrCoroutineType or IrScalarType { Kind: IrScalar.String } || IsNiche(type);

    /// <summary>
    /// The pointer-sized words of an object that are references, as word indices: a reference
    /// field's own word, and through a struct or an optional held by value the words of what it
    /// holds. An absent optional is all zero, so its words are null and harmless.
    ///
    /// <para>AN ENUM HAS NO SUCH WORDS TO NAME. A word of its union is a reference under one
    /// tag and a number under another, and a bitmap has one bit for it. Where an enum that holds
    /// references lies in an object, <paramref name="ambiguous"/> is set and the descriptor says
    /// so (<c>LYR_DESC_CONSERVATIVE</c>): the bitmap is not the whole truth, and a collector
    /// scans the object as it scans a stack. Nothing moves, so that is sound.</para>
    /// </summary>
    private void ReferenceWords(IrTypeDef def, int start, List<int> words, ref bool ambiguous)
    {
        var offsets = Fields(def, start).Offsets;
        for (var i = 0; i < def.FieldTypes.Length; i++)
            ReferenceWords(def.FieldTypes[i], offsets[i], words, ref ambiguous);
    }

    private void ReferenceWords(IrType type, int offset, List<int> words, ref bool ambiguous)
    {
        if (IsReference(type)) words.Add(offset / 8);
        else if (type is IrSliceType) words.Add(offset / 8); // the pointer, first word; an interior one
        else if (type is IrFunctionType) words.Add(offset / 8 + 1); // the environment, second word
        else if (type is IrInterfaceType) words.Add(offset / 8); // the data word; the table is static
        else if (type is IrInlineArrayType inline)
            for (var i = 0; i < inline.Length; i++)
                ReferenceWords(inline.Element, offset + i * LayoutOf(inline.Element).Size, words, ref ambiguous);
        else if (type is IrStructType inner) ReferenceWords(_module.Types[inner.Type.Value], offset, words, ref ambiguous);
        else if (type is IrEnumType) ambiguous |= _module.HoldsReferences(type);
        else if (type is IrOptionalType optional) ReferenceWords(optional.Inner, offset, words, ref ambiguous);
    }

    /// <summary>
    /// The module globals as the collector's roots: the address of every reference
    /// word — a reference global's own, and through a struct, a view, a closure or an interface the
    /// words <see cref="ReferenceWords(IrType, int, List{int}, ref bool)"/> names —, and the globals
    /// holding an enum with references, whose words are references only under some tags: those are
    /// registered whole, to be read conservatively.
    /// </summary>
    private (List<string> Words, List<string> Whole) GlobalRoots()
    {
        var words = new List<string>();
        var whole = new List<string>();
        for (var i = 0; i < _module.Globals.Count; i++)
        {
            var found = new List<int>();
            var ambiguous = false;
            ReferenceWords(_module.Globals[i].Type, 0, found, ref ambiguous);
            var name = GlobalName(i);
            if (ambiguous) whole.Add(name);
            foreach (var word in found.Distinct().Order())
                words.Add(word == 0 ? $"(void **)&{name}" : $"(void **)((char *)&{name} + {word * 8})");
        }
        return (words, whole);
    }

    private string DescriptorName(TypeId id) => "lyr_desc_ty_" + TypeToken(id.Value);

    /// <summary>The descriptor of <c>T[]</c>, one per element type.</summary>
    private string ArrayDescriptor(IrType element) => "lyr_desc_arr_" + Mangle(element);

    /// <summary>The elements of an array or a view temp, typed: <c>LYR_ARR_DATA(t, T)[i]</c>, or
    /// the view's pointer.</summary>
    private string Elements(TempId array, IrType element) => TypeOf(array) switch
    {
        IrSliceType => $"{Temp(array)}.ptr",
        IrInlineArrayType => $"{Temp(array)}->v", // the temp aliases the value's storage
        IrScalarType { Kind: IrScalar.String } => $"(uint8_t *){Temp(array)}->bytes", // a string's bytes
        _ => $"LYR_ARR_DATA({Temp(array)}, {CType(element)})",
    };

    /// <summary>The length of an array an access names, from the temp that holds it where the lowering
    /// read it once before the loop.</summary>
    private string Length(TempId array, TempId? held) => held is { } temp ? Temp(temp) : Length(array);

    /// <summary>The length of an array, a view or an inline array temp.</summary>
    private string Length(TempId array) => TypeOf(array) switch
    {
        IrSliceType => $"{Temp(array)}.len",
        IrInlineArrayType ia => $"INT64_C({ia.Length})",
        _ => $"{Temp(array)}->len",
    };

    /// <summary>The storage beside a struct-typed temp, for the values it makes fresh.</summary>
    private string Storage(TempId temp) => _storageNames.Length > temp.Value && _storageNames[temp.Value] is { } name
        ? name : $"t{temp.Value}_s";

    // --- the unit --------------------------------------------------------------------------------

    private IEnumerable<IrFunction> Scope() => _scope.Select(i => _module.Functions[i]);

    private IEnumerable<IrOp> ScopeOps() => Scope().SelectMany(f => f.Blocks).SelectMany(b => b.Insts);

    private IEnumerable<IrOp> AllOps() => _module.Functions.SelectMany(f => f.Blocks).SelectMany(b => b.Insts);

    private static FileId? FirstFileId(IrFunction function)
    {
        foreach (var block in function.Blocks)
        {
            foreach (var inst in block.Insts)
                if (inst.Span != default && inst.Span.File.IsValid)
                    return inst.Span.File;
            if (block.Terminator is { } t && t.Span != default && t.Span.File.IsValid)
                return t.Span.File;
        }
        return null;
    }

    private string ModuleUnitName(FileId file)
    {
        var p = SourcePath(file).Replace('\\', '/');
        if (p.StartsWith("stdlib5/", StringComparison.Ordinal))
            p = p["stdlib5/".Length..];
        else if (p.LastIndexOf("/src/", StringComparison.Ordinal) is >= 0 and var src)
            p = p[(src + 5)..];
        else if (p.StartsWith("src/", StringComparison.Ordinal))
            p = p[4..];
        if (p.EndsWith(".lyr", StringComparison.OrdinalIgnoreCase))
            p = p[..^4];
        return p.Length > 0 ? p : "module";
    }

    private void AppendForeignImports(IEnumerable<IrImport> foreign)
    {
        var list = foreign.ToList();
        foreach (var import in list)
        {
            var parameters = import.ParamTypes.Length == 0 ? "void"
                : string.Join(", ", import.ParamTypes.Select((t, i) => CAbiType(t, import.CParams?[i])))
                  + (import.CVariadic ? ", ..." : "");
            var symbol = import.Name[2..];
            _out.AppendLine($"extern {CAbiType(import.ReturnType, import.CReturn)} {ForeignName(symbol)}({parameters}) "
                + $"__asm__(LYR_C_SYMBOL(\"{symbol}\"));");
        }
        if (list.Count > 0) _out.AppendLine();
    }

    private void AppendScopeHelpers(StringBuilder dst)
    {
        // A function used as a value without an environment gets a thunk that takes and drops
        // one, so every function value is called the same way — and takes the error slot,
        // forwarded where the function throws. Static, in every unit that makes the value:
        // two thunks of one function are two spellings of the same call.
        var thunked = ScopeOps()
            .OfType<MakeClosure>().Where(m => m.Environment is null).Select(m => m.Target.Value).Distinct().Order().ToList();
        if (thunked.Count > 0)
        {
            if (dst.Length > 0) dst.AppendLine();
            dst.AppendLine("/* thunks: a function as a value, without an environment */");
            foreach (var index in thunked)
            {
                var target = _module.Functions[index];
                var parameters = target.Locals.Take(target.ParamCount).ToList();
                var signature = string.Concat(parameters.Select(p => ", " + Declare(p.Type, LocalName(target, p))));
                var arguments = parameters.Select(p => LocalName(target, p)).Concat(target.Throws ? ["lyr_err"] : []);
                var call = $"{FunctionName(target.Name)}({string.Join(", ", arguments)})";
                dst.AppendLine($"static {CType(target.ReturnType)} {CodeOf(target)}(void *lyr_env{signature}, LyrErr **lyr_err) {{ (void)lyr_env; "
                    + (target.Throws ? "" : "(void)lyr_err; ")
                    + (IsVoid(target.ReturnType) ? $"{call}; }}" : $"return {call}; }}"));
            }
        }

        // A function C calls gets a trampoline, static in every unit that takes its address.
        var callbacks = ScopeOps().OfType<CCallback>().DistinctBy(c => c.Function.Value).OrderBy(c => c.Function.Value).ToList();
        if (callbacks.Count > 0)
        {
            if (dst.Length > 0) dst.AppendLine();
            dst.AppendLine("/* trampolines: a Lyric function as C calls it */");
            foreach (var callback in callbacks) dst.AppendLine(Trampoline(callback));
        }
        var closures = ScopeOps().OfType<CClosureCallback>().DistinctBy(ClosureTrampolineName).ToList();
        if (closures.Count > 0)
        {
            if (dst.Length > 0) dst.AppendLine();
            dst.AppendLine("/* trampolines: a Lyric closure as C calls it, found through its userdata */");
            foreach (var callback in closures) dst.AppendLine(ClosureTrampoline(callback));
        }

        // A coroutine starts from an environment — the arguments it was called with and the
        // place its body leaves the result, on the heap, where the coroutine keeps it alive — and
        // runs a C body around the IR one: the call, then the result or the error left on the
        // coroutine for the pull that ran into the end. Static, in every unit that makes
        // one, as the thunks are.
        var started = ScopeOps().OfType<MakeCoroutine>().DistinctBy(m => m.Body.Value).OrderBy(m => m.Body.Value).ToList();
        if (started.Count > 0)
        {
            if (dst.Length > 0) dst.AppendLine();
            dst.AppendLine("/* coroutines: the environment a body starts from, and the body as the runtime runs it */");
            foreach (var type in started.Select(m => m.Type).DistinctBy(t => Mangle(t)))
                dst.AppendLine($"static const LyrDesc {CoroutineDesc(type)} = {{ 0, LYR_DESC_CORO, 0, 0, NULL, \"{Display(type).Replace("\\", "\\\\").Replace("\"", "\\\"")}\", NULL }};");
            foreach (var made in started) dst.Append(CoroutineBody(made.Body.Value, made.Type));
        }
    }

    private void AppendGlobalDefinitions()
    {
        if (_module.Globals.Count == 0) return;
        _out.AppendLine("/* module-level bindings */");
        for (var i = 0; i < _module.Globals.Count; i++)
            _out.AppendLine($"{Declare(_module.Globals[i].Type, GlobalName(i))} = {Zero(_module.Globals[i].Type)};");
        _out.AppendLine();
        var (words, _) = GlobalRoots();
        if (words.Count > 0)
        {
            _out.AppendLine("/* the globals' reference words, the collector's roots */");
            _out.AppendLine("static void **const lyr_global_refs[] = {");
            foreach (var word in words) _out.AppendLine($"    {word},");
            _out.AppendLine("};");
            _out.AppendLine();
        }
    }

    private void AppendConstants()
    {
        if (_constants.Length > 0)
            _out.AppendLine(_data > 0 ? "/* string literals, comptime data */" : "/* string literals */").Append(_constants).AppendLine();
    }

    private string HeaderUnitText()
    {
        _out.AppendLine("/* Generated by lyric5 from the IR of this module. Do not edit: the source is the .lyr. */");
        _out.AppendLine("#ifndef LYR_PROG_H");
        _out.AppendLine("#define LYR_PROG_H");
        _out.AppendLine();
        _out.AppendLine("#include \"lyr/lyr.h\"");
        _out.AppendLine("#include <stdint.h>");
        _out.AppendLine("#include <math.h>");
        _out.AppendLine();

        Structs(programTypes: true, defineData: false);
        AppendForeignImports(_module.Imports.Where(i => Intrinsics.IsForeign(i.Name)));

        if (_module.Globals.Count > 0)
        {
            _out.AppendLine("/* module-level bindings */");
            for (var i = 0; i < _module.Globals.Count; i++)
                _out.AppendLine($"extern {Declare(_module.Globals[i].Type, GlobalName(i))};");
            _out.AppendLine();
        }

        if (_module.Impls.Count > 0)
        {
            _out.AppendLine("/* interface tables */");
            foreach (var row in _module.Impls)
                _out.AppendLine($"extern const {VtType(row.Interface.Value)} {VtName(row.Type.Value, row.Interface.Value)};");
            foreach (var group in _module.Impls.GroupBy(r => r.Type.Value).OrderBy(g => g.Key))
                _out.AppendLine($"extern const LyrItable {ItableName(group.Key)}[];");
            _out.AppendLine();
        }

        // No prototypes: each unit declares the functions its own text names (WithNamedPrototypes), so
        // a function whose signature changes changes the units that name it and not the header
        // every unit reads.
        if (ErrorsEndTheProgram() || _module.Exports.Any(e => e.Throws))
        {
            _out.AppendLine();
            _out.Append(ReportAdapters(define: false));
        }

        _out.AppendLine();
        _out.AppendLine("#endif");
        return _out.ToString();
    }

    private string ModuleUnitText(string headerInclude)
    {
        _out.AppendLine("/* Generated by lyric5 from the IR of this module. Do not edit: the source is the .lyr. */");
        _out.AppendLine($"#include \"{headerInclude}\"");
        _out.AppendLine();
        var prototypesAt = _out.Length;

        AppendInternalPrototypes();
        var helpers = new StringBuilder();
        AppendScopeHelpers(helpers);
        var body = new StringBuilder();
        foreach (var function in Scope()) body.Append(Function(function));

        AppendConstants();
        if (helpers.Length > 0) _out.Append(helpers).AppendLine();
        _out.Append(body);
        return WithNamedPrototypes(prototypesAt);
    }

    private string EntryUnitText(string headerInclude)
    {
        _out.AppendLine("/* Generated by lyric5 from the IR of this module. Do not edit: the source is the .lyr. */");
        _out.AppendLine($"#include \"{headerInclude}\"");
        _out.AppendLine();
        var prototypesAt = _out.Length;

        var (indices, _, elements) = CollectTypes(programTypes: true);
        var boxed = Boxed(programTypes: true).ToList();
        if (indices.Any(i => _module.Types[i].IsInterface || _module.Types[i].IsClass) || elements.Count > 0 || boxed.Count > 0)
        {
            _out.AppendLine("/* runtime type identities and descriptors */");
            foreach (var i in indices)
                if (_module.Types[i].IsInterface)
                    _out.AppendLine($"const char {IfaceId(i)}[] = \"{Qualified(_module.Types[i]).Replace("\\", "\\\\").Replace("\"", "\\\"")}\";");
            foreach (var i in indices)
                if (_module.Types[i].IsClass)
                    EmitClassDescriptorDef(new TypeId(i), _module.Types[i]);
            foreach (var element in elements)
                EmitArrayDescriptorDef(element);
            foreach (var type in boxed)
                EmitBoxDescriptorDef(type);
            _out.AppendLine();
        }

        AppendGlobalDefinitions();

        if (_module.Impls.Count > 0)
        {
            _out.AppendLine("/* interface tables: the descriptor, then the implementation of every slot */");
            foreach (var row in _module.Impls) _out.Append(Table(row));
            foreach (var group in _module.Impls.GroupBy(r => r.Type.Value).OrderBy(g => g.Key))
                _out.AppendLine($"const LyrItable {ItableName(group.Key)}[] = {{ "
                    + string.Join(", ", group.Select(r => $"{{ {IfaceId(r.Interface.Value)}, &{VtName(r.Type.Value, r.Interface.Value)} }}"))
                    + " , { NULL, NULL } };");
            _out.AppendLine();
        }

        if (ErrorsEndTheProgram() || _module.Exports.Any(e => e.Throws))
            _out.Append(ReportAdapters(define: true)).AppendLine();

        AppendInternalPrototypes();
        var helpers = new StringBuilder();
        AppendScopeHelpers(helpers);
        var body = new StringBuilder();
        foreach (var function in Scope()) body.Append(Function(function));
        if (_module.EntryFunction is { } entry) body.Append(Entry(_module.Functions[entry.Value]));
        body.Append(Exports());

        AppendConstants();
        if (helpers.Length > 0) _out.Append(helpers).AppendLine();
        _out.Append(body);
        return WithNamedPrototypes(prototypesAt);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IrModule, Dictionary<string, int>> FunctionsByCName = new();

    /// <summary>The text written so far with, at <paramref name="at"/>, a prototype of each function it names and no
    /// other prototype of this unit gives: the header has none, so the unit declares what it reaches. A function is
    /// named by its C name wherever it appears — a call, an address, a table slot — so the names in the text are the
    /// whole answer, and every prototype comes from <see cref="Signature"/>, the one place that also writes the
    /// definition. The text is read where it stands and copied once, into the string that is returned.</summary>
    private string WithNamedPrototypes(int at)
    {
        var index = FunctionsByCName.GetValue(_module, module =>
        {
            var byName = new Dictionary<string, int>(module.Functions.Count, StringComparer.Ordinal);
            for (var i = 0; i < module.Functions.Count; i++) byName[FunctionName(module.Functions[i].Name)] = i;
            return byName;
        });
        var named = new SortedSet<string>(StringComparer.Ordinal);
        const string Prefix = "lyr__";
        var word = new StringBuilder();
        var matched = 0;
        var inWord = false;
        void Take()
        {
            if (index.TryGetValue(word.ToString(), out var function) && !IsInternal(_module.Functions[function])) named.Add(word.ToString());
        }
        // a name may lie across two chunks of the builder: the scan keeps its state from one to the next
        foreach (var chunk in _out.GetChunks())
            foreach (var c in chunk.Span)
            {
                if (inWord)
                {
                    if (char.IsAsciiLetterOrDigit(c) || c == '_') { word.Append(c); continue; }
                    Take();
                    inWord = false;
                    matched = 0;
                }
                if (c == Prefix[matched])
                {
                    if (++matched == Prefix.Length)
                    {
                        inWord = true;
                        word.Clear().Append(Prefix);
                    }
                }
                else matched = c == Prefix[0] ? 1 : 0;
            }
        if (inWord) Take();

        var block = "";
        if (named.Count > 0)
        {
            var text = new StringBuilder("/* prototypes of the functions this unit names */\n");
            foreach (var name in named) text.Append(Signature(_module.Functions[index[name]])).Append(";\n");
            block = text.Append('\n').ToString();
        }
        var length = _out.Length;
        return string.Create(length + block.Length, (_out, block, at), static (span, state) =>
        {
            var (builder, prototypes, position) = state;
            builder.CopyTo(0, span[..position], position);
            prototypes.CopyTo(span[position..]);
            builder.CopyTo(position, span[(position + prototypes.Length)..], builder.Length - position);
        });
    }

    /// <summary>The prototypes of this unit's internal functions: the header has none, they are
    /// the unit's own.</summary>
    private void AppendInternalPrototypes()
    {
        var own = Scope().Where(IsInternal).ToList();
        if (own.Count == 0) return;
        _out.AppendLine("/* prototypes of the functions no other unit names */");
        foreach (var function in own) _out.Append(Signature(function)).AppendLine(";");
        _out.AppendLine();
    }

    private string Text()
    {
        _out.AppendLine("/* Generated by lyric5 from the IR of this module. Do not edit: the source is the .lyr. */");
        if (_instance is { } instance)
            _out.AppendLine($"/* The unit of the generic instance '{instance}': its functions, the types they reach, and nothing else. */");
        _out.AppendLine("#include \"lyr/lyr.h\"");
        _out.AppendLine("#include <stdint.h>");
        _out.AppendLine("#include <math.h>");
        _out.AppendLine();

        Structs(programTypes: _main, defineData: _main);

        // The C functions the program declares (extern "C"): a prototype each, in the
        // platform's C ABI, under a name of the program's own bound to the C symbol by an asm
        // label — so it never meets the prototype a system header gives the same function; the
        // linker finds the symbol in the native part or a library. They follow the types, which a
        // struct by value names; an instance's unit declares the ones it calls.
        var called = _main ? null : ScopeOps().OfType<CallImport>().Select(c => c.Target.Value).ToHashSet();
        AppendForeignImports(_module.Imports.Where((i, n) => Intrinsics.IsForeign(i.Name) && (called is null || called.Contains(n))));

        // The module's globals: variables of the module's unit, filled by the initializer
        // before the entry runs; an instance's unit declares the ones it touches. They are roots of
        // the collector: the table of their reference words follows them.
        if (_main && _module.Globals.Count > 0)
        {
            AppendGlobalDefinitions();
        }
        else if (!_main)
        {
            var touched = ScopeOps().Select(op => op switch
            {
                LoadGlobal l => l.Global.Value,
                StoreGlobal s => s.Global.Value,
                AddrGlobal a => a.Global.Value,
                _ => -1,
            }).Where(i => i >= 0).Distinct().Order().ToList();
            if (touched.Count > 0)
            {
                _out.AppendLine("/* module-level bindings, defined by the module's unit */");
                foreach (var i in touched) _out.AppendLine($"extern {Declare(_module.Globals[i].Type, GlobalName(i))};");
                _out.AppendLine();
            }
        }

        // The module's unit declares every function; an instance's unit its own and the ones
        // they name, wherever those are defined — every function has external linkage, so a
        // unit may call across.
        var declared = _main ? Enumerable.Range(0, _module.Functions.Count).Where(i => !IsInternal(_module.Functions[i]) || _scope.Contains(i))
            : _scope.Concat(ScopeOps().Select(op => op switch
            {
                Call c => c.Target.Value,
                MakeClosure m => m.Target.Value,
                MakeCoroutine mc => mc.Body.Value,
                CCallback cb => cb.Function.Value,
                _ => -1,
            }).Where(i => i >= 0)).Distinct().Order();
        var prototypes = new StringBuilder();
        prototypes.AppendLine("/* prototypes */");
        foreach (var index in declared) prototypes.Append(Signature(_module.Functions[index])).AppendLine(";");
        AppendScopeHelpers(prototypes);

        // The interface tables: one per (type, interface) row, defined in the module's
        // unit with the thunks they point at, declared in an instance's unit that lifts a value.
        var tables = new StringBuilder();
        if (_main && _module.Impls.Count > 0)
        {
            tables.AppendLine("/* interface tables: the descriptor, then the implementation of every slot */");
            foreach (var row in _module.Impls) tables.Append(Table(row));
            // The conformance lists: per concrete type its rows — the interface's
            // identity and the table — NULL-terminated, where the type's descriptor points.
            foreach (var group in _module.Impls.GroupBy(r => r.Type.Value).OrderBy(g => g.Key))
                tables.AppendLine($"const LyrItable {ItableName(group.Key)}[] = {{ "
                    + string.Join(", ", group.Select(r => $"{{ {IfaceId(r.Interface.Value)}, &{VtName(r.Type.Value, r.Interface.Value)} }}"))
                    + " , { NULL, NULL } };");
        }
        else if (!_main)
        {
            var lifted = ScopeOps().OfType<MakeInterface>().Select(m => (Concrete: m.Concrete.Value, Interface: m.Interface.Value)).Distinct().Order().ToList();
            if (lifted.Count > 0)
            {
                tables.AppendLine("/* interface tables, defined by the module's unit */");
                foreach (var (concrete, iface) in lifted) tables.AppendLine($"extern const {VtType(iface)} {VtName(concrete, iface)};");
            }
        }

        // The members of Error the runtime reports through: defined by the module's
        // unit wherever an error can end the program or an export keeps one for C, declared by an
        // instance's unit that panics.
        var adapters = _main ? (ErrorsEndTheProgram() || _module.Exports.Any(e => e.Throws) ? ReportAdapters(define: true) : "")
            : ErrorsEndTheProgram() && Scope().Any(f => f.Blocks.Any(b => b.Terminator is PanicError)) ? ReportAdapters(define: false) : "";

        var body = new StringBuilder();
        foreach (var function in Scope()) body.Append(Function(function));
        if (_main && _module.EntryFunction is { } entry) body.Append(Entry(_module.Functions[entry.Value]));
        if (_main) body.Append(Exports());

        AppendConstants();
        _out.Append(prototypes).AppendLine();
        if (tables.Length > 0) _out.Append(tables).AppendLine();
        if (adapters.Length > 0) _out.Append(adapters).AppendLine();
        _out.Append(body);
        return _out.ToString();
    }

    private (List<int> Indices, List<IrType> Used, List<IrType> Elements) CollectTypes(bool programTypes)
    {
        var reachable = programTypes ? ReachedByProgram() : Reachable();
        var indices = Enumerable.Range(0, _module.Types.Count)
            .Where(i => (_module.Types[i].IsStruct || _module.Types[i].IsClass || _module.Types[i].IsEnum || _module.Types[i].IsInterface)
                        && reachable.Contains(i)).ToList();
        var functions = (programTypes ? _module.Functions : Scope()).ToList();
        var named = functions
            .SelectMany(f => f.Locals.Select(l => l.Type).Concat(f.Temps.Select(t => t.Type)).Append(f.ReturnType))
            // and what a 'sizeof' names, which no local or temp may hold
            .Concat(functions.SelectMany(f => f.Blocks).SelectMany(b => b.Insts).OfType<SizeOf>().Select(s => s.Type))
            .Concat(indices.SelectMany(i => _module.Types[i].FieldTypes))
            .ToList();
        var used = named.Select(t => t is IrPlaceType p ? p.Value : t)
            .Where(t => (t is IrOptionalType && !IsNiche(t) && !IsCFnNiche(t)) || t is IrSliceType or IrInlineArrayType or IrFunctionType).ToList();
        var elements = new List<IrType>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Element(IrType type)
        {
            if (type is IrArrayType a && seen.Add(Mangle(a.Element))) { elements.Add(a.Element); Element(a.Element); }
            else if (type is IrOptionalType o) Element(o.Inner);
            else if (type is IrSliceType s) Element(s.Element);
            else if (type is IrInlineArrayType ia) Element(ia.Element);
            else if (type is IrFunctionType f) { foreach (var p in f.Parameters) Element(p); Element(f.Return); }
            else if (type is IrCoroutineType c) { Element(c.Yield); Element(c.Result); }
            else if (type is IrPlaceType p) Element(p.Value);
        }
        foreach (var type in named) Element(type);
        return (indices, used, elements);
    }

    /// <summary>
    /// The types: every struct and class named first, so a field may point at any of them, then
    /// each defined after the structs it holds by value (a field by value needs a complete
    /// type). A class begins with the object header and is followed by its descriptor.
    /// </summary>
    private void Structs(bool programTypes, bool defineData)
    {
        var (indices, used, elements) = CollectTypes(programTypes);
        if (indices.Count == 0 && used.Count == 0 && elements.Count == 0) return;

        _out.AppendLine("/* types: a struct is a value, a class an object behind its header, an enum a tag and a union */");
        foreach (var i in indices)
        {
            // An interface is its table's type: the value itself is 'LyrIface' for every
            // interface, and only the table knows the slots.
            if (_module.Types[i].IsInterface)
            {
                _out.AppendLine($"typedef struct {VtType(i)} {VtType(i)};");
                _out.AppendLine(defineData
                    ? $"const char {IfaceId(i)}[] = \"{Qualified(_module.Types[i]).Replace("\\", "\\\\").Replace("\"", "\\\"")}\";"
                    : $"extern const char {IfaceId(i)}[];");
                continue;
            }
            var name = StructName(new TypeId(i));
            var word = _module.Types[i].IsUnion ? "union" : "struct";
            _out.AppendLine($"typedef {word} {name} {name};");
            foreach (var variant in _module.Types[i].Variants)
                _out.AppendLine($"typedef struct {StructName(variant)} {StructName(variant)};");
        }

        var done = new HashSet<int>();
        var optionals = new HashSet<string>(StringComparer.Ordinal);

        // What holding a type BY VALUE needs defined first: the struct itself, or the optional's
        // own struct after what it holds. Marked written only once what it holds is: the path in
        // can lead back to it — a field '?Error' requires Error's table, whose 'cause()' slot
        // returns '?Error' — and the inner request must then write it, before the table needs it.
        void Require(IrType type)
        {
            if (type is IrPlaceType place) Require(place.Value);
            else if (type is IrStructType held) Define(held.Type.Value);
            else if (type is IrInterfaceType dyn) Define(dyn.Type.Value);
            else if (type is IrEnumType chosen) Define(chosen.Type.Value);
            else if (IsTagNiche(type) || IsAddressNiche(type)) Require(((IrOptionalType)type).Inner);
            else if (IsCFnNiche(type)) { }
            else if (type is IrOptionalType optional && !IsNiche(optional) && !optionals.Contains(OptionalName(optional)))
            {
                Require(optional.Inner);
                if (optionals.Add(OptionalName(optional)))
                    _out.AppendLine($"typedef struct {{ {Declare(optional.Inner, "value")}; uint8_t has; }} {OptionalName(optional)};");
            }
            else if (type is IrFunctionType fn && !optionals.Contains(FnName(fn)))
            {
                foreach (var p in fn.Parameters) Require(p);
                Require(fn.Return);
                if (optionals.Add(FnName(fn)))
                {
                    _out.AppendLine($"typedef struct {{ {CodePointer(fn, "fn")}; void *env; }} {FnName(fn)};");
                    _out.AppendLine($"_Static_assert(sizeof({FnName(fn)}) == 16, \"layout of {FnName(fn)}\");");
                }
            }
            else if (type is IrInlineArrayType inline && optionals.Add(InlineName(inline)))
            {
                Require(inline.Element);
                var (size, _) = LayoutOf(inline);
                _out.AppendLine($"typedef struct {{ {Declare(inline.Element, $"v[{inline.Length}]")}; }} {InlineName(inline)};");
                _out.AppendLine($"_Static_assert(sizeof({InlineName(inline)}) == {size}, \"layout of {InlineName(inline)}\");");
            }
            else if (type is IrSliceType slice && optionals.Add(SliceName(slice)))
            {
                Require(slice.Element);
                _out.AppendLine($"typedef struct {{ {CType(slice.Element)} *ptr; int64_t len; }} {SliceName(slice)};");
                _out.AppendLine($"_Static_assert(sizeof({SliceName(slice)}) == 16, \"layout of {SliceName(slice)}\");");
            }
        }

        void Define(int index)
        {
            var def = _module.Types[index];
            if (def.IsInterface) { if (done.Add(index)) DefineInterface(index, Require); return; }
            if (!(def.IsStruct || def.IsClass || def.IsEnum) || !done.Add(index)) return;
            if (def.IsEnum) { DefineEnum(index, def, Require); return; }
            foreach (var field in def.FieldTypes) Require(field);
            var name = StructName(new TypeId(index));
            var shape = (def.IsPacked, def.Alignment) switch
            {
                (true, > 0) => $"__attribute__((packed, aligned({def.Alignment}))) ",
                (true, _) => "__attribute__((packed)) ",
                (_, > 0) => $"__attribute__((aligned({def.Alignment}))) ",
                _ => "",
            };
            _out.AppendLine($"{(def.IsUnion ? "union" : "struct")} {shape}{name} {{");
            if (def.IsClass) _out.AppendLine("    LyrObj header;");
            // A struct without fields holds one unused byte: C has no empty struct.
            if (def.IsStruct && def.FieldTypes.Length == 0) _out.AppendLine("    uint8_t lyr_unit;");
            for (var i = 0; i < def.FieldTypes.Length; i++)
                _out.AppendLine($"    {Declare(def.FieldTypes[i], FieldName(def.FieldNames[i]))};");
            _out.AppendLine("};");
            if (shape.Length > 0 || def.IsUnion) AssertShape(name, def);
            if (def.IsClass) Descriptor(new TypeId(index), def, defineData);
        }
        foreach (var i in indices) Define(i);
        foreach (var type in used) Require(type);
        foreach (var element in elements) { Require(element); ArrayDescriptorOf(element, defineData); }
        // The boxes: a value type copied to the heap at its transition to an interface
        // value, behind a header, with a descriptor of its own that maps the value's references.
        foreach (var boxed in Boxed(programTypes))
        {
            Require(_module.Types[boxed].IsEnum ? new IrEnumType(new TypeId(boxed)) : new IrStructType(new TypeId(boxed)));
            DefineBox(boxed, defineData);
        }
        _out.AppendLine();
    }

    // --- interfaces ------------------------------------------------------------------------------

    private string VtType(int iface) => "lyr_vt_ty_" + TypeToken(iface);

    /// <summary>The table of one conformance: the interface's name, then the type's, each with
    /// its length (<see cref="Sized"/>).</summary>
    private string VtName(int concrete, int iface) => $"lyr_vt_{Sized(TypeToken(iface))}_{Sized(TypeToken(concrete))}";

    private string ItableName(int concrete) => "lyr_itab_ty_" + TypeToken(concrete);

    /// <summary>An interface's identity at runtime: the address of its name, defined once in the
    /// module's unit.</summary>
    private string IfaceId(int iface) => "lyr_ifid_ty_" + TypeToken(iface);

    /// <summary>The conformance list of a concrete type, or <c>NULL</c> where no row names it.</summary>
    private string ItablesOf(int concrete) =>
        _module.Impls.Any(r => r.Type.Value == concrete) ? ItableName(concrete) : "NULL";

    /// <summary>The descriptor an interface value's table begins with.</summary>
    private string DescOfIface(TempId value) => $"(*(const LyrDesc *const *){Temp(value)}.vt)";

    /// <summary>The descriptor a concrete type's values carry behind an interface: the class's own,
    /// the box's for a struct or an enum.</summary>
    private string DescOfConcrete(int type) => _module.Types[type].IsClass ? DescriptorName(new TypeId(type)) : BoxDesc(type);

    private string BoxName(int type) => "lyr_box_ty_" + TypeToken(type);

    private string BoxDesc(int type) => "lyr_desc_box_ty_" + TypeToken(type);

    private readonly Dictionary<int, (IrType[] Params, IrType Return)[]> _slots = new();

    /// <summary>
    /// The signature of every slot of an interface, the receiver left out: read off the first
    /// table row — every row's functions agree, conformance saw to that — else off the calls
    /// through the interface; a slot nothing names takes nothing and returns nothing. The IR's
    /// interface entry carries the slot names only; its signatures are the rows'.
    /// </summary>
    private (IrType[] Params, IrType Return)[] SlotSignatures(int iface)
    {
        if (_slots.TryGetValue(iface, out var known)) return known;
        var count = _module.Types[iface].MethodSlots.Length;
        if (_module.Types[iface] is { IsCLayout: true, SlotParamTypes: { } spt, SlotReturnTypes: { } srt })
        {
            var clayout = new (IrType[], IrType)[count];
            for (var k = 0; k < count; k++) clayout[k] = (spt[k], srt[k]);
            return _slots[iface] = clayout;
        }
        var sigs = new (IrType[], IrType)[count];
        var found = new bool[count];
        foreach (var row in _module.Impls)
        {
            if (row.Interface.Value != iface) continue;
            for (var k = 0; k < count; k++)
            {
                var f = _module.Functions[row.Methods[k].Value];
                sigs[k] = (f.Locals.Take(f.ParamCount).Skip(1).Select(l => l.Type).ToArray(), f.ReturnType);
                found[k] = true;
            }
            break;
        }
        if (found.Any(seen => !seen))
            foreach (var function in _module.Functions)
                foreach (var op in function.Blocks.SelectMany(b => b.Insts))
                    if (op is CallVirt c && c.Interface.Value == iface && !found[c.Slot])
                    {
                        sigs[c.Slot] = (c.Args.Skip(1).Select(a => function.Temps[a.Value].Type).ToArray(), c.ReturnType);
                        found[c.Slot] = true;
                    }
        for (var k = 0; k < count; k++)
            if (!found[k]) sigs[k] = ([], new IrScalarType(IrScalar.Void));
        return _slots[iface] = sigs;
    }

    private string SlotPointer((IrType[] Params, IrType Return) sig, string name, bool throws) =>
        $"{(IsVoid(sig.Return) ? "void" : CType(sig.Return))} (*{name})(LyrIface{string.Concat(sig.Params.Select(p => ", " + CType(p)))}"
        + $"{(throws ? ", LyrErr **" : "")})";

    /// <summary>The table's type: the concrete type's descriptor first, then one function
    /// pointer per slot, each taking the interface value — the same for a default, whose
    /// receiver IS the interface value, and for a thunk around a concrete method.</summary>
    private void DefineInterface(int index, Action<IrType> require)
    {
        var def = _module.Types[index];
        var sigs = SlotSignatures(index);
        foreach (var (parameters, result) in sigs)
        {
            foreach (var p in parameters) require(p);
            if (!IsVoid(result)) require(result);
        }
        _out.AppendLine($"struct {VtType(index)} {{");
        _out.AppendLine("    const LyrDesc *desc;");
        for (var k = 0; k < sigs.Length; k++)
        {
            if (def.IsCLayout && def.SlotCParams is { } scp && def.SlotCReturns is { } scr)
            {
                var sig = sigs[k];
                var ret = IsVoid(sig.Return) ? "void" : CAbiType(sig.Return, scr[k]);
                var parms = string.Concat(sig.Params.Select((p, j) => ", " + CAbiType(p, scp[k][j])));
                _out.AppendLine($"    {ret} (*s{k})(LyrIface{parms});");
            }
            else
            {
                _out.AppendLine($"    {SlotPointer(sigs[k], $"s{k}", SlotThrows(index, k))};");
            }
        }
        _out.AppendLine("};");
    }

    /// <summary>The value types boxed in this unit: lifted by one of its functions, and — in the
    /// module's unit, where the tables are defined — every one a table row names.</summary>
    private IEnumerable<int> Boxed(bool programTypes)
    {
        bool IsValue(int type) => _module.Types[type].IsStruct || _module.Types[type].IsEnum;
        var ops = _kind is EmitKind.Header or EmitKind.Entry ? AllOps() : ScopeOps();
        var lifted = ops.OfType<MakeInterface>().Select(m => m.Concrete.Value).Where(IsValue);
        var tested = ops.Select(op => op switch { TypeTest t => t.Target.Value, Downcast d => d.Target.Value, _ => -1 })
            .Where(t => t >= 0 && IsValue(t));
        var rows = programTypes ? _module.Impls.Select(r => r.Type.Value).Where(IsValue) : [];
        return lifted.Concat(tested).Concat(rows).Distinct().Order();
    }

    /// <summary>The layout a packed or aligned struct was asked for, held against C's.</summary>
    private void AssertShape(string name, IrTypeDef def)
    {
        var (offsets, total) = Fields(def, 0);
        _out.AppendLine($"_Static_assert(sizeof({name}) == {total.Size}, \"layout of {name}\");");
        _out.AppendLine($"_Static_assert(_Alignof({name}) == {total.Align}, \"layout of {name}\");");
        for (var i = 0; i < offsets.Length; i++)
            _out.AppendLine($"_Static_assert(offsetof({name}, {FieldName(def.FieldNames[i])}) == {offsets[i]}, \"layout of {name}\");");
    }

    /// <summary>Where a box holds its value: behind the header, or further on where the value asks
    /// for more than the header gives.</summary>
    private int BoxedAt(IrType value) => Math.Max(8, LayoutOf(value).Align);

    private void DefineBox(int type, bool defineData)
    {
        var def = _module.Types[type];
        // A built-in's box holds the value itself: its one field's type, an 'int64_t' or a
        // string's reference, which the thunks read as the receiver.
        var inner = def.IsBuiltinBox ? def.FieldTypes[0]
            : def.IsEnum ? (IrType)new IrEnumType(new TypeId(type)) : new IrStructType(new TypeId(type));
        var (size, align) = LayoutOf(inner);
        if (align > 16) throw new InvalidOperationException($"a box of {Display(inner)} would need {align}-byte alignment");
        var at = BoxedAt(inner);
        var total = (at + size + at - 1) / at * at;
        var name = BoxName(type);
        _out.AppendLine($"typedef struct {{ LyrObj header; {Declare(inner, "value")}; }} {name};");
        _out.AppendLine($"_Static_assert(sizeof({name}) == {total}, \"layout of {name}\");");
        _out.AppendLine($"_Static_assert(offsetof({name}, value) == {at}, \"layout of {name}\");");
        if (!defineData) { _out.AppendLine($"extern const LyrDesc {BoxDesc(type)};"); return; }
        EmitBoxDescriptorDef(type);
    }

    private void EmitBoxDescriptorDef(int type)
    {
        var def = _module.Types[type];
        var inner = def.IsBuiltinBox ? def.FieldTypes[0]
            : def.IsEnum ? (IrType)new IrEnumType(new TypeId(type)) : new IrStructType(new TypeId(type));
        var (size, _) = LayoutOf(inner);
        var at = BoxedAt(inner);
        var total = (at + size + at - 1) / at * at;
        var name = BoxName(type);
        var words = new List<int>();
        var ambiguous = false;
        ReferenceWords(inner, at, words, ref ambiguous);
        var text = (def.IsBuiltinBox ? def.Name : $"box<{Qualified(def)}>").Replace("\\", "\\\\").Replace("\"", "\\\"");
        var flags = ambiguous ? "LYR_DESC_HAS_REFS | LYR_DESC_CONSERVATIVE" : "LYR_DESC_HAS_REFS";
        var itables = ItablesOf(type);
        if (itables != "NULL") _out.AppendLine($"extern const LyrItable {itables}[];");
        if (words.Count == 0)
        {
            _out.AppendLine($"const LyrDesc {BoxDesc(type)} = {{ sizeof({name}), {(ambiguous ? flags : "0")}, 0, 0, NULL, \"{text}\", {itables} }};");
            return;
        }
        var map = new ulong[(total / 8 + 63) / 64];
        foreach (var word in words) map[word / 64] |= 1UL << (word % 64);
        var bits = string.Join(", ", map.Select(m => $"UINT64_C(0x{m:x})"));
        _out.AppendLine($"static const uint64_t lyr_refmap_box{type}[] = {{ {bits} }};");
        _out.AppendLine($"const LyrDesc {BoxDesc(type)} = {{ sizeof({name}), {flags}, 0, {map.Length}, lyr_refmap_box{type}, \"{text}\", {itables} }};");
    }

    /// <summary>
    /// One table row: the descriptor, then per slot the implementation — a default as it is,
    /// since its receiver is the interface value; a concrete method behind a thunk that takes the
    /// value out of the data word (the object, or the box's payload — as the place, for a
    /// struct's or an enum's method, which writes through it).
    /// </summary>
    private string Table(IrImpl row)
    {
        var text = new StringBuilder();
        var iface = row.Interface.Value;
        var ifaceDef = _module.Types[iface];
        var isCLayout = ifaceDef.IsCLayout && ifaceDef.SlotCParams is not null && ifaceDef.SlotCReturns is not null;
        var concrete = row.Type.Value;
        var sigs = SlotSignatures(iface);
        var isClass = _module.Types[concrete].IsClass;
        var entries = new List<string>();
        for (var k = 0; k < sigs.Length; k++)
        {
            var f = _module.Functions[row.Methods[k].Value];
            var throws = SlotThrows(iface, k);
            // An implementation throws at most what its slot declares: one that throws
            // nothing ignores the slot's error parameter; the other way round the sema refused.
            if (f.Throws && !throws)
                throw new InvalidOperationException($"'{f.Name}' throws, and slot {k} of {Display(new IrInterfaceType(row.Interface))} does not");
            var isDefault = f.ParamCount > 0 && f.Locals[0].Type is IrInterfaceType;
            if (isDefault && !isCLayout)
            {
                // A default: its receiver IS the interface value, its error slot the slot's own.
                if (f.Throws != throws)
                    throw new InvalidOperationException($"the default '{f.Name}' and its slot disagree about throwing");
                entries.Add(FunctionName(f.Name));
                continue;
            }
            var (parameters, result) = sigs[k];
            var thunk = $"{VtName(concrete, iface)}_s{k}";
            var receiver = isDefault ? "self"
                : isClass ? $"({CType(new IrRefType(row.Type))})self.data"
                : f.ReceiverByRef ? $"&(({BoxName(concrete)} *)self.data)->value"
                : $"(({BoxName(concrete)} *)self.data)->value";
            if (isCLayout)
            {
                var cParams = ifaceDef.SlotCParams![k];
                var cReturn = ifaceDef.SlotCReturns![k];
                var declParams = string.Concat(parameters.Select((p, j) => $", {CAbiType(p, cParams[j])} a{j}"));
                var passArgs = string.Concat(parameters.Select((p, j) => $", {ComingIn($"a{j}", p, cParams[j])}"));
                var call = $"{FunctionName(f.Name)}({receiver}{passArgs})";
                var retType = IsVoid(result) ? "void" : CAbiType(result, cReturn);
                text.AppendLine($"static {retType} {thunk}(LyrIface self{declParams}) "
                    + (IsVoid(result)
                        ? $"{{ {call}; }}"
                        : $"{{ {CType(result)} lyr_r = {call}; return {CrossingOut("lyr_r", result, cReturn)}; }}"));
            }
            else
            {
                var call = $"{FunctionName(f.Name)}({receiver}{string.Concat(parameters.Select((_, j) => $", a{j}"))}{(f.Throws ? ", lyr_err" : "")})";
                text.AppendLine($"static {(IsVoid(result) ? "void" : CType(result))} {thunk}(LyrIface self{string.Concat(parameters.Select((p, j) => ", " + Declare(p, $"a{j}")))}{(throws ? ", LyrErr **lyr_err" : "")}) "
                    + $"{{ {(IsVoid(result) ? call + ";" : "return " + call + ";")} }}");
            }
            entries.Add(thunk);
        }
        var desc = isClass ? DescriptorName(row.Type) : BoxDesc(concrete);
        text.AppendLine($"const {VtType(iface)} {VtName(concrete, iface)} = {{ &{desc}, {string.Join(", ", entries)} }};");
        return text.ToString();
    }

    // --- coroutines --------------------------------------------------------------------------------

    /// <summary>The descriptor of a coroutine type: the object is the runtime's, traced by its own
    /// kind, so the descriptor names the type and describes nothing.</summary>
    private string CoroutineDesc(IrCoroutineType type) => "lyr_desc_" + Mangle(type);

    /// <summary>The environment and the runner of a coroutine's body, named after the body — not
    /// after its number among the program's functions.</summary>
    private string CoroutineEnv(int body) => "lyr_coenv_" + Token(_module.Functions[body].Name);

    private string CoroutineRunner(int body) => "lyr_corun_" + Token(_module.Functions[body].Name);

    /// <summary>Whether a body needs an environment: it takes arguments, or leaves a result.</summary>
    private static bool HasEnvironment(IrFunction body, IrCoroutineType type) => body.ParamCount > 0 || !IsVoid(type.Result);

    /// <summary>
    /// What a coroutine's body needs beside its IR function: the environment — a heap object of
    /// the arguments, <c>a0</c>…, and the result, laid out and described like a class — and the
    /// runner the runtime calls on the coroutine's stack. The runner calls the body with the
    /// arguments (the receiver of a value's method as the place in the environment), then
    /// leaves on the coroutine what the pull that ran into the end reads: the result's address,
    /// or the error and no result.
    /// </summary>
    private string CoroutineBody(int index, IrCoroutineType type)
    {
        var body = _module.Functions[index];
        var text = new StringBuilder();
        var parameters = body.Locals.Take(body.ParamCount).Select(l => l.Type).ToList();
        var returns = !IsVoid(type.Result);
        var env = CoroutineEnv(index);
        if (HasEnvironment(body, type))
        {
            var fields = returns ? parameters.Append(type.Result).ToList() : parameters;
            var names = parameters.Select((_, i) => $"a{i}").Concat(returns ? ["result"] : []).ToList();
            text.AppendLine($"typedef struct {{ LyrObj header;{string.Concat(fields.Select((f, i) => $" {Declare(f, names[i])};"))} }} {env};");
            var (offsets, total) = Fields(fields, 8);
            text.AppendLine($"_Static_assert(sizeof({env}) == {total.Size}, \"layout of {env}\");");
            for (var i = 0; i < offsets.Length; i++)
                text.AppendLine($"_Static_assert(offsetof({env}, {names[i]}) == {offsets[i]}, \"layout of {env}\");");
            var words = new List<int>();
            var ambiguous = false;
            for (var i = 0; i < fields.Count; i++) ReferenceWords(fields[i], offsets[i], words, ref ambiguous);
            var name = body.Name.Replace("\\", "\\\\").Replace("\"", "\\\"");
            var flags = ambiguous ? "LYR_DESC_HAS_REFS | LYR_DESC_CONSERVATIVE" : words.Count > 0 ? "LYR_DESC_HAS_REFS" : "0";
            if (words.Count == 0)
                text.AppendLine($"static const LyrDesc {env}_desc = {{ sizeof({env}), {flags}, 0, 0, NULL, \"{name}\", NULL }};");
            else
            {
                var map = new ulong[(total.Size / 8 + 63) / 64];
                foreach (var word in words) map[word / 64] |= 1UL << (word % 64);
                var bits = string.Join(", ", map.Select(m => $"UINT64_C(0x{m:x})"));
                text.AppendLine($"static const uint64_t {env}_refmap[] = {{ {bits} }};");
                text.AppendLine($"static const LyrDesc {env}_desc = {{ sizeof({env}), {flags}, 0, {map.Length}, {env}_refmap, \"{name}\", NULL }};");
            }
        }

        // The error slot as any call passes it (SlotArgument): the body's own where it throws, none
        // to write for a generator lambda's body that cannot — it takes one either way.
        var arguments = parameters.Select((_, i) => body.ReceiverByRef && i == 0 ? $"&lyr_env->a{i}" : $"lyr_env->a{i}")
            .Concat(body.Throws ? ["&lyr_e"] : TakesEnvironment(body) ? ["NULL"] : []);
        var call = $"{FunctionName(body.Name)}({string.Join(", ", arguments)})";
        var run = new StringBuilder($"static void {CoroutineRunner(index)}(void *lyr_arg) {{ ");
        run.Append(HasEnvironment(body, type) ? $"{env} *lyr_env = lyr_arg; " : "(void)lyr_arg; ");
        if (body.Throws) run.Append("LyrErr *lyr_e = NULL; ");
        run.Append(returns ? $"{Declare(type.Result, "lyr_r")} = {call}; " : $"{call}; ");
        run.Append("LyrCoro *lyr_co = lyr_coro_current(); ");
        if (body.Throws)
            run.Append("if (LYR_UNLIKELY(lyr_e != NULL)) { lyr_coro_set_error(lyr_co, lyr_e); lyr_coro_set_transfer(lyr_co, NULL); return; } ");
        run.Append(returns
            ? $"{StoreInto("lyr_env", "lyr_env->result", type.Result, "lyr_r")} lyr_coro_set_transfer(lyr_co, &lyr_env->result); }}"
            : "lyr_coro_set_transfer(lyr_co, NULL); }");
        text.AppendLine(run.ToString());
        return text.ToString();
    }

    /// <summary>A store into a slot of a fresh object, through the barrier as a field write goes.</summary>
    private string StoreInto(string place, string slot, IrType type, string value) =>
        IsReference(type) ? $"LYR_WRITE_BARRIER({place}, &{slot}, {value});"
        : _module.HoldsReferences(type) ? $"LYR_WRITE_BARRIER_VALUE({place}, &{slot}, {value});"
        : $"{slot} = {value};";

    /// <summary>A coroutine over its environment: the arguments stored, then the runtime's
    /// object — not started; nothing of the body runs before the first pull.</summary>
    private string StartCoroutine(MakeCoroutine m)
    {
        var body = _module.Functions[m.Body.Value];
        var create = $"{Temp(m.Dest)} = lyr_coro_new(&{CoroutineDesc(m.Type)}, {CoroutineRunner(m.Body.Value)}, ";
        if (!HasEnvironment(body, m.Type)) return create + "NULL, 0);" + Cleanup(m);
        var env = CoroutineEnv(m.Body.Value);
        var stores = string.Concat(m.Args.Select((a, i) => " " + StoreInto("lyr_ce", $"lyr_ce->a{i}", body.Locals[i].Type, Value(a))));
        return $"{{ {env} *lyr_ce = lyr_alloc(&{env}_desc);{stores} {create}lyr_ce, 0); }}" + Cleanup(m);
    }

    /// <summary>A body with cleanup marks its coroutine, so the debug profile can report it dropped
    /// without <c>close()</c>.</summary>
    private string Cleanup(MakeCoroutine m) =>
        (_module.Functions[m.Body.Value].Cleanup ? $" lyr_coro_set_cleanup({Temp(m.Dest)});" : "")
        + (YieldsDynamically ? $" lyr_coro_set_yield_key({Temp(m.Dest)}, \"{YieldKey(m.Type.Yield)}\");" : "");

    /// <summary>Whether a yield outside a coroutine's own body stands anywhere in the program
    /// (06 §10a): then every coroutine records its yield type, for such a yield to be held to.</summary>
    private bool YieldsDynamically => _yieldsDynamically ??=
        _module.Functions.Any(f => f.Blocks.Any(b => b.Insts.Any(op => op is YieldSuspend { Dynamic: true })));

    private bool? _yieldsDynamically;

    /// <summary>A yield type as Lyric writes it, in a C string: what a dynamic yield and the running
    /// coroutine compare, and what the panic names when they differ.</summary>
    private string YieldKey(IrType type) => Display(type).Replace("\\", "\\\\").Replace("\"", "\\\"");

    /// <summary>
    /// <c>co.close()</c>: the runtime unwinds a suspended coroutine; the error its body
    /// ended with is taken, and the <c>Cancelled</c> the close itself threw — told by its
    /// descriptor — is dropped. Anything else goes on to the error branch where the coroutine's type
    /// throws; where it does not, nothing else can come.
    /// </summary>
    private string Close(CoroutineClose c)
    {
        var co = Temp(c.Coroutine);
        var cancelled = $"&{DescriptorName(c.Cancelled)}";
        // The Cancelled the body ended with is dropped — but not what a defer threw on the way
        // out, which was suppressed into it: the first of those goes on.
        return c.Throws
            ? $"lyr_coro_close({co}); lyr_e = lyr_coro_take_error({co}); "
              + $"if (lyr_e != NULL && *(const LyrDesc *const *)lyr_e->value.vt == {cancelled}) lyr_e = lyr_err_unsuppress(lyr_e);"
            : $"lyr_coro_close({co}); (void)lyr_coro_take_error({co});";
    }

    /// <summary>
    /// <c>co.next()</c>: a coroutine that is not done runs to its next yield or past its
    /// end — one that runs, or belongs to another thread, the runtime refuses (RT0014). Done, it
    /// answers null — false where it yields nothing — and a coroutine whose type throws hands over
    /// the error its body ended with, once, to the error branch that follows. Else the
    /// value is copied out of the suspended frame, where the yield left its address.
    /// </summary>
    private string Pull(ResumePull r)
    {
        var co = Temp(r.Coroutine);
        var run = $"if (lyr_coro_status({co}) != LYR_CORO_DONE) lyr_coro_resume({co}); ";
        var error = r.Throws ? $"lyr_e = lyr_coro_take_error({co});" : "";
        if (IsVoid(r.YieldType))
            return run + $"{Temp(r.Dest)} = (uint8_t)(lyr_coro_status({co}) != LYR_CORO_DONE);"
                   + (r.Throws ? $" if (!{Temp(r.Dest)}) {error}" : "");
        return run + $"if (lyr_coro_status({co}) == LYR_CORO_DONE) {{ {(r.Throws ? error + " " : "")}{None(r.Dest)} }} "
               + $"else {{ {Some(r.Dest, $"*({CType(r.YieldType)} *)lyr_coro_transfer({co})")} }}";
    }

    /// <summary>An optional temp made absent: the niche's null, the tag no variant has, the
    /// address 0, or the flag clear.</summary>
    private string None(TempId dest) =>
        IsTagNiche(TypeOf(dest)) ? $"{Storage(dest)} = ({CType(TypeOf(dest))}){{ .tag = LYR_ENUM_NONE }}; {Temp(dest)} = &{Storage(dest)};"
        : IsNiche(TypeOf(dest)) || IsCFnNiche(TypeOf(dest)) ? $"{Temp(dest)} = NULL;"
        : $"{Storage(dest)} = ({CType(TypeOf(dest))}){{0}}; {Temp(dest)} = &{Storage(dest)};";

    /// <summary>An optional temp made present with <paramref name="value"/>, a C expression of
    /// the inner type.</summary>
    private string Some(TempId dest, string value) =>
        IsTagNiche(TypeOf(dest)) || IsAddressNiche(TypeOf(dest)) ? $"{Storage(dest)} = {value}; {Temp(dest)} = &{Storage(dest)};"
        : IsNiche(TypeOf(dest)) || IsCFnNiche(TypeOf(dest)) ? $"{Temp(dest)} = {value};"
        : $"{Storage(dest)} = ({CType(TypeOf(dest))}){{ .value = {value}, .has = 1 }}; {Temp(dest)} = &{Storage(dest)};";

    /// <summary>The composite types an instance unit's functions reach: named by a local, a temp
    /// or a return, or held by one of those through any field, at any depth. A variant brings
    /// its enum, an enum its variants.</summary>
    private HashSet<int> Reachable() => Reached(Scope(), ScopeOps(), program: false);

    /// <summary>
    /// The types the program reaches: what any of its functions names — the pruning has left
    /// only the functions its roots reach —, what its globals hold, every row of the
    /// interface tables, and the table the report of an escaping error goes through.
    /// </summary>
    private HashSet<int> ReachedByProgram() =>
        Reached(_module.Functions, _module.Functions.SelectMany(f => f.Blocks).SelectMany(b => b.Insts), program: true);

    private HashSet<int> Reached(IEnumerable<IrFunction> functions, IEnumerable<IrOp> ops, bool program)
    {
        var reached = new HashSet<int>();
        void Visit(IrType type)
        {
            switch (type)
            {
                case IrStructType s: Add(s.Type.Value); break;
                case IrEnumType e: Add(e.Type.Value); break;
                case IrRefType r: Add(r.Type.Value); break;
                case IrOptionalType o: Visit(o.Inner); break;
                case IrArrayType a: Visit(a.Element); break;
                case IrSliceType sl: Visit(sl.Element); break;
                case IrInlineArrayType ia: Visit(ia.Element); break;
                case IrFunctionType f: foreach (var p in f.Parameters) Visit(p); Visit(f.Return); break;
                case IrCoroutineType c: Visit(c.Yield); Visit(c.Result); break;
                case IrInterfaceType i: Add(i.Type.Value); break;
                case IrPlaceType p: Visit(p.Value); break;
            }
        }
        void Add(int index)
        {
            if (!reached.Add(index)) return;
            var def = _module.Types[index];
            if (def.IsInterface)
                foreach (var (parameters, result) in SlotSignatures(index)) { foreach (var p in parameters) Visit(p); Visit(result); }
            foreach (var field in def.FieldTypes) Visit(field);
            foreach (var variant in def.Variants) Add(variant.Value);
            if (_variants.TryGetValue(index, out var of)) Add(of.Enum);
        }
        foreach (var function in functions)
        {
            foreach (var local in function.Locals) Visit(local.Type);
            foreach (var temp in function.Temps) Visit(temp.Type);
            Visit(function.ReturnType);
        }
        // A test or a downcast names its target by id alone: a descriptor to declare — as does a
        // close, the Cancelled it drops. A size names a type no temp may hold.
        foreach (var op in ops)
            if (op is TypeTest tt) Add(tt.Target.Value);
            else if (op is Downcast dc) Add(dc.Target.Value);
            else if (op is CoroutineClose cc) Add(cc.Cancelled.Value);
            else if (op is SizeOf so) Visit(so.Type);
            else if (op is RootedObject ro) Add(ro.Type.Type.Value);

        if (program)
        {
            foreach (var global in _module.Globals) Visit(global.Type);
            foreach (var row in _module.Impls) { Add(row.Type.Value); Add(row.Interface.Value); }
            foreach (var attribute in _module.Attributes)
                if (attribute.TargetKind == IrAttributeTarget.Type) Add(attribute.Target);
            if (ErrorSlots().Index >= 0) Add(ErrorSlots().Index);
        }

        return reached;
    }

    /// <summary>
    /// The descriptor of an array of <paramref name="element"/>: the fixed part is the
    /// header and the length, then <c>len</c> elements of the element's size, each laid out as
    /// the element type is — the reference map describes ONE element. An element that is an
    /// enum holding references makes the whole array conservative, as it does an object.
    /// </summary>
    private void ArrayDescriptorOf(IrType element, bool defineData)
    {
        var name = ArrayDescriptor(element);
        var (size, _) = LayoutOf(element);
        var c = CType(element);
        _out.AppendLine($"_Static_assert(sizeof({c}) == {size}, \"layout of {Display(element)}[]\");");
        if (!defineData) { _out.AppendLine($"extern const LyrDesc {name};"); return; }
        EmitArrayDescriptorDef(element);
    }

    private void EmitArrayDescriptorDef(IrType element)
    {
        var name = ArrayDescriptor(element);
        var (size, _) = LayoutOf(element);
        var c = CType(element);
        var words = new List<int>();
        var ambiguous = false;
        ReferenceWords(element, 0, words, ref ambiguous);
        var text = Display(element).Replace("\\", "\\\\").Replace("\"", "\\\"");
        var flags = "LYR_DESC_ARRAY" + (words.Count > 0 || ambiguous ? " | LYR_DESC_HAS_REFS" : "") + (ambiguous ? " | LYR_DESC_CONSERVATIVE" : "");
        if (words.Count == 0)
        {
            _out.AppendLine($"const LyrDesc {name} = {{ (uint32_t)offsetof(LyrArr, data), {flags}, sizeof({c}), 0, NULL, \"{text}[]\", NULL }};");
            return;
        }
        var map = new ulong[(size / 8 + 63) / 64];
        foreach (var word in words) map[word / 64] |= 1UL << (word % 64);
        var bits = string.Join(", ", map.Select(m => $"UINT64_C(0x{m:x})"));
        _out.AppendLine($"static const uint64_t lyr_refmap_arr_{Mangle(element)}[] = {{ {bits} }};");
        _out.AppendLine($"const LyrDesc {name} = {{ (uint32_t)offsetof(LyrArr, data), {flags}, sizeof({c}), {map.Length}, lyr_refmap_arr_{Mangle(element)}, \"{text}[]\", NULL }};");
    }

    /// <summary>
    /// An enum: one struct per variant for its payload, named fields as the IR names them,
    /// then the enum itself — the tag and the union of the payloads that hold something. A
    /// variant without a payload is a tag value and nothing else; its struct exists so the IR's
    /// reference to it has a type, and holds one unused byte because C has no empty struct.
    /// </summary>
    private bool IsWordEnum(int index) =>
        _module.Types[index] is { IsEnum: true, Variants: var vs }
        && vs.Any(v => Payload(_module.Types[v.Value]).Any(_module.HoldsReferences));

    private void DefineEnum(int index, IrTypeDef def, Action<IrType> require)
    {
        foreach (var variant in def.Variants)
            foreach (var field in Payload(_module.Types[variant.Value])) require(field);

        var members = new List<string>();
        for (var tag = 0; tag < def.Variants.Length; tag++)
        {
            var variant = _module.Types[def.Variants[tag].Value];
            var name = StructName(def.Variants[tag]);
            _out.AppendLine($"struct {name} {{");
            if (variant.FieldTypes.Length <= 1) _out.AppendLine("    uint8_t lyr_unit;");
            for (var i = 1; i < variant.FieldTypes.Length; i++)
                _out.AppendLine($"    {Declare(variant.FieldTypes[i], FieldName(variant.FieldNames[i]))};");
            _out.AppendLine("};");
            if (variant.FieldTypes.Length > 1) members.Add($"{name} v{tag};");
        }

        var (total, unionOffset) = EnumLayout(def);
        var self = StructName(new TypeId(index));
        if (members.Count > 0 && IsWordEnum(index))
        {
            var words = (total.Size - unionOffset + 7) / 8;
            // The tag takes its whole word: four bytes and four of padding would start the rest of
            // the value mid-word, and an optimizer copying that rest in pieces cuts its references.
            _out.AppendLine($"struct {self} {{ uintptr_t tag; uintptr_t as[{words}]; }};");
            _out.AppendLine($"_Static_assert(sizeof({self}) == {total.Size}, \"layout of {self}\");");
            for (var tag = 0; tag < def.Variants.Length; tag++)
            {
                var variant = _module.Types[def.Variants[tag].Value];
                if (variant.FieldTypes.Length <= 1) continue;
                var vname = StructName(def.Variants[tag]);
                var vtok = TypeToken(def.Variants[tag].Value);
                _out.AppendLine($"static inline {self} lyr_mk_{vtok}({vname} v) {{ union {{ {vname} v; uintptr_t w[{words}]; }} u = {{0}}; u.v = v; {self} r = {{ .tag = {tag} }}; for (int i = 0; i < {words}; i++) {{ uintptr_t w = u.w[i]; LYR_WORD(w); r.as[i] = w; }} return r; }}");
                _out.AppendLine($"static inline {vname} lyr_as_{vtok}(const {self} *e) {{ union {{ uintptr_t w[{words}]; {vname} v; }} u; for (int i = 0; i < {words}; i++) {{ uintptr_t w = e->as[i]; LYR_WORD(w); u.w[i] = w; }} return u.v; }}");
            }
            return;
        }
        _out.AppendLine(members.Count == 0
            ? $"struct {self} {{ uint32_t tag; }};"
            : $"struct {self} {{ uint32_t tag; union {{ {string.Join(" ", members)} }} as; }};");
        _out.AppendLine($"_Static_assert(sizeof({self}) == {total.Size}, \"layout of {self}\");");
    }

    /// <summary>
    /// The descriptor of a class: its size, which of its words are references — the header
    /// is word 0 and never one — and its qualified name. Constant, defined once in the module's
    /// unit and declared in every other; its address is the type's identity. The asserts hold
    /// the emitter's layout against the compiler's.
    /// </summary>
    private void Descriptor(TypeId id, IrTypeDef def, bool defineData)
    {
        var name = StructName(id);
        var (offsets, total) = Fields(def, 8);
        _out.AppendLine($"_Static_assert(sizeof({name}) == {total.Size}, \"layout of {name}\");");
        for (var i = 0; i < offsets.Length; i++)
            _out.AppendLine($"_Static_assert(offsetof({name}, {FieldName(def.FieldNames[i])}) == {offsets[i]}, \"layout of {name}\");");

        if (!defineData) { _out.AppendLine($"extern const LyrDesc {DescriptorName(id)};"); return; }
        EmitClassDescriptorDef(id, def);
    }

    private void EmitClassDescriptorDef(TypeId id, IrTypeDef def)
    {
        var name = StructName(id);
        var (_, total) = Fields(def, 8);
        var words = new List<int>();
        var ambiguous = false;
        ReferenceWords(def, 8, words, ref ambiguous);
        var qualified = def.Module.Length > 0 ? $"{def.Module}.{def.Name}" : def.Name;
        var text = qualified.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var flags = ambiguous ? "LYR_DESC_HAS_REFS | LYR_DESC_CONSERVATIVE" : "LYR_DESC_HAS_REFS";
        var itables = ItablesOf(id.Value);
        if (itables != "NULL") _out.AppendLine($"extern const LyrItable {itables}[];");
        if (words.Count == 0)
        {
            _out.AppendLine($"const LyrDesc {DescriptorName(id)} = {{ sizeof({name}), {(ambiguous ? flags : "0")}, 0, 0, NULL, \"{text}\", {itables} }};");
            return;
        }

        var map = new ulong[(total.Size / 8 + 63) / 64];
        foreach (var word in words) map[word / 64] |= 1UL << (word % 64);
        var bits = string.Join(", ", map.Select(m => $"UINT64_C(0x{m:x})"));
        _out.AppendLine($"static const uint64_t lyr_refmap_ty_{TypeToken(id.Value)}[] = {{ {bits} }};");
        _out.AppendLine($"const LyrDesc {DescriptorName(id)} = {{ sizeof({name}), {flags}, 0, {map.Length}, lyr_refmap_ty_{TypeToken(id.Value)}, \"{text}\", {itables} }};");
    }

    /// <summary>A parameter: a value, except the receiver of a struct method, which is the
    /// caller's place.</summary>
    private string Parameter(IrFunction function, IrLocal local) =>
        function.ReceiverByRef && local.Id.Value == 0
            ? $"{CType(local.Type)} *{LocalName(function, local)}"
            : TakesEnvironment(function) && local.Id.Value == 0
                ? "void *lyr_env"
                : Declare(local.Type, LocalName(function, local));

    private bool IsReceiverPlace(LocalId local) => _function.ReceiverByRef && local.Value == 0;

    private string Signature(IrFunction function)
    {
        var parameters = function.Locals.Take(function.ParamCount).Select(p => Parameter(function, p)).ToList();
        // The caller's error slot, the last parameter: a throwing function's own keep
        // their places, and a set slot is the status. A closure's code takes it either way: every
        // function value is called with one.
        if (function.Throws || TakesEnvironment(function)) parameters.Add("LyrErr **lyr_err");
        // External linkage: an instance's unit calls the module's functions and the module the
        // instance's, and the names are unique by construction.
        //
        // The program's main stays a frame of its own: 'lyr_entry' calls it, and a trace ends at
        // lyr_entry's frame — main folded into it took the program's frames with it (Windows,
        // whose symbolizer gives the physical frame before the inlined ones).
        var keep = _module.EntryFunction is { } entry && ReferenceEquals(_module.Functions[entry.Value], function)
            || function.Hints.HasFlag(IrHints.NoInline) ? "LYR_NOINLINE " : "";
        // what the source asks of the C compiler: a hint, no promise
        var hints = (function.Hints.HasFlag(IrHints.AlwaysInline) ? "LYR_ALWAYS_INLINE " : "")
                    + (function.Hints.HasFlag(IrHints.Cold) ? "LYR_COLD " : "");
        var linkage = IsInternal(function) ? "static " : "";
        return $"{linkage}{keep}{hints}{CType(function.ReturnType)} {FunctionName(function.Name)}({(parameters.Count == 0 ? "void" : string.Join(", ", parameters))})";
    }

    /// <summary>Whether a function handles errors at all: the in-flight error local exists only
    /// where something can set or read it.</summary>
    private bool UsesErrors(IrFunction function) =>
        function.Blocks.Any(b => b.Terminator is Throw or ErrorBranch or Propagate or PanicError
            || b.Insts.Any(op => op is CurrentError or ClearError or StashError or RestoreError or SuppressError
                || op is Call c && _module.Functions[c.Target.Value].Throws
                || op is CallIndirect { Throws: true }
                || op is ResumePull { Throws: true }
                || op is CoroutineClose { Throws: true }
                || op is CallVirt v && SlotThrows(v.Interface.Value, v.Slot)));

    /// <summary>Whether slot <paramref name="slot"/> of an interface takes the error slot.</summary>
    private bool SlotThrows(int iface, int slot) =>
        _module.Types[iface].SlotThrows is { } flags && slot < flags.Length && flags[slot];

    /// <summary>The error slot as the last argument of a call of a throwing function.</summary>
    private static string ErrorArgument(bool throws, int arguments) =>
        !throws ? "" : arguments == 0 ? "&lyr_e" : ", &lyr_e";

    /// <summary>The slot a direct call hands its callee: the caller's for a function that throws,
    /// none to write for a closure's code that cannot (it takes one either way), else nothing.</summary>
    private static string SlotArgument(IrFunction callee, int arguments) =>
        callee.Throws ? ErrorArgument(true, arguments)
        : TakesEnvironment(callee) ? (arguments == 0 ? "NULL" : ", NULL")
        : "";

    /// <summary>A zero of the type as an expression, for the return that leaves with an error: the
    /// caller reads its error slot and nothing else.</summary>
    private string ZeroValue(IrType type) => Zero(type) == "{0}" ? $"({CType(type)}){{0}}" : Zero(type);

    /// <summary>
    /// The program's <c>main</c>: the runtime's <c>lyr_run_main</c> around the entry function,
    /// whose value is the exit code masked to 0..255 by the runtime; a <c>void</c> entry
    /// exits with 0. Where main is a task, <c>lyr_run_main_task</c>, which runs the same
    /// function as main's context under std.task's loop.
    /// </summary>
    private string Entry(IrFunction entry)
    {
        var name = FunctionName(entry.Name);
        var text = new StringBuilder();
        text.AppendLine();
        text.AppendLine("/* the program */");
        var init = GlobalStart();
        if (entry.Throws)
        {
            // An error that escapes main: its message and its causes on the error
            // writer, and the exit code 1 — through Error's own table, which the runtime cannot name.
            var (message, cause) = ReportNames();
            var call = $"{name}(&lyr_e)";
            text.AppendLine($"static int64_t lyr_entry(void) {{ {init}LyrErr *lyr_e = NULL; "
                + (IsVoid(entry.ReturnType) ? $"{call}; int64_t lyr_r = 0; " : $"int64_t lyr_r = {call}; ")
                + $"if (LYR_UNLIKELY(lyr_e != NULL)) return lyr_err_report(lyr_e, {message}, {cause}); return lyr_r; }}");
            text.AppendLine($"int main(int argc, char **argv) {{ return {RunMain("lyr_entry")}; }}");
            return text.ToString();
        }
        if (IsVoid(entry.ReturnType) || init.Length > 0)
        {
            text.AppendLine(IsVoid(entry.ReturnType)
                ? $"static int64_t lyr_entry(void) {{ {init}{name}(); return 0; }}"
                : $"static int64_t lyr_entry(void) {{ {init}return {name}(); }}");
            name = "lyr_entry";
        }
        text.AppendLine($"int main(int argc, char **argv) {{ return {RunMain(name)}; }}");
        return text.ToString();
    }

    /// <summary>What runs before the program's first own code: the globals registered with the
    /// collector before anything is stored in them, then filled in declaration order. Statements,
    /// each with its trailing space; empty where there are none.</summary>
    private string GlobalStart()
    {
        var init = _module.GlobalInit is { } id ? FunctionName(_module.Functions[id.Value].Name) + "(); " : "";
        if (_module.Globals.Count == 0) return init;
        var (words, whole) = GlobalRoots();
        var register = words.Count > 0 ? $"lyr_gc_add_globals(lyr_global_refs, {words.Count}); " : "";
        foreach (var global in whole) register += $"lyr_register_stack((void *)&{global}, (void *)(&{global} + 1)); ";
        return register + init;
    }

    private string GlobalStop()
    {
        if (_module.Globals.Count == 0) return "";
        var (words, whole) = GlobalRoots();
        var unregister = words.Count > 0 ? $"lyr_gc_remove_globals(lyr_global_refs, {words.Count}); " : "";
        foreach (var global in whole) unregister += $"lyr_unregister_stack((void *)&{global}, (void *)(&{global} + 1)); ";
        return unregister;
    }

    /// <summary>
    /// The functions C calls by their symbols (<c>@Export</c>): each a wrapper that hands C's values
    /// to the runtime's call (<c>lyr_module_export_call</c>), which runs the function as a task where C
    /// called it — under std.task's loop for the embedding where the library waits — and gives its
    /// result back as C's. One that throws answers <c>LyrStatus</c>, keeps its error for
    /// <c>lyr_take_error</c> and writes its result through the last parameter. A library has no
    /// main to start its globals: <c>LyrModule</c> runs them once on the first export call and tears
    /// them down cleanly on cooperative unload.
    /// </summary>
    private string Exports()
    {
        if (_module.EntryFunction is not null && _module.Exports.Count == 0) return "";
        var text = new StringBuilder();
        var embedding = "NULL";
        if (_module.Embedding is { } e)
        {
            string Name(FunctionId f) => FunctionName(_module.Functions[f.Value].Name);
            text.AppendLine($"static const LyrEmbedding lyr_embedding = {{ {Name(e.Run)}, {Name(e.Step)}, {Name(e.Pump)}, {Name(e.End)} }};");
            embedding = "&lyr_embedding";
        }
        var isLibrary = _module.EntryFunction is null;
        if (isLibrary)
        {
            var globalSlots = "NULL";
            var globalCount = 0;
            if (_module.Globals.Count > 0)
            {
                var (words, _) = GlobalRoots();
                if (words.Count > 0) { globalSlots = "lyr_global_refs"; globalCount = words.Count; }
            }
            var cIfaces = Enumerable.Range(0, _module.Types.Count)
                .Where(i => _module.Types[i].IsInterface && _module.Types[i].IsCLayout)
                .OrderBy(i => _module.Types[i].Name, StringComparer.Ordinal)
                .ThenBy(i => i)
                .ToList();
            text.AppendLine();
            text.AppendLine("/* the module descriptor */");
            text.AppendLine($"static void lyr_library_start(void) {{ {GlobalStart()}}}");
            text.AppendLine($"static void lyr_library_stop(void) {{ {GlobalStop()}}}");
            if (cIfaces.Count > 0)
            {
                text.AppendLine("static const LyrIfaceStamp lyr_iface_stamps[] = {");
                foreach (var i in cIfaces)
                {
                    var def = _module.Types[i];
                    var escaped = def.Name.Replace("\\", "\\\\").Replace("\"", "\\\"");
                    var hash = AbiStamp.HashInterface(_module.Types, i);
                    text.AppendLine($"    {{ \"{escaped}\", UINT64_C(0x{hash:x16}) }},");
                }
                text.AppendLine("};");
            }
            var ifaceCount = cIfaces.Count;
            var ifaceStampsExpr = cIfaces.Count > 0 ? "lyr_iface_stamps" : "NULL";
            text.AppendLine($"static LyrModule lyr_module = {{ 0, lyr_library_start, lyr_library_stop, {globalSlots}, {globalCount}, {embedding}, \"library\", LYR_ABI_VERSION, {ifaceCount}, {ifaceStampsExpr} }};");
            text.AppendLine("LYRIC_API LyrModule *lyr_get_module(void) { return &lyr_module; }");
        }
        if (_module.Exports.Count == 0) return text.ToString();
        text.AppendLine();
        text.AppendLine("/* the exports */");
        foreach (var export in _module.Exports) text.Append(Export(export, isLibrary, embedding));
        return text.ToString();
    }

    /// <summary>One export: its frame — C's values in, the function's result and error out —, the
    /// body its task runs, and the wrapper C calls.</summary>
    private string Export(IrExport export, bool isLibrary, string embedding)
    {
        var target = _module.Functions[export.Function.Value];
        var environment = TakesEnvironment(target) ? 1 : 0;
        var parameters = target.Locals.Skip(environment).Take(target.ParamCount - environment).ToList();
        var signature = parameters.Select((p, i) => $"{CAbiType(p.Type, export.Params[i])} lyr_a{i}").ToList();
        var returns = !IsVoid(target.ReturnType);
        var frame = $"lyr_xf_{export.Symbol}";
        var fields = string.Concat(parameters.Select((p, i) => $" {CAbiType(p.Type, export.Params[i])} a{i};"))
                     + (returns ? $" {Declare(target.ReturnType, "r")};" : "")
                     + (export.Throws ? " LyrErr *e;" : "");
        var arguments = (environment == 1 ? ["NULL"] : Array.Empty<string>())
            .Concat(parameters.Select((p, i) => ComingIn($"f->a{i}", p.Type, export.Params[i]))).ToList();
        if (export.Throws)
        {
            if (returns) signature.Add($"{CAbiType(target.ReturnType, export.Return)} *lyr_out");
            arguments.Add("&f->e");
        }
        var call = $"{FunctionName(target.Name)}({string.Join(", ", arguments)})";
        var text = new StringBuilder();
        text.AppendLine($"typedef struct {{{(fields.Length == 0 ? " uint8_t none;" : fields)} }} {frame};");
        var (message, cause) = ReportNames();
        text.AppendLine($"static void lyr_xb_{export.Symbol}(void *lyr_p) {{ {frame} *f = lyr_p; "
                        + (returns ? $"f->r = {call}; " : $"{call}; ")
                        + (export.Throws ? $"if (LYR_UNLIKELY(f->e != NULL)) lyr_export_keep_error(f->e, {message}, {cause}); " : "")
                        + "}");
        var body = new StringBuilder($"{frame} f = {{0}}; ");
        for (var i = 0; i < parameters.Count; i++) body.Append($"f.a{i} = lyr_a{i}; ");
        body.Append(isLibrary
            ? $"LyrStatus lyr_s = lyr_module_export_call(&lyr_module, lyr_xb_{export.Symbol}, &f, {(export.Throws ? 1 : 0)}); "
            : $"LyrStatus lyr_s = lyr_export_call(NULL, {embedding}, lyr_xb_{export.Symbol}, &f, {(export.Throws ? 1 : 0)}); ");
        if (export.Throws)
            body.Append("if (lyr_s != LYR_OK) return lyr_s; if (LYR_UNLIKELY(f.e != NULL)) return LYR_ERROR; "
                        + (returns ? $"*lyr_out = {CrossingOut("f.r", target.ReturnType, export.Return)}; " : "") + "return LYR_OK; ");
        else body.Append("(void)lyr_s; " + (returns ? $"return {CrossingOut("f.r", target.ReturnType, export.Return)}; " : ""));
        var result = export.Throws ? "LyrStatus" : CAbiType(target.ReturnType, export.Return);
        text.AppendLine($"LYRIC_API {result} {export.Symbol}({(signature.Count == 0 ? "void" : string.Join(", ", signature))}) {{ {body}}}");
        return text.ToString();
    }

    /// <summary>The runtime's start around the program's main function, as a task under std.task's
    /// loop where the program waits.</summary>
    private string RunMain(string program) =>
        _module.TaskMain is { } loop
            ? $"lyr_run_main_task(argc, argv, {program}, {FunctionName(_module.Functions[loop.Value].Name)})"
            : $"lyr_run_main(argc, argv, {program})";

    /// <summary>Whether an error can end the program: <c>main</c> throws, or a
    /// <c>try!</c> panics with an error's message. Asked of the whole module, so every
    /// unit agrees on whether the adapters exist.</summary>
    private bool ErrorsEndTheProgram() =>
        _module.EntryFunction is { } entry && _module.Functions[entry.Value].Throws
        || _module.Functions.Any(f => f.Blocks.Any(b => b.Terminator is PanicError));

    /// <summary><c>std.core</c>'s <c>Error</c> with the slots the report calls, or -1 where no type
    /// of the program conforms — nothing can be thrown then, and the report gets no members.</summary>
    private (int Index, int Message, int Cause) ErrorSlots()
    {
        var index = Enumerable.Range(0, _module.Types.Count).FirstOrDefault(i =>
            _module.Types[i].IsInterface && _module.Types[i].Name == "Error" && _module.Types[i].Module == "std.core", -1);
        if (index < 0 || !_module.Impls.Any(r => r.Interface.Value == index)) return (-1, -1, -1);
        var slots = _module.Types[index].MethodSlots;
        var message = Array.IndexOf(slots, "message");
        var cause = Array.IndexOf(slots, "cause");
        return message < 0 || cause < 0 ? (-1, -1, -1) : (index, message, cause);
    }

    /// <summary>The adapters the runtime calls, or <c>NULL</c> for each where there are none.</summary>
    private (string Message, string Cause) ReportNames() =>
        ErrorSlots().Index < 0 ? ("NULL", "NULL") : ("lyr_error_message", "lyr_error_cause");

    /// <summary>
    /// The two members of <c>Error</c> the runtime calls: <c>message()</c> and
    /// <c>cause()</c>, each through the value's own table. External, so an instance's unit that
    /// panics with an error reaches the module's definition.
    /// </summary>
    private string ReportAdapters(bool define)
    {
        var (index, message, cause) = ErrorSlots();
        if (index < 0) return "";
        var text = new StringBuilder();
        text.AppendLine("/* the members of Error the runtime reports through */");
        if (!define)
        {
            text.AppendLine("const LyrStr *lyr_error_message(LyrIface e);");
            text.AppendLine("int lyr_error_cause(LyrIface e, LyrIface *next);");
            return text.ToString();
        }
        var causeType = SlotSignatures(index)[cause].Return;
        text.AppendLine($"const LyrStr *lyr_error_message(LyrIface e) {{ return ((const {VtType(index)} *)e.vt)->s{message}(e); }}");
        text.AppendLine($"int lyr_error_cause(LyrIface e, LyrIface *next) {{ {CType(causeType)} c = ((const {VtType(index)} *)e.vt)->s{cause}(e); "
            + "*next = c.value; return c.has; }");
        return text.ToString();
    }

    // --- functions -------------------------------------------------------------------------------

    private List<IrTemp> CoalesceStorage(IrFunction function)
    {
        var n = function.Temps.Count;
        _storageNames = new string[n];
        var isStorage = new bool[n];
        var aliasSource = new int[n];
        Array.Fill(aliasSource, -1);

        foreach (var block in function.Blocks)
        {
            foreach (var op in block.Insts)
            {
                if (op is LoadField lf) aliasSource[lf.Dest.Value] = lf.Object.Value;
                else if (op is OptGet og) aliasSource[og.Dest.Value] = og.Option.Value;
                else if (op is AddrField af) aliasSource[af.Dest.Value] = af.Object.Value;
                else if (op is LoadPlace lp) aliasSource[lp.Dest.Value] = lp.Place.Value;
                else if (op is MakeSlice ms) aliasSource[ms.Dest.Value] = ms.Array.Value;
                else if (op is AddrElem ae) aliasSource[ae.Dest.Value] = ae.Array.Value;
                else if (op is DataAddress da) aliasSource[da.Dest.Value] = da.Value.Value;
                else if (op is EnumAs ea && !(_variants.TryGetValue(ea.Variant.Value, out var vi) && IsWordEnum(vi.Enum)))
                    aliasSource[ea.Dest.Value] = ea.Value.Value;

                if (IrShape.DestOf(op) is { } dest && IsAggregate(TypeOf(dest))
                    && op is not (LoadLocal or LoadField or LoadGlobal or LoadPlace or OptGet))
                    isStorage[dest.Value] = true;
            }
        }

        int RootAlias(int id)
        {
            var cur = id;
            var steps = 0;
            while (cur >= 0 && aliasSource[cur] >= 0 && steps++ < n) cur = aliasSource[cur];
            return cur;
        }

        var blockIndex = new Dictionary<int, int>(function.Blocks.Count);
        for (var i = 0; i < function.Blocks.Count; i++) blockIndex[function.Blocks[i].Id.Value] = i;
        var liveIn = Enumerable.Range(0, function.Blocks.Count).Select(_ => new HashSet<int>()).ToArray();
        var liveOut = Enumerable.Range(0, function.Blocks.Count).Select(_ => new HashSet<int>()).ToArray();
        var interfere = Enumerable.Range(0, n).Select(_ => new HashSet<int>()).ToArray();

        bool changed;
        do
        {
            changed = false;
            for (var bi = function.Blocks.Count - 1; bi >= 0; bi--)
            {
                var block = function.Blocks[bi];
                liveOut[bi].Clear();
                if (block.Terminator is { } term)
                    foreach (var succ in IrShape.SuccessorsOf(term))
                        if (blockIndex.TryGetValue(succ.Value, out var si))
                            liveOut[bi].UnionWith(liveIn[si]);

                var live = new HashSet<int>(liveOut[bi]);
                if (block.Terminator is { } t)
                    foreach (var opnd in IrShape.OperandsOf(t))
                    {
                        var r = RootAlias(opnd.Value);
                        if (r >= 0 && isStorage[r]) live.Add(r);
                    }
                for (var ii = block.Insts.Count - 1; ii >= 0; ii--)
                {
                    var op = block.Insts[ii];
                    if (IrShape.DestOf(op) is { } d && isStorage[d.Value]) live.Remove(d.Value);
                    foreach (var opnd in IrShape.OperandsOf(op))
                    {
                        var r = RootAlias(opnd.Value);
                        if (r >= 0 && isStorage[r]) live.Add(r);
                    }
                }
                if (!live.SetEquals(liveIn[bi]))
                {
                    liveIn[bi] = live;
                    changed = true;
                }
            }
        } while (changed);

        for (var bi = 0; bi < function.Blocks.Count; bi++)
        {
            var block = function.Blocks[bi];
            var live = new HashSet<int>(liveOut[bi]);
            if (block.Terminator is { } t)
                foreach (var opnd in IrShape.OperandsOf(t))
                {
                    var r = RootAlias(opnd.Value);
                    if (r >= 0 && isStorage[r]) live.Add(r);
                }
            for (var ii = block.Insts.Count - 1; ii >= 0; ii--)
            {
                var op = block.Insts[ii];
                if (IrShape.DestOf(op) is { } d && isStorage[d.Value])
                {
                    foreach (var other in live)
                        if (other != d.Value) { interfere[d.Value].Add(other); interfere[other].Add(d.Value); }
                    live.Remove(d.Value);
                }
                foreach (var opnd in IrShape.OperandsOf(op))
                {
                    var r = RootAlias(opnd.Value);
                    if (r >= 0 && isStorage[r]) live.Add(r);
                }
            }
        }

        var slots = new List<IrTemp>();
        var slotMembers = new List<List<int>>();
        var byType = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < n; i++)
        {
            if (!isStorage[i]) continue;
            var ctype = CType(function.Temps[i].Type);
            if (!byType.TryGetValue(ctype, out var candidates)) byType[ctype] = candidates = [];
            var chosen = -1;
            foreach (var slotIdx in candidates)
            {
                if (!slotMembers[slotIdx].Any(m => interfere[i].Contains(m))) { chosen = slotIdx; break; }
            }
            if (chosen < 0)
            {
                chosen = slots.Count;
                slots.Add(function.Temps[i]);
                slotMembers.Add([]);
                candidates.Add(chosen);
            }
            slotMembers[chosen].Add(i);
            _storageNames[i] = $"t{slots[chosen].Id.Value}_s";
        }
        return slots;
    }

    private string Function(IrFunction function)
    {
        _function = function;
        _file = null;
        _fn = new StringBuilder();
        _open = false;
        var head = FirstSpan(function);
        if (head != default) Directive(head);
        _fn.Append(Signature(function)).AppendLine(" {");
        _next = head == default ? 0 : _sources.LocateStart(head).Line + 1;
        var prologue = _fn.Length;

        var storageSlots = CoalesceStorage(function);
        var wordEnumReads = function.Blocks.SelectMany(b => b.Insts).OfType<EnumAs>()
            .Where(a => _variants.TryGetValue(a.Variant.Value, out var vi)
                        && IsWordEnum(vi.Enum)
                        && _module.Types[a.Variant.Value].FieldTypes.Length > 1)
            .ToList();

        var frameBytes = function.Locals.Select(l => l.Type)
            .Concat(storageSlots.Select(s => s.Type))
            .Concat(wordEnumReads.Select(a => (IrType)new IrStructType(a.Variant)))
            .Concat(function.Temps.Where(t => !IsAggregate(t.Type)).Select(t => t.Type))
            .Where(t => !IsVoid(t))
            .Sum(t => t is IrInlineArrayType or IrStructType or IrEnumType or IrOptionalType ? (long)LayoutOf(t).Size : 16);
        if (frameBytes > StackCheckedFrame)
            _fn.AppendLine($"    LYR_STACK_CHECK_FRAME({(_optimized ? frameBytes : frameBytes * 2)});");
        else if (function.Blocks.Any(b => b.Insts.Any(i => i is Call or CallImport or CallIndirect or CallVirt)))
            _fn.AppendLine("    LYR_STACK_CHECK();");

        if (TakesEnvironment(function))
        {
            _fn.AppendLine($"    {Declare(function.Locals[0].Type, LocalName(function, function.Locals[0]))} = ({CType(function.Locals[0].Type)})lyr_env;");
            if (!function.Throws) _fn.AppendLine("    (void)lyr_err;");
        }
        // What the compiler declares for itself — the temporaries, their storage, the locals the
        // lowering made ('$match0'), the error in flight — is LYR_NODEBUG: a debugger hides it
        // anyway, and the debug-info passes spent most of an optimized large function's compile
        // time on where each of them lives.
        foreach (var local in function.Locals.Skip(function.ParamCount))
            _fn.AppendLine($"    {(IsSynthetic(local) ? "LYR_NODEBUG " : "")}{Declare(local.Type, LocalName(function, local))} = {Zero(local.Type)};");
        if (UsesErrors(function)) _fn.AppendLine("    LYR_NODEBUG LyrErr *lyr_e = NULL;");
        foreach (var stash in function.Blocks.SelectMany(b => b.Insts).OfType<StashError>().Select(s => s.Stash).Distinct().Order())
            _fn.AppendLine($"    LYR_NODEBUG LyrErr *lyr_s{stash} = NULL;");
        foreach (var slot in storageSlots)
            _fn.AppendLine($"    LYR_NODEBUG {CType(slot.Type)} {Storage(slot.Id)} = {{0}};");
        foreach (var read in wordEnumReads)
            _fn.AppendLine($"    LYR_NODEBUG {StructName(read.Variant)} t{read.Dest.Value}_v = {{0}};");
        foreach (var temp in function.Temps)
        {
            if (IsVoid(temp.Type)) continue;
            if (IsAggregate(temp.Type))
                _fn.AppendLine($"    LYR_NODEBUG {CType(temp.Type)} *{Temp(temp.Id)} = {(_storageNames[temp.Id.Value] is not null ? $"&{Storage(temp.Id)}" : "NULL")};");
            else _fn.AppendLine($"    LYR_NODEBUG {Declare(temp.Type, Temp(temp.Id))} = {Zero(temp.Type)};");
        }

        // A loop polls at its head, the target of a jump from where the loop's body ends —
        // every LYR_POLL_EVERY passes, counted down in a local of the function (the flag read at
        // every pass cost a loop without a call a tenth of its time).
        var loopHeads = LoopHeads(function);
        if (loopHeads.Count > 0 || function.Blocks.Any(b => b.Insts.Any(i => i is StripBlock)))
            _fn.AppendLine("    LYR_NODEBUG uint32_t lyr_poll = LYR_POLL_EVERY;");

        if (function.Blocks.Count > 0 && function.Blocks[0].Id != function.Entry)
            _fn.AppendLine($"    goto bb{function.Entry.Value};");

        // The prologue at the function's own line: C counts on from a #line, and the locals zeroed
        // below the signature took the lines of the statements after it — a breakpoint on one of
        // those stopped before the locals had a value. Several declarations to a line, so that one
        // directive serves them all.
        if (head != default)
        {
            var written = _fn.ToString(prologue, _fn.Length - prologue);
            _fn.Length = prologue;
            var line = _sources.LocateStart(head).Line;
            var chunk = new StringBuilder();
            void Flush()
            {
                if (chunk.Length == 0) return;
                _fn.AppendLine($"#line {line}").AppendLine(chunk.ToString());
                chunk.Clear();
            }
            foreach (var text in written.Split('\n'))
                if (text.TrimEnd('\r') is { Length: > 0 } code)
                {
                    if (chunk.Length > 0 && chunk.Length + code.Length > PrologueLine) Flush();
                    chunk.Append(chunk.Length == 0 ? code : " " + code.TrimStart());
                }
            Flush();
            _next = line + 1;
        }

        foreach (var block in function.Blocks)
        {
            var label = loopHeads.Contains(block.Id.Value) ? $"bb{block.Id.Value}:; LYR_LOOP_POLL(lyr_poll);" : $"bb{block.Id.Value}:;";
            var first = block.Insts.Count > 0 ? block.Insts[0].Span : block.Terminator?.Span ?? default;
            // the label stands before the block's first statement, on its line when it has a position
            if (first == default)
            {
                Statement(default, label);
                label = "";
            }
            foreach (var inst in block.Insts)
            {
                var text = Instruction(inst);
                if (text.Length == 0) continue; // a marker for the passes, no code
                Statement(inst.Span, label.Length > 0 ? label + " " + text : text);
                label = "";
            }
            if (block.Terminator is { } terminator)
            {
                Statement(terminator.Span, label.Length > 0 ? label + " " + Terminator(terminator) : Terminator(terminator));
                label = "";
            }
            if (label.Length > 0) Statement(default, label);
        }
        _fn.AppendLine("}");
        _fn.AppendLine();
        return _fn.ToString();
    }

    /// <summary>The locals of a frame beyond which a function checks its stack with their size: a
    /// quarter of the reserve the runtime keeps below the bound (<c>LYR_STACK_RESERVE</c>, 16 KiB),
    /// so that a function that does not check never reaches past it.</summary>
    private const long StackCheckedFrame = 4096;

    /// <summary>The heads of the function's loops, where a poll catches every turn: the blocks a jump
    /// closes a loop at (<see cref="LoopEdges"/>) — except those a strip-mined loop polls for in its
    /// own instruction, once per block of passes.</summary>
    private static HashSet<int> LoopHeads(IrFunction function)
    {
        var heads = LoopEdges.Heads(function);
        heads.RemoveWhere(id => function.Blocks[id].Insts is [CountedLoopHead { Mined: true }, ..]);
        return heads;
    }

    private static Span FirstSpan(IrFunction function)
    {
        foreach (var block in function.Blocks)
        {
            if (block.Insts.Count > 0) return block.Insts[0].Span;
            if (block.Terminator is { } t && t.Span != default) return t.Span;
        }
        return default;
    }

    /// <summary>The longest line of declarations a prologue is written in.</summary>
    private const int PrologueLine = 120;

    /// <summary>The number C gives the next physical line of the function: the last directive's
    /// line, counted on by every line written since.</summary>
    private int _next;

    /// <summary>The source line of the statements on the last physical line, which may take more
    /// statements of that line; <c>null</c> when it may not.</summary>
    private int? _openLine;

    /// <summary>Whether the last physical line of the function is a line of statements that
    /// takes another from the same source line.</summary>
    private bool _open;

    /// <summary>
    /// A statement at its source position, so that the debugger, the profiler and the backtrace
    /// show the <c>.lyr</c> line, never the C. A <c>#line</c> numbers only the line that follows
    /// it, and C counts on from there, so the directive is written where the line the statement
    /// wants is not the one C would give it anyway: a statement from the line of the one before
    /// stands on the same physical line, one from the next line follows on a line of its own, and
    /// only a jump — a loop's head, a branch's far side, another file — asks for a directive.
    /// The file name goes only where it changes. A statement without a position inherits what C
    /// counts, and takes no more statements.
    /// </summary>
    private void Statement(Span span, string text)
    {
        if (span == default)
        {
            _fn.Append("    ").AppendLine(text);
            _next += 1 + text.Count(c => c == '\n');
            _open = false;
            return;
        }
        var line = _sources.LocateStart(span).Line;
        if (_open && span.File == _file && _openLine == line)
        {
            // one physical line more of the same source line: back over the line's end
            _fn.Length -= Environment.NewLine.Length;
            _fn.Append(' ').AppendLine(text);
            _open = !text.Contains('\n');
            if (text.Contains('\n')) _next += text.Count(c => c == '\n');
            return;
        }
        if (span.File != _file || line != _next) Directive(span);
        _fn.Append("    ").AppendLine(text);
        var extra = text.Count(c => c == '\n');
        _next = line + 1 + extra;
        _open = extra == 0;
        _openLine = line;
    }

    /// <summary>The <c>#line</c> that gives the next physical line the source line of
    /// <paramref name="span"/>.</summary>
    private void Directive(Span span)
    {
        var position = _sources.LocateStart(span);
        if (span.File != _file)
        {
            _file = span.File;
            _fn.AppendLine($"#line {position.Line} \"{SourcePath(span.File).Replace("\\", "\\\\").Replace("\"", "\\\"")}\"");
        }
        else _fn.AppendLine($"#line {position.Line}");
        _next = position.Line;
    }

    /// <summary>The path a <c>#line</c> names: a standard-library source relative to the
    /// library's parent directory, with forward slashes; anything else as the source manager
    /// has it.</summary>
    private string SourcePath(FileId file)
    {
        var path = _sources.GetPath(file);
        if (_stdlibRoot is null) return path;
        var full = Path.IsPathRooted(path) ? Path.GetFullPath(path) : path;
        var parent = Path.GetDirectoryName(_stdlibRoot) ?? "";
        if (!full.StartsWith(_stdlibRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !full.StartsWith(_stdlibRoot + '/', StringComparison.Ordinal)) return path;
        return Path.GetRelativePath(parent, full).Replace('\\', '/');
    }

    private string Instruction(IrOp op) => op switch
    {
        Const { Value: ArrayConst array, Shared: true } c => SharedArray(c, array),
        Const { Value: ArrayConst array } c => StaticArray(c, array),
        Const c => $"{Temp(c.Dest)} = {Constant(c.Value, c.Type)};",
        BinOp b => $"{Temp(b.Dest)} = {Binary(b)};",
        UnOp u => $"{Temp(u.Dest)} = {Unary(u)};",
        Lyric.Ir.Convert v => $"{Temp(v.Dest)} = {Conversion(v)};",
        // The receiver of a struct method is already the place; every other struct local is
        // storage, and its temp aliases it.
        LoadLocal l when IsReceiverPlace(l.Local) => $"{Temp(l.Dest)} = {Local(l.Local)};",
        LoadLocal l => IsAggregate(l.Type)
            ? $"{Temp(l.Dest)} = &{Local(l.Local)};"
            : $"{Temp(l.Dest)} = {Local(l.Local)};",
        StoreLocal s when IsReceiverPlace(s.Local) => $"*{Local(s.Local)} = {Value(s.Value)};",
        StoreLocal s => $"{Local(s.Local)} = {Value(s.Value)};",
        // A global is storage like a local: an aggregate is aliased in place, anything else read.
        LoadGlobal l => IsAggregate(l.Type)
            ? $"{Temp(l.Dest)} = &{GlobalName(l.Global.Value)};"
            : $"{Temp(l.Dest)} = {GlobalName(l.Global.Value)};",
        StoreGlobal g => $"{GlobalName(g.Global.Value)} = {Value(g.Value)};",
        // Places. The receiver of a struct method already is one.
        AddrLocal a => IsReceiverPlace(a.Local)
            ? $"{Temp(a.Dest)} = {Local(a.Local)};"
            : $"{Temp(a.Dest)} = &{Local(a.Local)};",
        AddrField a => $"{Temp(a.Dest)} = &{Temp(a.Object)}->{Field(a.Type, a.Field)};",
        AddrElem a => $"LYR_CHECK_INDEX({Temp(a.Index)}, {Length(a.Array)}); "
            + $"{Temp(a.Dest)} = &{Elements(a.Array, a.Element)}[{Temp(a.Index)}];",
        AddrGlobal a => $"{Temp(a.Dest)} = &{GlobalName(a.Global.Value)};",
        // A struct temp aliases the value where it lies, as it aliases a local.
        LoadPlace l => IsAggregate(l.Type)
            ? $"{Temp(l.Dest)} = {Temp(l.Place)};"
            : $"{Temp(l.Dest)} = *{Temp(l.Place)};",
        StorePlace s => StoreThrough(s),
        Call call => Assign(call.Dest, $"{FunctionName(_module.Functions[call.Target.Value].Name)}({Arguments(_module.Functions[call.Target.Value], call.Args)}"
            + $"{SlotArgument(_module.Functions[call.Target.Value], call.Args.Length)})"),
        CallImport call when Intrinsics.IsForeign(_module.Imports[call.Target.Value].Name) => ForeignCall(call),
        CCallback cb => $"{Temp(cb.Dest)} = (void *)&{TrampolineName(_module.Functions[cb.Function.Value])};",
        CallCPointer cp => CPointerCall(cp),
        RootClosure r => $"{Temp(r.Dest)} = lyr_ffi_closure_root((void *){Temp(r.Closure)}.fn, {Temp(r.Closure)}.env);",
        RootObject r => $"{Temp(r.Dest)} = (uint64_t)(uintptr_t)lyr_root_new({Temp(r.Value)});",
        RootedObject r => $"{Temp(r.Dest)} = ({CType(r.Type)})lyr_ffi_rooted((uint64_t){Temp(r.Root)}, &{DescriptorName(r.Type.Type)});",
        CClosureCallback c => $"{Temp(c.Dest)} = (void *)&{ClosureTrampolineName(c)};",
        CallImport call => Assign(call.Dest, RuntimeCall(call)),
        NewObject { Result: IrRefType r } n => $"{Temp(n.Dest)} = ({CType(r)})lyr_alloc(&{DescriptorName(r.Type)});",
        NewObject n => $"{Storage(n.Dest)} = ({CType(n.Result)}){{0}}; {Temp(n.Dest)} = &{Storage(n.Dest)};",
        StructCopy c => $"{Storage(c.Dest)} = *{Temp(c.Value)}; {Temp(c.Dest)} = &{Storage(c.Dest)};",
        CopyValue c => $"{Storage(c.Dest)} = *{Temp(c.Value)}; {Temp(c.Dest)} = &{Storage(c.Dest)};",
        // An inline array: its storage filled element by element, or from one value.
        // An interface value: an object as it is; a value copied into a fresh box. The
        // call goes through the table the value carries, by slot.
        MakeInterface m when _module.Types[m.Concrete.Value].IsClass =>
            $"{Temp(m.Dest)} = (LyrIface){{ {Temp(m.Value)}, &{VtName(m.Concrete.Value, m.Interface.Value)} }};",
        MakeInterface m =>
            $"{{ {BoxName(m.Concrete.Value)} *lyr_box = lyr_alloc(&{BoxDesc(m.Concrete.Value)}); lyr_box->value = {Value(m.Value)}; "
            + $"{Temp(m.Dest)} = (LyrIface){{ lyr_box, &{VtName(m.Concrete.Value, m.Interface.Value)} }}; }}",
        CallVirt c when _module.Types[c.Interface.Value] is { IsCLayout: true, SlotCParams: { } scp, SlotCReturns: { } scr } =>
            ComingBack(
                $"((const {VtType(c.Interface.Value)} *){Temp(c.Args[0])}.vt)->s{c.Slot}({Value(c.Args[0])}"
                + $"{string.Concat(c.Args.Skip(1).Select((arg, idx) => ", " + CrossingOut(Value(arg), TypeOf(arg), scp[c.Slot][idx])))})",
                c.Dest, scr[c.Slot]),
        CallVirt c => Assign(c.Dest, $"((const {VtType(c.Interface.Value)} *){Temp(c.Args[0])}.vt)->s{c.Slot}({string.Join(", ", c.Args.Select(Value))}"
            + $"{ErrorArgument(SlotThrows(c.Interface.Value, c.Slot), c.Args.Length)})"),
        // The in-flight error's value, and the clause that takes it.
        CurrentError e => $"{Temp(e.Dest)} = lyr_e->value;",
        ClearError => "lyr_e = NULL;",
        // A defer body with an error in flight: set aside, back, or the body's own appended
        // to it as suppressed — the first wins.
        StashError s => $"lyr_s{s.Stash} = lyr_e; lyr_e = NULL;",
        RestoreError r => $"lyr_e = lyr_s{r.Stash};",
        SuppressError s => $"lyr_err_suppress(lyr_s{s.Stash}, lyr_e); lyr_e = lyr_s{s.Stash};",
        // What a clause asks of the error it kept, into arrays of the program's own.
        SuppressedErrors s when s.Type is IrArrayType errors =>
            $"{Temp(s.Dest)} = lyr_err_suppressed(lyr_s{s.Stash}, &{ArrayDescriptor(errors.Element)});",
        ErrorTrace t when t.Type is IrArrayType pcs =>
            $"{Temp(t.Dest)} = lyr_err_trace(lyr_s{t.Stash}, &{ArrayDescriptor(pcs.Element)});",
        // std.core's blackBox: the value stored, and its address handed to an empty asm that
        // may read and write any memory — Google Benchmark's DoNotOptimize. An aggregate's temp
        // points at its storage: the value is stored there, and that is held.
        // a strip-mined loop's next block: its end without overflow, and the poll for its passes
        CountedLoopHead => "",
        StripBlock s => $"{Temp(s.End)} = LYR_BLOCK_END({Temp(s.Cursor)}, {Temp(s.Last)}); "
            + $"LYR_POLL_BLOCK(lyr_poll, (uint64_t){Temp(s.End)} - (uint64_t){Temp(s.Cursor)});",
        BlackBox b => Assign(b.Dest, Value(b.Value))
            + $" __asm__ volatile(\"\" : : \"r\"(&{(IsAggregate(TypeOf(b.Dest)) ? Storage(b.Dest) : Temp(b.Dest))}) : \"memory\");",
        // std.ffi's keepAlive: an empty asm that is handed the value's address and may read any
        // memory, as blackBox's. The value then has to stand there up to here, on the stack,
        // where the collector looks. A value that refers to nothing holds nothing.
        KeepAlive k when !_module.HoldsReferences(k.Type) => "",
        KeepAlive k =>
            $"__asm__ volatile(\"\" : : \"r\"(&{(IsAggregate(TypeOf(k.Value)) ? Storage(k.Value) : Temp(k.Value))}) : \"memory\");",
        // std.ffi's memory: a place at an address C gave, the size C gives a type, where an
        // array's or a slice's elements begin
        PlaceAt p => $"{Temp(p.Dest)} = ({CType(p.Type)} *)(uintptr_t){Temp(p.Address)};",
        PlaceAddress p => $"{Temp(p.Dest)} = (uint64_t)(uintptr_t){Temp(p.Place)};",
        SizeOf s => $"{Temp(s.Dest)} = (uint64_t){(s.Align ? "_Alignof" : "sizeof")}({CType(s.Type)});",
        // an empty view may have no storage: what C is handed is an address all the same
        DataAddress { NeverNull: true } d => $"{Temp(d.Dest)} = (uint64_t)(uintptr_t){Elements(d.Value, d.Element)}; "
            + $"if ({Temp(d.Dest)} == 0) {{ static _Alignas(16) unsigned char lyr_empty[16]; {Temp(d.Dest)} = (uint64_t)(uintptr_t)lyr_empty; }}",
        DataAddress d => $"{Temp(d.Dest)} = (uint64_t)(uintptr_t){Elements(d.Value, d.Element)};",
        // 'x is T': the descriptor the value's table begins with, or the conformance
        // list behind that descriptor for an interface.
        TypeTest t when _module.Types[t.Target.Value].IsInterface =>
            $"{Temp(t.Dest)} = (lyr_iface_find({DescOfIface(t.Value)}, {IfaceId(t.Target.Value)}) != NULL);",
        TypeTest t => $"{Temp(t.Dest)} = ({DescOfIface(t.Value)} == &{DescOfConcrete(t.Target.Value)});",
        Downcast d when _module.Types[d.Target.Value].IsInterface =>
            $"{Temp(d.Dest)} = (LyrIface){{ {Temp(d.Value)}.data, lyr_iface_find({DescOfIface(d.Value)}, {IfaceId(d.Target.Value)}) }};",
        Downcast d when _module.Types[d.Target.Value].IsClass =>
            $"{Temp(d.Dest)} = ({CType(d.Result)}){Temp(d.Value)}.data;",
        Downcast d => Assign(d.Dest, $"(({BoxName(d.Target.Value)} *){Temp(d.Value)}.data)->value"),
        // A function value: the code and its environment, or a thunk and no environment.
        MakeClosure m => $"{Temp(m.Dest)} = ({CType(m.Type)}){{ {CodeOf(_module.Functions[m.Target.Value])}, {(m.Environment is { } e ? Temp(e) : "NULL")} }};",
        // The slot goes with every call of a function value: the caller's own where the
        // type throws, none to write where it cannot.
        CallIndirect c => Assign(c.Dest, $"{Temp(c.Callee)}.fn({Temp(c.Callee)}.env{string.Concat(c.Args.Select(a => ", " + Value(a)))}, "
            + $"{(c.Throws ? "&lyr_e" : "NULL")})"),
        NewInline n => n.Repeat
            ? $"for (int64_t lyr_i = 0; lyr_i < {n.Length}; lyr_i++) {Storage(n.Dest)}.v[lyr_i] = {Value(n.Elements[0])}; {Temp(n.Dest)} = &{Storage(n.Dest)};"
            : $"{Storage(n.Dest)} = ({CType(TypeOf(n.Dest))}){{ .v = {{ {string.Join(", ", n.Elements.Select(Value))} }} }}; {Temp(n.Dest)} = &{Storage(n.Dest)};",
        LoadField f => IsAggregate(f.FieldType)
            ? $"{Temp(f.Dest)} = &{Temp(f.Object)}->{Field(f.Type, f.Field)};"
            : $"{Temp(f.Dest)} = {Temp(f.Object)}->{Field(f.Type, f.Field)};",
        StoreField f => Store(f),
        OptNone n => None(n.Dest),
        OptSome s => Some(s.Dest, Value(s.Value)),
        OptIsSome i when IsTagNiche(TypeOf(i.Option)) =>
            $"{Temp(i.Dest)} = (uint8_t)({Temp(i.Option)}->tag != LYR_ENUM_NONE);",
        OptIsSome i when IsAddressNiche(TypeOf(i.Option)) =>
            $"{Temp(i.Dest)} = (uint8_t)({Temp(i.Option)}->{AddressField(TypeOf(i.Option))} != 0);",
        OptIsSome i => IsNiche(TypeOf(i.Option)) || IsCFnNiche(TypeOf(i.Option))
            ? $"{Temp(i.Dest)} = (uint8_t)({Temp(i.Option)} != NULL);"
            : $"{Temp(i.Dest)} = {Temp(i.Option)}->has;",
        OptGet g => Unwrap(g),
        NewVariant v => Variant(v),
        EnumTag t => $"{Temp(t.Dest)} = (int64_t){Temp(t.Value)}->tag;",
        NewArray n => $"{Temp(n.Dest)} = lyr_alloc_array(&{ArrayDescriptor(n.Element)}, {n.Elements.Length});"
            + string.Concat(n.Elements.Select((e, i) => $" {Elements(n.Dest, n.Element)}[{i}] = {Value(e)};")),
        ArrayLen a => $"{Temp(a.Dest)} = {Length(a.Array)};",
        // A view: its bounds checked against the source, then a pointer into the
        // source's elements and a length — of an array, or of a view of one.
        MakeSlice s => (s.Chars
                ? $"LYR_CHECK_CHAR_RANGE({Elements(s.Array, s.Element)}, {Temp(s.Low)}, {Temp(s.High)}, {Length(s.Array)}); "
                : $"LYR_CHECK_RANGE({Temp(s.Low)}, {Temp(s.High)}, {Length(s.Array)}); ")
            + $"{Temp(s.Dest)} = ({CType(TypeOf(s.Dest))}){{ {Elements(s.Array, s.Element)} + {Temp(s.Low)}, {Temp(s.High)} - {Temp(s.Low)} }};",
        // An element is a place in the array: a struct element is aliased where it lies,
        // a scalar or a reference read out. The bounds check runs in every profile, except where the
        // lowering proved the index from the shape of a loop.
        LoadElem e => (e.InBounds ? "" : $"LYR_CHECK_INDEX({Temp(e.Index)}, {Length(e.Array, e.Length)}); ") + $"{Temp(e.Dest)} = "
            + (IsAggregate(e.Element) ? "&" : "") + $"{Elements(e.Array, e.Element)}[{Temp(e.Index)}];",
        StoreElem s => StoreElement(s),
        ArrayConcat c => $"{Temp(c.Dest)} = lyr_arr_concat(&{ArrayDescriptor(c.Element)}, {Temp(c.Left)}, {Temp(c.Right)});",
        ArrayRepeat r => $"{Temp(r.Dest)} = lyr_arr_repeat(&{ArrayDescriptor(r.Element)}, {Temp(r.Array)}, {Temp(r.Count)});",
        // The variant of a value whose tag was tested: its payload, in place or copied by word. A
        // variant without one has nothing to point at, and nothing reads through the pointer.
        EnumAs a => _module.Types[a.Variant.Value].FieldTypes.Length > 1
            ? (_variants.TryGetValue(a.Variant.Value, out var vi) && IsWordEnum(vi.Enum)
                ? $"t{a.Dest.Value}_v = lyr_as_{TypeToken(a.Variant.Value)}({Temp(a.Value)}); {Temp(a.Dest)} = &t{a.Dest.Value}_v;"
                : $"{Temp(a.Dest)} = &{Temp(a.Value)}->as.v{_variants[a.Variant.Value].Tag};")
            : $"{Temp(a.Dest)} = ({StructName(a.Variant)} *)(void *){Temp(a.Value)};",
        // A coroutine: made over its environment, pulled, asked whether it is done and
        // what its body returned. A yield hands the resumer the value's address in the frame —
        // a temp's own, or the storage an aggregate temp points at.
        MakeCoroutine m => StartCoroutine(m),
        ResumePull r => Pull(r),
        YieldSuspend { Dynamic: true, Value: { } y } d =>
            $"lyr_coro_yield_dynamic({(IsAggregate(TypeOf(y)) ? Temp(y) : "&" + Temp(y))}, \"{YieldKey(d.YieldType)}\");",
        YieldSuspend { Dynamic: true } d => $"lyr_coro_yield_dynamic(NULL, \"{YieldKey(d.YieldType)}\");",
        YieldSuspend { Value: { } y } => $"lyr_coro_yield_value({(IsAggregate(TypeOf(y)) ? Temp(y) : "&" + Temp(y))});",
        YieldSuspend => "lyr_coro_yield_value(NULL);",
        CoroutineDone d => $"{Temp(d.Dest)} = (uint8_t)(lyr_coro_status({Temp(d.Coroutine)}) == LYR_CORO_DONE);",
        CoroutineClosing c => $"{Temp(c.Dest)} = (uint8_t)lyr_coro_closing();",
        CoroutineClose c => Close(c),
        CoroutineResult r => $"if (lyr_coro_status({Temp(r.Coroutine)}) == LYR_CORO_DONE && lyr_coro_transfer({Temp(r.Coroutine)}) != NULL) {{ "
            + $"{Some(r.Dest, $"*({CType(r.ResultType)} *)lyr_coro_transfer({Temp(r.Coroutine)})")} }} else {{ {None(r.Dest)} }}",
        _ => throw new InvalidOperationException($"the C emitter has no case for {op.GetType().Name}; the gate let it through"),
    };

    /// <summary>A temp as a value: a struct temp points at its value.</summary>
    private string Value(TempId temp) => IsAggregate(TypeOf(temp)) ? $"*{Temp(temp)}" : Temp(temp);

    /// <summary>
    /// The value inside an optional. After a test — a narrowing, a <c>??</c>, a <c>?.</c> — it
    /// is a read and nothing more. After <c>x!</c> it is the one unwrap that can be wrong, and
    /// panics with <c>LYR-RT0004</c> at the program's line. A struct or an optional
    /// inside is aliased in place, not copied out: a narrowed <c>?Point</c> is written where it
    /// lies.
    /// </summary>
    private string Unwrap(OptGet g)
    {
        var option = Temp(g.Option);
        if (IsNiche(TypeOf(g.Option)) || IsCFnNiche(TypeOf(g.Option)))
            return g.Checked ? $"{Temp(g.Dest)} = LYR_UNWRAP({option});" : $"{Temp(g.Dest)} = {option};";
        if (IsTagNiche(TypeOf(g.Option)))
            return (g.Checked ? $"if (LYR_UNLIKELY({option}->tag == LYR_ENUM_NONE)) lyr_panic_null(); " : "")
                   + $"{Temp(g.Dest)} = {option};";
        if (IsAddressNiche(TypeOf(g.Option)))
            return (g.Checked ? $"if (LYR_UNLIKELY({option}->{AddressField(TypeOf(g.Option))} == 0)) lyr_panic_null(); " : "")
                   + $"{Temp(g.Dest)} = {option};";

        var check = g.Checked ? $"if (LYR_UNLIKELY(!{option}->has)) lyr_panic_null(); " : "";
        return IsAggregate(g.Inner)
            ? $"{check}{Temp(g.Dest)} = &{option}->value;"
            : $"{check}{Temp(g.Dest)} = {option}->value;";
    }

    /// <summary>The C of a call of the runtime: a vector operation on integers has its own macro,
    /// which the element type of the first argument tells.</summary>
    private string RuntimeCall(CallImport call)
    {
        var name = _module.Imports[call.Target.Value].Name;
        var arguments = RuntimeArguments(call);
        return call.Args.Length > 0 && TypeOf(call.Args[0]) is IrInlineArrayType { Element: var element } && !IsFloat(element)
            && Intrinsics.IntegerCall(name, _overflowChecks, arguments) is { } integer
                ? integer
                : Intrinsics.Call(name, arguments);
    }

    /// <summary>A runtime macro's arguments: the call's own, and before them, for a macro that
    /// cannot tell its result's shape from them, a value of the result's type.</summary>
    private string[] RuntimeArguments(CallImport call)
    {
        var arguments = call.Args.Select(Value).ToArray();
        return Intrinsics.TakesShape(_module.Imports[call.Target.Value].Name)
            ? [$"({CType(TypeOf(call.Dest!.Value))}){{0}}", .. arguments]
            : arguments;
    }

    private string Assign(TempId? dest, string call) => dest switch
    {
        null => $"{call};",
        { } d when IsAggregate(TypeOf(d)) => $"{Storage(d)} = {call}; {Temp(d)} = &{Storage(d)};",
        { } d => $"{Temp(d)} = {call};",
    };

    /// <summary>A value of a variant: the tag, and the payload under its name in the union. The
    /// rest of the union stays zero, so a word no variant wrote is never a stray pointer.</summary>
    private string Variant(NewVariant v)
    {
        var variant = _module.Types[v.Variant.Value];
        var tag = _variants[v.Variant.Value].Tag;
        if (_variants.TryGetValue(v.Variant.Value, out var info) && IsWordEnum(info.Enum))
        {
            if (v.Fields.Length == 0)
                return $"{Storage(v.Dest)} = ({CType(TypeOf(v.Dest))}){{ .tag = {tag} }}; {Temp(v.Dest)} = &{Storage(v.Dest)};";
            var fs = string.Join(", ", v.Fields.Select((f, i) => $".{FieldName(variant.FieldNames[i + 1])} = {Value(f)}"));
            return $"{Storage(v.Dest)} = lyr_mk_{TypeToken(v.Variant.Value)}(({StructName(v.Variant)}){{ {fs} }}); {Temp(v.Dest)} = &{Storage(v.Dest)};";
        }
        var fields = string.Join(", ", v.Fields.Select((f, i) => $".{FieldName(variant.FieldNames[i + 1])} = {Value(f)}"));
        var payload = v.Fields.Length == 0 ? "" : $", .as.v{tag} = {{ {fields} }}";
        return $"{Storage(v.Dest)} = ({CType(TypeOf(v.Dest))}){{ .tag = {tag}{payload} }}; {Temp(v.Dest)} = &{Storage(v.Dest)};";
    }

    /// <summary>The name a C function goes by in the program's C, beside its own.</summary>
    private static string ForeignName(string symbol) => "lyr_c_" + symbol;

    /// <summary>The C type of a value in the form it crosses in: C's pointers for
    /// <c>std.ffi</c>'s, an enum's integer, C's <c>bool</c>, the rest as Lyric holds it.</summary>
    private string CAbiType(IrType type, IrCForm? form) => form?.Kind switch
    {
        IrCKind.Pointer or IrCKind.OptionalPointer or IrCKind.OptionalFunction => "void *",
        IrCKind.CString or IrCKind.OptionalCString => "const char *",
        IrCKind.Enum => form.Integer!,
        IrCKind.Interface => "LyrIface",
        _ when type is IrScalarType { Kind: IrScalar.Bool } => "bool",
        _ => CType(type),
    };

    /// <summary>A variadic argument as C's default promotions make it: a <c>float32</c> a
    /// <c>double</c>, an integer narrower than <c>int</c> — <c>bool</c> and a small enum's among
    /// them — an <c>int</c>. The prototype's <c>...</c> would do the same; the cast says it.</summary>
    private static string Promoted(string crossing, IrType type, IrCForm form) => form.Kind switch
    {
        IrCKind.Enum when form.Integer is "int8_t" or "int16_t" or "uint8_t" or "uint16_t" => $"(int){crossing}",
        IrCKind.Value when type is IrScalarType { Kind: IrScalar.F32 } => $"(double){crossing}",
        IrCKind.Value when type is IrScalarType { Kind: IrScalar.I8 or IrScalar.I16 or IrScalar.U8 or IrScalar.U16 or IrScalar.Bool }
            => $"(int){crossing}",
        _ => crossing,
    };

    /// <summary>
    /// A call of a C function: each argument in its C form — a pointer from the struct that holds
    /// its address, null for an absent optional, an enum's tag as its integer —, and the result
    /// back into Lyric's: a pointer into its struct, null into <c>none</c>, an integer into the
    /// variant it stands for, or a panic where it stands for none.
    /// </summary>
    private string ForeignCall(CallImport call)
    {
        var import = _module.Imports[call.Target.Value];
        var fixedCount = import.ParamTypes.Length;
        var arguments = call.Args.Select((arg, i) =>
        {
            // past the parameters, C's variadic arguments: in their form, then as C promotes them
            var variadic = i >= fixedCount;
            var form = variadic ? call.Variadic![i - fixedCount] : import.CParams?[i];
            var crossing = CrossingOut(Value(arg), TypeOf(arg), form);
            return variadic ? Promoted(crossing, TypeOf(arg), form!) : crossing;
        });
        return ComingBack($"{ForeignName(import.Name[2..])}({string.Join(", ", arguments)})", call.Dest, import.CReturn);
    }

    private string AddressField(IrType type)
    {
        var inner = type is IrOptionalType opt ? opt.Inner : type;
        return inner is IrStructType s ? Field(s.Type, new FieldId(0)) : FieldName("address");
    }

    /// <summary>A Lyric value as C takes it, in its form: a pointer out of the struct that holds
    /// its address, null for an absent optional, an enum's tag as its integer.</summary>
    private string CrossingOut(string value, IrType type, IrCForm? form)
    {
        return form?.Kind switch
        {
            // an optional pointer is its address, 0 for none: C's null as it is
            IrCKind.Pointer or IrCKind.OptionalPointer => $"(void *)(uintptr_t)({value}).{AddressField(type)}",
            IrCKind.CString or IrCKind.OptionalCString => $"(const char *)(uintptr_t)({value}).{AddressField(type)}",
            IrCKind.OptionalFunction => value,
            // a variant given C's integer: its integer by its tag
            IrCKind.Enum when form.Values is { } values => $"({form.Integer}){EnumValues(values)}[({value}).tag]",
            IrCKind.Enum => $"({form.Integer})({value}).tag",
            _ => value,
        };
    }

    /// <summary>The integers of an enum's variants, by their tags, as a C array.</summary>
    private static string EnumValues(long[] values) =>
        $"((const int64_t[]){{ {string.Join(", ", values.Select(v => v == long.MinValue ? "INT64_MIN" : $"INT64_C({v})"))} }})";

    /// <summary>A C value as Lyric holds it, a C expression of <paramref name="type"/>: a pointer
    /// into its struct, null into <c>none</c>, an integer into its variant. <paramref name="c"/> is
    /// read twice for an optional: a name, never a call.</summary>
    private string ComingIn(string c, IrType type, IrCForm? form)
    {
        return form?.Kind switch
        {
            IrCKind.Pointer or IrCKind.CString or IrCKind.OptionalPointer or IrCKind.OptionalCString =>
                $"({CType(type)}){{ .{AddressField(type)} = (uint64_t)(uintptr_t){c} }}",
            IrCKind.OptionalFunction => c,
            IrCKind.Enum when form.Values is { } values =>
                $"({CType(type)}){{ .tag = lyr_ffi_enum_index((int64_t){c}, {EnumValues(values)}, {form.Variants}, \"{form.EnumName}\") }}",
            IrCKind.Enum => $"({CType(type)}){{ .tag = lyr_ffi_enum_tag((int64_t){c}, {form.Variants}, \"{form.EnumName}\") }}",
            _ => c,
        };
    }

    /// <summary>The call <paramref name="c"/> of a C function, its result into
    /// <paramref name="dest"/> as Lyric holds it.</summary>
    private string ComingBack(string c, TempId? result, IrCForm? form)
    {
        if (result is not { } dest) return $"{c};";
        var type = CType(TypeOf(dest));
        return form?.Kind switch
        {
            IrCKind.Pointer or IrCKind.CString or IrCKind.OptionalPointer or IrCKind.OptionalCString =>
                $"{Storage(dest)} = ({type}){{ .{AddressField(TypeOf(dest))} = (uint64_t)(uintptr_t){c} }}; {Temp(dest)} = &{Storage(dest)};",
            IrCKind.Enum => $"{Storage(dest)} = {ComingIn(c, TypeOf(dest), form)}; {Temp(dest)} = &{Storage(dest)};",
            IrCKind.OptionalFunction => Assign(dest, $"(void *){c}"),
            _ => Assign(dest, c),
        };
    }

    /// <summary>A call through a C function's pointer: the address cast to the function's C type,
    /// then as a call of an <c>extern "C"</c> function.</summary>
    private string CPointerCall(CallCPointer call)
    {
        var parameters = call.ParamTypes.Length == 0 ? "void"
            : string.Join(", ", call.ParamTypes.Select((t, i) => CAbiType(t, call.Params[i])));
        var callee = $"(({CAbiType(call.ReturnType, call.Return)} (*)({parameters}))(uintptr_t){Temp(call.Callee)})";
        var arguments = call.Args.Select((arg, i) => CrossingOut(Value(arg), TypeOf(arg), call.Params[i]));
        return ComingBack($"{callee}({string.Join(", ", arguments)})", call.Dest, call.Return);
    }

    /// <summary>The trampoline C calls for a Lyric function: C's values into Lyric's, the call, the
    /// result back — between the runtime's two marks that C's frames lie below.</summary>
    private string Trampoline(CCallback callback)
    {
        var target = _module.Functions[callback.Function.Value];
        var environment = TakesEnvironment(target) ? 1 : 0;
        var parameters = target.Locals.Skip(environment).Take(target.ParamCount - environment).ToList();
        var signature = parameters.Count == 0 ? "void"
            : string.Join(", ", parameters.Select((p, i) => $"{CAbiType(p.Type, callback.Params[i])} lyr_a{i}"));
        var arguments = (environment == 1 ? ["NULL"] : Array.Empty<string>())
            .Concat(parameters.Select((p, i) => ComingIn($"lyr_a{i}", p.Type, callback.Params[i])));
        var call = $"{FunctionName(target.Name)}({string.Join(", ", arguments)})";
        var returned = CAbiType(target.ReturnType, callback.Return);
        var body = IsVoid(target.ReturnType)
            ? $"lyr_ffi_callback_enter(); {call}; lyr_ffi_callback_leave();"
            : $"lyr_ffi_callback_enter(); {CType(target.ReturnType)} lyr_r = {call}; lyr_ffi_callback_leave(); "
              + $"return {CrossingOut("lyr_r", target.ReturnType, callback.Return)};";
        return $"static {returned} {TrampolineName(target)}({signature}) {{ {body} }}";
    }

    private string TrampolineName(IrFunction target) => "lyr_cb_" + Token(target.Name);

    /// <summary>The trampoline of a <c>Callback</c>: one per closure type and userdata place.</summary>
    private string ClosureTrampolineName(CClosureCallback c) => $"lyr_cbc_{Mangle(c.Closure)}_{c.Userdata}";

    /// <summary>The trampoline C calls for a <c>Callback</c>: the closure out of the userdata, C's
    /// values into Lyric's, the call through the closure's code with its environment, the result back
    /// — between the marks that count C's frames, as a function's trampoline.</summary>
    private string ClosureTrampoline(CClosureCallback c)
    {
        var signature = string.Join(", ", c.ParamTypes.Select((t, i) => $"{CAbiType(t, c.Params[i])} lyr_a{i}"));
        var arguments = c.ParamTypes.Select((t, i) => (t, i)).Where(p => p.i != c.Userdata)
            .Select(p => ComingIn($"lyr_a{p.i}", p.t, c.Params[p.i]));
        var closure = $"(({CType(c.Closure)}){{ ({CodePointer(c.Closure, "")})lyr_c->code, lyr_c->env }})";
        var call = $"{closure}.fn({closure}.env{string.Concat(arguments.Select(a => ", " + a))}, NULL)";
        var head = $"lyr_ffi_callback_enter(); LyrFfiClosure *lyr_c = lyr_ffi_closure_of((void *)lyr_a{c.Userdata});";
        if (!IsVoid(c.ReturnType))
            return $"static {CAbiType(c.ReturnType, c.Return)} {ClosureTrampolineName(c)}({signature}) {{ {head} "
                   + $"{CType(c.ReturnType)} lyr_r = {call}; lyr_ffi_callback_leave(); return {CrossingOut("lyr_r", c.ReturnType, c.Return)}; }}";

        // One that returns nothing may be called on a thread Lyric does not run: what C passed goes,
        // copied, to the thread that made the Callback, which runs it in its scheduler's next turn.
        var name = ClosureTrampolineName(c);
        var fields = string.Concat(c.ParamTypes.Select((t, i) => $" {CAbiType(t, c.Params[i])} lyr_a{i};"));
        var queued = c.ParamTypes.Select((t, i) => (t, i)).Where(p => p.i != c.Userdata)
            .Select(p => ComingIn($"lyr_q->lyr_a{p.i}", p.t, c.Params[p.i]));
        var queuedCall = $"{closure}.fn({closure}.env{string.Concat(queued.Select(a => ", " + a))}, NULL)";
        var copies = string.Concat(c.ParamTypes.Select((_, i) => $" lyr_q->lyr_a{i} = lyr_a{i};"));
        var holder = $"typedef struct {{{fields} }} {name}_call;";
        var run = $"static void {name}_run(void *lyr_p) {{ {name}_call *lyr_q = lyr_p; "
                  + $"LyrFfiClosure *lyr_c = lyr_ffi_closure_of((void *)lyr_q->lyr_a{c.Userdata}); {queuedCall}; }}";
        var away = $"if (!lyr_thread_attached()) {{ {name}_call *lyr_q = lyr_ffi_call_alloc(sizeof *lyr_q);" + copies
                   + $" lyr_ffi_enqueue(lyr_ffi_closure_of((void *)lyr_a{c.Userdata})->owner, {name}_run, lyr_q); return; }}";
        return $"{holder}\n{run}\n"
               + $"static void {name}({signature}) {{ {away} {head} {call}; lyr_ffi_callback_leave(); }}";
    }

    private string Arguments(IrFunction callee, TempId[] args) =>
        string.Join(", ", args.Select((arg, i) => callee.ReceiverByRef && i == 0 ? Temp(arg) : Value(arg)));

    /// <summary>
    /// A field write. A reference goes through the write barrier wherever the field
    /// lives: in an object, or in a struct that may itself lie inside one — the temp that names
    /// the place does not say which, so the barrier takes the place as it is, a heap object, an
    /// interior pointer or a stack address. A struct value that holds references is stored
    /// through the barrier's value form for the same reason. Both are plain stores in stage 1.
    /// </summary>
    private string Store(StoreField f)
    {
        var place = Temp(f.Object);
        var slot = $"{place}->{Field(f.Type, f.Field)}";
        var type = _module.Types[f.Type.Value].FieldTypes[f.Field.Value];
        if (IsReference(type)) return $"LYR_WRITE_BARRIER({place}, &{slot}, {Value(f.Value)});";
        if (_module.HoldsReferences(type)) return $"LYR_WRITE_BARRIER_VALUE({place}, &{slot}, {Value(f.Value)});";
        return $"{slot} = {Value(f.Value)};";
    }

    /// <summary>A write through a place, through the barrier when the value is or holds a
    /// reference: the place is the slot, wherever it lies — in an object, in a struct on the
    /// stack, in a global — and the barrier takes it as it is (the note on <see cref="Store"/>).</summary>
    private string StoreThrough(StorePlace s)
    {
        var place = Temp(s.Place);
        var type = ((IrPlaceType)TypeOf(s.Place)).Value;
        if (IsReference(type)) return $"LYR_WRITE_BARRIER({place}, {place}, {Value(s.Value)});";
        if (_module.HoldsReferences(type)) return $"LYR_WRITE_BARRIER_VALUE({place}, {place}, {Value(s.Value)});";
        return $"*{place} = {Value(s.Value)};";
    }

    /// <summary>An element write, through the barrier when the element is or holds a reference,
    /// as a field write is.</summary>
    private string StoreElement(StoreElem s)
    {
        var element = TypeOf(s.Array) switch
        {
            IrSliceType view => view.Element,
            IrInlineArrayType inline => inline.Element,
            _ => ((IrArrayType)TypeOf(s.Array)).Element,
        };
        var slot = $"{Elements(s.Array, element)}[{Temp(s.Index)}]";
        var check = s.InBounds ? "" : $"LYR_CHECK_INDEX({Temp(s.Index)}, {Length(s.Array, s.Length)}); ";
        // Through a view the barrier gets the interior pointer as the place: it takes a place as
        // it is (the note on Store), and the collector understands interior pointers.
        var place = TypeOf(s.Array) is IrSliceType ? $"{Temp(s.Array)}.ptr" : Temp(s.Array);
        if (IsReference(element)) return $"{check}LYR_WRITE_BARRIER({place}, &{slot}, {Value(s.Value)});";
        if (_module.HoldsReferences(element)) return $"{check}LYR_WRITE_BARRIER_VALUE({place}, &{slot}, {Value(s.Value)});";
        return $"{check}{slot} = {Value(s.Value)};";
    }

    private string Constant(IrConstValue value, IrType type) => value switch
    {
        BoolConst b => b.Value ? "1" : "0",
        IntConst i => Integer(i.Value, type),
        FloatConst f => Float(f.Value, type),
        CharConst ch => $"(uint32_t){ch.CodePoint}",
        StringConst t => $"(LyrStr *)&{Literal(t.Value)}",
        _ => throw new InvalidOperationException($"the C emitter has no constant for {value.GetType().Name}; the gate let it through"),
    };

    /// <summary>
    /// An array a <c>comptime</c> site computed: its elements
    /// as static data, never written, from which each evaluation fills a fresh array — or the
    /// inline array's storage —, as a literal is filled. A string element is its static object.
    /// </summary>
    private string StaticArray(Const c, ArrayConst array)
    {
        var element = c.Type is IrArrayType a ? a.Element : ((IrInlineArrayType)c.Type).Element;
        var name = $"lyr_data{_data++}";
        var count = array.Elements.Length;
        // C has no array of no elements: the data of an empty one is one element nothing reads
        var items = count == 0 ? "0" : string.Join(", ", array.Elements.Select(e => Datum(e, element)));
        _constants.AppendLine($"static {CType(element)} const {name}[{Math.Max(count, 1)}] = {{ {items} }};");
        var bytes = $"{count} * sizeof {name}[0]";
        return c.Type is IrArrayType
            ? $"{Temp(c.Dest)} = lyr_alloc_array(&{ArrayDescriptor(element)}, {count}); __builtin_memcpy({Elements(c.Dest, element)}, {name}, {bytes});"
            : $"__builtin_memcpy({Storage(c.Dest)}.v, {name}, {bytes}); {Temp(c.Dest)} = &{Storage(c.Dest)};";
    }

    /// <summary>A constant's array where it is only read: the temp is the static object itself (of
    /// a <c>T[N]</c> the static storage), never written — it lies in the C's constant data.</summary>
    private string SharedArray(Const c, ArrayConst array)
    {
        var name = StaticObject(array, c.Type);
        return $"{Temp(c.Dest)} = ({CType(c.Type)}{(c.Type is IrArrayType ? "" : " *")})&{name};";
    }

    /// <summary>The one static object holding an array: a <c>T[]</c> with its header, a
    /// <c>T[N]</c> as its storage.</summary>
    private string StaticObject(ArrayConst array, IrType type)
    {
        var count = array.Elements.Length;
        var element = type is IrArrayType a ? a.Element : ((IrInlineArrayType)type).Element;
        var items = count == 0 ? "0" : string.Join(", ", array.Elements.Select(e => Datum(e, element)));
        var data = $"{CType(element)} data[{Math.Max(count, 1)}]";
        var (declared, value) = type is IrArrayType
            ? ($"struct {{ LyrObj header; int64_t len; _Alignas(16) {data}; }}",
                $"{{ {{ &{ArrayDescriptor(element)} }}, {count}, {{ {items} }} }}")
            : (CType(type), $"{{ {{ {items} }} }}");
        var key = declared + " = " + value;
        if (_objects.TryGetValue(key, out var known)) return known;
        var name = $"lyr_data{_data++}";
        _objects[key] = name;
        _constants.AppendLine($"static {declared} const {name} = {value};");
        return name;
    }

    /// <summary>A value as the initializer of static data: a <c>T[]</c> is a pointer to its own
    /// object, everything a struct holds by value is written in place.</summary>
    private string Composite(IrConstValue value, IrType type)
    {
        switch (value, type)
        {
            case (ArrayConst array, IrArrayType):
                return $"(LyrArr *)&{StaticObject(array, type)}";
            case (ArrayConst array, IrInlineArrayType inline):
                return $"{{ {{ {string.Join(", ", array.Elements.Select(e => Datum(e, inline.Element)))} }} }}";
            case (StructConst s, IrStructType st):
            {
                var def = _module.Types[st.Type.Value];
                return s.Fields.Length == 0 ? "{ 0 }"
                    : $"{{ {string.Join(", ", s.Fields.Select((f, i) => $".{FieldName(def.FieldNames[i])} = {Datum(f, def.FieldTypes[i])}"))} }}";
            }
            case (VariantConst v, IrEnumType e):
            {
                var variant = _module.Types[_module.Types[e.Type.Value].Variants[v.Variant].Value];
                if (v.Fields.Length == 0) return $"{{ .tag = {v.Variant} }}";
                // an enum whose payloads hold references is words: each field of a variant is one
                if (IsWordEnum(e.Type.Value))
                    return $"{{ .tag = {v.Variant}, .as = {{ {string.Join(", ", v.Fields.Select((f, i) => Word(f, variant.FieldTypes[i + 1])))} }} }}";
                var fields = v.Fields.Select((f, i) => $".{FieldName(variant.FieldNames[i + 1])} = {Datum(f, variant.FieldTypes[i + 1])}");
                return $"{{ .tag = {v.Variant}, .as = {{ .v{v.Variant} = {{ {string.Join(", ", fields)} }} }} }}";
            }
            case (OptionalConst o, IrOptionalType opt) when IsTagNiche(opt):
                return o.Value is { } some ? Datum(some, opt.Inner) : "{ .tag = LYR_ENUM_NONE }";
            case (OptionalConst o, IrOptionalType opt) when IsNiche(opt):
                return o.Value is { } held ? Datum(held, opt.Inner) : "0";
            case (OptionalConst o, IrOptionalType opt):
                return o.Value is { } inner ? $"{{ .value = {Datum(inner, opt.Inner)}, .has = 1 }}" : "{ .has = 0 }";
            default:
                throw new InvalidOperationException($"the C emitter has no static data {value.GetType().Name} for {type}");
        }
    }

    private string Word(IrConstValue value, IrType type) => type is IrScalarType { Kind: IrScalar.F64 }
        ? $"__builtin_bit_cast(uintptr_t, (double){Datum(value, type)})"
        : $"(uintptr_t){Datum(value, type)}";

    /// <summary>An element of static data: an integer as its plain decimal, at its width's sign —
    /// the initializer converts it, and a table of bytes (an <c>embed</c>) costs a few characters
    /// an element rather than a cast and a macro —; anything else as its constant.</summary>
    private string Datum(IrConstValue value, IrType element) => (value, element) switch
    {
        (IntConst i, IrScalarType { Kind: IrScalar.I8 }) => unchecked((sbyte)i.Value).ToString(System.Globalization.CultureInfo.InvariantCulture),
        (IntConst i, IrScalarType { Kind: IrScalar.I16 }) => unchecked((short)i.Value).ToString(System.Globalization.CultureInfo.InvariantCulture),
        (IntConst i, IrScalarType { Kind: IrScalar.I32 }) => unchecked((int)i.Value).ToString(System.Globalization.CultureInfo.InvariantCulture),
        (IntConst i, IrScalarType { Kind: IrScalar.I64 }) => unchecked((long)i.Value) == long.MinValue
            ? "INT64_MIN" : unchecked((long)i.Value).ToString(System.Globalization.CultureInfo.InvariantCulture),
        (IntConst i, IrScalarType) => i.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + "u",
        (ArrayConst or StructConst or VariantConst or OptionalConst, _) => Composite(value, element),
        _ => Constant(value, element),
    };

    /// <summary>
    /// A string literal as a static object the runtime reads without a copy: one per distinct
    /// text, as UTF-8 in a C literal with octal escapes for everything that is not plain printable
    /// ASCII (octal, because a hex escape would swallow a following hex digit).
    /// </summary>
    private string Literal(string text)
    {
        if (_literals.TryGetValue(text, out var existing)) return existing;
        var bytes = Encoding.UTF8.GetBytes(text);
        var literal = new StringBuilder("\"");
        foreach (var b in bytes)
        {
            if (b >= 0x20 && b < 0x7F && b != '"' && b != '\\' && b != '?') literal.Append((char)b);
            else literal.Append('\\').Append(System.Convert.ToString(b, 8).PadLeft(3, '0'));
        }
        literal.Append('"');
        var name = $"lyr_lit{_literals.Count}";
        _literals[text] = name;
        _constants.AppendLine($"static const LyrStaticStr({bytes.Length + 1}) {name} = LYR_STR_INIT({literal});");
        return name;
    }

    /// <summary>A literal of the type's own width: the IR carries the bits, the type says how to
    /// read them. INT64_MIN has no literal of its own in C (its magnitude does not fit), so it is
    /// spelled through its macro.</summary>
    private string Integer(ulong bits, IrType type)
    {
        var c = CType(type);
        if (!IsSigned(type)) return $"({c})UINT64_C({bits})";
        var value = unchecked((long)bits);
        return value == long.MinValue ? "INT64_MIN" : $"({c})INT64_C({value})";
    }

    /// <summary>A float literal with every bit of its value: the shortest text that reads back
    /// as the same double (.NET's default), which C's compilers parse correctly rounded. A
    /// <c>float32</c> constant is that double narrowed, as the IR holds it. The values C has no
    /// literal for are spelled through the builtins.</summary>
    private string Float(double value, IrType type)
    {
        var c = CType(type);
        if (double.IsNaN(value)) return $"({c})__builtin_nan(\"\")";
        if (double.IsPositiveInfinity(value)) return $"({c})__builtin_inf()";
        if (double.IsNegativeInfinity(value)) return $"({c})-__builtin_inf()";
        var text = value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        if (!text.Contains('.') && !text.Contains('E')) text += ".0";
        return $"({c}){text}";
    }

    private string Binary(BinOp b)
    {
        var lhs = Temp(b.Lhs);
        var rhs = Temp(b.Rhs);
        var type = b.Type;
        // A float knows no overflow (IEEE has its infinities and NaN) and no division fault: the
        // plain C operator, and the library's remainder, which C does not spell as '%'.
        if (IsFloat(type) && b.Kind is IrBinKind.Add or IrBinKind.Sub or IrBinKind.Mul or IrBinKind.Div or IrBinKind.Rem)
            return b.Kind switch
            {
                IrBinKind.Add => $"({lhs} + {rhs})",
                IrBinKind.Sub => $"({lhs} - {rhs})",
                IrBinKind.Mul => $"({lhs} * {rhs})",
                IrBinKind.Div => $"({lhs} / {rhs})",
                _ => type is IrScalarType { Kind: IrScalar.F32 } ? $"fmodf({lhs}, {rhs})" : $"fmod({lhs}, {rhs})",
            };
        return b.Kind switch
        {
            IrBinKind.Add when !_overflowChecks => $"LYR_WRAP_ADD({CType(type)}, {Shape(type).Unsigned}, {lhs}, {rhs})",
            IrBinKind.Sub when !_overflowChecks => $"LYR_WRAP_SUB({CType(type)}, {Shape(type).Unsigned}, {lhs}, {rhs})",
            IrBinKind.Mul when !_overflowChecks => $"LYR_WRAP_MUL({CType(type)}, {Shape(type).Unsigned}, {lhs}, {rhs})",
            IrBinKind.Add => $"LYR_CHECKED_ADD({lhs}, {rhs})",
            IrBinKind.Sub => $"LYR_CHECKED_SUB({lhs}, {rhs})",
            IrBinKind.Mul => $"LYR_CHECKED_MUL({lhs}, {rhs})",
            IrBinKind.Div => $"LYR_CHECKED_DIV({lhs}, {rhs})",
            IrBinKind.Rem => $"LYR_CHECKED_REM({lhs}, {rhs})",
            IrBinKind.AddWrap => $"LYR_WRAP_ADD({CType(type)}, {Shape(type).Unsigned}, {lhs}, {rhs})",
            IrBinKind.SubWrap => $"LYR_WRAP_SUB({CType(type)}, {Shape(type).Unsigned}, {lhs}, {rhs})",
            IrBinKind.MulWrap => $"LYR_WRAP_MUL({CType(type)}, {Shape(type).Unsigned}, {lhs}, {rhs})",
            IrBinKind.Shl => $"LYR_CHECKED_SHL({CType(type)}, {Shape(type).Unsigned}, {Shape(type).Bits}, {lhs}, {rhs})",
            IrBinKind.Shr => $"LYR_CHECKED_SHR({CType(type)}, {Shape(type).Unsigned}, {Shape(type).Bits}, {lhs}, {rhs})",
            IrBinKind.BitAnd => $"({CType(b.Type)})({lhs} & {rhs})",
            IrBinKind.BitOr => $"({CType(b.Type)})({lhs} | {rhs})",
            IrBinKind.BitXor => $"({CType(b.Type)})({lhs} ^ {rhs})",
            IrBinKind.Lt => $"(uint8_t)({lhs} < {rhs})",
            IrBinKind.Le => $"(uint8_t)({lhs} <= {rhs})",
            IrBinKind.Gt => $"(uint8_t)({lhs} > {rhs})",
            IrBinKind.Ge => $"(uint8_t)({lhs} >= {rhs})",
            // Two strings are equal when their bytes are (the runtime compares; a pointer
            // comparison would ask whether they are one object).
            IrBinKind.Eq when IsString(TypeOf(b.Lhs)) => $"(uint8_t)lyr_str_eq({lhs}, {rhs})",
            IrBinKind.Ne when IsString(TypeOf(b.Lhs)) => $"(uint8_t)!lyr_str_eq({lhs}, {rhs})",
            // A view of bytes by its bytes — a StringView matched against a literal.
            IrBinKind.Eq when TypeOf(b.Lhs) is IrSliceType { Element: IrScalarType { Kind: IrScalar.U8 } }
                => $"(uint8_t)LYR_VIEW_EQ({lhs}, {rhs})",
            IrBinKind.Ne when TypeOf(b.Lhs) is IrSliceType { Element: IrScalarType { Kind: IrScalar.U8 } }
                => $"(uint8_t)!LYR_VIEW_EQ({lhs}, {rhs})",
            IrBinKind.Eq => $"(uint8_t)({lhs} == {rhs})",
            IrBinKind.Ne => $"(uint8_t)({lhs} != {rhs})",
            _ => throw new InvalidOperationException($"the C emitter has no case for '{b.Kind}'; the gate let it through"),
        };
    }

    private string Unary(UnOp u)
    {
        var operand = Temp(u.Operand);
        var type = CType(u.Type);
        return u.Kind switch
        {
            // -MIN does not fit: the same check as a subtraction from zero. A float negates its
            // sign bit, -0.0 included, which a subtraction from zero would not give.
            IrUnKind.Neg when IsFloat(u.Type) => $"(-{operand})",
            IrUnKind.Neg when !_overflowChecks => $"LYR_WRAP_SUB({type}, {Shape(u.Type).Unsigned}, ({type})0, {operand})",
            IrUnKind.Neg => $"LYR_CHECKED_SUB(({type})0, {operand})",
            IrUnKind.Not => $"(uint8_t)!{operand}",
            IrUnKind.BitNot => $"({type})~{operand}",
            _ => throw new InvalidOperationException($"the C emitter has no case for '{u.Kind}'"),
        };
    }

    /// <summary>
    /// <c>as</c> and the implicit widening, one instruction. Between integers, and
    /// from an integer to a float, the C conversion is the rule: a widening is exact, a narrowing
    /// reduces modulo the width (C defines that for the unsigned target; clang and gcc define it
    /// the same way for the signed one), an integer to a float rounds to nearest. A float to an
    /// integer is undefined in C outside the range, so it goes through the runtime's saturating
    /// conversion; a float to a float is the C conversion, IEEE rounding. A char is its scalar
    /// value as <c>uint32</c>, and the way back checks (RT0009).
    /// </summary>
    private string Conversion(Lyric.Ir.Convert v)
    {
        var operand = Temp(v.Operand);
        var to = CType(v.To);
        if (IsFloat(v.From) && IsInteger(v.To))
        {
            var name = v.To switch
            {
                IrScalarType { Kind: IrScalar.I8 } => "i8", IrScalarType { Kind: IrScalar.I16 } => "i16",
                IrScalarType { Kind: IrScalar.I32 } => "i32", IrScalarType { Kind: IrScalar.I64 } => "i64",
                IrScalarType { Kind: IrScalar.U8 } => "u8", IrScalarType { Kind: IrScalar.U16 } => "u16",
                IrScalarType { Kind: IrScalar.U32 } => "u32", _ => "u64",
            };
            return $"lyr_f64_to_{name}((double){operand})";
        }
        if (v.To is IrScalarType { Kind: IrScalar.Char }) return $"LYR_CHAR_FROM_U32({operand})";
        if (v.To is IrScalarType { Kind: IrScalar.CFn }) return $"(void *)(uintptr_t){operand}";
        if (v.From is IrScalarType { Kind: IrScalar.CFn }) return $"({to})(uintptr_t){operand}";
        return $"({to}){operand}";
    }

    private string Terminator(IrTerminator terminator) => terminator switch
    {
        Return { Value: { } v } => $"return {Value(v)};",
        Return => "return;",
        Branch b => $"goto bb{b.Target.Value};",
        CondBranch c => $"if ({Temp(c.Cond)}) goto bb{c.IfTrue.Value}; else goto bb{c.IfFalse.Value};",
        // Reached only after a call that does not return; the verifier vouches for it.
        Unreachable => "LYR_UNREACHABLE();",
        // The error path: a throw allocates the record and goes to its landing, a
        // failed call goes there too, the bottom hands the error to the caller's slot.
        Throw t => $"lyr_e = lyr_err_new({Value(t.Value)}); goto bb{t.Landing.Value};",
        ErrorBranch e => $"if (LYR_UNLIKELY(lyr_e != NULL)) goto bb{e.OnError.Value}; goto bb{e.Continue.Value};",
        Propagate => IsVoid(_function.ReturnType)
            ? "*lyr_err = lyr_e; return;"
            : $"*lyr_err = lyr_e; return {ZeroValue(_function.ReturnType)};",
        // 'try!': the error's message through Error's own table, then the panic.
        PanicError => $"lyr_panic_error(lyr_e, {ReportNames().Message});",
        _ => throw new InvalidOperationException($"the C emitter has no case for {terminator.GetType().Name}; the gate let it through"),
    };
}
