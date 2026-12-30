using Lyric.AST;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Ir.Lowering;

/// <summary>
/// The MONOMORPHIZED INSTANCES of generic functions.
///
/// <para>One <see cref="IrFunction"/> per concrete type argument tuple: <c>id&lt;int&gt;</c> and
/// <c>id&lt;string&gt;</c> are two functions, not one with a type parameter. The IR therefore stays
/// FULLY MONOMORPHIC — the verifier and the C emitter learn nothing about generics, they
/// only see more functions.</para>
///
/// <para>MONOMORPHIC RATHER THAN GENERIC AT RUNTIME. C# reifies generics and needs a JIT that produces
/// code per instantiation; Java erases them and pays with boxing at every boundary. Both assume the
/// runtime knows types, and a Lyric value carries no type tag. Rust and C++ do the same for the same
/// reason.</para>
///
/// <para>The price is code duplication per instantiation. It is visible and bounded: one instance per
/// type tuple actually used, not per possible one.</para>
/// </summary>
internal sealed partial class InstanceTable
{
    /// <summary>A requested instance that has not been lowered yet.</summary>
    private readonly record struct Pending(
        FunctionDecl Decl, string Name, FunctionId Id, TypeSymbol? Receiver,
        IReadOnlyDictionary<GenericParamSymbol, LyrType> Substitution,
        GenericInstance? Owner = null, LyrType? ReceiverType = null)
    {
        /// <summary>The instance whose body asked for this one, -1 for a body that is no instance.</summary>
        public int Parent { get; init; } = -1;

        /// <summary>How many instances stand between this one and a body that is no instance.</summary>
        public int Depth { get; init; }

        /// <summary>The call that asked for it.</summary>
        public Core.Span Asked { get; init; }
    }

    private readonly List<Pending> _pending = new();

    /// <summary>
    /// How many instances one module may produce before the lowering gives up.
    ///
    /// <para><see cref="MaxDepth"/> ends a runaway that is one long chain. A runaway that branches —
    /// every instance asking for two more — stays shallow for a long time, and only a count ends it
    /// before the memory is full. The count says nothing about whether a program ends: it lies far
    /// above what a finite program asks for (a large one with thousands of tests asks for some tens
    /// of thousands), and an instance costs the compiler about 2 KB and more with a larger body, so
    /// the branching runaway is told at about 1 GB.</para>
    /// </summary>
    public const int DefaultMaxInstances = 500_000;

    private readonly int _maxInstances;

    /// <summary>How deep one chain of instances may nest — an instance's body asking for the next —
    /// before the lowering calls it a runaway, as Rust's <c>recursion_limit</c>. <c>grow&lt;T&gt;</c>
    /// calling <c>grow&lt;W&lt;T&gt;&gt;</c> reaches it after 128 instances; under the cap on the
    /// count it ran for hours, every name longer than the one before.</summary>
    private const int MaxDepth = 128;

    /// <summary>The instance whose body is being lowered, -1 outside one.</summary>
    private int _current = -1;

    /// <summary>What has already been requested, so two calls of <c>id(7)</c> get the same instance
    /// rather than producing two identical functions.</summary>
    private readonly Dictionary<string, (FunctionId Id, FunctionDecl Decl)> _byKey = new(StringComparer.Ordinal);

    /// <summary>
    /// The instance already requested under <paramref name="name"/> — of THIS declaration.
    ///
    /// <para>The name is the key, and a key that two declarations share hands the second one the
    /// first one's function: <c>Small.make&lt;int&gt;</c>, <c>Tiny.make&lt;int&gt;</c> and a free
    /// <c>make&lt;int&gt;</c> were one name, and in the library <c>spawn&lt;int, never&gt;</c> and
    /// <c>Thread.spawn&lt;int, never&gt;</c> — a thread that ran as a task, or the reverse, by
    /// the order of two lines, without a word from anyone. The names say more now
    /// (<see cref="Suffix"/>, the lowerer's base names); what they may still fail to say is a
    /// compiler error here, with both declarations in it, rather than a call.</para>
    /// </summary>
    private bool Known(string name, FunctionDecl decl, out FunctionId id)
    {
        if (!_byKey.TryGetValue(name, out var existing)) { id = default; return false; }
        if (!ReferenceEquals(existing.Decl, decl))
            throw new Core.InternalCompilationException(
                $"lowering: two declarations share the instance name '{name}' — '{existing.Decl.Name}' at "
                + $"{existing.Decl.Span} and '{decl.Name}' at {decl.Span}; the name is the instance's key, and "
                + "the second would be called as the first");
        id = existing.Id;
        return true;
    }

    /// <summary>The functions that share a declaration's name where it stands — in its module,
    /// or in its type's body together with the type's blocks, which are one scope (08 §1.2) —,
    /// in declaration order.</summary>
    private Dictionary<Node, List<FunctionDecl>>? _sameName;

    /// <summary>
    /// What tells one of several functions of a name apart in an instance's name: its count,
    /// <c>of/1&lt;int&gt;</c> beside <c>of/2&lt;int&gt;</c> — the suffix a function that
    /// is no instance carries (<see cref="NameMangling.OverloadSuffix"/>). Empty for a name
    /// declared once, which is nearly every name.
    /// </summary>
    private string Suffix(FunctionDecl decl)
    {
        _sameName ??= BuildOverloadIndex(_compilation);
        if (!_sameName.TryGetValue(decl, out var group) || group.Count < 2) return "";
        var mine = NameMangling.OverloadSuffix(decl.Parameters, 0);
        var ordinal = 0;
        foreach (var other in group)
        {
            if (ReferenceEquals(other, decl)) break;
            if (NameMangling.OverloadSuffix(other.Parameters, 0) == mine) ordinal++;
        }
        return NameMangling.OverloadSuffix(decl.Parameters, ordinal);
    }

    private static Dictionary<Node, List<FunctionDecl>> BuildOverloadIndex(Compilation? compilation)
    {
        var index = new Dictionary<Node, List<FunctionDecl>>(ReferenceEqualityComparer.Instance);
        if (compilation is null) return index;

        // A scope is a symbol — the module, or the type a body and its blocks belong to — and a
        // symbol is its own identity.
        var groups = new Dictionary<(object Scope, string Name), List<FunctionDecl>>();
        void Add(object scope, FunctionDecl function)
        {
            if (!groups.TryGetValue((scope, function.Name), out var group))
                groups[(scope, function.Name)] = group = new List<FunctionDecl>();
            if (!group.Any(known => ReferenceEquals(known, function))) group.Add(function);
            index[function] = group;
        }

        foreach (var module in compilation.Modules)
            foreach (var decl in compilation.AstOf(module).Declarations)
            {
                if (decl is FunctionDecl free) { Add(module, free); continue; }
                (string? name, IEnumerable<FunctionDecl>? members) = decl switch
                {
                    StructDecl s => (s.Name, s.Members.OfType<FunctionDecl>()),
                    ClassDecl c => (c.Name, c.Members.OfType<FunctionDecl>()),
                    EnumDecl e => (e.Name, e.Methods.OfType<FunctionDecl>()),
                    InterfaceDecl i => (i.Name, i.Members.OfType<FunctionDecl>()),
                    _ => (null, null),
                };
                if (name is null || members is null || module.Members.LookupLocal(name) is not TypeSymbol type) continue;
                foreach (var member in members) Add(type, member);
            }

        foreach (var block in compilation.Extensions.Blocks)
            foreach (var method in block.Decl.Methods)
                Add(block.Target ?? (object)block, method);

        return index;
    }

    /// <summary>
    /// The module a generic declaration stands in, so its instances carry the module path the rest
    /// of the IR carries (<see cref="NameMangling.ForFunction"/>).
    ///
    /// <para>The name IS the key here, so an UNQUALIFIED one is not a cosmetic matter: two modules
    /// declaring <c>fn twice&lt;T&gt;</c> both ask for <c>twice&lt;int&gt;</c>, the second request
    /// finds the first one's id, and the call lands in the other module's body. The verifier cannot
    /// see it, because the table deduplicated before any function was built.</para>
    ///
    /// <para>Built once from the compilation — the same walk pass 1 makes — and indexed by the AST
    /// node, which is the one identity a symbol, an instance definition and a declaration all
    /// agree on.</para>
    /// </summary>
    private Dictionary<Node, string>? _declaringModules;

    private string Qualify(Node? declaration, string name)
    {
        if (declaration is null) return name;
        _declaringModules ??= BuildModuleIndex(_compilation);
        return _declaringModules.TryGetValue(declaration, out var module) ? $"{module}.{name}" : name;
    }

    /// <summary>Every declaration that can carry generics, with the module it stands in: the
    /// top-level ones, and the members of a type, because a generic type's method is requested
    /// through the type's declaration.</summary>
    private static Dictionary<Node, string> BuildModuleIndex(Compilation? compilation)
    {
        var index = new Dictionary<Node, string>(ReferenceEqualityComparer.Instance);
        if (compilation is null) return index;

        foreach (var module in compilation.Modules)
            foreach (var decl in compilation.AstOf(module).Declarations)
            {
                index[decl] = module.FullName;
                IEnumerable<Decl>? members = decl switch
                {
                    StructDecl s => s.Members,
                    ClassDecl c => c.Members,
                    EnumDecl e => e.Methods,
                    InterfaceDecl i => i.Members,
                    ExtendDecl x => x.Methods,
                    _ => null,
                };
                if (members is null) continue;
                foreach (var member in members) index[member] = module.FullName;
            }

        // The synthesized blocks stand in no module's AST: parsed apart and declared in the
        // type's module. Without them, 'Point.hash<FixedHasher>' of two modules was one name.
        foreach (var block in compilation.Extensions.Blocks)
        {
            index.TryAdd(block.Decl, block.Module.FullName);
            foreach (var method in block.Decl.Methods) index.TryAdd(method, block.Module.FullName);
        }

        return index;
    }

    /// <summary>How far the lowering has come. The table is drained SEVERAL times — an instance can
    /// request a lambda, a lambda an instance — and without this mark everything would arise anew on
    /// every pass.</summary>
    private int _lowered;

    private readonly FunctionIds _ids;
    private readonly Compilation? _compilation;

    /// <param name="maxInstances">The count at which the lowering gives up; a test sets a lower one.</param>
    public InstanceTable(FunctionIds ids, Compilation? compilation = null, int maxInstances = DefaultMaxInstances)
    {
        _ids = ids;
        _compilation = compilation;
        _maxInstances = maxInstances;
    }

    public bool IsEmpty => _pending.Count == 0;

    /// <summary>A type as an instance's name writes it: by the type, not by its name alone.</summary>
    private string NameOf(LyrType type) => InstanceNames.Of(type, _compilation);

    /// <summary>
    /// Requests an instance and returns its id: a new one the first time, the same one afterwards.
    ///
    /// <para>The id is settled immediately although the body is not lowered yet. That is what makes
    /// recursion possible: <c>fn depth&lt;T&gt;(n: int): int { return depth&lt;T&gt;(n - 1); }</c>
    /// requests itself and finds its own id already there.</para>
    /// </summary>
    /// <param name="owner">The generic instance the method belongs to, when it has one:
    /// <c>Iterator&lt;int&gt;.map&lt;string&gt;</c> takes its <c>T</c> from the interface instance
    /// and its <c>U</c> from the call, and needs BOTH bound to lower a body that mentions each.
    /// </param>
    /// <param name="receiverType">The receiver as a type where no symbol names it — a builtin's
    /// value for a generic method of a block on it: 'this' is that value.</param>
    public FunctionId Request(FunctionSymbol symbol, FunctionDecl decl, string baseName,
        TypeSymbol? receiver, IReadOnlyList<LyrType> typeArguments, TypeTable typeTable,
        Core.Span span, GenericInstance? owner = null, LyrType? receiverType = null)
    {
        if (symbol.Generics.Length != typeArguments.Count)
            throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
                $"call to '{baseName}' supplies {typeArguments.Count} type argument(s), "
                + $"but it declares {symbol.Generics.Length}", span);

        // Before the name is built: the name of a type that doubles with every instance is what
        // never ended.
        Bound(symbol.Name, span, typeArguments, owner?.Arguments, receiverType is null ? null : [receiverType]);

        // The name IS the key: it carries the module path, the type arguments and, for a method, the
        // owning instance, is therefore unique, and a human can read off a disassembly which instance
        // is in front of them.
        var name = owner is { } owning
            ? Qualify(owning.Definition.Declaration,
                  $"{owning.Definition.Name}<{string.Join(", ", owning.Arguments.Select(NameOf))}>")
              + $".{symbol.Name}{Suffix(decl)}<{string.Join(", ", typeArguments.Select(NameOf))}>"
            : Qualify(decl, baseName + Suffix(decl))
              + $"<{string.Join(", ", typeArguments.Select(NameOf))}>";
        if (Known(name, decl, out var existing)) return existing;

        // A type parameter still open means the inference did not get through at the call site, and then
        // there is no instance that could be built.
        for (var i = 0; i < typeArguments.Count; i++)
            if (typeArguments[i] is TypeParamType or Sema.ErrorType)
                throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
                    $"call to '{baseName}': type argument {i} is not concrete "
                    + $"('{TypeFacts.Display(typeArguments[i])}')", span);

        var substitution = new Dictionary<GenericParamSymbol, LyrType>(
            ReferenceEqualityComparer.Instance);

        // The OWNER's parameters first, so a body may mention both: in 'Iterator<int>.map<string>'
        // the T comes from the instance and the U from the call. A method's own parameter wins a
        // name collision, which is the scoping the source has.
        if (owner is { } instance)
        {
            for (var i = 0; i < instance.Definition.Generics.Length && i < instance.Arguments.Length; i++)
                substitution[instance.Definition.Generics[i]] = instance.Arguments[i];
            // An interface's member for a value of the interface: 'Self' is the interface.
            if (instance.Definition.SelfParam is { } self) substitution[self] = instance;
        }
        // The same for a non-generic interface, which has no owner instance: a helper or a generic
        // member reached through its value.
        if (receiver is { Kind: TypeSymbolKind.Interface, SelfParam: { } ownSelf } && !substitution.ContainsKey(ownSelf))
            substitution[ownSelf] = new NamedRef(receiver);

        for (var i = 0; i < symbol.Generics.Length; i++)
            substitution[symbol.Generics[i]] = typeArguments[i];

        Guard(name, span);

        var id = _ids.Next();
        _byKey[name] = (id, decl);
        Add(new Pending(decl, name, id, receiver, substitution, owner, receiverType), span);
        if (IsFfi(symbol, "alloc") && typeArguments is [var allocated]) CheckInCMemory("alloc", allocated, span);
        return id;
    }

    /// <summary>Refuses a request whose types have grown past what an instance is made for
    /// (<see cref="TypeGrowth"/>).</summary>
    private void Bound(string name, Core.Span span, params IEnumerable<LyrType>?[] types)
    {
        foreach (var group in types)
            if (group is not null && TypeGrowth.Exceeded(group))
                throw TypeGrowth.Refusal(name, Chain(), span);
    }

    /// <summary>The instances whose bodies led to the one being lowered, the first first; empty
    /// outside an instance.</summary>
    public List<string> Chain()
    {
        var chain = new List<string>();
        for (var at = _current; at >= 0; at = _pending[at].Parent) chain.Add(_pending[at].Name);
        chain.Reverse();
        return chain;
    }

    /// <summary>Stops a monomorphization that does not terminate, and names the instance it was
    /// asked for when it gave up — that name is the shape of the recursion.</summary>
    private void Guard(string name, Core.Span span)
    {
        if (_current >= 0 && _pending[_current].Depth + 1 > MaxDepth)
        {
            var chain = Chain();
            chain.Add(name);
            var shown = chain.Count <= 5
                ? chain.Select(Shorten)
                : [.. chain.Take(3).Select(Shorten), $"… {chain.Count - 4} more …", Shorten(chain[^1])];
            throw new UnsupportedConstructException(LoweringDiagnostics.Unending,
                $"the instantiation does not end: a chain of {MaxDepth} instances, each body asking for the next — "
                + string.Join(" → ", shown),
                span,
                "a function that calls itself with a type built from its own asks for a new instance at every "
                + "level — give the recursion a type that stays the same");
        }
        if (_pending.Count < _maxInstances) return;

        throw new UnsupportedConstructException(LoweringDiagnostics.Unending,
            $"the program asks for more than {_maxInstances} instances of its generic functions: either the "
            + $"instantiation does not end, or the program is too large for one build — the last asked for is '{Shorten(name)}'",
            span,
            "it does not end where every instance asks for one with a type built from its own — give the recursion "
            + "a type that stays the same, or write the method as a free function; a program that is finite and "
            + "this large has to be split into several");
    }

    /// <summary>An instance's name as a chain shows it: without the modules, as the source names it,
    /// and of a long one the start and the end.</summary>
    internal static string Shorten(string name)
    {
        var bare = ModulePrefix().Replace(name, "");
        return bare.Length <= 60 ? bare : $"{bare[..36]}…{bare[^20..]}";
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<![\w>\]])(?:[a-z_][A-Za-z0-9_]*\.)+")]
    private static partial System.Text.RegularExpressions.Regex ModulePrefix();

    /// <summary>What the instances may not do, found while they were asked for.</summary>
    public List<UnsupportedConstructException> Refused { get; } = new();

    /// <summary>What an instance moves through C's memory that C itself does not hold, each with
    /// what is said where its value holds a reference — asked once every type has its fields.</summary>
    public List<(LyrType Moved, Core.Span Span, UnsupportedConstructException Refusal)> ThroughCMemory { get; } = new();

    private bool IsFfi(FunctionSymbol symbol, string name) =>
        ReferenceEquals(_compilation?.FindModule(["std", "ffi"])?.Members.LookupLocal(name), symbol);

    private bool IsFfiPtrMember(FunctionSymbol method, string name) =>
        _compilation is { } compilation
        && ((bool[])[true, false]).Any(writes =>
            PointerTypes.Definition(compilation, writes)?.Members.LookupLocal(name) is { } member
            && ReferenceEquals(member, method));

    /// <summary>
    /// An operation that moves a value into or out of C's memory, at the instance: inside a generic
    /// body the checker saw a type parameter and could not ask. The collector does not look into C's
    /// memory, so an object a value stored there refers to is freed under the program
    /// (<c>LYR-SEM0099</c>); a value that refers to none is the program's own to keep there, whatever
    /// C makes of it. Said at the call that asked for the outermost instance, which is where the type
    /// was chosen.
    /// </summary>
    public void CheckInCMemory(string operation, LyrType moved, Core.Span span)
    {
        if (_compilation is null || TypeChecker.MentionsTypeParam(moved)
            || TypeChecker.CMemoryFault(_compilation, moved) is null) return;
        var at = span;
        var asked = "";
        if (_current >= 0)
        {
            var outer = _current;
            while (_pending[outer].Parent >= 0) outer = _pending[outer].Parent;
            at = _pending[outer].Asked;
            asked = $"'{Shorten(_pending[outer].Name)}' is asked for here, and ";
        }
        ThroughCMemory.Add((moved, span, new UnsupportedConstructException("LYR-SEM0099",
            $"{asked}'{operation}' moves a '{TypeFacts.Display(moved)}' through raw memory, and its value holds a "
            + "reference: the collector does not look there, and frees what it refers to", at)));
    }

    /// <summary>What asked for the instance being lowered: the outermost call, and the instances
    /// from there to this one.</summary>
    public (Core.Span? At, IReadOnlyList<string> Chain) Requirement()
    {
        if (_current < 0) return (null, []);
        var chain = new List<string>();
        var outer = _current;
        for (var at = _current; at >= 0; at = _pending[at].Parent)
        {
            chain.Add(_pending[at].Name);
            outer = at;
        }
        chain.Reverse();
        return (_pending[outer].Asked, chain.Select(Shorten).ToList());
    }

    private readonly HashSet<string> _assertedTypes = new(StringComparer.Ordinal);

    /// <summary>An instance of a type whose body asserts: its conditions are lowered as a body of
    /// their own, under the instance's arguments, so that they are asked whether or not a method of
    /// the type is called.</summary>
    public void RequireTypeAsserts(TypeSymbol symbol, IReadOnlyList<LyrType> arguments, Core.Span span)
    {
        var asserts = symbol.Declaration switch
        {
            StructDecl s => s.Members.OfType<ComptimeAssertDecl>().ToArray(),
            ClassDecl c => c.Members.OfType<ComptimeAssertDecl>().ToArray(),
            EnumDecl e => e.Asserts,
            _ => [],
        };
        if (asserts.Length == 0 || arguments.Count != symbol.Generics.Length) return;
        var name = InstanceNames.Of(new GenericInstance(symbol, arguments.ToArray()), _compilation!);
        if (!_assertedTypes.Add(name)) return;

        var substitution = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < symbol.Generics.Length; i++) substitution[symbol.Generics[i]] = arguments[i];
        var body = new Block(asserts.Select(a => (Stmt)a.Assert).ToArray(), asserts[0].Span);
        var decl = new FunctionDecl(Visibility: VisibilityWord.Pub, IsMut: false, IsStatic: false, Name: name,
            Generics: [], Parameters: [], ReturnType: null, Throws: null, Body: body, Span: asserts[0].Span)
            { NameSpan = asserts[0].Span };
        Add(new Pending(decl, name, _ids.Next(), null, substitution), span);
    }

    /// <summary>The size of a C type without content, asked inside a generic body where the
    /// checker saw a type parameter (<c>LYR-SEM0099</c>).</summary>
    public void CheckHasSize(LyrType type, Core.Span span)
    {
        if (!TypeChecker.IsOpaque(type)) return;
        var at = span;
        if (_current >= 0)
        {
            var outer = _current;
            while (_pending[outer].Parent >= 0) outer = _pending[outer].Parent;
            at = _pending[outer].Asked;
        }
        Refused.Add(new UnsupportedConstructException("LYR-SEM0099",
            $"'{TypeFacts.Display(type)}' is a C type without content, and it has no size", at));
    }

    /// <summary>
    /// A generic body asked for with a C type without content may hand pointers to it around and
    /// nothing else: a value of it — read through a pointer, kept in a local, an optional, an array
    /// or a field — has no bytes to be made of (<c>LYR-SEM0099</c>). Said at the call that asked
    /// for the outermost instance, which is where the type was chosen.
    /// </summary>
    private void CheckHoldsNoValueWithoutContent(Pending p, IrFunction function, TypeTable typeTable)
    {
        foreach (var argument in p.Substitution.Values)
        {
            if (!TypeChecker.IsOpaque(argument)) continue;
            if (typeTable.Lower(argument, p.Asked) is not IrStructType { Type: var opaque }) continue;
            var seen = new HashSet<TypeId>();
            bool Holds(IrType type) => type switch
            {
                IrStructType s => s.Type == opaque || Within(s.Type),
                IrRefType r => Within(r.Type),
                IrEnumType e => Within(e.Type),
                IrOptionalType o => Holds(o.Inner),
                IrArrayType a => Holds(a.Element),
                IrSliceType v => Holds(v.Element),
                IrInlineArrayType i => Holds(i.Element),
                IrFunctionType f => f.Parameters.Any(Holds) || Holds(f.Return),
                IrCoroutineType c => Holds(c.Yield) || Holds(c.Result),
                IrPlaceType place => Holds(place.Value),
                _ => false,
            };
            bool Within(TypeId id) => seen.Add(id)
                && (typeTable.Defs[id.Value].FieldTypes.Any(Holds) || typeTable.Defs[id.Value].Variants.Any(Within));

            if (!Holds(function.ReturnType) && !function.Locals.Any(l => Holds(l.Type))
                && !function.Temps.Any(t => Holds(t.Type))) continue;
            var outer = _current;
            while (_pending[outer].Parent >= 0) outer = _pending[outer].Parent;
            var at = _pending[outer].Asked;
            if (!Refused.Any(r => r.Span.Equals(at)))
                Refused.Add(new UnsupportedConstructException("LYR-SEM0099",
                    $"'{TypeFacts.Display(argument)}' is a C type without content: nothing holds a value of it, "
                    + $"and '{Shorten(p.Name)}' does — only a pointer to it goes into this function", at));
        }
    }

    /// <summary>A request, chained to the instance whose body asks for it.</summary>
    private void Add(Pending request, Core.Span asked) =>
        _pending.Add(request with
        {
            Parent = _current,
            Depth = _current >= 0 ? _pending[_current].Depth + 1 : 0,
            Asked = asked,
        });

    /// <summary>
    /// A member of a generic <c>extend</c> block for one receiver: the block's
    /// parameters as the receiver bound them, 'this' the receiver's instance. Keyed by the
    /// receiver, as a method of a generic type is.
    /// </summary>
    public FunctionId RequestExtension(FunctionSymbol method, FunctionDecl decl, ExtensionBlock block,
        Dictionary<GenericParamSymbol, LyrType> substitution, LyrType receiver, Core.Span span,
        IReadOnlyList<LyrType>? typeArguments = null)
    {
        Bound(method.Name, span, typeArguments, substitution.Values, [receiver]);

        // A generic method's own arguments name its instance too: 'mapped<int>' and 'mapped<string>'
        // on one receiver are two functions.
        var own = typeArguments is { Count: > 0 } ? $"<{string.Join(", ", typeArguments.Select(NameOf))}>" : "";
        var name = Qualify(decl, $"<extend>.{NameOf(receiver)}.{method.Name}{Suffix(decl)}{own}");
        if (Known(name, decl, out var existing)) return existing;
        Guard(name, span);
        var id = _ids.Next();
        _byKey[name] = (id, decl);
        // 'this' is the receiver: the instance for a named target, the shape itself for a
        // built-in constructor, where no symbol stands — and whatever a blanket block
        // is reached on, an instance included, which no target symbol names.
        Add(new Pending(decl, name, id, method.IsStatic ? null : block.Target,
            substitution, receiver as GenericInstance,
            method.IsStatic || (receiver is GenericInstance && block.Target is not null) ? null : receiver), span);
        return id;
    }

    /// <summary>
    /// An interface's default for one conformer: 'Self' the conformer, 'this' its value,
    /// the call direct — one instance per default and conformer, as for a block's member. A
    /// generic interface's defaults bind the interface's type parameters alongside 'Self', and
    /// a generic default's own arguments stand beside both: one instance per interface
    /// arguments, conformer and argument list.
    /// </summary>
    public FunctionId RequestDefault(FunctionSymbol method, FunctionDecl decl, TypeSymbol iface,
        LyrType conformer, Core.Span span, IReadOnlyList<LyrType>? typeArguments = null,
        IReadOnlyList<LyrType>? ifaceArguments = null)
    {
        var own = typeArguments ?? [];
        var ifaceArgs = ifaceArguments ?? [];
        if (iface.Generics.Length != ifaceArgs.Count)
            throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
                $"call to '{iface.Name}.{method.Name}' supplies {ifaceArgs.Count} interface type argument(s), "
                + $"but '{iface.Name}' declares {iface.Generics.Length}", span);
        if (method.Generics.Length != own.Count)
            throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
                $"call to '{iface.Name}.{method.Name}' supplies {own.Count} type argument(s), "
                + $"but it declares {method.Generics.Length}", span);
        Bound(method.Name, span, own, ifaceArgs, [conformer]);
        var ifaceWritten = ifaceArgs.Count > 0 ? $"<{string.Join(", ", ifaceArgs.Select(NameOf))}>" : "";
        var written = own.Count > 0 ? $"<{string.Join(", ", own.Select(NameOf))}>" : "";
        var name = Qualify(decl, $"<default>.{iface.Name}{ifaceWritten}.{NameOf(conformer)}.{method.Name}{written}");
        if (Known(name, decl, out var existing)) return existing;
        for (var i = 0; i < ifaceArgs.Count; i++)
            if (ifaceArgs[i] is TypeParamType or Sema.ErrorType)
                throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
                    $"call to '{iface.Name}.{method.Name}': interface type argument {i} is not concrete "
                    + $"('{TypeFacts.Display(ifaceArgs[i])}')", span);
        for (var i = 0; i < own.Count; i++)
            if (own[i] is TypeParamType or Sema.ErrorType)
                throw new UnsupportedConstructException(LoweringDiagnostics.Untranslatable,
                    $"call to '{iface.Name}.{method.Name}': type argument {i} is not concrete "
                    + $"('{TypeFacts.Display(own[i])}')", span);
        Guard(name, span);
        var substitution = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        if (iface.SelfParam is { } self) substitution[self] = conformer;
        for (var i = 0; i < ifaceArgs.Count; i++) substitution[iface.Generics[i]] = ifaceArgs[i];
        for (var i = 0; i < own.Count; i++) substitution[method.Generics[i]] = own[i];
        var id = _ids.Next();
        _byKey[name] = (id, decl);
        Add(new Pending(decl, name, id, null, substitution, null, conformer), span);
        return id;
    }

    /// <summary>
    /// Requests a METHOD OF A TYPE INSTANCE: <c>Box&lt;int&gt;.get</c>.
    ///
    /// <para>The substitution comes from the type rather than from the call — <c>get()</c> has no type
    /// parameters of its own, its <c>T</c> is that of <c>Box</c>. Hence a separate request rather than
    /// the same one as for generic functions.</para>
    /// </summary>
    public FunctionId RequestMethod(FunctionSymbol method, FunctionDecl decl,
        GenericInstance owner, Core.Span span)
    {
        Bound(method.Name, span, owner.Arguments);
        var ownerName = Qualify(owner.Definition.Declaration,
            $"{owner.Definition.Name}<{string.Join(", ", owner.Arguments.Select(NameOf))}>");
        var name = $"{ownerName}.{method.Name}{Suffix(decl)}";
        if (Known(name, decl, out var existing)) return existing;

        var substitution = new Dictionary<GenericParamSymbol, LyrType>(
            ReferenceEqualityComparer.Instance);
        for (var i = 0; i < owner.Definition.Generics.Length && i < owner.Arguments.Length; i++)
            substitution[owner.Definition.Generics[i]] = owner.Arguments[i];
        // An interface's member for a value of the interface: 'Self' is the interface.
        if (owner.Definition.SelfParam is { } self) substitution[self] = owner;

        Guard(name, span);

        var id = _ids.Next();
        _byKey[name] = (id, decl);
        // A STATIC method gets no 'this'. 'Owner' stays set all the same: its 'T' is that of the type,
        // even when no receiver brings it along.
        Add(new Pending(decl, name, id, method.IsStatic ? null : owner.Definition,
            substitution, owner), span);
        foreach (var operation in (string[])["read", "write"])
            if (IsFfiPtrMember(method, operation) && owner.Arguments is [var pointee])
                CheckInCMemory($"Ptr.{operation}", pointee, span);
        return id;
    }

    /// <summary>
    /// Lowers all requested instances AS A WORKLIST, because an instance can request further ones while
    /// being lowered: <c>id&lt;T&gt;</c> calls <c>wrap&lt;T&gt;</c>, and only here is it settled which
    /// <c>T</c> was meant.
    /// </summary>
    public List<(FunctionId Id, IrFunction Function)> LowerAll(TypeResult types,
        IReadOnlyDictionary<FunctionSymbol, FunctionId> functions, ImportTable imports,
        TypeTable typeTable, GlobalTable globals, LambdaTable lambdas)
    {
        var lowered = new List<(FunctionId, IrFunction)>();

        for (; _lowered < _pending.Count; _lowered++)
        {
            _current = _lowered;
            var p = _pending[_lowered];
            // A default set in place for its conformer: that body, checked as
            // the conformer's — a generic conformer's parameters bound by the instance.
            if (p.ReceiverType is { } conformer && TypeFacts.SymbolOf(conformer) is { } holder
                && types.ExpansionOf(p.Decl, holder) is { } expansion)
            {
                var bound = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
                foreach (var (parameter, argument) in p.Substitution) bound[parameter] = argument;
                if (conformer is GenericInstance instance)
                    for (var i = 0; i < instance.Definition.Generics.Length && i < instance.Arguments.Length; i++)
                        bound[instance.Definition.Generics[i]] = instance.Arguments[i];
                // The family's block is 'extend<T :: [I]> P<T>': the expansion
                // was checked over the BLOCK's parameters, which the instance's arguments bind too.
                if (conformer is GenericInstance bound2 && types.ExpansionSelfOf(p.Decl, holder) is GenericInstance { Arguments: var over })
                    for (var i = 0; i < over.Length && i < bound2.Arguments.Length; i++)
                        if (over[i] is TypeParamType { Param: var blockParam } && !bound.ContainsKey(blockParam))
                            bound[blockParam] = bound2.Arguments[i];
                p = p with { Decl = expansion, Substitution = bound };
            }
            // A generic coroutine is two functions per instance, as a written one is: the
            // factory under the instance's name, the body behind it in the instance's terms.
            if (ModuleLowerer.CoroutineReturn(p.Decl) is not null)
            {
                var split = CoroutineFactory.Split(FunctionLowerer.ForCoroutineBody(p.Decl, $"{p.Name}.<body>",
                    p.Receiver, types, functions, imports, typeTable, p.Substitution, globals, lambdas, this,
                    p.Owner, receiverType: p.ReceiverType), p.Name, p.Id, _ids, p.Decl.Span).ToArray();
                foreach (var (_, part) in split) CheckHoldsNoValueWithoutContent(p, part, typeTable);
                lowered.AddRange(split);
                continue;
            }
            var function = new FunctionLowerer(p.Decl, p.Name, types, functions, imports, typeTable,
                p.Substitution, globals, lambdas, this, p.Receiver, p.Owner, receiverType: p.ReceiverType).Run();
            CheckHoldsNoValueWithoutContent(p, function, typeTable);
            lowered.Add((p.Id, function));
        }
        _current = -1;

        return lowered;
    }
}
