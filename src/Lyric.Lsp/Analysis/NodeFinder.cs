using Lyric.AST;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Resolver;

namespace Lyric.Lsp.Analysis;

/// <summary>
/// The node under a cursor, and everything above it.
///
/// <para>A PATH rather than a single node, because the innermost node is often not the one that
/// knows the answer. The member name in <c>a.b</c> is no node of its own — it is a string on the
/// <see cref="MemberExpr"/> — and a name inside a type is a <see cref="NamedType"/> whose symbol
/// hangs on itself. Handing out only the innermost node would force every caller to search
/// downwards again for the parent it actually needs.</para>
///
/// <para>The search descends into the FIRST child that covers the offset, which is why
/// <see cref="AstChildren"/> yields in source order. Spans nest, so at most one child can qualify —
/// except where a parser recovery produced overlapping spans, and there the first is as good an
/// answer as any.</para>
/// </summary>
public static class NodeFinder
{
    /// <summary>
    /// The symbol a declaration node introduced, found by walking the module scopes.
    ///
    /// <para>For the declarations the sema does NOT bind to themselves: a function, a type and a
    /// field are in no forward table, because nothing refers to them by pointing at their
    /// declaration. The module's own symbol tables are the only place that relation exists.</para>
    /// </summary>
    public static Symbol? DeclaredSymbol(SemanticModel model, Node declaration)
    {
        foreach (var module in model.Compilation.Modules)
            if (InScope(module.Members, declaration) is { } symbol)
                return symbol;

        // The methods of an extend block stand in no scope of a module or a type: the block holds them.
        if (declaration is FunctionDecl)
            foreach (var block in model.Compilation.Extensions.Blocks)
                foreach (var method in block.Methods)
                    if (ReferenceEquals(method.Declaration, declaration))
                        return method;

        return null;
    }

    private static Symbol? InScope(SymbolTable scope, Node declaration)
    {
        foreach (var symbol in scope.Symbols)
        {
            if (ReferenceEquals(symbol.Declaration, declaration)) return symbol;

            // The fields of a struct variant stand in no scope of their own.
            if (symbol is EnumVariantSymbol variant)
                foreach (var field in variant.Fields)
                    if (ReferenceEquals(field.Declaration, declaration)) return field;

            var nested = symbol switch
            {
                TypeSymbol type => type.Members,
                ModuleSymbol module => module.Members,
                _ => null,
            };

            if (nested is not null && InScope(nested, declaration) is { } inner) return inner;
        }

        return null;
    }

    /// <summary>
    /// Is the symbol found at <paramref name="node"/> an answer about the cursor, or about the
    /// declaration the cursor merely stands inside?
    ///
    /// <para>The sema binds a declaration to its OWN symbol for the definite-assignment analysis, so
    /// a walk outwards from an unbound node runs into it: the cursor on <c>Point</c> in
    /// <c>let p = Point { … }</c> reaches the <c>BindingStmt</c> and would answer <c>p</c>. Such a
    /// node counts only when the cursor is on its NAME.</para>
    /// </summary>
    /// <summary>The names of the path an initializer or a variant pattern is written with.</summary>
    internal static Span[] PathSpansOf(Node node) => node switch
    {
        StructInitExpr init => init.PathSpans,
        VariantPattern pattern => pattern.PathSpans,
        ArrayType { LengthName: { } named } => named.PathSpans,
        _ => [],
    };

    /// <summary>
    /// Which name BEFORE the last one of an initializer's or a variant pattern's path the offset
    /// stands on, or -1. <c>Shape.Rect { … }</c> is bound to the variant, and only its last name is
    /// the variant's: the ones before qualify, and each answers for what it names itself.
    /// </summary>
    internal static int QualifierAt(Node node, int offset)
    {
        var spans = PathSpansOf(node);
        for (var k = 0; k < spans.Length - 1; k++)
            if (spans[k].File.IsValid && offset >= spans[k].Start && offset <= spans[k].End)
                return k;
        return -1;
    }

    /// <summary>
    /// <see cref="QualifierAt(Node, int)"/>, and for a field pattern written through a type alias
    /// (<c>Q { x }</c> of <c>type Q = P</c>) the name itself: the pattern is bound to the struct,
    /// and the name in it is the alias's.
    /// </summary>
    internal static int QualifierAt(SemanticModel model, Node node, int offset)
    {
        if (QualifierAt(node, offset) is >= 0 and var qualifier) return qualifier;
        var spans = PathSpansOf(node);
        return WrittenThroughAlias(model, node) && spans.Length > 0 && spans[^1].File.IsValid
            && offset >= spans[^1].Start && offset <= spans[^1].End
            ? spans.Length - 1
            : -1;
    }

    /// <summary>Whether a field pattern's own name is a type alias's: the pattern is bound to the
    /// struct or class the alias stands for, and says nothing of the name it is written with.</summary>
    internal static bool WrittenThroughAlias(SemanticModel model, Node node) =>
        node is VariantPattern pattern && model.Types.PatternAlias(pattern) is not null
        && (model.Types.RefOf(pattern) ?? model.Binding.Resolve(pattern)) is TypeSymbol;

    /// <summary>The symbol a qualifier names: the enum of the variant, for the name just before the
    /// variant's. A module name before that has no symbol here, and answers nothing.</summary>
    internal static Symbol? QualifierSymbol(SemanticModel model, Node node, int index)
    {
        var spans = PathSpansOf(node);
        // Written through a type alias, the name is the alias's and no other symbol's.
        if (node is VariantPattern pattern && model.Types.PatternAlias(pattern) is { } alias
            && index == (WrittenThroughAlias(model, node) ? spans.Length - 1 : spans.Length - 2))
            return alias;
        if (index != spans.Length - 2) return null;
        if ((model.Types.RefOf(node) ?? model.Binding.Resolve(node)) is GlobalSymbol constant)
            return TypeOfConstant(model, constant);
        return (model.Types.RefOf(node) ?? model.Binding.Resolve(node)) is EnumVariantSymbol variant
            ? EnumOf(model, variant)
            : null;
    }

    /// <summary>The type a constant is a member of, or <c>null</c> for one of a module.</summary>
    private static TypeSymbol? TypeOfConstant(SemanticModel model, GlobalSymbol constant)
    {
        foreach (var module in model.Compilation.Modules)
            foreach (var symbol in module.Members.Symbols)
                if (symbol is TypeSymbol type && ReferenceEquals(type.Members.LookupLocal(constant.Name), constant))
                    return type;
        return null;
    }

    /// <summary>The enum that declares a variant.</summary>
    internal static TypeSymbol? EnumOf(SemanticModel model, EnumVariantSymbol variant)
    {
        foreach (var module in model.Compilation.Modules)
            foreach (var symbol in module.Members.Symbols)
                if (symbol is TypeSymbol { Kind: TypeSymbolKind.Enum } type
                    && ReferenceEquals(type.Members.LookupLocal(variant.Name), variant))
                    return type;
        return null;
    }

    public static bool Answers(Node node, Symbol symbol, FileId file, int offset)
    {
        if (!ReferenceEquals(symbol.Declaration, node)) return true;

        var name = node is INamedDecl named ? named.NameSpan : node.Span;
        return name.File == file && offset >= name.Start && offset <= name.End;
    }

    /// <summary>
    /// The binding a name of an import clause introduces, where the offset stands on one — <c>x</c>
    /// in <c>import a.b { x }</c> —, and the span of that name.
    ///
    /// <para>The clause's names are strings beside their spans, no nodes, and the binding they
    /// declare is in no forward table: nothing points at an import. The importing module's own
    /// scope holds it, where the rename and the semantic tokens find it too.</para>
    /// </summary>
    /// <param name="path">What <see cref="PathAt"/> found, the module first.</param>
    public static ImportBindingSymbol? ImportedAt(
        SemanticModel model, IReadOnlyList<Node> path, FileId file, int offset, out Span name)
    {
        name = default;
        if (path is not [var root, ..]) return null;
        ImportDecl? import = null;
        ImportSelective? selective = null;
        for (var i = 1; i < path.Count; i++)
        {
            if (path[i] is ImportDecl d) import = d;
            else if (path[i] is ImportSelective s) { selective = s; break; }
        }
        if (import is null || selective is null) return null;
        var module = model.Compilation.Modules.FirstOrDefault(m => ReferenceEquals(model.Compilation.AstOf(m), root));
        if (module is null) return null;

        if (path[^1] is ImportLeaf leaf)
        {
            var span = On(leaf.NameSpan, file, offset) ? leaf.NameSpan
                : leaf.AliasSpan.File.IsValid && On(leaf.AliasSpan, file, offset) ? leaf.AliasSpan
                : default;
            if (!span.File.IsValid) return null;

            var prefix = ResolvePrefix(model, module, import, path);
            var boundName = leaf.BoundName(prefix);
            var binding = LookupImportBinding(model, module, import, boundName);
            if (binding is null) return null;

            name = span;
            return binding;
        }

        for (var i = 0; i < selective.Names.Length && i < selective.NameSpans.Length; i++)
        {
            var span = selective.NameSpans[i];
            if (span.File != file || offset < span.Start || offset > span.End) continue;

            var binding = LookupImportBinding(model, module, import, selective.BoundName(i));
            if (binding is null) return null;

            name = span;
            return binding;
        }

        return null;
    }

    private static ImportBindingSymbol? LookupImportBinding(
        SemanticModel model, ModuleSymbol module, ImportDecl import, string boundName)
    {
        if (module.Members.LookupLocal(boundName) is ImportBindingSymbol top && ReferenceEquals(top.Declaration, import))
            return top;
        return model.Types.LocalImportBindings(import).FirstOrDefault(b => b.Name == boundName);
    }

    /// <summary>
    /// The module a name of an import's path stands for, where the offset stands on one: in
    /// <c>import a.b.c { x }</c> the name <c>b</c> stands for <c>a.b</c>, and the alias of
    /// <c>import a.b as m</c> for <c>a.b</c> itself. The module's full name, and the span of the
    /// name; <c>null</c> elsewhere. Whether such a module exists is the caller's question: a name
    /// may stand for a package or a directory that holds modules and is none.
    ///
    /// <para>The path's names are strings without spans, so they are found in the text, in order,
    /// after the keyword: what lies between them is dots and blanks.</para>
    /// </summary>
    /// <param name="path">What <see cref="PathAt"/> found, the module first.</param>
    public static string? ImportPathAt(
        SemanticModel model, IReadOnlyList<Node> path, FileId file, int offset, out Span name)
    {
        name = default;
        var module = path.Count > 0
            ? model.Compilation.Modules.FirstOrDefault(m => ReferenceEquals(model.Compilation.AstOf(m), path[0]))
            : null;
        if (path is [.., ImportDecl owner, ImportAlias alias])
        {
            var aliasName = new Span(alias.Span.File, alias.Span.End - alias.Alias.Length, alias.Span.End);
            if (!On(aliasName, file, offset)) return null;
            name = aliasName;
            var resolved = module is not null && model.Compilation.TryResolveImportPath(module, owner.Path, out var p)
                ? p : owner.Path;
            return string.Join('.', resolved);
        }

        ImportDecl? import = null;
        for (var i = path.Count - 1; i >= 0; i--)
        {
            if (path[i] is ImportDecl decl) { import = decl; break; }
        }
        if (import is null) return null;

        var basePath = module is not null && model.Compilation.TryResolveImportPath(module, import.Path, out var bp)
            ? bp : import.Path;
        var text = model.Compilation.Sources.GetText(import.Span.File);

        if (path[^1] is ImportSubgroup sub && offset < sub.BraceSpan.Start)
        {
            var parentPrefix = ResolvePrefix(model, module, import, path, excludeLast: true);
            return MatchSegments(text, sub.Span.Start, sub.BraceSpan.Start, sub.Path, parentPrefix, file, offset, out name);
        }

        if (path[^1] is ImportLeaf leaf && leaf.Path.Length > 1 && offset < leaf.NameSpan.Start)
        {
            var parentPrefix = ResolvePrefix(model, module, import, path, excludeLast: true);
            return MatchSegments(text, leaf.Span.Start, leaf.NameSpan.Start, leaf.Path[..^1], parentPrefix, file, offset, out name);
        }

        var end = import.Clause?.Span.Start ?? import.Span.End;
        var at = text.IndexOf("import", import.Span.Start, StringComparison.Ordinal);
        if (at < 0) return null;
        at += "import".Length;
        for (var k = 0; k < import.Path.Length; k++)
        {
            var found = text.IndexOf(import.Path[k], at, StringComparison.Ordinal);
            if (found < 0 || found + import.Path[k].Length > end) return null;
            var segment = new Span(import.Span.File, found, found + import.Path[k].Length);
            if (On(segment, file, offset))
            {
                name = segment;
                return string.Join('.', basePath[..(k + 1)]);
            }
            at = segment.End;
        }
        return null;
    }

    private static string[] ResolvePrefix(
        SemanticModel model, ModuleSymbol? module, ImportDecl import, IReadOnlyList<Node> path, bool excludeLast = false)
    {
        var prefix = module is not null && model.Compilation.TryResolveImportPath(module, import.Path, out var p)
            ? p : import.Path;
        var list = new List<string>(prefix);
        var limit = excludeLast ? path.Count - 1 : path.Count;
        for (var i = 0; i < limit; i++)
            if (path[i] is ImportSubgroup sub)
                list.AddRange(sub.Path);
        return list.ToArray();
    }

    private static string? MatchSegments(
        string text, int start, int end, string[] segments, string[] parentPrefix, FileId file, int offset, out Span name)
    {
        name = default;
        var at = start;
        for (var k = 0; k < segments.Length; k++)
        {
            var found = text.IndexOf(segments[k], at, StringComparison.Ordinal);
            if (found < 0 || found + segments[k].Length > end) return null;
            var segment = new Span(file, found, found + segments[k].Length);
            if (On(segment, file, offset))
            {
                name = segment;
                return string.Join('.', [.. parentPrefix, .. segments[..(k + 1)]]);
            }
            at = segment.End;
        }
        return null;
    }

    /// <summary>The module of the compilation with this full name, or <c>null</c>.</summary>
    public static ModuleSymbol? ModuleNamed(SemanticModel model, string fullName) =>
        model.Compilation.Modules.FirstOrDefault(m => m.FullName == fullName);

    private static bool On(Span span, FileId file, int offset) =>
        span.File == file && offset >= span.Start && offset <= span.End;

    /// <summary>
    /// The chain from the module down to the innermost node covering <paramref name="offset"/>,
    /// outermost first. Empty when the offset lies outside the module.
    /// </summary>
    public static IReadOnlyList<Node> PathAt(Node root, FileId file, int offset)
    {
        if (!Covers(root, file, offset)) return [];

        var path = new List<Node> { root };
        var current = root;

        while (true)
        {
            Node? next = null;
            foreach (var child in AstChildren.Of(current))
            {
                if (!Covers(child, file, offset)) continue;
                next = child;
                break;
            }

            if (next is null) return path;
            path.Add(next);
            current = next;
        }
    }

    /// <summary>Returns the node path through a conformance interface stripped by synthesis when
    /// <paramref name="offset"/> lands on it inside <paramref name="file"/>.</summary>
    public static IReadOnlyList<Node>? SynthesizedConformancePathAt(
        SemanticModel model, FileId file, int offset)
    {
        foreach (var node in model.Binding.SynthesizedInterfacesIn(file))
        {
            if (Covers(node, file, offset))
                return PathAt(node, file, offset);
        }
        return null;
    }

    /// <summary>The innermost node covering the offset, or <c>null</c>.</summary>
    public static Node? At(Node root, FileId file, int offset)
    {
        var path = PathAt(root, file, offset);
        return path.Count == 0 ? null : path[^1];
    }

    /// <summary>
    /// Does this node's span contain the offset?
    ///
    /// <para>The END is included, unlike <see cref="Span.Contains"/>. A cursor sits BETWEEN
    /// characters, and the position just after an identifier is the one an editor reports when the
    /// caret is at its right edge — hovering the last character of a name would otherwise find the
    /// enclosing statement.</para>
    /// </summary>
    private static bool Covers(Node node, FileId file, int offset) =>
        node.Span.File == file && offset >= node.Span.Start && offset <= node.Span.End;
}
