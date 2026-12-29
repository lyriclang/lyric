using Lyric.AST;
using Lyric.Core;
using Lyric.Sema;

namespace Lyric.Ir.Lowering;

/// <summary>A pointer's places: the address of an element, or of the struct a field is reached
/// in, made a place of the pointee's type. A struct read there is the value where it lies, so a
/// field of it is read or written without the whole being copied.</summary>
internal sealed partial class FunctionLowerer
{
    private bool IsPointerIndex(IndexExpr expr) =>
        _types.OperatorCallOf(expr) is null && expr.Index is not SliceRangeExpr
        && PointerTypes.TryRead(SubstituteType(_types.TypeOf(expr.Target)), out _, out _);

    /// <summary>The place <c>p[i]</c> names; the pointer and the index are evaluated here,
    /// once.</summary>
    private (TempId Place, IrType Element) PointeePlace(IndexExpr expr)
    {
        PointerTypes.TryRead(SubstituteType(_types.TypeOf(expr.Target)), out var pointee, out _);
        _instances.CheckInCMemory("p[i]", pointee, expr.Span);
        return PlaceAtPointer(expr.Target, expr.Index, LowerType(pointee, expr.Span), expr.Span);
    }

    /// <summary><c>&amp;x</c> as a pointer: the address of the place.</summary>
    private TempId LowerAddress(UnaryExpr mark)
    {
        var span = mark.Span;
        _instances.CheckInCMemory("&", SubstituteType(_types.TypeOf(mark.Operand)), span);
        var address = _slots.NewTemp(new IrScalarType(IrScalar.U64));
        _b.Emit(new PlaceAddress(address, LowerPlace(mark.Operand), span));
        if (TypeOfExpr(mark) is not IrStructType pointer) throw Bug($"an address that is no pointer, for {span}");
        return NewPointer(pointer, address, span);
    }

    /// <summary>An array or a view handed to a C function's pointer: the address of its first
    /// element, for the call. An inline array is not copied — C sees it where it lies.</summary>
    private TempId ViewPointer(Expr argument, IrType parameter, Span span)
    {
        var pointer = parameter is IrOptionalType option ? option.Inner : parameter;
        if (pointer is not IrStructType held) throw Bug($"a view handed to no pointer, for {span}");
        // inside a generic body the checker saw a type parameter and could not ask whether C
        // holds the elements
        var given = SubstituteType(_types.TypeOf(argument)) switch
        {
            ArrayOf a => a.Element,
            SliceOf v => v.Element,
            InlineArrayOf ia => ia.Element,
            _ => null,
        };
        if (given is not null) _instances.CheckInCMemory("a view", given, span);
        var elements = LowerExpr(argument);
        var element = ElementOf(_slots.TypeOfTemp(elements)) ?? throw Bug($"a view of a {_slots.TypeOfTemp(elements)}, for {span}");
        if (_slots.TypeOfTemp(elements) is IrInlineArrayType) elements = ViewOf(elements, element, span);
        var address = _slots.NewTemp(new IrScalarType(IrScalar.U64));
        _b.Emit(new DataAddress(address, elements, element, span) { NeverNull = true });
        var made = NewPointer(held, address, span);
        return parameter is IrOptionalType ? Coerce(made, held, parameter, span) : made;
    }

    private (TempId Place, IrType Element) PlaceAtPointer(Expr pointer, Expr? index, IrType element, Span span)
    {
        var u64 = new IrScalarType(IrScalar.U64);
        var held = LowerExpr(pointer);
        if (_slots.TypeOfTemp(held) is not IrStructType type) throw Bug($"a place at no pointer, for {span}");
        var address = _slots.NewTemp(u64);
        _b.Emit(new LoadField(address, held, type.Type, new FieldId(0), u64, span));
        if (index is not null)
        {
            var i64 = new IrScalarType(IrScalar.I64);
            var count = LowerExprAs(index, i64);
            var wide = _slots.NewTemp(u64);
            _b.Emit(new Lyric.Ir.Convert(wide, i64, u64, count, span));
            var size = _slots.NewTemp(u64);
            _b.Emit(new SizeOf(size, element, span));
            // unsigned, so an index before the pointer wraps to the address before it
            address = EmitBinary(IrBinKind.AddWrap, u64, address, EmitBinary(IrBinKind.MulWrap, u64, wide, size, span), span);
        }

        var place = _slots.NewTemp(new IrPlaceType(element));
        _b.Emit(new PlaceAt(place, address, element, span));
        return (place, element);
    }

    private TempId LoadFrom(TempId place, IrType type, Span span)
    {
        var value = _slots.NewTemp(type);
        _b.Emit(new LoadPlace(value, place, type, span));
        return value;
    }

    /// <summary>The value a field read or written through a pointer stands in.</summary>
    private (TempId Object, TypeId Type) PointeeObject(MemberExpr expr)
    {
        PointerTypes.TryRead(SubstituteType(_types.TypeOf(expr.Target)), out var pointee, out _);
        _instances.CheckInCMemory($"p.{expr.Member}", pointee, expr.Span);
        if (LowerType(pointee, expr.Span) is not IrStructType held)
            throw Bug($"a field through a pointer to no struct, for {expr.Span}");
        var (place, _) = PlaceAtPointer(expr.Target, null, held, expr.Span);
        return (LoadFrom(place, held, expr.Span), held.Type);
    }

    private (TempId Object, TypeId Type, FieldId Field, IrType FieldType) ResolvePointeeField(MemberExpr expr)
    {
        var (obj, type) = PointeeObject(expr);
        var layout = _typeTable.Defs[type.Value];
        var index = Array.IndexOf(layout.FieldNames, expr.Member);
        if (index < 0) throw Bug($"no field '{expr.Member}' through a pointer, for {expr.Span}");
        return (obj, type, new FieldId(index), layout.FieldTypes[index]);
    }

    /// <summary><c>p[i] = v</c> and <c>p[i] += v</c>: the place found once, through a type's own operator
    /// as through the built-in ones.</summary>
    private TempId LowerPointeeAssign(IndexExpr indexed, AssignExpr expr)
    {
        var (place, element) = PointeePlace(indexed);
        void Store(TempId value) => _b.Emit(new StorePlace(place, value, expr.Span));

        if (expr.Operator is null)
        {
            var assigned = LowerExprAs(expr.Value, element);
            Store(assigned);
            return assigned;
        }

        if (expr.Operator is BinaryOp.Coalesce or BinaryOp.LogicalAnd or BinaryOp.LogicalOr)
            return LowerShortCircuitAssign(expr, element, () => LoadFrom(place, element, indexed.Span), Store);

        var current = LoadFrom(place, element, indexed.Span);
        var result = EmitCompound(expr, _types.OperatorCallOf(expr), expr.Target, element, current);
        Store(result);
        return result;
    }
}
