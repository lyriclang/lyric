using System.Numerics;
using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
    internal static bool IsBits(TypeSymbol type) => type.Declaration is StructDecl { Backing: not null };

    /// <summary>The integer a value of a <c>bits</c> type is stored in; <c>null</c> for another type.</summary>
    private LyrType? BitsBacking(LyrType type) =>
        type is NamedRef { Symbol.Declaration: StructDecl { Backing: { } written } }
            ? ResolveType(written, _comp.Builtins)
            : null;

    private static int WidthOf(PrimitiveKind kind) => kind switch
    {
        PrimitiveKind.Int8 or PrimitiveKind.Uint8 => 8,
        PrimitiveKind.Int16 or PrimitiveKind.Uint16 => 16,
        PrimitiveKind.Int32 or PrimitiveKind.Uint32 => 32,
        _ => 64,
    };

    private static bool IsUnsignedKind(PrimitiveKind kind) =>
        kind is PrimitiveKind.Uint8 or PrimitiveKind.Uint16 or PrimitiveKind.Uint32 or PrimitiveKind.Uint;

    /// <summary>The first and the last bit of a field, where both are written as integers.</summary>
    internal static (int Low, int High)? BitsOf(FieldDecl field)
    {
        if (field.BitLow is not IntLiteralExpr { Suffix: null, Value: < 64 } low) return null;
        if (field.BitHigh is null) return ((int)low.Value, (int)low.Value);
        return field.BitHigh is IntLiteralExpr { Suffix: null, Value: < 64 } high && high.Value >= low.Value
            ? ((int)low.Value, (int)high.Value)
            : null;
    }

    private void CheckBits(TypeSymbol type)
    {
        if (type.Declaration is not StructDecl { Backing: { } written } bits) return;
        void Refuse(Span at, string what) => _de.Report("LYR-SEM0099", Severity.Error, at, $"'bits {type.Name}' {what}");

        var backing = ResolveType(written, _comp.Builtins);
        if (backing.IsError) return;
        if (backing is not PrimitiveType { Kind: var stored } || !IsUnsignedKind(stored))
        {
            Refuse(written.Span, $"is stored in '{TypeFacts.Display(backing)}': an unsigned integer holds bits");
            return;
        }
        var size = WidthOf(stored);
        ulong taken = 0;
        var fields = bits.Members.OfType<FieldDecl>().ToArray();
        if (fields.Length == 0) Refuse(bits.NameSpan, "has no field");
        foreach (var field in fields)
        {
            if (field.Default is { } fallback) Refuse(fallback.Span, "gives no field a default: an omitted field is zero bits");
            if (BitsOf(field) is not var (low, high))
            {
                if (field.BitLow is { } at) Refuse(at.Span, "takes a field's bits as integers, 'at 3' or 'at 1..=3'");
                continue;
            }
            var width = high - low + 1;
            if (high >= size)
            {
                Refuse(field.BitLow!.Span, $"has no bit {high}: '{TypeFacts.Display(backing)}' has the bits 0..={size - 1}");
                continue;
            }
            var mask = Ones(width) << low;
            if ((taken & mask) != 0) Refuse(field.BitLow!.Span, $"gives a bit of '{field.Name}' to another field already");
            taken |= mask;
            if (type.Members.LookupLocal(field.Name) is FieldSymbol symbol && FieldType(symbol) is { IsError: false } held
                && WhyNotInBits(held, width) is { } why)
                Refuse(field.Type.Span, $"holds no '{TypeFacts.Display(held)}' in {width} bit{(width == 1 ? "" : "s")}: {why}");
        }
    }

    internal static ulong Ones(int width) => width >= 64 ? ulong.MaxValue : (1UL << width) - 1;

    private string? WhyNotInBits(LyrType held, int width)
    {
        if (TypeFacts.IsBool(held)) return width == 1 ? null : "a 'bool' is one bit";
        if (held is PrimitiveType { Kind: var kind } && TypeFacts.IsNumeric(held) && !TypeFacts.IsFloat(held))
            return width <= WidthOf(kind) ? null : $"the type has {WidthOf(kind)}";

        var optional = held is Optional;
        if ((held is Optional o ? o.Inner : held) is not NamedRef { Symbol: { Declaration: EnumDecl declared } }
            || declared.Variants.Any(v => v.TupleFields is not null || v.StructFields is not null))
            return "a field is a 'bool', an integer, or an enum whose variants carry nothing";
        var patterns = LayoutValues(declared);
        if (patterns.Any(p => p is not { } value || value < 0 || value > Ones(width)))
            return "the enum has a variant whose integer does not fit";
        if (patterns.Distinct().Count() != patterns.Length) return "two variants have the same integer";
        var everyPattern = width < 31 && patterns.Length == 1 << width;
        if (everyPattern && optional) return "every pattern names a variant, so the field is never 'null'";
        if (!everyPattern && !optional) return $"not every pattern names a variant; write '?{declared.Name}'";
        return null;
    }

    /// <summary>The field of a <c>bits</c> type that an access reads or writes.</summary>
    private FieldSymbol? BitsFieldAt(MemberExpr member) =>
        _result.TypeOf(member.Target) is { } holder
        && (PointerTypes.TryRead(holder, out var pointee, out _) ? pointee : holder) is NamedRef { Symbol: var type }
        && IsBits(type)
            ? type.Members.LookupLocal(member.Member) as FieldSymbol
            : null;

    private void RefuseOptionalBits(MemberExpr member)
    {
        if (member.IsOptional && _result.TypeOf(member.Target) is Optional { Inner: NamedRef { Symbol: var type } }
            && IsBits(type) && type.Members.LookupLocal(member.Member) is FieldSymbol)
            _de.Report("LYR-SEM0099", Severity.Error, member.Span,
                $"'?.' reads no field of 'bits {type.Name}': narrow first");
    }

    /// <summary>A <c>?E</c> field reads <c>null</c> for bits no variant has, and is written a real
    /// value: what <c>null</c> would be in bits, nobody has said.</summary>
    private void RefuseNullInBits(FieldSymbol field, Expr value, LyrType given)
    {
        if (FieldType(field) is Optional { Inner: var held } && given is Optional or NullType)
            _de.Report("LYR-SEM0099", Severity.Error, value.Span,
                $"'{field.Name}' is written a '{TypeFacts.Display(held)}': 'null' is only read, for bits no variant has. "
                + "Narrow the value first, or write the integer with 'as'");
    }

    /// <summary>A number written for a field that is too large for its bits.</summary>
    private void CheckBitsValue(FieldSymbol field, Expr value)
    {
        if (field.Declaration is not FieldDecl declared || BitsOf(declared) is not var (low, high)) return;
        if (FieldType(field) is not PrimitiveType { Kind: var kind } held || TypeFacts.IsBool(held)) return;
        BigInteger? number = value switch
        {
            IntLiteralExpr literal => literal.Value,
            UnaryExpr { Operator: UnaryOp.Neg, Operand: IntLiteralExpr literal } => -(BigInteger)literal.Value,
            _ => null,
        };
        if (number is not { } n) return;
        var width = high - low + 1;
        var (min, max) = IsUnsignedKind(kind)
            ? (BigInteger.Zero, (BigInteger)Ones(width))
            : (-(BigInteger.One << (width - 1)), (BigInteger.One << (width - 1)) - 1);
        if (n < min || n > max)
            _de.Report("LYR-SEM0099", Severity.Error, value.Span,
                $"'{field.Name}' is {width} bit{(width == 1 ? "" : "s")} and holds {min} to {max}, not {n}");
    }
}
