using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;

namespace Lyric.Parsing;

/// <summary>
/// The module and declaration parser, recursive descent.
///
/// Contextual keywords: <c>throws</c> and <c>type</c> are not in the keyword list — the lexer
/// yields them as identifiers and they are recognised here by position.
///
/// Member separation: in a struct or class a field needs a ',', a block-bodied method does not.
/// Enum variants are separated by ','.
/// In an interface, extend or enum body the members form a sequence without separators.
/// </summary>
public sealed partial class Parser
{
    /// <summary>Entry point for a whole file: an optional module header plus top-level declarations.</summary>
    public Module ParseModule()
    {
        try
        {
            return ParseModuleInner();
        }
        catch (NestingTooDeep deep)
        {
            // §12.4. Reported once, here, because the recursion that hit the bound has unwound
            // past every position that could have reported it — and a second diagnostic from the
            // recovery that followed would only describe the wreckage.
            _de.Report("LYR-PAR0045", Severity.Error, deep.At,
                $"nesting is deeper than this parser carries ({MaxNesting} levels, or fewer where its stack is smaller) — the language "
                + "sets no limit, this implementation does, and the alternative was taking the "
                + "process down");
            // the file is read as holding nothing: what follows from that — a 'main' missing, a name
            // an import does not find — is the wreckage, not another mistake
            _de.MarkUnparsed(new Span(deep.At.File, 0, _sm.GetText(deep.At.File).Length + 1));
            return new Module(null, [], deep.At);
        }
    }

    /// <summary>What this parser has read, for the flags of the tree it gives.</summary>
    private bool _readConst, _readNamedLength;

    private Module ParseModuleInner()
    {
        var start = _buffer.Current.Span;

        // Attributes at the top of the file bind to the HEADER when one follows, and to the first
        // declaration otherwise. The distinction has to fall here: once the header is parsed there
        // is no second place where module attributes could stand.
        var leading = ParseAttributeList();
        AttributeNode[] moduleAttributes = [];
        AttributeNode[] pending = [];
        if (AtModuleHeader) moduleAttributes = leading;
        else pending = leading;

        ModulePath? header = AtModuleHeader ? Begins(start, ParseModuleHeader(), moduleAttributes) : null;

        var decls = new List<Decl>();
        while (!_buffer.AtEnd)
        {
            var before = _buffer.Position;
            decls.Add(ParseTopLevelDecl(pending, start));
            TakeBlockMembers(decls);
            pending = [];
            if (_buffer.Position == before) _buffer.Advance(); // force progress
        }

        // Attributes with no declaration to bind to: at EOF the list would silently vanish.
        if (pending.Length > 0)
            _de.Report("LYR-PAR0042", Severity.Error, pending[0].Span,
                "an attribute must be followed by the declaration it applies to",
                DiagnosticNote.Help("top-level declarations start with 'module', 'import', 'pub', 'internal', 'private', 'sealed', 'fn', 'mut', 'inline', 'macro', 'struct', 'class', 'enum', 'interface', 'extend', 'type', 'opaque', 'let', 'var', or 'extern'"));

        MarkUnparsed(decls);

        var end = decls.Count > 0 ? decls[^1].Span : (header?.Span ?? start);
        return new Module(header, decls.ToArray(), Span.Union(start, end))
        {
            Attributes = moduleAttributes,
            NamesPointers = _namesPointers,
            MayHoldConstants = _readConst,
            MayNameLengths = _readNamedLength,
        };
    }

    /// <summary>
    /// Tells the engine which declarations hold a lexer or parser error: what
    /// the resolver and the checker would say about them is said about the recovery's leftovers,
    /// and the engine keeps it back. The parser's errors are found by their place, not counted as
    /// they come — the lexer reported its own before the first declaration was read.
    ///
    /// <para>An error that carries a safe fix leaves no wreckage: the parser reads the text as that
    /// fix writes it — a ';' between fields as ',', ':' in an initializer as '=', a jump where a value
    /// stands as its block, a list of interfaces as their chain. Its declaration is whole, and
    /// counting it broken kept back every other finding in it and synthesized none of its
    /// conformances: a type written ':: [Equatable, Debug]' had no 'debug', and the error said so
    /// wherever it was used. A safe fix of the parser is given only where that holds.</para>
    /// </summary>
    private void MarkUnparsed(List<Decl> decls)
    {
        if (decls.Count == 0) return;
        var file = decls[0].Span.File;
        var broken = _de.Diagnostics
            .Where(d => d.Severity == Severity.Error && d.Span.File == file
                        && (d.Code.StartsWith("LYR-PAR", StringComparison.Ordinal) || d.Code.StartsWith("LYR-LEX", StringComparison.Ordinal))
                        && !(d.Notes ?? []).Any(n => n.Fix is { Applicability: Applicability.Safe }))
            .Select(d => d.Span.Start)
            .Order()
            .ToList();
        if (broken.Count == 0) return;
        foreach (var decl in decls)
        {
            // the first error at or after the declaration's start, and whether it lies inside
            var at = broken.BinarySearch(decl.Span.Start);
            if (at < 0) at = ~at;
            if (at < broken.Count && broken[at] < Math.Max(decl.Span.End, decl.Span.Start + 1)) _de.MarkUnparsed(decl.Span);
        }
    }

    private bool AtAttributeStart =>
        _buffer.Check(TokenKind.AtIdentifier) || _buffer.Check(TokenKind.AtLBracket);

    /// <summary>
    /// Zero or more attributes: <c>@Name</c>, <c>@Name { field = expr, … }</c>,
    /// <c>@Name(value)</c>, or a group <c>@[Name, Name { … }, Name(value)]</c> — the group is
    /// the same list the stacked spelling declares. The VALUES are parsed as expressions; that
    /// they must be literals is a semantic rule, so the message can name the offending
    /// expression instead of refusing to read it — and which attribute admits the parenthesized
    /// form is the checker's rule too.
    /// </summary>
    private AttributeNode[] ParseAttributeList()
    {
        if (!AtAttributeStart) return [];

        var attributes = new List<AttributeNode>();
        var first = _buffer.Current.Span.Start;
        while (AtAttributeStart)
        {
            if (_buffer.Check(TokenKind.AtIdentifier))
            {
                var at = _buffer.Advance();
                // The single-segment case: the name is the token minus its '@'.
                attributes.Add(ParseAttributeEntry(at,
                    _sm.Slice(at.Span)[1..].ToString(),
                    new Span(at.Span.File, at.Span.Start + 1, at.Span.End)));
                continue;
            }

            // '@[A, B { x = 1 }, C(v)]' — the same list the stacked spelling declares. The
            // entries carry no '@' of their own, and at least one must stand, so '@[]' is
            // refused here. On a non-name the loop reports once and leaves the token where it
            // is, rather than building an attribute out of it for the sema to re-refuse.
            _buffer.Advance(); // '@['
            do
            {
                if (!_buffer.Check(TokenKind.Identifier))
                {
                    _de.Report("LYR-PAR0026", Severity.Error, _buffer.Current.Span,
                        $"expected attribute name, got {Shown(_buffer.Current)}");
                    break;
                }
                var name = _buffer.Advance();
                attributes.Add(ParseAttributeEntry(name,
                    _sm.Slice(name.Span).ToString(), name.Span));
            } while (_buffer.Match(TokenKind.Comma) && !_buffer.Check(TokenKind.RBracket));
            _buffer.Expect(TokenKind.RBracket, "LYR-PAR0018",
                "expected ']' to close the attribute group");
        }
        _buffer.Carry(_buffer.Current.Span.Start, first);
        return attributes.ToArray();
    }

    /// <summary>A declaration with attributes begins at the first of them, at
    /// <paramref name="first"/> (<see cref="Attributed"/>).</summary>
    private static T Begins<T>(Span first, T declaration, AttributeNode[] attributes) where T : Node =>
        attributes.Length == 0 ? declaration : declaration with { Span = Span.Union(first, declaration.Span) };

    /// <summary>One attribute, from its already-consumed first token: the rest of the path,
    /// then the arguments — a braces block of named fields, or one parenthesized value.</summary>
    private AttributeNode ParseAttributeEntry(Token first, string firstSegment, Span firstNameSpan)
    {
        var path = new List<string> { firstSegment };
        var pathEnd = first.Span;
        var nameSpan = firstNameSpan;
        while (_buffer.Match(TokenKind.Dot))
        {
            var segment = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0026",
                $"expected attribute name, got {Shown(_buffer.Current)}");
            path.Add(_sm.Slice(segment.Span).ToString());
            nameSpan = segment.Span;
            pathEnd = segment.Span;
        }

        var fields = new List<StructInitField>();
        Expr? positional = null;
        var end = pathEnd;
        if (_buffer.Check(TokenKind.LBrace))
        {
            _buffer.Advance();
            while (!_buffer.Check(TokenKind.RBrace) && !_buffer.AtEnd)
            {
                var nameTok = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0026",
                    $"expected field name, got {Shown(_buffer.Current)}");
                ExpectInitializerEqual(nameTok.Span,
                    "expected '=' in attribute arguments (':' is only for types)");
                var value = ParseSubExpr();
                fields.Add(new StructInitField(_sm.Slice(nameTok.Span).ToString(), value,
                    Span.Union(nameTok.Span, value.Span)) { NameSpan = nameTok.Span });
                if (!_buffer.Match(TokenKind.Comma)) break;
            }
            end = _buffer.Expect(TokenKind.RBrace, "LYR-PAR0018",
                "expected '}' to close attribute arguments").Span;
        }
        else if (_buffer.Check(TokenKind.LParen))
        {
            _buffer.Advance();
            positional = ParseSubExpr();
            if (_buffer.Check(TokenKind.RParen))
            {
                end = _buffer.Advance().Span;
            }
            else
            {
                _de.Report("LYR-PAR0018", Severity.Error, _buffer.Current.Span,
                    "expected ')' after the attribute value — the parenthesized form carries one");
                // Recover THROUGH the parenthesis: leaving its leftovers in the stream hands
                // them to the declaration parser, which then blames the attribute for missing
                // its declaration.
                while (!_buffer.Check(TokenKind.RParen) && !_buffer.Check(TokenKind.LBrace)
                    && !_buffer.AtEnd)
                    _buffer.Advance();
                end = _buffer.Check(TokenKind.RParen) ? _buffer.Advance().Span : pathEnd;
            }
        }

        return new AttributeNode(path.ToArray(), fields.ToArray(), Span.Union(first.Span, end))
            { PathSpan = Span.Union(first.Span, pathEnd), NameSpan = nameSpan, Positional = positional };
    }

    /// <summary>A <c>module</c> header ahead: the word, or in Lyric 5 the name <c>module</c> before a
    /// path — read as the header still, for the resolver to refuse it (LYR-RES0008) — or
    /// before <c>;</c> alone: Lyric 5's header, which names nothing and carries the module's
    /// attributes (<c>@When(…) module;</c>).</summary>
    private bool AtModuleHeader => _buffer.Check(TokenKind.Module)
        || AtContextual("module") && _buffer.Peek(1).TokenKind is TokenKind.Identifier or TokenKind.Semicolon;

    private ModulePath ParseModuleHeader()
    {
        var kw = _buffer.Advance(); // 'module'
        // Lyric 5's header names nothing: the path does
        var segments = _buffer.Check(TokenKind.Semicolon) ? Array.Empty<string>() : ParseDottedName();
        var semi = ExpectSemicolon();
        return new ModulePath(segments, Span.Union(kw.Span, semi.Span));
    }

    private Decl ParseTopLevelDecl(AttributeNode[] pending, Span pendingStart = default)
    {
        // Attributes precede 'pub'. The ones handed down come from the top of a header-less file.
        var attributes = pending;
        var start = pending.Length > 0 ? pendingStart : _buffer.Current.Span;
        if (AtAttributeStart)
        {
            var parsed = ParseAttributeList();
            attributes = pending.Length == 0 ? parsed : [.. pending, .. parsed];
        }

        var word = _buffer.Current.Span;

        if (_buffer.Check(TokenKind.Import))
        {
            RejectAttributes(attributes, "an import");
            return ParseImport(VisibilityWord.None, start);
        }

        var isPublic = ParseVisibility();

        // 'pub import' passes on what it binds; an import is otherwise its module's own,
        // and no other word says anything about it.
        if (_buffer.Check(TokenKind.Import))
        {
            RejectAttributes(attributes, "an import");
            if (isPublic is not VisibilityWord.Pub)
                _de.Report("LYR-PAR0053", Severity.Error, word,
                    "an import is its module's own — 'pub import' passes it on, and no other word goes here");
            return ParseImport(isPublic, start);
        }

        if (AtComptimeAssert())
        {
            RejectAttributes(attributes, "a 'comptime assert'");
            var asserted = ParseComptimeAssert();
            return new ComptimeAssertDecl(asserted, asserted.Span);
        }

        // 'sealed' before 'interface': a contextual word, and nothing else's.
        var isSealed = false;
        if (AtContextual("sealed"))
        {
            var sealedWord = _buffer.Advance();
            if (_buffer.Check(TokenKind.Interface)) isSealed = true;
            else _de.Report("LYR-PAR0048", Severity.Error, sealedWord.Span, "'sealed' stands before 'interface' only");
        }

        switch (_buffer.Current.TokenKind)
        {
            case TokenKind.Mut:
            case TokenKind.Fn:
            case TokenKind.Inline:
            case TokenKind.Macro:
                return ParseFunctionDecl(isPublic, start) with { Attributes = attributes };
            case TokenKind.Struct:
                return WithAttributes(ParseStructOrClass(isPublic, start, isClass: false), attributes);
            case TokenKind.Class:
                return WithAttributes(ParseStructOrClass(isPublic, start, isClass: true), attributes);
            case TokenKind.Enum:
                return WithAttributes(ParseEnum(isPublic, start), attributes);
            case TokenKind.Interface:
                return Attach(ParseInterface(isPublic, start, isSealed), attributes, "an interface");
            case TokenKind.Extend:
                return Attach(ParseExtend(isPublic, start), attributes, "an extend block");
            case TokenKind.Let:
            case TokenKind.Var:
                return Attach(ParseGlobalBinding(isPublic, start), attributes, "a global binding");

            default:
                // 'union Number { … }': contextual, a word of the start of a declaration only
                if (AtContextual("union") && _buffer.Peek(1).TokenKind == TokenKind.Identifier)
                    return WithAttributes(ParseStructOrClass(isPublic, start, isClass: false, isUnion: true), attributes);
                // 'bits Control: uint32 { … }': a word of the start of a declaration only
                if (AtContextual("bits") && _buffer.Peek(1).TokenKind == TokenKind.Identifier
                    && _buffer.Peek(2).TokenKind == TokenKind.Colon)
                    return WithAttributes(ParseBits(isPublic, start), attributes);
                if (AtConstDeclaration())
                    return Attach(ParseGlobalBinding(isPublic, start), attributes, "a constant");
                if (AtContextual("type"))
                    return Attach(ParseTypeAlias(isPublic, isOpaque: false, start), attributes, "a type alias");
                // 'extern "C" fn f(x: int): int = "abs";' — contextual like
                // 'type': the word stays an identifier everywhere else, so no program that names
                // something 'extern' loses that name.
                if (AtContextual("extern") && _buffer.Peek(1).TokenKind == TokenKind.StringLiteral)
                    return _buffer.Peek(2).TokenKind == TokenKind.LBrace
                        ? ParseExternBlock(isPublic, start, attributes)
                        : Attach(ParseExternDecl(isPublic, start), attributes, "an extern declaration");
                // 'extern fn', the standard library's '@Foreign("lib") extern fn' among it: a
                // program names the ABI. Read as 'extern "C"', said once.
                if (AtContextual("extern") && _buffer.Peek(1).TokenKind == TokenKind.Fn)
                    return ParseExternWithoutAbi(isPublic, start, attributes);
                // 'opaque type X = int;' — contextual like 'type' itself: neither word is a
                // keyword, so neither is taken from anyone's identifiers.
                if (AtContextual("opaque") && PeekContextual(1, "type"))
                {
                    _buffer.Advance(); // 'opaque'
                    return Attach(ParseTypeAlias(isPublic, isOpaque: true, start), attributes, "a type alias");
                }
                if (attributes.Length > 0)
                {
                    // '@Component' followed by something that opens no declaration. The list would
                    // vanish silently; instead the message says what an attribute may precede.
                    _de.Report("LYR-PAR0042", Severity.Error, attributes[0].Span,
                        "an attribute must be followed by the declaration it applies to",
                        DiagnosticNote.Help("top-level declarations start with 'module', 'import', 'pub', 'internal', 'private', 'sealed', 'fn', 'mut', 'inline', 'macro', 'struct', 'class', 'enum', 'interface', 'extend', 'type', 'opaque', 'let', 'var', or 'extern'"),
                        DiagnosticNote.Help("executable statements belong inside 'fn main()' or a function body"));
                    var stop = SynchronizeTopLevel();
                    return new ErrorDecl(Span.Union(start, stop));
                }
                _de.Report("LYR-PAR0025", Severity.Error, _buffer.Current.Span,
                    $"expected a declaration, got {Shown(_buffer.Current)}",
                    DiagnosticNote.Help("top-level declarations start with 'module', 'import', 'pub', 'internal', 'private', 'sealed', 'fn', 'mut', 'inline', 'macro', 'struct', 'class', 'enum', 'interface', 'extend', 'type', 'opaque', 'let', 'var', or 'extern'"),
                    DiagnosticNote.Help("executable statements belong inside 'fn main()' or a function body"));
                var end = SynchronizeTopLevel(); // skip to the next declaration start, so only ONE error
                return new ErrorDecl(Span.Union(start, end));
        }
    }

    /// <summary>
    /// The visibility word before a declaration, a member or a field:
    /// <c>pub</c>, <c>internal</c>, <c>private</c>, or none. One word: a second is reported and
    /// read past, the first one standing.
    /// </summary>
    private VisibilityWord ParseVisibility()
    {
        var word = WordOf(_buffer.Current.TokenKind);
        if (word == VisibilityWord.None) return word;
        _buffer.Advance();
        while (WordOf(_buffer.Current.TokenKind) != VisibilityWord.None)
            _de.Report("LYR-PAR0053", Severity.Error, _buffer.Advance().Span,
                "a declaration takes one visibility word — 'pub', 'internal' or 'private'");
        return word;
    }

    private static VisibilityWord WordOf(TokenKind kind) => kind switch
    {
        TokenKind.Pub => VisibilityWord.Pub,
        TokenKind.Internal => VisibilityWord.Internal,
        TokenKind.Private => VisibilityWord.Private,
        _ => VisibilityWord.None,
    };

    /// <summary>An attribute may precede a function, a struct, a class, an enum or the module
    /// header. Everywhere else the list is reported and dropped; the declaration itself parses
    /// on unharmed.</summary>
    private void RejectAttributes(AttributeNode[] attributes, string what)
    {
        if (attributes.Length == 0) return;
        _de.Report("LYR-PAR0042", Severity.Error, attributes[0].Span,
            $"an attribute cannot sit on {what} — a function, a struct, a class, an enum, "
            + "a member of one, or the module header carries one");
    }

    /// <summary>Every declaration carries attributes.</summary>
    private Decl Attach(Decl decl, AttributeNode[] attributes, string what)
    {
        if (attributes.Length == 0) return decl;
        return decl switch
        {
            InterfaceDecl i => i with { Attributes = attributes },
            ExtendDecl x => x with { Attributes = attributes },
            GlobalBindingDecl g => g with { Attributes = attributes },
            TypeAliasDecl t => t with { Attributes = attributes },
            FunctionDecl f => f with { Attributes = attributes },
            _ => decl, // recovery produced an ErrorDecl; the list is lost with the declaration
        };
    }

    private static Decl WithAttributes(Decl decl, AttributeNode[] attributes) => decl switch
    {
        _ when attributes.Length == 0 => decl,
        StructDecl s => s with { Attributes = attributes },
        ClassDecl c => c with { Attributes = attributes },
        EnumDecl e => e with { Attributes = attributes },
        _ => decl, // recovery produced an ErrorDecl; the list is lost with the declaration
    };

    private static Decl WithMemberAttributes(Decl member, AttributeNode[] attributes) => member switch
    {
        _ when attributes.Length == 0 => member,
        FunctionDecl f => f with { Attributes = attributes },
        StaticBindingDecl sb => sb with { Attributes = attributes },
        FieldDecl fd => fd with { Attributes = attributes },
        _ => member, // recovery; the list is lost with the member
    };

    /// <summary>Recovery: consumes tokens up to the next plausible declaration start (a keyword,
    /// the contextual 'type', or EOF). Returns the span of the last skipped token.</summary>
    private Span SynchronizeTopLevel()
    {
        var span = _buffer.Current.Span;
        while (!_buffer.AtEnd)
        {
            if (_buffer.Current.TokenKind is TokenKind.Module or TokenKind.Import or TokenKind.Pub
                or TokenKind.Internal or TokenKind.Private or TokenKind.Fn or TokenKind.Mut or TokenKind.Struct or TokenKind.Class or TokenKind.Enum
                or TokenKind.Interface or TokenKind.Extend or TokenKind.Let or TokenKind.Var
                or TokenKind.AtIdentifier)
                break;
            if (AtContextual("type") || AtContextual("extern") || AtConstDeclaration()) break;
            span = _buffer.Advance().Span;
        }
        return span;
    }

    // --- imports ---

    private Decl ParseImport(VisibilityWord word, Span start)
    {
        _buffer.Advance(); // 'import'
        var path = ParseDottedName();
        for (var i = 1; i < path.Length; i++)
        {
            if (path[i] == "self")
                _de.Report("LYR-PAR0026", Severity.Error, start,
                    "'self' can only appear as the leading package root or as a leaf inside '{ ... }'");
        }
        ImportClause? clause = null;
        if (_buffer.Check(TokenKind.LBrace)) clause = ParseSelectiveImport();
        else if (_buffer.Check(TokenKind.As))
        {
            clause = ParseAliasImport();
            if (_buffer.Check(TokenKind.LBrace))
                _de.Report("LYR-PAR0026", Severity.Error, _buffer.Current.Span,
                    "cannot combine an import alias 'as' with a '{ ... }' group");
        }
        var semi = ExpectSemicolon();
        return new ImportDecl(path, clause, Span.Union(start, semi.Span)) { IsPublic = word == VisibilityWord.Pub };
    }

    private ImportSelective ParseSelectiveImport()
    {
        var (items, span) = ParseImportBraceGroup(isRoot: true);
        var flat = items.All(i => i is ImportLeaf { Path: [not "self"] });
        var names = flat ? items.Cast<ImportLeaf>().Select(l => l.Path[0]).ToArray() : [];
        var spans = flat ? items.Cast<ImportLeaf>().Select(l => l.NameSpan).ToArray() : [];
        var renames = flat && items.Cast<ImportLeaf>().Any(l => l.Alias is not null)
            ? items.Cast<ImportLeaf>().Select(l => l.Alias).ToArray()
            : null;
        return new ImportSelective(names, span) { NameSpans = spans, Renames = renames, Items = items };
    }

    private (ImportNode[] Items, Span Span) ParseImportBraceGroup(bool isRoot)
    {
        var open = _buffer.Advance(); // '{'
        var items = new List<ImportNode>();
        while (!_buffer.Check(TokenKind.RBrace) && !_buffer.AtEnd)
        {
            items.Add(ParseImportItem());
            if (!_buffer.Match(TokenKind.Comma)) break;
        }
        var close = _buffer.Expect(TokenKind.RBrace, "LYR-PAR0018", "expected '}' to close import list");

        // At least one item: an empty list would be an import of nothing, kept without a word.
        if (items.Count == 0)
            _de.Report("LYR-PAR0026", Severity.Error, Span.Union(open.Span, close.Span),
                isRoot
                    ? "expected at least one import item — for the whole module, drop the braces"
                    : "expected at least one import item inside subgroup");

        return (items.ToArray(), Span.Union(open.Span, close.Span));
    }

    private ImportNode ParseImportItem()
    {
        var (first, firstSpan) = ExpectNamed("LYR-PAR0026", "import item");
        var segments = new List<string> { first };
        var lastSpan = firstSpan;
        while (_buffer.Match(TokenKind.Dot))
        {
            var (seg, segSpan) = ExpectNamed("LYR-PAR0026", "import path segment");
            segments.Add(seg);
            lastSpan = segSpan;
        }
        var pathSpan = Span.Union(firstSpan, lastSpan);

        if (segments.Count > 1 && segments.Contains("self"))
            _de.Report("LYR-PAR0026", Severity.Error, pathSpan,
                "'self' inside an import group must stand alone, not as part of a dotted path");

        if (_buffer.Check(TokenKind.LBrace))
        {
            if (segments is ["self"])
                _de.Report("LYR-PAR0026", Severity.Error, pathSpan,
                    "'self' in an import group imports the module itself and cannot open a subgroup");
            var (children, braceSpan) = ParseImportBraceGroup(isRoot: false);
            if (_buffer.Match(TokenKind.As))
            {
                var (_, badAliasSpan) = ExpectNamed("LYR-PAR0026", "name after 'as'");
                _de.Report("LYR-PAR0026", Severity.Error, badAliasSpan,
                    "an import alias 'as' can only appear on a leaf item, not on a subgroup");
            }
            return new ImportSubgroup(segments.ToArray(), children, Span.Union(firstSpan, braceSpan))
                { BraceSpan = braceSpan };
        }

        string? alias = null;
        Span aliasSpan = default;
        var endSpan = lastSpan;
        if (_buffer.Match(TokenKind.As))
        {
            (alias, aliasSpan) = ExpectNamed("LYR-PAR0026", "name after 'as'");
            endSpan = aliasSpan;
            if (_buffer.Check(TokenKind.LBrace))
            {
                _de.Report("LYR-PAR0026", Severity.Error, _buffer.Current.Span,
                    "an import alias 'as' can only appear on a leaf item, not before '{'");
                var (children, braceSpan) = ParseImportBraceGroup(isRoot: false);
                return new ImportSubgroup(segments.ToArray(), children, Span.Union(firstSpan, braceSpan))
                    { BraceSpan = braceSpan };
            }
        }

        return new ImportLeaf(segments.ToArray(), alias, Span.Union(firstSpan, endSpan))
        {
            NameSpan = lastSpan,
            AliasSpan = aliasSpan,
        };
    }

    private ImportClause ParseAliasImport()
    {
        var asKw = _buffer.Advance(); // 'as'
        var nameTok = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0026",
            $"expected alias name after 'as', got {Shown(_buffer.Current)}");
        return new ImportAlias(_sm.Slice(nameTok.Span).ToString(), Span.Union(asKw.Span, nameTok.Span));
    }

    // --- Functions (§3.1) ---

    /// <summary>
    /// <c>extern "abi" fn name(params): T [= "symbol"];</c> — a function whose body lives
    /// outside the program. The ABI string says which binder answers for it; the symbol names
    /// what that binder looks up, defaulting to the function's own name. Whether the ABI is one
    /// this compiler knows, and whether the signature can cross it, is the checker's question.
    /// </summary>
    private Decl ParseExternDecl(VisibilityWord isPublic, Span start)
    {
        var kw = _buffer.Advance(); // 'extern'
        var abiTok = _buffer.Advance(); // the string literal the caller peeked
        var abi = LiteralDecoder.DecodeString(_sm.Slice(abiTok.Span), abiTok.Span, _de, _sm);
        var spec = new ExternSpec(abi, null, Span.Union(kw.Span, abiTok.Span)) { AbiSpan = abiTok.Span };
        return ParseFunctionDecl(isPublic, start, spec: spec);
    }

    /// <summary><c>fn f() -&gt; T</c>, another language's return type: said, and read as <c>: T</c>.
    /// Always <c>true</c>: the type follows.</summary>
    private bool ReportReturnArrow()
    {
        var before = _buffer.Previous.Span;
        var arrow = _buffer.Advance().Span;
        _de.Report(new Diagnostic("LYR-PAR0016", Severity.Error, arrow, "a function's return type stands behind ':', not '->'",
            [DiagnosticNote.Suggest("write ':'",
                new Replacement(new Span(arrow.File, before.End, arrow.End), ":", Applicability.Safe))]));
        return true;
    }

    private Decl ParseExternWithoutAbi(VisibilityWord isPublic, Span start, AttributeNode[] attributes)
    {
        var kw = _buffer.Advance().Span; // 'extern'
        var foreign = attributes.Any(a => a.Path is [.., "Foreign"]);
        var written = foreign ? Span.Union(attributes[0].Span, kw) : kw;
        _de.Report(new Diagnostic("LYR-PAR0025", Severity.Error, written,
            "a function of a C library is declared 'extern \"C\" fn'"
            + (foreign ? " — '@Foreign' is the standard library's own" : ""),
            [DiagnosticNote.Suggest("name the ABI", new Replacement(written, "extern \"C\"",
                foreign ? Applicability.NeedsReview : Applicability.Safe))]));
        var spec = new ExternSpec("C", null, kw) { AbiSpan = kw };
        var declaration = ParseFunctionDecl(isPublic, start, spec: spec);
        return foreign ? declaration : Attach(declaration, attributes, "an extern declaration");
    }

    /// <summary>The functions of an <c>extern</c> block after its first, which
    /// <see cref="ParseTopLevelDecl"/> returned; taken by the list it is read into.</summary>
    private readonly Queue<Decl> _blockMembers = new();

    /// <summary>Adds the functions an <c>extern</c> block declared after its first.</summary>
    private void TakeBlockMembers(List<Decl> decls)
    {
        while (_blockMembers.Count > 0) decls.Add(_blockMembers.Dequeue());
    }

    /// <summary>
    /// <c>extern "C" { fn strlen(s: CStr): uint; fn abs(x: int32): int32; }</c>: the functions of
    /// one ABI declared together, each as it would be alone — its symbol after <c>=</c>, its
    /// <c>;</c>. A visibility word before <c>extern</c> is each function's that has none of its
    /// own. The first is returned, the rest wait in <see cref="_blockMembers"/>; an empty block
    /// declares nothing and is said once.
    /// </summary>
    private Decl ParseExternBlock(VisibilityWord isPublic, Span start, AttributeNode[] attributes)
    {
        if (attributes.Length > 0)
            _de.Report("LYR-PAR0042", Severity.Error, attributes[0].Span,
                "an attribute stands before one function, and this is a block of them — write it on the function inside");
        var kw = _buffer.Advance(); // 'extern'
        var abiTok = _buffer.Advance();
        var abi = LiteralDecoder.DecodeString(_sm.Slice(abiTok.Span), abiTok.Span, _de, _sm);
        _buffer.Advance(); // '{'
        var members = new List<Decl>();
        var head = new ExternSpec(abi, null, Span.Union(kw.Span, abiTok.Span)) { AbiSpan = abiTok.Span };
        while (!_buffer.Check(TokenKind.RBrace) && !_buffer.AtEnd)
        {
            var before = _buffer.Position;
            var memberStart = _buffer.Current.Span;
            var memberAttributes = AtAttributeStart ? ParseAttributeList() : [];
            var own = ParseVisibility();
            var visibility = own == VisibilityWord.None ? isPublic : own;
            // 'type Name;': a C struct of which only the name is known
            if (AtContextual("type") && _buffer.Peek(1).TokenKind == TokenKind.Identifier)
            {
                _buffer.Advance(); // 'type'
                var name = _buffer.Advance();
                var semi = _buffer.Expect(TokenKind.Semicolon, "LYR-PAR0016", "expected ';' after a type without content");
                if (memberAttributes.Length > 0)
                    _de.Report("LYR-PAR0042", Severity.Error, memberAttributes[0].Span,
                        "a type without content takes no attribute");
                members.Add(new StructDecl(visibility, _sm.Slice(name.Span).ToString(), [], [], [], Span.Union(memberStart, semi.Span))
                    { NameSpan = name.Span });
            }
            else
            {
                members.Add(ParseFunctionDecl(visibility, memberStart, spec: head) with { Attributes = memberAttributes });
            }
            if (_buffer.Position == before) _buffer.Advance(); // force progress
        }
        var close = _buffer.Expect(TokenKind.RBrace, "LYR-PAR0018", "expected '}' to close the extern block");
        // the block once it is closed, its span over its functions, and they pointing at it
        var block = new ExternBlock(isPublic, Span.Union(start, close.Span)) { Head = head };
        for (var i = 0; i < members.Count; i++)
            members[i] = members[i] switch
            {
                FunctionDecl fn => fn with { Extern = fn.Extern! with { Block = block } },
                StructDecl type => type with { OpaqueIn = block },
                var other => other,
            };
        block.Members.AddRange(members);
        if (members.Count == 0)
        {
            _de.Report("LYR-PAR0032", Severity.Error, close.Span, "an extern block declares functions and types without content: expected 'fn' or 'type'");
            return new ErrorDecl(Span.Union(start, close.Span));
        }
        foreach (var member in members.Skip(1)) _blockMembers.Enqueue(member);
        return members[0];
    }

    private FunctionDecl ParseFunctionDecl(VisibilityWord isPublic, Span start, bool isStatic = false,
        ExternSpec? spec = null)
    {
        // 'inline fn'
        var inlineWord = _buffer.Current.Span;
        var isInline = _buffer.Match(TokenKind.Inline);
        // the order is '[static] [inline] [mut] fn': 'inline static' is refused and read as what it
        // says — the rest of the member parses as written, no cascade
        if (isInline && !isStatic && _buffer.Check(TokenKind.Static))
        {
            var staticWord = _buffer.Current.Span;
            _de.Report(new Diagnostic("LYR-PAR0032", Severity.Error, staticWord, "'static' comes before 'inline': write 'static inline fn'",
                [DiagnosticNote.Suggest("write 'static inline'", new Replacement(Span.Union(inlineWord, staticWord), "static inline", Applicability.Safe))]));
            _buffer.Advance();
            isStatic = true;
        }
        var isMut = _buffer.Match(TokenKind.Mut);
        // 'macro name(...)': a function over syntax, written with its own word in the
        // place of 'fn' and nothing else about it different
        var isMacro = _buffer.Match(TokenKind.Macro);
        var keyword = default(Span);
        if (!isMacro)
        {
            var fnToken = _buffer.Expect(TokenKind.Fn, "LYR-PAR0032", $"expected 'fn', got {Shown(_buffer.Current)}");
            if (fnToken.TokenKind == TokenKind.Fn) keyword = fnToken.Span;
        }
        var name = ExpectNamed("LYR-PAR0026", "function name");
        var generics = _buffer.Check(TokenKind.Less) ? ParseGenericParams() : [];

        _buffer.Expect(TokenKind.LParen, "LYR-PAR0019", "expected '(' after function name");
        var parameters = ParseParamList(out var cVariadic);
        _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' after parameters");
        if (cVariadic is { } dots && spec is null)
            _de.Report("LYR-PAR0026", Severity.Error, dots,
                "a bare '...' is a C function's variadic arguments, in an extern \"C\" declaration — a Lyric "
                + "function's are a parameter, 'xs: T...'");

        // allowThrows: false — a trailing 'throws' here is the FUNCTION's clause, as it has been
        // since 1.0. For a coroutine function the checker moves it into the returned type, which
        // is what it has always described: the body runs at the pull, not at the call.
        // Whether the return type is written in parentheses: '(Task<int>) throws E' says the
        // 'throws' is the function's, where 'Task<int> throws E' could mean the task's.
        // The grouping leaves no node, so the declaration remembers it.
        var returnGrouped = false;
        TypeNode? returnType = null;
        if (_buffer.Check(TokenKind.Arrow) ? ReportReturnArrow() : _buffer.Match(TokenKind.Colon))
        {
            _groupedType = null;
            returnType = ParseType(allowThrows: false);
            returnGrouped = ReferenceEquals(_groupedType, returnType);
        }

        KeepsClause? keeps = null;
        if (AtContextual("keep")) keeps = ParseKeeps(_buffer.Advance().Span);

        ThrowsClause? throws = null;
        if (AtContextual("throws")) throws = ParseThrowsTypes(_buffer.Advance().Span);

        Block? body = null;
        Span end;
        if (spec is not null)
        {
            // An extern declaration has no body by definition; what it may carry is the symbol.
            if (_buffer.Match(TokenKind.Equal))
            {
                var symbolTok = _buffer.Expect(TokenKind.StringLiteral, "LYR-PAR0044",
                    $"expected the symbol as a string after '=', got {Shown(_buffer.Current)}");
                if (symbolTok.TokenKind == TokenKind.StringLiteral)
                    spec = spec with
                    {
                        Symbol = LiteralDecoder.DecodeString(_sm.Slice(symbolTok.Span), symbolTok.Span, _de, _sm),
                        SymbolSpan = symbolTok.Span,
                        Span = Span.Union(spec.Span, symbolTok.Span),
                    };
            }
            end = ExpectSemicolon("expected ';' to end the extern declaration — its body lives outside the program").Span;
        }
        else if (_buffer.Check(TokenKind.LBrace))
        {
            body = ParseBlock();
            end = body.Span;
        }
        else if (_buffer.Check(TokenKind.Semicolon))
        {
            end = _buffer.Advance().Span;
        }
        else if (_buffer.Check(TokenKind.FatArrow))
        {
            body = ParseExpressionBody(returnType);
            end = body.Span;
        }
        else
        {
            var prev = _buffer.Previous;
            var anchor = new Span(prev.Span.File, prev.Span.End, prev.Span.End);
            _de.Report("LYR-PAR0016", Severity.Error, anchor, "expected '{' or ';' to end function");
            end = anchor;
        }

        return new FunctionDecl(isPublic, isMut, isStatic, name.Name, generics, parameters, returnType, throws, body,
            Span.Union(start, end))
        {
            NameSpan = name.Span, Extern = spec, ReturnGrouped = returnGrouped, IsInline = isInline, IsMacro = isMacro,
            CVariadic = cVariadic, KeywordSpan = keyword, Keeps = keeps,
        };
    }

    /// <summary>What follows a signature's <c>keep</c>: <c>this</c> or a type, or a bracketed list
    /// of them.</summary>
    private KeepsClause ParseKeeps(Span keyword)
    {
        var self = false;
        var types = new List<TypeNode>();
        var end = keyword;

        void One()
        {
            if (_buffer.Check(TokenKind.This))
            {
                self = true;
                end = _buffer.Advance().Span;
                return;
            }
            var type = ParseType(allowThrows: false);
            types.Add(type);
            end = type.Span;
        }

        if (_buffer.Match(TokenKind.LBracket))
        {
            do
            {
                if (_buffer.Check(TokenKind.RBracket)) break;
                One();
            } while (_buffer.Match(TokenKind.Comma));
            var close = _buffer.Expect(TokenKind.RBracket, "LYR-PAR0008", "expected ']' to close the list of 'keep'");
            end = close.Span;
        }
        else
            One();

        return new KeepsClause(self, types.ToArray(), Span.Union(keyword, end));
    }

    /// <summary>
    /// <c>fn f(): T =&gt; e;</c>, another language's short body: one message, and the block it stands
    /// for, so that what follows is read as written and the function has the body meant.
    /// </summary>
    private Block ParseExpressionBody(TypeNode? returnType)
    {
        var arrow = _buffer.Advance().Span;
        // '=> { … }': the block is there, only the arrow is too much
        if (_buffer.Check(TokenKind.LBrace))
        {
            var block = ParseBlock();
            _de.Report(new Diagnostic("LYR-PAR0017", Severity.Error, arrow,
                "a function's body is a block — '=>' stands before a lambda's",
                [DiagnosticNote.Suggest("remove '=>'",
                    new Replacement(new Span(arrow.File, arrow.Start, block.Span.Start), "", Applicability.Safe))]));
            return block;
        }

        var value = ParseExpr(0);
        var end = _buffer.Check(TokenKind.Semicolon) ? _buffer.Advance().Span : Whole(value);
        var whole = new Span(arrow.File, arrow.Start, end.End);

        // Without a return type a call or an assignment is run; anything else was meant to be
        // returned, and the type it has is the writer's to name.
        var run = value is CallExpr or AssignExpr;
        var returns = returnType is null ? !run : !_sm.Slice(returnType.Span).SequenceEqual("void");
        var written = $"{{ {(returns ? "return " : "")}{_sm.Slice(Whole(value))}; }}";
        var certain = returnType is not null ? returns || run : run;
        _de.Report(new Diagnostic("LYR-PAR0017", Severity.Error, arrow,
            $"a function's body is a block — write '{(returns ? "{ return …; }" : "{ …; }")}'",
            [DiagnosticNote.Suggest("write the block",
                new Replacement(whole, written, certain ? Applicability.Safe : Applicability.NeedsReview))]));

        Stmt statement = returns ? new ReturnStmt(value, Whole(value)) : new ExprStmt(value, Whole(value));
        return new Block([statement], whole);
    }

    /// <summary>
    /// What follows a declaration's <c>throws</c> — or a lambda's:
    /// nothing — the bare form, <c>Error</c> — before the body, the <c>;</c>, an extern's <c>=</c> or
    /// a lambda's <c>=&gt;</c>; one type; or a bracketed list (the list rule, D5/D6). Several types
    /// without the brackets are the list rule's error, reported with the form to write and parsed as
    /// the list they meant.
    /// </summary>
    private ThrowsClause ParseThrowsTypes(Span keyword)
    {
        if (_buffer.Check(TokenKind.LBrace) || _buffer.Check(TokenKind.Semicolon) || _buffer.Check(TokenKind.Equal)
            || _buffer.Check(TokenKind.FatArrow))
            return new ThrowsClause([], keyword);

        if (_buffer.Check(TokenKind.LBracket)) return ParseThrownList(keyword);

        var first = ParseType();
        if (!_buffer.Check(TokenKind.Comma) && !_buffer.Check(TokenKind.Pipe)) return new ThrowsClause([first], Span.Union(keyword, first.Span));

        var types = new List<TypeNode> { first };
        while (_buffer.Match(TokenKind.Comma) || _buffer.Match(TokenKind.Pipe)) types.Add(ParseType());
        var all = Span.Union(first.Span, types[^1].Span);
        var thrown = string.Join(", ", types.Select(t => _sm.Slice(t.Span).ToString()));
        _de.Report(new Diagnostic("LYR-PAR0049", Severity.Error, all,
            $"several thrown types are a list — write 'throws [{thrown}]'",
            [DiagnosticNote.Suggest("write the list", new Replacement(all, $"[{thrown}]", Applicability.Safe))]));
        return new ThrowsClause(types.ToArray(), Span.Union(keyword, all));
    }

    /// <summary>A bracketed set after <c>throws</c>, <c>[A, B]</c>; an empty one is the list rule's
    /// error, the bare <c>throws</c> being the form that means <c>Error</c>.</summary>
    private ThrowsClause ParseThrownList(Span keyword)
    {
        var open = _buffer.Advance();
        var listed = new List<TypeNode>();
        while (!_buffer.Check(TokenKind.RBracket) && !_buffer.AtEnd)
        {
            listed.Add(ParseType());
            if (!_buffer.Match(TokenKind.Comma)) break;
        }
        var close = _buffer.Expect(TokenKind.RBracket, "LYR-PAR0004", "expected ']' to close the thrown types");
        if (listed.Count == 0)
            _de.Report("LYR-PAR0049", Severity.Error, Span.Union(open.Span, close.Span),
                "a 'throws' list names its types — the bare 'throws' is the one that means 'Error'");
        return new ThrowsClause(listed.ToArray(), Span.Union(keyword, close.Span));
    }

    /// <param name="cVariadic">Where a bare <c>...</c> closes the list — C's variadic arguments;
    /// whatever follows it is the closing parenthesis's to miss.</param>
    private Param[] ParseParamList(out Span? cVariadic)
    {
        cVariadic = null;
        var parameters = new List<Param>();
        if (_buffer.Check(TokenKind.RParen)) return parameters.ToArray();
        do
        {
            if (_buffer.Check(TokenKind.RParen)) break; // trailing comma
            if (_buffer.Check(TokenKind.DotDotDot))
            {
                cVariadic = _buffer.Advance().Span;
                break;
            }
            var start = _buffer.Current.Span;

            // '@callerExpr(actual)': which attribute a parameter takes is
            // the checker's rule, as it is for a declaration's.
            var attributes = ParseAttributeList();

            var isParams = _buffer.Match(TokenKind.Params);
            // In Lyric 5 'params' is a name; before a parameter's name it is still Lyric 4's
            // word, which the sema refuses with the form that replaced it (LYR-SEM0024).
            if (!isParams && AtContextual("params") && _buffer.Peek(1).TokenKind == TokenKind.Identifier
                && _buffer.Peek(2).TokenKind == TokenKind.Colon)
            {
                _buffer.Advance();
                isParams = true;
            }
            // 'keep x: T': a word before the name; 'keep: T' is a parameter of that name.
            var isKept = AtContextual("keep") && _buffer.Peek(1).TokenKind is TokenKind.Identifier or TokenKind.Amp;
            if (isKept) _buffer.Advance();
            // '&x: T': the mark at the parameter, never at the type.
            var isPlace = _buffer.Match(TokenKind.Amp);
            var name = ExpectNamed("LYR-PAR0026", "parameter name");
            _buffer.Expect(TokenKind.Colon, "LYR-PAR0031", "expected ':' after parameter name");
            var type = ParseType();
            // 'nums: int...': the variadic parameter names its element; it is an array of it.
            var isEllipsis = _buffer.Check(TokenKind.DotDotDot);
            if (isEllipsis) type = new ArrayType(type, Span.Union(type.Span, _buffer.Advance().Span));
            Expr? def = _buffer.Match(TokenKind.Equal) ? ParseExpr(0) : null;
            parameters.Add(new Param(isParams || isEllipsis, name.Name, type, def, Span.Union(start, def?.Span ?? type.Span))
                { NameSpan = name.Span, Attributes = attributes, IsPlace = isPlace, IsEllipsis = isEllipsis, IsKept = isKept });
        } while (_buffer.Match(TokenKind.Comma));
        return parameters.ToArray();
    }

    // --- Structs / Classes (§3.2/§3.3) ---

    /// <summary>Whether the fields being parsed are a <c>bits</c> type's, each with its bits.</summary>
    private bool _inBits;

    private Decl ParseBits(VisibilityWord isPublic, Span start)
    {
        _buffer.Advance(); // 'bits'
        var name = ExpectNamed("LYR-PAR0026", "bits name");
        _buffer.Advance(); // ':'
        var backing = ParseType();
        _inBits = true;
        _buffer.Expect(TokenKind.LBrace, "LYR-PAR0017", "expected '{' to open type body");
        var members = ParseTypeMembers();
        var close = _buffer.Expect(TokenKind.RBrace, "LYR-PAR0018", "expected '}' to close type body");
        _inBits = false;
        // a field is written through a place that may be written, as a union's is
        return new StructDecl(isPublic, name.Name, [], [],
            members.Select(m => m is FieldDecl f ? f with { IsVar = true } : m).ToArray(), Span.Union(start, close.Span))
        { NameSpan = name.Span, Backing = backing };
    }

    private Decl ParseStructOrClass(VisibilityWord isPublic, Span start, bool isClass, bool isUnion = false)
    {
        _buffer.Advance(); // 'struct' / 'class' / 'union'
        var name = ExpectNamed("LYR-PAR0026", isClass ? "class name" : isUnion ? "union name" : "struct name");
        var generics = _buffer.Check(TokenKind.Less) ? ParseGenericParams() : [];
        string?[]? delegates = null;
        var interfaces = _buffer.Check(TokenKind.ColonColon) ? ParseInterfaceList(out delegates, out _) : [];
        var bracketed = interfaces.Length == 0 || _listBracketed;
        _buffer.Expect(TokenKind.LBrace, "LYR-PAR0017", "expected '{' to open type body");
        var members = ParseTypeMembers();
        var close = _buffer.Expect(TokenKind.RBrace, "LYR-PAR0018", "expected '}' to close type body");
        var span = Span.Union(start, close.Span);
        return isClass
            ? new ClassDecl(isPublic, name.Name, generics, interfaces, members, span) { Delegates = delegates, NameSpan = name.Span, InterfacesBracketed = bracketed }
            : new StructDecl(isPublic, name.Name, generics, interfaces,
                // every field of a union is written through a place that may be written
                isUnion ? members.Select(m => m is FieldDecl f ? f with { IsVar = true } : m).ToArray() : members, span)
            { Delegates = delegates, NameSpan = name.Span, InterfacesBracketed = bracketed, IsUnion = isUnion };
    }

    // struct or class body: FieldDecl | FunctionDecl. A field needs a ',', a block-bodied method
    // does not.
    private Decl[] ParseTypeMembers()
    {
        var members = new List<Decl>();
        while (!_buffer.Check(TokenKind.RBrace) && !_buffer.AtEnd)
        {
            // Since 2.1 a member CARRIES its attribute list — the sema admits only the
            // row-less '@Deprecated' there, but which attributes exist where is its call,
            // not the grammar's.
            var first = _buffer.Current.Span;
            var attributes = AtAttributeStart ? ParseAttributeList() : [];

            var before = _buffer.Position;
            var member = Begins(first, WithMemberAttributes(ParseTypeMember(), attributes), attributes);
            members.Add(member);
            if (_buffer.Position == before) { _buffer.Advance(); continue; } // force progress

            if (_buffer.Check(TokenKind.RBrace)) break;

            // The ',' separates members, and only a FIELD needs it: without the rule `a: int b: int`
            // would be a valid line. Everything else has already closed itself — a block body ends
            // in '}', a bodiless method, a 'static let' and a 'type Item = …' end in ';'.
            if (member is FunctionDecl or StaticBindingDecl or AssociatedTypeDecl or ComptimeAssertDecl)
                _buffer.Match(TokenKind.Comma);
            // A field that ends with ';': the separator a statement takes, said where it stands and
            // read as the ',' it stands for, so the next member is read as it is.
            else if (_buffer.Check(TokenKind.Semicolon))
            {
                var semi = _buffer.Advance();
                _de.Report(new Diagnostic("LYR-PAR0064", Severity.Error, semi.Span,
                    "a field ends with ',' — ';' ends a statement",
                    [DiagnosticNote.Suggest("write ','", new Replacement(semi.Span, ",", Applicability.Safe))]));
            }
            else
                _buffer.Expect(TokenKind.Comma, "LYR-PAR0029", "expected ',' between members");
        }
        return members.ToArray();
    }

    private Decl ParseTypeMember()
    {
        var start = _buffer.Current.Span;

        // 'type Item = int;' binds an associated type of a conformance.
        if (AtContextual("type") && _buffer.Peek(1).TokenKind == TokenKind.Identifier)
            return ParseAssociatedType();

        if (AtComptimeAssert())
        {
            var asserted = ParseComptimeAssert();
            return new ComptimeAssertDecl(asserted, asserted.Span);
        }

        // Member forms: [word] [static] [mut] fn …  |  [word] static let …  |  [word] [var] a
        // field — the word one of 'pub', 'internal', 'private'. 'static' precedes
        // 'mut', so the order is unambiguous; 'mut static fn' does not exist. The sema rejects
        // the combination anyway: a static member has no receiver for 'mut' to apply to.
        var isPublic = ParseVisibility();

        if (_buffer.Check(TokenKind.Static))
        {
            _buffer.Advance();
            if (_buffer.Check(TokenKind.Let) || _buffer.Check(TokenKind.Var))
            {
                var binding = RequireNamedBinding(ParseBinding(), "static let");
                return new StaticBindingDecl(isPublic, binding, Span.Union(start, binding.Span));
            }
            return ParseFunctionDecl(isPublic, start, isStatic: true);
        }

        if (_buffer.Check(TokenKind.Fn) || _buffer.Check(TokenKind.Mut) || _buffer.Check(TokenKind.Inline))
            return ParseFunctionDecl(isPublic, start);

        // '[word] const name …': a constant of the type
        if (AtConstDeclaration())
        {
            var constant = ParseConst();
            return new StaticBindingDecl(isPublic, constant, Span.Union(start, constant.Span));
        }

        // 'var name: T' — the one word that makes a field writable.
        if (_buffer.Check(TokenKind.Var))
        {
            _buffer.Advance();
            return ParseField(start, isVar: true, isPublic);
        }

        return ParseField(start, isVar: false, isPublic);
    }

    private FieldDecl ParseField() => ParseField(_buffer.Current.Span, isVar: false, VisibilityWord.None);

    private FieldDecl ParseField(Span start, bool isVar, VisibilityWord visibility)
    {
        // A line that is no field is still read as one; what it names is not asked for later.
        var recovered = _quoteDepth == 0 && !_buffer.Check(TokenKind.Identifier);
        var name = ExpectNamed("LYR-PAR0026", "field name");
        recovered |= !_buffer.Check(TokenKind.Colon);
        _buffer.Expect(TokenKind.Colon, "LYR-PAR0031", "expected ':' after field name");
        var type = ParseType();
        Expr? low = null, high = null;
        if (_inBits)
        {
            if (AtContextual("at"))
            {
                _buffer.Advance();
                low = ParseExpr(0);
                if (low is RangeExpr { IsInclusive: true } range) (low, high) = (range.Low, range.High);
            }
            else _de.Report("LYR-PAR0031", Severity.Error, _buffer.Current.Span, "expected 'at' and the field's bits");
        }
        Expr? def = _buffer.Match(TokenKind.Equal) ? ParseExpr(0) : null;
        return new FieldDecl(name.Name, type, def, Span.Union(start, def?.Span ?? high?.Span ?? low?.Span ?? type.Span))
        {
            NameSpan = name.Span, IsVar = isVar, Visibility = visibility, BitLow = low, BitHigh = high, Recovered = recovered,
        };
    }

    // --- Enums (§3.4) ---

    private Decl ParseEnum(VisibilityWord isPublic, Span start)
    {
        _buffer.Advance(); // 'enum'
        var name = ExpectNamed("LYR-PAR0026", "enum name");
        var generics = _buffer.Check(TokenKind.Less) ? ParseGenericParams() : [];
        var interfaces = _buffer.Check(TokenKind.ColonColon) ? ParseInterfaceListWithoutBy() : [];
        var bracketed = interfaces.Length == 0 || _listBracketed;
        _buffer.Expect(TokenKind.LBrace, "LYR-PAR0017", "expected '{' to open enum body");

        var variants = new List<EnumVariant>();
        var membersBegin = false;
        while (!_buffer.Check(TokenKind.RBrace) && !_buffer.Check(TokenKind.Semicolon) && !_buffer.AtEnd)
        {
            // attributes before a variant's name (Lyric 5); before a member they are the member's
            var first = _buffer.Current.Span;
            var variantAttributes = AtAttributedVariant() ? ParseAttributeList() : [];
            // A member where a variant's name is expected: the ';' that ends the variants is
            // missing. Said once, and the members are read as what they are — 'static' and 'let'
            // were taken for two variants, and what was synthesized from those names failed to
            // parse in turn.
            if (AtEnumMember())
            {
                _de.Report("LYR-PAR0057", Severity.Error, _buffer.Current.Span,
                    "the variants of an enum end with ';' before its members — a ',' goes on to the next variant");
                membersBegin = true;
                break;
            }
            // No name: said, and nothing is made a variant of — a keyword read as one gave the
            // enum a variant 'let'.
            if (!_buffer.Check(TokenKind.Identifier) && WordOf(_buffer.Current.TokenKind) == VisibilityWord.None)
            {
                _de.Report("LYR-PAR0026", Severity.Error, _buffer.Current.Span,
                    $"expected enum variant name, got {Shown(_buffer.Current)}");
                _buffer.Advance();
                if (!_buffer.Match(TokenKind.Comma)) break;
                continue;
            }
            var before = _buffer.Position;
            variants.Add(Begins(first, ParseEnumVariant() with { Attributes = variantAttributes }, variantAttributes));
            if (_buffer.Position == before) { _buffer.Advance(); continue; }
            if (!_buffer.Match(TokenKind.Comma)) break;
        }

        var methods = new List<FunctionDecl>();
        var boundTypes = new List<AssociatedTypeDecl>();
        var statics = new List<StaticBindingDecl>();
        var asserts = new List<ComptimeAssertDecl>();
        if (_buffer.Match(TokenKind.Semicolon) || membersBegin)
            ParseMethodSequence(methods, types: boundTypes, statics: statics, asserts: asserts);

        var close = _buffer.Expect(TokenKind.RBrace, "LYR-PAR0018", "expected '}' to close enum body");
        return new EnumDecl(isPublic, name.Name, generics, interfaces, variants.ToArray(), methods.ToArray(),
            Span.Union(start, close.Span))
            { Types = boundTypes.ToArray(), Statics = statics.ToArray(), Asserts = asserts.ToArray(), NameSpan = name.Span, InterfacesBracketed = bracketed };
    }

    /// <summary>Does a member of an enum begin here — <c>fn</c>, <c>mut fn</c>, <c>static</c>,
    /// either behind a visibility word, an attribute, <c>type Item =</c> — where the variants are
    /// still being read? A visibility word before a NAME is a variant's (refused there,
    /// LYR-PAR0053), and <c>type</c> alone is a name.</summary>
    private bool AtEnumMember()
    {
        var at = WordOf(_buffer.Current.TokenKind) != VisibilityWord.None ? 1 : 0;
        return _buffer.Peek(at).TokenKind is TokenKind.Fn or TokenKind.Mut or TokenKind.Static or TokenKind.Inline
            || (at == 0 && (AtAttributeStart || AtComptimeAssert()))
            || (AtContextualAt(at, "const") && _buffer.Peek(at + 1).TokenKind == TokenKind.Identifier)
            || (at == 0 && AtContextual("type") && _buffer.Peek(1).TokenKind == TokenKind.Identifier
                && _buffer.Peek(2).TokenKind == TokenKind.Equal);
    }

    /// <summary>Do attributes stand here before a variant's name — not before a member's start
    /// (Lyric 5)? Read ahead over the list: each <c>@Name</c> with its dotted path and its
    /// braces or parentheses, each <c>@[…]</c> group, balanced.</summary>
    private bool AtAttributedVariant()
    {
        if (!AtAttributeStart) return false;
        var at = 0;
        while (true)
        {
            var kind = _buffer.Peek(at).TokenKind;
            if (kind == TokenKind.AtLBracket)
                at = PastBalanced(at);
            else if (kind == TokenKind.AtIdentifier)
            {
                at++;
                while (_buffer.Peek(at).TokenKind == TokenKind.Dot && _buffer.Peek(at + 1).TokenKind == TokenKind.Identifier)
                    at += 2;
                if (_buffer.Peek(at).TokenKind is TokenKind.LBrace or TokenKind.LParen) at = PastBalanced(at);
            }
            else
                return kind == TokenKind.Identifier && !(AtContextualAt(at, "type") && _buffer.Peek(at + 1).TokenKind == TokenKind.Identifier);
        }
    }

    /// <summary>The offset past the bracket that opens at <paramref name="at"/> and its match.</summary>
    private int PastBalanced(int at)
    {
        var depth = 0;
        do
        {
            switch (_buffer.Peek(at).TokenKind)
            {
                case TokenKind.LBrace or TokenKind.LParen or TokenKind.LBracket or TokenKind.AtLBracket: depth++; break;
                case TokenKind.RBrace or TokenKind.RParen or TokenKind.RBracket: depth--; break;
                case TokenKind.Eof: return at;
            }
            at++;
        } while (depth > 0);
        return at;
    }

    private bool AtContextualAt(int at, string word) =>
        _buffer.Peek(at).TokenKind == TokenKind.Identifier && _sm.Slice(_buffer.Peek(at).Span).ToString() == word;

    private EnumVariant ParseEnumVariant()
    {
        // A variant is as visible as its enum: the word belongs before 'enum'.
        if (WordOf(_buffer.Current.TokenKind) != VisibilityWord.None)
            _de.Report("LYR-PAR0053", Severity.Error, _buffer.Advance().Span,
                "a variant is as visible as its enum — the word stands before 'enum'");

        var nameTok = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0026",
            $"expected enum variant name, got {Shown(_buffer.Current)}");
        var name = _sm.Slice(nameTok.Span).ToString();

        if (_buffer.Check(TokenKind.LParen)) // tuple variant
        {
            _buffer.Advance();
            var fields = new List<TypeNode>();
            if (!_buffer.Check(TokenKind.RParen))
                do { fields.Add(ParseType()); } while (_buffer.Match(TokenKind.Comma) && !_buffer.Check(TokenKind.RParen));
            var close = _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' to close tuple variant");
            return new EnumVariant(name, fields.ToArray(), null, Span.Union(nameTok.Span, close.Span))
                { NameSpan = nameTok.Span };
        }

        if (_buffer.Check(TokenKind.LBrace)) // struct variant
        {
            _buffer.Advance();
            var fields = new List<FieldDecl>();
            while (!_buffer.Check(TokenKind.RBrace) && !_buffer.AtEnd)
            {
                // a payload's field is a field (Lyric 5, 11 §1 rule 4): it takes attributes as a struct's does
                var fieldStart = _buffer.Current.Span;
                var fieldAttributes = AtAttributeStart ? ParseAttributeList() : [];
                fields.Add(ParseField(fieldStart, isVar: false, VisibilityWord.None) with { Attributes = fieldAttributes });
                if (!_buffer.Match(TokenKind.Comma)) break;
            }
            var close = _buffer.Expect(TokenKind.RBrace, "LYR-PAR0018", "expected '}' to close struct variant");
            return new EnumVariant(name, null, fields.ToArray(), Span.Union(nameTok.Span, close.Span))
                { NameSpan = nameTok.Span };
        }

        // 'Read = 4': the integer C holds for it; the checker says where one may stand
        if (_buffer.Match(TokenKind.Equal))
        {
            var value = ParseExpr(0);
            return new EnumVariant(name, null, null, Span.Union(nameTok.Span, value.Span))
                { NameSpan = nameTok.Span, Value = value };
        }

        return new EnumVariant(name, null, null, nameTok.Span) { NameSpan = nameTok.Span }; // Unit
    }

    // --- Interfaces (§3.5) ---

    private Decl ParseInterface(VisibilityWord isPublic, Span start, bool isSealed = false)
    {
        _buffer.Advance(); // 'interface'
        var name = ExpectNamed("LYR-PAR0026", "interface name");
        var generics = _buffer.Check(TokenKind.Less) ? ParseGenericParams() : [];

        // 'interface B :: [A]' — B implies its parents: whoever conforms to B conforms to them
        // too. What the list does NOT do the sema explains where it matters; here it is just a
        // type list, shaped like the one on structs. (LYR-PAR0039 rejected this until v1.13.)
        var interfaces = _buffer.Check(TokenKind.ColonColon) ? ParseInterfaceListWithoutBy() : [];
        var bracketed = interfaces.Length == 0 || _listBracketed;

        _buffer.Expect(TokenKind.LBrace, "LYR-PAR0017", "expected '{' to open interface body");
        var members = new List<FunctionDecl>();
        var types = new List<AssociatedTypeDecl>();
        var statics = new List<StaticBindingDecl>();
        ParseMethodSequence(members, types: types, statics: statics); // a static member declares, through a constraint
        var close = _buffer.Expect(TokenKind.RBrace, "LYR-PAR0018", "expected '}' to close interface body");
        return new InterfaceDecl(isPublic, name.Name, generics, interfaces, members.ToArray(), Span.Union(start, close.Span))
            { NameSpan = name.Span, Types = types.ToArray(), IsSealed = isSealed, Statics = statics.ToArray(), InterfacesBracketed = bracketed };
    }

    // --- Extend (§3.6) ---

    private Decl ParseExtend(VisibilityWord isPublic, Span start)
    {
        _buffer.Advance(); // 'extend'
        // 'extend<T :: [C]> Target': the block's parameters before the target.
        var generics = _buffer.Check(TokenKind.Less) ? ParseGenericParams() : [];
        var target = ParseType();
        var interfaces = _buffer.Check(TokenKind.ColonColon) ? ParseInterfaceListWithoutBy() : [];
        var bracketed = interfaces.Length == 0 || _listBracketed;
        _buffer.Expect(TokenKind.LBrace, "LYR-PAR0017", "expected '{' to open extend body");
        var methods = new List<FunctionDecl>();
        var boundTypes = new List<AssociatedTypeDecl>();
        var statics = new List<StaticBindingDecl>();
        ParseMethodSequence(methods, types: boundTypes, statics: statics);
        var close = _buffer.Expect(TokenKind.RBrace, "LYR-PAR0018", "expected '}' to close extend body");
        return new ExtendDecl(isPublic, target, interfaces, methods.ToArray(), Span.Union(start, close.Span))
            { Types = boundTypes.ToArray(), Generics = generics, Statics = statics.ToArray(), InterfacesBracketed = bracketed };
    }

    /// <summary>
    /// A sequence of FunctionDecl without separators (interface, extend and enum methods).
    ///
    /// <para>The modifier order is the one of FunctionDecl: the visibility word and 'static' are
    /// read here, 'mut' and 'fn' by ParseFunctionDecl.</para>
    /// </summary>
    /// <param name="allowAttributes">True everywhere since 2.15, the sema admitting only
    /// '@Deprecated' (the Member target). It was false in an interface body until then, because
    /// deprecating an abstract member raised a conformance question nobody had answered: do
    /// implementations inherit the clock?
    ///
    /// <para>They do NOT. The deprecation reaches every use that resolves to the interface's
    /// member — which is the population that has to move — and an implementation is not a use. A
    /// conforming type MUST implement what the interface requires, so a warning there would be
    /// one nobody can act on without breaking conformance, and an unactionable warning is the
    /// thing this project keeps refusing to ship.</para></param>
    /// <param name="types">Where an associated type may stand — an interface's
    /// declaration <c>type Item;</c>, a conformance block's binding <c>type Item = int;</c> —
    /// the list it goes to.</param>
    /// <param name="statics">The list a <c>static let</c> goes to: an interface's declaration
    /// <c>static let zero: Self;</c>, a block's constant, an enum's (03 §4.1).
    /// Every member sequence takes one — LYR-PAR0040, which refused it in an enum, is retired.</param>
    private void ParseMethodSequence(List<FunctionDecl> methods, List<StaticBindingDecl> statics,
        bool allowAttributes = true, List<AssociatedTypeDecl>? types = null, List<ComptimeAssertDecl>? asserts = null)
    {
        while (!_buffer.Check(TokenKind.RBrace) && !_buffer.AtEnd)
        {
            var first = _buffer.Current.Span;
            var attributes = AtAttributeStart ? ParseAttributeList() : [];
            if (attributes.Length > 0 && !allowAttributes)
            {
                RejectAttributes(attributes, "an interface member");
                attributes = [];
            }
            if (types is not null && AtContextual("type") && _buffer.Peek(1).TokenKind == TokenKind.Identifier)
            {
                types.Add(Begins(first, ParseAssociatedType() with { Attributes = attributes }, attributes));
                continue;
            }

            if (asserts is not null && AtComptimeAssert())
            {
                RejectAttributes(attributes, "a 'comptime assert'");
                var asserted = ParseComptimeAssert();
                asserts.Add(new ComptimeAssertDecl(asserted, asserted.Span));
                continue;
            }

            var before = _buffer.Position;
            var start = _buffer.Current.Span;
            var isPublic = ParseVisibility();

            if (AtConstDeclaration())
            {
                var constant = ParseConst();
                statics.Add(new StaticBindingDecl(isPublic, constant, Span.Union(start, constant.Span)) { Attributes = attributes });
                continue;
            }

            var isStatic = false;
            if (_buffer.Check(TokenKind.Static))
            {
                _buffer.Advance();

                // 'static let' is a StaticBinding, as in a struct's or a class's body: an
                // interface's declaration, a block's constant, an enum's.
                if (_buffer.Check(TokenKind.Let) || _buffer.Check(TokenKind.Var))
                {
                    var binding = RequireNamedBinding(ParseBinding(), "static let");
                    statics.Add(Begins(first,
                        new StaticBindingDecl(isPublic, binding, Span.Union(start, binding.Span)) { Attributes = attributes }, attributes));
                    continue;
                }

                // every member sequence takes a static member (an interface's declares
                // through a constraint): LYR-PAR0041, which refused one in an interface, is retired
                isStatic = true;
            }

            methods.Add(Begins(first, ParseFunctionDecl(isPublic, start, isStatic) with { Attributes = attributes }, attributes));
            if (_buffer.Position == before) _buffer.Advance(); // force progress
        }
    }

    /// <summary><c>type Item;</c> or <c>type Item = T;</c>: an associated type declared,
    /// with its default, or bound; <c>type Iter :: [Iterator];</c> with what every answer conforms
    /// to, written as a type parameter's constraints are.</summary>
    private AssociatedTypeDecl ParseAssociatedType()
    {
        var start = _buffer.Advance().Span; // contextual 'type'
        var name = ExpectNamed("LYR-PAR0026", "associated type name");
        TypeNode[] bounds = [];
        var boundsBracketed = true;
        if (_buffer.Match(TokenKind.ColonColon))
        {
            bounds = ParseBounds("in an associated type's bound", commaEnds: false, out var delegates, out var bySpan, out boundsBracketed);
            ReportBy(delegates, bySpan);
        }
        TypeNode? type = null;
        if (_buffer.Match(TokenKind.Equal)) type = ParseType();
        var semi = ExpectSemicolon();
        return new AssociatedTypeDecl(name.Name, type, Span.Union(start, semi.Span)) { NameSpan = name.Span, Bounds = bounds, BoundsBracketed = boundsBracketed };
    }

    // --- Global binding & type alias (§2) ---

    /// <summary>A module-level <c>let</c> or <c>var</c>: filled
    /// eagerly at program start in declaration order; a <c>var</c> is written like a local one.
    /// Lyric 4 allowed <c>let</c> only.</summary>
    private Decl ParseGlobalBinding(VisibilityWord isPublic, Span start)
    {
        var binding = RequireNamedBinding(ParseBinding(), "a module-level binding");
        return new GlobalBindingDecl(isPublic, binding, Span.Union(start, binding.Span));
    }

    /// <summary>A constant has ONE name. Destructuring exists for local bindings only: a global
    /// slot is a named thing, and taking several names from one expression would let one
    /// declaration produce several slots.</summary>
    private BindingStmt RequireNamedBinding(Stmt parsed, string what)
    {
        if (parsed is BindingStmt named) return named;

        _de.Report("LYR-PAR0020", Severity.Error, parsed.Span,
            $"{what} needs a single name — destructuring is only allowed on local bindings");

        // The name is missing rather than wrong, so its span is the empty one at the start of what
        // stood there: inside the statement, which is what the containment rule asks for.
        return new BindingStmt(false, "<error>", null, null, parsed.Span)
            { NameSpan = parsed.Span with { End = parsed.Span.Start } };
    }

    private Decl ParseTypeAlias(VisibilityWord isPublic, bool isOpaque, Span start)
    {
        _buffer.Advance(); // contextual 'type'
        var name = ExpectNamed("LYR-PAR0026", "type alias name");
        // 'type Pair<T> = (T, T);': parameters as on any generic declaration.
        var generics = _buffer.Check(TokenKind.Less) ? ParseGenericParams() : [];
        // 'type FILE;' outside its block: said once, with where the line belongs, and read on as
        // an alias of 'int', so that what names the type has something to name
        if (!isOpaque && generics.Length == 0 && _buffer.Check(TokenKind.Semicolon))
        {
            var last = _buffer.Advance();
            _de.Report("LYR-PAR0028", Severity.Error, Span.Union(start, last.Span),
                $"'type {name.Name};' declares a C type of which only the name is known, and stands in an "
                + $"'extern \"C\"' block: 'extern \"C\" {{ type {name.Name}; }}'");
            return new TypeAliasDecl(isPublic, isOpaque, name.Name, new NamedType(["int"], [], name.Span) { NameSpan = name.Span },
                Span.Union(start, last.Span)) { NameSpan = name.Span, Generics = generics };
        }
        _buffer.Expect(TokenKind.Equal, "LYR-PAR0028", "expected '=' in type alias");
        var aliased = ParseType();
        var semi = ExpectSemicolon();
        return new TypeAliasDecl(isPublic, isOpaque, name.Name, aliased, Span.Union(start, semi.Span))
            { NameSpan = name.Span, Generics = generics };
    }

    // --- generics ---

    private GenericParam[] ParseGenericParams()
    {
        _buffer.Advance(); // '<'
        var parameters = new List<GenericParam>();
        do
        {
            // 'const N: int', a value parameter; 'const' alone stays a parameter's name
            var isValue = _buffer.Check(TokenKind.Identifier) && _sm.Slice(_buffer.Current.Span) is "const"
                && _buffer.Peek(1).TokenKind == TokenKind.Identifier;
            if (isValue) _buffer.Advance();
            var nameTok = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0026",
                $"expected type parameter, got {Shown(_buffer.Current)}");
            TypeNode? valueType = null;
            if (isValue)
            {
                _buffer.Expect(TokenKind.Colon, "LYR-PAR0031", "expected ':' and the type of the value parameter");
                valueType = ParseType();
            }
            TypeNode[] constraints = [];
            var constraintsBracketed = true;
            var end = valueType?.Span ?? nameTok.Span;
            if (_buffer.Match(TokenKind.ColonColon)) // T :: I, T :: I & J; a ',' begins the next parameter
            {
                constraints = ParseBounds("in a constraint", commaEnds: true, out var delegates, out var bySpan, out constraintsBracketed);
                ReportBy(delegates, bySpan);
                end = _boundsEnd;
            }
            // 'Rhs = Self': a default type argument.
            TypeNode? fallback = null;
            if (_buffer.Match(TokenKind.Equal))
            {
                fallback = ParseType();
                end = fallback.Span;
            }
            parameters.Add(new GenericParam(_sm.Slice(nameTok.Span).ToString(), constraints,
                Span.Union(nameTok.Span, end)) { NameSpan = nameTok.Span, Default = fallback, ConstraintsBracketed = constraintsBracketed, ValueType = valueType });
        } while (_buffer.Match(TokenKind.Comma) && !_buffer.Check(TokenKind.Greater) && !_buffer.Check(TokenKind.GreaterEqual));
        // A generic parameter list closes with a plain '>', never a '>>' — but an alias's may meet
        // its '=' unspaced, 'type Pair<T>= (T, T);', and the lexer reads that '>='.
        if (_buffer.Current.TokenKind == TokenKind.GreaterEqual) _buffer.SplitCurrentGreater();
        _buffer.Expect(TokenKind.Greater, "LYR-PAR0009", "expected '>' to close type parameters");
        return parameters.ToArray();
    }

    /// <param name="delegates">The field each entry delegates to — <c>Walker by legs</c>
    /// — by index, <c>null</c> where none; <c>null</c> as a whole when no entry does.</param>
    /// <param name="bySpan">The span of the first <c>by</c>, for a list that may not carry one.</param>
    private TypeNode[] ParseInterfaceList(out string?[]? delegates, out Span bySpan)
    {
        _buffer.Advance(); // '::'
        var interfaces = ParseBounds("after '::'", commaEnds: false, out delegates, out bySpan, out var bracketed);
        _listBracketed = bracketed;
        return interfaces;
    }

    /// <summary>Where the last bound after <c>::</c> ended: its type, or the <c>]</c> around it.</summary>
    private Span _boundsEnd;

    /// <summary>Whether the last interface list after <c>::</c> was one interface in brackets,
    /// <c>:: [I]</c>, for the node that holds it.</summary>
    private bool _listBracketed = true;

    /// <summary>What follows <c>::</c>: one interface, or several joined by
    /// <c>&amp;</c> — <c>:: I</c>, <c>:: I &amp; J</c>; one in brackets, <c>:: [I]</c>, is the set
    /// of one and so the interface. Several in a list, <c>:: [I, J]</c> or <c>:: I, J</c>, are
    /// refused (<c>LYR-PAR0066</c>) and read as joined. An entry may delegate, <c>Walker by legs</c>;
    /// where that has no place the caller says so.</summary>
    /// <param name="commaEnds">In a type parameter's constraint a <c>,</c> begins the next parameter.</param>
    /// <param name="bracketed">Whether it was one interface in brackets.</param>
    private TypeNode[] ParseBounds(string where, bool commaEnds, out string?[]? delegates, out Span bySpan, out bool bracketed)
    {
        var types = new List<TypeNode>();
        List<string?>? fields = null;
        var by = default(Span);
        var listed = default(Span);
        var inBrackets = 0;
        // What turns a list into the chain it is read as — a bracket of several goes, a comma
        // between two becomes '&' — for the fix of LYR-PAR0066. A bracket left open has none.
        var start = _buffer.Current.Span.Start;
        var edits = new List<(Span At, string Text)>();
        var fixable = true;
        void Entry()
        {
            types.Add(ParseType());
            _boundsEnd = types[^1].Span;
            string? field = null;
            if (AtContextual("by"))
            {
                var at = _buffer.Advance().Span;
                if (by == default) by = at;
                field = ExpectName("LYR-PAR0026", "the field to delegate to");
            }
            if (field is not null) fields ??= new List<string?>(Enumerable.Repeat<string?>(null, types.Count - 1));
            fields?.Add(field);
        }
        do
        {
            if (_buffer.Check(TokenKind.LBracket))
            {
                var group = new List<(Span At, string Text)> { (_buffer.Advance().Span, "") };
                var several = false;
                inBrackets++;
                Entry();
                while (_buffer.Check(TokenKind.Comma))
                {
                    var comma = _buffer.Advance().Span;
                    if (_buffer.Check(TokenKind.RBracket)) { group.Add((comma, "")); break; } // ':: [I,]': still one
                    if (listed == default) listed = comma;
                    several = true;
                    group.Add((comma, " &"));
                    Entry();
                }
                if (!_buffer.Check(TokenKind.RBracket)) fixable = false;
                _boundsEnd = _buffer.Expect(TokenKind.RBracket, "LYR-PAR0004", "expected ']' after the interface").Span;
                group.Add((_boundsEnd, ""));
                if (several) edits.AddRange(group);
            }
            else Entry();
            if (!commaEnds)
                while (_buffer.Check(TokenKind.Comma))
                {
                    var comma = _buffer.Advance().Span;
                    if (listed == default) listed = comma;
                    edits.Add((comma, " &"));
                    Entry();
                }
        } while (_buffer.Match(TokenKind.Amp));
        if (listed != default)
            _de.Report(new Diagnostic("LYR-PAR0066", Severity.Error, listed,
                $"several interfaces {where} are joined with '&': ':: I & J' — '[I, J]' is a set, one of them, not both",
                fixable ? [DiagnosticNote.Suggest("join them with '&'", Joined(start, edits))] : []));
        delegates = fields?.ToArray();
        bySpan = by;
        bracketed = types.Count == 1 && inBrackets == 1;
        return types.ToArray();
    }

    /// <summary>The bounds from <paramref name="start"/> to the last token read, as the chain they
    /// are read as: the text between the edits stays as written, comments and line breaks
    /// included.</summary>
    private Replacement Joined(int start, List<(Span At, string Text)> edits)
    {
        var end = _buffer.Peek(-1).Span;
        var text = _sm.GetText(end.File);
        var joined = new System.Text.StringBuilder();
        var at = start;
        foreach (var (span, with) in edits.OrderBy(e => e.At.Start))
        {
            joined.Append(text, at, span.Start - at).Append(with);
            at = span.End;
        }
        joined.Append(text, at, end.End - at);
        return new Replacement(new Span(end.File, start, end.End), joined.ToString(), Applicability.Safe);
    }

    /// <summary><c>by</c> after a bound that delegates nothing: a type parameter's constraint, an
    /// associated type's bound.</summary>
    private void ReportBy(string?[]? delegates, Span bySpan)
    {
        if (delegates is not null)
            _de.Report("LYR-PAR0047", Severity.Error, bySpan,
                "'by' delegates a conformance of a struct or a class to one of its fields; it has no place here");
    }

    /// <summary>An interface list where <c>by</c> has no place: an enum, an interface's parents,
    /// an extend block delegate nothing.</summary>
    private TypeNode[] ParseInterfaceListWithoutBy()
    {
        var interfaces = ParseInterfaceList(out var delegates, out var bySpan);
        if (delegates is not null)
            _de.Report("LYR-PAR0047", Severity.Error, bySpan,
                "'by' delegates a conformance of a struct or a class to one of its fields; it has no place here");
        return interfaces;
    }

    // --- Shared helpers ---

    private string[] ParseDottedName()
    {
        var segments = new List<string> { ExpectName("LYR-PAR0026", "module path segment") };
        while (_buffer.Match(TokenKind.Dot))
            segments.Add(ExpectName("LYR-PAR0026", "module path segment"));
        return segments.ToArray();
    }

    private string ExpectName(string code, string what) => ExpectNamed(code, what).Name;

    /// <summary>
    /// The name and the span it stands at.
    ///
    /// <para>On failure <see cref="TokenBuffer.Expect"/> returns the offending token without
    /// consuming it, so the span is the position where the name was expected — inside the
    /// declaration being parsed, which keeps the containment every <see cref="INamedDecl"/>
    /// promises.</para>
    /// </summary>
    private (string Name, Span Span) ExpectNamed(string code, string what)
    {
        // 'fn #{name}()' inside a quote: the name is a splice, which the content
        // holds as "#i" - the bridge sets the Ident's name in its place
        if (_quoteDepth > 0 && _buffer.Check(TokenKind.Hash) && _buffer.Peek(1).TokenKind == TokenKind.LBrace)
        {
            var splice = ParseSplice();
            return ("#" + splice.Index, splice.Span);
        }
        var tok = _buffer.Expect(TokenKind.Identifier, code, $"expected {what}, got {Shown(_buffer.Current)}");
        return (_sm.Slice(tok.Span).ToString(), tok.Span);
    }

    /// <summary>A contextual keyword: an identifier with exactly this text (for example 'throws' or
    /// 'type').</summary>
    private bool AtContextual(string word) =>
        _buffer.Check(TokenKind.Identifier) && _sm.Slice(_buffer.Current.Span).SequenceEqual(word);

    private bool PeekContextual(int offset, string word)
    {
        var token = _buffer.Peek(offset);
        return token.TokenKind == TokenKind.Identifier && _sm.Slice(token.Span).SequenceEqual(word);
    }
}
