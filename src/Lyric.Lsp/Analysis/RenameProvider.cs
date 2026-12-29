using Lyric.AST;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Resolver;
using Lyric.Sema;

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
        Collect(SemanticModel model, Module root, FileId file, int offset, string? newName, bool projectWide,
            bool inGroup = false)
    {
        // An alias is a name of its own: renaming it leaves the declaration it imports alone.
        if (AliasAt(model, root, file, offset) is var (aliasBinding, aliasName))
            return CollectAlias(model, root, aliasBinding, aliasName, newName);

        if ((AssociatedAt(model, root, file, offset) ?? PatternFieldAt(model, root, file, offset) ?? ReferenceProvider.SymbolNodeAt(model, root, file, offset)
                ?? ImportLeafAt(model, root, file, offset))
            is not { } found)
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

        // 'retry!(n) { … }' and '@Logged': a macro is called by a name written before the program is
        // expanded, which no table of the expanded program records; a rename would leave every call.
        if (symbol is FunctionSymbol { IsMacro: true })
            return Refuse($"'{symbol.Name}' is a macro: its calls are written before the program is expanded, "
                + "and a rename here would not follow them");

        // A method that stands in a conformance is renamed together with the other side of it.
        if (!inGroup && symbol is FunctionSymbol && declaration is FunctionDecl method)
        {
            var (group, groupRefusal) = MethodGroup(model, method);
            if (groupRefusal is not null) return Refuse(groupRefusal);
            if (group.Count > 1)
                return CollectGroup(model, root, file, offset, newName, projectWide, method, group);
        }

        // A name a pattern binds stands where the pattern's own text does, and the shorthand
        // 'Rect { w }' is a field name and a local at once: renaming the local writes it out.
        Span declaredAt;
        string? declaredText = null;
        switch (declaration)
        {
            case INamedDecl named: declaredAt = named.NameSpan; break;
            case BindingPattern binding: declaredAt = binding.Span; break;
            case FieldPattern { Pattern: null } shorthand:
                declaredAt = shorthand.NameSpan;
                if (newName is not null) declaredText = $"{symbol.Name} = {newName}";
                break;
            default:
                return Refuse($"renaming this form of declaration is not supported");
        }

        var edits = new List<ReferenceSite> { new(declaredAt.File, declaredAt, declaredText) };

        var sources = model.Compilation.Sources;

        // The value of a shorthand initializer, 'x' in 'Point { x }', stands at the very span of the
        // field's name. Both nodes are in the tables, one bound to the field and one to the local,
        // and a rename starts from exactly one of the two symbols: which one it is decides what
        // the written form becomes.
        var shorthandValues = ShorthandValues(model);

        var visited = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        foreach (var (use, bound) in model.Types.AllReferences.Concat(model.Binding.All))
        {
            // A field named in a pattern, 'Point { x }' or 'Point { x = 0 }', is no use the tables
            // carry: the pattern names the field and binds a local, and only the local is recorded.
            // Leaving it would leave a pattern naming a field that is gone.
            if (symbol is FieldSymbol field && use is VariantPattern { StructFields: { } patternFields }
                && !model.Compilation.IsSynthesized(use.Span.File) && OwnsField(bound, field))
            {
                foreach (var patternField in patternFields)
                {
                    if (patternField.Name != symbol.Name) continue;
                    if (!patternField.NameSpan.File.IsValid)
                        return Refuse($"a use of '{symbol.Name}' has no recorded name position");

                    // 'Rect { w }' reads the field and binds the local of that name: the field
                    // is written out, the local keeps its name.
                    edits.Add(new ReferenceSite(patternField.NameSpan.File, patternField.NameSpan,
                        newName is not null && patternField.Pattern is null ? $"{newName} = {symbol.Name}" : null));
                }
            }

            if (!ReferenceEquals(ReferenceProvider.Target(bound), symbol)) continue;
            if (ReferenceEquals(symbol.Declaration, use)) continue;
            if (!visited.Add(use)) continue;

            // A field pattern written through a type alias: the name in it is the alias's.
            if (NodeFinder.WrittenThroughAlias(model, use)) continue;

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

                // Some forms are recorded against the declaration itself and lose the binding
                // they were written through: the literal 'Q { x = 1 }' of 'import m { P as Q }'.
                if (WrittenThroughAlias(model, symbol, span.Value)) continue;
            }

            string? text = null;
            if (newName is not null)
            {
                // The same shorthand in the other alternatives of an or-pattern.
                if (use is FieldPattern { Pattern: null })
                    text = $"{symbol.Name} = {newName}";
                else if (use is StructInitField { IsShorthand: true })
                    text = $"{newName} = {symbol.Name}";
                else if (shorthandValues.Contains(use))
                    text = $"{symbol.Name} = {newName}";
            }

            edits.Add(new ReferenceSite(span.Value.File, span.Value, text));
        }

        // 'Shape.Rect { … }', the pattern 'Box.size' and the length 'T[Box.size]': the type stands
        // in them as a qualifier that no table records. One written through an alias is the alias's
        // and stays.
        if (symbol is TypeSymbol { Kind: not TypeSymbolKind.Alias } renamedEnum)
            foreach (var qualifier in ReferenceProvider.Qualifiers(model, renamedEnum))
                edits.Add(new ReferenceSite(qualifier.File, qualifier));

        // 'C.Red' and 'Q { x }' of 'type C = Color; type Q = P': the type alias's name in a pattern.
        if (symbol is TypeSymbol { Kind: TypeSymbolKind.Alias } renamedAlias)
            foreach (var written in ReferenceProvider.AliasWrittenNames(model, renamedAlias))
                edits.Add(new ReferenceSite(written.File, written));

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

        // '[helper]' in a documentation comment: the name stands in the text, and no table has it.
        AddDocLinks(model, symbol, edits);

        // 'Seq<Item = int>', 'S.Item' and 'type Item = int;' in a type that conforms: the name of an
        // associated type is written in places no table records.
        if (symbol is AssociatedTypeSymbol { Declaration: AssociatedTypeDecl associated })
            AddAssociatedNames(model, associated, symbol.Name, edits);

        // 'connect(host: "h")': the label of a named argument is the parameter's name.
        if (symbol is ParameterSymbol { Declaration: Param parameter}
            && NamedArgumentLabels(model, parameter, symbol.Name, edits) is { } labelRefusal)
            return Refuse(labelRefusal);

        // A node can contribute the same span through both tables, and the declaration search can
        // meet a site again; the answer is a set of PLACES.
        var deduplicated = edits
            .DistinctBy(site => (site.File, site.Span.Start, site.Span.End))
            .ToList();

        // The new name must not already mean something where the old one stood, nor mean something
        // different at the places it is written.
        if (newName is not null && Collision(model, symbol, declaration, newName, deduplicated) is { } clash)
            return Refuse(clash);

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

        // On a qualifier the range is that name, not the one the node answers for.
        var qualifierAt = NodeFinder.QualifierAt(model, node, offset);
        var range = new RenameRange(
            qualifierAt >= 0 ? NodeFinder.PathSpansOf(node)[qualifierAt]
                : node is ImportLeaf leafNode ? leafNode.NameSpan
                : NameSpans.Of(node) ?? node.Span,
            symbol.Name);
        return (deduplicated, range, null);

        static (IReadOnlyList<ReferenceSite>?, RenameRange?, string?) Refuse(string why) =>
            (null, null, why);
    }

    /// <summary>
    /// Whether the rename asked for at this place is the rename of an import ALIAS — the
    /// <c>g</c> of <c>import m { f as g }</c>, from a use of it or from the clause. Such a rename
    /// edits one file: the declaration it points at is not what is being renamed, so nothing in
    /// another compilation is either.
    /// </summary>
    internal static bool IsAliasRename(SemanticModel model, Module root, FileId file, int offset) =>
        AliasAt(model, root, file, offset) is not null;

    /// <summary>
    /// The import binding whose ALIAS name the cursor stands on, and the span of the token under
    /// the cursor: a use bound through a binding that is called other than what it imports, or the
    /// alias in the clause itself. The leaf <c>f</c> of <c>f as g</c> is the declaration's name,
    /// and a binding that keeps the imported name is no alias; both go the ordinary way.
    /// </summary>
    private static (ImportBindingSymbol Binding, Span Name)? AliasAt(
        SemanticModel model, Module root, FileId file, int offset)
    {
        var sources = model.Compilation.Sources;
        var path = NodeFinder.PathAt(root, file, offset);

        if (NodeFinder.ImportedAt(model, path, file, offset, out var clauseName) is { } imported)
            return IsAlias(imported) && sources.Slice(clauseName).SequenceEqual(imported.Name.AsSpan())
                ? (imported, clauseName)
                : null;

        // The same walk the symbol search makes, so that the binding found is the one it would have
        // redirected to the declaration.
        for (var i = path.Count - 1; i >= 0; i--)
        {
            if ((model.Types.RefOf(path[i]) ?? model.Binding.Resolve(path[i])) is not { } symbol) continue;

            // A qualifier before a variant's name, written through an alias of the enum.
            if (NodeFinder.QualifierAt(model, path[i], offset) is >= 0 and var qualifierIndex)
            {
                var written = NodeFinder.PathSpansOf(path[i])[qualifierIndex];
                return NodeFinder.QualifierSymbol(model, path[i], qualifierIndex) is { } enumSymbol
                    && AliasWritten(model, root, enumSymbol, written) is { } viaQualifier
                    ? (viaQualifier, written)
                    : null;
            }

            if (!NodeFinder.Answers(path[i], symbol, file, offset) || NameSpans.Of(path[i]) is not { } name)
                return null;

            if (symbol is ImportBindingSymbol binding)
                return IsAlias(binding) ? (binding, name) : null;

            // A form recorded against the declaration itself, the literal 'Q { x = 1 }' of
            // 'P as Q', has lost the binding it was written through; the text says which it was.
            return name.File == file && offset >= name.Start && offset <= name.End
                && AliasWritten(model, root, symbol, name) is { } viaAlias
                ? (viaAlias, name)
                : null;
        }

        return null;
    }

    /// <summary>
    /// Why the new name cannot stand where the old one does, or <c>null</c>.
    ///
    /// <para>Three ways a rename ruins a program without an unwritten place: the name is taken in the
    /// scope the declaration lives in (a second field, a sibling variant, a local of the same block);
    /// it is a local that would then SHADOW another binding at one of the uses, which still compiles
    /// and means something else; or it is a top-level name that a local of that name would then
    /// CAPTURE at a use. The tables hold every binding and every use, so each is a pass over them —
    /// the same walk the rename already makes — instead of a second compile of the package.</para>
    ///
    /// <para>Conservative where it must be: a local counts from its block's start to its end, however
    /// narrow the scope the language gives it, so a refusal can be too wide and a rename never is.</para>
    /// </summary>
    private static string? Collision(
        SemanticModel model, Symbol symbol, Node declaration, string newName, IReadOnlyList<ReferenceSite> edits)
    {
        if (newName == symbol.Name) return null;
        var sources = model.Compilation.Sources;

        if (symbol is LocalSymbol or ParameterSymbol)
            return LocalCollision(model, symbol, declaration, newName);

        var (sibling, inModule) = SiblingNamed(model, symbol, newName);
        if (sibling is not null && !ReferenceEquals(sibling, symbol))
            return $"'{newName}' is already declared {DeclaredAt(sources, sibling)}";

        if (!inModule) return null;

        // Another module that imports the name has its own scope for the new one.
        foreach (var file in edits.Select(e => e.File).Distinct())
        {
            var module = ModuleOf(model, file);
            if (module is not null && module.Members.LookupLocal(newName) is { } taken && !ReferenceEquals(taken, symbol))
                return $"'{newName}' is already declared {DeclaredAt(sources, taken)}, in a file that uses '{symbol.Name}'";
        }

        // A local of the new name, in scope at a use, would take the use for itself.
        var locals = new HashSet<Symbol>(ReferenceEqualityComparer.Instance);
        foreach (var (_, bound) in model.Types.AllReferences.Concat(model.Binding.All))
            if (bound is LocalSymbol or ParameterSymbol && bound.Name == newName) locals.Add(bound);

        foreach (var local in locals)
        {
            if (local.Declaration is not { } at || !at.Span.File.IsValid || ScopeOf(model, at) is not { } scope) continue;
            foreach (var edit in edits)
                if (edit.File == scope.File && edit.Span.Start >= at.Span.Start && edit.Span.End <= scope.End
                    && edit.Span.Start >= scope.Start)
                    return $"a local '{newName}' ({Where(sources, at.Span)}) is in scope at {Where(sources, edit.Span)} "
                        + $"and would take the place of '{symbol.Name}' there";
        }

        return null;
    }

    private static string? LocalCollision(SemanticModel model, Symbol symbol, Node declaration, string newName)
    {
        var sources = model.Compilation.Sources;
        if (ScopeOf(model, declaration) is not { } scope) return null;

        foreach (var (node, bound) in model.Types.AllReferences.Concat(model.Binding.All))
        {
            if (bound.Name != newName || ReferenceEquals(bound, symbol)) continue;
            if (node.Span.File != scope.File || node.Span.Start < scope.Start || node.Span.End > scope.End) continue;

            var declares = ReferenceEquals(bound.Declaration, node) && bound is LocalSymbol or ParameterSymbol;
            var uses = node is IdentifierExpr or NamedType && node.Span.Start >= declaration.Span.Start
                && bound is not (FieldSymbol or EnumVariantSymbol or ModuleSymbol);
            if (!declares && !uses) continue;

            return declares
                ? $"'{newName}' is already declared {DeclaredAt(sources, bound)}, in the same scope"
                : $"'{newName}' is already used at {Where(sources, node.Span)}, where '{symbol.Name}' would hide it";
        }

        return null;
    }

    /// <summary>The span a local or a parameter is visible in, widened to its whole block or
    /// function.</summary>
    private static Span? ScopeOf(SemanticModel model, Node declaration)
    {
        var file = declaration.Span.File;
        if (!file.IsValid) return null;

        Module? root = null;
        foreach (var module in model.Compilation.Modules)
            if (model.Compilation.AstOf(module).Span.File == file) root = model.Compilation.AstOf(module);
        if (root is null) return null;

        var isParameter = declaration is Param or LambdaParam;
        var path = NodeFinder.PathAt(root, file, declaration.Span.Start);
        for (var i = path.Count - 1; i >= 0; i--)
        {
            if (isParameter && path[i] is FunctionDecl or LambdaExpr) return path[i].Span;
            if (!isParameter && path[i] is Block or FunctionDecl or LambdaExpr) return path[i].Span;
        }

        return root.Span;
    }

    /// <summary>The symbol of that name declared beside this one, and whether the scope is a
    /// module's (a type's members and a variant's fields are the others).</summary>
    private static (Symbol? Sibling, bool InModule) SiblingNamed(SemanticModel model, Symbol symbol, string newName)
    {
        foreach (var module in model.Compilation.Modules)
        {
            if (module.Members.Symbols.Any(s => ReferenceEquals(s, symbol)))
                return (module.Members.LookupLocal(newName), true);

            foreach (var member in module.Members.Symbols)
            {
                if (member is not TypeSymbol type) continue;
                if (type.Members.Symbols.Any(s => ReferenceEquals(s, symbol)))
                    return (type.Members.LookupLocal(newName), false);

                foreach (var variant in type.Members.Symbols.OfType<EnumVariantSymbol>())
                    if (variant.Fields.Any(f => ReferenceEquals(f, symbol)))
                        return (variant.Fields.FirstOrDefault(f => f.Name == newName), false);
            }
        }

        return (null, false);
    }

    private static string DeclaredAt(Core.SourceManager sources, Symbol symbol) =>
        symbol.Declaration is { } at && at.Span.File.IsValid
            ? $"at {Where(sources, at is INamedDecl named && named.NameSpan.File.IsValid ? named.NameSpan : at.Span)}"
            : "here";

    /// <summary>
    /// Whether the text written at <paramref name="span"/> is the name of an import binding that
    /// stands for <paramref name="symbol"/> under another name — the alias of <c>P as Q</c>, in the
    /// file's own scope or in a block's. Such a use is not a use of the name being renamed.
    /// </summary>
    private static bool WrittenThroughAlias(SemanticModel model, Symbol symbol, Span span)
    {
        var written = model.Compilation.Sources.Slice(span).ToString();
        if (written == symbol.Name) return false;

        foreach (var module in model.Compilation.Modules)
            if (model.Compilation.AstOf(module).Span.File == span.File
                && module.Members.LookupLocal(written) is ImportBindingSymbol top
                && ReferenceEquals(ReferenceProvider.Target(top), symbol))
                return true;

        foreach (var local in model.Types.AllLocalImportBindings)
            if (local.Name == written && ReferenceEquals(ReferenceProvider.Target(local), symbol)
                && local.Declaration?.Span.File == span.File)
                return true;

        return false;
    }

    /// <summary>
    /// A method of an interface and the methods that implement it are separate declarations that the
    /// compiler holds together by name and parameter count, so a rename starts from all of them: the
    /// edits of each, with its own calls — through the interface, through the concrete types and
    /// in default bodies — are one set. Whether any of them stands in a package that cannot be edited
    /// was decided before (<see cref="MethodGroup"/>); a refusal there leaves the program untouched.
    /// </summary>
    private static (IReadOnlyList<ReferenceSite>? Edits, RenameRange? Range, string? Refusal) CollectGroup(
        SemanticModel model, Module root, FileId file, int offset, string? newName, bool projectWide,
        FunctionDecl clicked, IReadOnlyList<FunctionDecl> group)
    {
        var (first, range, refusal) = Collect(model, root, file, offset, newName, true, inGroup: true);
        if (first is null) return (null, null, refusal);

        var all = new List<ReferenceSite>(first);
        foreach (var member in group)
        {
            if (ReferenceEquals(member, clicked)) continue;
            var memberModule = ModuleOf(model, member.NameSpan.File);
            if (memberModule is null) return (null, null, $"'{member.Name}' has no module to edit");
            var (edits, _, memberRefusal) = Collect(model, model.Compilation.AstOf(memberModule),
                member.NameSpan.File, member.NameSpan.Start, newName, true, inGroup: true);
            if (edits is null) return (null, null, memberRefusal);
            all.AddRange(edits);
        }

        var sites = all.DistinctBy(site => (site.File, site.Span.Start, site.Span.End)).ToList();
        if (!projectWide)
            foreach (var site in sites)
                if (site.File != file)
                    return (null, null,
                        "the file is not part of a package; a rename that would touch other files "
                        + "needs a lyric.toml");
        return (sites, range, null);
    }

    /// <summary>One type, as the places that declare its methods and its conformances.</summary>
    private sealed record Facet(ModuleSymbol Module, TypeSymbol? Type, Decl Owner, FunctionDecl[] Methods, TypeNode[] Interfaces)
    {
        public bool IsInterface => Owner is InterfaceDecl;
    }

    /// <summary>
    /// The methods that rename together with <paramref name="start"/>: the method of an interface and
    /// every method that implements it, found through the conformances the type declares in its own
    /// declaration or in an <c>extend</c> block; from an implementation, the interface methods it
    /// implements and their other implementations. A method no interface declares is a group of one.
    /// A member of the group in a package that cannot be edited refuses the whole rename.
    /// </summary>
    private static (IReadOnlyList<FunctionDecl> Group, string? Refusal) MethodGroup(SemanticModel model, FunctionDecl start)
    {
        var binding = model.Binding;
        var facets = new List<Facet>();
        foreach (var module in model.Compilation.Modules)
        {
            foreach (var decl in model.Compilation.AstOf(module).Declarations)
            {
                switch (decl)
                {
                    case InterfaceDecl i:
                        facets.Add(new Facet(module, module.Members.LookupLocal(i.Name) as TypeSymbol, i, i.Members, i.Interfaces));
                        break;
                    case StructDecl st:
                        facets.Add(new Facet(module, module.Members.LookupLocal(st.Name) as TypeSymbol, st,
                            [.. st.Members.OfType<FunctionDecl>()], st.Interfaces));
                        break;
                    case ClassDecl cl:
                        facets.Add(new Facet(module, module.Members.LookupLocal(cl.Name) as TypeSymbol, cl,
                            [.. cl.Members.OfType<FunctionDecl>()], cl.Interfaces));
                        break;
                    case EnumDecl en:
                        facets.Add(new Facet(module, module.Members.LookupLocal(en.Name) as TypeSymbol, en, en.Methods, en.Interfaces));
                        break;
                    case ExtendDecl ex:
                        facets.Add(new Facet(module, (binding.Resolve(ex.Target) ?? model.Types.RefOf(ex.Target)) as TypeSymbol,
                            ex, ex.Methods, ex.Interfaces));
                        break;
                }
            }
        }

        var home = facets.FirstOrDefault(f => f.Methods.Any(m => ReferenceEquals(m, start)));
        if (home is null) return ([start], null);

        // The interface declarations a type conforms to, with their parents: from the type's own
        // declaration and from every extend block that names it.
        var closures = new Dictionary<TypeSymbol, HashSet<InterfaceDecl>>(ReferenceEqualityComparer.Instance);
        foreach (var facet in facets)
        {
            if (facet.IsInterface || facet.Type is null) continue;
            if (!closures.TryGetValue(facet.Type, out var set))
                closures[facet.Type] = set = new HashSet<InterfaceDecl>(ReferenceEqualityComparer.Instance);
            foreach (var node in facet.Interfaces)
                if (Conformance.InterfaceOf(node, binding) is { } iface)
                    foreach (var parent in Conformance.WithParents(iface, binding))
                        if (parent.Declaration is InterfaceDecl declared) set.Add(declared);
        }

        // An extend block whose target is no type the tables name (a generic blanket) that conforms to
        // an interface cannot be searched: it could hold an implementation anywhere. Such a block is
        // never part of a group, so a group that one of them implements is refused whole.
        bool Blanket(Facet f) => !f.IsInterface && f.Owner is ExtendDecl && f.Interfaces.Length > 0
            && (f.Type is null || f.Type is GenericParamSymbol);
        string BlanketRefusal() => $"'{start.Name}' belongs to the conformance of an interface that an 'extend' block "
            + "for any type implements; the rename cannot tell which types that block covers, and renaming the rest would break the conformance";
        if (Blanket(home)) return ([start], BlanketRefusal());
        bool Same(FunctionDecl a, FunctionDecl b) => a.Name == b.Name && a.Parameters.Length == b.Parameters.Length;

        var group = new List<FunctionDecl> { start };
        var members = new HashSet<FunctionDecl>(ReferenceEqualityComparer.Instance) { start };
        var queue = new Queue<FunctionDecl>([start]);
        void Add(FunctionDecl declared)
        {
            if (members.Add(declared)) { group.Add(declared); queue.Enqueue(declared); }
        }

        while (queue.Count > 0)
        {
            var method = queue.Dequeue();
            var facet = facets.First(f => f.Methods.Any(m => ReferenceEquals(m, method)));
            if (facet.Owner is InterfaceDecl declaringInterface)
            {
                foreach (var (type, interfaces) in closures)
                {
                    if (!interfaces.Contains(declaringInterface)) continue;
                    foreach (var other in facets.Where(f => !f.IsInterface && ReferenceEquals(f.Type, type)))
                        foreach (var implementation in other.Methods.Where(m => Same(m, method)))
                            Add(implementation);
                }

                foreach (var other in facets.Where(f => f.IsInterface && !ReferenceEquals(f.Owner, declaringInterface)
                             && f.Type is not null && Conformance.WithParents(f.Type, binding)
                                 .Any(p => ReferenceEquals(p.Declaration, declaringInterface))))
                    foreach (var redeclared in other.Methods.Where(m => Same(m, method)))
                        Add(redeclared);
            }
            else if (facet.Type is not null && closures.TryGetValue(facet.Type, out var conformsTo))
            {
                foreach (var iface in facets.Where(f => f.IsInterface && conformsTo.Contains((InterfaceDecl)f.Owner)))
                    foreach (var required in iface.Methods.Where(m => Same(m, method)))
                        Add(required);
            }
        }

        foreach (var member in group.Count == 1 ? [] : group)
        {
            var facet = facets.First(f => f.Methods.Any(m => ReferenceEquals(m, member)));
            if (model.Compilation.IsNative(facet.Module))
                return (group, $"'{start.Name}' belongs to the conformance of an interface that "
                    + $"{(facet.IsInterface ? "is declared" : "is implemented")} in '{facet.Module.FullName}', "
                    + "outside this package; the part there cannot be edited, and renaming the rest would break the conformance");
        }

        foreach (var blanket in facets.Where(Blanket))
        {
            var covered = new HashSet<InterfaceDecl>(ReferenceEqualityComparer.Instance);
            foreach (var node in blanket.Interfaces)
                if (Conformance.InterfaceOf(node, binding) is { } iface)
                    foreach (var parent in Conformance.WithParents(iface, binding))
                        if (parent.Declaration is InterfaceDecl declared) covered.Add(declared);

            foreach (var member in group)
                if (facets.First(f => f.Methods.Any(m => ReferenceEquals(m, member))).Owner is InterfaceDecl owner
                    && covered.Contains(owner) && blanket.Methods.Any(m => Same(m, member)))
                    return (group, BlanketRefusal());
        }

        return (group, null);
    }

    /// <summary>The import binding that a name written at <paramref name="span"/> stands for, where
    /// that binding is an alias of <paramref name="symbol"/>: in the file's own scope, or in the
    /// block that imports it.</summary>
    private static ImportBindingSymbol? AliasWritten(SemanticModel model, Module root, Symbol symbol, Span span)
    {
        var written = model.Compilation.Sources.Slice(span).ToString();
        if (written == symbol.Name) return null;

        foreach (var module in model.Compilation.Modules)
            if (model.Compilation.AstOf(module).Span.File == span.File
                && module.Members.LookupLocal(written) is ImportBindingSymbol top
                && ReferenceEquals(ReferenceProvider.Target(top), symbol))
                return top;

        foreach (var local in model.Types.AllLocalImportBindings)
            if (local.Name == written && ReferenceEquals(ReferenceProvider.Target(local), symbol)
                && local.Declaration is ImportDecl { Span.File.IsValid: true } import && import.Span.File == span.File
                && EnclosingBlock(root, import.Span) is { } block
                && span.Start >= block.Start && span.End <= block.End)
                return local;

        return null;
    }

    /// <summary>The extent of the innermost block an import statement stands in.</summary>
    private static Span? EnclosingBlock(Module root, Span import)
    {
        Span? found = null;
        foreach (var node in NodeFinder.PathAt(root, import.File, import.Start))
            if (node is Block) found = node.Span;
        return found;
    }

    /// <summary>Whether the symbol a pattern is bound to declares this field: a struct or class
    /// with it as a member, or a struct variant.</summary>
    private static bool OwnsField(Symbol? owner, FieldSymbol field) => owner switch
    {
        TypeSymbol type => ReferenceEquals(type.Members.LookupLocal(field.Name), field),
        EnumVariantSymbol variant => variant.Fields.Any(f => ReferenceEquals(f, field)),
        _ => false,
    };

    /// <summary>The field a pattern names with <c>name = pattern</c>, where the cursor stands on
    /// the name. The shorthand <c>name</c> binds a local too, and the cursor there means that.</summary>
    private static (Symbol Symbol, Node Node)? PatternFieldAt(
        SemanticModel model, Module root, FileId file, int offset)
    {
        var path = NodeFinder.PathAt(root, file, offset);
        if (path.Count < 2 || path[^1] is not FieldPattern { Pattern: not null } field
            || path[^2] is not VariantPattern pattern
            || field.NameSpan.File != file || offset < field.NameSpan.Start || offset > field.NameSpan.End)
            return null;

        var bound = model.Types.RefOf(pattern) ?? model.Binding.Resolve(pattern);
        FieldSymbol? symbol = bound switch
        {
            TypeSymbol type => type.Members.LookupLocal(field.Name) as FieldSymbol,
            EnumVariantSymbol variant => variant.Fields.FirstOrDefault(f => f.Name == field.Name),
            _ => null,
        };
        return symbol is null ? null : (symbol, field);
    }

    /// <summary>A binding introduced under another name than the declaration's own. A module is
    /// named by its file, so a binding of one is left to the ordinary path and its refusal.</summary>
    /// <summary>
    /// The import leaf the cursor stands on where it names what it imports, <c>f</c> of
    /// <c>import m { f as g }</c> (or of a plain <c>f</c>): the declaration's name, renamed like
    /// any use of it. The alias token has its own path, <see cref="AliasAt"/>.
    /// </summary>
    private static (Symbol Symbol, Node Node)? ImportLeafAt(SemanticModel model, Module root, FileId file, int offset)
    {
        var path = NodeFinder.PathAt(root, file, offset);
        if (path.Count == 0 || path[^1] is not ImportLeaf leaf) return null;
        if (NodeFinder.ImportedAt(model, path, file, offset, out var name) is not { } binding) return null;
        if (!name.File.IsValid || name != leaf.NameSpan) return null;
        var target = ReferenceProvider.Target(binding);
        return target is ModuleSymbol ? null : (target, leaf);
    }

    /// <summary>The links of documentation comments that name <paramref name="symbol"/> by its own
    /// name: the last segment of <c>[helper]</c> or <c>[mod.Type]</c>, the one before it where the
    /// link names a member of the renamed type. A link written through an alias names the alias
    /// and stays.</summary>
    private static void AddDocLinks(SemanticModel model, Symbol symbol, List<ReferenceSite> edits)
    {
        if (model.Compilation.DocLinks is not { } links) return;
        var sources = model.Compilation.Sources;

        void Add(Span link, string target, int segmentFromEnd)
        {
            if (!link.File.IsValid) return;
            var segments = target.Split('.');
            var index = segments.Length - 1 - segmentFromEnd;
            if (index < 0 || segments[index] != symbol.Name) return;
            var start = link.Start + 1 + segments.Take(index).Sum(x => x.Length + 1);
            var span = new Span(link.File, start, start + symbol.Name.Length);
            if (sources.Slice(span).SequenceEqual(symbol.Name.AsSpan())) edits.Add(new ReferenceSite(span.File, span));
        }

        foreach (var module in model.Compilation.Modules)
        {
            if (model.Compilation.IsNative(module)) continue;
            var ast = model.Compilation.AstOf(module);
            if (model.Compilation.IsSynthesized(ast.Span.File)) continue;

            foreach (var link in links.Of(module, ast))
                if (link.Hit is { } hit)
                {
                    if (hit.Member is null && ReferenceEquals(ReferenceProvider.Target(hit.Symbol!), symbol))
                        Add(link.Span, link.Target, 0);
                    else if (hit.Member is not null && ReferenceEquals(hit.Symbol, symbol))
                        Add(link.Span, link.Target, 1);
                    else if (hit.Member is null && hit.Owner is { } owner && ReferenceEquals(owner, symbol))
                        Add(link.Span, link.Target, 1);
                    // '[Box.grow]' where 'grow' is a method of an extend block for Box: the type stays, the
                    // member is beyond its own table.
                    else if (hit.Member == symbol.Name && hit.Symbol is TypeSymbol linked && symbol is FunctionSymbol { Declaration: FunctionDecl method }
                             && DeclaredInExtend(model, linked, method))
                        Add(link.Span, link.Target, 0);
                }

            var file = ast.Span.File;
            if (file.IsValid)
                foreach (var (target, hit, span) in links.OfModuleTextWithSpans(module, ast, sources.GetText(file), file))
                    if (hit?.Symbol is { } named && hit.Member is null && ReferenceEquals(ReferenceProvider.Target(named), symbol))
                        Add(span, target, 0);
        }
    }

    /// <summary>Whether <paramref name="method"/> is declared in an <c>extend</c> block whose target is
    /// <paramref name="type"/>.</summary>
    private static bool DeclaredInExtend(SemanticModel model, TypeSymbol type, FunctionDecl method)
    {
        foreach (var module in model.Compilation.Modules)
            foreach (var extend in model.Compilation.AstOf(module).Declarations.OfType<ExtendDecl>())
                if (extend.Methods.Any(m => ReferenceEquals(m, method))
                    && ReferenceEquals(model.Binding.Resolve(extend.Target) ?? model.Types.RefOf(extend.Target), type))
                    return true;
        return false;
    }

    /// <summary>The label of every named argument <c>name: value</c> that a call to the function
    /// <paramref name="parameter"/> belongs to writes, or the reason one cannot be found in the
    /// text. The AST keeps the label as a string without a position, so the text before the argument
    /// is read: a label is the identifier and the colon right in front of it.</summary>
    private static string? NamedArgumentLabels(
        SemanticModel model, Param parameter, string name, List<ReferenceSite> edits)
    {
        var sources = model.Compilation.Sources;
        FunctionDecl? function = null;
        foreach (var module in model.Compilation.Modules)
        {
            function = FunctionOf(model.Compilation.AstOf(module), parameter);
            if (function is not null) break;
        }
        if (function is null || NodeFinder.DeclaredSymbol(model, function) is not { } functionSymbol) return null;

        var callees = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        foreach (var (use, bound) in model.Types.AllReferences.Concat(model.Binding.All))
            if (ReferenceEquals(ReferenceProvider.Target(bound), functionSymbol)) callees.Add(use);
        if (callees.Count == 0) return null;

        foreach (var module in model.Compilation.Modules)
        {
            var ast = model.Compilation.AstOf(module);
            if (model.Compilation.IsSynthesized(ast.Span.File)) continue;
            foreach (var call in Walk(ast).OfType<CallExpr>())
            {
                if (call.ArgumentNames is not { } names || !callees.Contains(call.Callee)) continue;
                for (var i = 0; i < names.Length && i < call.Arguments.Length; i++)
                {
                    if (names[i] != name) continue;
                    var argument = call.Arguments[i];
                    var start = call.Parenthesized?.FirstOrDefault(p => ReferenceEquals(p.Argument, argument)).Written is { } written
                        && written.File.IsValid ? written.Start : argument.Span.Start;
                    var file = argument.Span.File;
                    var text = sources.GetText(file);

                    var at = start;
                    while (at > 0 && char.IsWhiteSpace(text[at - 1])) at--;
                    if (at == 0 || text[at - 1] != ':') return LabelRefusal(sources, argument.Span, name);
                    at--;
                    while (at > 0 && char.IsWhiteSpace(text[at - 1])) at--;
                    var from = at - name.Length;
                    if (from < 0 || string.CompareOrdinal(text, from, name, 0, name.Length) != 0
                        || (from > 0 && (char.IsLetterOrDigit(text[from - 1]) || text[from - 1] == '_')))
                        return LabelRefusal(sources, argument.Span, name);
                    edits.Add(new ReferenceSite(file, new Span(file, from, at)));
                }
            }
        }

        return null;

        string LabelRefusal(Core.SourceManager sources, Span at, string name) =>
            $"the label '{name}:' of the argument at {Where(sources, at)} cannot be found in the text; "
            + "a rename would leave it behind";
    }

    /// <summary>The associated type a name stands for where the tables have no row for it: the name
    /// of a named type argument (<c>Item</c> of <c>Seq&lt;Item = int&gt;</c>), a later segment of a
    /// dotted path (<c>S.Item</c>), and the binding <c>type Item = int;</c> in a type that conforms.</summary>
    private static (Symbol Symbol, Node Node)? AssociatedAt(SemanticModel model, Module root, FileId file, int offset)
    {
        var path = NodeFinder.PathAt(root, file, offset);
        for (var i = path.Count - 1; i >= 0; i--)
        {
            switch (path[i])
            {
                case NamedType { ArgumentNames: { } names } named
                    when DefinitionProvider.ArgumentNameAt(model, named, names, offset) is { } label
                        && (model.Binding.Resolve(named) ?? model.Types.RefOf(named)) is TypeSymbol iface
                        && iface.Members.LookupLocal(label) is AssociatedTypeSymbol fixedOne:
                    return (fixedOne, named);
                case NamedType { Path.Length: > 1 } dotted
                    when DefinitionProvider.SegmentAt(model, dotted, offset) is > 0 and var segment
                        && (model.Binding.Resolve(dotted) ?? model.Types.RefOf(dotted)) is { } head
                        && DefinitionProvider.Along(model, dotted, head, segment) is AssociatedTypeSymbol along:
                    return (along, dotted);
                case AssociatedTypeDecl { NameSpan: var name } binding
                    when i > 0 && path[i - 1] is not InterfaceDecl && name.File == file && offset >= name.Start && offset <= name.End
                        && DeclaredBy(model, path[i - 1], binding) is { } declared:
                    return (declared, binding);
            }
        }

        return null;
    }

    /// <summary>The associated type of an interface that <paramref name="binding"/> binds, in a type
    /// or an extend block that conforms to that interface.</summary>
    private static AssociatedTypeSymbol? DeclaredBy(SemanticModel model, Node owner, AssociatedTypeDecl binding)
    {
        foreach (var node in ConformedTo(owner))
            if (Conformance.InterfaceOf(node, model.Binding) is { } iface)
                foreach (var parent in Conformance.WithParents(iface, model.Binding))
                    if (parent.Members.LookupLocal(binding.Name) is AssociatedTypeSymbol found)
                        return found;
        return null;
    }

    private static IEnumerable<TypeNode> ConformedTo(Node owner) => owner switch
    {
        StructDecl s => s.Interfaces,
        ClassDecl c => c.Interfaces,
        EnumDecl e => e.Interfaces,
        ExtendDecl x => x.Interfaces,
        _ => [],
    };

    /// <summary>Every place the name of an associated type is written that the tables do not carry.</summary>
    private static void AddAssociatedNames(SemanticModel model, AssociatedTypeDecl declared, string name, List<ReferenceSite> edits)
    {
        var sources = model.Compilation.Sources;

        void Add(FileId file, int start)
        {
            var span = new Span(file, start, start + name.Length);
            if (sources.Slice(span).SequenceEqual(name.AsSpan())) edits.Add(new ReferenceSite(file, span));
        }

        foreach (var module in model.Compilation.Modules)
        {
            if (model.Compilation.IsNative(module)) continue;
            var ast = model.Compilation.AstOf(module);
            if (model.Compilation.IsSynthesized(ast.Span.File)) continue;

            foreach (var node in Walk(ast))
            {
                switch (node)
                {
                    case NamedType { ArgumentNames: { } names } named when named.Span.File.IsValid
                        && (model.Binding.Resolve(named) ?? model.Types.RefOf(named)) is TypeSymbol iface
                        && iface.Members.LookupLocal(name) is AssociatedTypeSymbol { Declaration: { } d } && ReferenceEquals(d, declared):
                    {
                        var text = sources.GetText(named.Span.File);
                        for (var k = 0; k < names.Length && k < named.TypeArguments.Length; k++)
                        {
                            if (names[k] != name) continue;
                            var at = text.LastIndexOf(name, named.TypeArguments[k].Span.Start, StringComparison.Ordinal);
                            if (at >= named.Span.Start) Add(named.Span.File, at);
                        }
                        break;
                    }
                    case NamedType { Path.Length: > 1 } dotted when dotted.Span.File.IsValid
                        && (model.Binding.Resolve(dotted) ?? model.Types.RefOf(dotted)) is { } head:
                    {
                        var text = sources.GetText(dotted.Span.File);
                        var at = dotted.Span.Start;
                        for (var k = 0; k < dotted.Path.Length; k++)
                        {
                            at = text.IndexOf(dotted.Path[k], at, StringComparison.Ordinal);
                            if (at < 0 || at >= dotted.Span.End) break;
                            if (k > 0 && dotted.Path[k] == name
                                && DefinitionProvider.Along(model, dotted, head, k) is AssociatedTypeSymbol { Declaration: { } d } && ReferenceEquals(d, declared))
                                Add(dotted.Span.File, at);
                            at += dotted.Path[k].Length;
                        }
                        break;
                    }
                    case StructDecl or ClassDecl or EnumDecl or ExtendDecl:
                        foreach (var binding in node switch
                                 {
                                     StructDecl s => s.Members.OfType<AssociatedTypeDecl>(),
                                     ClassDecl c => c.Members.OfType<AssociatedTypeDecl>(),
                                     EnumDecl e => e.Types,
                                     ExtendDecl x => x.Types,
                                     _ => [],
                                 })
                            if (binding.Name == name && binding.NameSpan.File.IsValid
                                && DeclaredBy(model, node, binding) is { Declaration: { } d } && ReferenceEquals(d, declared))
                                Add(binding.NameSpan.File, binding.NameSpan.Start);
                        break;
                }
            }
        }
    }

    private static FunctionDecl? FunctionOf(Node root, Param parameter) =>
        Walk(root).OfType<FunctionDecl>().FirstOrDefault(f => f.Parameters.Any(p => ReferenceEquals(p, parameter)));

    private static IEnumerable<Node> Walk(Node node)
    {
        yield return node;
        foreach (var child in AstChildren.Of(node))
        foreach (var inner in Walk(child))
            yield return inner;
    }

    private static bool IsAlias(ImportBindingSymbol binding) =>
        ReferenceProvider.Target(binding) is { } target and not ModuleSymbol && target.Name != binding.Name;

    /// <summary>
    /// The edits of renaming an alias: its token in the import clause and every use in the file
    /// that is bound through that binding. The imported declaration and the other files that import
    /// it are not part of it — they spell the name their own way.
    ///
    /// <para>Where the new name is the imported one, the clause is written as the plain
    /// <c>f</c>: the span from the end of the leaf to the end of the alias goes, and
    /// <c>f as f</c> is not written.</para>
    /// </summary>
    private static (IReadOnlyList<ReferenceSite>? Edits, RenameRange? Range, string? Refusal) CollectAlias(
        SemanticModel model, Module root, ImportBindingSymbol binding, Span cursor, string? newName)
    {
        var sources = model.Compilation.Sources;
        var target = ReferenceProvider.Target(binding);
        var oldName = binding.Name;
        var shorthandValues = ShorthandValues(model);
        var edits = new List<ReferenceSite>();

        // Some forms are recorded against the declaration itself, the struct literal
        // 'Q { x = 1 }' among them, and have lost the binding they went through. In a file's own
        // scope a name written as the alias and bound to the target can only have come through it.
        // An alias a block imports reaches no further than that block: another block may import the
        // same name for the same target, and a literal there is not this alias's.
        var throughAliasToTarget = model.Compilation.Modules.Any(
            module => ReferenceEquals(module.Members.LookupLocal(oldName), binding));
        Span? within = null;
        if (!throughAliasToTarget && binding.Declaration is ImportDecl { Span.File.IsValid: true } local
            && EnclosingBlock(root, local.Span) is { } block)
        {
            within = block;
            throughAliasToTarget = true;
        }

        var visited = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        foreach (var (use, bound) in model.Types.AllReferences.Concat(model.Binding.All))
        {
            if (!ReferenceEquals(bound, binding) && !(throughAliasToTarget && ReferenceEquals(bound, target)
                && use.Span.File == binding.Declaration?.Span.File
                && NameSpans.Of(use) is { } written && sources.Slice(written).SequenceEqual(oldName.AsSpan())
                && (within is not { } extent || (written.Start >= extent.Start && written.End <= extent.End))))
                continue;
            if (ReferenceEquals(binding.Declaration, use)) continue;
            if (!visited.Add(use)) continue;
            if (model.Compilation.IsSynthesized(use.Span.File)) continue;

            var span = NameSpans.Of(use);
            if (span is null)
            {
                if (use is MemberExpr or NamedType) continue;
                return Refuse($"a use of '{oldName}' has no recorded name position");
            }

            // 'Point { g }' names the field 'g' too: only the local on the right follows.
            var text = newName is not null && shorthandValues.Contains(use) ? $"{oldName} = {newName}" : null;
            edits.Add(new ReferenceSite(span.Value.File, span.Value, text));
        }

        // 'S.Rect { … }' through an alias of the enum: the alias stands as a qualifier no table records.
        if (target is TypeSymbol { Kind: TypeSymbolKind.Enum } aliasedEnum)
            foreach (var qualifier in ReferenceProvider.Qualifiers(model, aliasedEnum, oldName))
                if (qualifier.File == binding.Declaration?.Span.File
                    && (within is not { } extent || (qualifier.Start >= extent.Start && qualifier.End <= extent.End)))
                    edits.Add(new ReferenceSite(qualifier.File, qualifier));

        var leaf = binding.Declaration is ImportDecl { Clause: ImportSelective selective }
            ? FindAliasLeaf(selective.EffectiveItems(), oldName, target.Name)
            : null;
        if (leaf is null)
            return Refuse($"the import clause of '{oldName}' has no recorded alias position");
        edits.Add(new ReferenceSite(leaf.AliasSpan.File, leaf.AliasSpan));

        var deduplicated = edits
            .DistinctBy(site => (site.File, site.Span.Start, site.Span.End))
            .ToList();

        // The same guard as the declaration's rename: an edit is written over TEXT, and where that
        // is not the name being renamed it would corrupt the program.
        foreach (var site in deduplicated)
            if (!sources.Slice(site.Span).SequenceEqual(oldName.AsSpan()))
                return Refuse(
                    $"the text at {Where(sources, site.Span)} is '{sources.Slice(site.Span).ToString()}', "
                    + $"not '{oldName}'; a rename would write over it");

        if (newName == leaf.ImportedName)
        {
            var alias = deduplicated.FindIndex(site => site.Span.Start == leaf.AliasSpan.Start);
            deduplicated[alias] = new ReferenceSite(
                leaf.AliasSpan.File, new Span(leaf.AliasSpan.File, leaf.NameSpan.End, leaf.AliasSpan.End), "");
        }

        return (deduplicated, new RenameRange(cursor, oldName), null);

        static (IReadOnlyList<ReferenceSite>?, RenameRange?, string?) Refuse(string why) =>
            (null, null, why);
    }

    private static ImportLeaf? FindAliasLeaf(IReadOnlyList<ImportNode> items, string alias, string imported)
    {
        foreach (var item in items)
        {
            if (item is ImportSubgroup sub)
            {
                if (FindAliasLeaf(sub.Items, alias, imported) is { } inner) return inner;
            }
            else if (item is ImportLeaf { IsSelf: false } leaf && leaf.Alias == alias
                && leaf.ImportedName == imported && leaf.AliasSpan.File.IsValid && leaf.NameSpan.File.IsValid)
                return leaf;
        }

        return null;
    }

    /// <summary>The value nodes of shorthand initializers, which stand at the very span of the
    /// field's name: both nodes are in the tables, one bound to the field and one to the local.</summary>
    private static HashSet<Node> ShorthandValues(SemanticModel model)
    {
        var shorthandValues = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        foreach (var (use, _) in model.Types.AllReferences.Concat(model.Binding.All))
            if (use is StructInitField { IsShorthand: true } shorthand)
                shorthandValues.Add(shorthand.Value);
        return shorthandValues;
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
    internal static bool IsIdentifier(string text)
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
