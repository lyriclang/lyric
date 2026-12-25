using Lyric.AST;
using Lyric.Core;

namespace Lyric.Resolver;

/// <summary>
/// A side table binding AST reference nodes to their resolved symbols without touching the
/// immutable AST.
/// type names (<see cref="NamedType"/> to symbol).
/// </summary>
public sealed class BindingResult
{
    private readonly BindingResult? _parent;
    private readonly Dictionary<Node, Symbol> _bindings = new(ReferenceEqualityComparer.Instance);

    /// <summary>Every name the resolver bound, with what it is bound to.</summary>
    internal IEnumerable<KeyValuePair<Node, Symbol>> AllBindings => _bindings;

    public BindingResult(BindingResult? parent = null) => _parent = parent;

    public void Bind(Node node, Symbol symbol) => _bindings[node] = symbol;

    /// <summary>Takes the nodes of a tree that was replaced out of the table (in this compilation's own; a cached parent's are not touched).</summary>
    internal void Unbind(IEnumerable<Node> nodes)
    {
        foreach (var node in nodes) _bindings.Remove(node);
    }

    public Symbol? Resolve(Node node) =>
        _bindings.TryGetValue(node, out var s) ? s : _parent?.Resolve(node);

    /// <summary>Bindings introduced in this compilation alone (excluding any cached parent).</summary>
    public IEnumerable<KeyValuePair<Node, Symbol>> Own => _bindings;

    /// <summary>
    /// Every bound node with its symbol.
    ///
    /// <para>The table answers "what does this node mean". Turning it round — "which nodes mean this
    /// symbol" — has no answer without walking it, and a second table built alongside would be a
    /// second truth about one relation. A consumer that needs the reverse direction builds it from
    /// here.</para>
    /// </summary>
    public IEnumerable<KeyValuePair<Node, Symbol>> All =>
        _parent is null ? _bindings : _bindings.Concat(_parent.All);

    public int Count => _bindings.Count + (_parent?.Count ?? 0);

    private readonly List<(FileId File, Symbol Symbol)> _qualifiers = [];

    /// <summary>
    /// An import a QUALIFIED TYPE PATH stepped through: the <c>look</c> of <c>look.Eye</c>.
    ///
    /// <para>It needs a place of its own because it has no node. A qualified expression is a
    /// <see cref="MemberExpr"/> over an <see cref="IdentifierExpr"/>, so its qualifier is a node
    /// and lands in the table above; a <see cref="NamedType"/> carries its path as strings, so
    /// the segments before the name are mentioned in the source and present nowhere else. The
    /// file is what the recording needs — a use marks an import in the file that writes it.</para>
    /// </summary>
    public void MarkQualifier(FileId file, Symbol symbol) => _qualifiers.Add((file, symbol));

    /// <summary>Every import stepped through by a qualified type path, with the file it was
    /// written in.</summary>
    public IEnumerable<(FileId File, Symbol Symbol)> Qualifiers =>
        _parent is null ? _qualifiers : _qualifiers.Concat(_parent.Qualifiers);

    /// <summary>Qualifiers recorded in this compilation alone.</summary>
    public IEnumerable<(FileId File, Symbol Symbol)> OwnQualifiers => _qualifiers;

    private readonly List<(FileId File, TypeNode Node, ModuleSymbol? Module)> _synthesizedInterfaces = [];

    /// <summary>Records an interface type node stripped from a type declaration during conformance
    /// synthesis so editor tooling (hover, go-to-definition) still reaches its bound symbol.</summary>
    public void RecordSynthesizedInterface(FileId file, TypeNode node, ModuleSymbol? module = null) =>
        _synthesizedInterfaces.Add((file, node, module));

    /// <summary>Takes back what was recorded for <paramref name="module"/>, and what the nodes were bound to: the module is declared again and records its own anew.</summary>
    internal void ForgetSynthesizedInterfacesOf(ModuleSymbol module)
    {
        void Forget(TypeNode node)
        {
            _bindings.Remove(node);
            if (node is NamedType n) foreach (var a in n.TypeArguments) Forget(a);
        }
        for (var i = _synthesizedInterfaces.Count - 1; i >= 0; i--)
            if (ReferenceEquals(_synthesizedInterfaces[i].Module, module)) { Forget(_synthesizedInterfaces[i].Node); _synthesizedInterfaces.RemoveAt(i); }
    }

    /// <summary>Says of the nodes recorded in <paramref name="file"/> that the nodes of <paramref name="now"/> stand in their place.</summary>
    internal void Retarget(FileId file, IReadOnlyDictionary<Node, Node> now)
    {
        for (var i = 0; i < _synthesizedInterfaces.Count; i++)
            if (_synthesizedInterfaces[i].File == file && now.TryGetValue(_synthesizedInterfaces[i].Node, out var node) && node is TypeNode t)
                _synthesizedInterfaces[i] = (file, t, _synthesizedInterfaces[i].Module);
    }

    /// <summary>All synthesized conformance type nodes written in <paramref name="file"/>.</summary>
    public IEnumerable<TypeNode> SynthesizedInterfacesIn(FileId file)
    {
        foreach (var (f, node, _) in _synthesizedInterfaces)
            if (f == file) yield return node;
        if (_parent is not null)
            foreach (var node in _parent.SynthesizedInterfacesIn(file))
                yield return node;
    }
}
