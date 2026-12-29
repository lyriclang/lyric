using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>
/// Structural sema rules, read-only on <see cref="TypeResult"/> and <see cref="BindingResult"/>:
/// the lvalue and mutability check, the rule that an `ExprStmt` is a call or an assignment,
/// interface conformance (`::`), the signature rules, and the `main` contract.
/// </summary>
public sealed class SemaRules
{
    private readonly Compilation _comp;
    private readonly BindingResult _binding;
    private readonly TypeResult _types;
    private readonly DiagnosticEngine _de;
    private readonly bool _singleProgram;
    private bool _thisMut; // inside a 'mut fn' method?
    private FunctionDecl? _currentMethod;
    private LocalSymbol? _closingLocal; // local bound by 'using let' while walking its implicit cleanup
    private HashSet<FileId>? _ownFiles;
    // methods whose signature an interface may fix: adding 'mut' to one could break the conformance
    private readonly HashSet<FunctionDecl> _underInterface = new(ReferenceEqualityComparer.Instance);

    /// <summary>The labeled loops enclosing the statement being walked, innermost last. A label
    /// is no symbol — it shares no namespace with values — and is scoped to its loop's body.</summary>
    private readonly List<LoopLabel> _labels = new();

    private sealed class LoopLabel(string name, Span span)
    {
        public string Name => name;
        public Span Span => span;
        public bool Used;
    }

    /// <summary>The modules whose declarations are walked; null is every one. What a rule says of a module reads that module's text and the
    /// declarations of the modules it names (their words, fields, types): those are the modules a check again has made again.</summary>
    private readonly IReadOnlySet<ModuleSymbol>? _scope;

    public SemaRules(Compilation comp, BindingResult binding, TypeResult types, DiagnosticEngine de,
        bool singleProgram = true, IReadOnlySet<ModuleSymbol>? scope = null)
    {
        _scope = scope;
        _comp = comp;
        _binding = binding;
        _types = types;
        _de = de;
        _singleProgram = singleProgram;
    }

    public void Run()
    {
        CollectUnderInterface();
        foreach (var module in _comp.Modules)
        {
            if (_comp.IsCached(module) || _scope?.Contains(module) == false) continue;
            foreach (var decl in _comp.AstOf(module).Declarations)
            {
                CheckDecl(decl);
                CheckNeverPositions(decl, null);
            }
        }
        // The bodies parsed again — a round per field, a default per conformer:
        // 'e.[f]' is a member there, and a write through it answers to the field's word and the
        // function's 'mut' as any member write does.
        foreach (var root in _types.ReparsedRoots)
        {
            if (root is FunctionDecl expansion) { RunBody(expansion); continue; }
            var saved = _thisMut;
            var savedMethod = _currentMethod;
            _currentMethod = _types.ReparsedOwnerOf(root) ?? _currentMethod;
            _thisMut = _currentMethod?.IsMut ?? _thisMut;
            if (root is Stmt statement) WalkStmt(statement); else WalkInside(root);
            _thisMut = saved;
            _currentMethod = savedMethod;
        }
        CheckMain();
        CheckSurfaces();
    }

    // --- the surface rule ---

    /// <summary>
    /// A declaration is no more visible than the types it names (in
    /// Swift's general form): a <c>pub fn</c> whose result is an <c>internal</c> type hands out what
    /// no other package can name, an <c>internal</c> one taking a <c>private</c> type does the same
    /// inside its package (<c>LYR-SEM0151</c>). Read are the signatures — parameters, result,
    /// thrown types, constraints —, a field's type, an alias's, a variant's payload, a binding's
    /// written or inferred type, a type's constraints and an interface's parents. A member counts
    /// as its own word narrowed to its type's. A conformance's methods answer to their interface,
    /// whose own declaration is checked.
    /// </summary>
    private void CheckSurfaces()
    {
        foreach (var module in _comp.Modules)
        {
            if (_comp.IsCached(module) || _scope?.Contains(module) == false) continue;
            _surfaceModule = module;
            foreach (var decl in _comp.AstOf(module).Declarations)
                switch (decl)
                {
                    case FunctionDecl fn when module.Members.FunctionFor(fn.Name, fn) is { } f:
                        Signature(fn, f.Visibility);
                        break;
                    case GlobalBindingDecl g when module.Members.LookupLocal(g.Name) is GlobalSymbol gs:
                        BindingType(g.Binding, gs, gs.Visibility);
                        break;
                    case TypeAliasDecl a when module.Members.LookupLocal(a.Name) is TypeSymbol alias:
                        // 'opaque type' is no form of Lyric 5
                        if (a.IsOpaque)
                            _de.Report("LYR-SEM0175", Severity.Error, a.Span,
                                $"'opaque type' is no form of Lyric 5 — a struct of one field has the layout of its field: 'struct {a.Name} {{ value: … }}'");
                        Names(a.Aliased, alias.Visibility, $"'{a.Name}'");
                        break;
                    case StructDecl s when module.Members.LookupLocal(s.Name) is TypeSymbol st:
                        TypeSurface(st, s.Generics, [], s.Members);
                        break;
                    case ClassDecl c when module.Members.LookupLocal(c.Name) is TypeSymbol ct:
                        TypeSurface(ct, c.Generics, [], c.Members);
                        break;
                    case EnumDecl e when module.Members.LookupLocal(e.Name) is TypeSymbol et:
                        TypeSurface(et, e.Generics, [], e.Methods.Cast<Decl>().Concat(e.Statics));
                        foreach (var v in e.Variants)
                        {
                            foreach (var t in v.TupleFields ?? []) Names(t, et.Visibility, $"'{e.Name}.{v.Name}'");
                            foreach (var f in v.StructFields ?? []) Names(f.Type, et.Visibility, $"'{e.Name}.{v.Name}'");
                        }
                        break;
                    case InterfaceDecl i when module.Members.LookupLocal(i.Name) is TypeSymbol it:
                        TypeSurface(it, i.Generics, i.Interfaces, i.Members.Where(m => !m.IsPrivateHelper).Cast<Decl>().Concat(i.Statics));
                        break;
                    // An inherent block's methods, narrowed to their target; a conformance's are
                    // its interface's.
                    case ExtendDecl { Interfaces.Length: 0 } x
                        when _comp.Extensions.Blocks.FirstOrDefault(b => ReferenceEquals(b.Decl, x)) is { } block:
                        foreach (var m in block.Methods)
                            if (m.Declaration is FunctionDecl md)
                                Signature(md, Narrow(m.Visibility, block.Target?.Visibility ?? Visibility.Public));
                        foreach (var sb in x.Statics)
                            if (block.MethodScope.LookupLocal(sb.Name) is GlobalSymbol gs)
                                BindingType(sb.Binding, gs, Narrow(gs.Visibility, block.Target?.Visibility ?? Visibility.Public), block.Target?.Name);
                        break;
                }
        }
    }

    /// <summary>The module whose declarations the surface rule reads.</summary>
    private ModuleSymbol? _surfaceModule;

    /// <summary>Whether a type in a declaration's surface is narrower than the declaration — one
    /// the declaring module may name at all; a hidden one was refused where it is named.</summary>
    private bool Narrower(TypeSymbol type, Visibility level) =>
        type.Home is not null && type.Visibility < level
        && (_surfaceModule is null || _comp.Visible(type, _surfaceModule));

    /// <summary>A type's own surface: its constraints and, for an interface, its parents at the
    /// type's word; its members at their own, narrowed to it.</summary>
    private void TypeSurface(TypeSymbol type, GenericParam[] generics, TypeNode[] parents, IEnumerable<Decl> members)
    {
        foreach (var g in generics)
            foreach (var c in g.Constraints) Names(c, type.Visibility, $"'{type.Name}'");
        foreach (var p in parents) Names(p, type.Visibility, $"'{type.Name}'");
        foreach (var member in members)
            switch (member)
            {
                case FieldDecl f when type.Members.LookupLocal(f.Name) is FieldSymbol fs:
                    Names(f.Type, Narrow(fs.Visibility, type.Visibility), $"'{type.Name}.{f.Name}'");
                    break;
                case FunctionDecl fn when type.Members.FunctionFor(fn.Name, fn) is { } f:
                    Signature(fn, Narrow(f.Visibility, type.Visibility), type.Name);
                    break;
                case StaticBindingDecl sb when type.Members.LookupLocal(sb.Name) is GlobalSymbol gs:
                    BindingType(sb.Binding, gs, Narrow(gs.Visibility, type.Visibility), type.Name);
                    break;
            }
    }

    private void Signature(FunctionDecl fn, Visibility level, string? owner = null)
    {
        var what = owner is null ? $"'{fn.Name}'" : $"'{owner}.{fn.Name}'";
        foreach (var p in fn.Parameters) Names(p.Type, level, what);
        if (fn.ReturnType is { } ret) Names(ret, level, what);
        foreach (var thrown in fn.Throws?.Types ?? []) Names(thrown, level, what);
        foreach (var g in fn.Generics)
            foreach (var c in g.Constraints) Names(c, level, what);
    }

    /// <summary>A binding's type as written, or as the checker inferred it where none is.</summary>
    private void BindingType(BindingStmt binding, GlobalSymbol symbol, Visibility level, string? owner = null)
    {
        var what = owner is null ? $"'{binding.Name}'" : $"'{owner}.{binding.Name}'";
        if (binding.Type is { } written)
        {
            Names(written, level, what);
            return;
        }
        if (Narrower(_types.TypeOfGlobal(symbol), level) is { } hidden)
            Refuse(binding.NameSpan, what, level, hidden);
    }

    /// <summary>Every type a written type names, at the level of the declaration it stands in.</summary>
    private void Names(TypeNode node, Visibility level, string what)
    {
        switch (node)
        {
            case NamedType n:
                var symbol = _binding.Resolve(n);
                if (symbol is ImportBindingSymbol { Target: var target }) symbol = target;
                if (symbol is TypeSymbol type && Narrower(type, level))
                    Refuse(n.Span, what, level, type);
                foreach (var a in n.TypeArguments) Names(a, level, what);
                break;
            case NullableType o: Names(o.Inner, level, what); break;
            case PointerType pointer: Names(pointer.Inner, level, what); break;
            case FieldTypeByInfo byInfo: Names(byInfo.Owner, level, what); break;
            case ThrowingType t:
                Names(t.Inner, level, what);
                foreach (var written in t.Thrown) Names(written, level, what);
                break;
            case ArrayType a: Names(a.Element, level, what); break;
            case TupleType t: foreach (var e in t.Elements) Names(e, level, what); break;
            case FunctionType f:
                foreach (var p in f.Parameters) Names(p, level, what);
                Names(f.ReturnType, level, what);
                foreach (var set in f.Throws?.Types ?? []) Names(set, level, what);
                break;
        }
    }

    /// <summary>The first type an inferred type names that is less visible than <paramref name="level"/>.</summary>
    private TypeSymbol? Narrower(LyrType type, Visibility level) => type switch
    {
        NamedRef { Symbol: var s } when Narrower(s, level) => s,
        GenericInstance g => Narrower(g.Definition, level)
            ? g.Definition : g.Arguments.Select(a => Narrower(a, level)).FirstOrDefault(s => s is not null),
        Optional o => Narrower(o.Inner, level),
        ArrayOf a => Narrower(a.Element, level),
        SliceOf a => Narrower(a.Element, level),
        InlineArrayOf a => Narrower(a.Element, level),
        TupleOf t => t.Elements.Select(e => Narrower(e, level)).FirstOrDefault(s => s is not null),
        FnType f => f.Parameters.Append(f.Return).Concat(f.Throws).Select(e => Narrower(e, level))
            .FirstOrDefault(s => s is not null),
        CoroutineOf c => Narrower(c.Yield, level),
        _ => null,
    };

    private void Refuse(Span at, string what, Visibility level, TypeSymbol type) =>
        _de.Report("LYR-SEM0151", Severity.Error, at,
            $"{what} is {Word(level)}, but it names '{type.Name}', which is {Word(type.Visibility)} — "
            + "a declaration is no more visible than the types it names");

    private static Visibility Narrow(Visibility own, Visibility owner) => own < owner ? own : owner;

    private static string Word(Visibility v) => v switch
    {
        Visibility.Public => "pub",
        Visibility.Internal => "internal",
        _ => "private",
    };

    /// <summary>
    /// <c>never</c> stands only as a return type: the whole return type of a
    /// function, a lambda or a function type. Anywhere else — a parameter, a binding, a field, an
    /// element, an optional, a thrown set, an alias — it would type a value that cannot exist
    /// (<c>LYR-SEM0145</c>); three of those positions crashed the compiler before. A type argument
    /// in Lyric 5 is the checker's to judge (<see cref="IsTypeArgument"/>).
    /// </summary>
    private void CheckNeverPositions(Node node, Node? parent)
    {
        if (node is NamedType { Path: ["never"], TypeArguments.Length: 0 } never && !IsReturnType(never, parent)
            && !AnswersAnAssociatedType(never, parent) && !IsTypeArgument(never, parent))
            _de.Report("LYR-SEM0145", Severity.Error, never.Span,
                "'never' stands only as a return type — no value of it can exist");
        foreach (var child in AstChildren.Of(node)) CheckNeverPositions(child, node);
    }

    /// <summary>A written type argument — of a type, a call, a struct literal, a type path — or a
    /// type parameter's default (<c>E :: [Error] = never</c>): the empty set where the
    /// parameter's bound is <c>Error</c> (as in
    /// <c>DedupIter&lt;I, never&gt;</c>), which the checker asks, knowing the parameter.</summary>
    private static bool IsTypeArgument(TypeNode type, Node? parent) => parent switch
    {
        NamedType n => Enumerable.Range(0, n.TypeArguments.Length).Any(i => ReferenceEquals(n.TypeArguments[i], type)
            && (n.ArgumentNames is not { } names || i >= names.Length || names[i] is null)),
        CallExpr c => c.TypeArguments?.Any(a => ReferenceEquals(a, type)) == true,
        StructInitExpr s => s.TypeArguments.Any(a => ReferenceEquals(a, type)),
        TypePathExpr t => t.TypeArguments.Any(a => ReferenceEquals(a, type)),
        GenericParam g => ReferenceEquals(g.Default, type),
        _ => false,
    };

    /// <summary>An associated type's answer, written or fixed — <c>type Error = never</c>,
    /// <c>Iterator&lt;Error = never&gt;</c>: an empty thrown set where the member's bound is
    /// <c>Error</c>, which the checker asks, knowing the member.</summary>
    private static bool AnswersAnAssociatedType(TypeNode type, Node? parent)
    {
        if (parent is AssociatedTypeDecl decl) return ReferenceEquals(decl.Type, type);
        if (parent is not NamedType { ArgumentNames: { } names } fixing) return false;
        for (var i = 0; i < fixing.TypeArguments.Length && i < names.Length; i++)
            if (ReferenceEquals(fixing.TypeArguments[i], type)) return names[i] is not null;
        return false;
    }

    private static bool IsReturnType(TypeNode type, Node? parent) => parent switch
    {
        FunctionDecl f => ReferenceEquals(f.ReturnType, type),
        LambdaExpr l => ReferenceEquals(l.ReturnType, type),
        FunctionType t => ReferenceEquals(t.ReturnType, type),
        _ => false,
    };

    /// <summary>The methods an interface may fix the signature of, of every module: a repair that adds <c>mut</c> to a method asks whether one does,
    /// whichever module the method is in and whichever is walked first.</summary>
    private void CollectUnderInterface()
    {
        foreach (var module in _comp.Modules)
        {
            if (_comp.IsCached(module)) continue;
            foreach (var decl in _comp.AstOf(module).Declarations)
                switch (decl)
                {
                    case StructDecl s when s.Interfaces.Length > 0: _underInterface.UnionWith(s.Members.OfType<FunctionDecl>()); break;
                    case ClassDecl c when c.Interfaces.Length > 0: _underInterface.UnionWith(c.Members.OfType<FunctionDecl>()); break;
                    case EnumDecl e when e.Interfaces.Length > 0: _underInterface.UnionWith(e.Methods); break;
                    case InterfaceDecl i: _underInterface.UnionWith(i.Members); break;
                    case ExtendDecl x when x.Interfaces.Length > 0: _underInterface.UnionWith(x.Methods); break;
                }
        }
    }

    private void CheckDecl(Decl decl)
    {
        switch (decl)
        {
            case FunctionDecl fn:
                CheckSignature(fn, isMethod: false);
                RunBody(fn);
                break;
            case StructDecl s:
                CheckTypeDecl(s.Members.OfType<FunctionDecl>());
                CheckMutHasATarget(s.Name, s.Interfaces, s.Members);
                break;
            case ClassDecl c:
                CheckTypeDecl(c.Members.OfType<FunctionDecl>());
                break;
            case EnumDecl e:
                CheckTypeDecl(e.Methods);
                CheckMutHasATarget(e.Name, e.Interfaces, e.Methods);
                break;
            case InterfaceDecl i: foreach (var m in i.Members) { CheckSignature(m, true); RunBody(m); } break;
            case ExtendDecl x:
                foreach (var m in x.Methods) { CheckSignature(m, true); RunBody(m); }
                break;
        }
    }

    // Conformance, meaning the signature match, is done by the TypeChecker; only the signature rules
    // and the bodies happen here.
    private void CheckTypeDecl(IEnumerable<FunctionDecl> methods)
    {
        foreach (var fn in methods) { CheckSignature(fn, isMethod: true); RunBody(fn); }
    }

    /// <summary>
    /// A <c>mut fn</c> needs something to write: a <c>var</c> field of
    /// its type, or <c>this</c> as a whole. On a type that has neither, the word promises a
    /// write that cannot happen — and costs its callers a <c>var</c> root for nothing.
    ///
    /// <para>Two methods keep the word without a target of their own: one that an interface of
    /// the type declares <c>mut</c> (the signature has to match; an empty iterator's
    /// <c>next</c> writes nothing and says <c>mut</c> all the same), and one that calls a
    /// <c>mut fn</c> on <c>this</c>, which writes through the callee.</para>
    ///
    /// <para>Asked of VALUES only, a struct and an enum. On a class the word costs a caller
    /// nothing (a reference is always a place), and a class without a <c>var</c> field changes
    /// all the same when it holds a <c>let</c> reference to an object that does — a stack over
    /// a list says <c>mut fn pop</c> and means it. Whether that should be refused is the
    /// maintainer's question; until it is answered, a class is not asked.</para>
    /// </summary>
    private void CheckMutHasATarget(string owner, TypeNode[] interfaces, IEnumerable<Decl> members)
    {
        var list = members.ToList();
        if (list.OfType<FieldDecl>().Any(f => f.IsVar)) return;

        HashSet<string>? demanded = null;
        foreach (var method in list.OfType<FunctionDecl>())
        {
            if (!method.IsMut || method.IsStatic || method.Body is null) continue;
            if (WritesThis(method.Body)) continue;

            demanded ??= interfaces
                .Select(t => Conformance.InterfaceOf(t, _binding)).OfType<TypeSymbol>()
                .SelectMany(i => Conformance.WithParents(i, _binding))
                .SelectMany(i => (i.Declaration as InterfaceDecl)?.Members ?? [])
                .Where(m => m.IsMut).Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
            if (demanded.Contains(method.Name)) continue;

            _de.Report("LYR-SEM0023", Severity.Error, method.NameSpan,
                $"'mut fn {method.Name}' has nothing to write: '{owner}' has no 'var' field, and the method does not replace 'this'");
        }
    }

    /// <summary>Does this body replace <c>this</c> as a whole, or call a <c>mut fn</c> on it?</summary>
    private bool WritesThis(Node node) => node switch
    {
        AssignExpr { Target: ThisExpr } => true,
        CallExpr { Callee: MemberExpr { Target: ThisExpr } callee }
            when (_types.RefOf(callee) is ImportBindingSymbol { Target: var target } ? target : _types.RefOf(callee))
                is FunctionSymbol { Declaration: FunctionDecl { IsMut: true } } => true,
        _ => AstChildren.Of(node).Any(WritesThis),
    };

    // --- signature rules ---

    private void CheckSignature(FunctionDecl fn, bool isMethod)
    {
        if (fn.IsMut && !isMethod)
            _de.Report("LYR-SEM0023", Severity.Error, fn.Span, $"'mut' is only allowed on methods, not on free function '{fn.Name}'");

        var ps = fn.Parameters;
        for (var i = 0; i < ps.Length; i++)
            if (ps[i].IsParams)
            {
                // Lyric 5 writes the variadic parameter 'nums: int...';
                // 'params' is Lyric 4's word.
                if (!ps[i].IsEllipsis)
                    _de.Report("LYR-SEM0024", Severity.Error, ps[i].Span,
                        $"'params' is Lyric 4's — the variadic parameter is written '{ps[i].Name}: T...'");
                var what = ps[i].IsEllipsis ? $"the variadic parameter '{ps[i].Name}'" : "'params'";
                if (i != ps.Length - 1)
                    _de.Report("LYR-SEM0024", Severity.Error, ps[i].Span, $"{what} must be the last parameter");
                if (ps[i].Type is not ArrayType)
                    _de.Report("LYR-SEM0024", Severity.Error, ps[i].Span, "'params' requires an array type");
                // No argument is the empty array: a default would be a second meaning of none.
                if (ps[i] is { IsEllipsis: true, Default: not null })
                    _de.Report("LYR-SEM0024", Severity.Error, ps[i].Span,
                        $"{what} takes no default — a call without its arguments passes the empty array");
            }

        // A default may stand at any position: a call names what follows
        // it. Lyric 4's LYR-SEM0025, "required parameter after a default parameter", is gone.
    }

    // --- the main contract ---

    private void CheckMain()
    {
        // The entry module's 'main' alone has a contract; a library checked as a workspace has
        // no entry, and its 'main's are ordinary functions; nor has a library C links, whose
        // root starts nothing.
        if (!_comp.Library)
            foreach (var entry in _comp.Entries.Count > 0 ? _comp.Entries : _comp.Entry is { } only ? [only] : [])
                CheckEntry(entry);
    }

    /// <summary>
    /// The entry: the program starts at the <c>main</c> of
    /// its entry module, which is <c>fn main(): void</c> or <c>fn main(): int</c>, may declare
    /// <c>throws</c>, and takes no parameters — the arguments come from the standard library. A
    /// <c>main</c> in any other module is an ordinary function: a module may be a library and a
    /// program at once, and only the module a build starts from makes its <c>main</c> the root.
    /// </summary>
    private void CheckEntry(ModuleSymbol entry)
    {
        var ast = _comp.AstOf(entry);
        var mains = ast.Declarations.OfType<FunctionDecl>().Where(f => f.Name == "main").ToList();
        if (mains.Count == 0)
        {
            _de.Report("LYR-SEM0021", Severity.Error, new Span(ast.Span.File, 0, 0),
                $"module '{entry.FullName}' has no 'main' to start the program from");
            return;
        }

        foreach (var main in mains)
            if (main.Parameters.Length > 0 || !ValidMain(main))
                _de.Report("LYR-SEM0021", Severity.Error, main.Span,
                    "'main' is 'fn main(): void' or 'fn main(): int', and may declare 'throws'; it takes no "
                    + "parameters — the arguments come from the standard library");

        for (var i = 1; i < mains.Count; i++)
            _de.Report("LYR-SEM0021", Severity.Error, mains[i].Span, "duplicate 'main' function");
    }

    /// <summary>The entry contract: <c>fn main(): void | int</c>, with or
    /// without <c>args: string[]</c>, and it may declare <c>throws</c> — an error that escapes is
    /// reported with its message and causes, and the process exits with 1.</summary>
    private static bool ValidMain(FunctionDecl fn)
    {
        if (fn.ReturnType is not null && !IsNamed(fn.ReturnType, "int") && !IsNamed(fn.ReturnType, "void")) return false;
        return fn.Parameters.Length switch
        {
            0 => true,
            1 => fn.Parameters[0].Type is ArrayType a && IsNamed(a.Element, "string"),
            _ => false
        };
    }

    private static bool IsNamed(TypeNode? t, string name) => t is NamedType n && n.Path is [var only] && only == name;

    // --- lvalue and mutability, plus the ExprStmt rule ---

    private void RunBody(FunctionDecl fn)
    {
        if (fn.Body is null) return;
        var saved = _thisMut;
        var savedMethod = _currentMethod;
        _currentMethod = fn;
        _thisMut = fn.IsMut;
        WalkStmt(fn.Body);
        _thisMut = saved;
        _currentMethod = savedMethod;
    }

    private void WalkStmt(Stmt stmt)
    {
        switch (stmt)
        {
            case Block b: foreach (var s in b.Statements) WalkStmt(s); break;
            case ExprStmt es: CheckExprStmt(es); WalkExpr(es.Expr); break;
            case TailExprStmt tail: WalkExpr(tail.Expr); break;
            case BindingStmt bd:
                if (bd.Initializer is not null) WalkExpr(bd.Initializer);
                if (bd.Cleanup is not null)
                {
                    var savedClosing = _closingLocal;
                    _closingLocal = _types.RefOf(bd) as LocalSymbol;
                    WalkStmt(bd.Cleanup);
                    _closingLocal = savedClosing;
                }
                break;
            case DestructuringStmt d: WalkExpr(d.Initializer); break;
            case LetPatternStmt lp: WalkExpr(lp.Initializer); if (lp.Else is not null) WalkStmt(lp.Else); break;
            case IfStmt f: WalkExpr(f.Condition); WalkStmt(f.Then); if (f.Else is not null) WalkStmt(f.Else); break;
            case WhileStmt w:
                WalkExpr(w.Condition);
                WalkLoopBody(w.Body, w.Label, w.LabelSpan);
                break;
            case DoWhileStmt d:
                WalkLoopBody(d.Body, d.Label, d.LabelSpan);
                WalkExpr(d.Condition);
                break;
            case ForInStmt fo:
                WalkExpr(fo.Iterable);
                WalkLoopBody(fo.Body, fo.Label, fo.LabelSpan);
                break;
            case BreakStmt br:
                if (br.Label is { } breakLabel) ResolveLabel(breakLabel, br.LabelSpan, "break");
                if (br.Value is not null) WalkExpr(br.Value);
                break;
            case ContinueStmt co when co.Label is { } target: ResolveLabel(target, co.LabelSpan, "continue"); break;
            case ReturnStmt r: if (r.Value is not null) WalkExpr(r.Value); break;
            case ThrowStmt t: WalkExpr(t.Value); break;
            case ComptimeAssertStmt a: WalkExpr(a.Condition); break;
            case YieldStmt y: if (y.Value is not null) WalkExpr(y.Value); break;
            case DeferStmt de: WalkStmt(de.Body); break;
            case TryStmt tr: CheckTry(tr); WalkStmt(tr.Body); foreach (var c in tr.Catches) WalkStmt(c.Body); break;
            case MatchStmt m:
                WalkExpr(m.Scrutinee);
                foreach (var arm in m.Arms)
                {
                    if (arm.Guard is not null) WalkExpr(arm.Guard);
                    if (arm.Body is Block ab) WalkStmt(ab); else if (arm.Body is Expr ae) WalkExpr(ae);
                }
                break;
        }
    }

    /// <summary>The body of a loop, under its label when it has one. A label repeating an
    /// enclosing one is refused: 'break outer' would have two candidates, and picking the nearer
    /// one silently is how the far one stops being reachable. A label nothing jumps to is a
    /// warning, like an unused binding.</summary>
    private void WalkLoopBody(Block body, string? label, Span labelSpan)
    {
        if (label is null) { WalkStmt(body); return; }

        if (_labels.Any(l => l.Name == label))
            _de.Report("LYR-SEM0102", Severity.Error, labelSpan,
                $"label '{label}' already names an enclosing loop — a jump to it would be ambiguous");

        var entry = new LoopLabel(label, labelSpan);
        _labels.Add(entry);
        WalkStmt(body);
        _labels.RemoveAt(_labels.Count - 1);

        if (!entry.Used)
            _de.Report("LYR-SEM0103", Severity.Warning, labelSpan,
                $"label '{label}' is never used — no 'break {label}' or 'continue {label}' names it");
    }

    private void ResolveLabel(string label, Span span, string keyword)
    {
        for (var i = _labels.Count - 1; i >= 0; i--)
            if (_labels[i].Name == label) { _labels[i].Used = true; return; }
        _de.Report("LYR-SEM0101", Severity.Error, span,
            $"no enclosing loop is labeled '{label}' — '{keyword} {label}' names a loop this statement stands in");
    }

    // try/catch structure: at least one catch, and a catch-all without a type only as the last clause.
    private void CheckTry(TryStmt tr)
    {
        if (tr.Catches.Length == 0)
            _de.Report("LYR-SEM0036", Severity.Error, tr.Span,
                "'try' needs at least one 'catch' ('finally' does not exist — use 'defer')");
        CheckClauses(tr.Catches);
    }

    /// <summary>The rules of a clause list, the block's or the expression's.</summary>
    private void CheckClauses(CatchClause[] catches)
    {
        for (var i = 0; i < catches.Length - 1; i++)
            if (catches[i].TakesAll)
                _de.Report("LYR-SEM0035", Severity.Error, catches[i].Span,
                    "catch-all must be the last catch clause");
    }

    private void CheckExprStmt(ExprStmt es)
    {
        // 'try f();' is the call it marks.
        var ok = TypeChecker.Unmarked(es.Expr) is CallExpr or AssignExpr or ThrowExpr or LoopExpr
            or PostfixExpr { Operator: PostfixOp.Inc or PostfixOp.Dec }
            or UnaryExpr { Operator: UnaryOp.PreInc or UnaryOp.PreDec } or ErrorExpr;
        if (!ok)
            _de.Report("LYR-SEM0022", Severity.Error, es.Span, "expression statement has no effect (only calls and assignments are allowed)");
    }

    private void WalkExpr(Expr expr)
    {
        if (expr is CallExpr made)
            foreach (var argument in made.Arguments) CheckViewArgument(argument);
        switch (expr)
        {
            case AssignExpr a:
                CheckReboundView(a);
                if (!_types.TypeOf(a.Target).IsError && WhyNotWritable(a.Target) is { } reason)
                    _de.Report(new Diagnostic("LYR-SEM0019", Severity.Error, a.Target.Span, $"cannot assign to this target — {reason}", Advice(a.Target))
                    {
                        Labels = ImmutableDeclarationLabels(a.Target),
                    });
                CheckIndexWrite(a);
                WalkExpr(a.Value);
                WalkExpr(a.Target);
                return;

            // A 'mut fn' writes its receiver, so the receiver is a place that is written: the
            // same rule as an assignment into it.
            // 'Counter.bump(c)' IS the member call 'c.bump()' (05 §4), which the sema stored for
            // it: the receiver it writes is the first argument. Read as it is written, the call
            // had an argument and no receiver, and a 'let' was written through it.
            case CallExpr { Callee: MemberExpr callee } call:
                if (_types.OperatorCallOf(call) is { Callee: MemberExpr meant } settled) CheckMutCall(meant, settled);
                else CheckMutCall(callee, call);
                break;

            // '++' and '--' READ AND WRITE. Checked only as assignments, they were the one way past
            // §7.1: 'let x = 1; x++;' compiled without a word and answered 2.
            case PostfixExpr { Operator: PostfixOp.Inc or PostfixOp.Dec } p:
                CheckIncrementTarget(p.Operand);
                CheckIndexWrite(p);
                WalkExpr(p.Operand);
                return;

            case UnaryExpr { Operator: UnaryOp.PreInc or UnaryOp.PreDec } u:
                CheckIncrementTarget(u.Operand);
                CheckIndexWrite(u);
                WalkExpr(u.Operand);
                return;

            // '&x' hands the call a place it may write (03 §2.3a): the rule of a write. A mark the
            // checker refused — no place parameter takes it — has the error type and one message.
            case UnaryExpr { Operator: UnaryOp.Place } address when _types.IsAddress(address):
                CheckAddress(address);
                WalkExpr(address.Operand);
                return;

            case UnaryExpr { Operator: UnaryOp.Place } place:
                if (!_types.TypeOf(place).IsError && WhyNotAPlaceArgument(place.Operand) is { } why)
                    _de.Report("LYR-SEM0156", Severity.Error, place.Operand.Span,
                        $"'&' hands the call a place it may write, and this is none — {why}");
                WalkExpr(place.Operand);
                return;

            // A lambda BODY is a body: the same rules hold inside it. Reached only through
            // 'Children', it was never walked at all, and an assignment to a captured 'let' went
            // to the lowering, which has no diagnostic for it and threw.
            case LambdaExpr lambda:
            {
                // Its own loops only: a label around the lambda is out of its reach.
                var outer = _labels.ToList();
                _labels.Clear();
                if (lambda.Body is Block block) WalkStmt(block);
                else if (lambda.Body is Expr body) WalkExpr(body);
                _labels.Clear();
                _labels.AddRange(outer);
                return;
            }

            case LoopExpr loop:
                WalkLoopBody(loop.Body, loop.Label, loop.LabelSpan);
                return;

            // The BLOCK arms of a match expression, for the same reason: 'Children' collects the
            // expression arms, and a block arm assigning to a 'let' passed unseen.
            case MatchExpr match:
                WalkExpr(match.Scrutinee);
                foreach (var arm in match.Arms)
                {
                    if (arm.Guard is not null) WalkExpr(arm.Guard);
                    if (arm.Body is Block armBlock) WalkStmt(armBlock);
                    else if (arm.Body is Expr armExpr) WalkExpr(armExpr);
                }
                return;

            // The clauses of a 'try' expression: their bodies are blocks, which 'Children'
            // cannot carry either, and the clause rules are the statement's.
            case TryExpr { Catches.Length: > 0 } tried:
                CheckClauses(tried.Catches);
                WalkExpr(tried.Value);
                foreach (var clause in tried.Catches) WalkStmt(clause.Body);
                return;
        }

        WalkInside(expr);
    }

    /// <summary>
    /// What stands inside a node, as <see cref="AstChildren"/> knows it — total over the node
    /// types. A list of expression forms stood here with a default of nothing, and it had no line
    /// for a type test or for a 'let' condition: an assignment in 'if (let .Some(v) = f(p.n = 2))'
    /// wrote through a 'let' with no word from the compiler.
    /// </summary>
    private void WalkInside(Node node)
    {
        foreach (var child in AstChildren.Of(node))
            switch (child)
            {
                case Expr expr: WalkExpr(expr); break;
                case Stmt stmt: WalkStmt(stmt); break;
                case TypeNode or Pattern: break; // nothing in them is written or called
                default: WalkInside(child); break; // an initializer's field, a string's hole, an arm
            }
    }

    /// <summary>
    /// <c>x[k] = v</c>, <c>x[k] op= v</c> and <c>x[k]++</c> on a type's own index are
    /// <c>x.setIndex(k, …)</c>, the call the sema stored on the node: a <c>mut fn</c>
    /// writes its receiver, by the rule of the call written out. Read as it is written, the
    /// node had a target and no receiver — and a <c>let</c> struct was written through
    /// <c>r[0] = 9</c>, where <c>r.setIndex(0, 9)</c> was refused.
    /// </summary>
    private void CheckIndexWrite(Expr writer)
    {
        if (_types.OperatorCallOf(writer) is not { Callee: MemberExpr { Member: "setIndex" } setter }) return;
        var bound = _types.RefOf(setter);
        if (bound is ImportBindingSymbol import) bound = import.Target;
        if (bound is not FunctionSymbol { Declaration: FunctionDecl { IsMut: true, IsStatic: false } }) return;
        if (WhyNotAPlace(setter.Target) is not { } reason) return;

        _de.Report(new Diagnostic("LYR-SEM0019", Severity.Error, writer.Span,
            $"cannot write through this index — 'x[k] = v' is 'x.setIndex(k, v)', a 'mut fn': {reason}")
        {
            Labels = ImmutableDeclarationLabels(setter.Target),
        });
    }

    /// <summary>The target of <c>++</c> or <c>--</c>, which is written as much as read.</summary>
    private void CheckIncrementTarget(Expr operand)
    {
        if (_types.TypeOf(operand).IsError || WhyNotWritable(operand) is not { } reason) return;
        _de.Report(new Diagnostic("LYR-SEM0019", Severity.Error, operand.Span,
            $"cannot increment or decrement this target — {reason}", Advice(operand))
        {
            Labels = ImmutableDeclarationLabels(operand),
        });
    }

    /// <summary>The name of the constant a place is reached through: <c>c</c> of <c>c[i].x</c>,
    /// <c>m.c</c>, <c>T.c</c>; <c>null</c> where it is not one's.</summary>
    private string? ConstantRootOf(Expr place)
    {
        var symbol = place is IdentifierExpr or MemberExpr ? _types.RefOf(place) : null;
        if (symbol is ImportBindingSymbol { Target: var imported }) symbol = imported;
        if (symbol is LocalSymbol { Declaration: BindingStmt { IsConst: true } }
            or GlobalSymbol { Declaration: GlobalBindingDecl { Binding.IsConst: true } or StaticBindingDecl { Binding.IsConst: true } })
            return symbol.Name;
        return place switch
        {
            MemberExpr m => ConstantRootOf(m.Target),
            IndexExpr i => ConstantRootOf(i.Target),
            _ => null,
        };
    }

    /// <summary>
    /// Whether an expression names a place that may be written, as the reason it may not —
    /// <c>null</c> when it may.
    ///
    /// <para>ONE RULE FOR STRUCTS AND CLASSES: a field is written only when it is declared
    /// <c>var</c>, and only through a root that may be written. The root of <c>a.b[i].c</c> is
    /// its first binding, and a <b>reference starts the chain anew</b>: behind a class value or
    /// an array the object is the place, whatever the binding that holds the reference says —
    /// <c>let c: Cls; c.count = 1</c> writes the object, <c>let xs: P[]; xs[0].x = 1</c> the
    /// element. A struct is its storage, so a <c>let</c> freezes it to the bottom, and a
    /// parameter is a <c>let</c>.</para>
    ///
    /// <para><c>this</c> in a value type (<c>struct</c> or <c>enum</c>) or type parameter is a place
    /// only inside a <c>mut fn</c>; in a <c>class</c> method, <c>this</c> is a reference to the
    /// heap object and its <c>var</c> fields and <c>mut fn</c> methods may be written directly.</para>
    /// </summary>
    private string? WhyNotWritable(Expr expr)
    {
        // 'e.[f]' is the member it stands for in its round; in the body checked once,
        // where the field is no one's yet, nothing can be said
        if (expr is FieldByInfoExpr byInfo)
        {
            if (_types.FieldMemberOf(byInfo) is not { } member) return null;
            expr = member;
        }
        // A constant is a value of the translation: nothing of it is written, what it holds behind a
        // reference neither.
        if (ConstantRootOf(expr) is { } constantName)
            return $"'{constantName}' is a 'const', a value of the translation";

        switch (expr)
        {
            case IdentifierExpr id:
                var referenced = _types.RefOf(id);
                if (referenced is ImportBindingSymbol { Target: var importedGlobal }) referenced = importedGlobal;
                return referenced switch
                {
                    LocalSymbol { IsMutable: true } => null,
                    // '&n: int' (03 §2.3a): the name is the caller's place, written through.
                    ParameterSymbol { IsPlace: true } => null,
                    ParameterSymbol => $"'{id.Name}' is a parameter, and a parameter is a 'let' binding; copy it into a 'var' to change it",
                    LocalSymbol => $"'{id.Name}' is bound with 'let'; declare it 'var' to write it",
                    // A module-level 'var' is written; a module-level 'let' is not.
                    GlobalSymbol { Declaration: GlobalBindingDecl { Binding.IsMutable: true } } => null,
                    GlobalSymbol { Declaration: GlobalBindingDecl } => $"'{id.Name}' is a module-level 'let'; declare it 'var' to write it",
                    GlobalSymbol => $"'{id.Name}' is a 'static let', a constant",
                    _ => $"'{id.Name}' is not a variable",
                };

            case ThisExpr:
                // 'this = value' replaces a VALUE as a whole, a struct or an enum. Anything else
                // is the reference (or the scalar copy) the caller handed in, and is not rebound.
                // A receiver of a type parameter's type (an extension over a constraint,
                // 'extend<E :: [Encoder]> E') is a place where the method is 'mut' — '&this'
                // hands it on, as '&h' hands a hasher on.
                if (_types.TypeOf(expr) is not TypeParamType
                    && TypeFacts.KindOf(_types.TypeOf(expr)) is not (TypeSymbolKind.Struct or TypeSymbolKind.Enum))
                    return "'this' is replaced as a whole only in a 'mut fn' of a struct or an enum";
                return _thisMut ? null : NotMutReason;

            // '?.' reads; it does not assign. What a write through a
            // chain that may be absent would mean — skip it, or fail — is a door, not a rule.
            case MemberExpr { IsOptional: true }:
                return "'?.' reads a value that may be absent and does not assign through it; narrow first";

            // 'p.x' through a pointer: the pointer is a reference, which starts the chain anew.
            case MemberExpr through when _types.IsPointeeField(through):
            {
                if (WhyNotWrittenThrough(through.Target) is { } readOnly) return readOnly;
                PointerTypes.TryRead(_types.TypeOf(through.Target), out var pointee, out _);
                return TypeFacts.SymbolOf(pointee)?.Members.LookupLocal(through.Member)
                    is FieldSymbol { Declaration: FieldDecl { IsVar: false } }
                    ? $"field '{through.Member}' of '{TypeFacts.Display(pointee)}' is not declared 'var'"
                    : null;
            }

            // 'p.offset = v' where the pointer has a method of the name: the field is behind it
            case MemberExpr behind when _types.RefOf(behind) is FunctionSymbol
                                        && PointerTypes.TryRead(_types.TypeOf(behind.Target), out var pointedAt, out _)
                                        && TypeFacts.SymbolOf(pointedAt)?.Members.LookupLocal(behind.Member) is FieldSymbol:
                return $"'{behind.Member}' of '{TypeFacts.Display(_types.TypeOf(behind.Target))}' is the pointer's own method; "
                       + $"the field is 'p[0].{behind.Member}'";

            case MemberExpr m:
            {
                // 'Type.NAME' names a 'static let', and that is a constant (Lyric 4 let the
                // assignment through: nothing asked what a member of a TYPE is).
                var named = _types.RefOf(m.Target);
                if (named is ImportBindingSymbol { Target: var imported }) named = imported;
                if (named is ModuleSymbol)
                {
                    var memberSym = _types.RefOf(m);
                    if (memberSym is ImportBindingSymbol { Target: var importedMember }) memberSym = importedMember;
                    return memberSym switch
                    {
                        GlobalSymbol { Declaration: GlobalBindingDecl { Binding.IsMutable: true } } => null,
                        GlobalSymbol { Declaration: GlobalBindingDecl } => $"'{m.Member}' is a module-level 'let'; declare it 'var' to write it",
                        GlobalSymbol => $"'{m.Member}' is a 'static let', a constant",
                        _ => $"'{m.Member}' is not a variable",
                    };
                }
                if (named is TypeSymbol holder)
                    return holder.Members.LookupLocal(m.Member) is GlobalSymbol
                        ? $"'{m.Member}' is a 'static let' of '{holder.Name}', a constant"
                        : $"'{m.Member}' is not a place in '{holder.Name}'";

                var baseType = _types.TypeOf(m.Target);
                if (baseType.IsError) return null; // poison: no follow-up error

                // An instance of a generic type behaves like its definition: 'Box<int>' is a
                // class when 'Box' is one.
                var kind = TypeFacts.KindOf(baseType);
                if (kind is not (TypeSymbolKind.Class or TypeSymbolKind.Struct))
                    return "only a 'var' field of a struct or a class is written";

                var owner = TypeFacts.SymbolOf(baseType)!;
                if (owner.Members.LookupLocal(m.Member) is not FieldSymbol { Declaration: FieldDecl field })
                    return $"'{m.Member}' is not a field of '{PointerTypes.Shown(owner)}'";
                if (!field.IsVar)
                    return $"field '{m.Member}' of '{owner.Name}' is not declared 'var'";

                return WhyNotAPlace(m.Target);
            }

            // An element of an inline array is written where the array lies: through a
            // 'var' local, a 'var' field of a place, an element of an array — as a struct field is.
            case IndexExpr ix when _types.TypeOf(ix.Target) is InlineArrayOf:
                return WhyNotAPlace(ix.Target);

            case IndexExpr ix when _types.OperatorCallOf(ix) is null
                                   && PointerTypes.TryRead(_types.TypeOf(ix.Target), out _, out _):
                return WhyNotWrittenThrough(ix.Target);

            // An element is writable as soon as the container is a REFERENCE, exactly like a class
            // field. A 'let' pins the name, not the object behind it.
            // A type's own index: the checker desugared it and asked IndexSet of a write.
            case IndexExpr ix when _types.OperatorCallOf(ix) is not null:
                return null;
            case IndexExpr ix when ReadsOnly(ix):
                return OnlyRead;
            case IndexExpr ix:
                return IsIndexableTarget(_types.TypeOf(ix.Target)) ? null : "the target is not indexable";

            default:
                return "it is not a place a value is stored in";
        }
    }

    /// <summary>What C writes through a '*mut' has to stay written. An inline array is written
    /// where it lies, so it is a place that may be written; an array or a view of a constant would
    /// be a copy made for the call, and what C writes into it is lost.</summary>
    private void CheckViewArgument(Expr argument)
    {
        if (_types.ViewArgumentOf(argument) is not true) return;
        var given = _types.TypeOf(argument);
        var why = given is SliceOf { ReadOnly: true } && _comp.HoldsBorrowsIn(argument.Span.File) ? OnlyRead
            : ConstantRootOf(argument) is { } constant
            ? $"'{constant}' is a 'const', a value of the translation; copy it into a "
              + $"'{(given is InlineArrayOf ? "var" : "let")}' first"
            : given is InlineArrayOf ? WhyNotAPlace(argument) : null;
        if (why is null) return;
        _de.Report(new Diagnostic("LYR-SEM0156", Severity.Error, argument.Span,
            $"'{TypeFacts.Display(given)}' is handed to a '*mut', which C writes through, and this is no place to write — {why}",
            (given as SliceOf)?.WriteNote() is { } note ? [note] : null));
    }

    /// <summary><c>&amp;x</c> as a pointer: one that writes needs a place that may be written, one
    /// that reads a place.</summary>
    private void CheckAddress(UnaryExpr mark)
    {
        if (!PointerTypes.TryRead(_types.TypeOf(mark), out var element, out var writes)) return;
        if ((writes ? WhyNotAPlaceArgument(mark.Operand) : WhyNoAddress(mark.Operand)) is not { } why) return;
        _de.Report(new Diagnostic("LYR-SEM0156", Severity.Error, mark.Operand.Span,
            writes
                ? $"'&' gives a '*mut {TypeFacts.Display(element)}' here, which writes, and this is no place to write — {why}"
                : $"'&' gives no address of this — {why}",
            writes ? Advice(mark.Operand) : null));
    }

    /// <summary>Why an expression names no storage to point at, or <c>null</c> where it does;
    /// whether it may be written is another question.</summary>
    private string? WhyNoAddress(Expr expr)
    {
        if (expr is FieldByInfoExpr byInfo)
        {
            if (_types.FieldMemberOf(byInfo) is not { } member) return null;
            expr = member;
        }

        // a constant is a value of the translation, and there is no place to point at
        if (ConstantRootOf(expr) is { } constantName)
            return $"'{constantName}' is a 'const', a value of the translation";
        if (WhyPackedHasNoAddress(expr) is { } packedField) return packedField;

        const string temporary = "the value is a temporary; bind it first";
        switch (expr)
        {
            case IdentifierExpr id:
                var referenced = _types.RefOf(id);
                if (referenced is ImportBindingSymbol { Target: var imported }) referenced = imported;
                return referenced is LocalSymbol or ParameterSymbol or GlobalSymbol { Declaration: GlobalBindingDecl }
                    ? null
                    : $"'{id.Name}' is not a variable";
            case ThisExpr:
                return null;
            case MemberExpr { IsOptional: true }:
                return "'?.' gives a value and no place; narrow first";
            case MemberExpr through when _types.IsPointeeField(through):
                return null;
            case MemberExpr m:
                if (_types.RefOf(m) is GlobalSymbol global)
                    return global.Declaration is GlobalBindingDecl ? null : $"'{m.Member}' is a constant";
                return TypeFacts.KindOf(_types.TypeOf(m.Target)) switch
                {
                    TypeSymbolKind.Class => null,
                    TypeSymbolKind.Struct => WhyNoAddress(m.Target),
                    _ => temporary,
                };
            case IndexExpr ix when _types.TypeOf(ix.Target) is ArrayOf or SliceOf:
                return null;
            case IndexExpr ix when _types.TypeOf(ix.Target) is InlineArrayOf:
                return WhyNoAddress(ix.Target);
            case IndexExpr ix when _types.OperatorCallOf(ix) is null
                                   && PointerTypes.TryRead(_types.TypeOf(ix.Target), out _, out _):
                return null;
            case IndexExpr:
                return "an element of a container is a copy its 'get' hands out, with no place of its own";
            default:
                return temporary;
        }
    }

    /// <summary>A field of a <c>@Packed</c> struct that C would align may lie between two places
    /// where its type may lie: it is read and written, and nothing points at it. The same holds
    /// of what lies in such a field.</summary>
    private string? WhyPackedHasNoAddress(Expr expr)
    {
        if (expr is IndexExpr ix && _types.TypeOf(ix.Target) is InlineArrayOf) return WhyPackedHasNoAddress(ix.Target);
        if (expr is not MemberExpr member) return null;
        var holder = _types.TypeOf(member.Target);
        if (_types.IsPointeeField(member) && PointerTypes.TryRead(holder, out var pointee, out _)) holder = pointee;
        if (holder is NamedRef { Symbol: { Declaration: StructDecl { Backing: not null } } bits })
            return $"'{member.Member}' is bits of '{bits.Name}' and has no address of its own";
        if (holder is NamedRef { Symbol: var s } && TypeChecker.ShapeOf(s).Packed && !TypeChecker.AlignmentOfBytes(_types.TypeOf(member)))
            return $"'{member.Member}' is a field of the '@Packed' struct '{s.Name}' and may lie at any address";
        return WhyPackedHasNoAddress(member.Target);
    }

    /// <summary>Why nothing is written where the pointer points: it only reads.</summary>
    private string? WhyNotWrittenThrough(Expr pointer) =>
        PointerTypes.TryRead(_types.TypeOf(pointer), out var element, out var writes) && !writes
            ? $"'*{TypeFacts.Display(element)}' only reads; 'p as *mut {TypeFacts.Display(element)}', in an 'unsafe' block, "
              + "is a pointer that writes"
            : null;

    /// <summary>Whether the file is the program's own, as against the standard library or a dependency:
    /// a repair is offered only where the text can be changed.</summary>
    private bool Editable(Span at)
    {
        if (!at.File.IsValid) return false;
        if (_ownFiles is null)
        {
            _ownFiles = [];
            foreach (var module in _comp.Modules)
                if (!_comp.Unwatched(module) && !_comp.IsNative(module))
                    _ownFiles.Add(_comp.AstOf(module).Span.File);
        }
        return _ownFiles.Contains(at.File);
    }

    /// <summary>
    /// The change that makes a refused write legal, when one word does: <c>let</c> to <c>var</c> at
    /// the declaration the write reaches, <c>var</c> before a field, <c>mut</c> before the <c>fn</c> of
    /// the method that writes <c>this</c>. Walks the way <see cref="WhyNotWritable"/> does, so the
    /// repair is of the reason that was said. Every one needs a reader — it widens what the
    /// declaration allows its other users — and none is offered where it would not be enough.
    /// </summary>
    private DiagnosticNote[] Repair(Expr target)
    {
        var fix = RepairOf(target);
        return fix is { } r ? [DiagnosticNote.Suggest(r.Message, r.Fix)] : [];
    }

    private (string Message, Replacement Fix)? RepairOf(Expr expr)
    {
        if (expr is FieldByInfoExpr byInfo)
        {
            if (_types.FieldMemberOf(byInfo) is not { } member) return null;
            expr = member;
        }
        switch (expr)
        {
            case IdentifierExpr id:
            {
                var referenced = _types.RefOf(id);
                if (referenced is ImportBindingSymbol { Target: var importedGlobal }) referenced = importedGlobal;
                var binding = referenced switch
                {
                    LocalSymbol { IsMutable: false, Declaration: BindingStmt bs } => bs,
                    GlobalSymbol { Declaration: GlobalBindingDecl { Binding: { IsMutable: false } gb } } => gb,
                    _ => null,
                };
                if (binding is null || binding.IsConst || binding.Cleanup is not null || binding.LocalFunction
                    || !Editable(binding.KeywordSpan)) return null;
                return ($"declare '{id.Name}' with 'var'", new Replacement(binding.KeywordSpan, "var", Applicability.NeedsReview));
            }

            case ThisExpr:
                if (_thisMut || _currentMethod is not { IsMut: false, IsStatic: false, IsMacro: false } method
                    || _underInterface.Contains(method) || !Editable(method.KeywordSpan)) return null;
                return ($"declare '{method.Name}' with 'mut fn'",
                    new Replacement(new Span(method.KeywordSpan.File, method.KeywordSpan.Start, method.KeywordSpan.Start),
                        "mut ", Applicability.NeedsReview));

            case MemberExpr { IsOptional: false } m:
            {
                var named = _types.RefOf(m.Target);
                if (named is ImportBindingSymbol { Target: var imported }) named = imported;
                if (named is ModuleSymbol or TypeSymbol) return null;
                var baseType = _types.TypeOf(m.Target);
                if (baseType.IsError || TypeFacts.KindOf(baseType) is not (TypeSymbolKind.Class or TypeSymbolKind.Struct)) return null;
                var owner = TypeFacts.SymbolOf(baseType)!;
                if (owner.Members.LookupLocal(m.Member) is not FieldSymbol { Declaration: FieldDecl field }) return null;
                if (field.IsVar) return WhyNotAPlace(m.Target) is null ? null : RepairOf(m.Target);
                // the field is the first reason said; the word is enough only where the root may be written
                if (WhyNotAPlace(m.Target) is not null || !Editable(field.NameSpan)) return null;
                return ($"declare field '{m.Member}' with 'var'",
                    new Replacement(new Span(field.NameSpan.File, field.NameSpan.Start, field.NameSpan.Start),
                        "var ", Applicability.NeedsReview));
            }

            case IndexExpr ix when _types.TypeOf(ix.Target) is InlineArrayOf:
                return RepairOf(ix.Target);

            default:
                return null;
        }
    }

    private LabeledSpan[]? ImmutableDeclarationLabels(Expr expr)
    {
        if (expr is FieldByInfoExpr byInfo)
        {
            if (_types.FieldMemberOf(byInfo) is not { } resolved) return null;
            expr = resolved;
        }
        switch (expr)
        {
            case IdentifierExpr id:
            {
                var referenced = _types.RefOf(id);
                if (referenced is ImportBindingSymbol { Target: var importedGlobal }) referenced = importedGlobal;
                return referenced switch
                {
                    LocalSymbol { IsMutable: false, Declaration: BindingStmt bs } when bs.NameSpan.File.IsValid =>
                        [new LabeledSpan(bs.NameSpan, "declared immutable here")],
                    LocalSymbol { IsMutable: false, Declaration: { } d } when d.Span.File.IsValid =>
                        [new LabeledSpan(d.Span, "declared immutable here")],
                    ParameterSymbol { IsPlace: false, Declaration: Param p } when p.NameSpan.File.IsValid =>
                        [new LabeledSpan(p.NameSpan, "parameter is immutable here")],
                    GlobalSymbol { Declaration: GlobalBindingDecl { Binding: { IsMutable: false } gb } } when gb.NameSpan.File.IsValid =>
                        [new LabeledSpan(gb.NameSpan, "declared immutable here")],
                    GlobalSymbol { Declaration: StaticBindingDecl { Binding: var sb } } when sb.NameSpan.File.IsValid =>
                        [new LabeledSpan(sb.NameSpan, "constant declared here")],
                    _ => null,
                };
            }
            case ThisExpr:
                return _currentMethod is { IsMut: false } curMethod && curMethod.NameSpan.File.IsValid
                    ? [new LabeledSpan(curMethod.NameSpan, "method declared without 'mut' here")]
                    : null;
            case MemberExpr m:
            {
                var named = _types.RefOf(m.Target);
                if (named is ImportBindingSymbol { Target: var imported }) named = imported;
                if (named is ModuleSymbol)
                {
                    var memberSym = _types.RefOf(m);
                    if (memberSym is ImportBindingSymbol { Target: var importedMember }) memberSym = importedMember;
                    return memberSym switch
                    {
                        GlobalSymbol { Declaration: GlobalBindingDecl { Binding: { IsMutable: false } gb } } when gb.NameSpan.File.IsValid =>
                            [new LabeledSpan(gb.NameSpan, "declared immutable here")],
                        GlobalSymbol { Declaration: StaticBindingDecl { Binding: var sb } } when sb.NameSpan.File.IsValid =>
                            [new LabeledSpan(sb.NameSpan, "constant declared here")],
                        _ => null,
                    };
                }
                if (named is TypeSymbol && _types.RefOf(m) is GlobalSymbol { Declaration: StaticBindingDecl { Binding: var csb } } && csb.NameSpan.File.IsValid)
                    return [new LabeledSpan(csb.NameSpan, "constant declared here")];
                var baseType = _types.TypeOf(m.Target);
                if (!baseType.IsError && TypeFacts.KindOf(baseType) is TypeSymbolKind.Class or TypeSymbolKind.Struct)
                {
                    var owner = TypeFacts.SymbolOf(baseType)!;
                    if (owner.Members.LookupLocal(m.Member) is FieldSymbol { Declaration: FieldDecl field })
                    {
                        if (!field.IsVar)
                            return field.NameSpan.File.IsValid ? [new LabeledSpan(field.NameSpan, "field declared immutable here")] : null;
                        if (TypeFacts.KindOf(baseType) == TypeSymbolKind.Struct)
                            return ImmutableDeclarationLabels(m.Target);
                    }
                }
                return null;
            }
            case IndexExpr ix when _types.TypeOf(ix.Target) is InlineArrayOf:
                return ImmutableDeclarationLabels(ix.Target);
            default:
                return null;
        }
    }

    private const string NotMutReason = "'this' is written, and the method is not declared 'mut fn'";

    /// <summary>
    /// Whether an argument names a place a call may write through (03 §2.3a), as the reason it
    /// does not: the rule of a write, narrower in one point. An element is a place in an array, a
    /// view or an inline array; a container's element is what its <c>get</c> handed out, with no
    /// place of its own to hand over.
    /// </summary>
    private string? WhyNotAPlaceArgument(Expr expr) =>
        WhyPackedHasNoAddress(expr) is { } packedField ? packedField :
        expr is IndexExpr ix && _types.TypeOf(ix.Target) is not (ArrayOf or SliceOf or InlineArrayOf or ErrorType)
        && !(_types.OperatorCallOf(ix) is null && PointerTypes.TryRead(_types.TypeOf(ix.Target), out _, out _))
            ? "an element of a container is a copy its 'get' hands out, with no place of its own"
            : WhyNotWritable(expr);

    /// <summary>
    /// Whether the value an expression names may be changed IN PLACE — the base of a field write
    /// or the receiver of a <c>mut fn</c> — as the reason it may not.
    ///
    /// <para>A reference is always a place: the object behind it is written, including <c>this</c>
    /// inside a <c>class</c> method. A struct is a place when the expression that names it is: a
    /// <c>var</c> binding, <c>this</c> in a <c>mut fn</c>, a <c>var</c> field of a place, an array
    /// element. Anything else is a temporary — the result of a call, an element a container's
    /// <c>get</c> handed out — and writing into it would change a copy nobody reads: refused,
    /// never copied in silence.</para>
    /// </summary>
    private string? WhyNotAPlace(Expr expr)
    {
        if (expr is FieldByInfoExpr byInfo)
        {
            if (_types.FieldMemberOf(byInfo) is not { } member) return null;
            expr = member;
        }
        if (expr is IdentifierExpr id && _closingLocal is not null && ReferenceEquals(_types.RefOf(id), _closingLocal))
            return null;
        var type = _types.TypeOf(expr);
        if (type.IsError) return null;

        var reference = TypeFacts.KindOf(type) is TypeSymbolKind.Class or TypeSymbolKind.Interface
                        || type is ArrayOf or CoroutineOf;
        if (reference)
            return null;

        switch (expr)
        {
            case ThisExpr:
                return _thisMut ? null : NotMutReason;
            case IdentifierExpr or MemberExpr:
                return WhyNotWritable(expr);
            case IndexExpr ix when ReadsOnly(ix):
                return OnlyRead;
            case IndexExpr ix when _types.TypeOf(ix.Target) is ArrayOf or SliceOf or ErrorType:
                return null; // an array element is a place in the array's block, through a view too
            // An element of an inline array lies in the value that holds it: a place when
            // that value is one, like a field of a struct.
            case IndexExpr ix when _types.TypeOf(ix.Target) is InlineArrayOf:
                return WhyNotAPlace(ix.Target);
            case IndexExpr ix when _types.OperatorCallOf(ix) is null
                                   && PointerTypes.TryRead(_types.TypeOf(ix.Target), out _, out _):
                return WhyNotWrittenThrough(ix.Target);
            case IndexExpr:
                return "the element is a copy a 'get' handed out, not a place; assign the whole element instead";
            // a '!' that does nothing (LYR-SEM0240) still gives a value and no place
            case PostfixExpr { Operator: PostfixOp.ForceUnwrap } unwrap when _types.TypeOf(unwrap.Operand) is not Optional:
                return "the '!' gives the value and not the place; remove it";
            default:
                return "the value is a temporary; bind it to a 'var' first";
        }
    }

    /// <summary>
    /// A call of a <c>mut fn</c> writes its receiver: the receiver has to be a place, by
    /// the rule a field write follows. Transitively, too — a method that is not <c>mut</c>
    /// may not call a <c>mut fn</c> on <c>this</c>, or the word would promise nothing.
    /// </summary>
    private void CheckMutCall(MemberExpr callee, CallExpr call)
    {
        var bound = _types.RefOf(callee);
        if (bound is ImportBindingSymbol import) bound = import.Target;
        if (bound is not FunctionSymbol { Declaration: FunctionDecl { IsMut: true, IsStatic: false } method }) return;
        // an element of a constant's array is a place to WhyNotAPlace, and a constant's is none
        var reason = ConstantRootOf(callee.Target) is { } constant
            ? $"'{constant}' is a 'const', a value of the translation"
            : WhyNotAPlace(callee.Target) ?? WhyPackedHasNoAddress(callee.Target);
        if (reason is null) return;

        _de.Report(new Diagnostic("LYR-SEM0019", Severity.Error, call.Span,
            $"cannot call 'mut fn {method.Name}' on this receiver — {reason}", Repair(callee.Target))
        {
            Labels = ImmutableDeclarationLabels(callee.Target),
        });
    }

    /// <summary>'var head = bytes[..]; head = reader.take();' — the local was inferred to write,
    /// and is handed a view that only reads. The local's type is the first place to say so: safe
    /// where nothing is written through it.</summary>
    private void CheckReboundView(AssignExpr a)
    {
        if (a.Operator is not null || a.Target is not IdentifierExpr
            || _types.RefOf(a.Target) is not LocalSymbol { Declaration: BindingStmt { Type: null } bound, Type: SliceOf { ReadOnly: false } held } local
            || _types.TypeOf(a.Value) is not SliceOf { ReadOnly: true } given || !LyrType.Equal(given, held)
            || !_comp.HoldsBorrowsIn(a.Span.File)) return;
        var written = _currentMethod?.Body is not { } body || WrittenThrough(body, local, []);
        var reads = TypeFacts.Display(held);
        List<DiagnosticNote> notes =
        [
            DiagnosticNote.Suggest($"say that '{local.Name}' only reads: '{local.Name}: {reads}'",
                new Replacement(new Span(bound.NameSpan.File, bound.NameSpan.End, bound.NameSpan.End), $": {reads}",
                    !written && held.Element is PrimitiveType ? Applicability.Safe : Applicability.NeedsReview)),
        ];
        // where the local is written through, what is handed to it has to write
        if (written && given.WriteNote() is { } note) notes.Add(note);
        _de.Report(new Diagnostic("LYR-SEM0247", Severity.Error, a.Value.Span,
            $"'{local.Name}' was inferred as a view that is written through, and this one is only read", notes.ToArray()));
    }

    /// <summary>Whether a use of <paramref name="local"/> asks a view that writes. Anything not
    /// known to read counts as writing.</summary>
    private bool WrittenThrough(Node node, LocalSymbol local, List<Node> above)
    {
        if (node is IdentifierExpr id && ReferenceEquals(_types.RefOf(id), local)) return !OnlyReadHere(id, above);
        above.Add(node);
        var written = AstChildren.Of(node).Any(child => WrittenThrough(child, local, above));
        above.RemoveAt(above.Count - 1);
        return written;
    }

    private bool OnlyReadHere(Expr use, List<Node> above)
    {
        if (above.Count == 0) return false;
        switch (above[^1])
        {
            case AssignExpr assign when ReferenceEquals(assign.Target, use): return true; // rebound, not written
            case ForInStmt loop when ReferenceEquals(loop.Iterable, use): return true;
            case BinaryExpr { Operator: BinaryOp.Eq or BinaryOp.Ne }: return true;
            case IndexExpr ix when ReferenceEquals(ix.Target, use) && ix.Index is not SliceRangeExpr:
            {
                // the place the element is, or a part of it: read unless something writes there
                Node place = ix;
                var at = above.Count - 2;
                while (at >= 0 && above[at] is MemberExpr or IndexExpr) place = above[at--];
                return at < 0 || above[at] switch
                {
                    AssignExpr assign => !ReferenceEquals(assign.Target, place),
                    UnaryExpr unary => unary.Operator is UnaryOp.Not or UnaryOp.Neg or UnaryOp.BitNot,
                    PostfixExpr => false,
                    _ => true,
                };
            }
            case MemberExpr { Member: "length" }: return true;
            case CallExpr call when !ReferenceEquals(call.Callee, use):
            {
                var at = Array.IndexOf(call.Arguments, use);
                return at >= 0 && _types.TypeOf(call.Callee) is FnType fn && at < fn.Parameters.Length
                       && fn.Parameters[at] is SliceOf { ReadOnly: true };
            }
            default: return false;
        }
    }

    private const string OnlyRead = "a 'Slice<T>' is only read; a view that is written through is a 'Slice<mut T>'";

    private bool ReadsOnly(IndexExpr ix) =>
        _types.TypeOf(ix.Target) is SliceOf { ReadOnly: true } && _comp.HoldsBorrowsIn(ix.Span.File);

    /// <summary>What to do about a write that is refused: 'mut' where a view is in the way, else
    /// the repair of the binding.</summary>
    private DiagnosticNote[]? Advice(Expr target)
    {
        for (var at = target; ;)
            switch (at)
            {
                case IndexExpr ix when ReadsOnly(ix):
                    return ((SliceOf)_types.TypeOf(ix.Target)).WriteNote() is { } note ? [note] : null;
                case IndexExpr ix: at = ix.Target; break;
                case MemberExpr m: at = m.Target; break;
                default: return Repair(target)?.ToArray();
            }
    }

    /// <summary>An array or a view: both are references, so the element is writable — a <c>let</c>
    /// pins the name, not the object behind it.</summary>
    private static bool IsIndexableTarget(LyrType type) => type is ArrayOf or SliceOf or ErrorType;
}
