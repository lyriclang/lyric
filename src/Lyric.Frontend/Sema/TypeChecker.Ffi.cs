using System.Numerics;
using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
    /// <summary>
    /// A bodyless function is a NATIVE DECLARATION: the signature is written in Lyric, the
    /// implementation lives in the runtime, under that name. Reserved for the stdlib —
    /// in user code nothing could supply the body.
    /// </summary>
    /// <remarks>Interfaces are exempt: there, bodyless means abstract, and conformance checks that.
    /// <see cref="CheckMethods"/> therefore calls this for struct, class and enum only.</remarks>
    private void RequireBody(FunctionDecl fn, ModuleSymbol module)
    {
        if (fn.Body is not null || _comp.IsNative(module)) return;

        // An 'extern' declaration is the one bodyless form user code may write: the body lives
        // in C, and the linker binds it by symbol.
        if (fn.Extern is { } spec)
        {
            CheckExtern(fn, spec, module);
            return;
        }

        _de.Report("LYR-SEM0051", Severity.Error, fn.Span,
            $"'{fn.Name}' has no body; only standard-library modules may declare native functions");
    }

    /// <summary>The one foreign boundary is C: another ABI is refused where it is written.</summary>
    private void CheckExtern(FunctionDecl fn, ExternSpec spec, ModuleSymbol module)
    {
        if (spec.Abi == "C") CheckCExtern(fn, spec, module);
        else
            _de.Report("LYR-SEM0099", Severity.Error, spec.Span,
                $"unknown ABI \"{spec.Abi}\" — this compiler binds \"C\"");
    }

    /// <summary>
    /// <c>extern "C" fn add(a: int, b: int): int;</c> — the C ABI's first stage: a C function the program calls by its symbol, the function's name unless
    /// <c>= "symbol"</c> names another, with the scalars C has as they are — integers, floats,
    /// <c>bool</c> — and <c>void</c> as a return. Strings, pointers, structs and callbacks are the
    /// type table's; the checker refuses what no first-stage binding carries.
    /// </summary>
    private void CheckCExtern(FunctionDecl fn, ExternSpec spec, ModuleSymbol module)
    {
        if (spec.Symbol is { } symbol && !CIdentifier.IsMatch(symbol))
            _de.Report("LYR-SEM0099", Severity.Error, spec.Span, $"'{symbol}' is no C function's name");
        if (fn.Generics.Length > 0)
            _de.Report("LYR-SEM0099", Severity.Error, fn.Span,
                $"'{fn.Name}' is extern and cannot have type parameters — a C function is one signature");
        if (fn.Throws is not null)
            _de.Report("LYR-SEM0099", Severity.Error, fn.Throws.Span, $"'{fn.Name}' is a C function, and a C function throws nothing");
        // C's variadic arguments follow a named one: the callee finds them from it
        if (fn.CVariadic is { } dots && fn.Parameters.Length == 0)
            _de.Report("LYR-SEM0099", Severity.Error, dots,
                $"'{fn.Name}' takes C's variadic arguments, and they follow a parameter — declare the one before '...'");
        foreach (var p in fn.Parameters)
        {
            // A place (03 §2.3a) is an address of Lyric's, and C's addresses are 'Ptr's: no place
            // crosses. It was taken here once, and the lowering — which has no wire for it —
            // stopped the toolchain.
            if (p.IsPlace)
                _de.Report("LYR-SEM0099", Severity.Error, p.Span,
                    $"parameter '{p.Name}' of extern '{fn.Name}' takes a place ('&'), which does not cross into C — "
                    + "what C takes by address is a '*mut T'");
            var type = ResolveType(p.Type, module.Members);
            if (!IsStdModule(module)) WarnOfPointee(type, p.Type.Span);
            if (CFault(type, CSite.Parameter, IsStdModule(module)) is { } fault)
                _de.Report("LYR-SEM0099", Severity.Error, p.Type.Span,
                    $"parameter '{p.Name}' of extern '{fn.Name}' has type '{TypeFacts.Display(type)}', which does not "
                    + $"cross into C — {fault}");
        }
        if (fn.ReturnType is { } ret)
        {
            var type = ResolveType(ret, module.Members);
            if (!IsStdModule(module)) WarnOfPointee(type, ret.Span);
            if (CFault(type, CSite.Return, IsStdModule(module)) is { } fault)
                _de.Report("LYR-SEM0099", Severity.Error, ret.Span,
                    $"extern '{fn.Name}' returns '{TypeFacts.Display(type)}', which does not come back from C — {fault}");
        }
    }

    /// <summary>Where a type stands at C's boundary: a C function's parameter or result, or a
    /// field of a <c>@Layout(C)</c> struct.</summary>
    private enum CSite { Parameter, Return, Field }

    /// <summary>
    /// What may cross into C, and where — the one table the checker, the lowering and the
    /// specification read: <c>null</c> where the type crosses, else why not. The integers and the
    /// floats, <c>bool</c> and <c>char</c> as they are; <c>void</c> as a result; <c>std.ffi</c>'s
    /// <c>Ptr&lt;T&gt;</c> and <c>CStr</c> as C's pointers, and their optionals as the null one,
    /// a field's too; a C function's pointer and its optional as a nullable pointer everywhere; a <c>@Layout(C)</c> struct
    /// by value; an enum with <c>@Layout</c> as its integer, beside a struct's fields; an inline
    /// array as a field. A <c>string</c> crosses where a <c>CStr</c> parameter takes it, as its
    /// bytes.
    /// <para>One row more for the standard library's own C functions, which are the runtime's
    /// (<paramref name="std"/>): an object of the runtime's — a <c>string</c>, an array, an object of
    /// a class, a coroutine, or the optional of one — crosses as the runtime's pointer to it, a
    /// parameter or a result. The runtime is the one C that knows those objects.</para>
    /// </summary>
    private string? CFault(LyrType type, CSite site, bool std = false) => CFault(_comp, type, site, std);

    /// <summary>Why C's memory does not hold a value of this type, <c>null</c> where it does: the
    /// question the lowering asks of an instance, where the type the checker saw as a parameter is
    /// settled.</summary>
    internal static string? CMemoryFault(Compilation compilation, LyrType type) =>
        CFault(compilation, type, CSite.Field, std: false);

    private static string? CFault(Compilation compilation, LyrType type, CSite site, bool std)
    {
        const string table = "integers, floats, bool, char, a '*mut T', a 'CStr' and a '@Layout(C)' struct do";
        if (std && site != CSite.Field && IsRuntimeObject(type is Optional { Inner: var held } ? held : type))
            return null;
        switch (type)
        {
            case { IsError: true }:
                return null;
            case PrimitiveType { Kind: PrimitiveKind.Void }:
                return site == CSite.Return ? null : "'void' is a result's, nothing else's";
            case PrimitiveType { Kind: PrimitiveKind.String }:
                return site == CSite.Parameter
                    ? "declare the parameter 'CStr' (std.ffi): a 'string' argument crosses into it as its bytes"
                    : "a string crosses into C as a 'CStr' (std.ffi), and C's text comes back as one";
            case PrimitiveType:
                return null;
            // a pointer is one word whatever it points at; what C reads behind it is warned of where
            // it crosses (WarnOfPointee)
            case GenericInstance g when PointerTypes.IsPointer(g.Definition):
                return null;
            case NamedRef r when IsFfiType(compilation, r.Symbol, "CStr"):
                return null;
            // an optional pointer is its address, 0 for none: one word, a field's as well
            case Optional { Inner: var inner } when IsFfiPointer(compilation, inner):
                return null;
            case Optional { Inner: FnType { IsC: true } }:
                return null;
            case NamedRef r when IsOpaque(r):
                return $"'{r.Symbol.Name}' is a C type without content: nothing holds a value of it, "
                       + "it has no size and no fields";
            case NamedRef { Symbol: { Kind: TypeSymbolKind.Struct } s }:
                return LayoutOf(s) == "C" || IsUnion(s) || IsBits(s) ? null
                    : $"'{s.Name}' is laid out by the compiler; '@Layout(C)' lays it out as C does";
            case GenericInstance { Definition: { Kind: TypeSymbolKind.Struct } d }:
                return $"'{d.Name}' is generic, and '@Layout(C)' lays out one struct, not one per instance";
            case NamedRef { Symbol: { Kind: TypeSymbolKind.Enum } e }:
                if (LayoutOf(e) is null) return $"'{e.Name}' is laid out by the compiler; '@Layout(C)' or '@Layout(uint8)' makes it C's integer";
                return site == CSite.Field ? "an enum crosses as a parameter or a result; a C struct's enum field is its integer" : null;
            case NamedRef { Symbol: { Kind: TypeSymbolKind.Interface } iface }:
                if (LayoutOf(iface) != "C") return $"'{iface.Name}' is laid out by the compiler; '@Layout(C)' gives it a C vtable";
                return site == CSite.Field ? "an interface crosses as a parameter or a result; a C struct field holds a '*mut T' or 'GcHandle'" : null;
            case InlineArrayOf ia when site == CSite.Field:
                return CFault(compilation, ia.Element, CSite.Field, std: false);
            // a C function's pointer is one word, wherever C holds it
            case FnType { IsC: true }:
                return null;
            case FnType:
                return "a Lyric function value holds its environment; C's function pointer is an 'extern \"C\" fn(…) -> T', "
                       + "which a function or a lambda that captures nothing becomes";
            default:
                return table;
        }
    }

    /// <summary>
    /// Warns where a pointer crosses into C and points at what C does not hold: C reads that memory
    /// by C's rules, and only what C holds is laid out so that it may. It was taken without a word
    /// before pointees were asked, so it is a warning of an edition's here and no refusal.
    ///
    /// <para>Nothing is said of a pointer at <c>void</c>, at a C type without content or at a struct
    /// without a field — handles, behind which C reads nothing of Lyric's — nor of a type parameter,
    /// which is not yet a type.</para>
    /// </summary>
    private void WarnOfPointee(LyrType type, Span span)
    {
        while (type is Optional { Inner: var held }) type = held;
        if (type is not GenericInstance { Arguments: [var pointee] } pointer || !PointerTypes.IsPointer(pointer.Definition))
            return;
        if (IsFfiPointer(pointee is Optional { Inner: var inner } ? inner : pointee))
        {
            WarnOfPointee(pointee, span);
            return;
        }
        if (pointee.IsError || MentionsTypeParam(pointee) || IsOpaque(pointee) || HasNoField(pointee)
            || pointee is PrimitiveType { Kind: PrimitiveKind.Void }
            // an '@Layout' enum is C's integer, and an '@Layout(C)' interface is a C vtable
            || pointee is NamedRef { Symbol: { Kind: TypeSymbolKind.Enum or TypeSymbolKind.Interface } named }
            && LayoutOf(named) is not null)
            return;
        if (CFault(pointee, CSite.Field) is not { } fault) return;
        _de.Report("LYR-SEM0214", Severity.Warning, span,
            $"C reads a '{TypeFacts.Display(pointee)}' behind this pointer, and {fault}; or declare a '*void' here "
            + "and hand it 'cast<void>()'. An edition after 5 refuses this");
    }

    /// <summary>Whether <paramref name="type"/> is a struct that declares no field.</summary>
    private static bool HasNoField(LyrType type)
    {
        var symbol = type switch
        {
            NamedRef named => named.Symbol,
            GenericInstance instance => instance.Definition,
            _ => null,
        };
        return symbol is { Kind: TypeSymbolKind.Struct, Declaration: StructDecl declared }
               && !declared.Members.OfType<FieldDecl>().Any();
    }

    /// <summary>
    /// Why raw memory does not hold a value of this type, <c>null</c> where it does. The collector
    /// does not look into raw memory, so the one thing that may not lie there is a reference to what
    /// it manages; the compiler's own layout is otherwise as good as C's, and only Lyric reads it.
    /// What C reads is asked separately (<see cref="CFault(LyrType, CSite, bool)"/>).
    /// </summary>
    private string? RawFault(LyrType type, string path = "", HashSet<TypeSymbol>? within = null, bool declared = false)
    {
        // Asked for 'Plain', a type parameter answers by its bound and a struct or an enum by what
        // it declares; raw memory asks neither, and checks a generic body's types where they are known.
        if (type.IsError || (!declared && MentionsTypeParam(type)) || IsFfiPointer(type)) return null;
        var at = path.Length == 0 ? "it" : $"its '{path}'";
        string Managed() => $"{at} is a '{TypeFacts.Display(type)}', which the collector manages";
        string Under(string part) => path.Length == 0 ? part : $"{path}.{part}";
        switch (type)
        {
            case PrimitiveType { Kind: PrimitiveKind.String }:
                return Managed();
            case PrimitiveType { Kind: PrimitiveKind.Void }:
                return "'void' has no value";
            case PrimitiveType or FnType { IsC: true }:
                return null;
            case NamedRef r when IsOpaque(r):
                return $"'{r.Symbol.Name}' is a C type without content: nothing holds a value of it, "
                       + "it has no size and no fields";
            case NeverType when declared:
                return null;
            case TypeParamType or AssocOf when declared:
                return SatisfiesOnce(type, _plain!, new NamedRef(_plain!))
                    ? null
                    : $"{at} is a '{TypeFacts.Display(type)}', which no bound holds to 'Plain' — write '{TypeFacts.Display(type)} :: [Plain]'";
            case Optional { Inner: var held }:
                return RawFault(held, path, within, declared);
            case InlineArrayOf ia:
                return RawFault(ia.Element, path, within, declared);
            case TupleOf tuple:
                for (var i = 0; i < tuple.Elements.Length; i++)
                    if (RawFault(tuple.Elements[i], Under($"{i}"), within, declared) is { } fault) return fault;
                return null;
        }

        if (TypeFacts.SymbolOf(type) is not { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Enum } symbol)
            return declared && TypeFacts.SymbolOf(type) is { Name: "GcHandle" } handle && IsFfiType(_comp, handle, "GcHandle")
                ? $"{Managed()}: keep its 'asPtr()' instead, and make the handle again with 'GcHandle.from'"
                : Managed();
        if (declared && !IsPlainByItself(symbol))
        {
            if (SatisfiesOnce(type, _plain!, new NamedRef(_plain!))) return null;
            // what it holds says more than that it does not declare the trait
            return RawFault(type, path, within)
                   ?? $"{at} is a '{TypeFacts.Display(type)}', which does not declare ':: [Plain]'";
        }
        within ??= new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance);
        // a type that holds itself by value is refused where it is declared
        if (!within.Add(symbol)) return null;
        foreach (var (part, held) in NamedParts(symbol, type))
            if (RawFault(held, Under(part), within, declared) is { } fault) return fault;
        within.Remove(symbol);
        return null;
    }

    /// <summary>What a value of a struct or an enum holds, each with the name a message writes: a
    /// field, or a variant and its field.</summary>
    private IEnumerable<(string Name, LyrType Type)> NamedParts(TypeSymbol symbol, LyrType instance)
    {
        var subst = instance is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        LyrType Of(LyrType t) => instance is GenericInstance ? Substitute(t, subst) : t;
        switch (symbol.Declaration)
        {
            case StructDecl:
                foreach (var field in symbol.Members.Symbols.OfType<FieldSymbol>())
                    yield return (field.Name, Of(FieldType(field)));
                break;
            case EnumDecl e:
                foreach (var variant in e.Variants)
                {
                    var tuple = variant.TupleFields ?? [];
                    for (var i = 0; i < tuple.Length; i++)
                        yield return ($"{variant.Name}.{i}", Of(ResolveType(tuple[i], symbol.Members)));
                    foreach (var field in variant.StructFields ?? [])
                        yield return ($"{variant.Name}.{field.Name}", Of(ResolveType(field.Type, symbol.Members)));
                }
                break;
        }
    }

    /// <summary>
    /// <c>extern "C" fn(int) -&gt; int</c>: a pointer to a C function, which C calls and which Lyric
    /// calls as C's. Its parameters and its result cross as a C function's do; it throws nothing
    /// and takes no place. The ABI is C's, the one boundary.
    /// </summary>
    private LyrType ResolveCFunctionType(FunctionType f, string abi, LyrType[] parameters, LyrType result)
    {
        if (abi != "C")
        {
            _de.Report("LYR-SEM0099", Severity.Error, f.AbiSpan, $"unknown ABI \"{abi}\" — this compiler binds \"C\"");
            return LyrType.Error;
        }
        if (f.Throws is { } thrown)
            _de.Report("LYR-SEM0099", Severity.Error, thrown.Span, "a C function throws nothing — its type has no 'throws'");
        if (f.Places.Contains(true))
            _de.Report("LYR-SEM0099", Severity.Error, f.Span,
                "a place does not cross into C — what C takes by address is a '*mut T'");
        for (var i = 0; i < parameters.Length; i++)
            WarnOfPointee(parameters[i], f.Parameters[i].Span);
        WarnOfPointee(result, f.ReturnType.Span);
        for (var i = 0; i < parameters.Length; i++)
            if (CFault(parameters[i], CSite.Parameter) is { } fault)
                _de.Report("LYR-SEM0099", Severity.Error, f.Parameters[i].Span,
                    $"a C function's parameter of type '{TypeFacts.Display(parameters[i])}' does not cross into C — {fault}");
        if (CFault(result, CSite.Return) is { } returned)
            _de.Report("LYR-SEM0099", Severity.Error, f.ReturnType.Span,
                $"a C function's result of type '{TypeFacts.Display(result)}' does not come back from C — {returned}");
        return new FnType(parameters, result) { IsC = true };
    }

    /// <summary>A module of the standard library, whose C functions are the runtime's.</summary>
    private static bool IsStdModule(ModuleSymbol module) => module.Path is ["std", ..];

    /// <summary>An object the runtime holds and knows: a <c>string</c>, an array, an object of a
    /// class, a coroutine — what std's C functions take and give as the runtime's pointer.</summary>
    private static bool IsRuntimeObject(LyrType type) => type is PrimitiveType { Kind: PrimitiveKind.String }
        or ArrayOf or CoroutineOf
        or NamedRef { Symbol.Kind: TypeSymbolKind.Class } or GenericInstance { Definition.Kind: TypeSymbolKind.Class };

    /// <summary>Is this <c>std.ffi</c>'s type of this name?</summary>
    private bool IsFfiType(TypeSymbol symbol, string name) => IsFfiType(_comp, symbol, name);

    private static bool IsFfiType(Compilation compilation, TypeSymbol symbol, string name) =>
        compilation.FindModule(["std", "ffi"])?.Members.LookupLocal(name) is TypeSymbol ffi && ReferenceEquals(symbol, ffi);

    /// <summary>A raw pointer or a <c>CStr</c>: what C holds by address.</summary>
    private bool IsFfiPointer(LyrType type) => IsFfiPointer(_comp, type);

    private static bool IsFfiPointer(Compilation compilation, LyrType type) =>
        type is GenericInstance g && PointerTypes.IsPointer(g.Definition)
        || type is NamedRef r && IsFfiType(compilation, r.Symbol, "CStr");

    /// <summary>The forms <c>@Layout</c> takes: C's own, or an enum's integer type.</summary>
    private static readonly string[] LayoutForms =
        ["C", "int8", "int16", "int32", "int64", "int", "uint8", "uint16", "uint32", "uint64", "uint"];

    /// <summary>What <c>@Layout</c> says of a type — <c>"C"</c> or an integer type — or <c>null</c>
    /// where it stands not, read off the declaration by its path: an unchecked declaration elsewhere
    /// answers too.</summary>
    private static string? LayoutOf(TypeSymbol type)
    {
        var attributes = type.Declaration switch
        {
            StructDecl s => s.Attributes,
            EnumDecl e => e.Attributes,
            ClassDecl c => c.Attributes,
            InterfaceDecl i => i.Attributes,
            _ => [],
        };
        return attributes.FirstOrDefault(a => a.Path is ["Layout"])?.Positional is IdentifierExpr { Name: var form }
               && LayoutForms.Contains(form) ? form : null;
    }

    internal static bool IsUnion(TypeSymbol type) => type.Declaration is StructDecl { IsUnion: true };

    /// <summary>A union is C's: it lists no interfaces and no type parameters, and each of its
    /// fields is what C holds, since a read takes whatever bytes lie there.</summary>
    private void CheckUnion(TypeSymbol type)
    {
        if (type.Declaration is not StructDecl { IsUnion: true } union) return;
        void Refuse(Span at, string what) => _de.Report("LYR-SEM0099", Severity.Error, at, $"'union {type.Name}' {what}");
        if (union.Generics.Length > 0) Refuse(union.NameSpan, "is generic: a union lays out one type");
        if (union.Interfaces.Length > 0)
            Refuse(union.Interfaces[0].Span, "lists an interface: nothing knows which field it holds");
        if (ShapeOf(type).Packed) Refuse(union.NameSpan, "is '@Packed': its fields lie on one another already");
        var fields = union.Members.OfType<FieldDecl>().ToArray();
        if (fields.Length == 0) Refuse(union.NameSpan, "has no field");
        foreach (var field in fields)
        {
            if (field.Default is { } fallback) Refuse(fallback.Span, "gives no field a default: a value holds one field");
            if (type.Members.LookupLocal(field.Name) is FieldSymbol held) WarnOfPointee(FieldType(held), field.Type.Span);
            if (type.Members.LookupLocal(field.Name) is FieldSymbol symbol
                && CFault(FieldType(symbol), CSite.Field) is { } fault)
                Refuse(field.Type.Span, $"holds no '{TypeFacts.Display(FieldType(symbol))}' — {fault}");
        }
    }

    /// <summary>The largest <c>@Align</c>: what the collector's heap aligns an object to, so that
    /// a struct is aligned wherever it is held.</summary>
    private const int LargestAlignment = 16;

    /// <summary>What <c>@Packed</c> and <c>@Align(n)</c> say of a type: whether it has no padding,
    /// and the alignment asked for, 0 for none.</summary>
    internal static (bool Packed, int Align) ShapeOf(TypeSymbol type)
    {
        if (type.Declaration is not StructDecl s) return (false, 0);
        var align = s.Attributes.FirstOrDefault(a => a.Path is ["Align"])?.Positional is { } written
                    && AlignmentIn(written) is { } n ? n : 0;
        return (s.Attributes.Any(a => a.Path is ["Packed"]), align);
    }

    private static int? AlignmentIn(Expr written) =>
        written is IntLiteralExpr { Value: > 0 and <= LargestAlignment } literal
        && System.Numerics.BitOperations.IsPow2((long)literal.Value) ? (int)literal.Value : null;

    private void CheckShapeForm(AttributeNode attribute)
    {
        var fits = attribute.Path is ["Packed"]
            ? attribute.Positional is null && attribute.Fields.Length == 0
            : attribute.Positional is { } written && attribute.Fields.Length == 0 && AlignmentIn(written) is not null;
        if (!fits)
            _de.Report("LYR-SEM0099", Severity.Error, attribute.Span, attribute.Path is ["Packed"]
                ? "'@Packed' takes no value"
                : $"'@Align' takes a power of two up to {LargestAlignment}, what the collector's heap gives every value: '@Align(8)'");
    }

    /// <summary>
    /// <c>@Packed</c> and <c>@Align</c> lay out one struct. A packed field lies wherever the one
    /// before ends, so it is one that may lie anywhere: a single value the machine loads from any
    /// address, or a thing of bytes. A reference never is: the collector reads them aligned.
    /// </summary>
    private void CheckShape(TypeSymbol type, AttributeNode[] attributes)
    {
        foreach (var attribute in attributes)
        {
            if (attribute.Path is not (["Packed"] or ["Align"])) continue;
            if (type.Kind != TypeSymbolKind.Struct || type.Generics.Length > 0)
                _de.Report("LYR-SEM0099", Severity.Error, attribute.Span,
                    $"'@{attribute.Path[0]}' lays out one struct, and '{type.Name}' is "
                    + (type.Generics.Length > 0 ? "generic" : "none"));
        }
        if (type.Kind != TypeSymbolKind.Struct || !ShapeOf(type).Packed) return;
        foreach (var field in (type.Declaration as StructDecl)!.Members.OfType<FieldDecl>())
            if (type.Members.LookupLocal(field.Name) is FieldSymbol symbol && !MayLieAnywhere(FieldType(symbol)))
                _de.Report("LYR-SEM0099", Severity.Error, field.Type.Span,
                    $"a '@Packed' struct holds no '{TypeFacts.Display(FieldType(symbol))}': a number, a bool, a char, "
                    + "a raw pointer, an '@Layout' enum, another '@Packed' struct or an inline array of bytes lies "
                    + "at any address");
    }

    private bool MayLieAnywhere(LyrType type) => type switch
    {
        { IsError: true } => true,
        PrimitiveType { Kind: not (PrimitiveKind.String or PrimitiveKind.Void) } => true,
        InlineArrayOf ia => AlignmentOfBytes(ia.Element),
        NamedRef { Symbol: { Kind: TypeSymbolKind.Enum } e } => LayoutOf(e) is not null,
        NamedRef { Symbol: { Kind: TypeSymbolKind.Struct } s } => ShapeOf(s).Packed,
        FnType { IsC: true } or Optional { Inner: FnType { IsC: true } } => true,
        Optional { Inner: var inner } => IsFfiPointer(inner),
        _ => IsFfiPointer(type),
    };

    /// <summary>Whether a value of the type is aligned to one byte.</summary>
    internal static bool AlignmentOfBytes(LyrType type) => type switch
    {
        PrimitiveType { Kind: PrimitiveKind.Int8 or PrimitiveKind.Uint8 or PrimitiveKind.Bool } => true,
        InlineArrayOf ia => AlignmentOfBytes(ia.Element),
        NamedRef { Symbol: { Kind: TypeSymbolKind.Struct } s } => ShapeOf(s) is (true, 0 or 1),
        _ => false,
    };

    /// <summary><c>@Layout(C)</c> and <c>@Layout(uint8)</c>: the form the attribute takes, a name
    /// as <c>@callerExpr</c>'s is.</summary>
    private void CheckLayoutForm(AttributeNode attribute)
    {
        if (attribute.Positional is IdentifierExpr { Name: var form } && LayoutForms.Contains(form) && attribute.Fields.Length == 0)
            return;
        _de.Report("LYR-SEM0099", Severity.Error, attribute.Span,
            "'@Layout' takes C's layout or an enum's integer type: '@Layout(C)', '@Layout(uint8)'");
    }

    /// <summary>
    /// A type that says <c>@Layout</c>: a struct's fields each cross as a field, in the order
    /// they are written; an enum has no payload, and its integer holds every variant. A class is
    /// an object and never C's; a generic type is one per instance.
    /// </summary>
    private void CheckLayout(TypeSymbol type)
    {
        var attribute = type.Declaration switch
        {
            StructDecl s => s.Attributes,
            EnumDecl e => e.Attributes,
            ClassDecl c => c.Attributes,
            InterfaceDecl i => i.Attributes,
            _ => [],
        };
        CheckShape(type, attribute);
        CheckUnion(type);
        CheckBits(type);
        var layout = attribute.FirstOrDefault(a => a.Path is ["Layout"]);
        // a variant's integer is C's: only an enum C holds as one has it
        if ((layout is null || LayoutOf(type) is null) && type.Declaration is EnumDecl plain)
            foreach (var variant in plain.Variants)
                if (variant.Value is { } written)
                    _de.Report("LYR-SEM0099", Severity.Error, written.Span,
                        $"variant '{variant.Name}' is given an integer, which C holds for it — only an enum with '@Layout' is C's integer");
        if (layout is null || LayoutOf(type) is not { } form) return;
        if (type.Kind == TypeSymbolKind.Class)
        {
            _de.Report("LYR-SEM0099", Severity.Error, layout.Span,
                $"'{type.Name}' is a class, an object behind its header — '@Layout' lays out a struct, an enum, or an interface");
            return;
        }
        if (type.Generics.Length > 0)
        {
            _de.Report("LYR-SEM0099", Severity.Error, layout.Span,
                $"'{type.Name}' is generic — '@Layout' lays out one type, not one per instance");
            return;
        }
        if (type.Kind == TypeSymbolKind.Interface)
        {
            var ifaceDecl = (InterfaceDecl)type.Declaration!;
            if (form != "C")
                _de.Report("LYR-SEM0099", Severity.Error, layout.Span,
                    $"'@Layout({form})' makes an enum an integer — an interface is laid out as C's vtable, '@Layout(C)'");
            if (ifaceDecl.Interfaces.Length > 0)
                _de.Report("LYR-SEM0099", Severity.Error, layout.Span,
                    $"@Layout(C) interface '{type.Name}' cannot extend super-interfaces");
            if (ifaceDecl.Types.Length > 0)
                _de.Report("LYR-SEM0099", Severity.Error, layout.Span,
                    $"@Layout(C) interface '{type.Name}' cannot declare associated types");
            var seenMethods = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in ifaceDecl.Members)
            {
                if (member.IsPrivateHelper) continue;
                if (member.IsStatic)
                {
                    _de.Report("LYR-SEM0099", Severity.Error, member.NameSpan,
                        $"method '{member.Name}' of '@Layout(C)' interface '{type.Name}' cannot be static");
                    continue;
                }
                if (member.Generics.Length > 0)
                {
                    _de.Report("LYR-SEM0099", Severity.Error, member.NameSpan,
                        $"method '{member.Name}' of '@Layout(C)' interface '{type.Name}' cannot be generic");
                    continue;
                }
                if (member.Throws is not null)
                {
                    _de.Report("LYR-SEM0099", Severity.Error, member.Throws.Span,
                        $"method '{member.Name}' of '@Layout(C)' interface '{type.Name}' cannot declare 'throws'");
                }
                if (!seenMethods.Add(member.Name))
                {
                    _de.Report("LYR-SEM0099", Severity.Error, member.NameSpan,
                        $"method '{member.Name}' of '@Layout(C)' interface '{type.Name}' cannot be overloaded");
                }
                if (type.Members.LookupLocal(member.Name) is not FunctionSymbol fnSym) continue;
                foreach (var p in member.Parameters)
                {
                    if (p.IsPlace)
                        _de.Report("LYR-SEM0099", Severity.Error, p.Span,
                            $"parameter '{p.Name}' of '@Layout(C)' method '{member.Name}' cannot take '&'");
                    var pt = ResolveType(p.Type, type.Members);
                    WarnOfPointee(pt, p.Type.Span);
                    if (CFault(pt, CSite.Parameter) is { } pFault)
                        _de.Report("LYR-SEM0099", Severity.Error, p.Type.Span,
                            $"parameter '{p.Name}' of '@Layout(C)' interface '{type.Name}.{member.Name}' has type '{TypeFacts.Display(pt)}', "
                            + $"which C does not hold — {pFault}");
                }
                var rt = member.ReturnType is { } retNode ? ResolveType(retNode, type.Members) : LyrType.Void;
                if (member.ReturnType is not null) WarnOfPointee(rt, member.ReturnType.Span);
                if (member.ReturnType is not null && CFault(rt, CSite.Return) is { } rFault)
                    _de.Report("LYR-SEM0099", Severity.Error, member.ReturnType.Span,
                        $"return type of '@Layout(C)' interface '{type.Name}.{member.Name}' is '{TypeFacts.Display(rt)}', "
                        + $"which C does not hold — {rFault}");
            }
            return;
        }
        if (type.Kind == TypeSymbolKind.Struct)
        {
            if (form != "C")
                _de.Report("LYR-SEM0099", Severity.Error, layout.Span,
                    $"'@Layout({form})' makes an enum an integer — a struct is laid out as C's, '@Layout(C)'");
            foreach (var field in (type.Declaration as StructDecl)!.Members.OfType<FieldDecl>())
            {
                if (type.Members.LookupLocal(field.Name) is not FieldSymbol fs) continue;
                var fieldType = FieldType(fs);
                WarnOfPointee(fieldType, field.Type.Span);
                if (CFault(fieldType, CSite.Field) is { } fault)
                    _de.Report("LYR-SEM0099", Severity.Error, field.Type.Span,
                        $"field '{field.Name}' of '@Layout(C)' struct '{type.Name}' has type '{TypeFacts.Display(fieldType)}', "
                        + $"which C does not hold — {fault}");
            }
            return;
        }
        var declared = (EnumDecl)type.Declaration!;
        foreach (var variant in declared.Variants)
            if (variant.TupleFields is { Length: > 0 } || variant.StructFields is { Length: > 0 })
                _de.Report("LYR-SEM0099", Severity.Error, variant.Span,
                    $"variant '{variant.Name}' carries a payload — an enum with '@Layout' is C's integer, one per variant");
        var (min, max) = IntegerRange(form);
        var values = LayoutValues(declared);
        var seen = new Dictionary<BigInteger, string>();
        for (var i = 0; i < values.Length; i++)
        {
            var variant = declared.Variants[i];
            var at = variant.Value?.Span ?? variant.NameSpan;
            if (values[i] is not { } value)
            {
                // where the value is not written, it follows one that could not be read: said there
                if (variant.Value is { } written)
                    _de.Report("LYR-SEM0099", Severity.Error, written.Span,
                        $"variant '{variant.Name}' is given no integer literal — C's integer for it is written as one: '4', '-1', '0x10'");
                continue;
            }
            if (value < min || value > max)
                _de.Report("LYR-SEM0099", Severity.Error, at,
                    variant.Value is null
                        ? $"variant '{variant.Name}' is {value}, one more than the variant before, and '{form}' holds {min} to {max}"
                        : $"variant '{variant.Name}' is {value}, and '{form}' holds {min} to {max}");
            else if (!seen.TryAdd(value, variant.Name))
                _de.Report("LYR-SEM0099", Severity.Error, at,
                    $"variant '{variant.Name}' is {value}, as '{seen[value]}' is — each variant is its own integer, so C's integer names one");
        }
    }

    /// <summary>The integers <c>@Layout(form)</c> holds: C's <c>int</c> for <c>C</c>.</summary>
    private static (BigInteger Min, BigInteger Max) IntegerRange(string form) => form switch
    {
        "int8" => (sbyte.MinValue, sbyte.MaxValue), "uint8" => (0, byte.MaxValue),
        "int16" => (short.MinValue, short.MaxValue), "uint16" => (0, ushort.MaxValue),
        "uint32" => (0, uint.MaxValue), "int" or "int64" => (long.MinValue, long.MaxValue),
        "uint" or "uint64" => (0, ulong.MaxValue),
        _ => (int.MinValue, int.MaxValue),
    };

    /// <summary>
    /// The integer C holds for each variant of an enum with <c>@Layout</c>, numbered as C numbers an
    /// enum's constants: the integer written after <c>=</c>, else one more than the variant before,
    /// the first 0. <c>null</c> where it is written as no integer literal, or follows one that is.
    /// </summary>
    internal static BigInteger?[] LayoutValues(EnumDecl declared)
    {
        var values = new BigInteger?[declared.Variants.Length];
        BigInteger? next = 0;
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = declared.Variants[i].Value is { } written ? IntegerOf(written) : next;
            next = values[i] + 1;
        }
        return values;
    }

    private static BigInteger? IntegerOf(Expr written) => written switch
    {
        IntLiteralExpr { Suffix: null } literal => literal.Value,
        UnaryExpr { Operator: UnaryOp.Neg, Operand: IntLiteralExpr { Suffix: null } literal } => -(BigInteger)literal.Value,
        _ => null,
    };

    /// <summary><c>@Export</c> and <c>@Export("c_name")</c>: a bare one, or the symbol as a string
    /// written out — the header and the linker read it before anything is computed.</summary>
    private void CheckExportForm(AttributeNode attribute)
    {
        if (attribute.Fields.Length == 0 && attribute.Positional is null or StringLiteralExpr) return;
        _de.Report("LYR-SEM0099", Severity.Error, attribute.Span,
            "'@Export' takes the C symbol as a string written out, '@Export(\"geo_area\")', or nothing for the function's own name");
    }

    /// <summary>The symbols the program exports, each with where it was claimed: two functions
    /// cannot both be one symbol.</summary>
    private readonly Dictionary<string, Span> _exportSymbols = new(StringComparer.Ordinal);

    /// <summary>
    /// <c>@Export("geo_area") pub fn area(…)</c>: a function C calls by a symbol. It has a body
    /// and one signature — <c>pub</c>, no type parameters, not <c>inline</c> —, and what it takes and
    /// gives crosses as for a C function the program calls (<see cref="CFault"/>), the other way:
    /// a <c>string</c> is no parameter here, C's text comes in as a <c>CStr</c>. It may throw; C
    /// then gets <c>LyrStatus</c>. Its declaration in C, and the types that declaration names, go
    /// into the header the library carries.
    /// </summary>
    private void CheckExport(FunctionDecl fn, AttributeNode export, ModuleSymbol module)
    {
        // a function is one export, however often a declaration is checked
        if (_result.Exports.Exists(e => ReferenceEquals(e.Function, fn))) return;
        var symbol = (export.Positional as StringLiteralExpr)?.Value ?? fn.Name;
        var faults = 0;
        void Refuse(Span span, string message)
        {
            _de.Report("LYR-SEM0099", Severity.Error, span, message);
            faults++;
        }
        if (!CIdentifier.IsMatch(symbol)) Refuse(export.Span, $"'{symbol}' is no C function's name");
        else if (symbol.StartsWith("lyr_", StringComparison.Ordinal) || symbol.StartsWith("LYR_", StringComparison.Ordinal))
            Refuse(export.Span, $"'{symbol}' begins as the runtime's own names do ('lyr_') — name the export otherwise");
        else if (_exportSymbols.TryGetValue(symbol, out var first) && first != export.Span)
            Refuse(export.Span, $"'{symbol}' is exported already by another function — one C symbol is one function");
        else { _exportSymbols[symbol] = export.Span; _result.ExportSymbols.Add(new ExportClaim(symbol, export.Span)); }
        if (fn.Body is null) Refuse(fn.NameSpan, $"'{fn.Name}' has no body to export — an export is a Lyric function C calls");
        if (!fn.IsPublic) Refuse(fn.NameSpan, $"'{fn.Name}' is exported, and an export is 'pub': C calls it from outside every module");
        if (fn.Generics.Length > 0) Refuse(fn.NameSpan, $"'{fn.Name}' is generic — an export is one signature, and C has no type arguments");
        if (fn.IsInline) Refuse(fn.NameSpan, $"'{fn.Name}' is 'inline', set in place at every call — an export is a function C calls");
        if (fn.IsMacro) Refuse(fn.NameSpan, $"'{fn.Name}' is a macro, which runs while the program compiles — C cannot call it");
        var parameters = new List<LyrType>();
        foreach (var p in fn.Parameters)
        {
            var type = ResolveType(p.Type, module.Members);
            parameters.Add(type);
            WarnOfPointee(type, p.Type.Span);
            if (p.IsPlace)
                Refuse(p.Span, $"parameter '{p.Name}' of export '{fn.Name}' takes a place ('&'), which C cannot hand — what C hands by address is a '*mut T'");
            else if (type is PrimitiveType { Kind: PrimitiveKind.String })
                Refuse(p.Type.Span, $"parameter '{p.Name}' of export '{fn.Name}' is a 'string', and C hands its text as a 'CStr' (std.ffi) — "
                                    + "declare it so, and 'toString()' copies it");
            else if (CFault(type, CSite.Parameter) is { } fault)
                Refuse(p.Type.Span, $"parameter '{p.Name}' of export '{fn.Name}' has type '{TypeFacts.Display(type)}', which C cannot hand — {fault}");
        }
        var result = fn.ReturnType is { } written ? ResolveType(written, module.Members) : LyrType.Void;
        if (fn.ReturnType is { } crossing) WarnOfPointee(result, crossing.Span);
        if (fn.ReturnType is { } returned && CFault(result, CSite.Return) is { } resultFault)
            Refuse(returned.Span, $"export '{fn.Name}' returns '{TypeFacts.Display(result)}', which C cannot take — {resultFault}");
        if (faults > 0 || parameters.Concat([result]).Any(t => t.IsError)) return;

        // every exporting module writes the types its declarations name, so that each is an asker of them; the
        // result keeps the first text of each
        if (!ReferenceEquals(_headerModule, module))
        {
            _headerTypes.Clear();
            _headerTypesDone.Clear();
            _headerModule = module;
        }

        // its declaration as C reads it: the parameters by their names, a throwing export's result
        // through the last one
        var names = fn.Parameters.Select(p => CHeaderName(p.Name)).ToList();
        var declared = parameters.Select((t, i) => CDeclarator(t, names[i])).ToList();
        string declaration;
        if (fn.Throws is not null)
        {
            if (result is not PrimitiveType { Kind: PrimitiveKind.Void }) declared.Add(CDeclarator(result, "*lyr_out"));
            declaration = $"LyrStatus {symbol}({(declared.Count == 0 ? "void" : string.Join(", ", declared))})";
        }
        else declaration = CDeclarator(result, $"{symbol}({(declared.Count == 0 ? "void" : string.Join(", ", declared))})");
        _result.Exports.Add(new CExport(fn, symbol, declaration));
    }

    /// <summary>C's keywords, which a parameter's name in the header is not.</summary>
    private static readonly HashSet<string> CKeywords =
    [
        "auto", "break", "case", "char", "const", "continue", "default", "do", "double", "else", "enum", "extern",
        "float", "for", "goto", "if", "inline", "int", "long", "register", "restrict", "return", "short", "signed",
        "sizeof", "static", "struct", "switch", "typedef", "union", "unsigned", "void", "volatile", "while",
        "bool", "true", "false",
    ];

    private static string CHeaderName(string name) => CKeywords.Contains(name) || name.StartsWith("lyr_", StringComparison.Ordinal) ? name + "_" : name;

    /// <summary>
    /// The C declaration of <paramref name="inner"/> — a name, a pointer to it, a function's head —
    /// of a type that crosses (<see cref="CFault"/>): C's integer of each width, <c>bool</c>, a
    /// <c>char</c> as its scalar value; a <c>Ptr&lt;T&gt;</c> as <c>T *</c> (<c>void *</c> where C
    /// has no name for <c>T</c>), a <c>CStr</c> as <c>const char *</c>, either's optional alike; a
    /// C function's pointer in C's form; a <c>@Layout</c> type by the name the header defines it
    /// under, its module's path and its own (<c>geo_Point</c>).
    /// </summary>
    private string CDeclarator(LyrType type, string inner)
    {
        string Named(string c) => inner.Length == 0 ? c : $"{c} {inner}";
        switch (type)
        {
            case PrimitiveType { Kind: var kind }:
                return Named(kind switch
                {
                    PrimitiveKind.Int => "int64_t", PrimitiveKind.Uint => "uint64_t",
                    PrimitiveKind.Int8 => "int8_t", PrimitiveKind.Int16 => "int16_t", PrimitiveKind.Int32 => "int32_t",
                    PrimitiveKind.Uint8 => "uint8_t", PrimitiveKind.Uint16 => "uint16_t", PrimitiveKind.Uint32 => "uint32_t",
                    PrimitiveKind.Float => "double", PrimitiveKind.Float32 => "float",
                    PrimitiveKind.Bool => "bool", PrimitiveKind.Char => "uint32_t",
                    _ => "void",
                });
            case Optional { Inner: var held }:
                return CDeclarator(held, inner);
            case GenericInstance g when PointerTypes.TryRead(g, out var target, out var writes):
                var pointee = CFault(target, CSite.Field) is null && target is not FnType ? target : LyrType.Void;
                // 'const' stands behind what it qualifies, so that a pointer to a pointer reads right
                return CDeclarator(pointee, (writes ? "*" : "const *") + inner);
            case NamedRef r when IsFfiType(r.Symbol, "CStr"):
                return Named("const char *").Replace("* ", "*");
            case FnType f:
                var parameters = f.Parameters.Length == 0 ? "void" : string.Join(", ", f.Parameters.Select(p => CDeclarator(p, "")));
                return CDeclarator(f.Return, $"(*{inner})({parameters})");
            case InlineArrayOf ia:
                return CDeclarator(ia.Element, $"{inner}[{ia.Length}]");
            case NamedRef { Symbol: var s }:
                return Named(CHeaderType(s));
            default:
                return Named("void");
        }
    }

    /// <summary>A <c>@Layout</c> type's name in the header, its definition added to the header's
    /// types — after every type its fields name, a type through a pointer only declared ahead.</summary>
    private string CHeaderType(TypeSymbol type)
    {
        var name = $"{string.Join('_', ModuleOfType(type))}_{type.Name}".TrimStart('_');
        // a struct whose fields are still being written — through a pointer to itself — by its tag
        if (!_headerTypes.Add(type))
            return type.Kind == TypeSymbolKind.Struct && !_headerTypesDone.Contains(type) ? $"struct {name}" : name;
        if (type.Kind == TypeSymbolKind.Enum && type.Declaration is EnumDecl declared)
        {
            var values = LayoutValues(declared);
            var constants = string.Join(", ", declared.Variants.Select((v, i) => $"{name}_{v.Name} = {values[i] ?? i}"));
            var definition = LayoutOf(type) == "C"
                ? $"typedef enum {name} {{ {constants} }} {name};"
                : $"typedef {CDeclarator(new PrimitiveType(LayoutKind(LayoutOf(type)!)), "")} {name};\nenum {{ {constants} }};";
            _result.CHeaderTypes.AddDistinct(name, definition);
            return name;
        }
        if (type.Kind == TypeSymbolKind.Interface && type.Declaration is InterfaceDecl idecl)
        {
            _result.CHeaderTypes.AddDistinct($"{name} ahead", $"typedef struct {name} {name};");
            var slots = new List<string> { "    const void *desc;" };
            foreach (var member in idecl.Members)
            {
                if (member.IsPrivateHelper || member.IsStatic || member.Generics.Length > 0) continue;
                var mParams = new List<string> { $"{name} self" };
                foreach (var p in member.Parameters)
                    mParams.Add(CDeclarator(ResolveType(p.Type, type.Members), CHeaderName(p.Name)));
                var rType = member.ReturnType is { } retNode ? ResolveType(retNode, type.Members) : LyrType.Void;
                slots.Add($"    {CDeclarator(rType, $"(*{CHeaderName(member.Name)})({string.Join(", ", mParams)})")};");
            }
            _result.CHeaderTypes.AddDistinct(name,
                $"typedef struct {name}_vtable {{\n{string.Join('\n', slots)}\n}} {name}_vtable;\n"
                + $"struct {name} {{\n    void *data;\n    const {name}_vtable *vt;\n}};");
            _headerTypesDone.Add(type);
            return name;
        }
        var fields = new List<string>();
        foreach (var field in (type.Declaration as StructDecl)?.Members.OfType<FieldDecl>() ?? [])
            if (type.Members.LookupLocal(field.Name) is FieldSymbol fs)
                fields.Add($"    {CDeclarator(FieldType(fs), CHeaderName(field.Name))};");
        var (packed, align) = ShapeOf(type);
        var word = IsUnion(type) ? "union" : "struct";
        var body = $"{name} {{\n{string.Join('\n', fields)}\n}} {name};";
        // MSVC and the others write the alignment apart; 'pack' both of them read
        var text = align == 0 ? $"typedef {word} {body}"
            : $"#if defined(_MSC_VER)\ntypedef {word} __declspec(align({align})) {body}\n#else\n"
              + $"typedef {word} __attribute__((aligned({align}))) {body}\n#endif";
        if (packed) text = $"#pragma pack(push, 1)\n{text}\n#pragma pack(pop)";
        _result.CHeaderTypes.AddDistinct(name, text);
        _headerTypesDone.Add(type);
        return name;
    }

    private ModuleSymbol? _headerModule;
    private readonly HashSet<TypeSymbol> _headerTypes = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<TypeSymbol> _headerTypesDone = new(ReferenceEqualityComparer.Instance);

    private static PrimitiveKind LayoutKind(string form) => form switch
    {
        "int8" => PrimitiveKind.Int8, "int16" => PrimitiveKind.Int16, "int32" => PrimitiveKind.Int32,
        "uint8" => PrimitiveKind.Uint8, "uint16" => PrimitiveKind.Uint16, "uint32" => PrimitiveKind.Uint32,
        "uint" or "uint64" => PrimitiveKind.Uint,
        _ => PrimitiveKind.Int,
    };

    /// <summary>The path of the module that declares a type, by identity; empty where none does.</summary>
    private string[] ModuleOfType(TypeSymbol type)
    {
        foreach (var module in _comp.Modules)
            if (ReferenceEquals(module.Members.LookupLocal(type.Name), type))
                return module.Path;
        return [];
    }

    private static readonly System.Text.RegularExpressions.Regex CIdentifier = new("^[A-Za-z_][A-Za-z0-9_]*$");

}
