using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Ir.Lowering;

/// <summary>
/// How an instance is keyed and named — <c>first&lt;app.main.Cat&gt;</c>,
/// <c>Box&lt;app.main.Cat&gt;</c>, <c>&lt;extend&gt;.app.main.Cat[].head</c> — from the types it
/// is made of.
///
/// <para>By the type, not by its name: two modules may each declare a <c>Cat</c>, and the two are
/// two types (04 §2 rule 9). The display writes a type without its module, and a key built from it
/// made one instance of the two — one layout, one body, the second caller's values in the first
/// one's shape.</para>
///
/// <para>A declared type is written with its module in front, always: a name that depends on
/// nothing but the instance is the same in every program that has it, and a second <c>Cat</c>
/// elsewhere in the program renames nothing of the first's — its frames in a trace, its unit in
/// the cache, its names in the C.</para>
/// </summary>
internal static class InstanceNames
{
    public static string Of(LyrType type, Compilation? compilation) =>
        compilation is null ? TypeFacts.Display(type) : TypeFacts.Display(type, Qualified);

    /// <summary>
    /// An instance of a declared generic type as its entry in the type table is NAMED: the
    /// definition plain and the arguments in full — <c>Box&lt;app.main.Cat&gt;</c>. The entry
    /// carries its module beside the name, and the two together are <see cref="Of"/>, the key.
    /// </summary>
    public static string Entry(TypeSymbol definition, IReadOnlyList<LyrType> arguments, Compilation? compilation) =>
        $"{definition.Name}<{string.Join(", ", arguments.Select(a => Of(a, compilation)))}>";

    /// <summary>The text that tells a type from every other: <see cref="Of"/> without the labels
    /// of tuples, which are no part of a type.</summary>
    public static string Identity(LyrType type, Compilation? compilation) =>
        compilation is null ? TypeFacts.Identity(type, symbol => symbol.Name) : TypeFacts.Identity(type, Qualified);

    private static string Qualified(TypeSymbol symbol) =>
        symbol.Home is { } home ? $"{home.FullName}.{symbol.Name}" : symbol.Name;
}
