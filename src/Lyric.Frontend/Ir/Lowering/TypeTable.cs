using Lyric.AST;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Ir.Lowering;

/// <summary>
/// Assigns a <see cref="TypeId"/> to every lowered <c>class</c> and builds its layout.
///
/// <para>INTERNED ON DEMAND, as in <see cref="ImportTable"/>: a declared but never used class does not
/// belong in the module's type table. The order follows the lowering order and is therefore
/// deterministic.</para>
///
/// <para>THE ID IS ASSIGNED BEFORE THE LAYOUT. That is the whole trick making
/// <c>class Node { next: Node }</c> possible: on entry the place is reserved and the id recorded, and
/// only then are the field types lowered. A recursive reference then already finds the id and
/// terminates rather than interning itself again. The same two-phase shape as the function lowering,
/// and for the same reason.</para>
///
/// <para>FIELD ORDER COMES FROM THE AST, NOT FROM THE SYMBOL TABLE. The field index is the slot in the
/// object — it has to be declaration order, and only the AST list guarantees that. A symbol table is a
/// map, and relying on its enumeration order would hang a layout on an implementation detail.</para>
/// </summary>
internal sealed partial class TypeTable
{
    private readonly Dictionary<TypeSymbol, TypeId> _assigned = new(ReferenceEqualityComparer.Instance);
    private readonly List<IrTypeDef> _defs = new();
    private readonly Dictionary<TypeSymbol, UnsupportedConstructException> _failed =
        new(ReferenceEqualityComparer.Instance);
    /// <summary>The variant names per enum entry, for the lowering only; the IR holds the index.
    /// </summary>
    private readonly Dictionary<int, string[]> _variantNames = new();
    private readonly BindingResult _binding;

    /// <param name="binding">The resolver has already bound every <c>NamedType</c> to its symbol. Using
    /// this table instead of resolving names again is not convenience: a second resolution would be a
    /// second truth about visibility and shadowing.</param>
    public TypeTable(BindingResult binding) => _binding = binding;

    /// <summary>The name binding, for the conformance questions the lowering asks.</summary>
    public BindingResult Binding => _binding;

    /// <summary>The compilation, when the lowerer passes it through. Needed for two questions that
    /// cannot be answered without it: which symbol a builtin type has, and which <c>extend</c> blocks are
    /// visible.</summary>
    public Compilation? Compilation { get; init; }

    /// <summary>Type checker results, used when resolving associated type bindings stored per compilation.</summary>
    public TypeResult? Types { get; init; }

    /// <summary>How <c>comptime</c> sites lower in this run; <c>null</c> for a check. Carried
    /// here because the table reaches every <see cref="FunctionLowerer"/> already — globals,
    /// instances and extensions included — and a site may stand in any of them.</summary>
    public ComptimeTable? Comptime { get; init; }

    /// <summary>The quotes the lowering met, numbered as their imports are.</summary>
    public List<IrQuote> Quotes { get; } = [];

    public int NoteQuote(Lyric.AST.QuoteExpr quote, string module)
    {
        Quotes.Add(new IrQuote(quote, module));
        return Quotes.Count - 1;
    }

    /// <summary>The worklist of used extension methods. It hangs here rather than being threaded through
    /// every lowerer: EVERY one has the TypeTable anyway, and the alternative would be an extra parameter
    /// on four tables (instances, lambdas, coroutines, extensions themselves) — four opportunities to
    /// forget it in one place.</summary>
    public ExtensionTable? Extensions { get; set; }

    /// <summary>The symbol behind a primitive type (<c>int</c>, <c>string</c>, …), the anchor an
    /// <c>extend int { … }</c> hangs on. Primitives have no symbol in <see cref="TypeFacts.SymbolOf"/>:
    /// a built-in's value reaches an interface slot through a box of its own
    /// (<see cref="BoxOfBuiltin"/>), not as a type the table interns.</summary>
    public TypeSymbol? BuiltinSymbolOf(LyrType type) =>
        type is PrimitiveType or StringViewType && Compilation is { } comp
            ? comp.Builtins.LookupLocal(TypeFacts.Display(type)) as TypeSymbol
            : null;

    /// <summary>The built-in an IR value type stands for, where a box of it can be made: a scalar,
    /// and the view a string gives (<c>Slice&lt;u8&gt;</c> — no other view becomes an interface
    /// value, 05 §13 rule 6).</summary>
    public TypeSymbol? BuiltinOfIr(IrType type)
    {
        var name = type switch
        {
            IrScalarType { Kind: var kind } => kind switch
            {
                IrScalar.I8 => "int8", IrScalar.I16 => "int16", IrScalar.I32 => "int32", IrScalar.I64 => "int",
                IrScalar.U8 => "uint8", IrScalar.U16 => "uint16", IrScalar.U32 => "uint32", IrScalar.U64 => "uint",
                IrScalar.F32 => "float32", IrScalar.F64 => "float",
                IrScalar.Bool => "bool", IrScalar.Char => "char", IrScalar.String => "string",
                _ => null,
            },
            IrSliceType { Element: IrScalarType { Kind: IrScalar.U8 } } => "StringView",
            _ => null,
        };
        return name is not null ? Compilation?.Builtins.LookupLocal(name) as TypeSymbol : null;
    }

    private readonly List<(TypeSymbol Builtin, IrType Payload, TypeId Id)> _builtinBoxes = new();

    private readonly List<(IrType Payload, TypeId Id)> _shapeBoxes = new();

    private readonly HashSet<(TypeId Concrete, TypeId Iface)> _lifted = new();

    /// <summary>The pairs a value was made into an interface value through, the concrete type and
    /// the interface: a conformance a block gives reaches a table only where one is made (05 §13
    /// rules 6, 8), its parents with it.</summary>
    public IReadOnlyCollection<(TypeId Concrete, TypeId Iface)> Lifted => _lifted;

    public void MarkLifted(TypeId concrete, TypeId iface) => _lifted.Add((concrete, iface));

    private readonly HashSet<TypeId> _asked = new();

    /// <summary>The interfaces a type test or a type pattern asks a value about (05 §9 rules 2, 5): a
    /// conformance a block gives reaches their tables for every type a value of an interface holds.</summary>
    public IReadOnlyCollection<TypeId> Asked => _asked;

    public TypeId MarkAsked(TypeId iface)
    {
        _asked.Add(iface);
        return iface;
    }

    /// <summary>Is a row of the type for the interface wanted: a value of it made into the interface or
    /// a child of it, or one made into any interface where a type test asks about this one?</summary>
    public bool RowWanted(TypeId concrete, TypeId iface, Func<TypeId, bool> liftedIntoIt) =>
        liftedIntoIt(concrete) || _asked.Contains(iface) && _lifted.Any(l => l.Concrete == concrete);

    /// <summary>The boxes a shape's value went into an interface value through (05 §13 rule 6):
    /// their rows are built from the blocks that gave the shape the interface.</summary>
    public IReadOnlyList<(IrType Payload, TypeId Id)> ShapeBoxes => _shapeBoxes;

    /// <summary>The box of a shape's value — an array, an optional, a tuple, a function —, as a
    /// built-in's: one field, the value; interned by the value's type and by its text, which two
    /// types of one representation do not share ('fn() -> int' with and without 'throws').</summary>
    public TypeId BoxOfShape(IrType payload, string shown, string identity)
    {
        foreach (var (existing, id) in _shapeBoxes)
            if (IrType.Equal(existing, payload) && _defs[id.Value].Identity == identity) return id;
        var fresh = new TypeId(_defs.Count);
        _defs.Add(new IrTypeDef($"<box:{shown}>", [payload], ["value"]) { IsStruct = true, IsBuiltinBox = true, Identity = identity });
        _shapeBoxes.Add((payload, fresh));
        return fresh;
    }

    /// <summary>Gives a named type the text that tells it from every other.</summary>
    public void Identify(TypeId id, string identity) => _defs[id.Value] = _defs[id.Value] with { Identity = identity };

    /// <summary>The boxes a built-in's value went into an interface value through, with the
    /// built-in's symbol: their table rows are built from its blocks.</summary>
    public IReadOnlyList<(TypeSymbol Builtin, IrType Payload, TypeId Id)> BuiltinBoxes => _builtinBoxes;

    /// <summary>
    /// The box of a built-in's value — a value is boxed at the step into an interface, always: an
    /// entry whose one field is the value itself. Interned by the
    /// value's type, as a cell is: two boxes of an <c>int</c> are one type. A string is boxed too
    /// — the data word of an interface value is always a reference to a box or an object, and a
    /// string's own header describes no table.
    /// </summary>
    public TypeId BoxOfBuiltin(IrType payload, TypeSymbol builtin)
    {
        foreach (var (_, existing, id) in _builtinBoxes)
            if (IrType.Equal(existing, payload)) return id;
        var fresh = new TypeId(_defs.Count);
        _defs.Add(new IrTypeDef($"<box:{builtin.Name}>", [payload], ["value"]) { IsStruct = true, IsBuiltinBox = true, Identity = builtin.Name });
        _builtinBoxes.Add((builtin, payload, fresh));
        return fresh;
    }

    /// <summary>The <c>extend</c> block this method symbol belongs to, with the target name and the
    /// declaring module, the two facts the mangling needs. <c>null</c> when the symbol is not an
    /// extension method.</summary>
    public (ModuleSymbol Module, string TargetName, TypeSymbol Target, TypeNode TargetNode)?
        ExtensionOwnerOf(FunctionSymbol symbol)
    {
        if (Compilation is not { } comp) return null;
        foreach (var block in comp.Extensions.Blocks)
        {
            if (block.Target is not { } target) continue;
            foreach (var method in block.Methods)
                if (ReferenceEquals(method, symbol))
                    return (block.Module, target.Name, target, block.Decl.Target);
        }
        return null;
    }

    /// <summary>The block a method was declared in, or <c>null</c> for an ordinary function.</summary>
    public ExtensionBlock? BlockOf(FunctionSymbol method) => Compilation?.Extensions.BlockOf(method);

    /// <summary>The constant of this name a type holds — in its body, or added by a non-generic
    /// block (05 §6 rule 2) — or <c>null</c>.</summary>
    public GlobalSymbol? StaticOf(TypeSymbol target, string member)
    {
        if (target.Members.LookupLocal(member) is GlobalSymbol own) return own;
        if (Compilation is not { } comp) return null;
        foreach (var block in comp.Extensions.Blocks)
            // A generic block's too: one per instance, the read binds the block's parameters
            // (GlobalTable.FoldedOf). A type holds one constant of a name (05 §6 rule 2).
            if (ReferenceEquals(block.Target, target)
                && block.MethodScope.LookupLocal(member) is GlobalSymbol added)
                return added;
        return null;
    }

    /// <summary>An extension method of this name on this type, across all visible <c>extend</c> blocks.
    /// </summary>
    public FunctionSymbol? ExtensionMethod(TypeSymbol target, string member)
    {
        if (Compilation is not { } comp) return null;
        foreach (var block in comp.Extensions.Blocks)
        {
            if (!ReferenceEquals(block.Target, target)) continue;
            if (block.MethodScope.LookupLocal(member) is FunctionSymbol found) return found;
        }
        return null;
    }

    public List<IrTypeDef> Defs => _defs;

    /// <summary>The interface behind a constraint (<c>T :: [P]</c>). The lowerer needs it to find a
    /// default method the concrete type does not have itself; the resolution belongs here, because the
    /// binding lives here.</summary>
    public TypeSymbol? ConstraintInterface(TypeNode node) => Conformance.InterfaceOf(node, _binding);

    /// <summary>The struct, class or enum that declares <paramref name="member"/> in its BODY;
    /// <c>null</c> for a free function, a block's member and an interface's.</summary>
    public static TypeSymbol? TypeDeclaring(FunctionSymbol member) =>
        member.Home?.Members.Symbols.OfType<TypeSymbol>()
            .FirstOrDefault(t => t.Kind is TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum
                                 && t.Members.Symbols.Contains(member));

    /// <summary>The interface that declares <paramref name="member"/> among its own members;
    /// <c>null</c> for a member of anything else.</summary>
    public static TypeSymbol? InterfaceOwning(FunctionSymbol member) =>
        member.Home?.Members.Symbols.OfType<TypeSymbol>()
            .FirstOrDefault(t => t.Kind == TypeSymbolKind.Interface && t.Members.Symbols.Contains(member));

    /// <summary>The interface among <paramref name="concrete"/>'s conformances — its own list and
    /// every extend block, parents included — that declares <paramref name="member"/> itself, or
    /// <c>null</c>: the sema bound a call to an interface's member on a concrete receiver (the
    /// qualified form, a delegated member), and the call goes through that interface's table.</summary>
    public TypeSymbol? InterfaceDeclaring(TypeSymbol concrete, FunctionSymbol member)
    {
        IEnumerable<TypeSymbol> declared = Conformance.DeclaredInterfaces(concrete, _binding);
        if (Compilation is { } comp)
            declared = declared.Concat(comp.Extensions.Blocks
                .Where(b => ReferenceEquals(b.Target, concrete))
                .SelectMany(b => b.Decl.Interfaces)
                .Select(n => Conformance.InterfaceOf(n, _binding)).OfType<TypeSymbol>()
                .SelectMany(i => Conformance.WithParents(i, _binding)));
        foreach (var iface in declared)
            if (iface.Members.LookupLocal(member.Name) is { } found && ReferenceEquals(found, member))
                return iface;
        return null;
    }

    /// <summary>The interface <paramref name="ts"/> inherits a member named <paramref name="member"/>
    /// from, or <c>null</c> when none has it.
    ///
    /// <para>Needed for default methods: such a method belongs to the INTERFACE, its <c>this</c> is the
    /// interface type, and no direct call leads there. The receiver has to be lifted first. This is
    /// called only when the concrete type does NOT have the member itself, since an own member beats a
    /// default.</para></summary>
    public TypeSymbol? InterfaceProviding(TypeSymbol ts, string member)
    {
        foreach (var iface in Conformance.DeclaredInterfaces(ts, _binding))
            if (iface.Members.LookupLocal(member) is FunctionSymbol)
                return iface;
        return null;
    }

    /// <summary>Does this type name one interface SEVERAL times in its conformances — its own
    /// <c>::</c> list and every visible <c>extend</c> block together?
    ///
    /// <para>Only the arithmetic interfaces allow it, and only with different type arguments:
    /// <c>Mul&lt;int, Vec2&gt;</c> beside <c>Mul&lt;Vec2, Vec2&gt;</c>. Then the method NAME stops
    /// identifying the implementation — both are called <c>mul</c> — and a caller that resolves
    /// by name picks whichever comes first. Whoever asks this takes the route that goes by the
    /// interface INSTANCE instead.</para></summary>
    public bool ConformsSeveralTimes(TypeSymbol ts, TypeSymbol iface)
    {
        var count = 0;
        foreach (var node in DeclaredNodesOf(ts))
            if (ReferenceEquals(Conformance.InterfaceOf(node, _binding), iface)) count++;

        if (Compilation is { } comp)
            foreach (var block in comp.Extensions.Blocks)
            {
                if (!ReferenceEquals(block.Target, ts)) continue;
                foreach (var node in block.Decl.Interfaces)
                    if (ReferenceEquals(Conformance.InterfaceOf(node, _binding), iface)) count++;
            }

        return count > 1;
    }

    private static TypeNode[] DeclaredNodesOf(TypeSymbol ts) => ts.Declaration switch
    {
        ClassDecl c => c.Interfaces,
        StructDecl v => v.Interfaces,
        EnumDecl e => e.Interfaces,
        _ => [],
    };

    /// <summary>The same question one step further in: which interface of <paramref name="iface"/>'s
    /// own CHAIN declares <paramref name="member"/>. A constraint names one interface, and the member
    /// it promises may be its parent's — abstract or default alike.
    ///
    /// <para>The answer is the interface the receiver is lifted to, so it is the DECLARING one rather
    /// than the constrained one: its slot index and its default's <c>this</c> then agree, which is what
    /// keeps the lifted value usable for both the dispatch and, afterwards, the devirtualizer.</para>
    /// </summary>
    public TypeSymbol? InterfaceInChainProviding(TypeSymbol iface, string member)
    {
        foreach (var candidate in Conformance.WithParents(iface, _binding))
            if (candidate.Members.LookupLocal(member) is FunctionSymbol)
                return candidate;
        return null;
    }

    /// <summary>One cell per element type: <c>&lt;cell:int&gt;</c> exists exactly once, however many
    /// variables live in it.</summary>
    private readonly List<(IrType Element, TypeId Id)> _cells = new();

    /// <summary>
    /// Instances of generic types, under their full name (<c>Box&lt;int&gt;</c>).
    ///
    /// <para>Separate from <see cref="_assigned"/>, where the SYMBOL is the key: <c>Box&lt;int&gt;</c>
    /// and <c>Box&lt;string&gt;</c> share one and are still two types with different layouts.</para>
    /// </summary>
    private readonly Dictionary<string, TypeId> _instances = new(StringComparer.Ordinal);

    /// <summary>Every interned generic instance with its type arguments.
    ///
    /// <para>The arguments stand there because the impl table needs them: a vtable row for
    /// <c>ListIterator&lt;int&gt;</c> has to record the method of the INSTANCE, and that arises only on
    /// request during the monomorphization. Without them, which instance was meant could not be computed
    /// back from the TypeId.</para></summary>
    private readonly List<(TypeSymbol Symbol, TypeId Id, LyrType[] Arguments)> _instanceSymbols = new();

    /// <summary>
    /// The type arguments currently being substituted while the layout of an instance is built.
    ///
    /// <para>A stack, because layouts nest: <c>Box&lt;Pair&lt;int&gt;&gt;</c> lowers the field
    /// <c>v: T</c> to <c>Pair&lt;int&gt;</c>, and its fields then need ITS substitution rather than that
    /// of <c>Box</c>.</para>
    /// </summary>
    private readonly Stack<IReadOnlyDictionary<string, LyrType>> _substitutions = new();

    /// <summary>The instances of generic types being laid out, each inside the one before it.</summary>
    private readonly List<(TypeSymbol Symbol, string Name)> _interning = new();

    /// <summary>The refusal of a type that grows: with the instances of functions that led to it,
    /// or else with the types it was laid out inside of.</summary>
    private UnsupportedConstructException Growing(TypeSymbol symbol) =>
        TypeGrowth.Refusal(symbol.Name,
            InstanceChain?.Invoke() is { Count: > 0 } instances ? instances : [.. _interning.Select(entry => entry.Name)],
            SpanOf(symbol));

    /// <summary>The instances of generic functions that led to the body being lowered, for the
    /// refusal of a type that grows with them.</summary>
    public Func<IReadOnlyList<string>>? InstanceChain { get; set; }

    /// <summary>One tuple layout per element sequence: <c>(int, int)</c> exists exactly once.</summary>
    private readonly List<(IrType[] Elements, TypeId Id)> _tuples = new();

    /// <summary>
    /// The type of a tuple: an object with one field per element.
    ///
    /// <para>No IR type and no opcode of its own, the same decision as for cells and closure
    /// environments. A tuple IS an object with N fields, so <c>newobj</c> and <c>ldfld</c> do it; the
    /// verifier checks it like any other object.</para>
    ///
    /// <para>A VALUE, a struct with positional fields: inline where it lies, copied at a binding
    /// point. The layout is the one C gives an anonymous struct, which the ABI hands over by
    /// value.</para>
    ///
    /// <para>Interned, because two tuples of the same shape have the same layout. The field names are
    /// the positions; a label of the written type is a name for the sema, not for the layout.</para>
    /// </summary>
    public IrStructType TupleOf(IrType[] elements)
    {
        foreach (var (existing, id) in _tuples)
            if (existing.Length == elements.Length
                && existing.Zip(elements).All(pair => IrType.Equal(pair.First, pair.Second)))
                return new IrStructType(id);

        var fresh = new TypeId(_defs.Count);
        var names = new string[elements.Length];
        for (var i = 0; i < names.Length; i++)
            names[i] = i.ToString(System.Globalization.CultureInfo.InvariantCulture);

        _defs.Add(new IrTypeDef("<tuple>", elements, names) { IsStruct = true });
        _tuples.Add((elements, fresh));
        return new IrStructType(fresh);
    }

    /// <summary>Is this type a cell? Asked when reading a capture: a captured cell transports a variable,
    /// and what the program wants to see is its content.</summary>
    public bool IsCell(TypeId id) => _cells.Any(c => c.Id == id);

    /// <summary>
    /// The type a captured <c>var</c> lives in: an object with ONE field.
    ///
    /// <para>Deliberately no IR type and no opcode of its own. A cell is an object, so <c>newobj</c>,
    /// <c>ldfld 0</c> and <c>stfld 0</c> do it — the verifier checks it like any other object and the
    /// IR printer shows it without a special case. A
    /// <c>newcell</c>/<c>ldcell</c>/<c>stcell</c> trio would be a second mechanism for "field of an
    /// object".</para>
    ///
    /// <para>Interned, because two cells of the same element type are indistinguishable. That keeps the
    /// type table small when a function has several <c>var</c> captures.</para>
    /// </summary>
    public IrRefType CellOf(IrType element)
    {
        foreach (var (existing, id) in _cells)
            if (IrType.Equal(existing, element)) return new IrRefType(id);

        var fresh = new TypeId(_defs.Count);
        _defs.Add(new IrTypeDef($"<cell>", [element], ["value"]) { IsClass = true });
        _cells.Add((element, fresh));
        return new IrRefType(fresh);
    }

    /// <summary>
    /// The type of a closure's environment: an object whose fields are the captured values.
    ///
    /// <para>NOT interned, unlike a cell: two lambdas with identically shaped captures still capture
    /// different variables, and sharing their environments would have no use — there are never two
    /// instances of the same environment type that could be saved.</para>
    ///
    /// <para>The name appears in disassembly and diagnostics and therefore carries the name of the
    /// function the lambda belongs to.</para>
    /// </summary>
    public IrRefType EnvironmentFor(string lambdaName, IrType[] fieldTypes, string[] fieldNames)
    {
        var id = new TypeId(_defs.Count);
        _defs.Add(new IrTypeDef($"<env:{lambdaName}>", fieldTypes, fieldNames) { IsClass = true });
        return new IrRefType(id);
    }

    /// <summary>The type of a value of this class: a reference, not an embedded value.</summary>
    public IrRefType RefTo(TypeSymbol symbol) => new(Intern(symbol));

    /// <summary>The type of an enum value: a reference to the enum entry rather than to a variant. Which
    /// variant is present stands in its slot 0 at runtime.</summary>
    public IrEnumType EnumOf(TypeSymbol symbol) => new(Intern(symbol));

    /// <summary>The type of a value addressed through an interface.</summary>
    public IrInterfaceType InterfaceOf(TypeSymbol symbol) => new(Intern(symbol));

    /// <summary>
    /// The interface as a concrete type DECLARES it: for <c>class C :: [Iterator&lt;int&gt;]</c>
    /// and the provider <c>Iterator</c>, the entry of <c>Iterator&lt;int&gt;</c>.
    ///
    /// <para>Needed wherever a receiver is lifted to reach an interface default: a generic
    /// interface has no entry of its own, so lifting into the definition throws. Falls back to the
    /// bare symbol when the type does not name it directly — a non-generic interface, or one
    /// reached through a parent, where the definition IS the entry.</para>
    /// </summary>
    public IrInterfaceType InterfaceAsDeclared(TypeSymbol concrete, TypeSymbol iface, Core.Span span)
    {
        var declared = concrete.Declaration switch
        {
            ClassDecl c => c.Interfaces,
            StructDecl v => v.Interfaces,
            EnumDecl e => e.Interfaces,
            _ => (TypeNode[])[],
        };

        foreach (var node in declared)
            if (Conformance.InterfaceOf(node, _binding) is { } written
                && ReferenceEquals(written, iface))
                return InterfaceOf(node, span);

        return InterfaceOf(iface);
    }

    /// <summary>
    /// The interface as it is WRITTEN at a constraint: <c>Source&lt;int&gt;</c> rather than
    /// <c>Source</c>.
    ///
    /// <para>A generic interface has no entry of its own — only its instances do, exactly as for a
    /// generic class. Interning the definition throws, which is what a default method of a
    /// generic interface used to run into: the constraint path lifts its receiver into an
    /// interface value, and the value needs a type that exists.</para>
    /// </summary>
    public IrInterfaceType InterfaceOf(TypeNode node, Core.Span span)
    {
        if (node is NamedType written && Conformance.InterfaceOf(node, _binding) is { } definition)
        {
            if (written.TypeArguments.Length > 0 || definition.Generics.Length > 0)
            {
                // 'Add<Out = T>': a named argument fixes an associated type and is no type
                // argument of the interface.
                var resolved = written.TypeArguments
                    .Where((_, i) => written.ArgumentNames is not { } names || i >= names.Length || names[i] is null)
                    .Select(a => Resolve(a, span)).ToList();
                return new IrInterfaceType(Intern(definition, WithDefaults(definition, resolved, span)));
            }
            return InterfaceOf(definition);
        }

        throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
            "a constraint that is not an interface reached the lowering", span);
    }

    /// <summary>Finds the concrete type arguments of generic interface <paramref name="iface"/>
    /// as implemented by <paramref name="conformer"/>, or <c>null</c> if none is found.</summary>
    public LyrType[]? InterfaceArgumentsOn(LyrType conformer, TypeSymbol iface, Core.Span span)
    {
        if (iface.Generics.Length == 0) return [];

        LyrType[]? MatchNode(TypeNode node)
        {
            var resolved = Resolve(node, span);
            if (resolved is GenericInstance inst && ReferenceEquals(inst.Definition, iface))
                return inst.Arguments;
            if (resolved is GenericInstance parentInst && parentInst.Definition.Declaration is InterfaceDecl parentDecl)
            {
                var map = new Dictionary<string, LyrType>(StringComparer.Ordinal);
                for (var i = 0; i < Math.Min(parentInst.Definition.Generics.Length, parentInst.Arguments.Length); i++)
                    map[parentInst.Definition.Generics[i].Name] = parentInst.Arguments[i];
                using var _ = PushSubstitution(map);
                foreach (var gp in parentDecl.Interfaces)
                    if (MatchNode(gp) is { } found) return found;
            }
            else if (resolved is NamedRef { Symbol: { Kind: TypeSymbolKind.Interface, Declaration: InterfaceDecl plainDecl } })
            {
                foreach (var gp in plainDecl.Interfaces)
                    if (MatchNode(gp) is { } found) return found;
            }
            return null;
        }

        LyrType[]? SearchType(TypeSymbol symbol)
        {
            var declared = symbol.Declaration switch
            {
                ClassDecl c => c.Interfaces,
                StructDecl s => s.Interfaces,
                EnumDecl e => e.Interfaces,
                InterfaceDecl i => i.Interfaces,
                _ => (TypeNode[])[],
            };
            foreach (var n in declared)
                if (MatchNode(n) is { } found) return found;
            if (Compilation is { } comp)
                foreach (var block in comp.Extensions.Blocks)
                    if (ReferenceEquals(block.Target, symbol))
                        foreach (var n in block.Decl.Interfaces)
                            if (MatchNode(n) is { } found) return found;
            return null;
        }

        switch (conformer)
        {
            case NamedRef nr:
                return SearchType(nr.Symbol);
            case GenericInstance gi:
            {
                var map = new Dictionary<string, LyrType>(StringComparer.Ordinal);
                for (var i = 0; i < Math.Min(gi.Definition.Generics.Length, gi.Arguments.Length); i++)
                    map[gi.Definition.Generics[i].Name] = gi.Arguments[i];
                using var _ = PushSubstitution(map);
                if (SearchType(gi.Definition) is { } direct) return direct;
                break;
            }
        }

        if (BuiltinSymbolOf(conformer) is { } builtin && SearchType(builtin) is { } fromBuiltin)
            return fromBuiltin;

        if (Compilation is { } compilation)
            foreach (var block in compilation.Extensions.Blocks)
            {
                if (block.TargetType is not { } pattern) continue;
                var matched = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
                if (!TypeFacts.Match(pattern, conformer, matched)) continue;
                var map = new Dictionary<string, LyrType>(StringComparer.Ordinal);
                foreach (var kv in matched) map[kv.Key.Name] = kv.Value;
                using var _ = PushSubstitution(map);
                foreach (var n in block.Decl.Interfaces)
                    if (MatchNode(n) is { } found) return found;
            }

        return null;
    }

    /// <summary>The type of a <c>struct</c> value: the same layout as a class, but value
    /// semantics.</summary>
    public IrStructType StructOf(TypeSymbol symbol) => new(Intern(symbol));

    /// <summary>Is this table entry a value type? The lowering asks to decide whether a
    /// <c>structcopy</c> is needed at a binding point.</summary>
    public bool IsStruct(TypeId id) => _defs[id.Value].IsStruct;

    /// <summary>
    /// The method slot of an interface. The INDEX is the contract, not the name: it is fixed at compile
    /// time, because Lyric is statically typed and has no monkey patching, exactly like the field index
    /// of a class.
    /// </summary>
    public int SlotOf(TypeSymbol interfaceSymbol, string method, Core.Span span)
    {
        var def = _defs[Intern(interfaceSymbol).Value];
        var index = Array.IndexOf(def.MethodSlots, method);
        if (index >= 0) return index;

        throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
            $"interface '{interfaceSymbol.Name}' has no method '{method}'", span);
    }

    /// <summary>The slot names of an interface, in declaration order. The <see cref="ModuleLowerer"/>
    /// needs them to fill the vtable rows.</summary>
    public string[] MethodSlotsOf(TypeId id) => _defs[id.Value].MethodSlots;

    /// <summary>All types interned so far with their symbol, the basis of the impl table. Only what was
    /// interned stands in the program, and only that needs vtable rows.</summary>
    public IEnumerable<(TypeSymbol Symbol, TypeId Id)> Interned =>
        _assigned.Select(pair => (pair.Key, pair.Value))
            .Concat(_instanceSymbols.Select(entry => (entry.Symbol, entry.Id)));

    /// <summary>The generic instance behind a TypeId, or <c>null</c> when the type is not generic. The
    /// impl table needs it to record the method of the instance rather than of the definition.</summary>
    public GenericInstance? InstanceOf(TypeId id)
    {
        foreach (var entry in _instanceSymbols)
            if (entry.Id.Value == id.Value && entry.Arguments.Length > 0)
                return new GenericInstance(entry.Symbol, entry.Arguments);
        return null;
    }

    public bool IsInterface(TypeId id) => _defs[id.Value].IsInterface;

    /// <summary>The symbol a type was interned for — a generic one's definition —, or <c>null</c>.</summary>
    public TypeSymbol? SymbolOfId(TypeId id) =>
        Interned.FirstOrDefault(entry => entry.Id.Value == id.Value).Symbol;

    /// <summary>
    /// The Types index of a variant. A variant is a layout entry of its own, and its slot 0 is the tag.
    ///
    /// <para>THE ENTRY COMES IN, IT IS NOT DETERMINED HERE. For a generic enum the variant hangs on the
    /// INSTANCE — <c>Opt&lt;int&gt;.Some</c> and <c>Opt&lt;string&gt;.Some</c> are different layouts. If
    /// this method determined the entry from the symbol itself, it would decide a second time which
    /// instance was meant, and without knowing the type arguments.</para>
    /// </summary>
    public TypeId VariantOf(TypeId enumId, string variantName, Core.Span span)
    {
        var index = Array.IndexOf(_variantNames[enumId.Value], variantName);
        if (index >= 0) return _defs[enumId.Value].Variants[index];

        throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
            $"'{_defs[enumId.Value].Name}' has no variant '{variantName}'", span);
    }

    /// <summary>The tag number of a variant: its index in declaration order. It is the same for all
    /// instances, because it comes from the declaration; the ENTRY is not.</summary>
    public int TagOf(TypeId enumId, string variantName, Core.Span span)
    {
        var index = Array.IndexOf(_variantNames[enumId.Value], variantName);
        if (index >= 0) return index;

        throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
            $"'{_defs[enumId.Value].Name}' has no variant '{variantName}'", span);
    }

    private Action<TypeSymbol, IReadOnlyList<LyrType>, Core.Span>? _asserted;

    /// <summary>The instances interned before anyone listened.</summary>
    private readonly List<(TypeSymbol, IReadOnlyList<LyrType>, Core.Span)> _untold = [];

    /// <summary>Where the type being resolved stands, for the instances it interns.</summary>
    private Core.Span? _asking;

    /// <summary>Told of every generic instance the hoisting pass interns, and where it was asked
    /// for: the conditions of a type's body are asked for each.</summary>
    public Action<TypeSymbol, IReadOnlyList<LyrType>, Core.Span> AssertedInstance
    {
        set
        {
            _asserted = value;
            foreach (var (symbol, arguments, at) in _untold) value(symbol, arguments, at);
            _untold.Clear();
        }
    }

    private void Told(TypeSymbol symbol, IReadOnlyList<LyrType> arguments)
    {
        if (Comptime is not { Hoist: true }) return;
        var at = _asking ?? SpanOf(symbol);
        if (_asserted is null) _untold.Add((symbol, arguments.ToArray(), at));
        else _asserted(symbol, arguments.ToArray(), at);
    }

    /// <summary>The type a field is declared with, as a value of it is held.</summary>
    public IrType FieldTypeOf(FieldDecl field) => ValueOf(Lower(field.Type, field.Span));

    private static IrScalar BackingScalar(string name) => name switch
    {
        "uint8" => IrScalar.U8, "uint16" => IrScalar.U16, "uint32" => IrScalar.U32, _ => IrScalar.U64,
    };

    public TypeId Intern(TypeSymbol symbol) => Intern(symbol, []);

    /// <summary>
    /// The <see cref="TypeId"/> of a type; for a generic one that of its INSTANCE for exactly these type
    /// arguments.
    ///
    /// <para><c>Box&lt;int&gt;</c> and <c>Box&lt;string&gt;</c> get different entries with their own
    /// layout. That is the same monomorphization as for functions and for the same reason: C knows
    /// no generics, so a field layout has to be settled at compile time.</para>
    /// </summary>
    public TypeId Intern(TypeSymbol symbol, IReadOnlyList<LyrType> typeArguments)
    {
        if (symbol.Generics.Length > 0)
        {
            if (typeArguments.Count != symbol.Generics.Length)
                throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
                    $"generic type '{symbol.Name}' needs {symbol.Generics.Length} type "
                    + $"argument(s), got {typeArguments.Count}", SpanOf(symbol));

            // A type whose fields name ever larger instances of itself never stops being laid out:
            // the arguments are bounded, and asked before anything is made of them (#1008).
            if (TypeGrowth.Exceeded(typeArguments)) throw Growing(symbol);

            // By the types, not their names: 'Box<Cat>' of two modules' 'Cat's is two layouts,
            // and so is 'Box<int>' of two modules' 'Box'es — the key holds every path. The entry's
            // name leaves its own module out, which the entry carries beside it.
            var key = InstanceNames.Of(new GenericInstance(symbol, typeArguments.ToArray()), Compilation);
            if (_instances.TryGetValue(key, out var known)) return known;
            // Laying out an instance lays out what its fields name, one inside the other: a type
            // that comes back in itself with a further argument each time ends the stack long before
            // its arguments are large, so the stack is asked as well as the count — with a reserve, since
            // naming the next instance walks its arguments as deep as they are nested by then.
            var inside = 0;
            foreach (var outer in _interning)
                if (ReferenceEquals(outer.Symbol, symbol)) inside++;
            if (inside > 0 && (inside >= TypeGrowth.MaxNesting || !Core.StackGuard.HasRoomFor(256)))
                throw Growing(symbol);

            Told(symbol, typeArguments);
            var instanceName = InstanceNames.Entry(symbol, typeArguments, Compilation);

            var mapping = new Dictionary<string, LyrType>(StringComparer.Ordinal);
            for (var i = 0; i < symbol.Generics.Length; i++)
                mapping[symbol.Generics[i].Name] = typeArguments[i];

            _substitutions.Push(mapping);
            _interning.Add((symbol,
                $"{symbol.Name}<{string.Join(", ", typeArguments.Select(a => InstanceNames.Of(a, Compilation)))}>"));
            try
            {
                // Interfaces and enums have entry forms of their own — method slots and variants — and no
                // field layout. They therefore take their own paths; only the substitution is shared.
                if (symbol.Kind == TypeSymbolKind.Interface)
                {
                    var id = InternInterface(symbol, instanceName);
                    _instances[key] = id;
                    _instanceSymbols.Add((symbol, id, typeArguments.ToArray()));
                    return id;
                }

                if (symbol.Kind == TypeSymbolKind.Enum)
                    return InternEnum(symbol, instanceName, _instances, typeArguments.ToArray(), key);

                return InternLayout(symbol, instanceName, _instances,
                    typeArguments.ToArray(), key);
            }
            finally
            {
                _interning.RemoveAt(_interning.Count - 1);
                _substitutions.Pop();
            }
        }

        return InternNonGeneric(symbol);
    }

    private TypeId InternNonGeneric(TypeSymbol symbol)
    {
        // A type whose layout has failed once fails again, with the same message. Without this the
        // placeholder from the first attempt would remain, and the second caller would read a layout with
        // FieldNames == null: a NullReferenceException in the compiler instead of a diagnostic.
        if (_failed.TryGetValue(symbol, out var failure))
            throw new UnsupportedConstructException(failure.Code, failure.Message, failure.Span, failure.Note);

        if (_assigned.TryGetValue(symbol, out var existing)) return existing;

        if (symbol.Kind == TypeSymbolKind.Enum) return InternEnum(symbol);
        if (symbol.Kind == TypeSymbolKind.Interface) return InternInterface(symbol);

        if (symbol.Kind is not (TypeSymbolKind.Class or TypeSymbolKind.Struct))
            throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
                $"type '{symbol.Name}' is a {Describe(symbol.Kind)}",
                SpanOf(symbol));


        // Class and struct share the entire layout procedure; they differ solely in binding semantics,
        // and that lives in the lowering rather than here.
        var members = symbol.Declaration switch
        {
            ClassDecl c => c.Members,
            StructDecl v => v.Members,
            _ => null,
        };

        if (members is null)
            throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
                $"type '{symbol.Name}' has no declaration to read a layout from",
                SpanOf(symbol));

        return InternLayout(symbol, symbol.Name, null);
    }

    /// <summary>The module a type is declared in, by identity: the one whose members hold this
    /// very symbol. Empty when no module does (a bare snippet, a synthesized type).</summary>
    public string ModuleNameOf(TypeSymbol symbol)
    {
        if (Compilation is not { } comp) return "";
        foreach (var module in comp.Modules)
            if (ReferenceEquals(module.Members.LookupLocal(symbol.Name), symbol))
                return module.FullName;
        return "";
    }

    /// <summary>
    /// Builds the layout and records it. For an instance <paramref name="registry"/> is the instance map
    /// and <paramref name="name"/> carries the type arguments; otherwise the symbol counts.
    /// </summary>
    /// <param name="instanceArguments">The type arguments when this is a generic instance. They are
    /// carried along, because the impl table has to compute back from a TypeId which instance was meant:
    /// the vtable row records the method of the INSTANCE.</param>
    private TypeId InternLayout(TypeSymbol symbol, string name, Dictionary<string, TypeId>? registry,
        LyrType[]? instanceArguments = null, string? key = null)
    {
        var members = symbol.Declaration switch
        {
            ClassDecl c => c.Members,
            StructDecl v => v.Members,
            _ => null,
        };

        if (members is null)
            throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
                $"type '{symbol.Name}' has no declaration to read a layout from", SpanOf(symbol));

        // Reserve the place AND record the id before the field types are lowered — see the class
        // documentation. The placeholder is overwritten below and never becomes visible, because
        // Lower(field) needs only the id, not the layout.
        var id = new TypeId(_defs.Count);
        if (registry is null) _assigned[symbol] = id;
        else { registry[key ?? name] = id; _instanceSymbols.Add((symbol, id, instanceArguments ?? [])); }
        _defs.Add(default);

        try
        {
            var fields = members.OfType<FieldDecl>().ToArray();
            var names = new string[fields.Length];
            var types = new IrType[fields.Length];

            for (var i = 0; i < fields.Length; i++)
            {
                // A field default does NOT belong in the layout: it is an expression rather than a type
                // and is evaluated at the construction site, where the explicitly given values arise too.
                names[i] = fields[i].Name;
                types[i] = ValueOf(Lower(fields[i].Type, fields[i].Span));
            }

            // a 'bits' value is its integer: the fields are read and written by shifting
            if (symbol.Declaration is StructDecl { Backing: NamedType { Path: [var stored] } })
                (types, names) = ([new IrScalarType(BackingScalar(stored))], ["raw"]);
            var (packed, alignment) = TypeChecker.ShapeOf(symbol);
            _defs[id.Value] = new IrTypeDef(name, types, names)
            {
                IsUnion = TypeChecker.IsUnion(symbol),
                IsPacked = packed,
                Alignment = alignment,
                IsStruct = symbol.Kind == TypeSymbolKind.Struct,
                IsClass = symbol.Kind == TypeSymbolKind.Class,
                IsAddress = IsAddressType(symbol),
                Module = ModuleNameOf(symbol),
            };
            return id;
        }
        // The id is NOT given back: in the meantime a field type may have interned further types
        // whose ids would otherwise shift. The failure is remembered instead — the module is discarded
        // anyway, and the table only has to stay consistent until every function has reported.
        catch (UnsupportedConstructException ex) when (NoteFailed(symbol, ex))
        {
            throw;
        }
    }

    /// <summary>
    /// Remembers that a type's layout failed, and catches nothing: a filter, always false. Layouts
    /// nest as deep as their fields name each other, and catching and throwing again at every level
    /// piles up stack while the refusal travels — the report of a type that grows without end ended
    /// the process.
    /// </summary>
    private bool NoteFailed(TypeSymbol symbol, UnsupportedConstructException ex)
    {
        _failed[symbol] = ex;
        return false;
    }

    /// <summary>Whether <paramref name="symbol"/> is one of std.ffi's pointers or <c>CStr</c>.</summary>
    private bool IsAddressType(TypeSymbol symbol) =>
        Compilation?.FindModule(["std", "ffi"])?.Members is { } ffi
        && (PointerTypes.IsPointer(symbol) || ReferenceEquals(ffi.LookupLocal("CStr"), symbol));

    /// <summary>
    /// An enum becomes ONE enum entry plus ONE LAYOUT ENTRY PER VARIANT. Slot 0 of every variant is its
    /// tag; the payload fields follow from slot 1.
    ///
    /// <para>As with a class the id is assigned BEFORE the variants — an enum may name itself through a
    /// variant (<c>enum Tree { Leaf, Node(Tree, Tree) }</c>), and without the id up front that would run
    /// into an infinite loop.</para>
    /// </summary>
    private TypeId InternEnum(TypeSymbol symbol) => InternEnum(symbol, symbol.Name, null, null);

    /// <param name="name">For an instance the full name (<c>Opt&lt;int&gt;</c>). It appears in
    /// disassembly and diagnostics, and the variants inherit it.</param>
    /// <param name="registry">For an instance the instance map, otherwise <c>null</c>. As in
    /// <see cref="InternLayout"/>: a generic enum must NOT record itself under its symbol, or
    /// <c>Opt&lt;string&gt;</c> would get the id of <c>Opt&lt;int&gt;</c> and with it its variant layouts,
    /// meaning an <c>i64</c> slot for a string.</param>
    private TypeId InternEnum(TypeSymbol symbol, string name, Dictionary<string, TypeId>? registry,
        LyrType[]? instanceArguments, string? key = null)
    {
        if (symbol.Declaration is not EnumDecl decl)
            throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
                $"enum '{symbol.Name}' has no declaration to read its variants from", SpanOf(symbol));

        // Record the id BEFORE the variants are interned — an enum may name itself through a variant
        // ('enum Tree<T> { Leaf, Node(Tree<T>, Tree<T>) }'), and without recording it up front that would
        // run into an infinite loop. For an instance it has to go into the REGISTRY, because the
        // recursion comes back through the instance name rather than through the symbol.
        var id = new TypeId(_defs.Count);
        if (registry is null) _assigned[symbol] = id;
        else { registry[key ?? name] = id; _instanceSymbols.Add((symbol, id, instanceArguments ?? [])); }
        _defs.Add(default);
        _variantNames[id.Value] = decl.Variants.Select(v => v.Name).ToArray();

        try
        {
            var variants = new TypeId[decl.Variants.Length];
            for (var i = 0; i < decl.Variants.Length; i++)
                variants[i] = InternVariant(name, decl.Variants[i]);

            // Where it is declared, as for a class: the name a descriptor carries and a dynamic
            // yield is checked by (06 §10a) is the module's and the type's, so two modules' enums
            // of one name are two at run time as they are in the checker (04 §2 rule 9).
            _defs[id.Value] = new IrTypeDef(name, [], []) { Variants = variants, Module = ModuleNameOf(symbol) };
            return id;
        }
        catch (UnsupportedConstructException ex) when (NoteFailed(symbol, ex))
        {
            throw;
        }
    }

    /// <summary>
    /// An interface becomes an entry WITHOUT FIELDS that only names its method slots. The order comes
    /// from the declaration rather than from the symbol table: the slot is a contract, the enumeration
    /// order of a map is an implementation detail — the same rule as for the fields of a class.
    ///
    /// <para>ALL declared methods are taken in, abstract and default alike. A default occupies a slot,
    /// because a class may override it; without a slot it would not be overridable.</para>
    /// </summary>
    private TypeId InternInterface(TypeSymbol symbol) => InternInterface(symbol, symbol.Name);

    private readonly Dictionary<string, TypeId> _fixedInterfaceIds = new(StringComparer.Ordinal);
    private readonly List<(GenericInstance Type, TypeId Id)> _fixedInterfaces = new();

    /// <summary>The entries of interface values with their associated types fixed, for their table
    /// rows: a type gets one where it answers as the value is written.</summary>
    public IReadOnlyList<(GenericInstance Type, TypeId Id)> FixedInterfaces => _fixedInterfaces;

    /// <summary>The interface a fixed instance names, where its entry is one: <c>Iterator</c> for
    /// <c>Iterator&lt;Item = int&gt;</c>.</summary>
    public GenericInstance? FixedInterfaceOf(TypeId id) =>
        _fixedInterfaces.FirstOrDefault(f => f.Id == id) is { Type: { } type } ? type : null;

    /// <summary>
    /// The entry of an interface value whose associated types are fixed: one per
    /// interface instance and fixations, as a generic interface has one per instance. Its slots are
    /// the members typed by an associated type too — <c>next(): ?int</c> has one signature for every
    /// value of <c>Iterator&lt;Item = int&gt;</c> —, and a slot throws only where what it throws is
    /// more than <c>never</c> at this instance: the value's <c>Error</c> is <c>never</c>.
    /// </summary>
    private TypeId InternFixedInterface(GenericInstance fixedType, Core.Span span)
    {
        var key = InstanceNames.Of(fixedType, Compilation);
        if (_fixedInterfaceIds.TryGetValue(key, out var known)) return known;
        var symbol = fixedType.Definition;
        if (symbol.Declaration is not InterfaceDecl decl)
            throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable, $"interface '{symbol.Name}' has no declaration to read its methods from", span);
        var mapping = new Dictionary<string, LyrType>(StringComparer.Ordinal);
        for (var i = 0; i < symbol.Generics.Length && i < fixedType.Arguments.Length; i++)
            mapping[symbol.Generics[i].Name] = fixedType.Arguments[i];
        _substitutions.Push(mapping);
        try
        {
            var slots = SlotNames(symbol, decl, fixedType);
            var id = new TypeId(_defs.Count);
            _defs.Add(new IrTypeDef(TypeFacts.Display(fixedType), [], [])
            {
                MethodSlots = slots, IsInterface = true,
                SlotThrows = slots.Select(slot => SlotThrows(symbol, decl, slot, fixedType)).ToArray(),
                Module = ModuleNameOf(symbol),
            });
            _fixedInterfaceIds[key] = id;
            _fixedInterfaces.Add((fixedType, id));
            return id;
        }
        finally
        {
            _substitutions.Pop();
        }
    }

    /// <param name="name">For an instance the full name (<c>Iterator&lt;int&gt;</c>): it appears in
    /// disassembly and diagnostics, and two instances of the same interface should be distinguishable
    /// there.</param>
    private TypeId InternInterface(TypeSymbol symbol, string name)
    {
        if (symbol.Declaration is not InterfaceDecl decl)
            throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
                $"interface '{symbol.Name}' has no declaration to read its methods from",
                SpanOf(symbol));

        // A table may hold its descriptor only: members without a slot — generic, static, or
        // typed by an associated type — and the empty 'Any', whose values are told
        // apart by 'is' alone.
        var isCLayout = decl.Attributes.Any(a => a.Path is ["Layout"] && a.Positional is IdentifierExpr { Name: "C" });
        var slots = SlotNames(symbol, decl);

        var id = new TypeId(_defs.Count);

        // A generic interface has an entry per instance; only a non-generic one records itself under its
        // symbol. Otherwise 'Iterator<string>' would get the id of 'Iterator<int>'.
        if (symbol.Generics.Length == 0) _assigned[symbol] = id;

        _defs.Add(new IrTypeDef(name, [], [])
        {
            MethodSlots = slots, IsInterface = true,
            IsCLayout = isCLayout,
            SlotThrows = slots.Select(slot => SlotThrows(symbol, decl, slot)).ToArray(),
            // Where it is declared, as for a class: a back end finds std.core's Error by it (the
            // report of an error escaping main), not by a name a program may reuse.
            Module = ModuleNameOf(symbol),
        });

        if (isCLayout)
        {
            var slotParams = new IrType[slots.Length][];
            var slotReturns = new IrType[slots.Length];
            var slotCParams = new IrCForm[slots.Length][];
            var slotCReturns = new IrCForm[slots.Length];
            for (var k = 0; k < slots.Length; k++)
            {
                var member = decl.Members.First(m => m.Name == slots[k] && !m.IsStatic && !m.IsPrivateHelper && m.Generics.Length == 0);
                var pts = member.Parameters.Select(p => ValueOf(Lower(p.Type, p.Type.Span))).ToArray();
                var rt = member.ReturnType is { } r ? Lower(r, r.Span) : new IrScalarType(IrScalar.Void);
                slotParams[k] = pts;
                slotReturns[k] = rt;
                if (Compilation is { } comp)
                {
                    slotCParams[k] = pts.Select(t => ModuleLowerer.CFormOf(t, this, comp)).ToArray();
                    slotCReturns[k] = ModuleLowerer.CFormOf(rt, this, comp);
                }
                else
                {
                    slotCParams[k] = pts.Select(_ => IrCForm.Value).ToArray();
                    slotCReturns[k] = IrCForm.Value;
                }
            }
            _defs[id.Value] = _defs[id.Value] with
            {
                SlotParamTypes = slotParams,
                SlotReturnTypes = slotReturns,
                SlotCParams = slotCParams,
                SlotCReturns = slotCReturns,
            };
        }
        return id;
    }

    /// <summary>Whether the member behind a slot declares <c>throws</c>: its
    /// own or a parent's, the one declaration a name has (<c>LYR-SEM0079</c>).</summary>
    private bool SlotThrows(TypeSymbol symbol, InterfaceDecl decl, string slot, GenericInstance? fixedType = null)
    {
        if (decl.Members.FirstOrDefault(m => m.Name == slot && !m.IsStatic && m.Generics.Length == 0) is { } own)
            return own.Throws is { } thrown
                   && (fixedType is null || thrown.Types.Any(node => !AnswersNever(symbol, node, fixedType)));
        foreach (var parent in Conformance.ParentsOf(symbol, _binding))
            if (parent.Declaration is InterfaceDecl parentDecl && SlotNames(parent, parentDecl, fixedType).Contains(slot))
                return SlotThrows(parent, parentDecl, slot, fixedType);
        return false;
    }

    /// <summary>Whether a thrown type is an associated type the fixed instance answers with
    /// <c>never</c>: <c>throws Self.Error</c> of <c>Iterator&lt;Item = int&gt;</c>.</summary>
    private bool AnswersNever(TypeSymbol symbol, TypeNode node, GenericInstance fixedType) =>
        node is NamedType { Path: [_, var name] } named
        && _binding.Resolve(named) is GenericParamSymbol { SelfOf: not null }
        && Conformance.WithParents(symbol, _binding)
            .SelectMany(part => part.Members.Symbols.OfType<AssociatedTypeSymbol>())
            .FirstOrDefault(member => member.Name == name) is { } assoc
        && Sema.TypeChecker.ResolveAssociated(fixedType, assoc, types: Types) is NeverType;

    /// <summary>
    /// The slot list: every parent's slots in the order the parent list writes them, own members
    /// after.
    ///
    /// <para>Deduplicated BY NAME, which is exact rather than approximate because the sema has
    /// already refused the only way two different declarations could share one
    /// (<c>LYR-SEM0079</c>). What remains is the diamond — one ancestor reached along two
    /// paths — and there the two names are the same member, so collapsing them is the whole
    /// point.</para>
    ///
    /// <para>Each parent keeps its OWN row in the dispatch table, keyed by (concrete type,
    /// interface), so this list is not a remapping of anything: it names what a call through the
    /// CHILD addresses. Which is why several parents cost no thunks — the reason the list held
    /// one entry until 2.16.</para>
    /// </summary>
    private string[] SlotNames(TypeSymbol symbol, InterfaceDecl decl, GenericInstance? fixedType = null)
    {
        var slots = new List<string>();

        foreach (var parent in Conformance.ParentsOf(symbol, _binding))
            if (parent.Declaration is InterfaceDecl parentDecl)
                foreach (var name in SlotNames(parent, parentDecl, fixedType))
                    if (!slots.Contains(name))
                        slots.Add(name);

        foreach (var member in decl.Members)
        {
            // A GENERIC member gets no slot, and cannot: a slot holds one function, and a method
            // with type parameters of its own is one function per instantiation. It is reached by
            // monomorphization instead — which is what makes it unavailable through an interface
            // VALUE, the trade Rust makes for the same reason.
            if (member.Generics.Length > 0) continue;
            // A STATIC member has no receiver to dispatch on: it is reached through a
            // constraint, as the conformer's own static.
            if (member.IsStatic) continue;
            // A PRIVATE helper is never overridden: its interface's defaults call it
            // directly, and a slot would let a conformer's method of its name stand in.
            if (member.IsPrivateHelper) continue;
            // A member typed by an ASSOCIATED type, 'fn first(): Self.Item', has one C
            // signature per conformer: no slot can hold it. It is reached through a constraint
            // only — but on a value whose type fixes the associated types, where
            // it has one signature, and the checker refused a value that leaves one open.
            if (fixedType is null
                && (member.Parameters.Any(p => MentionsAssociated(p.Type))
                    || (member.ReturnType is { } returns && MentionsAssociated(returns)))) continue;
            if (!slots.Contains(member.Name))
                slots.Add(member.Name);
        }

        return slots.ToArray();
    }

    /// <summary>Does a written type reach an associated type, <c>Self.Item</c>?</summary>
    private bool MentionsAssociated(TypeNode node) => node switch
    {
        NamedType { Path.Length: 2 } named when _binding.Resolve(named) is GenericParamSymbol { SelfOf: not null } => true,
        NamedType named => named.TypeArguments.Any(MentionsAssociated),
        ArrayType array => MentionsAssociated(array.Element),
        NullableType option => MentionsAssociated(option.Inner),
        PointerType pointer => MentionsAssociated(pointer.Inner),
        AST.TupleType tuple => tuple.Elements.Any(MentionsAssociated),
        FunctionType fn => fn.Parameters.Any(MentionsAssociated) || MentionsAssociated(fn.ReturnType),
        _ => false,
    };

    private TypeId InternVariant(string ownerName, EnumVariant variant)
    {
        // Slot 0 is the tag. It stands in the layout so the field access after an 'enumas' stays an
        // ordinary ldfld: the variant is then a perfectly normal class.
        var names = new List<string> { "$tag" };
        var types = new List<IrType> { new IrScalarType(IrScalar.I64) };

        if (variant.TupleFields is { } tuple)
            for (var i = 0; i < tuple.Length; i++)
            {
                names.Add(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                types.Add(ValueOf(Lower(tuple[i], tuple[i].Span)));
            }
        else if (variant.StructFields is { } fields)
            // a field's default is no part of the layout: the construction site evaluates it,
            // as for a struct's field
            foreach (var field in fields)
            {
                names.Add(field.Name);
                types.Add(ValueOf(Lower(field.Type, field.Span)));
            }

        var id = new TypeId(_defs.Count);
        _defs.Add(new IrTypeDef($"{ownerName}.{variant.Name}", types.ToArray(), names.ToArray()));
        return id;
    }

    /// <summary>Finds the field index. The name exists here and in diagnostics only; the IR holds
    /// the position alone.</summary>
    public FieldId FieldOf(TypeSymbol symbol, string name, Core.Span span)
    {
        var def = _defs[Intern(symbol).Value];
        var index = Array.IndexOf(def.FieldNames, name);
        if (index >= 0) return new FieldId(index);

        throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
            $"member '{name}' of '{symbol.Name}' is not a field; only field access is lowered",
            span);
    }

    /// <summary>
    /// The unit: what holds a value of type <c>void</c> where a place must hold one
    /// — a parameter, a local, a field, an element, the inside of an
    /// optional, in an instance whose type argument is <c>void</c>. A value of type <c>void</c> is
    /// nothing, so the unit is one byte that is always 0: a <c>bool</c>, which every back end
    /// knows. A return keeps <c>void</c> — a function of type <c>fn() -> T</c> at <c>T = void</c>
    /// returns nothing, as any other does — and so do a coroutine's yield and result.
    /// </summary>
    public static readonly IrType Unit = new IrScalarType(IrScalar.Bool);

    /// <summary>A <c>StringView</c> below the checker: a view of bytes.</summary>
    public static readonly IrType ViewOfBytes = new IrSliceType(new IrScalarType(IrScalar.U8));

    /// <summary>A type as what holds a value of it: the <see cref="Unit"/> for <c>void</c>.</summary>
    public IrType LowerValue(LyrType type, Core.Span span) => ValueOf(Lower(type, span));

    /// <summary>A written type as what holds a value of it — a parameter's.</summary>
    public IrType LowerValue(TypeNode node) => ValueOf(Lower(node));

    private static IrType ValueOf(IrType lowered) =>
        lowered is IrScalarType { Kind: IrScalar.Void } ? Unit : lowered;

    public IrType Lower(LyrType type, Core.Span span)
    {
        Core.StackGuard.Check("lowering a type");
        return LowerOnce(type, span);
    }

    private IrType LowerOnce(LyrType type, Core.Span span) => type switch
    {
        NamedRef { Symbol.Kind: TypeSymbolKind.Class } n => RefTo(n.Symbol),
        NamedRef { Symbol.Kind: TypeSymbolKind.Struct } n => StructOf(n.Symbol),
        NamedRef { Symbol.Kind: TypeSymbolKind.Enum } n => EnumOf(n.Symbol),
        NamedRef { Symbol.Kind: TypeSymbolKind.Interface } n => InterfaceOf(n.Symbol),

        // 'never' has no values, so a function returning it needs no return slot: at the machine
        // it is a void function that happens not to come back.
        NeverType => new IrScalarType(IrScalar.Void),

        // A set of thrown types where a value stands is its root's value.
        ThrownSet set => Lower(set.Root, span),

        // A function type carries its signature structurally and therefore needs no entry in this table,
        // unlike every named type. Lowered recursively, because parameters and the return may themselves
        // be classes, enums or functions again.
        // A tuple: an object with one field per element.
        Sema.TupleOf t => TupleOf(t.Elements.Select(e => LowerValue(e, span)).ToArray()),

        // An instance of a generic type: 'Box<int>' is a table entry of its own with its own layout.
        GenericInstance g => InstanceType(g, span),

        // A coroutine is the runtime's object around a body: what it yields, what it returns.
        CoroutineOf c => new IrCoroutineType(Lower(c.Yield, span), Lower(c.Result, span)),

        // a C function's pointer is an address, as C holds it
        FnType { IsC: true } => new IrScalarType(IrScalar.CFn),

        FnType f => new IrFunctionType(
            f.Parameters.Select((p, i) => f.PlaceAt(i) ? new IrPlaceType(LowerValue(p, span)) : LowerValue(p, span)).ToArray(),
            Lower(f.Return, span)),

        // T[] is a reference type with the element type inline; it needs no table entry, because it has
        // no named layout.
        ArrayOf a => new IrArrayType(LowerValue(a.Element, span)),
        SliceOf s => new IrSliceType(LowerValue(s.Element, span)),
        StringViewType => ViewOfBytes,
        InlineArrayOf ia => new IrInlineArrayType(LowerValue(ia.Element, span), ia.Length),

        // ?T is not nestable. The sema already collapses '??T'; a boundary stands here all the same,
        // rather than a silent assumption.
        Optional o => OptionalOf(LowerValue(o.Inner, span), span),

        // A type parameter reaches this place only when the caller did not substitute it. That is a
        // lowering error rather than a language boundary, hence a message of its own instead of the
        // generic "not lowerable".
        TypeParamType p => throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
            $"type parameter '{p.Param.Name}' reached lowering unsubstituted", span),

        // 'T.Item' with T known is the conformer's answer; with T open it is the
        // same gap as the parameter itself.
        AssocOf { Base: not (TypeParamType or AssocOf) } a => LowerAnswer(a, span),
        AssocOf a => throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
            $"associated type '{TypeFacts.Display(a)}' reached lowering unsubstituted", span),

        _ => TypeLowering.Lower(type)
    };

    /// <summary>
    /// <c>T.Item</c> at a known <c>T</c>: the type the conformer answers with.
    /// </summary>
    /// <remarks>
    /// A type WITHOUT an answer gets its own question back, and asking again changes nothing. This
    /// place once asked again all the same: the compiler ended in a stack overflow (exit 134)
    /// without a word about the program. The type checker refuses every conformer that leaves an
    /// associated type open (<c>LYR-SEM0128</c>), so no program gets here — a change to the
    /// compiler that loses an answer does, and then this is the message it gets.
    /// </remarks>
    private IrType LowerAnswer(AssocOf open, Core.Span span)
    {
        var answer = TypeChecker.ResolveAssociated(open.Base, open.Member, open.Instance, Types);
        if (answer is AssocOf { Base: not (TypeParamType or AssocOf) })
        {
            var asked = open.Member.Owner is { } owner ? $"{owner.Name}.{open.Member.Name}" : open.Member.Name;
            throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
                $"'{TypeFacts.Display(open.Base)}' answers no '{asked}'", span,
                "the type checker lets no type through that leaves an associated type open (LYR-SEM0128), and this one came through: a bug in the compiler, please report it");
        }
        return Lower(answer, span);
    }

    /// <summary>'?T' around whatever <c>T</c> is — an optional included: '??T' is a type, and a
    /// generic '?T' at 'T = ?int' is exactly that.</summary>
    private static IrType OptionalOf(IrType inner, Core.Span span) => new IrOptionalType(inner);

    /// <summary>
    /// A syntactically written type: a field, a parameter, a return type. A class type interns
    /// recursively, and that terminates, because <see cref="Intern"/> assigns the id before the layout.
    /// </summary>
    public IrType Lower(TypeNode node) => Lower(node, node.Span);

    private IrType Lower(TypeNode node, Core.Span span)
    {
        // T[]. There is no size in the type: the length is a property of the value, and the
        // parser refuses a written one (LYR-PAR0043).
        if (node is ArrayType sized && ValueLength(sized) is { } counted)
            return new IrInlineArrayType(ValueOf(Lower(sized.Element, sized.Element.Span)), counted);
        if (node is ArrayType { Length: { } n } inline)
            return new IrInlineArrayType(ValueOf(Lower(inline.Element, inline.Element.Span)), n);
        if (node is ArrayType array)
            return new IrArrayType(ValueOf(Lower(array.Element, array.Element.Span)));

        if (node is NullableType option)
            return new IrOptionalType(ValueOf(Lower(option.Inner, option.Inner.Span)));

        if (node is PointerType pointer)
            return InstanceType(PointerOf(pointer, span, null), span);

        // 'Coroutine<int> throws E' is the same coroutine at runtime. What may come out of a pull
        // is a question the compiler answers and the machine never asks: the frame, its state and
        // its resume protocol are identical, and an exception leaves it the way it leaves any
        // other frame. Purely static, so it stops here.
        if (node is ThrowingType throwing)
            return Lower(throwing.Inner, throwing.Inner.Span);

        // '(A, B)' — a tuple written as a field, parameter or return type.
        if (node is AST.TupleType written)
            return TupleOf(written.Elements.Select(e => ValueOf(Lower(e, e.Span))).ToArray());

        // 'extern "C" fn(A) -> R': the address of a C function, as C holds it.
        if (node is FunctionType { Abi: not null })
            return new IrScalarType(IrScalar.CFn);

        // 'fn(A, B) -> R' — written in parameter and return positions. It needs no table entry: the type
        // carries its signature itself.
        if (node is FunctionType signature)
            return new IrFunctionType(
                signature.Parameters.Select((p, i) => i < signature.Places.Length && signature.Places[i]
                    ? new IrPlaceType(ValueOf(Lower(p, p.Span))) : ValueOf(Lower(p, p.Span))).ToArray(),
                Lower(signature.ReturnType, signature.ReturnType.Span));

        if (node is NamedType named)
        {
            // 'T.Item' is the conformer's answer under the substitution of 'T'.
            if (AssociatedOf(named) is { } associated) return Lower(associated, span);

            // A type parameter in the layout of an instance: 'v: T' in 'Box<int>' is an int. The question
            // has to come BEFORE the symbol resolution — 'T' is not a type one could find.
            if (named.TypeArguments.Length == 0 && _substitutions.Count > 0
                && _substitutions.Peek().TryGetValue(named.Path[^1], out var substituted))
                return Lower(substituted, span);

            if (named.TypeArguments.Length == 0
                && TypeFacts.FromBuiltinName(named.Path[^1]) is { } primitive)
                return TypeLowering.Lower(primitive);

            var bound = _binding.Resolve(named);
            if (bound is ImportBindingSymbol import) bound = import.Target;

            // 'StringView': a view of a string's bytes, a 'Slice<uint8>' in the IR.
            if (bound is TypeSymbol { Kind: TypeSymbolKind.Builtin, Name: "StringView" })
                return ViewOfBytes;

            // 'Coroutine<Y, R>' is a builtin, not a declared generic: it has no layout to intern.
            // The written form lowers exactly like the sema's CoroutineOf.
            if (bound is TypeSymbol { Kind: TypeSymbolKind.Builtin, Name: "Coroutine" }
                && named.TypeArguments.Length is 1 or 2)
                return new IrCoroutineType(
                    Lower(named.TypeArguments[0], named.TypeArguments[0].Span),
                    named.TypeArguments.Length == 2
                        ? Lower(named.TypeArguments[1], named.TypeArguments[1].Span)
                        : new IrScalarType(IrScalar.Void));
            // 'Slice<T>' likewise: a view, with its element type inline.
            if (bound is TypeSymbol { Kind: TypeSymbolKind.Builtin, Name: "Slice" }
                && named.TypeArguments.Length == 1)
                return new IrSliceType(Lower(named.TypeArguments[0], named.TypeArguments[0].Span));

            // A generic alias is what it names, its arguments in place of its parameters:
            // 'Pair<int>' of 'type Pair<T> = (T, T)' lowers as '(int, int)'. The arguments are read
            // under the substitution of the use, the aliased type under theirs alone.
            if (bound is TypeSymbol { Kind: TypeSymbolKind.Alias, Generics.Length: > 0, Declaration: TypeAliasDecl generalized } aliasSymbol)
                using (PushSubstitution(AliasArguments(aliasSymbol, named, span)))
                    return Lower(generalized.Aliased, span);

            // 'Iterator<Item = int>': an argument that names an associated type fixes
            // it, and a value of the interface so written has an entry of its own.
            if (named.ArgumentNames is { } argumentNames && argumentNames.Any(n => n is not null)
                && bound is TypeSymbol { Kind: TypeSymbolKind.Interface }
                && Resolve(named, span) is GenericInstance fixedValue)
                return InstanceType(fixedValue, span);

            // Written type arguments ('Box<int>' as a field or parameter type) are lowered BEFORE the
            // instance is interned: an argument may itself be a type parameter of the surrounding
            // instance ('Box<T>' in 'Pair<T>').
            if (bound is TypeSymbol generic && (named.TypeArguments.Length > 0 || generic.Generics.Length > 0))
            {
                var arguments = WithDefaults(generic, named.TypeArguments.Select(a => Resolve(a, span)).ToList(), span);
                var outer = _asking;
                _asking = span;
                var id = Intern(generic, arguments);
                _asking = outer;
                return generic.Kind switch
                {
                    TypeSymbolKind.Struct => new IrStructType(id),
                    TypeSymbolKind.Enum => new IrEnumType(id),
                    TypeSymbolKind.Interface => new IrInterfaceType(id),
                    _ => new IrRefType(id),
                };
            }

            // A type alias carries no layout and gets no table entry: it is a NAME for a type, and
            // what it names is lowered in its place. The sema does the same through SymbolToType,
            // which is why an alias reaches this far at all. A cycle cannot arrive here — the sema
            // reports it and the lowering does not run on a faulty AST.
            if (bound is TypeSymbol { Kind: TypeSymbolKind.Alias, Declaration: TypeAliasDecl aliased })
                return Lower(aliased.Aliased, span);

            if (bound is TypeSymbol { Kind: TypeSymbolKind.Enum } enumType) return EnumOf(enumType);
            if (bound is TypeSymbol { Kind: TypeSymbolKind.Interface } iface) return InterfaceOf(iface);
            if (bound is TypeSymbol { Kind: TypeSymbolKind.Struct } value) return StructOf(value);
            if (bound is TypeSymbol type) return RefTo(type);
        }

        // WHAT IT IS, rather than where it most often stood. This is the one place in the table
        // that gives up on a written type, and it is reached from every position a type can be
        // written in -- a field, a parameter, a return type. Saying "field" there sent the reader
        // of a generic method's LYR-ICE0002 to look for a field that was not in the program.
        //
        // A bare name arriving here is all but certainly a type parameter no substitution bound:
        // everything else was answered further up, and the sema would have refused an unknown name
        // long before the lowering ran.
        throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
            node is NamedType { TypeArguments.Length: 0 } bare
                ? $"'{string.Join(".", bare.Path)}' names no type with a layout here — for a bare "
                  + "name that means a type parameter no substitution bound"
                : "a type this lowering cannot resolve", node.Span);
    }

    /// <summary>The library's struct a written pointer type stands for, at what it points at.</summary>
    private GenericInstance PointerOf(PointerType written, Core.Span span, SymbolTable? fallbackScope) =>
        new(PointerTypes.Definition(Compilation!, written.Mutable)
                ?? throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
                    "a pointer type needs the standard library's 'std.ffi'", written.Span),
            [Resolve(written.Inner, span, fallbackScope)]);

    /// <summary>The IR type of an instance: a reference, a value, an enum or an interface, depending on
    /// what the definition is.</summary>
    public IrType InstanceType(GenericInstance instance, Core.Span span)
    {
        // A value of an interface with its associated types fixed: an entry of its own.
        if (instance.Definition.Kind == TypeSymbolKind.Interface && instance.Fixations is { Length: > 0 })
            return new IrInterfaceType(InternFixedInterface(instance, span));
        var outer = _asking;
        _asking = span;
        var id = Intern(instance.Definition, instance.Arguments);
        _asking = outer;
        return instance.Definition.Kind switch
        {
            TypeSymbolKind.Struct => new IrStructType(id),
            TypeSymbolKind.Enum => new IrEnumType(id),
            TypeSymbolKind.Interface => new IrInterfaceType(id),
            _ => new IrRefType(id),
        };
    }

    /// <summary>The generic alias a written name is bound to — not a type parameter of the
    /// substitution that shares its name, which is asked first everywhere else too.</summary>
    private TypeSymbol? GenericAliasOf(NamedType named, SymbolTable? fallbackScope = null)
    {
        if (named.TypeArguments.Length == 0 && _substitutions.Count > 0 && _substitutions.Peek().ContainsKey(named.Path[^1])) return null;
        var bound = _binding.Resolve(named) ?? LookupInScope(named, fallbackScope);
        if (bound is ImportBindingSymbol import) bound = import.Target;
        return bound is TypeSymbol { Kind: TypeSymbolKind.Alias, Generics.Length: > 0 } alias ? alias : null;
    }

    private Symbol? LookupInScope(NamedType named, SymbolTable? scope)
    {
        if (scope is null || named.Path.Length == 0) return null;
        var current = scope.Lookup(named.Path[0]);
        if (current is null && named.Path.Length == 1)
            current = Compilation?.FindModule(["std", "core"])?.Members.LookupLocal(named.Path[0]);
        for (var i = 1; i < named.Path.Length && current is ImportBindingSymbol { Target: ModuleSymbol mod }; i++)
            current = mod.Members.LookupLocal(named.Path[i]);
        return current;
    }

    /// <summary>A generic alias's parameters by name, at the arguments of a use: written, or the
    /// declaration's defaults read under the parameters before them (03 §9.1 rule 5), as for a
    /// generic type below. The sema reported a count that does not fit.</summary>
    private Dictionary<string, LyrType> AliasArguments(TypeSymbol alias, NamedType use, Core.Span span)
    {
        var mapping = new Dictionary<string, LyrType>(StringComparer.Ordinal);
        for (var i = 0; i < alias.Generics.Length; i++)
        {
            if (i < use.TypeArguments.Length)
            {
                mapping[alias.Generics[i].Name] = Resolve(use.TypeArguments[i], span);
                continue;
            }
            if (alias.Generics[i].Declaration is not GenericParam { Default: { } fallback }) break;
            _substitutions.Push(new Dictionary<string, LyrType>(mapping, StringComparer.Ordinal));
            try { mapping[alias.Generics[i].Name] = Resolve(fallback, span); }
            finally { _substitutions.Pop(); }
        }
        return mapping;
    }

    /// <summary>The substitution written types are lowered under now: the top of the stack, or
    /// none.</summary>
    public IReadOnlyDictionary<string, LyrType>? CurrentSubstitution => _substitutions.Count > 0 ? _substitutions.Peek() : null;

    /// <summary>
    /// Pushes a substitution onto the stack for the lifetime of the returned scope — the same one
    /// <see cref="Intern"/> uses while lowering the members of a generic instance.
    ///
    /// <para>Needed by the <see cref="FunctionLowerer"/>: a monomorphized FUNCTION, not method, knows its
    /// type arguments, but the type table otherwise learns nothing of them. Without this,
    /// <c>fn make&lt;T&gt;(x: T): Box&lt;T&gt;</c> is not lowerable — the return type gets resolved without
    /// a substitution and <c>T</c> finds nothing.</para>
    /// </summary>
    public IDisposable PushSubstitution(IReadOnlyDictionary<string, LyrType> mapping)
    {
        _substitutions.Push(mapping);
        return new SubstitutionScope(this);
    }

    private sealed class SubstitutionScope(TypeTable owner) : IDisposable
    {
        public void Dispose() => owner._substitutions.Pop();
    }

    /// <summary>
    /// A written <c>T.Item</c> or <c>Self.Item</c>: the associated type's binding for
    /// what the head is here — a type parameter through the substitution, the type itself in its
    /// own body —, and on through every further segment, <c>A.Iter.Item</c> (05 §8 rule 4).
    /// <c>null</c> where the node is not such a path or the head is not known.
    /// </summary>
    private LyrType? AssociatedOf(NamedType named)
    {
        if (named.Path.Length < 2 || named.TypeArguments.Length != 0) return null;
        var bound = _binding.Resolve(named);
        if (bound is ImportBindingSymbol import) bound = import.Target;
        LyrType head;
        IEnumerable<TypeSymbol> interfaces;
        switch (bound)
        {
            case GenericParamSymbol gp:
                if (_substitutions.Count == 0 || !_substitutions.Peek().TryGetValue(gp.Name, out var bodyHead)) return null;
                head = bodyHead;
                interfaces = gp.SelfOf is { } self
                    ? Conformance.WithParents(self, _binding)
                    : gp.Constraints.SelectMany(c => Conformance.InterfaceOf(c, _binding) is { } i
                        ? Conformance.WithParents(i, _binding) : Enumerable.Empty<TypeSymbol>());
                break;
            case TypeSymbol { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum } ts:
            {
                if (ts.Generics.Length == 0) head = new NamedRef(ts);
                else
                {
                    var args = new LyrType[ts.Generics.Length];
                    for (var i = 0; i < args.Length; i++)
                        if (_substitutions.Count == 0 || !_substitutions.Peek().TryGetValue(ts.Generics[i].Name, out args[i]!)) return null;
                    head = new GenericInstance(ts, args);
                }
                interfaces = ConformedInterfaces(ts);
                break;
            }
            default: return null;
        }
        var member = Declaring(interfaces, named.Path[1]);
        if (member is null) return null;
        var reached = TypeChecker.ResolveAssociated(head, member, AskedInstance(named), Types);
        for (var i = 2; i < named.Path.Length; i++)
        {
            // Through the step before's bound, as the checker reads an open path; or what the
            // type reached conforms to, as it reads one on a type.
            var through = member.Bounds
                .Select(b => TypeFacts.SymbolOf(b)).OfType<TypeSymbol>()
                .Where(b => b.Kind == TypeSymbolKind.Interface)
                .SelectMany(b => Conformance.WithParents(b, _binding));
            if (TypeFacts.SymbolOf(reached) is { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum } on)
                through = through.Concat(ConformedInterfaces(on));
            member = Declaring(through, named.Path[i]);
            if (member is null) return null;
            reached = TypeChecker.ResolveAssociated(reached, member, types: Types);
        }
        return reached;
    }

    /// <summary>The conformance a constraint names for a written <c>T.Item</c>, at what the
    /// parameters are here.</summary>
    private LyrType? AskedInstance(NamedType named)
    {
        if (Types.PathInstance(named) is not { } asked || _substitutions.Count == 0) return null;
        var here = _substitutions.Peek();
        var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        foreach (var param in TypeChecker.ParamsIn(asked))
            if (here.TryGetValue(param.Name, out var bound)) map[param] = bound;
        return TypeChecker.Substitute(asked, map, Types);
    }

    /// <summary>The interfaces a type declares and its targeted blocks add, parents included.</summary>
    private IEnumerable<TypeSymbol> ConformedInterfaces(TypeSymbol ts)
    {
        var nodes = ts.Declaration switch
        {
            StructDecl s => s.Interfaces,
            ClassDecl c => c.Interfaces,
            EnumDecl e => e.Interfaces,
            _ => [],
        };
        return nodes
            .Concat(Compilation.Extensions.Blocks.Where(b => ReferenceEquals(b.Target, ts)).SelectMany(b => b.Decl.Interfaces))
            .SelectMany(n => Conformance.InterfaceOf(n, _binding) is { } i
                ? Conformance.WithParents(i, _binding) : Enumerable.Empty<TypeSymbol>());
    }

    /// <summary>The associated type of that name the first of these interfaces declares.</summary>
    private static AssociatedTypeSymbol? Declaring(IEnumerable<TypeSymbol> interfaces, string name) =>
        interfaces.Select(i => i.Members.LookupLocal(name)).OfType<AssociatedTypeSymbol>().FirstOrDefault();

    /// <summary>
    /// The written arguments of a generic type and, behind them, the defaults the use leaves out:
    /// <c>Set&lt;T&gt;</c> is <c>Set&lt;T, DefaultHasher&gt;</c>, each default read under the parameters
    /// before it, as the sema fills it. A list the defaults cannot complete is returned as it is.
    /// </summary>
    private List<LyrType> WithDefaults(TypeSymbol generic, List<LyrType> arguments, Core.Span span)
    {
        for (var i = arguments.Count; i < generic.Generics.Length; i++)
        {
            if (generic.Generics[i].Declaration is not GenericParam { Default: { } fallback }) break;
            var earlier = new Dictionary<string, LyrType>(StringComparer.Ordinal);
            if (_substitutions.Count > 0 && _substitutions.Peek().TryGetValue("Self", out var selfType))
                earlier["Self"] = selfType;
            for (var j = 0; j < i; j++) earlier[generic.Generics[j].Name] = arguments[j];
            _substitutions.Push(earlier);
            try { arguments.Add(Resolve(fallback, span, generic.Members)); }
            finally { _substitutions.Pop(); }
        }
        return arguments;
    }

    private LyrType Resolve(TypeNode node, Core.Span span, SymbolTable? fallbackScope = null)
    {
        if (ValueArgument(node) is { } value) return value;

        // A generic alias, as in Lower.
        if (node is NamedType aliasUse && GenericAliasOf(aliasUse, fallbackScope) is { Declaration: TypeAliasDecl generalized } aliasSymbol)
            using (PushSubstitution(AliasArguments(aliasSymbol, aliasUse, span)))
                return Resolve(generalized.Aliased, span, aliasSymbol.Members);

        if (node is NamedType { TypeArguments.Length: 0 } named)
        {
            if (AssociatedOf(named) is { } associated) return associated;

            if (_substitutions.Count > 0
                && _substitutions.Peek().TryGetValue(named.Path[^1], out var substituted))
                return substituted;

            if (TypeFacts.FromBuiltinName(named.Path[^1]) is { } primitive) return primitive;

            var bound = _binding.Resolve(named) ?? LookupInScope(named, fallbackScope);
            if (bound is ImportBindingSymbol import) bound = import.Target;
            if (bound is TypeSymbol { Kind: TypeSymbolKind.Builtin, Name: "StringView" }) return LyrType.StringView;

            // As in Lower: an alias stands for what it names, here as a type ARGUMENT — 'List<Id>'
            // has to key the same instance as 'List<int>', or the two would intern separately.
            if (bound is TypeSymbol { Kind: TypeSymbolKind.Alias, Declaration: TypeAliasDecl aliased } plainAlias)
                return Resolve(aliased.Aliased, span, plainAlias.Members);

            if (bound is TypeSymbol symbol)
                return symbol.Generics.Length > 0
                    ? new GenericInstance(symbol, WithDefaults(symbol, [], span).ToArray())
                    : new NamedRef(symbol);
        }

        // A generic type as a type argument or return type: 'fn empty<T>(): List<T>'. The arguments run
        // through the same resolution, so the substitution reaches into the depth too — 'List<T>' becomes
        // 'List<int>' inside the instance.
        if (node is NamedType { TypeArguments.Length: > 0 } generic)
        {
            var definition = _binding.Resolve(generic) ?? LookupInScope(generic, fallbackScope);
            if (definition is ImportBindingSymbol imported) definition = imported.Target;

            // 'List<Coroutine<int>>': the builtin has no definition to intern an instance of, so it
            // becomes the sema's CoroutineOf here, the same normalization ResolveType applies.
            if (definition is TypeSymbol { Kind: TypeSymbolKind.Builtin, Name: "Coroutine" }
                && generic.TypeArguments.Length is 1 or 2)
                return new CoroutineOf(Resolve(generic.TypeArguments[0], span, fallbackScope))
                {
                    Result = generic.TypeArguments.Length == 2 ? Resolve(generic.TypeArguments[1], span, fallbackScope) : LyrType.Void,
                };
            if (definition is TypeSymbol { Kind: TypeSymbolKind.Builtin, Name: "Slice" }
                && generic.TypeArguments.Length == 1)
                return new SliceOf(Resolve(generic.TypeArguments[0], span, fallbackScope));

            // 'Iterator<Item = int>': a named argument of an interface fixes its
            // associated type, as the sema resolves it.
            if (definition is TypeSymbol { Kind: TypeSymbolKind.Interface } fixedInterface
                && generic.ArgumentNames is { } argumentNames && argumentNames.Any(n => n is not null))
            {
                var positional = new List<LyrType>();
                var fixations = new List<(AssociatedTypeSymbol Member, LyrType Type)>();
                for (var i = 0; i < generic.TypeArguments.Length; i++)
                {
                    var resolved = Resolve(generic.TypeArguments[i], span, fallbackScope);
                    if (i < argumentNames.Length && argumentNames[i] is { } fixedName
                        && Conformance.WithParents(fixedInterface, _binding)
                            .SelectMany(part => part.Members.Symbols.OfType<AssociatedTypeSymbol>())
                            .FirstOrDefault(member => member.Name == fixedName) is { } fixedMember)
                        fixations.Add((fixedMember, resolved));
                    else positional.Add(resolved);
                }
                return new GenericInstance(fixedInterface, WithDefaults(fixedInterface, positional, span).ToArray())
                    { Fixations = fixations.ToArray() };
            }

            // Its defaults filled here too: 'Map<string, int>' as the argument of 'List<…>' is the
            // same instance as the 'Map<string, int, DefaultHasher>' a field of its own type keys.
            if (definition is TypeSymbol generictype)
                return new GenericInstance(generictype,
                    WithDefaults(generictype, generic.TypeArguments.Select(argument => Resolve(argument, span, fallbackScope)).ToList(), span).ToArray());
        }

        if (node is ArrayType sized && ValueLength(sized) is { } counted)
            return new InlineArrayOf(Resolve(sized.Element, span, fallbackScope), counted);
        if (node is ArrayType { Length: { } n } inline) return new InlineArrayOf(Resolve(inline.Element, span, fallbackScope), n);
        if (node is ArrayType array) return new ArrayOf(Resolve(array.Element, span, fallbackScope));
        if (node is NullableType option) return new Optional(Resolve(option.Inner, span, fallbackScope));
        if (node is PointerType pointer) return PointerOf(pointer, span, fallbackScope);
        if (node is ThrowingType throwing) return Resolve(throwing.Inner, span, fallbackScope);

        // A tuple as a type argument: 'Iterator<(int, T)>'. That is the signature of 'enumerate' and
        // 'zip'.
        if (node is AST.TupleType tuple)
            return new TupleOf(tuple.Elements.Select(e => Resolve(e, span, fallbackScope)).ToArray()) { Labels = tuple.Labels };

        // 'fn(A) -> B' as a type argument. No known case needs it today; it stands here so the list is
        // not a partial copy of the others — the set included, which is part of the type
        // and so of the instance's name.
        if (node is FunctionType fn)
            return new FnType(fn.Parameters.Select(p => Resolve(p, span, fallbackScope)).ToArray(),
                Resolve(fn.ReturnType, span, fallbackScope))
            {
                Places = fn.Places,
                IsC = fn.Abi is not null,
                Throws = fn.Throws is not { } thrown ? []
                    : thrown.Types.Length > 0 ? TypeChecker.ThrownAfter(thrown.Types.Select(t => Resolve(t, span, fallbackScope)))
                    : Compilation.FindModule(["std", "core"])?.Members.LookupLocal("Error") is TypeSymbol root ? [new NamedRef(root)] : [],
            };

        throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
            "this type argument", span);
    }

    private static Core.Span SpanOf(TypeSymbol symbol) => symbol.Declaration?.Span ?? default;

    private static string Describe(TypeSymbolKind kind) => kind switch
    {
        TypeSymbolKind.Enum => "an enum",
        TypeSymbolKind.Alias => "a type alias",
        _ => "not a class"
    };
}
