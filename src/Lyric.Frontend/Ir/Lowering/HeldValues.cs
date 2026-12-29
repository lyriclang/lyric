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

    private HeldValues(IReadOnlyList<IrBlock> blocks, IEnumerable<TempId> mutReceivers, LocalId? receiver)
    {
        _blocks = blocks;
        _places = [.. mutReceivers];
        _receiver = receiver;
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

        // from the back, so the indexes before stay where they are
        foreach (var (value, block, index, span) in needed.OrderByDescending(n => n.Block).ThenByDescending(n => n.Index))
        {
            var type = typeOf(value);
            blocks[block].Insts.Insert(index + 1, type is IrStructType structure
                ? new StructCopy(copies[value], value, structure.Type, span)
                : new CopyValue(copies[value], value, type, span));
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
            if (_blocks[b].Terminator is { } end)
                foreach (var operand in IrShape.OperandsOf(end)) Read(operand, b, insts.Count);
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

    /// <summary>Whether some way from the read of <paramref name="value"/> to a use of it passes
    /// something that can write it.</summary>
    private bool WrittenBeforeARead(TempId value, int block, int index, LocalId? local)
    {
        var reads = _read[value];
        var left = reads.Count;
        // a block is walked once before a write and once after one
        var seen = new HashSet<(int Block, bool Written)>();
        var next = new Stack<(int Block, int Start, bool Written)>();
        next.Push((block, index + 1, false));
        while (next.TryPop(out var step))
        {
            var insts = _blocks[step.Block].Insts;
            var written = step.Written;
            for (var i = step.Start; i <= insts.Count; i++)
            {
                if (reads.Contains((step.Block, i)))
                {
                    if (written) return true;
                    // all uses lie behind, in this block, with nothing written on the way
                    if (step.Block == block && step.Start == index + 1 && --left == 0
                        && reads.All(r => r.Block == block && r.Index <= i)) return false;
                }
                if (i < insts.Count && !written) written = Writes(insts[i], local);
            }
            if (_blocks[step.Block].Terminator is not { } end) continue;
            foreach (var successor in IrShape.SuccessorsOf(end))
                // back at the read, the value is read anew
                if (successor.Value != block && seen.Add((successor.Value, written)))
                    next.Push((successor.Value, 0, written));
        }
        return false;
    }

    private bool Writes(IrOp op, LocalId? local)
    {
        var call = op is Call or CallImport or CallIndirect or CallVirt or CallCPointer or ResumePull or CoroutineClose;
        if (local is { } slot)
            return op switch
            {
                StoreLocal store => store.Local == slot,
                StoreField store => Roots(store.Object, slot),
                StoreElem store => Roots(store.Array, slot),
                // a 'mut fn' is handed the place itself; an argument is a copy of its own
                _ => call && IrShape.OperandsOf(op).Any(a => _places.Contains(a) && Roots(a, slot)),
            };
        return op switch
        {
            // into what was just made, which nobody else holds
            StoreField store => !(_defined.TryGetValue(store.Object, out var made) && made.Op is NewObject),
            StoreElem store => !(_defined.TryGetValue(store.Array, out var built) && built.Op is NewArray),
            StoreLocal store => store.Local == _receiver,
            StorePlace or StoreGlobal or YieldSuspend => true,
            _ => call,
        };
    }

    private bool Roots(TempId temp, LocalId slot)
    {
        while (_defined.TryGetValue(temp, out var at))
        {
            if (at.Op is LoadLocal load) return load.Local == slot;
            if (HolderOf(at.Op) is not { } holder) return false;
            temp = holder;
        }
        return false;
    }
}
