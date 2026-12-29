namespace Lyric5.Compiler;

/// <summary>
/// The natives of <c>stdlib5/</c> that are no C function, and the runtime macro each becomes.
/// std reaches the runtime's functions as any program reaches C — <c>extern "C"</c>; what is left
/// here a C function cannot be: a macro that serves every type, that takes a function value, or
/// that the compiler asks a question of by name.
/// </summary>
public static class Intrinsics
{
    private static readonly IReadOnlyDictionary<string, string> Runtime = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // A task's context and a thread around a function value: the macro passes its code and
        // its environment, which a C parameter of one type cannot.
        ["std.task.startContext"] = "LYR_TASK_START",
        ["std.task.startThread"] = "LYR_THREAD_START",
        // The question whether a scheduler runs, apart from currentScheduler: the compiler narrows
        // a program that sets none by it (SchedulerFree; Reachability.CallsImport's `unless`).
        ["std.task.schedulerRuns"] = "LYR_TASK_SCHEDULER_RUNS",
        // The atomic operations: the C11 builtins on a place — a field of the scheduler's, the
        // value of std.sync's Atomic<T> —, for every T.
        ["std.task.atomicLoad"] = "LYR_ATOMIC_LOAD",
        ["std.task.atomicStore"] = "LYR_ATOMIC_STORE",
        ["std.task.atomicExchange"] = "LYR_ATOMIC_EXCHANGE",
        ["std.task.atomicCompareAndSet"] = "LYR_ATOMIC_CAS",
        ["std.task.atomicFetchAndAdd"] = "LYR_ATOMIC_FETCH_ADD",
        // std.core's numbers: whether + - * leave the type, the bit counts and the rotation, for
        // every integer width.
        ["std.core.addOverflows"] = "LYR_ADD_OVERFLOWS",
        ["std.core.subOverflows"] = "LYR_SUB_OVERFLOWS",
        ["std.core.mulOverflows"] = "LYR_MUL_OVERFLOWS",
        ["std.core.addWrapping"] = "LYR_ADD_WRAPPING",
        ["std.core.subWrapping"] = "LYR_SUB_WRAPPING",
        ["std.core.mulWrapping"] = "LYR_MUL_WRAPPING",
        ["std.core.countLeadingZeros"] = "LYR_CLZ",
        ["std.core.countTrailingZeros"] = "LYR_CTZ",
        ["std.core.countOnes"] = "LYR_POPCOUNT",
        ["std.core.rotateBitsLeft"] = "LYR_ROTL",
        // The conversion of `as` toward a type parameter; an object's address, the hash of an
        // 'Identity'; a float's bits of either width and IEEE's total order as a key.
        ["std.core.asTypeOf"] = "LYR_CONVERT",
        ["std.core.identityOf"] = "LYR_IDENTITY",
        ["std.core.floatBits"] = "LYR_FLOAT_BITS",
        ["std.core.floatFromBits"] = "LYR_FLOAT_FROM_BITS",
        ["std.core.totalOrderKey"] = "LYR_TOTAL_ORDER_KEY",
        // The floating-point operations the processor has, of either width.
        ["std.core.floatMin"] = "LYR_FLOAT_MIN",
        ["std.core.floatMax"] = "LYR_FLOAT_MAX",
        ["std.core.floatFma"] = "LYR_FLOAT_FMA",
        ["std.core.floatAbs"] = "LYR_FLOAT_ABS",
        ["std.core.floatSqrt"] = "LYR_FLOAT_SQRT",
        ["std.core.floatFloor"] = "LYR_FLOAT_FLOOR",
        ["std.core.floatCeil"] = "LYR_FLOAT_CEIL",
        ["std.core.floatRound"] = "LYR_FLOAT_ROUND",
        ["std.core.floatTrunc"] = "LYR_FLOAT_TRUNC",
        // std.simd's operations on vectors (lyr/simd.h).
        ["std.simd.splatOf"] = "LYR_VEC_SPLAT",
        ["std.simd.addF"] = "LYR_VEC_ADD_F",
        ["std.simd.subF"] = "LYR_VEC_SUB_F",
        ["std.simd.mulF"] = "LYR_VEC_MUL_F",
        ["std.simd.divF"] = "LYR_VEC_DIV_F",
        ["std.simd.negF"] = "LYR_VEC_NEG_F",
        ["std.simd.minF"] = "LYR_VEC_MIN_F",
        ["std.simd.maxF"] = "LYR_VEC_MAX_F",
        ["std.simd.absF"] = "LYR_VEC_ABS_F",
        ["std.simd.sqrtF"] = "LYR_VEC_SQRT_F",
        ["std.simd.fmaF"] = "LYR_VEC_FMA_F",
        ["std.simd.sumF"] = "LYR_VEC_SUM_F",
        ["std.simd.productF"] = "LYR_VEC_PRODUCT_F",
        ["std.simd.smallestF"] = "LYR_VEC_MIN_ELEMENT_F",
        ["std.simd.largestF"] = "LYR_VEC_MAX_ELEMENT_F",
        ["std.simd.loadFrom"] = "LYR_SIMD_LOAD",
        ["std.simd.storeTo"] = "LYR_SIMD_STORE",
        ["std.simd.eqF"] = "LYR_VEC_EQ",
        ["std.simd.neF"] = "LYR_VEC_NE",
        ["std.simd.ltF"] = "LYR_VEC_LT",
        ["std.simd.leF"] = "LYR_VEC_LE",
        ["std.simd.gtF"] = "LYR_VEC_GT",
        ["std.simd.geF"] = "LYR_VEC_GE",
        ["std.simd.selectF"] = "LYR_VEC_SELECT",
        ["std.simd.anyF"] = "LYR_VEC_ANY",
        ["std.simd.allF"] = "LYR_VEC_ALL",
        ["std.simd.countF"] = "LYR_VEC_COUNT",
        ["std.simd.firstF"] = "LYR_VEC_FIRST",
        ["std.simd.andF"] = "LYR_VEC_AND",
        ["std.simd.orF"] = "LYR_VEC_OR",
        ["std.simd.xorF"] = "LYR_VEC_XOR",
        ["std.simd.loadPartialFrom"] = "LYR_SIMD_LOAD_PARTIAL",
        ["std.simd.partialMask"] = "LYR_SIMD_PARTIAL_MASK",
        ["std.simd.storePartialTo"] = "LYR_SIMD_STORE_PARTIAL",
        // The StringBuilder's bulk copies (measurement point 3): memmove of any element type.
        ["std.core.moveElements"] = "LYR_SLICE_MOVE",
        // StringView: read as the 'Slice<uint8>' it is below the checker; the search, which the
        // header keeps inline — a C function would cost every step of a search loop its call —,
        // and a little-endian word at a byte.
        ["std.core.viewBytes"] = "LYR_VIEW_BYTES",
        ["std.core.viewMatchesAt"] = "LYR_VIEW_MATCHES_AT",
        ["std.core.viewFind"] = "LYR_VIEW_FIND",
        ["std.core.viewWordAt"] = "LYR_VIEW_WORD",
    };

    /// <summary>The names the <see cref="SubsetGate"/> lets through as <c>CallImport</c>.</summary>
    public static IReadOnlySet<string> Names { get; } = Runtime.Keys.ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether the macro takes, before the native's arguments, a value of the result's
    /// type: a vector built from a number or read from a slice.</summary>
    public static bool TakesShape(string name) => name is "std.simd.splatOf" or "std.simd.loadFrom"
            or "std.simd.loadPartialFrom" or "std.simd.partialMask";

    /// <summary>A C function the program declares (<c>extern "C"</c>): its import is named
    /// <c>C:&lt;symbol&gt;</c>.</summary>
    public static bool IsForeign(string name) => name.StartsWith("C:", StringComparison.Ordinal);

    /// <summary>The C call for a native function with the given argument expressions: the runtime's
    /// macro for the standard library's, the symbol itself for a C function the program declares.</summary>
    public static string Call(string name, string[] arguments) =>
        $"{(IsForeign(name) ? name[2..] : Runtime[name])}({string.Join(", ", arguments)})";
}
