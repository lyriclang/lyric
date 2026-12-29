using Lyric.AST;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Resolver;

namespace Lyric.Lsp.Analysis;

/// <summary>
/// Where a name occurs: the file it stands in and the span of the occurrence. A rename writes
/// <see cref="Text"/> over the span where there is one, and the new name where there is not — a
/// site that is part of a longer written form (the shorthand <c>Point { x }</c>) carries the text
/// that keeps the form meaning what it meant.
/// </summary>
public sealed record ReferenceSite(FileId File, Span Span, string? Text = null);

/// <summary>
/// Every place a symbol is used.
///
/// <para>The compiler's tables answer "what does this node mean"; this asks the reverse, and the
/// reverse has no table. It is built by walking both forward tables once per request — measured at
/// roughly eight hundred and three thousand entries for a program that pulls in eight standard
/// library modules, against seven to sixteen milliseconds for the compile that produced them. A
/// cached index would be state to invalidate in exchange for microseconds.</para>
///
/// <para>BOTH tables, because they answer for different nodes: the resolver binds names in type
/// position, the sema binds expressions. <c>let p: Point</c> stands in one and
/// <c>Point { x = 1 }</c> in the other, and either alone gives a list that is half right.</para>
///
/// <para>The sema's table holds declarations as well as uses — the definite-assignment analysis
/// binds a <c>BindingStmt</c>, a <c>Param</c> and the pattern bindings to the symbol they themselves
/// declare. They are separated by asking the symbol where it was declared, which is the same line
/// the protocol draws with <c>includeDeclaration</c>.</para>
/// </summary>
public static class ReferenceProvider
{
    /// <param name="root">The module AST of the file the cursor is in — see
    /// <see cref="HoverProvider.At"/> for why it is passed. Only the SEARCH for the symbol under
    /// the cursor needs it; the sites come from the whole compilation either way.</param>
    public static IReadOnlyList<ReferenceSite>? At(
        SemanticModel model, Module root, FileId file, int offset, bool includeDeclaration)
    {
        if (SymbolAt(model, root, file, offset) is not { } symbol) return null;

        // Reference equality throughout: symbols are identity objects, and two distinct locals of
        // the same name in different scopes must not collapse into one answer.
        var found = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        var sites = new List<ReferenceSite>();

        foreach (var (node, bound) in model.Types.AllReferences.Concat(model.Binding.All))
        {
            // Through the import binding as well as to the symbol itself. An imported name has TWO
            // symbols — the binding this file introduced and what it stands for — and every use in
            // this file is bound to the FIRST. Comparing against the target alone finds nothing;
            // comparing against the binding alone misses the module the name comes from.
            if (!ReferenceEquals(Target(bound), symbol)) continue;

            // The node that DECLARES the symbol is not a use of it. It is added below, and only
            // when the client asked for it.
            if (ReferenceEquals(symbol.Declaration, node)) continue;

            // A field pattern written through a type alias is bound to the struct, and its name is
            // the alias's: added below with the alias's uses.
            if (NodeFinder.WrittenThroughAlias(model, node)) continue;

            // A node can stand in both tables; the answer is a set of places, not of lookups.
            if (!found.Add(node)) continue;

            // The NAME where the form records it, the whole node where it does not: an occurrence
            // list should underline 'add', not 'p.add' — and a synthesized use (an operator
            // desugar) still counts as a place, shown as the expression that stands for it.
            var span = NameSpans.Of(node) ?? node.Span;

            // A use in code the compiler wrote — a synthesized Debug or Equatable — is no place in
            // a file: its text is made from the declaration again, and an edit there has no file
            // to land in.
            if (span.File.IsValid && !model.Compilation.IsSynthesized(span.File))
                sites.Add(new ReferenceSite(span.File, span));
        }

        // 'Shape.Rect { … }', the pattern 'Box.size' and the length 'T[Box.size]': the type stands in
        // them as a qualifier no table records.
        if (symbol is TypeSymbol { Kind: not TypeSymbolKind.Alias } enumSymbol)
            foreach (var qualifier in Qualifiers(model, enumSymbol))
                sites.Add(new ReferenceSite(qualifier.File, qualifier));

        // 'C.Red' and 'Q { x }' of 'type C = Color; type Q = P': a pattern's own name is the alias's.
        if (symbol is TypeSymbol { Kind: TypeSymbolKind.Alias } aliasSymbol)
            foreach (var written in AliasWrittenNames(model, aliasSymbol))
                sites.Add(new ReferenceSite(written.File, written));

        if (includeDeclaration && symbol.Declaration is { } declaration
            && declaration.Span.File.IsValid
            && !model.Compilation.IsSynthesized(declaration.Span.File))
        {
            // The NAME of the declaration, not its whole extent — the same answer the jump gives,
            // and for the same reason.
            var span = declaration is INamedDecl named ? named.NameSpan : declaration.Span;
            sites.Add(new ReferenceSite(span.File, span));
        }

        return sites;
    }

    /// <summary>
    /// Where an enum's name stands as the qualifier of a variant in an initializer or a pattern —
    /// spelled as <paramref name="writtenAs"/>, the enum's own name unless asked for an alias's.
    /// </summary>
    internal static IEnumerable<Span> Qualifiers(SemanticModel model, TypeSymbol enumSymbol, string? writtenAs = null)
    {
        var seen = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        foreach (var (node, bound) in model.Types.AllReferences.Concat(model.Binding.All))
        {
            var member = bound switch
            {
                EnumVariantSymbol variant when node is StructInitExpr or VariantPattern => (Symbol)variant,
                GlobalSymbol constant when node is VariantPattern or ArrayType => constant,
                _ => null,
            };
            if (member is null || !ReferenceEquals(enumSymbol.Members.LookupLocal(member.Name), member)) continue;
            var spans = NodeFinder.PathSpansOf(node);
            if (spans.Length < 2 || !seen.Add(node)) continue;

            var qualifier = spans[^2];
            if (!qualifier.File.IsValid || model.Compilation.IsSynthesized(qualifier.File)) continue;
            if (model.Compilation.Sources.Slice(qualifier).SequenceEqual((writtenAs ?? enumSymbol.Name).AsSpan()))
                yield return qualifier;
        }
    }

    /// <summary>Where a type alias's name stands in a pattern: the qualifier of a variant, or the name of
    /// a field pattern. The pattern's own symbol is the enum's variant or the struct, so no table
    /// records the alias there.</summary>
    internal static IEnumerable<Span> AliasWrittenNames(SemanticModel model, TypeSymbol alias)
    {
        foreach (var (pattern, written) in model.Types.AllPatternAliases)
        {
            if (!ReferenceEquals(written, alias)) continue;
            var spans = NodeFinder.PathSpansOf(pattern);
            var name = NodeFinder.WrittenThroughAlias(model, pattern) ? spans.Length - 1 : spans.Length - 2;
            if (name < 0 || name >= spans.Length || !spans[name].File.IsValid
                || model.Compilation.IsSynthesized(spans[name].File)) continue;
            yield return spans[name];
        }
    }

    private static Symbol? SymbolAt(SemanticModel model, Module root, FileId file, int offset) =>
        SymbolNodeAt(model, root, file, offset)?.Symbol;

    /// <summary>
    /// The symbol the cursor is on and the node it was found at, whether the cursor stands on a
    /// use or on the declaration itself.
    ///
    /// <para>The forward tables answer for uses and for the declarations the sema binds, which
    /// leaves the ones it does not: a function, a type or a field is never bound to itself. Asking
    /// for the references of a function while standing on its name is the ordinary gesture, so the
    /// module's own symbol tables are the fallback.</para>
    ///
    /// <para>The NODE is handed out with the symbol because the rename needs it: the range an
    /// editor selects before renaming is the name inside that node, not the node.</para>
    /// </summary>
    internal static (Symbol Symbol, Node Node)? SymbolNodeAt(
        SemanticModel model, Module root, FileId file, int offset)
    {
        var path = NodeFinder.PathAt(root, file, offset);

        for (var i = path.Count - 1; i >= 0; i--)
        {
            // A name before the last of 'Shape.Rect { … }' is not the variant's.
            if (NodeFinder.QualifierAt(model, path[i], offset) is >= 0 and var qualifier)
                return NodeFinder.QualifierSymbol(model, path[i], qualifier) is { } named ? (named, path[i]) : null;

            if ((model.Types.RefOf(path[i]) ?? model.Binding.Resolve(path[i])) is { } symbol)
                return NodeFinder.Answers(path[i], symbol, file, offset)
                    ? (Target(symbol), path[i])
                    : null;
        }

        // Standing on a declaration the tables do not carry. Only the name counts: the cursor
        // anywhere inside a twenty-line struct would otherwise mean its name.
        for (var i = path.Count - 1; i >= 0; i--)
            if (path[i] is INamedDecl named && named.NameSpan.File == file
                && offset >= named.NameSpan.Start && offset <= named.NameSpan.End
                && NodeFinder.DeclaredSymbol(model, path[i]) is { } symbol)
                return (symbol, path[i]);

        return null;
    }

    /// <summary>An imported name stands for what it imports, so the references asked for are the
    /// target's. The same redirection the jump and the hover make.</summary>
    internal static Symbol Target(Symbol symbol) =>
        symbol is ImportBindingSymbol import ? Target(import.Target) : symbol;

}
