using Lyric.Core;

namespace Lyric.Ir;

/// <summary>
/// Replaces a direct call to a small function with the function's body.
///
/// <para>The frame is the cost this removes: after pooling a call still pays argument copying,
/// dispatch and two array writes per slot, which for a three-line method is more than the method.
/// Inlining is also what makes scalar replacement possible at all — a value that is returned
/// escapes its own function, but not the caller it was inlined into.</para>
///
/// <para>ON THE IR, LIKE THE REACHABILITY ANALYSIS, and cheap for the same reason: dispatch is
/// static, generics are monomorphized, and values cross block boundaries through locals rather
/// than phis — splicing foreign blocks is renumbering plus one branch in, one branch out.</para>
///
/// <para>WHAT IS DELIBERATELY NOT INLINED:</para>
/// <list type="bullet">
/// <item>A caller with handlers. Handler ranges are contiguous block ranges, and spliced blocks
/// land at the end of the block list — outside every range. A throw from the spliced body would
/// sail past the very catch that used to receive it. Skipping such callers keeps ranges honest;
/// hot loops do not carry try blocks.</item>
/// <item>A callee with handlers or an <c>endfinally</c>, for the mirrored reason: its ranges
/// cannot come along.</item>
/// <item>A self call. Mutual recursion needs no analysis beyond this: splicing a cycle
/// eventually surfaces the call to the function itself, which is refused, and the size budget
/// bounds everything before that.</item>
/// <item>Dynamic calls — <c>callvirt</c>, <c>callind</c>, imports. Their target is not in the
/// instruction.</item>
/// <item>A method of a value (<see cref="IrFunction.ReceiverByRef"/>) whose receiver is not a
/// local of the caller. Its <c>this</c> is the caller's place, not a copy: spliced, the callee's
/// receiver IS the caller's local — every load, address and store of it goes there. A receiver
/// that lies in a field or behind an optional has no local to stand for it, and the call stays.
/// (Copied into a local of its own, as the other parameters are, it would lose every
/// write.)</item>
/// </list>
///
/// <para>The spliced instructions KEEP THE CALLEE'S SPANS: a panic then names the right line in
/// the right file, but the frame it names is the caller's — the same trade every optimizing
/// compiler makes, and the cheaper half of inline debug info.</para>
///
/// <para>A function of the standard library spliced into the program's own takes the CALL'S span
/// instead: a trace would otherwise name the program's function at a line of the library, where
/// the program's reader has nothing to look up — an assertion's place is where it is
/// written.</para>
///
/// <para>The pass relies on definite assignment: a callee local is written before it is read, so
/// reusing its caller slot across loop iterations cannot expose a stale value. The sema
/// guarantees that for written code; the lowering's synthetic locals hold it by construction.</para>
/// </summary>
internal static class Inliner
{
    /// <summary>Callee budget in instructions. Sized to admit the shapes the measurements name —
    /// a field-wise constructor method (<c>Vec2.add</c>, ~12), an iterator's <c>next</c> (~15) —
    /// and to refuse anything that would trade code size for nothing.</summary>
    private const int MaxCalleeOps = 24;

    /// <summary>Growth cap per caller, counted in spliced sites. A pathological fan-out stops
    /// here rather than in the emitter.</summary>
    private const int MaxSitesPerFunction = 64;

    public static void Run(IrModule module)
    {
        // Two rounds: scanning already continues through freshly spliced blocks, so a chain
        // A -> B -> C collapses in one pass. The second round only catches a callee that itself
        // became smaller-than-budget knowledge too late — and usually changes nothing.
        for (var round = 0; round < 2; round++)
        {
            var changed = false;
            foreach (var function in module.Functions)
                changed |= InlineInto(function, module);
            if (!changed) break;
        }
    }

    private static bool InlineInto(IrFunction caller, IrModule module)
    {
        var sites = 0;
        var changed = false;

        for (var bi = 0; bi < caller.Blocks.Count; bi++)
        {
            var block = caller.Blocks[bi];
            for (var ii = 0; ii < block.Insts.Count; ii++)
            {
                if (sites >= MaxSitesPerFunction) return changed;
                if (block.Insts[ii] is not Call call) continue;

                var callee = module.Functions[call.Target.Value];
                if (ReferenceEquals(callee, caller) || !Inlinable(callee)) continue;
                LocalId? receiver = null;
                if (callee.ReceiverByRef)
                {
                    if (ReceiverLocal(caller, call) is not { } local) continue;
                    receiver = local;
                }

                Splice(caller, block, ii, call, callee, receiver);
                sites++;
                changed = true;
                // The block was cut at the call; its tail lives in the continuation block at the
                // end of the list, which this loop reaches later — spliced blocks included, so a
                // chain of small calls collapses in one pass.
                break;
            }
        }

        return changed;
    }

    /// <summary>Whether a function is the standard library's: <c>std</c> is its root and no
    /// program's.</summary>
    private static bool IsStandard(IrFunction function) =>
        function.Name.StartsWith("std.", StringComparison.Ordinal);

    /// <summary>The caller's local a value method's receiver argument loads; <c>null</c> where it
    /// is no load of a local. The load need not stand in the call's block: an argument that was
    /// inlined before has cut the block between the two. A temp is defined once, so the one load
    /// that defines it is the one that reaches the call.</summary>
    private static LocalId? ReceiverLocal(IrFunction caller, Call call)
    {
        if (call.Args.Length == 0) return null;
        foreach (var block in caller.Blocks)
            foreach (var op in block.Insts)
                if (op is LoadLocal load && load.Dest == call.Args[0])
                    return load.Local;
        return null;
    }

    private static bool Inlinable(IrFunction callee)
    {
        // '@NoInline' is the C compiler's hint, and this inliner's
        if (callee.Hints.HasFlag(IrHints.NoInline)) return false;

        // A callee with an error path keeps its own frame: its landings end in ITS
        // bottom — propagate into its caller's slot, or a dispatch — which spliced into another
        // function would mean that function's error, or nothing.
        if (callee.Throws) return false;

        var ops = 0;
        var returns = false;
        foreach (var block in callee.Blocks)
        {
            ops += block.Insts.Count;
            if (block.Terminator is Throw or ErrorBranch or Propagate or PanicError) return false;
            if (block.Insts.Any(op => op is CurrentError or ClearError or StashError or RestoreError or SuppressError
                    or SuppressedErrors or ErrorTrace)) return false;
            if (block.Terminator is Return) returns = true;
        }

        // A callee that never returns — every path throws — would leave the continuation block
        // without a predecessor, and everything dominated by the call would hang off it. The
        // verifier rejects exactly that as unreachable, so such a callee stays a call.
        return returns && ops <= MaxCalleeOps;
    }

    /// <summary>
    /// Replaces <paramref name="call"/> — instruction <paramref name="at"/> of
    /// <paramref name="block"/> — with the body of <paramref name="callee"/>.
    ///
    /// <para>The callee's locals, temps and blocks are appended to the caller's tables with their
    /// ids shifted, which keeps every table dense. The block is cut at the call: its head stores
    /// the arguments into the callee's parameter locals — the same convention a frame follows —
    /// and branches into the copy; every <c>return</c> becomes a branch to a continuation block
    /// holding the tail.</para>
    ///
    /// <para>The result travels through a synthetic local rather than into the call's dest temp
    /// directly: a temp is defined exactly once, and a callee may return from several blocks.
    /// The continuation loads the local into the dest — one store and one load, which scalar
    /// replacement's forwarding does not remove today; measured against the frame it replaces,
    /// the pair is noise.</para>
    /// </summary>
    private static void Splice(IrFunction caller, IrBlock block, int at, Call call,
        IrFunction callee, LocalId? receiver)
    {
        if (call.Args.Length != callee.ParamCount)
            throw new InternalCompilationException(
                $"ir: call to '{callee.Name}' carries {call.Args.Length} argument(s), " +
                $"the function declares {callee.ParamCount}");

        // Each callee local a local of the caller's — the receiver of a value method the caller's
        // own local the call loaded, every other one a new slot.
        var locals = new LocalId[callee.Locals.Count];
        for (var i = 0; i < callee.Locals.Count; i++)
        {
            if (i == 0 && receiver is { } place)
            {
                locals[i] = place;
                continue;
            }
            locals[i] = new LocalId(caller.Locals.Count);
            caller.Locals.Add(new IrLocal(locals[i], $"__inl_{callee.Locals[i].Name}", callee.Locals[i].Type));
        }

        var tempBase = caller.Temps.Count;
        foreach (var source in callee.Temps)
            caller.Temps.Add(new IrTemp(new TempId(caller.Temps.Count), source.Type));

        LocalId? resultLocal = null;
        if (call.Dest is not null)
        {
            resultLocal = new LocalId(caller.Locals.Count);
            caller.Locals.Add(new IrLocal(resultLocal.Value, "__inl_ret", callee.ReturnType));
        }

        var blockBase = caller.Blocks.Count;
        var continuationId = new BlockId(blockBase + callee.Blocks.Count);

        TempId MapTemp(TempId id) => new(tempBase + id.Value);
        LocalId MapLocal(LocalId id) => locals[id.Value];
        BlockId MapBlock(BlockId id) => new(blockBase + id.Value);

        var atCall = IsStandard(callee) && !IsStandard(caller);
        Span Placed(Span own) => atCall ? call.Span : own;

        foreach (var source in callee.Blocks)
        {
            var insts = new List<IrOp>(source.Insts.Count);
            foreach (var op in source.Insts)
                insts.Add(IrShape.Rewrite(op, MapTemp, MapLocal) with { Span = Placed(op.Span) });

            var copy = new IrBlock(MapBlock(source.Id), insts);
            switch (source.Terminator)
            {
                case Return { Value: { } value } r when resultLocal is { } result:
                    insts.Add(new StoreLocal(result, MapTemp(value), Placed(r.Span)));
                    copy.Terminator = new Branch(continuationId, Placed(r.Span));
                    break;

                // A discarded result (dest is null) is dropped here, exactly as the call
                // dropped it; a void return carries nothing.
                case Return r:
                    copy.Terminator = new Branch(continuationId, Placed(r.Span));
                    break;

                case { } terminator:
                    copy.Terminator = IrShape.Rewrite(terminator, MapTemp, MapBlock)
                        with { Span = Placed(terminator.Span) };
                    break;

                default:
                    throw new InternalCompilationException(
                        $"ir: block {source.Id} of '{callee.Name}' has no terminator");
            }

            caller.Blocks.Add(copy);
        }

        var continuation = new IrBlock(continuationId, new List<IrOp>());
        if (call.Dest is { } dest)
            continuation.Insts.Add(new LoadLocal(dest, resultLocal!.Value, callee.ReturnType,
                call.Span));
        for (var i = at + 1; i < block.Insts.Count; i++) continuation.Insts.Add(block.Insts[i]);
        continuation.Terminator = block.Terminator;
        caller.Blocks.Add(continuation);

        // The cut head: feed the parameters, enter the copy. Argument order is parameter order,
        // the same convention the frame construction followed. A by-ref receiver is fed by being
        // the caller's local already.
        block.Insts.RemoveRange(at, block.Insts.Count - at);
        for (var i = 0; i < call.Args.Length; i++)
            if (i != 0 || receiver is null)
                block.Insts.Add(new StoreLocal(locals[i], call.Args[i], call.Span));
        block.Terminator = new Branch(new BlockId(blockBase + callee.Entry.Value), call.Span);
    }
}
