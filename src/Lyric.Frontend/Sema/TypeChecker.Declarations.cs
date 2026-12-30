using System.Numerics;
using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
    private void CheckMethods(string typeName, Decl[] members, ModuleSymbol module)
    {
        if (module.Members.LookupLocal(typeName) is not TypeSymbol ts) return;
        var isInterface = ts.Kind == TypeSymbolKind.Interface;
        // 'this' in an interface's body is the conformer, 'Self': a default is generic over
        // it and monomorphized per conformer — through a value of the interface, the
        // interface is the conformer.
        var thisType = isInterface && ts.SelfParam is { } selfParam ? new TypeParamType(selfParam) : SelfType(ts);
        // 'never' as a parameter's default stands where
        // the bound is 'Error': 'MapIter<I, U>' is 'MapIter<I, U, never>'.
        foreach (var generic in ts.Generics)
            if (generic.Declaration is GenericParam { Default: { } fallback }
                && ResolveType(fallback, DeclarationScope(ts)) is NeverType)
                CheckNeverArgument(generic, fallback.Span);
        foreach (var m in members)
        {
            // Member attributes (2.1): the list parses on struct/class members; only the
            // row-less '@Deprecated' passes (the Member target above). Interface members carry
            // one since 2.15, under the same restriction and through this same path.
            var memberAttributes = m switch
            {
                FunctionDecl mf => mf.Attributes,
                StaticBindingDecl msb => msb.Attributes,
                FieldDecl mfd => mfd.Attributes,
                _ => [],
            };
            CheckAttributes(memberAttributes, m switch
                {
                    FunctionDecl => AttributeSite.Method,
                    StaticBindingDecl => AttributeSite.StaticLet,
                    _ => AttributeSite.Field,
                },
                targetIsGeneric: ts.Generics.Length > 0, ts.Members, "a member", m as FunctionDecl);

            // Typed and checked with the module's bindings (ComputeGlobals).
            if (m is StaticBindingDecl) continue;
            if (m is ComptimeAssertDecl asserted)
            {
                CheckComptimeAssert(asserted.Assert, ts.Members);
                continue;
            }

            // A field default is an EXPRESSION and has to be checked like any other. Without this
            // visit its type never reaches the side table, the lowering reads an ErrorType at the
            // construction site (LowerObjectInit) and fails with "ir: type not lowerable: <error>".
            //
            // It only shows when an initializer OMITS the field: 'K { v = 9 }' never evaluates the
            // default, 'K { }' does.
            //
            // The field's type is the context: a literal adapts to it and '.Red' reads the enum
            // from it, as at every other coercion site.
            //
            // With the type's PARAMETERS in scope: 'items: List<T> =
            // List<T>.new()'. The parameters alone — the type's members are no part of a
            // default's scope: it has no 'this' and names a static through the type.
            if (m is FieldDecl field)
            {
                var defaults = module.Members;
                if (ts.Generics.Length > 0)
                {
                    defaults = new SymbolTable(module.Members);
                    foreach (var parameter in ts.Generics) defaults.TryDeclare(parameter);
                }
                var fieldType = ResolveType(field.Type, defaults);
                // A constraint written for a field's value is said here, once; its reads take it as no type (FieldType).
                if (ValueTypeAt(fieldType, field.Type.Span).IsError) fieldType = LyrType.Error;
                if (field.Default is not null)
                    CheckAssignable(field.Default, CheckExpr(field.Default, defaults, fieldType),
                        fieldType, field.Default.Span);
                continue;
            }

            if (m is not FunctionDecl fn) continue;
            if (!isInterface) RequireBody(fn, module);

            // A GENERIC interface member gets no table slot — a slot holds one function and this is
            // one per instantiation. Abstract, every conformer writes it and a constraint reaches it
            // by monomorphization, the interface no value type; as a default it is complete
            // in itself and may not be overridden (below).

            CheckMemberModifiers(fn);

            // A static member has no receiver, so 'this' is not bound there; CheckExpr reports it as
            // LYR-SEM0008.
            var savedIface = _metaIface;
            _metaIface = isInterface ? ts : null;
            CheckFunction(fn, ts.Members, fn.IsStatic ? null : thisType);
            _metaIface = savedIface;
        }
    }

    /// <summary>
    /// <c>static mut fn</c> is an error: <c>mut</c> speaks about the receiver, and a static member
    /// has none.
    ///
    /// <para><c>mut</c> on a class method stays allowed. It enforces nothing there — a reference is
    /// mutable through every binding anyway — but it is a readability convention, and interfaces
    /// declare <c>mut fn</c> that implementing classes have to satisfy.</para>
    /// </summary>
    private void CheckMemberModifiers(FunctionDecl fn)
    {
        if (fn.IsStatic && fn.IsMut)
            _de.Report("LYR-SEM0054", Severity.Error, fn.Span,
                $"'{fn.Name}' is static and cannot be 'mut' — a static member has no receiver");
    }

    /// <summary>A <c>static let</c> constant. Its initializer is checked in the scope it stands in —
    /// the type's, a block's — but without <c>this</c>: there is no instance it could refer to.</summary>
    /// <param name="perInstance">The constant of a generic type or of a generic block: one per
    /// instance, folded where it is read — so its
    /// initializer is a constant, <see cref="CheckConstantInitializer"/>.</param>
    private void CheckStaticBinding(StaticBindingDecl sb, SymbolTable scope, bool perInstance = false)
    {
        if (sb.Binding.IsConst)
        {
            if (scope.LookupLocal(sb.Binding.Name) is GlobalSymbol constant) TypeOfConstant(constant, sb.Binding.NameSpan);
            return;
        }

        var outerThis = _currentThis;
        _currentThis = null;

        var declared = sb.Binding.Type is { } t ? ResolveType(t, scope) : null;

        // As with a module 'let': inside an initializer a global that has not been computed yet is an
        // error, not an unknown type.
        _inGlobalInitializer = true;
        var quiet = _de.ErrorCount;
        var init = sb.Binding.Initializer is { } e ? CheckExpr(e, scope, declared) : null;
        quiet = _de.ErrorCount - quiet;
        _inGlobalInitializer = false;

        if (declared is null && init is null)
            _de.Report("LYR-SEM0010", Severity.Error, sb.Span,
                $"'{sb.Binding.Name}' needs a type or an initializer");
        // The same rule as a local binding (§7.1): 'null' and '[]' fix no type on their own.
        else if (declared is null && quiet == 0 && Unfixed(init) is { } nothing)
        {
            _de.Report("LYR-SEM0010", Severity.Error, sb.Span,
                $"'{sb.Binding.Name}' needs a type — '{nothing}' fixes none on its own");
            init = LyrType.Error;
        }
        else if (declared is not null && init is not null)
            CheckAssignable(sb.Binding.Initializer!, init, declared, sb.Span);

        if (scope.LookupLocal(sb.Binding.Name) is GlobalSymbol gs)
        {
            _globals[gs] = declared ?? init ?? LyrType.Error;
            _result.BindGlobal(gs, _globals[gs]);   // for the lowering
            if (perInstance && sb.Binding.Initializer is { } folded && quiet == 0) CheckConstantInitializer(gs, sb, folded);
        }

        _currentThis = outerThis;
    }

    /// <summary>The constants of generic types and blocks, with their initializers: what a read
    /// folds, and what <see cref="NamesItself"/> follows.</summary>
    private readonly Dictionary<GlobalSymbol, Expr> _foldedConstants = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The initializer of a constant that is one per instance. It is
    /// folded where the constant is read — nothing runs for it before the entry, and no order
    /// among the instances of a program is asked, which only a compilation that has found them
    /// all could give. So it is a CONSTANT: a literal, <c>null</c>, an empty literal, another
    /// constant (<c>T.zero</c> under a constraint too), a unit variant, a struct initializer of
    /// these. What would run is refused with what it is and the way out (<c>LYR-SEM0169</c>).
    /// Richer initializers come with <c>comptime</c>.
    /// </summary>
    private void CheckConstantInitializer(GlobalSymbol constant, StaticBindingDecl sb, Expr initializer)
    {
        _foldedConstants[constant] = initializer;
        if (NotConstant(initializer) is { } found)
        {
            _de.Report("LYR-SEM0169", Severity.Error, found.At,
                $"'{sb.Binding.Name}' is a constant of a generic type — one per instance, folded where it is read, so its "
                + $"value is a constant: a literal, 'null', an empty literal, another constant, a struct of these — and "
                + $"this is {found.What}; write a 'static fn {sb.Binding.Name}()' for a value that is computed");
            return;
        }
        if (NamesItself(constant, initializer, new HashSet<GlobalSymbol>(ReferenceEqualityComparer.Instance)))
            _de.Report("LYR-SEM0169", Severity.Error, initializer.Span,
                $"'{sb.Binding.Name}' is a constant of a generic type, folded where it is read — and its value names "
                + $"'{sb.Binding.Name}' itself, directly or through another constant");
    }

    /// <summary>Why an expression is no constant initializer (<see cref="CheckConstantInitializer"/>),
    /// and where; <c>null</c> for one that is.</summary>
    private (string What, Span At)? NotConstant(Expr e)
    {
        switch (e)
        {
            case IntLiteralExpr or FloatLiteralExpr or BoolLiteralExpr or CharLiteralExpr or StringLiteralExpr or NullLiteralExpr:
            case UnaryExpr { Operator: UnaryOp.Neg, Operand: IntLiteralExpr or FloatLiteralExpr }:
            case ArrayLitExpr { Elements.Length: 0 }:
                return null;
            case ArrayLitExpr:
                return ("an array with elements", e.Span);
            case IdentifierExpr or MemberExpr or ImplicitMemberExpr or TypePathExpr:
                return _result.RefOf(e) switch
                {
                    GlobalSymbol { Declaration: StaticBindingDecl } => null,
                    EnumVariantSymbol { Declaration: EnumVariant { TupleFields: null, StructFields: null } } => null,
                    GlobalSymbol module => ($"the module's binding '{module.Name}', which is filled when the program starts", e.Span),
                    _ => ("a value that is read when the program runs", e.Span),
                };
            case StructInitExpr init:
            {
                var built = _result.TypeOf(init);
                if (TypeFacts.KindOf(built) is not TypeSymbolKind.Struct)
                    return (TypeFacts.SymbolOf(built) is { Kind: TypeSymbolKind.Class } made
                        ? $"an object of the class '{made.Name}', which is made when the program runs and has an identity"
                        : "an initializer of no struct", e.Span);
                foreach (var field in init.Fields)
                    if (NotConstant(field.Value) is { } inside) return inside;
                // A field the initializer leaves out takes its default, which is an expression too.
                if (TypeFacts.SymbolOf(built)?.Declaration is StructDecl declared)
                    foreach (var member in declared.Members)
                        if (member is FieldDecl { Default: { } standing } omitted
                            && !init.Fields.Any(f => f.Name == omitted.Name) && NotConstant(standing) is not null)
                            return ($"a struct whose field '{omitted.Name}' takes a default that is none", e.Span);
                return null;
            }
            case CallExpr:
                return ("a call", e.Span);
            case BinaryExpr or UnaryExpr or PostfixExpr or CastExpr:
                return ("an operation", e.Span);
            case InterpolatedStringExpr:
                return ("a string that is put together when the program runs", e.Span);
            default:
                return ("an expression that is evaluated when the program runs", e.Span);
        }
    }

    /// <summary>Whether the value of a folded constant names the constant again — itself, or
    /// through the other folded constants it reads. Folding it would not end.</summary>
    private bool NamesItself(GlobalSymbol start, Expr e, HashSet<GlobalSymbol> seen)
    {
        if (e is IdentifierExpr or MemberExpr or ImplicitMemberExpr or TypePathExpr && _result.RefOf(e) is GlobalSymbol read)
        {
            if (ReferenceEquals(read, start)) return true;
            if (_foldedConstants.TryGetValue(read, out var other) && seen.Add(read) && NamesItself(start, other, seen)) return true;
        }
        if (e is StructInitExpr init)
            foreach (var field in init.Fields)
                if (NamesItself(start, field.Value, seen)) return true;
        return false;
    }

    /// <summary>An interface's constant (05 §7 rule 2): a declaration — a type, read with
    /// <c>Self</c> as the conformer — that every conforming type answers with a <c>static let</c>
    /// of its own. A value here would be nobody's.</summary>
    private void CheckInterfaceStatic(StaticBindingDecl sb, TypeSymbol iface)
    {
        var word = sb.Binding.IsConst ? "const" : "static let";
        if (sb.Binding.Initializer is not null)
            _de.Report("LYR-SEM0127", Severity.Error, sb.Span,
                $"'{sb.Binding.Name}' is a static member of an interface and declares only — every conforming "
                + $"type answers it with a '{word}' of its own, reached as 'T.{sb.Binding.Name}'; drop the value");
        var type = sb.Binding.Type is { } written
            ? ResolveType(written, iface.Members)
            : Report(sb.Span, "LYR-SEM0010", $"'{sb.Binding.Name}' needs a type — the one its conformers answer with");
        if (iface.Members.LookupLocal(sb.Binding.Name) is GlobalSymbol gs)
        {
            _globals[gs] = type;
            _result.BindGlobal(gs, type);
        }
    }

    /// <summary>A block's constant (05 §6 rule 2): the type's, checked as one in its body is. A
    /// generic block's is one per instance of the block's parameters — it
    /// was refused, undecided (<c>LYR-SEM0159</c>).</summary>
    private void CheckBlockStatic(StaticBindingDecl sb, ExtensionBlock block) =>
        CheckStaticBinding(sb, block.MethodScope, perInstance: block.Decl.Generics.Length > 0);

    /// <summary>A constant's type, as its declaration's check settled it.</summary>
    private LyrType GlobalTypeOf(GlobalSymbol constant) =>
        _globals.TryGetValue(constant, out var type) ? type : _result.TypeOfGlobal(constant);

    /// <summary>The constant of this name a type holds — in its body, or added by a block
    /// (05 §6 rule 2); a generic block holds none. <paramref name="seen"/> asks the blocks the
    /// current module sees, the way a member lookup does; a conformance asks all of them.</summary>
    private GlobalSymbol? StaticOf(TypeSymbol type, string name, bool seen = false)
    {
        if (type.Members.LookupLocal(name) is GlobalSymbol own) return own;
        foreach (var block in _comp.Extensions.Blocks)
        {
            if (!ReferenceEquals(block.Target, type) || block.Decl.Generics.Length > 0) continue;
            if (seen && !Reaches(block)) continue;
            if (block.MethodScope.LookupLocal(name) is GlobalSymbol added) return added;
        }
        return null;
    }

    /// <summary>The constant of this name a GENERIC block the current module sees adds to a type
    /// (one per instance of the block's parameters), with the block.</summary>
    private (ExtensionBlock Block, GlobalSymbol Constant)? GenericBlockStatic(TypeSymbol type, string name)
    {
        foreach (var block in _comp.Extensions.Blocks)
        {
            if (!ReferenceEquals(block.Target, type) || block.Decl.Generics.Length == 0) continue;
            if (!Reaches(block)) continue;
            if (block.MethodScope.LookupLocal(name) is GlobalSymbol added) return (block, added);
        }
        return null;
    }

    /// <summary>
    /// One constant of a name per type (05 §6 rule 2, as for functions): a block's
    /// may not repeat one the type's body or another block declares, nor a member of another
    /// kind — <c>T.name</c> would have two answers (<c>LYR-SEM0121</c>).
    /// </summary>
    private void CheckStaticSets()
    {
        var all = _comp.Extensions.Blocks;
        for (var i = _comp.CachedExtensionCount; i < all.Count; i++)
        {
            if (!ChecksBlock(i, all[i]) || all[i].Target is not { } target) continue;
            foreach (var sb in all[i].Decl.Statics)
            {
                // The type's own member of the name, a method of another block, or a constant an
                // earlier block declares: 'T.name' would have two answers.
                var name = sb.Binding.Name;
                Span? other = target.Members.LookupLocal(name) is { } member ? member.Declaration?.Span ?? default : null;
                for (var j = 0; j < all.Count && other is null; j++)
                    if (j != i && ReferenceEquals(all[j].Target, target)
                        && all[j].MethodScope.LookupLocal(name) is { } clash && (clash is not GlobalSymbol || j < i))
                        other = clash.Declaration?.Span ?? default;
                if (other is { } where)
                {
                    _result.Writing = all[i].Module; // said in the block's module
                    _de.Report("LYR-SEM0121", Severity.Error, sb.Span,
                        $"'{name}' is a member of '{target.Name}' already, and a type holds one member of a name — rename the constant",
                        new DiagnosticNote(where, $"'{name}' is declared here"));
                    _result.Writing = null;
                }
            }
        }
    }

    private void CheckEnumMethods(EnumDecl e, ModuleSymbol module)
    {
        if (module.Members.LookupLocal(e.Name) is not TypeSymbol ts) return;
        var thisType = SelfType(ts);
        foreach (var fn in e.Methods)
        {
            CheckAttributes(fn.Attributes, AttributeSite.Method,
                targetIsGeneric: ts.Generics.Length > 0, ts.Members, "a member", fn);
            CheckFunction(fn, ts.Members, thisType);
        }
        // Typed and checked with the module's bindings, as a struct's are; their attributes here.
        foreach (var sb in e.Statics)
            CheckAttributes(sb.Attributes, AttributeSite.StaticLet,
                targetIsGeneric: ts.Generics.Length > 0, ts.Members, "a member");
    }

    // `this` inside a method: for a generic type the self-instance Stack<T>, with the type parameters
    // as arguments; otherwise plainly the reference.
    /// <summary>The type a built-in symbol stands for: a scalar by its name, or the view of a
    /// string's bytes — the one built-in without parameters that is no scalar.</summary>
    private static LyrType? BuiltinType(TypeSymbol builtin) =>
        builtin.Name == "StringView" ? LyrType.StringView : TypeFacts.FromBuiltinName(builtin.Name);

    private static LyrType SelfType(TypeSymbol ts) =>
        // A builtin's 'Self' is the primitive ('extend int :: [Equatable]'): its symbol stands
        // in no type, the scalar does.
        ts.Kind == TypeSymbolKind.Builtin && BuiltinType(ts) is { } primitive ? primitive
        : ts.Generics.Length == 0
            ? new NamedRef(ts)
            : new GenericInstance(ts, Array.ConvertAll(ts.Generics, g => (LyrType)new TypeParamType(g)));

    /// <summary>
    /// The implicit synthesis — the <c>Debug</c> every type gets where it can —
    /// is checked MUTED before any body can bind to it, and a block whose body does
    /// not check is withdrawn: the type then has no <c>debug()</c>, as a type with an interface
    /// or a function among its fields has none to give, and nobody is told, because nobody
    /// asked. To a fixpoint, since one type's rendering reads another's.
    /// </summary>
    private void ProbeImplicitBlocks()
    {
        // A type that writes its Debug in a block has written one (05 §14 rule 7): the implicit
        // one stands back — std's containers write theirs under a constraint.
        var cachedCount = _comp.CachedExtensionCount;
        if (_debug is { } debug)
            foreach (var block in _comp.Extensions.Blocks.Skip(cachedCount).Where(b => b.IsImplicit && b.Target is not null && Checks(b.Module)).ToArray())
                if (_comp.Extensions.Blocks.Any(other => !other.IsImplicit && ReferenceEquals(other.Target, block.Target)
                        && other.Decl.Interfaces.Any(node => ReferenceEquals(Conformance.InterfaceOf(node, _binding), debug))))
                    _comp.Extensions.Withdraw(block);

        var withdrawn = new List<Span>();
        bool withdrew;
        do
        {
            withdrew = false;
            foreach (var block in _comp.Extensions.Blocks.Skip(cachedCount).Where(b => b.IsImplicit && b.Target is not null && Checks(b.Module)).ToArray())
            {
                _currentModule = block.Module;
                int errors;
                using (var probe = _de.Probe())
                {
                    CheckBlockBodies(block);
                    errors = probe.Errors;
                }
                if (errors == 0) continue;
                _comp.Extensions.Withdraw(block);
                withdrawn.Add(block.Decl.Span);
                withdrew = true;
            }
        } while (withdrew);
        _currentModule = null;
        if (withdrawn.Count > 0) DropConformancesWithoutTheirBlock();
        AskHeldBoundsAgain(withdrawn);
    }

    /// <summary>
    /// The bounds that held while an unasked <c>Debug</c> could still be taken back: a field of
    /// <c>Printer&lt;?Work&gt;</c> resolved before <c>Work</c>'s own block was tried. Null once the
    /// blocks are settled: what is checked from then on stands.
    /// </summary>
    private List<(ModuleSymbol? Module, GenericParamSymbol Param, LyrType Arg,
        Dictionary<GenericParamSymbol, LyrType> Substitution, Span Span)>? _heldUnsettled = [];

    /// <summary>Where a block was taken back, the bounds that held are asked again, each place once,
    /// and what no longer holds is reported there.</summary>
    private void AskHeldBoundsAgain(List<Span> withdrawn)
    {
        var held = _heldUnsettled!;
        _heldUnsettled = null;
        if (withdrawn.Count == 0) return;
        var asked = new Dictionary<(Span, GenericParamSymbol), List<LyrType>>();
        foreach (var check in held)
        {
            // a bound asked in the body of a block that was taken back goes with the block
            if (withdrawn.Exists(w => w.File == check.Span.File && w.Start <= check.Span.Start && check.Span.End <= w.End))
                continue;
            if (!asked.TryGetValue((check.Span, check.Param), out var args)) asked[(check.Span, check.Param)] = args = [];
            if (args.Exists(a => LyrType.Equal(a, check.Arg))) continue;
            args.Add(check.Arg);
            _currentModule = check.Module;
            CheckSatisfies(check.Param, check.Arg, check.Substitution, check.Span);
        }
        _currentModule = null;
    }

    /// <summary>
    /// A conformance proven while a block still stood keeps its record when the block is taken
    /// back, and the lowering builds a row for every record: a <c>?List&lt;?Work&gt;</c> field
    /// checked before <c>Work</c>'s own block left a <c>debug</c> to build that calls none. So every
    /// record is asked again, of the whole program, against the blocks that are left.
    /// </summary>
    private void DropConformancesWithoutTheirBlock()
    {
        using var muted = _de.Mute();
        _result.KeepBlockConformances((instance, block) => BlockSubstitution(block, instance, open: true) is not null);
    }

    /// <summary>The body check of a block's methods: the outer scope is the block's method scope,
    /// which carries cross-calls and the method generics; <c>this</c> is the target type — the
    /// primitive for builtins, the reference otherwise, the instance with the block's own
    /// parameters for <c>List&lt;T&gt;</c> and <c>Slice&lt;T&gt;</c>.</summary>
    private void CheckBlockBodies(ExtensionBlock block)
    {
        var thisType = block.Decl.Target is NamedType { TypeArguments.Length: > 0 }
            ? BlockTargetType(block)
            : block.Target!.Kind == TypeSymbolKind.Builtin
                ? BuiltinType(block.Target)
                : new NamedRef(block.Target);
        foreach (var fn in block.Decl.Methods)
        {
            CheckAttributes(fn.Attributes, AttributeSite.Method,
                targetIsGeneric: false, block.MethodScope, "a member", fn);
            CheckFunction(fn, block.MethodScope, thisType);
        }
    }

    // extend blocks: check the bodies, the orphan rule and interface conformance. Runs after all
    // types, so member lookup goes through the complete registry.
    private void CheckExtensionBlocks()
    {
        var blocks = _comp.Extensions.Blocks;
        for (var i = _comp.CachedExtensionCount; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (!ChecksBlock(i, block)) continue;
            _currentModule = block.Module;
            CheckConformanceWords(block);
            CheckBlockParameters(block);

            if (block.IsConstructorTarget)
            {
                // An inline array is no target of a program's block. Its members are
                // the three it has built in and, where it lies in the heap, a view's — so a
                // block on 'Slice<T>' is the block that reaches it. The blocks of std.core over
                // 'T[N]' are the exception: they compare, hash, clone and show every length.
                if (block.Module.FullName != "std.core" && BlockTargetType(block) is InlineArrayOf)
                {
                    _de.Report("LYR-SEM0047", Severity.Error, block.Decl.Target.Span,
                        $"an extend block does not target an inline array, '{TypeFacts.Display(BlockTargetType(block))}' — it has "
                        + "'length()', 'isEmpty()' and 'toArray()', and where it lies in the heap the members of a view: "
                        + "write the block on 'Slice<T>'");
                    continue;
                }

                // A built-in constructor as the target: 'this' is the shape at the
                // block's parameters, and a conformance it names is checked there (05 §13 rule 6).
                CheckBlockConformance(block);
                foreach (var fn in block.Decl.Methods)
                {
                    CheckAttributes(fn.Attributes, AttributeSite.Method, targetIsGeneric: false, block.MethodScope, "a member", fn);
                    CheckFunction(fn, block.MethodScope, BlockTargetType(block));
                }
                continue;
            }

            if (block.IsBlanketTarget)
            {
                // A blanket block: its members reach every type its constraints admit,
                // 'this' the parameter; a conformance it names, every such type (05 §13 rule 8).
                CheckBlockConformance(block);
                foreach (var fn in block.Decl.Methods)
                {
                    CheckAttributes(fn.Attributes, AttributeSite.Method, targetIsGeneric: false, block.MethodScope, "a member", fn);
                    CheckFunction(fn, block.MethodScope, BlockTargetType(block));
                }
                continue;
            }

            if (block.Target is null)
            {
                // An unresolvable target, where RES0002 was already reported, against a resolved but
                // non-extendable one — a function type, an alias. Only the latter reports SEM0047.
                if (block.Decl.Target is not NamedType || _binding.Resolve(block.Decl.Target) is not (null or ErrorSymbol))
                    _de.Report("LYR-SEM0047", Severity.Error, block.Decl.Target.Span,
                        "an extend target is a named type, plain or an instance, or a built-in constructor — an array, an optional, a tuple, a function type");
                continue; // without a target there is no useful body check
            }

            // The arguments the block writes itself meet the type's bounds like any written
            // instance; a target that does not stands without a body check or a conformance, which
            // would only repeat the one refusal at every use of the type.
            if (!block.IsImplicit && !WrittenTargetMeetsBounds(block)) continue;

            // An interface is extended through the generic form only: 'extend Walker
            // { … }' would be a second spelling of 'extend<T :: [Walker]> T { … }', and a
            // conformance of an interface to an interface has no meaning either.
            if (block.Target.Kind == TypeSymbolKind.Interface)
            {
                _de.Report("LYR-SEM0124", Severity.Error, block.Decl.Target.Span,
                    $"'{block.Target.Name}' is an interface, which an extend block does not extend — "
                    + $"write the generic form, 'extend<T :: [{block.Target.Name}]> T {{ … }}'");
                continue;
            }

            // Body check — an implicit block's was probed already, and what survived checks.
            if (!block.IsImplicit) CheckBlockBodies(block);

            // No orphan rule: coherence is checked whole-program, and an extend may
            // stand in any module.
            CheckTypeConformance(block.Target, block.Decl.Interfaces, block.Module, block.Target.Name,
                self: block.Decl.Target is NamedType { TypeArguments.Length: > 0 } ? BlockTargetType(block) : null,
                from: block);
        }
        CoherenceLayered();
    }

    /// <summary>What coherence says is said under a layer of its own: it says it of pairs of sites in different modules, of no module's check,
    /// so a check of some modules cannot take it back by module; the layer can be taken back whole and the pass run again.</summary>
    public const string CoherenceLayer = "coherence";

    private void CoherenceLayered()
    {
        var previous = _de.Layer;
        _de.Layer = CoherenceLayer;
        try { CheckCoherence(); }
        finally { _de.Layer = previous; }
    }

    /// <summary>Coherence over the whole program, said again: what it said before is taken back, and the pairs of every module that is checked at all are met.</summary>
    public static void CoherenceAgain(Compilation compilation, BindingResult binding, DiagnosticEngine de, TypeResult types)
    {
        de.TakeBackLayer(CoherenceLayer);
        new TypeChecker(compilation, binding, de, continuing: types).CoherenceOnly();
    }

    private void CoherenceOnly()
    {
        var previousTypes = t_activeTypes;
        t_activeTypes = _result;
        try { CoherenceLayered(); }
        finally { t_activeTypes = previousTypes; }
    }

    /// <summary>
    /// A conformance is global: visible wherever its type and its
    /// interface are, its methods with it — no word narrows it, on the block or on a method in it
    /// (<c>LYR-SEM0150</c>). Two package-private <c>Hashable</c> conformances would be two hash
    /// functions for one <c>Set&lt;Foo&gt;</c>. An inherent block's word is its methods' default and
    /// stays.
    /// </summary>
    private void CheckConformanceWords(ExtensionBlock block)
    {
        if (block.Decl.Interfaces.Length == 0) return;
        if (block.Decl.Visibility != VisibilityWord.None)
        {
            var start = block.Decl.Span.Start;
            _de.Report("LYR-SEM0150", Severity.Error,
                new Span(block.Decl.Span.File, start, start + Word(block.Decl.Visibility).Length),
                $"a conformance is as visible as its type and its interface — '{Word(block.Decl.Visibility)}' narrows nothing here; drop it");
        }
        foreach (var fn in block.Decl.Methods)
            if (fn.Visibility != VisibilityWord.None)
                _de.Report("LYR-SEM0150", Severity.Error, fn.NameSpan,
                    $"'{Word(fn.Visibility)}' on '{fn.Name}' — a conformance's methods are as visible as the conformance; drop it");
    }

    private static string Word(VisibilityWord word) => word switch
    {
        VisibilityWord.Pub => "pub",
        VisibilityWord.Internal => "internal",
        VisibilityWord.Private => "private",
        _ => "",
    };

    /// <summary>
    /// Coherence: one conformance per type instance and interface instance in the
    /// whole program. A block that could meet another conformance on one instance — the type's
    /// own declaration, another block, a generic block beside a concrete one — is refused where
    /// it stands (<c>LYR-SEM0133</c>); no specialization.
    /// </summary>
    private void CheckCoherence()
    {
        // Per SITE — a type's own list, one block — the interfaces written DIRECTLY: a parent
        // written out beside its child is one conformance (§1.3), and what a chain reaches is
        // not written twice by being reached twice. Across sites the same direct interface on
        // overlapping instances is the duplicate.
        var seen = new List<(int Site, TypeSymbol Target, LyrType Instance, LyrType Iface, Span At, bool IsCached)>();
        var site = 0;
        void Note(TypeSymbol target, LyrType instance, TypeNode node, LyrType self, SymbolTable scope, bool isCached)
        {
            if (Conformance.InterfaceOf(node, _binding) is not { } iface) return;
            var ifaceInstance = Substitute(ResolveType(node, scope), SelfMap(iface, self));
            if (!isCached)
            {
                foreach (var (priorSite, priorTarget, priorInstance, priorIface, priorAt, _) in seen)
                    if (priorSite != site && ReferenceEquals(priorTarget, target)
                        && TypeFacts.CanMeet((priorInstance, instance), (priorIface, ifaceInstance)))
                    {
                        _de.Report(new Diagnostic("LYR-SEM0133", Severity.Error, NodeSpan(node),
                            $"'{TypeFacts.Display(instance)}' conforms to '{TypeFacts.Display(ifaceInstance)}' twice — one conformance per type and interface, whole-program; no specialization")
                        {
                            Labels = priorAt.File.IsValid ? [new LabeledSpan(priorAt, "previous conformance here")] : null,
                        });
                        break;
                    }
            }
            seen.Add((site, target, instance, ifaceInstance, NodeSpan(node), isCached));
        }
        foreach (var module in _comp.Modules)
        {
            var isCached = !Checks(module);
            _currentModule = module;
            foreach (var symbol in module.Members.Symbols)
                if (symbol is TypeSymbol { Kind: TypeSymbolKind.Class or TypeSymbolKind.Struct or TypeSymbolKind.Enum } ts && DeclaredInModule(ts, module))
                {
                    site++;
                    foreach (var node in DeclaredInterfaceNodes(ts))
                        Note(ts, SelfType(ts), node, SelfType(ts), DeclarationScope(ts), isCached);
                }
        }
        var blocks = _comp.Extensions.Blocks;
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            // A view's block is a shape's, compared below with the others.
            if (block.Target is not { } target || block.Decl.Interfaces.Length == 0 || IsShapeBlock(block)) continue;
            var isCached = !ChecksBlock(i, block);
            _currentModule = block.Module;
            site++;
            var instance = block.Decl.Target is NamedType { TypeArguments.Length: > 0 } ? BlockTargetType(block) : SelfType(target);
            foreach (var node in block.Decl.Interfaces)
                Note(target, instance, node, instance, block.MethodScope, isCached);
        }

        // The blocks no target symbol stands for (05 §13 rules 6, 8) implement every interface of
        // their chains with methods of their own, so two of them meeting on one type are two
        // implementations, and the lowering asks for one by the interface alone: compared over
        // the chains, by interface rather than instance. A blanket block excludes a type's own
        // conformance and a shape's block where it reaches the type or the shape, another
        // blanket block anywhere, even where no type could meet both; a shape's block, another
        // block on an overlapping shape.
        var blockSites = new List<(ExtensionBlock Block, LyrType Target, List<(TypeSymbol Iface, Span At)> Chain, bool IsCached)>();
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (block.Decl.Interfaces.Length == 0 || !(block.IsBlanketTarget || IsShapeBlock(block))) continue;
            var isCached = !ChecksBlock(i, block);
            _currentModule = block.Module;
            var target = BlockTargetType(block);
            var chain = new List<(TypeSymbol Iface, Span At)>();
            foreach (var node in block.Decl.Interfaces)
            {
                if (Conformance.InterfaceOf(node, _binding) is not { } iface) continue;
                var nodeSpan = NodeSpan(node);
                var beside = ParentsGivenBeside(block);
                var reached = Conformance.WithParents(iface, _binding).Where(r => !beside.Contains(r)).ToList();
                TypeSymbol? SharedWith(IEnumerable<TypeSymbol> other) =>
                    other.FirstOrDefault(p => reached.Any(r => ReferenceEquals(r, p)));
                string? clash = null;
                Span priorClashAt = default;
                // Said at the type's own conformance, the one the blanket excludes (rule 8): a
                // blanket of the library cannot be changed where it stands, the program's can.
                var excluded = false;
                if (block.IsBlanketTarget)
                    foreach (var (_, _, instance, priorIface, priorAt, priorCached) in seen)
                    {
                        if (isCached && priorCached) continue;
                        if (TypeFacts.SymbolOf(priorIface) is { } written
                            && SharedWith(Conformance.WithParents(written, _binding)) is { } shared
                            && ReachesInTheProgram(block, instance, priorIface))
                        {
                            _de.Report(new Diagnostic("LYR-SEM0133", Severity.Error, priorAt,
                                $"'{TypeFacts.Display(instance)}' conforms to '{TypeFacts.Display(priorIface)}' on its own, and a blanket block "
                                + $"gives '{shared.Name}' to every type its constraints admit, this one included — one conformance per type "
                                + "and interface, whole-program; no specialization")
                            {
                                Labels = nodeSpan.File.IsValid ? [new LabeledSpan(nodeSpan, "the blanket block's conformance")] : null,
                            });
                            excluded = true;
                        }
                    }
                // The shared interface first: it is a lookup, and two blocks of the library rarely
                // share one, where whether they meet is a substitution of the one into the other —
                // asked of every pair first, it was a tenth of every analysis.
                if (!isCached && clash is null && !excluded)
                    foreach (var (prior, priorTarget, priorChain, _) in blockSites)
                    {
                        var hit = priorChain.FirstOrDefault(p => reached.Any(r => ReferenceEquals(r, p.Iface)));
                        if (hit.Iface is { } shared && Meets(block, target, prior, priorTarget))
                        {
                            clash = $"another block gives '{shared.Name}' to '{TypeFacts.Display(priorTarget)}'";
                            priorClashAt = hit.At;
                            break;
                        }
                    }
                if (clash is not null)
                    _de.Report(new Diagnostic("LYR-SEM0133", Severity.Error, nodeSpan,
                        $"{clash} — one conformance per type and interface, whole-program; no specialization")
                    {
                        Labels = priorClashAt.File.IsValid ? [new LabeledSpan(priorClashAt, "previous conformance here")] : null,
                    });
                foreach (var r in reached) chain.Add((r, nodeSpan));
            }
            blockSites.Add((block, target, chain, isCached));
        }
        _currentModule = null;
    }

    /// <summary>Whether a blanket block reaches a type at the instance its own conformance names
    /// (05 §13 rules 8, 9): asked of the whole program, as coherence is (rule 4) — the block that
    /// makes <c>int</c> a <c>From&lt;Meters&gt;</c> stands where the type does, not where the blanket
    /// does, and from std.core it was not seen.</summary>
    private bool ReachesInTheProgram(ExtensionBlock block, LyrType instance, LyrType wanted)
    {
        var saved = _currentModule;
        _currentModule = null;
        try { return BlockSubstitution(block, instance, wanted) is not null; }
        finally { _currentModule = saved; }
    }

    /// <summary>
    /// Whether two blocks without a target symbol can give a conformance to one type (05 §13 rules
    /// 6, 8): two shapes' blocks where the shapes overlap; a blanket block and a shape's where the
    /// blanket reaches the shape — the shape, or an overlapping one another block names, meeting
    /// the blanket's constraints, which a shape does through a block naming them alone (rule 6);
    /// two blanket blocks always, as no negative reasoning over every type is made.
    /// </summary>
    private bool Meets(ExtensionBlock a, LyrType aTarget, ExtensionBlock b, LyrType bTarget)
    {
        if (a.IsBlanketTarget && b.IsBlanketTarget) return true;
        if (!a.IsBlanketTarget && !b.IsBlanketTarget) return TypeFacts.CanMeet((aTarget, bTarget));
        var (blanket, shape) = a.IsBlanketTarget ? (a, bTarget) : (b, aTarget);
        if (BlockSubstitution(blanket, shape) is not null) return true;
        foreach (var other in _comp.Extensions.Blocks)
            if (IsShapeBlock(other) && other.Decl.Interfaces.Length > 0
                && BlockTargetType(other) is var named && TypeFacts.CanMeet((named, shape))
                && BlockSubstitution(blanket, named) is not null)
                return true;
        return false;
    }

    /// <summary>
    /// A conformance a shape's block or a blanket block gives (05 §13 rules 6, 8): every abstract
    /// member of the interfaces' chains implemented in the block itself, with the signature the
    /// interface writes at the block's target, 'Self' read as the target. Such a block is generic
    /// and so answers no constant (05 §6 rule 2).
    /// </summary>
    private void CheckBlockConformance(ExtensionBlock block)
    {
        if (block.Decl.Interfaces.Length == 0) return;
        var self = BlockTargetType(block);
        var name = TypeFacts.Display(self);
        var seen = new List<LyrType>();
        foreach (var node in block.Decl.Interfaces)
        {
            if (Conformance.InterfaceOf(node, _binding) is not { } direct)
            {
                _de.Report("LYR-SEM0078", Severity.Error, NodeSpan(node),
                    $"only an interface can stand in the conformance list of the block on '{name}'");
                continue;
            }
            foreach (var (iface, instance) in InterfaceClosure(direct, ResolveType(node, block.MethodScope)))
            {
                if (seen.Any(t => LyrType.Equal(t, instance))) continue;
                seen.Add(instance);
                if (iface.Declaration is not InterfaceDecl idecl) continue;
                // a parent another block on the shape gives is that block's to answer
                if (ParentsGivenBeside(block).Contains(iface)) continue;
                var subst = instance is GenericInstance gi ? SubstMap(gi) : EmptySubst;
                var implied = ReferenceEquals(iface, direct) ? "" : $" (implied by '{direct.Name}')";
                foreach (var im in idecl.Members)
                {
                    if (im.Generics.Length > 0 || im.IsPrivateHelper) continue;
                    if (block.MethodScope.LookupLocal(im.Name) is not FunctionSymbol found)
                    {
                        if (im.Body is null)
                            _de.Report("LYR-SEM0020", Severity.Error, NodeSpan(node),
                                $"the block on '{name}' does not implement abstract method '{im.Name}' of interface '{iface.Name}'{implied}",
                                new DiagnosticNote(im.Span, $"'{im.Name}' is declared here"));
                        else if (self is { } shapeType && TypeFacts.SymbolOf(shapeType) is { } shape)
                            _result.InheritedDefaults.Add(new InheritedDefault(iface, im, shape, shapeType, NodeSpan(node)));
                        continue;
                    }
                    var want = (FnType)ApplyAnswers(Substitute(FnTypeOf(FnSym(iface, im.Name)!), WithSelf(subst, iface, self)),
                        self, BlockAnswersOf(block));
                    if (ContainsError(want)) continue;
                    if (SignatureMismatch(want, im, found, self) is { } reason)
                        _de.Report(new Diagnostic("LYR-SEM0042", Severity.Error, DeclNameSpan(found.Declaration, NodeSpan(node)),
                            $"'{name}.{im.Name}' does not match interface '{iface.Name}'{implied}: {reason}")
                        {
                            Labels = im.NameSpan.File.IsValid ? [new LabeledSpan(im.NameSpan, "interface method declared here")] : null,
                        });
                    else
                        CheckCloseWithinError(self, iface, im, found, name, NodeSpan(node));
                }
                foreach (var st in idecl.Statics)
                    _de.Report("LYR-SEM0020", Severity.Error, NodeSpan(node),
                        $"the block on '{name}' cannot answer the static '{st.Binding.Name}' of interface '{iface.Name}'{implied} — "
                        + "a generic block holds no constant");
            }
        }
    }

    /// <summary>The arguments a block's target writes without the block's own parameters meet the
    /// bounds of the type, once, at the argument: 'extend Sorted&lt;Plain&gt;' is refused where
    /// 'fn f(s: Sorted&lt;Plain&gt;)' is. An argument naming a block parameter takes the type's
    /// bounds with it and is left to the blocks' own matching.</summary>
    private bool WrittenTargetMeetsBounds(ExtensionBlock block)
    {
        if (block.Decl.Target is not NamedType { TypeArguments.Length: > 0 } written
            || BlockTargetType(block) is not GenericInstance instance
            || !ReferenceEquals(instance.Definition, block.Target)
            || instance.Arguments.Any(ContainsError))
            return true;
        var generics = instance.Definition.Generics;
        var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < generics.Length && i < instance.Arguments.Length; i++) map[generics[i]] = instance.Arguments[i];
        var met = true;
        for (var i = 0; i < generics.Length && i < instance.Arguments.Length && i < written.TypeArguments.Length; i++)
            if (!MentionsTypeParam(instance.Arguments[i]))
                met &= CheckSatisfies(generics[i], instance.Arguments[i], map,
                    written.TypeArguments[i].Span.File.IsValid ? written.TypeArguments[i].Span : written.Span);
        return met;
    }

    /// <summary>The target of a block as a type, <c>List&lt;T&gt;</c> with the block's own
    /// parameters; resolved once.</summary>
    private LyrType BlockTargetType(ExtensionBlock block) =>
        block.TargetType ??= ResolveType(block.Decl.Target, block.MethodScope);

    /// <summary>
    /// What a generic block's parameters are for one receiver: the target matched against it, and
    /// the block's constraints holding for what the match bound — <c>extend&lt;T :: [Display]&gt;
    /// List&lt;T&gt;</c> applies to <c>List&lt;int&gt;</c> and not to <c>List&lt;Foo&gt;</c>.
    /// <c>null</c> where it does not apply.
    /// <para>A parameter only the conformance names (05 §13 rule 9) takes its answer from
    /// <paramref name="wanted"/>, the instance a constraint asks for. Where none is asked — a
    /// member looked up on a receiver, which the call then binds — <paramref name="open"/> leaves
    /// it unbound, and the constraints that still name it unchecked.</para>
    /// </summary>
    private Dictionary<GenericParamSymbol, LyrType>? BlockSubstitution(ExtensionBlock block, LyrType receiver,
        LyrType? wanted = null, bool open = false)
    {
        var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        if (!TypeFacts.Match(BlockTargetType(block), receiver, map)) return null;
        FixationBindingsOf(block);
        if (!ApplyFixations(block, map)) return null;
        var openParameters = OpenParametersOf(block);
        if (wanted is GenericInstance asked && openParameters.Length > 0) BindOpenParameters(block, receiver, asked, map);
        foreach (var g in block.Generics)
        {
            if (!map.TryGetValue(g, out var bound))
            {
                if (open && openParameters.Contains(g)) continue;
                return null;
            }
            foreach (var c in g.Constraints)
            {
                if (ConstraintInterface(c) is not { } ci) continue;
                var required = Substitute(ResolveType(c, block.MethodScope), map);
                if (open && openParameters.Any(p => !map.ContainsKey(p) && MentionsParam(required, p))) continue;
                if (!Satisfies(bound, ci, required)) return null;
            }
        }
        return map;
    }

    /// <summary>The fixations of the block's constraints that name its parameters, once per block:
    /// <c>T</c> from <c>I :: [Iterator&lt;Item = T&gt;]</c> (05 §13 rule 2), and <c>K</c>, <c>V</c>
    /// from <c>I :: [Iterator&lt;Item = (K, V)&gt;]</c> — the fixed type a pattern the receiver's
    /// answer is matched against (the pairs <c>toMap</c> takes).</summary>
    private (LyrType, GenericParamSymbol, AssociatedTypeSymbol, GenericParamSymbol[])[] FixationBindingsOf(ExtensionBlock block)
    {
        if (block.FixationBindings is { } known) return known;
        var found = new List<(LyrType, GenericParamSymbol, AssociatedTypeSymbol, GenericParamSymbol[])>();
        block.FixationBindings = []; // a constraint naming the block again finds nothing yet
        foreach (var from in block.Generics)
            foreach (var c in from.Constraints)
                if (ResolveType(c, block.MethodScope) is GenericInstance { Fixations: { } fixations })
                    foreach (var (member, fixedTo) in fixations)
                    {
                        var named = block.Generics.Where(p => !ReferenceEquals(p, from) && MentionsParam(fixedTo, p)).ToArray();
                        if (named.Length > 0) found.Add((fixedTo, from, member, named));
                    }
        return block.FixationBindings = found.ToArray();
    }

    /// <summary>A block's fixations applied to a map its target began (05 §13 rule 2): a parameter
    /// only a fixation names takes the receiver's answer — the answer matched against the fixed type
    /// where that is a structure, <c>(K, V)</c> of <c>Iterator&lt;Item = (K, V)&gt;</c>. False where
    /// the answer does not fit the structure. The checker and the lowering bind alike.</summary>
    internal static bool ApplyFixations(ExtensionBlock block, Dictionary<GenericParamSymbol, LyrType> map, TypeResult? types = null)
    {
        foreach (var (pattern, from, member, named) in block.FixationBindings ?? [])
        {
            if (!map.TryGetValue(from, out var source)) continue;
            if (pattern is TypeParamType { Param: var p })
            {
                if (!map.ContainsKey(p)) map[p] = ResolveAssociated(source, member, types: types);
            }
            else if (named.Any(n => !map.ContainsKey(n)) && !TypeFacts.Match(pattern, ResolveAssociated(source, member, types: types), map))
                return false;
        }
        return true;
    }

    /// <summary>
    /// The block's parameters that are bound by NOTHING: neither the target names them nor a
    /// fixation of a bound parameter's constraint (05 §13 rule 2) — the two places
    /// <see cref="BlockSubstitution"/> takes a parameter's answer from. With one such parameter
    /// the block matches no receiver. Once per block.
    /// </summary>
    private GenericParamSymbol[] UnboundParametersOf(ExtensionBlock block)
    {
        if (block.UnboundParameters is { } known) return known;
        if (block.Generics.Length == 0 || BlockTargetType(block) is not { IsError: false } target)
            return block.UnboundParameters = [];
        var bound = BoundByTheReceiver(block, target);
        var open = OpenParametersOf(block);
        return block.UnboundParameters = block.Generics.Where(g => !bound.Contains(g) && !open.Contains(g)).ToArray();
    }

    /// <summary>The block's parameters a receiver binds: those the target names, and those a
    /// fixation of a bound parameter's constraint names (05 §13 rule 2).</summary>
    private HashSet<GenericParamSymbol> BoundByTheReceiver(ExtensionBlock block, LyrType target)
    {
        var bound = new HashSet<GenericParamSymbol>(ReferenceEqualityComparer.Instance);
        foreach (var g in block.Generics)
            if (MentionsParam(target, g)) bound.Add(g);
        var fixations = FixationBindingsOf(block);
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var (_, from, _, named) in fixations)
                if (bound.Contains(from))
                    foreach (var n in named)
                        if (bound.Add(n)) grew = true;
        }
        return bound;
    }

    /// <summary>
    /// The block's parameters only its conformance names (05 §13 rule 9): <c>U</c> in
    /// <c>extend&lt;T, U :: [From&lt;T&gt;]&gt; T :: [Into&lt;U&gt;]</c>. No receiver binds them;
    /// the instance a constraint asks for does — <c>Into&lt;Centimeters&gt;</c> binds <c>U</c> —,
    /// and at a call of the block's member the call does, as it binds the member's own parameters
    /// (the arguments, then the type the position expects). Once per block.
    /// </summary>
    private GenericParamSymbol[] OpenParametersOf(ExtensionBlock block)
    {
        if (block.OpenParameters is { } known) return known;
        block.OpenParameters = []; // a conformance naming the block again finds none yet
        if (block.Generics.Length == 0 || block.Decl.Interfaces.Length == 0
            || BlockTargetType(block) is not { IsError: false } target)
            return block.OpenParameters;
        var bound = BoundByTheReceiver(block, target);
        var named = block.Decl.Interfaces.Select(node => ResolveType(node, block.MethodScope)).ToArray();
        return block.OpenParameters = block.Generics
            .Where(g => !bound.Contains(g) && named.Any(conformance => MentionsParam(conformance, g))).ToArray();
    }

    /// <summary>The block's open parameters (<see cref="OpenParametersOf"/>) bound by the instance
    /// asked for: each conformance of the block, its chain included, matched against
    /// <paramref name="wanted"/> where it is of the same interface — the first that matches.</summary>
    private void BindOpenParameters(ExtensionBlock block, LyrType receiver, GenericInstance wanted,
        Dictionary<GenericParamSymbol, LyrType> map)
    {
        foreach (var node in block.Decl.Interfaces)
        {
            if (Conformance.InterfaceOf(node, _binding) is not { } direct) continue;
            foreach (var (iface, instance) in InterfaceClosure(direct, ResolveType(node, block.MethodScope)))
            {
                if (!ReferenceEquals(iface, wanted.Definition)) continue;
                var trial = new Dictionary<GenericParamSymbol, LyrType>(map, ReferenceEqualityComparer.Instance);
                if (!TypeFacts.Match(Substitute(Substitute(instance, SelfMap(iface, receiver)), map), wanted, trial)) continue;
                foreach (var (p, t) in trial) map.TryAdd(p, t);
                return;
            }
        }
    }

    /// <summary>
    /// A block whose parameter is bound by nothing reaches no type, and none of its members can
    /// be called: <c>extend&lt;T, U&gt; Box&lt;T&gt;</c>. Said where the parameter is declared
    /// (LYR-SEM0170). It was said at a call, as constraints the receiver "does not satisfy"
    /// (LYR-SEM0134) — of which the block may have none.
    /// </summary>
    private void CheckBlockParameters(ExtensionBlock block)
    {
        if (UnboundParametersOf(block) is not { Length: > 0 } unbound) return;
        var names = string.Join(", ", unbound.Select(g => $"'{g.Name}'"));
        var at = unbound[0].Declaration is INamedDecl { NameSpan: { IsEmpty: false } name } ? name : block.Decl.Target.Span;
        var (parameter, it, binds) = unbound.Length == 1 ? ("parameter", "it", "binds") : ("parameters", "them", "bind");
        _de.Report("LYR-SEM0170", Severity.Error, at,
            $"nothing {binds} the block's {parameter} {names}: the target '{TypeFacts.Display(BlockTargetType(block))}' does not name {it}, "
            + $"and no constraint of a parameter it names fixes {it} ('S :: [Source<Item = {unbound[0].Name}>]') — "
            + "the block reaches no type");
    }

    private static Dictionary<GenericParamSymbol, LyrType> Merge(Dictionary<GenericParamSymbol, LyrType> a, Dictionary<GenericParamSymbol, LyrType> b)
    {
        var merged = new Dictionary<GenericParamSymbol, LyrType>(a, ReferenceEqualityComparer.Instance);
        foreach (var (k, v) in b) merged[k] = v;
        return merged;
    }

    /// <summary>Does the type conform to the interface — by its own list, or through an extend
    /// block anywhere in the program?</summary>
    private bool ConformsTo(TypeSymbol ts, TypeSymbol iface)
    {
        if (Conformance.Implements(ts, iface, _binding)) return true;
        foreach (var block in _comp.Extensions.Blocks)
        {
            if (!ReferenceEquals(block.Target, ts)) continue;
            foreach (var node in block.Decl.Interfaces)
                if (Conformance.InterfaceOf(node, _binding) is { } declared
                    && Conformance.WithParents(declared, _binding).Any(p => ReferenceEquals(p, iface)))
                    return true;
        }
        return false;
    }

    /// <summary>
    /// One method set per type: own members, inherent extension members,
    /// the implementations of its conformances — own, in a conformance block, a default, or
    /// delegated — hold every name ONCE, and a collision is an error where the second comer is
    /// declared (<c>LYR-SEM0121</c>), never a silent preference. The exceptions are the rules
    /// themselves: an own member IS the implementation of every conformance's member of that
    /// name; a default is overridden by an own member or a conformance block; two conformance
    /// blocks may each implement one name for their interface, scoped to it, and the
    /// unqualified call is then refused where it stands. Two defaults nobody overrides are the
    /// type's to settle (<c>LYR-SEM0043</c>).
    /// </summary>
    private void CheckMethodSets()
    {
        foreach (var module in _comp.Modules)
        {
            if (!Checks(module)) continue;
            _currentModule = module;
            foreach (var symbol in module.Members.Symbols)
                if (symbol is TypeSymbol { Kind: TypeSymbolKind.Class or TypeSymbolKind.Struct or TypeSymbolKind.Enum } ts
                    && DeclaredInModule(ts, module))
                    CheckMethodSet(ts);
        }
    }

    // --- attributes ---


    /// <summary>Where an attribute stands in Lyric 5: on every declaration.</summary>
    private enum AttributeSite { Module, Function, Method, Field, StaticLet, Variant, Parameter, Type, Interface, Alias, Extend, Binding, AssociatedType }

    /// <summary>The markers that admit an attribute at a site: its own kind first, then
    /// the wider sets that hold it — the first is what a refusal names. The markers inherit
    /// nothing; this table is the hierarchy.</summary>
    private static string[] Admitting(AttributeSite site) => site switch
    {
        AttributeSite.Module => ["OnModule", "OnAny"],
        AttributeSite.Function => ["OnFunction", "OnCallable", "OnTopLevel", "OnDecl", "OnAny"],
        AttributeSite.Method => ["OnMethod", "OnCallable", "OnMember", "OnDecl", "OnAny"],
        AttributeSite.Field => ["OnField", "OnMember", "OnDecl", "OnAny"],
        AttributeSite.StaticLet => ["OnMember", "OnDecl", "OnAny"],
        AttributeSite.Variant => ["OnVariant", "OnMember", "OnDecl", "OnAny"],
        AttributeSite.Parameter => ["OnParameter", "OnDecl", "OnAny"],
        AttributeSite.Type => ["OnType", "OnTypeLike", "OnTopLevel", "OnDecl", "OnAny"],
        AttributeSite.Interface => ["OnInterface", "OnTypeLike", "OnTopLevel", "OnDecl", "OnAny"],
        AttributeSite.Alias => ["OnAlias", "OnTypeLike", "OnTopLevel", "OnDecl", "OnAny"],
        AttributeSite.Extend => ["OnExtend", "OnTopLevel", "OnAny"],
        AttributeSite.Binding => ["OnTopLevel", "OnDecl", "OnAny"],
        _ => ["OnMember", "OnDecl", "OnAny"], // an associated type
    };

    /// <summary>Whether a type is an attribute: a struct declaring one of std.core's markers.</summary>
    internal static bool IsAttribute(TypeSymbol ts, SymbolTable? core, BindingResult binding) =>
        ts.Kind == TypeSymbolKind.Struct && core is not null
        && Enum.GetValues<AttributeSite>().SelectMany(Admitting).Distinct()
            .Any(name => core.LookupLocal(name) is TypeSymbol marker && Conformance.Implements(ts, marker, binding));

    /// <summary>
    /// The attributes of one declaration or of the module header.
    ///
    /// <para>An attribute IS a struct: the name resolves like any type name, the arguments are
    /// checked as its initializer, and where it may sit is the marker interface it declares —
    /// conformance, not the name, the same nominal rule the operators follow. What ends up in the
    /// program has to be a value at compile time, hence the literal rule; and because the
    /// emitted row carries EVERY field, a field the use does not write needs a literal default.
    /// </para>
    /// </summary>
    /// <returns>The attributes' types, each once: what a declaration's own rules ask after
    /// (<see cref="CheckTest"/>).</returns>
    private List<TypeSymbol> CheckAttributes(AttributeNode[] attributes, AttributeSite site,
        bool targetIsGeneric, SymbolTable scope, string targetDescription, FunctionDecl? function = null)
    {
        // Duplicates by resolved symbol, not by written path: two spellings of one type are still
        // one metadata row too many.
        var seen = new List<TypeSymbol>();
        foreach (var attribute in attributes)
        {
            var ts = CheckAttribute5(attribute, site, targetIsGeneric, scope, targetDescription);
            if (ts is null) continue;
            if (seen.Contains(ts))
            {
                if (!IsStackableLintAttribute(ts))
                    _de.Report("LYR-SEM0068", Severity.Error, attribute.PathSpan,
                        $"'@{ts.Name}' sits on this declaration twice");
            }
            else
                seen.Add(ts);
            if (function is not null && attribute.Cases is { } cases && ReferenceEquals(ts, _coreMembers?.LookupLocal("Float")))
                CheckFloatFunction(attribute, cases, function);
        }
        // two hints that say opposite things, which the C compiler would refuse
        if (_coreMembers is { } core
            && seen.Any(t => ReferenceEquals(t, core.LookupLocal("AlwaysInline")))
            && attributes.FirstOrDefault(a => ReferenceEquals(_result.RefOf(a), core.LookupLocal("NoInline"))) is { } noInline)
            _de.Report("LYR-SEM0177", Severity.Error, noInline.PathSpan,
                "'@NoInline' contradicts the '@AlwaysInline' beside it — a function takes one of the two hints");
        return seen;
    }

    private static readonly string[] FloatPermissionNames = ["reassociate", "fuse", "reciprocal"];

    /// <summary><c>@Float</c> takes its permissions, each once, or <c>.exact</c> alone, on a
    /// function or a method.</summary>
    private void CheckFloatForm(AttributeNode attribute, AttributeSite site)
    {
        string? fault = null;
        if (site is not (AttributeSite.Function or AttributeSite.Method))
            fault = "sits on a function or a method";
        else if (attribute.Cases is not { Length: > 0 } cases || attribute.Fields.Length > 0)
            fault = "takes a list of names: '@Float { .reassociate, .fuse, .reciprocal }' or '@Float { .exact }'";
        else if (cases.FirstOrDefault(c => c != "exact" && !FloatPermissionNames.Contains(c)) is { } unknown)
            fault = $"has no permission '.{unknown}': '.reassociate', '.fuse', '.reciprocal' and '.exact' are all";
        else if (cases.Distinct().Count() != cases.Length)
            fault = "names each permission once";
        else if (cases.Length > 1 && cases.Contains("exact"))
            fault = "takes '.exact' alone: it is the absence of the permissions";
        if (fault is not null)
            _de.Report("LYR-SEM0246", Severity.Error, attribute.Span, $"'@Float' {fault}");
        _result.BindRef(attribute, (TypeSymbol)_coreMembers!.LookupLocal("Float")!);
    }

    private void CheckFloatFunction(AttributeNode attribute, string[] cases, FunctionDecl function)
    {
        if (function.Body is null)
        {
            _de.Report("LYR-SEM0246", Severity.Error, attribute.Span,
                "'@Float' speaks of the arithmetic written in a function, and this one has no body");
            return;
        }
        if (cases.Contains("fuse") && !cases.Contains("reassociate") && SumsProductsInALoop(function.Body, inLoop: false))
            _de.Report("LYR-SEM0247", Severity.Warning, attribute.Span,
                "'.fuse' without '.reassociate' leaves the sum in this function's loop a chain: it is no faster for it");
    }

    private static bool SumsProductsInALoop(Node node, bool inLoop)
    {
        if (inLoop && node is AssignExpr { Operator: BinaryOp.Add or BinaryOp.Sub, Value: var value }
            && value is BinaryExpr { Operator: BinaryOp.Mul })
            return true;
        var loop = inLoop || node is WhileStmt or DoWhileStmt or ForInStmt;
        return AstChildren.Of(node).Any(child => SumsProductsInALoop(child, loop));
    }

    private bool IsStackableLintAttribute(TypeSymbol ts) =>
        _coreMembers is { } core
        && (ReferenceEquals(ts, core.LookupLocal("Allow"))
            || ReferenceEquals(ts, core.LookupLocal("Warn"))
            || ReferenceEquals(ts, core.LookupLocal("Deny"))
            || ReferenceEquals(ts, core.LookupLocal("ForbidImport")));

    /// <summary>
    /// A function marked <c>@Test</c>: <c>lyric test</c> calls
    /// it from a module of its own and with nothing, so it takes no parameters, returns nothing
    /// and is not private. It may throw — an error that leaves it fails the test. A generic one is
    /// refused already, as every attribute on a generic declaration is (SEM0067).
    /// </summary>
    private void CheckTest(FunctionDecl fn, ModuleSymbol module)
    {
        string? fault = null;
        if (fn.Parameters.Length > 0)
            fault = "takes no parameters — 'lyric test' calls it with none";
        else if (module.Members.FunctionFor(fn.Name, fn) is { } symbol && !LyrType.Equal(FnTypeOf(symbol).Return, LyrType.Void))
            fault = "returns nothing — 'lyric test' has no use for a value";
        else if (fn.Visibility == VisibilityWord.Private)
            fault = "is not private — 'lyric test' calls it from a module of its own";
        if (fault is not null)
            _de.Report("LYR-SEM0154", Severity.Error, fn.NameSpan, $"a test {fault}");
    }

    /// <summary>
    /// A Lyric 5 attribute: a struct that declares a
    /// marker admitting the site (<see cref="Admitting"/>), whose value is the struct it writes —
    /// made a <c>comptime</c> site and checked as its initializer is: field names, types,
    /// defaults. One value, which the build evaluates and the runner and the warnings read. The
    /// parenthesized form fills the one field without a default.
    /// </summary>
    private TypeSymbol? CheckAttribute5(AttributeNode attribute, AttributeSite site, bool targetIsGeneric,
        SymbolTable scope, string targetDescription)
    {
        // the call sites call every member "a member": here it names the kind
        targetDescription = site switch
        {
            AttributeSite.Method => "a method",
            AttributeSite.Field => "a field",
            AttributeSite.StaticLet => "a 'static let'",
            _ => targetDescription,
        };
        var (sym, _, _) = ResolveInitPath(attribute.Path, scope, attribute.PathSpan);
        // an attribute macro's site: the expander replaces the declaration before the
        // module is checked for real; this is the pass with the sites still in
        if (sym is FunctionSymbol { IsMacro: true } or ImportBindingSymbol { Target: FunctionSymbol { IsMacro: true } }) return null;
        var written = string.Join('.', attribute.Path);
        var admitting = Admitting(site);
        if (sym is null)
        {
            Report(attribute.PathSpan, "LYR-SEM0011", $"unknown type '{written}'",
                attribute.Path is [var single] ? NameSuggestion.Note(single, NamesIn(scope, typesOnly: true), attribute.PathSpan) : null);
            foreach (var f in attribute.Fields) CheckExpr(f.Value, scope);
            return null;
        }
        if (attribute.Path is [var hidden] && _comp.PreludeMember(hidden) is TypeSymbol passed
            && !ReferenceEquals(sym, passed) && IsAttribute(passed, _coreMembers, _binding)
            && !(sym is TypeSymbol own && IsAttribute(own, _coreMembers, _binding)))
        {
            _de.Report(new Diagnostic("LYR-SEM0065", Severity.Error, attribute.PathSpan,
                $"'@{hidden}' names this module's '{hidden}', which hides the prelude's attribute and is none")
            {
                Notes = [DiagnosticNote.Help($"import the attribute under another name, 'import std.core {{ {hidden} as Std{hidden} }};', and write '@Std{hidden}'")],
            });
            foreach (var f in attribute.Fields) CheckExpr(f.Value, scope);
            return null;
        }
        // '@Float' is the interface 'std.core.Float' by its name: an instruction to the compiler
        // written as a list of names, on a function with a body.
        if (sym is TypeSymbol floats && ReferenceEquals(floats, _coreMembers?.LookupLocal("Float")))
        {
            CheckFloatForm(attribute, site);
            return floats;
        }
        if (attribute.Cases is not null)
            _de.Report("LYR-SEM0246", Severity.Error, attribute.Span,
                $"'@{string.Join('.', attribute.Path)}' is not written as a list of names; '@Float' alone is");
        if (sym is not TypeSymbol { Kind: TypeSymbolKind.Struct } ts)
        {
            _de.Report("LYR-SEM0065", Severity.Error, attribute.PathSpan,
                $"'@{written}' is not an attribute — an attribute is a struct declaring a marker, here '{admitting[0]}'");
            foreach (var f in attribute.Fields) CheckExpr(f.Value, scope);
            return null;
        }
        _result.BindRef(attribute, ts);
        if (ts.Generics.Length > 0)
        {
            _de.Report("LYR-SEM0065", Severity.Error, attribute.PathSpan,
                $"a generic type cannot be an attribute — '@{ts.Name}' would leave its type arguments to no one");
            return ts;
        }
        if (!admitting.Any(name => _coreMembers?.LookupLocal(name) is TypeSymbol marker
                                   && Satisfies(new NamedRef(ts), marker, new NamedRef(marker))))
        {
            _de.Report("LYR-SEM0065", Severity.Error, attribute.PathSpan,
                $"'@{ts.Name}' cannot sit on {targetDescription} — declare '{ts.Name}' with ':: [{admitting[0]}]', "
                + $"or a marker whose set holds it ({string.Join(", ", admitting.Skip(1))}), to allow it here");
            return ts;
        }
        // A compiler instruction says the same of every instance; data, and a test
        // or benchmark — a root the runner cannot instantiate —, still may not
        if (targetIsGeneric && !IsCompilerInstruction(ts))
            _de.Report("LYR-SEM0067", Severity.Error, attribute.PathSpan,
                "an attribute cannot sit on a generic declaration — one value would stand for every instance");

        if (ReferenceEquals(ts, _coreMembers?.LookupLocal("Layout")))
        {
            CheckLayoutForm(attribute);
            return ts;
        }
        if (ReferenceEquals(ts, _coreMembers?.LookupLocal("Packed")) || ReferenceEquals(ts, _coreMembers?.LookupLocal("Align")))
        {
            CheckShapeForm(attribute);
            return ts;
        }
        if (ReferenceEquals(ts, _coreMembers?.LookupLocal("Export")))
        {
            CheckExportForm(attribute);
            return ts;
        }

        var fields = attribute.Fields.ToList();
        if (attribute.Positional is { } positional)
        {
            var open = ((ts.Declaration as StructDecl)?.Members.OfType<FieldDecl>() ?? []).Where(f => f.Default is null).ToList();
            if (open.Count != 1 || fields.Count > 0)
            {
                _de.Report("LYR-SEM0094", Severity.Error, attribute.Span,
                    $"'@{ts.Name}' does not take a parenthesized value — the form fills the one field without a default, "
                    + (open.Count == 1 ? "and the fields are written by name here as well" : $"and '{ts.Name}' has {open.Count}"));
                CheckExpr(positional, scope);
                return ts;
            }
            fields.Add(new StructInitField(open[0].Name, positional, positional.Span) { NameSpan = positional.Span });
        }
        // The value: the struct the attribute writes, computed while the program compiles.
        var value = new ComptimeExpr(
            new StructInitExpr(attribute.Path, [], [.. fields], attribute.Span) { NameSpan = attribute.NameSpan },
            attribute.Span);
        CheckExpr(value, scope);
        _result.SetAttributeValue(attribute, value);
        return ts;
    }

    private static IEnumerable<string> Flatten(MemberExpr member) =>
        member.Target is MemberExpr inner
            ? Flatten(inner).Append(member.Member)
            : member.Target is IdentifierExpr id
                ? [id.Name, member.Member]
                : [member.Member];

}
