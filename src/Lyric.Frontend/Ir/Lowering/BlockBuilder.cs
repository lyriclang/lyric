using Lyric.Core;

namespace Lyric.Ir.Lowering;

/// <summary>
/// An emit cursor over the basic blocks of a function: creates blocks, writes instructions into the
/// current block and seals blocks with their terminator.
///
/// <para>DENSE BLOCK IDS ARE STRUCTURALLY GUARANTEED: <see cref="Append"/> forms the id from
/// <c>Count</c> and appends the block immediately afterwards, so <c>Blocks[i].Id.Value == i</c> always
/// holds. The first block created is <c>bb0</c> and therefore the entry, which gives the second
/// verifier invariant for free.</para>
///
/// <para>WHY <see cref="SealBlock"/> CAN SEAL A FOREIGN BLOCK: an <c>if</c> branch may only jump
/// forward once it is settled that a merge block exists at all, and that is known only after both
/// branches are lowered. By then the cursor has long moved on. The alternative would be to create the
/// merge block eagerly and remove it when unused, which breaks density as soon as the branch created
/// blocks of its own.</para>
///
/// <para>The order of the blocks in the list is creation order rather than control-flow order: for
/// loops the exit block has to exist before the body is lowered, because a <c>break</c> in the body
/// needs its jump target, so it stands before the body blocks. That is correct and dense, but does not
/// read linearly in the dump.</para>
/// </summary>
internal sealed class BlockBuilder
{
    private readonly List<IrBlock> _blocks;
    private IrBlock _current;

    public BlockBuilder(List<IrBlock> blocks)
    {
        _blocks = blocks;
        _current = Append(); // bb0 is the entry
    }

    public BlockId CurrentId => _current.Id;

    /// <summary>How many instructions the current block holds: where the next one lands.</summary>
    public int CurrentCount => _current.Insts.Count;

    /// <summary>Is the current block closed? If so, control flow ends at this point and everything
    /// following is unreachable.</summary>
    public bool IsSealed => _current.Terminator is not null;

    /// <summary>Creates a block WITHOUT moving the cursor.</summary>
    public BlockId NewBlock() => Append().Id;

    public void SwitchTo(BlockId id) => _current = _blocks[id.Value];

    /// <summary>Where an instruction says it stands: an inline expansion maps the
    /// body's spans to the call's, so a panic in a body set in place names the call's line.</summary>
    public Func<Span, Span>? MapSpan { get; set; }

    /// <summary>Gives an arithmetic operation the float permissions of its place in the source.</summary>
    public Func<IrOp, IrOp>? Permit { get; set; }

    public void Emit(IrOp op)
    {
        if (IsSealed)
            throw new InternalCompilationException(
                $"lowering: cannot emit into sealed block {_current.Id}");
        // before the span is moved to a call's: the permissions are the text's
        if (Permit is { } permit) op = permit(op);
        if (MapSpan is { } map) op = op with { Span = map(op.Span) };
        _current.Insts.Add(op);
    }

    /// <summary>Puts an op at the START of a block written already: what a block needs first is
    /// sometimes known only once its code stands — a defer body that can fail stashes the error in
    /// flight before it runs, and whether it can is known once it is lowered.</summary>
    public void Prepend(BlockId id, IrOp op) => _blocks[id.Value].Insts.Insert(0, op);

    public void Seal(IrTerminator terminator) => SealBlock(_current.Id, terminator);

    public void SealBlock(BlockId id, IrTerminator terminator)
    {
        var block = _blocks[id.Value];
        if (block.Terminator is not null)
            throw new InternalCompilationException($"lowering: block {id} is already sealed");
        if (MapSpan is { } map) terminator = terminator with { Span = map(terminator.Span) };
        block.Terminator = terminator;
    }

    private IrBlock Append()
    {
        var block = new IrBlock(new BlockId(_blocks.Count), new List<IrOp>());
        _blocks.Add(block);
        return block;
    }
}
