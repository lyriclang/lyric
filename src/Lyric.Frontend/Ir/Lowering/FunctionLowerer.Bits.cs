using Lyric.AST;
using Lyric.Core;
using Lyric.Sema;
using Lyric.Resolver;

namespace Lyric.Ir.Lowering;

/// <summary>
/// <c>bits</c>: the value is a struct of one integer, a field a range of its bits. Reading shifts
/// and masks; writing checks that the value fits, and leaves every other bit.
/// </summary>
internal sealed partial class FunctionLowerer
{
    private static readonly IrType Wide = new IrScalarType(IrScalar.U64);

    private sealed record BitsField(string Name, int Low, int Width, IrType Type, ulong[]? Patterns);

    /// <summary>The <c>bits</c> type a value of <paramref name="type"/> is, else <c>null</c>.</summary>
    private static TypeSymbol? BitsTypeOf(LyrType type) =>
        type is NamedRef { Symbol: var symbol } && TypeChecker.IsBits(symbol) ? symbol : null;

    private BitsField? BitsFieldOf(MemberExpr member)
    {
        if (member.IsOptional) return null;
        var holder = SubstituteType(_types.TypeOf(member.Target));
        if (_types.IsPointeeField(member) && PointerTypes.TryRead(holder, out var pointee, out _)) holder = pointee;
        if (BitsTypeOf(holder) is not { } type) return null;
        var declared = ((StructDecl)type.Declaration!).Members.OfType<FieldDecl>()
            .FirstOrDefault(f => f.Name == member.Member);
        return declared is null ? null : BitsFieldFrom(declared);
    }

    private BitsField BitsFieldFrom(FieldDecl declared)
    {
        var type = _typeTable.FieldTypeOf(declared);
        var (low, high) = TypeChecker.BitsOf(declared) ?? throw Bug($"'{declared.Name}' has no bits");
        ulong[]? patterns = null;
        var held = type is IrOptionalType optional ? optional.Inner : type;
        if (held is IrEnumType enumType)
            patterns = TypeChecker.LayoutValues((EnumDecl)_typeTable.SymbolOfId(enumType.Type)!.Declaration!)
                .Select(v => (ulong)v!.Value).ToArray();
        return new BitsField(declared.Name, low, high - low + 1, type, patterns);
    }

    private TempId Number(ulong value, IrType type, Span span)
    {
        var made = _slots.NewTemp(type);
        _b.Emit(new Const(made, type, new IntConst(value), span));
        return made;
    }

    private TempId Operation(IrBinKind kind, IrType type, TempId left, TempId right, Span span)
    {
        if (kind is IrBinKind.Eq or IrBinKind.Ne or IrBinKind.Gt) type = BoolType;
        var made = _slots.NewTemp(type);
        _b.Emit(new BinOp(made, kind, type, left, right, span));
        return made;
    }

    private TempId As(TempId value, IrType from, IrType to, Span span)
    {
        if (IrType.Equal(from, to)) return value;
        var made = _slots.NewTemp(to);
        _b.Emit(new Lyric.Ir.Convert(made, from, to, value, span));
        return made;
    }

    /// <summary>The object and the integer of a <c>bits</c> value that a member stands on.</summary>
    private (TempId Object, TypeId Type, IrType Stored, TempId Raw) BitsHolder(MemberExpr member)
    {
        TempId obj;
        TypeId type;
        if (_types.IsPointeeField(member))
            (obj, type) = PointeeObject(member);
        else
        {
            var holder = SubstituteType(_types.TypeOf(member.Target));
            type = _typeTable.Intern(BitsTypeOf(holder)!);
            obj = LowerExpr(member.Target);
        }
        var stored = _typeTable.Defs[type.Value].FieldTypes[0];
        var raw = _slots.NewTemp(stored);
        _b.Emit(new LoadField(raw, obj, type, new FieldId(0), stored, member.Span));
        return (obj, type, stored, raw);
    }

    private TempId ReadBits(BitsField field, TempId raw, IrType stored, Span span)
    {
        var wide = As(raw, stored, Wide, span);
        if (field.Type is IrScalarType { Kind: IrScalar.I8 or IrScalar.I16 or IrScalar.I32 or IrScalar.I64 })
        {
            // to the top, and back down as a signed number, which brings the sign with it
            var signed = new IrScalarType(IrScalar.I64);
            var top = Operation(IrBinKind.Shl, Wide, wide, Number((ulong)(64 - field.Low - field.Width), Wide, span), span);
            var down = Operation(IrBinKind.Shr, signed, As(top, Wide, signed, span),
                Number((ulong)(64 - field.Width), signed, span), span);
            return As(down, signed, field.Type, span);
        }

        var shifted = Operation(IrBinKind.Shr, Wide, wide, Number((ulong)field.Low, Wide, span), span);
        var bits = Operation(IrBinKind.BitAnd, Wide, shifted, Number(TypeChecker.Ones(field.Width), Wide, span), span);
        if (field.Type is IrScalarType { Kind: IrScalar.Bool })
            return Operation(IrBinKind.Ne, Wide, bits, Number(0, Wide, span), span);
        return field.Patterns is null ? As(bits, Wide, field.Type, span) : EnumOfBits(field, bits, span);
    }

    private TempId EnumOfBits(BitsField field, TempId bits, Span span)
    {
        var optional = field.Type as IrOptionalType;
        var enumType = (IrEnumType)(optional?.Inner ?? field.Type);
        var variants = _typeTable.Defs[enumType.Type.Value].Variants;
        var result = _slots.DeclareSynthetic("bits", field.Type);
        var done = _b.NewBlock();

        for (var i = 0; i < variants.Length; i++)
        {
            // without an 'else' of its own the last variant is what is left
            var last = optional is null && i == variants.Length - 1;
            var here = last ? default : _b.NewBlock();
            var next = last ? default : _b.NewBlock();
            if (!last)
            {
                var matches = Operation(IrBinKind.Eq, Wide, bits, Number(field.Patterns![i], Wide, span), span);
                _b.Seal(new CondBranch(matches, here, next, span));
                _b.SwitchTo(here);
            }
            var made = _slots.NewTemp(enumType);
            _b.Emit(new NewVariant(made, variants[i], enumType.Type, [], span));
            var value = made;
            if (optional is not null)
            {
                value = _slots.NewTemp(optional);
                _b.Emit(new OptSome(value, made, optional.Inner, span));
            }
            _b.Emit(new StoreLocal(result, value, span));
            _b.Seal(new Branch(done, span));
            if (!last) _b.SwitchTo(next);
        }
        if (optional is not null)
        {
            var none = _slots.NewTemp(optional);
            _b.Emit(new OptNone(none, optional.Inner, span));
            _b.Emit(new StoreLocal(result, none, span));
            _b.Seal(new Branch(done, span));
        }
        _b.SwitchTo(done);
        var loaded = _slots.NewTemp(field.Type);
        _b.Emit(new LoadLocal(loaded, result, field.Type, span));
        return loaded;
    }

    /// <summary>The bits of a value, as they stand at the bottom of a 64-bit integer.</summary>
    private TempId BitsOfValue(BitsField field, TempId value, Span span)
    {
        if (field.Patterns is not null) return BitsOfEnum(field, value, span);

        if (field.Type is IrScalarType { Kind: IrScalar.Bool })
        {
            var result = _slots.DeclareSynthetic("bits", Wide);
            var yes = _b.NewBlock();
            var no = _b.NewBlock();
            var done = _b.NewBlock();
            _b.Seal(new CondBranch(value, yes, no, span));
            foreach (var (block, bit) in new[] { (yes, 1UL), (no, 0UL) })
            {
                _b.SwitchTo(block);
                _b.Emit(new StoreLocal(result, Number(bit, Wide, span), span));
                _b.Seal(new Branch(done, span));
            }
            _b.SwitchTo(done);
            var loaded = _slots.NewTemp(Wide);
            _b.Emit(new LoadLocal(loaded, result, Wide, span));
            return loaded;
        }

        var wide = As(value, field.Type, Wide, span);
        var whole = field.Type is IrScalarType { Kind: var kind } && field.Width == kind switch
        {
            IrScalar.I8 or IrScalar.U8 => 8, IrScalar.I16 or IrScalar.U16 => 16,
            IrScalar.I32 or IrScalar.U32 => 32, _ => 64,
        };
        var signed = field.Type is IrScalarType { Kind: IrScalar.I8 or IrScalar.I16 or IrScalar.I32 or IrScalar.I64 };
        var mask = TypeChecker.Ones(field.Width);
        if (!whole)
        {
            // a signed number fits where adding half the range leaves it below the range
            var probe = signed
                ? Operation(IrBinKind.AddWrap, Wide, wide, Number(1UL << (field.Width - 1), Wide, span), span)
                : wide;
            var over = Operation(IrBinKind.Gt, Wide, probe, Number(mask, Wide, span), span);
            var fail = _b.NewBlock();
            var fits = _b.NewBlock();
            _b.Seal(new CondBranch(over, fail, fits, span));
            _b.SwitchTo(fail);
            var message = _slots.NewTemp(new IrScalarType(IrScalar.String));
            _b.Emit(new Const(message, new IrScalarType(IrScalar.String),
                new StringConst($"a value does not fit the {field.Width} bit{(field.Width == 1 ? "" : "s")} of '{field.Name}'"), span));
            CallHelper("std.core.panic", span, message);
            _b.Seal(new Unreachable(span));
            _b.SwitchTo(fits);
        }
        return signed ? Operation(IrBinKind.BitAnd, Wide, wide, Number(mask, Wide, span), span) : wide;
    }

    private TempId BitsOfEnum(BitsField field, TempId value, Span span)
    {
        var result = _slots.DeclareSynthetic("bits", Wide);
        var done = _b.NewBlock();
        var patterns = field.Patterns!;

        if (field.Type is IrOptionalType optional)
        {
            var some = _b.NewBlock();
            var none = _b.NewBlock();
            var there = _slots.NewTemp(BoolType);
            _b.Emit(new OptIsSome(there, value, span));
            _b.Seal(new CondBranch(there, some, none, span));
            _b.SwitchTo(none);
            // 'null' is written as the first pattern no variant has
            var free = 0UL;
            while (patterns.Contains(free)) free++;
            _b.Emit(new StoreLocal(result, Number(free, Wide, span), span));
            _b.Seal(new Branch(done, span));
            _b.SwitchTo(some);
            var inner = _slots.NewTemp(optional.Inner);
            _b.Emit(new OptGet(inner, value, optional.Inner, span));
            value = inner;
        }

        var tag = _slots.NewTemp(new IrScalarType(IrScalar.I64));
        _b.Emit(new EnumTag(tag, value, span));
        for (var i = 0; i < patterns.Length; i++)
        {
            var last = i == patterns.Length - 1;
            var here = last ? default : _b.NewBlock();
            var next = last ? default : _b.NewBlock();
            if (!last)
            {
                var index = new IrScalarType(IrScalar.I64);
                var matches = Operation(IrBinKind.Eq, index, tag, Number((ulong)i, index, span), span);
                _b.Seal(new CondBranch(matches, here, next, span));
                _b.SwitchTo(here);
            }
            _b.Emit(new StoreLocal(result, Number(patterns[i], Wide, span), span));
            _b.Seal(new Branch(done, span));
            if (!last) _b.SwitchTo(next);
        }
        _b.SwitchTo(done);
        var loaded = _slots.NewTemp(Wide);
        _b.Emit(new LoadLocal(loaded, result, Wide, span));
        return loaded;
    }

    /// <summary>The integer with the field's bits replaced.</summary>
    private TempId WithBits(BitsField field, TempId raw, IrType stored, TempId value, Span span)
    {
        var bits = BitsOfValue(field, value, span);
        var kept = Operation(IrBinKind.BitAnd, Wide, As(raw, stored, Wide, span),
            Number(~(TypeChecker.Ones(field.Width) << field.Low), Wide, span), span);
        var placed = Operation(IrBinKind.Shl, Wide, bits, Number((ulong)field.Low, Wide, span), span);
        return As(Operation(IrBinKind.BitOr, Wide, kept, placed, span), Wide, stored, span);
    }

    private TempId LowerBitsMember(MemberExpr member, BitsField field)
    {
        var (_, _, stored, raw) = BitsHolder(member);
        return ReadBits(field, raw, stored, member.Span);
    }

    private TempId LowerBitsAssign(MemberExpr member, BitsField field, AssignExpr expr)
    {
        var (obj, type, stored, raw) = BitsHolder(member);

        // the other fields are those of the moment of the write: the value may have changed them
        void Store(TempId value)
        {
            var now = _slots.NewTemp(stored);
            _b.Emit(new LoadField(now, obj, type, new FieldId(0), stored, expr.Span));
            _b.Emit(new StoreField(obj, type, new FieldId(0), WithBits(field, now, stored, value, expr.Span), expr.Span));
        }

        if (expr.Operator is null)
        {
            var assigned = LowerExprAs(expr.Value, field.Type);
            Store(assigned);
            return assigned;
        }
        if (expr.Operator is BinaryOp.Coalesce or BinaryOp.LogicalAnd or BinaryOp.LogicalOr)
            return LowerShortCircuitAssign(expr, field.Type, () => ReadBits(field, raw, stored, member.Span), Store);

        var current = ReadBits(field, raw, stored, member.Span);
        var result = EmitBinary(IrBinKindExtensions.FromAst(expr.Operator.Value), field.Type,
            current, LowerExpr(expr.Value), expr.Span);
        Store(result);
        return result;
    }

    /// <summary><c>Control { ready = true }</c>: zero bits, then each field written.</summary>
    private TempId LowerBitsInit(StructInitExpr expr, TypeSymbol bits)
    {
        var type = _typeTable.Intern(bits);
        var stored = _typeTable.Defs[type.Value].FieldTypes[0];
        var raw = Number(0, stored, expr.Span);
        var declared = ((StructDecl)bits.Declaration!).Members.OfType<FieldDecl>().ToArray();
        foreach (var given in expr.Fields)
        {
            var field = declared.First(f => f.Name == given.Name);
            var shape = BitsFieldFrom(field);
            raw = WithBits(shape, raw, stored, LowerExprAs(given.Value, shape.Type), given.Span);
        }
        var made = new IrStructType(type);
        var dest = _slots.NewTemp(made);
        _b.Emit(new NewObject(dest, type, made, expr.Span));
        _b.Emit(new StoreField(dest, type, new FieldId(0), raw, expr.Span));
        _fresh.Add(dest);
        return dest;
    }
}
