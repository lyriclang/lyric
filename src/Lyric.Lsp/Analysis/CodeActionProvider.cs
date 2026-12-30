using System.Text;
using Lyric.AST;
using Lyric.Core;
using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Lsp.Analysis;

/// <summary>
/// Quick fixes, compiler suggestions, stub generation, and source code actions
/// (<c>source.organizeImports</c>, <c>source.removeUnused</c>, <c>source.fixAll</c>).
/// </summary>
public static class CodeActionProvider
{
    public static IReadOnlyList<CodeAction> At(
        string path, string uri, Protocol.Range range, SourceManager sources, IReadOnlyList<Diagnostic> findings,
        AnalysisSnapshot? snapshot, string? toolVersion) =>
        At(path, uri, range, sources, findings, snapshot, toolVersion, index: null, onlyKinds: null);

    public static IReadOnlyList<CodeAction> At(
        string path, string uri, Protocol.Range range, SourceManager sources, IReadOnlyList<Diagnostic> findings,
        AnalysisSnapshot? snapshot, string? toolVersion, WorkspaceSymbolIndex? index,
        IReadOnlyList<string>? onlyKinds = null, IReadOnlyList<LspDiagnostic>? requested = null,
        AnalysisService.CachedSyntax? syntax = null, Func<string, int?>? versionOf = null,
        IReadOnlyList<AnalysisSnapshot>? compilations = null, bool disabledSupport = false)
    {
        // The syntax of the buffer as it is now: what an import is placed by and organized from. The
        // snapshot's own tree stands in only where its text is the one the findings are about.
        var current = syntax is not null
            ? (syntax.Sources, syntax.File, syntax.Root)
            : snapshot is not null && ReferenceEquals(snapshot.Sources, sources)
                ? (snapshot.Sources, snapshot.File, snapshot.Root)
                : ((SourceManager, FileId, Module)?)null;

        var actions = new List<CodeAction>();
        var safeEditsInFile = new List<TextEdit>();
        var seenMatches = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        var seenMissingImpls = new HashSet<Decl>(ReferenceEqualityComparer.Instance);
        var wantsQuickFix = KindAllowed("quickfix", onlyKinds);

        foreach (var finding in findings)
        {
            var at = SpanMapper.ToVisibleRange(sources, finding.Span);
            var shown = DiagnosticMapper.Map(sources, finding, toolVersion);

            // The client says which diagnostics it asks about; the lines they stand on are not the
            // question when two findings share one. The source actions below work on the whole file
            // and are not narrowed by it — the edits they collect are gathered here for every finding.
            var inRange = !(at.End.Line < range.Start.Line || at.Start.Line > range.End.Line)
                && (requested is not { Count: > 0 } || Requested(requested, shown));

            foreach (var note in finding.Notes ?? [])
            {
                if (note.Fix is not { } fix || !fix.Span.File.IsValid) continue;
                var fixPath = sources.GetPath(fix.Span.File);
                var isSameFile = DocumentUri.PathComparer.Equals(fixPath, path);
                var editRange = SpanMapper.ToRange(sources, fix.Span);
                if (isSameFile && fix.Applicability == Applicability.Safe)
                    safeEditsInFile.Add(new TextEdit { Range = editRange, NewText = fix.Text });

                if (!inRange || !wantsQuickFix) continue;
                actions.Add(new CodeAction
                {
                    Title = note.Message,
                    Kind = "quickfix",
                    Diagnostics = [shown],
                    IsPreferred = fix.Applicability == Applicability.Safe,
                    Edit = Edit(isSameFile ? uri : DocumentUri.FromFilePath(fixPath),
                        editRange, fix.Text),
                });
            }

            if (!inRange || !wantsQuickFix) continue;

            if (finding.Code == "LYR-SEM0050"
                && snapshot is not null && ReferenceEquals(snapshot.Sources, sources)
                && BuildMissingMatchArmsAction(uri, snapshot, finding, shown, seenMatches) is { } matchAction)
            {
                actions.Add(matchAction);
            }

            if (finding.Code == "LYR-SEM0215"
                && snapshot is not null && ReferenceEquals(snapshot.Sources, sources)
                && BuildNamingRenameAction(path, uri, snapshot, finding, shown, compilations ?? [], versionOf) is { } renameAction)
            {
                actions.Add(renameAction);
            }

            if (finding.Code is "LYR-SEM0020" or "LYR-SEM0042"
                && snapshot is not null && ReferenceEquals(snapshot.Sources, sources)
                && BuildImplementMethodsAction(uri, snapshot, finding, shown, seenMissingImpls) is { } implAction)
            {
                actions.Add(implAction);
            }

            if (index is not null
                && finding.Code is "LYR-SEM0002" or "LYR-RES0002" or "LYR-SEM0011"
                && finding.Span.File.IsValid)
            {
                var unresolved = UnresolvedSymbolName(sources.Slice(finding.Span).ToString());
                if (unresolved.Length > 0)
                {
                    foreach (var exp in index.FindExportsByName(unresolved))
                    {
                        var insertPos = current is var (inSources, inFile, inRoot)
                            ? ImportPlacement.InsertPosition(inSources, inFile, inRoot)
                            : new Position { Line = 0, Character = 0 };
                        var importLine = $"import {exp.ModuleName} {{ {exp.Name} }};\n";
                        actions.Add(new CodeAction
                        {
                            Title = $"Import '{exp.Name}' from {exp.ModuleName}",
                            Kind = "quickfix",
                            Diagnostics = [shown],
                            IsPreferred = false,
                            Edit = Edit(uri, new Protocol.Range { Start = insertPos, End = insertPos }, importLine),
                        });
                    }
                }
            }

            if (DiagnosticCatalog.Entries.TryGetValue(finding.Code, out var entry) && entry.Lint is { } lint
                && snapshot is not null && ReferenceEquals(snapshot.Sources, sources))
            {
                var text = sources.GetText(snapshot.File);
                if (Allowing(snapshot, finding.Span.Start) is { } declaration)
                {
                    var lineStart = text.LastIndexOf('\n', Math.Max(0, declaration.Span.Start - 1)) + 1;
                    var indent = text[lineStart..declaration.Span.Start];
                    if (indent.All(c => c is ' ' or '\t'))
                    {
                        var where = SpanMapper.ToRange(sources, new Span(snapshot.File, lineStart, lineStart));
                        actions.Add(new CodeAction
                        {
                            Title = $"allow '{lint}' in this declaration (@Allow(\"{lint}\"))",
                            Kind = "quickfix",
                            Diagnostics = [shown],
                            IsPreferred = false,
                            Edit = Edit(uri, where, $"{indent}@Allow(\"{lint}\")\n"),
                        });
                    }
                }
                if (snapshot.Root.Header is { } header && finding.Span.File == snapshot.File)
                {
                    var moduleTarget = header.Span; // at the first '@' of its attributes
                    var lineStart = text.LastIndexOf('\n', Math.Max(0, moduleTarget.Start - 1)) + 1;
                    var indent = text[lineStart..moduleTarget.Start];
                    if (indent.All(c => c is ' ' or '\t'))
                    {
                        var where = SpanMapper.ToRange(sources, new Span(snapshot.File, lineStart, lineStart));
                        actions.Add(new CodeAction
                        {
                            Title = $"allow '{lint}' in this module (@Allow(\"{lint}\"))",
                            Kind = "quickfix",
                            Diagnostics = [shown],
                            IsPreferred = false,
                            Edit = Edit(uri, where, $"{indent}@Allow(\"{lint}\")\n"),
                        });
                    }
                }
            }
        }

        if (KindAllowed("source.organizeImports", onlyKinds)
            && current is var (orgSources, orgFile, orgRoot)
            && OrganizeImportsAction(uri, orgSources, orgFile, orgRoot) is { } organize)
        {
            actions.Add(organize);
        }

        if (KindAllowed("source.removeUnused", onlyKinds)
            && RemoveUnusedAction(path, uri, sources, findings, snapshot) is { } removeUnused)
        {
            actions.Add(removeUnused);
        }

        if (KindAllowed("source.fixAll", onlyKinds)
            && safeEditsInFile.Count >= 1 && NonOverlapping(safeEditsInFile) is { } batch)
        {
            actions.Add(new CodeAction
            {
                Title = "Apply all safe quick fixes in file",
                Kind = "source.fixAll",
                IsPreferred = false,
                Edit = WorkspaceEdits.Build(uri, batch, null),
            });
        }

        // Refactorings are asked for with a selection or a cursor on a name, never by a finding, and
        // computed only when the request can want one of them.
        if (snapshot is not null && ReferenceEquals(snapshot.Sources, sources)
            && (KindAllowed(RefactorActions.ExtractKind, onlyKinds) || KindAllowed(RefactorActions.ExtractFunctionKind, onlyKinds) || KindAllowed(RefactorActions.InlineKind, onlyKinds)))
            actions.AddRange(RefactorActions.At(snapshot, uri, range, onlyKinds, disabledSupport));

        return versionOf is null
            ? actions
            : actions.Select(a => a.Edit is null ? a : a with { Edit = WorkspaceEdits.Reshape(a.Edit, versionOf) }).ToList();
    }

    /// <summary>The actions that need no analysis: they are computed on the syntax of the buffer as
    /// it is now, so they are right while the findings still are those of an older text.</summary>
    public static IReadOnlyList<CodeAction> OfSyntax(
        string uri, AnalysisService.CachedSyntax syntax, IReadOnlyList<string>? onlyKinds,
        Func<string, int?>? versionOf = null)
    {
        if (!KindAllowed("source.organizeImports", onlyKinds)
            || OrganizeImportsAction(uri, syntax.Sources, syntax.File, syntax.Root) is not { } organize)
            return [];
        return [versionOf is null || organize.Edit is null ? organize : organize with { Edit = WorkspaceEdits.Reshape(organize.Edit, versionOf) }];
    }

    /// <summary>Whether the client's diagnostics include this finding: the same code at the same
    /// range.</summary>
    private static bool Requested(IReadOnlyList<LspDiagnostic> requested, LspDiagnostic shown)
    {
        foreach (var asked in requested)
            if (asked.Code == shown.Code && asked.Range == shown.Range)
                return true;
        return false;
    }

    internal static bool KindAllowed(string kind, IReadOnlyList<string>? onlyKinds)
    {
        if (onlyKinds is null || onlyKinds.Count == 0) return true;
        foreach (var req in onlyKinds)
        {
            if (string.Equals(kind, req, StringComparison.Ordinal)
                || kind.StartsWith(req + ".", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ missing match arms (LYR-SEM0050)

    /// <summary>
    /// The naming lint says where a name is wrong, not where it is used; renaming the declaration
    /// is the fix, and that is the editor's rename — every use, every importing file. The name is
    /// the one the lint suggested, computed by the same function. Where the rename would be
    /// refused there is no action: a fix that does half the job is worse than none.
    /// </summary>
    private static CodeAction? BuildNamingRenameAction(
        string path, string uri, AnalysisSnapshot snapshot, Diagnostic finding, LspDiagnostic shown,
        IReadOnlyList<AnalysisSnapshot> compilations, Func<string, int?>? versionOf)
    {
        if (finding.Span.File != snapshot.File) return null;

        if (ReferenceProvider.SymbolNodeAt(snapshot.Model, snapshot.Root, snapshot.File, finding.Span.Start) is not { } found
            || found.Symbol.Declaration is not { } declaration)
            return null;

        var name = found.Symbol.Name;
        var better = Sema.NamingConvention.Suggest(name, Sema.NamingConvention.FormOf(declaration));
        if (better == name) return null;

        var (changes, _) = WorkspaceRename.Build(snapshot, path, uri, finding.Span.Start, better, compilations);
        if (changes is null) return null;

        return new CodeAction
        {
            Title = $"Rename '{name}' to '{better}' everywhere",
            Kind = "quickfix",
            Diagnostics = [shown],
            IsPreferred = false,
            Edit = WorkspaceEdits.Build(changes, versionOf),
        };
    }

    private static CodeAction? BuildMissingMatchArmsAction(
        string uri,
        AnalysisSnapshot snapshot,
        Diagnostic finding,
        LspDiagnostic shown,
        HashSet<Node> seenMatches)
    {
        var path = NodeFinder.PathAt(snapshot.Root, snapshot.File, finding.Span.Start);
        var matchNode = path.LastOrDefault(n => n is MatchExpr or MatchStmt);
        if (matchNode is null || !seenMatches.Add(matchNode)) return null;

        var (scrutinee, arms, matchSpan) = matchNode switch
        {
            MatchExpr me => (me.Scrutinee, me.Arms, me.Span),
            MatchStmt ms => (ms.Scrutinee, ms.Arms, ms.Span),
            _ => default,
        };
        if (matchSpan.File != snapshot.File) return null;

        var missingPatterns = MissingArmPatterns(snapshot, scrutinee, arms);
        if (missingPatterns.Count == 0)
            missingPatterns.Add("_");

        var text = snapshot.Sources.GetText(snapshot.File);
        var closeBrace = text.LastIndexOf('}', Math.Min(text.Length - 1, Math.Max(0, matchSpan.End - 1)));
        if (closeBrace < matchSpan.Start) return null;

        var matchIndent = LineIndentAt(text, matchSpan.Start);
        var armIndent = arms.Length > 0 ? LineIndentAt(text, arms[0].Span.Start) : matchIndent + "    ";
        var closeLineStart = LineStartAt(text, closeBrace);
        var closeLineBefore = text[closeLineStart..closeBrace];
        var closeOnOwnLine = closeLineBefore.All(c => c is ' ' or '\t');
        var isMultiline = text.IndexOf('\n', matchSpan.Start) is var nl && nl >= 0 && nl < closeBrace;

        var edits = new List<TextEdit>();
        if (arms.Length > 0)
        {
            var lastArm = arms[^1];
            var between = text[lastArm.Span.End..closeBrace];
            if (lastArm.Body is not Block && !HasSeparator(between, ','))
            {
                var commaPos = SpanMapper.ToPosition(snapshot.Sources, snapshot.File, lastArm.Span.End);
                edits.Add(new TextEdit
                {
                    Range = new Protocol.Range { Start = commaPos, End = commaPos },
                    NewText = ",",
                });
            }
        }

        var sb = new StringBuilder();
        if (isMultiline || !closeOnOwnLine)
        {
            var insertOffset = closeOnOwnLine ? closeLineStart : closeBrace;
            var insertPos = SpanMapper.ToPosition(snapshot.Sources, snapshot.File, insertOffset);
            if (!closeOnOwnLine)
                sb.Append('\n');
            foreach (var pat in missingPatterns)
                sb.Append(armIndent).Append(pat).Append(" => panic(\"not written yet\"),\n");
            if (!closeOnOwnLine)
                sb.Append(matchIndent);
            edits.Add(new TextEdit
            {
                Range = new Protocol.Range { Start = insertPos, End = insertPos },
                NewText = sb.ToString(),
            });
        }
        else
        {
            foreach (var pat in missingPatterns)
                sb.Append(armIndent).Append(pat).Append(" => panic(\"not written yet\"),\n");
            var insertPos = SpanMapper.ToPosition(snapshot.Sources, snapshot.File, closeLineStart);
            edits.Add(new TextEdit
            {
                Range = new Protocol.Range { Start = insertPos, End = insertPos },
                NewText = sb.ToString(),
            });
        }

        return new CodeAction
        {
            Title = "Add missing match arms",
            Kind = "quickfix",
            Diagnostics = [shown],
            IsPreferred = false,
            Edit = WorkspaceEdits.Build(uri, edits, null),
        };
    }

    private static List<string> MissingArmPatterns(AnalysisSnapshot snapshot, Expr scrutinee, MatchArm[] arms)
    {
        var type = snapshot.Model.Types.TypeOf(scrutinee);
        var flat = new List<Pattern>();
        foreach (var arm in arms)
        {
            if (arm.Guard is not null) continue;
            FlattenPattern(arm.Pattern, flat);
        }

        return MissingArmPatternsForType(snapshot, type, flat);
    }

    private static List<string> MissingArmPatternsForType(AnalysisSnapshot snapshot, LyrType type, List<Pattern> flat)
    {
        if (flat.Any(p => p is WildcardPattern))
            return [];

        switch (type)
        {
            case Optional opt:
            {
                var missing = new List<string>();
                var hasNull = flat.Any(p => p is LiteralPattern { Literal: NullLiteralExpr });
                if (!hasNull) missing.Add("null");
                var nonNull = flat.Where(p => p is not LiteralPattern { Literal: NullLiteralExpr }).ToList();
                if (!nonNull.Any(p => p is BindingPattern))
                {
                    var innerMissing = MissingArmPatternsForType(snapshot, opt.Inner, nonNull);
                    if (innerMissing.Count > 0) missing.AddRange(innerMissing);
                    else if (nonNull.Count == 0) missing.Add("_");
                }
                return missing;
            }
            case PrimitiveType { Kind: PrimitiveKind.Bool }:
            {
                var missing = new List<string>();
                if (!flat.Any(p => p is LiteralPattern { Literal: BoolLiteralExpr { Value: true } })) missing.Add("true");
                if (!flat.Any(p => p is LiteralPattern { Literal: BoolLiteralExpr { Value: false } })) missing.Add("false");
                return missing;
            }
            default:
                return MissingInnerPatterns(snapshot, type, flat);
        }
    }

    private static List<string> MissingInnerPatterns(AnalysisSnapshot snapshot, LyrType type, List<Pattern> flat)
    {
        if (flat.Any(p => p is WildcardPattern or BindingPattern))
            return [];

        if (TypeFacts.SymbolOf(type) is { Kind: TypeSymbolKind.Enum, Declaration: EnumDecl ed })
        {
            var covered = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in flat)
            {
                if (p is VariantPattern vp)
                    covered.Add(vp.Path[^1]);
            }
            var missing = new List<string>();
            foreach (var variant in ed.Variants)
            {
                if (covered.Contains(variant.Name)) continue;
                missing.Add(FormatVariantPattern(variant));
            }
            return missing;
        }

        if (TypeFacts.SymbolOf(type) is { Kind: TypeSymbolKind.Interface, Declaration: InterfaceDecl { IsSealed: true } } ifaceTs)
        {
            var covered = new HashSet<Symbol>(ReferenceEqualityComparer.Instance);
            foreach (var p in flat)
            {
                if (p is TypePattern tp && snapshot.Model.Binding.Resolve(tp.Type) is { } sym)
                    covered.Add(sym);
            }
            var missing = new List<string>();
            foreach (var module in snapshot.Model.Compilation.Modules)
            {
                foreach (var sym in module.Members.Symbols)
                {
                    if (sym is not TypeSymbol ts || ts.Kind is not (TypeSymbolKind.Class or TypeSymbolKind.Struct or TypeSymbolKind.Enum))
                        continue;
                    if (!ReferenceEquals(ts.Home, module)) continue;
                    if (!Conformance.Implements(ts, ifaceTs, snapshot.Model.Binding)) continue;
                    if (!covered.Contains(ts))
                        missing.Add($"_: {ts.Name}");
                }
            }
            return missing;
        }

        return ["_"];
    }

    private static void FlattenPattern(Pattern pattern, List<Pattern> output)
    {
        if (pattern is OrPattern orPat)
        {
            foreach (var alt in orPat.Alternatives)
                FlattenPattern(alt, output);
        }
        else
        {
            output.Add(pattern);
        }
    }

    private static string FormatVariantPattern(EnumVariant variant)
    {
        if (variant.TupleFields is { Length: > 0 } tuple)
            return $".{variant.Name}({string.Join(", ", Enumerable.Repeat("_", tuple.Length))})";
        if (variant.StructFields is { Length: > 0 } fields)
            return $".{variant.Name} {{ {string.Join(", ", fields.Select(f => $"{f.Name} = _"))} }}";
        return $".{variant.Name}";
    }

    // ------------------------------------------------------------------ missing interface methods (LYR-SEM0020 / LYR-SEM0042)

    private static CodeAction? BuildImplementMethodsAction(
        string uri,
        AnalysisSnapshot snapshot,
        Diagnostic finding,
        LspDiagnostic shown,
        HashSet<Decl> seenDecls)
    {
        var path = NodeFinder.PathAt(snapshot.Root, snapshot.File, finding.Span.Start);
        var decl = path.OfType<Decl>().LastOrDefault(d => d is ClassDecl or StructDecl or EnumDecl or ExtendDecl);
        if (decl is null || !seenDecls.Add(decl) || decl.Span.File != snapshot.File)
            return null;

        var ifaceNodes = decl switch
        {
            StructDecl s => s.Interfaces,
            ClassDecl c => c.Interfaces,
            EnumDecl e => e.Interfaces,
            ExtendDecl x => x.Interfaces,
            _ => [],
        };
        if (ifaceNodes.Length == 0) return null;

        var binding = snapshot.Model.Binding;
        var existing = CollectDeclaredMethods(decl, binding);
        var visibilityPrefix = MemberVisibilityPrefix(decl, snapshot.Model.Compilation, ifaceNodes, binding);
        var text = snapshot.Sources.GetText(snapshot.File);

        var stubs = new List<string>();
        var queued = new HashSet<(string, int)>();
        var queuedStatics = new HashSet<string>(StringComparer.Ordinal);
        IEnumerable<string> declaredStatics = decl switch
        {
            StructDecl s => s.Members.OfType<StaticBindingDecl>().Select(b => b.Name),
            ClassDecl c => c.Members.OfType<StaticBindingDecl>().Select(b => b.Name),
            EnumDecl e => e.Statics.Select(b => b.Name),
            ExtendDecl x => x.Statics.Select(b => b.Name),
            _ => [],
        };
        var staticNames = declaredStatics.ToHashSet(StringComparer.Ordinal);
        // A generic type's constants are folded where they are read, so a call cannot give one.
        var generic = decl is StructDecl { Generics.Length: > 0 } or ClassDecl { Generics.Length: > 0 }
            or EnumDecl { Generics.Length: > 0 } or ExtendDecl { Generics.Length: > 0 };
        foreach (var node in ifaceNodes)
        {
            if (Conformance.InterfaceOf(node, binding) is not { } direct) continue;
            var argMap = BuildInterfaceArgMap(direct, node as NamedType, snapshot);
            foreach (var iface in Conformance.WithParents(direct, binding))
            {
                if (iface.Declaration is not InterfaceDecl idecl) continue;
                foreach (var im in idecl.Members)
                {
                    if (im.Body is not null || im.IsPrivateHelper) continue;
                    // by name and by how many parameters: an overload of another arity is not this one
                    if (existing.Has(im.Name, im.Parameters.Length) || !queued.Add((im.Name, im.Parameters.Length))) continue;
                    if (FormatMethodStub(snapshot.Sources, im, visibilityPrefix, argMap) is { } stub) stubs.Add(stub);
                }
                // The constants it requires, <c>static let label: string;</c>: the interface's own type, and a
                // value that stops the program where the author has not said one yet: before 'main', for a type's static is
                // bound at the start.
                // An associated type (<c>type Item;</c>) is not written: no type stands for it that is not a guess.
                // Neither is a 'const': its value is folded in translation, and any other would be a guess.
                foreach (var required in idecl.Statics)
                {
                    if (generic || required.Binding.IsConst || required.Binding.Initializer is not null
                        || required.Binding.Type is not { } requiredType) continue;
                    if (staticNames.Contains(required.Name) || queuedStatics.Contains(required.Name)) continue;
                    if (TypeText(snapshot.Sources, requiredType, argMap) is { } typeText)
                    {
                        queuedStatics.Add(required.Name);
                        stubs.Add($"{visibilityPrefix}static let {required.Name}: {typeText} = panic(\"not written yet\");");
                    }
                }
            }
        }

        if (stubs.Count == 0) return null;

        var closeBrace = text.LastIndexOf('}', Math.Min(text.Length - 1, Math.Max(0, decl.Span.End - 1)));
        var openBrace = text.IndexOf('{', Attributed.TextStart(text, decl)); // not an attribute's
        if (openBrace < 0 || closeBrace <= openBrace) return null;

        var declIndent = LineIndentAt(text, decl.Span.Start);
        var memberIndent = DetectMemberIndent(text, decl, declIndent);
        var edits = new List<TextEdit>();

        if (decl is StructDecl sd)
        {
            var fields = sd.Members.OfType<FieldDecl>().ToArray();
            var declsAfter = sd.Members;
            if (declsAfter.Length > 0 && declsAfter[^1] is FieldDecl lastField)
            {
                var between = text[lastField.Span.End..closeBrace];
                if (!HasSeparator(between, ','))
                {
                    var pos = SpanMapper.ToPosition(snapshot.Sources, snapshot.File, lastField.Span.End);
                    edits.Add(new TextEdit { Range = new Protocol.Range { Start = pos, End = pos }, NewText = "," });
                }
            }
        }
        else if (decl is ClassDecl cd)
        {
            if (cd.Members.Length > 0 && cd.Members[^1] is FieldDecl lastField)
            {
                var between = text[lastField.Span.End..closeBrace];
                if (!HasSeparator(between, ','))
                {
                    var pos = SpanMapper.ToPosition(snapshot.Sources, snapshot.File, lastField.Span.End);
                    edits.Add(new TextEdit { Range = new Protocol.Range { Start = pos, End = pos }, NewText = "," });
                }
            }
        }
        else if (decl is EnumDecl ed && ed.Methods.Length == 0 && ed.Statics.Length == 0 && ed.Variants.Length > 0)
        {
            var lastVariant = ed.Variants[^1];
            var between = text[lastVariant.Span.End..closeBrace];
            if (!HasSeparator(between, ';'))
            {
                var pos = SpanMapper.ToPosition(snapshot.Sources, snapshot.File, lastVariant.Span.End);
                edits.Add(new TextEdit { Range = new Protocol.Range { Start = pos, End = pos }, NewText = ";" });
            }
        }

        var closeLineStart = LineStartAt(text, closeBrace);
        var closeLineBefore = text[closeLineStart..closeBrace];
        var closeOnOwnLine = closeLineBefore.All(c => c is ' ' or '\t');
        var isMultiline = text.IndexOf('\n', openBrace) is var nl && nl >= 0 && nl < closeBrace;

        var sb = new StringBuilder();
        if (isMultiline && closeOnOwnLine)
        {
            foreach (var stub in stubs)
                sb.Append(memberIndent).Append(stub).Append('\n');
            var pos = SpanMapper.ToPosition(snapshot.Sources, snapshot.File, closeLineStart);
            edits.Add(new TextEdit { Range = new Protocol.Range { Start = pos, End = pos }, NewText = sb.ToString() });
        }
        else
        {
            sb.Append('\n');
            foreach (var stub in stubs)
                sb.Append(memberIndent).Append(stub).Append('\n');
            sb.Append(declIndent);
            var pos = SpanMapper.ToPosition(snapshot.Sources, snapshot.File, closeBrace);
            edits.Add(new TextEdit { Range = new Protocol.Range { Start = pos, End = pos }, NewText = sb.ToString() });
        }

        return new CodeAction
        {
            Title = queuedStatics.Count > 0
                ? "Implement missing members"
                : stubs.Count == 1 ? "Implement missing method" : "Implement missing methods",
            Kind = "quickfix",
            Diagnostics = [shown],
            IsPreferred = false,
            Edit = WorkspaceEdits.Build(uri, edits, null),
        };
    }

    /// <summary>The methods a declaration has: by name and parameter count, and by name alone where the
    /// count is not known (a method of the type an <c>extend</c> adds to, read from its symbol).</summary>
    private sealed class DeclaredMethods
    {
        private readonly HashSet<(string, int)> _exact = [];
        private readonly HashSet<string> _anyArity = new(StringComparer.Ordinal);

        public void Add(FunctionDecl fn) => _exact.Add((fn.Name, fn.Parameters.Length));
        public void AddName(string name) => _anyArity.Add(name);
        public bool Has(string name, int arity) => _anyArity.Contains(name) || _exact.Contains((name, arity));
    }

    private static DeclaredMethods CollectDeclaredMethods(Decl decl, BindingResult binding)
    {
        var methods = new DeclaredMethods();
        switch (decl)
        {
            case StructDecl s:
                foreach (var fn in s.Members.OfType<FunctionDecl>()) methods.Add(fn);
                break;
            case ClassDecl c:
                foreach (var fn in c.Members.OfType<FunctionDecl>()) methods.Add(fn);
                break;
            case EnumDecl e:
                foreach (var fn in e.Methods) methods.Add(fn);
                break;
            case ExtendDecl x:
                foreach (var fn in x.Methods) methods.Add(fn);
                if (x.Target is NamedType nt && binding.Resolve(nt) is TypeSymbol targetSym)
                {
                    foreach (var sym in targetSym.Members.Symbols)
                    {
                        if (sym is not FunctionSymbol) continue;
                        if (sym.Declaration is FunctionDecl declared) methods.Add(declared);
                        else methods.AddName(sym.Name);
                    }
                }
                break;
        }
        return methods;
    }

    private static string MemberVisibilityPrefix(
        Decl decl, Compilation compilation, TypeNode[] ifaceNodes, BindingResult binding)
    {
        if (decl is ExtendDecl) return "";
        var declVis = decl switch
        {
            StructDecl s => s.Visibility,
            ClassDecl c => c.Visibility,
            EnumDecl e => e.Visibility,
            _ => VisibilityWord.None,
        };
        if (declVis == VisibilityWord.Pub)
        {
            foreach (var node in ifaceNodes)
            {
                if (Conformance.InterfaceOf(node, binding) is { Visibility: Visibility.Public })
                    return "pub ";
            }
        }
        return "";
    }

    private static Dictionary<string, TypeArgumentText> BuildInterfaceArgMap(
        TypeSymbol iface, NamedType? written, AnalysisSnapshot snapshot)
    {
        var map = new Dictionary<string, TypeArgumentText>(StringComparer.Ordinal);
        if (written is not { TypeArguments.Length: > 0 }) return map;
        for (var i = 0; i < iface.Generics.Length && i < written.TypeArguments.Length; i++)
            map[iface.Generics[i].Name] = new TypeArgumentText(
                snapshot.Sources.Slice(written.TypeArguments[i].Span).ToString().Trim(),
                written.TypeArguments[i] is NullableType or FunctionType or ThrowingType or PointerType);
        return map;
    }

    /// <summary>
    /// The stub of one required method: the interface's own text of its signature, so every form the
    /// language has — a function type, a place parameter, constraints, a <c>throws</c> list — comes out as
    /// the interface wrote it, with the type arguments the conformance names put in the place of the
    /// interface's type parameters. <c>null</c> where the text is not at hand.
    /// </summary>
    private static string? FormatMethodStub(
        SourceManager sources, FunctionDecl im, string visibilityPrefix, Dictionary<string, TypeArgumentText> argMap)
    {
        var at = im.Span;
        if (!at.File.IsValid || im.KeywordSpan.File != at.File) return null;
        var text = sources.GetText(at.File);

        // from the first modifier of the member to the end of its signature: not the visibility word,
        // which the implementing type's own rule decides, nor an attribute, nor the ';' or the body
        var start = at.Start;
        foreach (var attribute in im.Attributes) start = Math.Max(start, attribute.Span.End);
        var end = im.Body?.Span.Start ?? at.End;
        if (end > start && end <= text.Length && text[end - 1] == ';') end--;
        if (end > text.Length || end <= start) return null;
        var signature = text[start..end];
        var skipped = signature.Length - signature.TrimStart().Length;
        start += skipped;
        signature = signature.Trim();
        foreach (var word in new[] { "pub", "private", "internal" })
            if (signature.StartsWith(word + " ", StringComparison.Ordinal) || signature.StartsWith(word + "\t", StringComparison.Ordinal))
            {
                start += word.Length;
                signature = signature[word.Length..];
                start += signature.Length - signature.TrimStart().Length;
                signature = signature.TrimStart();
                break;
            }

        // the interface's type parameters, where the conformance fixes them
        if (argMap.Count > 0)
        {
            var uses = Substitutions(im, argMap, at.File)
                .Where(u => u.From >= start && u.To <= start + signature.Length);
            foreach (var (from, to, with) in uses.OrderByDescending(u => u.From))
                signature = signature[..(from - start)] + with + signature[(to - start)..];
        }
        return visibilityPrefix + signature + " { panic(\"not written yet\"); }";
    }

    /// <summary>The text of a type as the interface wrote it, with the type arguments the conformance names put in
    /// the place of the interface's type parameters; <c>null</c> where the text is not at hand.</summary>
    private static string? TypeText(SourceManager sources, TypeNode type, Dictionary<string, TypeArgumentText> argMap)
    {
        var at = type.Span;
        if (!at.File.IsValid) return null;
        var text = sources.GetText(at.File);
        if (at.End > text.Length || at.End <= at.Start) return null;
        var written = text[at.Start..at.End];
        foreach (var (from, to, with) in Substitutions(type, argMap, at.File).OrderByDescending(u => u.From))
            written = written[..(from - at.Start)] + with + written[(to - at.Start)..];
        return written.Trim();
    }

    /// <summary>A type argument as the conformance wrote it; <c>Loose</c> where something written beside it
    /// would take only its last part, as <c>[]</c> behind <c>?int</c> or behind <c>fn() -&gt; int</c>.</summary>
    private readonly record struct TypeArgumentText(string Text, bool Loose);

    /// <summary>Where the interface's type parameters stand in <paramref name="root"/>, and what stands there for
    /// each: the argument's text, in parentheses where the place around it binds tighter than the argument.</summary>
    private static List<(int From, int To, string With)> Substitutions(
        Node root, Dictionary<string, TypeArgumentText> argMap, FileId file)
    {
        var uses = new List<(int From, int To, string With)>();
        Collect(root, tight: false);
        return uses;

        void Collect(Node node, bool tight)
        {
            if (node is NamedType { Path: [var only], TypeArguments.Length: 0 } named
                && argMap.TryGetValue(only, out var argument) && named.Span.File == file)
                uses.Add((named.Span.Start, named.Span.End, tight && argument.Loose ? $"({argument.Text})" : argument.Text));
            foreach (var child in AstChildren.Of(node))
                Collect(child, node switch
                {
                    ArrayType or NullableType or ThrowingType or PointerType => true,
                    // a 'throws' behind the return type would be taken by a function type written there
                    FunctionType { Throws: not null } f => ReferenceEquals(child, f.ReturnType),
                    FunctionDecl { Throws: not null } d => ReferenceEquals(child, d.ReturnType),
                    _ => false,
                });
        }
    }

    /// <summary>Whether the text holds the separator outside its comments: a comma in a trailing
    /// comment is not the one the last member needs.</summary>
    private static bool HasSeparator(string text, char separator)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                var newline = text.IndexOf('\n', i);
                if (newline < 0) return false;
                i = newline;
            }
            else if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var close = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (close < 0) return false;
                i = close + 1;
            }
            else if (text[i] == separator) return true;
        }
        return false;
    }

    private static string DetectMemberIndent(string text, Decl decl, string declIndent)
    {
        Decl? firstMember = decl switch
        {
            StructDecl s when s.Members.Length > 0 => s.Members[0],
            ClassDecl c when c.Members.Length > 0 => c.Members[0],
            ExtendDecl x when x.Methods.Length > 0 => x.Methods[0],
            EnumDecl e when e.Methods.Length > 0 => e.Methods[0],
            _ => null,
        };
        if (firstMember is not null)
        {
            var indent = LineIndentAt(text, firstMember.Span.Start);
            if (indent.Length > declIndent.Length) return indent;
        }
        return declIndent + "    ";
    }

    // ------------------------------------------------------------------ source.organizeImports

    private static CodeAction? OrganizeImportsAction(string uri, SourceManager sources, FileId file, Module root)
    {
        var imports = root.Declarations.OfType<ImportDecl>()
            .Where(i => i.Span.File == file)
            .ToList();
        if (imports.Count == 0) return null;

        var text = sources.GetText(file);
        var entries = new List<ImportEntry>(imports.Count);

        for (var i = 0; i < imports.Count; i++)
        {
            if (i > 0)
            {
                var prevLineEnd = LineEndAt(text, imports[i - 1].Span.End);
                var curLineStart = LineStartAt(text, imports[i].Span.Start);
                var gap = curLineStart > prevLineEnd ? text[prevLineEnd..curLineStart] : "";
                foreach (var rawLine in gap.Split('\n'))
                {
                    var trimmed = rawLine.Trim();
                    if (trimmed.Length > 0 && !trimmed.StartsWith("//", StringComparison.Ordinal))
                        return null; // non-import statements or non-comment lines sit between imports
                }
            }

            var startOffset = LineStartAt(text, imports[i].Span.Start);
            var endOffset = LineEndAt(text, imports[i].Span.End);

            // Attach contiguous leading single-line '//' comments directly above this import
            // when they are inside the top-level import header.
            var commentLines = new List<string>();
            var cursor = startOffset;
            while (cursor > 0)
            {
                var prevNewline = text.LastIndexOf('\n', cursor - 1);
                var prevLineStart = prevNewline < 0 ? 0 : text.LastIndexOf('\n', prevNewline - 1) + 1;
                if (i > 0 && prevLineStart <= imports[i - 1].Span.End) break;
                var candidate = text[prevLineStart..(prevNewline < 0 ? cursor : prevNewline)].TrimEnd('\r');
                if (candidate.TrimStart().StartsWith("//", StringComparison.Ordinal))
                {
                    commentLines.Add(candidate);
                    cursor = prevLineStart;
                    if (prevNewline <= 0) break;
                    continue;
                }
                break;
            }
            commentLines.Reverse();

            // Comments that run from the first byte of the file down to the first import are the file's
            // own — its header, or its '//!' documentation. They stay where they are and above the block,
            // whatever order the imports end up in; only a comment further down belongs to its import.
            if (i == 0 && cursor == 0 && commentLines.Count > 0)
            {
                commentLines.Clear();
                cursor = startOffset;
            }

            entries.Add(new ImportEntry(imports[i], cursor, endOffset, commentLines,
                sources.Slice(imports[i].Span).ToString().Trim()));
        }

        var blockStart = entries[0].FullStart;
        var blockEnd = entries[^1].FullEnd;
        var existingSlice = text[blockStart..blockEnd];

        var rendered = BuildOrganizedImportBlock(entries);
        if (string.Equals(existingSlice, rendered, StringComparison.Ordinal))
            return null;

        var blockRange = new Protocol.Range
        {
            Start = SpanMapper.ToPosition(sources, file, blockStart),
            End = SpanMapper.ToPosition(sources, file, blockEnd),
        };
        return new CodeAction
        {
            Title = "Organize imports",
            Kind = "source.organizeImports",
            IsPreferred = false,
            Edit = Edit(uri, blockRange, rendered),
        };
    }

    private sealed record ImportEntry(
        ImportDecl Decl,
        int FullStart,
        int FullEnd,
        List<string> LeadingComments,
        string RawStatement);

    private sealed class MergedImport
    {
        public required bool IsStd { get; init; }
        public required string ModuleName { get; init; }
        public required List<string> Comments { get; init; }
        public required string Statement { get; set; }
    }

    private sealed class ImportTreeBucket
    {
        public SortedDictionary<string, string> Leaves { get; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, ImportTreeBucket> Groups { get; } = new(StringComparer.Ordinal);

        public void Add(IReadOnlyList<ImportNode> items)
        {
            foreach (var item in items)
            {
                switch (item)
                {
                    case ImportSubgroup sub:
                        var key = string.Join('.', sub.Path);
                        if (!Groups.TryGetValue(key, out var child))
                            Groups[key] = child = new ImportTreeBucket();
                        child.Add(sub.Items);
                        break;
                    case ImportLeaf leaf:
                        var head = string.Join('.', leaf.Path);
                        var spec = leaf.Alias is not null ? $"{head} as {leaf.Alias}" : head;
                        var sortKey = leaf.IsSelf ? $"0_{spec}" : $"1_{spec}";
                        Leaves[sortKey] = spec;
                        break;
                }
            }
        }

        public string FormatInner()
        {
            var parts = new List<string>(Leaves.Count + Groups.Count);
            foreach (var spec in Leaves.Values) parts.Add(spec);
            foreach (var (name, group) in Groups)
                parts.Add($"{name} {{ {group.FormatInner()} }}");
            return string.Join(", ", parts);
        }
    }

    private static string BuildOrganizedImportBlock(List<ImportEntry> entries)
    {
        var merged = new List<MergedImport>();
        var selectiveByKey = new Dictionary<(bool Pub, string Module), (MergedImport Item, ImportTreeBucket Tree)>();
        var seenOpaque = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            var decl = entry.Decl;
            var modName = string.Join('.', decl.Path);
            var isStd = decl.Path is ["std", ..];

            if (decl.Clause is ImportSelective sel && !decl.IsPublic && entry.LeadingComments.Count == 0)
            {
                var key = (decl.IsPublic, modName);
                if (!selectiveByKey.TryGetValue(key, out var bucket))
                {
                    var tree = new ImportTreeBucket();
                    var item = new MergedImport
                    {
                        IsStd = isStd,
                        ModuleName = modName,
                        Comments = [],
                        Statement = "",
                    };
                    bucket = (item, tree);
                    selectiveByKey[key] = bucket;
                    merged.Add(item);
                }
                bucket.Tree.Add(sel.EffectiveItems());
                bucket.Item.Statement = $"import {modName} {{ {bucket.Tree.FormatInner()} }};";
            }
            else if (decl.Clause is ImportSelective selPublic)
            {
                var tree = new ImportTreeBucket();
                tree.Add(selPublic.EffectiveItems());
                var prefix = decl.IsPublic ? "pub import" : "import";
                var stmt = $"{prefix} {modName} {{ {tree.FormatInner()} }};";
                if (entry.LeadingComments.Count == 0 && !seenOpaque.Add(stmt)) continue;
                merged.Add(new MergedImport
                {
                    IsStd = isStd,
                    ModuleName = modName,
                    Comments = entry.LeadingComments,
                    Statement = stmt,
                });
            }
            else
            {
                if (entry.LeadingComments.Count == 0 && !seenOpaque.Add(entry.RawStatement)) continue;
                merged.Add(new MergedImport
                {
                    IsStd = isStd,
                    ModuleName = modName,
                    Comments = entry.LeadingComments,
                    Statement = entry.RawStatement,
                });
            }
        }

        var stdGroup = merged.Where(m => m.IsStd)
            .OrderBy(m => m.ModuleName, StringComparer.Ordinal)
            .ThenBy(m => m.Statement, StringComparer.Ordinal)
            .ToList();
        var otherGroup = merged.Where(m => !m.IsStd)
            .OrderBy(m => m.ModuleName, StringComparer.Ordinal)
            .ThenBy(m => m.Statement, StringComparer.Ordinal)
            .ToList();

        var lines = new List<string>();
        void AppendGroup(List<MergedImport> group)
        {
            foreach (var item in group)
            {
                lines.AddRange(item.Comments);
                lines.Add(item.Statement);
            }
        }
        AppendGroup(stdGroup);
        if (stdGroup.Count > 0 && otherGroup.Count > 0)
            lines.Add("");
        AppendGroup(otherGroup);

        return string.Join('\n', lines);
    }

    // ------------------------------------------------------------------ source.removeUnused

    private static List<Span> CollectLeafSpans(IReadOnlyList<ImportNode> items)
    {
        var spans = new List<Span>();
        foreach (var item in items)
        {
            switch (item)
            {
                case ImportSubgroup sub:
                    spans.AddRange(CollectLeafSpans(sub.Items));
                    break;
                case ImportLeaf leaf:
                    spans.Add(leaf.NameSpan);
                    break;
            }
        }
        return spans;
    }

    private static CodeAction? RemoveUnusedAction(
        string path, string uri, SourceManager sources, IReadOnlyList<Diagnostic> findings, AnalysisSnapshot? snapshot)
    {
        var edits = new List<TextEdit>();
        var unusedImportFindings = findings
            .Where(f => f.Code == "LYR-SEM0072" && f.Span.File.IsValid
                && DocumentUri.PathComparer.Equals(sources.GetPath(f.Span.File), path))
            .ToList();

        var coveredImports = new HashSet<ImportDecl>(ReferenceEqualityComparer.Instance);
        if (snapshot is not null && ReferenceEquals(snapshot.Sources, sources))
        {
            foreach (var imp in Compilation.AllImports(snapshot.Root).Where(i => i.Span.File == snapshot.File))
            {
                if (imp.Clause is ImportSelective sel)
                {
                    var leafSpans = CollectLeafSpans(sel.EffectiveItems());
                    if (leafSpans.Count > 1 && leafSpans.All(ns => unusedImportFindings.Any(f =>
                        f.Span.Start >= ns.Start && f.Span.End <= ns.End)))
                    {
                        coveredImports.Add(imp);
                        edits.Add(DeleteWholeLineEdit(sources, snapshot.File, imp.Span));
                    }
                }
            }
        }

        var seenFixSpans = new HashSet<(int Start, int End, string Text)>();
        foreach (var f in unusedImportFindings)
        {
            if (coveredImports.Any(imp => f.Span.Start >= imp.Span.Start && f.Span.End <= imp.Span.End))
                continue;
            foreach (var note in f.Notes ?? [])
            {
                if (note.Fix is not { } fix || !fix.Span.File.IsValid || fix.Applicability != Applicability.Safe)
                    continue;
                if (!DocumentUri.PathComparer.Equals(sources.GetPath(fix.Span.File), path))
                    continue;
                if (seenFixSpans.Add((fix.Span.Start, fix.Span.End, fix.Text)))
                    edits.Add(new TextEdit { Range = SpanMapper.ToRange(sources, fix.Span), NewText = fix.Text });
                break;
            }
        }

        if (snapshot is not null && ReferenceEquals(snapshot.Sources, sources))
        {
            foreach (var f in findings)
            {
                if (f.Code != "LYR-SEM0071" || f.Span.File != snapshot.File) continue;
                var decl = NodeFinder.PathAt(snapshot.Root, snapshot.File, f.Span.Start)
                    .LastOrDefault(n => n is BindingStmt);
                if (decl is BindingStmt { IsMutable: false, Initializer: { } init } bind
                    && IsPureExpr(init)
                    && CanDeleteLineSafely(sources, snapshot.File, bind.Span))
                {
                    edits.Add(DeleteWholeLineEdit(sources, snapshot.File, bind.Span));
                }
            }
        }

        var merged = NonOverlappingAny(edits);
        if (merged.Count == 0) return null;

        return new CodeAction
        {
            Title = "Remove unused imports and declarations",
            Kind = "source.removeUnused",
            IsPreferred = false,
            Edit = WorkspaceEdits.Build(uri, merged, null),
        };
    }

    /// <summary>Whether evaluating the expression can do nothing but produce its value. Operators are
    /// not counted: arithmetic can overflow or divide by zero and panic, and a conformance can give
    /// an operator any body at all — deleting the binding would delete that effect with it.</summary>
    private static bool IsPureExpr(Expr expr) => expr switch
    {
        IntLiteralExpr or FloatLiteralExpr or StringLiteralExpr or CharLiteralExpr or BoolLiteralExpr or NullLiteralExpr or ByteStringExpr => true,
        IdentifierExpr => true,
        ImplicitMemberExpr => true,
        TupleLitExpr t => t.Elements.All(IsPureExpr),
        ArrayLitExpr a => a.Elements.All(IsPureExpr),
        _ => false,
    };

    private static bool CanDeleteLineSafely(SourceManager sources, FileId file, Span span)
    {
        var text = sources.GetText(file);
        var lineStart = LineStartAt(text, span.Start);
        var lineEnd = LineEndAt(text, span.End);
        return text[lineStart..span.Start].All(c => c is ' ' or '\t')
            && text[span.End..lineEnd].All(c => c is ' ' or '\t' or ';');
    }

    private static TextEdit DeleteWholeLineEdit(SourceManager sources, FileId file, Span span)
    {
        var text = sources.GetText(file);
        var lineStart = LineStartAt(text, span.Start);
        var lineEnd = LineEndAt(text, span.End);
        if (lineEnd < text.Length && text[lineEnd] == '\r') lineEnd++;
        if (lineEnd < text.Length && text[lineEnd] == '\n') lineEnd++;
        return new TextEdit
        {
            Range = SpanMapper.ToRange(sources, new Span(file, lineStart, lineEnd)),
            NewText = "",
        };
    }

    // ------------------------------------------------------------------ shared helpers

    private static int LineStartAt(string text, int offset)
    {
        if (offset <= 0) return 0;
        var prev = text.LastIndexOf('\n', Math.Min(offset - 1, text.Length - 1));
        return prev < 0 ? 0 : prev + 1;
    }

    private static int LineEndAt(string text, int offset)
    {
        var nl = text.IndexOf('\n', Math.Clamp(offset, 0, text.Length));
        return nl < 0 ? text.Length : nl;
    }

    private static string LineIndentAt(string text, int offset)
    {
        var start = LineStartAt(text, offset);
        var i = start;
        while (i < text.Length && text[i] is ' ' or '\t') i++;
        return text[start..i];
    }

    private static string UnresolvedSymbolName(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0) return "";
        var cut = trimmed.IndexOfAny(['<', '{', '(', ' ', '\t', '\r', '\n']);
        return cut >= 0 ? trimmed[..cut].Trim() : trimmed;
    }

    /// <summary>The edits that can stand in one batch: one change asked twice — by two findings — is
    /// made once, and an insertion goes before a replacement that begins at its place, the order the
    /// protocol takes them in.</summary>
    private static List<TextEdit> NonOverlappingAny(List<TextEdit> edits)
    {
        var sorted = edits.OrderBy(e => e.Range.Start.Line).ThenBy(e => e.Range.Start.Character)
            .ThenBy(e => e.Range.End.Line).ThenBy(e => e.Range.End.Character).ToList();
        var kept = new List<TextEdit>(sorted.Count);
        var taken = new HashSet<(int, int, int, int, string)>();
        foreach (var e in sorted)
        {
            if (!taken.Add((e.Range.Start.Line, e.Range.Start.Character, e.Range.End.Line, e.Range.End.Character, e.NewText)))
                continue;
            if (kept.Count > 0)
            {
                var prev = kept[^1].Range.End;
                if (e.Range.Start.Line < prev.Line
                    || (e.Range.Start.Line == prev.Line && e.Range.Start.Character < prev.Character))
                    continue;
            }
            kept.Add(e);
        }
        return kept;
    }

    private static List<TextEdit>? NonOverlapping(List<TextEdit> edits)
    {
        var kept = NonOverlappingAny(edits);
        return kept.Count >= 1 ? kept : null;
    }

    /// <summary>The innermost declaration around an offset that carries attributes: a function, a
    /// type, a field, a binding, a block.</summary>
    private static Decl? Allowing(AnalysisSnapshot snapshot, int offset) =>
        NodeFinder.PathAt(snapshot.Root, snapshot.File, offset)
            .OfType<Decl>()
            .LastOrDefault(d => d is FunctionDecl or StructDecl or ClassDecl or EnumDecl or InterfaceDecl
                or GlobalBindingDecl or StaticBindingDecl or FieldDecl or TypeAliasDecl or ExtendDecl);

    private static WorkspaceEdit Edit(string uri, Protocol.Range range, string text) =>
        WorkspaceEdits.Build(uri, [new TextEdit { Range = range, NewText = text }], null);
}
