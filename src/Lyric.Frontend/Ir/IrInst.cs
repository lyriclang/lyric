using System;
﻿using Lyric.Core;

namespace Lyric.Ir;

//Ir Consts
public abstract record IrConstValue;
public sealed record IntConst(ulong Value) : IrConstValue;
public sealed record FloatConst(double Value) : IrConstValue;
public sealed record BoolConst(bool Value) : IrConstValue;
public sealed record CharConst(int CodePoint) : IrConstValue;
public sealed record StringConst(string Value) : IrConstValue;

/// <summary>An array a <c>comptime</c> site computed. In a
/// <see cref="Const"/> only where its elements are scalars or strings: static data in the C,
/// from which each evaluation fills a fresh array — or the inline array's storage —, as a
/// literal is filled. Of other elements, the lowering builds it element by element.</summary>
public sealed record ArrayConst(IrConstValue[] Elements) : IrConstValue;

// The rest of a 'comptime' value, which the lowering builds as it builds a literal and which
// never stands in a Const: a struct, a tuple or a Box's object by its fields in layout order, an
// enum by its variant's index and payload, an optional present or not.
public sealed record StructConst(IrConstValue[] Fields) : IrConstValue;
public sealed record VariantConst(int Variant, IrConstValue[] Fields) : IrConstValue;
public sealed record OptionalConst(IrConstValue? Value) : IrConstValue;

public abstract record IrInst(Span Span);
public abstract record IrOp(Span Span) : IrInst(Span);
public abstract record IrTerminator(Span Span) : IrInst(Span);

//Ir Op
public sealed record Const(TempId Dest, IrType Type, IrConstValue Value, Span Span, bool Shared = false) : IrOp(Span);
/// <summary>The permissions of <c>@Float</c> and of the profile's <c>fastMath</c>: what a float
/// operation may do beside computing as written. They belong to the operation, so that a body the
/// inliner moves keeps its own.</summary>
[Flags]
public enum FloatPermits : byte { None = 0, Reassociate = 1, Fuse = 2, Reciprocal = 4, All = 7 }

public sealed record BinOp(TempId Dest, IrBinKind Kind, IrType Type, TempId Lhs, TempId Rhs, Span Span) : IrOp(Span)
{
    /// <summary>What a float operation may do beside computing as written.</summary>
    public FloatPermits Float { get; init; }
}
public sealed record UnOp(TempId Dest, IrUnKind Kind, IrType Type, TempId Operand, Span Span) : IrOp(Span)
{
    public FloatPermits Float { get; init; }
}
public sealed record Convert(TempId Dest, IrType From, IrType To, TempId Operand, Span Span) : IrOp(Span);
public sealed record LoadLocal(TempId Dest, LocalId Local, IrType Type, Span Span) : IrOp(Span);
public sealed record StoreLocal(LocalId Local, TempId Value, Span Span) : IrOp(Span);
public sealed record Call(TempId? Dest, FunctionId Target, TempId[] Args, Span Span) : IrOp(Span); // Dest == null means void

// A call to a natively backed function from the stdlib. Its own instruction rather than a shared
// index space with Call: in the IR these are two different things — one has a body, the other does
// not — and the verifier checks each against its own table.
public sealed record CallImport(TempId? Dest, ImportId Target, TempId[] Args, Span Span) : IrOp(Span)
{
    /// <summary>For an operation on float vectors.</summary>
    public FloatPermits Float { get; init; }

    /// <summary>For a C function's variadic arguments, the ones after its parameters: how each
    /// crosses, in their order. <c>null</c> where the call hands none.</summary>
    public IrCForm[]? Variadic { get; init; }
}

// Objects. Field access goes through the index rather than the name: Lyric is statically typed and
// has no monkey patching, so the index is fixed at compile time. A name lookup with an inline cache,
// as in CPython or Ruby, solves a problem this language does not have.
// The type stands on each of the three instructions although the object knows it: only that way can
// the verifier check the field index against a layout without data-flow analysis.
/// <param name="Result">Whether this type is bound as a reference or as a value. A copy for the
/// printer; the temp table stays the authority. Without it the dump prints <c>&amp;ty0</c> for a
/// struct instead of <c>val ty0</c> — a line claiming something other than what is executed.</param>
public sealed record NewObject(TempId Dest, TypeId Type, IrType Result, Span Span) : IrOp(Span);
public sealed record LoadField(TempId Dest, TempId Object, TypeId Type, FieldId Field, IrType FieldType, Span Span) : IrOp(Span);
public sealed record StoreField(TempId Object, TypeId Type, FieldId Field, TempId Value, Span Span) : IrOp(Span);

// Arrays. An element index is a RUNTIME VALUE; unlike field and type indices it is not checkable while
// compiling. A violation is therefore a panic rather than a diagnostic: "the program miscalculated"
// is something other than "the compiler produced nonsense", and only the second belongs in the
// verifier.
public sealed record NewArray(TempId Dest, IrType Element, TempId[] Elements, Span Span) : IrOp(Span);
// <c>InBounds</c>: the lowering proved the index is below the array's length from the shape of the
// loop it stands in (a counted loop up to the array's own length, a walk over its elements), so the
// back end emits no check. Nothing else sets it, and nothing may set it on a guess.
// <c>Length</c>: a temp that holds the array's length, read once before the loop the access stands in; the
// check compares against it instead of loading the length again. An array's length is fixed when it is made,
// so the temp equals it for as long as the access names the same array — which the lowering guarantees by
// handing it out only for a name the loop never assigns. The check itself stays.
public sealed record LoadElem(TempId Dest, TempId Array, TempId Index, IrType Element, Span Span, bool InBounds = false, TempId? Length = null) : IrOp(Span);
public sealed record StoreElem(TempId Array, TempId Index, TempId Value, Span Span, bool InBounds = false, TempId? Length = null) : IrOp(Span);
// A counted loop's head, which the lowering marks: the loop's cursor and the local that holds its last value.
// Without effect where it stands. <c>StripMining</c> finds the loop by it and, where the body calls nothing, runs
// the loop in blocks (<c>Mined</c>): then the back end does not poll at this head — the block polls instead.
public sealed record CountedLoopHead(LocalId Cursor, LocalId Last, bool Mined, Span Span) : IrOp(Span);
// The end of the next block of a strip-mined loop: the smaller of <c>Last</c> and <c>Cursor</c> plus the passes
// between two polls, computed without overflow — and the poll for the passes of the block, counted down in the
// function's own counter. <c>Cursor &lt; Last</c> holds where it stands.
public sealed record StripBlock(TempId End, TempId Cursor, TempId Last, Span Span) : IrOp(Span);
public sealed record ArrayLen(TempId Dest, TempId Array, Span Span) : IrOp(Span);
/// <summary>A view of the elements <c>[Low, High)</c> of an array or of a view: checked
/// against the source's length, then a pointer and a length, no copy. <c>Array</c> is the source
/// — an array or a slice — and loadelem, storeelem and arraylen take a slice too. With
/// <c>Chars</c> the source is a string's bytes or a view of them: a bound inside a
/// character panics as one outside does, and the source may be a string.</summary>
public sealed record MakeSlice(TempId Dest, TempId Array, TempId Low, TempId High, IrType Element, Span Span,
    bool Chars = false) : IrOp(Span);
/// <summary>An inline array built from its elements — <c>Length</c> of them, or one
/// repeated when <c>Repeat</c> is set (<c>[x] * N</c>). A fresh value, like a struct.</summary>
public sealed record NewInline(TempId Dest, IrType Element, int Length, TempId[] Elements, bool Repeat, Span Span) : IrOp(Span);
/// <summary>A copy of a value that is not a struct — an inline array — at a binding point.</summary>
public sealed record CopyValue(TempId Dest, TempId Value, IrType Type, Span Span) : IrOp(Span);

// xs + ys and xs * n — built-in language semantics, not a library. Both yield a NEW array.
public sealed record ArrayConcat(TempId Dest, TempId Left, TempId Right, IrType Element, Span Span) : IrOp(Span);
/// <summary><c>Shares</c>: the one value in every slot, an object included — std.core's
/// <c>filled</c>, never the language's <c>[x] * n</c>, which clones an object.</summary>
public sealed record ArrayRepeat(TempId Dest, TempId Array, TempId Count, IrType Element, Span Span, bool Shares = false) : IrOp(Span);

// Optionals. '??', '??=' and '?.' are NOT here: they evaluate their right side conditionally and
// lower to branches over OptIsSome, like && and ||.
public sealed record OptNone(TempId Dest, IrType Inner, Span Span) : IrOp(Span);
public sealed record OptSome(TempId Dest, TempId Value, IrType Inner, Span Span) : IrOp(Span);
public sealed record OptIsSome(TempId Dest, TempId Option, Span Span) : IrOp(Span);
public sealed record OptGet(TempId Dest, TempId Option, IrType Inner, Span Span) : IrOp(Span)
{
    /// <summary>
    /// The unwrap the PROGRAM asked for, <c>x!</c>: the value may be absent, and then it
    /// panics (<c>LYR-RT0004</c>). Every other unwrap materializes a proof already made — it
    /// stands behind an <c>optissome</c>, or behind the sema's narrowing — and cannot fail.
    /// </summary>
    public bool Checked { get; init; }
}

// Enums. 'match' is NOT here: it reads the tag and branches on it like any other case distinction.
// After the branch, EnumAs narrows to the variant, and a field access on that is an ordinary
// LoadField with the variant's layout — the same division of labour as optissome and optget.
public sealed record NewVariant(TempId Dest, TypeId Variant, TypeId Enum, TempId[] Fields, Span Span) : IrOp(Span);
public sealed record EnumTag(TempId Dest, TempId Value, Span Span) : IrOp(Span);
public sealed record EnumAs(TempId Dest, TempId Value, TypeId Variant, Span Span) : IrOp(Span);

// Interfaces. The same division of labour as with optionals and enums: one instruction materializes
// the representation, another consumes it. MakeInterface attaches the concrete type, fixed at
// compile time, to an object reference; CallVirt fetches its target function from it. There is no
// 'downcast', and without one an interface value needs no runtime type check.
public sealed record MakeInterface(TempId Dest, TempId Value, TypeId Concrete, TypeId Interface,
    Span Span) : IrOp(Span);

/// <param name="Slot">The index into the interface's method slots, not its name. Like a field index
/// it is fixed at compile time, because Lyric is statically typed and has no monkey patching.</param>
/// <param name="ReturnType">A copy for the printer; the temp table stays the authority, and the
/// verifier checks that the two agree. Without it a callvirt line could not be formatted from the
/// instruction alone: unlike <c>Call</c> there is no target function to ask for its return
/// type.</param>
public sealed record CallVirt(TempId? Dest, TypeId Interface, int Slot, TempId[] Args,
    IrType ReturnType, Span Span) : IrOp(Span);

/// <summary>
/// <c>x is T</c>: does the interface value <paramref name="Value"/> hold a value of
/// <paramref name="Target"/>? For a class, struct or enum a comparison of the descriptor the
/// value's table begins with; for an interface a search of the concrete type's conformance list.
/// The result is a bool.
/// </summary>
public sealed record TypeTest(TempId Dest, TempId Value, TypeId Target, Span Span) : IrOp(Span);

/// <summary>
/// The value behind an interface value, as <paramref name="Target"/>: the object for a
/// class, a copy out of the box for a struct or an enum, the value with another table
/// for an interface. Emitted only where a <see cref="TypeTest"/> or the sema's narrowing proved
/// the type; it checks nothing.
/// </summary>
public sealed record Downcast(TempId Dest, TempId Value, TypeId Target, IrType Result, Span Span) : IrOp(Span);

// Structs. The value semantics live entirely in this one instruction: the lowering places it at
// every binding point where a struct value is read from an existing location. A freshly built value
// (newobj, a call result) does not need it, because it belongs to nobody yet.
public sealed record StructCopy(TempId Dest, TempId Value, TypeId Type, Span Span) : IrOp(Span);

// Places: what a place parameter takes. Four instructions make one — of a
// local, a field, an element, a global — and two go through one. The lowering makes a place for an
// argument only, and goes through one only in the function that takes it: nothing stores a place
// anywhere else, so a place never outlives the call it was made for.

/// <summary>The place of a local, the frame slot itself. A local whose place is taken is no longer
/// frame-private, and the passes that assume it — forwarding, scalarization — leave it alone.</summary>
/// <param name="Type">The local's type, which the place holds; the dest is its place.</param>
public sealed record AddrLocal(TempId Dest, LocalId Local, IrType Type, Span Span) : IrOp(Span);
/// <summary>The place of a field — of an object, or of a struct a temp aliases.</summary>
public sealed record AddrField(TempId Dest, TempId Object, TypeId Type, FieldId Field, IrType FieldType, Span Span) : IrOp(Span);
/// <summary>The place of an element of an array, a view or an inline array, checked against the
/// length where the program named the index.</summary>
public sealed record AddrElem(TempId Dest, TempId Array, TempId Index, IrType Element, Span Span) : IrOp(Span);
/// <summary>The place of a module-level binding.</summary>
public sealed record AddrGlobal(TempId Dest, GlobalId Global, IrType Type, Span Span) : IrOp(Span);
/// <summary>The value at a place. A struct temp aliases the place, as it aliases a local.</summary>
public sealed record LoadPlace(TempId Dest, TempId Place, IrType Type, Span Span) : IrOp(Span);
/// <summary>A write through a place: into the caller's variable, field or element.</summary>
public sealed record StorePlace(TempId Place, TempId Value, Span Span) : IrOp(Span);

// Globals. Like LoadLocal and StoreLocal, but module-wide instead of frame-wide, and written only
// once, by the init function.
public sealed record LoadGlobal(TempId Dest, GlobalId Global, IrType Type, Span Span) : IrOp(Span);
public sealed record StoreGlobal(GlobalId Global, TempId Value, Span Span) : IrOp(Span);

// Closures. The same pair as with interfaces: one instruction materializes a fat pointer, another
// consumes it. The difference is WHERE the function index comes from — for an interface from a slot
// table at runtime, here directly from the instruction.

/// <param name="Environment">The object holding the captured values, or <c>null</c> when nothing is
/// captured. A closure without captures is then a pure function index and costs no allocation — the
/// common case for a filter lambda such as <c>(x) =&gt; x &gt; 0</c>.</param>
/// <param name="Target">The LIFTED function, not the lambda: by this point the lambda is already an
/// ordinary IrFunction whose parameter 0 is the environment. A closure call is therefore the same
/// mechanism as a method call with a receiver, not a second one beside it.</param>
public sealed record MakeClosure(TempId Dest, FunctionId Target, TempId? Environment,
    IrFunctionType Type, Span Span) : IrOp(Span);

/// <param name="Callee">The function value. Its environment is prepended as argument 0 at the call,
/// so the instruction does not name it.</param>
/// <param name="ReturnType">A copy for the printer, for the same reason as on
/// <see cref="CallVirt"/>: there is no target function to ask.</param>
public sealed record CallIndirect(TempId? Dest, TempId Callee, TempId[] Args,
    IrType ReturnType, Span Span) : IrOp(Span)
{
    /// <summary>Whether the value's type throws: the caller's error slot goes with
    /// the call and an error branch follows it. Every function value takes a slot; one whose type
    /// cannot throw is handed none to write.</summary>
    public bool Throws { get; init; }
}

// Coroutines as CHAINS (format 4.0). A coroutine value holds captured frames, not a compiled
// state machine: mkcoro builds it suspended-before-start, resume pushes its frames back onto
// the interpreter's stack, and yield slices them off again down to the nearest running resume.
// The state-machine lowering these replace could never suspend a helper — the frame it would
// have to capture belonged to the CLR, not to the coroutine.

/// <param name="Body">The body function. Like <see cref="MakeClosure.Target"/> it is a root:
/// nothing else names it, and the chain calls it by index at the first pull.</param>
/// <param name="Args">The captured arguments — <c>this</c> first when the coroutine is a
/// method — which the first resume hands to the body's frame as its parameters.</param>
public sealed record MakeCoroutine(TempId Dest, FunctionId Body, TempId[] Args,
    IrCoroutineType Type, Span Span) : IrOp(Span);

/// <summary><c>co.next()</c>: runs the coroutine to its next yield and writes
/// <c>?Y</c> — the value, or null once the body has ended — or, for a coroutine that yields
/// nothing, whether it stopped at a yield. A coroutine whose type throws ends with its body's
/// error on this pull, which an <c>ErrorBranch</c> after it takes like a call's.</summary>
/// <param name="YieldType">What the coroutine yields — a copy for the printer like
/// <see cref="CallIndirect.ReturnType"/>.</param>
public sealed record ResumePull(TempId Dest, TempId Coroutine, IrType YieldType, Span Span) : IrOp(Span)
{
    /// <summary>Whether the coroutine's type throws: the pull takes the error the body
    /// ended with, and an error branch follows it.</summary>
    public bool Throws { get; init; }
}

/// <summary><c>co.isDone()</c>: whether the body has ended, without pulling.</summary>
public sealed record CoroutineDone(TempId Dest, TempId Coroutine, Span Span) : IrOp(Span);

/// <summary><c>co.result()</c>: <c>?R</c> — what the body returned, null until it
/// has ended, and after an error.</summary>
public sealed record CoroutineResult(TempId Dest, TempId Coroutine, IrType ResultType, Span Span) : IrOp(Span);

/// <summary>Right after a yield of a coroutine's body: whether <c>close()</c> resumed it to be
/// unwound — then the body throws <c>Cancelled</c> where it stands.</summary>
public sealed record CoroutineClosing(TempId Dest, Span Span) : IrOp(Span);

/// <summary><c>co.close()</c>: a coroutine suspended at a yield is resumed to be
/// unwound; one that is done or never ran ends without running. The <c>Cancelled</c> its body
/// ends with is the close's own and is dropped; any other error goes to the <c>ErrorBranch</c>
/// that follows when the coroutine's type throws.</summary>
/// <param name="Cancelled">std.task's <c>Cancelled</c>: what the close drops.</param>
public sealed record CoroutineClose(TempId Coroutine, TypeId Cancelled, Span Span) : IrOp(Span)
{
    /// <summary>Whether the coroutine's type throws: an error other than the close's own may
    /// come out, and an error branch follows.</summary>
    public bool Throws { get; init; }
}

/// <param name="Value">What the pull receives, or <c>null</c> for a void chain's bare
/// <c>yield;</c>.</param>
/// <param name="YieldType">The static type of <see cref="Value"/> at the yield site. Through
/// 3.x the sema admits yield only inside a coroutine body, where it already checked this
/// against the chain; the operand is in the encoding from day one because §10a rule 3 (4.0)
/// compares it against the RUNNING chain's element type at the suspension itself.</param>
/// <remarks>An op, not a terminator: when the chain is resumed, execution continues at the
/// next instruction — the suspension is the interpreter's business, not the CFG's.</remarks>
/// <param name="Dynamic">A yield outside a coroutine's own body — in a function or a lambda the
/// coroutine calls (§10a): its value meets the running coroutine's yield type only at run
/// time.</param>
public sealed record YieldSuspend(TempId? Value, IrType YieldType, bool Dynamic, Span Span) : IrOp(Span);

//Ir Terminator
public sealed record Return(TempId? Value, Span Span) : IrTerminator(Span); // Value == null means a void return
public sealed record Branch(BlockId Target, Span Span) : IrTerminator(Span);
public sealed record CondBranch(TempId Cond, BlockId IfTrue, BlockId IfFalse, Span Span) : IrTerminator(Span);
public sealed record Unreachable(Span Span) : IrTerminator(Span);

// Errors: EXPLICIT edges. A throw or a failed call goes to a
// landing — the defers of the scopes it leaves, then the catch dispatch of the innermost try
// around it or the function's bottom — and every one of those is an ordinary block of the CFG. A
// throw costs what a return costs; no table describes where control goes.

/// <summary>
/// <c>throw</c>: <paramref name="Value"/> — the thrown value as an <c>Error</c> interface
/// value, boxed or re-tabled where it was not one — becomes the in-flight error, and control goes
/// to <paramref name="Landing"/>.
/// </summary>
public sealed record Throw(TempId Value, BlockId Landing, Span Span) : IrTerminator(Span);

/// <summary>
/// The edge after a call of a throwing function: when the call set the in-flight error,
/// control goes to <paramref name="OnError"/>, otherwise on to <paramref name="Continue"/>, where the
/// call's value is used. A terminator, so a block stays a straight line and the edge a CFG edge.
/// </summary>
public sealed record ErrorBranch(BlockId OnError, BlockId Continue, Span Span) : IrTerminator(Span);

/// <summary>The in-flight error leaves the function through its caller's error slot.
/// Only in a function that throws.</summary>
public sealed record Propagate(Span Span) : IrTerminator(Span);

/// <summary><c>try!</c> on an error: the in-flight error ends the program as a panic
/// with its message (<c>LYR-RT0010</c>). No <c>defer</c> runs after it, as after any panic.</summary>
public sealed record PanicError(Span Span) : IrTerminator(Span);

/// <summary>The in-flight error's value, an <c>Error</c> interface value: what a catch clause tests
/// and binds.</summary>
public sealed record CurrentError(TempId Dest, IrType Type, Span Span) : IrOp(Span);

/// <summary>A catch clause took the in-flight error: none is in flight any more.</summary>
public sealed record ClearError(Span Span) : IrOp(Span);

/// <summary>A <c>defer</c> body runs with an error in flight: the error is set aside in
/// stash <paramref name="Stash"/> — a slot of the function, not a temp — and none is in flight
/// while the body runs.</summary>
public sealed record StashError(int Stash, Span Span) : IrOp(Span);

/// <summary>The body ran clean: the stashed error is in flight again.</summary>
public sealed record RestoreError(int Stash, Span Span) : IrOp(Span);

/// <summary>The body failed: its error is appended to the stashed one's suppressed errors — the
/// first wins — and the stashed one is in flight again.</summary>
public sealed record SuppressError(int Stash, Span Span) : IrOp(Span);

/// <summary><c>e.suppressed()</c> in a clause: the errors suppressed
/// into the error the clause kept in stash <paramref name="Stash"/>, a new <c>Error[]</c>.</summary>
public sealed record SuppressedErrors(TempId Dest, IrType Type, int Stash, Span Span) : IrOp(Span);

/// <summary><c>e.backtrace()</c> in a clause: the program counters kept where that error was
/// thrown, a new <c>int[]</c> — empty where none were kept, as in the release profile.</summary>
public sealed record ErrorTrace(TempId Dest, IrType Type, int Stash, Span Span) : IrOp(Span);

/// <summary>std.core's <c>blackBox(x)</c>: <paramref name="Value"/> into
/// <paramref name="Dest"/> through a point the C compiler cannot see through — what computed the
/// value is not dropped, and the value that comes out is not known in advance.</summary>
public sealed record BlackBox(TempId Dest, TempId Value, IrType Type, Span Span) : IrOp(Span);

/// <summary><c>std.ffi</c>'s <c>keepAlive(x)</c>: what <paramref name="Value"/> holds is still
/// held where this stands. No work at run time; the value is read, never copied or written.</summary>
public sealed record KeepAlive(TempId Value, IrType Type, Span Span) : IrOp(Span);

/// <summary><c>std.ffi</c>'s memory: the place of a <paramref name="Type"/> at
/// <paramref name="Address"/>, a <c>uint</c> C gave — read and written through
/// <see cref="LoadPlace"/> and <see cref="StorePlace"/> as any place.</summary>
public sealed record PlaceAt(TempId Dest, TempId Address, IrType Type, Span Span) : IrOp(Span);

/// <summary>The address of a <paramref name="Place"/>, as a <c>uint</c> for <c>Ptr.of</c>.</summary>
public sealed record PlaceAddress(TempId Dest, TempId Place, Span Span) : IrOp(Span);

/// <summary><c>std.ffi</c>'s size of <paramref name="Type"/> in memory, a <c>uint</c>: what C's
/// <c>sizeof</c> says of it, and the step between two of them.</summary>
/// <summary>The size of a type in bytes as C lays it out — its alignment where <see cref="Align"/>.</summary>
public sealed record SizeOf(TempId Dest, IrType Type, Span Span, bool Align = false) : IrOp(Span);

/// <summary>A Lyric function as a C function's pointer, a <c>uint</c>: the address of a trampoline
/// that takes C's values in their <paramref name="Params"/> forms, calls <paramref name="Function"/>
/// and returns its result in the <paramref name="Return"/> form.</summary>
public sealed record CCallback(TempId Dest, FunctionId Function, IrCForm[] Params, IrCForm Return, Span Span) : IrOp(Span);

/// <summary><c>GcHandle.pin</c>: <paramref name="Value"/>, an object, held by a root the collector
/// keeps; <paramref name="Dest"/> is the root's address, a <c>uint</c>.</summary>
public sealed record RootObject(TempId Dest, TempId Value, Span Span) : IrOp(Span);

/// <summary><c>GcHandle.get</c>: the object a root holds, of <paramref name="Type"/> — a panic where
/// the root holds another class's, as a pointer from C may say.</summary>
public sealed record RootedObject(TempId Dest, TempId Root, IrRefType Type, Span Span) : IrOp(Span);

/// <summary><c>Callback&lt;C&gt;.new</c>'s state: the closure's code and environment in an object a
/// root keeps alive; <paramref name="Dest"/> is the root's address, a <c>uint</c>, which is the
/// userdata C hands back.</summary>
public sealed record RootClosure(TempId Dest, TempId Closure, Span Span) : IrOp(Span);

/// <summary><c>Callback&lt;C&gt;.new</c>'s function: the address of a trampoline of C's type —
/// <paramref name="ParamTypes"/> with the userdata at <paramref name="Userdata"/> — that finds the
/// closure through the userdata and calls it with the others.</summary>
public sealed record CClosureCallback(TempId Dest, IrFunctionType Closure, int Userdata, IrType[] ParamTypes,
    IrType ReturnType, IrCForm[] Params, IrCForm Return, Span Span) : IrOp(Span);

/// <summary>A call through a C function's pointer, <paramref name="Callee"/> a <c>uint</c>: each
/// argument of <paramref name="ParamTypes"/> in its form, the result back from its own — as a call
/// of an <c>extern "C"</c> function is.</summary>
public sealed record CallCPointer(TempId? Dest, TempId Callee, TempId[] Args, IrType[] ParamTypes, IrType ReturnType,
    IrCForm[] Params, IrCForm Return, Span Span) : IrOp(Span);

/// <summary><c>std.ffi</c>'s address of the first element of an array or a slice, a
/// <c>uint</c>.</summary>
public sealed record DataAddress(TempId Dest, TempId Value, IrType Element, Span Span) : IrOp(Span)
{
    /// <summary>Whether an array or a view without storage gives an address all the same, one
    /// nothing is read or written at: what C is handed is never null.</summary>
    public bool NeverNull { get; init; }
}
