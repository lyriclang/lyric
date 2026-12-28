using Lyric.AST;

namespace Lyric.Sema;

/// <summary>How a name is written: types, their parameters and an enum's variants in PascalCase;
/// everything else a program names in camelCase.</summary>
public enum NameForm { Pascal, Camel }

/// <summary>
/// The naming convention the <c>naming</c> lint checks, as a function: whether a name follows it,
/// and the name that would. A leading <c>_</c> is left out of the reading, and so is a <c>_</c>
/// between two digits (<c>X86_64</c>).
///
/// <para>Public because the editor offers the rename the lint suggests, and the name it offers must
/// be the name the lint printed — computed by this, not read back out of a message.</para>
/// </summary>
public static class NamingConvention
{
    /// <summary>The form the declaration is named in: the kinds that declare a type, a type
    /// parameter or a variant are Pascal, every other declaration is camel.</summary>
    public static NameForm FormOf(Node declaration) => declaration switch
    {
        StructDecl or ClassDecl or InterfaceDecl or EnumDecl or TypeAliasDecl or EnumVariant or GenericParam => NameForm.Pascal,
        _ => NameForm.Camel,
    };

    public static bool Conforms(string name, NameForm form) => form == NameForm.Pascal ? Pascal(name) : Camel(name);

    /// <summary>The name in the form: <paramref name="name"/> itself where it already follows it.</summary>
    public static string Suggest(string name, NameForm form)
    {
        if (Conforms(name, form)) return name;
        var better = form == NameForm.Pascal ? ToPascal(name) : ToCamel(name);
        // 'as_' would be 'as': a keyword is no name, and there is nothing to offer then
        return Lexing.Lexer.IsKeyword(better) ? name : better;
    }

    private static string Bare(string name) => name.TrimStart('_');

    private static bool Pascal(string name) =>
        Bare(name) is var bare && (bare.Length == 0 || char.IsUpper(bare[0]) && !Underscored(bare));

    private static bool Camel(string name) =>
        Bare(name) is var bare && (bare.Length == 0 || char.IsLower(bare[0]) && !Underscored(bare));

    /// <summary>Whether a <c>_</c> joins words; one between two digits, <c>X86_64</c>, keeps a number apart.</summary>
    private static bool Underscored(string name)
    {
        for (var i = 0; i < name.Length; i++)
            if (name[i] == '_' && !(i > 0 && i + 1 < name.Length && char.IsDigit(name[i - 1]) && char.IsDigit(name[i + 1])))
                return true;
        return false;
    }

    /// <summary>The words of a name: split at <c>_</c>, a word in capitals read as a word.</summary>
    private static IEnumerable<string> Words(string name) =>
        Bare(name).Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.All(c => !char.IsLower(c)) ? w.ToLowerInvariant() : w);

    private static string ToPascal(string name) =>
        new string('_', name.Length - Bare(name).Length) + string.Concat(Words(name).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));

    private static string ToCamel(string name)
    {
        var pascal = ToPascal(name);
        var lead = name.Length - Bare(name).Length;
        return pascal.Length > lead ? pascal[..lead] + char.ToLowerInvariant(pascal[lead]) + pascal[(lead + 1)..] : pascal;
    }
}
