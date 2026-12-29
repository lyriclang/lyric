using Lyric.Core;

namespace Lyric.AST;

// Module structure and declarations. Enum keeps variants and methods apart, because they are
// structurally different.

public sealed record Module(ModulePath? Header, Decl[] Declarations, Span Span) : Node(Span)
{
    /// <summary>Attributes written before the module header. A file without a header cannot carry
    /// them: at the top of such a file an attribute belongs to the first declaration.</summary>
    public AttributeNode[] Attributes { get; init; } = [];

    /// <summary>Whether a pointer type is written anywhere in the file: what says that the
    /// library's pointer types must be loaded, which no import need name.</summary>
    public bool NamesPointers { get; init; }

    private readonly Decl[] _declarations = Declarations;

    /// <summary>A tree given other declarations may hold anything again.</summary>
    public Decl[] Declarations
    {
        get => _declarations;
        init
        {
            _declarations = value;
            MayHoldConstants = MayNameLengths = true;
        }
    }

    /// <summary>Whether the tree may hold a <c>const</c>. The parser says no where it read none, so
    /// that nothing walks the tree to look for one; a tree made another way says yes.</summary>
    public bool MayHoldConstants { get; init; } = true;

    /// <summary>Whether the tree may write the length of an inline array by a name, as
    /// <see cref="MayHoldConstants"/> says it of constants.</summary>
    public bool MayNameLengths { get; init; } = true;
}
public sealed record ModulePath(string[] Segments, Span Span) : Node(Span);

/// <summary>
/// An attribute before a declaration or the module header: <c>@Name</c> or
/// <c>@Name { field = literal, … }</c>.
///
/// <para>The path names a struct type and the fields reuse the initializer shape, because the
/// checking is the same — an attribute IS a struct, and where it may sit is the marker interface
/// it declares (<c>OnModule</c>, <c>OnType</c>, <c>OnFunction</c>).</para>
/// </summary>
public sealed record AttributeNode(string[] Path, StructInitField[] Fields, Span Span) : Node(Span)
{
    /// <summary>The span of the <c>@Name</c> path alone, without the argument block.</summary>
    public required Span PathSpan { get; init; }

    /// <summary>The LAST path segment without the <c>@</c> — the name of the struct the attribute
    /// refers to, which is what an editor renaming that struct has to edit.</summary>
    public required Span NameSpan { get; init; }

    /// <summary>The parenthesized argument — <c>@On(Event.Damage)</c> — or <c>null</c>. It fills
    /// the attribute's first field; which attributes admit the form is the checker's rule.
    /// Grammatically an attribute carries either this or
    /// <see cref="Fields"/>, never both.</summary>
    public Expr? Positional { get; init; }
}

public abstract record Decl(Span Span) : Node(Span);

/// <summary>
/// The visibility word written before a declaration: <c>pub</c> —
/// exported —, <c>internal</c> — the package's —, <c>private</c> — the module's —, or none, which
/// reads as <c>internal</c>.
/// </summary>
public enum VisibilityWord
{
    None,
    Private,
    Internal,
    Pub,
}

// --- imports ---
public sealed record ImportDecl(string[] Path, ImportClause? Clause, Span Span) : Decl(Span)
{
    /// <summary><c>pub import</c>: what it binds the module passes on —
    /// a re-export. Without the word an import is its module's own.</summary>
    public bool IsPublic { get; init; }
}
public abstract record ImportClause(Span Span) : Node(Span);
/// <remarks><c>import a.b { x, y }</c>. <see cref="NameSpans"/> is parallel to
/// <see cref="Names"/>: the clause is the one place an imported name stands that no use-site table
/// records, and an editor renaming the target has to edit exactly it.</remarks>
public sealed record ImportSelective(string[] Names, Span Span) : ImportClause(Span)
{
    public required Span[] NameSpans { get; init; }

    /// <summary><c>{ f as g }</c>: the name each item is bound under,
    /// by index — <c>null</c> where it keeps its own, and <c>null</c> as a whole when none is
    /// renamed.</summary>
    public string?[]? Renames { get; init; }

    /// <summary>Structured tree items for selective and grouped imports; empty only on manually
    /// constructed flat nodes.</summary>
    public ImportNode[] Items { get; init; } = [];

    /// <summary>The name item <paramref name="i"/> is bound under in the importing module.</summary>
    public string BoundName(int i) => Renames is { } renames && i < renames.Length && renames[i] is { } alias ? alias : Names[i];

    /// <summary>The tree items of this clause, synthesizing leaves when constructed with flat
    /// <see cref="Names"/> alone.</summary>
    public IReadOnlyList<ImportNode> EffectiveItems()
    {
        if (Items.Length > 0) return Items;
        var items = new ImportNode[Names.Length];
        for (var i = 0; i < Names.Length; i++)
        {
            var nameSpan = i < NameSpans.Length ? NameSpans[i] : Span;
            var alias = Renames is { } renames && i < renames.Length ? renames[i] : null;
            items[i] = new ImportLeaf([Names[i]], alias, nameSpan) { NameSpan = nameSpan };
        }
        return items;
    }
}
public abstract record ImportNode(string[] Path, Span Span) : Node(Span);
public sealed record ImportLeaf(string[] Path, string? Alias, Span Span) : ImportNode(Path, Span)
{
    public bool IsSelf => Path is ["self"];
    public required Span NameSpan { get; init; }
    public Span AliasSpan { get; init; }
    public string ImportedName => Path[^1];
    public string BoundName(string[]? resolvedPrefix = null) =>
        Alias ?? (IsSelf && resolvedPrefix is { Length: > 0 } ? resolvedPrefix[^1] : Path[^1]);
}
public sealed record ImportSubgroup(string[] Path, ImportNode[] Items, Span Span) : ImportNode(Path, Span)
{
    public required Span BraceSpan { get; init; }
}
public sealed record ImportAlias(string Alias, Span Span) : ImportClause(Span);       // import a.b as C

// --- generics ---
public sealed record GenericParam(string Name, TypeNode[] Constraints, Span Span) : Node(Span), INamedDecl // T, or T :: I1 & I2
{
    /// <summary>Whether the one constraint after <c>::</c> stood in brackets, <c>T :: [I]</c>; the
    /// formatter writes what was written, and a node built rather than parsed has them. Several are
    /// joined by <c>&amp;</c>.</summary>
    public bool ConstraintsBracketed { get; init; } = true;

    public required Span NameSpan { get; init; }

    /// <summary><c>Rhs = Self</c>: the argument the parameter takes when a
    /// use writes none; <c>null</c> when it must be written.</summary>
    public TypeNode? Default { get; init; }

    /// <summary>The type of a value parameter, <c>const N: int</c>; <c>null</c> for a type
    /// parameter.</summary>
    public TypeNode? ValueType { get; init; }
}

// --- functions and members ---
public sealed record Param(bool IsParams, string Name, TypeNode Type, Expr? Default, Span Span) : Node(Span), INamedDecl
{
    public required Span NameSpan { get; init; }

    /// <summary>What sits on the parameter: <c>@callerExpr(actual)</c> —
    /// the one attribute a parameter takes.</summary>
    public AttributeNode[] Attributes { get; init; } = [];

    /// <summary><c>&amp;x: T</c>: the parameter takes a place of the
    /// caller, which the function reads and writes, not a value.</summary>
    public bool IsPlace { get; init; }

    /// <summary><c>keep x: T</c>: the function may keep the view it is given beyond the call, so
    /// the caller hands a managed one.</summary>
    public bool IsKept { get; init; }

    /// <summary><c>nums: int...</c>: the variadic parameter, written with
    /// the element type — <see cref="Param.Type"/> is the array, and <see cref="Param.IsParams"/>
    /// holds too, as it does for the old word the checker refuses.</summary>
    public bool IsEllipsis { get; init; }
}
/// <summary><c>throws E</c>, <c>throws [A, B]</c>, or bare <c>throws</c>:
/// a SET of thrown types, written in brackets from two on (the list rule).
/// <see cref="Types"/> empty is the bare form, which means <c>throws Error</c>.</summary>
public sealed record ThrowsClause(TypeNode[] Types, Span Span) : Node(Span);

/// <summary>What a signature says it keeps beyond the call, after its return type and before its
/// <c>throws</c>: <c>keep this</c>, <c>keep I.Item</c>, or a list of them.</summary>
public sealed record KeepsClause(bool This, TypeNode[] Types, Span Span) : Node(Span);

/// <param name="IsStatic">A member without a receiver: no <c>this</c>, reachable only through
/// the type. Always <c>false</c> at top level.</param>
public sealed record FunctionDecl(
    VisibilityWord Visibility, bool IsMut, bool IsStatic, string Name, GenericParam[] Generics, Param[] Parameters,
    TypeNode? ReturnType, ThrowsClause? Throws, Block? Body, Span Span) : Decl(Span), INamedDecl // Body == null means abstract or declared with ';'
{
    /// <summary>What the function keeps beyond the call; <c>null</c> where it says nothing.</summary>
    public KeepsClause? Keeps { get; init; }

    public bool IsPublic => Visibility == VisibilityWord.Pub;

    /// <summary>On an interface member: <c>private fn</c> with a body —
    /// a helper the interface's defaults call. No requirement, no slot, and no conformer answers
    /// or overrides it.</summary>
    public bool IsPrivateHelper => Visibility == VisibilityWord.Private && Body is not null;

    /// <summary><c>inline fn</c>: set in place at every call, its lambda
    /// arguments with it — no closure, a <c>return</c> in one leaves the function that wrote it.</summary>
    public bool IsInline { get; init; }

    /// <summary><c>macro name(params): Ret { ... }</c>: a
    /// function over syntax, run by the interpreter at a site's expansion and never by the
    /// program. Its parameters and its result are types of <c>std.syntax</c>.</summary>
    public bool IsMacro { get; init; }

    public required Span NameSpan { get; init; }

    /// <summary>The <c>fn</c> word; <c>default</c> where there is none (a macro, a function written by the compiler).</summary>
    public Span KeywordSpan { get; init; }

    /// <summary>Whether the return type is written in parentheses, <c>fn f(): (Task&lt;int&gt;) throws E</c>.
    /// A grouping leaves no node in a type, and here it carries meaning: behind a return type
    /// that may itself carry a set, the parentheses say that the <c>throws</c> is the function's.</summary>
    public bool ReturnGrouped { get; init; }

    /// <summary>Set on a top-level function, and (since 2.1) on a method of a struct, class,
    /// enum or extend block — where the sema admits only the row-less <c>@Deprecated</c>.
    /// Interface members stay attribute-free: the parser rejects the list there.</summary>
    public AttributeNode[] Attributes { get; init; } = [];

    /// <summary>Set on an <c>extern "abi" fn</c> declaration: a bodyless function whose
    /// implementation the runtime binds outside the program. <c>null</c> for every ordinary
    /// function.</summary>
    public ExternSpec? Extern { get; init; }

    /// <summary><c>extern "C" fn printf(fmt: CStr, ...)</c>: where the bare <c>...</c> after the
    /// last parameter stands — C's variadic arguments, which no Lyric function has; <c>null</c>
    /// where it does not.</summary>
    public Span? CVariadic { get; init; }
}

/// <summary>
/// The foreign side of an <c>extern</c> declaration: which ABI binds it and under which symbol.
/// </summary>
/// <param name="Abi">The ABI string — <c>"C"</c> is the one this compiler knows.</param>
/// <param name="Symbol">The symbol named after <c>=</c>, or <c>null</c> when the function's own
/// name is the symbol.</param>
public sealed record ExternSpec(string Abi, string? Symbol, Span Span) : Node(Span)
{
    /// <summary>The ABI string literal as written, for the formatter.</summary>
    public required Span AbiSpan { get; init; }

    /// <summary>The symbol string literal as written, or <c>null</c> when none was.</summary>
    public Span? SymbolSpan { get; init; }

    /// <summary>The block the declaration was written in, <c>extern "C" { fn …; }</c>, shared by
    /// its functions; <c>null</c> for one declared alone. The formatter writes the block again.</summary>
    public ExternBlock? Block { get; init; }
}

/// <summary>
/// <c>extern "C" { fn …; fn …; }</c>: functions of one ABI declared together. The parser hands each
/// on as a declaration of its own; this node is what they share, for the formatter, which writes
/// the block as it was written. No walk descends into it.
/// </summary>
public sealed record ExternBlock(VisibilityWord Visibility, Span Span) : Node(Span)
{
    /// <summary>The block's functions and types without content, in their order.</summary>
    public List<Decl> Members { get; } = [];

    /// <summary>The ABI as written, and where.</summary>
    public required ExternSpec Head { get; init; }
}

/// <summary>A <c>static let</c> constant in the body of a struct or class, reachable as
/// <c>Type.NAME</c>; syntactically the same binding as a module <c>let</c>.</summary>
/// <remarks>The name is the wrapped binding's. A symbol declares from THIS node rather than from the
/// binding inside it, so the two spans have to be reachable from here as well.</remarks>
/// <summary>A <c>comptime assert</c> among a module's declarations or a type's members.</summary>
public sealed record ComptimeAssertDecl(ComptimeAssertStmt Assert, Span Span) : Decl(Span);

public sealed record StaticBindingDecl(VisibilityWord Visibility, BindingStmt Binding, Span Span) : Decl(Span), INamedDecl
{
    public bool IsPublic => Visibility == VisibilityWord.Pub;

    public string Name => Binding.Name;

    public Span NameSpan => Binding.NameSpan;

    /// <summary>Since 2.1; the sema admits only <c>@Deprecated</c> on a member.</summary>
    public AttributeNode[] Attributes { get; init; } = [];
}

public sealed record FieldDecl(string Name, TypeNode Type, Expr? Default, Span Span) : Decl(Span), INamedDecl
{
    /// <summary>The first bit of a field of a <c>bits</c> type, <c>at 3</c>, or of <c>at 1..=3</c>.</summary>
    public Expr? BitLow { get; init; }

    /// <summary>The last bit of <c>at 1..=3</c>.</summary>
    public Expr? BitHigh { get; init; }

    public required Span NameSpan { get; init; }

    /// <summary>The parser read this from a line it had refused: no missing field is reported for it.</summary>
    public bool Recovered { get; init; }

    /// <summary>Since 2.1; the sema admits only <c>@Deprecated</c> on a member.</summary>
    public AttributeNode[] Attributes { get; init; } = [];

    /// <summary>Declared <c>var name: T</c>: the field may be written,
    /// through a root that may be written. Without the word a field is fixed once its value is
    /// built — for a struct and for a class alike.</summary>
    public bool IsVar { get; init; }

    /// <summary><c>pub x: int</c>, <c>private var y: int</c>: a field
    /// follows the rule of every member. A variant's fields have none of their own.</summary>
    public VisibilityWord Visibility { get; init; }
}

// --- type declarations ---
public sealed record StructDecl(VisibilityWord Visibility, string Name, GenericParam[] Generics, TypeNode[] Interfaces, Decl[] Members, Span Span) : Decl(Span), INamedDecl
{
    /// <summary>The extern block of a <c>type Name;</c>: a C struct of which only the name is
    /// known. It has no members, and it stands only behind a pointer.</summary>
    public ExternBlock? OpaqueIn { get; init; }

    /// <summary>A <c>union</c>: its fields share one storage, laid out as C's union.</summary>
    public bool IsUnion { get; init; }

    /// <summary>The integer a <c>bits Name: uint32 { … }</c> is stored in; its fields are ranges of
    /// that integer's bits.</summary>
    public TypeNode? Backing { get; init; }

    /// <summary>Whether the one interface after <c>::</c> stood in brackets, <c>:: [I]</c> — the
    /// formatter writes what was written, and a node built rather than parsed has them. Several are
    /// joined by <c>&amp;</c>.</summary>
    public bool InterfacesBracketed { get; init; } = true;

    public bool IsPublic => Visibility == VisibilityWord.Pub;

    /// <summary><c>:: [Walker by legs]</c>: the field each entry of
    /// <c>Interfaces</c> delegates to, by index, <c>null</c> where the entry is conformed in the
    /// ordinary way — and <c>null</c> as a whole when no entry delegates.</summary>
    public string?[]? Delegates { get; init; }

    public required Span NameSpan { get; init; }

    public AttributeNode[] Attributes { get; init; } = [];
}

public sealed record ClassDecl(VisibilityWord Visibility, string Name, GenericParam[] Generics, TypeNode[] Interfaces, Decl[] Members, Span Span) : Decl(Span), INamedDecl
{
    /// <summary>Whether the one interface after <c>::</c> stood in brackets, <c>:: [I]</c> — the
    /// formatter writes what was written, and a node built rather than parsed has them. Several are
    /// joined by <c>&amp;</c>.</summary>
    public bool InterfacesBracketed { get; init; } = true;

    public bool IsPublic => Visibility == VisibilityWord.Pub;

    /// <summary><c>:: [Walker by legs]</c>: the field each entry of
    /// <c>Interfaces</c> delegates to, by index, <c>null</c> where the entry is conformed in the
    /// ordinary way — and <c>null</c> as a whole when no entry delegates.</summary>
    public string?[]? Delegates { get; init; }

    public required Span NameSpan { get; init; }

    public AttributeNode[] Attributes { get; init; } = [];
}

public sealed record EnumDecl(VisibilityWord Visibility, string Name, GenericParam[] Generics, TypeNode[] Interfaces, EnumVariant[] Variants, FunctionDecl[] Methods, Span Span) : Decl(Span), INamedDecl
{
    /// <summary>The body's <c>comptime assert</c>s.</summary>
    public ComptimeAssertDecl[] Asserts { get; init; } = [];

    /// <summary>Whether the one interface after <c>::</c> stood in brackets, <c>:: [I]</c> — the
    /// formatter writes what was written, and a node built rather than parsed has them. Several are
    /// joined by <c>&amp;</c>.</summary>
    public bool InterfacesBracketed { get; init; } = true;

    public bool IsPublic => Visibility == VisibilityWord.Pub;

    public required Span NameSpan { get; init; }

    /// <summary>The associated types the enum binds for its conformances.</summary>
    public AssociatedTypeDecl[] Types { get; init; } = [];

    /// <summary>The enum's constants, <c>static let all: Level[] = [Level.Low, Level.High];</c>:
    /// behind the ';' that ends the variants, among
    /// the methods.</summary>
    public StaticBindingDecl[] Statics { get; init; } = [];

    public AttributeNode[] Attributes { get; init; } = [];
}

public sealed record EnumVariant(string Name, TypeNode[]? TupleFields, FieldDecl[]? StructFields, Span Span) : Node(Span), INamedDecl // both null means a unit variant
{
    public required Span NameSpan { get; init; }

    /// <summary>Its attributes: every declaration carries them.</summary>
    public AttributeNode[] Attributes { get; init; } = [];

    /// <summary>The integer written after <c>=</c>, <c>Read = 4</c>: the value C holds for a unit
    /// variant of an enum with <c>@Layout</c>.</summary>
    public Expr? Value { get; init; }
}

public sealed record InterfaceDecl(VisibilityWord Visibility, string Name, GenericParam[] Generics, TypeNode[] Interfaces, FunctionDecl[] Members, Span Span) : Decl(Span), INamedDecl
{
    /// <summary>Whether the one interface after <c>::</c> stood in brackets, <c>:: [I]</c> — the
    /// formatter writes what was written, and a node built rather than parsed has them. Several are
    /// joined by <c>&amp;</c>.</summary>
    public bool InterfacesBracketed { get; init; } = true;

    public bool IsPublic => Visibility == VisibilityWord.Pub;

    public required Span NameSpan { get; init; }

    /// <summary>The associated types the interface declares, <c>type Item;</c>.</summary>
    public AssociatedTypeDecl[] Types { get; init; } = [];

    /// <summary><c>sealed interface Shape</c>: every conformer stands in the declaring
    /// module, and a match of type patterns over it is exhaustive without <c>_</c>.</summary>
    public bool IsSealed { get; init; }

    /// <summary>The constants it declares, <c>static let zero: Self;</c>:
    /// every conformer answers them with a <c>static let</c> of its own.</summary>
    public StaticBindingDecl[] Statics { get; init; } = [];

    /// <summary>Its attributes: every declaration carries them.</summary>
    public AttributeNode[] Attributes { get; init; } = [];
}

public sealed record ExtendDecl(VisibilityWord Visibility, TypeNode Target, TypeNode[] Interfaces, FunctionDecl[] Methods, Span Span) : Decl(Span)
{
    /// <summary>Whether the one interface after <c>::</c> stood in brackets, <c>:: [I]</c> — the
    /// formatter writes what was written, and a node built rather than parsed has them. Several are
    /// joined by <c>&amp;</c>.</summary>
    public bool InterfacesBracketed { get; init; } = true;

    public bool IsPublic => Visibility == VisibilityWord.Pub;

    /// <summary>The associated types a conformance block binds, <c>type Item = int;</c>.</summary>
    public AssociatedTypeDecl[] Types { get; init; } = [];

    /// <summary><c>extend&lt;T :: [Display]&gt; List&lt;T&gt; { … }</c>: the block's own type
    /// parameters, bound by the receiver at every use.</summary>
    public GenericParam[] Generics { get; init; } = [];

    /// <summary>The constants the block adds to its type, <c>static let answer: int = 42;</c> — or
    /// answers for its interfaces (05 §6, §7).</summary>
    public StaticBindingDecl[] Statics { get; init; } = [];

    /// <summary>Its attributes: every declaration carries them.</summary>
    public AttributeNode[] Attributes { get; init; } = [];
}

/// <summary>
/// An associated type: in an interface <c>type Item;</c> declares one,
/// <c>type Item = Self;</c> with a default; in a struct, class, enum or conformance block
/// <c>type Item = int;</c> binds it for that conformer. <see cref="Type"/> is the default or
/// the binding, <c>null</c> for a bare declaration.
/// </summary>
public sealed record AssociatedTypeDecl(string Name, TypeNode? Type, Span Span) : Decl(Span), INamedDecl
{
    /// <summary>Whether the one bound after <c>::</c> stood in brackets; the formatter writes what
    /// was written, and a node built rather than parsed has them. Several are joined by
    /// <c>&amp;</c>.</summary>
    public bool BoundsBracketed { get; init; } = true;

    public required Span NameSpan { get; init; }

    /// <summary>What every answer conforms to, in an interface's declaration —
    /// <c>type Iter :: [Iterator];</c> —, as a type parameter's constraints are written.</summary>
    public TypeNode[] Bounds { get; init; } = [];

    /// <summary>Its attributes: every declaration carries them.</summary>
    public AttributeNode[] Attributes { get; init; } = [];
}

// --- global bindings and type aliases ---
/// <inheritdoc cref="StaticBindingDecl"/>
public sealed record GlobalBindingDecl(VisibilityWord Visibility, BindingStmt Binding, Span Span) : Decl(Span), INamedDecl // 'let' or 'var'
{
    public bool IsPublic => Visibility == VisibilityWord.Pub;

    public string Name => Binding.Name;

    public Span NameSpan => Binding.NameSpan;

    /// <summary>Its attributes: every declaration carries them.</summary>
    public AttributeNode[] Attributes { get; init; } = [];
}

public sealed record TypeAliasDecl(VisibilityWord Visibility, bool IsOpaque, string Name, TypeNode Aliased, Span Span) : Decl(Span), INamedDecl
{
    public bool IsPublic => Visibility == VisibilityWord.Pub;

    public required Span NameSpan { get; init; }

    /// <summary>The parameters of a generic alias, <c>type Pair&lt;T&gt; = (T, T)</c>.</summary>
    public GenericParam[] Generics { get; init; } = [];

    /// <summary>Its attributes: every declaration carries them.</summary>
    public AttributeNode[] Attributes { get; init; } = [];
}

public sealed record ErrorDecl(Span Span) : Decl(Span); // recovery placeholder
