using Lyric.Ir;

namespace Lyric5.Compiler;

/// <summary>
/// The float permissions in C. Every unit is compiled exact; an operation that is permitted more
/// stands in a block of its own with the pragmas that say so. Where it may regroup, an operand that
/// does not itself come from an operation permitted to is handed through <c>LYR_FX</c>
/// (<c>lyr/float.h</c>), so that the arithmetic behind it stays as it was written.
/// </summary>
public sealed partial class CEmitter
{
    /// <summary>Which temporaries of the function in hand hold a value that may be regrouped.</summary>
    private bool[] _regroupable = [];

    private static FloatPermits PermitsOf(IrOp op) => op switch
    {
        BinOp b when IsFloat(b.Type) && b.Kind is IrBinKind.Add or IrBinKind.Sub or IrBinKind.Mul or IrBinKind.Div => b.Float,
        UnOp { Kind: IrUnKind.Neg } u when IsFloat(u.Type) => u.Float,
        CallImport c => c.Float,
        _ => FloatPermits.None,
    };

    /// <summary>Finds what may be regrouped without a barrier: constants, what an operation
    /// permitted to gives, and a local every write of which stores one of these. Answers whether a
    /// barrier is needed anywhere.</summary>
    private bool FindRegroupable(IrFunction function)
    {
        var ops = function.Blocks.SelectMany(b => b.Insts).ToList();
        if (!ops.Any(o => PermitsOf(o).HasFlag(FloatPermits.Reassociate))) return false;

        _regroupable = new bool[function.Temps.Count];
        var locals = new bool[function.Locals.Count];
        var stored = ops.OfType<StoreLocal>().Select(s => s.Local.Value).ToHashSet();
        var addressed = ops.OfType<AddrLocal>().Select(a => a.Local.Value).ToHashSet();
        for (var i = function.ParamCount; i < locals.Length; i++)
            locals[i] = stored.Contains(i) && !addressed.Contains(i);

        // the greatest set that holds: assume every local so far, and take back what does not
        for (var changed = true; changed;)
        {
            changed = false;
            Array.Clear(_regroupable);
            foreach (var op in ops)
            {
                var given = op switch
                {
                    Const c => (TempId?)c.Dest,
                    LoadLocal l when locals[l.Local.Value] => l.Dest,
                    BinOp b when PermitsOf(b).HasFlag(FloatPermits.Reassociate) => b.Dest,
                    UnOp u when PermitsOf(u).HasFlag(FloatPermits.Reassociate) => u.Dest,
                    CallImport c when c.Float.HasFlag(FloatPermits.Reassociate) => c.Dest,
                    _ => null,
                };
                if (given is { } temp) _regroupable[temp.Value] = true;
            }
            foreach (var store in ops.OfType<StoreLocal>())
                if (locals[store.Local.Value] && !_regroupable[store.Value.Value])
                {
                    locals[store.Local.Value] = false;
                    changed = true;
                }
        }
        return true;
    }

    /// <summary>A float operand of an operation with these permissions.</summary>
    private string FloatOperand(TempId temp, FloatPermits permits) =>
        permits.HasFlag(FloatPermits.Reassociate) && !_regroupable[temp.Value] ? $"LYR_FX({Temp(temp)})" : Temp(temp);

    private static string Permitted(FloatPermits permits, string statement)
    {
        var pragmas = "";
        if (permits.HasFlag(FloatPermits.Reassociate)) pragmas += "LYR_FP_REASSOCIATE ";
        if (permits.HasFlag(FloatPermits.Fuse)) pragmas += "LYR_FP_FUSE ";
        if (permits.HasFlag(FloatPermits.Reciprocal)) pragmas += "LYR_FP_RECIPROCAL ";
        return $"{{ {pragmas}{statement} }}";
    }
}
