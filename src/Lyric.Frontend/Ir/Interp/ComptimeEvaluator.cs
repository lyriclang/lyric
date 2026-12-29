using Lyric.Core;
using Lyric.Ir.Lowering;
using Lyric.Sema;

namespace Lyric.Ir.Interp;

/// <summary>
/// The evaluation pass: over the module the hoisting
/// lowering made — each <c>comptime</c> site a function <c>&lt;comptime:i&gt;</c> and the module's
/// only roots, so it holds what the sites reach — the globals are filled and every site run; its
/// value becomes the constant the real lowering writes (<see cref="ComptimeTable"/>). A site that
/// stops is reported where it stands, with the interpreter's stack under it.
/// </summary>
public static class ComptimeEvaluator
{
    /// <summary>The steps one site may take unless the root manifest says otherwise:
    /// a few seconds of interpretation.</summary>
    public const long DefaultBudget = 50_000_000;

    /// <summary>The frames of the inner backtrace a diagnostic shows, innermost first.</summary>
    private const int ShownFrames = 12;

    /// <param name="embed">What <c>embed</c> reads through, which notes each file read.</param>
    /// <param name="build">What the build is for and as: <c>target</c>'s and <c>profile</c>'s
    /// answers; the host's without.</param>
    /// <param name="include">Which sites to evaluate, by index; all without. A site left out has no
    /// value — one in what the build leaves out.</param>
    /// <param name="standard">Which sites are the standard library's: they run under
    /// <see cref="DefaultBudget"/>, the program's manifest's budget being the program's — a tight one
    /// would stop std.hash's tables in every program that set it.</param>
    /// <param name="quiet">Whether <paramref name="budget"/> is an editor's, below the program's: a
    /// site of the program that runs out of it is left without a value and without a finding — the
    /// build, under the program's own budget, says what it comes to.</param>
    /// <returns>Each site's constant, or <c>null</c> where a site was reported.</returns>
    public static IReadOnlyDictionary<int, IrConstValue>? Evaluate(IrModule hoisted, TypeResult types,
        DiagnosticEngine diagnostics, long budget, bool overflowChecks, EmbedReader? embed = null, BuildFacts? build = null,
        Func<int, bool>? include = null, Func<int, bool>? standard = null, bool quiet = false)
    {
        var interpreter = new Interpreter(hoisted, budget, overflowChecks, embed, build);
        var sites = types.ComptimeSites;
        var values = new Dictionary<int, IrConstValue>();
        var failed = false;
        var hoistedAt = SiteFunctions(hoisted);
        var cycles = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < sites.Count; i++)
        {
            if (include is not null && !include(i)) continue;
            if (types.IsPerInstanceSite(sites[i])) continue; // EvaluateInstances
            CompilerPosition.Check();
            if (!hoistedAt.TryGetValue(ComptimeTable.FunctionName(i), out var index))
                throw new InternalCompilationException($"comptime: site {i} was not hoisted");
            try
            {
                interpreter.Refill(standard?.Invoke(i) == true ? DefaultBudget : null);
                values[i] = Constant(interpreter.Run(new FunctionId(index)), hoisted.Functions[index].ReturnType, hoisted);
            }
            catch (ComptimeFailure failure) when (quiet && failure.Code == "LYR-CT0002" && standard?.Invoke(i) != true)
            {
                // the editor's budget, not the program's: no value, nothing said
            }
            catch (ComptimeFailure failure)
            {
                failed = true;
                if (failure.CycleOf is { } cycle ? cycles.Add(cycle) : !interpreter.SaidByAConstant(failure))
                    Report(diagnostics, failure, sites[i].Span);
            }
        }
        return failed ? null : values;
    }

    /// <summary>The sites that are one per instance, evaluated once for each instance the hoisting
    /// pass lowered; <c>null</c> where one was reported.</summary>
    public static IReadOnlyDictionary<(int Site, string Instance), IrConstValue>? EvaluateInstances(IrModule hoisted,
        TypeResult types, DiagnosticEngine diagnostics, IReadOnlyDictionary<(int Site, string Instance), FunctionId> requested,
        long budget, bool overflowChecks, EmbedReader? embed = null, BuildFacts? build = null, bool quiet = false)
    {
        var values = new Dictionary<(int Site, string Instance), IrConstValue>();
        if (requested.Count == 0) return values;
        var interpreter = new Interpreter(hoisted, budget, overflowChecks, embed, build);
        var hoistedAt = SiteFunctions(hoisted);
        var failed = false;
        var said = new HashSet<(int Site, string Message)>();
        foreach (var (at, _) in requested.OrderBy(r => r.Key.Site).ThenBy(r => r.Key.Instance, StringComparer.Ordinal))
        {
            CompilerPosition.Check();
            if (!hoistedAt.TryGetValue(ComptimeTable.FunctionName(at.Site, at.Instance), out var index))
                throw new InternalCompilationException($"comptime: site {at.Site} of '{at.Instance}' was not hoisted");
            try
            {
                interpreter.Refill(null);
                values[at] = Constant(interpreter.Run(new FunctionId(index)), hoisted.Functions[index].ReturnType, hoisted);
            }
            catch (ComptimeFailure failure) when (quiet && failure.Code == "LYR-CT0002")
            {
                // the editor's budget, not the program's
            }
            catch (ComptimeFailure failure)
            {
                failed = true;
                // one fault of the source, however many instances meet it
                if (said.Add((at.Site, failure.Message))) Report(diagnostics, failure, types.ComptimeSites[at.Site].Span);
            }
        }
        return failed ? null : values;
    }

    /// <summary>Where each site's function stands in <paramref name="hoisted"/>, by its name
    /// (<see cref="ComptimeTable.FunctionName"/>): the module's name may stand before it.</summary>
    private static Dictionary<string, int> SiteFunctions(IrModule hoisted)
    {
        var found = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < hoisted.Functions.Count; i++)
        {
            var name = hoisted.Functions[i].Name;
            var at = name.LastIndexOf("<comptime:", StringComparison.Ordinal);
            if (at >= 0 && name[^1] == '>') found.TryAdd(name[at..], i);
        }
        return found;
    }

    /// <summary>A site's value as the constant the real lowering writes.
    /// <paramref name="type"/> is its type in <paramref name="module"/>, the hoisted one, whose
    /// layouts the value's slots follow: an integer in the IR's encoding of its width, an
    /// aggregate as the tree the lowering builds it from — fields in layout order, a variant by
    /// its index, which both lowerings give alike.</summary>
    public static IrConstValue Constant(Value value, IrType type, IrModule module) => type switch
    {
        IrScalarType { Kind: IrScalar.Bool } => new BoolConst(value.AsBool),
        IrScalarType { Kind: IrScalar.Char } => new CharConst((int)value.Bits),
        IrScalarType { Kind: IrScalar.String } => new StringConst(((StrObj)value.Ref!).ToString()),
        IrScalarType { Kind: IrScalar.F64 } => new FloatConst(value.AsDouble),
        IrScalarType { Kind: IrScalar.F32 } => new FloatConst(value.AsSingle),
        IrScalarType scalar => new IntConst(Arith.Pattern(value.Bits, scalar.Kind)),
        IrStructType s => new StructConst(Fields(((AggObj)value.Ref!).Slots, module.Types[s.Type.Value].FieldTypes, 0, module)),
        // a Box's object, the one class whose value is a constant: its value is fixed
        IrRefType r => new StructConst(Fields(((ClassObj)value.Ref!).Fields, module.Types[r.Type.Value].FieldTypes, 0, module)),
        IrEnumType e => Variant((AggObj)value.Ref!, module.Types[e.Type.Value], module),
        IrOptionalType o => (OptObj)value.Ref! is { Has: true } some
            ? new OptionalConst(Constant(some.Inner, o.Inner, module))
            : new OptionalConst(null),
        IrArrayType a => new ArrayConst([.. ((ArrayObj)value.Ref!).Items.Select(x => Constant(x, a.Element, module))]),
        IrInlineArrayType i => new ArrayConst([.. ((AggObj)value.Ref!).Slots.Select(x => Constant(x, i.Element, module))]),
        _ => throw new InternalCompilationException($"comptime: a site of the IR type {type} survived the sema"),
    };

    /// <summary>The slots from <paramref name="from"/> on, each by its field's type.</summary>
    private static IrConstValue[] Fields(Value[] slots, IrType[] types, int from, IrModule module)
    {
        var fields = new IrConstValue[types.Length - from];
        for (var i = from; i < types.Length; i++) fields[i - from] = Constant(slots[i], types[i], module);
        return fields;
    }

    /// <summary>An enum's value: slot 0 the tag, the index of its variant, whose layout holds the
    /// tag at 0 and the payload after it.</summary>
    private static VariantConst Variant(AggObj value, IrTypeDef enumDef, IrModule module)
    {
        var tag = (int)value.Slots[0].Bits;
        var layout = module.Types[enumDef.Variants[tag].Value];
        return new VariantConst(tag, Fields(value.Slots, layout.FieldTypes, 1, module));
    }

    internal static void Report(DiagnosticEngine diagnostics, ComptimeFailure failure, Span site)
    {
        var message = failure.Code switch
        {
            "LYR-CT0001" => $"the evaluation panicked: {failure.Message} ({failure.RuntimeCode} at run time)",
            _ => failure.Message,
        };
        // a global is filled at its first access: then the stack holds its filling
        if (failure.CycleOf is null && failure.Trace.Any(t => t.Function.Contains("<global", StringComparison.Ordinal)))
            message += " — while filling a global the evaluation reads";
        // The site's own function stands at the bottom and is the site: the frames above it are
        // where the evaluation went.
        // A cycle's chain names its constants; the functions between them are the way through.
        var frames = failure.Trace.Where(t => !t.Function.Contains("<comptime:", StringComparison.Ordinal)
            && !(failure.CycleOf is not null && t.Function.StartsWith("<global:", StringComparison.Ordinal))).ToList();
        var notes = frames.Take(ShownFrames)
            .Select(t => new DiagnosticNote(t.At, $"in '{DemangleFunctionName(t.Function)}'"))
            .ToList();
        if (frames.Count > ShownFrames) notes.Add(new DiagnosticNote($"… {frames.Count - ShownFrames} frames more"));
        diagnostics.Report(failure.Code, Severity.Error, site, message, [.. notes]);
    }

    private static string DemangleFunctionName(string name)
    {
        var cleaned = name.Replace(".<extend>.", ".", StringComparison.Ordinal);
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"/\d+(?:#\d+)?(?=$|<|\.)", "");
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\.<lambda\d+>", ".<lambda>");
        return cleaned;
    }
}
