using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>
/// The raw pointer types. <c>*mut T</c> is <c>std.ffi</c>'s <c>Ptr&lt;T&gt;</c>, and <c>*T</c>, which
/// only reads, is its <c>ReadPtr&lt;T&gt;</c>, a name no program
/// needs to write: both hold one address, and C sees a pointer
/// to it. What differs is what each may do, which the library's two structs say.
/// </summary>
public static class PointerTypes
{
    public const string Module = "std.ffi";
    private const string Writing = "Ptr";
    private const string Reading = "ReadPtr";

    public static bool IsPointer(TypeSymbol symbol) =>
        symbol.Name is Writing or Reading && symbol.Home?.FullName == Module;

    /// <summary>A type's name for a message that has no type arguments to write: a pointer by
    /// its sign.</summary>
    public static string Shown(TypeSymbol symbol) =>
        !IsPointer(symbol) ? symbol.Name : symbol.Name == Writing ? "*mut T" : "*T";

    /// <summary>What a pointer type points at, and whether it writes; <c>false</c> for a type
    /// that is none.</summary>
    public static bool TryRead(LyrType type, out LyrType element, out bool mutable)
    {
        if (type is GenericInstance { Arguments: [var only] } instance && IsPointer(instance.Definition))
        {
            element = only;
            mutable = instance.Definition.Name == Writing;
            return true;
        }
        element = LyrType.Error;
        mutable = false;
        return false;
    }

    /// <summary>The library's struct behind <c>*mut T</c> or <c>*T</c>; <c>null</c> where the
    /// library is not loaded.</summary>
    public static TypeSymbol? Definition(Compilation compilation, bool mutable) =>
        compilation.FindModule(["std", "ffi"])?.Members.LookupLocal(mutable ? Writing : Reading) as TypeSymbol;

    /// <summary>Whether a value of <paramref name="from"/> stands where <paramref name="to"/> is
    /// expected without a word: a pointer that writes where one that reads is expected, and any
    /// pointer where one at <c>void</c> is — never a reading one where a writing one is.</summary>
    public static bool Widens(LyrType from, LyrType to) =>
        TryRead(from, out var given, out var writes) && TryRead(to, out var wanted, out var wantsWrite)
        && (writes || !wantsWrite)
        && (LyrType.Equal(given, wanted) || wanted is PrimitiveType { Kind: PrimitiveKind.Void });

    /// <summary>Whether <c>as</c> makes a pointer that reads into one that writes: the one way
    /// back from <see cref="Widens"/>, which the program writes out and holds to itself. The
    /// pointee stays, or widens to <c>void</c>; either side may be optional, though not the
    /// operand alone.</summary>
    public static bool Unlocks(LyrType from, LyrType to)
    {
        if (from is Optional given)
        {
            if (to is not Optional wrapped) return false;
            from = given.Inner;
            to = wrapped.Inner;
        }
        else if (to is Optional lifted)
        {
            to = lifted.Inner;
        }

        return TryRead(from, out var element, out var writes) && TryRead(to, out var wanted, out var wantsWrite)
            && !writes && wantsWrite
            && (LyrType.Equal(element, wanted) || wanted is PrimitiveType { Kind: PrimitiveKind.Void });
    }
}
