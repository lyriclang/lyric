using System.Text;

namespace Lyric.Ir;

/// <summary>
/// Structural ABI stamps for <c>@Layout(C)</c> interfaces shared between a Lyric host and
/// dynamically loaded Lyric shared libraries.
/// </summary>
public static class AbiStamp
{
    public const uint ProtocolVersion = 1;

    private const ulong FnvOffset = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    /// <summary>
    /// Computes a deterministic 64-bit structural FNV-1a hash of the <c>@Layout(C)</c> interface at
    /// <paramref name="ifaceIndex"/> in <paramref name="types"/>. Deliberately omits module names and
    /// table indices so identical <c>@Layout(C)</c> definitions in a host and a plugin hash equally.
    /// </summary>
    public static ulong HashInterface(IReadOnlyList<IrTypeDef> types, int ifaceIndex)
    {
        var def = types[ifaceIndex];
        var h = FnvOffset;
        HashString(ref h, $"lyr-abi-{ProtocolVersion}");
        HashString(ref h, def.Name);
        HashInt(ref h, def.MethodSlots.Length);
        var visiting = new HashSet<int>();
        for (var k = 0; k < def.MethodSlots.Length; k++)
        {
            HashString(ref h, def.MethodSlots[k]);
            var throws = def.SlotThrows is { } st && k < st.Length && st[k];
            HashByte(ref h, (byte)(throws ? 1 : 0));
            var paramTypes = def.SlotParamTypes is { } spt && k < spt.Length ? spt[k] : [];
            var cParams = def.SlotCParams is { } scp && k < scp.Length ? scp[k] : null;
            HashInt(ref h, paramTypes.Length);
            for (var j = 0; j < paramTypes.Length; j++)
            {
                HashType(ref h, types, paramTypes[j], visiting);
                if (cParams is not null && j < cParams.Length) HashForm(ref h, cParams[j]);
            }
            var retType = def.SlotReturnTypes is { } srt && k < srt.Length ? srt[k] : new IrScalarType(IrScalar.Void);
            HashType(ref h, types, retType, visiting);
            if (def.SlotCReturns is { } scr && k < scr.Length) HashForm(ref h, scr[k]);
        }
        return h;
    }

    private static void HashForm(ref ulong h, IrCForm form)
    {
        HashInt(ref h, (int)form.Kind);
        HashString(ref h, form.Integer ?? "");
        HashInt(ref h, form.Variants);
        HashString(ref h, form.EnumName ?? "");
        if (form.Values is { } values)
        {
            HashInt(ref h, values.Length);
            foreach (var v in values) HashUlong(ref h, unchecked((ulong)v));
        }
        else HashInt(ref h, -1);
    }

    private static void HashType(ref ulong h, IReadOnlyList<IrTypeDef> types, IrType type, HashSet<int> visiting)
    {
        switch (type)
        {
            case IrScalarType s:
                HashByte(ref h, 1);
                HashInt(ref h, (int)s.Kind);
                break;
            case IrStructType s:
                HashByte(ref h, 2);
                HashTypeDef(ref h, types, s.Type.Value, visiting);
                break;
            case IrEnumType e:
                HashByte(ref h, 3);
                HashTypeDef(ref h, types, e.Type.Value, visiting);
                break;
            case IrRefType r:
                HashByte(ref h, 4);
                HashTypeDef(ref h, types, r.Type.Value, visiting);
                break;
            case IrInterfaceType i:
                HashByte(ref h, 5);
                HashString(ref h, types[i.Type.Value].Name);
                HashInt(ref h, types[i.Type.Value].MethodSlots.Length);
                break;
            case IrArrayType a:
                HashByte(ref h, 6);
                HashType(ref h, types, a.Element, visiting);
                break;
            case IrSliceType sl:
                HashByte(ref h, 7);
                HashType(ref h, types, sl.Element, visiting);
                break;
            case IrInlineArrayType ia:
                HashByte(ref h, 8);
                HashInt(ref h, ia.Length);
                HashType(ref h, types, ia.Element, visiting);
                break;
            case IrOptionalType o:
                HashByte(ref h, 9);
                HashType(ref h, types, o.Inner, visiting);
                break;
            case IrFunctionType f:
                HashByte(ref h, 10);
                HashInt(ref h, f.Parameters.Length);
                foreach (var p in f.Parameters) HashType(ref h, types, p, visiting);
                HashType(ref h, types, f.Return, visiting);
                break;
            default:
                HashByte(ref h, 11);
                HashString(ref h, type.ToString() ?? "");
                break;
        }
    }

    private static void HashTypeDef(ref ulong h, IReadOnlyList<IrTypeDef> types, int index, HashSet<int> visiting)
    {
        var def = types[index];
        HashString(ref h, def.Name);
        if (!visiting.Add(index)) return;
        HashInt(ref h, def.FieldTypes.Length);
        for (var i = 0; i < def.FieldTypes.Length; i++)
        {
            HashString(ref h, i < def.FieldNames.Length ? def.FieldNames[i] : "");
            HashType(ref h, types, def.FieldTypes[i], visiting);
        }
        HashInt(ref h, def.Variants.Length);
        visiting.Remove(index);
    }

    private static void HashByte(ref ulong h, byte b)
    {
        h ^= b;
        h *= FnvPrime;
    }

    private static void HashInt(ref ulong h, int value) => HashUlong(ref h, unchecked((ulong)(long)value));

    private static void HashUlong(ref ulong h, ulong value)
    {
        for (var i = 0; i < 8; i++)
        {
            HashByte(ref h, (byte)(value & 0xff));
            value >>= 8;
        }
    }

    private static void HashString(ref ulong h, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        HashInt(ref h, bytes.Length);
        foreach (var b in bytes) HashByte(ref h, b);
    }
}
