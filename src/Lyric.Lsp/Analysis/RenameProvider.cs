using Lyric.AST;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Resolver;

namespace Lyric.Lsp.Analysis;

/// <summary>What the editor selects before asking for the new name.</summary>
public sealed record RenameRange(Span Span, string Placeholder);

/// <summary>
/// Renaming a symbol: every place its name stands in the text, or the reason there is none.
///
/// <para>The edit set is the reference sites of ONE compilation, which is why this arrived after
/// the workspace: a rename over a buffer-scoped compilation silently misses the files that import
/// the buffer, and a rename that misses a site does not fail — it corrupts. Outside a project the
/// same danger remains in miniature, so there a rename is allowed only while every edit stays in
/// the requesting file.</para>
///
/// <para>Deliberately NOT built: collision checking. Whether the new name already means something
/// in some scope is exactly what the compiler decides, and it decides it milliseconds after the
/// edit lands, with the diagnostics pointing at the collision. A second scope simulation here
/// would be the second answer to the same question — the thing this project does not do.</para>
///
/// <para>Every refusal carries its reason. A rename that silently does nothing reads as a broken
/// editor; one that says "declared outside this package" reads as a rule.</para>
/// </summary>
public static class RenameProvider
{
    /// <summary>
    /// The range an editor should select, or the reason it must not offer a rename here.
    ///
    /// <para>The same gate the rename itself runs — anything else lets the user type a new name
    /// first and refuses after, which is the worse of the two moments to say no.</para>
    /// </summary>
    public static (RenameRange? Range, string? Refusal) Prepare(
        SemanticModel model, Module root, FileId file, int offset, bool projectWide)
    {
        var (edits, range, refusal) = Collect(model, root, file, offset, null, projectWide);
        return edits is null ? (null, refusal) : (range, null);
    }

    /// <summary>
    /// Every place to write over, with the text to write there, or the reason there is none. The
    /// declaration's name is always among them — a rename that leaves the declaration is a
    /// different feature.
    ///
    /// <para>Most sites take the new name. A few are part of a longer written form and take what
    /// keeps that form meaning what it meant: the shorthand <c>Point { x }</c> is written out, so
    /// that the field and the local it reads can be renamed apart.</para>
    /// </summary>
    public static (IReadOnlyList<ReferenceSite>? Edits, string? Refusal) Rename(
        SemanticModel model, Module root, FileId file, int offset, string newName, bool projectWide)
    {
        if (!IsIdentifier(newName))
            return (null, $"'{newName}' is not a legal identifier");

        var (edits, _, refusal) = Collect(model, root, file, offset, newName, projectWide);
        return (edits?.Select(site => site with { Text = site.Text ?? newName }).ToList(), refusal);
    }

    private static (IReadOnlyList<ReferenceSite>? Edits, RenameRange? Range, string? Refusal)
        Collect(SemanticModel model, Module root, FileId file, int offset, string? newName, bool projectWide)
    {
        if (ReferenceProvider.SymbolNodeAt(model, root, file, offset) is not { } found)
            return Refuse("there is nothing to rename here");

        var (symbol, node) = found;

        if (symbol is ModuleSymbol)
            return Refuse("a module is named by its file; rename the file");
        if (symbol.Declaration is not { } declaration)
            return Refuse($"'{symbol.Name}' is built into the language");
        if (!declaration.Span.File.IsValid)
            return Refuse($"'{symbol.Name}' has no source text to edit");

        var declaringModule = ModuleOf(model, declaration.Span.File);
        if (declaringModule is null || model.Compilation.IsNative(declaringModule))
            return Refuse($"'{symbol.Name}' is declared outside this package");

        if (declaration is not INamedDecl named)
            return Refuse($"renaming this form of declaration is not supported");

        var edits = new List<ReferenceSite> { new(named.NameSpan.File, named.NameSpan) };

        var sources = model.Compilation.Sources;

        // The value of a shorthand initializer, 'x' in 'Point { x }', stands at the very span of the
        // field's name. Both nodes are in the tables, one bound to the field and one to the local,
        // and a rename starts from exactly one of the two symbols: which one it is decides what
        // the written form becomes.
        var shorthandValues = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        foreach (var (use, _) in model.Types.AllReferences.Concat(model.Binding.All))
            if (use is StructInitField { IsShorthand: true } shorthand)
                shorthandValues.Add(shorthand.Value);

        var visited = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        foreach (var (use, bound) in model.Types.AllReferences.Concat(model.Binding.All))
        {
            // A field named in a pattern, 'Point { x }' or 'Point { x = 0 }', is no use the tables
            // carry: the pattern names the field and binds a local, and only the local is recorded.
            // Leaving it would leave a pattern naming a field that is gone.
            if (symbol is FieldSymbol && use is VariantPattern { StructFields: { } patternFields }
                && bound is TypeSymbol patterned)
            {
                foreach (var patternField in patternFields)
                    if (ReferenceEquals(patterned.Members.LookupLocal(patternField.Name), symbol))
                        return Refuse(
                            $"the field '{symbol.Name}' is named in a pattern at {Where(sources, patternField.Span)}; "
                            + "renaming a field that a pattern reads is not supported");
            }

            if (!ReferenceEquals(ReferenceProvider.Target(bound), symbol)) continue;
            if (ReferenceEquals(symbol.Declaration, use)) continue;
            if (!visited.Add(use)) continue;

            // Code the compiler wrote — a synthesized Debug or Equatable — is made from the
            // declaration again; it has no file to edit.
            if (model.Compilation.IsSynthesized(use.Span.File)) continue;

            var span = NameSpans.Of(use);
            if (span is null)
            {
                // Invalid recorded spans mark what the compiler synthesized — an operator use, a
                // built-in signature. The name stands in no text there, so there is nothing to
                // edit and nothing goes missing.
                if (use is MemberExpr or NamedType) continue;

                // An unknown form is different: the name IS in the text and this code cannot say
                // where. An edit set with a hole corrupts the program, so the whole rename is
                // refused — loudly, so the missing form gets built rather than worked around.
                return Refuse($"a use of '{symbol.Name}' has no recorded name position");
            }

            // The text standing there is the name a use is written with. Through an alias it is
            // the alias — 'g' in 'import m { f as g }' — and that is no use of the name being
            // renamed, whatever the tables say.
            if (!sources.Slice(span.Value).SequenceEqual(symbol.Name.AsSpan()))
            {
                if (bound is ImportBindingSymbol alias && alias.Name != symbol.Name) continue;
            }

            string? text = null;
            if (newName is not null)
            {
                if (use is StructInitField { IsShorthand: true })
                    text = $"{newName} = {symbol.Name}";
                else if (shorthandValues.Contains(use))
                    text = $"{symbol.Name} = {newName}";
            }

            edits.Add(new ReferenceSite(span.Value.File, span.Value, text));
        }

        // The import clauses. 'import util { value }' declares a binding rather than using the
        // target, so no table above carries it — but the NAME stands in the text and must follow
        // the rename, or every importer breaks.
        foreach (var module in model.Compilation.Modules)
        {
            foreach (var sym in module.Members.Symbols)
            {
                if (sym is not ImportBindingSymbol binding) continue;
                if (!ReferenceEquals(ReferenceProvider.Target(binding), symbol)) continue;
                if (binding.Declaration is not ImportDecl { Clause: ImportSelective selective } import) continue;

                var basePath = model.Compilation.TryResolveImportPath(module, import.Path, out var bp) ? bp : import.Path;
                FindLeafSpan(basePath, selective.EffectiveItems(), binding.Name, symbol.Name, edits);
            }
        }
        foreach (var binding in model.Types.AllLocalImportBindings)
        {
            if (!ReferenceEquals(ReferenceProvider.Target(binding), symbol)) continue;
            if (binding.Declaration is not ImportDecl { Clause: ImportSelective selective } import) continue;
            var owner = binding.Home;
            var basePath = owner is not null && model.Compilation.TryResolveImportPath(owner, import.Path, out var bp) ? bp : import.Path;
            FindLeafSpan(basePath, selective.EffectiveItems(), binding.Name, symbol.Name, edits);
        }

        static void FindLeafSpan(string[] prefix, IReadOnlyList<ImportNode> items, string boundName, string targetName, List<ReferenceSite> edits)
        {
            foreach (var item in items)
            {
                switch (item)
                {
                    case ImportSubgroup sub:
                        FindLeafSpan([.. prefix, .. sub.Path], sub.Items, boundName, targetName, edits);
                        break;
                    case ImportLeaf leaf when !leaf.IsSelf:
                        if (leaf.BoundName(prefix) == boundName && leaf.Path[^1] == targetName && leaf.NameSpan.File.IsValid)
                            edits.Add(new ReferenceSite(leaf.NameSpan.File, leaf.NameSpan));
                        break;
                }
            }
        }

        // A node can contribute the same span through both tables, and the declaration search can
        // meet a site again; the answer is a set of PLACES.
        var deduplicated = edits
            .DistinctBy(site => (site.File, site.Span.Start, site.Span.End))
            .ToList();

        // Whatever the tables said, an edit is written over TEXT: where that text is not the old
        // name, the edit would corrupt the program. Better no rename than a wrong one.
        foreach (var site in deduplicated)
            if (!sources.Slice(site.Span).SequenceEqual(symbol.Name.AsSpan()))
                return Refuse(
                    $"the text at {Where(sources, site.Span)} is '{sources.Slice(site.Span).ToString()}', "
                    + $"not '{symbol.Name}'; a rename would write over it");

        // Outside a package the compilation is rooted at one buffer, and files this compilation
        // cannot see may import the edited one. Within one file nothing outside can break.
        if (!projectWide)
        {
            foreach (var site in deduplicated)
                if (site.File != file)
                    return Refuse(
                        "the file is not part of a package; a rename that would touch other files "
                        + "needs a lyric.toml");
        }

        var range = new RenameRange(NameSpans.Of(node) ?? node.Span, symbol.Name);
        return (deduplicated, range, null);

        static (IReadOnlyList<ReferenceSite>?, RenameRange?, string?) Refuse(string why) =>
            (null, null, why);
    }

    private static string Where(Core.SourceManager sources, Span span) =>
        $"{Path.GetFileName(sources.GetPath(span.File))}:{sources.LocateStart(span).Line}";

    /// <summary>The module a file of this compilation was parsed into.</summary>
    private static ModuleSymbol? ModuleOf(SemanticModel model, FileId file)
    {
        foreach (var module in model.Compilation.Modules)
            if (model.Compilation.AstOf(module).Span.File == file)
                return module;

        return null;
    }

    /// <summary>
    /// Whether the text is exactly one identifier, asked of THE lexer rather than of a second
    /// rule: a keyword lexes as its own token and an exotic character breaks the token apart, so
    /// "one identifier token covering everything" is precisely the property a rename needs.
    /// </summary>
    private static bool IsIdentifier(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;

        var sources = new Core.SourceManager();
        var diagnostics = new Core.DiagnosticEngine(sources);
        var lexer = new Lexer(sources, sources.AddVirtual("rename", text), diagnostics);

        var token = lexer.Next();
        return token.TokenKind == Lexing.TokenKind.Identifier
            && token.Span.Start == 0
            && token.Span.End == text.Length
            && lexer.Next().TokenKind == Lexing.TokenKind.Eof
            && !diagnostics.HasErrors;
    }
}
