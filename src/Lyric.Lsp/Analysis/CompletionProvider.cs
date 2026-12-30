using Lyric.AST;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Lsp.Protocol;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Lsp.Analysis;

/// <summary>
/// Context-aware completions at a cursor offset: member accesses, static/module paths, struct
/// initializer fields, imports, type positions, and local/module/prelude/builtin scopes.
/// </summary>
public static class CompletionProvider
{
    internal const string Marker = "__lyric_completion__";

    public static IReadOnlyList<CompletionItem>? At(
        string path, string text, int offset, CompilerOptions options,
        string? moduleName = null, bool snippetSupport = false, WorkspaceSymbolIndex? index = null,
        Action<QueryCost>? measured = null)
        => Sanitize(AtCore(path, text, offset, options, moduleName, snippetSupport, index, measured));

    public static CompletionItem Resolve(CompletionItem item, WorkspaceSymbolIndex? index = null)
    {
        if (item.Documentation is { Value.Length: > 0 } || index is null)
            return item;

        foreach (var exp in index.FindExportsByName(item.Label))
        {
            if (exp.ModuleName == item.Detail || exp.ModuleName == item.LabelDetails?.Description)
            {
                if (!string.IsNullOrWhiteSpace(exp.Documentation))
                    return item with { Documentation = new MarkupContent { Value = HoverProvider.Sections(exp.Documentation) } };
            }
        }
        return item;
    }

    private static IReadOnlyList<CompletionItem>? AtCore(
        string path, string text, int offset, CompilerOptions options,
        string? moduleName, bool snippetSupport, WorkspaceSymbolIndex? index,
        Action<QueryCost>? measured)
    {
        if (offset < 0 || offset > text.Length) return null;

        var marked = text.Insert(offset, Marker);
        var result = SourceCompiler.Check(ScriptSource.FromBuffer(path, marked, moduleName), options with { IdeQuery = true, QueryMarker = Marker });
        if (QueryCost.Of(result) is { } cost) measured?.Invoke(cost);
        if (result.Model is not { } model) return null;

        var file = result.EntryFile;
        if (!file.IsValid) return null;
        return AtModelCore(model, file, text, offset, options, snippetSupport, index);
    }

    /// <summary>The completions at <paramref name="offset"/> of <paramref name="text"/> from a model that was made of the text with the
    /// marker at the offset: what <see cref="At"/> does after it has compiled. A caller that has the model already (the check of the
    /// last edit) takes it from here.</summary>
    public static IReadOnlyList<CompletionItem>? AtModel(SemanticModel model, FileId file, string text, int offset, CompilerOptions options,
        bool snippetSupport = false, WorkspaceSymbolIndex? index = null)
        => Sanitize(AtModelCore(model, file, text, offset, options, snippetSupport, index));

    private static IReadOnlyList<CompletionItem>? AtModelCore(SemanticModel model, FileId file, string text, int offset, CompilerOptions options,
        bool snippetSupport, WorkspaceSymbolIndex? index)
    {
        var nodes = NodeFinder.PathAt(model.Entry, file, offset);
        var from = EnclosingModule(model, file);

        // 0. Implicit member shorthand ('.Red' / '.of(...)') driven by contextual expected type.
        if (ImplicitMemberContext(nodes, offset) is { } implicitMember)
        {
            if (ResolveExpectedEnumOrStaticType(model, nodes, implicitMember, from) is { } expectedType)
                return Items(model, MemberFacts.OfType(model.Compilation, expectedType, from, LocalImportsAt(model, nodes, offset)), expectedType.Name, snippetSupport, isMember: true);
            return Array.Empty<CompletionItem>();
        }

        // 0b. Attribute positions ('@Test', '@Allow', '@Deprecated { ... }').
        if (AttributeContext(nodes, offset) is { } attr)
            return AttributeItems(model, nodes, attr, from, text, offset, snippetSupport);
        if (TryAttributeFallback(text, offset) is { } attrSite)
            return AttributeTypeItems(model, attrSite, from);

        // 1. Inside an import declaration (path segments or '{ ... }' selective items), including
        // partial import lines that parser recovery did not wrap in ImportDecl.
        if (ImportContext(nodes) is { } import)
            return ImportItems(model, import, nodes, from, offset, options.StdlibRoot);
        if (TryImportPathFallback(text, offset) is { } partialImport)
        {
            if (from is not null && partialImport.Length > 0 && partialImport[0] == "self"
                && model.Compilation.TryResolveImportPath(from, partialImport, out var resolvedPartial))
                partialImport = resolvedPartial;
            return ImportModuleItems(model, partialImport, options.StdlibRoot);
        }

        // 2. Inside a struct initializer's field-name position ('Point { $ }' or 'Point { x = 1, $ }'),
        // including 1-identifier CallExpr+Lambda recovery and unclosed '{' before downstream statements.
        if (StructInitContext(nodes, offset) is { } init)
            return StructInitItems(model, init, from, snippetSupport);
        if (WithContext(model, nodes, offset) is { } withTarget)
            return StructInitItemsForType(model, withTarget.Type, withTarget.Used, from, snippetSupport);
        if (CallInitializerTarget(model, nodes, offset) is { } callType)
            return StructInitItemsForType(model, callType, new HashSet<string>(StringComparer.Ordinal), from, snippetSupport);
        if (TryStructInitFallback(model, text, offset, from) is { } fallbackInit)
            return StructInitItemsForType(model, fallbackInit.Type, fallbackInit.Used, from, snippetSupport);

        // 3. After a dot ('.'), offer members of receiver type/module/value.
        if (MemberContext(nodes, offset) is { } member)
        {
            var localImports = LocalImportsAt(model, nodes, offset);
            var receiver = model.Types.TypeOf(member.Target);
            var ranking = ExpectedRanking.For(model);
            return receiver switch
            {
                NonValueType { Symbol: TypeSymbol type } =>
                    Items(model, MemberFacts.OfType(model.Compilation, type, from, localImports), type.Name, snippetSupport, isMember: true,
                        ranking, ownerType: type),

                NonValueType { Symbol: ModuleSymbol module } =>
                    Items(model, MemberFacts.OfModule(module, from).Select(
                        s => new MemberCandidate(s, MemberSource.Own)), module.FullName, snippetSupport, isMember: false, ranking),

                _ => InstanceItems(model, receiver, from, snippetSupport, localImports, ranking),
            };
        }

        // 4. Suppress scope suggestions on new declaration names ('fn ma|', 'struct Foo|', 'fn f(x|: int)').
        if (IsDeclarationNameSite(nodes, offset))
            return Array.Empty<CompletionItem>();

        // 5. Everything else: scope + prelude + builtins, filtered when in a type position.
        return ScopeCompletion.At(model, nodes, offset, from, snippetSupport, index);
    }

    private static ImplicitMemberExpr? ImplicitMemberContext(IReadOnlyList<Node> nodes, int offset)
    {
        for (var i = nodes.Count - 1; i >= 0; i--)
        {
            if (nodes[i] is ImplicitMemberExpr im && offset >= im.Span.Start)
                return im;
        }
        return null;
    }

    private static TypeSymbol? ResolveExpectedEnumOrStaticType(
        SemanticModel model, IReadOnlyList<Node> nodes, ImplicitMemberExpr im, ModuleSymbol? from)
    {
        var expected = model.Types.ImplicitExpectedOf(im);
        while (expected is Optional opt) expected = opt.Inner;
        var sym = expected switch
        {
            NamedRef nr => nr.Symbol,
            GenericInstance gi => gi.Definition,
            _ => null,
        };
        if (sym is not null) return sym;

        for (var i = nodes.Count - 1; i >= 0; i--)
        {
            switch (nodes[i])
            {
                case BindingStmt { Type: { } typeNode }:
                    if (ResolveTypeNodeSymbol(model, typeNode, from) is { } bs) return bs;
                    break;
                case BinaryExpr { Operator: BinaryOp.Eq or BinaryOp.Ne, Left: var lhs, Right: var rhs }:
                    var other = ReferenceEquals(lhs, im) ? rhs : lhs;
                    var ot = model.Types.TypeOf(other);
                    while (ot is Optional oopt) ot = oopt.Inner;
                    if (ot is NamedRef onr) return onr.Symbol;
                    if (ot is GenericInstance ogi) return ogi.Definition;
                    break;
                case ReturnStmt:
                    for (var j = i - 1; j >= 0; j--)
                        if (nodes[j] is FunctionDecl { ReturnType: { } retNode })
                            return ResolveTypeNodeSymbol(model, retNode, from);
                    break;
            }
        }
        return null;
    }

    private static TypeSymbol? ResolveTypeNodeSymbol(SemanticModel model, TypeNode typeNode, ModuleSymbol? from)
    {
        while (typeNode is NullableType nt) typeNode = nt.Inner;
        if (model.Binding.Resolve(typeNode) is TypeSymbol bound) return bound;
        if (typeNode is NamedType ntPath) return ResolveInitTypeFallback(model, ntPath.Path, from);
        return null;
    }

    private static AttributeNode? AttributeContext(IReadOnlyList<Node> nodes, int offset)
    {
        for (var i = nodes.Count - 1; i >= 0; i--)
            if (nodes[i] is AttributeNode attr && offset >= attr.Span.Start)
                return attr;
        return null;
    }

    private static IReadOnlyList<CompletionItem> AttributeItems(
        SemanticModel model, IReadOnlyList<Node> nodes, AttributeNode attr, ModuleSymbol? from,
        string text, int offset, bool snippetSupport)
    {
        if (nodes.Any(n => n is StructInitField) || offset > attr.PathSpan.End)
        {
            var typeSym = model.Types.RefOf(attr) as TypeSymbol
                ?? ResolveInitTypeFallback(model, attr.Path, from);
            if (typeSym is not null && typeSym.Kind == TypeSymbolKind.Struct)
            {
                var used = new HashSet<string>(StringComparer.Ordinal);
                foreach (var f in attr.Fields)
                    if (!f.Name.Contains(Marker, StringComparison.Ordinal))
                        used.Add(f.Name);
                return StructInitItemsForType(model, typeSym, used, from, snippetSupport);
            }
        }

        string[] markers = ["OnFunction", "OnCallable", "OnType", "OnTypeLike", "OnField", "OnMethod", "OnModule", "OnDecl", "OnTopLevel", "OnAny"];
        for (var i = nodes.Count - 1; i >= 0; i--)
        {
            switch (nodes[i])
            {
                case FunctionDecl:
                    markers = ["OnFunction", "OnCallable", "OnMethod", "OnMember", "OnTopLevel", "OnDecl", "OnAny"];
                    goto done;
                case FieldDecl:
                    markers = ["OnField", "OnMember", "OnDecl", "OnAny"];
                    goto done;
                case StructDecl or ClassDecl or EnumDecl:
                    markers = ["OnType", "OnTypeLike", "OnTopLevel", "OnDecl", "OnAny"];
                    goto done;
                case InterfaceDecl:
                    markers = ["OnInterface", "OnTypeLike", "OnTopLevel", "OnDecl", "OnAny"];
                    goto done;
                case ExtendDecl:
                    markers = ["OnExtend", "OnTopLevel", "OnAny"];
                    goto done;
                case Param:
                    markers = ["OnParameter", "OnDecl", "OnAny"];
                    goto done;
                case Module:
                    markers = ["OnModule", "OnAny"];
                    goto done;
            }
        }
        done:
        _ = text;
        return AttributeTypeItems(model, markers, from);
    }

    private static string[]? TryAttributeFallback(string text, int offset)
    {
        var lineStart = offset;
        while (lineStart > 0 && text[lineStart - 1] != '\n') lineStart--;
        var before = text[lineStart..offset].TrimStart();
        if (!before.StartsWith('@') || before.Contains('{') || before.Contains('(')) return null;
        var rest = before[1..];
        if (!rest.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '.')) return null;
        return ["OnFunction", "OnCallable", "OnType", "OnTypeLike", "OnField", "OnMethod", "OnModule", "OnTopLevel", "OnDecl", "OnAny"];
    }

    private static IReadOnlyList<CompletionItem> AttributeTypeItems(
        SemanticModel model, string[] admittingMarkers, ModuleSymbol? from)
    {
        var markerSet = new HashSet<string>(admittingMarkers, StringComparer.Ordinal);
        var core = model.Compilation.FindModule(["std", "core"]);
        var items = new List<CompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        IEnumerable<Symbol> Candidates()
        {
            if (from is not null)
                foreach (var s in from.Members.Symbols) yield return s;
            if (core is not null)
                foreach (var s in core.Members.Symbols) yield return s;
            if (model.Compilation.Prelude is { } prelude)
                foreach (var s in prelude.Members.Symbols) yield return s;
        }

        foreach (var raw in Candidates())
        {
            var target = Unwrap(raw);
            if (target is not TypeSymbol { Kind: TypeSymbolKind.Struct, Declaration: StructDecl sdecl } ts) continue;
            if (from is not null && !model.Compilation.Visible(ts, from)) continue;
            if (!MatchesAnyMarker(model, ts, sdecl, core, markerSet)) continue;
            if (!seen.Add(ts.Name)) continue;

            items.Add(new CompletionItem
            {
                Label = ts.Name,
                Kind = CompletionItemKind.Struct,
                Detail = "attribute",
                LabelDetails = new CompletionItemLabelDetails { Detail = " attribute", Description = "std.core" },
                Documentation = Documentation(model, ts),
                SortText = $"0_{ts.Name}",
                FilterText = ts.Name,
            });
        }
        return items;
    }

    private static bool MatchesAnyMarker(
        SemanticModel model, TypeSymbol ts, StructDecl sdecl, ModuleSymbol? core, HashSet<string> markerSet)
    {
        foreach (var ifaceNode in sdecl.Interfaces)
        {
            if (ifaceNode is NamedType nt && nt.Path.Length > 0 && markerSet.Contains(nt.Path[^1]))
                return true;
        }
        if (core is not null && model.Types.Satisfies is { } satisfies)
        {
            foreach (var name in markerSet)
            {
                if (core.Members.LookupLocal(name) is TypeSymbol marker && satisfies(new NamedRef(ts), marker))
                    return true;
            }
        }
        return false;
    }

    private static IReadOnlyList<CompletionItem>? Sanitize(IReadOnlyList<CompletionItem>? items)
    {
        if (items is null || items.Count == 0) return items;
        List<CompletionItem>? cleaned = null;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (ContainsMarker(item.Label) || ContainsMarker(item.InsertText) || ContainsMarker(item.FilterText))
            {
                if (cleaned is null)
                {
                    cleaned = new List<CompletionItem>(items.Count - 1);
                    for (var j = 0; j < i; j++) cleaned.Add(items[j]);
                }
                continue;
            }
            cleaned?.Add(item);
        }
        return cleaned ?? items;
    }

    private static bool ContainsMarker(string? s) =>
        !string.IsNullOrEmpty(s) && s.Contains(Marker, StringComparison.Ordinal);

    private static bool IsDeclarationNameSite(IReadOnlyList<Node> nodes, int offset)
    {
        for (var i = nodes.Count - 1; i >= 0; i--)
        {
            switch (nodes[i])
            {
                case Expr:
                case TypeNode:
                case Block:
                case ImportDecl:
                case StructInitField:
                    return false;
                case INamedDecl decl:
                    return ContainsMarker(decl.Name)
                        || (decl.NameSpan.File.IsValid && offset >= decl.NameSpan.Start && offset <= decl.NameSpan.End);
            }
        }
        return false;
    }

    private static MemberExpr? MemberContext(IReadOnlyList<Node> nodes, int offset)
    {
        for (var i = nodes.Count - 1; i >= 0; i--)
            if (nodes[i] is MemberExpr member)
                return offset > member.Target.Span.End ? member : null;

        return null;
    }

    private static ImportDecl? ImportContext(IReadOnlyList<Node> nodes)
    {
        for (var i = nodes.Count - 1; i >= 0; i--)
            if (nodes[i] is ImportDecl import)
                return import;
        return null;
    }

    private static StructInitExpr? StructInitContext(IReadOnlyList<Node> nodes, int offset)
    {
        for (var i = nodes.Count - 1; i >= 0; i--)
        {
            if (nodes[i] is StructInitField field)
            {
                // Cursor past field name into '= <value>' expects a value/scope expression, not a field name.
                if (!field.IsShorthand && offset > field.NameSpan.End)
                    return null;
                continue;
            }
            if (nodes[i] is StructInitExpr init && offset > init.NameSpan.End)
                return init;
        }
        return null;
    }

    /// <summary>The field-name position of <c>p with { | }</c>: the fields of the type of <c>p</c>
    /// that the braces do not write yet. A position after a field's <c>=</c> is a value.</summary>
    private static (TypeSymbol Type, HashSet<string> Used)? WithContext(
        SemanticModel model, IReadOnlyList<Node> nodes, int offset)
    {
        for (var i = nodes.Count - 1; i >= 0; i--)
        {
            if (nodes[i] is WithField field)
            {
                if (offset > field.NameSpan.End) return null;
                continue;
            }

            if (nodes[i] is not WithExpr with || offset <= with.Target.Span.End) continue;

            var type = model.Types.TypeOf(with.Target);
            if (type is Optional optional) type = optional.Inner;
            var typeSym = type switch
            {
                NamedRef n => n.Symbol,
                GenericInstance g => g.Definition,
                _ => null,
            };
            if (typeSym is null) return null;

            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var written in with.Fields)
                if (written.Path.Length == 1 && !written.Path[0].Contains(Marker, StringComparison.Ordinal))
                    used.Add(written.Path[0]);
            return (typeSym, used);
        }

        return null;
    }

    private static IReadOnlyList<CompletionItem> ImportItems(
        SemanticModel model, ImportDecl import, IReadOnlyList<Node> nodes, ModuleSymbol? from, int offset, string? stdlibRoot)
    {
        var items = new List<CompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var basePath = from is not null && model.Compilation.TryResolveImportPath(from, import.Path, out var resolved)
            ? resolved : import.Path;

        if (nodes.Any(n => n is ImportSelective))
        {
            var prefix = new List<string>(basePath);
            ImportSubgroup? activeSubgroup = null;
            foreach (var n in nodes)
            {
                if (n is ImportSubgroup sub && offset >= sub.BraceSpan.Start && offset <= sub.BraceSpan.End)
                {
                    prefix.AddRange(sub.Path);
                    activeSubgroup = sub;
                }
            }
            var prefixArr = prefix.ToArray();
            var target = model.Compilation.FindModule(prefixArr);

            var existing = new HashSet<string>(StringComparer.Ordinal);
            IReadOnlyList<ImportNode> currentItems = activeSubgroup?.Items
                ?? (import.Clause as ImportSelective)?.EffectiveItems()
                ?? [];
            foreach (var node in currentItems)
            {
                if (node is ImportSubgroup g && g.Path.Length > 0 && !g.Path[0].Contains(Marker, StringComparison.Ordinal))
                    existing.Add(g.Path[0]);
                else if (node is ImportLeaf l && l.Path.Length == 1 && !l.Path[0].Contains(Marker, StringComparison.Ordinal))
                    existing.Add(l.Path[0]);
            }

            if (target is not null)
            {
                if (!existing.Contains("self") && seen.Add("self"))
                {
                    items.Add(new CompletionItem
                    {
                        Label = "self",
                        Kind = CompletionItemKind.Module,
                        Detail = target.FullName,
                        LabelDetails = new CompletionItemLabelDetails { Detail = " self module", Description = target.FullName },
                        SortText = "0_self",
                        FilterText = "self",
                    });
                }

                foreach (var sym in MemberFacts.OfModule(target, from))
                {
                    if (sym is ErrorSymbol || existing.Contains(sym.Name) || !seen.Add(sym.Name)) continue;
                    items.Add(BuildItem(model, sym, sym.Name, target.FullName, "0", allowSnippet: false));
                }
            }

            foreach (var subModItem in ImportModuleItems(model, prefixArr, stdlibRoot))
            {
                if (existing.Contains(subModItem.Label) || !seen.Add(subModItem.Label)) continue;
                items.Add(subModItem);
            }
            return items;
        }

        // Complete next module segment (or full module name) in `import a.b.$`.
        var cleanCount = basePath.Length > 0 && basePath[^1].Contains(Marker, StringComparison.Ordinal)
            ? basePath.Length - 1
            : basePath.Length;
        return ImportModuleItems(model, basePath[..cleanCount], stdlibRoot);
    }

    private static string[]? TryImportPathFallback(string text, int offset)
    {
        var lineStart = offset;
        while (lineStart > 0 && text[lineStart - 1] != '\n' && text[lineStart - 1] != ';' && text[lineStart - 1] != '{' && text[lineStart - 1] != '}')
            lineStart--;

        var seg = text[lineStart..offset].TrimStart();
        if (seg.StartsWith("pub ", StringComparison.Ordinal))
            seg = seg[4..].TrimStart();
        if (!seg.StartsWith("import", StringComparison.Ordinal))
            return null;
        if (seg.Length > 6 && char.IsLetterOrDigit(seg[6]))
            return null;

        var rest = seg[6..].TrimStart();
        if (rest.Length == 0)
            return [];

        // If selective '{ ... }' opened, let ImportContext or selective fallback handle exports; for paths, take segments before trailing dot/ident.
        if (rest.Contains('{'))
            return null;

        var parts = rest.Split('.');
        if (parts.Length == 0) return [];
        var last = parts[^1].Trim();
        var segCount = rest.EndsWith('.') ? parts.Length - 1 : parts.Length - 1;
        var outSegs = new List<string>(segCount);
        for (var i = 0; i < segCount; i++)
        {
            var p = parts[i].Trim();
            if (p.Length == 0) return null;
            outSegs.Add(p);
        }
        _ = last;
        return outSegs.ToArray();
    }

    private static IReadOnlyList<CompletionItem> ImportModuleItems(
        SemanticModel model, string[] cleanSegs, string? stdlibRoot)
    {
        var items = new List<CompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cleanCount = cleanSegs.Length;
        var prefix = cleanCount > 0 ? string.Join('.', cleanSegs) + "." : "";

        foreach (var mod in model.Compilation.Modules)
        {
            var full = mod.FullName;
            if (full.Length == 0 || !full.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var rest = full[prefix.Length..];
            if (rest.Length == 0) continue;
            var dot = rest.IndexOf('.');
            var seg = dot < 0 ? rest : rest[..dot];
            if (!seen.Add(seg)) continue;

            items.Add(new CompletionItem
            {
                Label = seg,
                Kind = CompletionItemKind.Module,
                Detail = dot < 0 ? full : "package",
                LabelDetails = new CompletionItemLabelDetails
                {
                    Detail = dot < 0 ? " module" : " package",
                    Description = full,
                },
                SortText = $"0_{seg}",
                FilterText = seg,
            });
        }

        // Also scan unloaded standard library modules on disk under stdlibRoot (e.g. 'import std.$' -> 'os', 'io').
        if (!string.IsNullOrEmpty(stdlibRoot) && (cleanCount == 0 || cleanSegs[0] == "std"))
        {
            var dir = stdlibRoot;
            if (cleanCount == 0)
            {
                if (Directory.Exists(Path.Combine(dir, "std")) && seen.Add("std"))
                {
                    items.Add(new CompletionItem
                    {
                        Label = "std",
                        Kind = CompletionItemKind.Module,
                        Detail = "package",
                        LabelDetails = new CompletionItemLabelDetails { Detail = " package", Description = "std" },
                        SortText = "0_std",
                        FilterText = "std",
                    });
                }
            }
            else
            {
                var relDir = Path.Combine([dir, .. cleanSegs]);
                if (Directory.Exists(relDir))
                {
                    foreach (var subDir in Directory.EnumerateDirectories(relDir))
                    {
                        var seg = Path.GetFileName(subDir);
                        if (string.IsNullOrEmpty(seg) || seg.StartsWith('.') || !seen.Add(seg)) continue;
                        var full = prefix + seg;
                        items.Add(new CompletionItem
                        {
                            Label = seg,
                            Kind = CompletionItemKind.Module,
                            Detail = "package",
                            LabelDetails = new CompletionItemLabelDetails { Detail = " package", Description = full },
                            SortText = $"1_{seg}",
                            FilterText = seg,
                        });
                    }
                    foreach (var file in Directory.EnumerateFiles(relDir, "*.lyr"))
                    {
                        var seg = Path.GetFileNameWithoutExtension(file);
                        if (string.IsNullOrEmpty(seg) || seg == "lib" || !seen.Add(seg)) continue;
                        var full = prefix + seg;
                        items.Add(new CompletionItem
                        {
                            Label = seg,
                            Kind = CompletionItemKind.Module,
                            Detail = full,
                            LabelDetails = new CompletionItemLabelDetails { Detail = " module", Description = full },
                            SortText = $"1_{seg}",
                            FilterText = seg,
                        });
                    }
                }
            }
        }
        return items;
    }

    private static IReadOnlyList<CompletionItem>? StructInitItems(
        SemanticModel model, StructInitExpr init, ModuleSymbol? from, bool snippetSupport)
    {
        var typeSym = model.Types.TypeOf(init) switch
        {
            NamedRef n => n.Symbol,
            GenericInstance g => g.Definition,
            _ => ResolveInitTypeFallback(model, init.Path, from),
        };
        if (typeSym is null) return null;

        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in init.Fields)
            if (!f.Name.Contains(Marker, StringComparison.Ordinal))
                used.Add(f.Name);

        return StructInitItemsForType(model, typeSym, used, from, snippetSupport);
    }

    private static IReadOnlyList<CompletionItem> StructInitItemsForType(
        SemanticModel model, TypeSymbol typeSym, HashSet<string> used, ModuleSymbol? from, bool snippetSupport)
    {
        var items = new List<CompletionItem>();
        foreach (var sym in typeSym.Members.Symbols)
        {
            if (sym is not FieldSymbol field || used.Contains(field.Name)) continue;
            if (from is not null && !model.Compilation.Visible(field, from)) continue;
            var sig = SignatureDetail(model, field);
            var insertText = snippetSupport ? $"{field.Name} = $1" : $"{field.Name} = ";
            items.Add(new CompletionItem
            {
                Label = field.Name,
                Kind = CompletionItemKind.Field,
                Detail = typeSym.Name,
                LabelDetails = new CompletionItemLabelDetails { Detail = sig, Description = typeSym.Name },
                Documentation = Documentation(model, field),
                SortText = $"0_{field.Name}",
                FilterText = field.Name,
                InsertText = insertText,
                InsertTextFormat = snippetSupport ? 2 : null,
            });
        }
        return items;
    }

    private static TypeSymbol? CallInitializerTarget(SemanticModel model, IReadOnlyList<Node> nodes, int offset)
    {
        for (var i = nodes.Count - 1; i >= 1; i--)
        {
            if (nodes[i] is LambdaExpr && nodes[i - 1] is CallExpr call && offset > call.Callee.Span.End)
            {
                var calleeType = model.Types.TypeOf(call.Callee);
                if (calleeType is NonValueType { Symbol: TypeSymbol t })
                    return t;
                if (call.Callee is IdentifierExpr id)
                    return ResolveInitTypeFallback(model, [id.Name], null);
            }
        }
        return null;
    }

    private static (TypeSymbol Type, HashSet<string> Used)? TryStructInitFallback(
        SemanticModel model, string text, int offset, ModuleSymbol? from)
    {
        var i = Math.Min(offset, text.Length);
        var paren = 0;
        var brace = 0;
        var crossedComma = false;
        var sawEqInCurrentSegment = false;
        var openBrace = -1;

        while (i > 0)
        {
            i--;
            var ch = text[i];
            if (ch == ')') paren++;
            else if (ch == '(')
            {
                if (paren == 0) return null;
                paren--;
            }
            else if (ch == '}') brace++;
            else if (ch == '{')
            {
                if (brace > 0)
                {
                    brace--;
                    continue;
                }
                openBrace = i;
                break;
            }
            else if (paren == 0 && brace == 0 && !crossedComma)
            {
                if (ch == '=' || ch == ';' || ch == ':')
                    sawEqInCurrentSegment = true;
                else if (ch == ',')
                    crossedComma = true;
            }
        }

        if (openBrace < 0 || sawEqInCurrentSegment) return null;

        // Parse '<mod>.<Type>' (skipping whitespace & optional '<...>' type args) directly before '{'.
        var end = openBrace;
        while (end > 0 && char.IsWhiteSpace(text[end - 1])) end--;
        if (end > 0 && text[end - 1] == '>')
        {
            var depth = 0;
            while (end > 0)
            {
                end--;
                if (text[end] == '>') depth++;
                else if (text[end] == '<')
                {
                    depth--;
                    if (depth == 0) break;
                }
            }
            while (end > 0 && char.IsWhiteSpace(text[end - 1])) end--;
        }

        var pathStart = end;
        while (pathStart > 0 && (char.IsLetterOrDigit(text[pathStart - 1]) || text[pathStart - 1] == '_' || text[pathStart - 1] == '.'))
            pathStart--;
        if (pathStart >= end) return null;

        var rawPath = text[pathStart..end];
        if (rawPath is "if" or "else" or "while" or "for" or "match" or "fn" or "struct" or "class" or "enum" or "interface" or "extend" or "comptime")
            return null;

        // A name before a brace is a literal's type only where a value can stand. After '):' it is
        // the type a function returns and the brace opens its body, and after the word that
        // declares a type or a function it names what the brace is the body of.
        if (StandsInTypeOrDeclarationPosition(text, pathStart)) return null;

        var segs = rawPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var typeSym = ResolveInitTypeFallback(model, segs, from);
        if (typeSym is null || (typeSym.Kind != TypeSymbolKind.Struct && typeSym.Kind != TypeSymbolKind.Class))
            return null;

        // Collect already-assigned field identifiers inside '{ ...offset }'.
        var used = new HashSet<string>(StringComparer.Ordinal);
        var inside = text[(openBrace + 1)..Math.Min(offset, text.Length)];
        var depthB = 0;
        var depthP = 0;
        var segStart = 0;
        for (var k = 0; k <= inside.Length; k++)
        {
            var atEnd = k == inside.Length;
            var c = atEnd ? ',' : inside[k];
            if (!atEnd)
            {
                if (c == '(') depthP++;
                else if (c == ')' && depthP > 0) depthP--;
                else if (c == '{') depthB++;
                else if (c == '}' && depthB > 0) depthB--;
            }
            if ((atEnd || (c == ',' && depthB == 0 && depthP == 0)))
            {
                var part = inside[segStart..k];
                var eq = part.IndexOf('=');
                if (eq > 0)
                {
                    var fname = part[..eq].Trim();
                    if (fname.Length > 0 && fname.All(ch => char.IsLetterOrDigit(ch) || ch == '_'))
                        used.Add(fname);
                }
                segStart = k + 1;
            }
        }

        return (typeSym, used);
    }

    private static bool StandsInTypeOrDeclarationPosition(string text, int pathStart)
    {
        var i = pathStart;
        while (i > 0 && char.IsWhiteSpace(text[i - 1])) i--;
        if (i == 0) return false;
        if (text[i - 1] == ':')
        {
            // '): Point {' is a return type, ':: Greeter {' a conformance; 'connect(p: Point { … })'
            // is a named argument and its value is a literal.
            var before = i - 1;
            while (before > 0 && char.IsWhiteSpace(text[before - 1])) before--;
            return before > 0 && text[before - 1] is ')' or ':';
        }

        var wordEnd = i;
        while (i > 0 && (char.IsLetterOrDigit(text[i - 1]) || text[i - 1] == '_')) i--;
        return text[i..wordEnd] is "struct" or "class" or "enum" or "interface" or "extend" or "fn" or "type" or "macro";
    }

    private static TypeSymbol? ResolveInitTypeFallback(SemanticModel model, string[] path, ModuleSymbol? from)
    {
        if (path.Length == 0) return null;
        var sym = from?.Members.Lookup(path[0])
            ?? model.Compilation.PreludeMember(path[0]);
        for (var i = 1; i < path.Length && sym is not null; i++)
        {
            sym = Unwrap(sym);
            sym = sym is ModuleSymbol m ? m.Members.LookupLocal(path[i]) : null;
        }
        sym = sym is null ? null : Unwrap(sym);
        return sym as TypeSymbol;
    }

    private static IReadOnlyList<ModuleSymbol>? LocalImportsAt(
        SemanticModel model, IReadOnlyList<Node> nodes, int offset)
    {
        List<ModuleSymbol>? mods = null;
        foreach (var node in nodes)
        {
            if (node is not Block block) continue;
            foreach (var stmt in block.Statements)
            {
                if (stmt.Span.End > offset) break;
                if (stmt is ImportStmt imp)
                {
                    mods ??= [];
                    mods.AddRange(model.Types.LocalImportModules(imp.Import));
                }
            }
        }
        return mods;
    }

    private static IReadOnlyList<CompletionItem>? InstanceItems(
        SemanticModel model, LyrType receiver, ModuleSymbol? from, bool snippetSupport,
        IReadOnlyList<ModuleSymbol>? localImports = null, ExpectedRanking? ranking = null)
    {
        var definition = receiver switch
        {
            NamedRef named => named.Symbol,
            GenericInstance generic => generic.Definition,
            PrimitiveType primitive =>
                model.Compilation.Builtins.LookupLocal(TypeFacts.Display(primitive)) as TypeSymbol,
            _ => null,
        };

        if (definition is null) return null;

        var members = MemberFacts.OfInstance(model.Compilation, model.Binding, definition, from, localImports);
        // Through a pointer the fields of what it points at are reached too; its own are private.
        if (PointerTypes.TryRead(receiver, out var element, out _))
        {
            var own = members.Where(m => m.Symbol is not FieldSymbol).ToList();
            var fields = TypeFacts.SymbolOf(element) is { Kind: TypeSymbolKind.Struct } held && !PointerTypes.IsPointer(held)
                ? MemberFacts.OfInstance(model.Compilation, model.Binding, held, from, localImports)
                    .Where(m => m.Symbol is FieldSymbol && own.All(o => o.Symbol.Name != m.Symbol.Name))
                : [];
            members = [.. own, .. fields];
        }

        return Items(
            model,
            members,
            PointerTypes.Shown(definition),
            snippetSupport,
            isMember: true,
            ranking,
            receiver: receiver);
    }

    private static IReadOnlyList<CompletionItem> Items(
        SemanticModel model, IEnumerable<MemberCandidate> candidates, string owner, bool snippetSupport, bool isMember,
        ExpectedRanking? ranking = null, LyrType? receiver = null, TypeSymbol? ownerType = null)
    {
        var items = new List<CompletionItem>();
        foreach (var candidate in candidates)
        {
            var detail = Detail(candidate, owner);
            var band = candidate.Source switch
            {
                MemberSource.Own => candidate.Symbol is FieldSymbol ? "0" : "1",
                MemberSource.Extension => "3",
                MemberSource.InterfaceDefault => "3",
                _ => "2",
            };
            var item = BuildItem(model, candidate.Symbol, candidate.Symbol.Name, detail, band, snippetSupport, isMember);
            items.Add(ranking?.Rank(item, candidate.Symbol, receiver, ownerType) ?? item);
        }
        return items;
    }

    internal static CompletionItem BuildItem(
        SemanticModel model, Symbol symbol, string label, string detail, string sortBand, bool allowSnippet, bool isMember = false)
    {
        var target = Unwrap(symbol);
        var sig = SignatureDetail(model, target);
        string? insertText = null;
        int? insertFormat = null;
        string[]? commitChars = null;

        if (target is FunctionSymbol fn)
        {
            if (allowSnippet)
            {
                var hasParams = fn.Declaration is FunctionDecl { Parameters.Length: > 0 };
                insertText = hasParams ? $"{label}($1)$0" : $"{label}()";
                insertFormat = 2;
                commitChars = ["."];
            }
            else
            {
                commitChars = [".", "("];
            }
        }
        else if (target is LocalSymbol or ParameterSymbol or FieldSymbol or ModuleSymbol or TypeSymbol)
        {
            commitChars = ["."];
        }

        return new CompletionItem
        {
            Label = label,
            Kind = KindOf(target, isMember),
            Detail = detail,
            LabelDetails = sig is not null || detail.Length > 0
                ? new CompletionItemLabelDetails { Detail = sig, Description = detail }
                : null,
            Documentation = Documentation(model, target),
            SortText = $"{sortBand}_{label}",
            FilterText = label,
            InsertText = insertText,
            InsertTextFormat = insertFormat,
            CommitCharacters = commitChars,
        };
    }

    internal static Symbol Unwrap(Symbol symbol)
    {
        while (symbol is ImportBindingSymbol { Target: { } next })
            symbol = next;
        return symbol;
    }

    internal static string? SignatureDetail(SemanticModel model, Symbol symbol) => symbol switch
    {
        LocalSymbol l => $": {TypeFacts.Display(l.Type)}",
        ParameterSymbol p => $": {TypeFacts.Display(p.Type)}",
        FieldSymbol { Declaration: FieldDecl fd } when fd.Type.Span.File.IsValid =>
            $": {Flat(model.Compilation.Sources.Slice(fd.Type.Span).ToString())}",
        FunctionSymbol { Declaration: FunctionDecl fd } => FunctionSigDetail(model.Compilation.Sources, fd),
        GlobalSymbol { Declaration: GlobalBindingDecl { Binding.Type: { } gt } } when gt.Span.File.IsValid =>
            $": {Flat(model.Compilation.Sources.Slice(gt.Span).ToString())}",
        GlobalSymbol g => $": {TypeFacts.Display(model.Types.TypeOfGlobal(g))}",
        TypeSymbol ts => ts.Kind switch
        {
            TypeSymbolKind.Struct => " struct",
            TypeSymbolKind.Enum => " enum",
            TypeSymbolKind.Interface => " interface",
            TypeSymbolKind.Class => " class",
            TypeSymbolKind.Alias => " type",
            _ => " builtin",
        },
        EnumVariantSymbol { Declaration: EnumVariant ev } => VariantDetail(model.Compilation.Sources, ev),
        ModuleSymbol => " module",
        _ => null,
    };

    private static string FunctionSigDetail(SourceManager sm, FunctionDecl fd)
    {
        var ps = fd.Parameters
            .Where(p => p.Span.File.IsValid)
            .Select(p => Flat(sm.Slice(p.Span).ToString()));
        var ret = fd.ReturnType is { } r && r.Span.File.IsValid
            ? $" -> {Flat(sm.Slice(r.Span).ToString())}"
            : "";
        return $"({string.Join(", ", ps)}){ret}";
    }

    private static string VariantDetail(SourceManager sm, EnumVariant ev)
    {
        if (ev.TupleFields is { Length: > 0 } tf)
            return $"({string.Join(", ", tf.Where(t => t.Span.File.IsValid).Select(t => Flat(sm.Slice(t.Span).ToString())))})";
        if (ev.StructFields is { Length: > 0 } sf)
            return $" {{ {string.Join(", ", sf.Select(f => f.Name))} }}";
        return " variant";
    }

    private static string Flat(string text) =>
        string.Join(' ', text.Split(['\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));

    private static string Detail(MemberCandidate candidate, string owner) => candidate.Source switch
    {
        MemberSource.Extension => $"extension on {owner}",
        MemberSource.InterfaceDefault => "interface default",
        _ => owner,
    };

    internal static MarkupContent? Documentation(SemanticModel model, Symbol symbol)
    {
        var target = Unwrap(symbol);
        if (target.Declaration is not { } declaration) return null;
        if (model.Documentation.Of(declaration) is not { } text) return null;
        return new MarkupContent { Value = text };
    }

    internal static CompletionItemKind KindOf(Symbol symbol, bool isMember = false) => symbol switch
    {
        ImportBindingSymbol import => KindOf(import.Target, isMember),

        FieldSymbol => CompletionItemKind.Field,
        LocalSymbol or ParameterSymbol => CompletionItemKind.Variable,
        FunctionSymbol => isMember ? CompletionItemKind.Method : CompletionItemKind.Function,
        EnumVariantSymbol => CompletionItemKind.EnumMember,
        GlobalSymbol => CompletionItemKind.Constant,
        ModuleSymbol => CompletionItemKind.Module,

        GenericParamSymbol => CompletionItemKind.Interface,

        TypeSymbol { Kind: TypeSymbolKind.Struct } => CompletionItemKind.Struct,
        TypeSymbol { Kind: TypeSymbolKind.Enum } => CompletionItemKind.Enum,
        TypeSymbol { Kind: TypeSymbolKind.Interface } => CompletionItemKind.Interface,
        TypeSymbol => CompletionItemKind.Class,

        _ => CompletionItemKind.Variable,
    };

    private static ModuleSymbol? EnclosingModule(SemanticModel model, FileId file)
    {
        foreach (var module in model.Compilation.Modules)
            if (model.Compilation.AstOf(module).Span.File == file)
                return module;

        return null;
    }
}
