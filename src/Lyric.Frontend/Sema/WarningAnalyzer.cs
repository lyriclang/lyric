using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>
/// The warnings pass: unused locals, unused imports, unreachable statements. Warnings never make
/// a program invalid — everything here compiles and runs; the pass says what deserves fixing.
///
/// <para>Read-only over the tables the checker already built. Deliberately no lint framework:
/// the analyses consume <see cref="TypeResult.AllReferences"/>, <see cref="BindingResult.All"/>
/// and <see cref="Flow"/>, and an abstraction over three consumers of existing tables would be
/// machinery without a second customer.</para>
///
/// <para>Native modules are skipped: they are a host's SDK surface, and a warning the user
/// cannot fix is noise with a good conscience. The standard library is NOT skipped — it is
/// ordinary Lyric, this repository owns it, and a corpus test holds it warning-free.</para>
/// </summary>
internal sealed partial class WarningAnalyzer
{
    private readonly Compilation _comp;
    private readonly BindingResult _binding;
    private readonly TypeResult _types;
    private readonly DiagnosticEngine _de;

    private readonly HashSet<FileId> _nativeFiles = [];
    private readonly HashSet<Symbol> _used = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<FileId, HashSet<Symbol>> _usedByFile = [];
    private readonly Dictionary<FileId, List<(Span At, Symbol Symbol)>> _useSpansByFile = [];
    private readonly HashSet<Symbol> _mutated = new(ReferenceEqualityComparer.Instance);

    private readonly Dictionary<Node, Deprecation> _deprecatedDecls =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ModuleSymbol, Deprecation>
        _deprecatedModules = new(ReferenceEqualityComparer.Instance);

    /// <summary>What a <c>@Deprecated</c> says: the message, what a use should become,
    /// and where it stands.</summary>
    private readonly record struct Deprecation(string Message, string Replacement, Span AttributeSpan);
    private readonly List<(FileId File, Span Extent)> _deprecatedExtents = [];

    public WarningAnalyzer(Compilation comp, BindingResult binding, TypeResult types,
        DiagnosticEngine de)
    {
        _comp = comp;
        _binding = binding;
        _types = types;
        _de = de;
    }

    private readonly HashSet<Node> _reparsed = new(ReferenceEqualityComparer.Instance);
    private bool _inReparsed;

    public void Run()
    {
        foreach (var module in _comp.Modules)
            if (_comp.Unwatched(module))
                _nativeFiles.Add(_comp.AstOf(module).Span.File);

        // what was parsed again is tracked so mutation/use walks cover reparsed rounds without
        // repeating warnings on the declarations those rounds duplicate
        void CollectReparsed(Node node)
        {
            if (!_reparsed.Add(node)) return;
            foreach (var child in AstChildren.Of(node)) CollectReparsed(child);
        }
        foreach (var root in _types.ReparsedRoots) CollectReparsed(root);

        var refs = _comp.WarnNative ? _types.AllReferences : _types.OwnReferences;
        var bindings = _comp.WarnNative ? _binding.All : _binding.Own;
        var qualifiers = _comp.WarnNative ? _binding.Qualifiers : _binding.OwnQualifiers;

        // Both tables: the checker's references carry expression uses, the resolver's carry the
        // type names of annotations and conformance lists. An import used only in an annotation
        // is used.
        CollectUses(refs);
        CollectUses(bindings);

        // And the qualifier of a type path, which has no node and so appears in neither: the
        // 'look' of 'look.Eye' is a mention of the import, exactly as 'look.over(...)' is.
        foreach (var (file, symbol) in qualifiers) MarkUsed(file, symbol);

        // The walk first: it reports unreachable statements and collects the reassignments the
        // never-reassigned hint reads.
        foreach (var module in _comp.Modules)
        {
            if (_comp.Unwatched(module)) continue;
            CompilerPosition.Check();
            foreach (var decl in _comp.AstOf(module).Declarations)
                WalkDecl(decl);
        }
        _inReparsed = true;
        foreach (var root in _types.ReparsedRoots)
        {
            if (root is Decl decl) WalkDecl(decl);
            else if (root is Stmt stmt) WalkStmt(stmt);
        }
        _inReparsed = false;

        WarnUnusedLocals();
        CompilerPosition.Check();
        WarnNeverClosed();
        CompilerPosition.Check();
        WarnMustUse();
        HintNeverReassigned();
        WarnNamedVoid();
        CompilerPosition.Check();
        WarnUnusedImports();
        WarnBuiltinShadowingImports();
        CompilerPosition.Check();
        WarnMembersMoreVisibleThanTheirType();
        WarnPreludeShadowing();
        if (_comp.Lints) RunLints();
        CompilerPosition.Check();
        if (_comp.Lints) RunGroupLints();
    }

    /// <summary>
    /// <c>@Deprecated</c> in Lyric 5: a pass of its own, after the compiler
    /// has computed the attributes' values (11 §1 rule 5) — <paramref name="fieldsOf"/> gives the
    /// string fields of one, by name. <c>until</c> is checked against
    /// <paramref name="toolchain"/>, the version the toolchain claims.
    /// </summary>
    public void RunDeprecated(Func<AttributeNode, IReadOnlyDictionary<string, string>?> fieldsOf, string toolchain)
    {
        foreach (var module in _comp.Modules)
            if (_comp.Unwatched(module))
                _nativeFiles.Add(_comp.AstOf(module).Span.File);
        _fieldsOf = fieldsOf;
        _toolchain = toolchain;
        CollectDeprecated();
        WarnDeprecatedUses();
    }

    /// <summary>Checks <c>@ForbidImport</c> rules on every module header against both top-level and
    /// block-scoped imports in that module.</summary>
    public void RunForbidImports(Func<AttributeNode, IReadOnlyDictionary<string, string>?> fieldsOf)
    {
        if (_comp.FindModule(["std", "core"])?.Members.LookupLocal("ForbidImport") is not TypeSymbol canonical) return;

        foreach (var module in _comp.Modules)
        {
            if (_comp.Unwatched(module)) continue;
            var ast = _comp.AstOf(module);
            var rules = new List<(AttributeNode Attr, string Raw, string Prefix)>();
            foreach (var attr in ast.Attributes)
            {
                if (!ReferenceEquals(_types.RefOf(attr), canonical)) continue;
                var raw = fieldsOf(attr)?.GetValueOrDefault("module")?.Trim() ?? "";
                var prefix = raw.EndsWith(".*", StringComparison.Ordinal) ? raw[..^2] : raw;
                if (prefix.Length > 0) rules.Add((attr, raw, prefix));
            }
            if (rules.Count == 0) continue;

            foreach (var import in Compilation.AllImports(ast))
            {
                var targets = _comp.ImportedModules(module, import).Select(m => m.FullName).ToList();
                if (targets.Count == 0)
                {
                    var resolved = _comp.TryResolveImportPath(module, import.Path, out var bp) ? bp : import.Path;
                    targets.Add(string.Join('.', resolved));
                }
                foreach (var target in targets)
                {
                    var match = rules.FirstOrDefault(r =>
                        string.Equals(target, r.Prefix, StringComparison.Ordinal)
                        || target.StartsWith(r.Prefix + ".", StringComparison.Ordinal));
                    if (match.Attr is null) continue;
                    _de.Report("LYR-SEM0239", Severity.Warning, import.Span,
                        $"import of '{target}' is forbidden by '@ForbidImport(\"{match.Raw}\")' on this module",
                        new DiagnosticNote(match.Attr.Span, $"forbidden here by '@ForbidImport(\"{match.Raw}\")'"),
                        DiagnosticNote.Help("remove this import, or annotate the enclosing declaration with '@Allow(\"forbidden-import\")'"));
                    break;
                }
            }
        }
    }

    private Func<AttributeNode, IReadOnlyDictionary<string, string>?>? _fieldsOf;
    private string? _toolchain;

    /// <summary>
    /// A member whose word says more than its type's: <c>pub x</c> in an
    /// <c>internal struct</c>. Allowed — it is exported the day the type is — and said once, at
    /// the member, since a reader of the line takes the word at its value.
    /// </summary>
    private void WarnMembersMoreVisibleThanTheirType()
    {
        foreach (var module in _comp.Modules)
        {
            if (_comp.Unwatched(module)) continue;
            foreach (var decl in _comp.AstOf(module).Declarations)
            {
                (string? name, Decl[]? members) = decl switch
                {
                    StructDecl s => (s.Name, s.Members),
                    ClassDecl c => (c.Name, c.Members),
                    EnumDecl e => (e.Name, e.Methods.Cast<Decl>().Concat(e.Statics).ToArray()),
                    _ => (null, null),
                };
                if (name is null || members is null || module.Members.LookupLocal(name) is not TypeSymbol type) continue;
                foreach (var member in members)
                {
                    (string? memberName, Span nameSpan, Visibility visibility) = member switch
                    {
                        FieldDecl { Visibility: not VisibilityWord.None } f
                            when type.Members.LookupLocal(f.Name) is FieldSymbol fs => (f.Name, f.NameSpan, fs.Visibility),
                        FunctionDecl { Visibility: not VisibilityWord.None } f
                            when type.Members.FunctionFor(f.Name, f) is { } fn => (f.Name, f.NameSpan, fn.Visibility),
                        StaticBindingDecl { Visibility: not VisibilityWord.None } sb
                            when type.Members.LookupLocal(sb.Name) is GlobalSymbol gs => (sb.Name, sb.NameSpan, gs.Visibility),
                        _ => (null, default, Visibility.Private),
                    };
                    if (memberName is null || visibility <= type.Visibility) continue;
                    _de.Report("LYR-SEM0152", Severity.Warning, nameSpan,
                        $"'{memberName}' is {Word(visibility)}, but its type '{name}' is {Word(type.Visibility)} — "
                        + "the member is exported only once the type is");
                }
            }
        }

        // The same of an INHERENT block: a member's own word, or the block's — its members'
        // default, said once for all of them — against the type the block extends. A conformance
        // block writes no word (LYR-SEM0150), and a shape has no type to compare with.
        foreach (var block in _comp.Extensions.Blocks)
        {
            if (block.IsImplicit || block.Decl.Interfaces.Length > 0 || _comp.Unwatched(block.Module)
                || block.Target is not { } target) continue;
            if (Written(block.Decl.Visibility) is { } blockWord && blockWord > target.Visibility)
            {
                var start = block.Decl.Span.Start;
                _de.Report("LYR-SEM0152", Severity.Warning,
                    new Span(block.Decl.Span.File, start, start + Word(blockWord).Length),
                    $"this block is {Word(blockWord)}, but its type '{target.Name}' is {Word(target.Visibility)} — "
                    + "its members are exported only once the type is");
            }
            foreach (var fn in block.Decl.Methods)
                if (Written(fn.Visibility) is { } word && word > target.Visibility)
                    WiderThan(target, fn.Name, fn.NameSpan, word);
            foreach (var constant in block.Decl.Statics)
                if (Written(constant.Visibility) is { } word && word > target.Visibility)
                    WiderThan(target, constant.Name, constant.NameSpan, word);
        }

        void WiderThan(TypeSymbol type, string member, Span at, Visibility word) =>
            _de.Report("LYR-SEM0152", Severity.Warning, at,
                $"'{member}' is {Word(word)}, but its type '{type.Name}' is {Word(type.Visibility)} — "
                + "the member is exported only once the type is");
    }

    /// <summary>The visibility a written word says; <c>null</c> where none is written.</summary>
    private static Visibility? Written(VisibilityWord word) => word switch
    {
        VisibilityWord.Pub => Visibility.Public,
        VisibilityWord.Internal => Visibility.Internal,
        VisibilityWord.Private => Visibility.Private,
        _ => null,
    };

    /// <summary>Whether the import binds the very symbol the prelude passes on under the name — it
    /// hides nothing then.</summary>
    private bool SameAsPrelude(string[] modulePath, ImportLeaf leaf, string boundName)
    {
        var found = Imported(modulePath, leaf);
        var imported = found is ImportBindingSymbol binding ? binding.Target : found;
        return imported is not null && ReferenceEquals(imported, _comp.PreludeMember(boundName));
    }

    /// <summary>What an import leaf names; nothing for 'self'.</summary>
    private Symbol? Imported(string[] modulePath, ImportLeaf leaf)
    {
        if (leaf.IsSelf) return null;
        var targetPath = leaf.Path.Length == 1 ? modulePath : (string[])[.. modulePath, .. leaf.Path[..^1]];
        return _comp.FindModule(targetPath)?.Members.LookupLocal(leaf.Path[^1]);
    }

    /// <summary>Whether the prelude's name is an attribute and what takes it is none: the two are
    /// never meant for each other — only '@name' reaches an attribute, and that is said there.</summary>
    private bool HidesOnlyAnAttribute(string name, Symbol? own)
    {
        var core = _comp.FindModule(["std", "core"])?.Members;
        if (_comp.PreludeMember(name) is not TypeSymbol passed || !TypeChecker.IsAttribute(passed, core, _binding))
            return false;
        if (own is ImportBindingSymbol binding) own = binding.Target;
        return !(own is TypeSymbol type && TypeChecker.IsAttribute(type, core, _binding));
    }

    /// <summary>
    /// A name a program declares or imports that hides one of the prelude's:
    /// legal — the program's own wins in its module —, and said, because a reader of
    /// 'assert(x)' takes it for the one every module has. The standard library, which declares
    /// them, is not warned.
    /// </summary>
    private void WarnPreludeShadowing()
    {
        if (_comp.Prelude is not { } prelude) return;
        var names = new HashSet<string>(prelude.Members.Symbols.Select(s => s.Name), StringComparer.Ordinal) { "panic", "same" };
        // 'same' is the compiler's and 'panic' std.core's: everywhere as the prelude's names are, and no names of it
        string Whose(string name) => prelude.Members.LookupLocal(name) is null ? $"the built-in '{name}'" : $"the prelude's '{name}'";
        foreach (var module in _comp.Modules)
        {
            if (_comp.Unwatched(module) || module.Path is ["std", ..]) continue;
            foreach (var decl in _comp.AstOf(module).Declarations)
            {
                switch (decl)
                {
                    case INamedDecl named when decl is not ImportDecl && names.Contains(named.Name)
                        && !HidesOnlyAnAttribute(named.Name, module.Members.LookupLocal(named.Name)):
                        _de.Report("LYR-SEM0153", Severity.Warning, named.NameSpan,
                            $"'{named.Name}' hides {Whose(named.Name)} in this module");
                        break;
                    case ImportDecl { Clause: ImportSelective selective } import:
                        var basePath = _comp.TryResolveImportPath(module, import.Path, out var p) ? p : import.Path;
                        WalkPrelude(basePath, selective.EffectiveItems());
                        break;
                    case ImportDecl { Clause: ImportAlias alias } when names.Contains(alias.Alias)
                        && !HidesOnlyAnAttribute(alias.Alias, null):
                        _de.Report("LYR-SEM0153", Severity.Warning, alias.Span,
                            $"'{alias.Alias}' hides {Whose(alias.Alias)} in this module");
                        break;
                }
            }
        }

        void WalkPrelude(string[] prefix, IReadOnlyList<ImportNode> items)
        {
            foreach (var item in items)
            {
                switch (item)
                {
                    case ImportSubgroup sub:
                        WalkPrelude([.. prefix, .. sub.Path], sub.Items);
                        break;
                    case ImportLeaf leaf:
                        var bound = leaf.BoundName(prefix);
                        if (names.Contains(bound) && !SameAsPrelude(prefix, leaf, bound)
                            && !HidesOnlyAnAttribute(bound, Imported(prefix, leaf)))
                            _de.Report("LYR-SEM0153", Severity.Warning, leaf.NameSpan,
                                $"'{bound}' hides {Whose(bound)} in this module");
                        break;
                }
            }
        }
    }

    private static string Word(Visibility v) => v switch
    {
        Visibility.Public => "pub",
        Visibility.Internal => "internal",
        _ => "private",
    };

    /// <summary>
    /// An import that binds a name a BUILTIN TYPE carries: <c>import std.string;</c> binds
    /// <c>string</c>, and from then on the type annotation resolves to the module. Legal by the
    /// scoping rules — module members shadow the builtin root scope like any parent — and almost
    /// never meant, so it warns at the import with the way out.
    /// </summary>
    private void WarnBuiltinShadowingImports()
    {
        foreach (var module in _comp.Modules)
        {
            if (_comp.Unwatched(module)) continue;
            foreach (var import in Compilation.AllImports(_comp.AstOf(module)))
            {
                switch (import.Clause)
                {
                    case null when import.Path.Length > 0:
                        var resolved = _comp.TryResolveImportPath(module, import.Path, out var p) ? p : import.Path;
                        WarnIfShadowsBuiltin(resolved[^1], import.Span);
                        break;
                    case ImportAlias alias:
                        WarnIfShadowsBuiltin(alias.Alias, alias.Span);
                        break;
                    case ImportSelective selective:
                        var basePath = _comp.TryResolveImportPath(module, import.Path, out var bp) ? bp : import.Path;
                        WalkBuiltinShadow(basePath, selective.EffectiveItems());
                        break;
                }
            }
        }

        void WalkBuiltinShadow(string[] prefix, IReadOnlyList<ImportNode> items)
        {
            foreach (var item in items)
            {
                switch (item)
                {
                    case ImportSubgroup sub:
                        WalkBuiltinShadow([.. prefix, .. sub.Path], sub.Items);
                        break;
                    case ImportLeaf leaf:
                        WarnIfShadowsBuiltin(leaf.BoundName(prefix), leaf.AliasSpan.File.IsValid ? leaf.AliasSpan : leaf.NameSpan);
                        break;
                }
            }
        }
    }

    private void WarnIfShadowsBuiltin(string name, Span span)
    {
        if (_comp.Builtins.LookupLocal(name) is not TypeSymbol) return;
        _de.Report("LYR-SEM0077", Severity.Warning, span,
            $"this import binds '{name}', shadowing the builtin type — the annotation "
            + $"'{name}' then names the import; import selectively, or rename it with 'as'");
    }

    // ─── deprecated uses ───────────────────────────────────────────────────

    /// <summary>
    /// The declarations carrying <c>@Deprecated</c>, by the CANONICAL type: the struct
    /// <c>std.core</c> declares, resolved by identity — a struct someone else names
    /// <c>Deprecated</c> deprecates nothing.
    /// </summary>
    private void CollectDeprecated()
    {
        if (_comp.FindModule(["std", "core"])?.Members.LookupLocal("Deprecated")
            is not TypeSymbol canonical) return;

        foreach (var module in _comp.Modules)
        {
            var ast = _comp.AstOf(module);

            if (FindDeprecated(ast.Attributes, canonical) is { } onModule)
            {
                _deprecatedModules[module] = onModule;
                _deprecatedExtents.Add((ast.Span.File, ast.Span));
            }

            foreach (var decl in ast.Declarations)
            {
                AttributeNode[] attributes = decl switch
                {
                    FunctionDecl f => f.Attributes,
                    StructDecl s => s.Attributes,
                    ClassDecl c => c.Attributes,
                    EnumDecl e => e.Attributes,
                    InterfaceDecl i => i.Attributes,
                    TypeAliasDecl a => a.Attributes,
                    GlobalBindingDecl g => g.Attributes,
                    ExtendDecl x => x.Attributes,
                    _ => [],
                };
                var info = FindDeprecated(attributes, canonical);
                if (info is { } found)
                {
                    // an 'extend' block is no name a use reaches: what it deprecates is its members
                    if (decl is not ExtendDecl) _deprecatedDecls[decl] = found;
                    _deprecatedExtents.Add((decl.Span.File, decl.Span));
                }

                // MEMBERS carry '@Deprecated' since 2.1. The table is keyed by declaration
                // node, and the warn pass matches any symbol declaring from that node — a
                // member symbol does exactly that, so collecting is the whole extension.
                foreach (var member in MembersOf(decl))
                {
                    AttributeNode[] memberAttributes = member switch
                    {
                        FunctionDecl mf => mf.Attributes,
                        StaticBindingDecl sb => sb.Attributes,
                        FieldDecl fd => fd.Attributes,
                        EnumVariant v => v.Attributes,
                        AssociatedTypeDecl t => t.Attributes,
                        _ => [],
                    };
                    if ((FindDeprecated(memberAttributes, canonical) ?? (decl is ExtendDecl ? info : null))
                        is not { } memberInfo) continue;
                    _deprecatedDecls[member] = memberInfo;
                    _deprecatedExtents.Add((member.Span.File, member.Span));
                }
            }
        }
    }

    private static IEnumerable<Node> MembersOf(Decl decl) => decl switch
    {
        StructDecl s => s.Members,
        ClassDecl c => c.Members,
        EnumDecl e => e.Variants.Cast<Node>().Concat(e.Methods).Concat(e.Statics),
        ExtendDecl x => x.Methods.Cast<Node>().Concat(x.Statics),
        // Since 2.15. A use that resolves to the interface's member warns; an IMPLEMENTATION
        // does not, because it is not a use and a conforming type has no choice about it.
        InterfaceDecl i => i.Members.Cast<Node>().Concat(i.Statics).Concat(i.Types),
        _ => [],
    };

    private Deprecation? FindDeprecated(AttributeNode[] attributes, TypeSymbol canonical)
    {
        foreach (var attribute in attributes)
        {
            if (!ReferenceEquals(_types.RefOf(attribute), canonical)) continue;

            // the value the compiler computed (11 §1 rule 5)
            string Field(string name) => _fieldsOf?.Invoke(attribute)?.GetValueOrDefault(name) ?? "";

            // The promise is checked HERE, at the declaration, and not where anything uses this:
            // a form kept past its date is wrong whether or not anyone still calls it, and the
            // build that has to fail is the one preparing the release that was supposed to
            // remove it.
            DeprecationPromise.Check(Field("until"), attribute.Span, _de, _toolchain);

            return new Deprecation(Field("message"), Field("replacement"), attribute.Span);
        }
        return null;
    }

    /// <summary>
    /// Every use of a deprecated declaration warns at the use site, with the note pointing at
    /// the attribute. Uses INSIDE anything itself deprecated are exempt — a deprecated function
    /// may call itself and its deprecated siblings without the compiler nagging the one place
    /// that is allowed not to care. A deprecated module warns at the imports that pull it in.
    /// </summary>
    private void WarnDeprecatedUses()
    {
        if (_deprecatedDecls.Count > 0)
        {
            var reported = new HashSet<Node>(ReferenceEqualityComparer.Instance);
            var refs = _comp.WarnNative ? _types.AllReferences : _types.OwnReferences;
            var bindings = _comp.WarnNative ? _binding.All : _binding.Own;
            foreach (var table in new[]
                     {
                         refs,
                         bindings,
                     })
                foreach (var (node, symbol) in table)
                {
                    var target = symbol is ImportBindingSymbol shell ? shell.Target : symbol;
                    if (target.Declaration is not { } declaration) continue;
                    if (!_deprecatedDecls.TryGetValue(declaration, out var info)) continue;
                    if (ReferenceEquals(symbol.Declaration, node)) continue; // the declaration itself
                    if (_nativeFiles.Contains(node.Span.File)) continue;
                    if (InsideDeprecated(node.Span)) continue;
                    if (!reported.Add(node)) continue;

                    _de.Report("LYR-SEM0076", Severity.Warning, node.Span,
                        DeprecationMessage($"'{target.Name}'", info.Message), Notes(info, node));
                }
        }

        if (_deprecatedModules.Count == 0) return;
        foreach (var module in _comp.Modules)
        {
            if (_comp.Unwatched(module)) continue;
            foreach (var import in Compilation.AllImports(_comp.AstOf(module)))
            {
                foreach (var imported in _comp.ImportedModules(module, import))
                {
                    if (!_deprecatedModules.TryGetValue(imported, out var info)) continue;
                    if (InsideDeprecated(import.Span)) continue;

                    _de.Report("LYR-SEM0076", Severity.Warning, import.Span,
                        DeprecationMessage($"module '{imported.FullName}'", info.Message), Notes(info));
                }
            }
        }
    }

    /// <summary>Where the attribute stands, and what to write instead where it says.</summary>
    private DiagnosticNote[] Notes(Deprecation info, Node? use = null)
    {
        if (info.Replacement.Length == 0) return [new DiagnosticNote(info.AttributeSpan, "declared deprecated here")];
        // the name in the use's place: safe where the replacement is a valid identifier that
        // resolves cleanly in the use's scope, otherwise requiring a reader to confirm
        Span? at = use switch
        {
            IdentifierExpr id => id.Span,
            MemberExpr member => member.MemberSpan,
            _ => null,
        };
        var applicability = use is not null && IsCleanReplacementIdentifier(use, info.Replacement)
            ? Applicability.Safe
            : Applicability.NeedsReview;
        var instead = at is { } place
            ? DiagnosticNote.Suggest($"write '{info.Replacement}' instead", new Replacement(place, info.Replacement, applicability))
            : DiagnosticNote.Help($"write '{info.Replacement}' instead");
        return [new DiagnosticNote(info.AttributeSpan, "declared deprecated here"), instead];
    }

    private bool IsCleanReplacementIdentifier(Node use, string replacement)
    {
        if (replacement.Length == 0
            || !(char.IsLetter(replacement[0]) || replacement[0] == '_')
            || !replacement.All(c => char.IsLetterOrDigit(c) || c == '_'))
            return false;

        var from = _comp.Modules.FirstOrDefault(m => _comp.AstOf(m).Span.File == use.Span.File);
        bool IsUsable(Symbol? symbol)
        {
            while (symbol is ImportBindingSymbol shell) symbol = shell.Target;
            if (symbol is null) return false;
            if (from is not null && !_comp.Visible(symbol, from)) return false;
            return symbol.Declaration is not { } decl || !_deprecatedDecls.ContainsKey(decl);
        }

        switch (use)
        {
            case IdentifierExpr:
                return IsUsable(from?.Members.LookupLocal(replacement))
                    || IsUsable(_comp.Prelude?.Members.LookupLocal(replacement))
                    || IsUsable(_comp.Builtins.LookupLocal(replacement));
            case MemberExpr member:
                var targetType = _types.TypeOf(member.Target);
                if (targetType is NonValueType { Symbol: ModuleSymbol mod })
                    return IsUsable(mod.Members.LookupLocal(replacement));
                var ts = targetType switch
                {
                    NamedRef nr => nr.Symbol,
                    GenericInstance gi => gi.Definition,
                    NonValueType { Symbol: TypeSymbol typeSym } => typeSym,
                    _ => null,
                };
                if (ts is null) return false;
                if (IsUsable(ts.Members.LookupLocal(replacement))) return true;
                return _comp.Extensions.MethodsFor(ts).Any(ext =>
                    ext.Symbol.Name == replacement
                    && (from is null || IsUsable(ext.Symbol))
                    && (from is null || ReferenceEquals(ext.Module, from) || HasModuleInScope(from, ext.Module)));
            default:
                return false;
        }
    }

    private bool HasModuleInScope(ModuleSymbol from, ModuleSymbol target) =>
        _comp.AstOf(from).Declarations.OfType<ImportDecl>()
            .Any(imp => ReferenceEquals(_comp.FindModule(imp.Path), target));

    private static string DeprecationMessage(string what, string message) =>
        message.Length == 0 ? $"{what} is deprecated" : $"{what} is deprecated: {message}";

    private bool InsideDeprecated(Span use) =>
        _deprecatedExtents.Any(d =>
            d.File == use.File && use.Start >= d.Extent.Start && use.End <= d.Extent.End);

    private void CollectUses(IEnumerable<KeyValuePair<Node, Symbol>> table)
    {
        foreach (var (node, symbol) in table)
        {
            // A declaration is bound to the symbol it itself declares; only the other entries
            // are uses.
            if (symbol.Declaration is not null && ReferenceEquals(symbol.Declaration, node))
                continue;

            MarkUsed(node.Span.File, symbol, node.Span);
        }
    }

    private void MarkUsed(FileId file, Symbol symbol, Span at = default)
    {
        _used.Add(symbol);
        if (!_usedByFile.TryGetValue(file, out var inFile))
            _usedByFile[file] = inFile = new HashSet<Symbol>(ReferenceEqualityComparer.Instance);
        inFile.Add(symbol);
        if (at.File.IsValid)
        {
            if (!_useSpansByFile.TryGetValue(file, out var spans))
                _useSpansByFile[file] = spans = [];
            spans.Add((at, symbol));
        }
    }

    // ─── unused locals ─────────────────────────────────────────────────────

    /// <summary>
    /// A local that is never referenced after its declaration: bindings, loop variables, catch
    /// bindings and pattern bindings alike. Parameters are exempt — a signature is often not the
    /// author's to change — and so is every binder named <c>_</c>, which is the language's way of
    /// saying "deliberately unused".
    /// </summary>
    private void WarnUnusedLocals()
    {
        foreach (var (node, symbol) in _types.OwnReferences)
        {
            if (_reparsed.Contains(node)) continue;
            if (symbol is not LocalSymbol local) continue;
            if (!ReferenceEquals(symbol.Declaration, node)) continue;
            if (local.Name == "_") continue;
            if (_nativeFiles.Contains(node.Span.File)) continue;
            if (_used.Contains(symbol)) continue;

            // A shorthand field pattern — 'Rect { w, h }' — binds the FIELD'S name, not one the
            // author chose, and the grammar has no ellipsis to leave a field out. Warning here
            // would demand 'w = _' boilerplate for the most idiomatic way to match a variant, so
            // the shorthand is exempt. An explicitly chosen name ('w = width') still warns.
            if (node is FieldPattern) continue;

            var (span, message) = node switch
            {
                BindingStmt b => (b.NameSpan, $"'{local.Name}' is never used"),
                ForInStmt f => (f.NameSpan, $"loop variable '{local.Name}' is never used"),
                CatchClause c => (c.NameSpan, $"catch binding '{local.Name}' is never used"),
                _ => (node.Span, $"'{local.Name}' is never used"),
            };
            // '_' is the one spelling that silences this lint, so the edit is written here, where the rule is.
            // Only a declaration whose name is its own span can take it: a pattern's other forms stay advice.
            var spelled = node is BindingStmt or ForInStmt or CatchClause or BindingPattern or TypePattern;
            _de.Report("LYR-SEM0071", Severity.Warning, span, message,
                // 'if (let _ = …)' would match 'null' as well: the block would run where it did not
                node is BindingPattern binder && OptionalTest(binder) is { } test
                    ? DiagnosticNote.Suggest("write '!= null' when the value is not used — '_' would match 'null' too",
                        new Replacement(test.Span, $"{Operand(test.Initializer)} != null", Applicability.NeedsReview))
                    : spelled
                    ? DiagnosticNote.Suggest("name it '_' when the value is deliberately unused",
                        new Replacement(node is TypePattern tp ? tp.NameSpan : span, "_", Applicability.NeedsReview))
                    : DiagnosticNote.Help("name it '_' when the value is deliberately unused"));
        }
    }

    /// <summary>The <c>let</c> condition a binder is the whole pattern of, where what it takes is
    /// optional: the test is for a value, which an underscore does not make.</summary>
    private LetCondExpr? OptionalTest(BindingPattern binder)
    {
        if (_conditions is null)
        {
            _conditions = new Dictionary<Node, LetCondExpr>(ReferenceEqualityComparer.Instance);
            foreach (var module in _comp.Modules) Collect(_comp.AstOf(module));
        }
        return _conditions.TryGetValue(binder, out var condition) && _types.TypeOf(condition.Initializer) is Optional
            ? condition
            : null;

        void Collect(Node node)
        {
            if (node is LetCondExpr { Pattern: BindingPattern pattern } condition) _conditions[pattern] = condition;
            foreach (var child in AstChildren.Of(node)) Collect(child);
        }
    }

    private Dictionary<Node, LetCondExpr>? _conditions;

    /// <summary>An expression as the left side of '!=', in parentheses where it binds less tightly.</summary>
    private string Operand(Expr expr)
    {
        var text = _comp.Sources.GetText(expr.Span.File)[expr.Span.Start..expr.Span.End];
        return expr is IdentifierExpr or CallExpr or MemberExpr or IndexExpr or ThisExpr ? text : $"({text})";
    }

    /// <summary>
    /// A <c>Closeable</c> nobody closes: one a call makes and an
    /// expression statement drops, and one a plain <c>let</c> binds and uses only to call its other
    /// methods — not closed, not <c>using</c>-bound, not stored, returned or passed on. A second
    /// name for a value a variable closes is none: the close is at the first. The
    /// collector catches the rest; this catches the usual slip. A binding never used at all
    /// is the unused warning's.
    /// </summary>
    private void WarnNeverClosed()
    {
        if (_comp.FindModule(["std", "core"])?.Members.LookupLocal("Closeable") is not TypeSymbol { Kind: TypeSymbolKind.Interface } closeable)
            return;
        bool IsCloseable(LyrType t) =>
            TypeFacts.SymbolOf(t) is { } s && (ReferenceEquals(s, closeable) || Conformance.Implements(s, closeable, _binding));

        var bound = new Dictionary<Symbol, BindingStmt>(ReferenceEqualityComparer.Instance);
        var called = new HashSet<Symbol>(ReferenceEqualityComparer.Instance);
        var otherwise = new HashSet<Symbol>(ReferenceEqualityComparer.Instance);
        var closed = new HashSet<Symbol>(ReferenceEqualityComparer.Instance);

        void Visit(Node node)
        {
            switch (node)
            {
                // "let me = this" in a close() names the value being closed, not one to close
                case BindingStmt { Cleanup: null, Initializer: not ThisExpr } b when _types.RefOf(b) is LocalSymbol l && IsCloseable(l.Type):
                    bound[l] = b;
                    break;
                case BindingStmt { Cleanup: not null } owner when _types.RefOf(owner) is LocalSymbol l:
                    closed.Add(l);
                    break;
                case CallExpr { Callee: MemberExpr { Target: IdentifierExpr receiver, Member: "close" } }
                    when _types.RefOf(receiver) is LocalSymbol shut:
                    closed.Add(shut);
                    break;
                case ExprStmt es when TypeChecker.Unmarked(es.Expr) is CallExpr made && IsCloseable(_types.TypeOf(made)):
                    _de.Report("LYR-SEM0144", Severity.Warning, made.Span,
                        $"this makes a '{TypeFacts.Display(_types.TypeOf(made))}' nothing closes — bind it with 'using let'");
                    break;
                // 'BufWriter.new(File.create(p))': the handle inside has no name, and the wrapper's
                // close() leaves it open
                case CallExpr wrapper when IsCloseable(_types.TypeOf(wrapper)) && !ClosesItsFields(_types.TypeOf(wrapper)):
                    foreach (var argument in wrapper.Arguments)
                        if (TypeChecker.Unmarked(argument) is CallExpr inner && IsCloseable(_types.TypeOf(inner)))
                            _de.Report("LYR-SEM0144", Severity.Warning, inner.Span,
                                $"this '{TypeFacts.Display(_types.TypeOf(inner))}' has no name, and closing the "
                                + $"'{TypeFacts.Display(_types.TypeOf(wrapper))}' around it does not close it",
                                DiagnosticNote.Help("bind it with 'using let' and pass the name"));
                    break;
                // 'f.read()': a use that neither closes nor lets the value go.
                case CallExpr { Callee: MemberExpr { Target: IdentifierExpr receiver, Member: not "close" } } call
                    when _types.RefOf(receiver) is LocalSymbol target:
                    called.Add(target);
                    foreach (var argument in call.Arguments) Visit(argument);
                    return;
                case IdentifierExpr id when _types.RefOf(id) is LocalSymbol used:
                    otherwise.Add(used);
                    break;
            }
            foreach (var child in AstChildren.Of(node)) Visit(child);
        }

        foreach (var module in _comp.Modules)
        {
            if (_comp.Unwatched(module)) continue;
            foreach (var decl in _comp.AstOf(module).Declarations) Visit(decl);
        }
        foreach (var root in _types.ReparsedRoots) Visit(root);
        // 'let l = b', and 'b' is closed: by 'using', by a call of close(), or it is such a name itself
        bool NamesAClosedValue(BindingStmt binding)
        {
            while (binding.Initializer is IdentifierExpr id && _types.RefOf(id) is LocalSymbol source)
            {
                if (closed.Contains(source)) return true;
                if (!bound.TryGetValue(source, out var earlier)) return false;
                binding = earlier;
            }
            return false;
        }

        foreach (var (local, binding) in bound)
            if (called.Contains(local) && !otherwise.Contains(local) && !NamesAClosedValue(binding))
                _de.Report("LYR-SEM0144", Severity.Warning, binding.NameSpan,
                    $"'{binding.Name}' is a '{TypeFacts.Display(((LocalSymbol)local).Type)}' that is never closed — "
                    + "'using let' closes it when the scope is left");
    }

    /// <summary>
    /// A value <c>@MustUse</c> asks for, dropped: an expression statement
    /// whose call is of a function that carries it — <c>std.task.spawn</c>, whose handle is the
    /// only way to the task's error — or gives a value of a type that does — <c>Result</c>. A
    /// <c>void</c> call gives nothing to use; <c>let _ = …</c> drops a value on purpose.
    /// </summary>
    private void WarnMustUse()
    {
        if (_comp.FindModule(["std", "core"])?.Members.LookupLocal("MustUse") is not TypeSymbol mustUse) return;
        var task = _comp.FindModule(["std", "task"])?.Members.LookupLocal("Task") as TypeSymbol;
        bool Marked(Node? declaration) => (declaration switch
        {
            FunctionDecl f => f.Attributes,
            StructDecl s => s.Attributes,
            ClassDecl c => c.Attributes,
            EnumDecl e => e.Attributes,
            InterfaceDecl i => i.Attributes,
            _ => [],
        }).Any(a => ReferenceEquals(_types.RefOf(a), mustUse));

        void Visit(Node node)
        {
            if (node is ExprStmt es && TypeChecker.Unmarked(es.Expr) is CallExpr call
                && _types.TypeOf(call) is var type && !TypeFacts.IsVoid(type) && type is not ErrorType)
            {
                var callee = _types.RefOf(call.Callee) is ImportBindingSymbol shell ? shell.Target : _types.RefOf(call.Callee);
                // a scope's spawn is awaited by the scope's close(): its handle may go
                if (task is not null && type is GenericInstance { Definition: var made } && ReferenceEquals(made, task)
                    && !(call.Callee is MemberExpr { Target: var owner } && TypeFacts.SymbolOf(_types.TypeOf(owner)) is { Name: "TaskScope" }))
                    _de.Report("LYR-SEM0212", Severity.Warning, call.Span,
                        "this task's handle is dropped: nobody awaits it, and its error is lost",
                        DiagnosticNote.Help("await it, or start it with 'spawnDetached' to say nobody will"));
                else if (callee is FunctionSymbol { Declaration: var declared } function && Marked(declared))
                    _de.Report("LYR-SEM0178", Severity.Warning, call.Span,
                        $"the value of '{function.Name}' is dropped, and '{function.Name}' is '@MustUse' — "
                        + "use it, or drop it on purpose with 'let _ = …'");
                else if (TypeFacts.SymbolOf(type) is { Declaration: var typed } && Marked(typed))
                    _de.Report("LYR-SEM0178", Severity.Warning, call.Span,
                        $"a '{TypeFacts.Display(type)}' is dropped here, and its type is '@MustUse' — "
                        + "use it, or drop it on purpose with 'let _ = …'");
            }
            foreach (var child in AstChildren.Of(node)) Visit(child);
        }

        foreach (var module in _comp.Modules)
        {
            if (_comp.Unwatched(module)) continue;
            foreach (var decl in _comp.AstOf(module).Declarations) Visit(decl);
        }
    }

    /// <summary>
    /// A <c>var</c> with an initializer through which nothing is ever changed: no reassignment,
    /// no field or element write, no <c>mut fn</c> call on it — <c>let</c> says what it actually
    /// is. Deliberately conservative: the language happens to allow field writes and mut calls
    /// through a <c>let</c> binding, so a stricter hint would be LITERALLY right — but it would
    /// advise hiding mutation behind <c>let</c>, and a hint must not teach that. A <c>var</c>
    /// that documents mutation keeps its <c>var</c>.
    ///
    /// <para>A hint rather than a warning — the program is fine, a clearer form exists. A
    /// <c>var</c> declared WITHOUT an initializer is exempt, because its later assignment is what
    /// completes the declaration, not a change of mind.</para>
    /// </summary>
    private void HintNeverReassigned()
    {
        foreach (var (node, symbol) in _types.OwnReferences)
        {
            if (_reparsed.Contains(node)) continue;
            if (symbol is not LocalSymbol { IsMutable: true } local) continue;
            if (!ReferenceEquals(symbol.Declaration, node)) continue;
            if (node is not BindingStmt { Initializer: not null } binding) continue;
            if (local.Name == "_") continue;
            if (_nativeFiles.Contains(node.Span.File)) continue;
            if (!_used.Contains(symbol)) continue; // the unused warning already spoke
            if (_mutated.Contains(symbol)) continue;

            var source = _comp.Sources.GetText(binding.Span.File);
            var keyword = new Span(binding.Span.File, binding.Span.Start, binding.Span.Start + 3);
            DiagnosticNote[] fix = binding.Span.Start + 3 <= source.Length && source.AsSpan(binding.Span.Start, 3) is "var"
                ? [DiagnosticNote.Suggest("write 'let'", new Replacement(keyword, "let", Applicability.Safe))]
                : [];
            _de.Report("LYR-SEM0075", Severity.Warning, binding.NameSpan,
                $"'{local.Name}' is never reassigned — 'let' would do", fix);
        }
    }

    // ─── unused imports ────────────────────────────────────────────────────

    /// <summary>
    /// An imported name nobody in the importing file refers to. Selective imports warn per name,
    /// an alias warns as a whole; a bare <c>import a.b;</c> is left alone — what it binds is the
    /// module for qualified access, and that question belongs to the resolver, not guessed here.
    /// </summary>
    private void WarnUnusedImports()
    {
        foreach (var module in _comp.Modules)
        {
            if (_comp.Unwatched(module)) continue;
            // the prelude's imports are its sources: what it names, and the modules whose blocks it
            // puts in every module — it calls none of them itself
            if (ReferenceEquals(module, _comp.Prelude)) continue;

            var ast = _comp.AstOf(module);
            var inFile = _usedByFile.GetValueOrDefault(ast.Span.File);
            // a name only a doc link uses is used: 'lyric doc' follows the link through the import
            var linked = LinkedNames(module, ast);
            if (linked.Count > 0)
            {
                linked.UnionWith(inFile ?? []);
                inFile = linked;
            }
            var fileSpans = _useSpansByFile.GetValueOrDefault(ast.Span.File);
            // The imports told to go, in source order: of two that bring one module's blocks, the
            // first may go only while the second stays, and the second then has to.
            var going = new HashSet<ImportDecl>(ReferenceEqualityComparer.Instance);

            var allImports = new List<(Block? Enclosing, ImportDecl Import)>();
            CollectBlockImports(ast, null, allImports);

            foreach (var (enclosing, import) in allImports)
            {
                if (import.IsPublic) continue;
                var localBindings = enclosing is null ? null : _types.LocalImportBindings(import);
                var usedHere = UsedInImportScope(enclosing, import, inFile, fileSpans, localBindings);
                var otherLocalMods = enclosing is null ? null : ActiveLocalModulesAround(allImports, enclosing, import, going);
                var basePath = _comp.TryResolveImportPath(module, import.Path, out var p) ? p : import.Path;
                switch (import.Clause)
                {
                    case ImportSelective selective:
                    {
                        var rootItems = selective.EffectiveItems();
                        var leafUnused = new Dictionary<ImportLeaf, bool>(ReferenceEqualityComparer.Instance);
                        var groupAllUnused = new Dictionary<ImportSubgroup, bool>(ReferenceEqualityComparer.Instance);
                        bool MarkUnused(string[] prefix, IReadOnlyList<ImportNode> items)
                        {
                            var allUnused = true;
                            foreach (var item in items)
                            {
                                switch (item)
                                {
                                    case ImportSubgroup sub:
                                        var subUnused = MarkUnused([.. prefix, .. sub.Path], sub.Items);
                                        groupAllUnused[sub] = subUnused;
                                        if (!subUnused) allUnused = false;
                                        break;
                                    case ImportLeaf leaf:
                                        var u = IsUnusedImport(module, leaf.BoundName(prefix), usedHere, localBindings);
                                        leafUnused[leaf] = u;
                                        if (!u) allUnused = false;
                                        break;
                                }
                            }
                            return allUnused;
                        }

                        var noneUsed = MarkUnused(basePath, rootItems);
                        var brought = _comp.ImportedModules(module, import).ToArray();
                        var called = noneUsed ? BlockMethodOnlyItBrings(module, import, brought, usedHere, going, otherLocalMods) : null;
                        var gives = noneUsed && called is null && GivesConformanceOnlyItBrings(module, import, brought, going, otherLocalMods);
                        if (noneUsed && called is null) going.Add(import);

                        var whole = !noneUsed ? null
                            : called is not null ? (_comp.FindModule(basePath) is not null ? ModuleAlone(import) : null)
                            : gives ? WholeImport(import) is { } delete ? delete with { Applicability = Applicability.NeedsReview } : null
                            : WholeImport(import);
                        var help = called is not null
                            ? (_comp.FindModule(basePath) is not null
                                ? $"keep the module alone — it brings '{called}', which the file calls"
                                : $"keep the module — it brings '{called}', which the file calls")
                            : gives ? "take it out, unless the program needs a conformance the module gives"
                            : "take it out";

                        void EmitGroup(string[] prefix, IReadOnlyList<ImportNode> items, Replacement? subtreeRemoval)
                        {
                            for (var i = 0; i < items.Count; i++)
                            {
                                switch (items[i])
                                {
                                    case ImportSubgroup sub:
                                        var subRemoval = subtreeRemoval;
                                        if (subRemoval is null && !noneUsed && groupAllUnused[sub])
                                        {
                                            var subMods = SubgroupModules([.. prefix, .. sub.Path], sub.Items);
                                            var subCalled = BlockMethodOnlyItBrings(module, import, subMods, usedHere, going, otherLocalMods);
                                            var subGives = subCalled is null && GivesConformanceOnlyItBrings(module, import, subMods, going, otherLocalMods);
                                            if (subCalled is null && !subGives && items.Count > 1)
                                                subRemoval = ItemOutOf(items, i);
                                        }
                                        EmitGroup([.. prefix, .. sub.Path], sub.Items, subRemoval);
                                        break;
                                    case ImportLeaf leaf:
                                        var bound = leaf.BoundName(prefix);
                                        if (!leafUnused[leaf]) break;
                                        var fix = noneUsed ? whole
                                            : subtreeRemoval ?? (items.Count == 1 ? null : ItemOutOf(items, i));
                                        WarnIfUnusedImport(module, bound, leaf.NameSpan, usedHere, localBindings, fix, noneUsed ? help : "take it out");
                                        break;
                                }
                            }
                        }

                        EmitGroup(basePath, rootItems, subtreeRemoval: null);
                        break;
                    }
                    case ImportAlias alias:
                        WarnIfUnusedImport(module, alias.Alias, alias.Span, usedHere, localBindings, WholeImport(import));
                        break;
                    case null when basePath.Length > 0:
                        WarnIfUnusedImport(module, basePath[^1], import.Span, usedHere, localBindings, WholeImport(import));
                        break;
                }
            }
        }
    }

    private static void CollectBlockImports(Node node, Block? enclosing, List<(Block? Enclosing, ImportDecl Import)> found)
    {
        switch (node)
        {
            case Module m:
                foreach (var d in m.Declarations) CollectBlockImports(d, null, found);
                break;
            case Block b:
                foreach (var s in b.Statements) CollectBlockImports(s, b, found);
                break;
            case ImportDecl imp:
                found.Add((enclosing, imp));
                break;
            case ImportStmt impStmt:
                found.Add((enclosing, impStmt.Import));
                break;
            default:
                foreach (var child in AstChildren.Of(node)) CollectBlockImports(child, enclosing, found);
                break;
        }
    }

    private static HashSet<Symbol>? UsedInImportScope(
        Block? enclosing, ImportDecl import, HashSet<Symbol>? inFile,
        List<(Span At, Symbol Symbol)>? fileSpans, IReadOnlyList<ImportBindingSymbol>? localBindings)
    {
        if (enclosing is null) return inFile;
        var used = new HashSet<Symbol>(ReferenceEqualityComparer.Instance);
        if (fileSpans is not null)
        {
            foreach (var (at, symbol) in fileSpans)
                if (at.Start >= enclosing.Span.Start && at.End <= enclosing.Span.End)
                    used.Add(symbol);
        }
        if (inFile is not null && localBindings is not null)
        {
            foreach (var binding in localBindings)
                if (ReferenceEquals(binding.Declaration, import) && inFile.Contains(binding))
                    used.Add(binding);
        }
        return used;
    }

    private List<ModuleSymbol> ActiveLocalModulesAround(
        List<(Block? Enclosing, ImportDecl Import)> allImports, Block enclosing, ImportDecl self, HashSet<ImportDecl> going)
    {
        var active = new List<ModuleSymbol>();
        foreach (var (block, imp) in allImports)
        {
            if (block is null || ReferenceEquals(imp, self) || going.Contains(imp)) continue;
            if (block.Span.File == enclosing.Span.File
                && enclosing.Span.Start >= block.Span.Start && enclosing.Span.End <= block.Span.End)
                active.AddRange(_types.LocalImportModules(imp));
        }
        return active;
    }

    private ModuleSymbol[] SubgroupModules(string[] prefix, IReadOnlyList<ImportNode> items)
    {
        var mods = new List<ModuleSymbol>();
        foreach (var item in items)
        {
            switch (item)
            {
                case ImportSubgroup sub:
                    mods.AddRange(SubgroupModules([.. prefix, .. sub.Path], sub.Items));
                    break;
                case ImportLeaf leaf when leaf.IsSelf:
                    if (_comp.FindModule(prefix) is { } selfMod) mods.Add(selfMod);
                    break;
                case ImportLeaf leaf:
                    var parent = leaf.Path.Length == 1 ? prefix : (string[])[.. prefix, .. leaf.Path[..^1]];
                    var subPath = (string[])[.. parent, leaf.Path[^1]];
                    if (_comp.FindModule(subPath) is { } subMod) mods.Add(subMod);
                    else if (_comp.FindModule(parent) is { } parentMod) mods.Add(parentMod);
                    break;
            }
        }
        return mods.Distinct(ReferenceEqualityComparer.Instance).Cast<ModuleSymbol>().ToArray();
    }

    private Replacement? WholeImport(ImportDecl import) =>
        SourceEdits.DeleteStatement(_comp.Sources, import.Span);

    /// <summary>The first by name of the members the file calls that would be gone with this import
    /// — <c>x.toBytesBE()</c> through <c>import std.encoding { Hex };</c> —, a block of the imported
    /// module's or of one it passes on, which nothing else here brings: not another import that
    /// stays, not the prelude.</summary>
    private string? BlockMethodOnlyItBrings(ModuleSymbol module, ImportDecl import, IReadOnlyList<ModuleSymbol> broughtModules,
        HashSet<Symbol>? usedInFile, HashSet<ImportDecl> going, IReadOnlyList<ModuleSymbol>? localImports = null)
    {
        if (usedInFile is null || broughtModules.Count == 0) return null;
        var without = new HashSet<ImportDecl>(going, ReferenceEqualityComparer.Instance) { import };
        return usedInFile
            .Where(used => _comp.Extensions.BlockOf(used) is { } block && LeavesWithItsModule(block)
                && broughtModules.Any(brought => _comp.Brings(brought, block.Module))
                && !_comp.Sees(module, block.Module, without, localImports))
            .Select(used => used.Name).Order(StringComparer.Ordinal).FirstOrDefault();
    }

    /// <summary>Whether the imported module gives a conformance that may stand on this import alone:
    /// no use of it can be told from the file, as a constraint it satisfies names nothing of it.</summary>
    private bool GivesConformanceOnlyItBrings(ModuleSymbol module, ImportDecl import, IReadOnlyList<ModuleSymbol> broughtModules,
        HashSet<ImportDecl> going, IReadOnlyList<ModuleSymbol>? localImports = null)
    {
        if (broughtModules.Count == 0) return false;
        var without = new HashSet<ImportDecl>(going, ReferenceEqualityComparer.Instance) { import };
        return broughtModules.Any(brought => !_comp.Sees(module, brought, without, localImports) && _comp.Extensions.Blocks
            .Any(block => ReferenceEquals(block.Module, brought) && IsOrphanConformance(block)));
    }

    /// <summary>Whether a block's members can be lost with an import of its module: a block of
    /// methods reaches only where its module is seen. A conformance block reaches everywhere its
    /// module is in the program, and that its module is in the program follows from any use unless
    /// the block is an orphan.</summary>
    private static bool LeavesWithItsModule(ExtensionBlock block) =>
        block.Decl.Interfaces.Length == 0 || IsOrphanConformance(block);

    /// <summary>A conformance of a type another module declares to an interface another module
    /// declares: nothing that names the type or the interface loads the block's module.</summary>
    private static bool IsOrphanConformance(ExtensionBlock block)
    {
        bool DeclaredHere(string name) =>
            block.Module.Members.LookupLocal(name) is not (null or ImportBindingSymbol);
        return block.Decl.Interfaces.Length > 0
            && !(block.Target is { } target && DeclaredHere(target.Name))
            && !block.Decl.Interfaces.Any(i => i is NamedType { Path.Length: 1 } named && DeclaredHere(named.Path[0]));
    }

    /// <summary>The import as a module import, <c>import std.encoding;</c>: its names out, its blocks
    /// in sight.</summary>
    private Replacement? ModuleAlone(ImportDecl import)
    {
        if (import.Clause is not { } clause) return null;
        var text = _comp.Sources.GetText(clause.Span.File);
        var start = clause.Span.Start;
        while (start > 0 && text[start - 1] is ' ' or '\t') start--;
        return new Replacement(new Span(clause.Span.File, start, clause.Span.End), "", Applicability.Safe);
    }

    /// <summary>One item out of <c>{ a, b }</c>, with the comma that joins it to its neighbour.</summary>
    private static Replacement? ItemOutOf(IReadOnlyList<ImportNode> items, int i)
    {
        var file = items[i].Span.File;
        if (!file.IsValid || items.Count <= 1) return null;
        return i + 1 < items.Count
            ? new Replacement(new Span(file, items[i].Span.Start, items[i + 1].Span.Start), "", Applicability.Safe)
            : new Replacement(new Span(file, items[i - 1].Span.End, items[i].Span.End), "", Applicability.Safe);
    }

    /// <summary>What the module's scope answers for the first segment of each doc link of
    /// <paramref name="ast"/> that names something.</summary>
    private HashSet<Symbol> LinkedNames(ModuleSymbol module, Module ast)
    {
        var names = new HashSet<Symbol>(ReferenceEqualityComparer.Instance);
        var file = ast.Span.File;
        if (!file.IsValid || !ast.Declarations.Any(d => d is ImportDecl)) return names;
        var links = _comp.DocLinks ?? new DocLinks(_comp, _binding, _types);
        var targets = links.OfModuleTextWithSpans(module, ast, _comp.Sources.GetText(file), file)
            .Where(link => link.Hit?.Symbol is not null).Select(link => link.Target)
            .Concat(links.Of(module, ast).Where(link => link.Hit?.Symbol is not null).Select(link => link.Target));
        foreach (var target in targets)
            if (module.Members.Lookup(target.Split('.')[0]) is { } named) names.Add(named);
        return names;
    }

    private void WarnIfUnusedImport(ModuleSymbol module, string name, Span span,
        HashSet<Symbol>? usedInFile, IReadOnlyList<ImportBindingSymbol>? localBindings, Replacement? fix, string help = "take it out")
    {
        if (IsUnusedImport(module, name, usedInFile, localBindings))
            _de.Report("LYR-SEM0072", Severity.Warning, span, $"import '{name}' is never used",
                fix is { } change ? [DiagnosticNote.Suggest(help, change)] : []);
    }

    private bool IsUnusedImport(ModuleSymbol module, string name, HashSet<Symbol>? usedInFile,
        IReadOnlyList<ImportBindingSymbol>? localBindings = null)
    {
        if (localBindings is not null)
        {
            var matched = localBindings.Where(b => b.Name == name).ToList();
            if (matched.Count == 0) return false;
            foreach (var b in matched)
            {
                if (usedInFile is not null && (usedInFile.Contains(b) || usedInFile.Contains(b.Target)))
                    return false;
                if (b.Target is ModuleSymbol tm && usedInFile is not null)
                    foreach (var used in usedInFile)
                        if (ExtensionOwners.TryGetValue(used, out var owner) && _comp.Brings(tm, owner))
                            return false;
                if (b.Target is ModuleSymbol br && _comp.AstOf(br).Declarations.Any(d => d is ExtendDecl { Interfaces.Length: > 0 }))
                    return false;
            }
            return true;
        }

        // An unresolvable import already has the resolver's error; nothing to add.
        if (module.Members.LookupLocal(name) is not { } binding) return false;

        // A use may be bound to the import shell or to what it targets — the checker does both,
        // depending on the path the resolution took. Either one makes the import used.
        var target = binding is ImportBindingSymbol shell ? shell.Target : binding;
        if (usedInFile is not null
            && (usedInFile.Contains(binding) || usedInFile.Contains(target))) return false;

        // Importing a name brings the whole overload SET, and a call may have chosen any member
        // of it — the lookup above answers with the first. Without this the accounting warned
        // about a name the file demonstrably calls, which under --deny-warnings breaks a build
        // for correct code (found in the 4.0 sweep: net's UDP `localPort` is the TCP name's
        // second member).
        if (usedInFile is not null)
            foreach (var overload in module.Members.OverloadsLocal(name))
                if (usedInFile.Contains(overload)) return false;

        // A MODULE import is used when one of its extension methods resolved in this file:
        // 'import std.string as strings;' exists exactly for 's.trim()' (v1.15), and no name of
        // the module has to appear in the source for that.
        if (target is ModuleSymbol targetModule && usedInFile is not null)
            foreach (var used in usedInFile)
                if (ExtensionOwners.TryGetValue(used, out var owner) && _comp.Brings(targetModule, owner))
                    return false;

        // And when it brings conformances: 'import std.iter;' brings the blocks that make every
        // iterator one, for the whole program, and no name of the module appears for that.
        if (target is ModuleSymbol brings && _comp.AstOf(brings).Declarations.Any(d => d is ExtendDecl { Interfaces.Length: > 0 }))
            return false;

        return true;
    }

    /// <summary>Which module each extension METHOD belongs to — the lookup behind the rule that
    /// a used extension marks its module's import as used.</summary>
    private Dictionary<Symbol, ModuleSymbol> ExtensionOwners => _extensionOwners ??= Build();

    private Dictionary<Symbol, ModuleSymbol>? _extensionOwners;

    private Dictionary<Symbol, ModuleSymbol> Build()
    {
        var owners = new Dictionary<Symbol, ModuleSymbol>(ReferenceEqualityComparer.Instance);
        foreach (var block in _comp.Extensions.Blocks)
            foreach (var method in block.Methods)
                owners[method] = block.Module;
        return owners;
    }

    // ─── unreachable statements ────────────────────────────────────────────

    // The walk mirrors FlowAnalyzer's shape: every statement, and the expressions that carry
    // blocks of their own — lambdas and match expressions.

    /// <summary>
    /// A <c>void</c> under a name: written, the type is allowed — it has one value, and
    /// <c>?void</c>, <c>void[]</c> and <c>T = void</c> need it —, but a binding that holds it and a
    /// parameter that takes it say nothing. A warning; in generic code, where a <c>T</c> happens
    /// to be <c>void</c>, there is none — the binding is a <c>T</c>.
    /// </summary>
    private void WarnNamedVoid()
    {
        foreach (var (node, symbol) in _types.OwnReferences)
        {
            if (_reparsed.Contains(node)) continue;
            if (!ReferenceEquals(symbol.Declaration, node) || symbol.Name == "_") continue;
            if (_nativeFiles.Contains(node.Span.File)) continue;
            switch (node, symbol)
            {
                case (BindingStmt binding, LocalSymbol { Type: PrimitiveType { Kind: PrimitiveKind.Void } }):
                    _de.Report("LYR-SEM0173", Severity.Warning, binding.NameSpan,
                        $"'{binding.Name}' holds a 'void' — the type has one value, and a name for it says nothing; "
                        + "call for the effect, without the binding");
                    break;
                case (Param parameter, ParameterSymbol { Type: PrimitiveType { Kind: PrimitiveKind.Void } }):
                    _de.Report("LYR-SEM0173", Severity.Warning, parameter.NameSpan,
                        $"parameter '{parameter.Name}' is a 'void' — it takes the one value the type has, and says nothing");
                    break;
            }
        }
    }

    /// <summary>
    /// A <c>mut fn</c> generator on a value type: a generator holds its receiver as a
    /// call holds an argument, so a struct or an enum is COPIED into it — what the body writes to
    /// <c>this</c> stays in the copy, and the caller's value is as it was. Allowed, and warned
    /// about where the method is declared.
    /// </summary>
    private void WarnMutGenerator(FunctionDecl fn)
    {
        if (!fn.IsMut || fn.IsStatic || !CoroutineShape.IsCoroutine(fn)) return;
        _de.Report("LYR-SEM0172", Severity.Warning, fn.NameSpan,
            $"this generator changes a copy of 'this' — a generator holds its receiver as a call holds an argument, "
            + "and a value is copied into it: what '" + fn.Name + "' writes, the caller does not see",
            DiagnosticNote.Help("yield what changed, or make the type a class"));
    }

    private void WalkDecl(Decl decl)
    {
        switch (decl)
        {
            case FunctionDecl fn: WalkFunction(fn); break;
            case StructDecl s: foreach (var m in s.Members) if (m is FunctionDecl f) { WarnMutGenerator(f); WalkFunction(f); } break;
            case ClassDecl c: foreach (var m in c.Members) if (m is FunctionDecl f) WalkFunction(f); break;
            case EnumDecl e: foreach (var f in e.Methods) { WarnMutGenerator(f); WalkFunction(f); } break;
            case InterfaceDecl i: foreach (var f in i.Members) WalkFunction(f); break;
            case ExtendDecl x: foreach (var f in x.Methods) WalkFunction(f); break;
        }
    }

    private void WalkFunction(FunctionDecl fn)
    {
        if (fn.Body is not null) WalkBlock(fn.Body);
    }

    /// <summary>
    /// The first statement after one that always leaves the block is unreachable. One report per
    /// block rather than one per statement — everything after the first finding is unreachable
    /// for the same reason, and a cascade would say it once per line.
    /// </summary>
    private void WalkBlock(Block block)
    {
        var reported = false;
        for (var i = 0; i < block.Statements.Length; i++)
        {
            var stmt = block.Statements[i];
            if (!_inReparsed && !reported && i + 1 < block.Statements.Length && Flow.AlwaysExits(stmt, _types))
            {
                _de.Report("LYR-SEM0073", Severity.Warning, block.Statements[i + 1].Span,
                    "unreachable statement",
                    new DiagnosticNote(stmt.Span, "control flow leaves the block here"));
                reported = true;
            }
            WalkStmt(stmt);
        }
    }

    private void WalkStmt(Stmt stmt)
    {
        switch (stmt)
        {
            case Block b: WalkBlock(b); break;
            case BindingStmt { Initializer: { } init }: WalkExpr(init); break;
            case DestructuringStmt d: WalkExpr(d.Initializer); break;
            case LetPatternStmt lp:
                WalkExpr(lp.Initializer);
                if (lp.Else is { } le) WalkBlock(le);
                break;
            case ExprStmt es: WalkExpr(es.Expr); break;
            case TailExprStmt tail: WalkExpr(tail.Expr); break;
            case ReturnStmt { Value: { } v }: WalkExpr(v); break;
            case BreakStmt { Value: { } bv }: WalkExpr(bv); break;
            case ComptimeAssertStmt a: WalkExpr(a.Condition); break;
            case YieldStmt { Value: { } v }: WalkExpr(v); break;
            case ThrowStmt t: WalkExpr(t.Value); break;
            case DeferStmt de: WalkStmt(de.Body); break;
            case IfStmt f:
                WalkExpr(f.Condition);
                WalkBlock(f.Then);
                if (f.Else is { } e) WalkStmt(e);
                break;
            case WhileStmt w: WalkExpr(w.Condition); WalkBlock(w.Body); break;
            case DoWhileStmt d: WalkBlock(d.Body); WalkExpr(d.Condition); break;
            case ForInStmt fo: WalkExpr(fo.Iterable); WalkBlock(fo.Body); break;
            case TryStmt tr:
                WalkBlock(tr.Body);
                foreach (var c in tr.Catches) WalkBlock(c.Body);
                break;
            case MatchStmt m:
                WalkExpr(m.Scrutinee);
                foreach (var arm in m.Arms) WalkArm(arm);
                break;
        }
    }

    /// <summary>The binding a write or a <c>mut</c> call reaches THROUGH: the identifier at the
    /// root of the member, index, unwrap and cast chain.</summary>
    private void MarkMutated(Expr target)
    {
        var root = target;
        while (true)
        {
            switch (root)
            {
                case MemberExpr m: root = m.Target; continue;
                case IndexExpr ix: root = ix.Target; continue;
                case FieldByInfoExpr byInfo: root = byInfo.Target; continue;
                case PostfixExpr { Operator: PostfixOp.ForceUnwrap } fu: root = fu.Operand; continue;
                case CastExpr cs: root = cs.Operand; continue;
                case TypeTestExpr tt: root = tt.Operand; continue;
            }
            break;
        }
        if (root is IdentifierExpr id && _types.RefOf(id) is { } symbol) _mutated.Add(symbol);
    }

    private void WalkArm(MatchArm arm)
    {
        if (arm.Guard is { } guard) WalkExpr(guard);
        if (arm.Body is Block b) WalkBlock(b);
        else if (arm.Body is Expr e) WalkExpr(e);
    }

    private void WalkExpr(Expr expr)
    {
        switch (expr)
        {
            case LambdaExpr lam:
                if (lam.Body is Block b) WalkBlock(b);
                else if (lam.Body is Expr e) WalkExpr(e);
                break;
            case MatchExpr ma:
                WalkExpr(ma.Scrutinee);
                foreach (var arm in ma.Arms) WalkArm(arm);
                break;
            case LetCondExpr lc: WalkExpr(lc.Initializer); break;
            case IfExpr iff: WalkExpr(iff.Condition); WalkExpr(iff.Then); WalkExpr(iff.Else); break;
            case BlockExpr block: WalkBlock(block.Block); break;
            case LoopExpr loop: WalkBlock(loop.Body); break;
            case BinaryExpr bi: WalkExpr(bi.Left); WalkExpr(bi.Right); break;
            case UnaryExpr u:
                // '&x' hands x to a call that may write it (03 §2.3a).
                if (u.Operator is UnaryOp.PreInc or UnaryOp.PreDec or UnaryOp.Place) MarkMutated(u.Operand);
                if (u is { Operator: UnaryOp.Neg, Operand: IntLiteralExpr negLit })
                {
                    CheckLiteralInRange(negLit, negative: true);
                    break;
                }
                WalkExpr(u.Operand);
                break;
            case IntLiteralExpr lit:
                CheckLiteralInRange(lit, negative: false);
                break;
            case PostfixExpr p:
                if (p.Operator is PostfixOp.Inc or PostfixOp.Dec) MarkMutated(p.Operand);
                WalkExpr(p.Operand);
                break;
            case ComptimeExpr ct: WalkExpr(ct.Inner); break;
            case ThrowExpr te: WalkExpr(te.Value); break;
            case TryExpr tr:
                WalkExpr(tr.Value);
                foreach (var c in tr.Catches) WalkBlock(c.Body);
                break;
            case AssignExpr a:
                MarkMutated(a.Target);
                WalkExpr(a.Target);
                WalkExpr(a.Value);
                break;
            case CallExpr c:
                // an inline array C writes through is written where it lies
                foreach (var argument in c.Arguments)
                    if (_types.ViewArgumentOf(argument) is true && _types.TypeOf(argument) is InlineArrayOf)
                        MarkMutated(argument);
                if (c.Callee is MemberExpr callee
                    && _types.RefOf(callee) is FunctionSymbol { IsMut: true })
                    MarkMutated(callee.Target);
                // 'Counter.bump(c)' is 'c.bump()' (05 §4): the call the sema stored for it.
                if (_types.OperatorCallOf(c) is { Callee: MemberExpr meant }
                    && _types.RefOf(meant) is FunctionSymbol { IsMut: true })
                    MarkMutated(meant.Target);
                foreach (var arg in c.Arguments)
                {
                    // A reference-typed argument may be written by the callee — an array's
                    // elements, a class's fields. The analysis cannot see across the call, so a
                    // var handed over by reference conservatively counts as touched; a value
                    // argument (scalar, struct) is a copy and cannot be.
                    if (arg is IdentifierExpr passed
                        && _types.RefOf(passed) is LocalSymbol { IsMutable: true } byRef
                        && (byRef.Type is ArrayOf
                            || TypeFacts.Is(byRef.Type, TypeSymbolKind.Class)))
                        _mutated.Add(byRef);
                }
                WalkExpr(c.Callee);
                foreach (var arg in c.Arguments) WalkExpr(arg);
                break;
            case MemberExpr m: WalkExpr(m.Target); break;
            case IndexExpr ix: WalkExpr(ix.Target); WalkExpr(ix.Index); break;
            case FieldByInfoExpr byInfo: WalkExpr(byInfo.Target); WalkExpr(byInfo.Info); break;
            case PayloadByInfoExpr pb: WalkExpr(pb.Target); WalkExpr(pb.Variant); WalkExpr(pb.Field); break;
            case ComptimeIfExpr cif: WalkExpr(cif.Condition); WalkExpr(cif.Then); WalkExpr(cif.Else); break;
            case VariantInitExpr vi:
                WalkExpr(vi.Target); WalkExpr(vi.Variant);
                foreach (var f in vi.Fields) WalkExpr(f.Value);
                foreach (var r in vi.Rounds) WalkExpr(r.Item.Value);
                break;
            case CastExpr cs: WalkExpr(cs.Operand); break;
            case TypeTestExpr tt: WalkExpr(tt.Operand); break;
            case RangeExpr r: WalkExpr(r.Low); WalkExpr(r.High); break;
            case SliceRangeExpr sr: WalkExpr(sr.Low); WalkExpr(sr.High); break;
            case ArrayLitExpr arr: foreach (var e in arr.Elements) WalkExpr(e); break;
            case TupleLitExpr tu: foreach (var e in tu.Elements) WalkExpr(e); break;
            case StructInitExpr si:
                foreach (var f in si.Fields) WalkExpr(f.Value);
                foreach (var r in si.Rounds) WalkExpr(r.Item.Value);
                break;
            case WithExpr w: WalkExpr(w.Target); foreach (var f in w.Fields) WalkExpr(f.Value); break;
            case InterpolatedStringExpr fs:
                foreach (var seg in fs.Segments) if (seg is InterpHole h) WalkExpr(h.Expr);
                break;
        }
    }

    /// <summary>
    /// A literal that stayed at the DEFAULT type after adaptation had its chances must FIT that
    /// type. The checker types an unsuffixed literal <c>int</c> provisionally and every §3.1
    /// context that retargets it records the adapted type; what remains <c>int</c> with a
    /// magnitude beyond <c>int</c>'s range used to reach the lowering as raw bits and
    /// reinterpret to a negative number (found by the 2.0.1 audit). An ERROR in the warnings
    /// pass, deliberately: this walk is the one place that sees every literal with its FINAL
    /// type — checking eagerly in the checker would refuse the uint masks §3.1 allows.
    /// </summary>
    private void CheckLiteralInRange(IntLiteralExpr lit, bool negative)
    {
        if (_inReparsed) return;
        if (lit.Suffix is not null) return;
        if (_types.TypeOf(lit) is not PrimitiveType { Kind: PrimitiveKind.Int }) return;
        if (TypeFacts.IntLiteralFits(negative, lit.Value, PrimitiveKind.Int)) return;
        _de.Report("LYR-SEM0227", Severity.Error, lit.Span,
            "integer literal does not fit 'int' — annotate the uint type that holds it");
    }
}
