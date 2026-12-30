using System.Numerics;
using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>
/// <c>Plain</c>, std.core's trait without members: a type whose values refer to nothing the
/// collector manages, and which says so. What a type holds is asked by the one walk raw memory
/// asks, <see cref="RawFault"/>; the trait adds that a struct or an enum declares it, and the
/// declaration is checked where it stands.
/// </summary>
public sealed partial class TypeChecker
{
    private readonly TypeSymbol? _plain;

    /// <summary>A struct or an enum that is <c>Plain</c> without declaring it: a union holds what C
    /// holds, and a <c>bits</c> type is an integer.</summary>
    private static bool IsPlainByItself(TypeSymbol type) => IsUnion(type) || IsBits(type);

    private bool IsPlain(LyrType type) => RawFault(type, declared: true) is null;

    private bool GivesPlain(TypeNode node) =>
        _plain is not null && Conformance.InterfaceOf(node, _binding) is { } iface
        && Conformance.WithParents(iface, _binding).Any(p => ReferenceEquals(p, _plain));

    /// <summary>What a declaration that gives a type <c>Plain</c> is held to: every part of it is
    /// <c>Plain</c>. The interfaces come back without what was refused.</summary>
    private TypeNode[] RequirePlain(TypeSymbol implementer, TypeNode[] interfaces, string name, LyrType? self)
    {
        if (implementer.Kind == TypeSymbolKind.Interface || !interfaces.Any(GivesPlain)) return interfaces;
        var fault = PlainDeclarationFault(implementer, name, self);
        if (fault is null) return interfaces;
        foreach (var node in interfaces.Where(GivesPlain))
            _de.Report("LYR-SEM0248", Severity.Error, NodeSpan(node), $"'{name}' is not 'Plain': {fault}");
        return interfaces.Where(n => !GivesPlain(n)).ToArray();
    }

    private string? PlainDeclarationFault(TypeSymbol type, string name, LyrType? self)
    {
        if (type.Kind == TypeSymbolKind.Class)
            return "it is a class, and a value of it is a reference to an object the collector manages";
        if (type.Kind == TypeSymbolKind.Builtin)
            return type.Name is "string" or "void" ? $"a '{type.Name}' is no value of a fixed size that refers to nothing" : null;
        if (type.Declaration is StructDecl { OpaqueIn: not null })
            return "it is a C type without content, and nothing holds a value of it";
        if (IsPlainByItself(type)) return null;
        var instance = self ?? SelfType(type);
        foreach (var (part, held) in NamedParts(type, instance))
            if (!held.IsError && RawFault(held, part, declared: true) is { } fault)
                return fault;
        return null;
    }
}
