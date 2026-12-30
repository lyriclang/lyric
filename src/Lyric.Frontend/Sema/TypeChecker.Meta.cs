using System.Numerics;
using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
    /// <summary>A macro takes syntax and gives syntax: every
    /// parameter and the result are types of <c>std.syntax</c>, or arrays of them; no type
    /// parameters, since a site hands over trees, not values with types.</summary>
    private void CheckMacroSignature(FunctionDecl fn)
    {
        var syntax = _comp.FindModule(["std", "syntax"]);
        var file = syntax is null ? FileId.None : _comp.AstOf(syntax).Span.File;
        bool Syntactic(TypeNode t) => t switch
        {
            ArrayType a => Syntactic(a.Element),
            NamedType n => (_binding.Resolve(n) is ImportBindingSymbol { Target: var imported } ? imported : _binding.Resolve(n)) is TypeSymbol { Declaration: { } d } && d.Span.File == file,
            _ => false,
        };
        foreach (var p in fn.Parameters)
            if (!Syntactic(p.Type))
                _de.Report("LYR-SEM0186", Severity.Error, p.Type.Span,
                    $"a macro takes syntax: '{p.Name}' needs a type of std.syntax (Expr, Block, Ident, Literal, Type, Stmt[] ...), as what a site hands over is a tree, not a value");
        if (fn.ReturnType is null || !Syntactic(fn.ReturnType))
            _de.Report("LYR-SEM0186", Severity.Error, fn.ReturnType?.Span ?? fn.NameSpan,
                $"a macro gives syntax back: '{fn.Name}' needs a return type of std.syntax (Expr, Stmt[], Block, Decl ...), which is what stands at the site");
        if (fn.Generics.Length > 0)
            _de.Report("LYR-SEM0186", Severity.Error, fn.Generics[0].Span, $"a macro has no type parameters: '{fn.Name}' sees syntax, which carries no types");
        // an attribute macro: its first parameter a declaration, its result one or several
        if (fn.Parameters.Length > 0 && IsDeclarationKind(fn.Parameters[0].Type) && fn.ReturnType is { } ret && Syntactic(ret)
            && !(ret is NamedType { Path: ["Decl"] } or ArrayType { Element: NamedType { Path: ["Decl"] } }))
            _de.Report("LYR-SEM0186", Severity.Error, ret.Span,
                $"an attribute macro gives declarations back: '{fn.Name}' takes a declaration and sits on one, so its result is a 'Decl' or a 'Decl[]' that stands in the declaration's place");
    }

    /// <summary>Whether a parameter type names a declaration of std.syntax: the marker of an
    /// attribute macro.</summary>
    private static bool IsDeclarationKind(TypeNode type) =>
        type is NamedType { Path: ["Decl" or "StructDecl" or "ClassDecl" or "FnDecl" or "EnumDecl" or "InterfaceDecl" or "ExtendDecl" or "LetDecl"] };

    /// <summary><c>quote { ... }</c>: a value of std.syntax - an Expr for a
    /// lone tail, Stmt[] or Block for statements, Decl or Decl[] for declarations, the expected type
    /// deciding where the content allows two. The splices are checked as the function's code,
    /// each against its position in the content: a name takes an Ident, a statement of its own
    /// takes statements, a block or an expression, an expression takes an expression, a name, a
    /// literal or a block.</summary>
    private LyrType CheckQuote(QuoteExpr q, SymbolTable scope, LyrType? expected)
    {
        var syntax = _comp.FindModule(["std", "syntax"]);
        if (syntax is null)
            return Report(q.Span, "LYR-SEM0194", "'quote' builds a tree of std.syntax, which this program does not reach — 'import std.syntax;' first");
        LyrType Of(string name) => syntax.Members.LookupLocal(name) is TypeSymbol t ? new NamedRef(t) : LyrType.Error;
        string? KindOf(LyrType? t) => t switch
        {
            NamedRef { Symbol: var s } when ReferenceEquals(syntax.Members.LookupLocal(s.Name), s) => s.Name,
            ArrayOf { Element: NamedRef { Symbol: var s } } when ReferenceEquals(syntax.Members.LookupLocal(s.Name), s) => s.Name + "[]",
            _ => null,
        };
        var positions = SplicePositions(q);
        for (var i = 0; i < q.Splices.Length; i++)
        {
            var type = CheckExpr(q.Splices[i], scope);
            if (type.IsError) continue;
            var kind = KindOf(type);
            var position = positions.GetValueOrDefault(i, "expression");
            var allowed = position switch
            {
                "name" => kind is "Ident",
                "type" => kind is "Type",
                "statement" => kind is "Stmt" or "Stmt[]" or "Block" or "Expr" or "Ident" or "Literal",
                _ => kind is "Expr" or "Ident" or "Literal" or "Block",
            };
            if (!allowed)
                _de.Report("LYR-SEM0193", Severity.Error, q.Splices[i].Span,
                    $"a splice in {position} position takes " + position switch
                    {
                        "name" => "an Ident",
                        "type" => "a Type",
                        "statement" => "statements, a block, an expression, a name or a literal",
                        _ => "an expression, a name, a literal or a block",
                    } + $" of std.syntax, not a '{TypeFacts.Display(type)}'");
        }
        _result.NoteQuote(q, _currentModule?.FullName ?? "");
        // A free name of the content is this module's wherever the tree ends up (rule 8): an
        // import it names is used here, though the content is checked nowhere.
        if (_currentModule is { } home)
        {
            void Mark(string name)
            {
                if (home.Members.LookupLocal(name) is ImportBindingSymbol imported) _binding.MarkQualifier(q.Span.File, imported);
            }
            void Walk(Node node)
            {
                switch (node)
                {
                    case IdentifierExpr id: Mark(id.Name); break;
                    case NamedType { Path: [var head, ..] }: Mark(head); break;
                    case SpliceExpr: return; // the function's code, checked above
                }
                foreach (var child in AstChildren.Of(node)) Walk(child);
            }
            foreach (var n in q.Content) Walk(n);
        }
        if (q.Declarations)
            return q.Content.Length == 1 && KindOf(expected) == "Decl" ? Of("Decl") : new ArrayOf(Of("Decl"));
        var wanted = KindOf(expected);
        if (q.Content is [TailExprStmt] && wanted is not ("Stmt[]" or "Block")) return Of("Expr");
        if (wanted == "Block") return Of("Block");
        return new ArrayOf(Of("Stmt"));
    }

    /// <summary>Where each splice of a quote stands: a name ("#i" as a declaration's name), a
    /// statement of its own, or an expression.</summary>
    private static Dictionary<int, string> SplicePositions(QuoteExpr q)
    {
        var positions = new Dictionary<int, string>();
        void Walk(Node node)
        {
            switch (node)
            {
                case INamedDecl { Name: ['#', .. var digits] } when int.TryParse(digits, out var named):
                    positions[named] = "name";
                    break;
                case NamedType { Path: [['#', .. var typeDigits]] } when int.TryParse(typeDigits, out var typed):
                    positions[typed] = "type";
                    break;
                case ExprStmt { Expr: SpliceExpr s }:
                    positions[s.Index] = "statement";
                    break;
                case TailExprStmt { Expr: SpliceExpr s }:
                    positions[s.Index] = "statement";
                    break;
                case SpliceExpr s:
                    positions.TryAdd(s.Index, "expression");
                    return; // its inner is the function's code, not the content's
            }
            foreach (var child in AstChildren.Of(node)) Walk(child);
        }
        foreach (var n in q.Content) Walk(n);
        return positions;
    }

    /// <summary>The scope of the module a quote wrote a name in, or <c>null</c>.</summary>
    private SymbolTable? HomeScope(string module) => _comp.FindModule(module.Split('.'))?.Members;

    /// <summary>The macro a bare name means here, or <c>null</c>.</summary>
    private static FunctionSymbol? MacroNamed(string name, SymbolTable scope) => scope.Lookup(name) switch
    {
        FunctionSymbol { IsMacro: true } f => f,
        ImportBindingSymbol { Target: FunctionSymbol { IsMacro: true } f } => f,
        _ => null,
    };

    /// <summary>
    /// <c>comptime e</c>: <c>e</c> is checked exactly as it would be
    /// without the prefix — the value is the same — and then held to what the evaluation can
    /// honour. The IR interpreter runs it as a function of its own, without the enclosing
    /// function's frame, so a local, a parameter or <c>this</c> has nothing to stand on there;
    /// and the value has to be one the lowering can write as a literal (<see cref="NoConstant"/>).
    /// A nested <c>comptime</c> is evaluated as part of the outer one.
    /// </summary>
    private LyrType CheckComptime(ComptimeExpr ct, SymbolTable scope, LyrType? expected, string? constant = null,
        bool mayBePerInstance = false)
    {
        var type = CheckExpr(ct.Inner, scope, expected);
        if (type.IsError) return type;

        // A question to std.meta is a constant of the type it asks about, which in
        // a generic body is known per instance: the lowering answers it there. No site — a site is
        // evaluated once.
        if (ct.AssertText is null && ct.Inner is CallExpr asked && IsMetaQuery(TargetSymbol(asked.Callee)))
        {
            _result.MarkMetaSite(ct);
            return type;
        }

        if (NoConstant(type, new HashSet<string>(StringComparer.Ordinal)) is { } why)
            return Report(ct.Span, "LYR-SEM0100",
                $"{(constant is null ? "a 'comptime' expression has to produce" : $"the constant '{constant}' has to be")} "
                + "a value the compiled module can hold as a literal — "
                + "a scalar, a string, or an array, a struct, an enum, a tuple, an optional or a 'Box' of such — "
                + $"and this one is '{TypeFacts.Display(type)}': {why}");

        // What the site binds itself — the locals of its block, a lambda's parameters, a loop's
        // variable — it may use and assign; what the enclosing function binds has
        // no frame at compile time, and a module's 'var' is the run's, not the build's.
        var ownNodes = SubtreeNodes(ct.Inner);
        bool Own(Symbol symbol) => symbol.Declaration is { } d && ownNodes.Contains(d);
        var pure = true;
        // a block's constant may name the type parameters around it: it is one per instance
        var perInstanceValue = mayBePerInstance && MentionsTypeParam(type);
        void Walk(Node? node)
        {
            switch (node)
            {
                case null: return;
                case ThisExpr t:
                    pure = false;
                    Report(t.Span, "LYR-SEM0100", "'this' cannot be used in a 'comptime' expression — "
                        + "it is evaluated before any receiver exists");
                    return;
                // A round's variable is its field's info, a constant. One whose rounds come
                // later stands in a body checked once and never built — its site is the rounds'.
                case IdentifierExpr known when _result.RefOf(known) is LocalSymbol round
                                              && (_result.KnownFieldOf(round) is not null || _result.KnownVariantOf(round) is not null
                                                  || _result.KnownMemberOf(round) is not null || _result.KnownParamOf(round) is not null
                                                  || _metaPending.Contains(round)):
                    if (_metaPending.Contains(round)) pure = false;
                    return;
                // a question to std.meta about a type known per instance, inside a larger site
                case CallExpr metaCall when !mayBePerInstance && IsMetaQuery(TargetSymbol(metaCall.Callee))
                                            && _result.TypeArgumentsOf(metaCall).Any(MentionsTypeParam):
                    pure = false;
                    Report(metaCall.Span, "LYR-SEM0100", "a 'comptime' expression is evaluated once, and this asks "
                        + "'std.meta' about a type known only per instance — ask it alone, 'comptime …', or outside it");
                    return;
                // any other call whose instance the enclosing instance decides: 'sizeOf<T>()', a
                // generic helper asked about 'T' — the site is lowered once, with no 'T' to set
                case CallExpr perInstance when _result.TypeArgumentsOf(perInstance).Any(MentionsTypeParam):
                    if (mayBePerInstance)
                    {
                        perInstanceValue = true;
                        foreach (var child in AstChildren.Of(perInstance)) Walk(child);
                        return;
                    }
                    pure = false;
                    Report(perInstance.Span, "LYR-SEM0100", "a 'comptime' expression is evaluated once, and this "
                        + "call is of a type known only per instance — call it outside 'comptime'");
                    return;
                // 'T.key()', 'Self.key()': which one is called is each instance's own
                case IdentifierExpr parameter when _result.RefOf(parameter) is GenericParamSymbol:
                    if (mayBePerInstance)
                    {
                        perInstanceValue = true;
                        return;
                    }
                    pure = false;
                    Report(parameter.Span, "LYR-SEM0100", $"a 'comptime' expression is evaluated once, and '{parameter.Name}' "
                        + "is a type known only per instance — ask it outside 'comptime'");
                    return;
                // a local constant is a value, not a local of the run
                case IdentifierExpr id when _result.RefOf(id) is LocalSymbol { Declaration: BindingStmt { IsConst: true } read }:
                    if (read.ConstSite is { } earlier && _result.IsPerInstanceSite(earlier)) perInstanceValue = true;
                    return;
                case IdentifierExpr id when _result.RefOf(id) is (LocalSymbol or ParameterSymbol) and var local && !Own(local):
                    pure = false;
                    Report(id.Span, "LYR-SEM0100", $"'{id.Name}' is a local of the enclosing function and "
                        + "cannot be used in a 'comptime' expression — only module-level names and its own can");
                    return;
                case AssignExpr a when !(RootOf(a.Target) is { } root && _result.RefOf(root) is LocalSymbol own && Own(own)):
                    pure = false;
                    Report(a.Span, "LYR-SEM0100", "a 'comptime' expression assigns only to what it binds itself — "
                        + "a module's variable belongs to the run, not to the build");
                    return;
                default:
                    foreach (var child in AstChildren.Of(node)) Walk(child);
                    return;
            }
        }
        Walk(ct.Inner);
        if (pure && perInstanceValue) _result.MarkPerInstanceSite(ct);

        // once: a hole of an f-string is checked twice — a site listed twice ran twice and
        // reported its error twice
        if (pure && !_result.ComptimeSites.Contains(ct)) _result.ComptimeSites.Add(ct);
        return type;
    }

    /// <summary>More than zero in a branch of a <c>comptime if</c> that each instance chooses for
    /// itself.</summary>
    private int _underInstanceChoice;

    private void CheckComptimeAssert(ComptimeAssertStmt asserted, SymbolTable scope)
    {
        // the text is a literal like any other: typed, so that a tool asking about it finds no error
        _result.SetType(asserted.Text, LyrType.String);
        var site = asserted.Condition;
        var type = CheckComptime(site, scope, LyrType.Bool, mayBePerInstance: true);
        _result.SetType(site, type);
        // under a branch an instance chooses, it is asked by the instances that choose it
        if (_underInstanceChoice > 0) _result.MarkPerInstanceSite(site);
        if (!type.IsError) CheckAssignable(site.Inner, type, LyrType.Bool, site.Span);
    }

    /// <summary>The name a place is reached through: <c>t</c> of <c>t[i].x</c>.</summary>
    private static IdentifierExpr? RootOf(Expr place) => place switch
    {
        IdentifierExpr id => id,
        IndexExpr i => RootOf(i.Target),
        MemberExpr m => RootOf(m.Target),
        _ => null,
    };

    /// <summary>
    /// Why a value of <paramref name="type"/> is no literal a <c>comptime</c> site can leave
    /// behind — <c>null</c> where it is one: a scalar, a string, and an array,
    /// an inline array, a tuple, an optional, a struct, an enum or a <c>Box</c> of such. A class
    /// is an object with an identity; a view shows an array it does not own; a function value
    /// holds its captures, a coroutine its stack, an interface value an object of any type.
    /// </summary>
    private string? NoConstant(LyrType type, HashSet<string> seen)
    {
        // a recursive enum, through its Box: once is enough — by the type's text with its
        // modules, since a substituted instance is a new record every time
        if (!seen.Add(TypeFacts.Display(type, s => s.Home is { } home ? $"{home.FullName}.{s.Name}" : s.Name))) return null;
        switch (type)
        {
            case PrimitiveType { Kind: PrimitiveKind.Void }:
                return "'void' is no value";
            case PrimitiveType:
                return null;
            case Optional o:
                return NoConstant(o.Inner, seen);
            case ArrayOf a:
                return NoConstant(a.Element, seen);
            case InlineArrayOf ia:
                return NoConstant(ia.Element, seen);
            case RangeOf r:
                return NoConstant(r.Element, seen);
            case TupleOf t:
                return t.Elements.Select(e => NoConstant(e, seen)).FirstOrDefault(why => why is not null);
            case SliceOf or StringViewType:
                return "a view shows an array or a string it does not own";
            case FnType:
                return "a function value holds what it captures";
            case CoroutineOf:
                return "a coroutine holds its stack";
        }
        switch (TypeFacts.SymbolOf(type))
        {
            case { } box when ReferenceEquals(box, _box):
                return NoConstant(PayloadTypes(box, type).Single(), seen);
            case { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Enum } ts:
                return PayloadTypes(ts, type).Select(p => NoConstant(p, seen)).FirstOrDefault(why => why is not null);
            case { Kind: TypeSymbolKind.Class } c:
                return $"'{c.Name}' is a class, an object with an identity, which no literal makes";
            case { Kind: TypeSymbolKind.Interface }:
                return "an interface value holds an object of any type";
        }
        return type is TypeParamType or AssocOf
            ? "its type is known only per instance, and a site is evaluated once"
            : "the compiled module has no literal for it";
    }

    // ------------------------------------------------------------------ std.meta

    /// <summary>'Self' read as a conformer while a default is set in place for it.</summary>
    private (GenericParamSymbol Param, LyrType Type)? _selfAs;

    /// <summary>The interface whose member is being checked: its defaults walk 'Self's fields.</summary>
    private TypeSymbol? _metaIface;

    /// <summary>The outermost function being checked — what a round parses again.</summary>
    private FunctionDecl? _outerFunction;

    /// <summary>The variables of loops over fields whose rounds come later: in the body checked
    /// once, what 'e.[f]' reads is no one's yet.</summary>
    private readonly HashSet<LocalSymbol> _metaPending = new(ReferenceEqualityComparer.Instance);

    /// <summary>The calls of <c>std.meta.attribute</c>, held to a round's variable once their
    /// arguments are bound.</summary>
    private readonly List<CallExpr> _metaAttributeCalls = [];

    /// <summary>Every variable whose rounds came after its body was checked once.</summary>
    private readonly HashSet<LocalSymbol> _metaPendingEver = new(ReferenceEqualityComparer.Instance);

    /// <summary>The type a round's variable holds a field of.</summary>
    private readonly Dictionary<LocalSymbol, LyrType> _roundOwner = new(ReferenceEqualityComparer.Instance);

    /// <summary>A file's tokens, lexed once for every part of it parsed again.</summary>
    private readonly Dictionary<FileId, List<Token>> _tokens = new();

    /// <summary>A question of std.meta: a function of its without a body, which the
    /// compiler answers.</summary>
    private static bool IsMetaQuery(Symbol? symbol) =>
        symbol is FunctionSymbol { Declaration: FunctionDecl { Body: null }, Name: "fields" or "members" or "attribute" or "variantAttribute" or "memberAttribute" or "parameterAttribute" or "typeAttribute" or "variants" or "conformances" or "hasConformance" or "typeName" or "qualifiedTypeName" or "isStruct" or "isClass" or "isEnum" or "isInterface" }
        && symbol.Home is { FullName: "std.meta" or "std.core" };

    /// <summary>
    /// <c>comptime for (f in fields&lt;T&gt;())</c>.
    /// The body is checked once, <c>f</c> a <c>FieldInfo</c>: what it names is bound, and what is
    /// wrong in it is said once. Where <c>T</c> is a type whose fields the checker reads here and
    /// the body reads a field through <c>e.[f]</c> or asks a <c>comptime</c> site about <c>f</c>,
    /// the body is then parsed again once per field and checked with <c>f</c> that field's info
    /// and <c>e.[f]</c> that field, of its own type — the rounds the lowering builds. A default's
    /// <c>Self</c> is known per conformer: the default is set in place for each
    /// (<see cref="ExpandMetaDefaults"/>). A type known only per instance elsewhere has its
    /// rounds built by the lowering, one body for all, and nothing for <c>e.[f]</c> to read
    /// (<c>LYR-SEM0185</c>).
    /// </summary>
    private void CheckMetaLoop(ForInStmt fo, CallExpr asked, LyrType element, SymbolTable scope)
    {
        var question = TargetSymbol(asked.Callee) as FunctionSymbol;
        var about = _result.TypeArgumentsOf(asked) is [var only, ..] ? only : LyrType.Error;
        var reads = Descendants(fo.Body).Any(n => n is FieldByInfoExpr or FieldTypeByInfo or PayloadByInfoExpr or TypeTestExpr or VariantInitExpr or ComptimeIfExpr
            or StructInitRound or ComptimeExpr or IfStmt { Comptime: true } or ForInStmt { Comptime: true }
            || n is CallExpr { Callee: IdentifierExpr { Name: "attribute" or "variantAttribute" or "memberAttribute" or "parameterAttribute" }
                                   or MemberExpr { Member: "attribute" or "variantAttribute" or "memberAttribute" or "parameterAttribute" } });
        var overFields = question?.Name == "fields";
        var overVariants = question?.Name == "variants";
        var overMembers = question?.Name == "members";
        var walks = overFields || overVariants || overMembers;
        var known = walks && about is not (TypeParamType or AssocOf or ErrorType);
        var perConformer = walks && about is TypeParamType { Param: var param }
                           && _metaIface?.SelfParam is { } self && ReferenceEquals(param, self);
        // a question about 'T.[f]' in the body checked once: the rounds come with f's
        var nestedPending = asked.TypeArguments is [FieldTypeByInfo { Info: var fieldVariable }, ..]
                            && scope.Lookup(fieldVariable) is LocalSymbol outer && _metaPending.Contains(outer);
        var rounds = reads && known && _outerFunction is not null;

        var loopScope = new SymbolTable(scope);
        var loopVar = new LocalSymbol(fo.Variable, element, false, fo);
        loopScope.TryDeclare(loopVar);
        _result.BindRef(fo, loopVar);
        if (rounds || perConformer && reads || nestedPending && reads)
        {
            _metaPending.Add(loopVar);
            _metaPendingEver.Add(loopVar);
        }
        var errorsBefore = _de.ErrorCount;
        CheckBlock(fo.Body, loopScope);
        _metaPending.Remove(loopVar);
        if (perConformer && reads && _outerFunction is { } @default && _de.ErrorCount == errorsBefore)
            _result.MarkMetaDefault(@default);
        if (!rounds || _de.ErrorCount != errorsBefore) return;

        var built = new List<TypeResult.MetaRound>();
        if (overVariants)
        {
            // a round per variant: 'v' that variant's info, 'e is v' and 'e.[v, p]' its forms
            foreach (var variant in MetaVariantsOf(about))
            {
                // 'Variants' is for an enum whose variants all are units: a
                // variant with a payload has no value without it, said as such at the entry
                if (_familyExpanding == "Variants" && variant.Payload.Length > 0)
                {
                    _de.Report("LYR-SEM0135", Severity.Error, fo.Span, $"the variant '{variant.Name}' has a payload, and no value without it");
                    continue;
                }
                if (ReparsedLoop(fo) is not { } fresh) return;
                var roundScope = new SymbolTable(scope);
                var variable = new LocalSymbol(fo.Variable, element, false, fresh);
                roundScope.TryDeclare(variable);
                _result.BindRef(fresh, variable);
                _result.SetKnownVariant(variable, variant);
                _roundOwner[variable] = about;
                _result.SetReparsedOwner(fresh, _outerFunction);
                using (_de.Within(new DiagnosticNote(fo.Span, $"in the round for the variant '{variant.Name}' of '{TypeFacts.Display(about)}'")))
                    CheckBlock(fresh.Body, roundScope);
                built.Add(new TypeResult.MetaRound(fresh.Body, variable, new TypeResult.MetaField(variant.Name, LyrType.Error, variant.Index, Visibility.Public, false, null)));
                _result.ReparsedRoots.Add(fresh);
            }
            _result.SetMetaRounds(fo, [.. built]);
            return;
        }
        if (overMembers)
        {
            // a round per member: 'm' that member's info, 'memberAttribute<A>(m)' what it carries
            foreach (var member in MetaMembersOf(about, _currentModule))
            {
                if (ReparsedLoop(fo) is not { } fresh) return;
                var roundScope = new SymbolTable(scope);
                var variable = new LocalSymbol(fo.Variable, element, false, fresh);
                roundScope.TryDeclare(variable);
                _result.BindRef(fresh, variable);
                _result.SetKnownMember(variable, member);
                _roundOwner[variable] = about;
                _result.SetReparsedOwner(fresh, _outerFunction);
                using (_de.Within(new DiagnosticNote(member.Declaration?.Span ?? fo.Span, $"in the round for the member '{member.Name}' of '{TypeFacts.Display(about)}'")))
                    CheckBlock(fresh.Body, roundScope);
                built.Add(new TypeResult.MetaRound(fresh.Body, variable, new TypeResult.MetaField(member.Name, LyrType.Error, 0, member.Visibility, false, null)));
                _result.ReparsedRoots.Add(fresh);
            }
            _result.SetMetaRounds(fo, [.. built]);
            return;
        }
        foreach (var field in MetaFieldsOf(about, _currentModule))
        {
            // a shape the family's synthesis has no form for (05 §14 rule 6): said as such, not as a missing member
            if (_familyExpanding is { } family && FamilyShapeRefusal(family, field) is { } why)
            {
                var fieldAt = DeclNameSpan(field.Symbol?.Declaration, default);
                _de.Report(new Diagnostic("LYR-SEM0135", Severity.Error, fo.Span, why)
                {
                    Labels = fieldAt.File.IsValid ? [new LabeledSpan(fieldAt, $"field '{field.Name}' declared here")] : null,
                });
                continue;
            }
            if (ReparsedLoop(fo) is not { } fresh) return;
            var roundScope = new SymbolTable(scope);
            var variable = new LocalSymbol(fo.Variable, element, false, fresh);
            roundScope.TryDeclare(variable);
            _result.BindRef(fresh, variable);
            _result.SetKnownField(variable, field);
            _roundOwner[variable] = about;
            _result.SetReparsedOwner(fresh, _outerFunction);
            using (_de.Within(new DiagnosticNote(field.Symbol?.Declaration?.Span ?? fo.Span,
                       $"in the round for the field '{field.Name}' of '{TypeFacts.Display(about)}'")))
                CheckBlock(fresh.Body, roundScope);
            built.Add(new TypeResult.MetaRound(fresh.Body, variable, field));
            _result.ReparsedRoots.Add(fresh);
        }
        _result.SetMetaRounds(fo, [.. built]);
    }

    /// <summary><c>std.meta.attribute&lt;A&gt;(f)</c>, <c>variantAttribute&lt;A&gt;(v)</c>,
    /// <c>memberAttribute&lt;A&gt;(m)</c>: the argument is the variable of a loop over
    /// fields, variants or members, whose round knows what it holds — or whose rounds come later.</summary>
    private void CheckFieldAttributeQuery(CallExpr call)
    {
        var query = (TargetSymbol(call.Callee) as FunctionSymbol)?.Name ?? "attribute";
        if (call.Arguments is [IdentifierExpr named] && _result.RefOf(named) is LocalSymbol round
            && (query switch
                {
                    "variantAttribute" => _result.KnownVariantOf(round) is not null,
                    "memberAttribute" => _result.KnownMemberOf(round) is not null,
                    "parameterAttribute" => _result.KnownParamOf(round) is not null,
                    _ => _result.KnownFieldOf(round) is not null,
                } || _metaPendingEver.Contains(round)))
            return;
        var (what, over) = query switch
        {
            "variantAttribute" => ("variant", "std.meta.variants"),
            "memberAttribute" => ("member", "std.meta.members"),
            "parameterAttribute" => ("parameter", "a member's parameters"),
            _ => ("field", "std.meta.fields"),
        };
        _de.Report("LYR-SEM0185", Severity.Error, call.Span,
            $"'{query}' reads the {what} that the variable of a 'comptime for' over '{over}' names, in a round of its own — "
            + $"here there is none: the type's {what}s are known only per instance, or this is no such loop's variable");
    }

    /// <summary>The attributes of what a round's variable holds — its field's, variant's or
    /// member's —, or none where it is pending.</summary>
    private AttributeNode[]? RoundAttributesOf(LocalSymbol round) =>
        _result.KnownFieldOf(round)?.Attributes ?? _result.KnownVariantOf(round)?.Attributes ?? _result.KnownMemberOf(round)?.Attributes
        ?? _result.KnownParamOf(round)?.Attributes;

    /// <summary><c>e.[f]</c>: in a round, the field whose info <c>f</c> holds —
    /// the member access it is, checked as one; in a body checked once whose rounds come later,
    /// no one's yet.</summary>
    private LyrType CheckFieldByInfo(FieldByInfoExpr access, SymbolTable scope, LyrType? expected)
    {
        CheckExpr(access.Info, scope);
        var round = access.Info is IdentifierExpr ? _result.RefOf(access.Info) as LocalSymbol : null;
        // 'E.[v]': the value of the unit variant the round names; in the body checked once,
        // 'Self' is no value yet and the rounds come later
        if (round is not null && _metaPending.Contains(round) && access.Target is IdentifierExpr { Name: "Self" }) return LyrType.Error;
        if (round is not null && _result.KnownVariantOf(round) is { } variant)
        {
            if (variant.Payload.Length > 0)
                return Report(access.Span, "LYR-SEM0185", $"'E.[v]' is the value of a unit variant, and '{variant.Name}' has a payload — build it with 'E.[v](…)' or 'E.[v] {{ … }}'");
            var value = new MemberExpr(access.Target, variant.Name, false, access.Span) { MemberSpan = access.Info.Span };
            var valueType = CheckExpr(value, scope, expected);
            if (!valueType.IsError && !LyrType.Equal(valueType, _roundOwner[round]))
                return Report(access.Target.Span, "LYR-SEM0185", $"'{_comp.TextOf(access.Info.Span)}' holds a variant of '{TypeFacts.Display(_roundOwner[round])}', and this is '{TypeFacts.Display(valueType)}'");
            _result.SetFieldMember(access, value);
            return valueType;
        }
        // a type's name as the target outside a round over variants: 'E.[v]' with no round, one refusal (not
        // 'E is a type, not a value' as well)
        if (TypeOfTypeExpr(access.Target, scope) is not null)
        {
            if (round is not null && _metaPending.Contains(round)) return LyrType.Error;
            return Report(access.Span, "LYR-SEM0185",
                "'E.[v]' is the value of the unit variant that the variable of a 'comptime for' over 'std.meta.variants' names, in a round of its own — here there is none");
        }
        var target = CheckExpr(access.Target, scope);
        if (round is not null && _result.KnownFieldOf(round) is { } field)
        {
            var owner = _roundOwner[round];
            if (!target.IsError && !LyrType.Equal(target, owner))
                return Report(access.Target.Span, "LYR-SEM0185",
                    $"'{_comp.TextOf(access.Info.Span)}' holds a field of '{TypeFacts.Display(owner)}', and this is '{TypeFacts.Display(target)}'");
            var member = new MemberExpr(access.Target, field.Name, false, access.Span) { MemberSpan = access.Info.Span };
            var savedTarget = _typedTarget;
            _typedTarget = access.Target;
            var type = CheckExpr(member, scope, expected);
            _typedTarget = savedTarget;
            _result.SetFieldMember(access, member);
            return type;
        }
        if (round is not null && _metaPending.Contains(round)) return LyrType.Error;
        return Report(access.Span, "LYR-SEM0185",
            "'e.[f]' reads the field that the variable of a 'comptime for' over 'std.meta.fields' names, in a round of its own — "
            + "here there is none: the type's fields are known only per instance, or this is no such loop's variable");
    }

    /// <summary>
    /// The defaults that walk <c>Self</c>'s fields, set in place for each
    /// conformer that takes them: the default parsed again and checked as the conformer's —
    /// <c>Self</c> and <c>this</c> the conformer, the scope the interface's, so it names what the
    /// interface's module names. Its rounds come with the check; the lowering builds the
    /// conformer's instance of the default from it. An error there names the conformer.
    /// </summary>
    private void ExpandMetaDefaults()
    {
        foreach (var (iface, member, conformer, self, entry) in _result.InheritedDefaults.ToArray())
        {
            if (!_result.IsMetaDefault(member) || _result.ExpansionOf(member, conformer) is not null) continue;
            if (_scope is not null && !(conformer.Home is { } taking && _scope.Contains(taking)) && !(iface.Home is { } owning && _scope.Contains(owning))) continue;
            if (iface.SelfParam is not { } selfParam || Reparsed(member) is not { } fresh) continue;
            if (conformer.Home is { } taker) _result.RegisterReparsed(fresh, taker);
            var saved = (_currentModule, _selfAs, _metaIface);
            // The family's defaults ask with the conformer's module: a conformer's
            // internal and private fields compare, hash and clone as its pub ones do. What is
            // wrong in them is said at the conformer's entry (05 §14 rule 6).
            var family = IsFamily(iface);
            _familyExpanding = family ? iface.Name : null;
            (_currentModule, _selfAs, _metaIface) = (SeesConformer(iface) ? conformer.Home : iface.Home, (selfParam, self), null);
            _result.Writing = conformer.Home; // what the expansion writes is the conformer's, whichever module's names its check saw
            var at = conformer.Declaration is INamedDecl named ? named.NameSpan : conformer.Declaration?.Span ?? member.Span;
            var ifaceName = iface.Name;
            var conformerName = conformer.Name;
            var written = _comp.Sources.OriginOf(entry.File) is { } origin ? origin.At : entry;
            using (_de.Within(new DiagnosticNote(at, $"'{member.Name}' of '{iface.Name}' set in place for '{conformer.Name}', which takes it"), family ? written : null,
                       family ? d => d with { Message = $"'{ifaceName}' is not synthesized for '{conformerName}': {d.Message} — write the member" } : null))
                CheckFunction(fresh, iface.Members, self);
            _familyExpanding = null;
            // the expansion is the conformer's, whichever module's names its check saw
            _currentModule = conformer.Home;
            _result.SetExpansion(member, conformer, fresh, self);
            _result.ReparsedRoots.Add(fresh);
            (_currentModule, _selfAs, _metaIface) = saved;
        }
    }

    /// <summary>The comptime loop at <paramref name="loop"/>'s place in its function parsed again.</summary>
    private ForInStmt? ReparsedLoop(ForInStmt loop)
    {
        if (_outerFunction is not { } outer || Reparsed(outer) is not { } fresh) return null;
        var found = Descendants(fresh).OfType<ForInStmt>().FirstOrDefault(f => f.Comptime && f.Span == loop.Span);
        if (found is not null) TakeReparsed(found, outer);
        return found;
    }

    /// <summary>Says whose <paramref name="root"/> is, a part of <paramref name="original"/> parsed again that is about to be
    /// checked: of a function already parsed again for another module, that one's, else the module being checked. Only what is
    /// written about is registered — of a round, the loop and not the function around it.</summary>
    private void TakeReparsed(Node root, FunctionDecl original)
    {
        if ((original.Body is { } body ? _result.ReparsedModuleOf(body) : null) is { } asker) _result.RegisterReparsed(root, asker);
        else if (_currentModule is { } current) _result.RegisterReparsed(root, current);
    }

    /// <summary>A function parsed again from its text: nodes of its own, the same spans. Who checks a part of it registers
    /// that part first (<see cref="TakeReparsed"/>).</summary>
    private FunctionDecl? Reparsed(FunctionDecl original)
    {
        var file = original.Span.File;
        if (!_tokens.TryGetValue(file, out var tokens))
            _tokens[file] = tokens = TokenBuffer.Lex(_comp.Sources, file, new DiagnosticEngine(_comp.Sources));
        var fresh = Parser.FunctionAt(_comp.Sources, tokens, original.Span);
        if (fresh is not null) TakeLengths(original, fresh);
        return fresh;
    }

    /// <summary>Gives the nodes parsed again what the resolver read on the first ones: the value of
    /// every length written by a name, and the number of every constant it folded. The text and the
    /// spans are the same, so each is found by its place.</summary>
    private static void TakeLengths(FunctionDecl original, FunctionDecl fresh)
    {
        var lengths = new Dictionary<Span, NamedLength>();
        var numbers = new Dictionary<Span, long>();
        foreach (var node in Descendants(original))
            if (node is ArrayType { LengthName: { } named }) lengths[named.Span] = named;
            else if (node is BindingStmt { FoldedNumber: { } number } constant) numbers[constant.Span] = number;
        if (lengths.Count == 0 && numbers.Count == 0) return;

        foreach (var node in Descendants(fresh))
            if (node is BindingStmt constant && numbers.TryGetValue(constant.Span, out var number))
                constant.FoldedNumber = number;
            else if (node is ArrayType { LengthName: { } again } && lengths.TryGetValue(again.Span, out var read))
                (again.Value, again.Symbol, again.Constant) = (read.Value, read.Symbol, read.Constant);
    }

    // ------------------------------------------------------------------ variants, payloads, initializers over infos

    /// <summary>The variable of a round — of a loop over <c>fields</c>, <c>variants</c> or a
    /// variant's <c>payload</c> —, named alone: known in its round, pending in the body checked
    /// once, or nothing.</summary>
    private LocalSymbol? RoundVariable(Expr e, SymbolTable scope) =>
        e is IdentifierExpr id && scope.Lookup(id.Name) is LocalSymbol local
        && (_result.KnownFieldOf(local) is not null || _result.KnownVariantOf(local) is not null || _result.KnownMemberOf(local) is not null
            || _result.KnownParamOf(local) is not null || _metaPendingEver.Contains(local))
            ? local : null;

    /// <summary>The family's member being set in place, while it is (05 §14 rule 6): a shape its
    /// synthesis has no form for is refused as such.</summary>
    private string? _familyExpanding;

    private static string? FamilyShapeRefusal(string family, TypeResult.MetaField field) => family switch
    {
        "Hashable" when field.Type is ArrayOf or SliceOf or InlineArrayOf { Element: ArrayOf or SliceOf } =>
            $"the field '{field.Name}' is an array or a view, which is no Hashable",
        "Clone" when field.Type is SliceOf or FnType => $"a field of type '{TypeFacts.Display(field.Type)}' has no synthesized clone",
        _ => null,
    };

    /// <summary>The five of 05 §14 and <c>TotalOrder</c>: their defaults in
    /// std.core ask with the conformer's module, and what is wrong in them is said at the
    /// conformer's entry (05 §14 rule 6).</summary>
    private static bool IsFamily(TypeSymbol iface) =>
        (iface.Home is { FullName: "std.core" }
         && iface.Name is "Equatable" or "Hashable" or "Ordered" or "TotalOrder" or "Clone" or "VariantName" or "Variants")
        // the serialization pair: a type's private fields are written and read as its pub ones are
        || (iface.Home is { FullName: "std.codec" } && iface.Name is "Encode" or "Decode");

    /// <summary>Whether the interface's defaults ask with the conformer's module (11 §4 rule 10):
    /// one marked <c>@SeesConformer</c> — std.core's family and
    /// std.codec's pair carry the marker, and a program's interface may —, and the family by
    /// name, for the std of a build without the marker.</summary>
    private bool SeesConformer(TypeSymbol iface)
    {
        if (IsFamily(iface)) return true;
        if (iface.Declaration is not InterfaceDecl { Attributes: { Length: > 0 } attributes }
            || _coreMembers?.LookupLocal("SeesConformer") is not TypeSymbol marker)
            return false;
        static Symbol? Through(Symbol? symbol)
        {
            while (symbol is ImportBindingSymbol { Target: { } target }) symbol = target;
            return symbol;
        }
        foreach (var attribute in attributes)
        {
            // bound where its module was checked, or looked up in the interface's module — the
            // prelude's name or a written path
            if (ReferenceEquals(Through(_result.RefOf(attribute)), marker)) return true;
            var named = attribute.Path is [var name]
                ? iface.Home?.Members.Lookup(name)
                : _comp.FindModule(attribute.Path[..^1])?.Members.LookupLocal(attribute.Path[^1]);
            if (ReferenceEquals(Through(named), marker)) return true;
        }
        return false;
    }

    /// <summary>A static default of an interface <paramref name="ts"/> conforms to,
    /// reached as <c>E.m(…)</c>: its type with <c>Self</c> the conformer, or nothing.</summary>
    private (LyrType, FunctionSymbol)? StaticDefaultOf(TypeSymbol ts, string member, LyrType self)
    {
        foreach (var (iface, subst) in InterfacesOf(ts))
            if (iface.Members.LookupLocal(member) is FunctionSymbol { IsStatic: true, Declaration: FunctionDecl { Body: not null } } fn)
                return (Substitute(FnTypeOf(fn), WithSelf(subst, iface, self)), fn);
        return null;
    }

    private const string RoundsMessage =
        "in a round of its own — here there is none: the type is known only per instance, or this is no such loop's variable";

    /// <summary><c>comptime for (p in m.parameters)</c>: the body once per
    /// parameter of the function the member round names, <c>p</c> that parameter's info —
    /// <c>parameterAttribute&lt;A&gt;(p)</c> what it carries. Where <c>m</c> is pending, the body is
    /// checked once and the rounds come with <c>m</c>'s.</summary>
    private void CheckParameterLoop(ForInStmt fo, LocalSymbol over, LyrType element, SymbolTable scope)
    {
        var known = _result.KnownMemberOf(over);
        var loopScope = new SymbolTable(scope);
        var loopVar = new LocalSymbol(fo.Variable, element, false, fo);
        loopScope.TryDeclare(loopVar);
        _result.BindRef(fo, loopVar);
        _metaPending.Add(loopVar);
        _metaPendingEver.Add(loopVar);
        var errorsBefore = _de.ErrorCount;
        CheckBlock(fo.Body, loopScope);
        _metaPending.Remove(loopVar);
        if (known is null || _de.ErrorCount != errorsBefore || _outerFunction is null) return;
        var owner = _roundOwner[over];
        var built = new List<TypeResult.MetaRound>();
        foreach (var parameter in known.Parameters)
        {
            if (ReparsedLoop(fo) is not { } fresh) return;
            var roundScope = new SymbolTable(scope);
            var variable = new LocalSymbol(fo.Variable, element, false, fresh);
            roundScope.TryDeclare(variable);
            _result.BindRef(fresh, variable);
            _result.SetKnownParam(variable, parameter);
            _roundOwner[variable] = owner;
            _result.SetReparsedOwner(fresh, _outerFunction);
            using (_de.Within(new DiagnosticNote(fo.Span, $"in the round for the parameter '{parameter.Name}' of '{known.Name}'")))
                CheckBlock(fresh.Body, roundScope);
            built.Add(new TypeResult.MetaRound(fresh.Body, variable, new TypeResult.MetaField(parameter.Name, parameter.Type, parameter.Index, Visibility.Public, false, null)));
            _result.ReparsedRoots.Add(fresh);
        }
        _result.SetMetaRounds(fo, [.. built]);
    }

    /// <summary><c>comptime for (p in v.payload)</c>: the body once per field of the
    /// variant's payload, <c>p</c> that field's info — <c>e.[v, p]</c> the field, <c>[p] = …</c>
    /// its initializer. Where <c>v</c> is pending, the body is checked once and the rounds come
    /// with <c>v</c>'s.</summary>
    private void CheckPayloadLoop(ForInStmt fo, LocalSymbol over, LyrType element, SymbolTable scope)
    {
        var known = _result.KnownVariantOf(over);
        var loopScope = new SymbolTable(scope);
        var loopVar = new LocalSymbol(fo.Variable, element, false, fo);
        loopScope.TryDeclare(loopVar);
        _result.BindRef(fo, loopVar);
        _metaPending.Add(loopVar);
        _metaPendingEver.Add(loopVar);
        var errorsBefore = _de.ErrorCount;
        CheckBlock(fo.Body, loopScope);
        _metaPending.Remove(loopVar);
        if (known is null || _de.ErrorCount != errorsBefore || _outerFunction is null) return;
        var owner = _roundOwner[over];
        var built = new List<TypeResult.MetaRound>();
        foreach (var field in known.Payload)
        {
            if (ReparsedLoop(fo) is not { } fresh) return;
            var roundScope = new SymbolTable(scope);
            var variable = new LocalSymbol(fo.Variable, element, false, fresh);
            roundScope.TryDeclare(variable);
            _result.BindRef(fresh, variable);
            _result.SetKnownField(variable, field);
            _result.SetKnownPayload(variable, known);
            _roundOwner[variable] = owner;
            _result.SetReparsedOwner(fresh, _outerFunction);
            using (_de.Within(new DiagnosticNote(fo.Span, $"in the round for the payload field '{field.Name}' of '{known.Name}'")))
                CheckBlock(fresh.Body, roundScope);
            built.Add(new TypeResult.MetaRound(fresh.Body, variable, field));
            _result.ReparsedRoots.Add(fresh);
        }
        _result.SetMetaRounds(fo, [.. built]);
    }

    /// <summary><c>e.[v, p]</c>: the payload field <c>p</c> of the variant <c>v</c> of <c>e</c>,
    /// of the field's own type; a panic at run time where <c>e</c> holds another variant.</summary>
    private LyrType CheckPayloadByInfo(PayloadByInfoExpr access, SymbolTable scope, LyrType? expected)
    {
        CheckExpr(access.Variant, scope);
        CheckExpr(access.Field, scope);
        var rv = RoundVariable(access.Variant, scope);
        var rp = RoundVariable(access.Field, scope);
        var target = CheckExpr(access.Target, scope);
        if (rv is not null && rp is not null && _result.KnownVariantOf(rv) is { } variant
            && _result.KnownPayloadOf(rp) is { } of && _result.KnownFieldOf(rp) is { } field)
        {
            if (of.Index != variant.Index || of.Name != variant.Name)
                return Report(access.Field.Span, "LYR-SEM0185",
                    $"'{_comp.TextOf(access.Field.Span)}' walks the payload of '{of.Name}', and '{_comp.TextOf(access.Variant.Span)}' is '{variant.Name}'");
            var owner = _roundOwner[rv];
            if (!target.IsError && !LyrType.Equal(target, owner))
                return Report(access.Target.Span, "LYR-SEM0185",
                    $"'{_comp.TextOf(access.Variant.Span)}' holds a variant of '{TypeFacts.Display(owner)}', and this is '{TypeFacts.Display(target)}'");
            _result.SetPayloadAccess(access, (variant, field));
            return field.Type;
        }
        if (rv is not null && rp is not null && (_metaPending.Contains(rv) || _metaPending.Contains(rp))) return LyrType.Error;
        return Report(access.Span, "LYR-SEM0185",
            "'e.[v, p]' reads the payload field 'p' of the variant 'v' — 'v' the variable of a 'comptime for' over 'std.meta.variants', "
            + "'p' one over 'v.payload' — " + RoundsMessage);
    }

    /// <summary><c>comptime if (c) a else b</c> as a value: where the round decides <c>c</c>, the
    /// chosen arm alone is checked and stands for the whole; otherwise both arms, of one type, and
    /// the evaluator chooses while lowering.</summary>
    private LyrType CheckComptimeIfExpr(ComptimeIfExpr cif, SymbolTable scope, LyrType? expected)
    {
        var decided = RoundConstant(cif.Condition is ComptimeExpr site ? site.Inner : cif.Condition, scope);
        CheckCondition(cif.Condition, scope);
        if (decided is bool chosen)
        {
            var arm = chosen ? cif.Then : cif.Else;
            var type = CheckExpr(arm, scope, expected);
            _result.SetRewrite(cif, arm);
            return type;
        }
        var perInstance = cif.Condition is ComptimeExpr chosenBy && _result.IsMetaSite(chosenBy) ? 1 : 0;
        _underInstanceChoice += perInstance;
        var assumed = AssumeConformance(cif.Condition, scope);
        LyrType thenType;
        try { thenType = CheckExpr(cif.Then, scope, expected); }
        finally { Forget(assumed); }
        var elseType = CheckExpr(cif.Else, scope, expected ?? thenType);
        _underInstanceChoice -= perInstance;
        if (!thenType.IsError && !elseType.IsError && !LyrType.Equal(thenType, elseType))
            return Report(cif.Span, "LYR-SEM0100",
                $"the two arms of a 'comptime if' are one value: '{TypeFacts.Display(thenType)}' and '{TypeFacts.Display(elseType)}' differ");
        return thenType;
    }

    /// <summary>The bounds that hold beside the declared ones in the branch being checked: a
    /// <c>comptime if (hasConformance&lt;F, I&gt;())</c> adds <c>F :: I</c> for its branch. Read
    /// where the question is about <c>F</c> itself (<see cref="BoundsOf"/>), never where a call
    /// binds a parameter: the function's own declaration asks no more of its callers.</summary>
    private readonly List<(GenericParamSymbol Param, TypeNode Bound)> _assumedBounds = [];

    /// <summary>What a type parameter can do here: its declared bounds and the assumed ones.</summary>
    private IEnumerable<TypeNode> BoundsOf(GenericParamSymbol param) =>
        _assumedBounds.Count == 0 ? param.Constraints
            : param.Constraints.Concat(_assumedBounds.Where(a => ReferenceEquals(a.Param, param)).Select(a => a.Bound)).ToArray();

    /// <summary>Adds the bound a guard's condition asks about, where it is such a question.</summary>
    private bool AssumeConformance(Expr condition, SymbolTable scope)
    {
        if (condition is not ComptimeExpr { Inner: CallExpr { TypeArguments: [var about, var iface] } call }
            || TargetSymbol(call.Callee) is not FunctionSymbol { Name: "hasConformance" } query || !IsMetaQuery(query))
            return false;
        if (ResolveType(about, scope) is not TypeParamType { Param: { ValueType: null } param }
            || TypeFacts.KindOf(ResolveType(iface, scope)) != TypeSymbolKind.Interface)
            return false;
        _assumedBounds.Add((param, iface));
        return true;
    }

    private void Forget(bool assumed)
    {
        if (assumed) _assumedBounds.RemoveAt(_assumedBounds.Count - 1);
    }

    private static readonly object NullMark = new();
    private static readonly object Present = new();

    /// <summary>What a round decides of an expression: a field's <c>isVar</c>, <c>index</c>,
    /// <c>name</c>, a variant's <c>index</c> and <c>name</c>, whether <c>attribute&lt;A&gt;(f)</c> is
    /// there, literals, and <c>==</c>, <c>!=</c>, the orderings, <c>!</c>, <c>&amp;&amp;</c>, <c>||</c> over
    /// them — or <c>null</c> where it is no such thing, and the site decides while lowering.</summary>
    private object? RoundConstant(Expr e, SymbolTable scope)
    {
        var touched = false;
        var value = RoundConstant(e, scope, ref touched);
        return touched ? value : null;
    }

    private object? RoundConstant(Expr e, SymbolTable scope, ref bool touched)
    {
        switch (e)
        {
            case BoolLiteralExpr b: return b.Value;
            case IntLiteralExpr i: return (long)i.Value;
            case StringLiteralExpr s: return s.Value;
            case NullLiteralExpr: return NullMark;
            case MemberExpr { Target: IdentifierExpr id, IsOptional: false } m when RoundVariable(id, scope) is { } rv:
                touched = true;
                if (_result.KnownFieldOf(rv) is { } f)
                    return m.Member switch { "isVar" => f.IsVar, "index" => (long)f.Index, "name" => f.Name, "hasDefault" => f.HasDefault, _ => null };
                if (_result.KnownVariantOf(rv) is { } v)
                    return m.Member switch { "index" => (long)v.Index, "name" => v.Name, "value" => v.Value, _ => null };
                if (_result.KnownMemberOf(rv) is { } km)
                    return m.Member switch { "name" => km.Name, "isStatic" => km.IsStatic, "isMut" => km.IsMut, "kind" => new KindMark(km.Kind), _ => null };
                if (_result.KnownParamOf(rv) is { } kp)
                    return m.Member switch { "name" => kp.Name, "index" => (long)kp.Index, "hasDefault" => kp.HasDefault, _ => null };
                return null;
            // 'f.type.kind': the kind of the field's type, decided against a 'TypeKind'
            case MemberExpr { Target: MemberExpr { Target: IdentifierExpr kid, Member: "type", IsOptional: false }, Member: "kind", IsOptional: false }
                when RoundVariable(kid, scope) is { } krv && _result.KnownFieldOf(krv) is { } kf:
                touched = true;
                return new KindMark(TypeFacts.TypeKindNameOf(kf.Type));
            case ImplicitMemberExpr { Name: var shortKind }
                when Array.IndexOf(TypeFacts.TypeKindNames, shortKind) >= 0 || Array.IndexOf(TypeFacts.MemberKindNames, shortKind) >= 0:
                return new KindMark(shortKind);
            case MemberExpr { Target: IdentifierExpr { Name: "TypeKind" }, Member: var fullKind, IsOptional: false }
                when Array.IndexOf(TypeFacts.TypeKindNames, fullKind) >= 0:
                return new KindMark(fullKind);
            case MemberExpr { Target: IdentifierExpr { Name: "MemberKind" }, Member: var memberKind, IsOptional: false }
                when Array.IndexOf(TypeFacts.MemberKindNames, memberKind) >= 0:
                return new KindMark(memberKind);
            // 'f.type.name': the field's type as 'typeName' writes it
            case MemberExpr { Target: MemberExpr { Target: IdentifierExpr tid, Member: "type", IsOptional: false }, Member: "name", IsOptional: false }
                when RoundVariable(tid, scope) is { } trv && _result.KnownFieldOf(trv) is { } tf:
                touched = true;
                return TypeFacts.Display(tf.Type);
            // 'v.payload.length()': how many fields a variant's payload has
            case CallExpr { Callee: MemberExpr { Target: MemberExpr { Target: IdentifierExpr pid, Member: "payload", IsOptional: false }, Member: "length" }, Arguments.Length: 0 }
                when RoundVariable(pid, scope) is { } prv && _result.KnownVariantOf(prv) is { } pv:
                touched = true;
                return (long)pv.Payload.Length;
            // 's.startsWith("…")' over a string the round decides
            case CallExpr { Callee: MemberExpr { Target: var receiver, Member: "startsWith" }, Arguments: [StringLiteralExpr prefix] }
                when RoundConstant(receiver, scope, ref touched) is string text:
                return text.StartsWith(prefix.Value, StringComparison.Ordinal);
            case CallExpr { Arguments: [IdentifierExpr arg], TypeArguments: [NamedType attribute] } call
                when call.Callee is IdentifierExpr { Name: "attribute" or "variantAttribute" or "memberAttribute" }
                                    or MemberExpr { Member: "attribute" or "variantAttribute" or "memberAttribute" }
                     && RoundVariable(arg, scope) is { } rv && RoundAttributesOf(rv) is { } carried:
                touched = true;
                return carried.Any(a => a.Path[^1] == attribute.Path[^1]) ? Present : NullMark;
            // the kind of Self in a default set in place: decided, as the round's variables are
            case CallExpr { Arguments.Length: 0, TypeArguments: [NamedType { Path: ["Self"] } asked] } kind
                when _selfAs is not null && kind.Callee is IdentifierExpr { Name: "isEnum" or "isStruct" or "isClass" or "isInterface" } or MemberExpr { Member: "isEnum" or "isStruct" or "isClass" or "isInterface" }
                     && ResolveType(asked, scope) is var about && about is not (TypeParamType or ErrorType):
            {
                touched = true;
                var name = kind.Callee is IdentifierExpr idn ? idn.Name : ((MemberExpr)kind.Callee).Member;
                var kindOf = TypeFacts.KindOf(about);
                return name switch
                {
                    "isEnum" => kindOf == TypeSymbolKind.Enum,
                    "isStruct" => kindOf == TypeSymbolKind.Struct,
                    "isClass" => kindOf == TypeSymbolKind.Class,
                    _ => kindOf == TypeSymbolKind.Interface,
                };
            }
            case UnaryExpr { Operator: UnaryOp.Not } not:
                return RoundConstant(not.Operand, scope, ref touched) is bool inner ? !inner : null;
            case BinaryExpr bin:
            {
                var l = RoundConstant(bin.Left, scope, ref touched);
                if (l is null) return null;
                if (bin.Operator == BinaryOp.LogicalAnd && l is bool la) return la ? RoundConstant(bin.Right, scope, ref touched) as bool? : false;
                if (bin.Operator == BinaryOp.LogicalOr && l is bool lo) return lo ? true : RoundConstant(bin.Right, scope, ref touched) as bool?;
                var r = RoundConstant(bin.Right, scope, ref touched);
                if (r is null) return null;
                return bin.Operator switch
                {
                    BinaryOp.Eq => ConstantEqual(l, r),
                    BinaryOp.Ne => !ConstantEqual(l, r),
                    BinaryOp.Lt when l is long a && r is long b => a < b,
                    BinaryOp.Le when l is long a && r is long b => a <= b,
                    BinaryOp.Gt when l is long a && r is long b => a > b,
                    BinaryOp.Ge when l is long a && r is long b => a >= b,
                    _ => null,
                };
            }
            default: return null;
        }
    }

    /// <summary>A <c>TypeKind</c> a round decides: of <c>f.type.kind</c>, or written.</summary>
    private sealed record KindMark(string Name);

    private static bool ConstantEqual(object l, object r) =>
        (l, r) switch
        {
            (KindMark a, KindMark b) => a.Name == b.Name,
            (long a, long b) => a == b,
            (string a, string b) => a == b,
            (bool a, bool b) => a == b,
            _ => ReferenceEquals(l, r),
        };

    /// <summary>An initializer with items over infos: <c>[f] = e</c> and
    /// <c>comptime for (f in fields&lt;T&gt;()) [f] = e</c> — one named field per round, <c>e</c>
    /// checked with <c>f</c> that field's info, of that field's type. The type is the written one,
    /// or <c>Self</c> in a default: the conformer's at the expansion.</summary>
    private LyrType CheckInitWithRounds(StructInitExpr si, SymbolTable scope, LyrType? expected)
    {
        LyrType? type = null;
        if (si.Path is ["Self"] && _selfAs is { } selfAs) type = selfAs.Type;
        else if (si.Path is not ["Self"] && ResolveInitPath(si.Path, scope, si.Span) is (TypeSymbol ts, _, _))
        {
            if (ts is { Kind: TypeSymbolKind.Alias, Generics.Length: 0 })
            {
                var expandedAlias = ExpandConcreteAlias(ts, si.Span);
                if (expandedAlias is GenericInstance or NamedRef) type = expandedAlias;
            }
            else if (ts.Generics.Length == 0)
                type = new NamedRef(ts);
        }
        if (type is null)
        {
            if (si.Path is ["Self"]) return CheckInitRoundsPending(si, scope); // the interface's own body: the rounds come per conformer
            foreach (var r in si.Rounds) CheckPendingInitRound(r, scope);
            foreach (var f in si.Fields) CheckExpr(f.Value, scope);
            return Report(si.Span, "LYR-SEM0185", "an initializer over infos names a type the place knows — a written type without "
                + "type arguments, or 'Self' in a default; '" + string.Join('.', si.Path) + "' is none");
        }
        var symbol = TypeFacts.SymbolOf(type);
        if (symbol is not { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class })
        {
            foreach (var r in si.Rounds) CheckPendingInitRound(r, scope);
            foreach (var f in si.Fields) CheckExpr(f.Value, scope);
            return Report(si.Span, "LYR-SEM0185", $"an initializer over infos builds a struct or a class; '{TypeFacts.Display(type)}' is neither");
        }
        var subst = type is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        var items = new List<(string Name, Expr Value, Span Span, LyrType Given)>();
        foreach (var item in si.Fields)
        {
            if (item.Info is null)
            {
                items.Add((item.Name, item.Value, item.Span, CheckExpr(item.Value, scope, FieldTypeNamed(symbol, item.Name, subst))));
                continue;
            }
            var rv = RoundVariable(item.Info, scope);
            if (rv is not null && _result.KnownFieldOf(rv) is { } known)
            {
                CheckExpr(item.Info, scope);
                items.Add((known.Name, item.Value, item.Span, CheckExpr(item.Value, scope, known.Type)));
            }
            else if (rv is not null && _metaPending.Contains(rv)) CheckExpr(item.Value, scope);
            else
            {
                CheckExpr(item.Value, scope);
                Report(item.NameSpan, "LYR-SEM0185", "'[f] = …' sets the field that the variable of a 'comptime for' over 'std.meta.fields' names " + RoundsMessage);
            }
        }
        var pending = false;
        foreach (var round in si.Rounds)
        {
            var iterType = CheckExpr(round.Iterable, scope);
            var asked = round.Iterable is ComptimeExpr { Inner: CallExpr call } && TargetSymbol(call.Callee) is FunctionSymbol { Name: "fields" } q && IsMetaQuery(q) ? call : null;
            var about = asked is not null && _result.TypeArgumentsOf(asked) is [var only, ..] ? only : LyrType.Error;
            var element = iterType is ArrayOf arr ? arr.Element : LyrType.Error;
            if (asked is null || about is TypeParamType or ErrorType)
            {
                CheckPendingInitRound(round, scope, element);
                if (asked is null)
                    Report(round.Iterable.Span, "LYR-SEM0185", "a 'comptime for' in an initializer walks 'fields<T>()' of the type built");
                else pending = true;
                continue;
            }
            if (!LyrType.Equal(about, type))
                Report(round.Iterable.Span, "LYR-SEM0185", $"the rounds walk the fields of '{TypeFacts.Display(about)}', and this builds a '{TypeFacts.Display(type)}'");
            foreach (var field in MetaFieldsOf(about, _currentModule))
            {
                if (_outerFunction is null || Reparsed(_outerFunction) is not { } outer) break;
                if (Descendants(outer).OfType<StructInitRound>().FirstOrDefault(r => r.Span == round.Span) is not { } fresh) break;
                TakeReparsed(fresh, _outerFunction);
                var roundScope = new SymbolTable(scope);
                var variable = new LocalSymbol(fresh.Variable, element, false, fresh);
                roundScope.TryDeclare(variable);
                _result.BindRef(fresh, variable);
                _result.SetKnownField(variable, field);
                _roundOwner[variable] = about;
                if (fresh.Item.Info is not IdentifierExpr { Name: var named } || named != fresh.Variable)
                {
                    Report(fresh.Item.NameSpan, "LYR-SEM0185", $"the item of this 'comptime for' sets '[{fresh.Variable}]', the round's own field");
                    break;
                }
                CheckExpr(fresh.Item.Info, roundScope);
                using (_de.Within(new DiagnosticNote(field.Symbol?.Declaration?.Span ?? round.Span, $"in the round for the field '{field.Name}' of '{TypeFacts.Display(about)}'")))
                    items.Add((field.Name, fresh.Item.Value, fresh.Item.Span, CheckExpr(fresh.Item.Value, roundScope, field.Type)));
            }
        }
        if (pending) return type;
        // one value per field, every field of the type set
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var fields = new List<StructInitField>();
        foreach (var (name, value, span, given) in items)
        {
            if (!seen.Add(name)) _de.Report("LYR-SEM0070", Severity.Error, span, $"duplicate field '{name}' in initializer for '{symbol.Name}'");
            if (symbol.Members.LookupLocal(name) is FieldSymbol fs) CheckAssignable(value, given, Substitute(FieldType(fs), subst), span);
            else _de.Report("LYR-SEM0015", Severity.Error, span, $"'{symbol.Name}' has no field '{name}'");
            fields.Add(new StructInitField(name, value, span) { NameSpan = span });
        }
        ReportOmittedFields(si.Span, symbol.Name, DeclaredFields(symbol.Declaration), seen, si.Fields, si.Rounds.Length);
        var expanded = si with { Fields = [.. fields], Rounds = [] };
        _result.SetType(expanded, type);
        _result.SetRewrite(si, expanded);
        return type;
    }

    /// <summary>An argument of a call whose callee is no one's: typed for its own faults, where
    /// '&x' is no fault — whether the parameter takes a place is the callee's to say.</summary>
    private void CheckOrphanArgument(Expr a, SymbolTable scope)
    {
        if (a is UnaryExpr { Operator: UnaryOp.Place } place) CheckExpr(place.Operand, scope);
        else CheckExpr(a, scope);
    }

    private LyrType? FieldTypeNamed(TypeSymbol ts, string name, Dictionary<GenericParamSymbol, LyrType> subst) =>
        ts.Members.LookupLocal(name) is FieldSymbol fs ? Substitute(FieldType(fs), subst) : null;

    /// <summary>The interface's own body of a default that builds <c>Self</c>: its rounds come per
    /// conformer; here the values are checked once with pending variables, and the default is
    /// marked for expansion.</summary>
    private LyrType CheckInitRoundsPending(StructInitExpr si, SymbolTable scope)
    {
        foreach (var item in si.Fields) CheckExpr(item.Value, scope);
        foreach (var round in si.Rounds) CheckPendingInitRound(round, scope);
        if (_outerFunction is { } @default && _metaIface is not null) _result.MarkMetaDefault(@default);
        return _metaIface?.SelfParam is { } self ? new TypeParamType(self) : LyrType.Error;
    }

    /// <summary>The value of a 'comptime for' item checked once, its variable pending.</summary>
    private void CheckPendingInitRound(StructInitRound round, SymbolTable scope, LyrType? element = null)
    {
        if (element is null)
        {
            var iterType = CheckExpr(round.Iterable, scope);
            element = iterType is ArrayOf arr ? arr.Element : LyrType.Error;
        }
        var loopScope = new SymbolTable(scope);
        var loopVar = new LocalSymbol(round.Variable, element, false, round);
        loopScope.TryDeclare(loopVar);
        _result.BindRef(round, loopVar);
        _metaPending.Add(loopVar);
        _metaPendingEver.Add(loopVar);
        if (round.Item.Info is not null) CheckExpr(round.Item.Info, loopScope);
        // The field's type is the instance's: a type argument the value's call leaves
        // open here is bound in the round of each instance, where the field is known.
        _pendingRounds++;
        CheckExpr(round.Item.Value, loopScope);
        _pendingRounds--;
        _metaPending.Remove(loopVar);
    }

    /// <summary>Inside the value of an initializer round whose type is not known yet (a default
    /// checked once, over <c>Self</c>): an inference the field's type would settle is no error.</summary>
    private int _pendingRounds;

    /// <summary><c>E.[v] { … }</c>: the variant <c>v</c> of <c>E</c> built from its
    /// payload's infos — <c>[p] = e</c> per field, or <c>comptime for (p in v.payload) [p] = e</c>.
    /// A unit variant takes no items and is its value.</summary>
    private LyrType CheckVariantInitByInfo(VariantInitExpr vi, SymbolTable scope, LyrType? expected)
    {
        CheckExpr(vi.Variant, scope);
        var rv = RoundVariable(vi.Variant, scope);
        if (rv is not null && _metaPending.Contains(rv))
        {
            foreach (var item in vi.Fields) CheckExpr(item.Value, scope);
            foreach (var round in vi.Rounds) CheckPendingInitRound(round, scope);
            return LyrType.Error;
        }
        if (rv is null || _result.KnownVariantOf(rv) is not { } variant)
        {
            foreach (var item in vi.Fields) CheckExpr(item.Value, scope);
            foreach (var round in vi.Rounds) CheckPendingInitRound(round, scope);
            return Report(vi.Variant.Span, "LYR-SEM0185", "'E.[v] { … }' builds the variant that the variable of a 'comptime for' over 'std.meta.variants' names " + RoundsMessage);
        }
        var owner = _roundOwner[rv];
        var targetType = TypeOfTypeExpr(vi.Target, scope);
        if (targetType is not null && !LyrType.Equal(targetType, owner))
            return Report(vi.Target.Span, "LYR-SEM0185", $"'{_comp.TextOf(vi.Variant.Span)}' holds a variant of '{TypeFacts.Display(owner)}', and this is '{TypeFacts.Display(targetType)}'");
        if (TypeFacts.SymbolOf(owner)?.Members.LookupLocal(variant.Name) is not EnumVariantSymbol ev)
            return Report(vi.Span, "LYR-SEM0185", $"'{TypeFacts.Display(owner)}' has no variant '{variant.Name}'");
        _result.BindRef(vi, ev);
        var values = new Expr?[variant.Payload.Length];
        void Set(TypeResult.MetaField field, Expr value, Span span, LyrType given)
        {
            if (values[field.Index] is not null) _de.Report("LYR-SEM0070", Severity.Error, span, $"duplicate field '{field.Name}' in initializer for variant '{variant.Name}'");
            CheckAssignable(value, given, field.Type, span);
            values[field.Index] = value;
        }
        foreach (var item in vi.Fields)
        {
            var rp = item.Info is not null ? RoundVariable(item.Info, scope) : null;
            if (rp is not null && _result.KnownPayloadOf(rp) is { } of && _result.KnownFieldOf(rp) is { } field && of.Index == variant.Index)
            {
                CheckExpr(item.Info!, scope);
                Set(field, item.Value, item.Span, CheckExpr(item.Value, scope, field.Type));
            }
            else if (item.Info is null && variant.Payload.FirstOrDefault(p => p.Name == item.Name) is { } named)
                Set(named, item.Value, item.Span, CheckExpr(item.Value, scope, named.Type));
            else
            {
                CheckExpr(item.Value, scope);
                Report(item.NameSpan, "LYR-SEM0185", $"an item of 'E.[v] {{ … }}' sets a payload field of '{variant.Name}' — by its name, or '[p] = …' with 'p' a round over 'v.payload'");
            }
        }
        foreach (var round in vi.Rounds)
        {
            var iterType = CheckExpr(round.Iterable, scope);
            var element = iterType is ArrayOf arr ? arr.Element : LyrType.Error;
            if (round.Iterable is not ComptimeExpr { Inner: MemberExpr { Member: "payload", Target: IdentifierExpr over } } || RoundVariable(over, scope) != rv)
            {
                CheckPendingInitRound(round, scope, element);
                Report(round.Iterable.Span, "LYR-SEM0185", $"a 'comptime for' in 'E.[v] {{ … }}' walks 'v.payload' — the payload of '{variant.Name}'");
                continue;
            }
            foreach (var field in variant.Payload)
            {
                if (_outerFunction is null || Reparsed(_outerFunction) is not { } outer) break;
                if (Descendants(outer).OfType<StructInitRound>().FirstOrDefault(r => r.Span == round.Span) is not { } fresh) break;
                TakeReparsed(fresh, _outerFunction);
                var roundScope = new SymbolTable(scope);
                var variable = new LocalSymbol(fresh.Variable, element, false, fresh);
                roundScope.TryDeclare(variable);
                _result.BindRef(fresh, variable);
                _result.SetKnownField(variable, field);
                _result.SetKnownPayload(variable, variant);
                _roundOwner[variable] = owner;
                if (fresh.Item.Info is not IdentifierExpr { Name: var named } || named != fresh.Variable)
                {
                    Report(fresh.Item.NameSpan, "LYR-SEM0185", $"the item of this 'comptime for' sets '[{fresh.Variable}]', the round's own field");
                    break;
                }
                CheckExpr(fresh.Item.Info, roundScope);
                using (_de.Within(new DiagnosticNote(round.Span, $"in the round for the payload field '{field.Name}' of '{variant.Name}'")))
                    Set(field, fresh.Item.Value, fresh.Item.Span, CheckExpr(fresh.Item.Value, roundScope, field.Type));
            }
        }
        // an omitted field as for a written initializer (11 §4 rule 8): its
        // default, 'null' for a '?T', or LYR-SEM0106
        var omitted = variant.Payload.Where((field, i) => values[i] is null
            && field.Declaration is not ({ Default: not null } or { Recovered: true }) && field.Type is not Optional).Select(field => field.Name).ToArray();
        if (omitted.Length > 0)
            _de.Report("LYR-SEM0106", Severity.Error, vi.Span, omitted.Length == 1
                ? $"initializer for variant '{variant.Name}' omits field '{omitted[0]}', which has no default"
                : $"initializer for variant '{variant.Name}' omits {omitted.Length} fields with no default: "
                  + string.Join(", ", omitted.Select(m => $"'{m}'")),
                OmittedFieldsRepair(vi.Span, vi.Fields, vi.Rounds.Length, omitted));
        _result.SetVariantInit(vi, (ev, owner, values));
        return owner;
    }

    /// <summary>The type a value-position expression names — <c>Self</c> in a default, a type's
    /// name —, or <c>null</c> where it names no type.</summary>
    private LyrType? TypeOfTypeExpr(Expr e, SymbolTable scope)
    {
        if (e is IdentifierExpr { Name: "Self" } && _selfAs is { } selfAs) return selfAs.Type;
        if (e is IdentifierExpr id && scope.Lookup(id.Name) is TypeSymbol { Generics.Length: 0 } ts) return new NamedRef(ts);
        return null;
    }

    /// <summary><c>E.[v](…)</c>: the variant's constructor, called — checked as the call it stands
    /// for, <c>E.Name(…)</c>, which the lowering takes. <c>e.[m](…)</c> and <c>T.[m](…)</c> (11 §4
    /// rule 4): the member the round's <c>m</c> names, called — checked as
    /// <c>e.name(…)</c> and <c>T.name(…)</c>, among overloads the arguments choose.</summary>
    private LyrType CheckVariantCallByInfo(CallExpr call, FieldByInfoExpr callee, SymbolTable scope, LyrType? expected)
    {
        CheckExpr(callee.Info, scope);
        var rv = RoundVariable(callee.Info, scope);
        if (rv is not null && _metaPending.Contains(rv))
        {
            foreach (var a in call.Arguments) CheckExpr(a, scope);
            return LyrType.Error;
        }
        if (rv is not null && _result.KnownMemberOf(rv) is { } called)
        {
            var owner = _roundOwner[rv];
            var named = TypeOfTypeExpr(callee.Target, scope);
            var target = named ?? CheckExpr(callee.Target, scope);
            if (!target.IsError && !LyrType.Equal(target, owner))
            {
                foreach (var a in call.Arguments) CheckExpr(a, scope);
                return Report(callee.Target.Span, "LYR-SEM0185",
                    $"'{_comp.TextOf(callee.Info.Span)}' holds a member of '{TypeFacts.Display(owner)}', and this is '{TypeFacts.Display(target)}'");
            }
            var memberCall = new MemberExpr(callee.Target, called.Name, false, callee.Span) { MemberSpan = callee.Info.Span };
            var byName = call with { Callee = memberCall };
            var saved = _typedTarget;
            if (named is null) _typedTarget = callee.Target;
            LyrType result;
            try { result = CheckExpr(byName, scope, expected); }
            finally { _typedTarget = saved; }
            _result.SetRewrite(call, byName);
            return result;
        }
        if (rv is null || _result.KnownVariantOf(rv) is not { } variant)
        {
            foreach (var a in call.Arguments) CheckExpr(a, scope);
            return Report(callee.Span, "LYR-SEM0185", _result.TypeOf(callee.Info) is NamedRef { Symbol.Name: "MemberInfo" }
                ? "'e.[m](…)' calls the member that the variable of a 'comptime for' over 'std.meta.members' names " + RoundsMessage
                : "'E.[v](…)' builds the variant that the variable of a 'comptime for' over 'std.meta.variants' names " + RoundsMessage);
        }
        var member = new MemberExpr(callee.Target, variant.Name, false, callee.Span) { MemberSpan = callee.Info.Span };
        var rewritten = new CallExpr(member, call.Arguments, call.Span, call.TypeArguments) { ArgumentNames = call.ArgumentNames };
        var type = CheckExpr(rewritten, scope, expected);
        if (!type.IsError && !LyrType.Equal(type, _roundOwner[rv]))
            return Report(callee.Target.Span, "LYR-SEM0185", $"'{_comp.TextOf(callee.Info.Span)}' holds a variant of '{TypeFacts.Display(_roundOwner[rv])}', and this is '{TypeFacts.Display(type)}'");
        _result.SetFieldMember(callee, member);
        _result.SetRewrite(call, rewritten);
        return type;
    }

    /// <summary>The fields of a struct or a class that <paramref name="from"/> may name,
    /// in declaration order, of the instance's types; none of any other type.</summary>
    private TypeResult.MetaField[] MetaFieldsOf(LyrType type, ModuleSymbol? from)
    {
        if (TypeFacts.SymbolOf(type) is not { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class } ts) return [];
        var declared = ts.Declaration switch
        {
            StructDecl s => s.Members.OfType<FieldDecl>(),
            ClassDecl c => c.Members.OfType<FieldDecl>(),
            _ => [],
        };
        var subst = type is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        var fields = new List<TypeResult.MetaField>();
        foreach (var written in declared)
        {
            if (ts.Members.LookupLocal(written.Name) is not FieldSymbol symbol) continue;
            if (from is not null && !_comp.Visible(symbol, from)) continue;
            var fieldType = FieldType(symbol);
            fields.Add(new(written.Name, type is GenericInstance ? Substitute(fieldType, subst) : fieldType,
                fields.Count, symbol.Visibility, written.IsVar, symbol));
        }
        return [.. fields];
    }

    /// <summary>The functions of a type's own body that <paramref name="from"/> may name, in
    /// declaration order.</summary>
    private TypeResult.MetaMember[] MetaMembersOf(LyrType type, ModuleSymbol? from)
    {
        if (TypeFacts.SymbolOf(type) is not { } ts) return [];
        // the functions, the constants and the associated types of its own body, in the order
        // written
        IEnumerable<Decl> own = ts.Declaration switch
        {
            StructDecl s => s.Members.Where(m => m is FunctionDecl or StaticBindingDecl or AssociatedTypeDecl),
            ClassDecl c => c.Members.Where(m => m is FunctionDecl or StaticBindingDecl or AssociatedTypeDecl),
            EnumDecl e => [.. e.Methods, .. e.Statics, .. e.Types],
            InterfaceDecl i => [.. i.Members, .. i.Statics, .. i.Types],
            _ => [],
        };
        var subst = type is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        var members = new List<TypeResult.MetaMember>();
        foreach (var decl in own.OrderBy(d => d.Span.Start))
        {
            switch (decl)
            {
                case FunctionDecl fn:
                {
                    if (ts.Members.FunctionFor(fn.Name, fn) is not { } symbol) continue;
                    if (from is not null && !_comp.Visible(symbol, from)) continue;
                    var signature = FnTypeOf(symbol);
                    var parameters = fn.Parameters.Select((p, i) => new TypeResult.MetaParam(p.Name,
                        i < signature.Parameters.Length ? (type is GenericInstance ? Substitute(signature.Parameters[i], subst) : signature.Parameters[i]) : LyrType.Error,
                        i, p)).ToArray();
                    members.Add(new(fn.Name, symbol.Visibility, fn.IsStatic, fn.IsMut) { Declaration = fn, Parameters = parameters });
                    break;
                }
                case StaticBindingDecl constant:
                {
                    var symbol = ts.Members.LookupLocal(constant.Name);
                    if (symbol is not null && from is not null && !_comp.Visible(symbol, from)) continue;
                    var word = symbol is GlobalSymbol global ? global.Visibility : Visibility.Public;
                    members.Add(new(constant.Name, word, true, false) { Declaration = constant, Kind = "Constant" });
                    break;
                }
                case AssociatedTypeDecl associated:
                    members.Add(new(associated.Name, Visibility.Public, true, false) { Declaration = associated, Kind = "AssociatedType" });
                    break;
            }
        }
        return [.. members];
    }

    /// <summary>The variants of an enum, in declaration order, their payloads' fields — a
    /// positional one named by its position.</summary>
    private TypeResult.MetaVariant[] MetaVariantsOf(LyrType type)
    {
        if (TypeFacts.SymbolOf(type) is not { Kind: TypeSymbolKind.Enum, Declaration: EnumDecl e } ts) return [];
        var subst = type is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        LyrType Of(TypeNode written) =>
            type is GenericInstance ? Substitute(ResolveType(written, ts.Members), subst) : ResolveType(written, ts.Members);
        // C's integer for a variant of an enum with '@Layout', its index for any other
        var values = LayoutOf(ts) is not null ? LayoutValues(e) : null;
        return [.. e.Variants.Select((v, i) => new TypeResult.MetaVariant(v.Name, i, v.StructFields is { } named
            ? [.. named.Select((f, j) => new TypeResult.MetaField(f.Name, Of(f.Type), j, Visibility.Public, false, null) { Declaration = f })]
            : [.. (v.TupleFields ?? []).Select((t, j) => new TypeResult.MetaField(
                j.ToString(System.Globalization.CultureInfo.InvariantCulture), Of(t), j, Visibility.Public, false, null))])
        {
            Attributes = v.Attributes,
            Value = values?[i] is { } value ? AsInt64(value) : i,
        })];
    }

    /// <summary>A variant's integer as Lyric's <c>int</c> holds it: one past <c>int</c>'s range, a
    /// <c>uint</c> enum's, by its bits.</summary>
    internal static long AsInt64(BigInteger value) => value > long.MaxValue ? unchecked((long)(ulong)value) : (long)value;

    /// <summary>The interfaces a type conforms to — its list's, its blocks', their parents —, in
    /// the order the modules declare them.</summary>
    private TypeSymbol[] MetaConformancesOf(LyrType type)
    {
        var found = new List<TypeSymbol>();
        foreach (var module in _comp.Modules)
            foreach (var decl in _comp.AstOf(module).Declarations)
                if (decl is InterfaceDecl { Generics.Length: 0 } written
                    && module.Members.LookupLocal(written.Name) is TypeSymbol { Kind: TypeSymbolKind.Interface } iface
                    && SatisfiesAt(type, iface))
                    found.Add(iface);
        return [.. found];
    }

}
