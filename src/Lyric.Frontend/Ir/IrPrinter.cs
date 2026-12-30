using System.Globalization;
using System.Text;
using Lyric.Core;

namespace Lyric.Ir;

/// <summary>
/// A deterministic text dump of an <see cref="IrModule"/> or <see cref="IrFunction"/> for golden
/// snapshots and debug output, analogous to <c>AstDumper</c>. One instruction per line, two-space
/// indentation per level, and the newline is always '\n' — never AppendLine, whose CRLF would break
/// the snapshots on a Linux CI.
///
/// Format: the type stands at the destination (<c>t2: bool = lt t0, t1</c>) rather than in the
/// mnemonic, so every line is formattable from the instruction's fields alone, without a temp table
/// lookup. The one exception is <c>call</c>: the name and return type of the target function live at
/// the callee rather than at the call site and are resolved through the <see cref="CallContext"/>
/// (index to module.Functions).
///
/// The dump uses a <c>switch</c> rather than a visitor: the <c>default</c> throw forces completeness
/// as soon as a new instruction is added.
/// </summary>
public static class IrPrinter
{
    public static string Dump(IrModule module)
    {
        var sb = new StringBuilder();
        var ctx = CallContext.ForModule(module);
        WriteTypes(sb, module.Types);
        WriteGlobals(sb, module.Globals);
        WriteImpls(sb, module.Impls);
        for (var i = 0; i < module.Functions.Count; i++)
        {
            if (i > 0 || module.Types.Count > 0) sb.Append('\n'); // a blank line between blocks
            WriteFunction(sb, module.Functions[i], ctx);
        }
        return sb.ToString();
    }

    /// <summary>A standalone dump of a single function. Without module context, call targets print as a
    /// raw <c>fN</c> index and their return type as <c>?</c>.</summary>
    public static string Dump(IrFunction function)
    {
        var sb = new StringBuilder();
        WriteFunction(sb, function, CallContext.None);
        return sb.ToString();
    }

    // --- call resolution: FunctionId to (name, return type) from the function list ---
    private readonly struct CallContext
    {
        private readonly IReadOnlyList<IrFunction>? _functions;
        private readonly IReadOnlyList<IrImport>? _imports;

        private CallContext(IReadOnlyList<IrFunction>? functions, IReadOnlyList<IrImport>? imports)
        {
            _functions = functions;
            _imports = imports;
        }

        public static CallContext ForModule(IrModule module) => new(module.Functions, module.Imports);
        public static CallContext None => new(functions: null, imports: null);

        public IrImport? ImportOf(ImportId id) =>
            _imports is null || id.Value < 0 || id.Value >= _imports.Count ? null : _imports[id.Value];

        public string NameOf(FunctionId id) =>
            _functions is null ? id.ToString() : _functions[id.Value].Name;

        public IrType? ReturnTypeOf(FunctionId id) =>
            _functions is null ? null : _functions[id.Value].ReturnType;
    }

    /// <summary>
    /// The type table as a block of its own at the head of the dump. Field names appear HERE ONLY —
    /// the instruction stream holds the index, because the index is what is executed.
    ///
    /// <para>That is also why <see cref="TypeStr"/> still works without context: whoever reads
    /// <c>&amp;ty0</c> looks it up once at the top, instead of every line repeating the type name. The
    /// rule that every line is formattable from the instruction's fields alone stays intact.</para>
    /// </summary>
    private static void WriteTypes(StringBuilder sb, IReadOnlyList<IrTypeDef> types)
    {
        for (var i = 0; i < types.Count; i++)
        {
            var def = types[i];
            if (def.FieldTypes.Length != def.FieldNames.Length)
                throw new InternalCompilationException(
                    $"ir-printer: type {def.Name} has {def.FieldTypes.Length} field types but {def.FieldNames.Length} names");

            if (def.IsInterface)
            {
                // An interface has no fields but slots. The index is the contract.
                sb.Append($"interface {new TypeId(i)} {def.Name} {{\n");
                for (var m = 0; m < def.MethodSlots.Length; m++)
                    sb.Append($"  #{m.ToString(CultureInfo.InvariantCulture)} {def.MethodSlots[m]}\n");
                sb.Append("}\n");
                continue;
            }

            // "struct" rather than "type", so the dump shows whether a binding copies.
            sb.Append($"{(def.IsStruct ? "struct" : "type")} {new TypeId(i)} {def.Name} {{\n");
            for (var f = 0; f < def.FieldTypes.Length; f++)
                sb.Append($"  {new FieldId(f)} {def.FieldNames[f]}: {TypeStr(def.FieldTypes[f])}\n");
            sb.Append("}\n");
        }
    }

    /// <summary>The global slots at the head, like the types: the index is what stands in the
    /// instruction stream, the name stands here only.</summary>
    private static void WriteGlobals(StringBuilder sb, IReadOnlyList<IrGlobal> globals)
    {
        for (var i = 0; i < globals.Count; i++)
            sb.Append($"global {new GlobalId(i)} {globals[i].Name}: {TypeStr(globals[i].Type)}\n");
    }

    /// <summary>The vtable rows. They form a block of their own, because they belong to no single type
    /// but to a pair.</summary>
    private static void WriteImpls(StringBuilder sb, IReadOnlyList<IrImpl> impls)
    {
        foreach (var impl in impls)
            sb.Append($"impl {impl.Type} :: {impl.Interface} " +
                      $"[{string.Join(", ", impl.Methods)}]\n");
    }

    // --- structure ---
    private static void WriteFunction(StringBuilder sb, IrFunction func, CallContext ctx)
    {
        sb.Append($"fn {func.Name} -> {TypeStr(func.ReturnType)}{(func.Throws ? " throws" : "")}{Hints(func.Hints)} {{\n");
        sb.Append($"  params: {func.ParamCount.ToString(CultureInfo.InvariantCulture)}\n");
        sb.Append("  locals:\n");
        foreach (var loc in func.Locals)
            sb.Append($"    {loc.Id} {loc.Name}: {TypeStr(loc.Type)}\n");
        foreach (var block in func.Blocks)
            WriteBlock(sb, block, ctx);
        sb.Append("}\n");
    }

    private static void WriteBlock(StringBuilder sb, IrBlock block, CallContext ctx)
    {
        sb.Append($"  {block.Id}:\n");
        foreach (var op in block.Insts)
            sb.Append($"    {OpStr(op, ctx)}\n");
        if (block.Terminator is null)
            throw new InternalCompilationException($"ir-printer: block {block.Id} has no terminator");
        sb.Append($"    {TermStr(block.Terminator)}\n");
    }

    // --- instructions ---
    private static string OpStr(IrOp op, CallContext ctx) => op switch
    {
        Const c => $"{c.Dest}: {TypeStr(c.Type)} = const {ConstStr(c.Value)}",
        BinOp b => $"{b.Dest}: {TypeStr(b.Type)} = {IrNames.Bin(b.Kind)} {b.Lhs}, {b.Rhs}",
        UnOp u => $"{u.Dest}: {TypeStr(u.Type)} = {IrNames.Un(u.Kind)} {u.Operand}",
        Convert cv => $"{cv.Dest}: {TypeStr(cv.To)} = convert {TypeStr(cv.From)} {cv.Operand}",
        LoadLocal l => $"{l.Dest}: {TypeStr(l.Type)} = load {l.Local}",
        StoreLocal s => $"store {s.Local}, {s.Value}",
        Call k => CallStr(k, ctx),
        CallImport k => CallImportStr(k, ctx),
        NewObject n => $"{n.Dest}: {TypeStr(n.Result)} = newobj {n.Type}",
        LoadField f => $"{f.Dest}: {TypeStr(f.FieldType)} = loadfield {f.Object}, {f.Type}{f.Field}",
        StoreField f => $"storefield {f.Object}, {f.Type}{f.Field}, {f.Value}",

        NewArray a => $"{a.Dest}: {TypeStr(new IrArrayType(a.Element))} = newarr " +
                      $"{TypeStr(a.Element)} [{string.Join(", ", a.Elements)}]",
        LoadElem e => $"{e.Dest}: {TypeStr(e.Element)} = loadelem{(e.InBounds ? ".inbounds" : "")} {e.Array}, {e.Index}{(e.Length is { } l ? $" len={l}" : "")}",
        StoreElem e => $"storeelem{(e.InBounds ? ".inbounds" : "")} {e.Array}, {e.Index}, {e.Value}{(e.Length is { } l ? $" len={l}" : "")}",
        ArrayLen a => $"{a.Dest}: i64 = arraylen {a.Array}",
        MakeSlice s => $"{s.Dest}: {TypeStr(new IrSliceType(s.Element))} = mkslice{(s.Chars ? ".chars" : "")} {s.Array}, {s.Low}, {s.High}",
        NewInline n => $"{n.Dest}: {TypeStr(new IrInlineArrayType(n.Element, n.Length))} = newinline "
                       + (n.Repeat ? $"{n.Elements[0]} * {n.Length}" : $"[{string.Join(", ", n.Elements)}]"),
        CopyValue c => $"{c.Dest}: {TypeStr(c.Type)} = copyvalue {c.Value}",
        ArrayConcat c => $"{c.Dest}: {TypeStr(new IrArrayType(c.Element))} = arrcat {c.Left}, {c.Right}",
        ArrayRepeat r => $"{r.Dest}: {TypeStr(new IrArrayType(r.Element))} = arrrep{(r.Shares ? " shared" : "")} {r.Array}, {r.Count}",

        OptNone n => $"{n.Dest}: {TypeStr(new IrOptionalType(n.Inner))} = optnone",
        OptSome s => $"{s.Dest}: {TypeStr(new IrOptionalType(s.Inner))} = optsome {s.Value}",
        OptIsSome i => $"{i.Dest}: bool = optissome {i.Option}",
        OptGet g => $"{g.Dest}: {TypeStr(g.Inner)} = {(g.Checked ? "optget!" : "optget")} {g.Option}",

        NewVariant v => $"{v.Dest}: {TypeStr(new IrEnumType(v.Enum))} = newvariant {v.Variant}" +
                        $" [{string.Join(", ", v.Fields)}]",
        EnumTag t => $"{t.Dest}: i64 = enumtag {t.Value}",
        EnumAs a => $"{a.Dest}: {TypeStr(new IrRefType(a.Variant))} = enumas {a.Value}, {a.Variant}",

        MakeInterface m => $"{m.Dest}: {TypeStr(new IrInterfaceType(m.Interface))} = mkiface " +
                           $"{m.Value}, {m.Concrete}",
        CallVirt c => CallVirtStr(c),
        TypeTest t => $"{t.Dest}: bool = typetest {t.Value}, {t.Target}",
        Downcast d => $"{d.Dest}: {TypeStr(d.Result)} = downcast {d.Value}, {d.Target}",
        StructCopy c => $"{c.Dest}: {TypeStr(new IrStructType(c.Type))} = structcopy {c.Value}",
        LoadGlobal l => $"{l.Dest}: {TypeStr(l.Type)} = ldglobal {l.Global}",
        MakeClosure m => $"{m.Dest}: {TypeStr(m.Type)} = mkclosure {m.Target}" +
                         (m.Environment is { } env ? $", {env}" : " (no captures)"),
        CallIndirect c => (c.Dest is { } d ? $"{d}: {TypeStr(c.ReturnType)} = " : "") +
                          $"callind {c.Callee}({string.Join(", ", c.Args)})" + (c.Throws ? " throws" : ""),
        StoreGlobal g => $"stglobal {g.Global}, {g.Value}",
        AddrLocal a => $"{a.Dest}: {TypeStr(new IrPlaceType(a.Type))} = addr {a.Local}",
        AddrField a => $"{a.Dest}: {TypeStr(new IrPlaceType(a.FieldType))} = addrfield {a.Object}, {a.Type}{a.Field}",
        AddrElem a => $"{a.Dest}: {TypeStr(new IrPlaceType(a.Element))} = addrelem {a.Array}, {a.Index}",
        AddrGlobal a => $"{a.Dest}: {TypeStr(new IrPlaceType(a.Type))} = addrglobal {a.Global}",
        LoadPlace l => $"{l.Dest}: {TypeStr(l.Type)} = loadplace {l.Place}",
        StorePlace s => $"storeplace {s.Place}, {s.Value}",
        MakeCoroutine m => $"{m.Dest}: {TypeStr(m.Type)} = mkcoro {m.Body}" +
                           (m.Args.Length > 0 ? $", {string.Join(", ", m.Args)}" : ""),
        ResumePull r => $"{r.Dest}: {(r.YieldType is IrScalarType { Kind: IrScalar.Void } ? "bool" : "?" + TypeStr(r.YieldType))} = next {r.Coroutine}"
                        + (r.Throws ? " throws" : ""),
        CoroutineDone d => $"{d.Dest}: bool = codone {d.Coroutine}",
        CoroutineResult r => $"{r.Dest}: ?{TypeStr(r.ResultType)} = coresult {r.Coroutine}",
        CoroutineClosing c => $"{c.Dest}: bool = coclosing",
        CoroutineClose c => $"coclose {c.Coroutine}, drops {c.Cancelled}" + (c.Throws ? " throws" : ""),
        YieldSuspend y => $"yield{(y.Dynamic ? ".dynamic" : "")} {TypeStr(y.YieldType)}" +
                          (y.Value is { } v ? $" {v}" : ""),
        CurrentError e => $"{e.Dest}: {TypeStr(e.Type)} = curerr",
        ClearError => "clearerr",
        StashError s => $"stash s{s.Stash}",
        RestoreError r => $"restore s{r.Stash}",
        SuppressError s => $"suppress s{s.Stash}",
        SuppressedErrors s => $"{s.Dest}: {TypeStr(s.Type)} = suppressed s{s.Stash}",
        ErrorTrace t => $"{t.Dest}: {TypeStr(t.Type)} = errtrace s{t.Stash}",
        BlackBox b => $"{b.Dest}: {TypeStr(b.Type)} = blackbox {b.Value}",
        KeepAlive k => $"keepalive {k.Value}",
        CountedLoopHead h => $"countedhead{(h.Mined ? ".mined" : "")} {h.Cursor}, {h.Last}",
        StripBlock s => $"{s.End}: i64 = stripblock {s.Cursor}, {s.Last}",
        PlaceAt p => $"{p.Dest}: {TypeStr(new IrPlaceType(p.Type))} = placeat {p.Address}",
        PlaceAddress p => $"{p.Dest}: u64 = placeaddr {p.Place}",
        SizeOf s => $"{s.Dest}: u64 = {(s.Align ? "alignof" : "sizeof")} {TypeStr(s.Type)}",
        CCallback c => $"{c.Dest}: cfn = ccallback fn#{c.Function.Value}",
        RootClosure r => $"{r.Dest}: u64 = rootclosure {r.Closure}",
        RootObject r => $"{r.Dest}: u64 = rootobject {r.Value}",
        RootedObject r => $"{r.Dest}: {TypeStr(r.Type)} = rootedobject {r.Root}",
        CClosureCallback c => $"{c.Dest}: cfn = cclosurecallback {TypeStr(c.Closure)} userdata#{c.Userdata}",
        CallCPointer c => (c.Dest is { } d ? $"{d}: {TypeStr(c.ReturnType)} = " : "")
                          + $"callc {c.Callee}({string.Join(", ", c.Args)})",
        DataAddress d => $"{d.Dest}: u64 = dataaddress {d.Value}{(d.NeverNull ? " nonnull" : "")}",
        _ => throw new InternalCompilationException($"ir-printer: unhandled op {op.GetType().Name}")
    };

    /// <summary>Shows the interface and the slot rather than a method name: the slot is what the call
    /// goes through.</summary>
    private static string CallVirtStr(CallVirt c)
    {
        var args = string.Join(", ", c.Args);
        var target = $"{c.Interface}#{c.Slot.ToString(CultureInfo.InvariantCulture)}";
        return c.Dest is { } dest
            ? $"{dest}: {TypeStr(c.ReturnType)} = callvirt {target}({args})"
            : $"callvirt {target}({args})";
    }

    private static string CallStr(Call k, CallContext ctx)
    {
        var args = string.Join(", ", k.Args);
        var target = ctx.NameOf(k.Target);
        if (k.Dest is not { } dest)
            return $"call {target}({args})";
        var ret = ctx.ReturnTypeOf(k.Target);
        return $"{dest}: {(ret is null ? "?" : TypeStr(ret))} = call {target}({args})";
    }

    /// <summary>Native calls show the SYMBOLIC NAME: it is what the C calls.</summary>
    private static string CallImportStr(CallImport k, CallContext ctx)
    {
        var args = string.Join(", ", k.Args);
        var import = ctx.ImportOf(k.Target);
        var name = import?.Name ?? k.Target.ToString();

        if (k.Dest is not { } dest) return $"callimport {name}({args})";
        var ret = import?.ReturnType;
        return $"{dest}: {(ret is null ? "?" : TypeStr(ret))} = callimport {name}({args})";
    }

    private static string TermStr(IrTerminator term) => term switch
    {
        Return r => r.Value is { } v ? $"ret {v}" : "ret",
        Branch b => $"br {b.Target}",
        CondBranch c => $"condbr {c.Cond} -> {c.IfTrue}, {c.IfFalse}",
        Unreachable => "unreachable",
        Throw t => $"throw {t.Value} -> {t.Landing}",
        ErrorBranch e => $"onerror {e.OnError} else {e.Continue}",
        Propagate => "propagate",
        PanicError => "panicerror",
        _ => throw new InternalCompilationException($"ir-printer: unhandled terminator {term.GetType().Name}")
    };

    // --- formatting helpers ---

    /// <summary>The C compiler's hints, as ' [alwaysinline noinline cold]'; nothing
    /// without one.</summary>
    private static string Hints(IrHints hints) => hints == IrHints.None ? "" :
        " [" + string.Join(' ', new[] { (IrHints.AlwaysInline, "alwaysinline"), (IrHints.NoInline, "noinline"), (IrHints.Cold, "cold") }
            .Where(h => hints.HasFlag(h.Item1)).Select(h => h.Item2)) + "]";

    // Internal: the ImportTable keys per-signature imports by this display, so the one type
    // spelling stays the one there is.
    internal static string TypeStr(IrType t) => t switch
    {
        IrScalarType s => IrNames.Scalar(s.Kind),
        IrRefType r => $"&{r.Type}",
        IrArrayType a => $"{TypeStr(a.Element)}[]",
        IrSliceType s => $"Slice<{TypeStr(s.Element)}>",
        IrInlineArrayType ia => $"{TypeStr(ia.Element)}[{ia.Length}]",
        IrOptionalType o => $"?{TypeStr(o.Inner)}",
        IrEnumType e => $"enum {e.Type}",
        IrInterfaceType i => $"dyn {i.Type}",
        IrStructType v => $"val {v.Type}",
        IrFunctionType f => $"fn({string.Join(", ", f.Parameters.Select(TypeStr))}) -> {TypeStr(f.Return)}",
        IrCoroutineType c => $"coroutine<{TypeStr(c.Yield)}, {TypeStr(c.Result)}>",
        IrPlaceType p => $"place {TypeStr(p.Value)}",
        _ => throw new InternalCompilationException($"ir-printer: type not printable: {t.GetType().Name}")
    };

    private static string ConstStr(IrConstValue v) => v switch
    {
        IntConst i => i.Value.ToString(CultureInfo.InvariantCulture),
        FloatConst f => Floats.Render(f.Value),
        BoolConst b => b.Value ? "true" : "false",
        CharConst c => c.CodePoint.ToString(CultureInfo.InvariantCulture),
        StringConst s => Quote(s.Value),
        ArrayConst a => $"[{string.Join(", ", a.Elements.Select(ConstStr))}]",
        // never in a const the lowering made; a verifier finding names them all the same
        StructConst s => $"{{{string.Join(", ", s.Fields.Select(ConstStr))}}}",
        VariantConst variant => $"#{variant.Variant}({string.Join(", ", variant.Fields.Select(ConstStr))})",
        OptionalConst { Value: { } inner } => $"some {ConstStr(inner)}",
        OptionalConst => "none",
        _ => throw new InternalCompilationException($"ir-printer: unhandled const {v.GetType().Name}")
    };

    // Escaping as in AstDumper.Quote; keep them consistent so string snapshots do not drift.
    private static string Quote(string s)
    {
        var sb = new StringBuilder();
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append($"\\u{(int)c:x4}");
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }
}
