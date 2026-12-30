using Lyric.Core;
namespace Lyric.Ir;

public record struct IrLocal(LocalId Id, string Name, IrType Type);
public record struct IrTemp(TempId Id, IrType Type);

public class IrBlock(BlockId Id, List<IrOp> Insts)
{
    public BlockId Id { get; init; } = Id;
    public List<IrOp> Insts { get; init; } = Insts;

    /// <summary>The terminator sits beside <see cref="Insts"/> rather than as the last element in it:
    /// <see cref="IrOp"/> and <see cref="IrTerminator"/> are separate types, which makes "terminator
    /// in the middle of a block" unrepresentable rather than something to be checked. <c>null</c> is
    /// allowed only while building — a finished block has a terminator.</summary>
    public IrTerminator? Terminator { get; set; } = null;
}

/// <summary>
/// A function in the mid-level IR.
///
/// <para>INVARIANTS, enforced by <c>IrVerifier</c>:</para>
/// <list type="bullet">
/// <item>PARAMETER CONVENTION: the first <see cref="ParamCount"/> entries in <see cref="Locals"/> ARE
/// the parameters, in declaration order. Without it the IR carries parameter types nowhere and a
/// <c>Call</c> is not type-checkable — the verifier fetches the expected argument types exactly
/// there.</item>
/// <item>DENSE ID TABLES: <c>Locals[i].Id.Value == i</c>, likewise for <see cref="Temps"/> and
/// <see cref="Blocks"/>. The id is the index into its table; a gap or a
/// permutation shows up as a read of the wrong slot.</item>
/// <item><see cref="Entry"/> is <c>Blocks[0].Id</c> and has no predecessors — it is the only place
/// for parameter setup, and a jump back into it would repeat that.</item>
/// <item>Every temp is defined EXACTLY ONCE (SSA-light). On that rests the equivalence of
/// "available on every path" and "the definition dominates the use".</item>
/// </list>
/// </summary>
public class IrFunction(string Name, IrType ReturnType, int ParamCount, List<IrLocal> Locals, List<IrTemp> Temps, List<IrBlock> Blocks)
{
    public string Name { get; init; } = Name;
    public IrType ReturnType { get; init; } = ReturnType;

    /// <summary>The number of parameters. The first <c>ParamCount</c> entries in
    /// <see cref="Locals"/> are those parameters, in order — see the class documentation.</summary>
    public int ParamCount { get; init; } = ParamCount;

    /// <summary>The function's named slots: first the <see cref="ParamCount"/> parameters, then the
    /// local bindings. Densely indexed through <see cref="LocalId"/>.</summary>
    public List<IrLocal> Locals { get; init; } = Locals;

    /// <summary>The authority for the type of every temp. The <c>Type</c> fields on the instructions
    /// are copies for the printer; a divergence from this is a bug.</summary>
    public List<IrTemp> Temps { get; init; } = Temps;

    /// <summary>
    /// Whether the function may throw: it declares a non-empty set, so a
    /// back end gives it the caller's error slot and <see cref="Propagate"/> may end a
    /// block. Where a throw or a failed call goes INSIDE the function is no table's business: the
    /// edges are in the blocks (<see cref="Throw"/>, <see cref="ErrorBranch"/>).
    /// </summary>
    public bool Throws { get; init; }

    /// <summary>Whether this is a stub: the function's id is taken and its body was not lowered,
    /// because nothing the hoisting pass runs reaches it. It must never run — the interpreter stops
    /// with an internal error if it would.</summary>
    public bool Elided { get; init; }

    /// <summary>
    /// Whether parameter 0 is the receiver of a method of a VALUE, a struct or an enum:
    /// <c>this</c> is then a reference
    /// to the caller's place, not a copy (C# <c>ref this</c>) — a write
    /// through it is a write into the caller's value, and a partial write before a panic stays.
    /// The local keeps its struct type; a back end passes the place. A class method needs no
    /// flag: its receiver is a reference by type.
    /// </summary>
    public bool ReceiverByRef { get; init; }

    /// <summary>Whether a <c>defer</c> or a <c>using</c> registers in the function — for a
    /// coroutine's body, the cleanup that only running it to its end or <c>close()</c> runs, which
    /// the debug profile reports when the coroutine is dropped without either.</summary>
    public bool Cleanup { get; init; }

    /// <summary>What the source asks of the C compiler for this function: hints, no
    /// promises. <see cref="IrHints.NoInline"/> keeps the IR inliner away as well.</summary>
    public IrHints Hints { get; init; }

    public List<IrBlock> Blocks { get; init; } = Blocks;
    public BlockId Entry { get; set; }
}

/// <summary><c>@AlwaysInline</c>, <c>@NoInline</c>, <c>@Cold</c> on a function.</summary>
[Flags]
public enum IrHints
{
    None = 0,
    AlwaysInline = 1,
    NoInline = 2,
    Cold = 4,
}

/// <summary>A natively backed function: the signature is declared in Lyric, the implementation lives
/// in the runtime or in C, under <see cref="Name"/>.</summary>
public record struct IrImport(string Name, IrType[] ParamTypes, IrType ReturnType)
{
    /// <summary>For a C function: how each parameter crosses into C, in their order; <c>null</c>
    /// for every other native.</summary>
    public IrCForm[]? CParams { get; init; }

    /// <summary>For a C function: how its result comes back.</summary>
    public IrCForm? CReturn { get; init; }

    /// <summary>For a C function: whether C's variadic arguments follow its parameters — a call
    /// may hand more arguments than <see cref="ParamTypes"/> has.</summary>
    public bool CVariadic { get; init; }

    /// <summary>For a C function of std: its Lyric name (<c>std.string.concat</c>), by which the
    /// lowering asks for a helper and the compile-time interpreter computes it; <c>null</c> for
    /// every other import, whose <see cref="Name"/> is the Lyric name.</summary>
    public string? StdName { get; init; }

    /// <summary>For a C function the program declares: its declaration, which a link that finds no
    /// definition of the symbol points at (spec 15 §5.2 rule 12); <c>null</c> for every other import.</summary>
    public Span? Declared { get; init; }

    /// <summary>Whether this is std's native <paramref name="lyricName"/>, whichever way it
    /// crosses.</summary>
    public readonly bool Is(string lyricName) => (StdName ?? Name) == lyricName;
}

/// <summary>What a value is at C's boundary.</summary>
public enum IrCKind
{
    /// <summary>As it is: a scalar, a <c>@Layout(C)</c> struct by value.</summary>
    Value,

    /// <summary><c>std.ffi.Ptr&lt;T&gt;</c>: C's <c>void *</c>, the struct's address field.</summary>
    Pointer,

    /// <summary><c>std.ffi.CStr</c>: C's <c>const char *</c>.</summary>
    CString,

    /// <summary><c>?Ptr&lt;T&gt;</c>: a pointer, null for <c>none</c>.</summary>
    OptionalPointer,

    /// <summary><c>?CStr</c>: a C string, null for <c>none</c>.</summary>
    OptionalCString,

    /// <summary><c>?extern "C" fn(…)</c>: a C function's pointer, null for <c>none</c>.</summary>
    OptionalFunction,

    /// <summary>An enum with <c>@Layout</c>: the integer of its variant.</summary>
    Enum,

    /// <summary>An interface with <c>@Layout(C)</c>: a C-compatible fat pointer (<c>{ void *data; const vt *vt; }</c>).</summary>
    Interface,
}

/// <summary>How one value crosses into C.</summary>
/// <param name="Integer">For <see cref="IrCKind.Enum"/>: the C integer type, <c>int</c> for C's own.</param>
/// <param name="Variants">For <see cref="IrCKind.Enum"/>: how many variants the enum has.</param>
/// <param name="EnumName">For <see cref="IrCKind.Enum"/>: the enum as a panic names it.</param>
/// <param name="Values">For <see cref="IrCKind.Enum"/>: C's integer for each variant, by its index;
/// <c>null</c> where it is the index, the first 0 and each next one more.</param>
public sealed record IrCForm(IrCKind Kind, string? Integer = null, int Variants = 0, string? EnumName = null, long[]? Values = null)
{
    public static readonly IrCForm Value = new(IrCKind.Value);
}

/// <summary>
/// The layout of a composite type. <see cref="FieldNames"/> says what they are called;
/// the field index IS the position in <see cref="FieldTypes"/>.
///
/// <para>Both lists have the same length; the verifier enforces that, because a divergence would
/// otherwise only surface in the printer as an index exception.</para>
/// </summary>
public record struct IrTypeDef(string Name, IrType[] FieldTypes, string[] FieldNames)
{
    /// <summary>The type as <c>qualifiedTypeName</c> writes it, where a value of it can stand
    /// behind an interface: a named type's, and for a box the boxed type's. <c>typeIdOf</c>
    /// reads it off the value's descriptor.</summary>
    public string? Identity { get; init; }

    /// <summary>
    /// The variants when this entry is an ENUM, empty otherwise. Every variant is itself an entry with
    /// its own layout; the enum names only their ids.
    ///
    /// <para>SLOT 0 OF EVERY VARIANT IS ITS TAG, the index into this list. The payload fields start at
    /// slot 1.</para>
    /// </summary>
    public TypeId[] Variants { get; init; } = [];

    /// <summary>
    /// The method slots when this entry is an INTERFACE, empty otherwise. The INDEX in this list is the
    /// slot <c>CallVirt</c> points at; the names are in it for disassemblers and diagnostics only.
    ///
    /// <para>The order comes from the declaration rather than from a symbol table, exactly as for the
    /// fields of a class and for the same reason: the slot is a contract, the enumeration order of a
    /// map is an implementation detail.</para>
    /// </summary>
    public string[] MethodSlots { get; init; } = [];

    /// <summary>Per slot of an INTERFACE, whether its member declares <c>throws</c>: the
    /// slot's function then takes the caller's error slot, and so does every entry of every table
    /// row for it — an implementation that throws nothing ignores it.</summary>
    public bool[] SlotThrows { get; init; } = [];

    /// <summary>Value semantics? A <c>struct</c> has the same field layout as a class; the difference
    /// is that every binding copies. A flag rather than an entry type of its own, because nothing about
    /// the layout itself changes.</summary>
    public bool IsStruct { get; init; }

    /// <summary>The box a built-in type's value lives in behind an interface value: a struct
    /// entry whose one field, <c>value</c>, IS the boxed value — an <c>int</c>, a
    /// <c>string</c>, a view —, not a struct of it. Its table rows come from the built-in's blocks,
    /// <c>extend int :: [Display]</c>.</summary>
    public bool IsBuiltinBox { get; init; }

    /// <summary>std.ffi's <c>Ptr&lt;T&gt;</c> or <c>CStr</c>: one address, which is never 0 — so
    /// its optional is the address alone, 0 for none, as C's pointer is.</summary>
    public bool IsAddress { get; init; }

    /// <summary>Declared with <c>class</c>: a heap object with a header, reached by reference.
    /// A positive flag, because the entries that are neither a struct, an enum nor an interface
    /// are not all classes — a variant, a tuple, a closure cell and an environment are entries
    /// too.</summary>
    public bool IsClass { get; init; }

    /// <summary>The full name of the module that declares the type, empty for an entry no
    /// module declares. With <see cref="Name"/> it is the qualified name a type descriptor
    /// carries.</summary>
    public string Module { get; init; } = "";

    public bool IsEnum => Variants.Length > 0;

    /// <summary>Declared with <c>interface</c>. A flag rather than "has slots": an interface
    /// whose members are all generic, static or typed by an associated type has no
    /// slot, and the empty <c>Any</c> has none either — both are interfaces still.</summary>
    public bool IsInterface { get; init; }

    /// <summary>Whether an interface carries <c>@Layout(C)</c> (deterministic C-ABI vtable).</summary>
    public bool IsCLayout { get; init; }

    /// <summary>A <c>@Packed</c> struct: no padding between its fields, aligned to one byte.</summary>
    public bool IsPacked { get; init; }

    /// <summary>A <c>union</c>: every field at offset 0.</summary>
    public bool IsUnion { get; init; }

    /// <summary>The alignment an <c>@Align(n)</c> struct asks for, 0 for none.</summary>
    public int Alignment { get; init; }

    /// <summary>Per-slot parameter types of a <c>@Layout(C)</c> interface, in declaration order.</summary>
    public IrType[][]? SlotParamTypes { get; init; }

    /// <summary>Per-slot return types of a <c>@Layout(C)</c> interface, in declaration order.</summary>
    public IrType[]? SlotReturnTypes { get; init; }

    /// <summary>Per-slot C ABI parameter conversions for a <c>@Layout(C)</c> interface.</summary>
    public IrCForm[][]? SlotCParams { get; init; }

    /// <summary>Per-slot C ABI return conversions for a <c>@Layout(C)</c> interface.</summary>
    public IrCForm[]? SlotCReturns { get; init; }
}

/// <summary>
/// A vtable row: the class <paramref name="Type"/> satisfies the interface
/// <paramref name="Interface"/>, slot by slot with <paramref name="Methods"/>.
///
/// <para>One entry per (class, interface) pair. <c>Methods</c> is as long as the interface's slot
/// list; a default-method slot carries the interface's own function, an overridden one the class's.
/// The resolution order — own member before default — is decided in the lowering, not at
/// runtime.</para>
/// </summary>
public record struct IrImpl(TypeId Type, TypeId Interface, FunctionId[] Methods);

/// <summary>A global slot. The index is the identity; <paramref name="Name"/> says what it
/// is called.</summary>
public record struct IrGlobal(string Name, IrType Type)
{
    /// <summary>The full name of the module that declares the global, empty for a slot no
    /// declaration stands behind. With <see cref="Name"/> it tells two modules' globals of one
    /// name apart where a back end names them (as <see cref="IrTypeDef.Module"/> does for types).</summary>
    public string Module { get; init; } = "";

    /// <summary>A <c>const</c>, which only the lowering that evaluates the <c>comptime</c> sites has a
    /// slot for: one read while it is being filled depends on itself.</summary>
    public bool IsConst { get; init; }
}

/// <summary>What an attribute row describes.</summary>
public enum IrAttributeTarget : byte { Function = 0, Type = 1, Module = 2 }

/// <summary>
/// One evaluated attribute argument. <paramref name="Type"/> is the FIELD's declared type — the
/// writer takes the tag and the byte width from it, the same division of labour as everywhere
/// else in this IR.
/// </summary>
/// <param name="Bits">Integers two's-complement in 64 bits, chars zero-extended, bools 0/1,
/// floats always the DOUBLE bit pattern; the writer narrows for an <c>f32</c> field.</param>
/// <param name="Text">The value for a string field, <c>null</c> otherwise.</param>
public record struct IrAttributeValue(IrType Type, ulong Bits, string? Text);

/// <summary>
/// One attribute row: the struct <paramref name="Type"/> describes the target, with one value per
/// field in declaration order — the row is complete, unwritten fields carry their literal default.
/// </summary>
/// <param name="Target">A <see cref="FunctionId"/> value or a <see cref="TypeId"/> value depending
/// on <paramref name="TargetKind"/>; 0 for the module.</param>
public record struct IrAttribute(IrAttributeTarget TargetKind, int Target, TypeId Type,
    IrAttributeValue[] Values);

/// <summary>A quote of the program: the tree the interpreter builds at the call of
/// <c>std.syntax.quote#i</c>, and the module whose names its free names are.</summary>
public sealed record IrQuote(Lyric.AST.QuoteExpr Node, string Module);

public class IrModule(List<IrFunction> Functions)
{
    /// <summary>The quotes, by the index the import <c>std.syntax.quote#i</c> names.</summary>
    public List<IrQuote> Quotes { get; init; } = new();

    /// <summary>The native functions this module calls, only the ones actually used.
    /// <c>CallImport</c> references them by index.</summary>
    public List<IrImport> Imports { get; init; } = new();

    /// <summary>The layouts of the composite types. <see cref="IrRefType"/>, <c>NewObject</c>,
    /// <c>LoadField</c> and <c>StoreField</c> reference them by <see cref="TypeId"/>; densely indexed
    /// like every table here.</summary>
    public List<IrTypeDef> Types { get; init; } = new();

    /// <summary>Whether a value of the type holds a reference the collector follows, anywhere:
    /// itself, or in a struct, a variant's payload, an optional or an inline array it holds by
    /// value. A kind not named here holds one.</summary>
    public bool HoldsReferences(IrType type) => type switch
    {
        IrScalarType s => s.Kind == IrScalar.String,
        IrPlaceType => false, // a parameter's mode, never a value that is kept
        IrStructType s => Types[s.Type.Value].FieldTypes.Any(HoldsReferences),
        // a variant's first field is its tag
        IrEnumType e => Types[e.Type.Value].Variants.Any(v => Types[v.Value].FieldTypes.Skip(1).Any(HoldsReferences)),
        IrOptionalType o => HoldsReferences(o.Inner),
        IrInlineArrayType a => HoldsReferences(a.Element),
        _ => true, // an object, an array, a view's pointer, an environment, a data word, a coroutine
    };

    /// <summary>
    /// The global slots: module <c>let</c> and <c>static let</c>. The name is diagnostics, the INDEX is
    /// the contract, as everywhere here.
    /// </summary>
    public List<IrGlobal> Globals { get; init; } = new();

    /// <summary>
    /// The function that fills all globals, or <c>null</c> when there are none.
    ///
    /// <para>A runtime calls it BEFORE the entry point. The order inside is declaration order: a global
    /// may use an earlier one, not a later one.</para>
    /// </summary>
    public FunctionId? GlobalInit { get; set; }

    /// <summary>
    /// std.task's scheduler loop where <c>main</c> is a task, or <c>null</c>.
    ///
    /// <para>Set when what the program reaches asks for its thread's scheduler — it waits somewhere:
    /// then the runtime hands main's context to this function, which runs until that context is
    /// done, instead of calling the entry on the thread's own stack. A program that never waits
    /// cannot tell the two apart.</para>
    /// </summary>
    public FunctionId? TaskMain { get; set; }

    /// <summary>
    /// std.task's side of the embedding where a library's exports wait, or <c>null</c>.
    ///
    /// <para>Set as <see cref="TaskMain"/> is, for a library: then each export C calls runs as a
    /// task under these functions, and the host pumps what an export left running. A library that
    /// never waits runs an export's task once, and needs no scheduler.</para>
    /// </summary>
    public IrEmbedding? Embedding { get; set; }

    /// <summary>The vtable rows. The emitted C holds them as its dispatch
    /// tables, so <c>callvirt</c> is a lookup rather than a
    /// search.</summary>
    public List<IrImpl> Impls { get; init; } = new();

    /// <summary>Call targets reference the index into this list by <see cref="FunctionId"/>. Names have
    /// to be unique: the emitted C is named after them.</summary>
    public List<IrFunction> Functions { get; init; } = Functions;

    /// <summary>The entry point (<c>main</c>), or <c>null</c> for a pure library module. The emitted
    /// program starts it.</summary>
    public FunctionId? EntryFunction { get; set; }

    /// <summary>The attribute rows, in declaration order.</summary>
    public List<IrAttribute> Attributes { get; init; } = new();

    /// <summary>
    /// The reachability roots of a LIBRARY compile: the `pub` functions of the compiled (non-stdlib)
    /// modules. Since 2.0 a module without an entry point prunes from these — a library's surface
    /// decides its contents (§4.6 of the specification).
    ///
    /// <para>COMPILE-INTERNAL: the list feeds <see cref="Reachability"/> and never reaches the
    /// C. Left empty by callers that lower
    /// bare snippets (tests), whose functions would otherwise vanish.</para>
    /// </summary>
    public List<FunctionId> ExportRoots { get; init; } = new();

    /// <summary>The functions C calls by a symbol (<c>@Export</c>), each a root of
    /// <see cref="ExportRoots"/> too.</summary>
    public List<IrExport> Exports { get; init; } = new();

    /// <summary>What the library's header declares beside the runtime's own API: the
    /// <c>@Layout</c> types the exports name, then the exports, each a C declaration.</summary>
    public IrHeader Header { get; set; } = IrHeader.Empty;
}

/// <summary>A Lyric function C calls as <see cref="Symbol"/>: each parameter comes in from its C
/// form, the result goes back in its own; one that <see cref="Throws"/> answers C's
/// <c>LyrStatus</c> and hands its result through a last pointer.</summary>
public sealed record IrExport(FunctionId Function, string Symbol, IrCForm[] Params, IrCForm Return, bool Throws);

/// <summary>std.task's functions the runtime calls for a library (<c>LyrEmbedding</c>): an
/// export's context run to its end, a turn of the pump, the pump to the end, the thread's
/// scheduler stopped.</summary>
public sealed record IrEmbedding(FunctionId Run, FunctionId Step, FunctionId Pump, FunctionId End);

/// <summary>The library's header beyond the runtime's API: the types' definitions in the
/// order C needs them, and each export's declaration.</summary>
public sealed record IrHeader(string[] Types, string[] Declarations)
{
    public static readonly IrHeader Empty = new([], []);
}
