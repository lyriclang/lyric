using System.Numerics;
using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
    private void CheckFunction(FunctionDecl fn, SymbolTable outerScope, LyrType? thisType)
    {
        CompilerPosition.At("checking", fn.Name, fn.Span);
        var savedReturn = _currentReturn;
        var savedYield = _currentYield;
        var savedThis = _currentThis;
        var savedNarrowed = _narrowed;
        var savedContextless = _contextless;
        var savedOuter = _outerFunction;
        _outerFunction ??= fn;
        var errorsBefore = _de.ErrorCount;
        _currentThis = thisType;
        _narrowed = new(ReferenceEqualityComparer.Instance);
        _contextless = [];

        var scope = new SymbolTable(outerScope);
        // The function's own type parameters (fn map<U>) go into the body scope. Signature types are
        // already bound by the resolver, but body types (let x: U) resolve through this scope only.
        if (outerScope.FunctionFor(fn.Name, fn) is { } fsym)
            foreach (var g in fsym.Generics) scope.TryDeclare(g);
        foreach (var p in fn.Parameters)
        {
            var pt = ValueTypeAt(ResolveType(p.Type, scope), p.Type.Span);
            var ps = new ParameterSymbol(p.Name, pt, p) { IsPlace = p.IsPlace };
            if (!scope.TryDeclare(ps))
                ReportDuplicateParameter(p.Name, p.Span,
                    Array.Find(fn.Parameters, q => q.Name == p.Name && !ReferenceEquals(q, p))?.Span);
            _result.BindRef(p, ps); // for definite-assignment analysis
            // A place comes from the caller (03 §2.3a): a default and a 'params' array are values
            // the call makes, no place anyone holds.
            if (p.IsPlace && (p.Default is not null || p.IsParams))
                _de.Report("LYR-SEM0156", Severity.Error, p.Span, p.IsParams
                    ? $"'{p.Name}' takes a place, and {(p.IsEllipsis ? "a variadic parameter" : "'params'")} collects values into an array the call makes — no place of the caller's"
                    : $"'{p.Name}' takes a place, and a default is a value the call makes — no place of the caller's");
            if (p.Attributes.Length > 0) CheckParameterAttributes(fn, p, pt, outerScope);
            if (p.Default is not null)
            {
                CheckAssignable(p.Default, CheckExpr(p.Default, scope, pt), pt, p.Span);
                // A default runs at the call, before the receiver is anyone's: it may
                // read the parameters before it and nothing of 'this'. The sema sees the method's
                // scope here, so without this walk the lowering met 'this' outside a method.
                if (Descendants(p.Default).OfType<ThisExpr>().FirstOrDefault() is { } receiver)
                    _de.Report("LYR-SEM0120", Severity.Error, receiver.Span,
                        $"a default of '{p.Name}' cannot read 'this' — it is evaluated at the call, "
                        + "before the receiver; it may read the parameters before it");
            }
        }
        _currentReturn = fn.ReturnType is not null ? ValueTypeAt(ResolveType(fn.ReturnType, scope), fn.ReturnType.Span) : LyrType.Void;
        // Coroutine — 'Coroutine<…>' and a yield of its own: the body never produces the
        // coroutine value, which the runtime builds at the call. Its 'return' gives the coroutine's
        // result, so coverage asks for one where the result is not void; the yield context
        // comes besides. A function that returns a coroutine without yielding is an ordinary one.
        var coroutine = _currentReturn is CoroutineOf co && CoroutineShape.IsCoroutine(fn) ? co : null;
        // Its body runs after the call has returned, when the caller's place may be gone (03 §2.3a).
        if (coroutine is not null && fn.Parameters.FirstOrDefault(p => p.IsPlace) is { } held)
            _de.Report("LYR-SEM0158", Severity.Error, held.Span,
                $"'{held.Name}' takes a place, and '{fn.Name}' is a coroutine: its body runs after the call "
                + "has returned, when the place may be gone");
        _currentYield = coroutine?.Yield;
        var result = coroutine?.Result;
        // A generator's clause is its coroutine's (10 §1 rule 6): it has nobody else to belong to.
        // Where a clause leaves open whose it is, the body is not held to the return type:
        // whichever was meant, a mismatch there would be a second message about one mistake.
        if (fn.Throws is { } whose && coroutine is null && LeavesOpenWhoseThrows(_currentReturn, fn.ReturnGrouped, whose))
            _currentReturn = LyrType.Error;
        CheckThrowsClause(fn, scope);

        if (fn.Body is not null)
        {
            CheckBlock(fn.Body, scope);
            if (!TypeFacts.IsVoid(result ?? _currentReturn) && !Flow.AlwaysReturns(fn.Body, _result))
                _de.Report("LYR-SEM0017", Severity.Error, fn.Span, _currentReturn is NeverType
                    ? $"'{fn.Name}' returns 'never', and a path of it ends — end every path in a throw, a panic or a call that does not return"
                    : result is not null
                        ? $"not all code paths of '{fn.Name}' return the coroutine's result, '{TypeFacts.Display(result)}'"
                        : $"not all code paths of '{fn.Name}' return a value");
        }

        JudgeContextless(errorsBefore);
        _contextless = savedContextless;
        _currentReturn = savedReturn;
        _currentYield = savedYield;
        _currentThis = savedThis;
        _narrowed = savedNarrowed;
        _outerFunction = savedOuter;
    }

    /// <summary>The empty array literals of the unit being checked — a function, or the rest of the
    /// program: globals, constants, defaults — that no position gave an element type while they
    /// were checked. A later step may still give one (an argument's, through
    /// <see cref="AdaptEmptyArray"/>), so they are judged when the unit is done.</summary>
    private List<ArrayLitExpr> _contextless = [];

    /// <summary>
    /// A <c>[]</c> whose position gives it no element type is refused at the literal (03 §5.1
    /// rule 2): the target of an index or a member, an operand of <c>+</c>, a hole of an f-string,
    /// a <c>for</c>'s iterable. Its type stayed an array of the error type, which no one had
    /// reported — and the lowering died on it as an internal exception.
    /// <para>Only where the unit is otherwise sound: a binding says <c>LYR-SEM0010</c> of its own
    /// <c>[]</c>, an inference or <c>[] == []</c> <c>LYR-SEM0060</c>, and any error stops the build
    /// before the lowering anyway — a second line would be about the same mistake.</para>
    /// </summary>
    private void JudgeContextless(int errorsBefore)
    {
        if (_de.ErrorCount != errorsBefore) return;
        // A literal checked twice — the target of a call, a hole of an f-string — is one literal.
        foreach (var literal in _contextless.Distinct(ReferenceEqualityComparer.Instance).Cast<ArrayLitExpr>())
            if (Unfixed(_result.TypeOf(literal)) is not null)
                _de.Report("LYR-SEM0060", Severity.Error, literal.Span,
                    "'[]' fixes no type of its own, and nothing here gives it one — write one: 'let none: int[] = [];'");
    }

    // --- statements ---

    private void CheckBlock(Block block, SymbolTable parent)
    {
        var scope = new SymbolTable(parent);
        var savedNarrowed = new Dictionary<Symbol, LyrType>(_narrowed, ReferenceEqualityComparer.Instance);
        var savedLocalImports = _activeLocalImports.Count;
        _walked.Add(new Dictionary<Symbol, Span>(ReferenceEqualityComparer.Instance));
        if (block.Unsafe is { } word)
        {
            // within another, the word says nothing the outer one does not
            if (_unsafeDepth > 0)
                _de.Report("LYR-SEM0234", Severity.Warning, word,
                    "this block stands within an 'unsafe' block already, which covers what it holds; drop the word");
            _unsafeDepth++;
            _unsafeOperations.Add(0);
        }
        try
        {
            foreach (var stmt in block.Statements) CheckStmt(stmt, scope);
        }
        finally
        {
            if (_activeLocalImports.Count > savedLocalImports)
                _activeLocalImports.RemoveRange(savedLocalImports, _activeLocalImports.Count - savedLocalImports);
            if (block.Unsafe is { } closing)
            {
                _unsafeDepth--;
                var operations = _unsafeOperations[^1];
                _unsafeOperations.RemoveAt(_unsafeOperations.Count - 1);
                if (operations == 0 && _unsafeDepth == 0)
                    _de.Report("LYR-SEM0234", Severity.Warning, closing,
                        "this 'unsafe' block calls none of std.ffi's memory operations, so the word says nothing; drop it");
            }
        }
        _walked.RemoveAt(_walked.Count - 1); // a loop inside ran or did not: it speaks for no statement after the block
        EndScope(savedNarrowed); // narrowings established inside the block by an early exit end here
    }

    /// <summary>How many <c>unsafe { … }</c> blocks enclose what is checked: within one,
    /// <c>std.ffi</c>'s memory operations may be called.</summary>
    private int _unsafeDepth;

    /// <summary>Per enclosing <c>unsafe</c> block, innermost last, how many memory operations it
    /// holds so far — one in an inner block counts for every block around it.</summary>
    private readonly List<int> _unsafeOperations = [];

    /// <summary>
    /// <c>Callback&lt;C&gt;.new(closure)</c>: <c>C</c> is a C function's type whose first or last
    /// parameter is the <c>Ptr&lt;void&gt;</c> C hands back; the closure is a Lyric function of the
    /// others, which throws nothing. The type it takes, and where the userdata stands for the
    /// lowering; <c>null</c> for any other call, and where <c>C</c> is refused.
    /// </summary>
    private FnType? CallbackClosureType(FnType fn, FunctionDecl? decl, CallExpr call)
    {
        if (decl is null || _comp.FindModule(["std", "ffi"])?.Members.LookupLocal("Callback") is not TypeSymbol callback
            || !ReferenceEquals(callback.Members.LookupLocal("new")?.Declaration, decl)
            || fn.Return is not GenericInstance { Arguments: [var c] } || c.IsError || MentionsTypeParam(c))
            return null;
        if (c is not FnType { IsC: true } cFunction)
        {
            _de.Report("LYR-SEM0099", Severity.Error, call.Span,
                $"a Callback's type is the C function's, 'extern \"C\" fn(…)', not '{TypeFacts.Display(c)}'");
            return null;
        }
        bool IsUserdata(LyrType t) => t is GenericInstance { Arguments: [PrimitiveType { Kind: PrimitiveKind.Void }] } p
                                      && IsFfiType(p.Definition, "Ptr");
        var parameters = cFunction.Parameters;
        var first = parameters.Length > 0 && IsUserdata(parameters[0]);
        var last = parameters.Length > 1 && IsUserdata(parameters[^1]);
        if (first == last)
        {
            _de.Report("LYR-SEM0099", Severity.Error, call.Span,
                first
                    ? $"'{TypeFacts.Display(c)}' has a 'Ptr<void>' first and last — the userdata is one of them: "
                      + "type the other as what it points at"
                    : $"'{TypeFacts.Display(c)}' has no userdata — its first or last parameter is the 'Ptr<void>' C hands back");
            return null;
        }
        var at = first ? 0 : parameters.Length - 1;
        _result.SetCallbackUserdata(call, at);
        return new FnType([.. parameters.Where((_, i) => i != at)], cFunction.Return);
    }

    /// <summary><c>lib.symbol&lt;F&gt;(name)</c> of <c>std.ffi</c>'s <c>Library</c>: <c>F</c> is a C
    /// function's type, which the address of the symbol is a value of.</summary>
    private void CheckLibrarySymbol(FnType fn, FunctionDecl? decl, CallExpr call)
    {
        if (decl is null || _comp.FindModule(["std", "ffi"])?.Members.LookupLocal("Library") is not TypeSymbol library)
            return;
        if (ReferenceEquals(library.Members.LookupLocal("verifyInterface")?.Declaration, decl))
        {
            var targs = _result.TypeArgumentsOf(call);
            if (targs.Length == 1 && !targs[0].IsError && !MentionsTypeParam(targs[0]))
            {
                if (targs[0] is not NamedRef { Symbol: { Kind: TypeSymbolKind.Interface } iface }
                    || iface.Declaration is not InterfaceDecl ifaceDecl
                    || !ifaceDecl.Attributes.Any(a => a.Path is ["Layout"] && a.Positional is IdentifierExpr { Name: "C" }))
                    _de.Report("LYR-SEM0099", Severity.Error, call.Span,
                        $"ABI verification expects a '@Layout(C)' interface, not '{TypeFacts.Display(targs[0])}'");
            }
            return;
        }
        if (!ReferenceEquals(library.Members.LookupLocal("symbol")?.Declaration, decl)
            || fn.Return is not Optional { Inner: var f } || f.IsError || MentionsTypeParam(f))
            return;
        if (f is FnType { IsC: true })
            _result.SetLibrarySymbol(call);
        else
            _de.Report("LYR-SEM0099", Severity.Error, call.Span,
                $"a library's symbol is a C function, 'extern \"C\" fn(…)', not '{TypeFacts.Display(f)}'");
    }

    /// <summary>
    /// <c>std.ffi</c>'s memory operations — a pointer's <c>read</c>, <c>write</c>,
    /// <c>offset</c> and <c>cast</c>, <c>alloc</c> and <c>free</c> — the closed list of what holds
    /// to what the compiler cannot see: within an <c>unsafe</c> block only. What is read or
    /// written is what C holds, as a field of a <c>@Layout(C)</c> struct is.
    /// </summary>
    private void CheckUnsafeCall(CallExpr call, FnType fn, FunctionDecl? decl)
    {
        if (decl is null || _comp.FindModule(["std", "ffi"])?.Members is not { } ffi) return;
        string? operation = null;
        foreach (var writes in (bool[])[true, false])
        {
            var pointer = PointerTypes.Definition(_comp, writes);
            foreach (var name in (string[])["read", "write", "offset", "cast", "fromAddress", "of"])
                if (pointer?.Members.LookupLocal(name)?.Declaration is { } member && ReferenceEquals(member, decl))
                    operation = writes ? $"Ptr.{name}" : $"*T.{name}";
        }
        foreach (var name in (string[])["alloc", "free", "copyBytes"])
            if (ReferenceEquals(ffi.LookupLocal(name)?.Declaration, decl)) operation = name;
        var handle = ffi.LookupLocal("GcHandle") as TypeSymbol;
        if (ReferenceEquals(handle?.Members.LookupLocal("from")?.Declaration, decl)) operation = "GcHandle.from";
        // a handle holds an object: what the collector keeps by a root
        if (ReferenceEquals(handle?.Members.LookupLocal("pin")?.Declaration, decl)
            && fn.Parameters is [{ IsError: false } held] && !MentionsTypeParam(held)
            && held is not (NamedRef { Symbol.Kind: TypeSymbolKind.Class } or GenericInstance { Definition.Kind: TypeSymbolKind.Class }))
            _de.Report("LYR-SEM0099", Severity.Error, call.Span,
                $"a GcHandle holds an object of a class, which the collector keeps by its handle — not a '{TypeFacts.Display(held)}'");
        if (operation is null) return;
        for (var i = 0; i < _unsafeOperations.Count; i++) _unsafeOperations[i]++;
        if (_unsafeDepth == 0)
            _de.Report("LYR-SEM0233", Severity.Error, call.Span,
                $"'{operation}' holds to what the compiler cannot see — that the memory is there and of its type: "
                + "call it in an 'unsafe { … }' block");
        var moved = operation switch
        {
            "Ptr.read" or "*T.read" => fn.Return,
            "Ptr.write" => fn.Parameters.Length > 0 ? fn.Parameters[0] : null,
            "Ptr.of" => fn.Parameters.Length > 0 ? fn.Parameters[0] : null,
            "alloc" => fn.Return is GenericInstance { Arguments: [var element] } ? element : null,
            _ => null,
        };
        if (moved is not null && RawFault(moved) is { } fault)
            _de.Report("LYR-SEM0099", Severity.Error, call.Span,
                $"'{operation}' moves a '{TypeFacts.Display(moved)}', which raw memory does not hold — {fault}");
    }

    /// <summary>The iterator bindings a loop walked, one frame per block being checked (07 §2
    /// rule 4): a later loop over one of them, in that block or an inner one, goes on where the
    /// earlier stopped.</summary>
    private readonly List<Dictionary<Symbol, Span>> _walked = [];

    /// <summary>
    /// Leaves a region: the narrowings it ESTABLISHED end with it, the ones it ENDED stay ended.
    ///
    /// <para>The distinction is the whole point. An assignment ends a narrowing "from that point
    /// on" (§7.4), and restoring the state before the region wholesale undid exactly that: after
    /// <c>if (o != null) { if (c) { o = null; } … }</c> the sema believed <c>o</c> was still an
    /// <c>int</c>, typed <c>o + 1</c>, and the program panicked with <c>LYR-VM0007</c> — a sound
    /// analysis reporting nothing about a program that cannot run.</para>
    /// </summary>
    private void EndScope(Dictionary<Symbol, LyrType> before)
    {
        foreach (var symbol in before.Keys.ToList())
            if (!_narrowed.ContainsKey(symbol)) before.Remove(symbol);
        _narrowed = before;
    }

    private void CheckStmt(Stmt stmt, SymbolTable scope)
    {
        PollCancel();
        // Statements inside statements do not count toward the bound; they end where the stack ends.
        if (!StackGuard.HasRoom()) throw new NestingTooDeep(stmt.Span);
        switch (stmt)
        {
            case Block b: CheckBlock(b, scope); break;
            case ImportStmt impStmt:
                if (_currentModule is not null)
                {
                    Lyric.Resolver.Resolver.ResolveLocalImport(_comp, _comp.Sources, _de, _currentModule, impStmt.Import, scope,
                        binding => _result.RecordLocalImportBinding(impStmt.Import, binding));
                    var importedMods = _comp.ImportedModules(_currentModule, impStmt.Import).ToList();
                    if (importedMods.Count > 0)
                    {
                        _activeLocalImports.AddRange(importedMods);
                        _result.RecordLocalImportModules(impStmt.Import, importedMods);
                    }
                }
                break;
            // The tail of a value block: checked against the context the block stands in, so a
            // literal tail adapts like an expression arm would (§3.1). Its type is read back by
            // whoever owns the block — a match arm, a lambda — through the side table.
            case TailExprStmt tail: CheckExpr(tail.Expr, scope, _tailExpected); break;
            case BindingStmt bnd: CheckBinding(bnd, scope); break;
            case DestructuringStmt d: CheckDestructuring(d, scope); break;
            case LetPatternStmt lp: CheckLetPattern(lp, scope); break;
            case ComptimeAssertStmt a: CheckComptimeAssert(a, scope); break;
            case IfStmt f: CheckIf(f, scope); break;
            case WhileStmt w: InLoop(new LoopContext(false, w.Label, null), () => CheckWhile(w, scope)); break;
            case DoWhileStmt d:
                InLoop(new LoopContext(false, d.Label, null), () => { CheckBlock(d.Body, scope); CheckCondition(d.Condition, scope); });
                break;
            case ForInStmt fo: InLoop(new LoopContext(false, fo.Label, null), () => CheckForIn(fo, scope)); break;
            case ReturnStmt r:
                // the function's result is no measure for it: what it returns is checked as a value only
                if (_deferFloor >= 0)
                {
                    _de.Report("LYR-SEM0236", Severity.Error, r.Span,
                        "'return' in a 'defer' body — the body runs while its scope is being left, and has nowhere to return to");
                    if (r.Value is not null) CheckExpr(r.Value, scope);
                    break;
                }
                // In a coroutine 'return' ends the body with the coroutine's result: a value
                // where the type names one, 'Coroutine<Y, R>'; a bare 'return;' where it does not.
                if (_currentYield is not null && _currentReturn is CoroutineOf ending)
                {
                    if (r.Value is not null && TypeFacts.IsVoid(ending.Result))
                    {
                        CheckExpr(r.Value, scope);
                        _de.Report("LYR-SEM0039", Severity.Error, r.Span,
                            $"'{TypeFacts.Display(ending)}' returns nothing: its body ends with a bare 'return;' — "
                            + "a coroutine that returns a value says what in its type, 'Coroutine<Y, R>'");
                    }
                    else if (r.Value is not null)
                        CheckAssignable(r.Value, CheckExpr(r.Value, scope, ending.Result), ending.Result, r.Span);
                    else if (!TypeFacts.IsVoid(ending.Result) && !ending.Result.IsError)
                        _de.Report("LYR-SEM0226", Severity.Error, r.Span,
                            $"'return' without a value in a coroutine whose result is '{TypeFacts.Display(ending.Result)}'");
                }
                // A block lambda inferring its return type: the returns are COLLECTED here and
                // unified afterwards — there is nothing to check assignability against yet.
                else if (_returnInference is { } inferred)
                    inferred.Add(r.Value is not null ? CheckExpr(r.Value, scope) : LyrType.Void);
                // A function returning 'never' does not return: a 'return' would — unless
                // what it returns does not return either.
                else if (_currentReturn is NeverType)
                {
                    if (r.Value is null || CheckExpr(r.Value, scope) is not NeverType)
                        _de.Report("LYR-SEM0146", Severity.Error, r.Span,
                            "a function returning 'never' does not return — end the path in a throw, a panic or a call that does not return");
                }
                else if (r.Value is not null) CheckAssignable(r.Value, CheckExpr(r.Value, scope, _currentReturn), _currentReturn, r.Span);
                else if (!TypeFacts.IsVoid(_currentReturn) && !_currentReturn.IsError)
                    _de.Report("LYR-SEM0226", Severity.Error, r.Span, "return without a value in a non-void function");
                break;
            case ExprStmt es:
            {
                var savedStatement = _statementValue;
                _statementValue = es.Expr;
                CheckExpr(es.Expr, scope);
                _statementValue = savedStatement;
                // '[];' has no effect, which is what SemaRules says of it (LYR-SEM0022); the
                // missing type is the same mistake.
                if (es.Expr is ArrayLitExpr { Elements.Length: 0 } dropped) _contextless.RemoveAll(l => ReferenceEquals(l, dropped));
                break;
            }
            case ThrowStmt t:
                CheckThrown(CheckExpr(t.Value, scope), t.Span);
                break;
            case YieldStmt y:
                // Since 4.0 'yield' is legal in EVERY function (§10a): which chain it suspends
                // is a runtime fact, so outside a coroutine body the value is typed as what it
                // is — there is no context to adapt against — and the meeting with the chain is
                // checked where it happens, by panic. Inside a body the chain IS known, so the
                // static check stays: the better error, kept, and the half of LYR-SEM0038 that
                // survives the 4.0 narrowing.
                var yv = y.Value is not null ? CheckExpr(y.Value, scope, _yieldInference is null ? _currentYield : null) : null;
                if (_currentYield is null)
                    break;
                // A yield of the body: where 'close()' finds the coroutine suspended, it throws
                // 'Cancelled' — a site the exception analysis covers by the body itself.
                _result.MarkBodyYield(y);
                // A generator lambda without a coroutine context collects its yields: they give its 'Y'.
                if (_yieldInference is { } yieldsSoFar)
                {
                    yieldsSoFar.Add(yv ?? LyrType.Void);
                    break;
                }
                if (yv is null)
                {
                    if (!TypeFacts.IsVoid(_currentYield) && !_currentYield.IsError)
                        _de.Report("LYR-SEM0038", Severity.Error, y.Span,
                            $"'yield' without a value requires 'Coroutine<void>', this coroutine yields '{TypeFacts.Display(_currentYield)}'");
                }
                else CheckAssignable(y.Value!, yv, _currentYield, y.Span);
                break;
            case DeferStmt de:
            {
                var savedFloor = _deferFloor;
                _deferFloor = _loops.Count;
                try { CheckStmt(de.Body, scope); }
                finally { _deferFloor = savedFloor; }
                break;
            }
            case TryStmt tr:
                CheckBlock(tr.Body, scope);
                CheckClauses(tr.Body, tr.Catches, scope, (clause, catchScope) => CheckBlock(clause.Body, catchScope));
                break;
            case MatchStmt m: CheckMatch(m, m.Scrutinee, m.Arms, scope, asExpression: false); break;
            case BreakStmt br: CheckBreak(br, scope); break;
            case ContinueStmt co:
                if (co.Label is null && _loops.Count == 0)
                    _de.Report("LYR-SEM0147", Severity.Error, co.Span,
                        "'continue' stands outside a loop — a lambda's body is no part of the loop around the lambda");
                else if (TargetOf(co.Label) is { } continued && LeavesDefer(continued))
                    _de.Report("LYR-SEM0236", Severity.Error, co.Span,
                        "'continue' in a 'defer' body goes to a loop around the 'defer' — the body runs while its scope is being left");
                break;
            // an error statement needs no check.
        }
    }

    private void CheckBinding(BindingStmt bnd, SymbolTable scope)
    {
        // a local 'fn': bound before its lambda is checked, which calls it
        if (bnd.LocalFunction && bnd.Type is not null && bnd.Initializer is not null)
        {
            var fnType = ValueTypeAt(ResolveType(bnd.Type, scope), bnd.Type.Span);
            var self = new LocalSymbol(bnd.Name, fnType, false, bnd);
            DeclareLocal(self, bnd, scope);
            CheckAssignable(bnd.Initializer, CheckExpr(bnd.Initializer, scope, fnType), fnType, bnd.Span);
            return;
        }
        // a local constant: a value of the translation, bound like a 'let'
        if (bnd.IsConst)
        {
            DeclareLocal(new LocalSymbol(bnd.Name, CheckConstantBinding(bnd, scope, ofBlock: true), false, bnd), bnd, scope);
            return;
        }

        var declared = bnd.Type is not null ? ValueTypeAt(ResolveType(bnd.Type, scope), bnd.Type.Span) : null;
        var quiet = _de.ErrorCount;
        var initT = bnd.Initializer is not null ? CheckExpr(bnd.Initializer, scope, declared) : null;
        quiet = _de.ErrorCount - quiet;

        LyrType type;
        if (declared is not null && initT is not null) { CheckBindingAssignable(bnd.Initializer!, initT, declared, bnd.Span, bnd.Type); type = declared; }
        else if (declared is not null) type = declared;
        // 'null' and '[]' fix no type of their own (§7.1 of the specification). Without this
        // report the null type or the empty array's error element flowed SILENTLY into the
        // lowering, which died on it as an internal exception — a crash for a two-line program.
        else if (quiet == 0 && Unfixed(initT) is { } nothing)
        {
            _de.Report("LYR-SEM0010", Severity.Error, bnd.Span,
                $"binding '{bnd.Name}' needs a type — '{nothing}' fixes none on its own");
            type = LyrType.Error;
        }
        else if (initT is not null) type = initT;
        else { _de.Report("LYR-SEM0010", Severity.Error, bnd.Span, $"binding '{bnd.Name}' needs a type or an initializer"); type = LyrType.Error; }

        var local = new LocalSymbol(bnd.Name, type, bnd.IsMutable, bnd);
        DeclareLocal(local, bnd, scope);

        // 'using let': what it binds is Closeable, and the close it owes its
        // scope is checked as the defer it is — a site of this scope, the keyword its mark.
        if (bnd.Cleanup is { } cleanup && !type.IsError)
        {
            // A coroutine is Closeable — by its built-in 'close()', not through a table.
            if (type is CoroutineOf && _cancelled is not null
                || _closeable is not null && ThrownCoveredBy(type, new NamedRef(_closeable), _currentModule))
                CheckStmt(cleanup, scope);
            else
                _de.Report("LYR-SEM0143", Severity.Error, cleanup.Span,
                    $"'using' closes what it binds — '{TypeFacts.Display(type)}' is no 'Closeable'");
        }
    }

    /// <summary>A binding's name into its scope, once, and its symbol on its node.</summary>
    private void DeclareLocal(LocalSymbol local, BindingStmt bnd, SymbolTable scope)
    {
        // A name is bound once in a scope (Lyric 5; decided 2026-10-07, N1a). The table kept the first
        // binding and refused the second without a word, so the name went on meaning the first; a
        // block's own binding may still hide an outer one — another scope. A parameter counts as
        // bound in the body's own block, whose table is the parameters' child (decided the same day,
        // as C#, Java and Go have it): a 'let' of its name there hid it in silence.
        var fresh = scope.TryDeclare(local);
        // '_' binds nothing (09 §1 rule 1): 'let _ = f();' twice in a block keeps two values
        // nobody reads, and is no name bound twice
        if (bnd.Name != "_")
        {
            if (!fresh)
            {
                var prev = scope.LookupLocal(bnd.Name)?.Declaration;
                var prevAt = DeclNameSpan(prev, default);
                _de.Report(new Diagnostic("LYR-SEM0176", Severity.Error, bnd.NameSpan,
                    $"'{bnd.Name}' is bound in this scope already — give the second binding another name, or a block of its own")
                {
                    Labels = prevAt.File.IsValid ? [new LabeledSpan(prevAt, "first bound here")] : null,
                });
            }
            else if (scope.Parent?.LookupLocal(bnd.Name) is ParameterSymbol existingParam)
            {
                var paramAt = DeclNameSpan(existingParam.Declaration, default);
                _de.Report(new Diagnostic("LYR-SEM0176", Severity.Error, bnd.NameSpan,
                    $"'{bnd.Name}' is a parameter, bound in this block already — give the binding another name, or a block of its own")
                {
                    Labels = paramAt.File.IsValid ? [new LabeledSpan(paramAt, "parameter declared here")] : null,
                });
            }
        }
        _result.BindRef(bnd, local); // for definite-assignment analysis
    }

    /// <summary>
    /// The written form inside an inferred type that fixes NO type — <c>"null"</c> or <c>"[]"</c> —
    /// or <c>null</c> when the type is fixed and the binding needs no annotation.
    ///
    /// <para>ASKED OF THE TYPE, NOT OF THE WRITTEN FORM. The test used to be syntactic —
    /// "is the initializer an empty array literal" — and therefore saw only the outermost one.
    /// Six shapes got past it and died in the lowering as an internal exception:
    /// <c>[[]]</c>, <c>[[[]]]</c>, <c>(1, [])</c>, <c>[null]</c>, <c>([], [])</c> and the same at
    /// module level. The unfixed element sits at an arbitrary depth, so the depth is where it is
    /// looked for.</para>
    ///
    /// <para>A BARE <see cref="ErrorType"/> answers <c>null</c> deliberately: reached through an
    /// array it is the empty literal's marker and <c>"[]"</c> names it, but standing alone it is
    /// some other failure and this diagnostic would guess at its cause. The caller asks only when
    /// the initializer reported nothing, so an error that named itself is never spoken over.</para>
    /// </summary>
    private static string? Unfixed(LyrType? type, bool inArray = false) => type switch
    {
        NullType => "null",
        ErrorType => inArray ? "[]" : null,
        ArrayOf a => Unfixed(a.Element, true),
        Optional o => Unfixed(o.Inner, inArray),
        TupleOf t => t.Elements.Select(e => Unfixed(e, inArray)).FirstOrDefault(n => n is not null),
        _ => null,
    };

    /// <summary>The one <c>RangeExpr</c> that may stand as a value: the iterable of the
    /// <c>for-in</c> currently being checked. See <see cref="CheckRange"/>.</summary>
    private Expr? _rangeInPosition;

    /// <summary>std.core's <c>Iterable</c>, what a Lyric 5 <c>for</c> walks.</summary>
    private readonly TypeSymbol? _coreIterable;

    /// <summary>std.core's <c>Iterator</c>, which a coroutine is built in.</summary>
    private readonly TypeSymbol? _coreIterator;

    private void CheckForIn(ForInStmt fo, SymbolTable scope)
    {
        var outerRange = _rangeInPosition;
        _rangeInPosition = fo.Iterable;
        var iterType = CheckExpr(fo.Iterable, scope);
        _rangeInPosition = outerRange;
        // A head takes the plain mark (07 §2 rule 6): 'try?', 'try!' and the catching form would
        // take the head's value, and the pulls at every pass would stand outside them. Refused, the
        // loop walks nothing.
        if (RefusedHead(fo) is { } refused)
        {
            _de.Report("LYR-SEM0163", Severity.Error, refused.KeywordSpan,
                "a loop's head takes the plain 'try' mark — it covers the source and every 'next()'; "
                + "to catch what they throw, put the loop in a 'try { … }' block");
            iterType = LyrType.Error;
        }
        // 'comptime for': over an array a site computes, its body unrolled per element —
        // a name for the element, which each round binds to a value of its own
        if (fo.Comptime && !iterType.IsError)
        {
            if (fo.Pattern is not null)
                _de.Report("LYR-SEM0100", Severity.Error, fo.Iterable.Span,
                    "a 'comptime for' binds the element to a name — take it apart in the body");
            else if (iterType is not (ArrayOf or InlineArrayOf))
                _de.Report("LYR-SEM0100", Severity.Error, fo.Iterable.Span,
                    $"a 'comptime for' walks an array its site computes — this one is '{TypeFacts.Display(iterType)}'");
        }
        // 'comptime for (p in m.parameters)': the body once per parameter of the member's function
        if (fo.Comptime && fo.Pattern is null && fo.Iterable is ComptimeExpr { Inner: MemberExpr { Member: "parameters", Target: IdentifierExpr overParams } }
            && RoundVariable(overParams, scope) is { } overMember && iterType is ArrayOf paramArray)
        {
            CheckParameterLoop(fo, overMember, paramArray.Element, scope);
            return;
        }
        // 'comptime for (p in v.payload)': the body once per field of the variant's payload
        if (fo.Comptime && fo.Pattern is null && fo.Iterable is ComptimeExpr { Inner: MemberExpr { Member: "payload", Target: IdentifierExpr over } }
            && RoundVariable(over, scope) is { } overVariant && iterType is ArrayOf payloadArray)
        {
            CheckPayloadLoop(fo, overVariant, payloadArray.Element, scope);
            return;
        }
        // 'comptime for (f in fields<T>())': the body once per field
        if (fo.Comptime && fo.Pattern is null && fo.Iterable is ComptimeExpr walkedMeta && _result.IsMetaSite(walkedMeta)
            && walkedMeta.Inner is CallExpr metaCall && iterType is ArrayOf metaArray)
        {
            CheckMetaLoop(fo, metaCall, metaArray.Element, scope);
            return;
        }
        // A string is no sequence of one kind: its characters and its lines are each a walk of
        // their own. Refused here, where the loop is written, with the walk most loops mean.
        // A 'comptime for' walks an array alone, and said so above.
        if (!fo.Comptime && iterType is PrimitiveType { Kind: PrimitiveKind.String })
        {
            var at = fo.Iterable.Span;
            var simple = fo.Iterable is IdentifierExpr or MemberExpr or CallExpr or StringLiteralExpr;
            _de.Report(new Diagnostic("LYR-SEM0232", Severity.Error, at,
                "a 'string' is not iterable — '.chars()' gives its characters, '.lines()' its lines",
                simple ? [DiagnosticNote.Suggest("walk its characters", new Replacement(new Span(at.File, at.End, at.End), ".chars()", Applicability.Safe))] : []));
            iterType = LyrType.Error;
        }
        // Anything but a range literal — the counted loop — and the shapes the compiler walks
        // itself goes through the protocol.
        var protocol = !(fo.Iterable is RangeExpr && iterType is RangeOf)
                       && iterType is not (ArrayOf or SliceOf or InlineArrayOf or ErrorType)
                       && iterType is not PrimitiveType { Kind: PrimitiveKind.String };
        // An array, a view, an inline array: the index loop, no iterator.
        var indexed = iterType is ArrayOf or SliceOf or InlineArrayOf;
        if (indexed) _result.MarkIndexed(fo);
        var elem = protocol ? CheckForInProtocol(fo, iterType, scope) : iterType switch
        {
            ArrayOf a => a.Element,
            SliceOf s => s.Element,
            InlineArrayOf ia => ia.Element,
            RangeOf r => r.Element,
            _ => LyrType.Error,
        };

        if (protocol && !elem.IsError) NoteWalk(fo, iterType);

        var loopScope = new SymbolTable(scope);
        var loopVar = new LocalSymbol(fo.Variable, elem, false, fo);
        loopScope.TryDeclare(loopVar);
        _result.BindRef(fo, loopVar); // for definite-assignment analysis

        // 'for ((k, v) in …)': the element still has its (hidden) slot; the pattern binds the
        // names from it. It has to hold for every element — a test has no failure path here.
        if (fo.Pattern is { } pattern) BindIrrefutable(pattern, loopVar.Type, loopScope, "a for-loop head");

        CheckBlock(fo.Body, loopScope);
    }

    /// <summary>A loop head's <c>try?</c>, <c>try!</c> or catching form (07 §2 rule 6), which only
    /// the plain mark may be.</summary>
    internal static TryExpr? RefusedHead(ForInStmt fo) =>
        fo.Iterable is TryExpr head && (head.Kind != TryKind.Propagate || head.Catches.Length > 0) ? head : null;

    /// <summary>
    /// A second loop over one iterator binding (07 §2 rule 4). Where the
    /// binding's <c>iter()</c> gives the iterator itself and that may be an object several bindings
    /// reach — a class, or an open type a class may answer —, a loop after an earlier one over the
    /// same binding goes on where that one stopped, often at the end, and runs no pass without a
    /// word. Warned where the earlier loop stands before it in the same block or an enclosing one,
    /// no assignment to the binding between: a loop in a branch may not have run. A struct is
    /// walked as a copy per loop and warns not; an <c>Iterable</c> that makes a new iterator neither.
    /// </summary>
    private void NoteWalk(ForInStmt fo, LyrType iterType)
    {
        var walked = fo.Iterable is TryExpr { Value: var marked } ? marked : fo.Iterable;
        if (walked is not IdentifierExpr id || _result.RefOf(id) is not Symbol binding
            || binding is not (LocalSymbol or ParameterSymbol)) return;
        if (_result.ForInOf(fo) is not { } walk || !LyrType.Equal(walk.Cursor.Type, iterType) || !MayBeShared(iterType)) return;
        foreach (var frame in _walked)
        {
            if (!frame.TryGetValue(binding, out var earlier)) continue;
            _de.Report("LYR-SEM0162", Severity.Warning, fo.Iterable.Span,
                $"'{id.Name}' was walked by a loop before — an iterator is not reset, and this loop goes on "
                + "where that one stopped",
                new DiagnosticNote(earlier, "the loop that walked it; take a fresh iterator for each loop, or walk it once"));
            return;
        }
        if (_walked.Count > 0) _walked[^1][binding] = fo.Iterable.Span;
    }

    /// <summary>Whether a value of the type may be an object several bindings reach: a class or an
    /// interface value, a coroutine, or an open type a class may answer — no struct, enum or scalar.</summary>
    private static bool MayBeShared(LyrType type) =>
        type is TypeParamType or AssocOf or CoroutineOf
        || TypeFacts.KindOf(type) is TypeSymbolKind.Class or TypeSymbolKind.Interface;

    /// <summary>
    /// <c>for (x in e)</c> over Lyric 5's protocol: the two calls the loop makes, written
    /// and checked as a program's — <c>e.iter()</c> once, then <c>next()</c> on a hidden variable
    /// that holds the iterator, until it answers <c>null</c>. The element is what <c>next</c>
    /// answers. Recorded for the lowering, which lowers them as the calls they are: an own member,
    /// a block's, a blanket block's, through a constraint — no second way.
    /// </summary>
    private LyrType CheckForInProtocol(ForInStmt fo, LyrType iterType, SymbolTable scope)
    {
        var span = fo.Iterable.Span;
        if (!Satisfies(iterType, _coreIterable!, new NamedRef(_coreIterable!)))
            return Report(span, "LYR-SEM0007",
                $"'{TypeFacts.Display(iterType)}' is not iterable — 'for' walks an Iterable, and every Iterator is one");
        var iterMember = new MemberExpr(fo.Iterable, "iter", IsOptional: false, span) { MemberSpan = default };
        _typedReceiver.Add(iterMember);
        var iterCall = new CallExpr(iterMember, [], span);
        var cursorType = CheckExpr(iterCall, scope);
        if (cursorType.IsError) return LyrType.Error;
        var cursor = new LocalSymbol("$iterator", cursorType, true, fo);
        var cursorScope = new SymbolTable(scope);
        cursorScope.TryDeclare(cursor);
        var nextMember = new MemberExpr(new IdentifierExpr("$iterator", span), "next", IsOptional: false, span) { MemberSpan = default };
        var nextCall = new CallExpr(nextMember, [], span);
        var produced = CheckExpr(nextCall, cursorScope);
        if (produced.IsError) return LyrType.Error;
        // A Closeable iterator is closed on every way out but a panic, as a
        // 'using' binding closes what it binds — asked of the type the checked code knows.
        DeferStmt? close = null;
        var closeIfCloseable = false;
        if (cursorType is CoroutineOf && _cancelled is not null
            || _closeable is not null && ThrownCoveredBy(cursorType, new NamedRef(_closeable), _currentModule))
        {
            var closeCall = new CallExpr(new MemberExpr(new IdentifierExpr("$iterator", span), "close", IsOptional: false, span) { MemberSpan = default }, [], span);
            CheckExpr(closeCall, cursorScope);
            close = new DeferStmt(new ExprStmt(closeCall, span), span);
        }
        // The iterator's type names a type parameter: whether it is Closeable is known only where
        // the loop is lowered for a concrete type, and there the INSTANCE closes.
        // The call is built here, bound to Closeable's member — the lowering resolves it
        // on the concrete type, or drops it where that type is no Closeable. It throws what the
        // loop's next() throws, the iterator's Error: the rule at the declaration (LYR-SEM0174)
        // holds every Closeable iterator's close() to that, so one clause covers both calls.
        else if (_closeable is not null && MentionsTypeParam(cursorType)
                 && _closeable.Members.LookupLocal("close") is FunctionSymbol promisedClose)
        {
            var at = new IdentifierExpr("$iterator", span);
            _result.BindRef(at, cursor);
            _result.SetType(at, cursorType);
            var member = new MemberExpr(at, "close", IsOptional: false, span) { MemberSpan = default };
            _typedReceiver.Add(member);
            _operatorTarget[member] = (FnTypeOf(promisedClose), promisedClose);
            _result.BindRef(member, promisedClose);
            _result.SetType(member, FnTypeOf(promisedClose));
            var closeCall = new CallExpr(member, [], span);
            _result.SetType(closeCall, LyrType.Void);
            var thrownByNext = _result.CallThrows(nextCall);
            if (thrownByNext.Length > 0) _result.RecordCallThrows(closeCall, thrownByNext);
            close = new DeferStmt(new ExprStmt(closeCall, span), span);
            closeIfCloseable = true;
        }
        _result.RecordForIn(fo, iterCall, nextCall, cursor, close, closeIfCloseable);
        return produced is Optional item ? item.Inner : produced;
    }

    /// <summary>Binds a pattern that is not allowed to fail — a for-loop head or a lambda
    /// parameter. A refutable pattern is LYR-SEM0098 with the way out named.</summary>
    private void BindIrrefutable(Pattern pattern, LyrType type, SymbolTable scope, string where)
    {
        if (!type.IsError && !IsIrrefutable(pattern, type))
            _de.Report("LYR-SEM0098", Severity.Error, pattern.Span,
                $"this pattern can fail on a '{TypeFacts.Display(type)}', and {where} has no path for a miss — bind a name and use 'let … else' in the body");
        BindPattern(pattern, type, scope);
    }

    private void CheckCondition(Expr cond, SymbolTable scope)
    {
        if (_marker is not null) NoteMarkerPosition(cond, LyrType.Bool); // a query's note only: the condition is checked as before
        var t = CheckExpr(cond, scope);
        if (!TypeFacts.IsBool(t) && !t.IsError)
            _de.Report("LYR-SEM0004", Severity.Error, cond.Span, $"condition must be 'bool', got '{TypeFacts.Display(t)}'");
    }

    // if with nullable narrowing: 'if (x != null)' narrows x to T in the then branch, and
    // 'if (x == null) { return; }' narrows x afterwards through the early exit.
    private void CheckIf(IfStmt f, SymbolTable scope)
    {
        // 'comptime if' chooses by a bool computed while compiling
        if (f.Comptime && f.Condition is LetCondExpr refused)
            _de.Report("LYR-SEM0100", Severity.Error, refused.Span,
                "a 'comptime if' chooses by a bool computed while compiling — a 'let' condition binds a value of the run");
        if (f.Condition is LetCondExpr letCond) { CheckIfLet(f, letCond, scope); return; }

        CheckCondition(f.Condition, scope);
        // a 'comptime if' the round decides: the chosen branch alone — the other may name
        // what this field's type has not ('clone' of a '@Shared' field)
        if (f.Comptime && f.Condition is ComptimeExpr decidedSite && RoundConstant(decidedSite.Inner, scope) is bool chosenBranch)
        {
            _result.SetDecidedIf(f, chosenBranch);
            if (chosenBranch) CheckBlock(f.Then, scope);
            else if (f.Else is not null) CheckStmt(f.Else, scope);
            return;
        }
        var (thenFacts, elseFacts) = NarrowingFacts(f.Condition);

        var before = new Dictionary<Symbol, LyrType>(_narrowed, ReferenceEqualityComparer.Instance);
        var perInstance = f.Comptime && f.Condition is ComptimeExpr chosenBy && _result.IsMetaSite(chosenBy) ? 1 : 0;
        _underInstanceChoice += perInstance;

        Apply(thenFacts);
        var assumed = f.Comptime && AssumeConformance(f.Condition, scope);
        try { CheckBlock(f.Then, scope); }
        finally { Forget(assumed); }
        var afterThen = _narrowed;

        // The else branch starts from the state BEFORE the if, not from what the then branch left:
        // the two are exclusive, and inheriting the then branch's endings would report an error in
        // the else branch about a narrowing only the OTHER branch destroyed.
        var afterElse = before;
        if (f.Else is not null)
        {
            _narrowed = new Dictionary<Symbol, LyrType>(before, ReferenceEqualityComparer.Instance);
            Apply(elseFacts);
            CheckStmt(f.Else, scope);
            afterElse = _narrowed;
        }
        _underInstanceChoice -= perInstance;

        // 'AlwaysExits' rather than 'AlwaysReturns': for narrowing what counts is whether the code
        // after the 'if' is reached at all, and 'continue' leaves the block just as 'return' does.
        var thenExits = Flow.AlwaysExits(f.Then, _result);
        var elseExits = f.Else is not null && Flow.AlwaysExits(f.Else, _result);

        // A narrowing survives the if when every branch that can REACH the code after it still
        // holds the narrowing there. A branch that always exits never reaches it and has no say.
        _narrowed = new Dictionary<Symbol, LyrType>(ReferenceEqualityComparer.Instance);
        foreach (var (symbol, type) in before)
            if ((thenExits || afterThen.ContainsKey(symbol))
                && (elseExits || afterElse.ContainsKey(symbol)))
                _narrowed[symbol] = type;

        if (thenExits) Apply(elseFacts);
        else if (elseExits) Apply(thenFacts);
    }

    /// <summary>
    /// <c>while (x != null) { … }</c> — inside the body x is no longer a <c>?T</c>.
    ///
    /// <para>Sound although a loop may change its variable: the condition is re-checked before EVERY
    /// iteration and therefore holds at the start of the body, and an assignment in the body drops
    /// the narrowing from that point on (see <c>CheckAssign</c>).</para>
    ///
    /// <para><c>do-while</c> deliberately does NOT get this: there the body runs before the first
    /// check, so the condition says nothing at the start of the body.</para>
    /// </summary>
    private void CheckWhile(WhileStmt w, SymbolTable scope)
    {
        if (w.Condition is LetCondExpr letCond)
        {
            // 'while (let x = it.next())': the pattern is tried before EVERY iteration, and the
            // body sees its names — the loop form of the iterator protocol (§7.2).
            CheckBlock(w.Body, BindLetCondition(letCond, scope, "'while let'"));
            return;
        }

        CheckCondition(w.Condition, scope);

        var (thenFacts, _) = NarrowingFacts(w.Condition);
        var snapshot = new Dictionary<Symbol, LyrType>(_narrowed, ReferenceEqualityComparer.Instance);

        Apply(thenFacts);
        CheckBlock(w.Body, scope);
        EndScope(snapshot);
    }

    private void InLoop(LoopContext loop, Action check)
    {
        _loops.Add(loop);
        try { check(); }
        finally { _loops.RemoveAt(_loops.Count - 1); }
    }

    /// <summary>Whether a jump to <paramref name="loop"/> leaves the <c>defer</c> body being checked.</summary>
    private bool LeavesDefer(LoopContext loop) => _deferFloor >= 0 && _loops.IndexOf(loop) < _deferFloor;

    /// <summary>The loop a jump leaves: the one its label names, or the innermost.</summary>
    private LoopContext? TargetOf(string? label)
    {
        for (var i = _loops.Count - 1; i >= 0; i--)
            if (label is null || _loops[i].Label == label) return _loops[i];
        return null;
    }

    /// <summary>
    /// <c>loop { … }</c>: its type is what its breaks give — their values unified, or the
    /// type its position expects, each checked against it; <c>void</c> when they give none;
    /// <c>never</c> when no break leaves it. Some giving a value and some none is
    /// <c>LYR-SEM0149</c>.
    /// </summary>
    private LyrType CheckLoop(LoopExpr loop, SymbolTable scope, LyrType? expected)
    {
        var wanted = expected is null || expected.IsError || expected is NeverType || TypeFacts.IsVoid(expected) ? null : expected;
        var context = new LoopContext(givesValue: true, loop.Label, wanted);
        InLoop(context, () => CheckBlock(loop.Body, scope));
        if (context.Values.Count == 0) return context.Plain.Count == 0 ? LyrType.Never : LyrType.Void;
        foreach (var plain in context.Plain)
            _de.Report("LYR-SEM0149", Severity.Error, plain,
                "this 'break' gives no value, and the loop's other breaks give one — a 'loop' gives a value through every 'break' or through none");
        return wanted ?? UnifyArms(context.Values, loop.Span, "the values of this loop's breaks");
    }

    /// <summary>
    /// <c>break</c>: it leaves the loop its label names, or the innermost — of its
    /// own function, a lambda's body being one (<c>LYR-SEM0147</c>). A value leaves only a
    /// <c>loop</c> (<c>LYR-SEM0148</c>), checked against what the loop's position expects.
    /// </summary>
    private void CheckBreak(BreakStmt br, SymbolTable scope)
    {
        // 'break outr;' where no loop is labeled so and nothing is named so: the parser took the name
        // for a value, and the mistake is the label's.
        if (br.Value is IdentifierExpr { Name: var name } lost && scope.Lookup(name) is null && ImplicitMember(lost, name) is null)
        {
            _de.Report("LYR-SEM0101", Severity.Error, lost.Span,
                $"no enclosing loop is labeled '{name}', and no value is named so");
            return;
        }
        var target = TargetOf(br.Label);
        if (target is null)
        {
            // A label no loop around carries is SemaRules' to report (LYR-SEM0101).
            if (br.Label is null)
                _de.Report("LYR-SEM0147", Severity.Error, br.Span,
                    "'break' stands outside a loop — a lambda's body is no part of the loop around the lambda");
            if (br.Value is not null) CheckExpr(br.Value, scope);
            return;
        }
        if (LeavesDefer(target))
        {
            _de.Report("LYR-SEM0236", Severity.Error, br.Span,
                "'break' in a 'defer' body leaves a loop around the 'defer' — the body runs while its scope is being left");
            if (br.Value is not null) CheckExpr(br.Value, scope);
            return;
        }
        if (br.Value is null) { target.Plain.Add(br.Span); return; }
        if (!target.GivesValue)
        {
            CheckExpr(br.Value, scope);
            _de.Report("LYR-SEM0148", Severity.Error, br.Value.Span,
                "'break' gives a value only to a 'loop' — a 'while' or a 'for' may end without one");
            return;
        }
        var value = CheckExpr(br.Value, scope, target.Expected);
        if (target.Expected is { } wantedType) CheckAssignable(br.Value, value, wantedType, br.Value.Span);
        target.Values.Add(value);
    }

    private void Apply(Dictionary<Symbol, LyrType> facts)
    {
        foreach (var (sym, type) in facts) _narrowed[sym] = type;
    }

    // --- binding conditions and pattern bindings: if-let, while-let, let-else (§7.1, §7.4) ---

    /// <summary>
    /// <c>if (let Pattern = e) { … } else { … }</c>. The pattern's names live in the then
    /// branch only; the else branch sees the scope as it was. Nothing narrows: the binding IS
    /// the proof, and a fresh local of the narrowed type is what the branch gets (§7.4).
    /// </summary>
    private void CheckIfLet(IfStmt f, LetCondExpr letCond, SymbolTable scope)
    {
        var thenScope = BindLetCondition(letCond, scope, "'if let'");
        var snapshot = new Dictionary<Symbol, LyrType>(_narrowed, ReferenceEqualityComparer.Instance);
        CheckBlock(f.Then, thenScope);
        _narrowed = snapshot;
        if (f.Else is not null) CheckStmt(f.Else, scope);
    }

    /// <summary>Checks the initializer, binds the pattern into a scope of its own — the one the
    /// branch or body is checked in — and warns when the pattern cannot fail, because then the
    /// form promises a test it never performs.</summary>
    private SymbolTable BindLetCondition(LetCondExpr letCond, SymbolTable scope, string form)
    {
        var type = CheckExpr(letCond.Initializer, scope);
        _result.SetType(letCond, LyrType.Bool);
        var inner = new SymbolTable(scope);
        BindPattern(letCond.Pattern, type, inner);
        if (!type.IsError && IsIrrefutable(letCond.Pattern, type))
            _de.Report("LYR-SEM0104", Severity.Warning, letCond.Pattern.Span,
                $"this pattern matches every '{TypeFacts.Display(type)}' — the {form} never fails");
        return inner;
    }

    /// <summary>
    /// <c>let Pattern = e;</c> and <c>let Pattern = e else { … };</c>. The names are bound into
    /// the surrounding block; the else block is checked BEFORE them, because it runs when they
    /// do not exist, and it has to leave — the same rule the early exit of §7.4 follows, and
    /// what lets §7.7 count every name as assigned afterwards.
    /// </summary>
    private void CheckLetPattern(LetPatternStmt stmt, SymbolTable scope)
    {
        var declared = stmt.Type is null ? null : ResolveType(stmt.Type, scope);
        var actual = CheckExpr(stmt.Initializer, scope, declared);
        if (declared is not null) CheckBindingAssignable(stmt.Initializer, actual, declared, stmt.Span, stmt.Type);
        var source = declared ?? actual;

        if (stmt.Else is { } els)
        {
            CheckBlock(els, scope);
            if (!Flow.AlwaysExits(els, _result))
                _de.Report("LYR-SEM0098", Severity.Error, els.Span,
                    "the 'else' of a 'let … else' must leave on every path — return, throw, break, continue or panic — because the names are not bound when it runs");
        }

        if (source.IsError) { BindPoison(stmt.Pattern, scope); return; }

        var refutable = !IsIrrefutable(stmt.Pattern, source);
        if (refutable && stmt.Else is null)
            _de.Report("LYR-SEM0098", Severity.Error, stmt.Pattern.Span,
                $"this pattern can fail on a '{TypeFacts.Display(source)}' — add 'else {{ … }}' that leaves, or use 'match'");
        else if (!refutable && stmt.Else is not null)
            _de.Report("LYR-SEM0104", Severity.Warning, stmt.Else.Span,
                $"this pattern matches every '{TypeFacts.Display(source)}' — the 'else' never runs");

        BindPattern(stmt.Pattern, source, scope, stmt.IsMutable);
    }

    /// <summary>
    /// What a condition proves about nullable variables, separately for the true and the false
    /// outcome.
    ///
    /// <para>Composite conditions count: for <c>a &amp;&amp; b</c> the then branch gets what BOTH
    /// sides prove, because the branch runs only when both are true. For the else branch nothing
    /// holds: it is reached as soon as ONE side is false, and which one is unknown. For <c>||</c> it
    /// is exactly the other way round.</para>
    ///
    /// <para>That asymmetry is why the two directions are collected separately rather than as one
    /// fact with a sign.</para>
    /// </summary>
    private (Dictionary<Symbol, LyrType> then, Dictionary<Symbol, LyrType> els) NarrowingFacts(Expr cond)
    {
        // '!c' proves what 'c' refutes and refutes what it proves: the two sets
        // change places. So 'if (!(s is Circle)) { return; }' guards — a type test had no guard
        // form but an empty branch — and De Morgan needs no line of its own: a negated '&&'
        // refutes both sides where it is false, by the rule for '&&' below.
        if (cond is UnaryExpr { Operator: UnaryOp.Not } negation)
        {
            var (whenTrue, whenFalse) = NarrowingFacts(negation.Operand);
            return (whenFalse, whenTrue);
        }

        var then = new Dictionary<Symbol, LyrType>(ReferenceEqualityComparer.Instance);
        var els = new Dictionary<Symbol, LyrType>(ReferenceEqualityComparer.Instance);

        if (cond is BinaryExpr { Operator: BinaryOp.LogicalAnd or BinaryOp.LogicalOr } logical)
        {
            var (leftThen, leftElse) = NarrowingFacts(logical.Left);
            var (rightThen, rightElse) = NarrowingFacts(logical.Right);

            if (logical.Operator == BinaryOp.LogicalAnd)
            {
                foreach (var (sym, type) in leftThen) then[sym] = type;
                foreach (var (sym, type) in rightThen) then[sym] = type;
            }
            else
            {
                foreach (var (sym, type) in leftElse) els[sym] = type;
                foreach (var (sym, type) in rightElse) els[sym] = type;
            }

            return (then, els);
        }

        // A test narrows by ONE level, from the type the name has where the test stands:
        // a '??int' proven present is a '?int', and a second test on
        // it reaches the 'int'. Reading the declared type instead narrowed every test to the same
        // level, which was the whole story while optionals did not nest.
        if (cond is BinaryExpr { Operator: BinaryOp.Ne or BinaryOp.Eq } b
            && NullCompared(b) is { } id
            && _result.RefOf(id) is { } sym2 && Narrowable(sym2)
            && (_result.TypeOf(id) is Optional tested ? tested : DeclaredType(sym2) as Optional) is { } opt)
        {
            (b.Operator == BinaryOp.Ne ? then : els)[sym2] = opt.Inner;
        }

        // 'x is Circle': in the branch the test guards, 'x' is a 'Circle' — the smart
        // cast, the same mechanism as the null test. Nothing is known in the other branch.
        if (cond is TypeTestExpr { Operand: IdentifierExpr tid } test
            && _result.RefOf(tid) is { } tsym && Narrowable(tsym) && _typeTests.TryGetValue(test, out var tested2))
            then[tsym] = tested2;

        return (then, els);
    }

    /// <summary>
    /// Whether a test may narrow the name (03 §3.2): not a module-level <c>var</c> and not a place
    /// parameter. What they hold may be written by a call — a place also through another name —
    /// while the test holds, and a narrowing promises every read in its region. <c>if (let v =
    /// x)</c> reads one once. A module-level <c>let</c> narrows: nothing writes it.
    /// </summary>
    private static bool Narrowable(Symbol symbol) =>
        (symbol is ImportBindingSymbol import ? import.Target : symbol)
            is not (ParameterSymbol { IsPlace: true } or GlobalSymbol { Declaration: GlobalBindingDecl { Binding.IsMutable: true } });

    /// <summary><c>&amp;x</c> at a place parameter (03 §2.3a): the place <c>x</c>, of its own type.
    /// Whether it is a place the call may write is the rule of a write, checked with the others in
    /// the walk after this one (SemaRules); that the type is the parameter's exactly, the call's.</summary>
    private LyrType CheckPlaceArgument(UnaryExpr mark, SymbolTable scope)
    {
        var type = CheckExpr(mark.Operand, scope);
        _result.SetType(mark, type);
        return type;
    }

    private static IdentifierExpr? NullCompared(BinaryExpr b) => b switch
    {
        { Left: IdentifierExpr l, Right: NullLiteralExpr } => l,
        { Left: NullLiteralExpr, Right: IdentifierExpr r } => r,
        _ => null
    };

}
