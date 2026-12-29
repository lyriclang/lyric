using Lyric.Core;

namespace Lyric.Ir.Lowering;

/// <summary>
/// A value evaluated and held while more is evaluated (08 §5 rule 1: left to right).
///
/// <para>A struct, an enum, an optional of one and an inline array are held as where they lie: a
/// temp read from a place names it, no copy. That is the value only for as long as nothing writes
/// the place. <c>box.v + box.change()</c> handed <c>add</c> the address of <c>box.v</c>, and
/// <c>add</c> read what <c>change</c> had just written; so did an enum argument, a tuple's part and
/// a <c>return</c> with a <c>defer</c> behind it.</para>
///
/// <para>Asked once the function is lowered, when what stands between a read and its uses is known:
/// where something on the way can write the place, the value is copied where it was read, and its
/// uses hold the copy. A temp that is a place — what a <c>mut fn</c> is called on, what a field is
/// stored into — keeps the place, which is what it means.</para>
/// </summary>
internal sealed class HeldValues
{
    private readonly IReadOnlyList<IrBlock> _blocks;
    private readonly Dictionary<TempId, (int Block, int Index, IrOp Op)> _defined = new();

    /// <summary>Where each temp is read; an index past a block's instructions is its terminator.</summary>
    private readonly Dictionary<TempId, List<(int Block, int Index)>> _read = new();

    private readonly HashSet<TempId> _places;
    private readonly LocalId? _receiver;
    private readonly HashSet<LocalId> _addressed = new();

    /// <summary>Where each block writes: the instructions that can write what anyone may, under
    /// <c>null</c>, and those that write each local, both in order.</summary>
    private readonly Dictionary<(int Block, LocalId? Local), List<int>> _writes = new();

    private readonly List<int>[] _before;

    /// <summary>The blocks looked through for one value before it is copied without asking: a value
    /// held across this much is rare, and looking through a whole function for each is quadratic.</summary>
    private const int Reach = 256;

    private HeldValues(IReadOnlyList<IrBlock> blocks, IEnumerable<TempId> mutReceivers, LocalId? receiver)
    {
        _blocks = blocks;
        _places = [.. mutReceivers];
        _receiver = receiver;
        _before = new List<int>[blocks.Count];
        for (var b = 0; b < blocks.Count; b++) _before[b] = [];
    }

    /// <summary>A type whose temps name storage: what C holds by value as an aggregate.</summary>
    public static bool IsHeldByPlace(IrType type) => type switch
    {
        IrStructType or IrEnumType or IrInlineArrayType => true,
        // one word that says 'absent' by itself is a value of its own
        IrOptionalType { Inner: IrRefType or IrArrayType or IrCoroutineType or IrScalarType { Kind: IrScalar.String or IrScalar.CFn } } => false,
        IrOptionalType => true,
        _ => false,
    };

    /// <param name="blocks">The function's blocks, changed where a copy is needed.</param>
    /// <param name="typeOf">The type of a temp.</param>
    /// <param name="newTemp">A temp of a type, for a copy.</param>
    /// <param name="mutReceivers">The temps a <c>mut fn</c> was called on.</param>
    /// <param name="fixedReads">The temps read from where nobody writes: a field without <c>var</c>.</param>
    /// <param name="receiver">The slot of a struct method's <c>this</c>, which is the caller's place.</param>
    /// <param name="from">Only the values read at or behind this instruction of this block, and in the
    /// blocks made after it: a global's initializer, whose range is noted by instruction.</param>
    public static void Detach(
        IReadOnlyList<IrBlock> blocks,
        Func<TempId, IrType> typeOf,
        Func<IrType, TempId> newTemp,
        IEnumerable<TempId> mutReceivers,
        IReadOnlySet<TempId> fixedReads,
        LocalId? receiver,
        (BlockId Block, int Index)? from = null)
    {
        var values = new HeldValues(blocks, mutReceivers, receiver);
        values.Index();
        values.FindPlaces();
        values.FindWrites();

        var needed = new List<(TempId Value, int Block, int Index, Span Span)>();
        foreach (var (value, at) in values._defined)
        {
            if (at.Op is not (LoadLocal or LoadField or LoadElem or LoadGlobal or LoadPlace or OptGet or EnumAs)) continue;
            if (from is { } start && (at.Block < start.Block.Value || (at.Block == start.Block.Value && at.Index < start.Index))) continue;
            if (!IsHeldByPlace(typeOf(value)) || values._places.Contains(value) || fixedReads.Contains(value)) continue;
            if (!values._read.ContainsKey(value)) continue;
            if (values.WrittenBeforeARead(value, at.Block, at.Index, values.LocalOf(value, typeOf)))
                needed.Add((value, at.Block, at.Index, at.Op.Span));
        }
        if (needed.Count == 0) return;

        var copies = new Dictionary<TempId, TempId>();
        foreach (var (value, _, _, _) in needed) copies[value] = newTemp(typeOf(value));
        TempId Held(TempId temp) => copies.TryGetValue(temp, out var copy) ? copy : temp;

        foreach (var block in blocks)
        {
            for (var i = 0; i < block.Insts.Count; i++)
                if (IrShape.OperandsOf(block.Insts[i]).Any(copies.ContainsKey))
                    block.Insts[i] = IrShape.Rewrite(block.Insts[i], temp => IrShape.DestOf(block.Insts[i]) == temp ? temp : Held(temp), local => local);
            if (block.Terminator is { } end && IrShape.OperandsOf(end).Any(copies.ContainsKey))
                block.Terminator = IrShape.Rewrite(end, Held, id => id);
        }

        foreach (var inBlock in needed.GroupBy(n => n.Block))
        {
            var after = inBlock.ToDictionary(n => n.Index);
            var insts = blocks[inBlock.Key].Insts;
            var made = new List<IrOp>(insts.Count + after.Count);
            for (var i = 0; i < insts.Count; i++)
            {
                made.Add(insts[i]);
                if (!after.TryGetValue(i, out var at)) continue;
                var type = typeOf(at.Value);
                made.Add(type is IrStructType structure
                    ? new StructCopy(copies[at.Value], at.Value, structure.Type, at.Span)
                    : new CopyValue(copies[at.Value], at.Value, type, at.Span));
            }
            insts.Clear();
            insts.AddRange(made);
        }
    }

    private void Index()
    {
        for (var b = 0; b < _blocks.Count; b++)
        {
            var insts = _blocks[b].Insts;
            for (var i = 0; i < insts.Count; i++)
            {
                if (IrShape.DestOf(insts[i]) is { } dest) _defined[dest] = (b, i, insts[i]);
                if (insts[i] is AddrLocal address) _addressed.Add(address.Local);
                foreach (var operand in IrShape.OperandsOf(insts[i])) Read(operand, b, i);
            }
            if (_blocks[b].Terminator is not { } end) continue;
            foreach (var operand in IrShape.OperandsOf(end)) Read(operand, b, insts.Count);
            foreach (var successor in IrShape.SuccessorsOf(end)) _before[successor.Value].Add(b);
        }

        void Read(TempId temp, int block, int index)
        {
            if (!_read.TryGetValue(temp, out var at)) _read[temp] = at = [];
            at.Add((block, index));
        }
    }

    /// <summary>The temps that are places: stored into, handed on by address, called on by a
    /// <c>mut fn</c> — and what they are a part of, a copy of which would be written instead.</summary>
    private void FindPlaces()
    {
        foreach (var block in _blocks)
            foreach (var op in block.Insts)
                switch (op)
                {
                    case StoreField store: _places.Add(store.Object); break;
                    case StoreElem store: _places.Add(store.Array); break;
                    case AddrField address: _places.Add(address.Object); break;
                    case AddrElem address: _places.Add(address.Array); break;
                }

        var pending = new Stack<TempId>(_places);
        while (pending.TryPop(out var place))
            if (_defined.TryGetValue(place, out var at) && HolderOf(at.Op) is { } holder && _places.Add(holder))
                pending.Push(holder);
    }

    private static TempId? HolderOf(IrOp op) => op switch
    {
        LoadField load => load.Object,
        LoadElem load => load.Array,
        OptGet get => get.Option,
        EnumAs cast => cast.Value,
        _ => null,
    };

    /// <summary>The local a value lies in, or <c>null</c> where anyone may write it: an object, an
    /// array, a module's value, the caller's place.</summary>
    private LocalId? LocalOf(TempId value, Func<TempId, IrType> typeOf)
    {
        while (_defined.TryGetValue(value, out var at))
        {
            if (at.Op is LoadLocal load)
                return load.Local == _receiver || _addressed.Contains(load.Local) ? null : load.Local;
            if (HolderOf(at.Op) is not { } holder || !IsHeldByPlace(typeOf(holder))) return null;
            value = holder;
        }
        return null;
    }

    private void FindWrites()
    {
        for (var b = 0; b < _blocks.Count; b++)
        {
            var insts = _blocks[b].Insts;
            for (var i = 0; i < insts.Count; i++)
            {
                var op = insts[i];
                var call = op is Call or CallImport or CallIndirect or CallVirt or CallCPointer or ResumePull or CoroutineClose;
                var shared = op switch
                {
                    // into what was just made, which nobody else holds
                    StoreField store => !(_defined.TryGetValue(store.Object, out var made) && made.Op is NewObject),
                    StoreElem store => !(_defined.TryGetValue(store.Array, out var built) && built.Op is NewArray),
                    StoreLocal store => store.Local == _receiver,
                    StorePlace or StoreGlobal or YieldSuspend => true,
                    _ => call,
                };
                if (shared) Note(b, null, i);

                switch (op)
                {
                    case StoreLocal store: Note(b, store.Local, i); break;
                    case StoreField store when RootOf(store.Object) is { } slot: Note(b, slot, i); break;
                    case StoreElem store when RootOf(store.Array) is { } slot: Note(b, slot, i); break;
                    // a 'mut fn' is handed the place itself; an argument is a copy of its own
                    case not (StoreField or StoreElem) when call:
                        foreach (var argument in IrShape.OperandsOf(op))
                            if (_places.Contains(argument) && RootOf(argument) is { } written) Note(b, written, i);
                        break;
                }
            }
        }

        void Note(int block, LocalId? local, int index)
        {
            if (!_writes.TryGetValue((block, local), out var at)) _writes[(block, local)] = at = [];
            at.Add(index);
        }
    }

    private LocalId? RootOf(TempId temp)
    {
        while (_defined.TryGetValue(temp, out var at))
        {
            if (at.Op is LoadLocal load) return load.Local;
            if (HolderOf(at.Op) is not { } holder) return null;
            temp = holder;
        }
        return null;
    }

    /// <summary>Whether some way from the read of <paramref name="value"/> to a use of it passes
    /// something that can write it: walked from the uses back to the read.</summary>
    private bool WrittenBeforeARead(TempId value, int block, int index, LocalId? local)
    {
        var next = new Stack<int>();
        var seen = new HashSet<int>();
        foreach (var (use, at) in _read[value])
        {
            if (use == block && at > index)
            {
                if (WrittenBetween(use, local, index, at)) return true;
                continue;
            }
            if (WrittenBetween(use, local, -1, at)) return true;
            foreach (var before in _before[use]) next.Push(before);
        }
        while (next.TryPop(out var passed))
        {
            if (passed == block)
            {
                if (WrittenBetween(passed, local, index, int.MaxValue)) return true;
                continue;
            }
            if (!seen.Add(passed)) continue;
            if (seen.Count > Reach || WrittenBetween(passed, local, -1, int.MaxValue)) return true;
            foreach (var before in _before[passed]) next.Push(before);
        }
        return false;
    }

    private bool WrittenBetween(int block, LocalId? local, int after, int before)
    {
        if (!_writes.TryGetValue((block, local), out var at)) return false;
        var first = at.BinarySearch(after + 1);
        if (first < 0) first = ~first;
        return first < at.Count && at[first] < before;
    }
}
