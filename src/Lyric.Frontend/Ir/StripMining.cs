namespace Lyric.Ir;

/// <summary>
/// Runs a counted loop whose body calls nothing in blocks of <c>LYR_POLL_EVERY</c> passes, the poll
/// between the blocks instead of in every pass (§13, strip-mining).
///
/// <para>The poll at a loop's head is a load, a decrement and a branch that may call, so the C
/// compiler cannot keep a loop with it in registers or vectorize it: without the poll the same loop
/// runs several times faster. A stop that waits at most one block of passes meets the same contract
/// as one that waits for a counter to run down. The loops it takes are the innermost counted ones
/// the lowering marked (<see cref="CountedLoopHead"/>) over an <c>int</c> cursor whose every block
/// holds only arithmetic, locals, and reads and writes of scalar elements and fields: no call, no
/// allocation, no write barrier, no other loop.</para>
///
/// <para>Before, <c>C</c> being the head, <c>S</c> the step block that jumps back to it:</para>
/// <code>
///   pre: … → C     C: cur &lt; last ? body : exit      S: cur += 1 → C
/// </code>
/// <para>After, with two new blocks <c>H</c> and <c>B</c>:</para>
/// <code>
///   pre: … → H     H: cur &lt; last ? B : exit
///   B: end = stripblock cur, last; blockEnd = end → C      C: cur &lt; blockEnd ? body : H
/// </code>
/// <para>The body and the step are as they were, <c>break</c> still leaves for <c>exit</c> and
/// <c>continue</c> still lands on <c>S</c>. <c>C</c> no longer polls: the block's own
/// <c>stripblock</c> counts its passes down in the function's counter, so a loop of eight passes
/// inside another loop still brings the counter to its end after about a thousand passes in all.</para>
/// </summary>
public static class StripMining
{
    public static void Run(IrModule module)
    {
        foreach (var function in module.Functions)
        {
            // one round per loop found: the blocks of a transformed loop are not looked at again, and a
            // loop that holds another is not taken, so the order of the search does not matter
            for (var i = 0; i < function.Blocks.Count; i++)
            {
                var head = function.Blocks[i];
                if (head.Insts is [CountedLoopHead { Mined: false } marker, ..]) Mine(function, head, marker);
            }
        }
    }

    private static void Mine(IrFunction function, IrBlock head, CountedLoopHead marker)
    {
        var position = new Dictionary<int, int>();
        for (var i = 0; i < function.Blocks.Count; i++) position[function.Blocks[i].Id.Value] = i;
        var backEdges = LoopEdges.Of(function);

        // the head: marker, the load of the cursor, whatever loads the bound, the comparison, the branch
        if (head.Terminator is not CondBranch { } test) return;
        BinOp? compare = null;
        foreach (var op in head.Insts)
            if (op is BinOp { Kind: IrBinKind.Lt } lt && lt.Dest == test.Cond) compare = lt;
        if (compare is null || !I64(function, compare.Lhs) || !I64(function, compare.Rhs)) return;
        var cursorLoad = head.Insts.OfType<LoadLocal>().FirstOrDefault(l => l.Dest == compare.Lhs && l.Local == marker.Cursor);
        if (cursorLoad is null) return;
        // the bound is another load in the head, or a value that stands before the loop
        var boundLoad = head.Insts.OfType<LoadLocal>().FirstOrDefault(l => l.Dest == compare.Rhs);
        if (boundLoad is null && head.Insts.Any(o => IrShape.DestOf(o) is { } d && d == compare.Rhs)) return;
        foreach (var op in head.Insts)
            if (op is not (CountedLoopHead or LoadLocal or BinOp)) return;

        // the loop: the blocks that reach the step block without passing the head, found backward
        var predecessors = new Dictionary<int, List<IrBlock>>();
        foreach (var block in function.Blocks)
            foreach (var target in Targets(block.Terminator))
                (predecessors.TryGetValue(target.Value, out var list) ? list : predecessors[target.Value] = []).Add(block);
        if (!predecessors.TryGetValue(head.Id.Value, out var into)) return;
        var back = into.Where(p => backEdges.Contains((p.Id.Value, head.Id.Value))).ToList();
        if (back.Count != 1 || back[0].Terminator is not Branch) return;
        var step = back[0];

        var inLoop = new HashSet<int> { head.Id.Value };
        var work = new Stack<IrBlock>();
        work.Push(step);
        while (work.Count > 0)
        {
            var block = work.Pop();
            if (!inLoop.Add(block.Id.Value)) continue;
            if (!predecessors.TryGetValue(block.Id.Value, out var before)) return; // reached from nowhere: not a loop of this shape
            foreach (var p in before) work.Push(p);
        }
        // entering the loop anywhere but at its head, or leaving back to an earlier block, is not this loop
        foreach (var id in inLoop)
        {
            var block = function.Blocks[position[id]];
            if (id != head.Id.Value)
            {
                if (block.Insts.Any(o => o is CountedLoopHead)) return;
                if (predecessors.TryGetValue(id, out var preds) && preds.Any(p => !inLoop.Contains(p.Id.Value))) return;
            }
            // a jump backward that is not the step's: another loop is inside
            foreach (var target in Targets(block.Terminator))
                if (backEdges.Contains((id, target.Value)) && !(block == step && target == head.Id)) return;
            if (block.Terminator is not (Branch or CondBranch or Return or Unreachable)) return;
            foreach (var op in block.Insts)
                if (!Plain(function, op)) return;
        }
        if (test.IfTrue == head.Id || test.IfFalse == head.Id) return;

        // the new blocks and slots
        var i64 = new IrScalarType(IrScalar.I64);
        TempId NewTemp(IrType type) { var id = new TempId(function.Temps.Count); function.Temps.Add(new IrTemp(id, type)); return id; }
        var span = marker.Span;
        var blockEnd = new LocalId(function.Locals.Count);
        function.Locals.Add(new IrLocal(blockEnd, "__block_end", i64));

        var enter = new IrBlock(new BlockId(function.Blocks.Count), new List<IrOp>());
        var block0 = new IrBlock(new BlockId(function.Blocks.Count + 1), new List<IrOp>());
        // the entry is where the loop closes on itself, once per block: marked, so that it does not poll either
        enter.Insts.Add(marker with { Mined = true });
        var cursor = NewTemp(i64);
        enter.Insts.Add(new LoadLocal(cursor, marker.Cursor, i64, span));
        var bound = compare.Rhs;
        if (boundLoad is not null)
        {
            bound = NewTemp(i64);
            enter.Insts.Add(new LoadLocal(bound, boundLoad.Local, i64, span));
        }
        var more = NewTemp(compare.Type);
        enter.Insts.Add(new BinOp(more, IrBinKind.Lt, compare.Type, cursor, bound, span));
        enter.Terminator = new CondBranch(more, block0.Id, test.IfFalse, span);

        var end = NewTemp(i64);
        block0.Insts.Add(new StripBlock(end, cursor, bound, span));
        block0.Insts.Add(new StoreLocal(blockEnd, end, span));
        block0.Terminator = new Branch(head.Id, span);
        function.Blocks.Add(enter);
        function.Blocks.Add(block0);

        // the head compares against the block's end, leaves for the entry, and does not poll
        var ends = NewTemp(i64);
        var insts = head.Insts;
        insts[0] = marker with { Mined = true };
        var at = insts.FindIndex(o => o == compare);
        insts.Insert(at, new LoadLocal(ends, blockEnd, i64, span));
        insts[at + 1] = compare with { Rhs = ends };
        head.Terminator = test with { IfFalse = enter.Id };

        // what reached the head from before the loop reaches the entry
        foreach (var from in into.Where(p => !inLoop.Contains(p.Id.Value)))
            from.Terminator = Retarget(from.Terminator!, head.Id, enter.Id);
    }

    private static bool I64(IrFunction function, TempId temp) =>
        function.Temps[temp.Value].Type is IrScalarType { Kind: IrScalar.I64 };

    /// <summary>Whether an instruction cannot call, allocate, take a lock or wait: what a loop that is
    /// strip-mined may hold. A scalar's reads and writes, arithmetic whose failure is a panic, and the
    /// reads of the array's elements; not a reference stored (it has a barrier) nor an aggregate copied.</summary>
    private static bool Plain(IrFunction function, IrOp op)
    {
        bool Scalar(IrType type) => type is IrScalarType { Kind: not IrScalar.String };
        switch (op)
        {
            case Const c: return Scalar(c.Type);
            case BinOp b: return Scalar(b.Type) && Scalar(function.Temps[b.Lhs.Value].Type);
            case UnOp u: return Scalar(u.Type) && Scalar(function.Temps[u.Operand.Value].Type);
            case Convert v: return Scalar(v.From) && Scalar(v.To);
            // a local lives in the frame: reading or writing it, a reference included, needs no barrier
            case LoadLocal: return true;
            case StoreLocal: return true;
            case LoadElem e: return Scalar(e.Element) && function.Temps[e.Array.Value].Type is IrArrayType or IrSliceType;
            case StoreElem s:
                return Scalar(function.Temps[s.Value.Value].Type)
                    && function.Temps[s.Array.Value].Type is IrArrayType or IrSliceType;
            case ArrayLen: return true;
            case LoadField f: return Scalar(f.FieldType);
            case StoreField f: return Scalar(function.Temps[f.Value.Value].Type);
            case CountedLoopHead: return true;
            default: return false;
        }
    }

    private static IEnumerable<BlockId> Targets(IrTerminator? terminator) => terminator switch
    {
        Branch b => [b.Target],
        CondBranch c => [c.IfTrue, c.IfFalse],
        Throw t => [t.Landing],
        ErrorBranch e => [e.OnError, e.Continue],
        _ => [],
    };

    private static IrTerminator Retarget(IrTerminator terminator, BlockId from, BlockId to) => terminator switch
    {
        Branch b when b.Target == from => b with { Target = to },
        CondBranch c => c with
        {
            IfTrue = c.IfTrue == from ? to : c.IfTrue,
            IfFalse = c.IfFalse == from ? to : c.IfFalse,
        },
        _ => terminator,
    };
}

/// <summary>
/// The jumps that close a loop: an edge to a block still being walked from the entry (depth first). Where
/// the function's blocks are written in the order the lowering made them, a block that holds the body of an
/// <c>if</c> stands after the loop's step block, and a jump from it to the step reaches back in position
/// without closing any loop; this is the loop the control flow has, not the one the order shows.
/// </summary>
public static class LoopEdges
{
    /// <summary>The closing edges, as (from, to) block ids.</summary>
    public static HashSet<(int From, int To)> Of(IrFunction function)
    {
        var index = new Dictionary<int, IrBlock>();
        foreach (var block in function.Blocks) index[block.Id.Value] = block;
        var found = new HashSet<(int, int)>();
        if (function.Blocks.Count == 0) return found;

        const byte Walking = 1, Done = 2;
        var state = new Dictionary<int, byte>();
        var stack = new Stack<(IrBlock Block, IEnumerator<BlockId> Next)>();
        void Enter(IrBlock block)
        {
            state[block.Id.Value] = Walking;
            stack.Push((block, Targets(block.Terminator).GetEnumerator()));
        }
        Enter(index[function.Entry.Value]);
        while (stack.Count > 0)
        {
            var (block, next) = stack.Peek();
            if (!next.MoveNext())
            {
                state[block.Id.Value] = Done;
                stack.Pop();
                continue;
            }
            var target = next.Current.Value;
            if (!state.TryGetValue(target, out var seen)) Enter(index[target]);
            else if (seen == Walking) found.Add((block.Id.Value, target));
        }
        return found;
    }

    /// <summary>The blocks a closing edge leads to: the heads of the function's loops.</summary>
    public static HashSet<int> Heads(IrFunction function) => [.. Of(function).Select(e => e.To)];

    internal static IEnumerable<BlockId> Targets(IrTerminator? terminator) => terminator switch
    {
        Branch b => [b.Target],
        CondBranch c => [c.IfTrue, c.IfFalse],
        Throw t => [t.Landing],
        ErrorBranch e => [e.OnError, e.Continue],
        _ => [],
    };
}
